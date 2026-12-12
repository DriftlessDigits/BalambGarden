using BalambGarden.Engine.Census;
using BalambGarden.Engine.Ledger;
using BalambGarden.Engine.Sensing;
using Xunit;

namespace BalambGarden.Engine.Tests.Census;

public class CensusEngineTests
{
    private static readonly EstateKey Gardener = new(340, 11, 32);
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-08-13T19:00:00Z");

    private static ReceiptEvent Tend(int slot, byte stage = 1) =>
        new(Gardener, PatchOrdinal: 0, BedSlot: slot, ReceiptVerb.Tend,
            SpeciesIndex: 0x41, Stage: stage, At: T0);

    [Fact] // claim-on-action: a completed tend on a bound patch claims the bed
    public void TendReceiptClaimsAndObserves()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, mapKey: 110);

        var bed = engine.OnReceipt(Tend(slot: 3));

        Assert.NotNull(bed);
        Assert.Equal(110, bed!.MapKey);
        Assert.Equal(3, bed.BedSlot);
        Assert.Equal(T0, bed.LastTended);
        Assert.Equal(Hand.Own, bed.LastTendedBy);
        Assert.Null(bed.Latest);                     // a tend is a clock, not a reading
    }

    [Fact] // a harvest receipt EMPTIES the record (ruled 2026-08-28: "if we are confident we
    // did a thing, show it") - the receipt is itself the emptying witness, so the row must not
    // keep claiming the old contents until the two-settled-reads reconcile catches up. The row
    // survives; its contents and clocks leave with the crop, exactly like a reads-empty rebase.
    public void HarvestReceiptEmptiesTheRecord()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, mapKey: 110);
        engine.OnReceipt(Tend(slot: 3, stage: 4));

        var bed = engine.OnReceipt(new ReceiptEvent(
            Gardener, PatchOrdinal: 0, BedSlot: 3, ReceiptVerb.Harvest,
            SpeciesIndex: 0x41, Stage: 4, At: T0.AddHours(1)));

        Assert.NotNull(bed);
        Assert.Null(bed!.Latest);
        Assert.Null(bed.LastTended);
        Assert.Single(engine.LedgerBeds); // the row itself stays - it is still our bed
    }

    [Fact] // a harvest on an unrecorded-but-bound bed still claims the row (we stood there and
    // did it) - just an empty one, which is the truth of it post-harvest
    public void HarvestReceiptOnFreshRowClaimsItEmpty()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, mapKey: 110);

        var bed = engine.OnReceipt(new ReceiptEvent(
            Gardener, PatchOrdinal: 0, BedSlot: 3, ReceiptVerb.Harvest,
            SpeciesIndex: 0, Stage: 0, At: T0));

        Assert.NotNull(bed);
        Assert.Null(bed!.Latest);
    }

    [Fact] // no binding = no claim: a receipt can't attach to a patch we can't identify
    public void UnboundPatchReceiptDoesNotClaim()
    {
        var engine = new CensusEngine(new LedgerStore());
        Assert.Null(engine.OnReceipt(Tend(3)));
        Assert.Empty(engine.LedgerBeds);
    }

    [Fact] // re-binding overwrites: mismatch triggers re-bind, never silent trust
    public void RebindOverwrites()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        engine.Bind(Gardener, 0, 116);
        Assert.Equal(116, engine.BoundKey(Gardener, 0));
    }

    [Fact]
    public void RetireMarksRowRetiredWithoutRemovingItOrItsPlantingData()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        var bed = engine.OnReceipt(Tend(3))!;
        var retiredAt = T0.AddHours(2);

        engine.Retire(bed, retiredAt);

        Assert.Same(bed, Assert.Single(engine.LedgerBeds));
        Assert.Equal(retiredAt, bed.RetiredAt);
        Assert.True(bed.IsRetired);
        Assert.Equal(T0, bed.LastTended);
    }

    [Fact] // same bed, second receipt: one record, two observations - never duplicates
    public void SecondReceiptOnSameBedDoesNotDuplicate()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        engine.OnReceipt(Tend(3));
        engine.OnReceipt(Tend(3, stage: 2));
        Assert.Single(engine.LedgerBeds);
    }

    [Fact] // sightings feed claimed beds; unclaimed ward data stays ephemeral
    public void MapSightingObservesClaimedOnly()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        engine.OnReceipt(Tend(3));   // claims slot 3 only

        var readings = Enumerable.Range(0, 8)
            .Select(i => new BalambGarden.Engine.Sensing.BedReading(
                i, (ushort)(i % 2 == 0 ? 0x41 : 0x11), 2, 0, true))
            .ToList();

        var count = engine.OnMapSighting(Gardener, mapKey: 110, readings, T0.AddDays(1));

        Assert.Equal(1, count);   // only the claimed bed
        var bed = Assert.Single(engine.LedgerBeds);
        Assert.Single(bed.StageSeen);
        Assert.Equal(ObservationSource.MapSighting, bed.Latest!.Source);
        Assert.Equal(2, bed.Latest.Stage);
    }

    [Fact] // sighting for a different key does not touch this bed
    public void MapSightingWrongKeyIgnored()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        engine.OnReceipt(Tend(3));
        var readings = new List<BalambGarden.Engine.Sensing.BedReading>
            { new(3, 0x41, 3, 0, true) };
        Assert.Equal(0, engine.OnMapSighting(Gardener, mapKey: 116, readings, T0.AddDays(1)));
    }

    [Fact]
    public void SightingCreatesRowsForABoundOutdoorKey()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(340, 11, 32);
        engine.Bind(estate, patchOrdinal: 1, mapKey: 116);

        var landed = engine.OnMapSighting(estate, 116,
            [new BedReading(0, 0x41, 4, 0, true), new BedReading(1, 0x11, 4, 0, true)],
            DateTimeOffset.UtcNow, mayRecord: true);

        Assert.Equal(2, landed);
        Assert.Equal(2, store.Beds.Count);
        Assert.All(store.Beds, b => Assert.Equal(1, b.PatchOrdinal));
        Assert.Equal(4, store.Beds[0].Latest!.Stage);
    }

    [Fact]
    public void SightingNeverCreatesRowsForAnUnboundKey()   // ward-visible neighbor data stays ephemeral
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var landed = engine.OnMapSighting(new EstateKey(340, 11, 32), 62,
            [new BedReading(0, 0x41, 4, 0, true)], DateTimeOffset.UtcNow, mayRecord: true);
        Assert.Equal(0, landed);
        Assert.Empty(store.Beds);
    }

    [Fact]
    public void SightingWithoutRecordRightsOnlyUpdatesExistingRows()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(340, 11, 32);
        engine.Bind(estate, 0, 110);
        engine.OnMapSighting(estate, 110,
            [new BedReading(0, 0x41, 2, 0, true)], DateTimeOffset.UtcNow, mayRecord: false);
        Assert.Empty(store.Beds);
    }

    [Fact]
    public void PotSightingBindsAndCreatesItsOwnRow()   // indoor map is house-scoped (08-13); idx==key (08-15)
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = EstateKey.Apartment(979, 7, 0, 29);
        var landed = engine.OnMapSighting(estate, 0,
            [new BedReading(0, 44, 2, 0, true)], DateTimeOffset.UtcNow, isPot: true, mayRecord: true);
        Assert.Equal(1, landed);
        Assert.Equal(0, engine.BoundKey(estate, 0, isPot: true));
        var bed = Assert.Single(store.Beds);
        Assert.True(bed.IsPot);
    }

    [Fact]
    public void EmptyBedsCreateNoRows()   // a bare bed has nothing to record
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(340, 11, 32);
        engine.Bind(estate, 0, 110);
        engine.OnMapSighting(estate, 110,
            [new BedReading(0, 0, 0, 0, false)], DateTimeOffset.UtcNow, mayRecord: true);
        Assert.Empty(store.Beds);
    }

    [Fact] // pot-gate (08-16): when the furniture vector disowns a key, its row and binding die
    public void PrunePhantomPotsRemovesRowsAndBindings()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(344, 24, 41);
        foreach (var key in new[] { 126, 127, 128, 129, 117, 194 })   // 4 real + 2 phantoms
            engine.OnMapSighting(estate, key, [new BedReading(0, 44, 3, 0, true)],
                T0, isPot: true, mayRecord: true);

        var pruned = engine.PrunePhantomPots(estate, [117, 194]);

        Assert.Equal(2, pruned);
        Assert.Equal(4, store.Beds.Count);
        Assert.All(store.Beds, b => Assert.Contains(b.MapKey, new[] { 126, 127, 128, 129 }));
        Assert.Null(engine.BoundKey(estate, 117, isPot: true));
        Assert.NotNull(engine.BoundKey(estate, 126, isPot: true));
    }

    [Fact] // prune speaks the pot namespace only - outdoor twins of the number are untouched
    public void PrunePhantomPotsLeavesOutdoorAndOtherEstatesAlone()
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(344, 24, 41);
        var elsewhere = new EstateKey(649, 4, 52);
        engine.Bind(estate, 0, mapKey: 117);   // outdoor patch that happens to share the number
        engine.OnReceipt(new ReceiptEvent(estate, 0, 0, ReceiptVerb.Tend, 0x41, 2, T0));
        engine.OnMapSighting(elsewhere, 117, [new BedReading(0, 44, 3, 0, true)],
            T0, isPot: true, mayRecord: true);

        var pruned = engine.PrunePhantomPots(estate, [117]);

        Assert.Equal(0, pruned);
        Assert.Equal(2, store.Beds.Count);
        Assert.Equal(117, engine.BoundKey(estate, 0));
        Assert.NotNull(engine.BoundKey(elsewhere, 117, isPot: true));
    }

    [Fact]
    public void ReceiptAlwaysCreatesTheRow()   // the ClaimOnAction=false path is gone
    {
        var store = new LedgerStore();
        var engine = new CensusEngine(store);
        var estate = new EstateKey(340, 11, 32);
        engine.Bind(estate, 0, 110);
        var bed = engine.OnReceipt(new ReceiptEvent(estate, 0, 0, ReceiptVerb.Tend, 0x41, 2, DateTimeOffset.UtcNow));
        Assert.NotNull(bed);
    }

    // ---------------------------------------------------------------- reconcile
    // 2026-08-18 ruling: the game wins on content mismatch. A live read that contradicts
    // the ledger's idea of what is growing means the row's planting changed while nobody
    // was watching (a housemate harvested or replanted) - the old ring and tend clock
    // describe a plant that is gone, so they rebase rather than argue.

    private static ClaimedBed TendedBed(CensusEngine engine, byte stage = 2)
    {
        engine.Bind(Gardener, 0, 110);
        engine.OnMapSighting(Gardener, 110, [new BedReading(3, 0x41, stage, 0, true)], T0, mayRecord: true);
        return engine.OnReceipt(Tend(slot: 3, stage))!;
    }

    [Fact] // different species live = new planting: ring and tend clock rebase, row survives
    public void SightingWithDifferentSpeciesRebasesTheRow()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine);

        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0x30, 1, 0, true)], T0.AddDays(1), mayRecord: true);

        Assert.Single(engine.LedgerBeds);
        Assert.Equal(0x30, bed.Latest!.SpeciesIndex);   // old evidence left with the old plant
        Assert.Single(bed.StageSeen);
        Assert.Equal(RebaseReason.NewPlantingSighted, bed.PlantingResetReason);
        Assert.Equal(T0, bed.PlantingResetAt);           // the cut = our last look at the old plant
        Assert.Null(bed.LastTended);                    // our watering receipt watered the OLD plant
    }

    [Fact] // stage went BACKWARD on the same species = replanted same crop: also a new planting
    public void SightingWithRegressedStageRebasesTheRow()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine, stage: 3);

        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0x41, 1, 0, true)], T0.AddDays(1), mayRecord: true);

        Assert.Equal(1, bed.Latest!.Stage);
        Assert.Equal(1, bed.MaxStageSeen);
        Assert.Null(bed.LastTended);
    }

    [Fact] // same species, stage moved forward: normal life - ring grows, anchors survive
    public void SightingThatAgreesKeepsRingAndTendClock()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine, stage: 2);

        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0x41, 3, 0, true)], T0.AddDays(1), mayRecord: true);

        Assert.Equal(2, bed.StageSeen.Count);        // stage 2 and stage 3 both bracketed
        Assert.Equal(T0, bed.LastTended);
    }

    [Fact] // reads empty on a row with contents: the plant is gone; the row empties, stays
    public void SightingThatReadsEmptyEmptiesTheRow()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine);

        var landed = engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0, 0, 0, Occupied: false)], T0.AddDays(1), mayRecord: true);

        Assert.Single(engine.LedgerBeds);            // the bed is still ours...
        Assert.False(bed.HasPlanting);                // ...but nothing grows in it
        Assert.Equal(RebaseReason.ReadsEmpty, bed.PlantingResetReason);
        Assert.Null(bed.LastTended);
        Assert.Equal(1, landed);                     // the rebase is a change worth saving
    }

    [Fact] // an empty read against an already-empty row is silence, not a change
    public void EmptyReadOnEmptyRowLandsNothing()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine);
        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0, 0, 0, Occupied: false)], T0.AddDays(1), mayRecord: true);

        var landed = engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0, 0, 0, Occupied: false)], T0.AddDays(2), mayRecord: true);

        Assert.Equal(0, landed);
        Assert.False(bed.HasPlanting);
    }

    [Fact] // rebase is destructive, so it gates on mayRecord; unvouched sightings stay
    public void ReconcileRequiresMayRecord()      // additive-only (existing rows still observe)
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine);

        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0, 0, 0, Occupied: false)], T0.AddDays(1));
        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0x30, 1, 0, true)], T0.AddDays(1));

        Assert.Equal(0x30, bed.Latest!.SpeciesIndex);   // sighted, never rebased
        Assert.Null(bed.PlantingResetAt);
        Assert.Equal(T0, bed.LastTended);               // the tend clock survived
    }

    [Fact] // a harvested pot's map entry VANISHES (08-15): absent from a settled read = emptied
    public void AbsentPotKeyRebasesItsRow()
    {
        var engine = new CensusEngine(new LedgerStore());
        var estate = new EstateKey(344, 24, 41);
        foreach (var key in new[] { 126, 127 })
            engine.OnMapSighting(estate, key, [new BedReading(0, 44, 3, 0, true)],
                T0, isPot: true, mayRecord: true);

        var rebased = engine.ReconcileAbsentPots(estate, presentKeys: [127], at: T0.AddHours(1));

        Assert.Equal(1, rebased);
        Assert.Equal(2, engine.LedgerBeds.Count);    // both rows survive
        var gone = engine.LedgerBeds.First(b => b.MapKey == 126);
        Assert.False(gone.HasPlanting);
        Assert.Equal(RebaseReason.PotAbsent, gone.PlantingResetReason);
        Assert.True(engine.LedgerBeds.First(b => b.MapKey == 127).HasPlanting);
    }

    [Fact] // an already-empty row is already right - absence is not news twice
    public void AbsentPotReconcileIsIdempotent()
    {
        var engine = new CensusEngine(new LedgerStore());
        var estate = new EstateKey(344, 24, 41);
        engine.OnMapSighting(estate, 126, [new BedReading(0, 44, 3, 0, true)],
            T0, isPot: true, mayRecord: true);
        engine.ReconcileAbsentPots(estate, presentKeys: [], at: T0.AddHours(1));

        Assert.Equal(0, engine.ReconcileAbsentPots(estate, presentKeys: [], at: T0.AddHours(2)));
    }

    [Fact] // unknown species live (0) is a shrug, not a contradiction - never rebases
    public void UnknownLiveSpeciesDoesNotRebase()
    {
        var engine = new CensusEngine(new LedgerStore());
        var bed = TendedBed(engine, stage: 2);

        engine.OnMapSighting(Gardener, 110,
            [new BedReading(3, 0, 2, 0, true)], T0.AddDays(1), mayRecord: true);

        Assert.Single(bed.StageSeen);                // stage 2 twice = one bracket
        Assert.Null(bed.PlantingResetAt);
        Assert.Equal(T0, bed.LastTended);
    }

    // ------------------------------------------------------------------ retire and auto-revive

    [Fact] // rethink slice 13: an own sowing revives a retired bed or pot
    public void OwnPlantReceiptRevivesRetiredContainer()
    {
        var engine = new CensusEngine(new LedgerStore());
        var estate = new EstateKey(344, 24, 41);
        engine.Bind(estate, 126, 126, isPot: true);
        engine.OnMapSighting(estate, 126, [new BedReading(0, 44, 3, 0, true)], T0, isPot: true, mayRecord: true);
        var pot = Assert.Single(engine.LedgerBeds);

        engine.Retire(pot, T0.AddHours(1));
        Assert.True(pot.IsRetired);

        engine.OnReceipt(new ReceiptEvent(estate, 126, 0, ReceiptVerb.Plant, 0x41, 0, T0.AddHours(2), IsPot: true));

        Assert.Null(pot.RetiredAt);
        Assert.False(pot.IsRetired);
        Assert.Equal(0x41, pot.Latest!.SpeciesIndex);
    }

    [Fact] // a live sighting with an occupied living plant (including stage 0 fresh sow) revives a retired container
    public void LivingSightingRevivesRetiredContainer()
    {
        var engine = new CensusEngine(new LedgerStore());
        var estate = new EstateKey(344, 24, 41);
        engine.OnMapSighting(estate, 126, [new BedReading(0, 44, 5, 0, true)], T0, isPot: true, mayRecord: true);
        var pot = Assert.Single(engine.LedgerBeds);
        engine.Retire(pot, T0.AddHours(1));

        // Fresh resow at stage 0 (living) revives and rebases past the dead read.
        engine.OnMapSighting(estate, 126, [new BedReading(0, 49, 0, 0, true)], T0.AddHours(2), isPot: true, mayRecord: true);

        Assert.Null(pot.RetiredAt);
        Assert.False(pot.IsRetired);
        Assert.Equal(49, pot.Latest!.SpeciesIndex);

        // Also revives on stage 1..4 for a retired container whose old planting was empty.
        pot.Rebase(RebaseReason.ReadsEmpty, T0.AddHours(3));
        engine.Retire(pot, T0.AddHours(4));
        engine.OnMapSighting(estate, 126, [new BedReading(0, 49, 2, 0, true)], T0.AddHours(5), isPot: true, mayRecord: true);

        Assert.Null(pot.RetiredAt);
    }

    [Fact] // an empty sighting, dead sighting, unknown species, or absent pot NEVER revives a retired container
    public void EmptyDeadUnknownOrAbsentSightingsDoNotReviveRetiredContainer()
    {
        var engine = new CensusEngine(new LedgerStore());
        var estate = new EstateKey(344, 24, 41);
        engine.OnMapSighting(estate, 126, [new BedReading(0, 49, 5, 0, true)], T0, isPot: true, mayRecord: true);
        var pot = Assert.Single(engine.LedgerBeds);
        var retiredAt = T0.AddHours(1);
        engine.Retire(pot, retiredAt);

        // Dead plant sighting (stage 5) keeps it retired.
        engine.OnMapSighting(estate, 126, [new BedReading(0, 49, GardenStage.Dead, 0, true)],
            T0.AddHours(2), isPot: true, mayRecord: true);
        Assert.Equal(retiredAt, pot.RetiredAt);

        // Occupied with species 0 (unidentified) keeps it retired.
        engine.OnMapSighting(estate, 126, [new BedReading(0, 0, 1, 0, true)],
            T0.AddHours(3), isPot: true, mayRecord: true);
        Assert.Equal(retiredAt, pot.RetiredAt);

        // Empty map sighting clears contents but keeps it retired.
        engine.OnMapSighting(estate, 126, [new BedReading(0, 0, 0, 0, false)],
            T0.AddHours(4), isPot: true, mayRecord: true);
        Assert.Equal(retiredAt, pot.RetiredAt);
        Assert.False(pot.HasPlanting);

        // Re-plant then ReconcileAbsentPots -> contents clear, still retired.
        Seed.Plant(pot, T0.AddHours(5), 49);
        engine.Retire(pot, T0.AddHours(6));
        engine.ReconcileAbsentPots(estate, presentKeys: [], at: T0.AddHours(7));
        Assert.Equal(T0.AddHours(6), pot.RetiredAt);
        Assert.False(pot.HasPlanting);
    }

    [Fact] // without record rights (unrostered estate), a sighting never un-retires
    public void SightingWithoutMayRecordDoesNotReviveRetiredContainer()
    {
        var engine = new CensusEngine(new LedgerStore());
        engine.Bind(Gardener, 0, 110);
        var bed = TendedBed(engine, stage: 2);
        engine.Retire(bed, T0.AddHours(1));

        engine.OnMapSighting(Gardener, 110, [new BedReading(3, 0x41, 3, 0, true)], T0.AddHours(2), mayRecord: false);

        Assert.Equal(T0.AddHours(1), bed.RetiredAt);
    }
}
