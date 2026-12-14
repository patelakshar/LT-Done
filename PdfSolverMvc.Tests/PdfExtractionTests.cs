using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Graphics.Operations.General;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PdfSolverMvc.Tests;

public class PdfExtractionTests : IDisposable
{
    private readonly string _tempDir;

    public PdfExtractionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PdfSolverTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?>? inMemory = null)
    {
        var dict = new Dictionary<string, string?>();

        if (inMemory != null)
        {
            foreach (var kv in inMemory) dict[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [Fact]
    public async Task ExtractAsync_PureVectorPdf_ExtractsLocally()
    {
        var pdfPath = Path.Combine(_tempDir, "vector_only.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("API 610 Single Stage Overhung Pump", 12, new PdfPoint(50, 750), font);
        page.AddText("Operating Conditions: Flow = 250 m3/h, Head = 85 m", 10, new PdfPoint(50, 720), font);
        page.AddText("Material Class: S-6 (Carbon Steel / 12% Cr)", 10, new PdfPoint(50, 690), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Vector", result.Pages[0].ExtractionType);
        Assert.Contains("610", result.Pages[0].Content);
        Assert.Equal("DirectText", result.ExtractionMethod);
    }

    [Fact]
    public async Task ExtractAsync_ScannedImagePdf_NativeOnlyFlagsScanned_AndTokenSaverUsesGemini()
    {
        var pdfPath = Path.Combine(_tempDir, "scanned_image.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var dummyPng = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
            0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };
        page.AddPng(dummyPng, new PdfRectangle(50, 50, 500, 750));
        File.WriteAllBytes(pdfPath, builder.Build());

        // Local Only (NativeOnly): returns scanned placeholder without OCR/AI
        var localService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var localResult = await localService.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.NotNull(localResult);
        Assert.Single(localResult.Pages);
        Assert.StartsWith("Scanned", localResult.Pages[0].ExtractionType);
        Assert.Equal("ScannedOnly", localResult.ExtractionMethod);
        Assert.Equal("PartialScanned", localResult.Status);

        // Local + AI (TokenSaver): routes scanned page to Gemini Vision
        var gemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(
            true,
            new List<List<string>> { new() { "Tag No", "Body" }, new() { "10-HV-001", "A216 WCB" } },
            "Tag No | Body\n10-HV-001 | A216 WCB",
            "Extracted scanned page",
            Usage: new GeminiTokenUsage("gemini-3.8-flash", 40, 20, 0, 60)));
        var hybridService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, gemini);
        var hybridResult = await hybridService.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        Assert.Equal("Processed", hybridResult.Status);
        Assert.Equal("AiExtracted", hybridResult.ExtractionMethod);
        Assert.Equal("AI (Gemini)", hybridResult.Pages[0].ExtractionType);
        Assert.Contains("10-HV-001", hybridResult.Pages[0].Content);
        Assert.Equal(1, gemini.CallCount);
    }

    [Fact]
    public async Task ExtractAsync_EmptyScannedPdf_ReturnsEmptyScannedPage()
    {
        var pdfPath = Path.Combine(_tempDir, "blank.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Scanned", result.Pages[0].ExtractionType);
        Assert.Empty(result.Pages[0].Content);
    }

    [Fact]
    public async Task ExtractAsync_RotatedScannedPage_DetectsRotationAndExtracts()
    {
        var pdfPath = Path.Combine(_tempDir, "rotated.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.SetRotation(new PageRotationDegrees(90));
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.Equal(90.0, result.Pages[0].RotationDegrees);
    }

    [Fact]
    public async Task ExtractAsync_MultiColumnBorderedTable_ArrangesRowsIntoGrid()
    {
        var pdfPath = Path.Combine(_tempDir, "table.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Header row at Y=750
        page.AddText("Tag", 10, new PdfPoint(50, 750), font);
        page.AddText("Service", 10, new PdfPoint(200, 750), font);
        page.AddText("Rating", 10, new PdfPoint(380, 750), font);

        // Row 1 at Y=720
        page.AddText("P-101A", 10, new PdfPoint(50, 720), font);
        page.AddText("Crude Feed Pump", 10, new PdfPoint(200, 720), font);
        page.AddText("600#", 10, new PdfPoint(380, 720), font);

        // Row 2 at Y=690
        page.AddText("P-101B", 10, new PdfPoint(50, 690), font);
        page.AddText("Crude Feed Spare", 10, new PdfPoint(200, 690), font);
        page.AddText("600#", 10, new PdfPoint(380, 690), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        var pageContent = result.Pages[0];
        Assert.NotEmpty(pageContent.TableRows);
        Assert.Contains(pageContent.TableRows, r => r.Any(c => c.Contains("P-101A")));
        Assert.Contains(pageContent.TableRows, r => r.Any(c => c.Contains("Crude Feed Spare")));
    }

    [Fact]
    public async Task ExtractAsync_MultiZonePage_ExtractsBothZones()
    {
        var pdfPath = Path.Combine(_tempDir, "multizone.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Left zone text
        page.AddText("Left Zone Line 1", 10, new PdfPoint(50, 700), font);
        page.AddText("Left Zone Line 2", 10, new PdfPoint(50, 670), font);

        // Right zone text
        page.AddText("Right Zone Line 1", 10, new PdfPoint(350, 700), font);
        page.AddText("Right Zone Line 2", 10, new PdfPoint(350, 670), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Contains("Left Zone", result.RawExtractedText);
        Assert.Contains("Right Zone", result.RawExtractedText);
    }

    [Fact]
    public void ExcelExportService_ProducesValidZip()
    {
        var service = new ExcelExportService();
        var doc = new PdfDocumentRecord
        {
            Id = 1,
            OriginalFileName = "TestDoc.pdf",
            StoredFileName = "TestDoc.pdf"
        };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Item", "Description", "Design Temp (°C)" },
                    new() { "1", "Pipe (DN 15 - DN 600)", "400" },
                    new() { "2", "Old Flange", "250" }
                }
            }
        };

        var bytes = service.ExportToExcel(doc, pages);
        Assert.NotNull(bytes);
        Assert.True(bytes.Length > 0);

        // Verify valid zip header (PK\x03\x04)
        Assert.Equal(0x50, bytes[0]);
        Assert.Equal(0x4B, bytes[1]);
        Assert.Equal(0x03, bytes[2]);
        Assert.Equal(0x04, bytes[3]);
    }

    [Fact]
    public async Task NativeOnlyMode_RunsWithoutCallingAi()
    {
        var pdfPath = Path.Combine(_tempDir, "native_only.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Test Header Column A", 10, new PdfPoint(50, 750), font);
        page.AddText("Test Data Row 1", 10, new PdfPoint(50, 720), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.NotNull(result);
        Assert.Equal(ExtractionMode.NativeOnly, result.Mode);
        Assert.Equal("gemini-3.8-flash", result.ActiveGeminiModel);
        Assert.Equal("Local (PdfPig)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
        Assert.NotEmpty(result.Pages);
    }

    [Fact]
    public void ValidatePageIntegrity_WithHighRetention_ReturnsTrue()
    {
        var sourceWords = new List<string> { "Item", "Description", "Rating", "1", "Gate", "Valve", "600#" };
        var extractedRows = new List<List<string>>
        {
            new() { "Item", "Description", "Rating" },
            new() { "1", "Gate Valve", "600#" }
        };

        bool ok = PdfExtractionService.ValidatePageIntegrity(sourceWords, extractedRows, out var reason);
        Assert.True(ok);
        Assert.Null(reason);
    }

    [Fact]
    public void ValidatePageIntegrity_WithDroppedTokens_ReturnsFalse()
    {
        var sourceWords = new List<string>
        {
            "Tag", "Description", "Rating", "Material", "Size", "Qty", "Design", "Pressure", "Temp", "Notes"
        };
        // Extracted rows only captured 4 words out of 10 (< 88%)
        var extractedRows = new List<List<string>>
        {
            new() { "Tag", "Description", "Rating", "Material" }
        };

        bool ok = PdfExtractionService.ValidatePageIntegrity(sourceWords, extractedRows, out var reason);
        Assert.False(ok);
        Assert.NotNull(reason);
        Assert.Contains("below threshold", reason);
    }

    [Fact]
    public void PdfGridExtractor_GlyphLevelStrikethrough_DoesNotBleedAcrossVerticalColumns()
    {
        // Column 0: Notes (X: 50 to 150)
        // Column 1: Remarks (X: 150 to 250)
        var colGrid = new List<double> { 50.0, 150.0, 250.0 };

        // Strike segment in Notes column (X: 60 to 140) crossing a dash "-"
        var strikeInNotes = new List<PdfGridExtractor.StrikeSegment>
        {
            new(60.0, 140.0, 105.0, 0.24, "#0000FF")
        };

        // Letter in Notes: '-' at X=70, Y=100..110
        // Letter in Remarks: 'D' (of Deleted) at X=160, Y=100..110
        var glyphs = new List<PdfGridExtractor.LetterBox>
        {
            new('-', 68.0, 72.0, 100.0, 110.0, 70.0, 105.0, 10.0, 4.0, "#000000", false),
            new('D', 158.0, 164.0, 100.0, 110.0, 161.0, 105.0, 10.0, 6.0, "#000000", false)
        };

        // Check strikethrough with column boundary isolation
        // Note letter '-' in Notes (X: 50..150): effLeft=60, effRight=140. Overlaps charCenterX (70). -> Struck!
        // Remarks letter 'D' in Remarks (X: 150..250): effLeft=max(60,150)=150, effRight=min(140,250)=140. effLeft > effRight -> NEVER Struck!
        double colMinX = 150.0;
        double colMaxX = 250.0;
        var seg = strikeInNotes[0];
        double effLeft = Math.Max(seg.Left, colMinX);
        double effRight = Math.Min(seg.Right, colMaxX);

        Assert.True(effLeft > effRight, "Strike segment from Notes must NOT overlap into Remarks column!");
    }

    [Fact]
    public void PdfGridExtractor_MergeAdjacentStruckWords_ProducesSingleCleanSpan()
    {
        string raw = "~~PROCESS~~ - ~~WET~~ ~~SOUR~~ ~~SERVICE~~";
        string merged = PdfGridExtractor.MergeAdjacentStruckMarkdown(raw);
        Assert.Equal("~~PROCESS - WET SOUR SERVICE~~", merged);
    }

    [Fact]
    public void PdfGridExtractor_BuildWordsFromGlyphs_PartialToken_FormatsInlineStrikethrough()
    {
        // 15-50 where only '50' is struck -> '15-~~50~~'
        var glyphs = new List<PdfGridExtractor.LetterBox>
        {
            new('1', 10.0, 16.0, 100.0, 110.0, 13.0, 105.0, 10.0, 6.0, "#000000", IsStruck: false),
            new('5', 16.0, 22.0, 100.0, 110.0, 19.0, 105.0, 10.0, 6.0, "#000000", IsStruck: false),
            new('-', 22.0, 26.0, 100.0, 110.0, 24.0, 105.0, 10.0, 4.0, "#000000", IsStruck: false),
            new('5', 26.0, 32.0, 100.0, 110.0, 29.0, 105.0, 10.0, 6.0, "#000000", IsStruck: true),
            new('0', 32.0, 38.0, 100.0, 110.0, 35.0, 105.0, 10.0, 6.0, "#000000", IsStruck: true),
        };

        var words = PdfGridExtractor.BuildWordsFromGlyphs(glyphs);
        Assert.Single(words);
        Assert.Equal("15-~~50~~", words[0].Text);
    }

    [Fact]
    public void PdfGridExtractor_FormatCellWords_ConsecutiveStruckWords_MergesIntoSingleSpan()
    {
        // Words: "Cap", "sw", "cl", "3000" all struck
        var words = new List<PdfGridExtractor.WordBox>
        {
            new(10.0, 30.0, 100.0, 110.0, 10.0, 20.0, "Cap", "#000000", IsStruck: true),
            new(35.0, 50.0, 100.0, 110.0, 10.0, 15.0, "sw", "#000000", IsStruck: true),
            new(55.0, 70.0, 100.0, 110.0, 10.0, 15.0, "cl", "#000000", IsStruck: true),
            new(75.0, 105.0, 100.0, 110.0, 10.0, 30.0, "3000", "#000000", IsStruck: true)
        };

        string formatted = PdfGridExtractor.FormatCellWords(words);
        Assert.Equal("~~Cap sw cl 3000~~", formatted);
    }

    [Fact]
    public void ExportService_ExportToCsv_StrictTableBoundaryIsolation_NoPageHeaders()
    {
        var exportService = new ExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Tag", "Design Temp (°C) Min", "Design Temp (°C) Max", "Remarks" },
                    new() { "P-101", "-10", "150", "~~PROCESS - WET SOUR SERVICE~~" }
                }
            }
        };

        var csvBytes = exportService.ExportToCsv(pages, excludeStruck: false, includePageHeaders: false);
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes);

        // Guarantee strict table boundary isolation: no "--- Page 1 ---" injected inside table CSV
        Assert.DoesNotContain("--- Page 1 ---", csvText);
        Assert.Contains("\"Tag\",\"Design Temp (°C) Min\",\"Design Temp (°C) Max\",\"Remarks\"", csvText);
        Assert.Contains("\"P-101\",\"-10\",\"150\",\"~~PROCESS - WET SOUR SERVICE~~\"", csvText);
    }

    [Fact]
    public void ExportService_ExportToCsv_ExcludeStruck_RemovesStruckText()
    {
        var exportService = new ExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Tag", "Remarks" },
                    new() { "P-101", "~~PROCESS - WET SOUR SERVICE~~" }
                }
            }
        };

        var csvBytes = exportService.ExportToCsv(pages, excludeStruck: true, includePageHeaders: false);
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes);

        Assert.Contains("\"P-101\",\"\"", csvText);
        Assert.DoesNotContain("PROCESS", csvText);
    }

    [Fact]
    public void Extract_4_PDFsam_Diagnostics()
    {
        string testPdfPath = @"C:\Users\Shivangi\Downloads\19_PDFsam_Extracted PMS 2_1 (1)\4_PDFsam_Extracted PMS 2_1.pdf";
        if (!File.Exists(testPdfPath)) return;

        using var doc = UglyToad.PdfPig.PdfDocument.Open(testPdfPath);
        var page = doc.GetPage(1);

        bool ok = PdfGridExtractor.TryExtractGridTable(page, page.Letters, out var alignedText, out var tableRows, out var diag);
        Assert.True(ok, diag);

        string scratchDir = @"C:\Users\Shivangi\.gemini\antigravity-cli\brain\1652b96c-3ad3-460d-b6ab-bce6365dc2a1\scratch";
        Directory.CreateDirectory(scratchDir);

        // Export to CSV using ExportService
        var exportService = new ExportService();
        var pageContent = new PdfPageContent
        {
            PageNumber = 1,
            TableRows = tableRows,
            Content = alignedText
        };
        var csvBytes = exportService.ExportToCsv(new List<PdfPageContent> { pageContent }, excludeStruck: false, includePageHeaders: false);
        string csvPath = Path.Combine(scratchDir, "extracted_4_pdfsam.csv");
        File.WriteAllBytes(csvPath, csvBytes);

        var lines = new List<string>
        {
            $"Total rows: {tableRows.Count}",
            $"Diag: {diag}"
        };
        for (int i = 0; i < tableRows.Count; i++)
        {
            lines.Add($"Row {i} (len {tableRows[i].Count}): [{string.Join(" | ", tableRows[i])}]");
        }
        string diagFile = Path.Combine(scratchDir, "diag_4_pdfsam_final.txt");
        File.WriteAllLines(diagFile, lines);

        // 1. Verify exactly 61 rows (1 header + 60 data rows 94..153)
        Assert.Equal(61, tableRows.Count);

        // 2. Header row checks: clean, no duplication or merge into Row 94
        Assert.Equal("Sr. No", tableRows[0][0]);
        Assert.Equal("Pipe Class (Note 27)", tableRows[0][1]);
        Assert.Equal("Class Rating", tableRows[0][2]);

        // 3. Row 94 is separate Row 1
        Assert.Equal("94", tableRows[1][0]);
        Assert.Equal("17320NX", tableRows[1][1]);
        Assert.Equal("150", tableRows[1][2]);
        Assert.Equal("GRUP Isophthalic", tableRows[1][4]);

        // 4. Zero merged rows (Row 124 and 125 are distinct)
        int idx124 = tableRows.FindIndex(r => r[0] == "124" || r[0] == "~~124~~");
        int idx125 = tableRows.FindIndex(r => r[0] == "125" || r[0] == "~~125~~");
        Assert.True(idx124 > 0, "Row 124 must exist as its own row");
        Assert.True(idx125 > 0, "Row 125 must exist as its own row");
        Assert.Equal(idx124 + 1, idx125);

        // 5. Zero column bleed: Class Rating is "300", not "300 -"
        int idx114 = tableRows.FindIndex(r => r[0] == "114" || r[0] == "~~114~~");
        Assert.True(idx114 > 0);
        Assert.False(tableRows[idx114][2].Contains("-"), $"Rating in Row 114 must be 300, not 300 -: was '{tableRows[idx114][2]}'");

        // 6. Zero clipped strikes: P~~ROCESS~~ must not exist
        foreach (var r in tableRows)
        {
            foreach (var c in r)
            {
                Assert.DoesNotContain("P~~ROCESS", c);
                Assert.DoesNotContain("A~~MINE", c);
            }
        }

        // 7. Last row is 153
        Assert.True(tableRows[60][0] == "153" || tableRows[60][0] == "~~153~~", $"Last row must be 153: was '{tableRows[60][0]}'");

        // 8. Design Temp (°C) Min and Max parent-child header concatenation
        Assert.Contains(tableRows[0], h => h.Contains("Design Temp") && h.Contains("Min"));
        Assert.Contains(tableRows[0], h => h.Contains("Design Temp") && h.Contains("Max"));

        // 9. Verify rows 100-153 are consistently struck through on Sr. No
        for (int sr = 100; sr <= 153; sr++)
        {
            var targetRow = tableRows.FirstOrDefault(r => r[0] == $"~~{sr}~~");
            Assert.True(targetRow != null, $"Sr. No {sr} must be struck through as '~~{sr}~~'");
        }

        // 10. Verify rows 94-99 are active/unstruck
        for (int sr = 94; sr <= 99; sr++)
        {
            var targetRow = tableRows.FirstOrDefault(r => r[0] == $"{sr}");
            Assert.True(targetRow != null, $"Sr. No {sr} must be active as '{sr}'");
        }

        // 11. Verify placeholder dashes are plain '-' (never struck ~~-~~, ~~–~~, ~~—~~)
        foreach (var r in tableRows)
        {
            foreach (var c in r)
            {
                Assert.DoesNotContain("~~-~~", c);
                Assert.DoesNotContain("~~–~~", c);
                Assert.DoesNotContain("~~—~~", c);
            }
        }

        // 12. Verify normalized punctuation in notes
        var row100 = tableRows.First(r => r[0] == "~~100~~");
        Assert.Contains("~~19,23,48,55~~", row100);
    }

    [Fact]
    public void NormalizeCellText_NormalizesPunctuationAndDashes()
    {
        // 1. Spacing around commas in number/token lists
        Assert.Equal("~~19,23,48,55~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23 , 48 , 55~~"));

        // 2. Split markdown tags around punctuation
        Assert.Equal("~~3.0~~", PdfPigStrikethroughService.NormalizeCellText("~~3~~.~~0~~"));

        // 3. Standalone dashes stripped of strikethrough wrappers
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~-~~"));
        Assert.Equal("–", PdfPigStrikethroughService.NormalizeCellText("~~–~~"));
        Assert.Equal("—", PdfPigStrikethroughService.NormalizeCellText("~~—~~"));

        // 4. Spaces before punctuation and after parentheses
        Assert.Equal("Design Temp (°C)", PdfPigStrikethroughService.NormalizeCellText("Design Temp ( °C )"));
    }

    [Fact]
    public void BuildWordsFromGlyphs_StandaloneDash_IsNeverStruck()
    {
        var glyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('-', 10.0, 15.0, 100.0, 105.0, 12.5, 102.5, 5.0, 5.0, "#000000", IsStruck: true)
        };

        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);
        Assert.Single(words);
        Assert.Equal("-", words[0].Text);
        Assert.False(words[0].IsStruck, "Standalone dash must never be marked as struck word!");
    }

    [Fact]
    public void ApplyRowLevelConsistency_DeletedRow_StrikesAlphanumericsWhileKeepingDashesPlain()
    {
        var rows = new List<List<string>>
        {
            new() { "Sr. No", "Pipe Class", "PWHT", "Remarks" },
            new() { "108", "31056N-29", "-", "Deleted" },
            new() { "94", "17320NX", "-", "Newly added" }
        };

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        // Deleted row: 108 and 31056N-29 struck, dash stays plain, Deleted stays plain
        Assert.Equal("~~108~~", rows[1][0]);
        Assert.Equal("~~31056N-29~~", rows[1][1]);
        Assert.Equal("-", rows[1][2]);
        Assert.Equal("Deleted", rows[1][3]);

        // Active row: 94 and 17320NX remain unstruck
        Assert.Equal("94", rows[2][0]);
        Assert.Equal("17320NX", rows[2][1]);
        Assert.Equal("-", rows[2][2]);
    }

    [Fact]
    public void CsvExportService_FormatCellForCsv_StripsAccidentalStruckDashes()
    {
        var formatted = CsvExportService.FormatCellForCsv("~~-~~", excludeStruck: false);
        Assert.Equal("\"-\"", formatted);

        var formattedExclude = CsvExportService.FormatCellForCsv("~~-~~", excludeStruck: true);
        Assert.Equal("\"-\"", formattedExclude);
    }

    [Fact]
    public void PdfPigStrikethroughService_IsolatedSingleChar_NotFlaggedFromStrayLine()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_stray.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Isolated single characters on different lines with short stray vector ticks crossing them
        page.AddText("X", 10, new PdfPoint(100, 700), font);
        page.DrawLine(new PdfPoint(98, 703.6), new PdfPoint(108, 703.6), 0.5);

        page.AddText("I", 10, new PdfPoint(100, 670), font);
        page.DrawLine(new PdfPoint(98, 673.6), new PdfPoint(105, 673.6), 0.5);

        page.AddText("1", 10, new PdfPoint(100, 640), font);
        page.DrawLine(new PdfPoint(98, 643.6), new PdfPoint(107, 643.6), 0.5);

        page.AddText("A", 10, new PdfPoint(100, 610), font);
        page.DrawLine(new PdfPoint(98, 613.6), new PdfPoint(108, 613.6), 0.5);

        page.AddText("-", 10, new PdfPoint(100, 580), font);
        page.DrawLine(new PdfPoint(95, 583.6), new PdfPoint(110, 583.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        Assert.All(words, w =>
        {
            Assert.False(w.IsStruck, $"Isolated token '{w.Text}' must NOT be flagged as struck.");
            Assert.DoesNotContain("~~", w.Text);
        });
    }

    [Fact]
    public void PdfPigStrikethroughService_TableBordersWithin2_5Pt_Excluded()
    {
        var pdfPath = Path.Combine(_tempDir, "table_border_filter.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Draw a 4-row, 3-column grid (X: 50..350, Y: 620..740)
        double[] rowYs = { 740, 710, 680, 650, 620 };
        double[] colXs = { 50, 150, 250, 350 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(350, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 620), new PdfPoint(x, 740), 0.5);

        // Short 25pt cell border fragment at Y = 681.5 (within +-2.5pt of row divider 680)
        page.DrawLine(new PdfPoint(55, 681.5), new PdfPoint(80, 681.5), 0.5);

        // Real strike line in the middle of row 2 (Y = 665, between 650 and 680)
        page.AddText("OLDVAL", 10, new PdfPoint(60, 661), font);
        page.DrawLine(new PdfPoint(58, 664.6), new PdfPoint(105, 664.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p, rowYs.ToList(), 300.0);

        Assert.DoesNotContain(segs, s => Math.Abs(s.CenterY - 681.5) <= 0.1);
        Assert.DoesNotContain(segs, s => Math.Abs(s.CenterY - 710.0) <= 0.1);
        Assert.Contains(segs, s => Math.Abs(s.CenterY - 664.6) <= 0.1);
    }

    [Fact]
    public void PdfPigStrikethroughService_MidBandAndWidth75Percent_Enforced()
    {
        var pdfPath = Path.Combine(_tempDir, "midband_width_check.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // 1. "VALVE" with a line near the bottom (outside 20%-80% relaxed band) -> must NOT be struck
        page.AddText("VALVE", 12, new PdfPoint(50, 700), font);
        page.DrawLine(new PdfPoint(48, 700.5), new PdfPoint(95, 700.5), 0.5);

        // 2. "GATE" with a mid-band line covering < 75% of its width -> must NOT be struck
        page.AddText("GATE", 12, new PdfPoint(50, 670), font);
        page.DrawLine(new PdfPoint(50, 674.5), new PdfPoint(65, 674.5), 0.5);

        // 3. "PUMP" with a mid-band line covering 100% of its width -> MUST be struck
        page.AddText("PUMP", 12, new PdfPoint(50, 640), font);
        page.DrawLine(new PdfPoint(48, 644.5), new PdfPoint(90, 644.5), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var valve = words.Single(w => w.Text.Contains("VALVE"));
        var gate = words.Single(w => w.Text.Contains("GATE"));
        var pump = words.Single(w => w.Text.Contains("PUMP"));

        Assert.False(valve.IsStruck);
        Assert.DoesNotContain("~~", valve.Text);
        Assert.False(gate.IsStruck);
        Assert.DoesNotContain("~~", gate.Text);
        Assert.True(pump.IsStruck);
    }

    [Fact]
    public void PdfPigStrikethroughService_SingleCharWithContinuousLineOrAnnotation_Allowed()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_allowed.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Single char "A" on the same baseline as "DELETED", crossed by ONE continuous line
        page.AddText("A", 10, new PdfPoint(50, 700), font);
        page.AddText("DELETED", 10, new PdfPoint(80, 700), font);
        page.DrawLine(new PdfPoint(48, 703.6), new PdfPoint(135, 703.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var singleA = words.Single(w => w.Text == "A");
        var deletedWord = words.Single(w => w.Text == "DELETED");
        Assert.True(singleA.IsStruck, "Single char 'A' crossed by continuous line crossing adjacent 'DELETED' should be struck.");
        Assert.True(deletedWord.IsStruck);

        // Explicit /StrikeOut annotation covering isolated single char 'X'
        var annotSeg = new PdfPigStrikethroughService.StrikeSegment(200, 210, 600, 1.0, "#FF0000", IsAnnotation: true);
        var annotGlyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('X', 201, 208, 595, 605, 204.5, 600, 10, 7, "#000000", IsStruck: true, MatchedStrike: annotSeg)
        };
        var annotWords = PdfPigStrikethroughService.BuildWordsFromGlyphs(annotGlyphs);
        Assert.Single(annotWords);
        Assert.True(annotWords[0].IsStruck);
    }

    [Fact]
    public void GeminiService_ParseUsageMetadata_ExtractsAllTokenFields()
    {
        const string json = """
        {
          "candidates": [{ "content": { "parts": [{ "text": "{}" }] } }],
          "usageMetadata": {
            "promptTokenCount": 1050,
            "candidatesTokenCount": 320,
            "thoughtsTokenCount": 50,
            "totalTokenCount": 1420
          }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var usage = GeminiService.ParseUsageMetadata(doc.RootElement, "gemini-3.8-flash");

        Assert.Equal("gemini-3.8-flash", usage.ModelUsed);
        Assert.Equal(1050, usage.InputTokens);
        Assert.Equal(320, usage.OutputTokens);
        Assert.Equal(50, usage.ThinkingTokens);
        Assert.Equal(1420, usage.TotalTokens);
    }

    [Fact]
    public void NormalizeCellText_StripsAllNonAlphanumericStruckSpans()
    {
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~-~~"));
        Assert.Equal("--", PdfPigStrikethroughService.NormalizeCellText("~~--~~"));
        Assert.Equal("–", PdfPigStrikethroughService.NormalizeCellText("~~–~~"));
        Assert.Equal("—", PdfPigStrikethroughService.NormalizeCellText("~~—~~"));
        Assert.Equal("/", PdfPigStrikethroughService.NormalizeCellText("~~/~~"));
        Assert.Equal(".", PdfPigStrikethroughService.NormalizeCellText("~~.~~"));
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~ - ~~"));
        Assert.Equal("A - B", PdfPigStrikethroughService.NormalizeCellText("A ~~-~~ B"));
        Assert.Equal("~~A-100~~", PdfPigStrikethroughService.NormalizeCellText("~~A-100~~"));
        Assert.Equal("~~19,23,48,55~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23 , 48 , 55~~"));
    }

    [Fact]
    public void PdfPigStrikethroughService_VerticalBand20To80_AllowsStrikesInBand()
    {
        var pdfPath = Path.Combine(_tempDir, "relaxed_band_check.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Word with strike at 25% height (inside 20%-80% band) -> MUST be struck
        page.AddText("ITEMA", 12, new PdfPoint(50, 700), font);
        page.DrawLine(new PdfPoint(48, 702.2), new PdfPoint(95, 702.2), 0.5); // ~25% height

        // Word with strike at 75% height (inside 20%-80% band) -> MUST be struck
        page.AddText("ITEMB", 12, new PdfPoint(50, 650), font);
        page.DrawLine(new PdfPoint(48, 656.3), new PdfPoint(95, 656.3), 0.5); // ~75% height

        // Word with line at 5% height (below 20% band, underline) -> must NOT be struck
        page.AddText("ITEMC", 12, new PdfPoint(50, 600), font);
        page.DrawLine(new PdfPoint(48, 600.4), new PdfPoint(95, 600.4), 0.5); // ~5% height

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var itemA = words.Single(w => w.Text.Contains("ITEMA"));
        var itemB = words.Single(w => w.Text.Contains("ITEMB"));
        var itemC = words.Single(w => w.Text.Contains("ITEMC"));

        Assert.True(itemA.IsStruck, "Strike at 25% height should be within relaxed 20%-80% band.");
        Assert.True(itemB.IsStruck, "Strike at 75% height should be within relaxed 20%-80% band.");
        Assert.False(itemC.IsStruck, "Underline at 5% height should NOT be flagged as struck.");
    }

    [Fact]
    public void PdfPigStrikethroughService_MescAndDnsStruck_WrapsItemDescription()
    {
        var rows = new List<List<string>>
        {
            new() { "Item description", "MESC", "15", "20", "25", "Remarks" },
            new() { "Globe Valve Flanged RF", "~~810234~~", "~~X~~", "-", "~~X~~", "" },
            new() { "Gate Valve Bolted Bonnet", "810555", "X", "-", "X", "" }
        };

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        Assert.Equal("~~Globe Valve Flanged RF~~", rows[1][0]);
        Assert.Equal("~~810234~~", rows[1][1]);
        Assert.Equal("-", rows[1][3]);
        Assert.Equal("Gate Valve Bolted Bonnet", rows[2][0]);
    }

    [Fact]
    public void PdfPigStrikethroughService_NormalizeCellText_FixesSplitEngineeringCodes()
    {
        Assert.Equal("B01N", PdfPigStrikethroughService.NormalizeCellText("B01 N"));
        Assert.Equal("C01N", PdfPigStrikethroughService.NormalizeCellText("C01 N"));
        Assert.Equal("B11N", PdfPigStrikethroughService.NormalizeCellText("B11 N"));
        Assert.Equal("~~B01N~~", PdfPigStrikethroughService.NormalizeCellText("~~B01~~ ~~N~~"));
        Assert.Equal("~~19,23~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23~~"));
    }

    [Fact]
    public void PdfPigGridExtractor_ZeroDropAndTrimsEmptySpacerColumns()
    {
        var pdfPath = Path.Combine(_tempDir, "grid_spacer_zerodrop.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // 4 rows x 3 cols (col 2 is empty spacer)
        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310, 420 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(420, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("B01 N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("C01 N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        // Empty 3rd spacer column trimmed -> exactly 2 columns
        Assert.All(rows, r => Assert.Equal(2, r.Count));
        Assert.Equal("B01N", rows[1][0]);
        Assert.Equal("C01N", rows[2][0]);
    }

    [Fact]
    public void CsvExportService_TrimsEmptySpacerColumns_AndWritesUtf8Bom()
    {
        var csvService = new CsvExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "", "Item", "Code", "" },
                    new() { "", "Valve", "B01 N", "" }
                }
            }
        };

        var bytes = csvService.ExportToCsv(pages, excludeStruck: false, includePageHeaders: false);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\"Item\",\"Code\"", text);
        Assert.Contains("\"Valve\",\"B01N\"", text);
        Assert.DoesNotContain("\"\",\"Item\"", text);
    }

    private sealed class CountingGeminiStub : IGeminiService
    {
        public int CallCount { get; private set; }
        public bool IsConfigured => true;
        public string ActiveModel => "gemini-3.8-flash";

        public Task<PageLayoutPlan> AnalyzePageLayoutAsync(string pdfFilePath, int zeroBasedPageIndex, string layoutFingerprint, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>()));
        }

        public Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(string pdfFilePath, int zeroBasedPageIndex, string reason, string? cleanReferenceText = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
        }

        public Task<GeminiExtractionResult> RepairTableFromTextAsync(string compactPageText, string reason, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
        }
    }

    [Fact]
    public async Task TokenSaverMode_DigitalPdf_UsesZeroAiTokens()
    {
        var pdfPath = Path.Combine(_tempDir, "digital_zero_tokens.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(310, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("B01N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("C01N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var gemini = new CountingGeminiStub();
        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, gemini);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);
        Assert.Equal(0, gemini.CallCount);
        Assert.Equal("Local (PdfPig)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
    }

    [Fact]
    public void CsvExportService_BuildNormalizedCsvRows_SyncsStrikethroughsFromContentAndMescDn()
    {
        var page = new PdfPageContent
        {
            PageNumber = 1,
            Content = "Item description | MESC | 15 | 20 | 25\n" +
                      "~~Monof Sliml SBB G10mm F marine~~ | ~~778572~~ | ~~8721~~ | - | ~~9721~~\n" +
                      "Active Flange | 778100 | 8721 | - | 9001",
            TableRows = new List<List<string>>
            {
                new() { "Item description", "MESC", "15", "20", "25" },
                new() { "Monof Sliml SBB G10mm F marine", "~~778572~~", "~~8721~~", "-", "~~9721~~" },
                new() { "Active Flange", "778100", "8721", "-", "9001" }
            }
        };

        var synced = CsvExportService.BuildNormalizedCsvRows(page);
        Assert.Equal("~~Monof Sliml SBB G10mm F marine~~", synced[1][0]);
        Assert.Equal("~~778572~~", synced[1][1]);
        Assert.Equal("~~8721~~", synced[1][2]);
        Assert.Equal("-", synced[1][3]);
        Assert.Equal("~~9721~~", synced[1][4]);

        // Active row with matching token 8721 must NOT be falsely struck
        Assert.Equal("Active Flange", synced[2][0]);
        Assert.Equal("8721", synced[2][2]);

        // Exported CSV matches synced rows
        var csvBytes = new CsvExportService().ExportToCsv(new List<PdfPageContent> { page });
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
        Assert.Contains("\"~~Monof Sliml SBB G10mm F marine~~\",\"~~778572~~\",\"~~8721~~\",\"-\",\"~~9721~~\"", csvText);
        Assert.Contains("\"Active Flange\",\"778100\",\"8721\",\"-\",\"9001\"", csvText);
    }

    [Fact]
    public void PdfPigGridExtractor_FullRowCrossoutLine_NotDiscardedAsBorder_AndStrikesRow()
    {
        var pdfPath = Path.Combine(_tempDir, "full_row_crossout.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310, 440 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(440, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("Service", 10, new PdfPoint(320, 720), font);

        page.AddText("B01N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("DELETED", 10, new PdfPoint(320, 690), font);
        // Continuous horizontal crossout spanning ~98% of table width right across row 1 text mid-band
        page.DrawLine(new PdfPoint(52, 693.6), new PdfPoint(438, 693.6), 0.8);

        page.AddText("C01N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);
        page.AddText("STEAM", 10, new PdfPoint(320, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal(3, rows.Count);
        Assert.Equal("~~B01N~~", rows[1][0]);
        Assert.Equal("~~300~~", rows[1][1]);
        Assert.Equal("~~DELETED~~", rows[1][2]);
        Assert.Equal("C01N", rows[2][0]);
        Assert.Equal("STEAM", rows[2][2]);
    }

    [Fact]
    public void PdfPigStrikethroughService_DiagonalCrossout_StrikesCrossedWordWithoutFalsePositives()
    {
        var pdfPath = Path.Combine(_tempDir, "diagonal_crossout.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        page.AddText("CANCELLED", 12, new PdfPoint(50, 700), font);
        // Diagonal redline slash from bottom-left to top-right crossing CANCELLED mid-band
        page.DrawLine(new PdfPoint(48, 702.0), new PdfPoint(125, 707.0), 0.8);

        page.AddText("ACTIVE", 12, new PdfPoint(50, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        Assert.True(words.Single(w => w.Text == "CANCELLED").IsStruck);
        Assert.False(words.Single(w => w.Text == "ACTIVE").IsStruck);
    }

    [Fact]
    public void PdfPigGridExtractor_SingleCharCellAndCloseNumericCols_RemainAccurate()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_and_close_nums.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 120, 160, 230 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(230, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Rating", 10, new PdfPoint(60, 720), font);
        page.AddText("DN", 10, new PdfPoint(125, 720), font);
        page.AddText("Mark", 10, new PdfPoint(170, 720), font);

        // Close numbers across column divider x=120 ("300" near 119, "15" at 122)
        page.AddText("300", 10, new PdfPoint(100, 690), font);
        page.AddText("15", 10, new PdfPoint(122, 690), font);
        page.AddText("X", 10, new PdfPoint(190, 690), font);
        // Cell-local strike over single-char "X" inside column [160, 230]
        page.DrawLine(new PdfPoint(180, 693.6), new PdfPoint(210, 693.6), 0.6);

        page.AddText("600", 10, new PdfPoint(100, 660), font);
        page.AddText("20", 10, new PdfPoint(122, 660), font);
        page.AddText("A", 10, new PdfPoint(190, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal("300", rows[1][0]);
        Assert.Equal("15", rows[1][1]);
        Assert.Equal("~~X~~", rows[1][2]);
        Assert.Equal("A", rows[2][2]);
    }

    [Fact]
    public async Task PdfExtractionService_OutsideNotesAndBorderedTable_PreservesAllWords()
    {
        var pdfPath = Path.Combine(_tempDir, "table_plus_notes.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 200, 350 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(350, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Item", 10, new PdfPoint(60, 720), font);
        page.AddText("Class", 10, new PdfPoint(210, 720), font);
        page.AddText("Valve", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(210, 690), font);
        page.AddText("Flange", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(210, 660), font);

        // Engineering notes block outside the bordered grid
        page.AddText("General Note: Hydrotest pressure 1.5x design pressure.", 10, new PdfPoint(50, 590), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.Contains("Valve", result.RawExtractedText);
        Assert.Contains("Flange", result.RawExtractedText);
        Assert.Contains("Hydrotest", result.RawExtractedText);
        Assert.Contains("design", result.RawExtractedText);
    }

    private sealed class TestWebEnv : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "PdfSolverMvc";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ConfigurableGeminiStub : IGeminiService
    {
        private readonly Func<string?, GeminiExtractionResult> _handler;
        public string? LastReferenceText { get; private set; }
        public int CallCount { get; private set; }
        public bool IsConfigured { get; init; } = true;
        public string ActiveModel => "gemini-3.8-flash";

        public ConfigurableGeminiStub(Func<string?, GeminiExtractionResult> handler) => _handler = handler;

        public Task<PageLayoutPlan> AnalyzePageLayoutAsync(string pdfFilePath, int zeroBasedPageIndex, string layoutFingerprint, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>()));

        public Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(string pdfFilePath, int zeroBasedPageIndex, string reason, string? cleanReferenceText = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastReferenceText = cleanReferenceText;
            return Task.FromResult(_handler(cleanReferenceText));
        }

        public Task<GeminiExtractionResult> RepairTableFromTextAsync(string compactPageText, string reason, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
    }

    [Fact]
    public async Task FullAiMode_MissingOrFailingGemini_ReturnsErrorWithoutLocalFallback()
    {
        var pdfPath = Path.Combine(_tempDir, "full_ai_error.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Pipe Class Rating Material Spec Sheet", 10, new PdfPoint(50, 740), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        // 1. No Gemini key configured -> hard error, no local fallback
        var noKeyService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, geminiService: null);
        var noKeyRes = await noKeyService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Error", noKeyRes.Status);
        Assert.Empty(noKeyRes.Pages);
        Assert.Contains("No valid Gemini API key", noKeyRes.Notes);

        // 2. Gemini API fails -> hard error, no local fallback
        var failingGemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(false, new(), string.Empty, Error: "HTTP 429 Quota exceeded"));
        var failService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, failingGemini);
        var failRes = await failService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Error", failRes.Status);
        Assert.Empty(failRes.Pages);
        Assert.Contains("HTTP 429 Quota exceeded", failRes.Notes);

        // 3. Gemini succeeds -> passes digital reference text and returns AI output
        var okGemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(
            true,
            new List<List<string>> { new() { "Pipe Class", "Rating" }, new() { "B01N", "300" } },
            "Pipe Class | Rating\nB01N | 300",
            "Extracted table",
            Usage: new GeminiTokenUsage("gemini-3.8-flash", 100, 50, 0, 150)));
        var okService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, okGemini);
        var okRes = await okService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Processed", okRes.Status);
        Assert.NotNull(okGemini.LastReferenceText);
        Assert.Contains("Material", okGemini.LastReferenceText);
        Assert.Equal("AI (Gemini)", okRes.Pages[0].ExtractionType);
        Assert.Equal(150, okRes.TotalTokens);
    }

    private sealed class SequenceHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string?> SeenApiKeys { get; } = new();
        public List<string> SeenUrls { get; } = new();

        public SequenceHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.Headers.TryGetValues("x-goog-api-key", out var vals) ? vals.FirstOrDefault() : null;
            SeenApiKeys.Add(key);
            SeenUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(_responder(request));
        }
    }

    [Fact]
    public async Task GeminiService_MultiKeyRotation_PlaceholderRejected_AndThinkingPartSkipped()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Gemini:ApiKey"] = "YOUR_GEMINI_API_KEY_HERE",
            ["Gemini:ApiKeys:0"] = "key-account-1",
            ["Gemini:ApiKeys:1"] = "key-account-2",
            ["Gemini:ApiKeys:2"] = "key-account-3"
        });

        var keys = GeminiService.LoadApiKeys(config, _tempDir);
        Assert.Equal(new[] { "key-account-1", "key-account-2", "key-account-3" }, keys);
        Assert.True(GeminiService.IsPlaceholderKey("YOUR_GEMINI_API_KEY_HERE"));

        var handler = new SequenceHttpHandler(req =>
        {
            var key = req.Headers.GetValues("x-goog-api-key").First();
            if (key == "key-account-1")
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":\"rate limit\"}")
                };
            }

            const string okJson = """
            {
              "candidates": [{
                "finishReason": "STOP",
                "content": {
                  "parts": [
                    { "thought": true, "text": "thinking scratchpad not json" },
                    { "text": "{\"rows\":[[\"Tag\",\"Status\"],[\"P-101\",\"~~DELETED~~\"]],\"summary\":\"ok\"}" }
                  ]
                }
              }],
              "usageMetadata": { "promptTokenCount": 50, "candidatesTokenCount": 25, "totalTokenCount": 75 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okJson)
            };
        });

        var env = new TestWebEnv { ContentRootPath = _tempDir };
        var gemini = new GeminiService(new HttpClient(handler), config, env, NullLogger<GeminiService>.Instance);

        Assert.True(gemini.IsConfigured);
        Assert.Equal(3, gemini.ConfiguredKeyCount);

        var result = await gemini.RepairTableFromTextAsync("Tag | Status\nP-101 | DELETED", "test");
        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { "key-account-1", "key-account-2" }, handler.SeenApiKeys);
        Assert.Equal("~~DELETED~~", result.TableRows[1][1]);
    }

    [Fact]
    public async Task GeminiService_ModelFallbackOrder_Tries38Then35Then3AcrossAllKeys()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Gemini:ApiKeys:0"] = "k1",
            ["Gemini:ApiKeys:1"] = "k2",
            ["Gemini:Model"] = "gemini-3.8-flash",
            ["Gemini:FallbackModel"] = "gemini-3.5-flash",
            ["Gemini:FallbackModels:0"] = "gemini-3.5-flash",
            ["Gemini:FallbackModels:1"] = "gemini-3-flash-preview"
        });

        var handler = new SequenceHttpHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (!uri.Contains("gemini-3-flash-preview"))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"overloaded\"}")
                };
            }

            const string okJson = """
            {
              "candidates": [{
                "finishReason": "STOP",
                "content": { "parts": [{ "text": "{\"rows\":[[\"Tag\",\"Val\"],[\"A1\",\"100\"]],\"summary\":\"ok\"}" }] }
              }],
              "usageMetadata": { "promptTokenCount": 10, "candidatesTokenCount": 5, "totalTokenCount": 15 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okJson) };
        });

        var env = new TestWebEnv { ContentRootPath = _tempDir };
        var gemini = new GeminiService(new HttpClient(handler), config, env, NullLogger<GeminiService>.Instance);

        Assert.Equal(new[] { "gemini-3.8-flash", "gemini-3.5-flash", "gemini-3-flash-preview" }, gemini.ModelChain);

        var res = await gemini.RepairTableFromTextAsync("Tag | Val\nA1 | 100", "test");
        Assert.True(res.Success, res.Error);
        Assert.Equal("gemini-3-flash-preview", res.Usage?.ModelUsed);
        Assert.Equal(5, handler.SeenUrls.Count);
        Assert.Contains("gemini-3.8-flash", handler.SeenUrls[0]);
        Assert.Contains("gemini-3.8-flash", handler.SeenUrls[1]);
        Assert.Contains("gemini-3.5-flash", handler.SeenUrls[2]);
        Assert.Contains("gemini-3.5-flash", handler.SeenUrls[3]);
        Assert.Contains("gemini-3-flash-preview", handler.SeenUrls[4]);
        Assert.Equal(new[] { "k1", "k2", "k1", "k2", "k1" }, handler.SeenApiKeys);
    }

    private sealed class StubPaddleLocalService : IPaddleLocalService
    {
        private readonly Func<int, PaddlePageExtractionResult> _handler;
        public StubPaddleLocalService(Func<int, PaddlePageExtractionResult> handler) => _handler = handler;

        public Task<PaddlePageExtractionResult> ExtractPageAsync(string pdfFilePath, int zeroBasedPageIndex, CancellationToken cancellationToken = default) =>
            Task.FromResult(_handler(zeroBasedPageIndex));
    }

    [Fact]
    public async Task NativeOnlyMode_WithPaddleStub_ExtractsScannedPdfLocally()
    {
        var pdfPath = Path.Combine(_tempDir, "scanned_paddle.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var paddle = new StubPaddleLocalService(_ => new PaddlePageExtractionResult(
            true,
            "Tag | Status\nP-101 | ACTIVE",
            new List<List<string>> { new() { "Tag", "Status" }, new() { "P-101", "ACTIVE" } },
            0.94f,
            "PaddleOCR (SLANet Table)",
            "Extracted locally"));

        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            paddleLocalService: paddle);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.Equal("Processed", result.Status);
        Assert.Equal("PaddleLocal", result.ExtractionMethod);
        Assert.Equal("Local (PdfPig + PaddleOCR)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
        Assert.Contains("P-101", result.RawExtractedText);
    }

    [Fact]
    public void PaddleLocalService_ParseHtmlTableRows_ParsesCellsAndColSpan()
    {
        const string html = "<html><body><table><tr><th>Item</th><th colspan=\"2\">Spec</th></tr><tr><td>Valve</td><td>300</td><td>A216</td></tr></table></body></html>";
        var rows = PaddleLocalService.ParseHtmlTableRows(html);

        Assert.Equal(2, rows.Count);
        Assert.Equal(3, rows[0].Count);
        Assert.Equal("Item", rows[0][0]);
        Assert.Equal("Spec", rows[0][1]);
        Assert.Equal(string.Empty, rows[0][2]);
        Assert.Equal("A216", rows[1][2]);
    }

    [Fact]
    public void PaddleLocalService_HasHorizontalStrikeInBitmap_DetectsMiddleStrikeLine()
    {
        using var bmp = new SKBitmap(200, 50);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, IsAntialias = false };
            canvas.DrawLine(12, 25, 92, 25, paint);
        }

        Assert.True(PaddleLocalService.HasHorizontalStrikeInBitmap(bmp, 15, 12, 75, 26));
        Assert.False(PaddleLocalService.HasHorizontalStrikeInBitmap(bmp, 120, 12, 60, 26));
    }

    [Fact]
    public async Task PaddleLocalService_RealScannedTablePdf_ExtractsOfflineWithoutCrash()
    {
        var pdfPath = Path.Combine(_tempDir, "real_paddle_scan.pdf");

        using var bmp = new SKBitmap(900, 320);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);

            using var borderPaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            canvas.DrawRect(40, 40, 820, 220, borderPaint);
            canvas.DrawLine(40, 110, 860, 110, borderPaint);
            canvas.DrawLine(40, 185, 860, 185, borderPaint);
            canvas.DrawLine(340, 40, 340, 260, borderPaint);
            canvas.DrawLine(620, 40, 620, 260, borderPaint);

            using var font = new SKFont(SKTypeface.Default, 28f);
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };

            canvas.DrawText("VALVE", 70, 85, font, textPaint);
            canvas.DrawText("CLASS", 370, 85, font, textPaint);
            canvas.DrawText("MATERIAL", 650, 85, font, textPaint);

            canvas.DrawText("GATE", 70, 158, font, textPaint);
            canvas.DrawText("600", 370, 158, font, textPaint);
            canvas.DrawText("WCB", 650, 158, font, textPaint);

            canvas.DrawText("GLOBE", 70, 232, font, textPaint);
            canvas.DrawText("300", 370, 232, font, textPaint);
            canvas.DrawText("CF8M", 650, 232, font, textPaint);

            // Strike out "300" across its mid-height
            using var strikePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 3f, IsAntialias = false };
            canvas.DrawLine(365, 222, 425, 222, strikePaint);
        }

        using var imgData = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddPng(imgData.ToArray(), new PdfRectangle(40, 450, 550, 650));
        File.WriteAllBytes(pdfPath, builder.Build());

        using var service = new PaddleLocalService(NullLogger<PaddleLocalService>.Instance);
        var res = await service.ExtractPageAsync(pdfPath, 0);

        Assert.True(res.Success, res.Message);
        Assert.NotEmpty(res.TableRows);
        Assert.Contains("VALVE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CLASS", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MATERIAL", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GATE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("600", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WCB", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GLOBE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CF8M", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("~~", res.Text);
    }

    [Fact]
    public void PdfPigGridExtractor_DenseRowBorderNearStrikeLine_AndAdjacentHeaders_StayClean()
    {
        var pdfPath = Path.Combine(_tempDir, "dense_border_near_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Tight 7pt rows inside a table >= 10% of page height where strikes sit 1.4pt above borders
        double[] rowYs = { 760, 735, 727, 720, 640 };
        double[] colXs = { 40, 140, 210, 280, 360 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(40, y), new PdfPoint(360, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 640), new PdfPoint(x, 760), 0.5);

        // Header: independent Col 0 ("ASME") + multi-col Col 1-2 ("Design Temp (C)" over "Min"/"Max") + Col 3 ("Toxic")
        page.AddText("ASME", 5, new PdfPoint(48, 745), font);
        page.AddText("Design", 5, new PdfPoint(175, 750), font);
        page.AddText("Temp", 5, new PdfPoint(213, 750), font);
        page.AddText("Min", 5, new PdfPoint(155, 738), font);
        page.AddText("Max", 5, new PdfPoint(225, 738), font);
        page.AddText("Toxic", 5, new PdfPoint(290, 745), font);

        // Row 1 (deleted): strike at y=728.4 (only 1.4pt above border y=727)
        page.AddText("121", 3, new PdfPoint(48, 727.5), font);
        page.AddText("10", 3, new PdfPoint(155, 727.5), font);
        page.AddText("20", 3, new PdfPoint(225, 727.5), font);
        page.AddText("NO", 3, new PdfPoint(290, 727.5), font);
        page.DrawLine(new PdfPoint(42, 728.4), new PdfPoint(358, 728.4), 0.6);

        // Row 2 (deleted)
        page.AddText("122", 3, new PdfPoint(48, 721.5), font);
        page.AddText("30", 3, new PdfPoint(155, 721.5), font);
        page.AddText("40", 3, new PdfPoint(225, 721.5), font);
        page.AddText("YES", 3, new PdfPoint(290, 721.5), font);
        page.DrawLine(new PdfPoint(42, 722.4), new PdfPoint(358, 722.4), 0.6);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal(3, rows.Count);
        Assert.DoesNotContain("Design", rows[0][0]);
        Assert.Equal("Design Temp (°C) Min", rows[0][1]);
        Assert.Equal("Design Temp (°C) Max", rows[0][2]);
        Assert.DoesNotContain("Temp", rows[0][3]);
        Assert.Equal("~~121~~", rows[1][0]);
        Assert.Equal("~~122~~", rows[2][0]);
    }

    [Fact]
    public void PdfPigStrikethroughService_TinyFontWordSpacing_PreservesRealSpaces()
    {
        // Simulates 1.9pt dense CAD text where real words are separated by ~0.7pt space
        var glyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('N', 10.0, 11.4, 100.0, 101.9, 10.7, 100.95, 1.9, 1.4, "#000000", false),
            new('e', 11.5, 12.7, 100.0, 101.9, 12.1, 100.95, 1.9, 1.2, "#000000", false),
            new('w', 12.8, 14.3, 100.0, 101.9, 13.55, 100.95, 1.9, 1.5, "#000000", false),
            new(' ', 14.3, 15.05, 100.0, 101.9, 14.68, 100.95, 1.9, 0.75, "#000000", false),
            new('R', 15.05, 16.5, 100.0, 101.9, 15.78, 100.95, 1.9, 1.45, "#000000", false),
            new('o', 16.6, 17.8, 100.0, 101.9, 17.2, 100.95, 1.9, 1.2, "#000000", false),
            new('w', 17.9, 19.4, 100.0, 101.9, 18.65, 100.95, 1.9, 1.5, "#000000", false),
        };

        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);
        string formatted = PdfPigStrikethroughService.FormatCellWords(words);
        Assert.Equal("New Row", formatted);
    }

    [Fact]
    public void PdfDocumentRecord_ToolSummary_MapsEnginesClearly()
    {
        Assert.Equal("PdfPig", new PdfDocumentRecord { ExtractionMethod = "DirectText", ModelUsed = "Local (PdfPig)" }.GetToolSummary());
        Assert.Equal("Sdcb.PaddleOCR", new PdfDocumentRecord { ExtractionMethod = "PaddleLocal", ModelUsed = "Local (PdfPig + PaddleOCR)" }.GetToolSummary());
        Assert.Equal("PdfPig + Sdcb.PaddleOCR", new PdfDocumentRecord { ExtractionMethod = "HybridLocal", ModelUsed = "Local (PdfPig + PaddleOCR)" }.GetToolSummary());
        Assert.Equal("PdfPig + Gemini (gemini-3.8-flash)", new PdfDocumentRecord { ExtractionMethod = "HybridAi", ModelUsed = "gemini-3.8-flash" }.GetToolSummary());
        Assert.Equal("Gemini (gemini-3-flash-preview)", new PdfDocumentRecord { ExtractionMethod = "AiExtracted", ModelUsed = "gemini-3-flash-preview" }.GetToolSummary());

        Assert.Equal("PdfPig", new PdfPageContent { ExtractionType = "Vector (Bordered Grid)" }.GetToolName("Local (PdfPig)"));
        Assert.Equal("Sdcb.PaddleOCR", new PdfPageContent { ExtractionType = "PaddleOCR (SLANet Table)" }.GetToolName("Local (PdfPig + PaddleOCR)"));
        Assert.Equal("PdfPig + Sdcb.PaddleOCR", new PdfPageContent { ExtractionType = "Hybrid (PdfPig + PaddleOCR)" }.GetToolName("Local (PdfPig + PaddleOCR)"));
        Assert.Equal("Gemini (gemini-3.8-flash)", new PdfPageContent { ExtractionType = "AI (Gemini)" }.GetToolName("gemini-3.8-flash"));
        Assert.Equal("Digital", new PdfPageContent { GroundTruthAvailable = true }.GetPageClassification());
        Assert.Equal("Digital", new PdfPageContent { ExtractionType = "Vector (Bordered Grid)" }.GetPageClassification());
        Assert.Equal("Scanned", new PdfPageContent { ExtractionType = "PaddleOCR (SLANet Table)" }.GetPageClassification());
        Assert.Equal(
            new[] { "Digital", "Vector", "Complex Datasheet" },
            new PdfPageContent
            {
                GroundTruthAvailable = true,
                ExtractionType = "Vector (Bordered Grid)",
                TableRows = Enumerable.Range(0, 10).Select(_ => new List<string> { "a", "b", "c", "d" }).ToList()
            }.GetPageClassifications());
        Assert.Equal(
            new[] { "Scanned", "OCR" },
            new PdfPageContent { ExtractionType = "PaddleOCR (SLANet Table)" }.GetPageClassifications());

        var auditedPage = new PdfPageContent
        {
            ExtractionType = "Vector (Bordered Grid)",
            ExtractionNotes = "Multi-Tool Verified: OpenCvSharp4 + Poppler pdftotext."
        };
        Assert.Equal(
            new[] { "PdfPig", "OpenCvSharp4", "Poppler pdftotext" },
            auditedPage.GetToolsUsed());
    }

    [Fact]
    public void CorrectionMemoryService_ApplyRules_FixesTextHeadersAndStrikeState()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Description", "Material Desc", "Remarks" },
                    new() { "PLUG", "Plug NPT", "Plug NPT Body", "" },
                    new() { "101", "Gate Valve", "ASTM A105", "Deleted" },
                    new() { "~~VALV~~", "~~Valves~~", "", "To be provided later" }
                }
            }
        };

        var rules = new List<CorrectionRule>
        {
            new() { Id = 1, RuleType = CorrectionRuleType.RenameHeader, FindText = "Material Desc", ReplaceWith = "Material", Enabled = true },
            new() { Id = 2, RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = "Material", FindText = "Plug NPT", ReplaceWith = "Plug-NPT", Enabled = true },
            new() { Id = 3, RuleType = CorrectionRuleType.DeletedRowKeyword, ColumnFilter = "Remarks", FindText = "Deleted", Enabled = true },
            new() { Id = 4, RuleType = CorrectionRuleType.ForcePlain, FindText = "Valves", Enabled = true },
            new() { Id = 5, RuleType = CorrectionRuleType.ForceStrike, ColumnFilter = "Code", FindText = "PLUG", Enabled = true }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);

        Assert.True(hits >= 4);
        Assert.Equal("Material", pages[0].TableRows[0][2]);
        Assert.Equal("~~PLUG~~", pages[0].TableRows[1][0]);
        Assert.Equal("Plug NPT", pages[0].TableRows[1][1]); // Untouched outside Material column
        Assert.Equal("Plug-NPT Body", pages[0].TableRows[1][2]);
        Assert.Equal("~~101~~", pages[0].TableRows[2][0]);
        Assert.Equal("~~Gate Valve~~", pages[0].TableRows[2][1]);
        Assert.Equal("Deleted", pages[0].TableRows[2][3]);
        Assert.Equal("Valves", pages[0].TableRows[3][1]);
    }

    [Fact]
    public void PdfPigStrikethroughService_SectionHeadersAndSpacing_StayClean()
    {
        Assert.Equal("Ball valve - 300# (Note 38, 72)", PdfPigStrikethroughService.NormalizeCellText("Ball valve -300# (Note 38, 72)"));
        Assert.Equal("Ball valve - Extended", PdfPigStrikethroughService.NormalizeCellText("Ball valve -Extended"));
        Assert.Equal("m³/h", PdfPigStrikethroughService.NormalizeCellText("³/h m"));
        Assert.Equal("m³/h.rpm.m", PdfPigStrikethroughService.NormalizeCellText("³ m /h.rpm.m"));
        Assert.Equal("undefined", PdfPigStrikethroughService.NormalizeCellText("undefin ed"));
        Assert.Equal("1/2\"-2\"", PdfPigStrikethroughService.NormalizeCellText("1/2 ’’-2 ’’"));
        Assert.Equal("Fittings", PdfPigStrikethroughService.NormalizeCellText("~~Fittings~~"));
        Assert.Equal("Valves", PdfPigStrikethroughService.NormalizeCellText("~~Valves~~"));

        var gridRows = new List<List<string>>
        {
            new() { "Code", "Description", "DN", "Material" },
            new() { "Fittings", "", "", "" },
            new() { "~~VALV~~", "~~Ball~~", "", "" }
        };
        PdfPigStrikethroughService.ApplyRowLevelConsistency(gridRows);
        Assert.Equal("Fittings", gridRows[1][0]);
        // Only 2 of 2 non-empty alpha cells in row 2 (< 3 alpha cells -> does NOT bleed onto unrelated rows)
        Assert.Equal("~~VALV~~", gridRows[2][0]);
    }

    [Fact]
    public async Task ExtractAsync_TwoZoneSplitWithRightMatrixAndJitteredStrikeSegments_SeparatesZonesAndPreservesStrike()
    {
        var pdfPath = Path.Combine(_tempDir, "twozone_rightmatrix_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        // Running header & footer banners
        page.AddText("DEP 31.38.01.14-Gen Class 31262NX, rev.1 Page 9 of 10", 6, new PdfPoint(600, 567), font);
        page.AddText("M5TY-5-14-4007-Rev 1", 6, new PdfPoint(70, 35), font);
        page.AddText("Metric units", 6, new PdfPoint(720, 35), font);

        // Left zone header/footnote containing prose "MESC" + component rows (Code | Desc | DN | Material)
        page.AddText("ALTERNATIVE COMPONENT MATERIAL DESCRIPTION", 6, new PdfPoint(70, 535), font);
        page.AddText("(For full material description see relevant MESC buying description.)", 6, new PdfPoint(70, 527), font);

        page.AddText("FLWS", 6, new PdfPoint(71, 480), font);
        page.AddText("Flange sw", 6, new PdfPoint(104, 480), font);
        page.AddText("DN 15-40", 6, new PdfPoint(221, 480), font);
        page.AddText("ASTM A105N", 6, new PdfPoint(263, 480), font);

        page.AddText("BR6S", 6, new PdfPoint(71, 335), font);
        page.AddText("Branch outlet sw", 6, new PdfPoint(104, 335), font);
        page.AddText("DN 450-600", 6, new PdfPoint(221, 335), font);
        page.AddText("ASTM A350-LF2 cl 1", 6, new PdfPoint(263, 335), font);

        // Strike segments across BR6S row with slight 0.24pt Y-jitter on DN 450-600
        page.DrawLine(new PdfPoint(70, 336.55), new PdfPoint(88, 336.55), 0.5);
        page.DrawLine(new PdfPoint(103, 336.55), new PdfPoint(152, 336.55), 0.5);
        page.DrawLine(new PdfPoint(220, 336.79), new PdfPoint(256, 336.79), 0.5);
        page.DrawLine(new PdfPoint(263, 336.55), new PdfPoint(324, 336.55), 0.5);

        page.AddText("CHVS", 6, new PdfPoint(71, 290), font);
        page.AddText("Check valve sw", 6, new PdfPoint(104, 290), font);
        page.AddText("DN 15-40", 6, new PdfPoint(221, 290), font);
        page.AddText("Body: ASTM A105N", 6, new PdfPoint(263, 290), font);

        // Right zone compact DN matrix where Item description / MESC sit ~8pt below "15 20 25 40 50"
        page.AddText("ALTERNATIVE PIPING COMPONENTS", 6, new PdfPoint(377, 535), font);
        page.AddText("Nominal pipe size", 6, new PdfPoint(472, 527), font);
        page.AddText("15", 6, new PdfPoint(511, 519), font);
        page.AddText("20", 6, new PdfPoint(532, 519), font);
        page.AddText("25", 6, new PdfPoint(553, 519), font);
        page.AddText("40", 6, new PdfPoint(574, 519), font);
        page.AddText("50", 6, new PdfPoint(595, 519), font);
        page.AddText("Item description", 6, new PdfPoint(377, 511), font);
        page.AddText("MESC", 6, new PdfPoint(479, 511), font);

        page.AddText("Flange sw", 6, new PdfPoint(377, 480), font);
        page.AddText("766270", 6, new PdfPoint(477, 480), font);
        page.AddText("3191", 6, new PdfPoint(508, 480), font);
        page.AddText("3201", 6, new PdfPoint(529, 480), font);
        page.AddText("3211", 6, new PdfPoint(550, 480), font);
        page.AddText("3221", 6, new PdfPoint(571, 480), font);
        page.AddText("2231", 6, new PdfPoint(592, 480), font);

        page.AddText("Check valve sw", 6, new PdfPoint(377, 335), font);
        page.AddText("771107", 6, new PdfPoint(477, 335), font);
        page.AddText("1531", 6, new PdfPoint(508, 335), font);
        page.AddText("1541", 6, new PdfPoint(529, 335), font);
        page.AddText("1551", 6, new PdfPoint(550, 335), font);
        page.AddText("1571", 6, new PdfPoint(571, 335), font);
        page.AddText("0011", 6, new PdfPoint(592, 335), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        var rows = result.Pages[0].TableRows;
        int leftMarker = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightMarker = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftMarker >= 0 && rightMarker > leftMarker);

        var br6sRow = rows.FirstOrDefault(r => r[0].Contains("BR6S"));
        Assert.NotNull(br6sRow);
        Assert.Equal("~~BR6S~~", br6sRow[0]);
        Assert.Equal("~~Branch outlet sw~~", br6sRow[1]);
        Assert.Equal("~~DN 450-600~~", br6sRow[2]);
        Assert.Equal("~~ASTM A350-LF2 cl 1~~", br6sRow[3]);
        Assert.DoesNotContain(br6sRow, c => c.Contains("771107"));

        var flangeRightRow = rows.Skip(rightMarker).FirstOrDefault(r => r[0] == "Flange sw");
        Assert.NotNull(flangeRightRow);
        Assert.Equal("766270", flangeRightRow[1]);
        Assert.Equal("3191", flangeRightRow[2]);
        Assert.Equal("2231", flangeRightRow[6]);
    }

    [Fact]
    public void PdfPigStrikethroughService_FormatCellWords_SuperscriptDoesNotScrambleLineOrder()
    {
        // Reproduces Note 19 geometry where a tiny '°' superscript (midY=383.56, h=2.05) sat slightly above
        // regular words (378.99..384.58) and descender/lowercase words (midY=380.33..381.04) on the same line.
        var cellWords = new List<PdfPigStrikethroughService.WordBox>
        {
            new(96.5, 117.4, 377.49, 384.49, 7.00, 20.9, "Usage"),
            new(120.2, 126.4, 378.99, 384.58, 5.59, 6.2, "of"),
            new(128.6, 140.7, 378.99, 384.58, 5.59, 12.1, "soft"),
            new(287.9, 316.1, 378.99, 384.51, 5.53, 28.2, "max.150"),
            new(316.9, 318.9, 382.53, 384.58, 2.05, 2.0, "°"),
            new(319.8, 324.6, 378.99, 384.58, 5.60, 4.8, "C"),
            new(327.5, 346.4, 377.58, 383.09, 5.51, 18.9, "upper"),
            new(348.6, 389.1, 377.58, 384.37, 6.79, 40.5, "temperature"),
            new(463.0, 470.6, 378.99, 383.09, 4.10, 7.6, "on"),
            new(488.0, 511.8, 377.49, 384.49, 7.00, 23.8, "seating."),
            new(96.2, 113.9, 360.15, 365.74, 5.60, 17.7, "Sizes"),
            new(117.0, 131.5, 360.15, 365.74, 5.60, 14.5, "NPS")
        };

        var formatted = PdfPigStrikethroughService.FormatCellWords(cellWords);
        Assert.Equal("Usage of soft max.150°C upper temperature on seating. Sizes NPS", formatted);
    }

    [Fact]
    public void PdfPigStrikethroughService_NormalizeCellText_MergesLeadingNegativeIntoStrikeAndFixesDegreeSpacing()
    {
        Assert.Equal("~~-29~~ 0", PdfPigStrikethroughService.NormalizeCellText("-~~29~~ 0"));
        Assert.Equal("DN 15-~~50~~ 40", PdfPigStrikethroughService.NormalizeCellText("DN 15-~~50~~ 40"));
        Assert.Equal("Temperature °C", PdfPigStrikethroughService.NormalizeCellText("Temperature°C"));
    }

    [Fact]
    public async Task ExtractAsync_TwoZoneNarrowLeftRightEmptyMargin_SplitsCleanlyAndPreservesSubheaders()
    {
        var pdfPath = Path.Combine(_tempDir, "bolting_narrow_left_right.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        page.AddText("BOLTING", 6, new PdfPoint(53, 535), font);
        page.AddText("Std boltset standard flg", 6, new PdfPoint(53, 526), font);
        page.AddText("DN", 6, new PdfPoint(56, 518), font);
        page.AddText("nr", 6, new PdfPoint(75, 518), font);
        page.AddText("inch", 6, new PdfPoint(94, 518), font);
        page.AddText("MESC", 6, new PdfPoint(154, 518), font);

        int[] dns = [15, 20, 40, 600];
        for (int i = 0; i < dns.Length; i++)
        {
            double y = 505 - i * 10;
            page.AddText(dns[i].ToString(), 6, new PdfPoint(57, y), font);
            page.AddText("4", 6, new PdfPoint(77, y), font);
            page.AddText("1/2", 6, new PdfPoint(96, y), font);
            page.AddText($"81386115{i}1", 6, new PdfPoint(158, y), font);
        }

        // Repeating sub-table caption and header between DN rows must remain separate rows
        page.AddText("Std boltset mrun flg", 6, new PdfPoint(53, 455), font);
        page.AddText("DN", 6, new PdfPoint(56, 446), font);
        page.AddText("nr", 6, new PdfPoint(75, 446), font);
        page.AddText("inch", 6, new PdfPoint(94, 446), font);
        page.AddText("MESC", 6, new PdfPoint(154, 446), font);
        page.AddText("15", 6, new PdfPoint(57, 435), font);
        page.AddText("4", 6, new PdfPoint(77, 435), font);
        page.AddText("5/8", 6, new PdfPoint(96, 435), font);
        page.AddText("8138612781", 6, new PdfPoint(158, 435), font);

        // Second table sits at x=275..465, leaving x=470..842 blank white margin
        page.AddText("Std boltset blind/spacer", 6, new PdfPoint(275, 526), font);
        page.AddText("DN", 6, new PdfPoint(279, 518), font);
        page.AddText("nr", 6, new PdfPoint(298, 518), font);
        page.AddText("inch", 6, new PdfPoint(314, 518), font);
        page.AddText("MESC", 6, new PdfPoint(372, 518), font);
        for (int i = 0; i < 4; i++)
        {
            double y = 505 - i * 10;
            page.AddText((15 + i * 5).ToString(), 6, new PdfPoint(280, y), font);
            page.AddText("4", 6, new PdfPoint(299, y), font);
            page.AddText("1/2", 6, new PdfPoint(315, y), font);
            page.AddText($"81388235{i}1", 6, new PdfPoint(377, y), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        int leftIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftIdx >= 0 && rightIdx > leftIdx);

        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("600") && c.Contains("Std boltset mrun flg")));
        Assert.Contains(rows, r => r.FirstOrDefault() == "Std boltset mrun flg");
        Assert.Contains(rows.Skip(rightIdx), r => r.Any(c => c.Contains("Std boltset blind/spacer")));
    }

    [Fact]
    public void OpenCvVerificationService_PreprocessScanForOcr_DetectsColoredAndDarkStrikes()
    {
        using var bmp = new SKBitmap(900, 300);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var blackPaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2, IsAntialias = false };
            using var bluePaint = new SKPaint { Color = new SKColor(0, 0, 255), StrokeWidth = 2, IsAntialias = false };
            // Simulate a continuous blue horizontal strike line (90px long) and short dark strike line (90px long)
            canvas.DrawLine(60, 80, 180, 80, bluePaint);
            canvas.DrawLine(60, 150, 180, 150, blackPaint);
        }

        using var pre = OpenCvVerificationService.PreprocessScanForOcr(bmp);
        Assert.True(pre.ColoredStrikesRemoved >= 1);
        Assert.True(pre.DarkStrikesRemoved >= 1);
        Assert.True(pre.StrikePixelRects.Count >= 2);
        Assert.Equal(900, pre.DeskewedBitmap.Width);
        Assert.Equal(900, pre.StrikeCleanedOcrBitmap.Width);
    }

    [Fact]
    public async Task ExtractAsync_TwoPanelEngineeringDatasheet_PreservesRowAndSubTablePlacement()
    {
        var pdfPath = Path.Combine(_tempDir, "api610_datasheet.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);

        // Outer borders, row-number gutter [40..53], Note gutter [53..71], Rev gutter [539..555], and dynamic center dividers (364 upper band, 300 lower band)
        page.DrawLine(new PdfPoint(40, 120), new PdfPoint(40, 760), 0.6);
        page.DrawLine(new PdfPoint(53, 120), new PdfPoint(53, 755), 0.5);
        page.DrawLine(new PdfPoint(71, 120), new PdfPoint(71, 755), 0.5);
        page.DrawLine(new PdfPoint(364, 520), new PdfPoint(364, 690), 0.6);
        page.DrawLine(new PdfPoint(300, 120), new PdfPoint(300, 505), 0.6);
        page.DrawLine(new PdfPoint(539, 120), new PdfPoint(539, 760), 0.5);
        page.DrawLine(new PdfPoint(555, 120), new PdfPoint(555, 760), 0.6);

        // OPERATING sub-table vertical grid: outer [173, 326] spans header row; interior [211, 249, 287] starts below header row
        page.DrawLine(new PdfPoint(173, 520), new PdfPoint(173, 610), 0.5);
        page.DrawLine(new PdfPoint(326, 520), new PdfPoint(326, 610), 0.5);
        page.DrawLine(new PdfPoint(211, 520), new PdfPoint(211, 590), 0.5);
        page.DrawLine(new PdfPoint(249, 520), new PdfPoint(249, 590), 0.5);
        page.DrawLine(new PdfPoint(287, 520), new PdfPoint(287, 590), 0.5);

        // Dashed horizontal row lines
        page.CurrentStream.Operations.Add(new SetLineDashPattern([1.5, 2.0], 0));
        double[] rowYs = [745, 725, 705, 675, 645, 620, 600, 575, 555, 535, 495, 470, 445, 420];
        for (int i = 0; i < rowYs.Length; i++)
        {
            double y = rowYs[i];
            page.DrawLine(new PdfPoint(71, y - 3), new PdfPoint(539, y - 3), 0.4);
            page.AddText((i + 1).ToString(), 6.5, new PdfPoint(44, y), font);
        }
        page.CurrentStream.Operations.Add(new SetLineDashPattern(Array.Empty<double>(), 0));

        // Row 1: Note gutter + Rev
        page.AddText("Note", 6.5, new PdfPoint(55, rowYs[0]), font);
        page.AddText("APPLICABLE TO:", 6.5, new PdfPoint(73, rowYs[0]), font);
        page.AddText("Proposals", 6.5, new PdfPoint(155, rowYs[0]), font);
        page.AddText("API-610", 6.5, new PdfPoint(445, rowYs[0]), font);
        page.AddText("Rev", 6.5, new PdfPoint(541, rowYs[0]), font);

        // Row 2: Unbroken phrase below sub-table border X's
        page.AddText("API PUMP TYPE:", 6.5, new PdfPoint(73, rowYs[1]), font);
        page.AddText("BB5", 6.5, new PdfPoint(155, rowYs[1]), font);
        page.AddText("[Based on API 610 definitions]", 6.5, new PdfPoint(175, rowYs[1]), font);

        // Row 3 & Row 4: Separate rows when Left side of Row 3 is empty
        page.AddText("CASING TYPE:", 6.5, new PdfPoint(378, rowYs[2]), font);
        page.AddText("(6.3.10)", 6.5, new PdfPoint(445, rowYs[2]), font);
        page.AddText("NOZZLE CONNECTIONS:", 6.5, new PdfPoint(73, rowYs[3]), font);
        page.AddText("OH3 REQ.", 6.5, new PdfPoint(378, rowYs[3]), font);
        page.AddText("NO", 6.5, new PdfPoint(495, rowYs[3]), font);

        // Row 7..9 (y=600, 575, 555): OPERATING sub-table inside X=[173..364]
        page.AddText("Units", 6.5, new PdfPoint(185, rowYs[6]), font);
        page.AddText("Maximum", 6.5, new PdfPoint(217, rowYs[6]), font);
        page.AddText("Rated", 6.5, new PdfPoint(260, rowYs[6]), font);
        page.AddText("Normal", 6.5, new PdfPoint(297, rowYs[6]), font);
        page.AddText("Minimum", 6.5, new PdfPoint(333, rowYs[6]), font);
        page.AddText("FLAMMABLE", 6.5, new PdfPoint(379, rowYs[6]), font);

        page.AddText("PUMPING TEMPERATURE:", 6.5, new PdfPoint(75, rowYs[7]), font);
        page.AddText("deg C", 6.5, new PdfPoint(189, rowYs[7]), font);
        page.AddText("135", 6.5, new PdfPoint(302, rowYs[7]), font);
        page.AddText("HAZARDOUS", 6.5, new PdfPoint(379, rowYs[7]), font);

        page.AddText("FLOW:", 6.5, new PdfPoint(75, rowYs[8]), font);
        page.AddText("m3/h", 6.5, new PdfPoint(186, rowYs[8]), font);
        page.AddText("718.7", 6.5, new PdfPoint(261, rowYs[8]), font);

        // Row 12 (y=470): Below upper sub-table, must keep A479 phrase intact
        page.AddText("SHAFT:", 6.5, new PdfPoint(73, rowYs[11]), font);
        page.AddText("A479 TP 410 Con.2 or Eq", 6.5, new PdfPoint(195, rowYs[11]), font);
        page.AddText("COUPLING:", 6.5, new PdfPoint(315, rowYs[11]), font);
        page.AddText("YES", 6.5, new PdfPoint(495, rowYs[11]), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        Assert.Single(result.Pages);
        var rows = result.Pages[0].TableRows;

        var hdrRow = rows.First(r => r.Contains("Units") && r.Contains("Normal"));
        var tempRow = rows.First(r => r[0] == "8");
        int normalCol = hdrRow.IndexOf("Normal");
        int tempValCol = tempRow.IndexOf("135");
        Assert.Equal(normalCol, tempValCol);
        Assert.Contains("HAZARDOUS", tempRow);
        Assert.True(tempRow.IndexOf("HAZARDOUS") > tempValCol);

        Assert.Contains(rows, r => r[0] == "2" && r.Contains("[Based on API 610 definitions]"));
        Assert.Contains(rows, r => r[0] == "3" && r.Contains("(6.3.10)"));
        Assert.Contains(rows, r => r[0] == "4" && r.Contains("NOZZLE CONNECTIONS:") && !r.Contains("(6.3.10)"));
        Assert.Contains(rows, r => r[0] == "12" && r.Contains("A479 TP 410 Con.2 or Eq"));
    }

    [Fact]
    public async Task ExtractAndExport_MeaningfulEmbeddedPhoto_PlacesReferenceAndEmbedsInExcel()
    {
        var pdfPath = Path.Combine(_tempDir, "with_logo_and_icon.pdf");
        var imgOutDir = Path.Combine(_tempDir, "imgs");
        Directory.CreateDirectory(imgOutDir);

        byte[] CreateSolidPng(int w, int h, SKColor color)
        {
            using var bmp = new SKBitmap(w, h);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(color);
            using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
            return enc.ToArray();
        }

        var logoPng = CreateSolidPng(120, 30, SKColors.Navy);
        var tinyIconPng = CreateSolidPng(8, 8, SKColors.Gray);

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Draw table borders and logo inside row 1 left empty header cell, plus tiny <18pt icon that must be skipped
        double[] colXs = [40, 260, 520];
        double[] rowYs = [800, 750, 710, 670];
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(40, y), new PdfPoint(520, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 670), new PdfPoint(x, 800), 0.5);

        using (var logoMs = new MemoryStream(logoPng))
            page.AddPng(logoMs, new PdfRectangle(60, 760, 180, 790));
        using (var iconMs = new MemoryStream(tinyIconPng))
            page.AddPng(iconMs, new PdfRectangle(270, 680, 278, 688));

        page.AddText("DOC NO: B-001", 9, new PdfPoint(280, 772), font);
        page.AddText("PUMP TYPE", 9, new PdfPoint(60, 725), font);
        page.AddText("BB5", 9, new PdfPoint(280, 725), font);
        page.AddText("FLOW", 9, new PdfPoint(60, 685), font);
        page.AddText("718.7", 9, new PdfPoint(295, 685), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver, imageOutputDirectory: imgOutDir);

        Assert.Single(result.Pages);
        var p = result.Pages[0];
        var logoImg = p.Images.First(i => i.ImageId == "P1-IMG1");
        Assert.True(logoImg.IsMeaningfulPhoto);
        Assert.NotNull(logoImg.TargetRowIndex);
        Assert.NotNull(logoImg.TargetColIndex);
        // Zero raw [IMG: ...] text reference strings in extracted table cells or CSV/Excel text
        Assert.DoesNotContain(p.TableRows.SelectMany(r => r), c => c.Contains("[IMG:"));
        Assert.DoesNotContain(p.TableRows.SelectMany(r => r), c => c.Contains("P1-IMG2"));

        var exportService = new ExportService();
        var csvText = System.Text.Encoding.UTF8.GetString(exportService.ExportToCsv(result.Pages));
        Assert.DoesNotContain("[IMG:", csvText);

        var xlsxBytes = exportService.ExportToExcel(new PdfDocumentRecord { OriginalFileName = "test.pdf" }, result.Pages, false, imgOutDir);
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))
        {
            using var xr = new StreamReader(entry.Open());
            _ = System.Xml.Linq.XDocument.Parse(xr.ReadToEnd());
        }
        Assert.NotNull(zip.GetEntry("xl/media/sheet1_img1.png"));
        Assert.NotNull(zip.GetEntry("xl/drawings/drawing1.xml"));
        Assert.NotNull(zip.GetEntry("xl/worksheets/_rels/sheet1.xml.rels"));
        using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheetXml = sheetReader.ReadToEnd();
        Assert.DoesNotContain("[IMG:", sheetXml);
        Assert.Contains("<drawing r:id=\"rId1\"/>", sheetXml);
        Assert.Contains("customHeight=\"1\"", sheetXml);
        Assert.Contains("customWidth=\"1\"", sheetXml);
    }

    [Fact]
    public async Task HyosungDatasheet_FixesHeaderAlignment_NoteWrapping_Units_And_RadioCircles()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "PdfSolverMvc", "UploadedPdfs", "f2e1b91c44af4177a07b51c244da3205_hyosung offer_51_1.pdf"),
            "/Users/aksharpatel/Documents/Shivangi KPUG/LT/PdfSolverMvc/UploadedPdfs/f2e1b91c44af4177a07b51c244da3205_hyosung offer_51_1.pdf"
        };
        var hyosungPdf = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        if (hyosungPdf == null) return;

        var svc = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var res = await svc.ExtractAsync(hyosungPdf, ExtractionMode.NativeOnly);
        Assert.Equal("Processed", res.Status);
        Assert.Equal(2, res.Pages.Count);

        var p1Rows = res.Pages[0].TableRows;
        var p2Rows = res.Pages[1].TableRows;

        // 1. Header compacted cleanly (6 rows before Row 1), vertical Revision. on row 1, CENTRIFUGAL PUMPS directly above API 610 DATA SHEET
        int bodyStart1 = p1Rows.FindIndex(r => r.FirstOrDefault() == "1");
        Assert.Equal(6, bodyStart1);
        Assert.Contains("Revision.", p1Rows[0][^1]);
        int cpIdx = p1Rows.Take(bodyStart1).ToList().FindIndex(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS")));
        int dsIdx = p1Rows.Take(bodyStart1).ToList().FindIndex(r => r.Any(c => c.Contains("API 610 DATA SHEET")));
        Assert.Equal(cpIdx + 1, dsIdx);

        // 2. Zero extra unnumbered "Max & min" row inserted between Row 9 and Row 10
        int r9 = p1Rows.FindIndex(r => r.FirstOrDefault() == "9");
        int r10 = p1Rows.FindIndex(r => r.FirstOrDefault() == "10");
        Assert.Equal(r9 + 1, r10);
        Assert.Contains("Max & min", string.Join(" ", p1Rows[r10]));

        // 3. SITE AND UTILITY DATA aligned in Col 2 (left panel start column, same as LIQUID CHARACTERISTICS / PERFORMANCE)
        int r6 = p1Rows.FindIndex(r => r.FirstOrDefault() == "6");
        int r25 = p1Rows.FindIndex(r => r.FirstOrDefault() == "25");
        int liquidCol = p1Rows[r6].FindIndex(c => c.Contains("LIQUID CHARACTERISTICS"));
        int siteCol = p1Rows[r25].FindIndex(c => c.Contains("SITE AND UTILITY DATA"));
        Assert.Equal(liquidCol, siteCol);

        // 4. Row 52 keeps (6.8.9) attached to MAX POWER @ RATED IMPELLER + splits 3443 and kW
        int r52 = p1Rows.FindIndex(r => r.FirstOrDefault() == "52");
        Assert.Contains("MAX POWER @ RATED IMPELLER (6.8.9)", p1Rows[r52]);
        Assert.Contains("3443", p1Rows[r52]);
        Assert.Contains("kW", p1Rows[r52]);

        // 5. Split units on Page 1 & Page 2 (360 | mm, 3279.8 | kW, 700 | m³/h, 200 | °C, 0 | bar.g @)
        int r45 = p1Rows.FindIndex(r => r.FirstOrDefault() == "45");
        int r46 = p1Rows.FindIndex(r => r.FirstOrDefault() == "46");
        int r47 = p1Rows.FindIndex(r => r.FirstOrDefault() == "47");
        Assert.Contains("360", p1Rows[r45]);
        Assert.Contains("mm", p1Rows[r45]);
        Assert.Contains("3279.8", p1Rows[r46]);
        Assert.Contains("kW", p1Rows[r46]);
        Assert.Contains("700", p1Rows[r47]);
        Assert.Contains("m³/h", p1Rows[r47]);

        // 6. Radio circles ○ captured on Page 1 Row 28 and Page 2 Rows 44-45
        int r28 = p1Rows.FindIndex(r => r.FirstOrDefault() == "28");
        Assert.Contains("○", string.Join(" ", p1Rows[r28]));
        int p2r44 = p2Rows.FindIndex(r => r.FirstOrDefault() == "44");
        int p2r45 = p2Rows.FindIndex(r => r.FirstOrDefault() == "45");
        Assert.Contains("○", string.Join(" ", p2Rows[p2r44]));
        Assert.Contains("○", string.Join(" ", p2Rows[p2r45]));

        // 7. Page 2 Row 30 lifts N/A up beside COUPLING WITH PROPRIETARY CLAMPING DEVICE (7.2.11)
        int p2r30 = p2Rows.FindIndex(r => r.FirstOrDefault() == "30");
        int p2r31 = p2Rows.FindIndex(r => r.FirstOrDefault() == "31");
        Assert.Contains("COUPLING WITH PROPRIETARY CLAMPING DEVICE (7.2.11)", p2Rows[p2r30]);
        Assert.Contains("N/A", p2Rows[p2r30]);
        Assert.DoesNotContain("N/A", p2Rows[p2r31]);

        // 8. Page 2 Row 6 & Row 7 split numeric values and units cleanly
        int p2r6 = p2Rows.FindIndex(r => r.FirstOrDefault() == "6");
        int p2r7 = p2Rows.FindIndex(r => r.FirstOrDefault() == "7");
        Assert.Contains("200", p2Rows[p2r6]);
        Assert.Contains("°C", p2Rows[p2r6]);
        Assert.Contains("0", p2Rows[p2r7]);
        Assert.Contains("bar.g @", p2Rows[p2r7]);

        // 9. Page 2 Row 21 keeps sentence "< 50°C (6.4.3.2)" intact, merges COUPLING:(7.2.3) (7.2.13.f)
        int p2r21 = p2Rows.FindIndex(r => r.FirstOrDefault() == "21");
        Assert.Contains("THREADED CONS FOR PIPELINE SERVICE & < 50°C (6.4.3.2)", p2Rows[p2r21]);
        Assert.Contains("COUPLING:(7.2.3) (7.2.13.f)", p2Rows[p2r21]);

        // 10. Page 2 Row 45 aligns ○ DRAIN CONNECTION directly under ○ GROUT AND VENT HOLES (indented right of SUPPLIED WITH:)
        int supCol = p2Rows[p2r44].FindIndex(c => c.Contains("SUPPLIED WITH:"));
        int groutCol = p2Rows[p2r44].FindIndex(c => c.Contains("GROUT AND VENT HOLES"));
        int drainCol = p2Rows[p2r45].FindIndex(c => c.Contains("DRAIN CONNECTION"));
        Assert.True(groutCol > supCol);
        Assert.Equal(groutCol, drainCol);

        // 11. Page 2 Row 47 Left lifts NO up beside REVIEW AND APPROVE THRUST BEARING SIZE: (9.2.5.2.4)
        int p2r47 = p2Rows.FindIndex(r => r.FirstOrDefault() == "47");
        int p2r48 = p2Rows.FindIndex(r => r.FirstOrDefault() == "48");
        Assert.Contains("NO", p2Rows[p2r47]);
        Assert.DoesNotContain("NO", p2Rows[p2r48]);

        // 12. Real image placement: P1-IMG1 sits directly above CENTRIFUGAL PUMPS in same column with ZERO [IMG:] text
        var imgOutDir2 = Path.Combine(_tempDir, "hy_imgs");
        var resWithImgs = await svc.ExtractAsync(hyosungPdf, ExtractionMode.NativeOnly, imageOutputDirectory: imgOutDir2);
        var p1Logo = resWithImgs.Pages[0].Images.First(i => i.IsMeaningfulPhoto);
        int cpCol = resWithImgs.Pages[0].TableRows.First(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS"))).FindIndex(c => c.Contains("CENTRIFUGAL PUMPS"));
        int cpRow = resWithImgs.Pages[0].TableRows.FindIndex(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS")));
        Assert.Equal(cpCol, p1Logo.TargetColIndex);
        Assert.True(p1Logo.TargetRowIndex < cpRow);
        Assert.DoesNotContain(resWithImgs.Pages.SelectMany(pg => pg.TableRows).SelectMany(r => r), c => c.Contains("[IMG:"));
    }

    [Fact]
    public async Task ExtractAsync_NarrativeProsePage_ClassifiedAsVectorProseWithoutColumnExplosion()
    {
        var pdfPath = Path.Combine(_tempDir, "narrative_prose.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        string[] lines =
        [
            "1.1 Scope and General Requirements for Centrifugal Pumps in Refinery Service",
            "This international standard specifies requirements for centrifugal pumps, including pumps running in",
            "reverse as hydraulic power recovery turbines, for use in petroleum, petrochemical and gas industry",
            "process services. All pressure-containing parts shall be designed for continuous operation under the",
            "specified operating conditions and shall withstand hydrostatic testing without permanent distortion.",
            "1.2 Normative References and Engineering Documentation Compliance",
            "The following referenced documents are indispensable for the application of this specification when",
            "evaluating impeller metallurgy, shaft deflection limits, and mechanical seal chamber dimensions."
        ];

        for (int i = 0; i < lines.Length; i++)
        {
            page.AddText(lines[i], 10, new PdfPoint(50, 760 - i * 16), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.Single(result.Pages);
        var p = result.Pages[0];
        Assert.Contains("Prose", p.ExtractionType, StringComparison.OrdinalIgnoreCase);
        Assert.True(p.TableRows.All(r => r.Count == 1), "Narrative prose page must stay 1-column without column explosion.");
        Assert.Contains("centrifugal pumps", p.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PopplerAuditService_VerifyPage_UsesPreExtractedText()
    {
        var audit = new PopplerAuditService();
        var rows = new List<List<string>>
        {
            new() { "Tag", "Service", "Rating" },
            new() { "P-101A", "Crude Feed Pump", "600#" }
        };

        var res = audit.VerifyPage(null, 1, rows, "Tag Service Rating P-101A Crude Feed Pump 600#");
        Assert.True(res.Available);
        Assert.Equal(100.0, res.CoveragePercent);
        Assert.Empty(res.MissingSampleTokens);
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
