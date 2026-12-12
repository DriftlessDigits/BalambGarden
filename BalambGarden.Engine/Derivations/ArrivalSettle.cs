using BalambGarden.Engine.Census;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;

namespace BalambGarden.Engine.Derivations;

/// <summary>Outcome of one arrival settle check.</summary>
public sealed record SettleOutcome(IReadOnlyList<string> ChangeLogs, string? SummaryLog)
{
    public static readonly SettleOutcome Empty = new([], null);
}

/// <summary>
/// Single 5-second arrival settle (simplify ruling 7): checks at 1, 2, 3, 4, and 5 seconds after
/// arrival at a covered estate or front-door flip, never blocked by chains or own acts. Holds any
/// container whose arrival read disagrees with its clock, releases each container as soon as a
/// read agrees or at 5s, drops immediately on leaving the estate/side, and emits timing logs per
/// change and per arrival. Also owns the minimal ~3s post-chat re-read for hand-disposed
/// containers that emit no receipt.
/// </summary>
public sealed class ArrivalSettle(DomainTables tables)
{
    public static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DisposeDelay = TimeSpan.FromSeconds(3);

    private readonly record struct BedId(EstateKey Estate, bool IsPot, int Key, int Patch, int Slot);
    private readonly record struct Snapshot(bool Occupied, ushort Species, byte Stage, bool Wilting);

    private readonly HashSet<BedId> holds = [];
    private RoomSide? side;
    private DateTimeOffset arrivedAt;
    private TimeSpan firstAnswerDelay;
    private int nextStep;
    private int changeCount;
    private int lastChangeSecond;
    private Dictionary<BedId, Snapshot>? lastSnapshots;
    private IReadOnlyDictionary<int, PotReading>? lastIndoor;
    private IReadOnlyDictionary<int, IReadOnlyList<BedReading>>? lastOutdoor;

    private RoomSide? disposeSide;
    private DateTimeOffset disposeDueAt;

    public bool Active => side is not null;
    public RoomSide? Side => side;
    public bool HasPendingDispose => disposeSide is not null;

    private static BedId Id(ClaimedBed bed)
        => bed.IsPot ? new(bed.Estate, true, bed.MapKey, 0, 0) : new(bed.Estate, false, 0, bed.PatchOrdinal, bed.BedSlot);

    public bool Holds(ClaimedBed bed) => holds.Contains(Id(bed));

    public void Arrived(
        RoomSide side,
        IEnumerable<ClaimedBed> onSide,
        DateTimeOffset at,
        IReadOnlyDictionary<int, PotReading>? indoor = null,
        IReadOnlyDictionary<int, IReadOnlyList<BedReading>>? outdoor = null,
        TimeSpan? firstAnsweredAfter = null)
    {
        var list = onSide.ToList();
        this.side = side;
        arrivedAt = at;
        firstAnswerDelay = firstAnsweredAfter ?? TimeSpan.Zero;
        nextStep = 1;
        changeCount = 0;
        lastChangeSecond = 0;
        holds.Clear();
        lastIndoor = indoor is null ? null : new Dictionary<int, PotReading>(indoor);
        lastOutdoor = outdoor is null ? null : new Dictionary<int, IReadOnlyList<BedReading>>(outdoor);
        lastSnapshots = indoor is null && outdoor is null ? CaptureSnapshots(list, at) : null;

        foreach (var bed in list)
            if (!AgreesWithClock(bed, at))
                holds.Add(Id(bed));
    }

    public void Leave()
    {
        LeaveArrival();
        ConsumeDispose();
    }

    private void LeaveArrival()
    {
        holds.Clear();
        side = null;
        nextStep = 0;
        lastSnapshots = null;
        lastIndoor = null;
        lastOutdoor = null;
    }

    public bool Due(RoomSide? here, DateTimeOffset now)
    {
        if (side is null)
            return false;
        if (here is null || here != side)
        {
            LeaveArrival();
            return false;
        }
        return now >= arrivedAt + TimeSpan.FromSeconds(nextStep);
    }

    public SettleOutcome Check(
        RoomSide here,
        IEnumerable<ClaimedBed> onSide,
        DateTimeOffset at,
        IReadOnlyDictionary<int, PotReading>? indoor = null,
        IReadOnlyDictionary<int, IReadOnlyList<BedReading>>? outdoor = null)
    {
        if (side is null)
            return SettleOutcome.Empty;
        if (here != side)
        {
            LeaveArrival();
            return SettleOutcome.Empty;
        }

        if (disposeSide == here && at >= disposeDueAt)
            ConsumeDispose();

        var list = onSide.ToList();
        var elapsed = Math.Clamp((int)Math.Round((at - arrivedAt).TotalSeconds), 1, 5);
        var logs = new List<string>();

        foreach (var change in DetectChanges(list, at, indoor, outdoor))
        {
            changeCount++;
            lastChangeSecond = elapsed;
            logs.Add($"arrival settle at {side.Estate.DisplayLabel()}: {change} at {elapsed}s");
        }

        if (at >= arrivedAt + SettleWindow)
        {
            var firstSec = Math.Max(0, (int)Math.Round(firstAnswerDelay.TotalSeconds));
            var sideWord = side.Inside ? "inside" : "outside";
            var summary = changeCount == 0
                ? $"arrival settle at {side.Estate.DisplayLabel()} ({sideWord}): first answered at {firstSec}s, no change in 5s"
                : $"arrival settle at {side.Estate.DisplayLabel()} ({sideWord}): first answered at {firstSec}s, {changeCount} {(changeCount == 1 ? "change" : "changes")} (last at {lastChangeSecond}s)";
            LeaveArrival();
            return new SettleOutcome(logs, summary);
        }

        foreach (var bed in list)
        {
            var id = Id(bed);
            if (holds.Contains(id) && AgreesWithClock(bed, at))
                holds.Remove(id);
        }

        var floorSec = Math.Max(1, (int)Math.Floor((at - arrivedAt).TotalSeconds));
        nextStep = Math.Min(5, floorSec + 1);
        return new SettleOutcome(logs, null);
    }

    /// <summary>Arms a single ~3s post-chat re-read for hand-disposed containers that emit no receipt.</summary>
    public void NoteGardenLine(RoomSide side, DateTimeOffset at)
    {
        disposeSide = side;
        disposeDueAt = at + DisposeDelay;
    }

    public bool DueDispose(RoomSide? here, DateTimeOffset now)
    {
        if (disposeSide is null)
            return false;
        if (here is null || here != disposeSide)
        {
            ConsumeDispose();
            return false;
        }
        return now >= disposeDueAt;
    }

    public void ConsumeDispose()
    {
        disposeSide = null;
        disposeDueAt = default;
    }

    private IEnumerable<string> DetectChanges(
        List<ClaimedBed> list,
        DateTimeOffset at,
        IReadOnlyDictionary<int, PotReading>? indoor,
        IReadOnlyDictionary<int, IReadOnlyList<BedReading>>? outdoor)
    {
        if (side!.Inside && indoor is not null)
        {
            var diffs = lastIndoor is null ? [] : Changes(lastIndoor, indoor);
            lastIndoor = new Dictionary<int, PotReading>(indoor);
            return diffs;
        }
        if (!side.Inside && outdoor is not null)
        {
            var diffs = lastOutdoor is null ? [] : Changes(lastOutdoor, outdoor);
            lastOutdoor = new Dictionary<int, IReadOnlyList<BedReading>>(outdoor);
            return diffs;
        }

        var current = CaptureSnapshots(list, at);
        var snapDiffs = lastSnapshots is null ? [] : SnapshotChanges(lastSnapshots, current).ToList();
        lastSnapshots = current;
        return snapDiffs;
    }

    /// <summary>What a re-read found changed in a room's pots, one phrase per pot, lowest key first.</summary>
    public static IReadOnlyList<string> Changes(
        IReadOnlyDictionary<int, PotReading> before, IReadOnlyDictionary<int, PotReading> after)
    {
        var lines = new List<string>();
        foreach (var key in before.Keys.Union(after.Keys).Order())
        {
            var where = $"pot (key {key})";
            var had = before.GetValueOrDefault(key);
            var has = after.GetValueOrDefault(key);
            if (has is null)
            {
                if (had is { Occupied: true })
                    lines.Add($"{where}: gone from the map");
                continue;
            }
            if (Content(had?.Occupied ?? false, had?.SpeciesIndex ?? 0, had?.Stage ?? 0, has.Occupied, has.SpeciesIndex, has.Stage) is { } content)
            {
                lines.Add($"{where}: {content}");
                continue;
            }
            if (has.Occupied && had is not null && had.Wilt != has.Wilt)
                lines.Add($"{where}: wilt byte {had.Wilt} -> {has.Wilt}");
        }
        return lines;
    }

    /// <summary>What a re-read found changed in a yard's beds, by map key and bed (one-based).</summary>
    public static IReadOnlyList<string> Changes(
        IReadOnlyDictionary<int, IReadOnlyList<BedReading>> before, IReadOnlyDictionary<int, IReadOnlyList<BedReading>> after)
    {
        var lines = new List<string>();
        foreach (var key in before.Keys.Union(after.Keys).Order())
        {
            var had = before.GetValueOrDefault(key);
            if (!after.TryGetValue(key, out var beds))
            {
                if (had is not null && had.Any(b => b.Occupied))
                    lines.Add($"map key {key}: gone from the map");
                continue;
            }
            foreach (var bed in beds)
            {
                var old = had?.FirstOrDefault(b => b.Slot == bed.Slot);
                if (Content(old?.Occupied ?? false, old?.SpeciesIndex ?? 0, old?.Stage ?? 0, bed.Occupied, bed.SpeciesIndex, bed.Stage) is { } content)
                    lines.Add($"map key {key} bed {bed.Slot + 1}: {content}");
            }
        }
        return lines;
    }

    private static Dictionary<BedId, Snapshot> CaptureSnapshots(IEnumerable<ClaimedBed> onSide, DateTimeOffset at)
    {
        var map = new Dictionary<BedId, Snapshot>();
        foreach (var bed in onSide)
        {
            var occupied = bed.Latest is not null;
            var species = bed.Latest?.SpeciesIndex ?? 0;
            var stage = bed.Latest?.Stage ?? 0;
            var wilting = bed.IsPot && bed.WiltSeenAt == at;
            map[Id(bed)] = new Snapshot(occupied, species, stage, wilting);
        }
        return map;
    }

    private static IEnumerable<string> SnapshotChanges(
        Dictionary<BedId, Snapshot> before,
        Dictionary<BedId, Snapshot> after)
    {
        foreach (var id in before.Keys.Union(after.Keys)
                     .OrderBy(k => k.IsPot ? 0 : 1)
                     .ThenBy(k => k.Key)
                     .ThenBy(k => k.Patch)
                     .ThenBy(k => k.Slot))
        {
            var had = before.TryGetValue(id, out var b) ? b : default;
            var has = after.TryGetValue(id, out var a) ? a : default;
            var where = id.IsPot ? $"pot (key {id.Key})" : $"patch {id.Patch + 1} bed {id.Slot + 1}";
            if (Content(had.Occupied, had.Species, had.Stage, has.Occupied, has.Species, has.Stage) is { } content)
                yield return $"{where}: {content}";
            else if (has.Occupied && had.Wilting != has.Wilting)
                yield return $"{where}: wilt byte {(had.Wilting ? 1 : 0)} -> {(has.Wilting ? 1 : 0)}";
        }
    }

    private static string? Content(bool wasOccupied, ushort wasSpecies, byte wasStage, bool occupied, ushort species, byte stage)
    {
        if (wasOccupied && !occupied)
            return "emptied";
        if (!occupied)
            return null;
        if (!wasOccupied || wasSpecies != species)
            return $"now species {species} at stage {stage}";
        return wasStage != stage ? $"stage {wasStage} -> {stage}" : null;
    }

    private static PlantState? Read(ClaimedBed bed, DateTimeOffset at)
    {
        if (bed.Latest is not { } latest || latest.At != at)
            return null;
        return latest.Stage switch
        {
            >= GardenStage.Dead => PlantState.Dead,
            >= GardenStage.Ripe => PlantState.Ripe,
            _ => bed.IsPot && bed.WiltSeenAt == at ? PlantState.Wilting : PlantState.Growing,
        };
    }

    private bool AgreesWithClock(ClaimedBed bed, DateTimeOffset at)
    {
        var clock = GardenBoard.ClockState(bed, tables, at);
        if (clock is null)
            return true;
        return Read(bed, at) is { } read && Agrees(read, clock.Value, bed.IsPot);
    }

    private static bool Agrees(PlantState look, PlantState clock, bool isPot)
        => look == clock || (!isPot && look == PlantState.Growing && clock == PlantState.Wilting);
}
