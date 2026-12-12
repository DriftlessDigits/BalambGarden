using System;
using System.Collections.Generic;
using System.Linq;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;

namespace BalambGarden.Game;

/// <summary>
/// The two-phase receipt desk: owns open-at-act pendings, chat-line close matching,
/// timeout sweeps, unclaimed manual chat receipt delivery, join evidence / held unbound
/// receipts, and crop corroboration for manual bed/harvest acts.
/// </summary>
internal sealed class PendingReceiptDesk : IDisposable
{
    private readonly GardenService garden;
    private readonly Configuration configuration;
    private readonly DomainTables tables;
    private readonly ArrivalMapWatcher mapWatcher;
    private readonly SettleBuffer settleBuffer;
    private readonly SowQuestion sowQuestion;
    private readonly Action<string> noteOnActiveRun;

    private PendingReceipt? openPending;
    private ReceiptLifecycle.RecentClose? lastClose;

    /// <summary>Session-only join evidence: every (slot, species) a receipt has shown at
    /// an unbound patch. Dropped on arrival at a new estate and on a successful bind.</summary>
    private readonly Dictionary<(EstateKey Estate, int Ordinal), List<(int Slot, ushort Species)>>
        joinEvidence = [];

    /// <summary>Real receipts held until their unbound patch binds; replayed and dropped on bind
    /// or dropped on leaving for a new estate.</summary>
    private readonly Dictionary<(EstateKey Estate, int Ordinal), List<ReceiptEvent>>
        pendingReceipts = [];

    /// <summary>The most recent crop name chat resolved to a real species, and when.</summary>
    private ushort inspectedSpecies;
    private DateTimeOffset? inspectedAt;

    internal PendingReceiptDesk(
        GardenService garden,
        Configuration configuration,
        DomainTables tables,
        ArrivalMapWatcher mapWatcher,
        SettleBuffer settleBuffer,
        SowQuestion sowQuestion,
        Action<string> noteOnActiveRun)
    {
        this.garden = garden;
        this.configuration = configuration;
        this.tables = tables;
        this.mapWatcher = mapWatcher;
        this.settleBuffer = settleBuffer;
        this.sowQuestion = sowQuestion;
        this.noteOnActiveRun = noteOnActiveRun;
    }

    /// <summary>The kind of act currently waiting on its confirming line, or null when none is.</summary>
    internal SyncKind? OpenPendingKind => openPending?.Kind;

    internal void Tick() => SweepPending();

    internal void ClearJoinState()
    {
        joinEvidence.Clear();
        pendingReceipts.Clear();
    }

    internal void RememberInspectedCrop(ushort species, DateTimeOffset at)
    {
        inspectedSpecies = species;
        inspectedAt = at;
    }

    internal (bool Proceed, string Reason) CheckBedCorroboration(ushort knownSpecies, DateTimeOffset now)
        => FertilizeCorroboration.Check(inspectedSpecies, inspectedAt, knownSpecies, now);

    internal (bool Proceed, string Reason) CheckHarvestCorroboration(ushort itemSpecies, ushort containerSpecies)
        => HarvestCorroboration.Check(itemSpecies, containerSpecies);

    internal void OpenAtAct(
        ReceiptVerb verb, string bedHeader, string plantName, BedGimmick actBed, uint? soil = null)
    {
        if (ActGround(verb) is not { } estate)
            return;

        if (ReceiptParser.ParseBedHeader(bedHeader) is not { } parsed)
        {
            Plugin.Log.Debug(
                $"[Census] {verb} act on unparseable bed header '{bedHeader}' - no pending opened");
            return;
        }

        var read = PatchRead(estate, parsed.PatchOrdinal);
        var stage = read is not null && parsed.BedSlot < read.Count ? read[parsed.BedSlot].Stage : (byte)0;

        OpenPending(
            verb, estate, isPot: false,
            patchOrdinal: parsed.PatchOrdinal, bedSlot: parsed.BedSlot,
            patchId: ActPatchId(actBed, parsed.PatchOrdinal), potKey: -1,
            species: tables.SpeciesIndexByName(plantName) ?? 0, stage: stage,
            soil: verb == ReceiptVerb.Plant ? soil : null,
            patch: verb == ReceiptVerb.Plant ? PatchAtSow.From(read) : null);
    }

    internal void OpenAtAct(ReceiptVerb verb, int potKey, string plantName, uint? soil = null)
    {
        if (ActGround(verb) is not { } estate)
            return;

        var species = tables.SpeciesIndexByName(plantName) ?? 0;
        PotReading? sighted = mapWatcher.LastIndoor.TryGetValue(potKey, out var pot) ? pot : null;
        if (species == 0 && sighted is not null)
            species = sighted.SpeciesIndex;

        OpenPending(
            verb, estate, isPot: true,
            patchOrdinal: 0, bedSlot: 0, patchId: 0, potKey: potKey,
            species: species, stage: sighted?.Stage ?? (byte)0,
            soil: verb == ReceiptVerb.Plant ? soil : null);
    }

    /// <summary>Offers a classified chat line to the open act.</summary>
    internal bool TryCloseChain(
        ChatVerdict verdict, ushort itemSpecies = 0, SyncYield? yield = null,
        (int PatchOrdinal, int BedSlot)? lineBed = null)
    {
        if (openPending is not { } pending)
            return false;
        if (!ReceiptLifecycle.Matches(pending, verdict, DateTimeOffset.UtcNow, itemSpecies, lineBed))
            return false;

        openPending = null;
        if (yield is { } y)
            pending = pending with { Yields = [y] };
        lastClose = new ReceiptLifecycle.RecentClose(pending.Kind, pending.IsPot, DateTimeOffset.UtcNow);
        if (pending.Kind == SyncKind.Harvest && !pending.IsPot)
            settleBuffer.GatherHarvest(ReceiptLifecycle.DataOf(pending), d => AppendHistory(pending, SyncSource.Chain, d),
                $"patch {pending.PatchOrdinal + 1} bed {pending.BedSlot + 1}");
        else
            AppendHistory(pending, SyncSource.Chain);
        Plugin.Log.Information($"[Census] {pending.Kind} receipt confirmed by chat");
        return true;
    }

    internal string OnBedReceipt(
        ReceiptVerb verb, string bedHeader, string plantName, BedGimmick actBed,
        byte? stageOverride = null)
    {
        var estate = EstateSensor.Current();
        if (estate is null)
            return "no estate identity - not recorded";

        if (!mapWatcher.CoveredHere)
            return ArrivalMapWatcher.NotCoveredMessage;

        if (ReceiptParser.ParseBedHeader(bedHeader) is not { } parsed)
            return $"unparseable bed header '{bedHeader}' - not recorded";

        mapWatcher.SightNow();

        var species = tables.SpeciesIndexByName(plantName) ?? 0;
        if (species == 0 && plantName.Length > 0)
            Plugin.Log.Warning($"[Census] unknown plant name '{plantName}' - observing as unknown");

        var boundHere = false;
        if (garden.Census.BoundKey(estate, parsed.PatchOrdinal) is null && species != 0)
        {
            var evidenceKey = (estate, parsed.PatchOrdinal);
            if (!joinEvidence.TryGetValue(evidenceKey, out var evidence))
                joinEvidence[evidenceKey] = evidence = [];
            evidence.RemoveAll(c => c.Slot == parsed.BedSlot);
            evidence.Add((parsed.BedSlot, species));

            var candidates = JoinShortlist.Candidates(ShortlistPatchIds(), mapWatcher.LastOutdoor.Keys.ToList());
            var confirmed = JoinConfirm.Confirm(
                candidates, parsed.PatchOrdinal, evidence,
                key => mapWatcher.LastOutdoor.GetValueOrDefault(key));
            if (confirmed is not null)
            {
                for (var ordinal = 0; ordinal < confirmed.Count; ordinal++)
                    garden.Census.Bind(estate, ordinal, confirmed[ordinal]);
                Plugin.Log.Information(
                    $"[Census] receipt bound {estate.DisplayLabel()} on {evidence.Count} "
                    + $"constraint(s): keys {string.Join(",", confirmed)}");
                boundHere = true;
                ReplayHeldReceipts(estate);
                foreach (var stale in joinEvidence.Keys.Where(k => k.Estate == estate).ToList())
                    joinEvidence.Remove(stale);
            }
            else
            {
                Plugin.Log.Information(
                    $"[Census] no unique key for patch {parsed.PatchOrdinal + 1} yet - "
                    + $"{candidates.Count} candidate(s), {evidence.Count} constraint(s)");
            }
        }

        var stage = stageOverride
            ?? (garden.Census.BoundKey(estate, parsed.PatchOrdinal) is { } key
                && mapWatcher.LastOutdoor.TryGetValue(key, out var beds)
                && parsed.BedSlot < beds.Count
                ? beds[parsed.BedSlot].Stage : (byte)0);

        var actAt = ActInstant(verb, isPot: false);
        var receipt = new ReceiptEvent(
            estate, parsed.PatchOrdinal, parsed.BedSlot, verb, species, stage, actAt);

        if (verb == ReceiptVerb.Plant
            && garden.Census.BoundKey(estate, parsed.PatchOrdinal) is { } sownKey)
            settleBuffer.WatchChainSow(sownKey, parsed.BedSlot, actAt);

        if (!boundHere && garden.Census.BoundKey(estate, parsed.PatchOrdinal) is null)
        {
            var pendingKey = (estate, parsed.PatchOrdinal);
            if (!pendingReceipts.TryGetValue(pendingKey, out var held))
                pendingReceipts[pendingKey] = held = [];
            held.Add(receipt);
        }

        var outcome = Deliver(receipt, $"{bedHeader}: {DisplayPlant(plantName)}");

        MarkDelivered(
            verb, isPot: false, estate,
            patchOrdinal: parsed.PatchOrdinal, bedSlot: parsed.BedSlot,
            patchId: ActPatchId(actBed, parsed.PatchOrdinal), potKey: -1,
            species: species, stage: stage,
            patch: verb == ReceiptVerb.Plant ? PatchAtSow.From(PatchRead(estate, parsed.PatchOrdinal)) : null);

        return outcome;
    }

    internal string OnPotReceipt(
        ReceiptVerb verb, string plantName, int? potKey = null, string keySource = "map diff",
        uint? soil = null)
    {
        var estate = EstateSensor.Current();
        if (estate is null)
            return "no estate identity - not recorded";

        if (!mapWatcher.CoveredHere)
            return ArrivalMapWatcher.NotCoveredMessage;

        mapWatcher.SightNow();
        var species = tables.SpeciesIndexByName(plantName) ?? 0;

        int key;
        if (potKey is { } identified)
        {
            key = identified;
            if (species == 0)
                species = mapWatcher.LastIndoor.TryGetValue(key, out var sighted) ? sighted.SpeciesIndex : (ushort)0;
            Plugin.Log.Information(
                $"[Census] pot bound by {keySource}: key {key} at {estate.DisplayLabel()}");
        }
        else
        {
            if (species == 0)
                return $"pot plant '{plantName}' unknown - cannot bind, not recorded";
            if (PotBind.UniqueSpeciesKey(species, mapWatcher.LastIndoor) is not { } unique)
                return $"pot with {plantName} is ambiguous (several or none in map) - unbound";
            key = unique;
        }

        garden.Census.Bind(estate, key, key, isPot: true);
        var stage = mapWatcher.LastIndoor.TryGetValue(key, out var pot) ? pot.Stage : (byte)0;
        var receipt = new ReceiptEvent(
            estate, key, 0, verb, species, stage, ActInstant(verb, isPot: true), IsPot: true);
        var outcome = Deliver(receipt, $"pot (key {key}): {DisplayPlant(plantName)}");

        MarkDelivered(
            verb, isPot: true, estate,
            patchOrdinal: 0, bedSlot: 0, patchId: 0, potKey: key,
            species: species, stage: stage, soil: verb == ReceiptVerb.Plant ? soil : null);

        return outcome;
    }

    internal void OnChatReceipt(
        SyncKind kind, bool isPot, int potKey, int patchOrdinal, int bedSlot, ushort patchId,
        ushort knownSpecies = 0, IReadOnlyList<SyncYield>? yields = null,
        SettleBuffer.ParkedSow? parked = null)
    {
        var estate = parked?.Estate ?? EstateSensor.Current();
        if (estate is null)
        {
            Plugin.Log.Information($"[Census] chat {kind} with no estate identity - not recorded");
            return;
        }

        if (parked is null && !mapWatcher.CoveredHere)
        {
            Plugin.Log.Information($"[Census] chat {kind} here: {ArrivalMapWatcher.NotCoveredMessage}");
            return;
        }

        var mapHere = EstateSensor.Current() == estate;
        if (mapHere)
            mapWatcher.SightNow();

        ushort species = 0;
        byte stage = 0;
        IReadOnlyList<BedReading>? patchRead = null;
        if (!mapHere)
        {
            // Walked off before the map answered: the line is still a fact, species unknown.
        }
        else if (isPot)
        {
            if (mapWatcher.LastIndoor.TryGetValue(potKey, out var pot))
            {
                species = pot.SpeciesIndex;
                stage = pot.Stage;
            }
        }
        else if (garden.Census.BoundKey(estate, patchOrdinal) is { } key
                 && mapWatcher.LastOutdoor.TryGetValue(key, out var beds)
                 && bedSlot < beds.Count)
        {
            species = beds[bedSlot].SpeciesIndex;
            stage = beds[bedSlot].Stage;
            patchRead = beds;
        }

        if (species == 0)
            species = knownSpecies;

        var now = parked?.LineAt ?? DateTimeOffset.UtcNow;

        var receipt = new ReceiptEvent(
            estate,
            isPot ? potKey : patchOrdinal,
            isPot ? 0 : bedSlot,
            VerbFor(kind), species, stage, now, IsPot: isPot);

        if (configuration.TrailEnabled)
            garden.Trail.Append(receipt);

        var rebases = new List<RebaseEvent>();
        var bed = garden.Census.OnReceipt(receipt, rebases);
        garden.Save();
        mapWatcher.ReportRebases(rebases);

        uint? soil = null;
        IReadOnlyList<SyncPatchBed>? patch = null;
        if (kind == SyncKind.Plant)
        {
            soil = parked is not null ? parked.Soil : isPot ? sowQuestion.TakeSoil(now, "pot") : null;
            patch = isPot ? null : PatchAtSow.From(patchRead);
        }
        var data = new SyncData(Species: species == 0 ? null : species, Soil: soil, Yields: yields, Patch: patch);
        var houseId = parked?.HouseId ?? EstateSensor.CurrentHouseId();
        void Append(SyncData d)
        {
            if (garden.TryAppendOwn(
                    kind, SyncSource.Chat, now, estate, isPot,
                    patchOrdinal: patchOrdinal, bedSlot: bedSlot, patchId: patchId, potKey: potKey,
                    data: d, houseId: houseId))
                garden.SaveReceipts();
        }
        if (kind == SyncKind.Harvest && !isPot)
            settleBuffer.GatherHarvest(data, Append, $"patch {patchOrdinal + 1} bed {bedSlot + 1}");
        else
            Append(data);

        var where = isPot
            ? $"pot (key {potKey})"
            : $"patch {patchOrdinal + 1} bed {bedSlot + 1}";
        Plugin.Log.Information(
            $"[Census] {kind} receipted from chat: {where} at {estate.DisplayLabel()}"
            + $" - {(species == 0 ? "species unknown" : tables.SpeciesName(species))}"
            + (bed is null ? " (not claimed: patch not identified yet)" : ""));
    }

    internal string OnRipeSkip(string bedHeader, string plantName)
    {
        var estate = EstateSensor.Current();
        if (estate is null || ReceiptParser.ParseBedHeader(bedHeader) is not { } parsed)
            return $"{bedHeader}: skipped (ripe?) - not recorded";

        if (!mapWatcher.CoveredHere)
            return ArrivalMapWatcher.NotCoveredMessage;

        mapWatcher.SightNow();

        var species = tables.SpeciesIndexByName(plantName) ?? 0;
        var bed = garden.Census.LedgerBeds.FirstOrDefault(b =>
            b.Estate == estate && b.PatchOrdinal == parsed.PatchOrdinal
            && b.BedSlot == parsed.BedSlot && !b.IsPot);
        if (bed is null)
            return $"{bedHeader}: ripe - patch not identified yet (tend a growing bed here once and the whole patch joins)";

        bed.Sight(
            DateTimeOffset.UtcNow,
            species != 0 ? species : bed.Latest?.SpeciesIndex ?? 0,
            GardenStage.Ripe, ObservationSource.RipeSkip);
        garden.Save();
        return $"{bedHeader}: {DisplayPlant(plantName)} - ripe, skipped (recorded)";
    }

    public void Dispose()
    {
        openPending = null;
        lastClose = null;
        joinEvidence.Clear();
        pendingReceipts.Clear();
        inspectedSpecies = 0;
        inspectedAt = null;
    }

    private void ReplayHeldReceipts(EstateKey estate)
    {
        var held = pendingReceipts
            .Where(kv => kv.Key.Estate == estate)
            .SelectMany(kv => kv.Value)
            .OrderBy(r => r.At)
            .ToList();

        foreach (var stale in pendingReceipts.Keys.Where(k => k.Estate == estate).ToList())
            pendingReceipts.Remove(stale);

        if (held.Count == 0)
            return;

        var rebases = new List<RebaseEvent>();
        foreach (var receipt in held)
            garden.Census.OnReceipt(receipt, rebases);
        mapWatcher.ReportRebases(rebases);
        Plugin.Log.Information($"[Census] replayed {held.Count} held receipt(s) after bind");

        noteOnActiveRun(
            $"patch identified - {held.Count} earlier bed(s) now claimed "
            + "(the 'patch unbound' lines above were true when they printed)");
    }

    private static List<ushort> ShortlistPatchIds()
        => ObjectSensor.Patches()
            .GroupBy(p => p.Ordinal)
            .Select(g => g.OrderBy(p => p.Distance).First())
            .OrderBy(p => p.Ordinal)
            .Select(p => p.PatchId)
            .ToList();

    private static ReceiptVerb VerbFor(SyncKind kind) => kind switch
    {
        SyncKind.Fertilize => ReceiptVerb.Fertilize,
        SyncKind.Tend => ReceiptVerb.Tend,
        SyncKind.PotWater => ReceiptVerb.PotWater,
        SyncKind.Plant => ReceiptVerb.Plant,
        SyncKind.Harvest => ReceiptVerb.Harvest,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an action kind"),
    };

    private static SyncKind KindFor(ReceiptVerb verb) => verb switch
    {
        ReceiptVerb.Fertilize => SyncKind.Fertilize,
        ReceiptVerb.Tend => SyncKind.Tend,
        ReceiptVerb.PotWater => SyncKind.PotWater,
        ReceiptVerb.Plant => SyncKind.Plant,
        ReceiptVerb.Harvest => SyncKind.Harvest,
        _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "Not an action verb"),
    };

    private DateTimeOffset ActInstant(ReceiptVerb verb, bool isPot)
        => verb == ReceiptVerb.Plant && openPending is { Kind: SyncKind.Plant } p && p.IsPot == isPot
            ? p.OpenedAt
            : DateTimeOffset.UtcNow;

    private IReadOnlyList<BedReading>? PatchRead(EstateKey estate, int patchOrdinal)
        => garden.Census.BoundKey(estate, patchOrdinal) is { } key
           && mapWatcher.LastOutdoor.TryGetValue(key, out var beds) ? beds : null;

    private ushort ActPatchId(BedGimmick actBed, int patchOrdinal)
    {
        if (actBed.PatchOrdinal == patchOrdinal)
            return actBed.PatchId;

        Plugin.Log.Warning(
            $"[Census] BED IDENTITY MISMATCH: menu header says patch {patchOrdinal + 1}, the "
            + $"acted object's gimmick says patch {actBed.PatchOrdinal + 1} (id {actBed.PatchId})"
            + " - filed under the header, patch id from the nearest-object scan.");
        return mapWatcher.NearestPatchId(patchOrdinal);
    }

    private EstateKey? ActGround(ReceiptVerb verb)
    {
        var estate = EstateSensor.Current();
        if (estate is null)
        {
            Plugin.Log.Debug($"[Census] {verb} act with no estate identity - no pending opened");
            return null;
        }

        if (!mapWatcher.CoveredHere)
        {
            Plugin.Log.Debug($"[Census] {verb} act here: {ArrivalMapWatcher.NotCoveredMessage} - no pending opened");
            return null;
        }

        return estate;
    }

    private void OpenPending(
        ReceiptVerb verb, EstateKey estate, bool isPot,
        int patchOrdinal, int bedSlot, ushort patchId, int potKey, ushort species, byte stage,
        bool delivered = false, uint? soil = null, IReadOnlyList<SyncPatchBed>? patch = null)
    {
        if (openPending is { } stale)
        {
            openPending = null;
            Retire(stale,
                $"[Census] {stale.Kind} receipt never confirmed by chat before the next act - "
                + "recording as chain-unconfirmed");
        }

        openPending = new PendingReceipt(
            KindFor(verb), isPot, DateTimeOffset.UtcNow, estate,
            patchOrdinal, bedSlot, patchId, potKey, species, stage, delivered,
            HouseId: EstateSensor.CurrentHouseId(), Soil: soil, Patch: patch);
    }

    private void MarkDelivered(
        ReceiptVerb verb, bool isPot, EstateKey estate,
        int patchOrdinal, int bedSlot, ushort patchId, int potKey, ushort species, byte stage,
        IReadOnlyList<SyncPatchBed>? patch = null, uint? soil = null)
    {
        var kind = KindFor(verb);

        if (openPending is { } pending && pending.Kind == kind && pending.IsPot == isPot)
        {
            openPending = ReceiptLifecycle.WithSowDelivery(pending with
            {
                Delivered = true,
                Estate = estate,
                PatchOrdinal = patchOrdinal,
                BedSlot = bedSlot,
                PatchId = patchId,
                PotKey = potKey,
                Species = species,
                Stage = stage,
            }, patch, soil);
            return;
        }

        if (ReceiptLifecycle.DeliveryAlreadyClosed(kind, isPot, lastClose, DateTimeOffset.UtcNow))
        {
            Plugin.Log.Debug(
                $"[Census] {kind} delivery arrived after its own confirming line closed the act - "
                + "its row is already landing from that close, no second pending opened");
            return;
        }

        Plugin.Log.Debug(
            $"[Census] {kind} delivery with no pending open - opening late (identity was not "
            + "knowable at the act)");
        OpenPending(
            verb, estate, isPot, patchOrdinal, bedSlot, patchId, potKey, species, stage,
            delivered: true, soil: soil, patch: patch);
    }

    private void SweepPending()
    {
        if (openPending is not { } pending || !ReceiptLifecycle.Expired(pending, DateTimeOffset.UtcNow))
            return;

        openPending = null;
        Retire(pending,
            $"[Census] {pending.Kind} receipt timed out with no confirming chat line after "
            + $"{ReceiptLifecycle.CloseWindow.TotalSeconds:0}s - recording as chain-unconfirmed");
    }

    private void Retire(PendingReceipt pending, string warning)
    {
        if (ReceiptLifecycle.OnTimeout(pending) == ReceiptLifecycle.TimeoutOutcome.Cancel)
        {
            Plugin.Log.Information(
                $"[Census] {pending.Kind} pending cancelled - never delivered and no confirming "
                + "line (act presumed refused or failed)");
            return;
        }

        Plugin.Log.Warning(warning);
        AppendHistory(pending, SyncSource.ChainUnconfirmed);
    }

    private void AppendHistory(PendingReceipt pending, SyncSource source, SyncData? data = null)
    {
        if (garden.TryAppendOwn(
                pending.Kind, source, pending.OpenedAt, pending.Estate, pending.IsPot,
                patchOrdinal: pending.PatchOrdinal, bedSlot: pending.BedSlot,
                patchId: pending.PatchId, potKey: pending.PotKey,
                data: data ?? ReceiptLifecycle.DataOf(pending),
                houseId: pending.HouseId))
            garden.SaveReceipts();
    }

    private string Deliver(ReceiptEvent receipt, string label)
    {
        if (configuration.TrailEnabled)
            garden.Trail.Append(receipt);

        var rebases = new List<RebaseEvent>();
        var bed = garden.Census.OnReceipt(receipt, rebases);
        garden.Save();
        mapWatcher.ReportRebases(rebases);
        return bed is null
            ? $"{label} - done (not recorded: patch not identified yet)"
            : $"{label} - done";
    }

    private static string DisplayPlant(string plantName)
        => plantName.Length > 0 ? plantName : "?";
}
