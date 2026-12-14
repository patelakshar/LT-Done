using PDF_AP.Core.Models;

namespace PDF_AP.Core.Local;

public enum EscalationTarget
{
    None = 0,
    PaddleVlTable = 1,
    ChandraComplexLayout = 2
}

/// <summary>
/// Decides whether a page is already clean &amp; complete or needs selective VLM escalation,
/// routing table-structure issues to PaddleOCR-VL-1.8 and messy/handwritten/form layouts to Chandra.
/// </summary>
public static class WordConservationGate
{
    public static EscalationTarget EvaluateEscalation(
        PageExtractionResult result,
        ExtractionOptions options,
        bool isScannedPage,
        bool hasLargeImage,
        PageHealthReport? health = null)
    {
        if (health != null && (health.IsEncodingCorrupted || health.HasOutlinedVectorText))
        {
            return health.IsLargeCadSheet || health.HasLargeRasterImage
                ? EscalationTarget.ChandraComplexLayout
                : EscalationTarget.PaddleVlTable;
        }

        if (result.TableRows.Count == 0 || string.IsNullOrWhiteSpace(result.AlignedText))
        {
            return isScannedPage || hasLargeImage
                ? EscalationTarget.ChandraComplexLayout
                : EscalationTarget.PaddleVlTable;
        }

        if (result.QualityScore < 75 || result.QualityIssues.Contains("ReplacementCharsInOutput"))
        {
            int cols = result.TableRows.Max(r => r.Count);
            return cols <= 2 ? EscalationTarget.ChandraComplexLayout : EscalationTarget.PaddleVlTable;
        }

        if (result.SourceWordCount >= 15 && result.WordConservationPercent < options.MinWordConservationPercent)
        {
            int maxCols = result.TableRows.Max(r => r.Count);
            return maxCols <= 1 ? EscalationTarget.ChandraComplexLayout : EscalationTarget.PaddleVlTable;
        }

        // Single-column collapse on a dense page usually means complex multi-column prose/form layout
        if (result.TableRows.Count >= 8 && result.TableRows.Max(r => r.Count) <= 1 && isScannedPage)
        {
            return EscalationTarget.ChandraComplexLayout;
        }

        return EscalationTarget.None;
    }
}
