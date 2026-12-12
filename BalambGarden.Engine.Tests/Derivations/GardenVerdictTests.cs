using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using Xunit;

namespace BalambGarden.Engine.Tests.Derivations;

/// <summary>The unified verdict and arrival nudge on <see cref="GardenBoard"/>: top summary line,
/// arrival chat line, and visit cards all derive from one model (simplification ruling 5).</summary>
public class GardenVerdictTests
{
    private static readonly DomainTables T = DomainTables.Load();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-08T16:30:00Z");

    // Data/Crops.json: Krakka Root (49) grow 72h, wilt 24h; Thavnairian Onion (50) grow 240h, wilt 24h.
    private const ushort Krakka = 49;
    private const ushort Onion = 50;

    private static readonly EstateKey PapasPlace = new(340, 12, 58);
    private static readonly EstateKey FcEstate = new(340, 11, 57);
    private static readonly EstateKey Cottage = new(341, 4, 7);

    private static EstateRecord Estate(EstateKey key, string nickname) => new() { Key = key, Nickname = nickname };

    private static AccessRoster Roster(params EstateKey[] keys)
        => new(keys.Select(k => new RosterEstate(k, "test")).ToList());

    private static ClaimedBed Bed(EstateKey estate, int patch, int slot) => new()
    {
        Estate = estate, MapKey = 100 + patch, PatchOrdinal = patch, BedSlot = slot,
    };

    private static ClaimedBed Pot(EstateKey estate, int mapKey) => new()
    {
        Estate = estate, MapKey = mapKey, PatchOrdinal = mapKey, BedSlot = 0, IsPot = true,
    };

    [Fact]
    public void ARipePotAtAnEstateWithGrowingBedsReadsAsAPotNeverABed()
    {
        var beds = new List<ClaimedBed>();
        for (var slot = 0; slot < 8; slot++)
            beds.Add(Seed.Tend(Seed.Plant(Bed(PapasPlace, 0, slot), Now.AddHours(-20), Krakka, stage: 1),
                Now.AddHours(-1), Krakka));
        var ripeOnionPot = Seed.Ripe(
            Seed.Plant(Pot(PapasPlace, 1), Now.AddHours(-250), Onion, stage: 3),
            Now.AddHours(-1), Onion);
        beds.Add(ripeOnionPot);

        var verdict = GardenBoard.Verdict(
            [Estate(PapasPlace, "Papa's Place")], beds, Roster(PapasPlace), T, Now);

        Assert.Equal("1 pot ripe at Papa's Place", verdict.Text);
        Assert.Null(verdict.Window);
    }

    [Fact]
    public void WiltingPotsAppearInTopSummaryAndOutrankRipeBeds()
    {
        var beds = new List<ClaimedBed>
        {
            // 2 wilting onion pots (sown 30h ago -> wilt at 24h) at FC Estate, 0 thirsty beds
            Seed.Plant(Pot(FcEstate, 1), Now.AddHours(-30), Onion, stage: 2),
            Seed.Plant(Pot(FcEstate, 2), Now.AddHours(-30), Onion, stage: 2),
            // 3 ripe beds at Papa's Place
            Seed.Ripe(Seed.Plant(Bed(PapasPlace, 0, 0), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka),
            Seed.Ripe(Seed.Plant(Bed(PapasPlace, 0, 1), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka),
            Seed.Ripe(Seed.Plant(Bed(PapasPlace, 0, 2), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka),
        };

        var verdict = GardenBoard.Verdict(
            [Estate(FcEstate, "FC Estate"), Estate(PapasPlace, "Papa's Place")],
            beds, Roster(FcEstate, PapasPlace), T, Now);

        Assert.Equal("2 pots thirsty at FC Estate", verdict.Text);
    }

    [Fact]
    public void DangerOutranksCountAcrossPatchesAndPots()
    {
        var beds = new List<ClaimedBed>
        {
            // 1 dying bed (40h dry vs 24h wilt / 48h wither -> 36h danger) at Cottage
            Seed.Plant(Bed(Cottage, 0, 0), Now.AddHours(-40), Krakka, stage: 1),
            // 3 water-soon beds (20h dry) at FC Estate Patch 2
            Seed.Plant(Bed(FcEstate, 1, 0), Now.AddHours(-20), Krakka, stage: 1),
            Seed.Plant(Bed(FcEstate, 1, 1), Now.AddHours(-20), Krakka, stage: 1),
            Seed.Plant(Bed(FcEstate, 1, 2), Now.AddHours(-20), Krakka, stage: 1),
        };

        var verdict = GardenBoard.Verdict(
            [Estate(Cottage, "Cottage"), Estate(FcEstate, "FC Estate")],
            beds, Roster(Cottage, FcEstate), T, Now);

        Assert.Equal("Patch 1 at Cottage: 1 bed thirsty (1 critical) · 3 more thirsty elsewhere", verdict.Text);
    }

    [Fact]
    public void EmptyGardenAndEmptyHereCardSayNothingPlanted()
    {
        var empty = GardenBoard.Verdict([], [], Roster(), T, Now);
        Assert.Equal("Nothing planted anywhere yet.", empty.Text);
        Assert.Null(empty.Window);

        var standing = new Standing(FcEstate, Inside: true, new Dictionary<int, PotReading>()) { MapAnswered = true };
        var emptyHereOnly = GardenBoard.Verdict(
            [Estate(FcEstate, "FC Room")], [], Roster(FcEstate), T, Now, standing);
        Assert.Equal("Nothing planted anywhere yet.", emptyHereOnly.Text);
        Assert.Null(emptyHereOnly.Window);
    }

    [Fact]
    public void QuietGardenQuotesNextWindowWithoutAnchoredTag()
    {
        // Anchored Krakka Root sown 1h ago -> healthy, ripens in 71h (~Tue afternoon / Nov 11)
        var bed = Seed.Plant(Bed(FcEstate, 0, 0), Now.AddHours(-1), Krakka, stage: 1);
        var verdict = GardenBoard.Verdict(
            [Estate(FcEstate, "FC Estate")], [bed], Roster(FcEstate), T, Now,
            formatWindow: w => WindowFormat.Coarse(w.Earliest.ToOffset(TimeSpan.FromHours(-6)), w.Latest.ToOffset(TimeSpan.FromHours(-6)), Now.ToOffset(TimeSpan.FromHours(-6))));

        Assert.NotNull(verdict.Window);
        Assert.Equal(Provenance.Anchored, verdict.Window.Provenance);
        Assert.StartsWith("Nothing to do but wait - next window ~", verdict.Text);
        Assert.DoesNotContain("[A]", verdict.Text);
        Assert.DoesNotContain("[?]", verdict.Text);
        Assert.DoesNotContain("[~]", verdict.Text);
    }

    [Fact]
    public void MixedBedsAndPotsRipeAndHeldLooksFollowCards()
    {
        // Pot 1 has a clock saying Ripe (sown 242h ago, watered 12h ago) while a held arrival read saw stage 3;
        // Bed 0 is seen ripe at the same estate.
        var pot = Seed.Sight(
            Seed.Tend(Seed.Plant(Pot(FcEstate, 1), Now.AddHours(-242), Onion, stage: 3), Now.AddHours(-12), Onion),
            Now.AddSeconds(-1), Onion, stage: 3);
        var bed = Seed.Ripe(Seed.Plant(Bed(FcEstate, 0, 0), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka);

        var heldVerdict = GardenBoard.Verdict(
            [Estate(FcEstate, "FC Estate")], [bed, pot], Roster(FcEstate), T, Now, held: c => c == pot);
        Assert.Equal("1 bed, 1 pot ripe at FC Estate (1 by the clock)", heldVerdict.Text);

        // Once released (not held), the settled stage-3 read stands -> only the bed is ripe.
        var releasedVerdict = GardenBoard.Verdict(
            [Estate(FcEstate, "FC Estate")], [bed, pot], Roster(FcEstate), T, Now, held: _ => false);
        Assert.Equal("1 bed ripe at FC Estate", releasedVerdict.Text);
    }

    [Fact]
    public void ArrivalNudgeWarnsAboutWiltingPotsAndNamesPotsAndBedsHonestly()
    {
        var potsOnly = new List<ClaimedBed>
        {
            Seed.Plant(Pot(FcEstate, 1), Now.AddHours(-30), Onion, stage: 2),
            Seed.Plant(Pot(FcEstate, 2), Now.AddHours(-30), Onion, stage: 2),
        };
        Assert.Equal("Balamb: 2 pots thirsty here",
            GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], potsOnly, Roster(FcEstate), T, Now));

        var ripePot = new List<ClaimedBed>
        {
            Seed.Ripe(Seed.Plant(Pot(PapasPlace, 1), Now.AddHours(-250), Onion, stage: 3), Now.AddHours(-1), Onion),
        };
        Assert.Equal("Balamb: 1 pot ripe",
            GardenBoard.ArrivalNudge(PapasPlace, [Estate(PapasPlace, "Papa's Place")], ripePot, Roster(PapasPlace), T, Now));
        Assert.Equal("Garden: 1 pot ripe",
            GardenBoard.ArrivalNudge(PapasPlace, [Estate(PapasPlace, "Papa's Place")], ripePot, Roster(PapasPlace), T, Now, "Garden"));
        Assert.Equal("1 pot ripe",
            GardenBoard.ArrivalNudge(PapasPlace, [Estate(PapasPlace, "Papa's Place")], ripePot, Roster(PapasPlace), T, Now, ""));

        var mixed = new List<ClaimedBed>
        {
            Seed.Plant(Bed(FcEstate, 0, 0), Now.AddHours(-20), Krakka, stage: 1),
            Seed.Ripe(Seed.Plant(Pot(FcEstate, 1), Now.AddHours(-250), Onion, stage: 3), Now.AddHours(-1), Onion),
        };
        Assert.Equal("Balamb: 1 bed thirsty here, 1 pot ripe",
            GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], mixed, Roster(FcEstate), T, Now));

        var quiet = Seed.Tend(Seed.Plant(Bed(FcEstate, 0, 0), Now.AddHours(-10), Krakka, stage: 1), Now.AddHours(-1), Krakka);
        Assert.Null(GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], [quiet], Roster(FcEstate), T, Now));
    }

    [Fact]
    public void ArrivalNudgeRespectsHeldAndLiveStandingAndFlowersNeverReadThirsty()
    {
        const ushort sunflowers = 103;
        var flowerPot = Seed.Plant(Pot(FcEstate, 1), Now.AddHours(-100), sunflowers, stage: 2);
        Assert.Null(GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], [flowerPot], Roster(FcEstate), T, Now));

        // Pot 2 has a clock saying Ripe, while a held arrival read saw stage 3: held trusts the clock so nudge reports ripe.
        var heldPot = Seed.Sight(
            Seed.Tend(Seed.Plant(Pot(FcEstate, 2), Now.AddHours(-242), Onion, stage: 3), Now.AddHours(-12), Onion),
            Now.AddSeconds(-1), Onion, stage: 3);
        Assert.Equal("Balamb: 1 pot ripe",
            GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], [heldPot], Roster(FcEstate), T, Now,
                held: c => c == heldPot));
        Assert.Null(GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], [heldPot], Roster(FcEstate), T, Now,
            held: _ => false));

        // Unseen pot wilting on live indoor read -> nudge warns; live indoor read with Wilt = 0 -> silent.
        var unseenPot = Seed.Sight(Pot(FcEstate, 3), Now.AddHours(-1), Onion, stage: 2);
        var wilting = new Standing(FcEstate, Inside: true, new Dictionary<int, PotReading>
        {
            [3] = new(Onion, Stage: 2, Color: 0, Extra: 0, Occupied: true, Recognized: true, Wilt: 1),
        });
        Assert.Equal("Balamb: 1 pot thirsty here",
            GardenBoard.ArrivalNudge(FcEstate, [Estate(FcEstate, "FC Estate")], [unseenPot], Roster(FcEstate), T, Now,
                standing: wilting));
    }

    [Fact]
    public void RipeCountsByEstateLargestVisitFirst()
    {
        var beds = new List<ClaimedBed>();
        for (var slot = 0; slot < 8; slot++)
            beds.Add(Seed.Ripe(Seed.Plant(Bed(FcEstate, 0, slot), Now.AddHours(-80), Krakka, stage: 3), Now.AddHours(-1), Krakka));
        beds.Add(Seed.Ripe(Seed.Plant(Pot(PapasPlace, 1), Now.AddHours(-250), Onion, stage: 3), Now.AddHours(-1), Onion));

        var verdict = GardenBoard.Verdict(
            [Estate(PapasPlace, "Papa's Place"), Estate(FcEstate, "FC Estate")],
            beds, Roster(PapasPlace, FcEstate), T, Now);

        Assert.Equal("8 beds ripe at FC Estate · 1 more ripe elsewhere", verdict.Text);
    }
}
