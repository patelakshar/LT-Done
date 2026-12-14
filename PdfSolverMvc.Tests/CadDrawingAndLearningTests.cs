using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Controllers;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using Xunit.Abstractions;

namespace PdfSolverMvc.Tests;

public class CadDrawingAndLearningTests
{
    private readonly ITestOutputHelper _output;

    public CadDrawingAndLearningTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task CadDrawing_Page005_ExtractsCleanCompactMultiPanelWithoutFalseStrikes()
    {
        var path = @"C:\Users\Shivangi\LT2\LT2\PdfSolverMvc\UploadedPdfs\e09f861c914e4e47be2f8cdc23a73dbf_page_005.pdf";
        if (!File.Exists(path)) return;

        var debugOverlayPath = Path.Combine(Path.GetTempPath(), $"page_005_cad_debug_{Guid.NewGuid():N}.png");
        try
        {
            using var paddle = new PaddleLocalService(NullLogger<PaddleLocalService>.Instance);
            var res = await paddle.ExtractPageAsync(path, 0, debugOverlayPath);

            Assert.True(res.Success);
            Assert.Equal("PaddleOCR (CAD Multi-Panel)", res.ExtractionType);
            Assert.True(res.TableRows.Count >= 40, $"Expected >= 40 rows, got {res.TableRows.Count}");
            int maxCols = res.TableRows.Max(r => r.Count);
            Assert.InRange(maxCols, 18, 28);
            Assert.NotNull(res.MergedRanges);
            Assert.True(res.MergedRanges!.Count >= 5);

            // Verify TIE-001 load row keeps exact FX=0.90 (not 0.50), FY=0.90, FZ=1.20, MX=0.20, MY=0.20, MZ=0.30
            var tie1Row = res.TableRows.FirstOrDefault(r => r.Any(c => c.Contains("TIE-001", StringComparison.OrdinalIgnoreCase)));
            Assert.NotNull(tie1Row);
            var nonEmptyTie1 = tie1Row!.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            Assert.Contains("0.90", nonEmptyTie1);
            Assert.DoesNotContain("0.50", nonEmptyTie1);

            // Verify visual debug overlay PNG rendered cleanly
            Assert.NotNull(res.DebugOverlayFileName);
            Assert.True(File.Exists(debugOverlayPath));
            Assert.True(new FileInfo(debugOverlayPath).Length > 10_000);

            // Verify key engineering content extracted cleanly with zero false CAD line strikethroughs
            var allText = res.Text;
            var ulDump = string.Join("\n", res.TableRows.Take(24).Select((r, idx) => $"R{idx}: {string.Join(" | ", r.Where(c => !string.IsNullOrWhiteSpace(c)))}"));
            var bomDump = string.Join("\n", res.TableRows.Skip(30).Take(32).Select((r, idx) => $"R{idx + 30}: {string.Join(" | ", r)}"));
            Assert.True(allText.Contains("457x102"), $"457x102 missing.\nUPPER LEFT:\n{ulDump}\n\nBOM:\n{bomDump}");
            Assert.Contains("TIE-001", allText);
            Assert.Contains("229x102", allText);
            Assert.Contains("152x102", allText);
            Assert.Contains("305x102", allText);
            Assert.DoesNotContain("34 10 LIFTING LUG", allText);
            Assert.Contains("GENERAL NOTES", allText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("BILL OF MATERIAL", allText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("~~W~~", allText);
            Assert.DoesNotContain("~~ZPEC~~", allText);
            Assert.DoesNotContain("~~ZAMIL STEEL~~", allText);
            Assert.DoesNotContain("~~1500~~", allText);

            var upsPjbRow = res.TableRows.FirstOrDefault(r => r.Any(c => c.Contains("UPS PJB", StringComparison.OrdinalIgnoreCase)));
            Assert.NotNull(upsPjbRow);
            Assert.Contains(upsPjbRow!, c => c.Contains("SS316L", StringComparison.OrdinalIgnoreCase));
            _output.WriteLine($"CAD Multi-Panel OK: {res.TableRows.Count}x{maxCols}, Merges={res.MergedRanges.Count}, Headers={res.HeaderHierarchyPaths?.Count ?? 0}, Warnings={res.VerificationWarnings?.Count ?? 0}");
        }
        finally
        {
            if (File.Exists(debugOverlayPath)) File.Delete(debugOverlayPath);
        }
    }

    [Fact]
    public void CorrectionMemory_MergeCellsAndCenterAlignRules_AppliesRangesAndAlignment()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "TIE IN DETAILS", "", "", "(NOTE 27)", "ALLOWABLE", "LOADS", "", "", "", "" },
                    new() { "TIE IN NO.", "X-VALUE(G)", "Y-VALUE(G)", "Z-VALUE(G)", "FX", "FY", "FZ", "MX", "MY", "MZ" },
                    new() { "TIE-001", "12.291M", "11.588M", "101.479M", "0.90", "0.90", "1.20", "0.20", "0.20", "0.30" }
                }
            }
        };

        var rules = new List<CorrectionRule>
        {
            new() { Id = 1, RuleType = CorrectionRuleType.MergeCells, FindText = "ALLOWABLE", ReplaceWith = "join:2", Enabled = true },
            new() { Id = 2, RuleType = CorrectionRuleType.MergeAndCenterBlock, FindText = "TIE IN DETAILS", Enabled = true },
            new() { Id = 3, RuleType = CorrectionRuleType.MergeAndCenterBlock, FindText = "ALLOWABLE LOADS", Enabled = true },
            new() { Id = 4, RuleType = CorrectionRuleType.CenterAlignRow, FindText = "FX", Enabled = true },
            new() { Id = 5, RuleType = CorrectionRuleType.CenterAlignColumn, ColumnFilter = "TIE IN NO.", FindText = "TIE IN NO.", Enabled = true }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);
        Assert.True(hits >= 5);
        Assert.Equal("ALLOWABLE LOADS", pages[0].TableRows[0][4]);
        Assert.Equal(string.Empty, pages[0].TableRows[0][5]);
        Assert.Contains(1, pages[0].CenteredRows);
        Assert.Contains(0, pages[0].CenteredColumns);
        Assert.Contains(pages[0].MergedRanges, m => m.Row == 0 && m.Col == 0 && m.ColSpan == 3 && m.CenterAlign);
        Assert.Contains(pages[0].MergedRanges, m => m.Row == 0 && m.Col == 4 && m.ColSpan == 6 && m.CenterAlign);
    }

    [Fact]
    public async Task CorrectionMemory_SelfLearning_ExtractsTightPhraseAndAiComparisonRules()
    {
        var localPages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "ITEM NO.", "DESCRIPTION", "VALUE" },
                    new() { "14", "EVEL GAUGE", "12.291M" },
                    new() { "18", "18. CBT TO DIRECTLY TERMINATE MOTOR CABLE", "100" },
                    new() { "19", "POWER CABLE TRAY (305x102H)", "200" }
                }
            }
        };

        var aiPages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "ITEM NO.", "DESCRIPTION", "VALUE" },
                    new() { "14", "LEVEL GAUGE", "12.350M" },
                    new() { "18", "18. L&T TO DIRECTLY TERMINATE MOTOR CABLE", "100" },
                    new() { "19", "POWER CABLE TRAY (305Wx102H)", "200" }
                }
            }
        };

        var learnedFromAi = CorrectionMemoryService.ExtractLearnedRulesFromComparison(localPages, aiPages);
        Assert.Contains(learnedFromAi, r => r.FindText == "EVEL GAUGE" && r.ReplaceWith == "LEVEL GAUGE");
        Assert.Contains(learnedFromAi, r => r.FindText == "18. CBT" && r.ReplaceWith == "18. L&T");
        Assert.Contains(learnedFromAi, r => r.FindText == "(305x102H)" && r.ReplaceWith == "(305Wx102H)");
        Assert.DoesNotContain(learnedFromAi, r => r.FindText == "12.291M");

        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        await using var db = new AppDbContext(opts);
        await db.Database.OpenConnectionAsync();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        var memory = new CorrectionMemoryService(db);
        int saved = await memory.SaveLearnedRulesAsync(learnedFromAi);
        Assert.True(saved >= 3);

        var editedRule = await memory.LearnFromCellEditAsync(
            "DESCRIPTION",
            "DIFFERENTIAL PRESSURE TRANSMITEER",
            "DIFFERENTIAL PRESSURE TRANSMITTER");
        Assert.NotNull(editedRule);
        Assert.True(editedRule!.IsAutoLearned);
        Assert.Contains("TRANSMITEER", editedRule.FindText);
        Assert.Contains("TRANSMITTER", editedRule.ReplaceWith);
    }

    [Fact]
    public void ExportService_ExcelEmitsMergeCellsAndCenterStyles_AndMarkdownRendersHtml()
    {
        var doc = new PdfDocumentRecord { OriginalFileName = "ga_drawing.pdf" };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "TIE IN DETAILS", "", "", "NOTES" },
                    new() { "TIE-001", "12.291M", "11.588M", "~~OBSOLETE NOTE~~" }
                },
                MergedRanges = new List<MergedCellRange>
                {
                    new(0, 0, 1, 3, CenterAlign: true)
                },
                CenteredColumns = new List<int> { 0 }
            }
        };

        var exportSvc = new ExportService();
        var xlsxBytes = exportSvc.ExportToExcel(doc, pages);
        using (var ms = new MemoryStream(xlsxBytes))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open(), Encoding.UTF8);
            var sheetXml = sheetReader.ReadToEnd();
            Assert.Contains("<mergeCells count=\"1\">", sheetXml);
            Assert.Contains("<mergeCell ref=\"A1:C1\"/>", sheetXml);

            using var stylesReader = new StreamReader(zip.GetEntry("xl/styles.xml")!.Open(), Encoding.UTF8);
            var stylesXml = stylesReader.ReadToEnd();
            Assert.Contains("horizontal=\"center\"", stylesXml);
        }

        var rawMd = exportSvc.RenderMarkdownDocument(doc, pages);
        var renderedHtml = ExportService.RenderMarkdownToHtml(rawMd);
        Assert.Contains("<h2", renderedHtml);
        Assert.Contains("<table", renderedHtml);
        Assert.Contains("<del class=\"strike-text\">OBSOLETE NOTE</del>", renderedHtml);
    }

    [Fact]
    public void PopplerAuditService_FindPdfToTextBinary_FindsExecutableOnPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"poppler_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var exePath = Path.Combine(tempDir, "pdftotext.exe");
            File.WriteAllText(exePath, string.Empty);

            var found = PopplerAuditService.FindPdfToTextBinary($@"C:\NonExistentDir;{tempDir}");
            Assert.Equal(exePath, found);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractionProgressTracker_CreateJob_PurgesExpiredCompletedJobs()
    {
        var tracker = new ExtractionProgressTracker();
        var oldJobId = tracker.CreateJob("old.pdf", 2, "job_old");
        tracker.CompleteJob(oldJobId, "/Pdf/Details/1");
        tracker.GetProgress(oldJobId)!.CompletedAtUtc = DateTime.UtcNow.AddHours(-2);

        var recentJobId = tracker.CreateJob("recent.pdf", 3, "job_recent");
        tracker.CompleteJob(recentJobId, "/Pdf/Details/2");

        tracker.CreateJob("active.pdf", 1, "job_active");

        Assert.Null(tracker.GetProgress(oldJobId));
        Assert.NotNull(tracker.GetProgress(recentJobId));
        Assert.NotNull(tracker.GetProgress("job_active"));
    }

    [Fact]
    public void GeminiService_DeserializeGeminiPayload_EscapesInvalidUnicodeEscapes()
    {
        const string brokenJson = """{"rows":[["Path","C:\users\demo\sheet.pdf"],["OK","\u00B0C"]],"summary":"test"}""";
        var payload = GeminiService.DeserializeGeminiPayload(brokenJson);

        Assert.NotNull(payload?.Rows);
        Assert.Equal(2, payload!.Rows!.Count);
        Assert.Equal(@"C:\users\demo\sheet.pdf", payload.Rows[0][1]);
        Assert.Equal("°C", payload.Rows[1][1]);
    }

    [Fact]
    public async Task PdfController_EditCell_MergeAndCenterRight_PreservesEditedNewText()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "COL1", "COL2", "COL3" },
                    new() { "OLD_TITLE", "OLD_RIGHT", "KEEP" }
                }
            }
        };

        var doc = new PdfDocumentRecord
        {
            OriginalFileName = "edit_test.pdf",
            StoredFileName = "edit_test.pdf",
            PageCount = 1,
            ExtractionMethod = "DirectText",
            Status = "Processed",
            RawExtractedText = "COL1 | COL2 | COL3",
            PageTextsJson = JsonSerializer.Serialize(pages)
        };
        db.PdfDocuments.Add(doc);
        await db.SaveChangesAsync();

        var controller = new PdfController(
            db,
            new StubExtractionService(),
            new DummyWebHostEnvironment(),
            new ConfigurationBuilder().Build(),
            new ExtractionProgressTracker(),
            new ExcelExportService(),
            correctionMemory: new CorrectionMemoryService(db));
        controller.TempData = new TempDataDictionary(new DefaultHttpContext(), new DummyTempDataProvider());

        await controller.EditCellAndLearn(
            docId: doc.Id,
            pageNumber: 1,
            rowIndex: 1,
            colIndex: 0,
            newText: "ALLOWABLE LOADS",
            quickAction: "merge_center_right",
            mergeCount: 2,
            learnRule: false);

        var savedDoc = await db.PdfDocuments.FirstAsync(d => d.Id == doc.Id);
        var savedPages = JsonSerializer.Deserialize<List<PdfPageContent>>(savedDoc.PageTextsJson)!;
        Assert.Equal("ALLOWABLE LOADS", savedPages[0].TableRows[1][0]);
        Assert.Equal(string.Empty, savedPages[0].TableRows[1][1]);
        Assert.Equal("KEEP", savedPages[0].TableRows[1][2]);
        Assert.Contains(savedPages[0].MergedRanges, m => m.Row == 1 && m.Col == 0 && m.ColSpan == 2 && m.CenterAlign);
        Assert.True(savedPages[0].WordCount >= 6);
    }

    [Fact]
    public void PaddleVlLocalService_ParseStructuredOutput_ParsesHtmlNestedHeadersAndMerges()
    {
        const string html = """
            <table>
              <tr><th rowspan="2">NOZZLE</th><th colspan="6">ALLOWABLE LOADS</th></tr>
              <tr><th colspan="3">FORCES(KN)</th><th colspan="3">MOMENTS(KNm)</th></tr>
              <tr><td>N1</td><td>0.90</td><td>0.90</td><td>1.20</td><td>0.20</td><td>0.20</td><td>0.30</td></tr>
            </table>
            """;

        var (rows, merges, aligned) = PaddleVlLocalService.ParseStructuredOutput(html);

        Assert.Equal(3, rows.Count);
        Assert.Equal(7, rows[0].Count);
        Assert.Equal("NOZZLE", rows[0][0]);
        Assert.Equal("ALLOWABLE LOADS", rows[0][1]);
        Assert.Equal("FORCES(KN)", rows[1][1]);
        Assert.Equal("MOMENTS(KNm)", rows[1][4]);
        Assert.Equal(new[] { "N1", "0.90", "0.90", "1.20", "0.20", "0.20", "0.30" }, rows[2]);
        Assert.Contains(merges, m => m.Row == 0 && m.Col == 0 && m.RowSpan == 2 && m.ColSpan == 1);
        Assert.Contains(merges, m => m.Row == 0 && m.Col == 1 && m.RowSpan == 1 && m.ColSpan == 6 && m.CenterAlign);
        Assert.Contains(merges, m => m.Row == 1 && m.Col == 1 && m.ColSpan == 3);
        Assert.Contains("0.90 | 0.90 | 1.20", aligned);
    }

    [Fact]
    public void PaddleVlLocalService_ParseStructuredOutput_ParsesMarkdownPipeTable()
    {
        const string md = """
            ```markdown
            | ITEM | MESC | DN 15 | DN 25 |
            | :--- | :--- | :---: | :---: |
            | PIPE | 74011 | 10S | 10S |
            ```
            """;

        var (rows, _, aligned) = PaddleVlLocalService.ParseStructuredOutput(md);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "ITEM", "MESC", "DN 15", "DN 25" }, rows[0]);
        Assert.Equal(new[] { "PIPE", "74011", "10S", "10S" }, rows[1]);
        Assert.Contains("PIPE | 74011 | 10S | 10S", aligned);
    }

    [Fact]
    public void PaddleVlLocalService_ResolveGgufArtifactsAndCli_FindsModelsAndExecutable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"paddlevl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var modelFile = Path.Combine(tempDir, "PaddleOCR-VL-1.8-GGUF.gguf");
            var mmprojFile = Path.Combine(tempDir, "PaddleOCR-VL-1.8-GGUF-mmproj.gguf");
            var cliFile = Path.Combine(tempDir, OperatingSystem.IsWindows() ? "llama-mtmd-cli.exe" : "llama-mtmd-cli");
            var srvFile = Path.Combine(tempDir, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
            File.WriteAllText(modelFile, string.Empty);
            File.WriteAllText(mmprojFile, string.Empty);
            File.WriteAllText(cliFile, string.Empty);
            File.WriteAllText(srvFile, string.Empty);

            var (resolvedModel, resolvedMmproj) = PaddleVlLocalService.ResolveGgufArtifacts(tempDir);
            var resolvedCli = PaddleVlLocalService.FindLlamaCliBinary(pathEnvOverride: tempDir);
            var resolvedSrv = PaddleVlLocalService.FindLlamaServerBinary(pathEnvOverride: tempDir);

            Assert.Equal(modelFile, resolvedModel);
            Assert.Equal(mmprojFile, resolvedMmproj);
            Assert.Equal(cliFile, resolvedCli);
            Assert.Equal(srvFile, resolvedSrv);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PdfExtractionService_PaddleVlEnhancement_ImprovesScannedPageAndPreservesStrongDigitalGrid()
    {
        // Guard test: never replace strong multi-column digital PdfPig output with lower-retention VL output
        var digitalSource = Enumerable.Range(1, 20).Select(i => $"TOK{i}").ToList();
        var goodDigitalRows = new List<List<string>>
        {
            digitalSource.Take(5).ToList(),
            digitalSource.Skip(5).Take(5).ToList(),
            digitalSource.Skip(10).Take(5).ToList(),
            digitalSource.Skip(15).Take(5).ToList()
        };
        var weakVlRows = new List<List<string>>
        {
            new() { "TOK1 TOK2 TOK3" },
            new() { "TOK4" }
        };
        Assert.False(PdfExtractionService.ShouldAdoptPaddleVlGrid(digitalSource, goodDigitalRows, weakVlRows));

        // Real scanned-PDF extraction path: PaddleOCR-VL-1.8-GGUF upgrades an empty scanned page cleanly
        var scannedPdf = Path.Combine(Path.GetTempPath(), $"vl_scanned_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var writer = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
            {
                writer.AddPage(595, 842);
                File.WriteAllBytes(scannedPdf, writer.Build());
            }

            var svc = new PdfExtractionService(
                NullLogger<PdfExtractionService>.Instance,
                paddleVlService: new StubPaddleVlService());

            var result = await svc.ExtractAsync(scannedPdf, ExtractionMode.NativeOnly);
            Assert.Single(result.Pages);
            var page = result.Pages[0];
            Assert.Equal("PaddleOCR-VL-1.8-GGUF", page.ExtractionType);
            Assert.Equal(2, page.TableRows.Count);
            Assert.Contains("ALLOWABLE LOADS", page.Content);
            Assert.Contains("PaddleOCR-VL-1.8-GGUF", page.GetToolsUsed(result.ModelUsed));
            Assert.Contains(page.MergedRanges, m => m.Row == 0 && m.Col == 0 && m.ColSpan == 3 && m.CenterAlign);
        }
        finally
        {
            if (File.Exists(scannedPdf)) File.Delete(scannedPdf);
        }
    }

    private sealed class StubPaddleVlService : IPaddleVlLocalService
    {
        public bool IsConfigured => true;
        public string BackendDescription => "PaddleOCR-VL-1.8-GGUF (Stub)";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task EnsureRuntimeStartedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<(bool Success, string Message)> InstallLocalRuntimeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "Stub installed"));

        public void StopManagedServer() { }

        public Task<PaddleVlExtractionResult> EnhanceGridAndAlignedTextAsync(
            string pdfFilePath,
            int zeroBasedPageIndex,
            string taskPrompt = "Table Recognition:",
            int? maxTokensOverride = null,
            CancellationToken cancellationToken = default)
        {
            var rows = new List<List<string>>
            {
                new() { "ALLOWABLE LOADS", "", "" },
                new() { "0.90", "0.90", "1.20" }
            };
            var merges = new List<MergedCellRange> { new(0, 0, 1, 3, true) };
            return Task.FromResult(new PaddleVlExtractionResult(
                true,
                "ALLOWABLE LOADS\n0.90 | 0.90 | 1.20",
                rows,
                merges,
                "llama-mtmd-cli"));
        }

        public Task<PaddleVlExtractionResult> EnhanceImageCropAsync(
            byte[] pngBytes,
            string taskPrompt = "Table Recognition:",
            int? maxTokensOverride = null,
            CancellationToken cancellationToken = default) =>
            EnhanceGridAndAlignedTextAsync(string.Empty, 0, taskPrompt, maxTokensOverride, cancellationToken);

        public Task<PaddleVlExtractionResult> EnhanceRegionCropAsync(
            string pdfFilePath,
            int zeroBasedPageIndex,
            double leftPt,
            double bottomPt,
            double rightPt,
            double topPt,
            string taskPrompt = "Table Recognition:",
            int? maxTokensOverride = null,
            CancellationToken cancellationToken = default) =>
            EnhanceGridAndAlignedTextAsync(pdfFilePath, zeroBasedPageIndex, taskPrompt, maxTokensOverride, cancellationToken);
    }

    [Fact]
    public async Task ExtractionMode_PaddleVlOnly_RunsVlmAloneAndAppliesCorrectionMemory()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        // Pre-seed one custom rule first so we verify EnsureSchemaAndSeed upserts new seed rules onto existing DBs
        db.CorrectionRules.Add(new CorrectionRule
        {
            RuleType = CorrectionRuleType.ReplaceText,
            FindText = "CUSTOM_RULE",
            ReplaceWith = "FIXED_RULE",
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        var pdfPath = Path.Combine(Path.GetTempPath(), $"vl_only_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var writer = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
            {
                writer.AddPage(595, 842);
                File.WriteAllBytes(pdfPath, writer.Build());
            }

            var svc = new PdfExtractionService(
                NullLogger<PdfExtractionService>.Instance,
                paddleVlService: new StubPaddleVlWithOcrTyposService());

            var res = await svc.ExtractAsync(pdfPath, ExtractionMode.PaddleVlOnly);
            Assert.Equal("PaddleVlOnly", res.ExtractionMethod);
            Assert.Equal("PaddleOCR-VL-1.8-GGUF", res.ModelUsed);

            var memory = new CorrectionMemoryService(db);
            int hits = await memory.ApplyEnabledRulesAsync(res.Pages);
            Assert.True(hits >= 2);
            Assert.Contains("ASCE 7-05", res.Pages[0].Content);
            Assert.Contains("TRANSMITTER", res.Pages[0].Content);
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    private sealed class StubPaddleVlWithOcrTyposService : IPaddleVlLocalService
    {
        public bool IsConfigured => true;
        public string BackendDescription => "PaddleOCR-VL-1.8-GGUF (Stub)";
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task EnsureRuntimeStartedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(bool Success, string Message)> InstallLocalRuntimeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "OK"));
        public void StopManagedServer() { }

        public Task<PaddleVlExtractionResult> EnhanceGridAndAlignedTextAsync(
            string pdfFilePath, int zeroBasedPageIndex, string taskPrompt = "Table Recognition:", int? maxTokensOverride = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaddleVlExtractionResult(
                true,
                "4. ASCET- O5 | DIFFERENTIAL PRESSURE TRANSMITEER",
                new List<List<string>> { new() { "4. ASCET- O5", "DIFFERENTIAL PRESSURE TRANSMITEER" } },
                new List<MergedCellRange>(),
                "in-app-server"));

        public Task<PaddleVlExtractionResult> EnhanceImageCropAsync(
            byte[] pngBytes, string taskPrompt = "Table Recognition:", int? maxTokensOverride = null, CancellationToken cancellationToken = default) =>
            EnhanceGridAndAlignedTextAsync(string.Empty, 0, taskPrompt, maxTokensOverride, cancellationToken);

        public Task<PaddleVlExtractionResult> EnhanceRegionCropAsync(
            string pdfFilePath, int zeroBasedPageIndex, double leftPt, double bottomPt, double rightPt, double topPt,
            string taskPrompt = "Table Recognition:", int? maxTokensOverride = null, CancellationToken cancellationToken = default) =>
            EnhanceGridAndAlignedTextAsync(pdfFilePath, zeroBasedPageIndex, taskPrompt, maxTokensOverride, cancellationToken);
    }

    [Fact]
    public async Task ExtractionMode_NativeOnly_MergedWithUnifiedLocal_ExtractsAndPreservesStrikesCleanly()
    {
        var pdfPath = Path.Combine(Path.GetTempPath(), $"lt3_pdf_unified_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var writer = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
            {
                var font = writer.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
                var p = writer.AddPage(595, 842);
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(40, 740), new UglyToad.PdfPig.Core.PdfPoint(500, 740));
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(40, 710), new UglyToad.PdfPig.Core.PdfPoint(500, 710));
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(40, 680), new UglyToad.PdfPig.Core.PdfPoint(500, 680));
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(40, 680), new UglyToad.PdfPig.Core.PdfPoint(40, 740));
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(240, 680), new UglyToad.PdfPig.Core.PdfPoint(240, 740));
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(500, 680), new UglyToad.PdfPig.Core.PdfPoint(500, 740));
                p.AddText("Item", 10, new UglyToad.PdfPig.Core.PdfPoint(50, 720), font);
                p.AddText("Rating", 10, new UglyToad.PdfPig.Core.PdfPoint(250, 720), font);
                p.AddText("Valve-A", 10, new UglyToad.PdfPig.Core.PdfPoint(50, 690), font);
                p.AddText("300#", 10, new UglyToad.PdfPig.Core.PdfPoint(250, 690), font);
                p.SetStrokeColor(220, 0, 0);
                p.DrawLine(new UglyToad.PdfPig.Core.PdfPoint(48, 693.5), new UglyToad.PdfPig.Core.PdfPoint(92, 693.5));
                File.WriteAllBytes(pdfPath, writer.Build());
            }

            var svc = new PdfExtractionService(
                NullLogger<PdfExtractionService>.Instance,
                pdfMangalService: new PdfMangalService());

            var res = await svc.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
            Assert.Equal("Processed", res.Status);
            Assert.Single(res.Pages);
            Assert.Contains("~~Valve-A~~", res.Pages[0].Content);
            Assert.NotNull(res.Pages[0].StruckCellsMask);
            Assert.Equal(100.0, res.Pages[0].WordAccuracy);
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    [Fact]
    public void PDF_Mangal_AutonomousSelfLearner_And_AlignmentGuard_SelfCorrectWithoutBreakingCodes()
    {
        // 1) Self-learning consensus typo test (OCR page has "STAINIESS", 3 sibling occurrences have "STAINLESS")
        var p1 = new PDF_AP.Core.Models.PageExtractionResult
        {
            PageNumber = 1,
            RouteUsed = "PaddleOCR-Det+Rec (4 lines)",
            TableRows = new List<List<string>>
            {
                new() { "Sr", "Pipe Class", "Material", "Rating", "" },
                new() { "1", "31008N", "STAINLESS", "150", "" },
                new() { "2", "31009N", "STAINLESS", "300", "" },
                new() { "3", "31007N", "STAINLESS", "150", "" },
                new() { "", "4", "31010N", "STAINIESS", "600" } // shifted right +1 AND contains typo!
            }
        };

        PDF_AP.Core.Local.AlignmentGuard.RepairPageAlignment(p1);
        var learned = PDF_AP.Core.Pipeline.AutonomousSelfLearner.LearnAndRepairFromDocumentConsensus(new[] { p1 });

        Assert.Equal(4, p1.TableRows[0].Count); // trailing phantom empty col trimmed
        Assert.Equal("4", p1.TableRows[4][0]);  // shifted row realigned cleanly under "Sr"
        Assert.Equal("STAINLESS", p1.TableRows[4][2]); // typo auto-fixed
        Assert.Equal("31008N", p1.TableRows[1][1]); // codes with digits untouched
        Assert.Contains(learned, r => r.FindText == "STAINIESS" && r.ReplaceWith == "STAINLESS");
    }

    [Fact]
    public async Task PDF_Mangal_Service_LoadsRulesFromSqliteCorrectionMemory()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        db.CorrectionRules.Add(new CorrectionRule
        {
            RuleType = CorrectionRuleType.ReplaceText,
            FindText = "CS-SEAMLESS",
            ReplaceWith = "ASTM A106 GR.B",
            Enabled = true,
            IsAutoLearned = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var pdfPath = Path.Combine(Path.GetTempPath(), $"lt3_sql_mem_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var writer = new UglyToad.PdfPig.Writer.PdfDocumentBuilder())
            {
                var font = writer.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
                var p = writer.AddPage(595, 842);
                p.AddText("Pipe Spec", 10, new UglyToad.PdfPig.Core.PdfPoint(50, 720), font);
                p.AddText("CS-SEAMLESS", 10, new UglyToad.PdfPig.Core.PdfPoint(180, 720), font);
                File.WriteAllBytes(pdfPath, writer.Build());
            }

            var memSvc = new CorrectionMemoryService(db);
            var mangal = new PdfMangalService(correctionMemory: memSvc);
            var res = await mangal.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

            Assert.Contains("ASTM A106 GR.B", res.Pages[0].Content);
        }
        finally
        {
            if (File.Exists(pdfPath)) File.Delete(pdfPath);
        }
    }

    private sealed class StubExtractionService : IPdfExtractionService
    {
        public Task<PdfExtractionResult> ExtractAsync(
            string pdfFilePath,
            ExtractionMode mode = ExtractionMode.TokenSaver,
            string? imageOutputDirectory = null,
            string? jobId = null,
            IProgress<(int Page, int Total)>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    [Fact]
    public void TryParseOtslTable_ParsesTieInSpansLatexAndEmDashes()
    {
        string raw =
            "12294\nELEVATION VIEW\n" +
            "<fcel>TIE IN NO.<fcel>X-VALUE(0)<fcel>ALLOWABLE LOADS<lcel><nl>" +
            "<ucel><ucel><fcel>FX<fcel>FY<nl>" +
            @"<fcel>TIE-001<fcel>12.291M (\(\pm5MM\))<fcel>SAES-L—132<fcel>03—06—2025<nl>";

        Assert.True(PaddleVlLocalService.TryParseOtslTable(raw, out var grid, out var merges));
        Assert.Equal(3, grid.Count);
        Assert.Equal(4, grid[0].Count);
        Assert.Equal("TIE-001", grid[2][0]);
        Assert.Equal("12.291M (±5MM)", grid[2][1]);
        Assert.Equal("SAES-L-132", grid[2][2]);
        Assert.Equal("03-06-2025", grid[2][3]);

        Assert.Contains(merges, m => m.Row == 0 && m.Col == 2 && m.ColSpan == 2 && m.CenterAlign);
        Assert.Contains(merges, m => m.Row == 0 && m.Col == 0 && m.RowSpan == 2);
    }

    [Fact]
    public void MergeAdjacentStruckMarkdown_And_NormalizeCellText_BridgeQuotesApostrophesAndDegreeSpacing()
    {
        var quoted = PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(
            "~~Refer TQ~~ \" ~~4485-0-ETQ-0069~~ \" ~~for fluid classification to CAT M.~~");
        Assert.Equal("~~Refer TQ \" 4485-0-ETQ-0069 \" for fluid classification to CAT M.~~", quoted);

        var apostrophe = PdfPigStrikethroughService.MergeAdjacentStruckMarkdown("~~specify on the MSD~~ ' ~~s~~");
        Assert.Equal("~~specify on the MSD ' s~~", apostrophe);

        var hyphen = PdfPigStrikethroughService.MergeAdjacentStruckMarkdown("~~Modular Ball DBB flgd (Note 37)~~ - ~~600#~~");
        Assert.Equal("~~Modular Ball DBB flgd (Note 37) - 600#~~", hyphen);

        var deg = PdfPigStrikethroughService.NormalizeCellText("(-20 ° F and 366 ° F)");
        Assert.Equal("(-20 °F and 366 °F)", deg);
    }

    [Fact]
    public async Task CorrectionMemory_SeedRules_FixCadOcrTypos_And_AutoLearnSkipsTagIds()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        CorrectionMemoryService.EnsureSchemaAndSeed(db);
        int countAfterFirstSeed = db.CorrectionRules.Count();
        CorrectionMemoryService.EnsureSchemaAndSeed(db); // idempotent
        Assert.Equal(countAfterFirstSeed, db.CorrectionRules.Count());

        var memory = new CorrectionMemoryService(db);
        var page = new PdfPageContent
        {
            PageNumber = 1,
            TableRows = new List<List<string>>
            {
                new() { "C1", "C2", "C3", "C4" },
                new() { "LLEVEL GAUGE", "100% JT INSPECTED", @"UPTO ±5MM IN THE FE.D OF SITE", "THREE SIDED CANORY" },
                new() { "YELD STRENGTH", "FIPE FOR COLUMNS", "LIMIT SIALES WITH TOP COAI", "10 x 25 sq.mm (-20 ° F)" }
            }
        };

        int hits = await memory.ApplyEnabledRulesAsync(new List<PdfPageContent> { page });
        Assert.True(hits >= 8);
        Assert.Equal("LEVEL GAUGE", page.TableRows[1][0]);
        Assert.Equal("100% UT INSPECTED", page.TableRows[1][1]);
        Assert.Equal("UPTO ±5MM IN THE FIELD OF SITE", page.TableRows[1][2]);
        Assert.Equal("THREE SIDED CANOPY", page.TableRows[1][3]);
        Assert.Equal("YIELD STRENGTH", page.TableRows[2][0]);
        Assert.Equal("PIPE FOR COLUMNS", page.TableRows[2][1]);
        Assert.Equal("LIMIT STATES WITH TOP COAT", page.TableRows[2][2]);
        Assert.Equal("1C x 25 sq.mm (-20 °F)", page.TableRows[2][3]);

        // Auto-learn general word typo but reject project/equipment tag ID swap (TCE-004 -> TIE-004)
        var learnedTag = await memory.LearnFromCellEditAsync("TIE IN NO.", "TCE-004", "TIE-004");
        Assert.Null(learnedTag);
        var learnedWord = await memory.LearnFromCellEditAsync("NOTES", "CUSTOM_TYPO_AAA", "CUSTOM_FIXED_BBB");
        Assert.NotNull(learnedWord);
    }

    [Fact]
    public async Task PdfMangalService_SideBySideLedgerAndCompactCodes_ProducesAlignedCsvWithoutCollisions()
    {
        var tempPdf = Path.Combine(Path.GetTempPath(), $"lt3_mangal_align_{Guid.NewGuid():N}.pdf");
        try
        {
            var builder = new PdfDocumentBuilder();
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            var page = builder.AddPage(842, 595);

            // Ledger horizontal rules spanning full width + center panel divider at x=360 + disjoint headers
            for (int i = 0; i < 10; i++)
            {
                double y = 522 - i * 16;
                page.DrawLine(new PdfPoint(40, y), new PdfPoint(760, y));
            }
            page.DrawLine(new PdfPoint(360, 360), new PdfPoint(360, 522));
            page.DrawLine(new PdfPoint(50, 504), new PdfPoint(320, 504));
            page.DrawLine(new PdfPoint(385, 504), new PdfPoint(740, 504));

            // Left table: Component descriptions
            page.AddText("CODE", 7, new PdfPoint(55, 508), font);
            page.AddText("DESC", 7, new PdfPoint(110, 508), font);
            page.AddText("MAT", 7, new PdfPoint(220, 508), font);
            page.AddText("FLWS", 7, new PdfPoint(55, 492), font);
            page.AddText("Flange sw", 7, new PdfPoint(110, 492), font);
            page.AddText("ASTM A105N", 7, new PdfPoint(220, 492), font);
            page.AddText("CAS6", 7, new PdfPoint(55, 476), font);
            page.AddText("Cap sw cl 6000", 7, new PdfPoint(110, 476), font);
            page.AddText("ASTM A105N", 7, new PdfPoint(220, 476), font);

            // Right table: Compact 5-char code matrix on slightly different vertical offsets
            page.AddText("ITEM", 6, new PdfPoint(390, 508), font);
            page.AddText("MESC", 6, new PdfPoint(475, 508), font);
            page.AddText("15", 6, new PdfPoint(520, 508), font);
            page.AddText("20", 6, new PdfPoint(542, 508), font);
            page.AddText("25", 6, new PdfPoint(564, 508), font);
            page.AddText("Blind flange", 6, new PdfPoint(390, 493), font);
            page.AddText("766510", 6, new PdfPoint(475, 493), font);
            page.AddText("5001S", 6, new PdfPoint(520, 493), font);
            page.AddText("5011S", 6, new PdfPoint(542, 493), font);
            page.AddText("5021S", 6, new PdfPoint(564, 493), font);
            page.AddText("Spacer ring", 6, new PdfPoint(390, 477), font);
            page.AddText("768915", 6, new PdfPoint(475, 477), font);
            page.AddText("5581S", 6, new PdfPoint(520, 477), font);
            page.AddText("5621S", 6, new PdfPoint(542, 477), font);
            page.AddText("5661S", 6, new PdfPoint(564, 477), font);

            File.WriteAllBytes(tempPdf, builder.Build());

            var service = new PdfMangalService();
            var result = await service.ExtractAsync(tempPdf, ExtractionMode.NativeOnly);
            Assert.Single(result.Pages);

            var csvRows = CsvExportService.BuildNormalizedCsvRows(result.Pages[0]);
            Assert.DoesNotContain(csvRows, r => r.Any(c => c.Contains("Flange sw")) && r.Any(c => c.Contains("Blind flange")));
            var blindRow = csvRows.FirstOrDefault(r => r.Any(c => c.Contains("Blind flange")));
            Assert.NotNull(blindRow);
            Assert.Contains("766510", blindRow!);
            Assert.Contains("5001S", blindRow!);
            Assert.Contains("5011S", blindRow!);
            Assert.Contains("5021S", blindRow!);
        }
        finally
        {
            if (File.Exists(tempPdf)) File.Delete(tempPdf);
        }
    }

    [Fact]
    public async Task EngineStatus_ReportsLiveEngineAvailabilityJson()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new AppDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        var controller = new PdfController(
            db,
            new StubExtractionService(),
            new DummyWebHostEnvironment(),
            new ConfigurationBuilder().Build(),
            new ExtractionProgressTracker(),
            new ExcelExportService(),
            paddleVlService: new StubPaddleVlService());

        var res = await controller.EngineStatus(CancellationToken.None) as JsonResult;
        Assert.NotNull(res);

        var json = JsonSerializer.Serialize(res!.Value);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("local2D").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("openCv").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("paddleClassic").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("paddleVlInstalled").GetBoolean());
        Assert.True(doc.RootElement.TryGetProperty("paddleVlRunning", out _));
        Assert.True(doc.RootElement.TryGetProperty("chandraRunning", out _));
        Assert.True(doc.RootElement.TryGetProperty("ollamaInstalled", out _));
    }

    private sealed class DummyWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "PdfSolverMvc";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object?> LoadTempData(HttpContext context) => new Dictionary<string, object?>();
        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) { }
    }
}
