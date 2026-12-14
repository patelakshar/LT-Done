using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

// Database record for an uploaded PDF and its extracted text/table JSON.
public class PdfDocumentRecord
{
    public int Id { get; set; }

    [Required]
    [MaxLength(260)]
    public string OriginalFileName { get; set; } = string.Empty;

    [Required]
    [MaxLength(260)]
    public string StoredFileName { get; set; } = string.Empty;

    public long FileSizeBytes { get; set; }

    public int PageCount { get; set; }

    /// <summary>
    /// DirectText, PaddleLocal, HybridLocal, HybridAi, AiExtracted, ScannedOnly, or Failed
    /// </summary>
    [MaxLength(50)]
    public string ExtractionMethod { get; set; } = "DirectText";

    /// <summary>
    /// Processed, PartialScanned, or Error
    /// </summary>
    [MaxLength(50)]
    public string Status { get; set; } = "Processed";

    public DateTime UploadedAtUtc { get; set; } = DateTime.UtcNow;

    public string RawExtractedText { get; set; } = string.Empty;

    /// <summary>
    /// JSON array of per-page extracted content objects.
    /// </summary>
    public string PageTextsJson { get; set; } = "[]";

    /// <summary>
    /// Extraction mode: NativeOnly, TokenSaver (default), or FullAi.
    /// </summary>
    public ExtractionMode Mode { get; set; } = ExtractionMode.TokenSaver;

    /// <summary>
    /// Name of the active Gemini model (e.g., "gemini-3.8-flash").
    /// </summary>
    public string? ActiveGeminiModel { get; set; }

    /// <summary>
    /// Actual model used for extraction ("gemini-3.8-flash", "gemini-3.5-flash-lite", or "Local (PdfPig)" when 0 AI calls were made).
    /// </summary>
    [MaxLength(100)]
    public string ModelUsed { get; set; } = "Local (PdfPig)";

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int ThinkingTokens { get; set; }

    public int TotalTokens { get; set; }

    public string? CustomPrompt { get; set; }

    public string? AiSolution { get; set; }

    public string? Notes { get; set; }

    /// <summary>
    /// Human-readable name of the extraction library/engine(s) used (e.g. PdfPig, Sdcb.PaddleOCR, Gemini).
    /// </summary>
    public string GetToolSummary()
    {
        if (ExtractionMethod.Equals("PDF_Mangal", StringComparison.OrdinalIgnoreCase) ||
            ExtractionMethod.Equals("BestOf3Split", StringComparison.OrdinalIgnoreCase))
            return "PDF_Mangal (Local2D + PaddleOCR + VL-1.8 + Chandra)";
        if (ExtractionMethod.Equals("PaddleVlOnly", StringComparison.OrdinalIgnoreCase))
            return "PaddleOCR-VL-1.8-GGUF";
        if (ExtractionMethod.Equals("PaddleLocal", StringComparison.OrdinalIgnoreCase))
            return ModelUsed.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase)
                ? "Sdcb.PaddleOCR + PaddleOCR-VL-1.8-GGUF"
                : "Sdcb.PaddleOCR";
        if (ExtractionMethod.Equals("HybridLocal", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return "PdfPig + Sdcb.PaddleOCR";
        if (ExtractionMethod.Equals("DirectText", StringComparison.OrdinalIgnoreCase))
            return "PdfPig";
        if (ExtractionMethod.Equals("HybridAi", StringComparison.OrdinalIgnoreCase))
            return ModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
                ? "PdfPig"
                : $"PdfPig + Gemini ({ModelUsed})";
        if (ExtractionMethod.Equals("ScannedOnly", StringComparison.OrdinalIgnoreCase))
            return "PdfPig (Scanned)";
        if (!string.IsNullOrWhiteSpace(ModelUsed) && !ModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase))
            return $"Gemini ({ModelUsed})";
        return "PdfPig";
    }
}

public class PdfPageContent
{
    public int PageNumber { get; set; }
    public string ExtractionType { get; set; } = "Text";
    public int WordCount { get; set; }
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// Column-aligned 2D grid of extracted rows and cells (preserving blank cells).
    /// </summary>
    public List<List<string>> TableRows { get; set; } = new();

    /// <summary>
    /// Page rotation in degrees (e.g., 0, 90, 180, 270).
    /// </summary>
    public double? RotationDegrees { get; set; }

    /// <summary>
    /// Per-page extraction diagnostics.
    /// </summary>
    public string? ExtractionNotes { get; set; }

    public string? ProcessingRoute { get; set; }

    /// <summary>
    /// Embedded raster images/logos extracted separately from this page.
    /// </summary>
    public List<PdfExtractedImage> Images { get; set; } = new();

    /// <summary>
    /// Character accuracy against selectable source text.
    /// </summary>
    public double? CharacterAccuracy { get; set; }

    /// <summary>
    /// Word accuracy against selectable source text.
    /// </summary>
    public double? WordAccuracy { get; set; }

    public int MissingWordCount { get; set; }
    public int ExtraWordCount { get; set; }

    public bool GroundTruthAvailable { get; set; }
    public string AccuracyStatus { get; set; } = "Visual Review Required";

    /// <summary>
    /// 2D boolean mask indicating which cells (by row/column) have horizontal strikethrough lines.
    /// Serialized as JSON array of arrays: [[bool, bool...], [bool, bool...]...].
    /// </summary>
    public string? StruckCellsMask { get; set; }

    /// <summary>
    /// Merged cell spans (row/col zero-based in raw TableRows) with alignment preferences.
    /// </summary>
    public List<MergedCellRange> MergedRanges { get; set; } = new();

    /// <summary>
    /// Zero-based column indices marked for center alignment across Grid Preview and Excel export.
    /// </summary>
    public List<int> CenteredColumns { get; set; } = new();

    /// <summary>
    /// Zero-based row indices marked for center alignment across Grid Preview and Excel export.
    /// </summary>
    public List<int> CenteredRows { get; set; } = new();

    public string GetPageClassification() =>
        GroundTruthAvailable || WordAccuracy.HasValue || ExtractionType.Contains("Vector", StringComparison.OrdinalIgnoreCase)
            ? "Digital"
            : "Scanned";

    public IReadOnlyList<string> GetPageClassifications()
    {
        var classifications = new List<string> { GetPageClassification() };
        string extractionType = ExtractionType;

        if (extractionType.Contains("OCR", StringComparison.OrdinalIgnoreCase) ||
            extractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
        {
            classifications.Add("OCR");
        }

        if (extractionType.Contains("Vector", StringComparison.OrdinalIgnoreCase))
        {
            classifications.Add("Vector");
        }

        int maxColumns = TableRows.Count > 0 ? TableRows.Max(row => row.Count) : 0;
        bool complexGrid = extractionType.Contains("Bordered Grid", StringComparison.OrdinalIgnoreCase) ||
                           extractionType.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase);
        bool complexTable = TableRows.Count >= 10 && maxColumns >= 4;
        if (complexGrid || complexTable)
        {
            classifications.Add("Complex Datasheet");
        }

        return classifications;
    }

    public IReadOnlyList<string> GetToolsUsed(string? documentModelUsed = null)
    {
        var tools = new List<string>();
        string extractionType = ExtractionType;

        if (extractionType.Contains("Hybrid", StringComparison.OrdinalIgnoreCase))
        {
            if (extractionType.Contains("PdfPig", StringComparison.OrdinalIgnoreCase))
                tools.Add("PdfPig");
            if (extractionType.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase))
                tools.Add("PaddleOCR-VL-1.8-GGUF");
            else if (extractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
                tools.Add("Sdcb.PaddleOCR");
        }
        else if (extractionType.StartsWith("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase))
        {
            tools.Add("PaddleOCR-VL-1.8-GGUF");
        }
        else if (extractionType.StartsWith("PaddleOCR", StringComparison.OrdinalIgnoreCase))
        {
            tools.Add("Sdcb.PaddleOCR");
        }
        else if (extractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
        {
            tools.Add(string.IsNullOrWhiteSpace(documentModelUsed) || documentModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
                ? "Gemini AI"
                : $"Gemini ({documentModelUsed})");
        }
        else if (!extractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
        {
            tools.Add("PdfPig");
        }

        if (ExtractionNotes?.Contains("BestOf3-Split", StringComparison.OrdinalIgnoreCase) == true ||
            ExtractionNotes?.Contains("Chandra", StringComparison.OrdinalIgnoreCase) == true)
            tools.Add("Chandra OCR-2");
        if (ExtractionNotes?.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase) == true)
            tools.Add("PaddleOCR-VL-1.8-GGUF");
        if (ExtractionNotes?.Contains("OpenCvSharp4", StringComparison.OrdinalIgnoreCase) == true)
            tools.Add("OpenCvSharp4");
        if (ExtractionNotes?.Contains("Poppler pdftotext", StringComparison.OrdinalIgnoreCase) == true)
            tools.Add("Poppler pdftotext");

        return tools.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string GetToolName(string? documentModelUsed = null)
    {
        if (ExtractionType.Contains("Hybrid", StringComparison.OrdinalIgnoreCase) &&
            ExtractionType.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase))
            return "PdfPig + PaddleOCR-VL-1.8-GGUF";
        if (ExtractionType.Contains("Hybrid", StringComparison.OrdinalIgnoreCase) &&
            ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return ExtractionNotes?.Contains("PaddleOCR-VL-1.8-GGUF", StringComparison.OrdinalIgnoreCase) == true
                ? "PdfPig + Sdcb.PaddleOCR + PaddleOCR-VL-1.8-GGUF"
                : "PdfPig + Sdcb.PaddleOCR";
        if (ExtractionType.StartsWith("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase))
            return "PaddleOCR-VL-1.8-GGUF";
        if (ExtractionType.StartsWith("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return ExtractionNotes?.Contains("PaddleOCR-VL-1.8-GGUF", StringComparison.OrdinalIgnoreCase) == true
                ? "Sdcb.PaddleOCR + PaddleOCR-VL-1.8-GGUF"
                : "Sdcb.PaddleOCR";
        if (ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(documentModelUsed) || documentModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
                ? "Gemini AI"
                : $"Gemini ({documentModelUsed})";
        if (ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
            return "None (Scanned)";
        return "PdfPig";
    }
}

public sealed record MergedCellRange(
    int Row,
    int Col,
    int RowSpan = 1,
    int ColSpan = 1,
    bool CenterAlign = true);

public class PdfExtractedImage
{
    public string ImageId { get; set; } = string.Empty;
    public int PageNumber { get; set; }
    public string RelativeFileName { get; set; } = string.Empty;
    public int WidthPx { get; set; }
    public int HeightPx { get; set; }
    public double BoundsLeft { get; set; }
    public double BoundsBottom { get; set; }
    public double BoundsWidth { get; set; }
    public double BoundsHeight { get; set; }
    public string? NearbyCaption { get; set; }
    public int? TargetRowIndex { get; set; }
    public int? TargetColIndex { get; set; }
    public bool IsMeaningfulPhoto =>
        !ImageId.EndsWith("-CV-AUDIT", StringComparison.OrdinalIgnoreCase) &&
        !ImageId.EndsWith("-CAD-DEBUG", StringComparison.OrdinalIgnoreCase) &&
        (BoundsWidth >= 18.0 || BoundsHeight >= 18.0);
}
