using System.Text.Json.Serialization;
using BalambGarden.Engine.Census;

namespace BalambGarden.Engine.Ledger;

/// <summary>One claimed bed or pot: its identity, its current reading, and the PLANTING RECORD -
/// what is known about the plant growing there now (infrastructure fix, ruled 2026-10-14; design
/// doc "Balamb Garden - Infrastructure Fix"). Replaces the eight-slot observation ring, which the
/// census filled one entry per READ and so held about a minute of history and evicted every
/// plant anchor it was ever given.
///
/// <para>THE RULE every write path below obeys (ruled 2026-10-14): an older receipt never
/// overwrites newer evidence. If it agrees with the current plant it adds its evidence (an old
/// stage-2 sighting tightens the stage-2 bracket); if it contradicts, it goes to history only.
/// Neither ever resets the bed. The fence (<see cref="PlantingResetAt"/>, a reset instant that only
/// moves forward) is the special case where the newer evidence IS a reset: wire facts at or
/// before it describe a plant that already left. Live acts and live reads on this install are
/// never fenced and never "older" - the game wins (2026-08-18), and a fence ahead of wall-clock
/// can only be another install's clock.</para></summary>
public sealed class ClaimedBed
{
    // ---- identity (unchanged from v2)
    public required EstateKey Estate { get; init; }
    public required int MapKey { get; init; }
    public required int PatchOrdinal { get; init; }
    public required int BedSlot { get; init; }
    public bool IsPot { get; init; }
    [JsonPropertyName("ClaimedAt")]
    public DateTimeOffset FirstRecorded { get; init; }

    /// <summary>This row's pseudonym on the household wire, minted at census time from live
    /// game data (piece 4, ruled 2026-08-29) - the HMAC inputs (raw HouseId, gimmick patch
    /// id) only exist while standing at the estate. Null until a visit mints it; wiped
    /// wholesale when the household phrase changes (a new naming key invalidates every
    /// cached id at once).</summary>
    public string? WireEntity { get; set; }

    // ---- the current reading = the species of record
    /// <summary>What the bed last read as, and when we last LOOKED (Q6, ruled 2026-10-14: the
    /// timestamp means last look, not last change - the stage brackets carry change times).
    /// Written by every live sighting; moved forward by newer wire evidence; nulled by a rebase.
    /// Null = the record holds no contents (display "empty").</summary>
    public Observation? Latest { get; set; }

    // ---- the planting
    /// <summary>The sowing instant, when a plant receipt witnessed it (either hand). The ONE
    /// legitimate anchor for a ripe time.</summary>
    public DateTimeOffset? PlantedAt { get; set; }
    public Hand? PlantedBy { get; set; }
    /// <summary>What the sowing said was planted. Agreement check only - the species of record
    /// is always <see cref="Latest"/> when a reading exists.</summary>
    public ushort PlantedSpecies { get; set; }

    /// <summary>First/last instant each stage (1..4) was seen during this planting.</summary>
    public Dictionary<byte, StageBracket> StageSeen { get; init; } = [];

    /// <summary>The water clock, whose hand set it, and what that hand said was growing.</summary>
    public DateTimeOffset? LastTended { get; set; }
    public Hand? LastTendedBy { get; set; }
    public ushort LastTendedSpecies { get; set; }

    /// <summary>A pot only: the last instant this install's live map read showed it wilting (the
    /// pot wilt rule), so the card can keep saying so after the player leaves the room (rethink
    /// slice 19, spec ruling 4). Null = no sighting standing. Gone once the plugin knows the pot
    /// is no longer thirsty: a watering newer than it (<see cref="Tend"/>), a read showing it not
    /// wilting (<see cref="SightWilt"/>), or a reset (<see cref="Rebase"/>: a harvest, a sowing,
    /// an empty or absent read). Own sightings only; the relay's pot-wilt kind is never applied.
    /// Absent from a file written before it, which loads as no sighting.</summary>
    public DateTimeOffset? WiltSeenAt { get; set; }

    /// <summary>A pot only: the last instant this install's live map read showed it growing and not
    /// wilting (rethink slice 21, spec ruling 23). A crop that is not wilting was watered within its
    /// wilt hours, so this floors the water clock (<see cref="Derivations.ClockWiltSource"/>): a
    /// bound, never a receipt - the plugin still recorded no watering. Written by the census's pot
    /// sighting below ripe; a wilting read leaves it standing (it is still true); gone with any reset
    /// whose cut reaches it. Own sightings only. Absent from a file written before it, which loads
    /// as no floor.</summary>
    public DateTimeOffset? SeenFineAt { get; set; }

    /// <summary>THE FENCE: the instant of the last reset, and why. Only ever moves forward.</summary>
    public DateTimeOffset? PlantingResetAt { get; set; }
    public RebaseReason? PlantingResetReason { get; set; }

    /// <summary>Local-only retirement instant (rethink slice 13, simplify rulings 9-10): hides the
    /// container from every card, garden picture, timeline lane, verdict, and arrival nudge while
    /// preserving the ledger row and all history/yields. Never transmitted on the wire. Cleared
    /// automatically on a sowing or a live map sighting of a living plant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetiredAt { get; set; }

    /// <summary>v2 read seam only: the old observation ring, folded into the record by
    /// <see cref="LedgerMigration.FoldLegacyRings"/> on first load and nulled so it never writes.</summary>
    [JsonPropertyName("RingStorage")]
    public List<Observation>? LegacyRing { get; set; }

    /// <summary>v3 read seam only: the fence under its pre-v4 names ("tenancy" became
    /// "planting", 2026-10-15). <see cref="LedgerMigration.RenameFenceFields"/> moves the
    /// values onto <see cref="PlantingResetAt"/> / <see cref="PlantingResetReason"/> on first
    /// load and nulls these so they never write. The reason arrives as text because the old
    /// member name no longer exists in <see cref="RebaseReason"/>.</summary>
    [JsonPropertyName("TenancyResetAt")]
    public DateTimeOffset? LegacyFenceAt { get; set; }
    [JsonPropertyName("TenancyResetReason")]
    public string? LegacyFenceReason { get; set; }

    // ---- derived (never stored twice)

    /// <summary>Whether the record claims anything at all about a plant here - the rebase gate.
    /// (Display "empty" stays <c>Latest is null</c>: no contents to show.)</summary>
    [JsonIgnore]
    public bool HasPlanting =>
        Latest is not null || PlantedAt is not null || StageSeen.Count > 0 || LastTended is not null;

    /// <summary>Ruling 10 display law: a household hand marks itself, ours says nothing extra -
    /// and never WHOSE, only external.</summary>
    [JsonIgnore]
    public bool LastTendedIsExternal => LastTendedBy is { IsOwn: false };

    [JsonIgnore]
    public ushort SpeciesOfRecord => Latest?.SpeciesIndex ?? PlantedSpecies;

    [JsonIgnore]
    public byte MaxStageSeen => StageSeen.Count == 0 ? (byte)0 : StageSeen.Keys.Max();

    /// <summary>The newest read says the plant is dead (stage 5, "beyond hope"; rethink slice 23).</summary>
    [JsonIgnore]
    public bool ReadsDead => Latest is { Stage: GardenStage.Dead };

    /// <summary>Whether this container is retired locally (hidden from cards and timelines).</summary>
    [JsonIgnore]
    public bool IsRetired => RetiredAt is not null;

    /// <summary>Newest CONTENT evidence (the water clock is not content) - what an incoming
    /// receipt must beat to change anything.</summary>
    [JsonIgnore]
    public DateTimeOffset? NewestEvidenceAt
    {
        get
        {
            DateTimeOffset? newest = Latest?.At;
            if (PlantedAt is { } p && (newest is null || p > newest)) newest = p;
            foreach (var seen in StageSeen.Values)
                if (newest is null || seen.LastSeen > newest) newest = seen.LastSeen;
            return newest;
        }
    }

    /// <summary>Does a (species, stage) reading contradict the current plant? A different known
    /// species, or the same species at an EARLIER stage than this planting has already reached
    /// (stages only climb, so a regression is a replant). Species 0 on either side is a shrug,
    /// never a contradiction; stage 0 stays out of the regression test. A plant last read dead
    /// (stage 5) stays dead until someone clears it, so any stage below 5 after it is a new
    /// sowing even of the same crop (rethink slice 23; the stage brackets keep 1-4 only, so the
    /// regression test alone never sees it). Stage 0 counts here: the read becomes
    /// <see cref="Latest"/> whatever this answers, so letting it pass would erase the dead read
    /// and the reset would never come. The ONE copy of this rule - the live sighting path and
    /// the wire path both ask it.</summary>
    public bool Contradicts(ushort species, byte stage)
        => HasPlanting && SpeciesOfRecord != 0 && species != 0
           && (species != SpeciesOfRecord
               || (stage >= 1 && MaxStageSeen >= 1 && stage < MaxStageSeen)
               || (ReadsDead && stage < GardenStage.Dead));

    private static bool IsOwnHand(Hand? by) => by is null || by.Value.IsOwn;

    /// <summary>Wire evidence at or before the fence describes a plant that already left. Own
    /// hands are never fenced: an own act is live, and a fence ahead of it can only be another
    /// install's clock running ahead (pass-3 must-fix #2: stored instants are never altered;
    /// the skew is absorbed here instead).</summary>
    private bool Fenced(DateTimeOffset at, Hand? by)
        => PlantingResetAt is { } r && at <= r && !IsOwnHand(by);

    private bool OlderThanEvidence(DateTimeOffset at)
        => NewestEvidenceAt is { } n && at < n;

    private static bool SpeciesCompatible(ushort a, ushort b) => a == 0 || b == 0 || a == b;

    // ---- writes

    /// <summary>A LIVE map read on this install. Never fenced, never "older" - it is now.</summary>
    public void Sight(DateTimeOffset at, ushort species, byte stage, ObservationSource source)
    {
        Latest = new Observation(at, species, stage, source);
        FoldStage(at, stage);
    }

    /// <summary>A LIVE pot read's wilt, already judged by the pot wilt rule: wilting stamps
    /// <see cref="WiltSeenAt"/> with this read; not wilting clears it (the game shows the pot is
    /// not thirsty, ripe included). Not wilting at a <paramref name="stage"/> below ripe (a ripe or
    /// dead plant cannot wilt, so its byte proves nothing) also stamps <see cref="SeenFineAt"/>,
    /// the clock's floor.</summary>
    public void SightWilt(DateTimeOffset at, bool wilting, byte stage)
    {
        WiltSeenAt = wilting ? at : null;
        if (!wilting && stage < GardenStage.Ripe)
            SeenFineAt = at;
    }

    /// <summary>Wire evidence about contents (a household Stage or Ripe receipt). THE RULE lives
    /// here. Fenced: nothing. Older than the newest evidence: agrees -> the stage bracket
    /// tightens (ruled 2026-10-14: "update the stage-2 timestamps, don't trigger a replant");
    /// contradicts -> nothing. Newer: a contradiction rebases first (the event comes back for
    /// logging), then the evidence folds and <see cref="Latest"/> moves forward.</summary>
    public AbsorbOutcome Absorb(DateTimeOffset at, ushort species, byte stage, Hand by, out RebaseEvent? rebase)
    {
        rebase = null;
        if (Fenced(at, by))
            return AbsorbOutcome.Fenced;

        if (OlderThanEvidence(at))
        {
            if (!AgreesAsOlder(species, stage, at))
                return AbsorbOutcome.Contradicted;
            FoldStage(at, stage);
            return AbsorbOutcome.FoldedOlder;
        }

        if (Contradicts(species, stage))
            rebase = Rebase(RebaseReason.NewPlantingSighted, NewestEvidenceAt ?? at, by, newSpecies: species);

        FoldStage(at, stage);
        if (Latest is null || at > Latest.At)
            Latest = new Observation(at, species != 0 ? species : SpeciesOfRecord, stage, ObservationSource.External);
        return AbsorbOutcome.Applied;
    }

    /// <summary>Whether an older reading is consistent with this planting. Monotone in time
    /// (pass-3 should #3): it must name a compatible species, must not predate a known sowing,
    /// no LOWER stage may have been seen after it, and no HIGHER stage before it. "Stage 2 at
    /// 7pm" against "stage 3 at 8pm" passes; "ripe at 5pm" against "stage 3 at 8pm" fails.</summary>
    private bool AgreesAsOlder(ushort species, byte stage, DateTimeOffset at)
    {
        if (!SpeciesCompatible(species, SpeciesOfRecord))
            return false;
        if (PlantedAt is { } p && at < p)
            return false;
        foreach (var (s, seen) in StageSeen)
        {
            if (s < stage && seen.LastSeen > at) return false;
            if (s > stage && seen.FirstSeen < at) return false;
        }
        return true;
    }

    private void FoldStage(DateTimeOffset at, byte stage)
    {
        if (stage is >= 1 and <= 4)
            StageSeen[stage] = StageSeen.TryGetValue(stage, out var s) ? s.Fold(at) : new StageBracket(at, at);
    }

    /// <summary>A watering (Tend or PotWater), either hand. The clock takes max(). Under THE
    /// RULE (pass-3 must-fix #1) an older tend that names a known species different from the
    /// species of record watered the plant that left, and lands nowhere. A tend NEWER than the
    /// evidence lands whatever it names - trust event ordering (Q1, ruled 2026-10-14): it may be
    /// the first word of a replant we have not seen yet, and the next sighting sorts it out.
    /// A landing watering newer than a pot's <see cref="WiltSeenAt"/> clears it.
    /// True = the clock moved.</summary>
    public bool Tend(DateTimeOffset at, Hand by, ushort species)
    {
        if (Fenced(at, by))
            return false;
        if (species != 0 && SpeciesOfRecord != 0 && species != SpeciesOfRecord && OlderThanEvidence(at))
            return false;
        // A watering newer than the wilt sighting answered it; an older one is not news.
        if (WiltSeenAt is { } seen && at > seen)
            WiltSeenAt = null;
        if (LastTended is { } t && at <= t)
            return false;
        LastTended = at;
        LastTendedBy = by;
        LastTendedSpecies = species;
        return true;
    }

    /// <summary>A sowing at a known instant, either hand. Last edit wins (ruled 2026-10-03): a
    /// plant on an occupied row is a new planting there. Fenced, or the same instant again (a
    /// replay): nothing. A sowing OLDER than a sowing already known: history only. Older than the
    /// newest evidence: it is this plant's own sowing only if it names the same known species
    /// (pass-3 should #4: unknown is not agreement) - then it anchors and the newer evidence
    /// stays; otherwise history only. Newer than everything: new planting at <paramref name="at"/>.
    /// <paramref name="stage"/> is what the sower's map read said (0 = unknown), so an own manual
    /// plant that re-read the map first keeps that reading in <see cref="Latest"/> (pass-3 nit).
    /// Returns the rebase event when the ledger changed; <paramref name="ledgerChanged"/> says so
    /// even when the rebase itself removed nothing.</summary>
    public RebaseEvent? Plant(DateTimeOffset at, ushort species, byte stage, Hand by, out bool ledgerChanged)
    {
        ledgerChanged = false;
        if (Fenced(at, by) || PlantedAt == at)
            return null;
        if (PlantedAt is { } known && at < known)
            return null;
        if (OlderThanEvidence(at) && !(species != 0 && species == SpeciesOfRecord))
            return null;

        var ev = Rebase(RebaseReason.PlantReceipt, cut: at, by);   // removes only evidence at or before the sowing
        PlantedAt = at;
        PlantedBy = by;
        PlantedSpecies = species;
        if (Latest is null || at > Latest.At)
        {
            Latest = new Observation(at, species, stage,
                by.IsOwn ? ObservationSource.PlantReceipt : ObservationSource.External);
            FoldStage(at, stage);
        }
        if (by.IsOwn || RetiredAt is null || at >= RetiredAt)
            RetiredAt = null;
        ledgerChanged = true;
        return ev;
    }

    /// <summary>The reset. Evidence at or before <paramref name="cut"/> leaves with the old plant;
    /// newer evidence survives. A cut OLDER than the fence is refused when a household hand asks
    /// (that plant already left; the receipt is history) - never when this install's own act or
    /// own read asks, because the game wins and a fence ahead of now is skew. A cut equal to the
    /// fence is allowed and refreshes the reason.
    ///
    /// <para>A pot's wilt sighting and seen-fine floor at or before the cut go with the plant they
    /// were about.</para>
    ///
    /// <para>Tends: at or before the cut, gone. On a sighted species change, a tend AFTER the cut
    /// that named the OLD species also goes - it watered the plant that left (the apple->fig
    /// scene, pass-3 must-fix #1). A post-cut tend naming the new species or no species stays
    /// (Q1: keep the watering).</para></summary>
    public RebaseEvent? Rebase(RebaseReason reason, DateTimeOffset cut, Hand? by = null, ushort newSpecies = 0)
    {
        if (PlantingResetAt is { } fence && cut < fence && !IsOwnHand(by))
            return null;

        var removed = false;
        var oldSpecies = SpeciesOfRecord;

        if (PlantedAt is { } p && p <= cut)
        {
            PlantedAt = null; PlantedBy = null; PlantedSpecies = 0;
            removed = true;
        }
        if (Latest is { } l && l.At <= cut)
        {
            Latest = null;
            removed = true;
        }
        foreach (var (stage, seen) in StageSeen.ToList())
        {
            if (seen.LastSeen <= cut)
            {
                StageSeen.Remove(stage);
                removed = true;
            }
            else if (seen.FirstSeen <= cut)
            {
                // Straddle: the bracket began on the old plant and was last seen after the cut.
                // Keep the post-cut point only; the pump logs the trim.
                StageSeen[stage] = seen with { FirstSeen = seen.LastSeen };
                removed = true;
            }
        }
        if (WiltSeenAt is { } w && w <= cut)
        {
            WiltSeenAt = null;
            removed = true;
        }
        if (SeenFineAt is { } f && f <= cut)
        {
            SeenFineAt = null;
            removed = true;
        }
        if (LastTended is { } t)
        {
            var leaves = t <= cut
                || (reason == RebaseReason.NewPlantingSighted
                    && oldSpecies != 0 && newSpecies != 0 && newSpecies != oldSpecies
                    && LastTendedSpecies == oldSpecies);
            if (leaves)
            {
                LastTended = null; LastTendedBy = null; LastTendedSpecies = 0;
                removed = true;
            }
        }

        if (PlantingResetAt is null || cut >= PlantingResetAt)
        {
            PlantingResetAt = cut;
            PlantingResetReason = reason;
        }
        return new RebaseEvent(this, reason, cut, by, removed);
    }
}
