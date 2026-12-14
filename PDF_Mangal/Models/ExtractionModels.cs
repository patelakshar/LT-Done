namespace PDF_AP.Core.Models;

public enum ExtractionProfile
{
    /// <summary>
    /// Best-of-3 unified pipeline:
    /// 1) Local 2D Vector/API-610 + Strike Engine
    /// 2) OpenCV cell crop + split PaddleOCR (rec-only / det+rec / SLANet)
    /// 3) Selective VLM escalation (PaddleOCR-VL-1.8 for tables, Chandra for handwriting/forms/complex layouts)
    /// </summary>
    SmartBestOf3 = 1,

    /// <summary>100% offline local + split PaddleOCR without VLM endpoints.</summary>
    LocalFastOnly = 2,

    /// <summary>Force PaddleOCR-VL-1.8-GGUF (with local strike preservation &amp; token grounding).</summary>
    PaddleVlOnly = 3,

    /// <summary>Force Chandra VLM (with local strike preservation &amp; token grounding).</summary>
    ChandraOnly = 4
}

public sealed class ExtractionOptions
{
    public ExtractionProfile Profile { get; set; } = ExtractionProfile.SmartBestOf3;
    public int MaxDegreeOfParallelism { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    public bool EnableOpenCvStrikeAuditOnDigitalPages { get; set; } = true;
    public bool EnablePopplerBatchAudit { get; set; } = true;
    public double MinWordConservationPercent { get; set; } = 94.0;
    public int ScanRenderDpi { get; set; } = 240;

    // Optional external local endpoints (keep defaults ready for llama-server & chandra_vllm)
    public string PaddleVlServerUrl { get; set; } = "http://127.0.0.1:8118/v1";
    public string PaddleVlModelAlias { get; set; } = "PaddleOCR-VL-1.8-0.9B";
    public int PaddleVlMaxTokens { get; set; } = 2048;

    public string ChandraServerUrl { get; set; } = "http://127.0.0.1:8000/v1";
    public string ChandraModelName { get; set; } = "datalab-to/chandra";
    public int ChandraMaxTokens { get; set; } = 4096;

    public string? CorrectionRulesJsonPath { get; set; }
    public IReadOnlyList<CorrectionRuleEntry>? InlineRules { get; set; }
}

public sealed record MergedCellRange(int Row, int Col, int RowSpan = 1, int ColSpan = 1);

public sealed record StrikeBox(
    double Left,
    double Right,
    double CenterY,
    double Height,
    string ColorHex,
    bool IsAnnotation = false,
    double? StartY = null,
    double? EndY = null);

public sealed record VisualWord(
    double Left,
    double Right,
    double Bottom,
    double Top,
    double Height,
    double Width,
    string Text,
    string ColorHex = "#000000",
    bool IsStruck = false);

public sealed class PageExtractionResult
{
    public int PageNumber { get; init; }
    public string RouteUsed { get; set; } = "Local2D";
    public List<List<string>> TableRows { get; set; } = new();
    public List<MergedCellRange> MergedRanges { get; set; } = new();
    public string AlignedText { get; set; } = string.Empty;
    public int SourceWordCount { get; set; }
    public double WordConservationPercent { get; set; } = 100.0;
    public List<string> UnmatchedSampleTokens { get; set; } = new();
    public int StrikeCount { get; set; }
    public long ElapsedMs { get; set; }
    public int QualityScore { get; set; } = 100;
    public List<string> QualityIssues { get; set; } = new();
    public List<string> AutoRepairsApplied { get; set; } = new();
    public List<string> Diagnostics { get; set; } = new();
}

public sealed class DocumentExtractionResult
{
    public string FilePath { get; init; } = string.Empty;
    public int TotalPages { get; init; }
    public long TotalElapsedMs { get; init; }
    public ExtractionProfile ProfileUsed { get; init; }
    public List<PageExtractionResult> Pages { get; init; } = new();
    public Dictionary<string, int> RouteCounts { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public double AverageWordConservationPercent { get; init; }
    public double AverageQualityScore { get; init; } = 100.0;
    public int LowQualityPageCount { get; init; }
    public List<CorrectionRuleEntry> AutoLearnedRules { get; init; } = new();
}

public enum CorrectionKind
{
    ReplaceText = 0,
    ForcePlain = 1,
    ForceStrike = 2,
    RenameHeader = 3
}

public sealed record CorrectionRuleEntry(
    CorrectionKind Kind,
    string FindText,
    string? ReplaceWith = null,
    string? ColumnFilter = null,
    bool Enabled = true);
