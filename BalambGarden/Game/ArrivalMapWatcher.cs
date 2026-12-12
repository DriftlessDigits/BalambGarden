using System;
using System.Collections.Generic;
using System.Linq;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;
using ECommons.DalamudServices;

namespace BalambGarden.Game;

/// <summary>
/// Watches arrivals, front-door flips, and live garden map reads for the estate underfoot:
/// owns the 5-second arrival settle (<see cref="ArrivalSettle"/>), arrival chat nudge, map
/// sightings, wire entity minting, rebase reporting, and display-only settle reads.
/// </summary>
internal sealed class ArrivalMapWatcher : IDisposable
{
    internal const string NotCoveredMessage = "not on your teleport list - Balamb doesn't track here";

    private readonly GardenService garden;
    private readonly Configuration configuration;
    private readonly DomainTables tables;
    private readonly Func<bool> anyChainDriving;
    private readonly Func<int, int, bool> awaitingSow;
    private readonly Action onNewEstateVisit;

    /// <summary>Whether the estate under our feet is game-granted (spec: the roster is the
    /// census scope). Refreshed with the tick; false anywhere unrostered, and every ledger
    /// write path checks it - Balamb can SEE a stranger's garden, it does not KEEP it.</summary>
    internal bool CoveredHere { get; private set; }

    internal IReadOnlyDictionary<int, IReadOnlyList<BedReading>> LastOutdoor { get; private set; }
        = new Dictionary<int, IReadOnlyList<BedReading>>();

    internal IReadOnlyDictionary<int, PotReading> LastIndoor { get; private set; }
        = new Dictionary<int, PotReading>();

    /// <summary>Single 5-second arrival settle (simplify ruling 7): checks at 1-5s after arrival
    /// or front-door flip, plus a ~3s post-chat re-read for hand-disposed containers.</summary>
    internal ArrivalSettle Settle { get; }

    private DateTime nextTickUtc = DateTime.MinValue;
    private EstateKey? announcedEstate;
    private bool announcedInside;
    private (RoomSide Side, DateTimeOffset At)? pendingArrival;
    private DateTime nextMintUtc = DateTime.MinValue;

    /// <summary>Corroboration state for the absent-pot verdict, reset whenever the estate
    /// underfoot changes. Kept as a field for scene-standup inspection.</summary>
    private EstateKey? potReadEstate;
    private HashSet<int>? priorPotKeys;
    private bool mapAnsweredThisVisit;

    /// <summary>Whether the indoor map has answered at the estate underfoot this visit -
    /// proof it is talking.</summary>
    internal bool MapAnsweredThisVisit => mapAnsweredThisVisit;

    /// <summary>The last census read of each side (never a display-only read): the arrival
    /// settle's before picture.</summary>
    private IReadOnlyDictionary<int, PotReading> lastCensusIndoor = new Dictionary<int, PotReading>();
    private IReadOnlyDictionary<int, IReadOnlyList<BedReading>> lastCensusOutdoor = new Dictionary<int, IReadOnlyList<BedReading>>();

    /// <summary>When the newest census read was taken: every record it touched carries this time.</summary>
    private DateTimeOffset? lastSightAt;

    internal ArrivalMapWatcher(
        GardenService garden,
        Configuration configuration,
        DomainTables tables,
        Func<bool> anyChainDriving,
        Func<int, int, bool> awaitingSow,
        Action onNewEstateVisit)
    {
        this.garden = garden;
        this.configuration = configuration;
        this.tables = tables;
        this.anyChainDriving = anyChainDriving;
        this.awaitingSow = awaitingSow;
        this.onNewEstateVisit = onNewEstateVisit;
        Settle = new ArrivalSettle(tables);
    }

    internal void Tick()
    {
        // Above the 2-second gate so 1-5s arrival checks and ~3s dispose reads land promptly.
        PollSettle();

        if (DateTime.UtcNow < nextTickUtc)
            return;
        nextTickUtc = DateTime.UtcNow.AddSeconds(2);

#if DEBUG
        // The access roster's last read, saved for readers outside the game (written only on a
        // change; debug builds only - it serves our tooling, not the player).
        if (RosterSensor.LastRead is { } roster)
            garden.SaveAccessRoster(roster.Roster, roster.ReadAt);
#endif

        var estate = EstateSensor.Current();
        if (estate is null)
        {
            // No ground under us is not "the last ground was fine": the flag gates every
            // write path, so it never holds an answer about somewhere we have left.
            announcedEstate = null;
            CoveredHere = false;
            pendingArrival = null;
            LeaveSettle(DateTimeOffset.UtcNow);
            return;
        }

        CoveredHere = RosterSensor.Current().Covers(estate);

        // Wire identity mints where the inputs live: here, standing at the estate.
        MintWireEntities(estate);

        // The inside/outside flip is its own sighting trigger - the two DataMaps are read by
        // different code paths and neither refreshes the other.
        var inside = EstateSensor.IsInside();
        if (announcedEstate == estate)
        {
            if (announcedInside != inside)
            {
                if (!TryCompleteArrivalRead(estate, inside, out var doorDelay))
                    return;
                announcedInside = inside;
                if (CoveredHere)
                    ArriveAt(new RoomSide(estate, inside), doorDelay);
            }
            return;
        }

        // First tick at a new estate: visit + sight + (maybe) the one chat line.
        if (!TryCompleteArrivalRead(estate, inside, out var firstAnswerDelay))
            return;

        announcedEstate = estate;
        announcedInside = inside;
        // A new visit drops any prior visit's unbound join evidence or held receipts.
        onNewEstateVisit();

        if (!CoveredHere)
            return;

        garden.Ledger.UpsertEstate(estate, DateTimeOffset.UtcNow);
        garden.Save();
        ArriveAt(new RoomSide(estate, inside), firstAnswerDelay);

        if (configuration.NudgeEnabled)
        {
            if (GardenBoard.ArrivalNudge(
                    estate, garden.Ledger.Estates, garden.Census.LedgerBeds,
                    RosterSensor.Current(), tables, DateTimeOffset.UtcNow,
                    configuration.NudgeLabel, StandingAt(estate), Settle.Holds) is { } line)
                Svc.Chat.Print(line);
        }
    }

    /// <summary>Drops arrival settle and any pending arrival tracking on territory change.</summary>
    internal void OnZoneLine()
    {
        pendingArrival = null;
        LeaveSettle(DateTimeOffset.UtcNow);
    }

    /// <summary>An own-hand gardening line that emits no receipt at a bed or pot: re-read the side
    /// underfoot ~3s later. Not while a chain drives, not where nothing is tracked.</summary>
    internal bool NoteGardenLine()
    {
        if (anyChainDriving() || !CoveredHere || EstateSensor.Current() is not { } estate)
            return false;
        Settle.NoteGardenLine(new RoomSide(estate, EstateSensor.IsInside()), DateTimeOffset.UtcNow);
        return true;
    }

    /// <summary>Refreshes the UI-facing map reads WITHOUT posting sightings.</summary>
    internal void RefreshDisplayOnly()
    {
        if (EstateSensor.Current() is null)
            return;
        if (EstateSensor.IsInside())
            LastIndoor = MapSensor.ReadIndoor();
        else
            LastOutdoor = MapSensor.ReadOutdoor();
    }

    /// <summary>Where the player stands, with the live map reads the garden board weighs there
    /// (null nowhere): the indoor read, the outdoor read, whether the room's map has answered this
    /// visit with its objects settled, and our own chain's sows the map has not shown yet.</summary>
    internal Standing? StandingAt(EstateKey? here) => here is { } at
        ? new Standing(at, EstateSensor.IsInside(), LastIndoor)
        {
            LiveOutdoor = LastOutdoor,
            MapAnswered = ObjectSensor.SawHousingObjects && mapAnsweredThisVisit,
            AwaitingSow = bed => !bed.IsPot && awaitingSow(bed.MapKey, bed.BedSlot),
        }
        : null;

    /// <param name="reconcileAbsent">False for a settle re-read: it neither runs the vanished-pot
    /// verdict nor becomes the prior read that verdict corroborates against.</param>
    /// <param name="guardWiltLag">True for background settle reads so a pot watered within
    /// <see cref="CensusEngine.PotWiltLag"/> is not re-stamped wilting from a lagging map flag.</param>
    internal void SightNow(bool reconcileAbsent = true, bool guardWiltLag = false)
    {
        lastSightAt = null;
        var estate = EstateSensor.Current();
        if (estate is null)
            return;

        if (potReadEstate != estate)
        {
            potReadEstate = estate;
            priorPotKeys = null;
            mapAnsweredThisVisit = false;
        }

        var now = DateTimeOffset.UtcNow;
        lastSightAt = now;
        var landed = 0;
        if (EstateSensor.IsInside())
        {
            LastIndoor = MapSensor.ReadIndoor();
            lastCensusIndoor = LastIndoor;

            var pruned = 0;
            if (CoveredHere && MapSensor.LastPhantomKeys.Count > 0)
            {
                pruned = garden.Census.PrunePhantomPots(estate, MapSensor.LastPhantomKeys);
                if (pruned > 0)
                    Plugin.Log.Information(
                        $"[Census] pot-gate pruned {pruned} phantom pot row(s) at {estate.DisplayLabel()}");
            }

            var changes = new List<SightingChange>();
            var rebases = new List<RebaseEvent>();
            foreach (var (key, pot) in LastIndoor)
            {
                landed += garden.Census.OnMapSighting(estate, key,
                    [new BedReading(0, pot.SpeciesIndex, pot.Stage, pot.Extra, pot.Occupied) { Wilt = pot.Wilt }], now,
                    isPot: true, mayRecord: CoveredHere, changes: changes, rebases: rebases,
                    guardWiltLag: guardWiltLag);
            }
            if (MintSightingReceipts(estate, isPot: true, changes, now) > 0)
                garden.SaveReceipts();

            if (LastIndoor.Count > 0)
                mapAnsweredThisVisit = true;
            if (reconcileAbsent && CoveredHere && ObjectSensor.SawHousingObjects && mapAnsweredThisVisit
                && priorPotKeys is not null)
            {
                var present = LastIndoor.Keys.Union(priorPotKeys).ToList();
                var emptied = garden.Census.ReconcileAbsentPots(estate, present, now, rebases);
                if (emptied > 0)
                    Plugin.Log.Information(
                        $"[Census] {emptied} pot(s) read absent (harvested?) - contents cleared at {estate.DisplayLabel()}");
                landed += emptied;
            }
            if (reconcileAbsent && ObjectSensor.SawHousingObjects)
                priorPotKeys = LastIndoor.Keys.ToHashSet();

            if (CoveredHere && (landed > 0 || pruned > 0))
                garden.Save();
            ReportRebases(rebases);
        }
        else
        {
            LastOutdoor = MapSensor.ReadOutdoor();
            lastCensusOutdoor = LastOutdoor;
            var changes = new List<SightingChange>();
            var rebases = new List<RebaseEvent>();
            foreach (var (key, beds) in LastOutdoor)
                landed += garden.Census.OnMapSighting(estate, key, beds, now,
                    mayRecord: CoveredHere, changes: changes, rebases: rebases,
                    awaitingSowSlot: slot => awaitingSow(key, slot));
            if (MintSightingReceipts(estate, isPot: false, changes, now) > 0)
                garden.SaveReceipts();
            if (CoveredHere && landed > 0)
                garden.Save();
            ReportRebases(rebases);
        }
    }

    /// <summary>Every planting reset, after its save (ruled 2026-10-14: rebase is reasoned and
    /// logged).</summary>
    internal void ReportRebases(IEnumerable<RebaseEvent> rebases)
    {
        foreach (var ev in rebases)
        {
            var bed = ev.Bed;
            var where = bed.IsPot
                ? $"pot (key {bed.MapKey})"
                : $"patch {bed.PatchOrdinal + 1} bed {bed.BedSlot + 1}";
            var line = $"[Census] planting reset {where} at {bed.Estate.DisplayLabel()}: {ev.Reason}"
                       + $" cut={ev.Cut:u} by={ev.By?.Slug ?? "-"}"
                       + (ev.RemovedAnything ? "" : " (nothing to remove)");
            if (ev.RemovedAnything || ev.Reason == RebaseReason.HarvestWitnessed)
                Plugin.Log.Information(line);
            else
                Plugin.Log.Debug(line);
            if (configuration.TrailEnabled)
                garden.Trail.Append(ev);
        }
    }

    /// <summary>FALLBACK ONLY (ruled 2026-08-23): nearest patch object for the ordinal from the
    /// object sensor sweep; 0 when none seen.</summary>
    internal ushort NearestPatchId(int patchOrdinal)
        => ObjectSensor.Patches()
            .Where(p => p.Ordinal == patchOrdinal)
            .OrderBy(p => p.Distance)
            .Select(p => p.PatchId)
            .FirstOrDefault();

    public void Dispose()
    {
        pendingArrival = null;
        Settle.Leave();
    }

    private void LeaveSettle(DateTimeOffset at)
    {
        if (Settle.Leave(at) is { } summary)
            Plugin.Log.Information($"[Census] {summary}");
    }

    private IEnumerable<ClaimedBed> OnSide(RoomSide side)
        => garden.Ledger.Beds.Where(b => b.Estate == side.Estate && b.IsPot == side.Inside);

    private static RoomSide? CurrentSide()
        => EstateSensor.Current() is { } estate ? new RoomSide(estate, EstateSensor.IsInside()) : null;

    private void ArriveAt(RoomSide side, TimeSpan firstAnswerDelay)
    {
        var at = lastSightAt ?? DateTimeOffset.UtcNow;
        Settle.Arrived(
            side,
            OnSide(side),
            at,
            indoor: side.Inside ? lastCensusIndoor : null,
            outdoor: side.Inside ? null : lastCensusOutdoor,
            firstAnsweredAfter: firstAnswerDelay);
    }

    private bool TryCompleteArrivalRead(EstateKey estate, bool inside, out TimeSpan firstAnswerDelay)
    {
        var target = new RoomSide(estate, inside);
        LeaveSettle(DateTimeOffset.UtcNow);
        if (pendingArrival?.Side != target)
            pendingArrival = (target, DateTimeOffset.UtcNow);
        SightNow();
        if ((inside ? LastIndoor.Count : LastOutdoor.Count) == 0
            && garden.Ledger.Beds.Any(b => b.Estate == estate && b.IsPot == inside && !b.IsRetired))
        {
            nextTickUtc = DateTime.UtcNow.AddSeconds(1);
            firstAnswerDelay = default;
            return false;
        }
        firstAnswerDelay = (lastSightAt ?? DateTimeOffset.UtcNow) - pendingArrival.Value.At;
        pendingArrival = null;
        return true;
    }

    private void PollSettle()
    {
        if (!Settle.Active && !Settle.HasPendingDispose)
            return;

        var here = CurrentSide();
        var now = DateTimeOffset.UtcNow;

        if (Settle.Active && (here is null || here != Settle.Side))
            LeaveSettle(now);

        if (Settle.Due(here, now))
        {
            SightNow(reconcileAbsent: false, guardWiltLag: true);
            if (CurrentSide() is not { } side || side != here)
            {
                LeaveSettle(DateTimeOffset.UtcNow);
                return;
            }
            var outcome = Settle.Check(
                side,
                OnSide(side),
                lastSightAt ?? now,
                indoor: side.Inside ? lastCensusIndoor : null,
                outdoor: side.Inside ? null : lastCensusOutdoor);
            foreach (var line in outcome.ChangeLogs)
                Plugin.Log.Information($"[Census] {line}");
            if (outcome.SummaryLog is { } summary)
                Plugin.Log.Information($"[Census] {summary}");
        }

        if (Settle.DueDispose(here, now))
        {
            var indoor = lastCensusIndoor;
            var outdoor = lastCensusOutdoor;
            SightNow(reconcileAbsent: false, guardWiltLag: true);
            Settle.ConsumeDispose();
            var side = here!;
            var changes = side.Inside
                ? ArrivalSettle.Changes(indoor, lastCensusIndoor)
                : ArrivalSettle.Changes(outdoor, lastCensusOutdoor);
            if (changes.Count > 0)
                Plugin.Log.Information($"[Census] dispose re-read at {side.Estate.DisplayLabel()}: {string.Join("; ", changes)}");
            else
                Plugin.Log.Debug($"[Census] dispose re-read at {side.Estate.DisplayLabel()}: no change");
        }
    }

    private void MintWireEntities(EstateKey estate)
    {
        if (!CoveredHere || DateTime.UtcNow < nextMintUtc)
            return;
        nextMintUtc = DateTime.UtcNow.AddSeconds(10);

        var phrase = configuration.SyncPassphrase;
        if (phrase.Length == 0)
            return;

        var minted = WireIdentity.MintPending(
            garden.Ledger, estate, EstateSensor.IsInside(),
            HouseholdKeys.NamingKey(phrase), EstateSensor.CurrentHouseId(), NearestPatchId);
        if (minted == 0)
            return;

        var rebases = new List<RebaseEvent>();
        var landed = ForeignApply.RetryParked(
            garden.Ledger, DateTimeOffset.UtcNow, garden.History, garden.SaveHistory, rebases);
        garden.Save();
        ReportRebases(rebases);
        Plugin.Log.Information(
            $"[Sync] wire identity minted for {minted} row(s) at {estate.DisplayLabel()}"
            + (landed > 0 ? $" - {landed} parked household receipt(s) applied" : ""));
    }

    private int MintSightingReceipts(
        EstateKey estate, bool isPot, List<SightingChange> changes, DateTimeOffset now)
    {
        if (changes.Count == 0)
            return 0;

        var houseId = EstateSensor.CurrentHouseId();
        if (houseId == 0)
        {
            Plugin.Log.Debug("[Sync] sighted change with no house id - stays local-only");
            return 0;
        }

        var minted = 0;
        foreach (var change in changes)
        {
            var patchId = isPot ? (ushort)0 : NearestPatchId(change.Ordinal);
            if (!isPot && patchId == 0)
            {
                Plugin.Log.Debug(
                    $"[Sync] sighted change at patch {change.Ordinal + 1} with no gimmick in "
                    + "scan range - stays local-only");
                continue;
            }

            if (garden.TryAppendOwn(
                    change.Kind, SyncSource.Sighting, now, estate, isPot,
                    patchOrdinal: isPot ? 0 : change.Ordinal,
                    bedSlot: isPot ? 0 : change.Slot,
                    patchId: patchId,
                    potKey: isPot ? change.Ordinal : -1,
                    data: new SyncData(
                        Species: change.Species == 0 ? null : change.Species,
                        Stage: change.Stage),
                    houseId: houseId))
                minted++;
        }
        return minted;
    }
}
