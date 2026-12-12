using System.Runtime.CompilerServices;
using BalambGarden.Engine.Ledger;
using Xunit;

namespace BalambGarden.Engine.Tests.Ledger;

/// <summary>v4 -> v5 migration (rethink slice 13): ledger files bump from version 4 to 5,
/// copying the original v4 bytes to <c>.pre-v5.bak</c> beside the ledger before writing v5,
/// without altering any existing bed, pot, binding, estate, cursor, or parked receipt.</summary>
public class LedgerV5MigrationTests
{
    private static string ReferencePath([CallerFilePath] string path = "")
        => Path.Combine(Path.GetDirectoryName(path)!, "ledger-reference.json");

    /// <summary>The exact v4 ledger-reference.json bytes from commit e05b122 before v5.</summary>
    private const string V4ReferenceLedger = """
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
              "MapKey": 110,
              "PatchOrdinal": 0,
              "BedSlot": 3,
              "IsPot": false,
              "ClaimedAt": "2026-11-01T18:00:00+00:00",
              "WireEntity": "entity-bed",
              "Latest": {
                "At": "2026-11-03T00:00:00+00:00",
                "SpeciesIndex": 65,
                "Stage": 2,
                "Source": "MapSighting"
              },
              "PlantedAt": "2026-11-01T18:00:00+00:00",
              "PlantedBy": "hhbbaa",
              "PlantedSpecies": 65,
              "StageSeen": {
                "1": {
                  "FirstSeen": "2026-11-01T19:00:00+00:00",
                  "LastSeen": "2026-11-01T19:00:00+00:00"
                },
                "2": {
                  "FirstSeen": "2026-11-03T00:00:00+00:00",
                  "LastSeen": "2026-11-03T00:00:00+00:00"
                }
              },
              "LastTended": "2026-11-03T01:00:00+00:00",
              "LastTendedBy": "own",
              "LastTendedSpecies": 65,
              "PlantingResetAt": "2026-11-01T18:00:00+00:00",
              "PlantingResetReason": "PlantReceipt"
            },
            {
              "Estate": {
                "TerritoryId": 340,
                "Ward": 11,
                "Plot": 32,
                "Room": 0,
                "IsApartment": false,
                "ApartmentDivision": -1,
                "IsIndoorOnly": false
              },
              "MapKey": 4,
              "PatchOrdinal": 4,
              "BedSlot": 0,
              "IsPot": true,
              "ClaimedAt": "2026-11-01T18:00:00+00:00",
              "WireEntity": "entity-pot",
              "Latest": {
                "At": "2026-11-03T20:00:00+00:00",
                "SpeciesIndex": 49,
                "Stage": 3,
                "Source": "MapSighting"
              },
              "PlantedAt": "2026-11-01T20:00:00+00:00",
              "PlantedBy": "own",
              "PlantedSpecies": 49,
              "StageSeen": {
                "2": {
                  "FirstSeen": "2026-11-03T10:00:00+00:00",
                  "LastSeen": "2026-11-03T10:00:00+00:00"
                },
                "3": {
                  "FirstSeen": "2026-11-03T20:00:00+00:00",
                  "LastSeen": "2026-11-03T20:00:00+00:00"
                }
              },
              "LastTended": "2026-11-01T21:00:00+00:00",
              "LastTendedBy": "own",
              "LastTendedSpecies": 49,
              "WiltSeenAt": "2026-11-03T20:00:00+00:00",
              "SeenFineAt": "2026-11-03T10:00:00+00:00",
              "PlantingResetAt": "2026-11-01T20:00:00+00:00",
              "PlantingResetReason": "PlantReceipt"
            }
          ],
          "Bindings": {
            "340:11:32:-1#0": 110
          },
          "Estates": [
            {
              "Key": {
                "TerritoryId": 340,
                "Ward": 11,
                "Plot": 32,
                "Room": -1,
                "IsApartment": false,
                "ApartmentDivision": -1,
                "IsIndoorOnly": false
              },
              "Nickname": "Home",
              "FirstSeen": "2026-11-01T18:00:00+00:00",
              "LastVisited": "2026-11-04T18:00:00+00:00"
            }
          ],
          "RelayCursor": "4242",
          "ForeignHold": [
            {
              "Receipt": {
                "id": "hhbbaa:eraaaa:7",
                "entity": "entity-elsewhere",
                "entityType": "Bed",
                "kind": "Plant",
                "at": "2026-11-01T22:00:00+00:00",
                "source": "Chain",
                "data": {
                  "species": 65,
                  "soil": 16
                }
              },
              "ParkedAt": "2026-11-01T23:00:00+00:00"
            }
          ]
        }
        """;

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"balamb-v5-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void V4LedgerMigratesToV5WithBackupBesideItselfAndDiffableOutput()
    {
        Assert.Equal(5, LedgerStore.CurrentVersion);

        var dir = TempDir();
        try
        {
            var ledgerPath = Path.Combine(dir, "ledger-v2.json");
            var v4Normalized = V4ReferenceLedger.ReplaceLineEndings("\n");
            File.WriteAllText(ledgerPath, v4Normalized);

            var store = LedgerMigration.LoadAndMigrate(ledgerPath, out var report);

            Assert.True(report.Migrated);
            Assert.Equal(4, report.MigratedFromVersion);
            Assert.Equal(5, store.Version);
            Assert.Equal(0, report.FoldedRings);
            Assert.Equal(0, report.RenamedFences);
            Assert.Null(report.LoadError);
            Assert.Null(report.SaveError);

            // Backup created beside ledger with exact v4 bytes.
            var backupPath = ledgerPath + ".pre-v5.bak";
            Assert.Equal(backupPath, report.BackupPath);
            Assert.True(File.Exists(backupPath));
            Assert.Equal(v4Normalized, File.ReadAllText(backupPath).ReplaceLineEndings("\n"));

            // Migrated v5 file differs from v4 ONLY in the Version field and matches the v5 reference file.
            var migratedOnDisk = File.ReadAllText(ledgerPath).ReplaceLineEndings("\n");
            Assert.Equal(v4Normalized.Replace("\"Version\": 4,", "\"Version\": 5,"), migratedOnDisk);
            Assert.Equal(File.ReadAllText(ReferencePath()).ReplaceLineEndings("\n"), migratedOnDisk);

            // Reloading the migrated v5 file is a no-op and preserves round-trip integrity.
            var reloaded = LedgerMigration.LoadAndMigrate(ledgerPath, out var secondReport);
            Assert.False(secondReport.Migrated);
            Assert.Null(secondReport.BackupPath);
            Assert.Equal(5, reloaded.Version);
            Assert.Equal(migratedOnDisk, reloaded.ToJson().ReplaceLineEndings("\n"));
            Assert.All(reloaded.Beds, b => Assert.Null(b.RetiredAt));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExistingPreV5BackupIsNeverOverwrittenOnMigration()
    {
        var dir = TempDir();
        try
        {
            var ledgerPath = Path.Combine(dir, "ledger-v2.json");
            var backupPath = ledgerPath + ".pre-v5.bak";
            File.WriteAllText(ledgerPath, V4ReferenceLedger);
            File.WriteAllText(backupPath, "earlier-backup-bytes");

            var store = LedgerMigration.LoadAndMigrate(ledgerPath, out var report);

            Assert.True(report.Migrated);
            Assert.Null(report.BackupPath);
            Assert.Equal(5, store.Version);
            Assert.Equal("earlier-backup-bytes", File.ReadAllText(backupPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
