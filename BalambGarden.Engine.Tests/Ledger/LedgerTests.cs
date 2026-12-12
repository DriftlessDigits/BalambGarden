using BalambGarden.Engine.Census;
using BalambGarden.Engine.Ledger;
using Xunit;

namespace BalambGarden.Engine.Tests.Ledger;

public class LedgerTests
{
    private static readonly EstateKey Gardener = new(TerritoryId: 340, Ward: 11, Plot: 32);
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-08-13T19:10:00Z");

    private static ClaimedBed NewBed() => new()
    {
        Estate = Gardener, MapKey = 110, PatchOrdinal = 0, BedSlot = 3,
        IsPot = false, FirstRecorded = T0,
    };

    [Fact] // 0-based raw storage, +1 display only (Frame 2 / probe-proven gotcha)
    public void DisplayConvertsZeroBasedToHuman()
        => Assert.Equal("Ward 12 Plot 33", Gardener.DisplayLabel());

    [Fact]
    public void FreshLedgerIsCurrentVersion()
        => Assert.Equal(LedgerStore.CurrentVersion, new LedgerStore().Version);

    [Fact] // RUN, not reasoned (pass-3 F): hands, brackets, fence and reason all survive the file
    public void PlantingRecordRoundTripsThroughJson()
    {
        var store = new LedgerStore();
        var bed = NewBed();
        Seed.Plant(bed, T0, 0x41, by: Seed.Household);
        Seed.Sight(bed, T0.AddHours(1), 0x41, 1);
        Seed.Sight(bed, T0.AddHours(30), 0x41, 2);
        Seed.Tend(bed, T0.AddHours(2), 0x41);
        bed.WireEntity = "entity-a";
        store.Beds.Add(bed);
        store.Bindings[$"{Gardener.TerritoryId}:{Gardener.Ward}:{Gardener.Plot}:-1#0"] = 110;

        var json = store.ToJson();
        Assert.Contains("\"PlantedBy\": \"hhbbaa\"", json);      // a bare slug, never an object, never a name
        Assert.DoesNotContain("RingStorage", json);
        Assert.DoesNotContain("HasPlanting", json);                 // derived values never persist
        Assert.DoesNotContain("NewestEvidenceAt", json);

        var restored = LedgerStore.FromJson(json);
        var rb = Assert.Single(restored.Beds);
        Assert.Equal(Gardener, rb.Estate);
        Assert.Equal(110, rb.MapKey);
        Assert.Equal(3, rb.BedSlot);
        Assert.Equal("entity-a", rb.WireEntity);
        Assert.Equal(T0, rb.PlantedAt);
        Assert.Equal(Seed.Household, rb.PlantedBy);
        Assert.Equal(0x41, rb.PlantedSpecies);
        Assert.Equal(T0.AddHours(2), rb.LastTended);
        Assert.Equal(Hand.Own, rb.LastTendedBy);
        Assert.Equal(0x41, rb.LastTendedSpecies);
        Assert.Equal(2, rb.StageSeen.Count);
        Assert.Equal(T0.AddHours(1), rb.StageSeen[1].FirstSeen);
        Assert.Equal(T0.AddHours(30), rb.StageSeen[2].LastSeen);
        Assert.Equal(T0, rb.PlantingResetAt);
        Assert.Equal(RebaseReason.PlantReceipt, rb.PlantingResetReason);
        Assert.Equal(2, rb.Latest!.Stage);
        Assert.Equal(ObservationSource.MapSighting, rb.Latest.Source);
        Assert.Equal(110, restored.Bindings[$"{Gardener.TerritoryId}:{Gardener.Ward}:{Gardener.Plot}:-1#0"]);
    }

    [Fact]
    public void NullHandsRoundTripAsAbsent()
    {
        var store = new LedgerStore();
        var bed = NewBed();
        Seed.Sight(bed, T0, 0x41, 1);
        store.Beds.Add(bed);

        var json = store.ToJson();
        Assert.DoesNotContain("PlantedBy", json);
        var rb = Assert.Single(LedgerStore.FromJson(json).Beds);
        Assert.Null(rb.PlantedBy);
        Assert.Null(rb.LastTendedBy);
        Assert.False(rb.LastTendedIsExternal);
    }

    [Fact] // rethink slice 19: a pot seen wilting is still wilting after a plugin reload
    public void APotWiltSightingSurvivesTheFile()
    {
        var store = new LedgerStore();
        var pot = new ClaimedBed { Estate = Gardener, MapKey = 4, PatchOrdinal = 4, BedSlot = 0, IsPot = true, FirstRecorded = T0 };
        Seed.Sight(pot, T0, 0x41, 2);
        pot.SightWilt(T0, wilting: true, stage: 2);
        store.Beds.Add(pot);

        var restored = Assert.Single(LedgerStore.FromJson(store.ToJson()).Beds);

        Assert.Equal(T0, restored.WiltSeenAt);
    }

    /// <summary>A v4 ledger exactly as the plugin wrote it before slice 19: the bytes main at
    /// e34f316 serialized for a pot sown, read at stage 2 and watered (captured by running that
    /// commit's <see cref="LedgerStore.ToJson"/>, not typed by hand).</summary>
    private const string PreSightingLedger = """
        {
          "Version": 4,
          "Beds": [
            {
              "Estate": {
                "TerritoryId": 340,
                "Ward": 11,
                "Plot": 32,
                "Room": -1,
                "IsApartment": false,
                "ApartmentDivision": -1,
                "IsIndoorOnly": false
              },
              "MapKey": 4,
              "PatchOrdinal": 4,
              "BedSlot": 0,
              "IsPot": true,
              "ClaimedAt": "2026-08-13T19:10:00+00:00",
              "Latest": {
                "At": "2026-08-13T20:10:00+00:00",
                "SpeciesIndex": 65,
                "Stage": 2,
                "Source": "MapSighting"
              },
              "PlantedAt": "2026-08-13T19:10:00+00:00",
              "PlantedBy": "own",
              "PlantedSpecies": 65,
              "StageSeen": {
                "2": {
                  "FirstSeen": "2026-08-13T20:10:00+00:00",
                  "LastSeen": "2026-08-13T20:10:00+00:00"
                }
              },
              "LastTended": "2026-08-13T21:10:00+00:00",
              "LastTendedBy": "own",
              "LastTendedSpecies": 65,
              "PlantingResetAt": "2026-08-13T19:10:00+00:00",
              "PlantingResetReason": "PlantReceipt"
            }
          ],
          "Bindings": {},
          "Estates": [],
          "RelayCursor": "0",
          "ForeignHold": []
        }
        """;

    [Fact] // the diffable load: no version bump, no migration - an older file reads as "no sighting" and writes back unchanged
    public void ALedgerFromBeforeTheSightingLoadsWithNoneAndNoOtherChange()
    {
        var store = LedgerStore.FromJson(PreSightingLedger);

        Assert.Equal(4, store.Version);
        Assert.Null(Assert.Single(store.Beds).WiltSeenAt);
        Assert.Equal(PreSightingLedger.ReplaceLineEndings("\n"), store.ToJson().ReplaceLineEndings("\n"));
    }

    [Fact] // rethink slice 21: a pot seen fine keeps its floor through a plugin reload
    public void APotSeenFineSurvivesTheFile()
    {
        var store = new LedgerStore();
        var pot = new ClaimedBed { Estate = Gardener, MapKey = 4, PatchOrdinal = 4, BedSlot = 0, IsPot = true, FirstRecorded = T0 };
        Seed.Sight(pot, T0, 0x41, 2);
        pot.SightWilt(T0, wilting: false, stage: 2);
        store.Beds.Add(pot);

        var restored = Assert.Single(LedgerStore.FromJson(store.ToJson()).Beds);

        Assert.Equal(T0, restored.SeenFineAt);
    }

    /// <summary>A v4 ledger exactly as the plugin wrote it before slice 21: the bytes main at
    /// 8d9c9f6 serialized for a pot sown, watered, then read fine at stage 2 (captured by running
    /// that commit's <see cref="LedgerStore.ToJson"/>, not typed by hand).</summary>
    private const string PreFloorLedger = """
        {
          "Version": 4,
          "Beds": [
            {
              "Estate": {
                "TerritoryId": 342,
                "Ward": 1,
                "Plot": 1,
                "Room": -1,
                "IsApartment": false,
                "ApartmentDivision": -1,
                "IsIndoorOnly": false
              },
              "MapKey": 3,
              "PatchOrdinal": 3,
              "BedSlot": 0,
              "IsPot": true,
              "ClaimedAt": "2026-11-10T13:10:00+00:00",
              "Latest": {
                "At": "2026-11-11T09:10:00+00:00",
                "SpeciesIndex": 49,
                "Stage": 2,
                "Source": "MapSighting"
              },
              "PlantedAt": "2026-11-10T13:10:00+00:00",
              "PlantedBy": "own",
              "PlantedSpecies": 49,
              "StageSeen": {
                "2": {
                  "FirstSeen": "2026-11-11T09:10:00+00:00",
                  "LastSeen": "2026-11-11T09:10:00+00:00"
                }
              },
              "LastTended": "2026-11-10T15:10:00+00:00",
              "LastTendedBy": "own",
              "LastTendedSpecies": 49,
              "PlantingResetAt": "2026-11-10T13:10:00+00:00",
              "PlantingResetReason": "PlantReceipt"
            }
          ],
          "Bindings": {},
          "Estates": [],
          "RelayCursor": "0",
          "ForeignHold": []
        }
        """;

    [Fact] // the diffable load: no version bump, no migration - an older file reads as "no floor" and writes back unchanged
    public void ALedgerFromBeforeTheFloorLoadsWithNoneAndNoOtherChange()
    {
        var store = LedgerStore.FromJson(PreFloorLedger);

        Assert.Equal(4, store.Version);
        Assert.Null(Assert.Single(store.Beds).SeenFineAt);
        Assert.Equal(PreFloorLedger.ReplaceLineEndings("\n"), store.ToJson().ReplaceLineEndings("\n"));
    }

    [Fact] // an older plugin build reading a file this one wrote skips the field (rolling back loses only the sighting)
    public void AnUnknownFieldIsSkippedNotRefused()
    {
        var newer = PreSightingLedger.Replace("\"PlantingResetReason\": \"PlantReceipt\"",
            "\"PlantingResetReason\": \"PlantReceipt\",\n      \"SomeLaterField\": \"2026-11-08T19:00:00+00:00\"");

        var store = LedgerStore.FromJson(newer);

        Assert.Single(store.Beds);
    }

    [Fact] // a v2 file's ring reads into the seam and nothing else breaks
    public void VersionTwoRingReadsIntoTheLegacySeam()
    {
        const string json = """
        {
          "Version": 2,
          "Beds": [
            {
              "Estate": { "TerritoryId": 340, "Ward": 11, "Plot": 32, "Room": -1 },
              "MapKey": 110, "PatchOrdinal": 0, "BedSlot": 3, "IsPot": false,
              "ClaimedAt": "2026-08-13T19:10:00+00:00",
              "LastTended": "2026-08-13T19:10:00+00:00",
              "RingStorage": [
                { "At": "2026-08-13T19:10:00+00:00", "SpeciesIndex": 65, "Stage": 1, "Source": "PlantReceipt" },
                { "At": "2026-08-14T19:10:00+00:00", "SpeciesIndex": 65, "Stage": 2, "Source": "MapSighting" }
              ],
              "Ring": [],
              "Latest": { "At": "2026-08-14T19:10:00+00:00", "SpeciesIndex": 65, "Stage": 2, "Source": "MapSighting" }
            }
          ],
          "Bindings": {}, "Estates": []
        }
        """;
        var store = LedgerStore.FromJson(json);
        var bed = Assert.Single(store.Beds);
        Assert.Equal(2, store.Version);
        Assert.Equal(2, bed.LegacyRing!.Count);
        Assert.Equal(2, bed.Latest!.Stage);
        Assert.Empty(bed.StageSeen);
    }

    [Fact] // rethink slice 13: RetiredAt is local-only, persists when set, and omits when null
    public void RetiredAtRoundTripsWhenSetAndOmitsWhenNull()
    {
        var store = new LedgerStore();
        var active = NewBed();
        var retired = new ClaimedBed
        {
            Estate = Gardener, MapKey = 4, PatchOrdinal = 4, BedSlot = 0, IsPot = true,
            FirstRecorded = T0, RetiredAt = T0.AddHours(3),
        };
        store.Beds.Add(active);
        store.Beds.Add(retired);

        var json = store.ToJson();
        Assert.DoesNotContain("IsRetired", json);
        Assert.Contains("\"RetiredAt\":", json);

        var restored = LedgerStore.FromJson(json);
        Assert.Null(restored.Beds[0].RetiredAt);
        Assert.False(restored.Beds[0].IsRetired);
        Assert.Equal(T0.AddHours(3), restored.Beds[1].RetiredAt);
        Assert.True(restored.Beds[1].IsRetired);
    }
}
