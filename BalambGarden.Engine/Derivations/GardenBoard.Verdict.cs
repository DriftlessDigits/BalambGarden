using BalambGarden.Engine.Census;
using BalambGarden.Engine.Domain;
using BalambGarden.Engine.Ledger;

namespace BalambGarden.Engine.Derivations;

/// <summary>One sentence about the whole garden, plus the window it quoted (null when it
/// quoted none). The window rides alongside rather than baked into the text so the surface
/// can print its uncertain provenance marker when applicable.</summary>
public sealed record GardenVerdict(string Text, EtaWindow? Window = null);

public static partial class GardenBoard
{
    /// <summary>The summary line above the tabs: across every covered estate, the worst thing
    /// that wants a human (thirst outranks ripeness), or the next ripe window when nothing needs
    /// attention. Derived straight from <see cref="Cards"/> so cards and headline never disagree.</summary>
    public static GardenVerdict Verdict(
        IReadOnlyList<EstateRecord> estates,
        IReadOnlyList<ClaimedBed> beds,
        AccessRoster roster,
        DomainTables tables,
        DateTimeOffset now,
        Standing? standing = null,
        Func<EtaWindow, string>? formatWindow = null,
        Func<ClaimedBed, bool>? held = null)
        => Verdict(Cards(estates, beds, roster, tables, now, standing, held), formatWindow);

    /// <summary>The summary line derived directly from already-computed <paramref name="cards"/>.</summary>
    public static GardenVerdict Verdict(
        IReadOnlyList<VisitCard> cards,
        Func<EtaWindow, string>? formatWindow = null)
    {
        formatWindow ??= w => WindowFormat.Range(w.Earliest, w.Latest);

        var planted = cards.Any(HasPlantedContainer);
        if (!planted)
            return new GardenVerdict("Nothing planted anywhere yet.");

        if (ThirstVerdict(cards) is { } thirst)
            return thirst;

        if (RipeVerdict(cards) is { } ripe)
            return ripe;

        var next = cards
            .SelectMany(c => c.Ripe)
            .Select(g => g.Window)
            .OrderBy(w => w.Earliest)
            .FirstOrDefault();

        if (next is null)
            return new GardenVerdict("Nothing needs you right now.");

        var formatted = formatWindow(next);
        var prefix = formatted.StartsWith("any time now", StringComparison.Ordinal) ? "" : "~";
        return new GardenVerdict($"Nothing to do but wait - next window {prefix}{formatted}", next);
    }

    private static bool HasPlantedContainer(VisitCard card)
        => card.Patches.SelectMany(p => p.Cells)
            .Any(c => c.Bed is not null && c.Look is not (ContainerLook.Empty or ContainerLook.Unclaimed));

    private static GardenVerdict? ThirstVerdict(IReadOnlyList<VisitCard> cards)
    {
        var thirsty = cards
            .SelectMany(card => card.Patches.Select(patch => (
                Card: card,
                Patch: patch,
                Thirsty: patch.Cells.Count(c => c.Look is ContainerLook.WaterSoon or ContainerLook.Wilting or ContainerLook.Dying),
                Dying: patch.Cells.Count(c => c.Look == ContainerLook.Dying))))
            .Where(g => g.Thirsty > 0)
            .OrderByDescending(g => g.Dying)
            .ThenByDescending(g => g.Thirsty)
            .ToList();

        if (thirsty.Count == 0)
            return null;

        var lead = thirsty[0];
        var where = lead.Patch.IsPots
            ? $"{Plural(lead.Thirsty, "pot")} thirsty at {lead.Card.Estate.DisplayName}"
            : $"Patch {lead.Patch.Ordinal!.Value + 1} at {lead.Card.Estate.DisplayName}: {Plural(lead.Thirsty, "bed")} thirsty";
        if (lead.Dying > 0)
            where += $" ({lead.Dying} critical)";

        var elsewhere = thirsty.Skip(1).Sum(g => g.Thirsty);
        if (elsewhere > 0)
            where += $" · {elsewhere} more thirsty elsewhere";

        return new GardenVerdict(where);
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static GardenVerdict? RipeVerdict(IReadOnlyList<VisitCard> cards)
    {
        var ripe = cards
            .Select(card =>
            {
                var cells = card.Patches.SelectMany(p => p.Cells)
                    .Where(c => c.Look == ContainerLook.Ripe)
                    .ToList();
                return (
                    Card: card,
                    Counts: ContainerCount.Of(cells),
                    ByClock: cells.Count(c => c.ByClock));
            })
            .Where(r => r.Counts.Total > 0)
            .OrderByDescending(r => r.Counts.Total)
            .ToList();

        if (ripe.Count == 0)
            return null;

        var lead = ripe[0];
        var text = $"{WindowFormat.Counts(lead.Counts)} ripe at {lead.Card.Estate.DisplayName}{ByClockSuffix(lead.ByClock)}";
        var elsewhere = ripe.Skip(1).Sum(r => r.Counts.Total);
        if (elsewhere > 0)
            text += $" · {elsewhere} more ripe elsewhere{ByClockSuffix(ripe.Skip(1).Sum(r => r.ByClock))}";

        return new GardenVerdict(text);
    }

    private static string ByClockSuffix(int count) => count > 0 ? $" ({count} by the clock)" : "";

    /// <summary>The one chat line the plugin ever speaks unprompted on arriving at a covered estate.
    /// Null = silence. Derived from the same <see cref="VisitCard"/> model as the Garden tab so
    /// pots and beds are named honestly and pot thirst is warned about.</summary>
    public static string? ArrivalNudge(
        EstateKey estate,
        IReadOnlyList<EstateRecord> estates,
        IReadOnlyList<ClaimedBed> beds,
        AccessRoster roster,
        DomainTables tables,
        DateTimeOffset now,
        string label = "Balamb",
        Standing? standing = null,
        Func<ClaimedBed, bool>? held = null)
    {
        var card = Cards(estates, beds, roster, tables, now, standing, held)
            .FirstOrDefault(c => c.Estate.Key == estate);
        return card is null ? null : ArrivalNudge(card, label);
    }

    /// <summary>The arrival nudge derived from one estate's <see cref="VisitCard"/>.</summary>
    public static string? ArrivalNudge(VisitCard card, string label = "Balamb")
    {
        var cells = card.Patches.SelectMany(p => p.Cells).Where(c => c.Bed is not null).ToList();
        var thirsty = ContainerCount.Of(
            cells.Where(c => c.Look is ContainerLook.WaterSoon or ContainerLook.Wilting or ContainerLook.Dying));
        var ripe = ContainerCount.Of(cells.Where(c => c.Look == ContainerLook.Ripe));

        if (thirsty.Total == 0 && ripe.Total == 0)
            return null;

        var parts = new List<string>(2);
        if (thirsty.Total > 0)
            parts.Add($"{WindowFormat.Counts(thirsty)} thirsty here");
        if (ripe.Total > 0)
            parts.Add($"{WindowFormat.Counts(ripe)} ripe");

        var line = string.Join(", ", parts);
        return label.Length > 0 ? $"{label}: {line}" : line;
    }
}
