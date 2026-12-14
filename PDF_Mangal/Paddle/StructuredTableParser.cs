using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Paddle;

/// <summary>
/// Shared structured markup parser for both PaddleOCR-VL-1.8 (OTSL / HTML / Markdown)
/// and Chandra (HTML / Markdown / Checkboxes / LaTeX) outputs.
/// </summary>
public static class StructuredTableParser
{
    private static readonly Regex TableBlockRegex = new(@"<table\b[^>]*>.*?</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RowRegex = new(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CellRegex = new(@"<(td|th)\b([^>]*)>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ColSpanRegex = new(@"colspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RowSpanRegex = new(@"rowspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CheckedCheckboxRegex = new(@"<input\b[^>]*type\s*=\s*[""']?checkbox[""']?[^>]*\bchecked\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UncheckedCheckboxRegex = new(@"<input\b[^>]*type\s*=\s*[""']?checkbox[""']?[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BrRegex = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex OtslTokenRegex = new(@"<(fcel|ecel|lcel|ucel|xcel)>([^<]*)", RegexOptions.Compiled);
    private static readonly Regex InlineLatexRegex = new(@"\\\((.*?)\\\)", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdDividerRegex = new(@"^[\s\|:\-]+$", RegexOptions.Compiled);

    public static (List<List<string>> Rows, List<MergedCellRange> Merges, string AlignedText) ParseAny(string rawOutput)
    {
        var allRows = new List<List<string>>();
        var allMerges = new List<MergedCellRange>();
        if (string.IsNullOrWhiteSpace(rawOutput))
            return (allRows, allMerges, string.Empty);

        string cleaned = StripCodeFences(rawOutput);

        if (TryParseOtslTable(cleaned, out var otslRows, out var otslMerges))
        {
            allRows.AddRange(otslRows);
            allMerges.AddRange(otslMerges);
        }
        else if (TableBlockRegex.Matches(cleaned) is { Count: > 0 } htmlTables)
        {
            foreach (Match m in htmlTables)
            {
                var (tRows, tMerges) = ParseHtmlTableWithSpans(m.Value);
                int offset = allRows.Count;
                allRows.AddRange(tRows);
                allMerges.AddRange(tMerges.Select(mg => mg with { Row = mg.Row + offset }));
            }
        }
        else if (cleaned.Contains("<tr", StringComparison.OrdinalIgnoreCase))
        {
            var (tRows, tMerges) = ParseHtmlTableWithSpans(cleaned);
            allRows.AddRange(tRows);
            allMerges.AddRange(tMerges);
        }
        else if (LooksLikeMarkdownTable(cleaned))
        {
            allRows.AddRange(ParseMarkdownPipeTable(cleaned));
        }
        else
        {
            foreach (var line in cleaned.Replace("\r\n", "\n").Split('\n'))
            {
                var t = CleanCellText(line);
                if (!string.IsNullOrWhiteSpace(t))
                    allRows.Add(new List<string> { t });
            }
        }

        Vector2DGridExtractor.NormalizeGridWidth(allRows);
        var aligned = Vector2DGridExtractor.BuildAlignedText(allRows);
        return (allRows, allMerges, aligned);
    }

    public static bool TryParseOtslTable(string rawOutput, out List<List<string>> grid, out List<MergedCellRange> merges)
    {
        grid = new();
        merges = new();
        if (string.IsNullOrWhiteSpace(rawOutput) || !rawOutput.Contains("<fcel>", StringComparison.Ordinal))
            return false;

        string body = rawOutput.Replace("\r\n", "\n");
        int first = body.IndexOf("<fcel>", StringComparison.Ordinal);
        if (first > 0)
        {
            int ls = body.LastIndexOf('\n', first);
            body = ls >= 0 ? body[(ls + 1)..] : body[first..];
        }

        var rowTokens = body.Split("<nl>", StringSplitOptions.RemoveEmptyEntries);
        var meta = new List<List<(string Tag, int ARow, int ACol, int RSpan, int CSpan)>>();

        foreach (var rawRow in rowTokens)
        {
            var matches = OtslTokenRegex.Matches(rawRow);
            if (matches.Count == 0) continue;

            int rIdx = grid.Count;
            var rowVals = new List<string>();
            var rowMeta = new List<(string Tag, int ARow, int ACol, int RSpan, int CSpan)>();

            foreach (Match m in matches)
            {
                int cIdx = rowVals.Count;
                string tag = m.Groups[1].Value;
                string val = CleanCellText(m.Groups[2].Value);

                switch (tag)
                {
                    case "fcel":
                        rowVals.Add(val);
                        rowMeta.Add(("fcel", rIdx, cIdx, 1, 1));
                        break;
                    case "ecel":
                        rowVals.Add(string.Empty);
                        rowMeta.Add(("ecel", rIdx, cIdx, 1, 1));
                        break;
                    case "lcel":
                    {
                        rowVals.Add(string.Empty);
                        int ar = rIdx, ac = cIdx - 1;
                        if (ac >= 0)
                        {
                            var prev = rowMeta[ac];
                            ar = prev.ARow; ac = prev.ACol;
                            if (ar < meta.Count)
                            {
                                var a = meta[ar][ac];
                                meta[ar][ac] = a with { CSpan = Math.Max(a.CSpan, cIdx - ac + 1) };
                            }
                            else
                            {
                                var a = rowMeta[ac];
                                rowMeta[ac] = a with { CSpan = Math.Max(a.CSpan, cIdx - ac + 1) };
                            }
                        }
                        rowMeta.Add(("lcel", ar, Math.Max(0, ac), 1, 1));
                        break;
                    }
                    case "ucel":
                    {
                        rowVals.Add(string.Empty);
                        int ar = rIdx - 1, ac = cIdx;
                        if (ar >= 0 && ac < meta[ar].Count)
                        {
                            var above = meta[ar][ac];
                            ar = above.ARow; ac = above.ACol;
                            var a = meta[ar][ac];
                            meta[ar][ac] = a with { RSpan = Math.Max(a.RSpan, rIdx - ar + 1) };
                        }
                        rowMeta.Add(("ucel", Math.Max(0, ar), ac, 1, 1));
                        break;
                    }
                    case "xcel":
                    {
                        rowVals.Add(string.Empty);
                        int ar = rIdx - 1, ac = cIdx - 1;
                        if (ar >= 0 && ac >= 0 && ac < meta[ar].Count)
                        {
                            var diag = meta[ar][ac];
                            ar = diag.ARow; ac = diag.ACol;
                            var a = meta[ar][ac];
                            meta[ar][ac] = a with { RSpan = Math.Max(a.RSpan, rIdx - ar + 1), CSpan = Math.Max(a.CSpan, cIdx - ac + 1) };
                        }
                        rowMeta.Add(("xcel", Math.Max(0, ar), Math.Max(0, ac), 1, 1));
                        break;
                    }
                }
            }

            if (rowVals.Count > 0)
            {
                grid.Add(rowVals);
                meta.Add(rowMeta);
            }
        }

        if (grid.Count == 0) return false;
        for (int r = 0; r < meta.Count; r++)
        {
            for (int c = 0; c < meta[r].Count; c++)
            {
                var cell = meta[r][c];
                if (cell.Tag == "fcel" && (cell.RSpan > 1 || cell.CSpan > 1))
                    merges.Add(new MergedCellRange(r, c, cell.RSpan, cell.CSpan));
            }
        }
        return true;
    }

    public static (List<List<string>> Rows, List<MergedCellRange> Merges) ParseHtmlTableWithSpans(string html)
    {
        var rows = new List<List<string>>();
        var merges = new List<MergedCellRange>();
        var occupied = new HashSet<(int Row, int Col)>();

        int rIdx = 0;
        foreach (Match rowMatch in RowRegex.Matches(html))
        {
            while (rows.Count <= rIdx) rows.Add(new List<string>());
            int cIdx = 0;

            foreach (Match cellMatch in CellRegex.Matches(rowMatch.Groups[1].Value))
            {
                while (occupied.Contains((rIdx, cIdx))) cIdx++;
                string attrs = cellMatch.Groups[2].Value;
                int colSpan = int.TryParse(ColSpanRegex.Match(attrs).Groups[1].Value, out int cs) ? Math.Clamp(cs, 1, 32) : 1;
                int rowSpan = int.TryParse(RowSpanRegex.Match(attrs).Groups[1].Value, out int rs) ? Math.Clamp(rs, 1, 32) : 1;

                string body = CheckedCheckboxRegex.Replace(cellMatch.Groups[3].Value, " ☑ ");
                body = UncheckedCheckboxRegex.Replace(body, " ☐ ");
                body = BrRegex.Replace(body, " ");
                body = TagStripRegex.Replace(body, " ");
                body = CleanCellText(WebUtility.HtmlDecode(body));

                while (rows[rIdx].Count <= cIdx + colSpan - 1) rows[rIdx].Add(string.Empty);
                rows[rIdx][cIdx] = body;

                if (rowSpan > 1 || colSpan > 1)
                    merges.Add(new MergedCellRange(rIdx, cIdx, rowSpan, colSpan));

                for (int rr = rIdx; rr < rIdx + rowSpan; rr++)
                {
                    while (rows.Count <= rr) rows.Add(new List<string>());
                    for (int cc = cIdx; cc < cIdx + colSpan; cc++)
                    {
                        while (rows[rr].Count <= cc) rows[rr].Add(string.Empty);
                        occupied.Add((rr, cc));
                    }
                }
                cIdx += colSpan;
            }
            rIdx++;
        }

        return (rows.Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).ToList(), merges);
    }

    private static List<List<string>> ParseMarkdownPipeTable(string text)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.Contains('|') || MdDividerRegex.IsMatch(line)) continue;
            var trimmed = line.Trim('|');
            var cells = trimmed.Split('|').Select(CleanCellText).ToList();
            if (cells.Any(c => !string.IsNullOrWhiteSpace(c))) rows.Add(cells);
        }
        return rows;
    }

    private static bool LooksLikeMarkdownTable(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Count(l => l.Contains('|') && l.Split('|').Length >= 3) >= 2;
    }

    private static string StripCodeFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        int nl = trimmed.IndexOf('\n');
        if (nl >= 0) trimmed = trimmed[(nl + 1)..];
        if (trimmed.EndsWith("```", StringComparison.Ordinal)) trimmed = trimmed[..^3];
        return trimmed.Trim();
    }

    private static string CleanCellText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Replace("[x]", "☑", StringComparison.OrdinalIgnoreCase)
                      .Replace("[ ]", "☐", StringComparison.Ordinal);
        s = InlineLatexRegex.Replace(s, "$1");
        return StrikeDetector.NormalizeCellText(s);
    }
}
