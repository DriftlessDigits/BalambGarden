using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BalambGarden.Chains;
using BalambGarden.Engine.Census;
using BalambGarden.Engine.Derivations;
using BalambGarden.Engine.Ledger;
using BalambGarden.Game;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BalambGarden.Windows;

/// <summary>
/// The dashboard shell: one verdict line above the tabs, then <c>Garden | Yields | History</c>
/// (plus <c>Recon</c> in debug builds), and non-modal Plant/Cycle pop-up windows hosted beside it.
/// </summary>
public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;

    // Nickname editing on Garden card headers.
    private EstateKey? renaming;
    private string renameBuffer = "";

    // Relabel-not-modal arming for destructive/seed-spending launches (Cycle).
    private string? armedButton;
    private bool armedTouchedThisFrame;

    // Non-modal Cycle pop-up state (standalone ImGui window beside MainWindow).
    private (EstateKey Estate, int Ordinal)? cyclePopup;
    private ReplantPlan? cyclePlan;

    // Non-modal Plant pop-up state (single empty bed or pot, or ripe pot Cycle...).
    private PlantPopupState? plantPopup;

    private sealed class PlantPopupState
    {
        public required EstateKey Estate { get; init; }
        public bool IsPot { get; init; }
        public int PatchOrdinal { get; init; }
        public int BedSlot { get; init; }
        public long PotPanelKey { get; init; }
        public int? PotMapKey { get; init; }
        public bool CyclePot { get; init; }
        public uint SoilItemId { get; set; }
        public uint SeedItemId { get; set; }
        public string? Refusal { get; set; }
    }

    public MainWindow(Plugin plugin)
        : base("Balamb Garden##BalambGardenMain")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 380),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };

        this.plugin = plugin;

        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = Dalamud.Interface.FontAwesomeIcon.Cog,
            IconOffset = new Vector2(2, 1),
            Click = _ => plugin.ToggleConfigUi(),
            ShowTooltip = () =>
            {
                ImGui.BeginTooltip();
                ImGui.Text("Balamb Garden settings");
                ImGui.EndTooltip();
            },
        });
    }

    public void Dispose() { }

    public override void OnClose()
    {
        renaming = null;
        plantPopup = null;
        cyclePopup = null;
        cyclePlan = null;
        armedButton = null;
    }

    public override void Draw()
    {
        if (!Plugin.PlayerState.IsLoaded)
        {
            ImGui.Text("Not logged in.");
            return;
        }

        var here = EstateSensor.Current();
        var now = DateTimeOffset.UtcNow;

        armedTouchedThisFrame = false;

        var estates = Plugin.Garden.Ledger.Estates.ToList();
        var cards = GardenBoard.Cards(
            estates, Plugin.Garden.Census.LedgerBeds, RosterSensor.Current(),
            Plugin.Tables, now, plugin.ArrivalMapWatcher.StandingAt(here), plugin.ArrivalMapWatcher.Settle.Holds);

        DrawVerdict(cards, now);
        DrawLocatorNotes(estates, here);

        ImGui.Spacing();
        using (var bar = ImRaii.TabBar("##BalambTabs"))
        {
            if (bar.Success)
            {
                GardenTab.Draw(plugin, here, cards, now, this);
                YieldsTab.Draw();
                HistoryTab.Draw();
#if DEBUG
                DrawReconTab();
#endif
            }
        }

        var hostPos = ImGui.GetWindowPos();
        var hostSize = ImGui.GetWindowSize();
        DrawPlantPopup(hostPos, hostSize);
        DrawCyclePopup(hostPos, hostSize);

        // Anything else the player clicked disarms the hot button.
        if (armedButton is not null && !armedTouchedThisFrame
            && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            armedButton = null;
    }

    // ------------------------------------------------------------------ card host hooks

    internal bool DrawRenameInput(EstateRecord estate)
    {
        if (renaming != estate.Key)
            return false;

        ImGui.SetNextItemWidth(160f);
        var enter = ImGui.InputText("##nickname", ref renameBuffer, 48, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.SmallButton("Save") || enter)
        {
            GardenVerbs.RenameEstate(estate.Key, renameBuffer);
            renaming = null;
            return true;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            renaming = null;
        return true;
    }

    internal void BeginRename(EstateRecord estate)
    {
        renaming = estate.Key;
        renameBuffer = estate.Nickname;
    }

    internal static long PanelKey(PotObject pot)
        => pot.MapKey is { } key ? key : -(long)pot.Object.EntityId;

    internal void OpenPlantForBed(EstateKey estate, int patchOrdinal, int slot)
        => OpenPlant(new PlantPopupState
        {
            Estate = estate,
            IsPot = false,
            PatchOrdinal = patchOrdinal,
            BedSlot = slot,
        });

    internal void OpenPlantForPot(EstateKey estate, PotObject pot, bool cycle = false)
        => OpenPlantForPot(estate, PanelKey(pot), pot.MapKey, cycle);

    internal void OpenPlantForPotKey(EstateKey estate, int mapKey, bool cycle = false)
        => OpenPlantForPot(estate, mapKey, mapKey, cycle);

    private void OpenPlantForPot(EstateKey estate, long panelKey, int? mapKey, bool cycle)
        => OpenPlant(new PlantPopupState
        {
            Estate = estate,
            IsPot = true,
            PotPanelKey = panelKey,
            PotMapKey = mapKey,
            CyclePot = cycle,
        });

    private void OpenPlant(PlantPopupState state)
    {
        cyclePopup = null;
        cyclePlan = null;
        plantPopup = state;
    }

    internal void OpenCyclePatch(EstateKey estate, int patchOrdinal)
    {
        plantPopup = null;
        cyclePopup = (estate, patchOrdinal);
        cyclePlan = ReplantPlan.DefaultFor(estate, patchOrdinal);
    }

    internal bool IsPlantOpenForBed(EstateKey estate, int patchOrdinal, int slot)
        => plantPopup is { IsPot: false } p
           && p.Estate == estate && p.PatchOrdinal == patchOrdinal && p.BedSlot == slot;

    internal bool IsPlantOpenForPot(EstateKey estate, long panelKey)
        => plantPopup is { IsPot: true } p
           && p.Estate == estate && p.PotPanelKey == panelKey;

    internal bool IsCycleOpenForPatch(EstateKey estate, int patchOrdinal)
        => cyclePopup is { } c && c.Estate == estate && c.Ordinal == patchOrdinal;

    // ------------------------------------------------------------------ verdict

    private static void DrawVerdict(IReadOnlyList<VisitCard> cards, DateTimeOffset now)
    {
        var verdict = GardenBoard.Verdict(
            cards,
            w => WindowFormat.Coarse(w.Earliest.ToLocalTime(), w.Latest.ToLocalTime(), now.ToLocalTime()));

        ImGui.TextUnformatted(verdict.Text);

        if (verdict.Window is not { } window)
            return;

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(WindowText.WindowTooltip(window));

        if (WindowFormat.UncertainMark(window.Provenance) is { Length: > 0 } mark)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(mark.TrimStart());
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(WindowText.WindowTooltip(window));
        }
    }

    private void DrawLocatorNotes(List<EstateRecord> estates, EstateKey? here)
    {
        if (estates.Count == 0)
            ImGui.TextDisabled("No estates recorded yet - stand in a garden the game grants you and it fills in.");
        else if (here is { } key && estates.All(e => e.Key != key) && plugin.ArrivalMapWatcher.CoveredHere)
            ImGui.TextDisabled($"{key.DisplayLabel()} - reading the estate...");

        if (MapSensor.UnreadableCount > 0)
            ImGui.TextColored(Palette.WaterSoonInk, $"{MapSensor.UnreadableCount} map entries here are unreadable");
    }

    private bool ArmedButton(string key, string label, string sureLabel, bool small = false)
    {
        var armed = armedButton == key;
        var text = $"{(armed ? sureLabel : label)}##armed:{key}";
        var pressed = small ? ImGui.SmallButton(text) : ImGui.Button(text);
        if (armed && ImGui.IsItemHovered())
            armedTouchedThisFrame = true;
        if (!pressed)
            return false;

        armedTouchedThisFrame = true;
        if (armed)
        {
            armedButton = null;
            return true;
        }

        armedButton = key;
        return false;
    }

    private void BusyTip()
    {
        if (plugin.AnyChainBusy && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("a run is going - one chain at a time");
    }

    // ------------------------------------------------------------------ non-modal pop-ups

    private static void PositionBesideHost(Vector2 hostPos, Vector2 hostSize, float expectedWidth)
    {
        var viewport = ImGui.GetMainViewport();
        var workMin = viewport.WorkPos;
        var workMax = viewport.WorkPos + viewport.WorkSize;
        const float gap = 8f;
        var rightX = hostPos.X + hostSize.X + gap;
        var y = Math.Clamp(hostPos.Y, workMin.Y, Math.Max(workMin.Y, workMax.Y - 240f));

        if (rightX + expectedWidth <= workMax.X)
            ImGui.SetNextWindowPos(new Vector2(rightX, y), ImGuiCond.Appearing);
        else if (hostPos.X - gap - expectedWidth >= workMin.X)
            ImGui.SetNextWindowPos(new Vector2(hostPos.X - gap, y), ImGuiCond.Appearing, new Vector2(1f, 0f));
        else
            ImGui.SetNextWindowPos(new Vector2(Math.Max(workMin.X, workMax.X - expectedWidth - gap), y), ImGuiCond.Appearing);
    }

    private string? PatchPopupRefusal(PatchGroup? patch, int ordinal, Func<PatchGroup, string?> preflight)
        => !plugin.ArrivalMapWatcher.CoveredHere
            ? GardenVerbs.NotCoveredRefusal
            : patch is null
                ? $"walk closer to patch {ordinal + 1}"
                : preflight(patch);

    private bool DrawPopupRefusal(string? refusal, bool inReach)
    {
        if (refusal is null)
            return false;
        ImGui.TextColored(!inReach || !plugin.ArrivalMapWatcher.CoveredHere ? Palette.TextDim : Palette.DyingInk, refusal);
        return true;
    }

    private void DrawPlantPopup(Vector2 hostPos, Vector2 hostSize)
    {
        if (plantPopup is not { } state)
            return;

        if (EstateSensor.Current() != state.Estate || EstateSensor.IsInside() != state.IsPot)
        {
            plantPopup = null;
            return;
        }

        const string manualOption = "I'll pick at the game's menu";

        PositionBesideHost(hostPos, hostSize, 340f);
        ImGui.SetNextWindowSizeConstraints(new Vector2(300f, 0f), new Vector2(460f, 520f));

        var title = state.IsPot
            ? $"{(state.CyclePot ? "Cycle" : "Plant")} {(state.PotMapKey is { } mk ? $"Pot {mk}" : "Pot")}###BalambPlantPopup"
            : $"Plant Bed {state.BedSlot + 1} (Patch {state.PatchOrdinal + 1})###BalambPlantPopup";

        var open = true;
        try
        {
            if (ImGui.Begin(title, ref open,
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            {
                if (state.IsPot)
                    DrawPotPlantPopupBody(state, manualOption);
                else
                    DrawBedPlantPopupBody(state, manualOption);
            }
        }
        finally
        {
            ImGui.End();
        }

        if (!open)
            plantPopup = null;
    }

    private void DrawPotPlantPopupBody(PlantPopupState state, string manualOption)
    {
        var pots = ObjectSensor.AllPots();
        var foundIndex = pots.FindIndex(p => PanelKey(p) == state.PotPanelKey
            || (state.PotMapKey is { } mk && p.MapKey == mk));
        var hasPot = foundIndex >= 0;
        var pot = hasPot ? pots[foundIndex] : default;

        DrawPlantSoilCombo(state, GardenVerbs.PotSoilsInBag(), manualOption);
        DrawPlantSeedCombo(state, includeExtraSeeds: true, manualOption);

        var refusal = GardenVerbs.PotPlantPreflightError(
            plugin.ArrivalMapWatcher.CoveredHere, pot, hasPot, state.CyclePot, state.SoilItemId, state.SeedItemId)
            ?? state.Refusal;

        DrawPopupRefusal(refusal, hasPot && pot.InReach);

        using (ImRaii.Disabled(plugin.AnyChainBusy || refusal is not null))
        {
            if (ImGui.Button(state.CyclePot ? "Harvest + Plant" : "Plant"))
            {
                if (state.CyclePot)
                    plugin.Verbs.CyclePot(pot, state.SoilItemId, state.SeedItemId);
                else
                    plugin.Verbs.PlantPot(pot, state.SoilItemId, state.SeedItemId);
                plantPopup = null;
            }
        }
        BusyTip();
    }

    private void DrawBedPlantPopupBody(PlantPopupState state, string manualOption)
    {
        plugin.CycleChain.RefreshForPlanning();

        var patches = ObjectSensor.Patches();
        var patch = patches.FirstOrDefault(p => p.Ordinal == state.PatchOrdinal);

        DrawPlantSoilCombo(state, GardenVerbs.BedSoilsInBag(state.SoilItemId), manualOption);
        DrawPlantSeedCombo(state, includeExtraSeeds: false, manualOption);

        var refusal = PatchPopupRefusal(patch, state.PatchOrdinal,
            p => plugin.CycleChain.PlantPreflightError(p, state.BedSlot, state.SoilItemId, state.SeedItemId))
            ?? state.Refusal;

        DrawPopupRefusal(refusal, patch is { InReach: true });

        using (ImRaii.Disabled(plugin.AnyChainBusy || refusal is not null))
        {
            if (ImGui.Button("Plant"))
            {
                if (plugin.Verbs.PlantBed(patch!, state.BedSlot, state.SoilItemId, state.SeedItemId) is { } err)
                    state.Refusal = err;
                else
                    plantPopup = null;
            }
        }
        BusyTip();
    }

    private static void DrawPlantSoilCombo(
        PlantPopupState state, IReadOnlyList<(uint ItemId, string Name, int Count)> soils, string manualOption)
    {
        var soilLabel = GardenVerbs.SoilChoiceLabel(state.SoilItemId, manualOption);

        ImGui.SetNextItemWidth(260f);
        using var combo = ImRaii.Combo("Soil", soilLabel);
        if (!combo.Success)
            return;

        foreach (var soil in soils)
        {
            if (ImGui.Selectable($"{soil.Name} ({soil.Count} in bag)", soil.ItemId == state.SoilItemId))
            {
                state.SoilItemId = soil.ItemId;
                state.Refusal = null;
            }
        }
        if (ImGui.Selectable(manualOption, state.SoilItemId == 0))
        {
            state.SoilItemId = 0;
            state.Refusal = null;
        }
    }

    private static void DrawPlantSeedCombo(PlantPopupState state, bool includeExtraSeeds, string manualOption)
    {
        var seedLabel = GardenVerbs.SeedChoiceLabel(state.SeedItemId, manualOption);

        ImGui.SetNextItemWidth(260f);
        using var combo = ImRaii.Combo("Seed", seedLabel);
        if (!combo.Success)
            return;

        foreach (var seed in GardenVerbs.PlantSeedsInBag(includeExtraSeeds, state.SeedItemId))
        {
            if (ImGui.Selectable($"{seed.Name} ({seed.Count} in bag)", seed.ItemId == state.SeedItemId))
            {
                state.SeedItemId = seed.ItemId;
                state.Refusal = null;
            }
        }

        if (ImGui.Selectable(manualOption, state.SeedItemId == 0))
        {
            state.SeedItemId = 0;
            state.Refusal = null;
        }
    }

    private void DrawCyclePopup(Vector2 hostPos, Vector2 hostSize)
    {
        if (cyclePopup is not { } target || cyclePlan is not { } plan)
            return;

        if (EstateSensor.Current() != target.Estate || EstateSensor.IsInside())
        {
            cyclePopup = null;
            cyclePlan = null;
            return;
        }

        plugin.CycleChain.RefreshForPlanning();
        var patch = ObjectSensor.Patches().FirstOrDefault(p => p.Ordinal == target.Ordinal);

        PositionBesideHost(hostPos, hostSize, 360f);
        ImGui.SetNextWindowSizeConstraints(new Vector2(320f, 0f), new Vector2(480f, 540f));

        var open = true;
        var launched = false;
        try
        {
            if (ImGui.Begin($"Cycle Patch {target.Ordinal + 1}###BalambCyclePopup", ref open,
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            {
                var soilName = GardenVerbs.CycleSoilChoiceLabel(plan.SoilItemId);
                ImGui.SetNextItemWidth(260f);
                using (var combo = ImRaii.Combo("Soil", soilName))
                {
                    if (combo.Success)
                    {
                        foreach (var soil in GardenVerbs.CycleSoilsInBag(plan.SoilItemId))
                        {
                            if (ImGui.Selectable($"{soil.Name} ({soil.Count})", soil.ItemId == plan.SoilItemId))
                                plan.SoilItemId = soil.ItemId;
                        }
                    }
                }

                foreach (var slot in GardenVerbs.PlannableSlots(target.Estate, target.Ordinal, patch))
                    DrawSeedCombo(plan, slot);

                var anchor = plan.AnchorTendRound;
                if (ImGui.Checkbox("Anchor tend round (tend every bed after planting)", ref anchor))
                    plan.AnchorTendRound = anchor;

                var refusal = PatchPopupRefusal(patch, target.Ordinal,
                    p => plugin.CycleChain.PreflightError(p, plan));

                if (DrawPopupRefusal(refusal, patch is { InReach: true }) && armedButton == "cycle")
                    armedButton = null;

                using (ImRaii.Disabled(plugin.AnyChainBusy || refusal is not null))
                {
                    if (ArmedButton("cycle",
                            $"Run cycle ({plan.Seeds.Count} beds)",
                            $"Run cycle: {plan.Seeds.Count} beds - sure?"))
                    {
                        plugin.Verbs.RunCycle(patch!, plan);
                        launched = true;
                    }
                }
                BusyTip();
            }
        }
        finally
        {
            ImGui.End();
        }

        if (!open || launched)
        {
            cyclePopup = null;
            cyclePlan = null;
            if (armedButton == "cycle")
                armedButton = null;
        }
    }

    private static void DrawSeedCombo(ReplantPlan plan, int slot)
    {
        using var id = ImRaii.PushId(slot);
        var chosen = plan.Seeds.GetValueOrDefault(slot);
        var label = GardenVerbs.CycleSeedChoiceLabel(chosen);

        ImGui.SetNextItemWidth(260f);
        using var combo = ImRaii.Combo($"bed {slot + 1}", label);
        if (!combo.Success)
            return;

        if (ImGui.Selectable("(leave empty)", chosen == 0))
            plan.Seeds.Remove(slot);

        foreach (var seed in GardenVerbs.CycleSeedsInBag(chosen))
        {
            if (ImGui.Selectable($"{seed.Name} ({seed.Count})", seed.ItemId == chosen))
                plan.Seeds[slot] = seed.ItemId;
        }
    }

    // ------------------------------------------------------------------ recon

#if DEBUG
    private static void ReconTip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private void DrawReconTab()
    {
        using var tab = ImRaii.TabItem("Recon###recon");
        if (!tab.Success)
            return;

        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, Palette.TextDim))
        {
            ImGui.TextWrapped("Instrument, not product. Everything here writes to the Dalamud log.");
            ImGui.TextUnformatted($"build {BuildStamp.Line}");
            ImGui.TextUnformatted(WindowFormat.ParkedReceipts(Plugin.Garden.Ledger));
        }

        var beds = ObjectSensor.NearbyBeds();

        if (ImGui.Button("Capture everything"))
            CaptureEverything(beds);
        ReconTip(
            "One press, everything at once:\n"
            + "  · housing location (ward/plot/room + inside flag)\n"
            + "  · housing records (furniture vector + gardening DataMap, raw hex + decode)\n"
            + "  · bed/pot struct dumps and the nearby-object sweep\n"
            + "  · the bed snapshot (zone, patch ids, distances, targetable)\n"
            + "Catch too much rather than not enough.");

        ImGui.SameLine();

        var watchIntent = Plugin.Configuration.WatchPlantFlow;
        if (ImGui.Checkbox("Watch plant flow", ref watchIntent))
        {
            Plugin.Configuration.WatchPlantFlow = watchIntent;
            Plugin.Configuration.Save();
            if (!watchIntent)
                PlantFlow.StopWatching();
        }

        ImGui.SameLine();
        if (PlantFlow.Watching)
            ImGui.TextColored(Palette.Growing(3), "recording");
        else if (watchIntent)
        {
            ImGui.TextDisabled($"idle - arms within {Plugin.WatcherArmRangeY:F1}y of a pot, drops on rezone");
            ImGui.SameLine();
            if (ImGui.SmallButton("arm now"))
                PlantFlow.StartWatching();
        }
        else
            ImGui.TextDisabled("off");

        var chatWatch = ChatRecon.Watching;
        if (ImGui.Checkbox("Watch chat", ref chatWatch))
        {
            if (chatWatch)
                ChatRecon.StartWatching();
            else
                ChatRecon.StopWatching();
        }
        ImGui.SameLine();
        if (ChatRecon.Watching)
            ImGui.TextColored(Palette.Growing(3), "recording");
        else
            ImGui.TextDisabled("off");

        ImGui.TextDisabled($"{beds.Count} beds within 40y");

        using var table = ImRaii.Table("sightings", 5,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY,
            new Vector2(0, 0));
        if (!table.Success)
            return;

        ImGui.TableSetupColumn("Bed", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Patch", ImGuiTableColumnFlags.WidthFixed, 70f);
        ImGui.TableSetupColumn("Dist", ImGuiTableColumnFlags.WidthFixed, 55f);
        ImGui.TableSetupColumn("Reach", ImGuiTableColumnFlags.WidthFixed, 45f);
        ImGui.TableSetupColumn("##tend", ImGuiTableColumnFlags.WidthFixed, 55f);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        foreach (var b in beds.OrderBy(b => b.Gimmick.PatchOrdinal).ThenBy(b => b.Gimmick.BedIndex))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text($"Patch {b.Gimmick.PatchOrdinal + 1} bed {b.Gimmick.BedIndex + 1}");
            ImGui.TableNextColumn();
            ImGui.Text($"0x{b.Gimmick.PatchId:X4}");
            ImGui.TableNextColumn();
            ImGui.Text($"{b.Distance:F1}y");
            ImGui.TableNextColumn();
            ImGui.TextColored(b.InReach ? Palette.Growing(3) : Palette.DyingInk, b.InReach ? "yes" : "no");
            ImGui.TableNextColumn();
            using var id = ImRaii.PushId((int)b.Object.EntityId);
            using (ImRaii.Disabled(plugin.AnyChainBusy || !b.InReach))
            {
                if (ImGui.Button("Tend"))
                    plugin.Verbs.TendOne(b);
            }
        }
    }

    private static void CaptureEverything(List<BedObject> beds)
    {
        Plugin.Log.Information("[Recon] ===== capture start =====");
        ReconProbe.LogHousingLocation();
        ReconProbe.DumpAccessRoster();
        ReconProbe.DumpHousingRecords();
        ReconProbe.DumpBedStructs();

        Plugin.Log.Information(
            $"[Recon] zone ({Plugin.ClientState.TerritoryType}), {beds.Count} beds in 40y:");
        foreach (var b in beds)
            Plugin.Log.Information(
                $"[Recon] patch 0x{b.Gimmick.PatchId:X4} ordinal {b.Gimmick.PatchOrdinal} bed {b.Gimmick.BedIndex} "
                + $"| {b.Distance:F2}y | targetable={b.Targetable} | pos={b.Object.Position:F1}");

        Plugin.Log.Information("[Recon] ===== capture end =====");
    }
#endif
}
