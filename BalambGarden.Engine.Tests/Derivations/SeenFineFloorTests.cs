using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using Xunit;

namespace BalambGarden.Engine.Tests.Derivations;

/// <summary>Rethink slice 21 + simplify ruling 7, at the garden board's seam: a pot the room shows
/// growing and not wilting at T was watered after T minus its wilt hours, or it would be wilting
/// ("a pot seen fine floors its clock"). The floor puts the deadline at T itself, so a pot whose
/// clock rests on the floor alone draws normal amber (WaterSoon) with ByClock = true (~) and
/// compact hover "Water soon · seen fine X ago", and turns red (Dying) with ByClock = true (~) past
/// the floor's dying point. No custom headline or timeline bar override.</summary>
public class SeenFineFloorTests
{
    private static readonly DomainTables T = DomainTables.Load();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-11T01:17:00Z");
    private static readonly DateTimeOffset Seen = Now.AddMinutes(-10);

    // Krakka Root: wilt 24h, wither 48h (Data/Crops.json); dying from 36h (halfway).
    // Thavnairian Onion: grow 240h, wilt 24h, wither 48h.
    private const ushort Krakka = 49;
    private const ushort Onion = 50;
    private const ushort Fig = 65;
    private const ushort Sunflowers = 103;   // a flowerpot flower: no crop row, no wilt

    private static readonly EstateKey Room = new(342, 1, 1);

    private readonly LedgerStore store = new();
    private readonly CensusEngine census;

    public SeenFineFloorTests() => census = new CensusEngine(store);

    /// <summary>One live read of the room's pot at map key <paramref name="key"/>.</summary>
    private void Read(int key, DateTimeOffset at, byte stage, byte wilt, ushort species = Krakka, bool occupied = true)
        => census.OnMapSighting(Room, key, [new BedReading(0, species, stage, 0, occupied) { Wilt = wilt }], at,
            isPot: true, mayRecord: true);

    private ClaimedBed PotAt(int key) => store.Beds.Single(b => b.IsPot && b.MapKey == key);

    private void Act(int key, ReceiptVerb verb, DateTimeOffset at, ushort species = Krakka, byte stage = 1)
        => census.OnReceipt(new ReceiptEvent(Room, key, 0, verb, species, stage, at, IsPot: true));

    private VisitCard Card(DateTimeOffset? now = null, Standing? standing = null) => Assert.Single(GardenBoard.Cards(
        [new EstateRecord { Key = Room, Nickname = "Room" }], store.Beds,
        new AccessRoster([new RosterEstate(Room, "test")]), T, now ?? Now, standing));

    private static ContainerCell Cell(VisitCard card, int key) => card.Patches.Single(p => p.IsPots).Cells.Single(c => c.Position == key);

    /// <summary>The 2026-11-10 morning: sown three days ago, the last recorded watering two days
    /// ago (dying by its clock); the real watering this morning went unrecorded.</summary>
    private void SownAndWateredLongAgo(int key = 1) => Sown(key, Now.AddDays(-2));

    /// <summary>A pot seen in its room three days ago and sown there, then watered at
    /// <paramref name="watered"/> (a pot's record is born from a room read; the sowing's reset
    /// takes that read's floor with it).</summary>
    private void Sown(int key, DateTimeOffset watered)
    {
        Read(key, Now.AddDays(-3).AddMinutes(-1), stage: 0, wilt: 0);
        Act(key, ReceiptVerb.Plant, Now.AddDays(-3), stage: 0);
        Act(key, ReceiptVerb.PotWater, watered);
    }

    [Fact] // the case the slice exists for: walk in, see it fine, walk out
    public void APotSeenFineAwayFromTheRoomReadsWaterSoonNotWilting()
    {
        SownAndWateredLongAgo();
        Assert.Equal(ContainerLook.Dying, Cell(Card(), 1).Look);   // before: the recorded clock alone

        Read(1, Seen, stage: 2, wilt: 0);
        var card = Card();   // walked out: no live read
        var cell = Cell(card, 1);

        Assert.Equal(ContainerLook.WaterSoon, cell.Look);
        Assert.True(cell.ByClock);
        Assert.Equal(Seen, cell.SeenFineAt);
        Assert.Equal(Seen, cell.WaterBy);           // the floor plus the wilt hours: no earlier than T
        Assert.Equal(Seen.AddHours(24), cell.DiesAt);
        Assert.Equal(Seen, card.WaterBy);
        Assert.Equal(ContainerLook.WaterSoon, card.Thirst);
        Assert.Equal(0, card.PotsWilting);
    }

    [Fact] // the floor says when it could first be dying: halfway from its wilt hours to withering
    public void APotOnTheFloorTurnsDyingAtTheFloorsDyingPoint()
    {
        // Sown two days ago and never watered on the record, so it is still a day from ripe when
        // the floor reaches its dying point (ripe by the clock would stand its water down, ruling 24).
        Read(1, Now.AddDays(-2).AddMinutes(-1), stage: 0, wilt: 0);
        Act(1, ReceiptVerb.Plant, Now.AddDays(-2), stage: 0);
        Read(1, Seen, stage: 2, wilt: 0);

        var soon = Cell(Card(Seen.AddHours(12).AddMinutes(-1)), 1);
        Assert.Equal(ContainerLook.WaterSoon, soon.Look);
        Assert.True(soon.ByClock);

        var dying = Cell(Card(Seen.AddHours(12)), 1);
        Assert.Equal(ContainerLook.Dying, dying.Look);
        Assert.True(dying.ByClock);
    }

    [Fact] // worked example (simplify 5): Onion pot watered Mon 6am, seen fine Tue 6pm, checked away Tue 6:10pm and Wed 6:10am
    public void OnionPotSeenFineFloorUsesQuietAmberAndTurnsDyingPastDyingPoint()
    {
        var sat6am = DateTimeOffset.Parse("2026-11-07T06:00:00Z");
        var mon6am = DateTimeOffset.Parse("2026-11-09T06:00:00Z");
        var tue6pm = DateTimeOffset.Parse("2026-11-10T18:00:00Z");
        var tue610pm = DateTimeOffset.Parse("2026-11-10T18:10:00Z");
        var wed610am = DateTimeOffset.Parse("2026-11-11T06:10:00Z");

        Read(1, sat6am.AddMinutes(-1), stage: 0, wilt: 0, species: Onion);
        Act(1, ReceiptVerb.Plant, sat6am, species: Onion, stage: 0);
        Act(1, ReceiptVerb.PotWater, mon6am, species: Onion);
        Read(1, tue6pm, stage: 2, wilt: 0, species: Onion);

        var awayCard = Card(tue610pm);
        var cell = Cell(awayCard, 1);

        Assert.Equal(ContainerLook.WaterSoon, cell.Look);
        Assert.True(cell.ByClock);
        Assert.Equal(tue6pm, cell.WaterBy);
        Assert.Equal(tue6pm, awayCard.WaterBy);
        Assert.Contains("Water soon · seen fine 10m ago",
            WindowFormat.CellHover(cell, isPot: true, "Thavnairian Onion", tue610pm));
        Assert.Equal("water now", WindowFormat.WaterBy(awayCard.WaterBy!.Value, tue610pm));
        Assert.Equal("10m over", WindowFormat.Countdown(awayCard.WaterBy!.Value, tue610pm));

        var dyingCard = Card(wed610am);
        var dyingCell = Cell(dyingCard, 1);
        Assert.Equal(ContainerLook.Dying, dyingCell.Look);
        Assert.True(dyingCell.ByClock);
        Assert.Contains("Dying · seen fine 12h ago",
            WindowFormat.CellHover(dyingCell, isPot: true, "Thavnairian Onion", wed610am));
    }

    [Fact] // no watering or sowing recorded at all: the floor alone is a clock
    public void AFloorWithNothingRecordedUnderItIsAClock()
    {
        Read(1, Seen, stage: 2, wilt: 0);

        var card = Card();
        var cell = Cell(card, 1);

        Assert.Equal(ContainerLook.WaterSoon, cell.Look);
        Assert.True(cell.ByClock);
        Assert.Equal(Seen, cell.WaterBy);
        Assert.Equal(Seen, cell.SeenFineAt);
        Assert.Null(card.Lane.WaterFrom);
    }

    [Fact] // a recorded watering after the fine read is a receipt: it wins, no seen-fine floor
    public void ARecordedWateringNewerThanTheFloorWins()
    {
        SownAndWateredLongAgo();
        Read(1, Seen, stage: 2, wilt: 0);
        Seed.Tend(PotAt(1), Seen.AddMinutes(5), Krakka, by: Seed.Household);

        var card = Card();
        var cell = Cell(card, 1);

        Assert.Equal(ContainerLook.Growing, cell.Look);
        Assert.False(cell.ByClock);
        Assert.Null(cell.SeenFineAt);
        Assert.Equal(Seen.AddMinutes(5).AddHours(24), cell.WaterBy);
    }

    [Fact] // watered two hours before the look: the floor (a day before it) is older and changes nothing
    public void AFloorOlderThanTheRecordedStartChangesNothing()
    {
        Sown(1, Seen.AddHours(-2));
        var before = Cell(Card(), 1);

        Read(1, Seen, stage: 2, wilt: 0);
        var after = Cell(Card(), 1);

        Assert.Equal(before.WaterBy, after.WaterBy);
        Assert.Equal(before.DiesAt, after.DiesAt);
        Assert.Equal(before.Look, after.Look);
        Assert.Null(after.SeenFineAt);
    }

    [Fact] // a wilting read is the kept sighting as before, and sets no floor
    public void AWiltingReadSetsTheSightingAndNoFloor()
    {
        SownAndWateredLongAgo();
        Read(1, Seen, stage: 2, wilt: 1);

        var cell = Cell(Card(), 1);

        Assert.Null(PotAt(1).SeenFineAt);
        Assert.Equal(Seen, PotAt(1).WiltSeenAt);
        Assert.True(cell.WiltShown);
        Assert.Null(cell.SeenFineAt);
    }

    [Fact] // seen fine, then seen wilting: the game's own wilt wins purple
    public void TheGamesOwnWiltBeatsTheFloor()
    {
        Read(1, Seen.AddHours(-3), stage: 2, wilt: 0);
        Read(1, Seen, stage: 2, wilt: 1);

        var cell = Cell(Card(), 1);

        Assert.Equal(ContainerLook.Wilting, cell.Look);
        Assert.True(cell.WiltShown);
    }

    [Fact] // the pot wilt rule: a ripe pot makes no water claim either way
    public void ARipeReadSetsNoFloor()
    {
        Read(1, Seen, stage: 4, wilt: 0);

        var cell = Cell(Card(), 1);

        Assert.Null(PotAt(1).SeenFineAt);
        Assert.Equal(ContainerLook.Ripe, cell.Look);
        Assert.Null(cell.WaterBy);
    }

    [Fact] // a dead plant is past wilting: no floor
    public void ADeadReadSetsNoFloor()
    {
        Read(1, Seen, stage: 5, wilt: 2);

        Assert.Null(PotAt(1).SeenFineAt);
        Assert.Equal(ContainerLook.Dead, Cell(Card(), 1).Look);
    }

    [Fact] // a flowerpot flower never wilts, so not wilting proves nothing: no clock, no "?"
    public void AFlowerMakesNoClaim()
    {
        Read(1, Seen, stage: 2, wilt: 0, species: Sunflowers);

        var cell = Cell(Card(), 1);

        Assert.Null(cell.WaterBy);
        Assert.Null(cell.SeenFineAt);
        Assert.Equal(ContainerLook.Growing, cell.Look);
    }

    [Fact] // the floor was about the plant that left
    public void AHarvestClearsTheFloor()
    {
        Read(1, Seen.AddMinutes(-5), stage: 3, wilt: 0);
        Act(1, ReceiptVerb.Harvest, Seen);

        Assert.Null(PotAt(1).SeenFineAt);
    }

    [Fact] // a sowing starts a new planting: the old plant's floor does not carry over
    public void ASowingClearsTheFloor()
    {
        Read(1, Seen.AddMinutes(-5), stage: 2, wilt: 0);
        Act(1, ReceiptVerb.Plant, Seen, Fig, stage: 0);

        Assert.Null(PotAt(1).SeenFineAt);
    }

    [Fact] // harvested while nobody watched: the room reads the pot empty
    public void AnEmptyReadClearsTheFloor()
    {
        Read(1, Seen.AddMinutes(-5), stage: 2, wilt: 0);
        Read(1, Seen, stage: 0, wilt: 0, species: 0, occupied: false);

        Assert.Null(PotAt(1).SeenFineAt);
    }

    [Fact] // in the room the live read already shows it fine; the floor reads the same as away, so walking out changes nothing
    public void InTheRoomAPotOnTheFloorReadsAsItDoesAway()
    {
        SownAndWateredLongAgo();
        Read(1, Seen, stage: 2, wilt: 0);
        var live = new Dictionary<int, PotReading>
        {
            [1] = new(Krakka, Stage: 2, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 0),
        };

        var card = Card(standing: new Standing(Room, Inside: true, live));

        Assert.Equal(ContainerLook.WaterSoon, Cell(card, 1).Look);
        Assert.True(Cell(card, 1).ByClock);
        Assert.Equal(Seen, Cell(card, 1).SeenFineAt);
    }

    [Fact] // without a special seen-fine bar rule, the water bar uses the recorded watering start normally
    public void TheWaterBarUsesRecordedStartNormallyEvenWhenDeadlineRestsOnFloor()
    {
        SownAndWateredLongAgo();
        Read(1, Seen, stage: 2, wilt: 0);

        var card = Card();
        var lane = card.Lane;

        Assert.Equal(Seen, card.WaterBy);
        Assert.Equal(Now.AddDays(-2), lane.WaterFrom);
        Assert.False(lane.FromSowing);
    }
}
