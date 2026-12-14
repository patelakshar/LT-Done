using System.Text.Json;
using PDF_AP.Core.Models;
using PDF_AP.Core.Pipeline;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Ready-to-use PDF_Mangal extraction bridge for LT3:
/// Loads active SQLite CorrectionMemory rules BEFORE running, runs PDF_Mangal Best-of-3 Split Fusion
/// with AlignmentGuard + PageQualityAuditor + AutonomousSelfLearner, and returns self-learned
/// CorrectionRules back to PdfController for automatic persistence into SQLite!
/// </summary>
public sealed class PdfMangalService
{
    private readonly ExtractionProgressTracker? _progressTracker;
    private readonly CorrectionMemoryService? _correctionMemory;
    private readonly ILogger<PdfMangalService>? _logger;

    public PdfMangalService(
        ExtractionProgressTracker? progressTracker = null,
        CorrectionMemoryService? correctionMemory = null,
        ILogger<PdfMangalService>? logger = null)
    {
        _progressTracker = progressTracker;
        _correctionMemory = correctionMemory;
        _logger = logger;
    }

    public async Task<PdfExtractionResult> ExtractAsync(
        string pdfFilePath,
        ExtractionMode mode,
        string? jobId = null,
        IProgress<(int Page, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        // Load previously learned + user rules from SQLite so PDF_Mangal improves on every run
        List<CorrectionRuleEntry>? inlineRules = null;
        if (_correctionMemory != null)
        {
            var dbRules = await _correctionMemory.GetAllRulesAsync(ct);
            inlineRules = dbRules
                .Where(r => r.Enabled && r.RuleType is CorrectionRuleType.ReplaceText or CorrectionRuleType.RenameHeader or CorrectionRuleType.ForcePlain or CorrectionRuleType.ForceStrike)
                .Select(r => new CorrectionRuleEntry(
                    r.RuleType switch
                    {
                        CorrectionRuleType.ForcePlain => CorrectionKind.ForcePlain,
                        CorrectionRuleType.ForceStrike => CorrectionKind.ForceStrike,
                        CorrectionRuleType.RenameHeader => CorrectionKind.RenameHeader,
                        _ => CorrectionKind.ReplaceText
                    },
                    r.FindText,
                    r.ReplaceWith,
                    r.ColumnFilter,
                    r.Enabled))
                .ToList();
        }

        using var extractor = new UnifiedPdfExtractor();
        var options = new ExtractionOptions
        {
            Profile = ExtractionProfile.SmartBestOf3,
            EnableOpenCvStrikeAuditOnDigitalPages = true,
            EnablePopplerBatchAudit = true,
            InlineRules = inlineRules
        };

        var coreProgress = new Progress<(int Done, int Total, string Route)>(p =>
        {
            progress?.Report((p.Done, p.Total));
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker?.UpdateProgress(
                    jobId,
                    p.Done,
                    p.Total,
                    stage: $"PDF_Mangal Extraction ({p.Done}/{p.Total})",
                    pageRoute: p.Route);
            }
        });

        var docResult = await extractor.ExtractDocumentAsync(
            pdfFilePath,
            options,
            coreProgress,
            ct,
            traceLog: msg => _logger?.LogDebug("{PdfMangalTrace}", msg));

        var mvcPages = new List<PdfPageContent>(docResult.TotalPages);
        foreach (var p in docResult.Pages)
        {
            var mask = new bool[p.TableRows.Count][];
            bool anyMask = false;
            for (int r = 0; r < p.TableRows.Count; r++)
            {
                var row = p.TableRows[r];
                mask[r] = new bool[row.Count];
                for (int c = 0; c < row.Count; c++)
                {
                    if (!string.IsNullOrEmpty(row[c]) && row[c].Contains("~~", StringComparison.Ordinal))
                    {
                        mask[r][c] = true;
                        anyMask = true;
                    }
                }
            }

            var merges = p.MergedRanges
                .Select(m => new PdfSolverMvc.Models.MergedCellRange(m.Row, m.Col, m.RowSpan, m.ColSpan, CenterAlign: true))
                .ToList();

            string qualityTag = $"PDF_Mangal Quality {p.QualityScore}/100, WordConservation {p.WordConservationPercent:0.0}%";
            if (p.AutoRepairsApplied.Count > 0)
                qualityTag += $" | AutoRepairs: {string.Join(", ", p.AutoRepairsApplied)}";
            if (p.QualityIssues.Count > 0)
                qualityTag += $" | Warnings: {string.Join(", ", p.QualityIssues)}";

            mvcPages.Add(new PdfPageContent
            {
                PageNumber = p.PageNumber,
                ExtractionType = p.RouteUsed,
                WordCount = p.SourceWordCount,
                Content = p.AlignedText,
                TableRows = p.TableRows,
                StruckCellsMask = anyMask ? JsonSerializer.Serialize(mask) : null,
                MergedRanges = merges,
                ProcessingRoute = $"PDF_Mangal ({p.RouteUsed}) → Output: Page Grid",
                ExtractionNotes = qualityTag,
                WordAccuracy = p.WordConservationPercent,
                MissingWordCount = p.UnmatchedSampleTokens.Count,
                GroundTruthAvailable = p.SourceWordCount > 0,
                AccuracyStatus = p.QualityScore >= 90 ? "Verified High Accuracy" : "Review Recommended"
            });
        }

        var autoLearned = docResult.AutoLearnedRules
            .Select(r => new CorrectionRule
            {
                RuleType = r.Kind switch
                {
                    CorrectionKind.ForcePlain => CorrectionRuleType.ForcePlain,
                    CorrectionKind.ForceStrike => CorrectionRuleType.ForceStrike,
                    CorrectionKind.RenameHeader => CorrectionRuleType.RenameHeader,
                    _ => CorrectionRuleType.ReplaceText
                },
                ColumnFilter = r.ColumnFilter,
                FindText = r.FindText,
                ReplaceWith = r.ReplaceWith,
                IsAutoLearned = true,
                Enabled = true,
                HitCount = 1
            })
            .ToList();

        string rawText = string.Join(
            Environment.NewLine + Environment.NewLine,
            mvcPages.Select(p => $"=== Page {p.PageNumber} ({p.ExtractionType}) ==={Environment.NewLine}{p.Content}"));

        string routesSummary = string.Join(", ", docResult.RouteCounts.Select(k => $"{k.Key}: {k.Value}"));
        string docNotes =
            $"Unified Local PDF completed {docResult.TotalPages} page(s) in {docResult.TotalElapsedMs} ms | " +
            $"Avg Conservation: {docResult.AverageWordConservationPercent:0.0}% | Avg Quality: {docResult.AverageQualityScore:0.0}/100" +
            (autoLearned.Count > 0 ? $" | Auto-Learned Rules: {autoLearned.Count}" : string.Empty) +
            $" | Routes: {routesSummary}";

        return new PdfExtractionResult(
            PageCount: docResult.TotalPages,
            RawText: rawText,
            Pages: mvcPages,
            ExtractionMethod: "LocalUnified",
            Status: docResult.LowQualityPageCount > 0 ? "PartialScanned" : "Processed",
            Notes: docNotes,
            Mode: mode,
            ActiveGeminiModel: "Local PDF (Unified 2D + Strike + Self-Learning OCR)",
            ModelUsed: "Local (2D Grid + Strike + PaddleOCR + VL-1.8)",
            AutoLearnedRules: autoLearned);
    }
}
