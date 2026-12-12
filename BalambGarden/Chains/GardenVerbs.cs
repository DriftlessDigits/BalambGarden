using System;
using System.Collections.Generic;
using System.Linq;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Game;

namespace BalambGarden.Chains;

/// <summary>
/// Every verb a press starts, in one place: which chain runs, on what, and with which plan.
/// A screen draws a button and calls one method here; nothing here draws. A verb either
/// starts its chain and tells the run log (<see cref="Plugin.Launched"/>), or starts nothing
/// and hands back the refusal sentence for the screen to show beside the button that was
/// pressed - a refusal never starts a run, so it has no chain report to live in.
///
/// <para>The rules for what a button offers live here too. The sweep lists
/// (<see cref="SweepBeds"/>, <see cref="WaterablePots"/>): a button reads one to say what it
/// will claim, and the press acts on exactly that list, so the label and the run can never
/// disagree. The Replant ripe gates (<see cref="AnyRipeOnCard"/>,
/// <see cref="AnyRipePotOnCardInReach"/>): whether the button exists at all, from the board's
/// belief; the press re-reads the map before it plans.</para>
/// </summary>
internal sealed class GardenVerbs(Plugin plugin)
{
    internal const string NotCoveredRefusal = "Balamb doesn't act here - not on your teleport list";

    // ------------------------------------------------------------------ view, pre-flight, and storage helpers

    internal static string? PotPlantPreflightError(
        bool coveredHere, PotObject pot, bool hasPot, bool cyclePot, uint soilItemId, uint seedItemId)
    {
        if (!coveredHere)
            return NotCoveredRefusal;
        if (!hasPot)
            return "walk closer";
        if (!pot.InReach)
            return $"{pot.Distance:F1}y away - walk closer";
        if (cyclePot && BagInventory.FreeSlots() < 1)
            return "need 1 free bag slot for yield, have 0";
        if (soilItemId != 0 && BagInventory.Count(soilItemId) < 1)
            return $"need 1x {PlantFlow.ItemName(soilItemId)}, have 0";
        if (seedItemId != 0 && BagInventory.Count(seedItemId) < 1)
            return $"need 1x {Plugin.Tables.CropBySeedId(seedItemId)?.SeedName ?? PlantFlow.ItemName(seedItemId)}, have 0";
        return null;
    }

    internal static List<(uint ItemId, string Name, int Count)> PotSoilsInBag()
        => BagInventory.SoilsInBag();

    internal static List<(uint ItemId, string Name, int Count)> BedSoilsInBag(uint selectedSoilId)
        => Plugin.Tables.Soils
            .Select(s => (s.ItemId, s.Name, Count: BagInventory.Count(s.ItemId)))
            .Where(s => s.Count > 0 || s.ItemId == selectedSoilId)
            .ToList();

    internal static List<(uint ItemId, string Name, int Count)> PlantSeedsInBag(bool includeExtraSeeds, uint selectedSeedId)
    {
        var list = Plugin.Tables.Crops
            .OrderBy(c => c.SeedName)
            .Select(c => (ItemId: c.SeedId, Name: c.SeedName, Count: BagInventory.Count(c.SeedId)))
            .Where(s => s.Count > 0 || s.ItemId == selectedSeedId)
            .ToList();
        if (includeExtraSeeds)
            list.AddRange(BagInventory.ExtraSeedsInBag());
        return list;
    }

    internal static string SoilChoiceLabel(uint soilItemId, string manualOption)
    {
        if (soilItemId == 0)
            return manualOption;
        var chosenName = Plugin.Tables.SoilByItemId(soilItemId)?.Name ?? PlantFlow.ItemName(soilItemId);
        return $"{(chosenName.Length > 0 ? chosenName : $"soil {soilItemId}")} ({BagInventory.Count(soilItemId)} in bag)";
    }

    internal static string SeedChoiceLabel(uint seedItemId, string manualOption, bool includeBagCount = true)
    {
        if (seedItemId == 0)
            return manualOption;
        var chosenName = Plugin.Tables.CropBySeedId(seedItemId)?.SeedName ?? PlantFlow.ItemName(seedItemId);
        var label = chosenName.Length > 0 ? chosenName : $"seed {seedItemId}";
        return includeBagCount ? $"{label} ({BagInventory.Count(seedItemId)} in bag)" : label;
    }

    internal static string CycleSoilChoiceLabel(uint soilItemId)
        => Plugin.Tables.SoilByItemId(soilItemId)?.Name ?? "(none chosen)";

    internal static List<(uint ItemId, string Name, int Count)> CycleSoilsInBag(uint selectedSoilId)
        => BedSoilsInBag(selectedSoilId);

    internal static string CycleSeedChoiceLabel(uint seedItemId)
        => SeedChoiceLabel(seedItemId, "(leave empty)");

    internal static List<(uint ItemId, string Name, int Count)> CycleSeedsInBag(uint selectedSeedId)
        => PlantSeedsInBag(includeExtraSeeds: false, selectedSeedId);

    internal static void RetireContainer(ClaimedBed record)
    {
        Plugin.Garden.Census.Retire(record, DateTimeOffset.UtcNow);
        Plugin.Garden.Save();
    }

    internal static void RenameEstate(EstateKey key, string raw)
    {
        var trimmed = raw.Trim();
        var record = Plugin.Garden.Ledger.Estates.FirstOrDefault(e => e.Key == key);
        if (record is null)
            Plugin.Garden.Ledger.Estates.Add(new EstateRecord { Key = key, Nickname = trimmed });
        else
            record.Nickname = trimmed;
        Plugin.Garden.Save();
    }

    internal static List<ClaimedBed> RecordsAt(EstateKey estate)
        => Plugin.Garden.Census.LedgerBeds.Where(b => b.Estate == estate && !b.IsRetired).ToList();

    internal static HashSet<int> RetiredPotKeysAt(EstateKey estate)
        => Plugin.Garden.Census.LedgerBeds
            .Where(b => b.Estate == estate && b.IsPot && b.IsRetired)
            .Select(b => b.MapKey)
            .ToHashSet();

    internal static IReadOnlyList<int> PlannableSlots(EstateKey estate, int ordinal, PatchGroup? patch)
    {
        var slots = new SortedSet<int>();
        if (patch is not null)
        {
            foreach (var bed in patch.Beds)
                slots.Add(bed.Gimmick.BedIndex);
        }
        foreach (var bed in Plugin.Garden.Census.LedgerBeds)
        {
            if (bed.Estate == estate && !bed.IsPot && bed.PatchOrdinal == ordinal && !bed.IsRetired)
                slots.Add(bed.BedSlot);
        }
        if (slots.Count == 0)
        {
            for (var s = 0; s < GardenBoard.PatchSlots; s++)
                slots.Add(s);
        }
        return slots.ToList();
    }

    // ------------------------------------------------------------------ beds

    /// <summary>The beds of this patch a SWEEP should visit - <see cref="TendSweep"/> against
    /// the live map: confirmed ripe/empty beds are left out (the game refuses those tends;
    /// the pot Water All precedent, ruled onto beds 2026-08-28), and a bed the map has not
    /// answered for is INCLUDED - skipping on ignorance could leave a thirsty crop dry, so
    /// the game's own menu keeps the last word exactly as before the filter existed. A bed the
    /// game will not let us target is left out too (2026-11-07): interacting with it opens no
    /// dialogue, and the sweep would stall on it instead of moving on.</summary>
    internal List<BedObject> SweepBeds(EstateKey estate, PatchGroup patch)
    {
        IReadOnlyList<BedReading>? readings =
            Plugin.Garden.Census.BoundKey(estate, patch.Ordinal) is { } key
            && plugin.ArrivalMapWatcher.LastOutdoor.TryGetValue(key, out var read) ? read : null;

        return patch.Beds.Where(b =>
        {
            if (!b.Targetable)
                return false;
            var r = readings?.FirstOrDefault(x => x.Slot == b.Gimmick.BedIndex);
            return TendSweep.Include(r is not null, r?.Occupied ?? false, r?.Stage ?? 0);
        }).ToList();
    }

    /// <summary>A tend sweep (Tend All, Water Patch) over beds the caller already filtered
    /// through <see cref="SweepBeds"/>, where the count was claimed.</summary>
    internal void TendMany(List<BedObject> beds)
    {
        plugin.TendChain.TendMany(beds);
        plugin.Launched(plugin.TendChain);
    }

    /// <summary>A deliberate single press: never filtered.</summary>
    internal void TendOne(BedObject bed)
    {
        plugin.TendChain.TendOne(bed);
        plugin.Launched(plugin.TendChain);
    }

    /// <summary>The patch twin of the pot sweep, one press: same-as-harvested plan off
    /// the ledger, ripe-or-empty beds only (a bed mid-growth is left out, exactly as the
    /// pot sweep leaves unripe pots alone - never a refusal), topsoil from the bags under
    /// the same "the bag is the plan" rule. Everything else is the existing patch cycle:
    /// CycleChain's own pre-flight still guards the run, so a shortage refuses in the
    /// player's terms before the first click. Returns the refusal, or null when the run
    /// started.</summary>
    internal string? ReplantPatch(EstateKey estate, PatchGroup patch) => Replant(estate, patch, onlySlot: null);

    /// <summary>Replant one bed (rethink slice 5, the here card's bed menu): exactly the patch's
    /// Replant ripe narrowed to that bed - the same plan off the ledger, the same "the bag is the
    /// plan" soil rule, the cycle's own pre-flight, and <see cref="CycleChain.Run"/>'s harvest and
    /// sow steps for that one bed. Returns the refusal, or null when the run started.</summary>
    internal string? ReplantBed(EstateKey estate, PatchGroup patch, int slot) => Replant(estate, patch, slot);

    /// <summary>Harvest one bed and sow nothing (rethink slice 5): the cycle's own harvest steps
    /// (<see cref="CycleChain.HarvestOne"/>). Returns the refusal, or null when the run started.</summary>
    internal string? HarvestBed(PatchGroup patch, int slot)
    {
        if (plugin.CycleChain.HarvestOne(patch, slot) is { } refusal)
            return refusal;
        plugin.Launched(plugin.CycleChain);
        return null;
    }

    /// <summary>Sow one empty bed from the Plant pop-up. Returns the refusal, or null when the run started.</summary>
    internal string? PlantBed(PatchGroup patch, int slot, uint soilItemId, uint seedItemId)
    {
        if (plugin.CycleChain.PlantOne(patch, slot, soilItemId, seedItemId) is { } refusal)
            return refusal;
        plugin.Launched(plugin.CycleChain);
        return null;
    }

    /// <summary>Whether the here card offers a patch's Replant ripe: the board shows something in
    /// it ripe, seen or by the clock (the press reads the map first and the game has the last word).</summary>
    internal static bool AnyRipeOnCard(VisitCard card, int patchOrdinal)
        => card.Patches.Any(p => p.Ordinal == patchOrdinal && p.Cells.Any(c => c.Look == ContainerLook.Ripe));

    /// <summary>Whether the here card offers the pots' Replant ripe: a pot the board shows ripe is in reach.</summary>
    internal static bool AnyRipePotOnCardInReach(VisitCard card, List<PotObject> pots)
        => card.Patches.Where(p => p.IsPots).SelectMany(p => p.Cells).Any(c => c.Look == ContainerLook.Ripe
            && pots.FindIndex(p => p.MapKey == c.Position && p.InReach) >= 0);

    private string? Replant(EstateKey estate, PatchGroup patch, int? onlySlot)
    {
        // The freshest possible read: ripeness decides which beds are in, same as pots.
        plugin.ArrivalMapWatcher.SightNow();

        var plan = ReplantPlan.DefaultFor(estate, patch.Ordinal);
        if (onlySlot is { } only)
        {
            foreach (var slot in plan.Seeds.Keys.Where(s => s != only).ToList())
                plan.Seeds.Remove(slot);
        }
        if (Plugin.Garden.Census.BoundKey(estate, patch.Ordinal) is { } mapKey
            && plugin.ArrivalMapWatcher.LastOutdoor.TryGetValue(mapKey, out var readings))
        {
            foreach (var slot in plan.Seeds.Keys.ToList())
            {
                if (readings.FirstOrDefault(r => r.Slot == slot) is { Occupied: true, Stage: < 4 })
                    plan.Seeds.Remove(slot);
            }
        }

        // DefaultFor pre-fills FIRST topsoil found - right for a panel a human confirms,
        // not for a press nobody reviews. The one-press path holds the stricter rule.
        var soils = BedSoilsInBag(0);
        if (soils.Count == 0)
            return "no topsoil in bags - nothing to replant with";

        if (soils.Count > 1)
            return "more than one topsoil in bags ("
                + string.Join(", ", soils.Select(s => s.Name)) + ") - use Cycle... to pick one";

        plan.SoilItemId = soils[0].ItemId;
        if (plugin.CycleChain.PreflightError(patch, plan) is { } refusal)
            return refusal;

        plugin.CycleChain.Run(patch, plan);
        plugin.Launched(plugin.CycleChain);
        return null;
    }

    /// <summary>The patch cycle as the player set it up in the Cycle panel.</summary>
    internal void RunCycle(PatchGroup patch, ReplantPlan plan)
    {
        plugin.CycleChain.Run(patch, plan);
        plugin.Launched(plugin.CycleChain);
    }

    // ------------------------------------------------------------------ pots

    /// <summary>The pot Tend All's membership: every in-reach pot the live map says holds a
    /// plant that can still drink - ripe (stage 4) offers no Tend, so counting it would make the
    /// button claim waters it cannot pour (08-22 field report: "Water All (4 pots)" over 2 ripe
    /// cosmos). A dead plant (stage 5, "beyond hope") drinks nothing either, so the list is the
    /// stages below ripe (rethink slice 23). An unkeyed pot stays a per-row press - with no map key
    /// there is nothing honest to claim the water against, and a sweep should not queue guesses.</summary>
    internal List<PotObject> WaterablePots(List<PotObject> pots)
        => pots
            .Where(p => p.InReach && p.MapKey is { } key
                && plugin.ArrivalMapWatcher.LastIndoor.TryGetValue(key, out var reading)
                && reading.Occupied && reading.Stage < PotWiltRule.RipeStage)
            .ToList();

    /// <summary>Water All, over the list <see cref="WaterablePots"/> returned.</summary>
    internal void WaterPots(List<PotObject> pots)
    {
        plugin.PotChain.WaterMany(pots);
        plugin.Launched(plugin.PotChain);
    }

    internal void WaterPot(PotObject pot)
    {
        plugin.PotChain.Water(pot);
        plugin.Launched(plugin.PotChain);
    }

    internal void HarvestPot(PotObject pot)
    {
        plugin.PotChain.Harvest(pot);
        plugin.Launched(plugin.PotChain);
    }

    /// <summary>Plant one empty pot. 0 for soil or seed = "whatever I pick in game": the
    /// picker stays the player's and the chain only verifies.</summary>
    internal void PlantPot(PotObject pot, uint soilItemId, uint seedItemId)
    {
        plugin.PotChain.Plant(pot, soilItemId, seedItemId);
        plugin.Launched(plugin.PotChain);
    }

    /// <summary>Harvest one pot, then plant it with the soil and seed the player picked
    /// (0 = picked at the game's menu).</summary>
    internal void CyclePot(PotObject pot, uint soilItemId, uint seedItemId)
    {
        plugin.PotChain.Cycle(pot, soilItemId, seedItemId);
        plugin.Launched(plugin.PotChain);
    }

    /// <summary>Replant ripe, the pots: harvest + replant every ripe pot with what it already
    /// grows, one press. Returns the refusal (or the first skip when nothing could be planned),
    /// or null when the run started.</summary>
    internal string? ReplantPots(List<ClaimedBed> records)
    {
        // The freshest possible read: ripeness decides who is in the sweep, and a stale
        // stage would build the wrong queue (same rule as the patch cycle).
        plugin.ArrivalMapWatcher.SightNow();

        var pots = ObjectSensor.AllPots();
        var candidates = records
            .Where(r => r.IsPot && r.Latest?.Stage == 4)
            .Select(r =>
            {
                var found = pots.FindIndex(p => p.MapKey == r.MapKey);
                return new PotCycleCandidate(r.MapKey, r.Latest?.SpeciesIndex,
                    found >= 0 && pots[found].InReach);
            })
            .ToList();

        var plan = PlanPotCycles(candidates);
        if (plan.Refusal is { } refusal)
            return refusal;

        if (plan.Jobs.Count == 0)
            return plan.Skips.Count > 0 ? plan.Skips[0] : "nothing ripe to cycle";

        var jobs = plan.Jobs
            .Select(j => (Pot: pots[pots.FindIndex(p => p.MapKey == j.Key)], j.SeedId))
            .ToList();
        plugin.PotChain.CycleMany(jobs, plan.SoilItemId, plan.Skips);
        plugin.Launched(plugin.PotChain);
        return null;
    }

    /// <summary>One pot's one-click cycle-with-itself: the sweep's rules applied to a
    /// single candidate. Returns the reason it could not be derived (the screen opens the
    /// Cycle picker beside it - never a guess, never a dead click), or null when the run
    /// started.</summary>
    internal string? ReplantPot(ClaimedBed record, PotObject pot)
    {
        var plan = PlanPotCycles(
            [new PotCycleCandidate(record.MapKey, record.Latest?.SpeciesIndex, pot.InReach)]);

        if (plan.Jobs.Count == 1)
        {
            plugin.PotChain.Cycle(pot, plan.SoilItemId, plan.Jobs[0].SeedId);
            plugin.Launched(plugin.PotChain);
            return null;
        }

        return plan.Refusal
            ?? (plan.Skips.Count > 0 ? plan.Skips[0] : "could not derive a replant");
    }

    /// <summary>One planner call for sweep and single-pot Replant alike - same rules,
    /// same words, whichever button was pressed.</summary>
    private static PotCyclePlan PlanPotCycles(List<PotCycleCandidate> candidates)
    {
        var soils = BagInventory.SoilsInBag().Select(s => new BagSoil(s.ItemId, s.Name, s.Count)).ToList();
        return PotCyclePlanner.Plan(candidates, soils, new BagInventory(), BagInventory.FreeSlots(), Plugin.Tables);
    }
}
