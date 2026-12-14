using System.Text.RegularExpressions;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Pipeline;

/// <summary>
/// Autonomous Self-Learning Rule Engine for PDF_Mangal:
/// Automatically discovers safe OCR/text correction rules from:
///   1) Stage-1/2 vs. Stage-3 VLM upgrades (PaddleOCR-VL-1.8 / Chandra)
///   2) Intra-document high-frequency consensus across clean alphabetic words (>= 6 chars, edit distance == 1)
///   3) Poppler ground-truth tokens on hybrid pages
/// Never touches pure numbers or equipment/pipe tag IDs containing digits.
/// </summary>
public static class AutonomousSelfLearner
{
    private static readonly Regex PureAlphaWordRegex = new(@"^[A-Za-z]{6,32}$", RegexOptions.Compiled);
    private static readonly Regex NumericLikeRegex = new(@"^[\d\.\-\+/,\s]+$", RegexOptions.Compiled);
    private static readonly Regex CodeLikeRegex = new(@"^(?:TIE|TCE|SP|PG|PIT|PDIT|FIT|ZPEC|ZMCIP|ZS-PE)-[A-Z0-9\-]+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<CorrectionRuleEntry> LearnFromStageUpgrade(
        IReadOnlyList<List<string>> baseRows,
        IReadOnlyList<List<string>> improvedRows)
    {
        var learned = new List<CorrectionRuleEntry>();
        if (baseRows.Count == 0 || improvedRows.Count == 0) return learned;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var headers = improvedRows[0];

        for (int r = 0; r < baseRows.Count; r++)
        {
            var bRow = baseRows[r];
            string bLine = string.Join(" ", bRow.Where(c => !string.IsNullOrWhiteSpace(c))).Replace("~~", "").Trim();
            if (bLine.Length < 4) continue;

            int from = Math.Max(0, r - 4), to = Math.Min(improvedRows.Count - 1, r + 4);
            List<string>? bestRow = null;
            double bestSim = 0;
            for (int ir = from; ir <= to; ir++)
            {
                string iLine = string.Join(" ", improvedRows[ir].Where(c => !string.IsNullOrWhiteSpace(c))).Replace("~~", "").Trim();
                double sim = NormalizedSim(bLine, iLine);
                if (sim > bestSim) { bestSim = sim; bestRow = improvedRows[ir]; }
            }

            if (bestRow == null || bestSim < 0.72) continue;

            for (int c = 0; c < Math.Min(bRow.Count, bestRow.Count); c++)
            {
                string bc = (bRow[c] ?? string.Empty).Replace("~~", "").Trim();
                string ic = (bestRow[c] ?? string.Empty).Replace("~~", "").Trim();
                if (string.IsNullOrEmpty(bc) || string.IsNullOrEmpty(ic) || bc == ic) continue;

                double cellSim = NormalizedSim(bc, ic);
                if (cellSim < 0.68 || cellSim >= 0.999) continue;

                var (find, repl) = TightWordDiff(bc, ic);
                if (!IsSafeRule(find, repl)) continue;

                string? col = c < headers.Count && !string.IsNullOrWhiteSpace(headers[c]) && headers[c].Length <= 40
                    ? headers[c].Replace("~~", "").Trim()
                    : null;
                if (seen.Add($"{col}|{find}->{repl}"))
                    learned.Add(new CorrectionRuleEntry(CorrectionKind.ReplaceText, find, repl, col, Enabled: true));
            }
        }
        return learned;
    }

    public static List<CorrectionRuleEntry> LearnAndRepairFromDocumentConsensus(
        IList<PageExtractionResult> pages,
        IReadOnlyList<string>? popplerTexts = null)
    {
        var learned = new List<CorrectionRuleEntry>();
        if (pages.Count == 0) return learned;

        // Build clean frequency dictionary of pure-alphabetic domain words (>= 6 letters, no digits!)
        var freq = new Dictionary<string, int>(StringComparer.Ordinal);
        void CountWords(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in PureAlphaWordRegex.Matches(text))
            {
                // Split or inspect whole tokens only via word boundaries
            }
            foreach (var raw in text.Replace("~~", " ").Split(new[] { ' ', '\t', '\r', '\n', ',', ';', ':', '(', ')', '/', '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (PureAlphaWordRegex.IsMatch(raw))
                    freq[raw] = freq.TryGetValue(raw, out int n) ? n + 1 : 1;
            }
        }

        foreach (var p in pages)
        {
            foreach (var row in p.TableRows)
                foreach (var cell in row)
                    CountWords(cell);
        }
        if (popplerTexts != null)
        {
            foreach (var pt in popplerTexts) CountWords(pt);
        }

        // High-confidence consensus dictionary: words seen >= 3 times cleanly
        var strongVocab = freq.Where(kv => kv.Value >= 3).Select(kv => kv.Key).ToList();
        if (strongVocab.Count == 0) return learned;

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (word, count) in freq)
        {
            if (count != 1) continue; // Only repair singleton OCR typos
            string? bestTarget = null;
            int strongMatches = 0;

            foreach (var cand in strongVocab)
            {
                if (Math.Abs(cand.Length - word.Length) > 1) continue;
                if (char.ToUpperInvariant(cand[0]) != char.ToUpperInvariant(word[0])) continue;
                if (char.IsUpper(cand[^1]) != char.IsUpper(word[^1])) continue; // Same case style
                if (LevenshteinMax1(word, cand))
                {
                    bestTarget = cand;
                    strongMatches++;
                }
            }

            // Apply ONLY when there is a single unambiguous consensus match (never guess between 2 valid words!)
            if (strongMatches == 1 && bestTarget != null && IsSafeRule(word, bestTarget))
            {
                replacements[word] = bestTarget;
            }
        }

        if (replacements.Count == 0) return learned;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pages)
        {
            // Only rewrite OCR/VLM pages automatically; never alter verified digital PdfPig strings on consensus alone
            bool isOcrOrVlm = !p.RouteUsed.StartsWith("Local2D", StringComparison.OrdinalIgnoreCase);
            if (!isOcrOrVlm) continue;

            bool pageChanged = false;
            foreach (var row in p.TableRows)
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (string.IsNullOrWhiteSpace(row[c])) continue;
                    string updated = row[c];
                    foreach (var (bad, good) in replacements)
                    {
                        if (!updated.Contains(bad, StringComparison.Ordinal)) continue;
                        string next = Regex.Replace(updated, $@"\b{Regex.Escape(bad)}\b", good);
                        if (next != updated)
                        {
                            updated = next;
                            pageChanged = true;
                            if (seen.Add($"{bad}->{good}"))
                                learned.Add(new CorrectionRuleEntry(CorrectionKind.ReplaceText, bad, good, Enabled: true));
                        }
                    }
                    row[c] = updated;
                }
            }
            if (pageChanged)
            {
                p.AlignedText = Local.Vector2DGridExtractor.BuildAlignedText(p.TableRows);
                if (!p.AutoRepairsApplied.Contains("ConsensusTypoAutoRepair"))
                    p.AutoRepairsApplied.Add("ConsensusTypoAutoRepair");
            }
        }

        return learned;
    }

    private static bool IsSafeRule(string find, string replace)
    {
        if (string.IsNullOrWhiteSpace(find) || string.IsNullOrWhiteSpace(replace)) return false;
        if (find.Length < 3 || find.Length > 100 || replace.Length > 100 || find == replace) return false;
        if (NumericLikeRegex.IsMatch(find) && NumericLikeRegex.IsMatch(replace)) return false;
        if (CodeLikeRegex.IsMatch(find.Trim()) || find.Any(char.IsDigit)) return false;
        return true;
    }

    private static (string Find, string Replace) TightWordDiff(string a, string b)
    {
        var ow = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var nw = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int pre = 0;
        while (pre < ow.Length && pre < nw.Length && ow[pre] == nw[pre]) pre++;
        int suf = 0;
        while (suf < ow.Length - pre && suf < nw.Length - pre && ow[ow.Length - 1 - suf] == nw[nw.Length - 1 - suf]) suf++;
        var df = string.Join(" ", ow.Skip(pre).Take(ow.Length - pre - suf));
        var dr = string.Join(" ", nw.Skip(pre).Take(nw.Length - pre - suf));
        return string.IsNullOrWhiteSpace(df) || string.IsNullOrWhiteSpace(dr) ? (a, b) : (df, dr);
    }

    private static bool LevenshteinMax1(string a, string b)
    {
        if (a == b) return false;
        if (Math.Abs(a.Length - b.Length) > 1) return false;
        if (a.Length == b.Length)
        {
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i] && ++diff > 1) return false;
            return diff == 1;
        }
        string longer = a.Length > b.Length ? a : b;
        string shorter = a.Length > b.Length ? b : a;
        int iL = 0, iS = 0;
        bool skipped = false;
        while (iL < longer.Length && iS < shorter.Length)
        {
            if (longer[iL] == shorter[iS]) { iL++; iS++; continue; }
            if (skipped) return false;
            skipped = true;
            iL++;
        }
        return true;
    }

    private static double NormalizedSim(string a, string b)
    {
        if (a == b) return 1.0;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 0.0;
        if (maxLen > 200)
        {
            var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (2.0 * ta.Intersect(tb).Count()) / Math.Max(1, ta.Count + tb.Count);
        }
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return 1.0 - (prev[b.Length] / (double)maxLen);
    }
}
