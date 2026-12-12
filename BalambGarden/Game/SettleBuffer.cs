using System;
using System.Collections.Generic;
using System.Linq;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;

namespace BalambGarden.Game;

/// <summary>
/// Buffers post-act map settle waits and the cross-seed harvest listening window:
/// parked manual bed sows awaiting map species identification, chain sows settling on
/// the map (<see cref="SowSettle"/>), the 2s bed harvest seed-bag window
/// (<see cref="HarvestGather"/>), and unload flushing in <see cref="Dispose"/>.
/// </summary>
internal sealed class SettleBuffer : IDisposable
{
    /// <summary>A hand sow heard in chat, waiting for the map to name what was sown. The
    /// act's ground (estate, house, instant) and soil are banked AT the line so a sow is
    /// never lost to walking away while the map catches up.</summary>
    internal sealed record ParkedSow(
        EstateKey Estate, ulong HouseId, DateTimeOffset LineAt,
        int PatchOrdinal, int BedSlot, ushort PatchId, uint? Soil = null);

    private static readonly TimeSpan SowSpeciesWait = TimeSpan.FromSeconds(10);

    private readonly GardenService garden;
    private readonly ArrivalMapWatcher mapWatcher;
    private readonly SowQuestion sowQuestion;
    private readonly Action<ParkedSow> onSowLanded;

    private readonly List<ParkedSow> parkedSows = [];
    private readonly SowSettle sowSettle = new();
    private DateTime nextSowPollUtc = DateTime.MinValue;
    private (HarvestGather Gather, SyncData Data, Action<SyncData> Land, string Where)? gathering;

    internal SettleBuffer(
        GardenService garden,
        ArrivalMapWatcher mapWatcher,
        SowQuestion sowQuestion,
        Action<ParkedSow> onSowLanded)
    {
        this.garden = garden;
        this.mapWatcher = mapWatcher;
        this.sowQuestion = sowQuestion;
        this.onSowLanded = onSowLanded;
    }

    internal void Tick()
    {
        PollSowWaits();
        PollGather();
    }

    /// <summary>True while this bed's own chain sow has not shown on the map yet - the dashboard
    /// holds its "reads empty" question until it does.</summary>
    internal bool AwaitingSow(int mapKey, int bedSlot) => sowSettle.Waiting(mapKey, bedSlot);

    internal void WatchChainSow(int mapKey, int bedSlot, DateTimeOffset sownAt)
        => sowSettle.Watch(mapKey, bedSlot, sownAt);

    /// <summary>The manual bed sow (catalogued 2026-10-18). Identity is already decided - the
    /// line's own words and the previous-target agreed on the bed. Lands at once when the map
    /// already names the seed; otherwise parks and <see cref="PollSowWaits"/> retries.</summary>
    internal void OnSowLine(int patchOrdinal, int bedSlot, ushort patchId)
    {
        var estate = EstateSensor.Current();
        if (estate is null)
        {
            Plugin.Log.Information("[Census] chat Plant with no estate identity - not recorded");
            return;
        }
        if (!mapWatcher.CoveredHere)
        {
            Plugin.Log.Information($"[Census] chat Plant here: {ArrivalMapWatcher.NotCoveredMessage}");
            return;
        }

        var lineAt = DateTimeOffset.UtcNow;
        var sow = new ParkedSow(
            estate, EstateSensor.CurrentHouseId(), lineAt,
            patchOrdinal, bedSlot, patchId, Soil: sowQuestion.TakeSoil(lineAt, "bed"));
        mapWatcher.RefreshDisplayOnly();
        if (SownSpecies(sow) != 0)
        {
            LandSow(sow, waitedFor: null);
            return;
        }
        parkedSows.Add(sow);
        Plugin.Log.Debug(
            $"[Census] sow at patch {patchOrdinal + 1} bed {bedSlot + 1} parked - map has not named the seed yet");
    }

    internal void GatherHarvest(SyncData data, Action<SyncData> land, string where)
    {
        CloseGather(heard: true);
        gathering = (new HarvestGather(DateTimeOffset.UtcNow), data, land, where);
    }

    /// <summary>A seed-bag obtain line. True when a listening harvest took it.</summary>
    internal bool OfferSeed(uint seedItem, int qty)
    {
        if (gathering is not { } g || !g.Gather.Offer(seedItem, qty, DateTimeOffset.UtcNow))
            return false;
        Plugin.Log.Information($"[Census] cross seed on the {g.Where} harvest: {qty} x item {seedItem}");
        return true;
    }

    /// <summary>Plugin unload: nothing an act already earned may be lost to a reload. The
    /// listening harvest lands (heard only if its window had closed or a seed came), and every
    /// parked sow lands with whatever the map says now.</summary>
    public void Dispose()
    {
        CloseGather(heard: gathering is { } g && g.Gather.Due(DateTimeOffset.UtcNow));
        foreach (var sow in parkedSows.ToList())
        {
            parkedSows.Remove(sow);
            LandSow(sow, waitedFor: DateTimeOffset.UtcNow - sow.LineAt);
        }
    }

    private void PollSowWaits()
    {
        if ((parkedSows.Count == 0 && !sowSettle.Any) || DateTime.UtcNow < nextSowPollUtc)
            return;
        nextSowPollUtc = DateTime.UtcNow.AddMilliseconds(250);

        var here = EstateSensor.Current();
        var outside = here is not null && !EstateSensor.IsInside();
        if (outside)
            mapWatcher.RefreshDisplayOnly();

        var now = DateTimeOffset.UtcNow;
        foreach (var s in sowSettle.Settle(mapWatcher.LastOutdoor, now))
        {
            if (s.Shown)
                Plugin.Log.Debug(
                    $"[Census] chain sow at map key {s.MapKey} bed {s.Slot + 1}: the map showed it {s.After.TotalSeconds:0.00}s after the Yes");
            else
                Plugin.Log.Information(
                    $"[Census] chain sow at map key {s.MapKey} bed {s.Slot + 1}: the map had not shown it after {s.After.TotalSeconds:0.0}s - its row may read empty again");
        }

        foreach (var sow in parkedSows.ToList())
        {
            var answered = outside && here == sow.Estate && SownSpecies(sow) != 0;
            var expired = now - sow.LineAt >= SowSpeciesWait || here != sow.Estate;
            if (!answered && !expired)
                continue;
            parkedSows.Remove(sow);
            LandSow(sow, waitedFor: now - sow.LineAt);
        }
    }

    private ushort SownSpecies(ParkedSow sow)
        => garden.Census.BoundKey(sow.Estate, sow.PatchOrdinal) is { } key
           && mapWatcher.LastOutdoor.TryGetValue(key, out var beds) && sow.BedSlot < beds.Count
            ? beds[sow.BedSlot].SpeciesIndex
            : (ushort)0;

    private void LandSow(ParkedSow sow, TimeSpan? waitedFor)
    {
        var where = $"patch {sow.PatchOrdinal + 1} bed {sow.BedSlot + 1}";
        var known = EstateSensor.Current() == sow.Estate && !EstateSensor.IsInside() && SownSpecies(sow) != 0;
        if (!known)
            Plugin.Log.Warning(
                $"[Census] sow at {where}: the map never named the seed "
                + $"({(waitedFor is { } w ? $"after {w.TotalSeconds:0.0}s" : "at once")}) - planted-at "
                + "recorded, species left to the next sighting");
        else if (waitedFor is { } waited)
            Plugin.Log.Information(
                $"[Census] sow at {where}: map named the seed {waited.TotalSeconds:0.00}s after the line");
        onSowLanded(sow);
    }

    private void PollGather()
    {
        if (gathering is { } g && g.Gather.Due(DateTimeOffset.UtcNow))
            CloseGather(heard: true);
    }

    private void CloseGather(bool heard)
    {
        if (gathering is not { } g)
            return;
        gathering = null;
        var (qty, item) = g.Gather.Result(heard);
        Plugin.Log.Information(qty switch
        {
            null => $"[Census] {g.Where} harvest: seed not heard (listening cut short)",
            0 => $"[Census] {g.Where} harvest: no cross seed (window closed empty)",
            _ => $"[Census] {g.Where} harvest: cross seed {qty} x item {item}",
        });
        g.Land(g.Data with { SeedQty = qty, SeedItem = item });
    }
}
