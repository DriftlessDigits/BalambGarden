using System;
using System.Collections.Generic;
using System.Linq;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Game;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace BalambGarden.Chains;

/// <summary>What a cycle intends to put back in the ground. Mutable: the dashboard edits
/// it in place before launch, and the pre-flight line re-reads it every frame.</summary>
internal sealed class ReplantPlan
{
    /// <summary>0 = nothing chosen yet; the pre-flight says so rather than picking one.</summary>
    internal uint SoilItemId { get; set; }

    /// <summary>bed slot (0-based) -> seed item id. A bed with no entry is not in the cycle.</summary>
    internal Dictionary<int, uint> Seeds { get; } = [];

    /// <summary>The gold-standard pass: a full tend round after the cycle, so every
    /// replanted bed carries an anchored plant AND tend receipt.</summary>
    internal bool AnchorTendRound { get; set; }

    /// <summary>Same-as-harvested, straight off the ledger: each recorded bed's latest
    /// species becomes its own seed again. Beds the ledger has no species for get no entry
    /// and are simply not part of the cycle - the plan never guesses at a bed's history.</summary>
    internal static ReplantPlan DefaultFor(EstateKey estate, int patchOrdinal)
    {
        var plan = new ReplantPlan();
        foreach (var bed in Plugin.Garden.Census.LedgerBeds)
        {
            if (bed.Estate != estate || bed.PatchOrdinal != patchOrdinal || bed.IsPot || bed.IsRetired)
                continue;
            if (bed.Latest is not { SpeciesIndex: not 0 } latest)
                continue;
            if (Plugin.Tables.SeedIdBySpeciesIndex(latest.SpeciesIndex) is not { } seedId)
                continue;
            plan.Seeds[bed.BedSlot] = seedId;
        }

        plan.SoilItemId = CycleChain.FirstSoilInBag();
        return plan;
    }
}

/// <summary>
/// The harvest -> replant cycle. Its shape IS the invariant: per bed, harvest then replant
/// before moving on, so a run that stops halfway leaves whole beds behind rather than a
/// patch of empty holes. Batch order (harvest everything, then plant everything) is not
/// expressible here on purpose.
///
/// <para>The plant step fills the picker itself when it can (see <see cref="GardeningFill"/>):
/// the soil and seed columns above are the order form, and the chain clicks the two slots,
/// picks those two items and presses Confirm. When any of that does not look like the picker
/// it was written against, it stops clicking and the step is the HYBRID one it has always
/// been (Drift's ruling, 2026-08-15) - picker open, "waiting" in the feed, the player fills it.
/// Either way the chain then reads the confirmation prompt the game builds from the filled
/// slots, checks it against the plan, and answers Yes only when it matches. That check is now
/// guarding our own fill as well as a human's, which is exactly why it stays.</para>
/// </summary>
internal sealed unsafe class CycleChain(
    ArrivalMapWatcher mapWatcher,
    PendingReceiptDesk receiptDesk,
    ObtainWatch obtainWatch) : ChainBase
{
    /// <summary>A cycle unit is harvest AND replant - two dialogues where a tend runs one,
    /// so the seed doubles the click budget. A seed, not a claim: the EWMA takes over at
    /// the first boundary.</summary>
    protected override double SeedMsPerUnit()
        => Plugin.Configuration.PostTendDelayMS + (8.0 * Plugin.Configuration.TendPaceMS);

    /// <summary>How long to wait for the chat obtain line after selecting Harvest. The
    /// harvest itself fires on the selection (capture F4); this budget covers animation and
    /// chat latency, nothing more.</summary>
    private const int HarvestWaitMS = 20_000;

    /// <summary>Slack above <see cref="PlantFlow.HumanFillTimeoutMS"/> so the chain's own
    /// honest timeout always fires before the task manager's blunt one.</summary>
    private const int HumanStepLimitMS = PlantFlow.HumanFillTimeoutMS + 15_000;

    // Post-run display settle: how long the dashboard read gets to catch up with the
    // final sow before the run stops waiting on it. Display-only - see AwaitMapSettle.
    private const int SettleLimitMS = 6_000;
    private const int SettleStepLimitMS = SettleLimitMS + 4_000;
    private const int SettlePollMS = 500;
    private DateTime _settleUntil;
    private DateTime _nextSettlePoll;

    private string _plant = "";
    private string _header = "";

    // The acted bed's own gimmick, banked at each bed's gate. The header still files the
    // receipt (ordinal + slot); the gimmick contributes the patch id the header cannot
    // carry, cross-checked by the pump.
    private BedGimmick _currentBed;
    private DateTime _armedAt;
    private DateTime _waitUntil;
    private bool _waitAnnounced;
    private Func<string>? _pendingReceipt;

    /// <summary>This bed's picker driver, made when the plant option is selected. Null once
    /// the fill is over one way or the other.</summary>
    private GardeningFill? _fill;

    /// <summary>What actually filled the picker, for the run log's plant line: the driver's
    /// "soil + seed" when it did the fill, empty when the player did.</summary>
    private string _filledBy = "";

    /// <summary>Freshest map read for planning, throttled: the dashboard's live pre-flight
    /// line asks every frame, and a map read every frame is a sensor, not a UI.</summary>
    private DateTime nextPlanSightUtc = DateTime.MinValue;

    internal void RefreshForPlanning()
    {
        if (DateTime.UtcNow < nextPlanSightUtc)
            return;
        nextPlanSightUtc = DateTime.UtcNow.AddSeconds(2);
        mapWatcher.SightNow();
    }

    /// <summary>First topsoil the bag actually holds, as a starting suggestion. Zero when
    /// there is none - the pre-flight then says exactly that.</summary>
    internal static uint FirstSoilInBag()
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return 0;
        foreach (var soil in Plugin.Tables.Soils)
        {
            if (inventory->GetInventoryItemCount(soil.ItemId) > 0)
                return soil.ItemId;
        }

        return 0;
    }

    // ---------------------------------------------------------------- pre-flight

    /// <summary>Fail-closed: null means go. Every refusal names the shortfall in the
    /// player's own terms, because a cycle that half-runs costs seeds and a growth cycle.</summary>
    internal string? PreflightError(PatchGroup patch, ReplantPlan plan)
    {
        if (EstateSensor.Current() is not { } estate)
            return "not at an estate";
        if (!patch.InReach)
            return $"walk closer to patch {patch.Ordinal + 1} ({patch.Distance:F1}y away)";
        if (plan.Seeds.Count == 0)
            return "nothing planned: no recorded species here to replant - stand by the patch a moment, or tend it once";
        if (PatchRead(estate, patch, out var readings) is { } unread)
            return unread;

        var toHarvest = 0;
        foreach (var (slot, _) in plan.Seeds.OrderBy(kv => kv.Key))
        {
            var bedObject = patch.Beds.FirstOrDefault(b => b.Gimmick.BedIndex == slot);
            if (bedObject.Object is null || !bedObject.InReach)
                return $"bed {slot + 1} isn't in reach";

            var reading = readings.FirstOrDefault(r => r.Slot == slot);
            if (reading is null)
                return $"bed {slot + 1} isn't in the map read - stand still for a moment";

            // Half-cycled guard: a bed part-way through a growth is not something to
            // harvest or plant over, and a previous abort leaves exactly that behind.
            if (reading.Occupied && reading.Stage < 4)
                return $"bed {slot + 1} is still growing (stage {reading.Stage}) - a cycle wants ripe or empty beds";
            if (reading.Occupied)
                toHarvest++;
        }

        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return "inventory unavailable";

        var free = inventory->GetEmptySlotsInBag();
        if (free < toHarvest)
            return $"need {toHarvest} free bag slots for yields, have {free}";

        if (plan.SoilItemId == 0)
            return "no soil chosen";

        var soilName = Plugin.Tables.SoilByItemId(plan.SoilItemId)?.Name ?? "soil";
        var soil = inventory->GetInventoryItemCount(plan.SoilItemId);
        if (soil < plan.Seeds.Count)
            return $"need {plan.Seeds.Count}x {soilName}, have {soil}";

        foreach (var group in plan.Seeds.GroupBy(kv => kv.Value))
        {
            var have = inventory->GetInventoryItemCount(group.Key);
            var name = Plugin.Tables.CropBySeedId(group.Key)?.SeedName ?? $"seed {group.Key}";
            if (have < group.Count())
                return $"need {group.Count()}x {name}, have {have}";
        }

        return null;
    }

    /// <summary>Pre-flight for sowing a single empty bed (the Plant pop-up on the Garden tab):
    /// bed in reach, map read does not show it occupied (if bound), and chosen soil/seed in bag
    /// (0 = player picks at the game's menu). Fail-closed: null means go.</summary>
    internal string? PlantPreflightError(PatchGroup patch, int slot, uint soilItemId, uint seedItemId)
    {
        if (EstateSensor.Current() is not { } estate)
            return "not at an estate";
        if (!patch.InReach)
            return $"walk closer to patch {patch.Ordinal + 1} ({patch.Distance:F1}y away)";

        var bedObject = patch.Beds.FirstOrDefault(b => b.Gimmick.BedIndex == slot);
        if (bedObject.Object is null || !bedObject.InReach)
            return $"bed {slot + 1} isn't in reach";

        if (Plugin.Garden.Census.BoundKey(estate, patch.Ordinal) is { } mapKey
            && mapWatcher.LastOutdoor.TryGetValue(mapKey, out var readings)
            && readings.FirstOrDefault(r => r.Slot == slot) is { Occupied: true })
            return $"bed {slot + 1} already has a plant in it";

        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return "inventory unavailable";

        if (soilItemId != 0 && inventory->GetInventoryItemCount(soilItemId) < 1)
        {
            var soilName = Plugin.Tables.SoilByItemId(soilItemId)?.Name ?? PlantFlow.ItemName(soilItemId);
            return $"need 1x {(soilName.Length > 0 ? soilName : "soil")}, have 0";
        }

        if (seedItemId != 0 && inventory->GetInventoryItemCount(seedItemId) < 1)
        {
            var seedName = Plugin.Tables.CropBySeedId(seedItemId)?.SeedName ?? PlantFlow.ItemName(seedItemId);
            return $"need 1x {(seedName.Length > 0 ? seedName : $"seed {seedItemId}")}, have 0";
        }

        return null;
    }

    /// <summary>Sow one empty bed (the Plant pop-up on the Garden tab). 0 for soil or seed means
    /// the player picks at the game's menu; the chain verifies the sow prompt before answering Yes.</summary>
    internal string? PlantOne(PatchGroup patch, int slot, uint soilItemId, uint seedItemId)
    {
        mapWatcher.SightNow();

        if (PlantPreflightError(patch, slot, soilItemId, seedItemId) is { } refusal)
        {
            LastOutcome = $"refused: {refusal}";
            return refusal;
        }

        var estate = EstateSensor.Current()!;
        var bedObject = patch.Beds.First(b => b.Gimmick.BedIndex == slot);
        var label = $"bed {slot + 1}";
        if (!BeginRun(1, $"planting {label}..."))
            return LastOutcome;

        TaskManager.DelayNext(ApplyJitter(Plugin.Configuration.TendPaceMS));
        EnqueueGate(bedObject, slot, label);
        TaskManager.Enqueue(() => Interact(bedObject.Object), $"interact-p {slot}");
        TaskManager.Enqueue(AdvanceToMenu, $"advance-p {slot}");
        TaskManager.Enqueue(() => SelectPlant(label, soilItemId, seedItemId), $"plant {slot}");
        TaskManager.Enqueue(() => AwaitSow(label, soilItemId, seedItemId), HumanStepLimitMS, $"sow {slot}");

        _settleUntil = DateTime.MinValue;
        TaskManager.Enqueue(() =>
            Plugin.Garden.Census.BoundKey(estate, patch.Ordinal) is { } key
                ? AwaitMapSettle(key, [slot])
                : true,
            SettleStepLimitMS, "settle");

        TaskManager.Enqueue(() =>
        {
            LastOutcome = $"done: {label} planted";
            foreach (var line in Report)
                Plugin.Log.Information($"[CycleChain] report: {line}");
            return true;
        }, "report");
        return null;
    }

    /// <summary>The one-bed harvest's pre-flight (rethink slice 5): the cycle's own checks for a
    /// harvest, and a harvest only - the bed in reach, the map read naming it ripe, a free bag
    /// slot for the yield. Fail-closed: null means go.</summary>
    internal string? HarvestPreflightError(PatchGroup patch, int slot)
    {
        if (EstateSensor.Current() is not { } estate)
            return "not at an estate";
        if (!patch.InReach)
            return $"walk closer to patch {patch.Ordinal + 1} ({patch.Distance:F1}y away)";
        if (PatchRead(estate, patch, out var readings) is { } unread)
            return unread;

        var bedObject = patch.Beds.FirstOrDefault(b => b.Gimmick.BedIndex == slot);
        if (bedObject.Object is null || !bedObject.InReach)
            return $"bed {slot + 1} isn't in reach";
        if (readings.FirstOrDefault(r => r.Slot == slot) is not { } reading)
            return $"bed {slot + 1} isn't in the map read - stand still for a moment";
        if (!reading.Occupied || reading.Stage != GardenStage.Ripe)
            return $"bed {slot + 1} isn't ripe on the map (stage {reading.Stage})";

        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return "inventory unavailable";
        var free = inventory->GetEmptySlotsInBag();
        return free < 1 ? $"need 1 free bag slots for yields, have {free}" : null;
    }

    /// <summary>The patch's binding and its live map read, which both pre-flights need: the refusal,
    /// or null with <paramref name="readings"/> set.</summary>
    private string? PatchRead(EstateKey estate, PatchGroup patch, out IReadOnlyList<BedReading> readings)
    {
        readings = [];
        if (Plugin.Garden.Census.BoundKey(estate, patch.Ordinal) is not { } mapKey)
            return $"patch {patch.Ordinal + 1} isn't bound yet - tend it once so the ledger knows which patch this is";
        if (!mapWatcher.LastOutdoor.TryGetValue(mapKey, out var read))
            return "no map read for this patch yet - stand still for a moment";
        readings = read;
        return null;
    }

    /// <summary>Harvest one bed and sow nothing (rethink slice 5, the here card's bed menu): the
    /// cycle's own harvest steps for that bed - its gate, <see cref="Interact"/>,
    /// <see cref="AdvanceToMenu"/>, <see cref="SelectHarvest"/>, <see cref="AwaitHarvest"/> - and
    /// none of its sowing. No settle poll: the harvest receipt empties the record, and the gardening
    /// line's own re-read refreshes the map.</summary>
    internal string? HarvestOne(PatchGroup patch, int slot)
    {
        mapWatcher.SightNow();

        if (HarvestPreflightError(patch, slot) is { } refusal)
        {
            LastOutcome = $"refused: {refusal}";
            return refusal;
        }

        var bedObject = patch.Beds.First(b => b.Gimmick.BedIndex == slot);
        var label = $"bed {slot + 1}";
        if (!BeginRun(1, $"harvesting {label}..."))
            return LastOutcome;

        TaskManager.DelayNext(ApplyJitter(Plugin.Configuration.TendPaceMS));
        EnqueueGate(bedObject, slot, label);
        EnqueueHarvest(bedObject, slot, label);
        TaskManager.Enqueue(() =>
        {
            LastOutcome = $"done: {label} harvested";
            foreach (var line in Report)
                Plugin.Log.Information($"[CycleChain] report: {line}");
            return true;
        }, "report");
        return null;
    }

    /// <summary>A bed's gate: the one place a user stop may land, between beds, never between a
    /// bed's harvest and its replant. The gimmick banks when the gate RUNS (the PotChain key
    /// lesson): the acted object's own patch id rides the receipt paths.</summary>
    private void EnqueueGate(BedObject bedObject, int slot, string label)
        => TaskManager.Enqueue(() =>
        {
            _currentBed = bedObject.Gimmick;
            return CheckStop(label);
        }, $"gate {slot}");

    /// <summary>A bed's harvest: open it, through the status Talk, select Harvest, wait for the yield line.</summary>
    private void EnqueueHarvest(BedObject bedObject, int slot, string label)
    {
        TaskManager.Enqueue(() => Interact(bedObject.Object), $"interact-h {slot}");
        TaskManager.Enqueue(AdvanceToMenu, $"advance-h {slot}");
        TaskManager.Enqueue(() => SelectHarvest(label), $"harvest {slot}");
        TaskManager.Enqueue(AwaitHarvest, HarvestWaitMS, $"yield {slot}");
    }

    // ---------------------------------------------------------------- the run

    internal void Run(PatchGroup patch, ReplantPlan plan)
    {
        // The freshest possible read: pre-flight decides which beds get harvested, and a
        // stale stage would build the wrong queue.
        mapWatcher.SightNow();

        if (PreflightError(patch, plan) is { } refusal)
        {
            LastOutcome = $"refused: {refusal}";
            return;
        }

        var estate = EstateSensor.Current()!;
        var mapKey = Plugin.Garden.Census.BoundKey(estate, patch.Ordinal)!.Value;
        var readings = mapWatcher.LastOutdoor[mapKey];

        var beds = plan.Seeds
            .OrderBy(kv => kv.Key)
            .Select(kv => (
                Slot: kv.Key,
                SeedId: kv.Value,
                Object: patch.Beds.First(b => b.Gimmick.BedIndex == kv.Key),
                Ripe: readings.FirstOrDefault(r => r.Slot == kv.Key) is { Occupied: true }))
            .ToList();

        // Units are report-worthy completions, not beds: a ripe bed yields a harvest line
        // and a plant line, an empty one only a plant line.
        var units = beds.Count(b => b.Ripe) + beds.Count
            + (plan.AnchorTendRound ? beds.Count : 0);
        if (!BeginRun(units, $"cycling {beds.Count} beds..."))
            return;

        for (var i = 0; i < beds.Count; i++)
        {
            var (slot, seedId, bedObject, ripe) = beds[i];
            var label = $"bed {slot + 1}";

            TaskManager.DelayNext(i == 0
                ? ApplyJitter(Plugin.Configuration.TendPaceMS)
                : ApplyJitter(Plugin.Configuration.PostTendDelayMS, Plugin.Configuration.PostTendJitterMS));

            EnqueueGate(bedObject, slot, label);
            if (ripe)
                EnqueueHarvest(bedObject, slot, label);

            TaskManager.Enqueue(() => Interact(bedObject.Object), $"interact-p {slot}");
            TaskManager.Enqueue(AdvanceToMenu, $"advance-p {slot}");
            TaskManager.Enqueue(() => SelectPlant(label, plan.SoilItemId, seedId), $"plant {slot}");
            TaskManager.Enqueue(
                () => AwaitSow(label, plan.SoilItemId, seedId), HumanStepLimitMS, $"sow {slot}");
        }

        if (plan.AnchorTendRound)
        {
            foreach (var (slot, _, bedObject, _) in beds)
            {
                TaskManager.DelayNext(
                    ApplyJitter(Plugin.Configuration.PostTendDelayMS, Plugin.Configuration.PostTendJitterMS));
                TaskManager.Enqueue(() =>
                {
                    _currentBed = bedObject.Gimmick;
                    return CheckStop($"anchor tend, bed {slot + 1}");
                }, $"gate-t {slot}");
                TaskManager.Enqueue(() => Interact(bedObject.Object), $"interact-t {slot}");
                TaskManager.Enqueue(AdvanceToMenu, $"advance-t {slot}");
                TaskManager.Enqueue(SelectTend, $"tend {slot}");
                TaskManager.Enqueue(FinishDialogue, $"finish-t {slot}");
            }
        }

        // The last bed has nobody after it to refresh the map (Gardener's field report,
        // 08-16: bed 8 read empty on her screen until "something else" re-read - every
        // earlier bed gets refreshed by the next bed's work, the final one waits). Poll
        // the DISPLAY read until every cycled slot shows occupied, then let go: the
        // receipts landed at each sow's Yes and are already saved - this is only the
        // dashboard catching up with the ground.
        var slots = beds.Select(b => b.Slot).ToList();
        _settleUntil = DateTime.MinValue;
        TaskManager.Enqueue(() => AwaitMapSettle(mapKey, slots), SettleStepLimitMS, "settle");

        var total = beds.Count;
        TaskManager.Enqueue(() =>
        {
            LastOutcome = $"done: {total} beds cycled";
            foreach (var line in Report)
                Plugin.Log.Information($"[CycleChain] report: {line}");
            return true;
        }, "report");
    }

    private bool? AwaitMapSettle(int mapKey, IReadOnlyList<int> slots)
    {
        if (_settleUntil == DateTime.MinValue)
            _settleUntil = DateTime.UtcNow.AddMilliseconds(SettleLimitMS);

        if (DateTime.UtcNow < _nextSettlePoll)
            return false;
        _nextSettlePoll = DateTime.UtcNow.AddMilliseconds(SettlePollMS);

        mapWatcher.RefreshDisplayOnly();
        var readings = mapWatcher.LastOutdoor.GetValueOrDefault(mapKey);
        var missing = slots
            .Where(s => readings?.FirstOrDefault(r => r.Slot == s) is not { Occupied: true })
            .ToList();
        if (missing.Count == 0)
            return true;

        if (DateTime.UtcNow <= _settleUntil)
            return false;

        // Honest stand-down, never a block: the rows heal on any later read.
        Note("map still shows bed(s) "
            + string.Join(", ", missing.Select(s => s + 1))
            + " empty - the display catches up on the next read");
        return true;
    }

    // ---------------------------------------------------------------- steps

    private bool? Interact(IGameObject bed)
    {
        if (!bed.IsValid())
        {
            RecordOutcome("(bed vanished): skipped");
            Abort("bed list went stale (zone change?)");
            return true;
        }

        var targets = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance();
        if (targets == null)
            return false;

        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)bed.Address;
        if (native == null)
            return false;

        _plant = "";
        _header = "";
        // A receipt never survives into the next step: an unfired one belongs to a
        // conversation that did not finish, and dropping it is the honest outcome. The
        // picker driver goes the same way - it belongs to one bed's picker.
        _pendingReceipt = null;
        _fill = null;
        _filledBy = "";

        targets->Target = native;
        targets->InteractWithObject(native, false);
        return true;
    }

    /// <summary>Clicks through the status Talk (which names the plant) until the menu is up.</summary>
    private bool? AdvanceToMenu()
    {
        if (PlantFlow.MenuReady(out _))
            return true;

        if (PaceReady() && PlantFlow.TalkReady(out var talk))
        {
            if (PlantFlow.TalkHeadline(talk) is { Length: > 0 } headline
                && !headline.Contains("flowerpot", StringComparison.OrdinalIgnoreCase))
                _plant = headline;
            PlantFlow.ClickTalk(talk);
            Acted();
        }

        return false;
    }

    private bool? SelectHarvest(string label)
    {
        if (!PaceReady() || !PlantFlow.MenuReady(out var menu))
            return false;

        _header = PlantFlow.MenuHeader(menu);
        if (!PlantFlow.SelectOption(menu, PlantFlow.HarvestOption))
        {
            RecordOutcome($"{_header}: no harvest on offer - stopped");
            Abort($"{label} offered no '{PlantFlow.HarvestOption}'");
            return true;
        }

        // Arm BEFORE the yield can possibly land: the obtain line is the completion
        // signal and a line that arrives between selection and arming would be missed.
        _armedAt = obtainWatch.Arm();
        // RULING 4: the pending opens HERE, at the commit - the harvest is selected and the
        // receipt does not run until the yield lands, which is the whole gap the line beats.
        receiptDesk.OpenAtAct(ReceiptVerb.Harvest, _header, _plant, _currentBed);
        Acted();
        return true;
    }

    /// <summary>The harvest's confirmation is the chat obtain line - there is no closing
    /// dialogue at all (capture F4). No line, no receipt: the ledger never hears about a
    /// yield nobody saw arrive.</summary>
    private bool? AwaitHarvest()
    {
        if (!obtainWatch.FiredSince(_armedAt))
            return false;

        RecordOutcome(receiptDesk.OnBedReceipt(ReceiptVerb.Harvest, _header, _plant, _currentBed)
            + $" (obtained {obtainWatch.ItemsSince(_armedAt)})");
        return true;
    }

    private bool? SelectPlant(string label, uint soilId, uint seedId)
    {
        if (!PaceReady() || !PlantFlow.MenuReady(out var menu))
            return false;

        _header = PlantFlow.MenuHeader(menu);
        if (!PlantFlow.SelectOption(menu, PlantFlow.PlantOption))
        {
            RecordOutcome($"{_header}: no '{PlantFlow.PlantOption}' on offer - stopped");
            Abort($"{label} offered no planting");
            return true;
        }

        _waitUntil = DateTime.UtcNow.AddMilliseconds(PlantFlow.HumanFillTimeoutMS);
        _waitAnnounced = false;
        _filledBy = "";
        _fill = new GardeningFill(soilId, seedId);
        Acted();
        return true;
    }

    /// <summary>The sow step. The driver fills the picker when it can and the player fills
    /// it when the driver cannot - either way this step ends at the same confirmation, read
    /// and checked the same way. The waiting line is only spoken once the fill has actually
    /// stood down, so the run log never asks for hands that were not needed.</summary>
    private bool? AwaitSow(string label, uint soilId, uint seedId)
    {
        if (PlantFlow.SowPromptReady(out var prompt))
            return ConfirmSow(label, prompt, soilId, seedId);

        // Waiting on the player is a safe stop point (08-16 stop-does-nothing finding).
        if (StopRequested)
        {
            RecordOutcome($"{label}: stopped while waiting - picker is yours");
            Abort("stopped by user during the wait");
            return true;
        }

        if (_fill is { } fill)
        {
            fill.Tick();
            if (fill.Filled)
            {
                _filledBy = fill.What;
                Note($"{label}: filled {fill.What}");
                _fill = null;
            }
            else if (fill.GaveUp is not null)
            {
                _fill = null;
            }
        }

        if (!_waitAnnounced && _fill is null && _filledBy.Length == 0 && PlantFlow.GardeningOpen())
        {
            _waitAnnounced = true;
            var seedName = Plugin.Tables.CropBySeedId(seedId)?.SeedName
                ?? (seedId != 0 ? PlantFlow.ItemName(seedId) : "your seed");
            if (seedName.Length == 0)
                seedName = $"seed {seedId}";
            var soilName = Plugin.Tables.SoilByItemId(soilId)?.Name
                ?? (soilId != 0 ? PlantFlow.ItemName(soilId) : "soil");
            if (soilName.Length == 0)
                soilName = "soil";
            Note($"{label}: fill {soilName} + {seedName}, then Confirm - waiting");
        }

        if (DateTime.UtcNow <= _waitUntil)
            return false;

        var seconds = PlantFlow.HumanFillTimeoutMS / 1000;
        RecordOutcome($"{label}: nothing planted - no confirm within {seconds}s");
        Abort($"no confirm within {seconds}s");
        return true;
    }

    /// <summary>The prompt is the only surface that names what is about to go in the
    /// ground. Match the plan and it gets a Yes; anything else gets a No, and the run stops
    /// at this bed boundary rather than spending the wrong seed.</summary>
    private bool ConfirmSow(string label, string prompt, uint soilId, uint seedId)
    {
        var expectedSoil = soilId == 0 ? null : Plugin.Tables.SoilByItemId(soilId)?.Name ?? PlantFlow.ItemName(soilId);
        if (expectedSoil is { Length: 0 })
            expectedSoil = null;
        var crop = seedId == 0 ? null : Plugin.Tables.CropBySeedId(seedId);
        var expectedSeed = crop?.SeedName ?? (seedId == 0 ? null : PlantFlow.ItemName(seedId));
        if (expectedSeed is { Length: 0 })
            expectedSeed = null;
        var check = SowPrompt.Check(prompt, expectedSoil, expectedSeed);

        if (!check.Ok)
        {
            PlantFlow.AnswerSow(false);
            RecordOutcome($"{label}: refused - {check.Reason}");
            Abort(check.Reason ?? "sow prompt did not match the plan");
            return true;
        }

        PlantFlow.AnswerSow(true);
        Acted();

        // Planting completes silently after Yes - the capture saw no further addon event -
        // so this IS the completion, not a fire we are receipting early.
        var plantName = crop?.Name ?? check.Parts!.Seed;
        // RULING 4: the Yes above is the commit, and this is the first line after it - the
        // refusal branch never reaches here, so no pending is opened for a sow we declined.
        // The soil rides it (v0.4.1): the question's own soil is the witness. The plan's id
        // stands in only when the check above actually compared it (the table knew its name).
        var soil = PlantFlow.SoilItemId(check.Parts!.Soil) ?? (expectedSoil is not null ? soilId : null);
        receiptDesk.OpenAtAct(ReceiptVerb.Plant, _header, plantName, _currentBed, soil);
        RecordOutcome(receiptDesk.OnBedReceipt(
            ReceiptVerb.Plant, _header, plantName, _currentBed, stageOverride: 1));
        return true;
    }

    private bool? SelectTend()
    {
        if (!PaceReady() || !PlantFlow.MenuReady(out var menu))
            return false;

        _header = PlantFlow.MenuHeader(menu);
        if (!PlantFlow.SelectOption(menu, PlantFlow.TendOption))
        {
            // Not fatal: a freshly sown bed that will not take water is odd, not broken.
            PlantFlow.SelectOption(menu, PlantFlow.QuitOption);
            RecordOutcome($"{_header}: no tend on offer - skipped");
            Acted();
            return true;
        }

        Acted();
        var plant = _plant;
        var header = _header;
        var acted = _currentBed;
        // RULING 4: the pending opens HERE, at the commit - the tend is selected and the game's
        // line can land before the held receipt runs at the end of the dialogue.
        receiptDesk.OpenAtAct(ReceiptVerb.Tend, header, plant, acted);
        _pendingReceipt = () => receiptDesk.OnBedReceipt(ReceiptVerb.Tend, header, plant, acted);
        return true;
    }

    /// <summary>Clicks through whatever dialogue follows; done when quiet. Quiet is the
    /// confirmation - the held receipt routes here, never at selection.</summary>
    private bool? FinishDialogue()
    {
        if (PlantFlow.TalkReady(out var talk))
        {
            if (PaceReady())
            {
                PlantFlow.ClickTalk(talk);
                Acted();
            }

            return false;
        }

        if (_pendingReceipt is { } receipt)
        {
            _pendingReceipt = null;
            RecordOutcome(receipt());
        }

        return true;
    }
}
