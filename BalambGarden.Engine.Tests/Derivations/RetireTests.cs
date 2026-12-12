using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;
using Xunit;

namespace BalambGarden.Engine.Tests.Derivations;

/// <summary>Rethink slice 13 (simplify rulings 9-10): retired containers disappear from every visit
/// card, garden picture, timeline lane, top summary verdict, and arrival nudge, while their
/// ledger records, History rows, and Yields stay intact; an estate holding only retired containers
/// behaves like an empty estate.</summary>
public class RetireTests
{
    private static readonly DomainTables T = DomainTables.Load();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-11T16:30:00Z");

    private const ushort Krakka = 49;   // grow 72h, wilt 24h
    private const ushort Onion = 50;    // grow 240h, wilt 24h

    private static readonly EstateKey Yard = new(340, 11, 32);
    private static readonly EstateKey Room = new(340, 11, 32, 7);

    private static EstateRecord Estate(EstateKey key, string name) => new() { Key = key, Nickname = name };

    private static AccessRoster Roster(params EstateKey[] keys)
        => new(keys.Select(k => new RosterEstate(k, "test")).ToList());

    private static ClaimedBed Bed(EstateKey estate, int patch, int slot) => new()
    {
        Estate = estate, MapKey = 100 + patch, PatchOrdinal = patch, BedSlot = slot, FirstRecorded = Now.AddDays(-10),
    };

    private static ClaimedBed Pot(EstateKey estate, int mapKey) => new()
    {
        Estate = estate, MapKey = mapKey, PatchOrdinal = mapKey, BedSlot = 0, IsPot = true, FirstRecorded = Now.AddDays(-10),
    };

    [Fact]
    public void RetiredPotIsExcludedFromCardPictureLaneVerdictAndArrivalNudge()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);

        // Active healthy pot + wilting ripe-or-dying retired pot in the same room.
        var activePot = Seed.Tend(Seed.Plant(Pot(Room, 1), Now.AddHours(-10), Krakka, stage: 1), Now.AddHours(-1), Krakka);
        var retiredPot = Seed.Ripe(Seed.Plant(Pot(Room, 2), Now.AddHours(-250), Onion, stage: 3), Now.AddHours(-1), Onion);
        retiredPot.SightWilt(Now.AddMinutes(-10), wilting: true, stage: 2);
        var retiredWiltingPot = Seed.Plant(Pot(Room, 3), Now.AddHours(-40), Krakka, stage: 2);
        store.Beds.AddRange([activePot, retiredPot, retiredWiltingPot]);

        engine.Retire(retiredPot, Now.AddMinutes(-5));
        engine.Retire(retiredWiltingPot, Now.AddMinutes(-5));

        var estates = new[] { Estate(Room, "FC Room") };
        var roster = Roster(Room);

        var card = Assert.Single(GardenBoard.Cards(estates, store.Beds, roster, T, Now));
        var potsPicture = Assert.Single(card.Patches);
        Assert.True(potsPicture.IsPots);
        Assert.Equal(1, Assert.Single(potsPicture.Cells).Position);
        Assert.Equal(0, card.RipeNow);
        Assert.Equal(0, card.PotsWilting);
        Assert.Equal(ContainerLook.Growing, card.Thirst);
        Assert.Equal(Now.AddHours(23), card.WaterBy);
        Assert.Single(card.Lane.Marks);
        Assert.DoesNotContain(card.Lane.Marks, m => m.Kind is LaneMarkKind.RipeNow or LaneMarkKind.RipeByClock);

        var verdict = GardenBoard.Verdict(estates, store.Beds, roster, T, Now);
        Assert.StartsWith("Nothing to do but wait - next window", verdict.Text);
        Assert.Null(GardenBoard.ArrivalNudge(Room, estates, store.Beds, roster, T, Now));
    }

    [Fact]
    public void RetiredBedSlotBecomesUnclaimedInPictureAndAllRetiredPatchIsOmitted()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);

        var activeBed = Seed.Tend(Seed.Plant(Bed(Yard, 0, 0), Now.AddHours(-10), Krakka, stage: 1), Now.AddHours(-1), Krakka);
        var retiredBed = Seed.Ripe(Seed.Plant(Bed(Yard, 0, 1), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka);
        var patch1Retired = Seed.Plant(Bed(Yard, 1, 0), Now.AddHours(-40), Krakka, stage: 1);
        store.Beds.AddRange([activeBed, retiredBed, patch1Retired]);

        engine.Retire(retiredBed, Now);
        engine.Retire(patch1Retired, Now);

        var card = Assert.Single(GardenBoard.Cards([Estate(Yard, "Yard")], store.Beds, Roster(Yard), T, Now));
        var patch0 = Assert.Single(card.Patches);
        Assert.Equal(0, patch0.Ordinal);
        Assert.Equal(ContainerLook.Growing, patch0.Cells[0].Look);
        Assert.Equal(ContainerLook.Unclaimed, patch0.Cells[1].Look);
        Assert.Null(patch0.Cells[1].Bed);
        Assert.Equal(0, card.RipeNow);
        Assert.Equal(ContainerLook.Growing, card.Thirst);
    }

    [Fact]
    public void EstateWithOnlyRetiredContainersBehavesLikeAnEmptyEstate()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var retiredPot = Seed.Ripe(Seed.Plant(Pot(Room, 1), Now.AddHours(-250), Onion, stage: 3), Now.AddHours(-1), Onion);
        store.Beds.Add(retiredPot);
        engine.Retire(retiredPot, Now);

        var estates = new[] { Estate(Room, "FC Room") };
        var roster = Roster(Room);

        // Away: omitted, just like an empty estate.
        Assert.Empty(GardenBoard.Cards(estates, store.Beds, roster, T, Now));
        Assert.Equal("Nothing planted anywhere yet.", GardenBoard.Verdict(estates, store.Beds, roster, T, Now).Text);
        Assert.Null(GardenBoard.ArrivalNudge(Room, estates, store.Beds, roster, T, Now));

        // Standing at the covered estate: here card shows empty (no retired pot in its picture), verdict/nudge still quiet.
        var standing = new Standing(Room, Inside: true, new Dictionary<int, PotReading>()) { MapAnswered = true };
        var hereCard = Assert.Single(GardenBoard.Cards(estates, store.Beds, roster, T, Now, standing));
        Assert.Equal(Room, hereCard.Estate.Key);
        Assert.Empty(hereCard.Patches);
        Assert.Equal("Nothing planted anywhere yet.", GardenBoard.Verdict(estates, store.Beds, roster, T, Now, standing).Text);
        Assert.Null(GardenBoard.ArrivalNudge(Room, estates, store.Beds, roster, T, Now, standing: standing));
    }

    [Fact]
    public void RetiredContainersKeepAllHistoryAndYieldsAndSurviveHouseholdReset()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var history = new GardenHistory();

        var pot = Pot(Room, 1);
        pot.WireEntity = "entity-pot";
        store.Beds.Add(pot);
        engine.Bind(Room, 1, 1, isPot: true);

        var plantAt = Now.AddDays(-11);
        var harvestAt = Now.AddDays(-1);
        history.Record(new HistoryEntry("u:e:1", plantAt, HistoryKind.Plant, Onion, Room, true, 1, 0, "own", SyncSource.Chain, null));
        history.Record(new HistoryEntry("u:e:2", harvestAt, HistoryKind.Harvest, Onion, Room, true, 1, 0, "own", SyncSource.Chain, [new SyncYield(7809, 1)], null, null));

        engine.Retire(pot, Now);

        // Household phrase change clears WireEntity/hands but NEVER un-retires a locally retired pot.
        store.ResetHousehold();
        Assert.Equal(Now, pot.RetiredAt);

        // History and Yields remain untouched.
        Assert.Equal(2, history.Entries.Count);
        var book = GardenBoard.Yields(history, store.Beds, T);
        var row = Assert.Single(book.Pots);
        Assert.Equal(Onion, row.Species);
        Assert.Equal(1, row.Planted);
        Assert.Equal(1, row.Harvested);
        Assert.Equal(1, row.Gathered);
        Assert.Equal(1, book.Trophy.Onions);
    }

    [Fact]
    public void RetiredPotStaysHiddenOnEmptySightingThenReappearsOnLivingSighting()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estates = new[] { Estate(Room, "FC Room") };
        var roster = Roster(Room);

        engine.OnMapSighting(Room, 5, [new BedReading(0, Onion, 5, 0, true)], Now.AddHours(-2), isPot: true, mayRecord: true);
        var pot = Assert.Single(store.Beds);
        engine.Retire(pot, Now.AddHours(-1));
        Assert.Empty(GardenBoard.Cards(estates, store.Beds, roster, T, Now));

        // Empty sighting leaves it hidden.
        engine.OnMapSighting(Room, 5, [new BedReading(0, 0, 0, 0, false)], Now.AddMinutes(-30), isPot: true, mayRecord: true);
        Assert.Empty(GardenBoard.Cards(estates, store.Beds, roster, T, Now));

        // Living sighting revives it onto the card again.
        engine.OnMapSighting(Room, 5, [new BedReading(0, Krakka, 1, 0, true)], Now, isPot: true, mayRecord: true);
        var card = Assert.Single(GardenBoard.Cards(estates, store.Beds, roster, T, Now));
        var cell = Assert.Single(Assert.Single(card.Patches).Cells);
        Assert.Equal(5, cell.Position);
        Assert.Equal(Krakka, cell.Species);
        Assert.Equal(ContainerLook.WaterSoon, cell.Look);
        Assert.Equal(Now, cell.SeenFineAt);
    }
}
