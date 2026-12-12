using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;
using Xunit;

namespace BalambGarden.Engine.Tests.Census;

/// <summary>
/// Arrival settle and ~3s post-chat disposal re-read at the census and garden board seams
/// (migrated from RoomRereadCensusTests for the single 5s arrival settle).
/// </summary>
public class ArrivalSettleCensusTests
{
    private static readonly DomainTables T = DomainTables.Load();
    private const ushort Onion = 50;    // Data/SpeciesIndex.json, 0x32
    private const ushort Krakka = 49;   // 0x31

    private static readonly EstateKey House = new(340, 11, 57);
    private static readonly EstateKey FcRoom = new(340, 11, 57, 7);

    private static readonly DateTimeOffset Arrival = DateTimeOffset.Parse("2026-11-12T01:24:59Z");

    /// <summary>Pot 131 on the game's map at 19:27:58, verbatim.</summary>
    private const string Pot131Ripe =
        "32 00 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 "
        + "00 00 00 00 00 7F 00 00 00 00 00 00 00 00 00 00 00 F4 00 00 00 00 00 00";

    /// <summary>The same entry one stage behind (built: byte 2 = 03).</summary>
    private static readonly string Pot131Stale = "32 00 03" + Pot131Ripe[8..];

    private static readonly string KrakkaDead = "31 00 05 00 02" + Pot131Ripe[14..];
    private static readonly string Zeroed = string.Join(" ", Enumerable.Repeat("00", 48));

    private static PotReading Decode(string hex)
        => MapFormat.DecodeIndoorEntry(Convert.FromHexString(hex.Replace(" ", "")), _ => true)!;

    private readonly LedgerStore store = new();
    private readonly CensusEngine census;

    public ArrivalSettleCensusTests() => census = new CensusEngine(store);

    private int Read(EstateKey estate, DateTimeOffset at, IReadOnlyDictionary<int, PotReading> room,
        List<SightingChange>? changes = null, List<RebaseEvent>? rebases = null)
        => room.Sum(kv => census.OnMapSighting(estate, kv.Key,
            [new BedReading(0, kv.Value.SpeciesIndex, kv.Value.Stage, kv.Value.Extra, kv.Value.Occupied) { Wilt = kv.Value.Wilt }],
            at, isPot: true, mayRecord: true, changes: changes, rebases: rebases));

    private ClaimedBed Pot(EstateKey estate, int key) => store.Beds.Single(b => b.Estate == estate && b.IsPot && b.MapKey == key);

    private VisitCard Card(EstateKey estate, DateTimeOffset now, IReadOnlyDictionary<int, PotReading> live, ArrivalSettle? settle = null)
        => Assert.Single(GardenBoard.Cards([new EstateRecord { Key = estate, Nickname = "FC Estate" }], store.Beds,
            new AccessRoster([new RosterEstate(estate, "test")]), T, now, new Standing(estate, Inside: true, live),
            settle is null ? null : settle.Holds));

    private static ContainerCell Cell(VisitCard card, int key) => card.Patches.Single(p => p.IsPots).Cells.Single(c => c.Position == key);

    private void Pot131AsRecorded()
    {
        var pot = new ClaimedBed { Estate = House, MapKey = 131, PatchOrdinal = 131, BedSlot = 0, IsPot = true };
        store.Beds.Add(pot);
        census.Bind(House, 131, 131, isPot: true);
        pot.Plant(DateTimeOffset.Parse("2026-11-01T23:57:05Z"), Onion, 0, new Hand("hhbbaa"), out _);
        pot.Sight(DateTimeOffset.Parse("2026-11-08T00:19:18Z"), Onion, 3, ObservationSource.MapSighting);
        pot.Tend(DateTimeOffset.Parse("2026-11-11T01:43:20Z"), Hand.Own, Onion);
    }

    [Fact]
    public void TheRealBytesDecodeAsRipeAndTheBuiltStaleEntryAsStage3()
    {
        Assert.Equal((Onion, (byte)4, (byte)0), (Decode(Pot131Ripe).SpeciesIndex, Decode(Pot131Ripe).Stage, Decode(Pot131Ripe).Wilt));
        Assert.Equal((Onion, (byte)3), (Decode(Pot131Stale).SpeciesIndex, Decode(Pot131Stale).Stage));
    }

    [Fact]
    public void ArrivalSettleAtTwoSecondsRecordsPot131RipeAndClearsByClock()
    {
        Pot131AsRecorded();
        var inside = new RoomSide(House, Inside: true);
        var settle = new ArrivalSettle(T);

        var stale = new Dictionary<int, PotReading> { [131] = Decode(Pot131Stale) };
        Read(House, Arrival, stale);
        settle.Arrived(inside, [Pot(House, 131)], Arrival, indoor: stale);
        var before = Card(House, Arrival, stale, settle);

        // On arrival: held by the clock's ripe (ByClock = true) while raw read lagged at stage 3
        Assert.Equal(ContainerLook.Ripe, Cell(before, 131).Look);
        Assert.True(Cell(before, 131).ByClock);

        var twoSec = Arrival.AddSeconds(2);
        var ripe = new Dictionary<int, PotReading> { [131] = Decode(Pot131Ripe) };
        var changes = new List<SightingChange>();
        Read(House, twoSec, ripe, changes);
        var settleOut = settle.Check(inside, [Pot(House, 131)], twoSec, indoor: ripe);
        var after = Card(House, twoSec, ripe, settle);

        Assert.Equal(new Observation(twoSec, Onion, 4, ObservationSource.MapSighting), Pot(House, 131).Latest);
        Assert.Equal([new SightingChange(131, 0, SyncKind.Ripe, Onion, 4)], changes);
        Assert.Equal(ContainerLook.Ripe, Cell(after, 131).Look);
        Assert.False(Cell(after, 131).ByClock);
        Assert.Equal(1, after.RipeNow);
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 131): stage 3 -> 4 at 2s"], settleOut.ChangeLogs);
    }

    private static readonly DateTimeOffset SeenDead = DateTimeOffset.Parse("2026-11-12T01:32:00Z");
    private static readonly DateTimeOffset Disposed = DateTimeOffset.Parse("2026-11-12T01:33:10Z");

    private Dictionary<int, PotReading> TwoDeadPots()
    {
        foreach (var key in new[] { 0, 1 })
        {
            var pot = new ClaimedBed { Estate = FcRoom, MapKey = key, PatchOrdinal = key, BedSlot = 0, IsPot = true };
            store.Beds.Add(pot);
            census.Bind(FcRoom, key, key, isPot: true);
            pot.Plant(DateTimeOffset.Parse("2026-11-07T16:46:40Z").AddSeconds(key * 39), Krakka, 0, Hand.Own, out _);
        }
        var dead = new Dictionary<int, PotReading> { [0] = Decode(KrakkaDead), [1] = Decode(KrakkaDead) };
        Read(FcRoom, SeenDead, dead);
        return dead;
    }

    [Fact]
    public void PostChatThreeSecondRereadAfterHandDisposalEmptiesDeadPot()
    {
        var dead = TwoDeadPots();
        Assert.Equal(2, Card(FcRoom, SeenDead, dead).Dead.Total);

        var side = new RoomSide(FcRoom, Inside: true);
        var settle = new ArrivalSettle(T);
        settle.NoteGardenLine(side, Disposed);
        Assert.True(settle.DueDispose(side, Disposed.AddSeconds(3)));

        var oneCleared = new Dictionary<int, PotReading> { [0] = Decode(Zeroed), [1] = Decode(KrakkaDead) };
        var rebases = new List<RebaseEvent>();
        var at = Disposed.AddSeconds(3);
        Read(FcRoom, at, oneCleared, rebases: rebases);
        settle.ConsumeDispose();
        var card = Card(FcRoom, at, oneCleared, settle);

        var reset = Assert.Single(rebases);
        Assert.Equal(RebaseReason.ReadsEmpty, reset.Reason);
        Assert.Null(Pot(FcRoom, 0).Latest);
        Assert.Equal(ContainerLook.Empty, Cell(card, 0).Look);
        Assert.Equal(ContainerLook.Dead, Cell(card, 1).Look);
        Assert.Equal(1, card.Dead.Total);
        Assert.Equal(["pot (key 0): emptied"], ArrivalSettle.Changes(dead, oneCleared));
    }

    [Fact]
    public void PostChatThreeSecondRereadAfterBothDisposalsEmptiesBothAndKeepsEmptyHereCardWhileInside()
    {
        TwoDeadPots();
        var side = new RoomSide(FcRoom, Inside: true);
        var settle = new ArrivalSettle(T);
        settle.NoteGardenLine(side, Disposed);
        Assert.True(settle.DueDispose(side, Disposed.AddSeconds(3)));

        var cleared = new Dictionary<int, PotReading> { [0] = Decode(Zeroed), [1] = Decode(Zeroed) };
        var rebases = new List<RebaseEvent>();
        var at = Disposed.AddSeconds(3);
        Read(FcRoom, at, cleared, rebases: rebases);
        settle.ConsumeDispose();

        var estates = new[] { new EstateRecord { Key = FcRoom, Nickname = "FC Room" } };
        var roster = new AccessRoster([new RosterEstate(FcRoom, "test")]);
        var inside = GardenBoard.Cards(estates, store.Beds, roster, T, at,
            new Standing(FcRoom, Inside: true, cleared), settle.Holds);
        var away = GardenBoard.Cards(estates, store.Beds, roster, T, at);

        Assert.Equal([RebaseReason.ReadsEmpty, RebaseReason.ReadsEmpty], rebases.Select(r => r.Reason));
        var hereCard = Assert.Single(inside);
        Assert.Equal([ContainerLook.Empty, ContainerLook.Empty], hereCard.Patches.Single().Cells.Select(c => c.Look));
        Assert.Empty(away);
    }

    [Fact]
    public void ChangesReportsPotDiffsLowestKeyFirstAndNothingWhenUnchanged()
    {
        var before = new Dictionary<int, PotReading>
        {
            [392] = Decode("32 00 04 00 01" + Pot131Ripe[14..]),
            [131] = Decode(Pot131Stale),
            [7] = Decode(Pot131Ripe),
            [0] = Decode(KrakkaDead),
        };
        var after = new Dictionary<int, PotReading>
        {
            [392] = Decode("32 00 04 00 00" + Pot131Ripe[14..]),
            [131] = Decode(Pot131Ripe),
            [5] = Decode("32 00 01 00 00" + Pot131Ripe[14..]),
            [0] = Decode(Zeroed),
        };

        Assert.Equal(
            ["pot (key 0): emptied", "pot (key 5): now species 50 at stage 1", "pot (key 7): gone from the map",
             "pot (key 131): stage 3 -> 4", "pot (key 392): wilt byte 1 -> 0"],
            ArrivalSettle.Changes(before, after));

        var room = new Dictionary<int, PotReading> { [131] = Decode(Pot131Ripe), [0] = Decode(Zeroed) };
        var same = new Dictionary<int, PotReading> { [131] = Decode(Pot131Ripe), [0] = Decode(Zeroed) };
        Assert.Empty(ArrivalSettle.Changes(room, same));
    }

    [Fact]
    public void ChangesReportsBedDiffsByMapKeyAndSlot()
    {
        IReadOnlyList<BedReading> Patch(byte stage3, bool occupied7)
            => Enumerable.Range(0, 8).Select(slot => slot switch
            {
                2 => new BedReading(2, Krakka, stage3, 0, true),
                6 => new BedReading(6, (ushort)(occupied7 ? Onion : 0), (byte)(occupied7 ? 2 : 0), 0, occupied7),
                _ => new BedReading(slot, 0, 0, 0, false),
            }).ToList();
        var before = new Dictionary<int, IReadOnlyList<BedReading>> { [1313] = Patch(2, occupied7: true), [1293] = Patch(1, occupied7: false) };
        var after = new Dictionary<int, IReadOnlyList<BedReading>> { [1313] = Patch(3, occupied7: false) };

        Assert.Equal(["map key 1293: gone from the map", "map key 1313 bed 3: stage 2 -> 3", "map key 1313 bed 7: emptied"],
            ArrivalSettle.Changes(before, after));
    }

    [Fact]
    public void GuardedEmptyOutdoorReadSkipsRebaseWhileChainSowSettles()
    {
        census.Bind(House, patchOrdinal: 0, mapKey: 1313);
        var bed = new ClaimedBed { Estate = House, MapKey = 1313, PatchOrdinal = 0, BedSlot = 2 };
        store.Beds.Add(bed);
        var sownAt = Arrival.AddSeconds(1);
        bed.Plant(sownAt, Krakka, 0, Hand.Own, out _);

        var rebases = new List<RebaseEvent>();
        var awaiting = true;
        census.OnMapSighting(House, 1313, [new BedReading(2, 0, 0, 0, false)], Arrival.AddSeconds(2),
            mayRecord: true, rebases: rebases, awaitingSowSlot: slot => awaiting && slot == 2);

        Assert.Empty(rebases);
        Assert.Equal(sownAt, bed.PlantedAt);

        awaiting = false;
        census.OnMapSighting(House, 1313, [new BedReading(2, 0, 0, 0, false)], Arrival.AddSeconds(5),
            mayRecord: true, rebases: rebases, awaitingSowSlot: slot => awaiting && slot == 2);

        var reset = Assert.Single(rebases);
        Assert.Equal(RebaseReason.ReadsEmpty, reset.Reason);
        Assert.Null(bed.PlantedAt);
    }

    [Fact]
    public void GuardedWiltReadInsideWaterLagKeepsPotCleanUntilLagPasses()
    {
        var pot = new ClaimedBed { Estate = House, MapKey = 131, PatchOrdinal = 131, BedSlot = 0, IsPot = true };
        store.Beds.Add(pot);
        census.Bind(House, 131, 131, isPot: true);
        pot.Sight(Arrival, Onion, 2, ObservationSource.MapSighting);
        pot.SightWilt(Arrival, wilting: true, stage: 2);

        var wateredAt = Arrival.AddSeconds(1);
        pot.Tend(wateredAt, Hand.Own, Onion);
        Assert.Null(pot.WiltSeenAt);

        // Guarded settle read 3s after watering still sees wilt=1 -> skipped, while Latest advances
        var duringLag = wateredAt.AddSeconds(3);
        census.OnMapSighting(House, 131,
            [new BedReading(0, Onion, 3, 0, true) { Wilt = 1 }], duringLag,
            isPot: true, mayRecord: true, guardWiltLag: true);
        Assert.Null(pot.WiltSeenAt);
        Assert.Equal(3, pot.Latest!.Stage);

        // Guarded clear read (wilt=0) 3s after watering still stamps SeenFineAt cleanly
        census.OnMapSighting(House, 131,
            [new BedReading(0, Onion, 3, 0, true) { Wilt = 0 }], duringLag,
            isPot: true, mayRecord: true, guardWiltLag: true);
        Assert.Null(pot.WiltSeenAt);
        Assert.Equal(duringLag, pot.SeenFineAt);

        // Guarded wilting read 15s after watering (>= PotWiltLag) stamps WiltSeenAt normally
        var afterLag = wateredAt.AddSeconds(15);
        census.OnMapSighting(House, 131,
            [new BedReading(0, Onion, 3, 0, true) { Wilt = 1 }], afterLag,
            isPot: true, mayRecord: true, guardWiltLag: true);
        Assert.Equal(afterLag, pot.WiltSeenAt);
    }
}
