using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using BalambGarden.Engine.Sync;
using Xunit;

namespace BalambGarden.Engine.Tests.Derivations;

public class WindowFormatTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-14T18:00:00Z");

    [Fact] // provenance is carried by text, never by colour alone (spec)
    public void MarksAreDistinctText()
    {
        Assert.Equal("[A]", WindowFormat.Mark(Provenance.Anchored));
        Assert.Equal("[~]", WindowFormat.Mark(Provenance.Bracketed));
        Assert.Equal("[?]", WindowFormat.Mark(Provenance.Estimated));
        Assert.Equal(3, new[]
        {
            WindowFormat.MarkMeaning(Provenance.Anchored),
            WindowFormat.MarkMeaning(Provenance.Bracketed),
            WindowFormat.MarkMeaning(Provenance.Estimated),
        }.Distinct().Count());
    }

    [Fact] // the reader's clock choice: same windows, 12h face, am/pm on the number
    public void TwelveHourClockFormatsWithAmPm()
    {
        var lo = DateTimeOffset.Parse("2026-08-14T08:45:00Z");
        try
        {
            WindowFormat.TwelveHourClock = true;
            Assert.Equal("Fri 8:45 am - 12:03 pm", WindowFormat.Range(lo, lo.AddMinutes(198)));
            Assert.Equal("Fri 8:45 am - Sat 1:15 am", WindowFormat.Range(lo, lo.AddHours(16.5)));
            Assert.Equal("Fri 8:45 am", WindowFormat.Range(lo, lo));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact] // an exact stamp carries the full date - "3d ago" needs a calendar moment behind it
    public void ExactSaysTheFullDateInTheReadersClock()
    {
        var at = DateTimeOffset.Parse("2026-08-14T18:07:00Z");
        Assert.Equal("Fri 2026-08-14 18:07", WindowFormat.Exact(at));
        try
        {
            WindowFormat.TwelveHourClock = true;
            Assert.Equal("Fri 2026-08-14 6:07 pm", WindowFormat.Exact(at));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact] // a zero-width window is a time, not a range pretending to have two ends
    public void ZeroWidthWindowPrintsOneTime()
    {
        var at = DateTimeOffset.Parse("2026-08-14T18:00:00Z");
        Assert.Equal("Fri 18:00", WindowFormat.Range(at, at));
        Assert.Equal("Fri 18:00", WindowFormat.Range(at, at.AddHours(-3)));
    }

    [Fact]
    public void SameDayRangeDropsTheSecondDayName()
    {
        var lo = DateTimeOffset.Parse("2026-08-14T18:00:00Z");
        Assert.Equal("Fri 18:00 - 23:30", WindowFormat.Range(lo, lo.AddHours(5.5)));
    }

    [Fact]
    public void CrossDayRangeNamesBothDays()
    {
        var lo = DateTimeOffset.Parse("2026-08-14T18:00:00Z");
        Assert.Equal("Fri 18:00 - Sat 06:00", WindowFormat.Range(lo, lo.AddHours(12)));
    }

    [Fact] // the surface speaks in day-parts, never minute-precision it doesn't have
    public void CoarseSpeaksInDayParts()
    {
        var lo = DateTimeOffset.Parse("2026-08-18T13:47:00-05:00"); // Tue
        var hi = DateTimeOffset.Parse("2026-08-20T13:46:00-05:00"); // Thu
        Assert.Equal("Tue-Thu afternoon", WindowFormat.Coarse(lo, hi));
    }

    [Fact] // different parts across days spell both out - nothing collapses that isn't equal
    public void CoarseCrossDayDifferentPartsSpellsBoth()
    {
        var lo = DateTimeOffset.Parse("2026-08-16T13:47:00-05:00"); // Sun afternoon
        var hi = DateTimeOffset.Parse("2026-08-18T05:46:00-05:00"); // Tue morning
        Assert.Equal("Sun afternoon - Tue morning", WindowFormat.Coarse(lo, hi));
    }

    [Fact] // same day, same part: one phrase, no range pretending to have two ends
    public void CoarseCollapsesSameDaySamePart()
    {
        var lo = DateTimeOffset.Parse("2026-08-16T13:47:00-05:00"); // Sun
        Assert.Equal("Sun afternoon", WindowFormat.Coarse(lo, lo.AddHours(2)));
        Assert.Equal("Sun afternoon", WindowFormat.Coarse(lo, lo));
        Assert.Equal("Sun afternoon", WindowFormat.Coarse(lo, lo.AddHours(-3)));
    }

    [Fact] // same day, different part drops the second day name
    public void CoarseSameDayDifferentPartsDropsSecondDay()
    {
        var lo = DateTimeOffset.Parse("2026-08-16T13:47:00-05:00"); // Sun
        Assert.Equal("Sun afternoon-evening", WindowFormat.Coarse(lo, lo.AddHours(5)));
    }

    [Fact] // a window whose front edge is already behind the reader clamps at now: "ripens
    // Sat night - Wed morning" with Sat gone reads like a claim about the past. The spoken
    // phrase clamps; the hover (Range) keeps the raw math.
    public void CoarseClampsAtNow()
    {
        var lo = DateTimeOffset.Parse("2026-08-15T21:30:00-05:00"); // Sat night
        var hi = DateTimeOffset.Parse("2026-08-19T05:30:00-05:00"); // Wed morning

        // now before the window: unchanged
        var before = DateTimeOffset.Parse("2026-08-15T12:00:00-05:00");
        Assert.Equal("Sat night - Wed morning", WindowFormat.Coarse(lo, hi, before));

        // now inside the window: the past edge stops being spoken
        var inside = DateTimeOffset.Parse("2026-08-16T19:00:00-05:00"); // Sun
        Assert.Equal("by Wed morning", WindowFormat.Coarse(lo, hi, inside));

        // latest lands on the reader's own day: "by this <part>" or "by tonight" for evening/night
        var sameDay = DateTimeOffset.Parse("2026-08-19T02:00:00-05:00"); // Wed small hours
        Assert.Equal("by this morning", WindowFormat.Coarse(lo, hi, sameDay));
        var tonightLatest = DateTimeOffset.Parse("2026-08-16T19:30:00-05:00");
        Assert.Equal("by tonight", WindowFormat.Coarse(lo, tonightLatest, DateTimeOffset.Parse("2026-08-16T12:00:00-05:00")));

        // the whole window is behind now: no future edge left to speak
        var after = DateTimeOffset.Parse("2026-08-19T12:00:00-05:00");
        Assert.Equal("any time now", WindowFormat.Coarse(lo, hi, after));
    }

    [Fact] // the small hours are "early morning", not a misleading "night" of the same date
    public void CoarseDayPartBoundaries()
    {
        var sun = DateTimeOffset.Parse("2026-08-16T02:00:00-05:00");
        Assert.Equal("Sun early morning", WindowFormat.Coarse(sun, sun));
        Assert.Equal("Sun morning", WindowFormat.Coarse(sun.AddHours(3), sun.AddHours(3)));    // 05:00
        Assert.Equal("Sun afternoon", WindowFormat.Coarse(sun.AddHours(10), sun.AddHours(10))); // 12:00
        Assert.Equal("Sun evening", WindowFormat.Coarse(sun.AddHours(15), sun.AddHours(15)));   // 17:00
        Assert.Equal("Sun night", WindowFormat.Coarse(sun.AddHours(19), sun.AddHours(19)));     // 21:00
    }

    [Fact] // clock skew must never print an age from the future
    public void AgeClampsAtJustNow()
    {
        Assert.Equal("just now", WindowFormat.Ago(Now.AddMinutes(30), Now));
        Assert.Equal("just now", WindowFormat.Ago(Now, Now));
        Assert.Equal("5m ago", WindowFormat.Ago(Now.AddMinutes(-5), Now));
        Assert.Equal("3h ago", WindowFormat.Ago(Now.AddHours(-3), Now));
        Assert.Equal("2d ago", WindowFormat.Ago(Now.AddDays(-2), Now));
    }

    [Fact] // "-" (does not apply) and "?" (we don't know) are different silences
    public void PotWaterRendersAsNotApplicableNotUnknown()
    {
        Assert.Equal("-", WindowFormat.Water(WaterState.NotApplicable));
        Assert.Equal("?", WindowFormat.Water(WaterState.Unknown));
        Assert.Equal("danger", WindowFormat.Water(WaterState.Danger));
    }

    // ------------------------------------------------------------- the water deadline
    // Dashboard rethink ruling 2 (2026-11-08): the water number is a deadline, "water by
    // tonight ~6:15pm", never an age. The caller converts both instants to local time.

    [Fact]
    public void WaterBySaysTodayTonightOrTheDay()
    {
        var sun = DateTimeOffset.Parse("2026-11-08T10:35:00-06:00");
        Assert.Equal("water by today ~14:05", WindowFormat.WaterBy(sun.AddHours(3.5), sun));
        Assert.Equal("water by tonight ~18:15", WindowFormat.WaterBy(DateTimeOffset.Parse("2026-11-08T18:15:00-06:00"), sun));
        Assert.Equal("water by ~Mon 06:15", WindowFormat.WaterBy(DateTimeOffset.Parse("2026-11-09T06:15:00-06:00"), sun));
        Assert.Equal("water now", WindowFormat.WaterBy(sun.AddMinutes(-1), sun));
    }

    [Fact]
    public void WaterByFollowsTheReadersClock()
    {
        var sun = DateTimeOffset.Parse("2026-11-08T10:35:00-06:00");
        try
        {
            WindowFormat.TwelveHourClock = true;
            Assert.Equal("water by tonight ~6:15 pm", WindowFormat.WaterBy(DateTimeOffset.Parse("2026-11-08T18:15:00-06:00"), sun));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact] // the countdown beside the deadline; past it, how far over
    public void CountdownSaysHowLongIsLeft()
    {
        Assert.Equal("in 4h 45m", WindowFormat.Countdown(Now.AddHours(4.75), Now));
        Assert.Equal("in 25m", WindowFormat.Countdown(Now.AddMinutes(25.5), Now));
        Assert.Equal("in 2d 3h", WindowFormat.Countdown(Now.AddHours(51.5), Now));
        Assert.Equal("3h over", WindowFormat.Countdown(Now.AddHours(-3.2), Now));
        Assert.Equal("now", WindowFormat.Countdown(Now.AddSeconds(20), Now));
    }

    [Fact] // the headline and the lane's drop name the card's thirst in a word
    public void ACardsThirstHasAWord()
    {
        Assert.Equal("water soon", WindowFormat.Thirst(ContainerLook.WaterSoon));
        Assert.Equal("wilting", WindowFormat.Thirst(ContainerLook.Wilting));
        Assert.Equal("dying", WindowFormat.Thirst(ContainerLook.Dying));
        Assert.Null(WindowFormat.Thirst(ContainerLook.Growing));
    }

    [Fact] // spec ruling 4: "pot wilting (seen 2h ago)" away from the room; in the room the note reads as before slice 19
    public void ThePotWiltNoteSaysWhenItWasSeenAwayFromTheRoom()
    {
        Assert.Equal("pot wilting (seen 2h ago)", WindowFormat.PotsWilting(1, Now.AddHours(-2), Now));
        Assert.Equal("4 pots wilting (seen 12m ago)", WindowFormat.PotsWilting(4, Now.AddMinutes(-12), Now));
        Assert.Equal("pot wilting - water now", WindowFormat.PotsWilting(1, seenAt: null, Now));
        Assert.Equal("4 pots wilting - water now", WindowFormat.PotsWilting(4, seenAt: null, Now));
    }

    [Fact] // spec ruling 23 (ruled 2026-11-10: "I don't really care about which pot, just where that pot is"): a kind and a place, never a number
    public void TheCardNamesWhatNeedsWaterByKindAndPlace()
    {
        Assert.Equal("a pot", WindowFormat.Containers(new ContainerCount(0, 1, null)));
        Assert.Equal("a bed in patch 2", WindowFormat.Containers(new ContainerCount(1, 0, 1)));
        Assert.Equal("4 pots", WindowFormat.Containers(new ContainerCount(0, 4, null)));
        Assert.Equal("2 beds, 1 pot", WindowFormat.Containers(new ContainerCount(2, 1, null)));
        Assert.Equal("1 bed, 3 pots", WindowFormat.Containers(new ContainerCount(1, 3, 0)));
        Assert.Equal("a bed", WindowFormat.Containers(new ContainerCount(1, 0, null)));   // no patch known: say less, never "patch "
    }

    [Fact]
    public void TheDeadlineHoverSaysWhatWiltsFirst()
    {
        var at = DateTimeOffset.Parse("2026-11-08T18:14:00-06:00");
        Assert.Equal("A pot wilts at Sun 18:14", WindowFormat.FirstToWilt(new ContainerCount(0, 1, null), at));
        Assert.Equal("A bed in patch 1 wilts at Sun 18:14", WindowFormat.FirstToWilt(new ContainerCount(1, 0, 0), at));
        Assert.Equal("4 pots wilt at Sun 18:14", WindowFormat.FirstToWilt(new ContainerCount(0, 4, null), at));
    }

    [Fact]
    public void TheWorstLineNamesItsKind()
    {
        Assert.Equal("worst: 4 pots, wilting", WindowFormat.Worst(new ContainerCount(0, 4, null), ContainerLook.Wilting));
        Assert.Equal("worst: a bed in patch 1, dying", WindowFormat.Worst(new ContainerCount(1, 0, 0), ContainerLook.Dying));
        Assert.Null(WindowFormat.Worst(ContainerCount.None, ContainerLook.Growing));
    }

    [Fact] // the water bar's hover: whose clock it is and where it starts
    public void TheWaterBarSaysWhoseClockItIs()
    {
        Assert.Equal("A pot: sown 1d ago, no watering recorded",
            WindowFormat.WaterFrom(new ContainerCount(0, 1, null), fromSowing: true, Now.AddHours(-25), Now));
        Assert.Equal("A bed in patch 1: watered 20h ago",
            WindowFormat.WaterFrom(new ContainerCount(1, 0, 0), fromSowing: false, Now.AddHours(-20), Now));
    }

    [Fact]
    public void TheMissingClockNoteCountsBedsAndPots()
    {
        Assert.Equal("3 pots with no watering or sowing recorded", WindowFormat.MissingClockNote(new ContainerCount(0, 3, null)));
        Assert.Equal("2 beds, 3 pots with no watering or sowing recorded", WindowFormat.MissingClockNote(new ContainerCount(2, 3, null)));
        Assert.Equal("1 bed with no watering or sowing recorded", WindowFormat.MissingClockNote(new ContainerCount(1, 0, 4)));
    }

    [Fact] // a card with no water clock says why, dead plants among the reasons
    public void TheNoDeadlineHoverNamesItsReasons()
        => Assert.Equal("no deadline: ripe, flowers, dead, or nothing recorded", WindowFormat.NoDeadline);

    [Fact] // the lanes' day heads read the same on every machine, whatever its culture
    public void DayHeadIsTheWeekdayAndTheDayOfTheMonth()
        => Assert.Equal("Mon 9", WindowFormat.DayHead(DateTimeOffset.Parse("2026-11-09T00:00:00-06:00")));

    // ------------------------------------------------------------------ the Yields tab (rethink slice 7)
    // Each expected line is the plan mock's text (2026-11-11), typed here, never rebuilt with the
    // code's own formatter.

    [Fact]
    public void TheYieldsHeaderSaysWhenTheRecordBegins()
        => Assert.Equal("SINCE OCT 16", WindowFormat.YieldsSince(DateTimeOffset.Parse("2026-10-16T16:30:00-05:00")));

    // The trophy line (rethink slice 12): the first line is the ruled wording, typed as ruled
    // 2026-11-11; the singulars and the one-part lines follow its pattern.

    [Fact]
    public void TheTrophyLineReadsAsRuled()
        => Assert.Equal("6 onions harvested, 3 seeds gathered", WindowFormat.OnionTrophy(new OnionTally(6, 3)));

    [Fact]
    public void TheTrophyLineSaysOneInTheSingular()
        => Assert.Equal("1 onion harvested, 1 seed gathered", WindowFormat.OnionTrophy(new OnionTally(1, 1)));

    [Fact]
    public void TheTrophyLineLeavesOutAPartAtZero()
    {
        Assert.Equal("6 onions harvested", WindowFormat.OnionTrophy(new OnionTally(6, 0)));
        Assert.Equal("3 seeds gathered", WindowFormat.OnionTrophy(new OnionTally(0, 3)));
    }

    [Fact]
    public void ThereIsNoTrophyLineWithNothingToShow()
        => Assert.Null(WindowFormat.OnionTrophy(new OnionTally(0, 0)));

    [Fact]
    public void TheCrossRateReadsAsAPercentWithItsCountOnHover()
    {
        Assert.Equal("87%", WindowFormat.Percent(new CrossRate(40, 46).Percent));
        Assert.Equal("40 of 46 harvests gave a cross seed", WindowFormat.CrossRateHover(new CrossRate(40, 46)));
        Assert.Equal("3 of 4 harvests gave a cross seed\nUnder 10 harvests: too few to lean on",
            WindowFormat.CrossRateHover(new CrossRate(3, 4)));
        Assert.Equal("1 of 1 harvest gave a cross seed\nUnder 10 harvests: too few to lean on",
            WindowFormat.CrossRateHover(new CrossRate(1, 1)));
    }

    [Fact]
    public void HarvestsWithNoSowingOnRecordAreNamedOnTheHarvestedHover()
    {
        var since = DateTimeOffset.Parse("2026-10-16T16:30:00-05:00");
        Assert.Equal("25 more harvests have no sowing on record (sown before Oct 16);\ntheir items and cross seeds still count",
            WindowFormat.UnmatchedHover(25, since, isPot: false));
        Assert.Equal("1 more harvest has no sowing on record (sown before Oct 16);\nits items and cross seed still count",
            WindowFormat.UnmatchedHover(1, since, isPot: false));
    }

    [Fact] // review 2026-11-11: a pot's key can move, so its reason is not known; and pots never cross
    public void APotsUnmatchedHarvestsClaimNoReasonAndNoCrossSeed()
    {
        var since = DateTimeOffset.Parse("2026-10-16T16:30:00-05:00");
        Assert.Equal("1 more harvest has no sowing on record;\nits items still count",
            WindowFormat.UnmatchedHover(1, since, isPot: true));
        Assert.Equal("3 more harvests have no sowing on record;\ntheir items still count",
            WindowFormat.UnmatchedHover(3, since, isPot: true));
    }

    private static string SplitCrop(ushort species) => species switch { 49 => "Krakka Root", 65 => "Old World Fig", _ => "?" };

    private static YieldRow Row(int planted) => new(17, false, planted, 0, 0, planted, 0, 0, 0, null, []);

    [Fact] // rethink slice 8: the words of the plan mock
    public void ASplitRowNamesItsPartner()
    {
        Assert.Equal("beside Krakka Root", WindowFormat.PartnerLabel(Partner.Beside(49), SplitCrop));
        Assert.Equal("no partner", WindowFormat.PartnerLabel(Partner.NoPartner, SplitCrop));
        Assert.Equal("partner not recorded", WindowFormat.PartnerLabel(Partner.NotRecorded, SplitCrop));
    }

    [Fact]
    public void TheCropHoverCountsThePartnersItsSowingsRecorded()
    {
        // Mirror Apple at orient: 24 sown since v0.4.1, 12 beside each partner (the plan mock's line).
        var mirror = Row(95) with
        {
            Partners = [new PartnerCount(Partner.Beside(65), 12), new PartnerCount(Partner.Beside(49), 12)],
        };
        Assert.Equal("Of 95 planted:\nbeside Old World Fig 12 · beside Krakka Root 12 · partner not recorded 71",
            WindowFormat.PartnerHover(mirror, SplitCrop));

        // Every sowing recorded, one with nothing to cross with.
        var whole = Row(3) with
        {
            Partners = [new PartnerCount(Partner.Beside(49), 2), new PartnerCount(Partner.NoPartner, 1)],
        };
        Assert.Equal("Of 3 planted:\nbeside Krakka Root 2 · no partner 1", WindowFormat.PartnerHover(whole, SplitCrop));

        // The singular.
        var one = Row(1) with { Partners = [new PartnerCount(Partner.Beside(49), 1)] };
        Assert.Equal("Of 1 planted:\nbeside Krakka Root 1", WindowFormat.PartnerHover(one, SplitCrop));

        // No partner recorded (every crop before v0.4.1, every pot crop): no hover.
        Assert.Null(WindowFormat.PartnerHover(Row(48), SplitCrop));
    }

    [Fact]
    public void ACropWithNoCrossHeardAndAnUnknownSeedSayLittle()
    {
        Assert.Equal("-", WindowFormat.NoCrossHeard);
        Assert.Equal("-", WindowFormat.NotHeard);
        Assert.Equal("seed 7728", WindowFormat.SeedName(null, 7728));
        Assert.Equal("Sun Lemon", WindowFormat.SeedName("Sun Lemon", 7728));
    }

    [Fact]
    public void GatheredSaysHowManyHarvestsItRestsOn()
    {
        Assert.Equal("from the 48 harvests with a yield recorded", WindowFormat.GatheredHover(48));
        Assert.Equal("from the 1 harvest with a yield recorded", WindowFormat.GatheredHover(1));
    }

    [Fact]
    public void CrossSeedsReadByShareWithTheirCountsOnHover()
    {
        SeedShare[] mirror = [new(7750, 19, 48), new(7728, 11, 27), new(8169, 10, 25)];
        string Name(uint seed) => seed switch { 7750 => "Royal Kukuru", 7728 => "Sun Lemon", _ => "Curiel Root" };

        Assert.Equal("Royal Kukuru 48% · Sun Lemon 27% · Curiel Root 25%", WindowFormat.SeedShares(mirror, Name));
        Assert.Equal("Royal Kukuru 19 · Sun Lemon 11 · Curiel Root 10", WindowFormat.SeedCounts(mirror, Name));
    }

    // ------------------------------------------------------------------ the History tab (rethink slice 9)
    // Every expected string is the plan mock's literal text (Bench out/rethink9/history-plan-mock.png).

    private static readonly EstateKey FcEstate = new(340, 11, 56);

    private static HistoryEntry HistoryRow(HistoryKind kind, string by = "jw9cdj", bool pot = false,
        int patch = 2, int slot = 6, int? qty = null, int? seedQty = null, uint? seedItem = null, uint? soil = null)
        => new("jw9cdj:c33aty:1", DateTimeOffset.Parse("2026-11-08T00:18:00Z"), kind, 49, FcEstate, pot,
            patch, pot ? 0 : slot, by, SyncSource.Chain, qty is { } q ? [new SyncYield(8165, q)] : null, seedQty, seedItem, soil);

    [Fact]
    public void TheHistoryCountSaysHowManyAndSince()
    {
        var since = DateTimeOffset.Parse("2026-10-16T16:30:00-05:00");
        Assert.Equal("527 on record since Oct 16", WindowFormat.HistoryCount(527, 527, since, filtered: false));
        Assert.Equal("1 on record since Oct 16", WindowFormat.HistoryCount(1, 1, since, filtered: false));
        Assert.Equal("36 of 527 match", WindowFormat.HistoryCount(36, 527, since, filtered: true));
        Assert.Equal("1 of 527 matches", WindowFormat.HistoryCount(1, 527, since, filtered: true));
        Assert.Equal("0 of 527 match", WindowFormat.HistoryCount(0, 527, since, filtered: true));
    }

    [Fact] // an empty record and a filter that hides every row are two different silences
    public void TheHistoryEmptyStatesSayWhichEmptyItIs()
    {
        Assert.Equal("Nothing planted or harvested on record yet.", WindowFormat.NoHistory);
        Assert.Equal("No plants or harvests match these filters.", WindowFormat.NoHistoryMatch);
    }

    [Fact] // the folding day's heading, as ruled from the picture (rethink slice 24): its day, then how many it holds
    public void TheHistoryDayHeadingCarriesItsCountAsRuled()
    {
        Assert.Equal("SAT OCT 31 · 118", WindowFormat.HistoryDay(DateTimeOffset.Parse("2026-10-31T00:00:00-05:00"), 118));
        Assert.Equal("SAT NOV 7 · 117", WindowFormat.HistoryDay(DateTimeOffset.Parse("2026-11-07T00:00:00-06:00"), 117));
        Assert.Equal("SUN NOV 1 · 2", WindowFormat.HistoryDay(DateTimeOffset.Parse("2026-11-01T00:00:00-05:00"), 2));
        Assert.Equal("WED NOV 11 · 1", WindowFormat.HistoryDay(DateTimeOffset.Parse("2026-11-11T00:00:00-06:00"), 1));
    }

    [Fact]
    public void TheHistoryTimeReadsAsTheMock()
    {
        var at = DateTimeOffset.Parse("2026-11-07T18:18:00-06:00");
        Assert.Equal("18:18", WindowFormat.HistoryTime(at));
        try
        {
            WindowFormat.TwelveHourClock = true;
            Assert.Equal("6:18 pm", WindowFormat.HistoryTime(at));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact]
    public void AHistoryRowSaysWhatWhereAndWhoseHand()
    {
        Assert.Equal("planted", WindowFormat.HistoryAct(HistoryKind.Plant));
        Assert.Equal("harvested", WindowFormat.HistoryAct(HistoryKind.Harvest));

        Assert.Equal("FC Estate, patch 3, bed 7", WindowFormat.HistoryWhere("FC Estate", HistoryRow(HistoryKind.Plant)));
        Assert.Equal("Mama's Place, pot", WindowFormat.HistoryWhere("Mama's Place", HistoryRow(HistoryKind.Plant, pot: true, patch: 131)));
        Assert.Equal("Ward 4 Plot 51, patch 1, bed 2", WindowFormat.HistoryWhere("Ward 4 Plot 51", HistoryRow(HistoryKind.Plant, patch: 0, slot: 1)));

        Assert.Equal("household", WindowFormat.HistoryHand(HistoryRow(HistoryKind.Plant, by: "jw9cdj"), NoAliases));
        Assert.Equal("you", WindowFormat.HistoryHand(HistoryRow(HistoryKind.Plant, by: Hand.OwnSlug), NoAliases));
        Assert.Equal("Kupo", WindowFormat.HistoryHand(HistoryRow(HistoryKind.Plant, by: "jw9cdj"), KupoAlias)); // rethink slice 11
        Assert.Equal("household", WindowFormat.HistoryHand(HistoryRow(HistoryKind.Plant, by: "q8m2zz"), KupoAlias));
    }

    // Hands by alias (rethink slice 11, spec ruling 15; on screen a "nickname"). Each expected line is
    // the plan's literal text, never rebuilt with the format's own helpers.

    private static readonly Dictionary<string, string> NoAliases = [];
    private static readonly Dictionary<string, string> KupoAlias = new() { ["jw9cdj"] = "Kupo" };

    [Fact] // spec ruling 15: a household hand reads its alias, else "household"; this install's reads "you"
    public void AHandReadsItsAliasElseHouseholdAndYoursReadsYou()
    {
        Assert.Equal("Kupo", WindowFormat.HandName(new Hand("jw9cdj"), KupoAlias));
        Assert.Equal("household", WindowFormat.HandName(new Hand("q8m2zz"), KupoAlias));
        Assert.Equal("household", WindowFormat.HandName(new Hand("jw9cdj"), NoAliases));
        Assert.Equal("you", WindowFormat.HandName(Hand.Own, KupoAlias));
        Assert.Equal("you", WindowFormat.HandName(Hand.Own, new Dictionary<string, string> { [Hand.OwnSlug] = "Kupo" })); // the own hand takes none
        Assert.Equal("household", WindowFormat.HandName(new Hand("jw9cdj"), new Dictionary<string, string> { ["jw9cdj"] = "  " })); // a blank entry is none
    }


    [Fact] // the conductor's check, 2026-11-11: an own act, as the receipt log hands it to the history, reads "you"
    public void AnOwnActFromTheReceiptLogReadsYou()
    {
        var receipt = new LoggedReceipt(7, "eraaaa", SyncKind.Harvest, SyncSource.Chain, DateTimeOffset.Parse("2026-11-07T16:47:00Z"),
            FcEstate, false, PatchOrdinal: 2, BedSlot: 6, PatchId: 1234, PotKey: -1, Data: new SyncData(Species: 49));
        Assert.Equal("you", WindowFormat.HistoryHand(HistoryEntry.FromOwn(receipt, "k7f3qx")!, KupoAlias));
    }

    [Fact] // a plant has no yield; "-" = not heard; a number = heard
    public void AHistoryYieldCellSaysHeardOrNot()
    {
        Assert.Equal(("", false), WindowFormat.HistoryYield(HistoryRow(HistoryKind.Plant)));
        Assert.Equal(("-", true), WindowFormat.HistoryYield(HistoryRow(HistoryKind.Harvest)));
        Assert.Equal(("9", false), WindowFormat.HistoryYield(HistoryRow(HistoryKind.Harvest, qty: 9)));
    }

    [Fact] // the cross seed's three states on a bed harvest; nothing on a plant or a pot (pots never cross)
    public void AHistoryCrossCellSaysCrossedMissedOrNotHeard()
    {
        string Name(uint seed) => WindowFormat.SeedName(seed == 7728 ? "Sun Lemon" : null, seed);

        Assert.Equal(("", false), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Plant), Name));
        Assert.Equal(("", false), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, pot: true, qty: 1), Name));
        Assert.Equal(("-", true), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, qty: 9), Name));
        Assert.Equal(("no cross", true), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, qty: 9, seedQty: 0), Name));
        Assert.Equal(("Sun Lemon", false), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, seedQty: 1, seedItem: 7728), Name));
        Assert.Equal(("Sun Lemon x2", false), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, seedQty: 2, seedItem: 7728), Name));
        Assert.Equal(("seed 12345", false), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, seedQty: 1, seedItem: 12345), Name));
        Assert.Equal(("-", true), WindowFormat.HistoryCross(HistoryRow(HistoryKind.Harvest, seedQty: 1), Name)); // a seed with no item: which seed was not heard
    }

    [Fact]
    public void TheHistoryFiltersReadAsTheMock()
    {
        Assert.Equal("All estates", WindowFormat.AllEstates);
        Assert.Equal("All crops", WindowFormat.AllCrops);
        Assert.Equal(["All hands", "You", "Household"],
            new[] { WindowFormat.HandChoice(null), WindowFormat.HandChoice(HandPick.You), WindowFormat.HandChoice(HandPick.Household) });
        Assert.Equal("Kupo", WindowFormat.HandChoice(HandPick.Named("Kupo"))); // rethink slice 11: an alias's own line
        Assert.Equal(["Plants and harvests", "Plants", "Harvests"],
            new[] { WindowFormat.KindChoice(null), WindowFormat.KindChoice(HistoryKind.Plant), WindowFormat.KindChoice(HistoryKind.Harvest) });
    }

    // The settings window's foreign hands (rethink slice 10, spec ruling 15; on screen "Household hands"). Each expected line is
    // the plan's literal text, never rebuilt with the format's own helpers.

    private static SeenHand Seen(int onRecord, HistoryKind kind = HistoryKind.Plant, string estate = "FC Estate",
        string localAt = "2026-11-07T18:18:00-06:00")
        => new(new Hand("jw9cdj"), onRecord, new HistoryRowLine(HistoryRow(kind), estate, DateTimeOffset.Parse(localAt)));

    private static string Crop(ushort species) => species == 49 ? "Krakka Root" : "?";

    [Fact]
    public void AForeignHandSaysHowManyAreItsOnRecordAndTheNewest()
    {
        Assert.Equal("382 plants and harvests on record, the last: planted Krakka Root at FC Estate, Nov 7 18:18.",
            WindowFormat.ForeignHandLine(Seen(382), Crop));
        Assert.Equal("1 plant or harvest on record: harvested Krakka Root at Mama's Place, Nov 17 09:05.",
            WindowFormat.ForeignHandLine(Seen(1, HistoryKind.Harvest, "Mama's Place", "2026-11-17T09:05:00-06:00"), Crop));
        try
        {
            WindowFormat.TwelveHourClock = true;
            Assert.Equal("382 plants and harvests on record, the last: planted Krakka Root at FC Estate, Nov 7 6:18 pm.",
                WindowFormat.ForeignHandLine(Seen(382), Crop));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact] // a hand only the ledger holds has no act to name
    public void AHouseholdHandWithNothingInTheHistorySaysSo()
        => Assert.Equal("No plant or harvest on record yet.", WindowFormat.ForeignHandLine(new SeenHand(new Hand("p1ant0"), 0, null), Crop));

    [Fact]
    public void TheForeignHandsSectionReadsAsThePlan()
    {
        Assert.Equal("household", WindowFormat.Household);
        Assert.Equal("Household hands", WindowFormat.ForeignHandsHeading);
        Assert.Equal("Name the others who garden with you.", WindowFormat.HandsIntro);
        Assert.Equal("No household hands heard yet. Anyone who gardens with you through household sync shows up here to be named.",
            WindowFormat.NoForeignHands);
        Assert.Equal("A nickname for this hand. Left empty, it reads \"household\".\n"
            + "Kept in your settings only, never sent.\n"
            + "Changing the household phrase clears every nickname.", WindowFormat.AliasHover);
        Assert.Equal("The tag its receipts carry: a random code, never a name.", WindowFormat.SlugHover);
    }

    // ------------------------------------------------------------------ the Recon tab's parked count

    private static readonly DateTimeOffset ParkedAt = DateTimeOffset.Parse("2026-11-11T12:00:00Z");

    private static SyncReceipt ForeignTend(string entity, int counter)
        => new($"hhbbaa:eraaaa:{counter}", entity, SyncEntityType.Bed, SyncKind.Tend, ParkedAt,
            SyncSource.Chain, new SyncData(Species: 50));

    [Fact] // none parked reads as zero, never as a missing line
    public void TheParkedCountReadsZeroWithNoneParked()
        => Assert.Equal("parked receipts: 0", WindowFormat.ParkedReceipts(new LedgerStore()));

    [Fact] // the count is the ledger's parked list, each receipt once however often its page re-arrives
    public void TheParkedCountCountsEachParkedReceiptOnce()
    {
        var ledger = new LedgerStore();   // no bed minted: every foreign receipt parks
        ForeignApply.ApplyPage(ledger, [ForeignTend("entity-a", 1), ForeignTend("entity-b", 2)], "k7f3qx", ParkedAt);
        ForeignApply.ApplyPage(ledger, [ForeignTend("entity-a", 1)], "k7f3qx", ParkedAt);   // the same page again

        Assert.Equal("parked receipts: 2", WindowFormat.ParkedReceipts(ledger));
    }

    [Fact] // a parked receipt that lands leaves the count
    public void TheParkedCountDropsWhenAReceiptLands()
    {
        var ledger = new LedgerStore();
        ledger.Beds.Add(new ClaimedBed
        {
            Estate = new EstateKey(340, 11, 32), MapKey = 2, PatchOrdinal = 0, BedSlot = 3,
            FirstRecorded = ParkedAt.AddDays(-1), WireEntity = null,
        });
        ForeignApply.ApplyPage(ledger, [ForeignTend("entity-a", 1), ForeignTend("entity-b", 2)], "k7f3qx", ParkedAt);
        Assert.Equal("parked receipts: 2", WindowFormat.ParkedReceipts(ledger));

        ledger.Beds[0].WireEntity = "entity-a";   // a census visit minted the bed
        ForeignApply.RetryParked(ledger, ParkedAt.AddMinutes(5), new GardenHistory(), () => true);

        Assert.Equal("parked receipts: 1", WindowFormat.ParkedReceipts(ledger));
    }

    // ------------------------------------------------------------------ by the clock (rethink slice 27)
    // The words that tell a state the clock alone holds from the same state seen (spec ruling 24).

    private static DateTimeOffset ClockCst(string local) => DateTimeOffset.Parse(local + "-06:00");

    [Fact]
    public void TheWorstLineSaysByTheClock()
    {
        Assert.Equal("worst: a pot, wilting by the clock",
            WindowFormat.Worst(new ContainerCount(0, 1, null), ContainerLook.Wilting, byClock: true));
        Assert.Equal("worst: 4 pots, wilting", WindowFormat.Worst(new ContainerCount(0, 4, null), ContainerLook.Wilting));
    }

    [Fact]
    public void TheLaneSaysSeenAndByTheClockApart()
    {
        Assert.Equal("Krakka Root ripe now", WindowFormat.LaneRipeLabel("Krakka Root", byClock: false));
        Assert.Equal("Mirror Apple ripe by the clock", WindowFormat.LaneRipeLabel("Mirror Apple", byClock: true));
        Assert.Equal("Krakka Root: seen ripe - harvest any time", WindowFormat.LaneRipeHover("Krakka Root", byClock: false));
        Assert.Equal("Mirror Apple: ripe by the clock - harvest any time", WindowFormat.LaneRipeHover("Mirror Apple", byClock: true));
    }

    [Fact]
    public void UncertainMarkHidesAnchoredAndShowsOnlyUncertainProvenance()
    {
        Assert.Equal("", WindowFormat.UncertainMark(Provenance.Anchored));
        Assert.Equal(" [~]", WindowFormat.UncertainMark(Provenance.Bracketed));
        Assert.Equal(" [?]", WindowFormat.UncertainMark(Provenance.Estimated));
    }

    [Fact]
    public void WorkedHoverExamplesMatchTheCompactCap()
    {
        var tables = DomainTables.Load();
        const ushort krakka = 49;
        const ushort onion = 50;
        var estate = new EstateKey(340, 11, 56);
        var roster = new AccessRoster([new RosterEstate(estate, "test")]);
        var estates = new[] { new EstateRecord { Key = estate, Nickname = "FC Estate" } };

        try
        {
            WindowFormat.TwelveHourClock = true;

            // 1. Krakka Root bed 1 sown Sat 6:52 am, stage 1, checked Sat 8:00 am
            var satSow = ClockCst("2026-11-07T06:52:00");
            var bed = Seed.Plant(new ClaimedBed { Estate = estate, MapKey = 100, PatchOrdinal = 0, BedSlot = 0 }, satSow, krakka, stage: 1);
            var satCheck = ClockCst("2026-11-07T08:00:00");
            var satCard = GardenBoard.Cards(estates, [bed], roster, tables, satCheck).Single();
            Assert.Equal(
                "Krakka Root · Bed 1 · stage 1\nWater by Sun 6:52 am (22h 52m)\nRipe ~Tue 6:52 am",
                WindowFormat.CellHover(satCard.Patches[0].Cells[0], isPot: false, "Krakka Root", satCheck));

            // 2. Same bed checked Sun 9:52 am (3h past wilt, 21h before wither)
            var sunCheck = ClockCst("2026-11-08T09:52:00");
            var sunCard = GardenBoard.Cards(estates, [bed], roster, tables, sunCheck).Single();
            Assert.Equal(
                "Krakka Root · Bed 1 · stage 1\nWilting · dies ~Mon 6:52 am\nRipe ~Tue 6:52 am",
                WindowFormat.CellHover(sunCard.Patches[0].Cells[0], isPot: false, "Krakka Root", sunCheck));

            // 3. Onion pot ripe by the clock (sown Sat 2:18 pm, 240h grow, checked 242h later away from room)
            var potSow = ClockCst("2026-11-07T14:18:00");
            var pot = Seed.Tend(
                Seed.Plant(new ClaimedBed { Estate = estate, MapKey = 126, PatchOrdinal = 126, BedSlot = 0, IsPot = true }, potSow, onion, stage: 3),
                potSow.AddHours(230), onion);
            var potCheck = potSow.AddHours(242);
            var potCard = GardenBoard.Cards(estates, [pot], roster, tables, potCheck).Single();
            Assert.Equal(
                "Thavnairian Onion · Pot\nRipe (by clock)",
                WindowFormat.CellHover(potCard.Patches.Single().Cells[0], isPot: true, "Thavnairian Onion", potCheck));

            // 4. Empty bed 1
            var emptied = Seed.Plant(new ClaimedBed { Estate = estate, MapKey = 100, PatchOrdinal = 0, BedSlot = 0 }, satSow, krakka, stage: 1);
            emptied.Rebase(RebaseReason.HarvestWitnessed, cut: satCheck);
            var emptyCard = GardenBoard.Cards(estates,
                [emptied, Seed.Plant(new ClaimedBed { Estate = estate, MapKey = 100, PatchOrdinal = 0, BedSlot = 1 }, satSow, krakka, stage: 1)],
                roster, tables, satCheck).Single();
            Assert.Equal(
                "Bed 1 · Empty",
                WindowFormat.CellHover(emptyCard.Patches[0].Cells[0], isPot: false, "", satCheck));

            // 5. Dead onion pot
            var deadPot = Seed.Sight(
                Seed.Plant(new ClaimedBed { Estate = estate, MapKey = 127, PatchOrdinal = 127, BedSlot = 0, IsPot = true }, potSow, onion, stage: 0),
                potSow.AddHours(60), onion, stage: 5);
            var deadCard = GardenBoard.Cards(estates, [deadPot], roster, tables, potSow.AddHours(61)).Single();
            Assert.Equal(
                "Thavnairian Onion · Pot\nDead · clear to replant",
                WindowFormat.CellHover(deadCard.Patches.Single().Cells[0], isPot: true, "Thavnairian Onion", potSow.AddHours(61)));
        }
        finally
        {
            WindowFormat.TwelveHourClock = false;
        }
    }

    [Fact]
    public void CellHoverCoversEveryContainerStateAndUncertainRipeWindow()
    {
        var tables = DomainTables.Load();
        const ushort krakka = 49;
        const ushort sunflowers = 103;
        var estate = new EstateKey(340, 11, 56);
        var roster = new AccessRoster([new RosterEstate(estate, "test")]);
        var estates = new[] { new EstateRecord { Key = estate, Nickname = "FC Estate" } };
        var central = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");

        // Simple 1-line and 2-line states
        var emptyCell = ContainerCell.Unclaimed(0);
        Assert.Equal("Bed 1 · Nothing recorded", WindowFormat.CellHover(emptyCell, isPot: false, "", Now));
        Assert.Equal("Bed 2 · Contents not read yet", WindowFormat.CellHover(emptyCell with { Position = 1, Look = ContainerLook.Unread }, isPot: false, "", Now));
        Assert.Equal("Pot · Reads empty", WindowFormat.CellHover(emptyCell with { Position = 3, Look = ContainerLook.ReadsEmpty }, isPot: true, "", Now));
        Assert.Equal("Krakka Root · Bed 1\nRipe",
            WindowFormat.CellHover(emptyCell with { Look = ContainerLook.Ripe, Species = krakka }, isPot: false, "Krakka Root", Now));
        Assert.Equal("Thavnairian Onion · Pot\nDead (by clock) · clear to replant",
            WindowFormat.CellHover(emptyCell with { Look = ContainerLook.Dead, ByClock = true }, isPot: true, "Thavnairian Onion", Now));

        // Sighted growing without sow or tend -> MissingClock caution + estimated ripe range
        var sighted = Seed.Sight(new ClaimedBed { Estate = estate, MapKey = 100, PatchOrdinal = 0, BedSlot = 2 },
            ClockCst("2026-11-08T10:00:00"), krakka, stage: 2);
        var sightedCard = GardenBoard.Cards(estates, [sighted], roster, tables, ClockCst("2026-11-08T11:00:00")).Single();
        var sightedHover = WindowFormat.CellHover(sightedCard.Patches[0].Cells[2], isPot: false, "Krakka Root",
            ClockCst("2026-11-08T11:00:00"));
        Assert.StartsWith("Krakka Root · Bed 3 · stage 2\nNo watering or sowing recorded\nRipe ~", sightedHover);
        Assert.EndsWith(" (estimated)", sightedHover);

        // SeenFine pot -> Water soon · seen fine X ago, ByClock = true (~)
        var seenFinePot = new ClaimedBed { Estate = estate, MapKey = 10, PatchOrdinal = 10, BedSlot = 0, IsPot = true };
        Seed.Sight(seenFinePot, ClockCst("2026-11-08T10:00:00"), krakka, stage: 2);
        seenFinePot.SightWilt(ClockCst("2026-11-08T10:00:00"), wilting: false, stage: 2);
        var fineCheck = ClockCst("2026-11-08T10:15:00");
        var fineCard = GardenBoard.Cards(estates, [seenFinePot], roster, tables, fineCheck).Single();
        var fineCell = fineCard.Patches.Single().Cells[0];
        Assert.True(fineCell.ByClock);
        Assert.StartsWith("Krakka Root · Pot · stage 2\nWater soon · seen fine 15m ago\nRipe ~",
            WindowFormat.CellHover(fineCell, isPot: true, "Krakka Root", fineCheck));

        // WaterSoon (normal) + Dying + OutlivedClock + NeverWilts + WiltShown
        var waterSoonCell = emptyCell with
        {
            Position = 0, Look = ContainerLook.WaterSoon, Stage = 1, Species = krakka,
            WaterBy = ClockCst("2026-11-08T14:00:00"),
        };
        Assert.Equal("Krakka Root · Bed 1 · stage 1\nWater soon · by Sun 14:00 (3h 0m)",
            WindowFormat.CellHover(waterSoonCell, isPot: false, "Krakka Root", ClockCst("2026-11-08T11:00:00")));

        var dyingCell = emptyCell with
        {
            Position = 0, Look = ContainerLook.Dying, Stage = 1, Species = krakka,
            DiesAt = ClockCst("2026-11-09T06:00:00"),
        };
        Assert.Equal("Krakka Root · Bed 1 · stage 1\nDying · dies ~Mon 06:00",
            WindowFormat.CellHover(dyingCell, isPot: false, "Krakka Root", ClockCst("2026-11-08T20:00:00")));
        Assert.Equal("Krakka Root · Bed 1 · stage 1\nDying · may already be lost",
            WindowFormat.CellHover(dyingCell, isPot: false, "Krakka Root", ClockCst("2026-11-09T08:00:00")));

        var wiltShownCell = emptyCell with
        {
            Position = 1, Look = ContainerLook.Wilting, Stage = 1, Species = krakka,
            WiltShown = true, WiltSeenAt = ClockCst("2026-11-08T10:48:00"),
        };
        Assert.Equal("Krakka Root · Pot · stage 1\nWilting · seen 12m ago",
            WindowFormat.CellHover(wiltShownCell, isPot: true, "Krakka Root", ClockCst("2026-11-08T11:00:00")));
        Assert.Equal("Krakka Root · Pot · stage 1\nWilting · water now",
            WindowFormat.CellHover(wiltShownCell with { WiltSeenAt = null }, isPot: true, "Krakka Root", ClockCst("2026-11-08T11:00:00")));

        Assert.Equal("Krakka Root · Bed 1 · stage 3\nOutlived clock · no deadline",
            WindowFormat.CellHover(emptyCell with { Look = ContainerLook.Growing, Stage = 3, OutlivedClock = true },
                isPot: false, "Krakka Root", Now));
        Assert.Equal("Sunflowers · Pot · stage 2\nNever wilts",
            WindowFormat.CellHover(emptyCell with { Look = ContainerLook.Growing, Stage = 2, Species = sunflowers, NeverWilts = true },
                isPot: true, "Sunflowers", Now));

        // Explicit TimeZoneInfo converts UTC instants on the cell into the reader's local clock
        var utcCheck = DateTimeOffset.Parse("2026-11-08T18:00:00Z"); // 12:00 CST
        var utcCell = waterSoonCell with { WaterBy = DateTimeOffset.Parse("2026-11-08T21:00:00Z") }; // 15:00 CST
        Assert.Equal("Krakka Root · Bed 1 · stage 1\nWater soon · by Sun 15:00 (3h 0m)",
            WindowFormat.CellHover(utcCell, isPot: false, "Krakka Root", utcCheck, central));
    }

    // ------------------------------------------------------------------ History soil hover

    private static readonly DomainTables Tables = DomainTables.Load();

    [Fact]
    public void APlantedRowHoverNamesAKnownTopsoil()
        => Assert.Equal("soil: Grade 3 Thanalan Topsoil",
            WindowFormat.HistorySoil(HistoryRow(HistoryKind.Plant, soil: 7766), Tables.SoilByItemId));

    [Fact]
    public void APlantedRowHoverResolvesPottingSoilThroughItemNamesAndFallsBackToId()
    {
        var potting = HistoryRow(HistoryKind.Plant, pot: true, soil: 15945);
        Assert.Equal("soil: Potting Soil",
            WindowFormat.HistorySoil(potting, Tables.SoilByItemId, id => id == 15945 ? "Potting Soil" : null));
        Assert.Equal("soil: item 15945",
            WindowFormat.HistorySoil(potting, Tables.SoilByItemId));
        Assert.Equal("soil: item 15945",
            WindowFormat.HistorySoil(potting, Tables.SoilByItemId, _ => " "));
    }

    [Fact]
    public void AbsentSoilAndHarvestRowsCarryNoSoilHover()
    {
        Assert.Null(WindowFormat.HistorySoil(HistoryRow(HistoryKind.Plant, soil: null), Tables.SoilByItemId));
        Assert.Null(WindowFormat.HistorySoil(HistoryRow(HistoryKind.Plant, soil: 0), Tables.SoilByItemId));
        Assert.Null(WindowFormat.HistorySoil(HistoryRow(HistoryKind.Harvest, soil: 7766), Tables.SoilByItemId));
    }

    [Fact]
    public void RipeHoverListsAllGroupsWithExactRangesAndTagsUncertain()
    {
        var check = ClockCst("2026-12-12T13:00:00");
        var kukuru = new CropRipe(36, new EtaWindow(ClockCst("2026-12-12T12:43:00"), ClockCst("2026-12-14T12:43:00"), Provenance.Estimated));
        var onionPot = new CropRipe(50, new EtaWindow(ClockCst("2026-12-12T12:43:00"), ClockCst("2026-12-15T20:43:00"), Provenance.Bracketed));
        var curielPot = new CropRipe(44, new EtaWindow(ClockCst("2026-12-17T07:10:00"), ClockCst("2026-12-17T07:10:00"), Provenance.Anchored));
        var curielBed = new CropRipe(44, new EtaWindow(ClockCst("2026-12-17T07:09:00"), ClockCst("2026-12-17T07:09:00"), Provenance.Anchored));

        var groups = new List<RipeGroup>
        {
            new(IsPots: false, kukuru.Window, [kukuru]),
            new(IsPots: true, onionPot.Window, [onionPot, curielPot]),
            new(IsPots: false, curielBed.Window, [curielBed]),
        };

        var hover = WindowFormat.RipeHover(groups, Tables.SpeciesName, check);
        Assert.Equal(string.Join("\n",
        [
            "Royal Kukuru · Sat 12:43 - Mon 12:43 (estimated)",
            "Thavnairian Onion · Sat 12:43 - Tue 20:43 (bracketed)",
            "Curiel Root (pot) · Thu 07:10",
            "Curiel Root · Thu 07:09",
        ]), hover);
    }
}
