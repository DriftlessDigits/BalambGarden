using System.Globalization;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;

namespace BalambGarden.Engine.Derivations;

/// <summary>
/// How a derived number says what kind of claim it is making. Pure string shaping, kept
/// in the Engine because the honest-surface rules (a provenance marker is TEXT, never
/// colour alone; an age never runs backwards; a pot's water column is "-", not "?") are
/// behaviour worth pinning, not layout.
/// </summary>
public static class WindowFormat
{
    /// <summary>Provenance markers are text on purpose (spec: glyphs, not colour alone) -
    /// a colour-blind reader and a screenshot both have to carry the claim.</summary>
    public static string Mark(Provenance provenance) => provenance switch
    {
        Provenance.Anchored => "[A]",
        Provenance.Bracketed => "[~]",
        _ => "[?]",
    };

    /// <summary>Provenance suffix on card ripe lines and timeline labels: empty when anchored
    /// (simplification ruling 4: hide [A]), " [~]" or " [?]" when uncertain.</summary>
    public static string UncertainMark(Provenance provenance) => provenance switch
    {
        Provenance.Anchored => "",
        Provenance.Bracketed => " [~]",
        _ => " [?]",
    };

    /// <summary>The hover line that says what the marker is claiming, in plain terms.</summary>
    public static string MarkMeaning(Provenance provenance) => provenance switch
    {
        Provenance.Anchored =>
            "anchored: this bed was planted under watch, so the clock starts at a real receipt",
        Provenance.Bracketed =>
            "bracketed: two sightings bound the stage flip - the window is as wide as the gap between visits",
        _ =>
            "estimated: one sighting only, so the window is the whole stage band",
    };

    /// <summary>How the reader tells time. The app sets this from its config at load and
    /// on change; the Engine only formats. False (24h) is the default so the choice is
    /// always an explicit act of the app, never a formatting surprise.</summary>
    public static bool TwelveHourClock;

    private static string Clock(DateTimeOffset t, bool withDay)
    {
        var day = withDay ? t.ToString("ddd ", CultureInfo.InvariantCulture) : "";
        return TwelveHourClock
            ? day + t.ToString("h:mm", CultureInfo.InvariantCulture) + (t.Hour < 12 ? " am" : " pm")
            : day + t.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A window in the reader's own clock - the caller converts to local time
    /// first, because the Engine has no business knowing where the player lives. A
    /// zero-width window prints as the single time it actually is, never as a range
    /// pretending to have two ends.</summary>
    public static string Range(DateTimeOffset earliest, DateTimeOffset latest)
    {
        var lo = Clock(earliest, withDay: true);
        if (latest <= earliest)
            return lo;

        var hi = Clock(latest, withDay: earliest.Date != latest.Date);
        return $"{lo} - {hi}";
    }

    /// <summary>A window as day-parts ("Tue afternoon-Thu afternoon") - the surface's
    /// voice for a claim the model only holds to within hours (ruling 2026-08-16:
    /// minute-precision display overstates the instrument; the exact range moves to the
    /// hover). Same collapse rules as <see cref="Range"/>: zero-width speaks once,
    /// same-day drops the second day name.</summary>
    public static string Coarse(DateTimeOffset earliest, DateTimeOffset latest)
    {
        var loDay = earliest.ToString("ddd", CultureInfo.InvariantCulture);
        var loPart = DayPart(earliest);
        if (latest <= earliest)
            return $"{loDay} {loPart}";

        var hiDay = latest.ToString("ddd", CultureInfo.InvariantCulture);
        var hiPart = DayPart(latest);

        if (earliest.Date == latest.Date)
            return loPart == hiPart ? $"{loDay} {loPart}" : $"{loDay} {loPart}-{hiPart}";

        // Shared part across days says the part once: "Tue-Thu afternoon". Different
        // parts get breathing room around the dash - two multi-word phrases crammed
        // together read as one.
        return loPart == hiPart
            ? $"{loDay}-{hiDay} {loPart}"
            : $"{loDay} {loPart} - {hiDay} {hiPart}";
    }

    /// <summary>Clamp-at-now voice: a front edge the reader has already lived through is
    /// not spoken as if it were still coming ("Sat night - Wed morning" with Sat gone
    /// reads like a claim about the past). Only the SPOKEN phrase clamps - the hover keeps
    /// <see cref="Range"/>'s raw math, so the model's actual window is always one hover
    /// away. A latest on the reader's own day drops its day name; a window entirely
    /// behind now has no future edge left to speak.</summary>
    public static string Coarse(DateTimeOffset earliest, DateTimeOffset latest, DateTimeOffset now)
    {
        if (now < earliest)
            return Coarse(earliest, latest);
        if (now >= latest)
            return "any time now";

        var day = latest.Date == now.Date ? "" : latest.ToString("ddd ", CultureInfo.InvariantCulture);
        return $"any time now, by {day}{DayPart(latest)}";
    }

    /// <summary>The small hours are "early morning", never a "night" that reads as the
    /// same date's evening.</summary>
    private static string DayPart(DateTimeOffset t) => t.Hour switch
    {
        < 5 => "early morning",
        < 12 => "morning",
        < 17 => "afternoon",
        < 21 => "evening",
        _ => "night",
    };

    /// <summary>A day line's head on the timeline lanes, "Mon 9". Caller converts to local time
    /// first.</summary>
    public static string DayHead(DateTimeOffset midnight)
        => midnight.ToString("ddd d", CultureInfo.InvariantCulture);

    /// <summary>An exact past moment for hovers - the full date, because a "3d ago" only
    /// resolves to a real calendar moment with the date said outright. Caller converts to
    /// local time first, same as <see cref="Range"/>.</summary>
    public static string Exact(DateTimeOffset t)
        => t.ToString("ddd yyyy-MM-dd ", CultureInfo.InvariantCulture) + Clock(t, withDay: false);

    /// <summary>Data age, beside every number the dashboard shows. Clock skew clamps to
    /// "just now" - a negative age would be the surface claiming to have seen the future.</summary>
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var span = now - at;
        return span.TotalMinutes < 1 ? "just now"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m ago"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours}h ago"
            : $"{(int)span.TotalDays}d ago";
    }

    /// <summary>The water deadline as the card says it (dashboard rethink ruling 2): "water by
    /// today ~14:05" or "tonight" (the evening and night day-parts) on the reader's own day, "water by ~Mon 06:15" on
    /// another, and "water now" once it has passed. The "~" says the crop table's wilt hours are
    /// community data, not a game readout. Caller converts both instants to local time.</summary>
    public static string WaterBy(DateTimeOffset deadline, DateTimeOffset now)
    {
        if (deadline <= now)
            return "water now";
        if (deadline.Date == now.Date)
            return $"water by {(DayPart(deadline) is "evening" or "night" ? "tonight" : "today")} ~{Clock(deadline, withDay: false)}";
        return $"water by ~{Clock(deadline, withDay: true)}";
    }

    /// <summary>The countdown beside a deadline: "in 4h 45m", "in 2d 3h", "in 25m"; under a
    /// minute "now"; past it, how far over ("3h over"). Two units at most - the third would
    /// claim a precision the wilt table does not have.</summary>
    public static string Countdown(DateTimeOffset deadline, DateTimeOffset now)
    {
        var span = deadline - now;
        var abs = span.Duration();
        if (abs < TimeSpan.FromMinutes(1))
            return "now";
        var over = span < TimeSpan.Zero;
        var text = DurationText(abs, includeMinutesWithHours: !over);
        return over ? $"{text} over" : $"in {text}";
    }

    private static string DurationText(TimeSpan abs, bool includeMinutesWithHours = true)
        => abs.TotalDays >= 1 ? $"{(int)abs.TotalDays}d {abs.Hours}h"
            : abs.TotalHours >= 1 ? includeMinutesWithHours ? $"{(int)abs.TotalHours}h {abs.Minutes}m" : $"{(int)abs.TotalHours}h"
            : $"{abs.Minutes}m";

    /// <summary>The water state as a word. "-" means the state makes no claim for this row
    /// (pot wilt is unverified - the twins labs will say; until then pots assert nothing);
    /// "?" means we genuinely do not know. Two different silences, two different marks.</summary>
    public static string Water(WaterState state) => state switch
    {
        WaterState.Watered => "watered",
        WaterState.Due => "due",
        WaterState.Overdue => "overdue",
        WaterState.Danger => "danger",
        WaterState.NotApplicable => "-",
        _ => "?",
    };

    /// <summary>A card's thirst as the Garden tab's hovers name it ("worst bed here: wilting"):
    /// the colour map's words, so the colour is never the only channel. Null where the beds ask
    /// nothing.</summary>
    public static string? Thirst(ContainerLook thirst) => thirst switch
    {
        ContainerLook.WaterSoon => "water soon",
        ContainerLook.Wilting => "wilting",
        ContainerLook.Dying => "dying",
        _ => null,
    };

    /// <summary>Compact 1-3 line hover for a bed or pot square (simplification ruling 1):
    /// line 1 names crop, container, and stage while growing; line 2 states water status or
    /// deadline when applicable; line 3 states ripe time (adding "(estimated)" only when uncertain).
    /// Simple states stay 1-2 lines.</summary>
    public static string CellHover(ContainerCell cell, bool isPot, string cropName, DateTimeOffset now,
        TimeZoneInfo? zone = null)
    {
        DateTimeOffset Local(DateTimeOffset t) => zone is null ? t.ToOffset(now.Offset) : TimeZoneInfo.ConvertTime(t, zone);

        var name = isPot ? "Pot" : $"Bed {cell.Position + 1}";
        switch (cell.Look)
        {
            case ContainerLook.Unclaimed:
                return $"{name} · Nothing recorded";
            case ContainerLook.Unread:
                return $"{name} · Contents not read yet";
            case ContainerLook.Empty:
                return $"{name} · Empty";
            case ContainerLook.ReadsEmpty:
                return $"{name} · Reads empty";
            case ContainerLook.Dead:
                return $"{cropName} · {name}\n{(cell.ByClock ? "Dead (by clock)" : "Dead")} · clear to replant";
            case ContainerLook.Ripe:
                return $"{cropName} · {name}\n{(cell.ByClock ? "Ripe (by clock)" : "Ripe")}";
        }

        var localNow = Local(now);
        var lines = new List<string>(3) { $"{cropName} · {name} · stage {cell.Stage}" };

        if (CellWaterLine(cell, localNow, Local) is { } waterLine)
            lines.Add(waterLine);

        if (cell.Ripe is { } ripe)
        {
            var suffix = ripe.Provenance == Provenance.Anchored ? "" : " (estimated)";
            lines.Add($"Ripe ~{Range(Local(ripe.Earliest), Local(ripe.Latest))}{suffix}");
        }

        return string.Join("\n", lines);
    }

    private static string? CellWaterLine(ContainerCell cell, DateTimeOffset localNow, Func<DateTimeOffset, DateTimeOffset> local)
    {
        if (cell.SeenFineAt is { } seenFine)
            return $"{(cell.Look == ContainerLook.Dying ? "Dying" : "Water soon")} · seen fine {Ago(local(seenFine), localNow)}";

        switch (cell.Look)
        {
            case ContainerLook.Dying:
                return cell.DiesAt is { } dies && local(dies) > localNow
                    ? $"Dying · dies ~{Clock(local(dies), withDay: true)}"
                    : cell.DiesAt is not null ? "Dying · may already be lost" : "Dying · water now";
            case ContainerLook.Wilting:
                if (cell.WiltShown && (cell.WaterBy is null || local(cell.WaterBy.Value) > localNow))
                    return cell.WiltSeenAt is { } seen ? $"Wilting · seen {Ago(local(seen), localNow)}" : "Wilting · water now";
                if (cell.DiesAt is { } wiltDies)
                    return local(wiltDies) > localNow
                        ? $"Wilting · dies ~{Clock(local(wiltDies), withDay: true)}"
                        : "Wilting · may already be lost";
                return "Wilting · water now";
            case ContainerLook.WaterSoon:
                if (cell.WaterBy is not { } soonBy)
                    return "Water soon";
                var soonRem = local(soonBy) - localNow;
                return soonRem >= TimeSpan.FromMinutes(1)
                    ? $"Water soon · by {Clock(local(soonBy), withDay: true)} ({DurationText(soonRem)})"
                    : "Water soon · water now";
            case ContainerLook.Growing:
                if (cell.WaterBy is { } by)
                {
                    var rem = local(by) - localNow;
                    return rem >= TimeSpan.FromMinutes(1)
                        ? $"Water by {Clock(local(by), withDay: true)} ({DurationText(rem)})"
                        : "Water now";
                }
                if (cell.OutlivedClock)
                    return "Outlived clock · no deadline";
                if (cell.NeverWilts)
                    return "Never wilts";
                return "No watering or sowing recorded";
            default:
                return null;
        }
    }

    /// <summary>A ripe-now mark's label on the lane: "Krakka Root ripe now", "Mirror Apple ripe by the clock".</summary>
    public static string LaneRipeLabel(string who, bool byClock) => $"{who} {(byClock ? "ripe by the clock" : "ripe now")}";

    /// <summary>A ripe-now mark's hover on the lane: "Krakka Root: seen ripe - harvest any time",
    /// "Mirror Apple: ripe by the clock - harvest any time".</summary>
    public static string LaneRipeHover(string crops, bool byClock)
        => $"{crops}: {(byClock ? "ripe by the clock" : "seen ripe")} - harvest any time";

    /// <summary>A card's pot-wilting note (spec ruling 4, rethink slice 19). On the live read in the
    /// room (<paramref name="seenAt"/> null) it says "water now"; away it says when the game last
    /// showed one wilting: "pot wilting (seen 2h ago)", "4 pots wilting (seen 12m ago)".</summary>
    public static string PotsWilting(int count, DateTimeOffset? seenAt, DateTimeOffset now)
    {
        var pots = count == 1 ? "pot wilting" : $"{count} pots wilting";
        return seenAt is { } seen ? $"{pots} (seen {Ago(seen, now)})" : $"{pots} - water now";
    }

    /// <summary>What a card line is about, by kind and place, never by number (spec ruling 23,
    /// ruled 2026-11-10: "I don't really care about which pot, just where that pot is"): "a pot", "a bed
    /// in patch 2"; more than one, the counts: "4 pots", "2 beds, 1 pot".</summary>
    public static string Containers(ContainerCount count) => count.Total == 1
        ? count.Pots == 1 ? "a pot" : count.Patch is { } patch ? $"a bed in patch {patch + 1}" : "a bed"
        : Counts(count);

    /// <summary>The deadline's hover: "A pot wilts at Sun 6:14 pm" (ruled 2026-11-10). Caller
    /// converts <paramref name="at"/> to local time.</summary>
    public static string FirstToWilt(ContainerCount count, DateTimeOffset at)
        => $"{Capital(Containers(count))} {(count.Total == 1 ? "wilts" : "wilt")} at {Clock(at, withDay: true)}";

    /// <summary>The card's worst look and what wears it: "worst: 4 pots, wilting". Null while
    /// nothing asks for water.</summary>
    public static string? Worst(ContainerCount count, ContainerLook thirst, bool byClock = false)
        => Thirst(thirst) is { } word && count.Total > 0
            ? $"worst: {Containers(count)}, {word}{(byClock && thirst != ContainerLook.WaterSoon ? " by the clock" : "")}"
            : null;

    /// <summary>The water bar's hover: whose clock it is and where it starts. "A pot: sown 1d ago, no
    /// watering recorded", "A bed in patch 1: watered 20h ago", and on the seen-fine floor "A pot:
    /// seen fine 10m ago" (never "watered": a bound, not a receipt).</summary>
    public static string WaterFrom(ContainerCount count, bool fromSowing, DateTimeOffset from, DateTimeOffset now,
        bool seenFine = false)
        => $"{Capital(Containers(count))}: "
           + (seenFine ? SeenFine(from, now)
               : fromSowing ? $"sown {Ago(from, now)}, no watering recorded" : $"watered {Ago(from, now)}");

    /// <summary>When the room last showed a pot fine (rethink slice 21, spec ruling 23): "seen fine 10m ago".</summary>
    public static string SeenFine(DateTimeOffset at, DateTimeOffset now) => $"seen fine {Ago(at, now)}";

    /// <summary>The headline of a card whose deadline rests on the seen-fine floor: the act, since
    /// the deadline is the look itself (ruled 2026-11-10: "best thing to do is rewater to be safe").</summary>
    public const string WaterToBeSafe = "water to be safe";

    /// <summary>The card's headline and the dim words beside it. Normally the deadline and its
    /// countdown ("water by tonight ~7:44 pm", "in 27m"); on the seen-fine floor, the act and when the
    /// pots were seen ("water to be safe", "seen fine 10m ago"; "water now" once they may be dying).
    /// Caller converts <paramref name="by"/> and <paramref name="now"/> to local time.</summary>
    public static (string Text, string Aside) Headline(DateTimeOffset by, SeenFineDeadline? seenFine, DateTimeOffset now)
        => seenFine is null
            ? (WaterBy(by, now), Countdown(by, now))
            : (seenFine.MayBeDying ? "water now" : WaterToBeSafe, SeenFine(seenFine.SeenAt, now));

    /// <summary>The headline's hover: what wilts first and when ("A pot wilts at Sun 6:14 pm"); on the
    /// seen-fine floor, "A pot may wilt any time" or, from its dying point, "A pot may be dying".
    /// Caller converts <paramref name="by"/> to local time.</summary>
    public static string HeadlineHover(ContainerCount count, DateTimeOffset by, SeenFineDeadline? seenFine)
        => seenFine is null ? FirstToWilt(count, by)
            : $"{Capital(Containers(count))} may {(seenFine.MayBeDying ? "be dying" : "wilt any time")}";

    /// <summary>The first line of the water drop's hover: the deadline and its countdown, or on the
    /// seen-fine floor the headline's own words. Caller converts both instants to local time.</summary>
    public static string DropHead(DateTimeOffset by, SeenFineDeadline? seenFine, DateTimeOffset now)
        => seenFine is null ? $"{WaterBy(by, now)} ({Countdown(by, now)})" : Headline(by, seenFine, now).Text;

    /// <summary>The headline's hover on a card with no water clock: why there is no deadline.</summary>
    public const string NoDeadline = "no deadline: ripe, flowers, dead, or nothing recorded";

    /// <summary>The card's note for beds and pots with neither a sowing nor a watering on record:
    /// "3 pots with no watering or sowing recorded", "2 beds, 3 pots with no watering or sowing recorded".</summary>
    public static string MissingClockNote(ContainerCount count) => $"{Counts(count)} with no watering or sowing recorded";

    internal static string Counts(ContainerCount count)
        => string.Join(", ", new[] { Plural(count.Beds, "bed"), Plural(count.Pots, "pot") }.OfType<string>());

    private static string? Plural(int n, string word) => n switch
    {
        0 => null,
        1 => $"1 {word}",
        _ => $"{n} {word}s",
    };

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // ------------------------------------------------------------------ the Yields tab (rethink slice 7)

    /// <summary>The Yields tab with no history yet.</summary>
    public const string NoYields = "Nothing planted or harvested on record yet.";

    /// <summary>The Yields tab's header, the record's first day in the reader's time: "SINCE OCT 16".</summary>
    public static string YieldsSince(DateTimeOffset since) => $"SINCE {ShortDay(since).ToUpperInvariant()}";

    /// <summary>The trophy line over the Yields tab (rethink slice 12, words ruled 2026-11-11):
    /// "6 onions harvested, 3 seeds gathered"; a part at zero is left out ("3 seeds gathered"), and
    /// with nothing of either there is no line (null). The onions are the items gathered.</summary>
    public static string? OnionTrophy(OnionTally tally)
    {
        string? onions = tally.Onions switch { 0 => null, 1 => "1 onion harvested", var n => $"{n} onions harvested" };
        string? seeds = tally.Seeds switch { 0 => null, 1 => "1 seed gathered", var n => $"{n} seeds gathered" };
        return (onions, seeds) switch
        {
            (null, null) => null,
            (_, null) => onions,
            (null, _) => seeds,
            _ => $"{onions}, {seeds}",
        };
    }

    public static string Percent(int percent) => $"{percent}%";

    /// <summary>The Crossed cell of a bed crop whose cross was never heard either way.</summary>
    public const string NoCrossHeard = NotHeard;

    /// <summary>A value the plugin never heard either way: a harvest's yield, its cross seed.</summary>
    public const string NotHeard = "-";

    /// <summary>A cross seed by its crop's name; an item the crop table does not know by its id.</summary>
    public static string SeedName(string? cropName, uint seedItem) => cropName ?? $"seed {seedItem}";

    /// <summary>The cross rate's hover: its count, and a caution when it rests on too few harvests.</summary>
    public static string CrossRateHover(CrossRate rate)
        => $"{rate.Crossed} of {Harvests(rate.Heard)} gave a cross seed"
           + (rate.Firm ? "" : $"\nUnder {GardenBoard.FirmRateHarvests} harvests: too few to lean on");

    /// <summary>The Harvested hover when harvests found no sowing on record: they never count as
    /// harvested, but their items (and, on beds, their cross seeds) still count (ruled 2026-11-11).
    /// A bed's reason is the history's start; a pot's key can move, so a pot claims no reason.</summary>
    public static string UnmatchedHover(int unmatched, DateTimeOffset since, bool isPot)
    {
        var one = unmatched == 1;
        var head = $"{unmatched} more {(one ? "harvest has" : "harvests have")} no sowing on record"
                   + (isPot ? "" : $" (sown before {ShortDay(since)})");
        var counts = isPot ? "items" : one ? "items and cross seed" : "items and cross seeds";
        return $"{head};\n{(one ? "its" : "their")} {counts} still count";
    }

    /// <summary>The Gathered hover: how many harvests the total rests on.</summary>
    public static string GatheredHover(int from) => $"from the {Harvests(from)} with a yield recorded";

    private static string Harvests(int n) => n == 1 ? "1 harvest" : $"{n} harvests";

    /// <summary>"Oct 16", the same on every machine.</summary>
    private static string ShortDay(DateTimeOffset at) => at.ToString("MMM d", CultureInfo.InvariantCulture);

    /// <summary>A crop's cross seeds by share: "Sun Lemon 55% · Curiel Root 45%".</summary>
    public static string SeedShares(IEnumerable<SeedShare> seeds, Func<uint, string> name)
        => string.Join(" · ", seeds.Select(s => $"{name(s.SeedItem)} {s.Percent}%"));

    /// <summary>The seed shares' hover: the harvests behind each, "Sun Lemon 17 · Curiel Root 14".</summary>
    public static string SeedCounts(IEnumerable<SeedShare> seeds, Func<uint, string> name)
        => string.Join(" · ", seeds.Select(s => $"{name(s.SeedItem)} {s.Harvests}"));

    // ------------------------------------------------------------------ the Yields tab's splits (rethink slice 8)

    /// <summary>A split row's name in the Crop column, its partner: "beside Krakka Root", "no partner" (its patch held nothing
    /// that crosses with it), "partner not recorded" (no patch at sow on record).</summary>
    public static string PartnerLabel(Partner partner, Func<ushort, string> crop) => partner.Kind switch
    {
        PartnerKind.Beside => $"beside {crop(partner.Species)}",
        PartnerKind.NoPartner => "no partner",
        _ => "partner not recorded",
    };

    /// <summary>The crop name's hover until it splits (ruling 12): the partners its sowings
    /// recorded, by count, and how many recorded none; null when no sowing recorded one.
    /// "Of 95 planted:\nbeside Old World Fig 12 · beside Krakka Root 12 · partner not recorded 71".</summary>
    public static string? PartnerHover(YieldRow row, Func<ushort, string> crop)
    {
        if (row.Partners.Count == 0)
            return null;
        var counts = row.Partners.Select(p => (Label: PartnerLabel(p.Partner, crop), p.Planted)).ToList();
        var rest = row.Planted - row.Partners.Sum(p => p.Planted);
        if (rest > 0)
            counts.Add((PartnerLabel(Partner.NotRecorded, crop), rest));
        return $"Of {row.Planted} planted:\n" + string.Join(" · ", counts.Select(c => $"{c.Label} {c.Planted}"));
    }

    // ------------------------------------------------------------------ the History tab (rethink slice 9)

    /// <summary>The History tab with nothing on record. The history is read at plugin start, before
    /// the window draws, so this always means the record is empty, never that it is still loading.</summary>
    public const string NoHistory = "Nothing planted or harvested on record yet.";

    /// <summary>The History tab when the filters hide every row of a record that has some.</summary>
    public const string NoHistoryMatch = "No plants or harvests match these filters.";

    /// <summary>The line over the rows: "527 on record since Oct 16" with no filter set; with one,
    /// how many of the whole record it lets through ("36 of 527 match", "1 of 527 matches").</summary>
    public static string HistoryCount(int shown, int total, DateTimeOffset since, bool filtered)
        => filtered
            ? $"{shown} of {total} {(shown == 1 ? "matches" : "match")}"
            : $"{total} on record since {ShortDay(since)}";

    /// <summary>A day's heading, open or folded, with how many it holds under the filters: "SAT OCT 31 ·
    /// 118" (rethink slice 24, ruled from the picture). Caller passes the day's local midnight.</summary>
    public static string HistoryDay(DateTimeOffset day, int count)
        => $"{day.ToString("ddd MMM d", CultureInfo.InvariantCulture).ToUpperInvariant()} · {count}";

    /// <summary>A row's time of day in the reader's clock: "6:18 pm". Caller converts to local time first.</summary>
    public static string HistoryTime(DateTimeOffset at) => Clock(at, withDay: false);

    /// <summary>What happened: "planted" or "harvested".</summary>
    public static string HistoryAct(HistoryKind kind) => kind == HistoryKind.Plant ? "planted" : "harvested";

    /// <summary>Where: "FC Estate, patch 3, bed 7"; a pot by its place alone, "Mama's Place, pot" (spec
    /// ruling 23: "I don't really care about which pot, just where that pot is").</summary>
    public static string HistoryWhere(string estate, HistoryEntry row)
        => row.IsPot ? $"{estate}, pot" : $"{estate}, patch {row.PatchOrdinal + 1}, bed {row.BedSlot + 1}";

    /// <summary>Whose hand a row is (<see cref="HandName"/>).</summary>
    public static string HistoryHand(HistoryEntry row, IReadOnlyDictionary<string, string> aliases)
        => HandName(new Hand(row.By), aliases);

    /// <summary>A hand as every screen names it (spec ruling 15, rethink slice 11): "you" for this
    /// install's; a household hand by the alias the player gave it in the settings, else "household"
    /// (<see cref="HandPick.Of"/>).</summary>
    public static string HandName(Hand hand, IReadOnlyDictionary<string, string> aliases)
        => HandPick.Of(hand, aliases) switch
        {
            { Own: true } => You,
            { Alias: { } alias } => alias,
            _ => Household,
        };

    /// <summary>What this install's own hand reads.</summary>
    public const string You = "you";

    /// <summary>What every hand but this install's reads without an alias.</summary>
    public const string Household = "household";

    /// <summary>The Yield cell and whether it draws dim: blank on a plant; the items gathered when
    /// the harvest's yield was heard, else "-" (not heard).</summary>
    public static (string Text, bool Dim) HistoryYield(HistoryEntry row)
        => row.Kind == HistoryKind.Plant ? ("", false)
            : row.Yields is not { Count: > 0 } ? (NotHeard, true)
            : (row.YieldQty.ToString(CultureInfo.InvariantCulture), false);

    /// <summary>The Cross seed cell and whether it draws dim: blank on a plant and on a pot (pots
    /// never cross); on a bed harvest the seed it gave ("Sun Lemon", "Sun Lemon x2"), "no cross"
    /// when the cross was heard and no seed came, "-" when it was not heard either way.</summary>
    public static (string Text, bool Dim) HistoryCross(HistoryEntry row, Func<uint, string> seedName)
    {
        if (row.Kind == HistoryKind.Plant || row.IsPot)
            return ("", false);
        if (row.SeedQty is not { } qty)
            return (NotHeard, true);
        if (qty == 0)
            return ("no cross", true);
        if (row.SeedItem is not { } seed)
            return (NotHeard, true);
        return (qty == 1 ? seedName(seed) : $"{seedName(seed)} x{qty}", false);
    }

    /// <summary>The soil a sowing recorded, for a planted row's 1-line hover: the topsoil table's
    /// name when known, else the game's item name (Potting Soil is in no table), else its id;
    /// null on harvests or when soil was not heard.</summary>
    public static string? HistorySoil(HistoryEntry row, Func<uint, Soil?> topsoil, Func<uint, string?>? itemName = null)
    {
        if (row.Kind != HistoryKind.Plant || row.Soil is not { } soil || soil == 0)
            return null;
        var name = topsoil(soil)?.Name;
        if (string.IsNullOrWhiteSpace(name))
            name = itemName?.Invoke(soil);
        return $"soil: {(string.IsNullOrWhiteSpace(name) ? $"item {soil}" : name.Trim())}";
    }

    /// <summary>The estate filter's first line, which clears it.</summary>
    public const string AllEstates = "All estates";

    /// <summary>The crop filter's first line, which clears it.</summary>
    public const string AllCrops = "All crops";

    /// <summary>The hand filter's lines: "All hands", "You" (this install), each alias as typed
    /// ("Kupo"), "Household" (every household hand with no alias).</summary>
    public static string HandChoice(HandPick? pick) => pick switch
    {
        null => "All hands",
        { Own: true } => "You",
        { Alias: { } alias } => alias,
        _ => "Household",
    };

    /// <summary>The kind filter's lines: "Plants and harvests", "Plants", "Harvests".</summary>
    public static string KindChoice(HistoryKind? kind) => kind switch
    {
        null => "Plants and harvests",
        HistoryKind.Plant => "Plants",
        _ => "Harvests",
    };

    // ------------------------------------------------------------------ the settings window's foreign hands (rethink slice 10; on screen "Household hands")

    /// <summary>The section's heading.</summary>
    public const string ForeignHandsHeading = "Household hands";

    /// <summary>The line under the heading when it lists a hand.</summary>
    public const string HandsIntro = "Name the others who garden with you.";

    /// <summary>The section with no foreign hand on record. True with sync off as well: nothing has
    /// been heard.</summary>
    public const string NoForeignHands =
        "No household hands heard yet. Anyone who gardens with you through household sync shows up here to be named.";

    /// <summary>The alias box's hover.</summary>
    public const string AliasHover = "A nickname for this hand. Left empty, it reads \"household\".\n"
        + "Kept in your settings only, never sent.\n"
        + "Changing the household phrase clears every nickname.";

    /// <summary>The slug's hover (on screen, "the tag").</summary>
    public const string SlugHover = "The tag its receipts carry: a random code, never a name.";

    /// <summary>What tells one hand from another: how many of the history's rows are its and the newest
    /// of them, "382 plants and harvests on record, the last: planted Krakka Root at FC Estate, Nov 7
    /// 6:18 pm."; with one, "1 plant or harvest on record: ..."; a hand only the ledger holds, "No plant
    /// or harvest on record yet." Says "on record", never "last" alone: the history can lag the garden.</summary>
    public static string ForeignHandLine(SeenHand hand, Func<ushort, string> speciesName)
    {
        if (hand.Last is not { } last)
            return "No plant or harvest on record yet.";
        var count = hand.HistoryRows == 1 ? "1 plant or harvest on record:" : $"{hand.HistoryRows} plants and harvests on record, the last:";
        return $"{count} {HistoryAct(last.Entry.Kind)} {speciesName(last.Entry.Species)} at {last.EstateName}, "
               + $"{ShortDay(last.LocalAt)} {Clock(last.LocalAt, withDay: false)}.";
    }

    /// <summary>The one member here no player reads: the Recon tab's instrument line, drawn only in Debug
    /// builds (kept here for its literal-text test). How many household receipts the ledger keeps parked,
    /// waiting for their bed or pot to be minted here, "parked receipts: 3"; none reads "parked receipts:
    /// 0", never a missing line. The number form needs no singular. Takes the ledger, not a count, so the
    /// tests pin which list it counts.</summary>
    public static string ParkedReceipts(LedgerStore ledger)
        => $"parked receipts: {ledger.ForeignHold.Count}";
}
