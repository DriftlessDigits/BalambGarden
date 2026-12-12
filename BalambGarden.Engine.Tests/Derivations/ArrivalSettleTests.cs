using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using Xunit;

namespace BalambGarden.Engine.Tests.Derivations;

/// <summary>
/// Single 5-second arrival settle (simplify ruling 7): checks at 1, 2, 3, 4, and 5 seconds after
/// arrival at a covered estate or front-door flip, never blocked by tending, chains, or own acts;
/// releases ByClock as soon as a container agrees with its clock or at 5s; drops immediately on
/// leaving; logs per-change timing and one 5s summary; keeps a ~3s post-chat re-read for
/// hand-disposed containers that emit no receipt.
/// </summary>
public class ArrivalSettleTests
{
    private static readonly DomainTables T = DomainTables.Load();
    private const ushort Onion = 50;
    private static readonly EstateKey Fc = new(340, 11, 57);
    private static readonly RoomSide Inside = new(Fc, Inside: true);

    private static DateTimeOffset Cst(string local) => DateTimeOffset.Parse(local + "-06:00");

    private static readonly DateTimeOffset Arrival = Cst("2026-11-11T19:00:00");

    /// <summary>Pot 131 ripe by the clock on arrival (sown 10d+ ago, watered 22h ago).</summary>
    private static ClaimedBed Pot131(DateTimeOffset at, byte stage = 3)
    {
        var pot = Seed.Plant(new ClaimedBed { Estate = Fc, MapKey = 131, PatchOrdinal = 131, BedSlot = 0, IsPot = true },
            Arrival.AddHours(-242), Onion, stage: 0);
        Seed.Tend(pot, Arrival.AddHours(-22), Onion);
        return Look(pot, at, stage);
    }

    private static ClaimedBed Look(ClaimedBed pot, DateTimeOffset at, byte stage)
    {
        Seed.Sight(pot, at, Onion, stage);
        pot.SightWilt(at, wilting: false, stage);
        return pot;
    }

    private static ContainerCell Cell(ClaimedBed pot, ArrivalSettle settle, DateTimeOffset now)
        => Assert.Single(GardenBoard.Cards([new EstateRecord { Key = Fc, Nickname = "FC Estate" }], [pot],
                new AccessRoster([new RosterEstate(Fc, "test")]), T, now, held: settle.Holds))
            .Patches.Single().Cells.Single();

    [Fact]
    public void Pot131ClearsByClockAtTwoSecondsRegardlessOfTendAndLogsSettleTiming()
    {
        var pot = Pot131(Arrival, stage: 3);
        var settle = new ArrivalSettle(T);

        settle.Arrived(Inside, [pot], Arrival);

        // At 19:00:00 arrival read says stage 3 while clock says ripe -> held, ByClock = true (~)
        Assert.True(settle.Holds(pot));
        var atArrival = Cell(pot, settle, Arrival);
        Assert.Equal(ContainerLook.Ripe, atArrival.Look);
        Assert.True(atArrival.ByClock);

        // 1s (19:00:01): still stage 3 (and suppose TendChain starts driving here — never blocks settle)
        Assert.False(settle.Due(Inside, Arrival.AddMilliseconds(500)));
        Assert.True(settle.Due(Inside, Arrival.AddSeconds(1)));
        var one = settle.Check(Inside, [Look(pot, Arrival.AddSeconds(1), stage: 3)], Arrival.AddSeconds(1));
        Assert.Empty(one.ChangeLogs);
        Assert.Null(one.SummaryLog);
        Assert.True(settle.Holds(pot));

        // 2s (19:00:02): map catches up to stage 4 -> agrees with clock, ByClock clears immediately
        Assert.True(settle.Due(Inside, Arrival.AddSeconds(2)));
        var two = settle.Check(Inside, [Look(pot, Arrival.AddSeconds(2), stage: 4)], Arrival.AddSeconds(2));
        Assert.False(settle.Holds(pot));
        var atTwo = Cell(pot, settle, Arrival.AddSeconds(2));
        Assert.Equal(ContainerLook.Ripe, atTwo.Look);
        Assert.False(atTwo.ByClock);
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 131): stage 3 -> 4 at 2s"], two.ChangeLogs);
        Assert.Null(two.SummaryLog);

        // 3s, 4s, 5s: checks complete the 5s window and emit one summary line
        for (var s = 3; s <= 4; s++)
        {
            var t = Arrival.AddSeconds(s);
            Assert.True(settle.Due(Inside, t));
            var mid = settle.Check(Inside, [Look(pot, t, stage: 4)], t);
            Assert.Empty(mid.ChangeLogs);
            Assert.Null(mid.SummaryLog);
        }

        var fiveAt = Arrival.AddSeconds(5);
        Assert.True(settle.Due(Inside, fiveAt));
        var five = settle.Check(Inside, [Look(pot, fiveAt, stage: 4)], fiveAt);
        Assert.Empty(five.ChangeLogs);
        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 0s, 1 change (last at 2s)",
            five.SummaryLog);
        Assert.False(settle.Active);
        Assert.False(settle.Due(Inside, Arrival.AddSeconds(6)));
    }

    [Fact]
    public void ReadsAt1Through5SecondsAllSayStage3ThenStage3StandsAt5sAndLogsNoChangeIn5s()
    {
        var pot = Pot131(Arrival, stage: 3);
        var settle = new ArrivalSettle(T);

        settle.Arrived(Inside, [pot], Arrival);

        for (var s = 1; s <= 4; s++)
        {
            var t = Arrival.AddSeconds(s);
            Assert.True(settle.Due(Inside, t));
            var res = settle.Check(Inside, [Look(pot, t, stage: 3)], t);
            Assert.Empty(res.ChangeLogs);
            Assert.Null(res.SummaryLog);
            Assert.True(settle.Holds(pot));
            Assert.Equal(ContainerLook.Ripe, Cell(pot, settle, t).Look);
        }

        var fiveAt = Arrival.AddSeconds(5);
        Assert.True(settle.Due(Inside, fiveAt));
        var five = settle.Check(Inside, [Look(pot, fiveAt, stage: 3)], fiveAt);

        Assert.False(settle.Holds(pot));
        Assert.False(settle.Active);
        var atFive = Cell(pot, settle, fiveAt);
        Assert.Equal(ContainerLook.WaterSoon, atFive.Look);
        Assert.False(atFive.ByClock);
        Assert.Empty(five.ChangeLogs);
        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 0s, no change in 5s", five.SummaryLog);
    }

    [Fact]
    public void ArrivalReadThatAlreadyAgreesWithClockNeverShowsByClock()
    {
        var pot = Pot131(Arrival, stage: 4);
        var settle = new ArrivalSettle(T);

        settle.Arrived(Inside, [pot], Arrival);

        Assert.False(settle.Holds(pot));
        var atArrival = Cell(pot, settle, Arrival);
        Assert.Equal(ContainerLook.Ripe, atArrival.Look);
        Assert.False(atArrival.ByClock);
    }

    [Fact]
    public void LeavingAtThreeSecondsDropsSettleStateAndHoldsImmediately()
    {
        var pot = Pot131(Arrival, stage: 3);
        var settle = new ArrivalSettle(T);
        var yard = new RoomSide(Fc, Inside: false);
        var other = new RoomSide(new EstateKey(340, 11, 32), Inside: true);

        settle.Arrived(Inside, [pot], Arrival);
        Assert.True(settle.Holds(pot));
        Assert.True(settle.Active);

        // Stepped outside / zoned out at 19:00:03
        Assert.False(settle.Due(yard, Arrival.AddSeconds(3)));
        Assert.False(settle.Active);
        Assert.False(settle.Holds(pot));

        // Re-arriving and hitting null (loading screen) or another estate also drops immediately
        settle.Arrived(Inside, [pot], Arrival);
        Assert.False(settle.Due(null, Arrival.AddSeconds(3)));
        Assert.False(settle.Active);
        Assert.False(settle.Holds(pot));

        settle.Arrived(Inside, [pot], Arrival);
        settle.Check(other, [pot], Arrival.AddSeconds(3));
        Assert.False(settle.Active);
        Assert.False(settle.Holds(pot));

        // Explicit Leave() drops immediately too
        settle.Arrived(Inside, [pot], Arrival);
        settle.Leave();
        Assert.False(settle.Active);
        Assert.False(settle.Holds(pot));
    }

    [Fact]
    public void DelayedFirstAnswerIsReportedInSummary()
    {
        var pot = Pot131(Arrival.AddSeconds(2), stage: 3);
        var settle = new ArrivalSettle(T);
        var answered = Arrival.AddSeconds(2);

        settle.Arrived(Inside, [pot], answered, firstAnsweredAfter: TimeSpan.FromSeconds(2));
        for (var s = 1; s <= 4; s++)
            settle.Check(Inside, [Look(pot, answered.AddSeconds(s), stage: 3)], answered.AddSeconds(s));
        var five = settle.Check(Inside, [Look(pot, answered.AddSeconds(5), stage: 3)], answered.AddSeconds(5));

        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 2s, no change in 5s", five.SummaryLog);
    }

    [Fact]
    public void BedsLivingReadAgreesWithClocksWiltingAndEmptiedOrUnseenPlantingAreNotHeld()
    {
        const ushort krakka = 49;
        var outside = new RoomSide(Fc, Inside: false);
        var bed = Seed.Plant(new ClaimedBed { Estate = Fc, MapKey = 100, PatchOrdinal = 0, BedSlot = 0 },
            Arrival.AddHours(-25), krakka, stage: 0);
        Seed.Sight(bed, Arrival, krakka, 2);

        var unseen = Seed.Sight(new ClaimedBed { Estate = Fc, MapKey = 7, PatchOrdinal = 7, BedSlot = 0, IsPot = true },
            Arrival, Onion, stage: 3);

        var settle = new ArrivalSettle(T);
        settle.Arrived(outside, [bed], Arrival);
        Assert.False(settle.Holds(bed));

        var pot = Pot131(Arrival, stage: 3);
        settle.Arrived(Inside, [pot, unseen], Arrival);
        Assert.True(settle.Holds(pot));
        Assert.False(settle.Holds(unseen));

        pot.Rebase(RebaseReason.ReadsEmpty, cut: Arrival.AddSeconds(1));
        settle.Check(Inside, [pot, unseen], Arrival.AddSeconds(1));
        Assert.False(settle.Holds(pot));
    }

    [Fact]
    public void PostChatDisposeRereadFiresOnceAtThreeSecondsAndDropsOnLeave()
    {
        var settle = new ArrivalSettle(T);
        var disposeAt = Arrival.AddMinutes(5);
        var yard = new RoomSide(Fc, Inside: false);

        settle.NoteGardenLine(Inside, disposeAt);
        Assert.True(settle.HasPendingDispose);
        Assert.False(settle.DueDispose(Inside, disposeAt.AddSeconds(2)));
        Assert.True(settle.DueDispose(Inside, disposeAt.AddSeconds(3)));
        settle.ConsumeDispose();
        Assert.False(settle.HasPendingDispose);
        Assert.False(settle.DueDispose(Inside, disposeAt.AddSeconds(4)));

        // Leaving before 3s drops it immediately
        settle.NoteGardenLine(Inside, disposeAt);
        Assert.False(settle.DueDispose(yard, disposeAt.AddSeconds(1)));
        Assert.False(settle.HasPendingDispose);
        Assert.False(settle.DueDispose(Inside, disposeAt.AddSeconds(3)));
    }

    [Fact]
    public void MapDictionariesFeedArrivalSettleDirectlyForPotsAndBeds()
    {
        var pot = Pot131(Arrival, stage: 3);
        var staleMap = new Dictionary<int, PotReading>
        {
            [131] = new(Onion, Stage: 3, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 0),
        };
        var ripeMap = new Dictionary<int, PotReading>
        {
            [131] = new(Onion, Stage: 4, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 0),
        };

        var settle = new ArrivalSettle(T);
        settle.Arrived(Inside, [pot], Arrival, indoor: staleMap);
        Assert.True(settle.Holds(pot));

        var twoAt = Arrival.AddSeconds(2);
        Look(pot, twoAt, stage: 4);
        var res = settle.Check(Inside, [pot], twoAt, indoor: ripeMap);
        Assert.False(settle.Holds(pot));
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 131): stage 3 -> 4 at 2s"], res.ChangeLogs);
    }

    [Fact]
    public void PotWiltByteFlipAtTwoSecondsLogsAndClearsHoldAndOutdoorArrivalSettlesToo()
    {
        const ushort krakka = 49;
        var pot = Seed.Plant(new ClaimedBed { Estate = Fc, MapKey = 10, PatchOrdinal = 10, BedSlot = 0, IsPot = true },
            Arrival.AddHours(-30), krakka, stage: 0);
        Seed.Sight(pot, Arrival, krakka, 2);
        pot.SightWilt(Arrival, wilting: false, stage: 2);
        var beforeMap = new Dictionary<int, PotReading>
        {
            [10] = new(krakka, Stage: 2, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 0),
        };
        var afterMap = new Dictionary<int, PotReading>
        {
            [10] = new(krakka, Stage: 2, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 1),
        };

        var settle = new ArrivalSettle(T);
        settle.Arrived(Inside, [pot], Arrival, indoor: beforeMap);
        Assert.True(settle.Holds(pot)); // clock says Wilting, arrival read says Growing

        var twoAt = Arrival.AddSeconds(2);
        Seed.Sight(pot, twoAt, krakka, 2);
        pot.SightWilt(twoAt, wilting: true, stage: 2);
        var res = settle.Check(Inside, [pot], twoAt, indoor: afterMap);
        Assert.False(settle.Holds(pot));
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 10): wilt byte 0 -> 1 at 2s"], res.ChangeLogs);

        // Outdoor arrival settle works for beds too
        var outside = new RoomSide(Fc, Inside: false);
        var bed = Seed.Plant(new ClaimedBed { Estate = Fc, MapKey = 100, PatchOrdinal = 0, BedSlot = 0 },
            Arrival.AddHours(-74), krakka, stage: 0);
        Seed.Tend(bed, Arrival.AddHours(-2), krakka);
        Seed.Sight(bed, Arrival, krakka, 3);
        var outBefore = new Dictionary<int, IReadOnlyList<BedReading>>
        {
            [100] = [new BedReading(0, krakka, 3, 0, true)],
        };
        var outAfter = new Dictionary<int, IReadOnlyList<BedReading>>
        {
            [100] = [new BedReading(0, krakka, 4, 0, true)],
        };
        settle.Arrived(outside, [bed], Arrival, outdoor: outBefore);
        Assert.True(settle.Holds(bed));
        Seed.Sight(bed, twoAt, krakka, 4);
        var outRes = settle.Check(outside, [bed], twoAt, outdoor: outAfter);
        Assert.False(settle.Holds(bed));
        Assert.Equal(["arrival settle at Ward 12 Plot 58: map key 100 bed 1: stage 3 -> 4 at 2s"], outRes.ChangeLogs);
        var five = settle.Check(outside, [bed], Arrival.AddSeconds(5), outdoor: outAfter);
        Assert.Equal("arrival settle at Ward 12 Plot 58 (outside): first answered at 0s, 1 change (last at 2s)",
            five.SummaryLog);
    }

    [Fact]
    public void SnapshotFallbackLogsPotWiltChangesBothWays()
    {
        const ushort krakka = 49;
        var pot = Seed.Plant(new ClaimedBed { Estate = Fc, MapKey = 10, PatchOrdinal = 10, BedSlot = 0, IsPot = true },
            Arrival.AddHours(-30), krakka, stage: 0);
        Seed.Sight(pot, Arrival, krakka, 2);
        pot.SightWilt(Arrival, wilting: false, stage: 2);

        var settle = new ArrivalSettle(T);
        settle.Arrived(Inside, [pot], Arrival);
        Assert.True(settle.Holds(pot));

        var twoAt = Arrival.AddSeconds(2);
        Seed.Sight(pot, twoAt, krakka, 2);
        pot.SightWilt(twoAt, wilting: true, stage: 2);
        var flipOn = settle.Check(Inside, [pot], twoAt);
        Assert.False(settle.Holds(pot));
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 10): wilt byte 0 -> 1 at 2s"], flipOn.ChangeLogs);

        var threeAt = Arrival.AddSeconds(3);
        Seed.Sight(pot, threeAt, krakka, 2);
        pot.SightWilt(threeAt, wilting: false, stage: 2);
        var flipOff = settle.Check(Inside, [pot], threeAt);
        Assert.Equal(["arrival settle at Ward 12 Plot 58: pot (key 10): wilt byte 1 -> 0 at 3s"], flipOff.ChangeLogs);

        var five = settle.Check(Inside, [pot], Arrival.AddSeconds(5));
        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 0s, 2 changes (last at 3s)",
            five.SummaryLog);
    }

    [Fact]
    public void LeaveWithTimestampReportsShortVisitSummaryAndDropsHolds()
    {
        var pot = Pot131(Arrival, stage: 3);
        var settle = new ArrivalSettle(T);

        settle.Arrived(Inside, [pot], Arrival);
        Assert.True(settle.Holds(pot));
        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 0s, left at 2s, no change",
            settle.Leave(Arrival.AddSeconds(2)));
        Assert.False(settle.Active);
        Assert.False(settle.Holds(pot));

        settle.Arrived(Inside, [pot], Arrival);
        var oneAt = Arrival.AddSeconds(1);
        settle.Check(Inside, [Look(pot, oneAt, stage: 4)], oneAt);
        Assert.Equal("arrival settle at Ward 12 Plot 58 (inside): first answered at 0s, left at 2s, 1 change (last at 1s)",
            settle.Leave(Arrival.AddSeconds(2)));

        settle.Arrived(Inside, [pot], Arrival);
        Assert.Null(settle.Leave());
        Assert.False(settle.Active);
    }
}
