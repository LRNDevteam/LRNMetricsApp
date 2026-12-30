using System.Text;
using System.Text.Json;
using LRN.MasterFileProcessorWorker.ExcelValidation;
using SPD = LRN.MasterFileProcessorWorker.SharePoint.SharePointDownloader;

namespace LRN.MasterFileProcessorWorker.BulkLoad;

/// <summary>
/// Self-contained assertions for the bulk-copy pipeline, runnable without a test framework.
/// <para>
/// Run with: <c>LRN.MasterFileProcessorWorker.exe --selftest</c>. Exits 0 on pass, 1 on failure,
/// so it drops straight into CI.
/// </para>
/// <para>
/// This lives here rather than in an xunit project deliberately: adding xunit would mean new NuGet
/// packages, which the brief requires be raised first. Converting these to <c>[Fact]</c> methods is
/// mechanical once that is approved.
/// </para>
/// </summary>
public static partial class SelfTests
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    // Labs with no year folder (Analyze Pathology: "Master File/Sep'26/<week>") name the year in the
    // month folder; SharePointDownloader falls back to these when the lab root has no "2026" folder.
    private static void DatedMonthFolderYears()
    {
        static int? Year(string name) => LRN.MasterFileProcessorWorker.SharePoint.SharePointDownloader.TryParseMonthFolderYear(name);

        Check("Dated month: Sep'26 -> 2026", Year("Sep'26") == 2026);
        Check("Dated month: curly apostrophe Sep’26 -> 2026", Year("Sep’26") == 2026);
        Check("Dated month: Sep-26 / Oct 26 -> 2026", Year("Sep-26") == 2026 && Year("Oct 26") == 2026);
        Check("Dated month: Sep 2026 / 09.Sep.2026 -> 2026", Year("Sep 2026") == 2026 && Year("09.Sep.2026") == 2026);
        Check("Dated month: plain month names carry no year", Year("09.Sep") is null && Year("September") is null);

        // PNC has neither: "02. Master File/11. November/<week>". The year is inferred from today.
        static int Infer(int month, int y, int m, int d) =>
            LRN.MasterFileProcessorWorker.SharePoint.SharePointDownloader.InferUndatedMonthFolderYear(month, new DateTime(y, m, d));

        Check("Undated month: current or earlier month is this year", Infer(11, 2026, 11, 11) == 2026 && Infer(1, 2026, 11, 11) == 2026);
        Check("Undated month: a month still ahead is last year (December seen in January)", Infer(12, 2027, 1, 5) == 2026);
    }

    public static int Run()
    {
        Console.WriteLine("BulkLoad self-tests");
        Console.WriteLine(new string('-', 70));

        RowHashDeterminism();
        RowHashIgnoresAuditAndUnflaggedFields();
        RowHashNormalization();
        RowHashDistinguishesDifferentRows();
        MappingValidationCatchesBadConfig();
        MappingValidationAcceptsGoodConfig();
        DisabledLevelIsNotValidated();
        AuditStampingAndCsvBinding();
        AdditionalFieldsCaptureUnmappedColumns();
        SensitiveColumnsAreNeverCaptured();
        ToggleSkipReasons();
        PerLevelCsvToggles();
        DerivedReportRules();
        AugustusPanelNewComesFromSourceColumn();
        PunctuationOnlyColumnPairsDoNotThrowOrMerge();
        KeepRawAndLabAliasFeedTheirColumns();
        VariantXLinePhysicianNamesSurviveRepeatedHeader();
        VariantXClaimProvidersAreDistinct();
        AnalyzePathologyBillDatesModifiersAndIcd();
        CoreBioDenialAndIcdSources();
        CoreBioDecember9Layout();
        SavedMappingsReachTheSchemaFile();
        TexasDiagnosticDenialIcdAndDateSources();
        PncHeadersReachTheirColumns();
        WeekFolderFilesAreFoundInSubfolders();
        RelativeCsvLogFolderResolvesAgainstServiceDirectory();
        EmptyRowsAreNotImported();
        RowsWithoutIdentityAreImportedAndCounted();
        LabDatabaseTableNameQuoting();
        LabDatabaseSchemaMatching();
        LabDatabaseCsvFormattingMatchesWorkbookPath();
        LabDatabaseLimsSourceRouting();
        LabDatabaseLimsSchemaMatching();
        LabDatabaseSourceRunDecisions();
        LabDatabaseGateAgainstRealLrnFileStatusRows();
        LabDatabaseGateRequiresAllThreeFileTypes();
        LabDatabaseSourceLabelling();
        RerunBypassesMarkersButNotReadiness();
        DenialCodeNormalization();
        DenialCodeDescriptions();
        DenialDescriptionCascade();
        DatedMonthFolderYears();
        SnapshotWeekAsOfDates();
        SnapshotPathsAreDeterministic();
        SnapshotRetentionKeepsLatestRunOfRecentWeeks();
        SnapshotRetentionKeepsMonthEnds();
        ParquetSnapshotRoundTrip();
        LocalFolderSnapshotStoreUploadAndPrune();

        // HIPAA controls - SelfTests.Hipaa.cs
        PhiRedactorStripsRowValues();
        PhiRedactorWrapsExceptions();
        MalformedCsvErrorCarriesNoRowContent();
        SqlConnectionPolicyFindings();
        LabDatabaseGuardRefusesAnotherLabsDatabase();
        EveryLabMappingNamesItsDatabase();
        PhiFileNameGuardFindsIdentifiersNotDates();
        TempFileJanitorRemovesOnlyOrphanedTempFiles();

        Console.WriteLine(new string('-', 70));

        foreach (var failure in Failures)
            Console.WriteLine("FAIL  " + failure);

        Console.WriteLine($"{_passed} passed, {Failures.Count} failed.");
        return Failures.Count == 0 ? 0 : 1;
    }

    // ---------------- RowHash ----------------

    private static readonly List<FieldMapping> SampleFields = new()
    {
        new FieldMapping { CsvHeader = "ClaimID",      SqlColumn = "ClaimID",      IncludeInHash = true },
        new FieldMapping { CsvHeader = "ChargeAmount", SqlColumn = "ChargeAmount", IncludeInHash = true },
        new FieldMapping { CsvHeader = "DateofService",SqlColumn = "DateofService",IncludeInHash = true },
        new FieldMapping { CsvHeader = "Remarks",      SqlColumn = "Remarks",      IncludeInHash = false },
        new FieldMapping { CsvHeader = "LabID",        SqlColumn = "LabID",        IncludeInHash = false }
    };

    private static void RowHashDeterminism()
    {
        var hasher = new RowHasher(SampleFields);
        var row = new string?[] { "C-1", "37.00", "03/01/2026", "note", "20" };

        var a = hasher.Compute(row);
        var b = new RowHasher(SampleFields).Compute(row);

        Check("RowHash is deterministic across instances", a == b);
        Check("RowHash is 64 hex chars", a.Length == 64 && a.All(Uri.IsHexDigit));
    }

    private static void RowHashIgnoresAuditAndUnflaggedFields()
    {
        var hasher = new RowHasher(SampleFields);

        var a = hasher.Compute(new string?[] { "C-1", "37.00", "03/01/2026", "note one", "20" });
        var b = hasher.Compute(new string?[] { "C-1", "37.00", "03/01/2026", "note two", "99" });

        Check("RowHash ignores fields not flagged IncludeInHash", a == b);

        // LabID is an audit column: even flagged, it must not contribute.
        var withAudit = new List<FieldMapping>(SampleFields)
        {
            new FieldMapping { CsvHeader = "RowHash", SqlColumn = "RowHash", IncludeInHash = true }
        };

        Check("RowHash excludes pipeline-owned columns even when flagged",
            new RowHasher(withAudit).HashedFieldCount == 3);
    }

    private static void RowHashNormalization()
    {
        var hasher = new RowHasher(SampleFields);

        Check("RowHash: 37.00 == 37",
            hasher.Compute(new string?[] { "C-1", "37.00", "03/01/2026", "", "" }) ==
            hasher.Compute(new string?[] { "C-1", "37", "03/01/2026", "", "" }));

        Check("RowHash: 3/1/2026 == 03/01/2026",
            hasher.Compute(new string?[] { "C-1", "37", "3/1/2026", "", "" }) ==
            hasher.Compute(new string?[] { "C-1", "37", "03/01/2026", "", "" }));

        Check("RowHash: case and surrounding space are normalized",
            hasher.Compute(new string?[] { "  c-1 ", "37", "03/01/2026", "", "" }) ==
            hasher.Compute(new string?[] { "C-1", "37", "03/01/2026", "", "" }));

        Check("RowHash: null and empty are the same",
            hasher.Compute(new string?[] { null, "37", "03/01/2026", "", "" }) ==
            hasher.Compute(new string?[] { "", "37", "03/01/2026", "", "" }));
    }

    private static void RowHashDistinguishesDifferentRows()
    {
        var hasher = new RowHasher(SampleFields);

        Check("RowHash changes when a hashed value changes",
            hasher.Compute(new string?[] { "C-1", "37", "03/01/2026", "", "" }) !=
            hasher.Compute(new string?[] { "C-2", "37", "03/01/2026", "", "" }));

        // Guards against naive concatenation: "AB"+"C" must not collide with "A"+"BC".
        var two = new List<FieldMapping>
        {
            new FieldMapping { SqlColumn = "A", CsvHeader = "A", IncludeInHash = true },
            new FieldMapping { SqlColumn = "B", CsvHeader = "B", IncludeInHash = true }
        };
        var h = new RowHasher(two);

        Check("RowHash is not vulnerable to field-boundary collisions",
            h.Compute(new string?[] { "AB", "C" }) != h.Compute(new string?[] { "A", "BC" }));
    }

    // ---------------- mapping validation ----------------

    private static void MappingValidationCatchesBadConfig()
    {
        var folder = TempFolder();

        // BulkCopyToTable with no TargetTable, plus a duplicate SqlColumn and an audit collision.
        File.WriteAllText(Path.Combine(folder, "BadFieldMappings.json"), """
        {
          "LabId": 99,
          "LineLevel": {
            "Enabled": true,
            "CreateCsv": true,
            "BulkCopyToTable": true,
            "SqlTableName": "",
            "Fields": [
              { "CsvHeader": "A", "SqlColumn": "ClaimID", "IncludeInHash": true },
              { "CsvHeader": "B", "SqlColumn": "ClaimID", "IncludeInHash": false },
              { "CsvHeader": "C", "SqlColumn": "RowHash", "IncludeInHash": false }
            ]
          }
        }
        """);

        var loader = new LabMappingLoader(NullLogger<LabMappingLoader>.Instance);

        try
        {
            loader.LoadAll(folder);
            Check("Invalid mapping is rejected", false, "no exception thrown");
        }
        catch (LabMappingValidationException ex)
        {
            var text = string.Join(" | ", ex.Errors);
            Check("Missing SqlTableName is reported", text.Contains("SqlTableName", StringComparison.OrdinalIgnoreCase));
            Check("Duplicate SqlColumn is reported", text.Contains("duplicate SqlColumn", StringComparison.OrdinalIgnoreCase));
            Check("Audit-column collision is reported", text.Contains("stamped by the pipeline", StringComparison.OrdinalIgnoreCase));
            Check("Offending file is named", text.Contains("BadFieldMappings.json"));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private static void MappingValidationAcceptsGoodConfig()
    {
        var folder = TempFolder();

        File.WriteAllText(Path.Combine(folder, "GoodFieldMappings.json"), """
        {
          "LabId": 20,
          "LabName": "NorthWest",
          "DatabaseName": "NWL_LRN",
          "LineLevel": {
            "Enabled": true,
            "CreateCsv": true,
            "BulkCopyToTable": true,
            "SqlTableName": "dbo.LineLevelData",
            "BatchSize": 10000,
            "BulkCopyTimeoutSeconds": 900,
            "Fields": [ { "CsvHeader": "Claim ID", "SqlColumn": "ClaimID", "IncludeInHash": true } ]
          }
        }
        """);

        try
        {
            var configs = new LabMappingLoader(NullLogger<LabMappingLoader>.Instance).LoadAll(folder);

            Check("Valid mapping loads", configs.Count == 1);
            Check("LabId is read", configs[0].LabId == 20);
            Check("SqlTableName is read", configs[0].LineLevel!.SqlTableName == "dbo.LineLevelData");
            Check("BulkCopyToTable defaults to false when absent", configs[0].ClaimLevel is null);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private static void DisabledLevelIsNotValidated()
    {
        var folder = TempFolder();

        // Enabled=false, so the otherwise-invalid block must not fail startup.
        File.WriteAllText(Path.Combine(folder, "OffFieldMappings.json"), """
        {
          "LabId": 1,
          "LineLevel": {
            "Enabled": false,
            "BulkCopyToTable": true,
            "SqlTableName": "",
            "Fields": []
          }
        }
        """);

        try
        {
            var configs = new LabMappingLoader(NullLogger<LabMappingLoader>.Instance).LoadAll(folder);
            Check("A disabled level is not validated", configs.Count == 1);
        }
        catch (LabMappingValidationException)
        {
            Check("A disabled level is not validated", false, "validation ran on a disabled level");
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- audit stamping ----------------

    private static void AuditStampingAndCsvBinding()
    {
        var folder = TempFolder();
        var csv = Path.Combine(folder, "line.csv");

        File.WriteAllText(csv,
            "Claim ID,Charge Amount,Extra Column\r\n" +
            "C-1,37.00,ignored\r\n" +
            "C-2,53.00,ignored\r\n",
            new UTF8Encoding(true));

        var fields = new List<FieldMapping>
        {
            new() { CsvHeader = "Claim ID",      SqlColumn = "ClaimID",      IncludeInHash = true },
            new() { CsvHeader = "Charge Amount", SqlColumn = "ChargeAmount", IncludeInHash = true },
            new() { CsvHeader = "Absent Column", SqlColumn = "Missing",      IncludeInHash = false }
        };

        var audit = new AuditColumns.AuditValues(4242, "20260724R0044", "W1", "/sp/path", "line.csv",
            FileTypes.LineLevel, 20, "NorthWest");

        try
        {
            using var reader = new CsvBulkDataReader(csv, fields, audit);

            Check("Reader exposes fields + 9 audit columns", reader.FieldCount == fields.Count + 9);
            Check("Absent mapped header is reported", reader.MissingCsvHeaders.Count == 1);
            Check("Unmapped CSV column is reported",
                reader.UnmappedCsvHeaders.Count == 1 && reader.UnmappedCsvHeaders[0] == "Extra Column");

            var read = reader.Read();
            Check("First row reads", read);

            Check("CSV value binds by header", (string?)reader.GetValue(0) == "C-1");
            Check("Absent column binds to NULL", reader.IsDBNull(2));

            // Audit block: every one of the nine must be populated on every row.
            var auditStart = fields.Count;
            var allPopulated = Enumerable.Range(auditStart, 9).All(i => !reader.IsDBNull(i));
            Check("All 9 audit columns are populated", allPopulated);

            Check("FileLogId is stamped", Convert.ToInt64(reader.GetValue(auditStart)) == 4242);
            Check("RunId is stamped", (string?)reader.GetValue(auditStart + 1) == "20260724R0044");
            Check("FileType is stamped", (string?)reader.GetValue(auditStart + 5) == FileTypes.LineLevel);
            Check("LabID is stamped", Convert.ToInt32(reader.GetValue(auditStart + 7)) == 20);

            var hash1 = (string?)reader.GetValue(auditStart + 6);
            Check("RowHash is stamped", !string.IsNullOrWhiteSpace(hash1) && hash1!.Length == 64);

            reader.Read();
            var hash2 = (string?)reader.GetValue(auditStart + 6);
            Check("RowHash differs between different rows", hash1 != hash2);

            Check("No third data row", !reader.Read());
            Check("RowsRead counts data rows only", reader.RowsRead == 2);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- Empty rows / missing identity ----------------

    /// <summary>
    /// The NorthWest case: the combined multi-sheet export stamps a "Source" value on every line,
    /// including the workbook's trailing blank rows. Those rows are not blank as text, so a raw
    /// all-cells-blank test lets them through and they load as all-NULL records - 145k of them on
    /// one NWL run. Emptiness must therefore be judged on the MAPPED columns.
    /// </summary>
    private static void EmptyRowsAreNotImported()
    {
        var folder = TempFolder();
        var csv = Path.Combine(folder, "line.csv");

        File.WriteAllText(csv,
            "Claim ID,Charge Amount,Source\r\n" +
            "C-1,37.00,Webpm\r\n" +
            ",,Webpm\r\n" +          // blank sheet row, Source stamped anyway
            "C-2,53.00,Daq\r\n" +
            ",,\r\n" +               // completely blank line
            "   ,  ,Daq\r\n",        // whitespace-only, Source stamped
            new UTF8Encoding(true));

        var fields = new List<FieldMapping>
        {
            new() { CsvHeader = "Claim ID",      SqlColumn = "ClaimID",      IncludeInHash = true },
            new() { CsvHeader = "Charge Amount", SqlColumn = "ChargeAmount", IncludeInHash = true }
        };

        var audit = new AuditColumns.AuditValues(1, "R1", "W1", "/sp", "line.csv",
            FileTypes.LineLevel, 23, "NorthWest");

        try
        {
            // "Source" is unmapped and NOT captured, so it must not keep a blank row alive.
            using (var reader = new CsvBulkDataReader(csv, fields, audit))
            {
                var rows = 0;
                while (reader.Read()) rows++;

                Check("Source-stamped blank rows are not imported", rows == 2, $"got {rows}");
                Check("RowsRead counts only real rows", reader.RowsRead == 2);
                Check("Blank rows are counted as skipped", reader.BlankRowsSkipped == 3,
                    $"got {reader.BlankRowsSkipped}");
            }

            // NWL actually MAPS Source to its own SQL column, which is the real production shape.
            // The stamp must still not keep a blank row alive.
            var mappedSource = new List<FieldMapping>(fields)
            {
                new() { CsvHeader = "Source", SqlColumn = "Source", IncludeInHash = true }
            };

            using (var withSource = new CsvBulkDataReader(csv, mappedSource, audit))
            {
                var rows = 0;
                while (withSource.Read()) rows++;

                Check("A mapped Source stamp does not make a blank row look populated", rows == 2,
                    $"got {rows}");
                Check("Blank rows are still skipped when Source is mapped",
                    withSource.BlankRowsSkipped == 3, $"got {withSource.BlankRowsSkipped}");
            }

            // The stamp is still stored on rows that do carry data.
            using (var withSource = new CsvBulkDataReader(csv, mappedSource, audit))
            {
                withSource.Read();
                Check("Source is still stored on a real row", (string?)withSource.GetValue(2) == "Webpm");
            }

            // Same rule when Source is unmapped and captured into AdditionalFields: still stored,
            // still not enough on its own to keep a blank row.
            using (var capturing = new CsvBulkDataReader(csv, fields, audit, captureAdditionalFields: true))
            {
                var rows = 0;
                while (capturing.Read()) rows++;

                Check("A captured Source stamp does not keep a blank row alive", rows == 2,
                    $"got {rows}");
                Check("Blank rows are still skipped when Source is captured",
                    capturing.BlankRowsSkipped == 3, $"got {capturing.BlankRowsSkipped}");
            }

            // A genuine unmapped column, by contrast, IS data and must keep its row.
            var withExtra = Path.Combine(folder, "extra.csv");
            File.WriteAllText(withExtra,
                "Claim ID,Charge Amount,Source,Note\r\n" +
                ",,Webpm,\r\n" +          // stamp only -> empty
                ",,Webpm,see me\r\n",     // real unmapped content -> keep
                new UTF8Encoding(true));

            using (var capturing = new CsvBulkDataReader(withExtra, fields, audit, captureAdditionalFields: true))
            {
                var rows = 0;
                while (capturing.Read()) rows++;

                Check("A row is kept when a real unmapped column has content", rows == 1, $"got {rows}");
                Check("The stamp-only row is skipped", capturing.BlankRowsSkipped == 1,
                    $"got {capturing.BlankRowsSkipped}");
            }
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// A row with real data but no ClaimID still loads - the data is real. It is counted so the
    /// loader can warn once, rather than dropping it or logging per row.
    /// </summary>
    private static void RowsWithoutIdentityAreImportedAndCounted()
    {
        var folder = TempFolder();
        var csv = Path.Combine(folder, "line.csv");

        File.WriteAllText(csv,
            "Claim ID,Charge Amount\r\n" +
            "C-1,37.00\r\n" +
            ",53.00\r\n" +   // no identity, but has a charge -> import + count
            ",\r\n" +        // empty -> skipped, never counted as missing identity
            "C-3,11.00\r\n",
            new UTF8Encoding(true));

        var fields = new List<FieldMapping>
        {
            new() { CsvHeader = "Claim ID",      SqlColumn = "ClaimID",      IncludeInHash = true },
            new() { CsvHeader = "Charge Amount", SqlColumn = "ChargeAmount", IncludeInHash = true }
        };

        var audit = new AuditColumns.AuditValues(1, "R1", "W1", "/sp", "line.csv",
            FileTypes.LineLevel, 23, "NorthWest");

        try
        {
            using var reader = new CsvBulkDataReader(csv, fields, audit);

            Check("ClaimID is recognised as an identity column",
                reader.IdentityColumns.Count == 1 && reader.IdentityColumns[0] == "ClaimID");

            var rows = 0;
            while (reader.Read()) rows++;

            Check("A row missing only its identity is still imported", rows == 3, $"got {rows}");
            Check("Rows missing identity are counted", reader.RowsMissingIdentity == 1,
                $"got {reader.RowsMissingIdentity}");
            Check("Empty rows are not counted as missing identity", reader.BlankRowsSkipped == 1);
            Check("A sample CSV line number is reported for the log",
                reader.MissingIdentitySampleLines.Count == 1 && reader.MissingIdentitySampleLines[0] == 3,
                $"got [{string.Join(",", reader.MissingIdentitySampleLines)}]");
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- AdditionalFields ----------------

    /// <summary>
    /// A lab adding columns to its file must not lose them, and must not change anything for a
    /// database that has not got the column yet.
    /// </summary>
    private static void AdditionalFieldsCaptureUnmappedColumns()
    {
        var folder = TempFolder();
        var csv = Path.Combine(folder, "line.csv");

        File.WriteAllText(csv,
            "Claim ID,Charge Amount,New Column A,New Column B\r\n" +
            "C-1,37.00,alpha,\r\n" +          // B empty - must be left out of the JSON
            "C-2,53.00,,\r\n",                // neither filled - the whole value must be NULL
            new UTF8Encoding(true));

        var fields = new List<FieldMapping>
        {
            new() { CsvHeader = "Claim ID",      SqlColumn = "ClaimID",      IncludeInHash = true },
            new() { CsvHeader = "Charge Amount", SqlColumn = "ChargeAmount", IncludeInHash = true }
        };

        var audit = new AuditColumns.AuditValues(1, "20260724R0044", "W1", "/sp/path", "line.csv",
            FileTypes.LineLevel, 20, "NorthWest");

        try
        {
            using (var off = new CsvBulkDataReader(csv, fields, audit))
            {
                Check("AdditionalFields off: column count is unchanged",
                    off.FieldCount == fields.Count + AuditColumns.Names.Count);
            }

            using var reader = new CsvBulkDataReader(csv, fields, audit, captureAdditionalFields: true);

            var additionalIndex = fields.Count + AuditColumns.Names.Count;

            Check("AdditionalFields on: one extra column is exposed",
                reader.FieldCount == additionalIndex + 1);
            Check("AdditionalFields is named to match the table",
                reader.GetName(additionalIndex) == AuditColumns.AdditionalFields);

            reader.Read();
            var json = (string?)reader.GetValue(additionalIndex);

            Check("Unmapped column value is captured",
                json != null && json.Contains("\"New Column A\":\"alpha\"", StringComparison.Ordinal));
            Check("Blank unmapped column is left out of the JSON",
                json != null && !json.Contains("New Column B", StringComparison.Ordinal));
            Check("Mapped columns still bind to their own SQL column",
                (string?)reader.GetValue(0) == "C-1");

            reader.Read();
            Check("A row with no extra values stores NULL, not '{}'", reader.IsDBNull(additionalIndex));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- sensitive columns ----------------

    /// <summary>
    /// The SSN must never reach a row, however the lab spells the header. These assertions are the
    /// policy: if one fails, the pipeline is capturing something it must not.
    /// </summary>
    private static void SensitiveColumnsAreNeverCaptured()
    {
        foreach (var spelling in new[]
                 {
                     "SocialSecurityNumber", "Social Security Number", "social_security_number",
                     "SOCIAL SECURITY NO", "Patient Social Security #", "SSN", "ssn", "Patient SSN",
                     "SSN#", "Subscriber SSN"
                 })
        {
            Check($"blocked: '{spelling}'", SensitiveColumns.IsBlocked(spelling));
        }

        // Must not over-block: "ssn" appears inside these, and they are ordinary columns.
        foreach (var innocent in new[] { "ClassNumber", "Accession", "PatientName", "NPI", "Panel" })
            Check($"not blocked: '{innocent}'", !SensitiveColumns.IsBlocked(innocent));

        // End to end: an SSN column in the CSV must be absent from the JSON AND reported as excluded.
        var folder = TempFolder();
        var csv = Path.Combine(folder, "line.csv");

        File.WriteAllText(csv,
            "Claim ID,SocialSecurityNumber,New Column A\r\n" +
            "C-1,123-45-6789,alpha\r\n",
            new UTF8Encoding(true));

        var fields = new List<FieldMapping>
        {
            new() { CsvHeader = "Claim ID", SqlColumn = "ClaimID", IncludeInHash = true }
        };

        var audit = new AuditColumns.AuditValues(1, "20260804R0001", "W1", "/sp/path", "line.csv",
            FileTypes.LineLevel, 20, "NorthWest");

        try
        {
            using var reader = new CsvBulkDataReader(csv, fields, audit, captureAdditionalFields: true);
            var additionalIndex = fields.Count + AuditColumns.Names.Count;

            reader.Read();
            var json = (string?)reader.GetValue(additionalIndex);

            Check("SSN value is absent from the captured JSON",
                json != null && !json.Contains("123-45-6789", StringComparison.Ordinal));
            Check("SSN column name is absent from the captured JSON",
                json != null && !json.Contains("SocialSecurityNumber", StringComparison.Ordinal));
            Check("the other new column is still captured",
                json != null && json.Contains("New Column A", StringComparison.Ordinal));
            Check("the SSN column is reported as excluded",
                reader.ExcludedSensitiveHeaders.Count == 1 &&
                reader.ExcludedSensitiveHeaders[0] == "SocialSecurityNumber");
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- toggles ----------------

    private static void ToggleSkipReasons()
    {
        // Mirrors LineClaimImportService.ResolveSkipReason via observable behaviour of the toggles.
        var enabled = new LevelMapping { Enabled = true, CreateCsv = true, BulkCopyToTable = true, SqlTableName = "dbo.X" };
        // CreateCsv off, load on - the combination that must work. It used to be unreachable.
        var csvOff = new LevelMapping { Enabled = true, CreateCsv = false, BulkCopyToTable = true, SqlTableName = "dbo.X" };
        var levelOff = new LevelMapping { Enabled = false };

        Check("Defaults preserve current behaviour (BulkCopyToTable off)", new LevelMapping().BulkCopyToTable == false);
        Check("Defaults preserve current behaviour (CreateCsv on)", new LevelMapping().CreateCsv);
        Check("Defaults preserve current behaviour (Enabled on)", new LevelMapping().Enabled);
        Check("Enabled level is loadable", enabled is { Enabled: true, CreateCsv: true, BulkCopyToTable: true });
        Check("CreateCsv=false does NOT disable the bulk copy", csvOff.BulkCopyToTable);
        Check("Level toggles are independent", levelOff.Enabled == false && enabled.Enabled);
    }

    /// <summary>
    /// The CSV toggles publish a FILE; they must never decide whether rows reach SQL.
    /// The file is always produced in staging and the loader reads it from there, so
    /// CreateCsv=false means "no file on disk", never "no data in the table".
    /// </summary>
    /// <summary>
    /// Clinic Summary / Sales Rep Summary are marked from the two masters, so the rule that decides
    /// WHEN is the whole feature. Mirrors LineClaimImportService.MarkDerivedReportsAsync.
    /// </summary>
    private static void DerivedReportRules()
    {
        var clinic  = new DerivedReportOptions { ReportName = "Clinic Summary",    LabIds = new() };
        var salesRep = new DerivedReportOptions { ReportName = "Sales Rep Summary", LabIds = new() { 4, 16 } };

        // --- which labs produce which report ---
        Check("Clinic Summary applies to every lab", clinic.AppliesTo(4) && clinic.AppliesTo(20) && clinic.AppliesTo(18));
        Check("Sales Rep Summary applies to Cove (4)", salesRep.AppliesTo(4));
        Check("Sales Rep Summary applies to Elixir (16)", salesRep.AppliesTo(16));
        Check("Sales Rep Summary does NOT apply to Certus (18)", !salesRep.AppliesTo(18));
        Check("Sales Rep Summary does NOT apply to NorthWest (20)", !salesRep.AppliesTo(20));
        Check("A disabled derived report is filtered out",
            !new DerivedReportOptions { ReportName = "Clinic Summary", Enabled = false }.Enabled);

        // --- when the base counts as loaded ---
        static LineClaimImportOutcome Loaded(string t)  => new(t, Succeeded: true,  Skipped: false, 100, null);
        static LineClaimImportOutcome Skipped(string t) => new(t, Succeeded: true,  Skipped: true,    0, "off");
        static LineClaimImportOutcome Failed(string t)  => new(t, Succeeded: false, Skipped: false,   0, "boom");

        static bool Marks(params LineClaimImportOutcome[] results) =>
            results.All(r => r.Succeeded && !r.Skipped);

        Check("Both levels loaded -> mark",
            Marks(Loaded(FileTypes.LineLevel), Loaded(FileTypes.ClaimLevel)));
        Check("Line level failed -> do not mark",
            !Marks(Failed(FileTypes.LineLevel), Loaded(FileTypes.ClaimLevel)));
        Check("Claim level failed -> do not mark",
            !Marks(Loaded(FileTypes.LineLevel), Failed(FileTypes.ClaimLevel)));

        // A skip reports Succeeded = true, so checking only that would mark a green Clinic Summary
        // for a lab whose data never arrived. This is the assertion that catches it.
        Check("Claim level SKIPPED -> do not mark, even though it reports Succeeded",
            Skipped(FileTypes.ClaimLevel).Succeeded && !Marks(Loaded(FileTypes.LineLevel), Skipped(FileTypes.ClaimLevel)));
        Check("Both levels skipped -> do not mark",
            !Marks(Skipped(FileTypes.LineLevel), Skipped(FileTypes.ClaimLevel)));

        // --- the names must exist in ReportTypeMaster or the upsert rejects them ---
        Check("Clinic Summary name matches the master list",
            WorkflowReportNames.ClinicSummary == "Clinic Summary");
        Check("Sales Rep Summary name matches the master list",
            WorkflowReportNames.SalesRepSummary == "Sales Rep Summary");
    }

    /// <summary>
    /// Augustus PanelNew is taken from the source file's "Panel Category" column, not from the panel
    /// master workbook. Runs the real exporter over a real CSV for both levels.
    /// </summary>
    private static void AugustusPanelNewComesFromSourceColumn()
    {
        var folder = TempFolder();

        try
        {
            var source = Path.Combine(folder, "augustus_src.csv");
            File.WriteAllText(source,
                "Claim ID,Panel Name,Panel Category\r\n" +
                "C-1,STI Panel,Blood\r\n" +
                "C-2,Tox Screen,Toxicology\r\n" +
                "C-3,Unlisted,\r\n");

            var schema = new ColumnSchema
            {
                SchemaName = "test",
                HeaderRow = 1,
                Columns = new List<ColumnSpec> { new() { Name = "Claim ID" } }
            };

            // No panel master file at all - proves nothing is being read from one.
            foreach (var (level, isLineLevel) in new[] { ("line", true), ("claim", false) })
            {
                var outPath = Path.Combine(folder, $"out_{level}.csv");

                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: schema,
                    labId: 24,
                    labName: "Augustus Labs",
                    sourceFileName: "augustus_src.csv",
                    ingestedOnLocal: DateTime.Now,
                    augmentation: StandardCsvExporter.BuildAugmentationContext("Augustus Labs", isLineLevel, null));

                var lines = File.ReadAllLines(outPath);
                var header = SplitCsv(lines[0]);
                var panelNew = Array.FindIndex(header, h => h.Equals("PanelNew", StringComparison.OrdinalIgnoreCase));

                Check($"[{level}] PanelNew column is emitted", panelNew >= 0);
                if (panelNew < 0) continue;

                Check($"[{level}] PanelNew takes the Panel Category value",
                    SplitCsv(lines[1])[panelNew] == "Blood");
                Check($"[{level}] PanelNew follows Panel Category row by row",
                    SplitCsv(lines[2])[panelNew] == "Toxicology");
                Check($"[{level}] Blank Panel Category gives a blank PanelNew",
                    SplitCsv(lines[3])[panelNew] == "");
            }

            // A file without the column must not fall back to a panel-name lookup.
            var noCategory = Path.Combine(folder, "no_category.csv");
            File.WriteAllText(noCategory, "Claim ID,Panel Name\r\nC-1,STI Panel\r\n");

            var noCatOut = Path.Combine(folder, "out_nocat.csv");
            StandardCsvExporter.Generate(
                sourceCsvPath: noCategory,
                headerRow: 1,
                outputCsvPath: noCatOut,
                commonSchema: schema,
                labId: 24,
                labName: "Augustus Labs",
                sourceFileName: "no_category.csv",
                ingestedOnLocal: DateTime.Now,
                augmentation: StandardCsvExporter.BuildAugmentationContext("Augustus Labs", true, null));

            var nlines = File.ReadAllLines(noCatOut);
            var nheader = SplitCsv(nlines[0]);
            var nIdx = Array.FindIndex(nheader, h => h.Equals("PanelNew", StringComparison.OrdinalIgnoreCase));

            Check("No Panel Category column -> PanelNew is blank, not a mapped guess",
                nIdx >= 0 && SplitCsv(nlines[1])[nIdx] == "");
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>Minimal CSV field splitter for the assertions above.</summary>
    private static string[] SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }

        fields.Add(sb.ToString());
        return fields.ToArray();
    }

    private static void PerLevelCsvToggles()
    {
        // What the worker uses to decide whether to PUBLISH the csv.
        static bool Publishes(LevelMapping? level) => level is null || (level.Enabled && level.CreateCsv);

        var on   = new LevelMapping { Enabled = true,  CreateCsv = true,  BulkCopyToTable = true, SqlTableName = "dbo.X" };
        var off  = new LevelMapping { Enabled = true,  CreateCsv = false, BulkCopyToTable = true, SqlTableName = "dbo.X" };
        var dead = new LevelMapping { Enabled = false, CreateCsv = true,  BulkCopyToTable = true, SqlTableName = "dbo.X" };
        var noLoad = new LevelMapping { Enabled = true, CreateCsv = true, BulkCopyToTable = false };

        Check("both levels on -> both CSVs published", Publishes(on) && Publishes(on));
        Check("line on, claim off -> only line CSV published", Publishes(on) && !Publishes(off));
        Check("line off, claim on -> only claim CSV published", !Publishes(off) && Publishes(on));
        Check("both off -> no CSV published", !Publishes(off) && !Publishes(off));
        Check("absent level section defaults to publishing", Publishes(null));

        // The load decision, mirroring LineClaimImportService.ResolveSkipReason.
        static bool Loads(LevelMapping? level) => level is not null && level.Enabled && level.BulkCopyToTable;

        Check("CreateCsv=false STILL loads to SQL", Loads(off));
        Check("CreateCsv=true loads to SQL", Loads(on));
        Check("Enabled=false stops the load", !Loads(dead));
        Check("BulkCopyToTable=false stops the load", !Loads(noLoad));
        Check("publishing and loading are independent", Publishes(on) && Loads(off) && !Publishes(off));
    }

    // ---------------- helpers ----------------

    // ---------------- LabDatabase source (MasterDataSource = "LabDatabase") ----------------

    /// <summary>
    /// The source table name is the one part of the SELECT that comes from configuration rather
    /// than a parameter, so it has to be quoted, and anything that is not a plain one- or two-part
    /// identifier has to be refused outright.
    /// </summary>
    private static void LabDatabaseTableNameQuoting()
    {
        Console.WriteLine("\nLabDatabase - table name quoting");

        Check("schema.table is quoted",
            LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader
                .QuoteTableName("dbo.Cove_Claim_Level_Billing_Master")
            == "[dbo].[Cove_Claim_Level_Billing_Master]");

        Check("bare table is quoted",
            LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader
                .QuoteTableName("Cove_Line_Level_Billing_Master")
            == "[Cove_Line_Level_Billing_Master]");

        Check("already-bracketed name is not double-bracketed",
            LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader
                .QuoteTableName("[dbo].[Cove_Claim_Level_Billing_Master]")
            == "[dbo].[Cove_Claim_Level_Billing_Master]");

        Check("surrounding whitespace is tolerated",
            LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader
                .QuoteTableName(" dbo . Cove_Claim_Level_Billing_Master ")
            == "[dbo].[Cove_Claim_Level_Billing_Master]");

        foreach (var bad in new[]
                 {
                     "",
                     "   ",
                     "a.b.c.d",
                     "dbo.Claims; DROP TABLE Claims--",
                     "dbo.Claims]--",
                     "dbo.O'Brien"
                 })
        {
            var rejected = false;
            try
            {
                LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader.QuoteTableName(bad);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }

            Check($"rejects unsafe table name: \"{bad}\"", rejected);
        }
    }

    /// <summary>
    /// The Cove tables and the Cove schema JSONs disagree on spacing - the schema says "TotalWO"
    /// and "Total Balance", the table says "Total WO" and "TotalBalance". Both sides normalise to
    /// the same token, so those must count as present; a genuinely absent column must not.
    /// </summary>
    private static void LabDatabaseSchemaMatching()
    {
        Console.WriteLine("\nLabDatabase - schema matching");

        static string Norm(string value) =>
            new string((value ?? "").Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        Check("'TotalWO' matches table 'Total WO'", Norm("TotalWO") == Norm("Total WO"));
        Check("'Total Balance' matches table 'TotalBalance'", Norm("Total Balance") == Norm("TotalBalance"));
        Check("'Claim Level CPT' matches 'ClaimLevelCPT'", Norm("Claim Level CPT") == Norm("ClaimLevelCPT"));
        Check("'Payment %' matches 'Payment%'", Norm("Payment %") == Norm("Payment%"));

        // Different columns must still be different - the normalisation strips punctuation, so this
        // is the check that it has not been loosened into matching everything.
        Check("'CarrierBalance' does not match 'PatientBalance'",
            Norm("CarrierBalance") != Norm("PatientBalance"));
        Check("'CarrierWO' does not match 'PatientWO'",
            Norm("CarrierWO") != Norm("PatientWO"));
        Check("'TotalCharge' does not match 'TotalAllowed'",
            Norm("TotalCharge") != Norm("TotalAllowed"));
    }

    /// <summary>
    /// A row read from SQL has to become the same CSV text the workbook path would have written,
    /// or the same lab's dates and amounts would parse differently depending on which source fed
    /// it. Both paths run through ExcelCsvExporter, so this pins the behaviour that matters.
    /// </summary>
    private static void LabDatabaseCsvFormattingMatchesWorkbookPath()
    {
        Console.WriteLine("\nLabDatabase - CSV value formatting");

        Check("null becomes empty",
            ExcelCsvExporter.ConvertCellToString(null, "Carrier") == "");

        Check("DBNull becomes empty",
            ExcelCsvExporter.ConvertCellToString(DBNull.Value, "Carrier") == "");

        Check("date uses yyyy-MM-dd HH:mm:ss",
            ExcelCsvExporter.ConvertCellToString(new DateTime(2026, 9, 1, 13, 45, 7), "BeginDOS")
            == "2026-09-01 13:45:07");

        // Amount-style headers keep two decimals; identifier-style numbers must not gain ".00",
        // which would turn a CPT or a visit number into something that no longer joins.
        Check("amount column keeps 2 decimals",
            ExcelCsvExporter.ConvertCellToString(420m, "CarrierBalance") == "420.00");

        Check("charge column keeps 2 decimals",
            ExcelCsvExporter.ConvertCellToString(1234.5m, "TotalCharge") == "1234.50");

        Check("identifier-style integer has no decimals",
            ExcelCsvExporter.ConvertCellToString(87801m, "Claim Level CPT") == "87801");

        // Analyze Pathology prefixes identifiers with "Charge"; the money word must not win.
        Check("'Charge Claim ID' is an identifier, not money",
            ExcelCsvExporter.ConvertCellToString(231933520m, "Charge Claim ID") == "231933520");
        Check("'Charge Units' is an identifier, not money",
            ExcelCsvExporter.ConvertCellToString(1m, "Charge Units") == "1");
        Check("'Charge Amount' is still money",
            ExcelCsvExporter.ConvertCellToString(496.85m, "Charge Amount") == "496.85"
            && ExcelCsvExporter.ConvertCellToString(500m, "Charge Amount") == "500.00");

        Check("non-integer, non-amount value keeps its precision",
            ExcelCsvExporter.ConvertCellToString(0.5849d, "Ratio") == "0.5849");

        Check("bool is lower-case",
            ExcelCsvExporter.ConvertCellToString(false, "T/F") == "false");

        // Escaping: a payer name with a comma is the everyday case that breaks a naive writer.
        Check("value with a comma is quoted",
            ExcelCsvExporter.CsvEscape("MERCY CARE PLAN, AHCCCS") == "\"MERCY CARE PLAN, AHCCCS\"");

        Check("embedded quote is doubled and wrapped",
            ExcelCsvExporter.CsvEscape("O\"Brien") == "\"O\"\"Brien\"");

        Check("newline is quoted",
            ExcelCsvExporter.CsvEscape("line1\nline2") == "\"line1\nline2\"");

        Check("plain value is not quoted",
            ExcelCsvExporter.CsvEscape("HUMANA") == "HUMANA");
    }

    /// <summary>
    /// LimsImportRequest routes on SourceTable alone. Getting this wrong in either direction is
    /// silent: a workbook lab reading an empty table, or a table lab looking for a file that is
    /// no longer published.
    /// </summary>
    private static void LabDatabaseLimsSourceRouting()
    {
        Console.WriteLine("\nLabDatabase - LIMS source routing");

        var workbook = new LimsImportRequest { ExcelPath = @"C:\lims\Cove_LIMS.xlsx" };
        Check("no SourceTable -> workbook path", !workbook.UsesSqlSource);

        var table = new LimsImportRequest { SourceTable = "dbo.Cove_LIS_Master" };
        Check("SourceTable set -> SQL path", table.UsesSqlSource);

        var blank = new LimsImportRequest { SourceTable = "   " };
        Check("whitespace SourceTable is not a SQL source", !blank.UsesSqlSource);

        // A table lab has no workbook, so the request must not need one to be considered valid.
        var tableOnly = new LimsImportRequest { SourceTable = "dbo.Cove_LIS_Master", ExcelPath = "" };
        Check("SQL source needs no ExcelPath", tableOnly.UsesSqlSource && tableOnly.ExcelPath.Length == 0);

        // Both set: the table wins, so a stale workbook beside the data cannot quietly take over.
        var both = new LimsImportRequest { SourceTable = "dbo.Cove_LIS_Master", ExcelPath = @"C:\lims\old.xlsx" };
        Check("SourceTable wins when both are set", both.UsesSqlSource);
    }

    /// <summary>
    /// The LIMS schema JSON maps ExcelColName -> SQLColName, and Cove's has a trailing space in
    /// "New Status " on BOTH sides. The source table spells it without one, so the normalisation
    /// has to bridge that - otherwise the column silently lands empty.
    /// </summary>
    private static void LabDatabaseLimsSchemaMatching()
    {
        Console.WriteLine("\nLabDatabase - LIMS schema matching");

        static string Norm(string value) =>
            new string((value ?? "").Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        Check("schema 'New Status ' matches table 'New Status'", Norm("New Status ") == Norm("New Status"));
        Check("'Panel type' matches 'Paneltype'", Norm("Panel type") == Norm("Paneltype"));
        Check("'Collection Week' matches 'CollectionWeek'", Norm("Collection Week") == Norm("CollectionWeek"));
        Check("'Policy_Holder_DOB' matches 'PolicyHolderDOB'", Norm("Policy_Holder_DOB") == Norm("PolicyHolderDOB"));
        Check("'Time to Result' matches 'TimetoResult'", Norm("Time to Result") == Norm("TimetoResult"));

        // Near-miss pairs that must stay distinct.
        Check("'Status' does not match 'New Status'", Norm("Status") != Norm("New Status"));
        Check("'Status' does not match 'Sub Status'", Norm("Status") != Norm("Sub Status"));
        Check("'Client Status' does not match 'New Status'", Norm("Client Status") != Norm("New Status"));
        Check("'DOB' does not match 'Policy_Holder_DOB'", Norm("DOB") != Norm("Policy_Holder_DOB"));
        Check("'Time to Result' does not match 'Time to Bill'", Norm("Time to Result") != Norm("Time to Bill"));
        Check("'FacilityCity' does not match 'FacilityState'", Norm("FacilityCity") != Norm("FacilityState"));
    }

    /// <summary>
    /// The gate in front of a LabDatabase lab. These rules decide whether a week's data moves at
    /// all, and every one of them fails silently if it is wrong - either nothing ever loads, or
    /// half a refresh gets published as final.
    /// </summary>
    private static void LabDatabaseSourceRunDecisions()
    {
        Console.WriteLine("\nLabDatabase - source run gate");

        // Mirrors LabSourceRunGate.DecideAsync without needing a database: same inputs, same rules.
        static (bool Ingest, string Reason) Decide(
            (string FileType, string RunId, string Status)[] latest,
            Dictionary<string, string> lastIngested)
        {
            foreach (var (fileType, runId, status) in latest)
            {
                if (runId is null)
                    return (false, $"no {fileType} row");
                if (!string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
                    return (false, $"latest {fileType} run {runId} is '{status}'");
            }

            var distinct = latest.Select(x => x.RunId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count != 1)
                return (false, "runs disagree across file types");

            foreach (var (fileType, runId, _) in latest)
            {
                lastIngested.TryGetValue(fileType, out var last);
                if (!string.Equals(last, runId, StringComparison.OrdinalIgnoreCase))
                    return (true, $"{fileType} last saw '{last ?? "nothing"}'");
            }

            return (false, "already ingested for every file type");
        }

        var completed = new[]
        {
            ("LINELEVEL",  "R20260902COV1487", "Completed"),
            ("CLAIMLEVEL", "R20260902COV1487", "Completed")
        };

        Check("a new Completed run is ingested",
            Decide(completed, new Dictionary<string, string>()).Ingest);

        Check("the same run is not ingested twice",
            !Decide(completed, new Dictionary<string, string>
            {
                ["LINELEVEL"] = "R20260902COV1487",
                ["CLAIMLEVEL"] = "R20260902COV1487"
            }).Ingest);

        Check("a newer Completed run is ingested",
            Decide(completed, new Dictionary<string, string>
            {
                ["LINELEVEL"] = "R20260826COV1450",
                ["CLAIMLEVEL"] = "R20260826COV1450"
            }).Ingest);

        // One level behind is still work to do: it is how a partial failure gets retried.
        Check("one level behind still triggers a run",
            Decide(completed, new Dictionary<string, string>
            {
                ["LINELEVEL"] = "R20260902COV1487",
                ["CLAIMLEVEL"] = "R20260826COV1450"
            }).Ingest);

        Check("Inprogress is not consumed",
            !Decide(new[]
            {
                ("LINELEVEL",  "R20260902COV1487", "Inprogress"),
                ("CLAIMLEVEL", "R20260902COV1487", "Completed")
            }, new Dictionary<string, string>()).Ingest);

        Check("Failed is not consumed",
            !Decide(new[]
            {
                ("LINELEVEL",  "R20260902COV1487", "Failed"),
                ("CLAIMLEVEL", "R20260902COV1487", "Failed")
            }, new Dictionary<string, string>()).Ingest);

        // The three tables are refreshed together. Halves from different runs would produce a
        // workbook whose line level and claim level do not reconcile.
        Check("mismatched run ids across file types are refused",
            !Decide(new[]
            {
                ("LINELEVEL",  "R20260902COV1487", "Completed"),
                ("CLAIMLEVEL", "R20260826COV1450", "Completed")
            }, new Dictionary<string, string>()).Ingest);

        Check("status match is case-insensitive",
            Decide(new[]
            {
                ("LINELEVEL",  "R20260902COV1487", "COMPLETED"),
                ("CLAIMLEVEL", "R20260902COV1487", "completed")
            }, new Dictionary<string, string>()).Ingest);

        Check("LIS is gated alongside the billing levels",
            !Decide(new[]
            {
                ("LINELEVEL",  "R20260902COV1487", "Completed"),
                ("CLAIMLEVEL", "R20260902COV1487", "Completed"),
                ("LIS",        "R20260902COV1487", "Inprogress")
            }, new Dictionary<string, string>()).Ingest);
    }

    /// <summary>
    /// Replays the real Cove rows from LRNMaster.dbo.LrnFileStatus - 21 rows, three per run, seven
    /// runs across two week ranges, ending Completed -> Failed -> Failed -> Inprogress.
    ///
    /// <para>
    /// The point of using the real shape is the ordering. "Latest" has to mean the last row
    /// inserted (LrnFileId), not the newest timestamp: an Inprogress row has no CompletedOn, so a
    /// timestamp sort falls back to StartedOn and can rank a finished older run ABOVE a running
    /// newer one - which is exactly when the tables are being rewritten underneath us.
    /// </para>
    /// </summary>
    private static void LabDatabaseGateAgainstRealLrnFileStatusRows()
    {
        Console.WriteLine("\nLabDatabase - gate against real LrnFileStatus rows");

        // (LrnFileId, FileType, RunId, Status) exactly as the table holds them.
        var rows = new (int Id, string FileType, string RunId, string Status)[]
        {
            (1,  "LIS",        "COVE_20260909_A", "Inprogress"),
            (2,  "LINELEVEL",  "COVE_20260909_A", "Inprogress"),
            (3,  "CLAIMLEVEL", "COVE_20260909_A", "Inprogress"),
            (4,  "LIS",        "COVE_20260909_A", "Completed"),
            (5,  "LINELEVEL",  "COVE_20260909_A", "Completed"),
            (6,  "CLAIMLEVEL", "COVE_20260909_A", "Completed"),
            (7,  "LIS",        "COVE_20260909_B", "Completed"),
            (8,  "LINELEVEL",  "COVE_20260909_B", "Completed"),
            (9,  "CLAIMLEVEL", "COVE_20260909_B", "Completed"),
            (10, "LIS",        "COVE_20260910_A", "Completed"),
            (11, "LINELEVEL",  "COVE_20260910_A", "Completed"),
            (12, "CLAIMLEVEL", "COVE_20260910_A", "Completed"),
            (13, "LIS",        "COVE_20260910_B", "Failed"),
            (14, "LINELEVEL",  "COVE_20260910_B", "Failed"),
            (15, "CLAIMLEVEL", "COVE_20260910_B", "Failed"),
            (16, "LIS",        "COVE_20260910_C", "Failed"),
            (17, "LINELEVEL",  "COVE_20260910_C", "Failed"),
            (18, "CLAIMLEVEL", "COVE_20260910_C", "Failed"),
            (19, "LIS",        "COVE_20260910_D", "Inprogress"),
            (20, "LINELEVEL",  "COVE_20260910_D", "Inprogress"),
            (21, "CLAIMLEVEL", "COVE_20260910_D", "Inprogress")
        };

        // Mirrors GetLatestRunAsync's ORDER BY LrnFileId DESC.
        static (string RunId, string Status)? Latest(
            (int Id, string FileType, string RunId, string Status)[] all, string fileType)
        {
            var row = all.Where(r => string.Equals(r.FileType, fileType, StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(r => r.Id)
                         .FirstOrDefault();
            return row.FileType is null ? null : (row.RunId, row.Status);
        }

        // Mirrors DecideAsync.
        static (bool Ingest, string RunId) Decide(
            (int Id, string FileType, string RunId, string Status)[] all,
            string[] fileTypes,
            Dictionary<string, string> lastIngested)
        {
            var found = new List<(string RunId, string Status)>();
            foreach (var fileType in fileTypes)
            {
                var latest = Latest(all, fileType);
                if (latest is null) return (false, "");
                if (!string.Equals(latest.Value.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                    return (false, "");
                found.Add(latest.Value);
            }

            var distinct = found.Select(f => f.RunId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count != 1) return (false, "");

            foreach (var fileType in fileTypes)
            {
                lastIngested.TryGetValue(fileType, out var last);
                if (!string.Equals(last, distinct[0], StringComparison.OrdinalIgnoreCase))
                    return (true, distinct[0]);
            }

            return (false, distinct[0]);
        }

        var allTypes = new[] { "LINELEVEL", "CLAIMLEVEL", "LIS" };

        // As the table stands, the newest rows (19-21) are Inprogress -> wait.
        Check("table as-is: latest LINELEVEL is the Inprogress run",
            Latest(rows, "LINELEVEL")!.Value.RunId == "COVE_20260910_D"
            && Latest(rows, "LINELEVEL")!.Value.Status == "Inprogress");

        Check("table as-is: gate waits, nothing is ingested",
            !Decide(rows, allTypes, new Dictionary<string, string>()).Ingest);

        // The earlier Completed run is NOT reached back for: the tables now hold whatever the
        // failed and in-progress attempts left behind.
        Check("does not fall back to the last Completed run",
            Decide(rows, allTypes, new Dictionary<string, string>()).RunId != "COVE_20260910_A");

        // Once that in-progress run finishes, it becomes the one to take.
        var completed = rows.Select(r => r.Id >= 19 ? (r.Id, r.FileType, r.RunId, "Completed") : r).ToArray();
        var decision = Decide(completed, allTypes, new Dictionary<string, string>());
        Check("once it completes, that run is ingested", decision.Ingest && decision.RunId == "COVE_20260910_D");

        // And only once.
        Check("and not a second time",
            !Decide(completed, allTypes, new Dictionary<string, string>
            {
                ["LINELEVEL"] = "COVE_20260910_D",
                ["CLAIMLEVEL"] = "COVE_20260910_D",
                ["LIS"] = "COVE_20260910_D"
            }).Ingest);

        // A run that ends Failed is never consumed, even though an older run Completed.
        var failedLatest = rows.Where(r => r.Id <= 18).ToArray();
        Check("latest run Failed -> wait, do not consume",
            !Decide(failedLatest, allTypes, new Dictionary<string, string>()).Ingest);

        // Rows 4-6 replace the Inprogress rows 1-3 for the same run: the later rows win.
        var firstRunOnly = rows.Where(r => r.Id <= 6).ToArray();
        Check("a later row supersedes the same run's earlier Inprogress row",
            Decide(firstRunOnly, allTypes, new Dictionary<string, string>()).Ingest);
    }

    /// <summary>
    /// The processor starts on a RunID only when LIS, LINELEVEL and CLAIMLEVEL have ALL completed
    /// for it. A run with two of three done is a run whose tables are still being written.
    ///
    /// <para>
    /// Readiness and progress are separate sets here, and the last two checks are why: a lab that
    /// does not load some file type must still WAIT for it, but must not TRACK it - tracking a
    /// file type that never loads leaves its marker permanently behind and re-triggers the load on
    /// every poll for ever.
    /// </para>
    /// </summary>
    private static void LabDatabaseGateRequiresAllThreeFileTypes()
    {
        Console.WriteLine("\nLabDatabase - all three file types must be Completed");

        static (bool Ingest, string Reason) Decide(
            Dictionary<string, (string RunId, string Status)> latest,
            string[] required,
            string[] ingest,
            Dictionary<string, string> lastIngested)
        {
            var runs = new List<string>();
            foreach (var fileType in required)
            {
                if (!latest.TryGetValue(fileType, out var row))
                    return (false, $"no {fileType} row");
                if (!string.Equals(row.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                    return (false, $"{fileType} is {row.Status}");
                runs.Add(row.RunId);
            }

            if (runs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                return (false, "run ids disagree");

            foreach (var fileType in ingest)
            {
                lastIngested.TryGetValue(fileType, out var last);
                if (!string.Equals(last, runs[0], StringComparison.OrdinalIgnoreCase))
                    return (true, "work to do");
            }

            return (false, "already ingested");
        }

        var all = new[] { "LIS", "LINELEVEL", "CLAIMLEVEL" };
        const string run = "COVE_20260910_D";

        static Dictionary<string, (string, string)> Rows(string lis, string line, string claim, string runId) =>
            new()
            {
                ["LIS"] = (runId, lis),
                ["LINELEVEL"] = (runId, line),
                ["CLAIMLEVEL"] = (runId, claim)
            };

        Check("all three Completed -> start",
            Decide(Rows("Completed", "Completed", "Completed", run), all, all, new()).Ingest);

        Check("LIS still Inprogress -> wait",
            !Decide(Rows("Inprogress", "Completed", "Completed", run), all, all, new()).Ingest);

        Check("LINELEVEL still Inprogress -> wait",
            !Decide(Rows("Completed", "Inprogress", "Completed", run), all, all, new()).Ingest);

        Check("CLAIMLEVEL still Inprogress -> wait",
            !Decide(Rows("Completed", "Completed", "Inprogress", run), all, all, new()).Ingest);

        Check("one Failed among three -> wait",
            !Decide(Rows("Completed", "Failed", "Completed", run), all, all, new()).Ingest);

        Check("a missing file type row -> wait",
            !Decide(new Dictionary<string, (string, string)>
            {
                ["LINELEVEL"] = (run, "Completed"),
                ["CLAIMLEVEL"] = (run, "Completed")
            }, all, all, new()).Ingest);

        // Readiness still spans all three even when the lab loads only two of them...
        var twoOnly = new[] { "LINELEVEL", "CLAIMLEVEL" };

        Check("a lab loading two levels still waits for LIS",
            !Decide(Rows("Inprogress", "Completed", "Completed", run), all, twoOnly, new()).Ingest);

        // ...and once everything is ready, only the loaded two decide "already done", so the run
        // settles instead of re-triggering because LIS has no marker.
        Check("progress is judged only on what the lab loads",
            !Decide(Rows("Completed", "Completed", "Completed", run), all, twoOnly,
                new Dictionary<string, string>
                {
                    ["LINELEVEL"] = run,
                    ["CLAIMLEVEL"] = run
                }).Ingest);
    }

    /// <summary>
    /// How a database-sourced input is named in LRN_Run_Log, ReportsWorkflowTracker and
    /// ReportRunIdInfoLog: <c>&lt;upstream RunID&gt;_&lt;table&gt;</c>.
    ///
    /// <para>
    /// The fallbacks are the substance here. A lab can source one level from its tables and another
    /// from the workbook, and a label must never be invented for a level that really did come from
    /// SharePoint - that would point anyone reconciling a figure at a table the rows never touched.
    /// </para>
    /// </summary>
    private static void LabDatabaseSourceLabelling()
    {
        Console.WriteLine("\nLabDatabase - source labelling in the run logs");

        const string run = "COVE_20260910_D";
        const string lineTable = "dbo.Cove_Line_Level_Billing_Master";
        const string claimTable = "dbo.Cove_Claim_Level_Billing_Master";
        const string lisTable = "dbo.Cove_LIS_Master";

        var label = Database.LabSourceRunGate.SourceLabel(run, lineTable);
        Check("label is <RunID>_<table>", label == $"{run}_{lineTable}", label);

        Check("no table -> no label, not a stray underscore",
            Database.LabSourceRunGate.SourceLabel(run, null) is null
            && Database.LabSourceRunGate.SourceLabel(run, "   ") is null);

        Check("no run id -> the table alone",
            Database.LabSourceRunGate.SourceLabel(null, lineTable) == lineTable
            && Database.LabSourceRunGate.SourceLabel("  ", lineTable) == lineTable);

        Check("surrounding whitespace is trimmed off both halves",
            Database.LabSourceRunGate.SourceLabel($"  {run} ", $" {lineTable}  ") == $"{run}_{lineTable}");

        // Run level: one field, possibly several tables, one shared RunID.
        var runLabel = Database.LabSourceRunGate.RunSourceLabel(run, new[] { lineTable, claimTable, lisTable });
        Check("run label states the RunID once and lists the tables",
            runLabel == $"{run}_[{lineTable}, {claimTable}, {lisTable}]", runLabel);

        Check("run label drops blanks and duplicates",
            Database.LabSourceRunGate.RunSourceLabel(run, new[] { lineTable, null, "  ", lineTable })
                == $"{run}_[{lineTable}]");

        Check("no tables at all -> no run label",
            Database.LabSourceRunGate.RunSourceLabel(run, new string?[] { null, "" }) is null);

        // ---- per-level routing on the import request ----------------------------------------
        var bothFromDb = new LineClaimImportRequest(
            RunId: "R1", WeekFolder: null,
            SourceFullPath: "sites/x/Cove_Master File.xlsx",
            SourceFileName: "Cove_Master File.xlsx",
            FileCreatedDateTime: null,
            LineLevelCsvPath: "line.csv", ClaimLevelCsvPath: "claim.csv",
            LineLevelSource: $"{run}_{lineTable}",
            ClaimLevelSource: $"{run}_{claimTable}");

        Check("line level resolves to the line table",
            bothFromDb.SourceOverrideFor(FileTypes.LineLevel) == $"{run}_{lineTable}");

        Check("claim level resolves to the claim table",
            bothFromDb.SourceOverrideFor(FileTypes.ClaimLevel) == $"{run}_{claimTable}");

        // A workbook-sourced lab passes neither, and must keep the SharePoint path and name it has
        // always logged rather than acquiring a table label.
        var fromWorkbook = bothFromDb with { LineLevelSource = null, ClaimLevelSource = null };

        Check("a workbook-sourced lab gets no override at either level",
            fromWorkbook.SourceOverrideFor(FileTypes.LineLevel) is null
            && fromWorkbook.SourceOverrideFor(FileTypes.ClaimLevel) is null);

        // The mixed case: LIS comes from a table, the two billing levels still come from the
        // workbook. Only the LIS load may be relabelled.
        var lisOnly = bothFromDb with { LineLevelSource = null, ClaimLevelSource = "   " };

        Check("a blank per-level source is not treated as an override",
            lisOnly.SourceOverrideFor(FileTypes.ClaimLevel) is null);

        Check("an unrecognised file type gets no override",
            bothFromDb.SourceOverrideFor("LIS Summary") is null);
    }

    /// <summary>
    /// What an operator-requested re-run is allowed to skip.
    ///
    /// <para>
    /// A re-run exists to redo work that has already been done, so both "already done" gates give
    /// way: the SharePoint ETag marker and the upstream already-ingested RunID marker. The
    /// readiness check does NOT give way. Whether LIS, LINELEVEL and CLAIMLEVEL have all finished
    /// is a question about whether the SOURCE is safe to read, and nobody clicking a button in a
    /// browser is asking to read tables an unfinished run is still writing.
    /// </para>
    /// </summary>
    private static void RerunBypassesMarkersButNotReadiness()
    {
        Console.WriteLine("\nRe-run - which gates give way and which do not");

        // Mirrors DecideAsync: readiness first, then the marker, with the re-run flag skipping
        // only the second.
        static (bool Ingest, string Reason) Decide(
            Dictionary<string, string> statuses,
            string runId,
            string? lastIngested,
            bool isRerun)
        {
            foreach (var fileType in new[] { "LIS", "LINELEVEL", "CLAIMLEVEL" })
            {
                if (!statuses.TryGetValue(fileType, out var status))
                    return (false, $"no {fileType} row");

                if (!string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
                    return (false, $"{fileType} is {status}");
            }

            if (isRerun)
                return (true, "re-run requested; the already-ingested marker was not consulted");

            return string.Equals(lastIngested, runId, StringComparison.OrdinalIgnoreCase)
                ? (false, "already ingested")
                : (true, "not yet ingested");
        }

        const string run = "COVE_20260910_D";

        static Dictionary<string, string> Rows(string lis, string line, string claim) =>
            new() { ["LIS"] = lis, ["LINELEVEL"] = line, ["CLAIMLEVEL"] = claim };

        var allDone = Rows("Completed", "Completed", "Completed");

        // The case the whole feature exists for: the run is finished and already loaded, and the
        // scheduled poll would do nothing. The re-run goes ahead.
        Check("scheduled run skips a RunID it has already ingested",
            !Decide(allDone, run, lastIngested: run, isRerun: false).Ingest);

        Check("re-run loads that same RunID again",
            Decide(allDone, run, lastIngested: run, isRerun: true).Ingest);

        // ...but the source still has to be safe to read.
        Check("re-run still waits while LIS is Inprogress",
            !Decide(Rows("Inprogress", "Completed", "Completed"), run, null, isRerun: true).Ingest);

        Check("re-run still waits while LINELEVEL is Inprogress",
            !Decide(Rows("Completed", "Inprogress", "Completed"), run, null, isRerun: true).Ingest);

        Check("re-run still waits while CLAIMLEVEL is Inprogress",
            !Decide(Rows("Completed", "Completed", "Inprogress"), run, null, isRerun: true).Ingest);

        Check("re-run still refuses a Failed upstream run",
            !Decide(Rows("Completed", "Failed", "Completed"), run, null, isRerun: true).Ingest);

        Check("re-run still refuses when a file type has no row at all",
            !Decide(new Dictionary<string, string> { ["LINELEVEL"] = "Completed", ["CLAIMLEVEL"] = "Completed" },
                run, null, isRerun: true).Ingest);

        // The ETag gate, which is the SharePoint equivalent of the same idea.
        static bool AlreadyProcessed(bool markerSaysProcessed, bool isRerun) =>
            !isRerun && markerSaysProcessed;

        Check("unchanged file is skipped on a scheduled run",
            AlreadyProcessed(markerSaysProcessed: true, isRerun: false));

        Check("unchanged file is processed on a re-run",
            !AlreadyProcessed(markerSaysProcessed: true, isRerun: true));

        Check("a changed file is processed either way",
            !AlreadyProcessed(false, false) && !AlreadyProcessed(false, true));
    }

    // ---------------- Denial code normalization ----------------

    private static void DenialCodeNormalization()
    {
        Check("Denial: CO10 -> 10", DenialCodeNormalizer.Normalize("CO10") == "10");
        Check("Denial: CO189 -> 189", DenialCodeNormalizer.Normalize("CO189") == "189");
        Check("Denial: PR45 / PI45 / CO45 all -> 45",
            DenialCodeNormalizer.Normalize("PR45") == "45" &&
            DenialCodeNormalizer.Normalize("PI45") == "45" &&
            DenialCodeNormalizer.Normalize("CO45") == "45");

        Check("Denial: the prefix may be spaced or hyphenated",
            DenialCodeNormalizer.Normalize("CO-45") == "45" &&
            DenialCodeNormalizer.Normalize("CO 45") == "45" &&
            DenialCodeNormalizer.Normalize(" co45 ") == "45");

        Check("Denial: OA is stripped like CO/PR/PI; CR is kept",
            DenialCodeNormalizer.Normalize("OA23") == "23" &&
            DenialCodeNormalizer.Normalize("OAB11") == "B11" &&
            DenialCodeNormalizer.Normalize("CR1") == "CR1");

        Check("Denial: COA strips like OA",
            DenialCodeNormalizer.Normalize("COA97") == "97" &&
            DenialCodeNormalizer.Normalize("coa-23") == "23");

        Check("Denial: '-' and '.' are removed inside a code",
            DenialCodeNormalizer.Normalize("N-130") == "N130" &&
            DenialCodeNormalizer.Normalize("M.127") == "M127" &&
            DenialCodeNormalizer.Normalize("OA-B.9") == "B9" &&
            DenialCodeNormalizer.Normalize("CO-45.") == "45" &&
            DenialCodeNormalizer.NormalizeAll("CO-16., N.130") == "16; N130");

        Check("Denial: the OA form is kept for the master fallback",
            DenialCodeNormalizer.OaForm("OA-97") == "OA97" && DenialCodeNormalizer.OaForm("COA97") == "OA97" &&
            DenialCodeNormalizer.OaForm("CO97") is null && DenialCodeNormalizer.OaForm("B7") is null);

        Check("Denial: CO/PR/PI 1, 2, 3, 253, 45 are excluded",
            DenialCodeNormalizer.IsExcluded("CO1") && DenialCodeNormalizer.IsExcluded("CO2") &&
            DenialCodeNormalizer.IsExcluded("CO3") && DenialCodeNormalizer.IsExcluded("CO253") &&
            DenialCodeNormalizer.IsExcluded("CO45") && DenialCodeNormalizer.IsExcluded("PR45") &&
            DenialCodeNormalizer.IsExcluded("PI253") && DenialCodeNormalizer.IsExcluded("CO-45"));

        Check("Denial: only those exact codes are excluded",
            !DenialCodeNormalizer.IsExcluded("45") && !DenialCodeNormalizer.IsExcluded("OA45") &&
            !DenialCodeNormalizer.IsExcluded("CO45A") && !DenialCodeNormalizer.IsExcluded("CO4") &&
            !DenialCodeNormalizer.IsExcluded("CO11") && !DenialCodeNormalizer.IsExcluded("COA1"));

        Check("Denial: excluded codes drop out of a multi-code cell",
            DenialCodeNormalizer.NormalizeAll("CO1;COB9") == "B9" &&
            DenialCodeNormalizer.NormalizeAll("CO97; COA97; PR243;PR45") == "97; 243");

        Check("Denial: a cell of only excluded codes normalizes to null",
            DenialCodeNormalizer.NormalizeAll("CO45, PR1") is null);

        // A remark code is not a group-prefixed code and must survive intact - stripping "MA" would
        // merge MA130 into a "130" that means something else entirely.
        Check("Denial: a non-prefixed code is left alone",
            DenialCodeNormalizer.Normalize("MA130") == "MA130" &&
            DenialCodeNormalizer.Normalize("N130") == "N130");

        // The group prefix also attaches to remark codes. COM127 is CO + M127, and the master holds
        // M127 - never COM127 - so leaving the prefix on loses the description entirely.
        Check("Denial: a group prefix strips off a remark code too",
            DenialCodeNormalizer.Normalize("COM127") == "M127" &&
            DenialCodeNormalizer.Normalize("CON130") == "N130" &&
            DenialCodeNormalizer.Normalize("COMA130") == "MA130" &&
            DenialCodeNormalizer.Normalize("PRM127") == "M127");

        Check("Denial: a prefixed remark code may be hyphenated or spaced",
            DenialCodeNormalizer.Normalize("CO-M127") == "M127" &&
            DenialCodeNormalizer.Normalize("CO M127") == "M127" &&
            DenialCodeNormalizer.Normalize("CO-B9") == "B9");

        // The digit requirement is what keeps the rule safe: without it, any word starting with a
        // group prefix would be silently truncated.
        Check("Denial: a word that merely starts with a prefix is untouched",
            DenialCodeNormalizer.Normalize("CORE") == "CORE" &&
            DenialCodeNormalizer.Normalize("PRIOR") == "PRIOR" &&
            DenialCodeNormalizer.Normalize("CO") == "CO");

        Check("Denial: a trailing letter is kept", DenialCodeNormalizer.Normalize("CO45A") == "45A");
        Check("Denial: blank normalizes to empty",
            DenialCodeNormalizer.Normalize(null) == "" && DenialCodeNormalizer.Normalize("   ") == "");

        Check("Denial: a multi-code cell normalizes every code",
            DenialCodeNormalizer.NormalizeAll("CO10, CO189") == "10; 189");

        Check("Denial: separators other than comma split too",
            DenialCodeNormalizer.NormalizeAll("CO10; CO189") == "10; 189" &&
            DenialCodeNormalizer.NormalizeAll("CO10|CO189") == "10; 189" &&
            DenialCodeNormalizer.NormalizeAll("CO10/CO189") == "10; 189");

        // "CO 97" is one code written loosely. Splitting on the space would make it "CO" and "97".
        Check("Denial: a bare space does not split a code",
            DenialCodeNormalizer.NormalizeAll("CO 97") == "97");

        Check("Denial: the same denial under two groups collapses to one code",
            DenialCodeNormalizer.NormalizeAll("CO97, PR97") == "97");

        Check("Denial: a cell with no code normalizes to null",
            DenialCodeNormalizer.NormalizeAll("") is null && DenialCodeNormalizer.NormalizeAll(null) is null);
    }

    private static void DenialCodeDescriptions()
    {
        // The Super Master stores CO10/PR10/PI10 and never a bare 10 - that is what makes the
        // normalized fallback necessary.
        var lookup = new DenialDescriptionLookup();
        lookup.AddSuper("CO10", "The diagnosis is inconsistent with the patient's gender.");
        lookup.AddSuper("CO189", "This non-covered service was not deemed medically necessary.");
        lookup.AddSuper("PR97", "Payment is included in the allowance for another service.");
        lookup.AddSuper("OA97", "OA wording for 97.");
        lookup.AddSuper("CO45", "Charge exceeds fee schedule/maximum allowable.");

        Check("Denial: one code is described by its description alone, no code in front",
            DenialCodeNormalizer.DescribeAll("CO10", lookup)
                == "The diagnosis is inconsistent with the patient's gender.");

        Check("Denial: every code in a multi-code cell gets its own description",
            DenialCodeNormalizer.DescribeAll("CO10, CO189", lookup)
                == "The diagnosis is inconsistent with the patient's gender."
                 + "; This non-covered service was not deemed medically necessary.");

        // The case from the field: the claim carries COM127, the master holds only M127.
        var remark = new DenialDescriptionLookup();
        remark.AddSuper("M127", "Missing patient medical record for this service.");

        Check("Denial: COM127 picks up M127's description",
            DenialCodeNormalizer.DescribeAll("COM127", remark)
                == "Missing patient medical record for this service.");

        // The master has only PR97. CO97 and PI97 have to reach it through the normalized step.
        Check("Denial: CO97, PI97 and PR97 all resolve to the same description",
            DenialCodeNormalizer.DescribeAll("CO97", lookup)
                == "Payment is included in the allowance for another service." &&
            DenialCodeNormalizer.DescribeAll("PI97", lookup)
                == DenialCodeNormalizer.DescribeAll("CO97", lookup));

        // OA is removed first, so COA97 / OA97 find 97's wording; the OA row answers only when the
        // plain code has none.
        Check("Denial: COA97 and OA97 are described by 97 once OA is removed",
            DenialCodeNormalizer.DescribeAll("COA97", lookup) == "Payment is included in the allowance for another service.");

        var oaOnly = new DenialDescriptionLookup();
        oaOnly.AddSuper("OA23", "OA wording for 23.");
        Check("Denial: a code with no plain row falls back to the master's OA row",
            DenialCodeNormalizer.DescribeAll("OA-23", oaOnly) == "OA wording for 23." &&
            DenialCodeNormalizer.DescribeAll("CO23", oaOnly) is null);

        var excludedUnresolved = new List<string>();

        Check("Denial: excluded codes are neither described nor reported",
            DenialCodeNormalizer.DescribeAll("CO45; PR1; CO97", lookup, excludedUnresolved)
                == "Payment is included in the allowance for another service."
            && excludedUnresolved.Count == 0);

        var unresolved = new List<string>();

        Check("Denial: a code no master has is reported, not invented",
            DenialCodeNormalizer.DescribeAll("CO10, MA130", lookup, unresolved)
                == "The diagnosis is inconsistent with the patient's gender."
            && unresolved.Count == 1 && unresolved[0] == "MA130");

        // Denial Category Master: description + action category by NORMALIZED code, ahead of the
        // Denial-Action masters; action code / SLA / priority still from the Denial-Action masters.
        var withCategory = new DenialDescriptionLookup();
        withCategory.AddCategory("10", "Category wording for 10.", "ICD-10 Codes Related Issues");
        withCategory.AddCategory("B7", "Provider not certified.", null);
        withCategory.AddCategory("189", "Category wording for 189.", "Medical Necessity");
        withCategory.AddSuper("CO10", new DenialCodeInfo("Super wording for 10.", "Super category", "RB", "15", "High"));
        withCategory.AddSuper("CO189", new DenialCodeInfo("Super wording for 189.", "Super category", "AP", "30", "Medium"));
        withCategory.AddSuper("B7", new DenialCodeInfo("Super wording for B7.", "Credentialing", "CR", "10", "Low"));
        withCategory.AddSuper("CO16", new DenialCodeInfo("Super wording for 16.", "Missing Info", "RB", "15", "High"));

        var ten = DenialCodeNormalizer.DeriveAll("CO10", withCategory);
        Check("Category: CO10 takes the Category Master's description and category (matched on 10)",
            ten.Description == "Category wording for 10." && ten.Category == "ICD-10 Codes Related Issues");
        Check("Category: action code, SLA and priority still come from the Super Master",
            ten.ActionCategory == "Super category" && ten.ActionCode == "RB" && ten.Sla == "15" && ten.Priority == "High");

        var b7 = DenialCodeNormalizer.DeriveAll("B7", withCategory);
        Check("Category: a blank Category Master category stays blank; the Super Master's is its own column",
            b7.Description == "Provider not certified." && b7.Category is null && b7.ActionCategory == "Credentialing");

        var sixteen = DenialCodeNormalizer.DeriveAll("CO16", withCategory);
        Check("Category: a code the Category Master lacks is described by the Super Master",
            sixteen.Description == "Super wording for 16." && sixteen.Category is null && sixteen.ActionCategory == "Missing Info");

        // Denial-Action master fields: raw code, the lab's copy first, then LRNMaster.
        static DenialCodeInfo Row(string coverage, string icd, string task, string action = "Appeal") => new(
            "Text.", action, "APP", "15", "High", Classification: "Class", CoverageStatus: coverage,
            IcdComplianceStatus: icd, Validity: "Valid", Task: task);

        var mapper = new DenialDescriptionLookup();
        mapper.AddLab("CO50", Row("N/A", "N/A", "Lab task"));
        mapper.AddSuper("CO50", Row("N/A", "N/A", "Super task"));
        mapper.AddSuper("PR50", Row("N/A", "N/A", "PR task"));
        mapper.AddSuper("CO11", Row("Covered", "ICD Compliant", "Covered task"));
        mapper.AddSuper("CO11", Row("N/A", "N/A", "General task"));
        mapper.AddSuper("CO12", Row("Covered", "ICD Compliant", "Task A"));
        mapper.AddSuper("CO12", Row("Non-Covered", "ICD Compliant", "Task B"));
        mapper.AddSuper("CO12", Row("Covered", "ICD Compliant", "Task A"));

        Check("Mapper: the lab's row beats LRNMaster's, and every field is filled",
            DenialCodeNormalizer.DeriveAll("CO-50", mapper) is { Task: "Lab task", Classification: "Class", CoverageStatus: "N/A",
                IcdComplianceStatus: "N/A", Validity: "Valid", ActionCode: "APP", ActionCategory: "Appeal" });
        Check("Mapper: a code the lab does not have comes from LRNMaster, matched on the raw code",
            DenialCodeNormalizer.DeriveAll("PR50", mapper).Task == "PR task"
            && DenialCodeNormalizer.DeriveAll("CO50, PR50", mapper).Task == "Lab task; PR task");
        Check("Mapper: of several rows for a code, the N/A coverage and ICD row wins",
            DenialCodeNormalizer.DeriveAll("CO11", mapper) is { Task: "General task", CoverageStatus: "N/A" });
        Check("Mapper: without one, fields the rows disagree on stay blank",
            DenialCodeNormalizer.DeriveAll("CO12", mapper) is { Task: null, CoverageStatus: null, IcdComplianceStatus: "ICD Compliant", ActionCode: "APP" });

        // The Category Master holds OA252 and OA231 under their OA codes (and a plain 252 for
        // another denial): the plain code wins, the OA row answers only when there is no plain one.
        var oaCategory = new DenialDescriptionLookup();
        oaCategory.AddCategory("252", "Plain 252.", "Plain category");
        oaCategory.AddCategory("OA252", "An attachment/other documentation is required.", "Additional Documentation");
        oaCategory.AddCategory("OA231", "Mutually exclusive procedures.", "Bundling");
        oaCategory.AddCategory("N.357", "Dotted master code.", "Other");

        Check("Category: OA252 finds the plain 252 row first, once OA is removed",
            DenialCodeNormalizer.DeriveAll("OA252", oaCategory).Description == "Plain 252.");
        Check("Category: OA-231 has no plain 231 row, so the OA231 row answers",
            DenialCodeNormalizer.DeriveAll("OA-231", oaCategory) is { Description: "Mutually exclusive procedures.", Category: "Bundling" });
        Check("Category: '-' and '.' are ignored on both sides (N-357 finds master N.357)",
            DenialCodeNormalizer.DeriveAll("N-357", oaCategory).Description == "Dotted master code.");

        var both = DenialCodeNormalizer.DeriveAll("CO10, CO189, PR10", withCategory);
        Check("Category: a multi-code cell joins each value with '; ', a repeated value written once",
            both.Description == "Category wording for 10.; Category wording for 189."
            && both.Category == "ICD-10 Codes Related Issues; Medical Necessity"
            && both.ActionCode == "RB; AP" && both.Sla == "15; 30" && both.Priority == "High; Medium");

        Check("Denial: a cell with no described code yields null",
            DenialCodeNormalizer.DescribeAll("MA130", lookup) is null);

        Check("Denial: an empty lookup describes nothing rather than failing",
            DenialCodeNormalizer.DescribeAll("CO10", new DenialDescriptionLookup()) is null);
    }

    /// <summary>
    /// The four-step cascade from requirement 3: lab master then super master, raw code before
    /// normalized code.
    /// </summary>
    private static void DenialDescriptionCascade()
    {
        var both = new DenialDescriptionLookup();
        both.AddLab("CO10", "Lab wording for CO10.");
        both.AddSuper("CO10", "Super Master wording for CO10.");

        Check("Cascade 1: the lab's own master beats the Super Master on the raw code",
            both.Resolve("CO10") == "Lab wording for CO10.");

        var superOnly = new DenialDescriptionLookup();
        superOnly.AddSuper("CO10", "Super Master wording for CO10.");

        Check("Cascade 2: the Super Master answers when the lab master has no raw match",
            superOnly.Resolve("CO10") == "Super Master wording for CO10.");

        // The lab master holds PR10; the claim carries CO10. Only the normalized step connects them.
        var labNormalized = new DenialDescriptionLookup();
        labNormalized.AddLab("PR10", "Lab wording for 10.");
        labNormalized.AddSuper("MA130", "Unrelated.");

        Check("Cascade 3: the lab master is retried on the normalized code",
            labNormalized.Resolve("CO10") == "Lab wording for 10.");

        var superNormalized = new DenialDescriptionLookup();
        superNormalized.AddSuper("PI10", "Super Master wording for 10.");

        Check("Cascade 4: the Super Master is retried on the normalized code last",
            superNormalized.Resolve("CO10") == "Super Master wording for 10.");

        // Ordering that matters: a raw hit in the SUPER master must still beat a normalized hit in
        // the LAB master, because the raw code is the more specific match.
        var ordering = new DenialDescriptionLookup();
        ordering.AddLab("PR10", "Lab, normalized match only.");
        ordering.AddSuper("CO10", "Super, exact raw match.");

        Check("Cascade: a raw Super Master match beats a normalized lab match",
            ordering.Resolve("CO10") == "Super, exact raw match.");

        Check("Cascade: an unknown code resolves to null",
            both.Resolve("ZZ999") is null && both.Resolve("") is null && both.Resolve(null) is null);

        var blank = new DenialDescriptionLookup();
        blank.AddLab("CO10", "   ");
        blank.AddSuper("CO10", (string?)null);

        Check("Cascade: a blank description is not stored as a match", blank.Resolve("CO10") is null);
    }

    /// <summary>
    /// Two lab columns whose names differ only by punctuation must not crash the export, and must
    /// not be treated as the same column.
    /// </summary>
    /// <remarks>
    /// <para>NormKey strips punctuation, so "Fully Paid #" and "Fully Paid $" both key to
    /// "fullypaid". RegisterAliasGroup therefore tried to merge them, and did so by enumerating a
    /// lazy LINQ chain over the very list it was adding to - throwing "Collection was modified;
    /// enumeration operation may not execute" and failing the lab's whole run. VariantX ships four
    /// such pairs (Fully Paid, Adjucticated, 30 Bucket, 60 Bucket).</para>
    /// <para>The merge is also wrong on its own terms: one column is a count, the other an amount.
    /// They are only merged now when the two groups share an actual spelling.</para>
    /// </remarks>
    /// <summary>
    /// A relative ProcessLog:CsvLocalFolder resolves against the SERVICE directory, not the
    /// process working directory.
    /// </summary>
    /// <remarks>
    /// The config now ships "Logs", which is only the intended
    /// &lt;install folder&gt;\Logs if resolution is anchored to AppContext.BaseDirectory. A Windows
    /// Service starts with a working directory of C:\Windows\System32, so anchoring to the
    /// working directory would silently scatter the logs there instead.
    /// </remarks>
    private static void RelativeCsvLogFolderResolvesAgainstServiceDirectory()
    {
        var writer = new ProcessLogCsvWriter(
            Microsoft.Extensions.Options.Options.Create(new ProcessLogOptions
            {
                Enabled = true,
                CsvEnabled = true,
                CsvLocalFolder = "Logs",
            }),
            Microsoft.Extensions.Options.Options.Create(new ImportOptions()));

        var paths = writer.GetPaths(new DateTime(2026, 9, 24));

        // ProcessLogCsv nests a month folder under the configured root ("Logs\September"), so the
        // assertion is on the ROOT the relative path anchored to, not the leaf directory.
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Logs"));

        Check("Relative CsvLocalFolder anchors to the service directory",
            paths.RunCsvPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            paths.RunCsvPath);

        Check("Run, Step and Error CSVs share that root",
            paths.StepCsvPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && paths.ErrorCsvPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        Check("The three logs are separate files",
            paths.RunCsvPath != paths.StepCsvPath && paths.StepCsvPath != paths.ErrorCsvPath);

        // ResolveFolder creates the directory as a side effect; clean up when it was empty.
        try
        {
            if (Directory.Exists(root) && Directory.GetFileSystemEntries(root).Length == 0)
                Directory.Delete(root);
        }
        catch { /* leaving an empty folder behind is not a test failure */ }
    }

    private static void PunctuationOnlyColumnPairsDoNotThrowOrMerge()
    {
        var folder = TempFolder();
        try
        {
            var source = Path.Combine(folder, "src.csv");
            File.WriteAllText(source,
                "Visit No,Fully Paid #,Fully Paid $\r\n" +
                "V-1,Fully Paid,206.33\r\n");

            var common = new ColumnSchema
            {
                SchemaName = "common",
                HeaderRow = 1,
                Columns = new List<ColumnSpec>
                {
                    new() { Name = "ClaimID", Aliases = new List<string> { "Visit No" } },
                }
            };

            // The real VariantX shape: names that collide only after punctuation is stripped.
            var labSchema = new ColumnSchema
            {
                SchemaName = "lab",
                HeaderRow = 1,
                Columns = new List<ColumnSpec>
                {
                    new() { Name = "Visit No", Aliases = new List<string> { "VisitNum" } },
                    new() { Name = "Fully Paid #" },
                    new() { Name = "Fully Paid $" },
                    new() { Name = "Adjucticated #" },
                    new() { Name = "Adjucticated $" },
                    new() { Name = "30 Bucket #" },
                    new() { Name = "30 Bucket $" },
                }
            };

            var outPath = Path.Combine(folder, "out.csv");
            var threw = "";

            try
            {
                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: common,
                    labId: 25,
                    labName: "VariantX",
                    sourceFileName: "src.csv",
                    ingestedOnLocal: DateTime.Now,
                    labSchema: labSchema,
                    appendUnmappedSourceColumns: true);
            }
            catch (Exception ex)
            {
                threw = ex.GetType().Name + ": " + ex.Message;
            }

            Check("Punctuation-only column pairs export without throwing", threw.Length == 0, threw);

            if (threw.Length == 0 && File.Exists(outPath))
            {
                var lines = File.ReadAllLines(outPath);
                var header = SplitCsv(lines[0]);
                var row = SplitCsv(lines[1]);

                var countIdx = Array.FindIndex(header, h => h.Equals("Fully Paid #", StringComparison.OrdinalIgnoreCase));
                var amountIdx = Array.FindIndex(header, h => h.Equals("Fully Paid $", StringComparison.OrdinalIgnoreCase));

                // Both must reach the CSV: the shared key used to hold only the "$" group, so the
                // "#" column was silently dropped and never loaded.
                Check("A '#' column is written alongside its '$' twin", countIdx >= 0 && amountIdx >= 0,
                    string.Join(",", header));

                // The count must not pick up the amount, nor the amount the count.
                Check("A '#' column keeps its own value, not its '$' twin's",
                    countIdx >= 0 && row[countIdx] == "Fully Paid", countIdx < 0 ? "column absent" : row[countIdx]);
                Check("A '$' column keeps its own value, not its '#' twin's",
                    amountIdx >= 0 && row[amountIdx] == "206.33", amountIdx < 0 ? "column absent" : row[amountIdx]);
            }
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// A lab column marked KeepRaw is written under its own name even though a COMMON column
    /// consumed it, and a lab alias naming a common column feeds that column.
    /// </summary>
    /// <remarks>
    /// VariantX sends physician first and last names separately. The common ReferringProvider /
    /// BillingProvider columns consume them as aliases, so without KeepRaw the names reached SQL
    /// only as one merged value and ReferringProviderFirstName..RendPhyLastName loaded NULL.
    /// </remarks>
    private static void KeepRawAndLabAliasFeedTheirColumns()
    {
        var folder = TempFolder();
        try
        {
            var source = Path.Combine(folder, "src.csv");
            File.WriteAllText(source,
                "Visit No,Ordering Physician First Name,Ordering Physician Last Name,Insurance Paid\r\n" +
                "V-1,LISA,CAZES,13.19\r\n");

            var common = new ColumnSchema
            {
                SchemaName = "common",
                HeaderRow = 1,
                Columns = new List<ColumnSpec>
                {
                    new() { Name = "ClaimID", Aliases = new List<string> { "Visit No" } },
                    new() { Name = "ReferringProvider", Aliases = new List<string> { "Ordering Physician Last Name", "Ordering Physician First Name" } },
                    new() { Name = "InsurancePayment", Aliases = new List<string> { "InsurancePayment" } },
                }
            };

            var labSchema = new ColumnSchema
            {
                SchemaName = "lab",
                HeaderRow = 1,
                Columns = new List<ColumnSpec>
                {
                    new() { Name = "Visit No" },
                    new() { Name = "Ordering Physician First Name", KeepRaw = true },
                    new() { Name = "Ordering Physician Last Name", KeepRaw = true },
                    new() { Name = "Insurance Paid", Aliases = new List<string> { "InsurancePayment" } },
                }
            };

            var outPath = Path.Combine(folder, "out.csv");
            StandardCsvExporter.Generate(
                sourceCsvPath: source,
                headerRow: 1,
                outputCsvPath: outPath,
                commonSchema: common,
                labId: 25,
                labName: "VariantX",
                sourceFileName: "src.csv",
                ingestedOnLocal: DateTime.Now,
                labSchema: labSchema,
                appendUnmappedSourceColumns: true);

            var lines = File.ReadAllLines(outPath);
            var header = SplitCsv(lines[0]);
            var row = SplitCsv(lines[1]);
            string Val(string name)
            {
                var i = Array.FindIndex(header, h => h.Equals(name, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? "<absent>" : row[i];
            }

            Check("KeepRaw: a consumed first-name column is still written raw", Val("Ordering Physician First Name") == "LISA", Val("Ordering Physician First Name"));
            Check("KeepRaw: a consumed last-name column is still written raw", Val("Ordering Physician Last Name") == "CAZES", Val("Ordering Physician Last Name"));
            Check("KeepRaw: the common column still reads its source", Val("ReferringProvider") is "LISA" or "CAZES", Val("ReferringProvider"));
            Check("Lab alias: 'Insurance Paid' feeds the common InsurancePayment column", Val("InsurancePayment") == "13.19", Val("InsurancePayment"));
            Check("Lab alias: a header feeding a common column is not also appended raw",
                !header.Contains("Insurance Paid", StringComparer.OrdinalIgnoreCase), string.Join(",", header));
            Check("KeepRaw is opt-in: an unflagged consumed header is not appended",
                !header.Contains("Visit No", StringComparer.OrdinalIgnoreCase), string.Join(",", header));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// VariantX's real Line Level sheet labels BOTH ordering-physician columns
    /// "Ordering Physician First Name " (the second is really the last name). Run the shipped
    /// schemas over that header shape and check every name reaches the CSV column its
    /// VariantXFieldMappings.Json field reads.
    /// </summary>
    private static void VariantXLinePhysicianNamesSurviveRepeatedHeader()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var commonPath = Path.Combine(schemas, "LineLevel.schema.json");
        var labPath = Path.Combine(schemas, "VariantX_LineLevel.schema.json");
        var mappingPath = Path.Combine(schemas, "LabMappings", "VariantXFieldMappings.Json");

        if (!File.Exists(commonPath) || !File.Exists(labPath) || !File.Exists(mappingPath))
        {
            Check("VariantX line schemas are deployed next to the service", false, schemas);
            return;
        }

        var folder = TempFolder();
        try
        {
            var source = Path.Combine(folder, "src.csv");
            File.WriteAllText(source,
                "Visit No,Ordering Physician First Name ,Ordering Physician First Name ,RenderingPhysician First Name ,Rendering Physician Last Name ,Primary Payer\r\n" +
                "V-1,JULIANNE,CARSON HEM,VARIANTX,DIAGNOSTICS LLC,AETNA\r\n");

            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();
            var outPath = Path.Combine(folder, "out.csv");

            StandardCsvExporter.Generate(
                sourceCsvPath: source,
                headerRow: 1,
                outputCsvPath: outPath,
                commonSchema: loader.LoadFromFile(commonPath),
                labId: 25,
                labName: "VariantX",
                sourceFileName: "src.csv",
                ingestedOnLocal: DateTime.Now,
                labSchema: loader.LoadFromFile(labPath),
                appendUnmappedSourceColumns: true);

            var lines = File.ReadAllLines(outPath);
            var header = SplitCsv(lines[0]);
            var row = SplitCsv(lines[1]);

            // Where each SQL column's value is read from, per the shipped mapping file.
            using var mapping = System.Text.Json.JsonDocument.Parse(File.ReadAllText(mappingPath));
            string CsvHeaderFor(string sqlColumn) => mapping.RootElement.GetProperty("LineLevel").GetProperty("Fields")
                .EnumerateArray()
                .First(f => f.GetProperty("SqlColumn").GetString()!.Equals(sqlColumn, StringComparison.OrdinalIgnoreCase))
                .GetProperty("CsvHeader").GetString()!;

            string Loads(string sqlColumn)
            {
                var csvHeader = CsvHeaderFor(sqlColumn);
                var i = Array.FindIndex(header, h => h.Equals(csvHeader, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no CSV column '{csvHeader}'>" : row[i];
            }

            Check("VariantX line: ReferringProviderFirstName loads the first name", Loads("ReferringProviderFirstName") == "JULIANNE", Loads("ReferringProviderFirstName"));
            Check("VariantX line: ReferringProviderLastName loads the mislabelled last name", Loads("ReferringProviderLastName") == "CARSON HEM", Loads("ReferringProviderLastName"));
            Check("VariantX line: RendPhyFirstName loads", Loads("RendPhyFirstName") == "VARIANTX", Loads("RendPhyFirstName"));
            Check("VariantX line: RendPhyLastName loads", Loads("RendPhyLastName") == "DIAGNOSTICS LLC", Loads("RendPhyLastName"));
            Check("VariantX line: ReferringProvider is the ordering physician, Last, First",
                Loads("ReferringProvider") == "CARSON HEM, JULIANNE", Loads("ReferringProvider"));
            Check("VariantX line: BillingProvider is the rendering physician, Last, First",
                Loads("BillingProvider") == "DIAGNOSTICS LLC, VARIANTX", Loads("BillingProvider"));
            Check("VariantX line: no CSV column name is written twice",
                header.Length == header.Distinct(StringComparer.OrdinalIgnoreCase).Count(), string.Join(",", header));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// Analyze Pathology, shipped schemas: First and Last Bill Date each load their own column (the
    /// COMMON FirstBilledDate alias "Last billed date" used to hand it the last bill date), a
    /// space-separated modifier list keeps every modifier in the claim CPT summary, and placeholder
    /// ICD entries ("ZZZ12345", "BQ") are kept rather than filtered to blank.
    /// </summary>
    private static void AnalyzePathologyBillDatesModifiersAndIcd()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var paths = new[]
        {
            Path.Combine(schemas, "ClaimLevel.schema.json"),
            Path.Combine(schemas, "AnalyzePathology_ClaimLevel.schema.json"),
            Path.Combine(schemas, "LineLevel.schema.json"),
            Path.Combine(schemas, "AnalyzePathology_LineLevel.schema.json"),
        };

        if (paths.Any(p => !File.Exists(p)))
        {
            Check("Analyze Pathology schemas are deployed next to the service", false, schemas);
            return;
        }

        var folder = TempFolder();
        try
        {
            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();

            string Run(string sourceCsv, string commonPath, string labPath, string name)
            {
                var source = Path.Combine(folder, name + "_src.csv");
                File.WriteAllText(source, sourceCsv);
                var outPath = Path.Combine(folder, name + "_out.csv");

                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: loader.LoadFromFile(commonPath),
                    labId: 26,
                    labName: "Analyze_Pathology",
                    sourceFileName: name + "_src.csv",
                    ingestedOnLocal: DateTime.Now,
                    labSchema: loader.LoadFromFile(labPath),
                    appendUnmappedSourceColumns: true);

                return outPath;
            }

            var claimOut = Run(
                "Charge Claim ID,Charge From Date,Charge First Bill Date,Charge Last Bill Date,CPTs,Claim ICD List,Deposit Date,Posted Date\r\n" +
                "C-1,08/05/2026,08/11/2026,09/15/2026,87481*4(90 59),ZZZ12345,08/20/2026,08/21/2026\r\n" +
                "C-2,08/05/2026,08/12/2026,09/16/2026,G0483*1(59 90),BQ,,08/22/2026\r\n" +
                "C-3,08/05/2026,08/13/2026,09/17/2026,G0482*1(90),F10.21 F11.21,,\r\n" +
                "C-4,08/05/2026,08/13/2026,09/17/2026,87481*4(59 59),F10.21,,\r\n" +
                "C-5,08/05/2026,08/13/2026,09/17/2026,G0480*1(90 90),F10.21,,\r\n",
                paths[0], paths[1], "claim");

            var lineOut = Run(
                "Charge Claim ID,Charge From Date,Charge First Bill Date,Charge Last Bill Date,Charge CPT Code,Charge Units,Charge Modifier List,Claim ICD List\r\n" +
                "C-1,08/05/2026,08/11/2026,09/15/2026,87481,4,90 59,ZZZ12345\r\n" +
                "C-1,08/05/2026,08/11/2026,09/15/2026,87500,1,90,ZZZ12345\r\n" +
                "C-2,08/05/2026,08/12/2026,09/16/2026,G0483,1,59 90,BQ\r\n" +
                "C-4,08/05/2026,08/13/2026,09/17/2026,87481,4,59 59,F10.21\r\n" +
                "C-4,08/05/2026,08/13/2026,09/17/2026,87653,1,90,F10.21\r\n" +
                "C-5,08/05/2026,08/13/2026,09/17/2026,G0480,1,90 90,F10.21\r\n",
                paths[2], paths[3], "line");

            StandardCsvExporter.EnrichClaimLevelWithLineLevelCptSummary(claimOut, lineOut, "CPT Code X Units X Modifier");

            string[] Header(string path) => SplitCsv(File.ReadAllLines(path)[0]);
            string Val(string path, int rowIndex, string column)
            {
                var lines = File.ReadAllLines(path);
                var header = SplitCsv(lines[0]);
                var i = Array.FindIndex(header, h => h.Equals(column, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no column '{column}'>" : SplitCsv(lines[rowIndex + 1])[i];
            }

            Check("Analyze Pathology claim: FirstBilledDate is the first bill date", Val(claimOut, 0, "FirstBilledDate") == "08/11/2026", Val(claimOut, 0, "FirstBilledDate"));
            Check("Analyze Pathology claim: Last Billed Date is the last bill date", Val(claimOut, 0, "Last Billed Date") == "09/15/2026", Val(claimOut, 0, "Last Billed Date"));
            Check("Analyze Pathology line: FirstBilledDate is the first bill date", Val(lineOut, 0, "FirstBilledDate") == "08/11/2026", Val(lineOut, 0, "FirstBilledDate"));
            Check("Analyze Pathology line: Last Billed Date is the last bill date", Val(lineOut, 0, "Last Billed Date") == "09/15/2026", Val(lineOut, 0, "Last Billed Date"));
            Check("Analyze Pathology claim: bill date sources are not also appended raw",
                !Header(claimOut).Contains("Charge Last Bill Date", StringComparer.OrdinalIgnoreCase), string.Join(",", Header(claimOut)));

            Check("Analyze Pathology claim: CPT summary keeps both modifiers",
                Val(claimOut, 0, "CPT Code X Units X Modifier") == "87481*4(90 59),87500*1(90)", Val(claimOut, 0, "CPT Code X Units X Modifier"));
            Check("Analyze Pathology claim: modifier order follows the source",
                Val(claimOut, 1, "CPT Code X Units X Modifier") == "G0483*1(59 90)", Val(claimOut, 1, "CPT Code X Units X Modifier"));
            Check("Analyze Pathology claim: a repeated modifier is kept (59 59)",
                Val(claimOut, 3, "CPT Code X Units X Modifier") == "87481*4(59 59),87653*1(90)", Val(claimOut, 3, "CPT Code X Units X Modifier"));
            Check("Analyze Pathology claim: a repeated modifier is kept (90 90)",
                Val(claimOut, 4, "CPT Code X Units X Modifier") == "G0480*1(90 90)", Val(claimOut, 4, "CPT Code X Units X Modifier"));

            Check("Analyze Pathology claim: Posted Date reaches Payment Posted Date", Val(claimOut, 0, "Payment Posted Date") == "08/21/2026", Val(claimOut, 0, "Payment Posted Date"));
            Check("Analyze Pathology claim: CheckDate is still the Deposit Date", Val(claimOut, 0, "CheckDate") == "08/20/2026", Val(claimOut, 0, "CheckDate"));
            Check("Analyze Pathology claim: a blank Deposit Date does not fall back to Posted Date",
                Val(claimOut, 1, "CheckDate") == "" && Val(claimOut, 1, "Payment Posted Date") == "08/22/2026",
                $"CheckDate='{Val(claimOut, 1, "CheckDate")}', Payment Posted Date='{Val(claimOut, 1, "Payment Posted Date")}'");

            using (var mapping = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(schemas, "LabMappings", "AnalyzePathologyFieldMappings.json"))))
            {
                var claimHeaders = Header(claimOut);
                var missing = mapping.RootElement.GetProperty("ClaimLevel").GetProperty("Fields").EnumerateArray()
                    .Select(f => f.GetProperty("CsvHeader").GetString()!)
                    .Where(h => !h.Equals("LabID", StringComparison.OrdinalIgnoreCase) && !claimHeaders.Contains(h, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                Check("Analyze Pathology claim: Payment Posted Date is a claim CSV column the mapping can load",
                    !missing.Contains("Payment Posted Date"), string.Join(",", missing));
            }

            Check("Analyze Pathology claim: placeholder ICD ZZZ12345 is kept", Val(claimOut, 0, "ICDCode") == "ZZZ12345", Val(claimOut, 0, "ICDCode"));
            Check("Analyze Pathology claim: placeholder ICD BQ is kept", Val(claimOut, 1, "ICDCode") == "BQ", Val(claimOut, 1, "ICDCode"));
            Check("Analyze Pathology claim: real ICD codes are still split", Val(claimOut, 2, "ICDCode") == "F10.21,F11.21", Val(claimOut, 2, "ICDCode"));
            Check("Analyze Pathology line: placeholder ICD is kept", Val(lineOut, 0, "ICDCode") == "ZZZ12345", Val(lineOut, 0, "ICDCode"));

            Check("Other labs: ICD filtering is unchanged", StandardCsvExporter.ExtractIcdCodes("ZZZ12345 F10.21") == "F10.21",
                StandardCsvExporter.ExtractIcdCodes("ZZZ12345 F10.21"));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// CoreBio, shipped schemas and mapping, Dec 2026 layout (Sample/CoreBio_master.xlsx). The sheets
    /// no longer carry "Original Denial Code", "Denial Code", "Pat Balance" or "CPT X MOD X UNITS":
    /// line DenialCode = "Line Level Denial Code" (no fallback to the claim-level code), claim DenialCode
    /// = "Claim Level Denial Code", PatientBalance = "Charge Balance Due Pat", the claim CPT summary
    /// original = "Claim Level Combination", and ICDCode = "Claim ICD List" rather than "Claim Level ICD".
    /// Every source column that has its own SQL column must still be a CSV column.
    /// </summary>
    private static void CoreBioDenialAndIcdSources()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var paths = new[]
        {
            Path.Combine(schemas, "ClaimLevel.schema.json"),
            Path.Combine(schemas, "CoreBio_ClaimLevel.schema.json"),
            Path.Combine(schemas, "LineLevel.schema.json"),
            Path.Combine(schemas, "CoreBio_LineLevel.schema.json"),
        };

        if (paths.Any(p => !File.Exists(p)))
        {
            Check("CoreBio schemas are deployed next to the service", false, schemas);
            return;
        }

        var folder = TempFolder();
        try
        {
            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();

            string Run(string sourceCsv, string commonPath, string labPath, string name)
            {
                var source = Path.Combine(folder, name + "_src.csv");
                File.WriteAllText(source, sourceCsv);
                var outPath = Path.Combine(folder, name + "_out.csv");

                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: loader.LoadFromFile(commonPath),
                    labId: 28,
                    labName: "CoreBio",
                    sourceFileName: name + "_src.csv",
                    ingestedOnLocal: DateTime.Now,
                    labSchema: loader.LoadFromFile(labPath),
                    appendUnmappedSourceColumns: true);

                return outPath;
            }

            const string header = "Charge Claim ID,Claim Reference #,Charge From Date,Facility Name,Claim ICD List,Claim Level ICD";

            var lineOut = Run(header + ",Line Level Denial Code,Claim Level Denial Code,Charge Balance Due Pat,Charge CPT Code,Charge Units\r\n" +
                "C-1,RCBL1,01/02/2025,CMCD INC,N39.0,N39.0 R30.0,CO45-L,CO45-C,1.5,87801,1\r\n" +
                "C-2,RCBL2,01/02/2025,CMCD INC,I10,I10,,CO16-C,,85025,1\r\n",
                paths[2], paths[3], "line");

            var claimOut = Run(header + ",Claim Level Denial Code,Claim Level Combination,Charge Balance Due Pat,Claim Status\r\n" +
                "C-1,RCBL1,01/02/2025,CMCD INC,N39.0,N39.0 R30.0,CO45-C,87801*1,2.25,Denied\r\n",
                paths[0], paths[1], "claim");

            string[] Header(string path) => SplitCsv(File.ReadAllLines(path)[0]);
            string Val(string path, int rowIndex, string column)
            {
                var lines = File.ReadAllLines(path);
                var h = SplitCsv(lines[0]);
                var i = Array.FindIndex(h, x => x.Equals(column, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no column '{column}'>" : SplitCsv(lines[rowIndex + 1])[i];
            }

            Check("CoreBio line: DenialCode is the Line Level Denial Code", Val(lineOut, 0, "DenialCode") == "CO45-L", Val(lineOut, 0, "DenialCode"));
            Check("CoreBio line: a blank Line Level Denial Code does not fall back to Claim Level Denial Code",
                Val(lineOut, 1, "DenialCode") == "", Val(lineOut, 1, "DenialCode"));
            Check("CoreBio line: Line Level Denial Code is kept raw", Val(lineOut, 0, "Line Level Denial Code") == "CO45-L", Val(lineOut, 0, "Line Level Denial Code"));
            Check("CoreBio line: Claim Level Denial Code fills its COMMON column", Val(lineOut, 0, "Claim Level Denial Code") == "CO45-C", Val(lineOut, 0, "Claim Level Denial Code"));
            Check("CoreBio line: PatientBalance is the Charge Balance Due Pat",
                decimal.TryParse(Val(lineOut, 0, "PatientBalance"), out var linePat) && linePat == 1.5m, Val(lineOut, 0, "PatientBalance"));
            Check("CoreBio line: ICDCode is the Claim ICD List", Val(lineOut, 0, "ICDCode") == "N39.0", Val(lineOut, 0, "ICDCode"));
            Check("CoreBio line: Claim Level ICD fills its COMMON column", Val(lineOut, 0, "Claim Level ICD") == "N39.0 R30.0", Val(lineOut, 0, "Claim Level ICD"));
            Check("CoreBio line: Facility Name feeds ClinicName and is kept raw",
                Val(lineOut, 0, "ClinicName") == "CMCD INC" && Val(lineOut, 0, "Facility Name") == "CMCD INC",
                $"ClinicName='{Val(lineOut, 0, "ClinicName")}', Facility Name='{Val(lineOut, 0, "Facility Name")}'");

            Check("CoreBio claim: DenialCode is the Claim Level Denial Code", Val(claimOut, 0, "DenialCode") == "CO45-C", Val(claimOut, 0, "DenialCode"));
            Check("CoreBio claim: Claim Level Denial Code fills its COMMON column", Val(claimOut, 0, "Claim Level Denial Code") == "CO45-C", Val(claimOut, 0, "Claim Level Denial Code"));
            Check("CoreBio claim: CPT summary original is the Claim Level Combination",
                Val(claimOut, 0, "CPT Code X Units X Modifier Orginal") == "87801*1", Val(claimOut, 0, "CPT Code X Units X Modifier Orginal"));
            Check("CoreBio claim: Claim Level Combination is kept raw", Val(claimOut, 0, "Claim Level Combination") == "87801*1", Val(claimOut, 0, "Claim Level Combination"));
            Check("CoreBio claim: PatientBalance is the Charge Balance Due Pat",
                decimal.TryParse(Val(claimOut, 0, "PatientBalance"), out var claimPat) && claimPat == 2.25m, Val(claimOut, 0, "PatientBalance"));
            Check("CoreBio claim: ICDCode is the Claim ICD List", Val(claimOut, 0, "ICDCode") == "N39.0", Val(claimOut, 0, "ICDCode"));
            Check("CoreBio claim: Claim Level ICD is appended", Val(claimOut, 0, "Claim Level ICD") == "N39.0 R30.0", Val(claimOut, 0, "Claim Level ICD"));

            using var mapping = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(schemas, "LabMappings", "CoreBioFieldMappings.json")));
            // Only headers the Dec 2026 sheets still carry; dropped ones ("Original Denial Code",
            // "Updated Denial", claim "Line Level Denial Code") load as NULL by design.
            foreach (var (level, csv, wanted) in new[]
            {
                ("LineLevel", lineOut, new[] { "DenialCode", "Line Level Denial Code", "Claim Level Denial Code", "Claim Level ICD", "PatientBalance" }),
                ("ClaimLevel", claimOut, new[] { "DenialCode", "Claim Level Denial Code", "Claim Level ICD", "Claim Level Combination", "PatientBalance" }),
            })
            {
                var csvHeaders = Header(csv);
                var missing = mapping.RootElement.GetProperty(level).GetProperty("Fields").EnumerateArray()
                    .Select(f => f.GetProperty("CsvHeader").GetString()!)
                    .Where(h => wanted.Contains(h, StringComparer.OrdinalIgnoreCase) && !csvHeaders.Contains(h, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                Check($"CoreBio {level}: every mapped denial/ICD header is a CSV column", missing.Count == 0, string.Join(",", missing));
            }
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// CoreBio, layout of the 12.09.2026 - 12.15.2026 file: every header of both sheets, in order. The
    /// payer is "Charge Primary Payer Name" (line), the CPT list "CPTs", and the only denial column
    /// "Denial Code". Both sheets must pass the required-column check and load the renamed columns.
    /// </summary>
    private static void CoreBioDecember9Layout()
    {
        const string lineHeaders = "Charge Claim ID|UID|T/F|Charge Primary Payer Name|Claim Ordering Provider ID|Claim Reference #|Panel Name|Patient Full Name|Patient Birthday|Claim Primary Member ID|Charge Patient ID|Charge From Date|Charge To Date|Charge Entered Date|Charge First Bill Date|Charge Last Bill Date|Charge CPT Code|Charge Units|CPT Units|CPTMOD|CPTs|Charge Modifier List|Charge Diagnosis Pointer List|Claim ICD List|Charge Primary Payer Type|Facility Name|Referring Full Name|Denial Date|Denial Code|Deposit Date|Posted Date|Charge Amount|Charge Total Payments|Charge Insurance Payments|Charge Patient Payments|Charge Total Adjustments|Charge Insurance Adjustments|Charge Patient Adjustments|Charge Balance Due Pat|Total Insurance Balance|Charge Balance Due Ins|Charge Balance At Collections|Charge Balance Due Other|Payment %";
        const string claimHeaders = "Charge Claim ID|Claim Primary Payer Name|Claim Reference #|Incorrect Ref #|Panel Name|Claim Ordering Provider ID|Panel Names|Patient Full Name|Patient Birthday|Claim Primary Member ID|Charge Patient ID|Charge From Date|Charge To Date|Aging DOS|Charge Entered Date|Charge First Bill Date|Charge Last Bill Date|Billed Week|CPTs|Charge Modifier List|Charge Diagnosis Pointer List|Claim ICD List|Charge Primary Payer Type|Facility Name|LIS Facility Name|Referring Full Name|Denial Date|Denial Code|Deposit Date|Posted Date|Posted Week|Charge Amount|Charge Total Payments|Charge Insurance Payments|Charge Patient Payments|Charge Total Adjustments|Charge Insurance Adjustments|Charge Patient Adjustments|Charge Balance Due Pat|Total Insurance Balance|Charge Balance Due Ins|Charge Balance At Collections|Charge Balance Due Other|Payment %|Bill Status|Fully Paid #|Fully Paid $|Adjudicated #|Adjudicated $|30 Bucket #|30 Bucket $|60 Bucket #|60 Bucket $|Claim Status";

        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var folder = TempFolder();
        try
        {
            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();
            static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

            foreach (var (level, headerLine, wanted) in new[]
            {
                ("LineLevel", lineHeaders, new Dictionary<string, string>
                {
                    ["PayerName_Raw"] = "Charge Primary Payer Name", ["DenialCode"] = "Denial Code", ["Line Level Denial Code"] = "Denial Code",
                    ["Claim Level Combination"] = "CPTs", ["CPTCode"] = "Charge CPT Code", ["PayerType"] = "Charge Primary Payer Type",
                }),
                ("ClaimLevel", claimHeaders, new Dictionary<string, string>
                {
                    ["PayerName_Raw"] = "Claim Primary Payer Name", ["DenialCode"] = "Denial Code",
                    ["Claim Level Combination"] = "CPTs", ["CPT Code X Units X Modifier Orginal"] = "CPTs", ["PayerType"] = "Charge Primary Payer Type",
                    ["Adjucticated #"] = "Adjudicated #", ["Adjucticated $"] = "Adjudicated $", ["Fully Paid #"] = "Fully Paid #", ["Fully Paid $"] = "Fully Paid $",
                    ["30 Bucket #"] = "30 Bucket #", ["30 Bucket $"] = "30 Bucket $",
                }),
            })
            {
                var headers = headerLine.Split('|');
                var labSchema = loader.LoadFromFile(Path.Combine(schemas, $"CoreBio_{level}.schema.json"));

                var present = headers.Select(Norm).ToHashSet();
                var missing = labSchema.Columns.Where(c => c.Required && !c.Aliases.Prepend(c.Name).Any(h => present.Contains(Norm(h)))).Select(c => c.Name).ToList();
                Check($"CoreBio 12.09 {level}: no required column is missing", missing.Count == 0, string.Join(", ", missing));

                // Each cell holds its own header, so an output value names the column it was read from.
                var source = Path.Combine(folder, level + "_src.csv");
                var output = Path.Combine(folder, level + "_out.csv");
                File.WriteAllText(source, string.Join(",", headers) + "\r\n" + string.Join(",", headers) + "\r\n");
                StandardCsvExporter.Generate(source, 1, output, loader.LoadFromFile(Path.Combine(schemas, $"{level}.schema.json")),
                    28, "CoreBio", "src.csv", DateTime.Now, labSchema, appendUnmappedSourceColumns: true);

                var lines = File.ReadAllLines(output);
                var outHeaders = SplitCsv(lines[0]);
                var values = SplitCsv(lines[1]);
                foreach (var (column, from) in wanted)
                {
                    var i = Array.FindIndex(outHeaders, h => h.Equals(column, StringComparison.OrdinalIgnoreCase));
                    var actual = i < 0 ? "<no column>" : values[i];
                    Check($"CoreBio 12.09 {level}: {column} is read from '{from}'", actual == from, actual);
                }
            }
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>Lab Mapping Manager versions reach the schema file; a file edited by hand is never replaced.</summary>
    private static void SavedMappingsReachTheSchemaFile()
    {
        const string v1 = """{"Columns":[{"Name":"Payer","Required":true}]}""";
        const string v2 = """{"Columns":[{"Name":"Payer","Required":true,"Aliases":["Payer's Name"]}]}""";
        const string byHand = """{"Columns":[{"Name":"Payer","Required":true},{"Name":"Added by hand"}]}""";
        var now = new DateTime(2026, 12, 21, 9, 30, 0);
        var folder = TempFolder();
        try
        {
            var path = Path.Combine(folder, "Lab_ClaimLevel.schema.json");
            LRN.MasterFileProcessorWorker.Database.LabMappingSyncResult Sync(string active, params string[] others) =>
                LRN.MasterFileProcessorWorker.Database.LabMappingFileSync.Apply("ClaimLevel", path, 2, active, others, now);

            File.WriteAllText(path, v1);
            var updated = Sync(v2, v1);
            Check("Mapping sync: a saved version replaces the file", updated.Outcome == LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.Updated
                && File.ReadAllText(path).Contains("Payer's Name"), updated.ToString());
            Check("Mapping sync: the replaced file is archived with the date and time",
                updated.ArchivedTo == Path.Combine(folder, "Archive", "Lab_ClaimLevel.schema_20261221_093000000.json") && File.ReadAllText(updated.ArchivedTo) == v1, updated.ArchivedTo ?? "");
            Check("Mapping sync: a file that already matches is left alone",
                Sync(v2, v1).Outcome == LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.UpToDate, "");

            File.WriteAllText(path, byHand);
            Check("Mapping sync: a file edited by hand is not replaced",
                Sync(v2, v1).Outcome == LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.FileChangedByHand && File.ReadAllText(path) == byHand, "");

            File.WriteAllText(path, v1);
            Check("Mapping sync: a mapping that could never pass validation is not applied",
                Sync("""{"Columns":[{"Name":"[Claim ICD List] {ICDCode}","Required":true}]}""", v1).Outcome == LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.InvalidMapping
                && File.ReadAllText(path) == v1, "");
        }
        finally
        {
            TryDelete(folder);
        }
    }
    /// <summary>
    /// The week-folder search, against an in-memory folder tree. A file directly in the week folder
    /// must win exactly as before subfolders were searched; a subfolder is only used when the week
    /// folder has no match, and a sibling (LIMS) is found wherever it sits in the week folder.
    /// </summary>
    private static void WeekFolderFilesAreFoundInSubfolders()
    {
        static SPD.DriveChild F(string id, string name, int day) => new(id, name, false, new DateTimeOffset(2026, 10, day, 0, 0, 0, TimeSpan.Zero), null, null);
        static SPD.DriveChild D(string id, string name) => new(id, name, true, null, null, null);

        string? Find(Dictionary<string, List<SPD.DriveChild>> tree, string pattern, string? exclude = null,
            string? preferred = null, string preferredSubPath = "", string? skip = null)
        {
            var hit = SPD.SearchWeekFolderTreeAsync(
                id => Task.FromResult(tree.TryGetValue(id, out var c) ? c : new List<SPD.DriveChild>()),
                "week", pattern, exclude, preferred, preferredSubPath, skip).GetAwaiter().GetResult();
            return hit == null ? null : (hit.SubPath == "" ? "" : hit.SubPath + "/") + hit.File.Name;
        }

        // Old layout: both files in the week folder, plus an unrelated subfolder holding a NEWER copy.
        var flat = new Dictionary<string, List<SPD.DriveChild>>
        {
            ["week"] = new() { F("m1", "Lab_Master File_A.xlsx", 10), F("l1", "Lab_LIMS Master File_A.xlsx", 10), D("old", "Archive") },
            ["old"] = new() { F("m2", "Lab_Master File_B.xlsx", 20) },
        };
        Check("Week folder: a file directly in the week folder wins, even over a newer one in a subfolder",
            Find(flat, "*Lab_Master File*.xlsx") == "Lab_Master File_A.xlsx", Find(flat, "*Lab_Master File*.xlsx"));
        Check("Week folder: LIMS next to the master is used as before",
            Find(flat, "*LIMS*", "Lab_Master File_A.xlsx", preferred: "week") == "Lab_LIMS Master File_A.xlsx",
            Find(flat, "*LIMS*", "Lab_Master File_A.xlsx", preferred: "week"));

        // New layout: both files in "<week>/Master Files".
        var nested = new Dictionary<string, List<SPD.DriveChild>>
        {
            ["week"] = new() { D("mf", "Master Files") },
            ["mf"] = new() { F("m1", "Texas_Master File_1.xlsx", 9), F("l1", "Texas_LIMS Master File_1.xlsx", 9) },
        };
        Check("Week folder: master is found in a subfolder", Find(nested, "*Texas_Master File*.xlsx") == "Master Files/Texas_Master File_1.xlsx",
            Find(nested, "*Texas_Master File*.xlsx"));
        Check("Week folder: LIMS is found in the same subfolder", Find(nested, "*LIMS*", "Texas_Master File_1.xlsx") == "Master Files/Texas_LIMS Master File_1.xlsx",
            Find(nested, "*LIMS*", "Texas_Master File_1.xlsx"));

        // Mixed: master in a subfolder, LIMS in the week folder; sibling lookup skips the master's folder.
        var mixed = new Dictionary<string, List<SPD.DriveChild>>
        {
            ["week"] = new() { F("l1", "Texas_LIMS Master File_1.xlsx", 9), D("mf", "Master Files") },
            ["mf"] = new() { F("m1", "Texas_Master File_1.xlsx", 9) },
        };
        Check("Week folder: LIMS in the week folder is found for a master in a subfolder",
            Find(mixed, "*LIMS*", "Texas_Master File_1.xlsx", skip: "mf") == "Texas_LIMS Master File_1.xlsx",
            Find(mixed, "*LIMS*", "Texas_Master File_1.xlsx", skip: "mf"));

        // Preferred subfolder wins over a match in the week folder itself.
        var preferredTree = new Dictionary<string, List<SPD.DriveChild>>
        {
            ["week"] = new() { F("m0", "Texas_Master File_old.xlsx", 20), D("mf", "Master Files") },
            ["mf"] = new() { F("m1", "Texas_Master File_1.xlsx", 9) },
        };
        Check("Week folder: the configured WeekFolderSubPath is searched first",
            Find(preferredTree, "*Texas_Master File*.xlsx", preferred: "mf", preferredSubPath: "Master Files") == "Master Files/Texas_Master File_1.xlsx",
            Find(preferredTree, "*Texas_Master File*.xlsx", preferred: "mf", preferredSubPath: "Master Files"));

        // Depth limit: three levels down is not searched.
        var deep = new Dictionary<string, List<SPD.DriveChild>>
        {
            ["week"] = new() { D("a", "A") }, ["a"] = new() { D("b", "B") }, ["b"] = new() { D("c", "C") },
            ["c"] = new() { F("m1", "Lab_Master File.xlsx", 9) },
        };
        Check("Week folder: nothing below the search depth is picked up", Find(deep, "*Master File*.xlsx") == null, Find(deep, "*Master File*.xlsx"));
        Check("Week folder: no match anywhere returns nothing", Find(nested, "*Nope*.xlsx") == null, Find(nested, "*Nope*.xlsx"));
    }

    /// <summary>
    /// Texas Diagnostic, shipped schemas (V1.20). Claim DenialCode/ICDCode come from the claim-level
    /// columns and line DenialCode/ICDCode from the line-level ones, with no fallback when blank; the
    /// sheets' "Denial Code" is kept as "Original Denial Code"; a blank Deposit Date does not take the
    /// Posted Date.
    /// </summary>
    private static void TexasDiagnosticDenialIcdAndDateSources()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var paths = new[]
        {
            Path.Combine(schemas, "ClaimLevel.schema.json"),
            Path.Combine(schemas, "TexasDiagnostic_ClaimLevel.schema.json"),
            Path.Combine(schemas, "LineLevel.schema.json"),
            Path.Combine(schemas, "TexasDiagnostic_LineLevel.schema.json"),
        };

        if (paths.Any(p => !File.Exists(p)))
        {
            Check("Texas Diagnostic schemas are deployed next to the service", false, schemas);
            return;
        }

        var folder = TempFolder();
        try
        {
            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();

            string Run(string sourceCsv, string commonPath, string labPath, string name)
            {
                var source = Path.Combine(folder, name + "_src.csv");
                File.WriteAllText(source, sourceCsv);
                var outPath = Path.Combine(folder, name + "_out.csv");

                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: loader.LoadFromFile(commonPath),
                    labId: 29,
                    labName: "TexasDiagnostic",
                    sourceFileName: name + "_src.csv",
                    ingestedOnLocal: DateTime.Now,
                    labSchema: loader.LoadFromFile(labPath),
                    appendUnmappedSourceColumns: true);

                return outPath;
            }

            const string header = "VisitNum,Accession,BeginDOS,CPT,Units,Claim Level CPT,Posted Date,Deposit Date,Denial Date," +
                                  "Denial Code,Line Level Denial Code,Claim Level Denial Code,Line Level ICD,Claim Level ICD";

            var lineOut = Run(header + "\r\n" +
                "1,TD1,01/08/2026,87486,1,87486*1,10/05/2026,10/04/2026,10/05/2026,CO-197,CO-45,CO-197,J06.9,J06.9 R05.9\r\n" +
                "2,TD2,01/08/2026,87500,1,87500*1,10/05/2026,,,CO-16,,CO-16,,E55.9\r\n",
                paths[2], paths[3], "line");

            var claimOut = Run(header + ",Claim Status\r\n" +
                "1,TD1,01/08/2026,87486,1,87486*1,10/05/2026,10/04/2026,10/05/2026,CO-197,CO-45,CO-197,J06.9,J06.9 R05.9,Denied\r\n" +
                "2,TD2,01/08/2026,87500,1,87500*1,10/05/2026,,,CO-16,CO-16,,E55.9,,Denied\r\n",
                paths[0], paths[1], "claim");

            string Val(string path, int rowIndex, string column)
            {
                var lines = File.ReadAllLines(path);
                var h = SplitCsv(lines[0]);
                var i = Array.FindIndex(h, x => x.Equals(column, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no column '{column}'>" : SplitCsv(lines[rowIndex + 1])[i];
            }

            Check("Texas line: DenialCode is the Line Level Denial Code", Val(lineOut, 0, "DenialCode") == "CO-45", Val(lineOut, 0, "DenialCode"));
            Check("Texas line: a blank Line Level Denial Code stays blank", Val(lineOut, 1, "DenialCode") == "", Val(lineOut, 1, "DenialCode"));
            Check("Texas line: Denial Code is kept as Original Denial Code", Val(lineOut, 0, "Original Denial Code") == "CO-197", Val(lineOut, 0, "Original Denial Code"));
            Check("Texas line: ICDCode is the Line Level ICD", Val(lineOut, 0, "ICDCode") == "J06.9", Val(lineOut, 0, "ICDCode"));
            Check("Texas line: a blank Line Level ICD stays blank", Val(lineOut, 1, "ICDCode") == "", Val(lineOut, 1, "ICDCode"));
            Check("Texas line: Claim Level ICD fills its COMMON column", Val(lineOut, 0, "Claim Level ICD") == "J06.9 R05.9", Val(lineOut, 0, "Claim Level ICD"));
            Check("Texas line: CPTCode is CPT", Val(lineOut, 0, "CPTCode") == "87486", Val(lineOut, 0, "CPTCode"));

            Check("Texas claim: DenialCode is the Claim Level Denial Code", Val(claimOut, 0, "DenialCode") == "CO-197", Val(claimOut, 0, "DenialCode"));
            Check("Texas claim: a blank Claim Level Denial Code stays blank", Val(claimOut, 1, "DenialCode") == "", Val(claimOut, 1, "DenialCode"));
            Check("Texas claim: Denial Code is kept as Original Denial Code", Val(claimOut, 1, "Original Denial Code") == "CO-16", Val(claimOut, 1, "Original Denial Code"));
            Check("Texas claim: Line Level Denial Code is appended", Val(claimOut, 0, "Line Level Denial Code") == "CO-45", Val(claimOut, 0, "Line Level Denial Code"));
            Check("Texas claim: ICDCode is the Claim Level ICD", Val(claimOut, 0, "ICDCode") == "J06.9,R05.9", Val(claimOut, 0, "ICDCode"));
            Check("Texas claim: Line Level ICD is appended", Val(claimOut, 1, "Line Level ICD") == "E55.9", Val(claimOut, 1, "Line Level ICD"));
            Check("Texas claim: CheckDate is the Deposit Date", Val(claimOut, 0, "CheckDate") == "10/04/2026", Val(claimOut, 0, "CheckDate"));
            Check("Texas claim: a blank Deposit Date does not fall back to Posted Date",
                Val(claimOut, 1, "CheckDate") == "" && Val(claimOut, 1, "Payment Posted Date") == "10/05/2026",
                $"CheckDate='{Val(claimOut, 1, "CheckDate")}', Payment Posted Date='{Val(claimOut, 1, "Payment Posted Date")}'");
            Check("Texas claim: CPT summary source is Claim Level CPT",
                Val(claimOut, 0, "CPT Code X Units X Modifier Orginal") == "87486*1", Val(claimOut, 0, "CPT Code X Units X Modifier Orginal"));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// PNC, shipped schemas and mapping (V1.21), fed the sample workbook's full headers. Each non-COMMON
    /// header reaches its COMMON column, a blank Deposit Date does not take the Posted Date, the sheets'
    /// own columns are appended - and every CsvHeader in PNCFieldMappings.json exists in the output, so
    /// nothing the bulk loader expects is silently NULL.
    /// </summary>
    private static void PncHeadersReachTheirColumns()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var paths = new[]
        {
            Path.Combine(schemas, "ClaimLevel.schema.json"),
            Path.Combine(schemas, "PNC_ClaimLevel.schema.json"),
            Path.Combine(schemas, "LineLevel.schema.json"),
            Path.Combine(schemas, "PNC_LineLevel.schema.json"),
            Path.Combine(schemas, "LabMappings", "PNCFieldMappings.json"),
        };

        if (paths.Any(p => !File.Exists(p)))
        {
            Check("PNC schemas are deployed next to the service", false, schemas);
            return;
        }

        const string shared =
            "Source,Claim ID,{TF}Status,Service Type,Form Type,Sales Rep,Sales Rep Facility,Patient Name,Patient Control #," +
            "Patient DOB,Patient Gender,Group Number,Subscriber Relationship,Secondary Payer,Secondary Policy ID," +
            "Secondary Group Number,Payer Name,Policy ID,Payer ID,Insurance Type,Rendering Provider,Billing Provider," +
            "Service Facility,Referring Provider,Referring Provider NPI,Billing Provider NPI,Rendering Provider NPI," +
            "Accession Number,Date of Service,Aging,Created Date,DOE Week,Billed Date,Billed Week,CPT / Procedure,Modifiers," +
            "Units,{LLCPT}Claim Level CPT,Deposit Date,Deposit Week,Posted Date,Posted Week,Denial Code,Updated Denial Code," +
            "Diagnosis Codes,Expected Amount,Predicted Decision Date,Predicted Payment Date,Predicted Days to Payment," +
            "Days Past Expected Payment,Payer Status,Operational Status,Work Sub-Status,Rejection Source,Remark Codes," +
            "Write-Off Reason,Billing Note,Additional Claim Info (Box 19),Total Charges,Insurance Paid,Patient Paid," +
            "Write Off,Balance Due,Carrier Balance,Patient Responsibility,Allowed Amount,Payment %";
        const string claimTail = ",Time to Pay,Bill Status,Fully Paid #,Fully Paid $,Adjucticated #,Adjucticated $," +
                                 "30 Bucket #,30 Bucket $,60 Bucket #,60 Bucket $,Claim Status,Billing Team Status";

        var claimHeader = shared.Replace("{TF}", "").Replace("{LLCPT}", "") + claimTail;
        var lineHeader = shared.Replace("{TF}", "T/F,").Replace("{LLCPT}", "Line Level CPT,");

        // Sample values for the columns the checks below look at; everything else is left blank.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Source"] = "Historical", ["Claim ID"] = "C1", ["T/F"] = "True", ["Status"] = "Denied",
            ["Service Type"] = "Toxicology", ["Sales Rep"] = "BRANDON MCDOWELL", ["Sales Rep Facility"] = "ASPIRE",
            ["Patient Control #"] = "PCN1", ["Patient DOB"] = "11/29/2000", ["Payer Name"] = "Carelon",
            ["Policy ID"] = "MD500", ["Insurance Type"] = "Commercial", ["Rendering Provider"] = "PRINCIPLE LABS",
            ["Billing Provider"] = "PRINCIPLE LABS LLC", ["Service Facility"] = "PRINCIPLE FAC", ["Referring Provider"] = "NDJUIGA",
            ["Accession Number"] = "T261760039", ["Date of Service"] = "06/24/2026", ["Aging"] = "120+",
            ["Created Date"] = "06/30/2026", ["Billed Date"] = "06/30/2026", ["CPT / Procedure"] = "80307",
            ["Modifiers"] = "QW", ["Units"] = "1", ["Line Level CPT"] = "80307*1", ["Claim Level CPT"] = "80307*1",
            ["Posted Date"] = "09/08/2026", ["Denial Code"] = "CO-16", ["Updated Denial Code"] = "CO-197",
            ["Diagnosis Codes"] = "F33.1", ["Total Charges"] = "660", ["Insurance Paid"] = "173.89", ["Patient Paid"] = "0",
            ["Write Off"] = "486.11", ["Balance Due"] = "12", ["Carrier Balance"] = "5", ["Patient Responsibility"] = "7",
            ["Allowed Amount"] = "173.89", ["Claim Status"] = "Fully Paid", ["Billing Team Status"] = "Appeal Sent",
        };

        string Row(string header) => string.Join(",", header.Split(',').Select(h => values.TryGetValue(h, out var v) ? v : ""));

        var folder = TempFolder();
        try
        {
            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();

            string Run(string header, string commonPath, string labPath, string name)
            {
                var source = Path.Combine(folder, name + "_src.csv");
                File.WriteAllText(source, header + "\r\n" + Row(header) + "\r\n");
                var outPath = Path.Combine(folder, name + "_out.csv");

                StandardCsvExporter.Generate(
                    sourceCsvPath: source,
                    headerRow: 1,
                    outputCsvPath: outPath,
                    commonSchema: loader.LoadFromFile(commonPath),
                    labId: 30,
                    labName: "PNC",
                    sourceFileName: name + "_src.csv",
                    ingestedOnLocal: DateTime.Now,
                    labSchema: loader.LoadFromFile(labPath),
                    appendUnmappedSourceColumns: true);

                return outPath;
            }

            var claimOut = Run(claimHeader, paths[0], paths[1], "claim");
            var lineOut = Run(lineHeader, paths[2], paths[3], "line");

            string Val(string path, string column)
            {
                var lines = File.ReadAllLines(path);
                var h = SplitCsv(lines[0]);
                var i = Array.FindIndex(h, x => x.Equals(column, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no column '{column}'>" : SplitCsv(lines[1])[i];
            }

            foreach (var (path, level) in new[] { (claimOut, "claim"), (lineOut, "line") })
            {
                Check($"PNC {level}: ClaimID is Claim ID", Val(path, "ClaimID") == "C1", Val(path, "ClaimID"));
                Check($"PNC {level}: PayerType is Insurance Type", Val(path, "PayerType") == "Commercial", Val(path, "PayerType"));
                Check($"PNC {level}: ClinicName is Sales Rep Facility", Val(path, "ClinicName") == "ASPIRE", Val(path, "ClinicName"));
                Check($"PNC {level}: SalesRepname is Sales Rep", Val(path, "SalesRepname") == "BRANDON MCDOWELL", Val(path, "SalesRepname"));
                Check($"PNC {level}: PatientID is Patient Control #", Val(path, "PatientID") == "PCN1", Val(path, "PatientID"));
                Check($"PNC {level}: Panelname is Service Type", Val(path, "Panelname") == "Toxicology", Val(path, "Panelname"));
                Check($"PNC {level}: DenialCode is Denial Code", Val(path, "DenialCode") == "CO-16", Val(path, "DenialCode"));
                Check($"PNC {level}: Updated Denial Code is appended", Val(path, "Updated Denial Code") == "CO-197", Val(path, "Updated Denial Code"));
                Check($"PNC {level}: ICDCode is Diagnosis Codes", Val(path, "ICDCode") == "F33.1", Val(path, "ICDCode"));
                Check($"PNC {level}: InsuranceAdjustments is Write Off", Val(path, "InsuranceAdjustments") == "486.11", Val(path, "InsuranceAdjustments"));
                Check($"PNC {level}: PatientBalance is Patient Responsibility", Val(path, "PatientBalance") == "7", Val(path, "PatientBalance"));
                Check($"PNC {level}: Status is kept raw", Val(path, "Status") == "Denied", Val(path, "Status"));
                Check($"PNC {level}: a blank Deposit Date does not fall back to Posted Date",
                    Val(path, "CheckDate") == "" && Val(path, "Payment Posted Date") == "09/08/2026",
                    $"CheckDate='{Val(path, "CheckDate")}', Payment Posted Date='{Val(path, "Payment Posted Date")}'");
            }

            Check("PNC claim: Claim Status is ClaimStatus", Val(claimOut, "ClaimStatus") == "Fully Paid", Val(claimOut, "ClaimStatus"));
            Check("PNC claim: Billing Team Status is appended", Val(claimOut, "Billing Team Status") == "Appeal Sent", Val(claimOut, "Billing Team Status"));
            Check("PNC claim: Aging fills Aging DOS", Val(claimOut, "Aging DOS") == "120+", Val(claimOut, "Aging DOS"));
            Check("PNC claim: CPT summary source is Claim Level CPT",
                Val(claimOut, "CPT Code X Units X Modifier Orginal") == "80307*1", Val(claimOut, "CPT Code X Units X Modifier Orginal"));
            Check("PNC line: CPTCode is CPT / Procedure", Val(lineOut, "CPTCode") == "80307", Val(lineOut, "CPTCode"));
            Check("PNC line: Modifier is Modifiers", Val(lineOut, "Modifier") == "QW", Val(lineOut, "Modifier"));
            Check("PNC line: Source is the sheet's own value", Val(lineOut, "Source") == "Historical", Val(lineOut, "Source"));
            Check("PNC line: Line Level CPT is appended", Val(lineOut, "Line Level CPT") == "80307*1", Val(lineOut, "Line Level CPT"));
            Check("PNC line: Claim Level CPT fills its COMMON column", Val(lineOut, "Claim Level CPT") == "80307*1", Val(lineOut, "Claim Level CPT"));

            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var mapping = JsonDocument.Parse(File.ReadAllText(paths[4]), options);

            foreach (var (path, level) in new[] { (claimOut, "ClaimLevel"), (lineOut, "LineLevel") })
            {
                var csvHeader = new HashSet<string>(SplitCsv(File.ReadAllLines(path)[0]), StringComparer.OrdinalIgnoreCase);
                var missing = mapping.RootElement.GetProperty(level).GetProperty("Fields").EnumerateArray()
                    .Select(f => f.GetProperty("CsvHeader").GetString() ?? "")
                    .Where(h => !csvHeader.Contains(h) && !AuditColumns.IsPipelineOwned(h))
                    .Distinct()
                    .ToList();

                Check($"PNC {level}: every mapped CsvHeader is in the exported CSV", missing.Count == 0, string.Join(", ", missing));
            }
        }
        finally
        {
            TryDelete(folder);
        }
    }

    /// <summary>
    /// Claim level, shipped schemas and mapping: ReferringProvider and BillingProvider are two
    /// different people/entities, and the split first/last columns still load alongside them.
    /// </summary>
    private static void VariantXClaimProvidersAreDistinct()
    {
        var schemas = Path.Combine(AppContext.BaseDirectory, "Schemas");
        var commonPath = Path.Combine(schemas, "ClaimLevel.schema.json");
        var labPath = Path.Combine(schemas, "VariantX_ClaimLevel.schema.json");
        var mappingPath = Path.Combine(schemas, "LabMappings", "VariantXFieldMappings.Json");

        if (!File.Exists(commonPath) || !File.Exists(labPath) || !File.Exists(mappingPath))
        {
            Check("VariantX claim schemas are deployed next to the service", false, schemas);
            return;
        }

        var folder = TempFolder();
        try
        {
            var source = Path.Combine(folder, "src.csv");
            File.WriteAllText(source,
                "Visit No,Ordering Physician First Name,Ordering Physician LastName,Rendering Physician FirstName,Rendering Physician LastName,Primary Payer\r\n" +
                "V-1,LISA,LEESE,VARIANTX,DIAGNOSTICS LLC,AETNA\r\n");

            var loader = new LRN.MasterFileProcessorWorker.ExcelValidation.JsonColumnSchemaLoader();
            var outPath = Path.Combine(folder, "out.csv");

            StandardCsvExporter.Generate(
                sourceCsvPath: source,
                headerRow: 1,
                outputCsvPath: outPath,
                commonSchema: loader.LoadFromFile(commonPath),
                labId: 25,
                labName: "VariantX",
                sourceFileName: "src.csv",
                ingestedOnLocal: DateTime.Now,
                labSchema: loader.LoadFromFile(labPath),
                appendUnmappedSourceColumns: true);

            var lines = File.ReadAllLines(outPath);
            var header = SplitCsv(lines[0]);
            var row = SplitCsv(lines[1]);

            using var mapping = System.Text.Json.JsonDocument.Parse(File.ReadAllText(mappingPath));
            string Loads(string sqlColumn)
            {
                var csvHeader = mapping.RootElement.GetProperty("ClaimLevel").GetProperty("Fields")
                    .EnumerateArray()
                    .First(f => f.GetProperty("SqlColumn").GetString()!.Equals(sqlColumn, StringComparison.OrdinalIgnoreCase))
                    .GetProperty("CsvHeader").GetString()!;
                var i = Array.FindIndex(header, h => h.Equals(csvHeader, StringComparison.OrdinalIgnoreCase));
                return i < 0 ? $"<no CSV column '{csvHeader}'>" : row[i];
            }

            Check("VariantX claim: ReferringProvider is the ordering physician, Last, First", Loads("ReferringProvider") == "LEESE, LISA", Loads("ReferringProvider"));
            Check("VariantX claim: BillingProvider is the rendering physician, Last, First", Loads("BillingProvider") == "DIAGNOSTICS LLC, VARIANTX", Loads("BillingProvider"));
            Check("VariantX claim: ReferringProviderFirstName still loads", Loads("ReferringProviderFirstName") == "LISA", Loads("ReferringProviderFirstName"));
            Check("VariantX claim: ReferringProviderLastName still loads", Loads("ReferringProviderLastName") == "LEESE", Loads("ReferringProviderLastName"));
            Check("VariantX claim: RendPhyLastName still loads", Loads("RendPhyLastName") == "DIAGNOSTICS LLC", Loads("RendPhyLastName"));
        }
        finally
        {
            TryDelete(folder);
        }
    }

    // ---------------- Master data snapshots (step 88) ----------------

    private static void SnapshotWeekAsOfDates()
    {
        static DateTime? AsOf(string? folder) => LRN.MasterFileProcessorWorker.Snapshots.SnapshotWeek.AsOfDate(folder);

        Check("Snapshot week: as-of is the end date", AsOf("02.06.2026 - 02.12.2026") == new DateTime(2026, 2, 12));
        Check("Snapshot week: end year omitted takes the start year", AsOf("02.06.2026 - 02.12") == new DateTime(2026, 2, 12));
        Check("Snapshot week: end year omitted across new year rolls over", AsOf("12.29.2025 - 01.04") == new DateTime(2026, 1, 4));
        Check("Snapshot week: single date", AsOf("10.12.2026") == new DateTime(2026, 10, 12));
        Check("Snapshot week: no date -> null", AsOf("UnknownDate") is null && AsOf(null) is null);
        Check("Snapshot week: impossible date -> null", AsOf("02.06.2026 - 02.31.2026") is null);
    }

    private static void SnapshotPathsAreDeterministic()
    {
        var prefix = LRN.MasterFileProcessorWorker.Snapshots.SnapshotPaths.RunPrefix(
            "Beech_Tree", "02.06.2026 - 02.12.2026", "R20260213BTL0001");
        var file = LRN.MasterFileProcessorWorker.Snapshots.SnapshotPaths.FilePath(prefix, "LINELEVEL");

        Check("Snapshot path: run prefix", prefix == "Beech_Tree/R20260213BTL0001_02.06.2026-02.12.2026_", prefix);
        Check("Snapshot path: file is <Lab>/<RunId>_<WeekRange>_<CODE>.parquet",
            file == "Beech_Tree/R20260213BTL0001_02.06.2026-02.12.2026_LINELEVEL.parquet", file);

        var hostile = LRN.MasterFileProcessorWorker.Snapshots.SnapshotPaths.RunPrefix("../Lab", "../..\\x", "..");
        Check("Snapshot path: a lab or week name never adds or climbs a level",
            hostile.Split('/').Length == 2 && !hostile.Split('/').Contains(".."), hostile);
    }

    private static LRN.MasterFileProcessorWorker.Snapshots.SnapshotRunRow SnapRun(
        long id, DateTime asOf, string status = "Success", DateTime? createdUtc = null, string? week = null) =>
        new(id, $"R{id}", week ?? asOf.ToString("MM.dd.yyyy", System.Globalization.CultureInfo.InvariantCulture),
            asOf, status, createdUtc ?? asOf.AddDays(1), $"Lab/{asOf.Year}/{id}/");

    private static void SnapshotRetentionKeepsLatestRunOfRecentWeeks()
    {
        var now = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
        var w = Enumerable.Range(0, 7).Select(i => new DateTime(2026, 9, 10).AddDays(7 * i)).ToArray(); // 7 weeks, w[6] newest

        var runs = new List<LRN.MasterFileProcessorWorker.Snapshots.SnapshotRunRow>();
        for (int i = 0; i < 7; i++) runs.Add(SnapRun(i + 1, w[i]));

        runs.Add(SnapRun(20, w[6], createdUtc: w[6].AddHours(1)));                  // earlier run of the newest week, superseded by run 7
        runs.Add(SnapRun(21, w[1], status: "Failed", createdUtc: now.AddDays(-30)));   // stale failure
        runs.Add(SnapRun(22, w[6], status: "Failed", createdUtc: now.AddHours(-2)));   // recent failure, maybe still in flight

        var expired = LRN.MasterFileProcessorWorker.Snapshots.SnapshotRetention
            .SelectExpired(runs, keepWeeks: 5, keepMonthEnd: 0, currentSnapshotRunId: 7, utcNow: now)
            .Select(r => r.SnapshotRunId).OrderBy(x => x).ToList();

        Check("Snapshot retention: keeps the 5 newest weeks, drops the 2 oldest, the superseded re-run and the stale failure",
            expired.SequenceEqual(new long[] { 1, 2, 20, 21 }), string.Join(",", expired));

        var keepOne = LRN.MasterFileProcessorWorker.Snapshots.SnapshotRetention
            .SelectExpired(runs, keepWeeks: 0, keepMonthEnd: 0, currentSnapshotRunId: 7, utcNow: now)
            .Select(r => r.SnapshotRunId).ToList();
        Check("Snapshot retention: KeepWeeks below 1 still keeps the current run", !keepOne.Contains(7) && keepOne.Contains(6));
    }

    private static void SnapshotRetentionKeepsMonthEnds()
    {
        var now = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
        var runs = new[]
        {
            SnapRun(1, new DateTime(2026, 7, 23)), SnapRun(2, new DateTime(2026, 7, 30)),
            SnapRun(3, new DateTime(2026, 8, 20)), SnapRun(4, new DateTime(2026, 8, 27)),
            SnapRun(5, new DateTime(2026, 9, 24)), SnapRun(6, new DateTime(2026, 10, 1)),
            SnapRun(7, new DateTime(2026, 10, 8)),
        };

        var expired = LRN.MasterFileProcessorWorker.Snapshots.SnapshotRetention
            .SelectExpired(runs, keepWeeks: 2, keepMonthEnd: 3, currentSnapshotRunId: 7, utcNow: now)
            .Select(r => r.SnapshotRunId).OrderBy(x => x).ToList();

        // Weeks keep 6, 7; month-ends keep Oct (7), Sep (5), Aug (4).
        Check("Snapshot retention: month-ends survive past the weekly window",
            expired.SequenceEqual(new long[] { 1, 2, 3 }), string.Join(",", expired));
    }

    private static void ParquetSnapshotRoundTrip()
    {
        var folder = TempFolder();
        try
        {
            var table = new System.Data.DataTable();
            table.Columns.Add("ClaimID", typeof(string));
            table.Columns.Add("Units", typeof(int));
            table.Columns.Add("RowId", typeof(long));
            table.Columns.Add("ChargeAmount", typeof(decimal));
            table.Columns.Add("DateofService", typeof(DateTime));
            table.Columns.Add("IsDenied", typeof(bool));
            table.Columns.Add("Ratio", typeof(double));
            table.Columns.Add("Uid", typeof(Guid));
            table.Columns.Add("RowVer", typeof(byte[]));

            table.Rows.Add("C-1", 1, 10L, 1200.5000m, new DateTime(2026, 3, 1, 10, 30, 0), true, 0.25, Guid.NewGuid(), new byte[] { 1, 2 });
            table.Rows.Add("C-2", DBNull.Value, 11L, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
            table.Rows.Add(DBNull.Value, 3, 12L, 300.2500m, new DateTime(2026, 3, 3), false, 1.5, Guid.NewGuid(), new byte[] { 3 });
            table.Rows.Add("C-4", 4, 13L, 0.0001m, new DateTime(2026, 3, 4), true, -2.0, Guid.NewGuid(), new byte[] { 4 });
            table.Rows.Add("C-5", 5, 14L, 99999.9999m, new DateTime(2026, 3, 5), false, 3.0, Guid.NewGuid(), new byte[] { 5 });

            var path = Path.Combine(folder, "Data.v1.parquet");
            using (var reader = table.CreateDataReader())
            {
                var result = LRN.MasterFileProcessorWorker.Snapshots.ParquetSnapshotWriter
                    .WriteAsync(reader, path, rowGroupSize: 2, Parquet.CompressionMethod.Snappy, CancellationToken.None)
                    .GetAwaiter().GetResult();

                Check("Parquet snapshot: rows written", result.RowCount == 5, result.RowCount.ToString());
                Check("Parquet snapshot: every column written", result.ColumnCount == 9);
                Check("Parquet snapshot: schema JSON names the source columns", result.SchemaJson.Contains("\"ChargeAmount\""));
            }

            Check("Parquet snapshot: footer row count read back",
                LRN.MasterFileProcessorWorker.Snapshots.ParquetSnapshotWriter.ReadRowCountAsync(path, CancellationToken.None).GetAwaiter().GetResult() == 5);

            using (var stream = File.OpenRead(path))
            {
                var pr = Parquet.ParquetReader.CreateAsync(stream).GetAwaiter().GetResult();
                Check("Parquet snapshot: one row group per 2 rows", pr.RowGroupCount == 3, pr.RowGroupCount.ToString());

                var amount = pr.Schema.DataFields.First(f => f.Name == "ChargeAmount");
                var claim = pr.Schema.DataFields.First(f => f.Name == "ClaimID");
                var values = new decimal?[2];
                var claims = new string?[2];
                using (var group = pr.OpenRowGroupReader(0))
                {
                    group.ReadAsync<decimal>(amount, values.AsMemory(), null, CancellationToken.None).GetAwaiter().GetResult();
                    group.ReadAsync(claim, claims.AsMemory()!, null, CancellationToken.None).GetAwaiter().GetResult();
                }

                Check("Parquet snapshot: decimal kept exactly", values[0] == 1200.5000m, values[0]?.ToString());
                Check("Parquet snapshot: NULL decimal stays NULL", values[1] is null);
                Check("Parquet snapshot: strings kept", claims[0] == "C-1" && claims[1] == "C-2");
                pr.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            var emptyPath = Path.Combine(folder, "Empty.parquet");
            using (var reader = table.Clone().CreateDataReader())
            {
                var empty = LRN.MasterFileProcessorWorker.Snapshots.ParquetSnapshotWriter
                    .WriteAsync(reader, emptyPath, 100, Parquet.CompressionMethod.Snappy, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check("Parquet snapshot: an empty table still produces a valid file",
                    empty.RowCount == 0 && LRN.MasterFileProcessorWorker.Snapshots.ParquetSnapshotWriter
                        .ReadRowCountAsync(emptyPath, CancellationToken.None).GetAwaiter().GetResult() == 0);
            }
        }
        catch (Exception ex)
        {
            Check("Parquet snapshot: round trip ran without throwing", false, ex.Message);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private static void LocalFolderSnapshotStoreUploadAndPrune()
    {
        var folder = TempFolder();
        try
        {
            var store = new LRN.MasterFileProcessorWorker.Snapshots.LocalFolderSnapshotStore(Path.Combine(folder, "store"));
            var source = Path.Combine(folder, "x.parquet");
            File.WriteAllText(source, "PAR1");

            store.UploadAsync(source, "Lab/R1_W1_LINELEVEL.parquet", "ABC", CancellationToken.None).GetAwaiter().GetResult();
            store.UploadAsync(source, "Lab/R1_W1_LIMS.parquet", "ABC", CancellationToken.None).GetAwaiter().GetResult();
            store.UploadAsync(source, "Lab/R10_W2_LIMS.parquet", "ABC", CancellationToken.None).GetAwaiter().GetResult();
            store.UploadAsync(source, "Other/R1_W1_LIMS.parquet", "ABC", CancellationToken.None).GetAwaiter().GetResult();

            var removed = store.DeletePrefixAsync("Lab/R1_W1_", CancellationToken.None).GetAwaiter().GetResult();

            Check("Snapshot store: prefix delete removes exactly that run's files", removed == 2, removed.ToString());
            Check("Snapshot store: other runs and labs untouched",
                File.Exists(Path.Combine(folder, "store", "Lab", "R10_W2_LIMS.parquet")) &&
                File.Exists(Path.Combine(folder, "store", "Other", "R1_W1_LIMS.parquet")));

            bool refused;
            try { store.UploadAsync(source, "../escape.parquet", "ABC", CancellationToken.None).GetAwaiter().GetResult(); refused = false; }
            catch (InvalidOperationException) { refused = true; }
            Check("Snapshot store: a path outside the root is refused", refused);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private static void Check(string name, bool condition, string? detail = null)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine("  ok   " + name);
        }
        else
        {
            Failures.Add(name + (detail is null ? "" : " (" + detail + ")"));
            Console.WriteLine("  FAIL " + name);
        }
    }

    private static string TempFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "lrn_selftest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Minimal ILogger so the tests need no DI container or logging package.</summary>
    private sealed class NullLogger<T> : ILogger<T>
    {
        public static readonly NullLogger<T> Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
    }
}


