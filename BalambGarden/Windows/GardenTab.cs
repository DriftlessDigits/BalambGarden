using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Ledger;
using BalambGarden.Chains;
using BalambGarden.Game;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BalambGarden.Windows;

/// <summary>
/// The Garden tab: one card per planted estate (plus the here card even when empty), most
/// urgent first, each leading with its water deadline. Everything on it comes from
/// <see cref="GardenBoard"/>; this file only draws - the order, the deadlines, the missing clocks,
/// the groups, the card's thirst, every container's look and what each container's menu offers are
/// the board's. The card of the estate the player stands at (the here card, ruling 18) carries the
/// verbs: Tend All / Water All and Replant ripe on it, clicks on empty containers open the
/// non-modal Plant pop-up, clicks on a patch open its menu (incl. the non-modal Cycle pop-up), and
/// clicks on growing/ripe containers open their menu (<see cref="Chains.GardenVerbs"/>); every
/// other card carries Teleport, fired only by its click, and every card carries Rename. Every
/// colour value comes from <see cref="Palette"/>; plain ImGui text keeps the theme's colour.
/// </summary>
internal static class GardenTab
{
    private const float CardPad = 10f;
    private const float CellGap = 3f;
    private const float PictureGap = 14f;
    private const float HeadlineScale = 1.35f;

    /// <summary>The here card's picture is this much larger (ruling 18: it grows).</summary>
    private const float HereScale = 1.5f;

    /// <summary>What the game puts in front of the player at the here card, read once a frame:
    /// the patches outside, the pots inside, and whether Balamb acts here at all.</summary>
    private sealed record HereObjects(EstateRecord Estate, List<PatchGroup> Patches, List<PotObject> Pots,
        bool Covered);

    /// <summary>A press's refusal, said on the here card for a few seconds (a refusal starts no run,
    /// so it has no run log line to live in).</summary>
    private static string notice = "";
    private static DateTime noticeUntil;

    public static void Draw(Plugin plugin, EstateKey? here, IReadOnlyList<VisitCard> cards, DateTimeOffset now,
        MainWindow host)
    {
        using var tab = ImRaii.TabItem("Garden###garden");
        if (!tab.Success)
            return;

        ImGui.Spacing();
        if (cards.Count == 0)
        {
            ImGui.TextDisabled("Nothing planted anywhere on your teleport list that Balamb has seen.");
            return;
        }

        foreach (var card in cards)
        {
            DrawCard(plugin, card, card.Estate.Key == here ? ObjectsAt(plugin, card.Estate) : null, now, host);
            ImGui.Spacing();
        }

        DrawLanes(cards, now);
    }

    private static HereObjects ObjectsAt(Plugin plugin, EstateRecord estate)
    {
        var inside = EstateSensor.IsInside();
        return new HereObjects(estate,
            !inside && !estate.Key.IsIndoorOnly ? ObjectSensor.Patches() : [],
            inside ? ObjectSensor.AllPots() : [],
            plugin.ArrivalMapWatcher.CoveredHere);
    }

    // ------------------------------------------------------------------ the timeline lanes

    private const float LaneLabelWidth = 120f;

    /// <summary>"The next six days" under the cards (ruling 17): one lane per card in card order,
    /// the water bar from <see cref="TimelineLane.WaterFrom"/> to the card's deadline drop, the ripe
    /// marks on a beds row and a pots row, a line per local midnight and one for now. The span and
    /// every mark are the board's; this only places them.</summary>
    private static void DrawLanes(IReadOnlyList<VisitCard> cards, DateTimeOffset now)
    {
        ImGui.Spacing();
        ImGui.TextDisabled("THE NEXT SIX DAYS");

        var span = GardenBoard.Span(now);
        var line = ImGui.GetTextLineHeight();
        var laneHeight = line * 3.2f;
        var left = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var trackX = left.X + LaneLabelWidth;
        var trackWidth = MathF.Max(width - LaneLabelWidth, 1f);
        float X(DateTimeOffset t) => trackX + trackWidth
            * (float)Math.Clamp((t - span.From).TotalSeconds / (span.To - span.From).TotalSeconds, 0d, 1d);

        var draw = ImGui.GetWindowDrawList();
        var midnights = span.Midnights(TimeZoneInfo.Local);

        // Day heads.
        foreach (var midnight in midnights)
            draw.AddText(new Vector2(X(midnight) + 4f, left.Y), ImGui.ColorConvertFloat4ToU32(Palette.TextDim),
                WindowFormat.DayHead(midnight));
        var lanesTop = left.Y + line;
        var lanesBottom = lanesTop + laneHeight * cards.Count;

        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            using var id = ImRaii.PushId(card.Estate.Key.BindingKey(0));
            var top = lanesTop + laneHeight * i;
            draw.AddLine(new Vector2(left.X, top + laneHeight), new Vector2(left.X + width, top + laneHeight),
                ImGui.ColorConvertFloat4ToU32(Palette.DayLine));
            draw.PushClipRect(new Vector2(left.X, top), new Vector2(trackX - 4f, top + laneHeight), true);
            draw.AddText(new Vector2(left.X + 4f, top + line * 0.2f), ImGui.GetColorU32(ImGuiCol.Text), card.Estate.DisplayName);
            draw.PopClipRect();

            foreach (var midnight in midnights)
                draw.AddLine(new Vector2(X(midnight), top), new Vector2(X(midnight), top + laneHeight),
                    ImGui.ColorConvertFloat4ToU32(Palette.DayLine));

            DrawWaterBar(card, top, line, X, now);

            DrawRowMarks(card, LaneRow.Beds, top + line * 1.15f, line * 0.7f, trackX, trackX + trackWidth, X);
            DrawRowMarks(card, LaneRow.Pots, top + line * 2.15f, line * 0.7f, trackX, trackX + trackWidth, X);
        }

        draw.AddLine(new Vector2(X(now), lanesTop), new Vector2(X(now), lanesBottom),
            ImGui.ColorConvertFloat4ToU32(Palette.NowLine), 2f);

        // The hovers placed the cursor where they sat; one item spanning the lanes tells the
        // window how tall they are.
        ImGui.SetCursorScreenPos(left);
        ImGui.Dummy(new Vector2(width, lanesBottom - left.Y));
    }

    /// <summary>The thin bar from the watering (or sowing) of the bed or pot that sets the card's
    /// deadline to the drop at that deadline, coloured by the card's thirst like the headline. No
    /// clock, no bar.</summary>
    private static void DrawWaterBar(VisitCard card, float top, float line, Func<DateTimeOffset, float> x, DateTimeOffset now)
    {
        if (card.WaterBy is not { } by || card.Lane.WaterFrom is not { } from)
            return;

        var draw = ImGui.GetWindowDrawList();
        var colour = ImGui.ColorConvertFloat4ToU32(ThirstColour(card.Thirst) ?? Palette.ClockFine);
        var y = top + line * 0.5f;
        draw.AddRectFilled(new Vector2(x(from), y - 2.5f), new Vector2(x(by), y + 2.5f), colour, 2.5f);

        // The drop: a round bottom with a point on top, at the deadline.
        var drop = new Vector2(x(by), y);
        var r = line * 0.28f;
        draw.AddCircleFilled(drop + new Vector2(0, r * 0.4f), r, colour);
        draw.AddTriangleFilled(drop + new Vector2(-r * 0.9f, 0), drop + new Vector2(r * 0.9f, 0), drop + new Vector2(0, -r * 1.6f), colour);

        ImGui.SetCursorScreenPos(drop - new Vector2(r, r * 1.6f));
        ImGui.InvisibleButton("drop", new Vector2(r * 2, r * 3));
        if (ImGui.IsItemHovered())
        {
            var localBy = by.ToLocalTime();
            var localNow = now.ToLocalTime();
            ImGui.SetTooltip($"{WindowFormat.WaterBy(localBy, localNow)} ({WindowFormat.Countdown(localBy, localNow)})"
                             + "\n" + WindowFormat.WaterFrom(card.FirstToWilt, card.Lane.FromSowing, from, now)
                             + WorstLine(card));
        }
    }

    /// <summary>The card's worst look and what wears it, for the headline and drop hovers, on a line
    /// of its own; empty while nothing here asks for water.</summary>
    private static string WorstLine(VisitCard card)
        => WindowFormat.Worst(card.Worst, card.Thirst, card.WorstByClock) is { } line ? $"\n{line}" : "";

    /// <summary>Draws every ripe mark on one row (<see cref="LaneRow.Beds"/> or <see cref="LaneRow.Pots"/>)
    /// with uniform horizontal label collision guards across all mark kinds: shapes keep their true
    /// time position (with a second dot at the now line nudged past the first label), and labels never
    /// overlap an adjacent mark's label or get clipped on their left edge.</summary>
    private static void DrawRowMarks(VisitCard card, LaneRow row, float y, float height, float trackX, float right,
        Func<DateTimeOffset, float> x)
    {
        var marks = card.Lane.Marks.Where(m => m.Row == row).OrderBy(m => m.From).ThenBy(m => m.Kind).ToList();
        if (marks.Count == 0)
            return;

        var draw = ImGui.GetWindowDrawList();
        var ripe = ImGui.ColorConvertFloat4ToU32(Palette.Ripe);
        var textY = y + (height - ImGui.GetTextLineHeight()) / 2;

        // Raw time-axis extents for every mark on the row so earlier labels can detect collisions
        // with upcoming marks cleanly.
        (float Min, float Max) RawSpan(LaneMark m)
        {
            var mx0 = x(m.From);
            return m.Kind switch
            {
                LaneMarkKind.Tick => (mx0 - 2f, mx0 + 2f),
                LaneMarkKind.RipeNow or LaneMarkKind.RipeByClock => (mx0 - height / 2, mx0 + height / 2),
                _ => (mx0, MathF.Max(x(m.To), mx0 + 4f)),
            };
        }

        var rawSpans = marks.Select(RawSpan).ToList();
        var layout = new List<(LaneMark Mark, Vector2 Min, Vector2 Max, string Label, float LabelX, float ClipLeft, string Crops)>(marks.Count);

        var leftFree = trackX;
        for (var i = 0; i < marks.Count; i++)
        {
            var mark = marks[i];
            var x0 = x(mark.From);
            var x1 = x(mark.To);
            // What is ripe now, seen and by the clock, both sit at the now line: nudge the second
            // dot past the first one's label so the two dots do not overlap.
            if (mark.Kind == LaneMarkKind.RipeByClock && layout.Any(e => e.Mark.Kind == LaneMarkKind.RipeNow))
                x0 = MathF.Max(x0, leftFree + 6f + height / 2);

            Vector2 min, max;
            switch (mark.Kind)
            {
                case LaneMarkKind.Tick:
                    (min, max) = (new Vector2(x0 - 2f, y), new Vector2(x0 + 2f, y + height));
                    break;
                case LaneMarkKind.RipeNow or LaneMarkKind.RipeByClock:
                    (min, max) = (new Vector2(x0 - height / 2, y), new Vector2(x0 + height / 2, y + height));
                    break;
                default:
                    (min, max) = (new Vector2(x0, y), new Vector2(MathF.Max(x1, x0 + 4f), y + height));
                    break;
            }

            var crops = string.Join(" + ", mark.Crops.Select(c => Plugin.Tables.SpeciesName(c)));
            var who = mark.Row == LaneRow.Pots ? $"pots ({crops})" : crops;
            var label = mark.Group is not null
                ? who
                : WindowFormat.LaneRipeLabel(who, mark.Kind == LaneMarkKind.RipeByClock);
            var labelWidth = ImGui.CalcTextSize(label).X;

            var rightX = MathF.Max(max.X + 5f, leftFree + 6f);
            for (var j = i + 1; j < marks.Count; j++)
            {
                var next = rawSpans[j];
                if (next.Max - next.Min <= height + 2f && next.Min >= rightX - 2f && next.Min <= rightX + 12f)
                    rightX = MathF.Max(rightX, next.Max + 5f);
            }

            var leftX = min.X - 5f - labelWidth;
            var leftClear = leftX >= leftFree + 5f
                && layout.All(prev => prev.Max.X <= leftX || prev.Min.X >= min.X)
                && rawSpans.Skip(i + 1).All(next => next.Max <= leftX || next.Min >= min.X);
            var hitsLater = rawSpans.Skip(i + 1).Any(next => next.Min < rightX + labelWidth && next.Max > rightX);
            var placeLeft = leftClear && (rightX + labelWidth > right || hitsLater);

            var labelX = placeLeft ? leftX : rightX;
            layout.Add((mark, min, max, label, labelX, leftFree, crops));
            leftFree = MathF.Max(leftFree, MathF.Max(labelX + labelWidth, max.X));
        }

        // Draw shapes first, then labels, so no tick or dot obscures label text.
        for (var i = 0; i < layout.Count; i++)
        {
            var (mark, min, max, _, _, _, crops) = layout[i];
            switch (mark.Kind)
            {
                case LaneMarkKind.Tick:
                    draw.AddRectFilled(min, max, ripe, 1f);
                    break;
                case LaneMarkKind.RipeNow:
                    draw.AddCircleFilled((min + max) / 2, height / 2, ripe);
                    break;
                case LaneMarkKind.RipeByClock:
                    draw.AddCircle((min + max) / 2, height / 2 - 1f, ripe, 0, 2f);
                    break;
                default:
                    draw.AddRectFilled(min, max, ripe, height / 2);
                    if (mark.Kind == LaneMarkKind.EstimatedBand)
                        Stripes(draw, min, max, ImGui.ColorConvertFloat4ToU32(Palette.RipeStripe));
                    break;
            }

            ImGui.SetCursorScreenPos(min);
            ImGui.InvisibleButton($"m{(int)mark.Row}-{mark.From.ToUnixTimeSeconds()}-{i}", Vector2.Max(max - min, new Vector2(4f, 4f)));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(mark.Group is { } group
                    ? string.Join("\n\n", group.Crops.Select(c => $"{Plugin.Tables.SpeciesName(c.Species)}: {WindowText.WindowTooltip(c.Window)}"))
                    : WindowFormat.LaneRipeHover(crops, mark.Kind == LaneMarkKind.RipeByClock));
        }

        foreach (var (_, _, _, label, labelX, clipLeft, _) in layout)
        {
            draw.PushClipRect(new Vector2(clipLeft, y - height), new Vector2(right, y + height * 2), true);
            draw.AddText(new Vector2(labelX, textY), ImGui.ColorConvertFloat4ToU32(Palette.RipeInk), label);
            draw.PopClipRect();
        }
    }

    /// <summary>Diagonal stripes across a band, clipped to it: estimated, not bracketed.</summary>
    private static void Stripes(ImDrawListPtr draw, Vector2 min, Vector2 max, uint colour)
    {
        draw.PushClipRect(min, max, true);
        var h = max.Y - min.Y;
        for (var sx = min.X - h; sx < max.X; sx += 6f)
            draw.AddLine(new Vector2(sx, max.Y), new Vector2(sx + h, min.Y), colour, 2f);
        draw.PopClipRect();
    }

    // ------------------------------------------------------------------ the card

    private static void DrawCard(Plugin plugin, VisitCard card, HereObjects? here, DateTimeOffset now, MainWindow host)
    {
        using var id = ImRaii.PushId(card.Estate.Key.BindingKey(0));
        var draw = ImGui.GetWindowDrawList();
        var width = ImGui.GetContentRegionAvail().X;
        var top = ImGui.GetCursorScreenPos();

        ImGui.Dummy(new Vector2(0, CardPad * 0.8f));
        ImGui.Indent(CardPad);
        using (ImRaii.Group())
        {
            DrawCardHeader(plugin, card.Estate, here is not null, host);
            ImGui.Dummy(new Vector2(0, 2));
            DrawHeadline(card, now);
            ImGui.Dummy(new Vector2(0, 2));
            DrawNotes(card, now);
            DrawRipe(card, now);
            if (here is not null)
                DrawHereButtons(plugin, card, here);
            ImGui.Dummy(new Vector2(0, 4));
            DrawPictures(plugin, card, here, now, host);
        }
        ImGui.Unindent(CardPad);
        ImGui.Dummy(new Vector2(0, CardPad * 0.8f));

        var bottom = ImGui.GetItemRectMax().Y;
        draw.AddRect(top, new Vector2(top.X + width, bottom),
            ImGui.ColorConvertFloat4ToU32(here is null ? Palette.Frame : Palette.HereFrame), 4f, ImDrawFlags.None,
            here is null ? 1f : 2f);
    }

    private static void DrawCardHeader(Plugin plugin, EstateRecord estate, bool isHere, MainWindow host)
    {
        if (host.DrawRenameInput(estate))
            return;

        ImGui.TextUnformatted(estate.DisplayName);
        if (isHere)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("· you are here");
        }
        else
        {
            DrawTeleport(plugin, estate);
        }

        ImGui.SameLine(0f, 10f);
        if (ImGui.SmallButton("Rename"))
            host.BeginRename(estate);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Rename this estate");
    }

    // ------------------------------------------------------------------ the here card's verbs

    /// <summary>Teleport, on every card but the here card (ruling 18), firing only on its click
    /// (<see cref="EstatePort"/>'s law). It exists only when the game's own teleport list uniquely
    /// names the estate; the cast gate is the game's own answer.</summary>
    private static void DrawTeleport(Plugin plugin, EstateRecord estate)
    {
        if (EstatePort.FindFor(estate.Key) is not { } dest)
            return;

        var ready = EstatePort.Castable(out var why);
        ImGui.SameLine(0f, 10f);
        using (ImRaii.Disabled(!ready || plugin.AnyChainBusy))
        {
            if (ImGui.SmallButton("Teleport"))
                EstatePort.Fire(dest, estate.DisplayName);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(plugin.AnyChainBusy
                ? "a chain is running - teleporting would strand it"
                : ready
                    ? $"Teleport to {estate.DisplayName} ({dest.GilCost:N0} gil)"
                    : why);
    }

    /// <summary>The here card's buttons: outside, Tend All over the patches in reach and a
    /// Replant ripe per patch in reach holding something ripe (the cycle runs one patch at a time);
    /// inside, the pots' Water All and Replant ripe. Each claims what the press will act on and
    /// greys while a run goes.</summary>
    private static void DrawHereButtons(Plugin plugin, VisitCard card, HereObjects here)
    {
        using (ImRaii.Disabled(plugin.AnyChainBusy || !here.Covered))
        {
            if (here.Patches.Count > 0)
                DrawPatchButtons(plugin, card, here);
            else if (here.Pots.Count > 0)
                DrawPotButtons(plugin, card, here);
        }

        if (notice.Length > 0 && DateTime.UtcNow < noticeUntil)
            ImGui.Text(notice);
    }

    private static void DrawPatchButtons(Plugin plugin, VisitCard card, HereObjects here)
    {
        var estate = here.Estate.Key;
        var inReach = here.Patches.Where(p => p.InReach).OrderBy(p => p.Ordinal).ToList();
        if (inReach.Count == 0)
        {
            ImGui.TextDisabled("No beds in reach - walk to a patch.");
            return;
        }

        var sweep = inReach.Select(p => (Patch: p, Beds: plugin.Verbs.SweepBeds(estate, p))).ToList();
        var totalBeds = sweep.Sum(s => s.Beds.Count);
        var drewOne = false;
        if (totalBeds == 0)
            ImGui.TextDisabled("Every bed in reach is ripe or empty - nothing to water.");
        else
        {
            var names = string.Join(", ", sweep.Select(s => s.Patch.Ordinal + 1));
            var word = inReach.Count > 1 ? "Patches" : "Patch";
            if (ImGui.Button($"Tend All ({word} {names} · {totalBeds} beds)"))
                plugin.Verbs.TendMany(sweep.SelectMany(s => s.Beds).ToList());
            Tip(plugin, here, "Waters every growing bed of every patch in reach:\n" + string.Join("\n",
                here.Patches.OrderBy(p => p.Ordinal).Select(p =>
                {
                    if (!p.InReach)
                        return $"Patch {p.Ordinal + 1} - out of reach ({p.Distance:F1}y)";
                    var visiting = sweep.FirstOrDefault(s => s.Patch == p).Beds?.Count ?? 0;
                    var left = p.Beds.Count - visiting;
                    return $"Patch {p.Ordinal + 1} - in reach ({visiting} beds"
                        + (left > 0 ? $"; {left} ripe/empty skipped)" : ")");
                })));
            drewOne = true;
        }

        foreach (var patch in inReach.Where(p => GardenVerbs.AnyRipeOnCard(card, p.Ordinal)))
        {
            if (drewOne)
                ImGui.SameLine();
            drewOne = true;
            if (ImGui.Button($"Replant ripe (patch {patch.Ordinal + 1})##replant{patch.Ordinal}")
                && plugin.Verbs.ReplantPatch(estate, patch) is { } refusal)
                Notice(refusal);
            Tip(plugin, here, ReplantPatchTip);
        }
    }

    private static void DrawPotButtons(Plugin plugin, VisitCard card, HereObjects here)
    {
        var waterable = plugin.Verbs.WaterablePots(here.Pots);
        var ripeInReach = GardenVerbs.AnyRipePotOnCardInReach(card, here.Pots);
        if (waterable.Count > 0)
        {
            var word = waterable.Count > 1 ? "pots" : "pot";
            if (ImGui.Button($"Water All ({waterable.Count} {word})"))
                plugin.Verbs.WaterPots(waterable);
            Tip(plugin, here, "Water every planted pot in reach, one run.");
        }

        if (!ripeInReach)
            return;
        if (waterable.Count > 0)
            ImGui.SameLine();
        if (ImGui.Button("Replant ripe##pots") && plugin.Verbs.ReplantPots(GardenVerbs.RecordsAt(here.Estate.Key)) is { } refusal)
            Notice(refusal);
        Tip(plugin, here, "Harvest + replant every ripe pot with the same plant."
            + "\nSeed comes from its species, soil from your bags.");
    }

    private const string ReplantPatchTip = "Harvest + replant every ripe bed with the same crop."
        + "\nSeeds from the ledger, topsoil from your bags. Beds still"
        + "\ngrowing are left alone.";

    /// <summary>A button's hover: the run that greys it, the ground Balamb does not act on, else its own words.</summary>
    private static void Tip(Plugin plugin, HereObjects here, string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        ImGui.SetTooltip(plugin.AnyChainBusy ? "a run is going - one chain at a time"
            : !here.Covered ? GardenVerbs.NotCoveredRefusal
            : text);
    }

    private static void Notice(string text)
    {
        notice = text;
        noticeUntil = DateTime.UtcNow.AddSeconds(6);
    }

    /// <summary>A patch's menu: Water Patch over its sweep, Replant ripe when ripe, and Cycle...
    /// to open the non-modal patch planner; out of reach, how far away it is.</summary>
    private static void DrawPatchMenu(Plugin plugin, VisitCard card, HereObjects here, int ordinal, MainWindow host)
    {
        ImGui.TextDisabled($"Patch {ordinal + 1}");
        var patch = here.Patches.FirstOrDefault(p => p.Ordinal == ordinal);
        if (patch is not { InReach: true })
        {
            ImGui.TextDisabled(patch is null ? "walk closer" : $"{patch.Distance:F1}y away - walk closer");
            return;
        }

        using (ImRaii.Disabled(plugin.AnyChainBusy || !here.Covered))
        {
            var sweep = plugin.Verbs.SweepBeds(here.Estate.Key, patch);
            var hasSweep = sweep.Count > 0;
            if (!hasSweep)
                ImGui.TextDisabled("ripe or empty - nothing to water");
            else if (ImGui.SmallButton("Water Patch"))
            {
                plugin.Verbs.TendMany(sweep);
                ImGui.CloseCurrentPopup();
            }

            var hasRipe = GardenVerbs.AnyRipeOnCard(card, ordinal);
            if (hasRipe)
            {
                if (hasSweep)
                    ImGui.SameLine();
                if (ImGui.SmallButton("Replant ripe"))
                {
                    if (plugin.Verbs.ReplantPatch(here.Estate.Key, patch) is { } refusal)
                        Notice(refusal);
                    ImGui.CloseCurrentPopup();
                }
                Tip(plugin, here, ReplantPatchTip);
            }

            if (hasSweep || hasRipe)
                ImGui.SameLine();
            if (ImGui.SmallButton("Cycle..."))
            {
                host.OpenCyclePatch(here.Estate.Key, ordinal);
                ImGui.CloseCurrentPopup();
            }
            Tip(plugin, here, "Harvest and replant beds in this patch with the soil and seeds you pick.");
        }
    }

    /// <summary>A bed's or pot's menu: the presses its state allows (<see cref="GardenBoard.VerbsFor"/>),
    /// on the object in front of the player; out of reach, how far away it is; plus Retire for any
    /// recorded container.</summary>
    private static void DrawCellMenu(Plugin plugin, PatchPicture picture, ContainerCell cell, HereObjects here,
        MainWindow host)
    {
        ImGui.TextDisabled(MenuTitle(picture, cell));
        var verbs = GardenBoard.VerbsFor(cell);
        var drewAction = false;
        if (verbs.Count == 0)
        {
            if (cell.Look is ContainerLook.Empty or ContainerLook.ReadsEmpty)
            {
                if (ImGui.SmallButton("Plant..."))
                {
                    OpenPlantForCell(here, picture, cell, host);
                    ImGui.CloseCurrentPopup();
                }
                drewAction = true;
            }
        }
        else
        {
            using (ImRaii.Disabled(plugin.AnyChainBusy || !here.Covered))
            {
                if (picture.IsPots)
                    DrawPotMenu(plugin, cell, verbs, here, host);
                else
                    DrawBedMenu(plugin, picture.Ordinal!.Value, cell, verbs, here);
            }
            drewAction = true;
        }

        if (cell.Bed is { } record)
        {
            if (drewAction)
                ImGui.Separator();
            var retireKey = $"retire:{record.Estate.BindingKey(record.IsPot ? 1 : 0)}:{record.MapKey}:{record.BedSlot}";
            if (host.ArmedButton(retireKey, "Retire", "Retire - sure?", small: true))
            {
                GardenVerbs.RetireContainer(record);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Hide this container from cards and timelines.\nKeeps its ledger record and history; a sowing or living sighting brings it back.");
        }
    }

    private static void DrawBedMenu(Plugin plugin, int ordinal, ContainerCell cell, IReadOnlyList<CellVerb> verbs,
        HereObjects here)
    {
        var patch = here.Patches.FirstOrDefault(p => p.Ordinal == ordinal);
        var bed = patch?.Beds.FirstOrDefault(b => b.Gimmick.BedIndex == cell.Position);
        if (patch is null || bed is not { InReach: true } target)
        {
            ImGui.TextDisabled(bed is { } far ? $"{far.Distance:F1}y away - walk closer"
                : patch is not null ? $"{patch.Distance:F1}y away - walk closer" : "walk closer");
            return;
        }

        VerbButtons(verbs, "Tend", verb => verb switch
        {
            CellVerb.Tend => Started(() => plugin.Verbs.TendOne(target)),
            CellVerb.Harvest => plugin.Verbs.HarvestBed(patch, cell.Position),
            _ => plugin.Verbs.ReplantBed(here.Estate.Key, patch, cell.Position),
        });
    }

    /// <summary>A menu's presses in one row; a press runs its verb, closes the menu, and shows the
    /// verb's refusal on the card if it had one. <paramref name="tendWord"/> is a pot's "Water".</summary>
    private static void VerbButtons(IReadOnlyList<CellVerb> verbs, string tendWord, Func<CellVerb, string?> press)
    {
        for (var i = 0; i < verbs.Count; i++)
        {
            if (i > 0)
                ImGui.SameLine();
            var word = verbs[i] switch { CellVerb.Tend => tendWord, CellVerb.Harvest => "Harvest", _ => "Replant" };
            if (!ImGui.SmallButton(word))
                continue;
            if (press(verbs[i]) is { } refusal)
                Notice(refusal);
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary>A verb that always starts its run: no refusal to show.</summary>
    private static string? Started(Action start)
    {
        start();
        return null;
    }

    private static void DrawPotMenu(Plugin plugin, ContainerCell cell, IReadOnlyList<CellVerb> verbs, HereObjects here,
        MainWindow host)
    {
        var found = here.Pots.FindIndex(p => p.MapKey == cell.Position);
        if (found < 0 || !here.Pots[found].InReach)
        {
            ImGui.TextDisabled(found >= 0 ? $"{here.Pots[found].Distance:F1}y away - walk closer" : "walk closer");
            return;
        }

        var pot = here.Pots[found];
        VerbButtons(verbs, "Water", verb => verb switch
        {
            CellVerb.Tend => Started(() => plugin.Verbs.WaterPot(pot)),
            CellVerb.Harvest => Started(() => plugin.Verbs.HarvestPot(pot)),
            _ => cell.Bed is { } record ? plugin.Verbs.ReplantPot(record, pot) : null,
        });

        if (verbs.Contains(CellVerb.Replant))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Cycle..."))
            {
                host.OpenPlantForPot(here.Estate.Key, pot, cycle: true);
                ImGui.CloseCurrentPopup();
            }
        }
    }

    private static void OpenPlantForCell(HereObjects here, PatchPicture picture, ContainerCell cell, MainWindow host)
    {
        if (!picture.IsPots)
        {
            host.OpenPlantForBed(here.Estate.Key, picture.Ordinal!.Value, cell.Position);
            return;
        }

        var found = here.Pots.FindIndex(p => p.MapKey == cell.Position);
        if (found >= 0)
            host.OpenPlantForPot(here.Estate.Key, here.Pots[found]);
        else
            host.OpenPlantForPotKey(here.Estate.Key, cell.Position);
    }

    /// <summary>A menu's first line: the container and what it holds ("Bed 1 · Krakka Root, ripe").</summary>
    private static string MenuTitle(PatchPicture picture, ContainerCell cell)
    {
        var name = picture.IsPots ? $"Pot {cell.Position}" : $"Bed {cell.Position + 1}";
        var crop = cell.Species != 0 ? $"{Plugin.Tables.SpeciesName(cell.Species)}, " : "";
        return cell.Look switch
        {
            ContainerLook.Empty => $"{name} · empty",
            ContainerLook.ReadsEmpty => $"{name} · reads empty now",
            ContainerLook.Unread or ContainerLook.Unclaimed => name,
            ContainerLook.Dead => $"{name} · {crop}dead",
            ContainerLook.Ripe => $"{name} · {crop}ripe",
            _ => $"{name} · {crop}stage {cell.Stage}",
        };
    }

    /// <summary>The big number: the water deadline and its countdown, coloured by the card's
    /// thirst; its hover names what wilts first, by kind and place (spec ruling 23). A card with no
    /// water clock says so plainly.</summary>
    private static void DrawHeadline(VisitCard card, DateTimeOffset now)
    {
        var rowY = ImGui.GetCursorPosY();
        ImGui.SetWindowFontScale(HeadlineScale);
        var bigHeight = ImGui.GetTextLineHeight();
        if (card.WaterBy is { } by)
        {
            var localBy = by.ToLocalTime();
            var localNow = now.ToLocalTime();
            var text = WindowFormat.WaterBy(localBy, localNow);
            var aside = WindowFormat.Countdown(localBy, localNow);
            if (ThirstColour(card.Thirst) is { } colour)
                ImGui.TextColored(colour, text);
            else
                ImGui.Text(text);
            ImGui.SetWindowFontScale(1f);
            var smallHeight = ImGui.GetTextLineHeight();
            ImGui.SameLine(0f, 10f);
            ImGui.SetCursorPosY(rowY + (bigHeight - smallHeight) * 0.78f);
            ImGui.TextDisabled(aside);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(WindowFormat.FirstToWilt(card.FirstToWilt, localBy) + WorstLine(card));
            ImGui.SetCursorPosY(rowY + bigHeight + ImGui.GetStyle().ItemSpacing.Y);
            return;
        }

        ImGui.TextDisabled("no water clock here");
        ImGui.SetWindowFontScale(1f);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(WindowFormat.NoDeadline);
    }

    /// <summary>The card's thirst as a colour, shared by the headline and the lane's water bar so
    /// the two cannot disagree: red dying, purple wilting, amber water soon, null for plain.</summary>
    private static Vector4? ThirstColour(ContainerLook thirst) => thirst switch
    {
        ContainerLook.Dying => Palette.DyingInk,
        ContainerLook.Wilting => Palette.WiltingInk,
        ContainerLook.WaterSoon => Palette.WaterSoonInk,
        _ => null,
    };

    /// <summary>The card's notes: the beds and pots with neither a sowing nor a watering on record, in
    /// plain words (a caution is a word, not a colour), and the pots the game showed wilting, purple:
    /// the live map's where the player stands, the last sighting's elsewhere, with its age.</summary>
    private static void DrawNotes(VisitCard card, DateTimeOffset now)
    {
        if (card.MissingClock.Total > 0)
        {
            ImGui.Text(WindowFormat.MissingClockNote(card.MissingClock));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("neither a sowing nor a watering is on record - no deadline");
        }

        if (card.PotsWilting > 0)
            ImGui.TextColored(Palette.WiltingInk, WindowFormat.PotsWilting(card.PotsWilting, card.PotsWiltingSeenAt, now));
    }

    private static string GroupWho(RipeGroup group, HashSet<ushort> bedSpecies)
    {
        var crops = string.Join(" + ", group.Crops.Select(c => Plugin.Tables.SpeciesName(c.Species)));
        var ambiguousPot = group.IsPots && group.Crops.Any(c => bedSpecies.Contains(c.Species));
        return ambiguousPot ? $"{crops} (pots)" : crops;
    }

    private static void DrawRipe(VisitCard card, DateTimeOffset now)
    {
        if (card.Ripe.Count == 0)
            return;

        var bedSpecies = card.Ripe.Where(g => !g.IsPots).SelectMany(g => g.Crops).Select(c => c.Species).ToHashSet();
        var first = card.Ripe[0];
        var who = GroupWho(first, bedSpecies);
        var line = $"{who} {WindowText.SpokenWindow(first.Window, now, approxMark: true)}";

        using (ImRaii.Group())
        {
            ImGui.TextDisabled("ripe");
            ImGui.SameLine();
            ImGui.Text(line);
            if (card.Ripe.Count > 1)
            {
                ImGui.SameLine(0f, 8f);
                ImGui.TextDisabled($"(+{card.Ripe.Count - 1} later)");
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(WindowFormat.RipeHover(card.Ripe, Plugin.Tables.SpeciesName, now, TimeZoneInfo.Local));
    }

    // ------------------------------------------------------------------ the garden picture

    /// <summary>Each patch as the game lays its beds out (<see cref="GardenBoard.RingPosition"/>),
    /// side by side, then the pots in map-key order (including any unrecorded pots in reach on the
    /// here card). On the here card the picture is larger, each patch says whether it is in reach
    /// (one out of reach is dimmed), a click on a patch opens its menu (with Cycle...), a click on
    /// an empty container opens the non-modal Plant pop-up, and a click on a planted container opens
    /// its menu.</summary>
    private static void DrawPictures(Plugin plugin, VisitCard card, HereObjects? here, DateTimeOffset now, MainWindow host)
    {
        var side = ImGui.GetTextLineHeight() * 1.2f * (here is null ? 1f : HereScale);
        var first = true;

        var outdoorPictures = card.Patches.Where(p => !p.IsPots).ToList();
        if (here is not null)
        {
            foreach (var extra in here.Patches.Where(p => outdoorPictures.All(pic => pic.Ordinal != p.Ordinal)))
                outdoorPictures.Add(new PatchPicture(extra.Ordinal,
                    Enumerable.Range(0, GardenBoard.PatchSlots).Select(ContainerCell.Unclaimed).ToList()));
            outdoorPictures = outdoorPictures.OrderBy(p => p.Ordinal).ToList();
        }

        foreach (var patch in outdoorPictures)
        {
            if (!first)
                ImGui.SameLine(0f, PictureGap);
            first = false;

            var ordinal = patch.Ordinal!.Value;
            var sensed = here?.Patches.FirstOrDefault(p => p.Ordinal == ordinal);
            var alpha = here is not null && sensed is not { InReach: true } ? Palette.OutOfReachAlpha : 1f;
            using (ImRaii.Group())
            {
                var menu = $"patch{ordinal}";
                var cycleOpen = here is not null && host.IsCycleOpenForPatch(here.Estate.Key, ordinal);
                if (here is null)
                    ImGui.TextDisabled($"patch {ordinal + 1}");
                else
                {
                    var label = sensed is null ? $"patch {ordinal + 1}"
                        : sensed.InReach ? $"patch {ordinal + 1} · in reach"
                        : $"patch {ordinal + 1} · {sensed.Distance:F1}y";
                    using (ImRaii.PushColor(ImGuiCol.Text, Palette.TextDim))
                        if (ImGui.Selectable(label, ImGui.IsPopupOpen(menu) || cycleOpen, ImGuiSelectableFlags.None,
                                new Vector2(3 * (side + CellGap) - CellGap, 0)))
                            ImGui.OpenPopup(menu);
                }

                var origin = ImGui.GetCursorScreenPos();
                foreach (var cell in patch.Cells)
                {
                    var (column, row) = GardenBoard.RingPosition(cell.Position);
                    ImGui.SetCursorScreenPos(origin + new Vector2(column, row) * (side + CellGap));
                    DrawContainer(plugin, patch, cell, side, alpha, here, now, host);
                }

                if (here is not null)
                {
                    // The empty middle of the ring is the patch itself.
                    var midPos = origin + new Vector2(side + CellGap);
                    ImGui.SetCursorScreenPos(midPos);
                    if (ImGui.InvisibleButton($"middle{ordinal}", new Vector2(side, side)))
                        ImGui.OpenPopup(menu);
                    if (ImGui.IsPopupOpen(menu) || cycleOpen)
                        ImGui.GetWindowDrawList().AddRect(midPos - new Vector2(2f), midPos + new Vector2(side + 2f),
                            U32(Palette.MenuOpen, 1f), 4f, ImDrawFlags.None, 2f);
                    using var popup = ImRaii.Popup(menu);
                    if (popup.Success)
                        DrawPatchMenu(plugin, card, here, ordinal, host);
                }

                ImGui.SetCursorScreenPos(origin + new Vector2(0, 3 * (side + CellGap)));
                ImGui.Dummy(new Vector2(3 * (side + CellGap), 0));
            }
        }

        var pots = card.Patches.FirstOrDefault(p => p.IsPots);
        var recordedKeys = pots?.Cells.Select(c => c.Position).ToHashSet() ?? [];
        var retiredPotKeys = GardenVerbs.RetiredPotKeysAt(card.Estate.Key);
        var unrecordedPots = here?.Pots
            .Where(p => p.MapKey is not { } key || (!recordedKeys.Contains(key) && !retiredPotKeys.Contains(key)))
            .ToList() ?? [];

        if ((pots is null || pots.Cells.Count == 0) && unrecordedPots.Count == 0)
            return;

        if (!first)
            ImGui.SameLine(0f, PictureGap);
        // Standing outside, the pots are in the house: dimmed like a patch out of reach.
        var potsAlpha = here is not null && here.Pots.Count == 0 ? Palette.OutOfReachAlpha : 1f;
        using (ImRaii.Group())
        {
            ImGui.TextDisabled("pots");
            var drew = false;
            if (pots is not null)
            {
                for (var i = 0; i < pots.Cells.Count; i++)
                {
                    if (drew)
                        ImGui.SameLine(0f, CellGap);
                    drew = true;
                    DrawContainer(plugin, pots, pots.Cells[i], side, potsAlpha, here, now, host);
                }
            }

            foreach (var pot in unrecordedPots)
            {
                if (drew)
                    ImGui.SameLine(0f, CellGap);
                drew = true;
                DrawUnrecordedPot(pot, side, here!, host);
            }
        }
    }

    private static void DrawUnrecordedPot(PotObject pot, float side, HereObjects here, MainWindow host)
    {
        var draw = ImGui.GetWindowDrawList();
        var panelKey = MainWindow.PanelKey(pot);
        var alpha = pot.InReach ? 1f : Palette.OutOfReachAlpha;
        var clicked = ImGui.InvisibleButton($"upot-{panelKey}", new Vector2(side, side));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();

        draw.AddRectFilled(min, max, U32(Palette.Empty, alpha), 3f);
        draw.AddRect(min, max, U32(Palette.Outline, alpha), 3f);

        if (hovered)
        {
            var tip = pot.MapKey is { } mk ? $"Pot {mk} · Empty" : $"{pot.Name} · Not keyed yet";
            if (!pot.InReach)
                tip += $"\n{pot.Distance:F1}y away - walk closer";
            ImGui.SetTooltip(tip);
        }

        if (host.IsPlantOpenForPot(here.Estate.Key, panelKey))
            draw.AddRect(min - new Vector2(2f), max + new Vector2(2f), U32(Palette.MenuOpen, 1f), 4f, ImDrawFlags.None, 2f);

        if (clicked)
            host.OpenPlantForPot(here.Estate.Key, pot);
    }

    private static uint U32(Vector4 colour, float alpha) => ImGui.ColorConvertFloat4ToU32(colour with { W = colour.W * alpha });

    private static void DrawContainer(Plugin plugin, PatchPicture patch, ContainerCell cell, float side, float alpha,
        HereObjects? here, DateTimeOffset now, MainWindow host)
    {
        var draw = ImGui.GetWindowDrawList();
        var id = $"c{patch.Ordinal?.ToString() ?? "p"}-{cell.Position}";
        var clicked = ImGui.InvisibleButton(id, new Vector2(side, side));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        draw.AddRectFilled(min, max, U32(Fill(cell), alpha), 3f);
        // Dashed: no clock on record (neither sowing nor watering), or reads empty on the live map (simplify ruling 2).
        if (cell.MissingClock || cell.Look == ContainerLook.ReadsEmpty)
            DashedRect(draw, min, max, U32(Palette.Dashed, alpha));
        else
            draw.AddRect(min, max, U32(cell.Look == ContainerLook.Ripe
                ? Palette.RipeInk
                : Palette.Outline, alpha), 3f);

        // By-the-clock states keep their solid fill colour and wear "~" inside; seen-dead wears "X".
        if (cell.ByClock)
            DrawTilde(draw, min, max, side, U32(Palette.Text, alpha));
        else if (cell.Look == ContainerLook.Dead)
        {
            var inset = new Vector2(side * 0.22f);
            var ink = U32(Palette.DeadMark, alpha);
            draw.AddLine(min + inset, max - inset, ink, 2f);
            draw.AddLine(new Vector2(max.X - inset.X, min.Y + inset.Y), new Vector2(min.X + inset.X, max.Y - inset.Y), ink, 2f);
        }

        if (hovered)
            ImGui.SetTooltip(CellTooltip(patch, cell, now));

        if (here is null)
            return;

        var isEmpty = cell.Look is ContainerLook.Empty or ContainerLook.ReadsEmpty
            || (!patch.IsPots && cell.Look == ContainerLook.Unclaimed);
        var menu = $"menu-{id}";
        var plantOpen = isEmpty
            ? patch.IsPots
                ? host.IsPlantOpenForPot(here.Estate.Key, cell.Position)
                : host.IsPlantOpenForBed(here.Estate.Key, patch.Ordinal!.Value, cell.Position)
            : patch.IsPots && host.IsPlantOpenForPot(here.Estate.Key, cell.Position);

        if (clicked)
        {
            if (isEmpty)
                OpenPlantForCell(here, patch, cell, host);
            else
                ImGui.OpenPopup(menu);
        }

        if (ImGui.IsPopupOpen(menu) || plantOpen)
            draw.AddRect(min - new Vector2(2f), max + new Vector2(2f), U32(Palette.MenuOpen, 1f), 4f, ImDrawFlags.None, 2f);

        if (isEmpty)
        {
            if (cell.Look is ContainerLook.Empty or ContainerLook.ReadsEmpty
                && ImGui.BeginPopupContextItem(menu))
            {
                try
                {
                    DrawCellMenu(plugin, patch, cell, here, host);
                }
                finally
                {
                    ImGui.EndPopup();
                }
            }
            return;
        }

        using var popup = ImRaii.Popup(menu);
        if (popup.Success)
            DrawCellMenu(plugin, patch, cell, here, host);
    }

    /// <summary>State colours (the colour map): green ramp by stage while growing, amber water soon,
    /// purple wilting, red dying, blue ripe (the 2026-08-18 ruling: ripe is a payoff, kept off the
    /// health gradient), earth for a known-empty container, earth under a cross for a dead plant,
    /// grey for one never read, near-black for an unclaimed slot.</summary>
    private static Vector4 Fill(ContainerCell cell) => cell.Look switch
    {
        ContainerLook.Unclaimed => Palette.Unclaimed,
        ContainerLook.Unread => Palette.Unread,
        ContainerLook.Empty or ContainerLook.ReadsEmpty => Palette.Empty,
        ContainerLook.Dead => Palette.Dead,
        ContainerLook.WaterSoon => Palette.WaterSoon,
        ContainerLook.Wilting => Palette.Wilting,
        ContainerLook.Dying => Palette.Dying,
        ContainerLook.Ripe => Palette.Ripe,
        _ => Palette.Growing(cell.Stage),
    };

    private static void DashedRect(ImDrawListPtr draw, Vector2 min, Vector2 max, uint colour)
    {
        const float dash = 3f;
        void Line(Vector2 a, Vector2 b)
        {
            var length = Vector2.Distance(a, b);
            var dir = (b - a) / length;
            for (var d = 0f; d < length; d += dash * 2)
                draw.AddLine(a + dir * d, a + dir * MathF.Min(d + dash, length), colour);
        }
        Line(min, new Vector2(max.X, min.Y));
        Line(new Vector2(max.X, min.Y), max);
        Line(max, new Vector2(min.X, max.Y));
        Line(new Vector2(min.X, max.Y), min);
    }

    private static void DrawTilde(ImDrawListPtr draw, Vector2 min, Vector2 max, float side, uint colour)
    {
        var center = (min + max) * 0.5f;
        var halfW = side * 0.21f;
        var amp = side * 0.085f;
        var thickness = Math.Clamp(side * 0.06f, 1.25f, 1.75f);
        const int segments = 12;
        const float sweep = MathF.PI * 1.05f;

        draw.PathClear();
        for (var i = 0; i <= segments; i++)
        {
            var t = (2f * i / segments) - 1f;
            draw.PathLineTo(new Vector2(
                center.X + t * halfW,
                center.Y + MathF.Sin(t * sweep) * amp));
        }
        draw.PathStroke(colour, ImDrawFlags.None, thickness);
    }

    private static string CellTooltip(PatchPicture patch, ContainerCell cell, DateTimeOffset now)
        => WindowFormat.CellHover(cell, patch.IsPots, cell.Species != 0 ? Plugin.Tables.SpeciesName(cell.Species) : "",
            now, TimeZoneInfo.Local);
}
