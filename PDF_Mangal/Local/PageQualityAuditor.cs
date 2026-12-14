using System.Text.RegularExpressions;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Local;

/// <summary>
/// Runtime Self-Diagnosing &amp; Auto-Repair Auditor:
/// Evaluates EVERY extracted page for structural or text anomalies (shredded prose, hidden Acrobat OCR punct noise,
/// broken decimals, corrupt ToUnicode output, dropped tokens) WITHOUT requiring user examples, repairs what can be fixed
/// deterministically, and outputs a 0-100 QualityScore + actionable defect tags for VLM escalation.
/// </summary>
public static class PageQualityAuditor
{
    private static readonly Regex CorruptCharRegex = new(@"[\uFFFD\uE000-\uF8FF]", RegexOptions.Compiled);
    private static readonly Regex PunctOnlyOcrNoiseRegex = new(@"^[,\.`\-_\s~'\""|]{3,}$", RegexOptions.Compiled);
    private static readonly Regex BrokenDecimalRegex = new(@"(?<!\d)-?\d{2,}\.(?=\s|$|\||~~)", RegexOptions.Compiled);
    private static readonly Regex SpacedWordFragmentRegex = new(@"\b[a-z]\s[a-z]\s[a-z]\b|\b[A-Z]\s[a-z]\s[a-z]\b", RegexOptions.Compiled);
    private static readonly Regex ListOrNumberPrefixRegex = new(@"^(\d{1,3}(\.\d+)*\.?|[A-Za-z]\.|[•\-\*]|\(\d+\))$", RegexOptions.Compiled);

    public static void AuditAndRepair(PageExtractionResult result, PageHealthReport health, ExtractionOptions options)
    {
        var issues = new List<string>();
        var repairs = new List<string>();
        int score = 100;

        bool isBorderlessRoute =
            result.RouteUsed.Contains("Column Aligned", StringComparison.OrdinalIgnoreCase) ||
            result.RouteUsed.Contains("Two-Zone", StringComparison.OrdinalIgnoreCase);

        // 1) Auto-Repair: Strip hidden Acrobat OCR punctuation noise rows (e.g. ",,,", "`````,,,,,", "--")
        if (result.TableRows.Count > 0)
        {
            int removedNoiseRows = 0;
            for (int r = result.TableRows.Count - 1; r >= 0; r--)
            {
                var row = result.TableRows[r];
                var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
                if (nonEmpty.Count == 0) continue;

                // Strip OCR punctuation-blob clutter (e.g. ",,,", "````,,,,", "--") without dropping valid multi-column "-" data rows
                bool hasMultiPunctBlob = nonEmpty.Any(c => c.Trim().Length >= 3 && !c.Any(char.IsLetterOrDigit));
                bool allPunctOnly = nonEmpty.All(c => !c.Any(char.IsLetterOrDigit) && PunctOnlyOcrNoiseRegex.IsMatch(c.Trim().PadRight(3, ',')));
                if (hasMultiPunctBlob && allPunctOnly && nonEmpty.Count <= 3)
                {
                    result.TableRows.RemoveAt(r);
                    removedNoiseRows++;
                }
            }
            if (removedNoiseRows > 0)
            {
                repairs.Add($"StrippedOcrPunctNoiseRows:{removedNoiseRows}");
            }
        }

        // 2) Auto-Repair: Coalesce shredded justified English prose rows in borderless mode
        if (isBorderlessRoute && result.TableRows.Count > 0)
        {
            int coalescedRows = 0;
            for (int r = 0; r < result.TableRows.Count; r++)
            {
                var row = result.TableRows[r];
                var populatedCols = row
                    .Select((text, col) => (Col: col, Text: text?.Trim() ?? string.Empty))
                    .Where(x => x.Text.Length > 0)
                    .ToList();

                if (populatedCols.Count < 5) continue;

                int lowerProseTokens = populatedCols.Count(x =>
                    x.Text.Any(char.IsLower) &&
                    !x.Text.Any(char.IsDigit));
                double avgLen = populatedCols.Average(x => x.Text.Length);

                // If >=5 cells in one borderless row look like split words of a continuous English sentence:
                if (lowerProseTokens >= Math.Ceiling(populatedCols.Count * 0.55) && avgLen <= 18.0)
                {
                    var newRow = new List<string>();
                    int startIdx = 0;
                    if (ListOrNumberPrefixRegex.IsMatch(populatedCols[0].Text))
                    {
                        newRow.Add(populatedCols[0].Text);
                        startIdx = 1;
                    }
                    newRow.Add(string.Join(" ", populatedCols.Skip(startIdx).Select(x => x.Text)));
                    result.TableRows[r] = newRow;
                    coalescedRows++;
                }
            }

            if (coalescedRows > 0)
            {
                Vector2DGridExtractor.NormalizeGridWidth(result.TableRows);
                repairs.Add($"CoalescedShreddedProseRows:{coalescedRows}");
            }
        }

        // Rebuild AlignedText cleanly after any auto-repair
        if (repairs.Count > 0)
        {
            result.AlignedText = Vector2DGridExtractor.BuildAlignedText(result.TableRows);
        }

        // 3) Structural & Content Quality Scoring
        if (health.IsEncodingCorrupted)
        {
            issues.Add("CorruptPdfFontEncoding");
            score -= 40;
        }
        if (health.HasOutlinedVectorText && result.TableRows.Count == 0)
        {
            issues.Add("OutlinedVectorTextNotExtracted");
            score -= 45;
        }
        if (result.TableRows.Count == 0 && (health.UsableCharCount >= 15 || health.HasLargeRasterImage))
        {
            issues.Add("EmptyOnNonBlankPage");
            score -= 50;
        }

        if (result.SourceWordCount >= 15 && result.WordConservationPercent < options.MinWordConservationPercent)
        {
            issues.Add($"LowWordConservation:{result.WordConservationPercent:0.0}%");
            score -= result.WordConservationPercent < 80.0 ? 30 : 18;
        }

        if (result.TableRows.Count > 0)
        {
            string flat = string.Join(" ", result.TableRows.SelectMany(r => r));
            if (CorruptCharRegex.IsMatch(flat))
            {
                issues.Add("ReplacementCharsInOutput");
                score -= 25;
            }

            int brokenDecCount = BrokenDecimalRegex.Matches(flat).Count;
            // Ignore genuine numbered prose bullets when mostly text; flag only unexpected trailing dots in dense grids
            if (brokenDecCount >= 4 && !isBorderlessRoute && result.TableRows.Max(r => r.Count) >= 5)
            {
                issues.Add($"SuspiciousTrailingDotNumbers:{brokenDecCount}");
                score -= 10;
            }

            int spacedWordHits = SpacedWordFragmentRegex.Matches(flat).Count;
            if (spacedWordHits >= 3)
            {
                issues.Add($"SpacedLetterFragments:{spacedWordHits}");
                score -= 10;
            }
        }

        result.QualityScore = Math.Clamp(score, 0, 100);
        result.QualityIssues = issues;
        result.AutoRepairsApplied = repairs;

        AlignmentGuard.RepairPageAlignment(result);
    }
}
