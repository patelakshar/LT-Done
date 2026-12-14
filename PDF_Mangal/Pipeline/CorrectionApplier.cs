using System.Text.Json;
using System.Text.RegularExpressions;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Pipeline;

/// <summary>
/// Portable engineering correction memory (built-in defaults + optional JSON rules file, zero database required).
/// </summary>
public static class CorrectionApplier
{
    private static readonly Regex StruckWrapRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);

    public static List<CorrectionRuleEntry> LoadRules(string? jsonPath)
    {
        var rules = new List<CorrectionRuleEntry>
        {
            new(CorrectionKind.ReplaceText, "Plug NPT", "Plug-NPT", "Material"),
            new(CorrectionKind.ReplaceText, "DBB G10mm", "DBB G 10mm"),
            new(CorrectionKind.ReplaceText, "TE IN DETAILS", "TIE IN DETAILS"),
            new(CorrectionKind.ForcePlain, "To be provided later"),
            new(CorrectionKind.ForcePlain, "Newly added", ColumnFilter: "Remarks")
        };

        if (!string.IsNullOrWhiteSpace(jsonPath) && File.Exists(jsonPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<CorrectionRuleEntry>>(
                    File.ReadAllText(jsonPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    rules.AddRange(loaded.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FindText)));
                }
            }
            catch { }
        }
        return rules;
    }

    public static void ApplyRules(PageExtractionResult page, IReadOnlyList<CorrectionRuleEntry> rules)
    {
        if (page.TableRows.Count == 0 || rules.Count == 0) return;
        var headers = page.TableRows[0];

        for (int r = 0; r < page.TableRows.Count; r++)
        {
            var row = page.TableRows[r];
            for (int c = 0; c < row.Count; c++)
            {
                var cell = row[c];
                if (string.IsNullOrWhiteSpace(cell)) continue;
                string colHeader = c < headers.Count ? headers[c] : string.Empty;

                foreach (var rule in rules)
                {
                    if (!rule.Enabled) continue;
                    if (!string.IsNullOrWhiteSpace(rule.ColumnFilter) &&
                        !colHeader.Contains(rule.ColumnFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    switch (rule.Kind)
                    {
                        case CorrectionKind.ReplaceText when cell.Contains(rule.FindText, StringComparison.OrdinalIgnoreCase):
                            cell = Regex.Replace(cell, Regex.Escape(rule.FindText), rule.ReplaceWith ?? string.Empty, RegexOptions.IgnoreCase);
                            break;
                        case CorrectionKind.ForcePlain when cell.Contains(rule.FindText, StringComparison.OrdinalIgnoreCase):
                            cell = StruckWrapRegex.Replace(cell, "$1");
                            break;
                        case CorrectionKind.ForceStrike when !cell.Contains("~~", StringComparison.Ordinal) &&
                                                             cell.Contains(rule.FindText, StringComparison.OrdinalIgnoreCase):
                            cell = $"~~{cell.Trim()}~~";
                            break;
                        case CorrectionKind.RenameHeader when r == 0 && cell.Contains(rule.FindText, StringComparison.OrdinalIgnoreCase):
                            cell = rule.ReplaceWith ?? cell;
                            break;
                    }
                }

                row[c] = StrikeDetector.NormalizeCellText(cell);
            }
        }

        page.AlignedText = Vector2DGridExtractor.BuildAlignedText(page.TableRows);
    }
}
