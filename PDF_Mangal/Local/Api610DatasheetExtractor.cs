using System.Text.RegularExpressions;
using PDF_AP.Core.Models;
using UglyToad.PdfPig.Content;

namespace PDF_AP.Core.Local;

/// <summary>
/// Upgraded API 610 / 2-panel numbered datasheet extractor:
/// - Works on BOTH dashed-line and solid-line sheets AND continuation pages (>= 4 row anchors).
/// - Uses per-band active VSeg boundaries to place fields cleanly without global slot drift.
/// </summary>
public static class Api610DatasheetExtractor
{
    private static readonly Regex RowNumberRegex = new(@"^\d{1,3}$", RegexOptions.Compiled);

    public static bool TryExtract(
        Page page,
        List<VisualWord> allWords,
        List<Vector2DGridExtractor.HSeg> hSegs,
        List<Vector2DGridExtractor.VSeg> vSegs,
        out List<List<string>> rows,
        out List<MergedCellRange> merges,
        out string modeLabel)
    {
        rows = new();
        merges = new();
        modeLabel = "Local2D (API-610 Datasheet)";

        if (allWords.Count < 20 || page.Width <= 0 || page.Height <= 0) return false;

        // Detect sequential left-gutter row numbers (1..N or continuation like 42..65)
        var gutterCandidates = allWords
            .Where(w => w.Left <= page.Width * 0.12 && RowNumberRegex.IsMatch(w.Text.Replace("~~", "").Trim()))
            .Select(w => (Word: w, Val: int.Parse(w.Text.Replace("~~", "").Trim()), Cy: (w.Bottom + w.Top) / 2.0))
            .Where(x => x.Val >= 1 && x.Val <= 250)
            .OrderByDescending(x => x.Cy)
            .ToList();

        // Filter to a monotonically increasing sequence in reading order
        var anchors = new List<(VisualWord Word, int Val, double Cy)>();
        foreach (var cand in gutterCandidates)
        {
            if (anchors.Count == 0 || (cand.Val > anchors[^1].Val && cand.Val - anchors[^1].Val <= 5))
            {
                anchors.Add(cand);
            }
        }

        if (anchors.Count < 4) return false;

        double spanY = anchors[0].Cy - anchors[^1].Cy;
        double centerV = vSegs
            .Where(v => v.X >= page.Width * 0.40 && v.X <= page.Width * 0.65)
            .Sum(v => v.Top - v.Bottom);

        if (spanY < page.Height * 0.18 || centerV < spanY * 0.30) return false;

        double numGutterRightX = anchors.Max(a => a.Word.Right) + 2.0;
        double bodyTopY = anchors[0].Word.Top + 4.0;
        double bodyBotY = anchors[^1].Word.Bottom - 8.0;

        // Find dominant center divider X per Y
        double FindCenterX(double y)
        {
            var seg = vSegs
                .Where(v => v.X >= page.Width * 0.42 && v.X <= page.Width * 0.62 && y >= v.Bottom - 2.0 && y <= v.Top + 2.0)
                .OrderByDescending(v => v.Top - v.Bottom)
                .FirstOrDefault();
            return seg?.X ?? page.Width * 0.50;
        }

        // Reject if multiple numbered rows actually contain continuous prose sentences crossing cxMid (e.g. full-width Notes)
        int crossingRows = 0;
        for (int i = 0; i < anchors.Count; i++)
        {
            double bandTop = i == 0 ? bodyTopY : (anchors[i - 1].Cy + anchors[i].Cy) / 2.0;
            double bandBot = i == anchors.Count - 1 ? bodyBotY : (anchors[i].Cy + anchors[i + 1].Cy) / 2.0;
            double cxMid = FindCenterX(anchors[i].Cy);
            var rowWords = allWords
                .Where(w => !ReferenceEquals(w, anchors[i].Word) && w.Left >= numGutterRightX - 2.0)
                .Where(w => { double cy = (w.Bottom + w.Top) / 2.0; return cy <= bandTop && cy > bandBot; })
                .ToList();

            bool wordCrosses = rowWords.Any(w => w.Left < cxMid - 3.0 && w.Right > cxMid + 3.0);
            if (!wordCrosses)
            {
                var leftEdge = rowWords.Where(w => (w.Left + w.Right) / 2.0 <= cxMid).Select(w => w.Right).DefaultIfEmpty(double.MinValue).Max();
                var rightEdge = rowWords.Where(w => (w.Left + w.Right) / 2.0 > cxMid).Select(w => w.Left).DefaultIfEmpty(double.MaxValue).Min();
                if (leftEdge > double.MinValue && rightEdge < double.MaxValue && rightEdge - leftEdge < 10.0)
                    wordCrosses = true;
            }
            if (wordCrosses) crossingRows++;
        }
        if (crossingRows > Math.Max(4, anchors.Count / 3)) return false;

        var headerWords = allWords.Where(w => (w.Bottom + w.Top) / 2.0 > bodyTopY).ToList();
        if (headerWords.Count > 0)
        {
            rows.AddRange(Vector2DGridExtractor.ExtractColumnAlignedRows(headerWords));
        }

        // Group body words onto each numbered row band (preserving wrapped sub-lines and right-panel cells)
        for (int i = 0; i < anchors.Count; i++)
        {
            double bandTop = i == 0 ? bodyTopY : (anchors[i - 1].Cy + anchors[i].Cy) / 2.0;
            double bandBot = i == anchors.Count - 1 ? bodyBotY : (anchors[i].Cy + anchors[i + 1].Cy) / 2.0;

            var bandWords = allWords
                .Where(w => !ReferenceEquals(w, anchors[i].Word))
                .Where(w =>
                {
                    double cy = (w.Bottom + w.Top) / 2.0;
                    return cy <= bandTop && cy > bandBot;
                })
                .ToList();

            double cxMid = FindCenterX(anchors[i].Cy);
            var leftBand = bandWords.Where(w => w.Left >= numGutterRightX - 2.0 && (w.Left + w.Right) / 2.0 <= cxMid).ToList();
            var rightBand = bandWords.Where(w => (w.Left + w.Right) / 2.0 > cxMid).ToList();

            var leftCols = SplitPanelIntoFields(leftBand, vSegs, bandBot, bandTop);
            var rightCols = SplitPanelIntoFields(rightBand, vSegs, bandBot, bandTop);

            var row = new List<string> { anchors[i].Val.ToString() };
            row.AddRange(leftCols);
            while (row.Count < 5) row.Add(string.Empty);
            row.AddRange(rightCols);
            rows.Add(row);
        }

        var footerWords = allWords.Where(w => (w.Bottom + w.Top) / 2.0 <= bodyBotY).ToList();
        if (footerWords.Count > 0)
        {
            rows.AddRange(Vector2DGridExtractor.ExtractColumnAlignedRows(footerWords));
        }

        Vector2DGridExtractor.NormalizeGridWidth(rows);
        StrikeDetector.ApplyRowLevelConsistency(rows);
        modeLabel = $"Local2D (API-610 Datasheet, {anchors.Count} rows)";
        return rows.Count > 0;
    }

    private static List<string> SplitPanelIntoFields(
        List<VisualWord> panelWords,
        List<Vector2DGridExtractor.VSeg> vSegs,
        double yBot,
        double yTop)
    {
        if (panelWords.Count == 0) return new List<string>();

        double minX = panelWords.Min(w => w.Left);
        double maxX = panelWords.Max(w => w.Right);
        var activeVs = vSegs
            .Where(v => v.X > minX + 2.0 && v.X < maxX - 2.0 && Math.Min(v.Top, yTop) - Math.Max(v.Bottom, yBot) >= 4.0)
            .Select(v => v.X)
            .OrderBy(x => x)
            .ToList();

        if (activeVs.Count > 0)
        {
            var bounds = new List<double> { minX - 2.0 };
            bounds.AddRange(Vector2DGridExtractor.ClusterCoords(activeVs, 2.5));
            bounds.Add(maxX + 2.0);

            var buckets = Enumerable.Range(0, bounds.Count - 1).Select(_ => new List<VisualWord>()).ToList();
            foreach (var w in panelWords)
            {
                double cx = (w.Left + w.Right) / 2.0;
                int b = 0;
                for (int k = 0; k < bounds.Count - 1; k++)
                {
                    if (cx >= bounds[k] && (k == bounds.Count - 2 || cx < bounds[k + 1])) { b = k; break; }
                }
                buckets[b].Add(w);
            }
            return buckets.Select(StrikeDetector.FormatCellWords).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }

        // No internal V-lines: split by wide horizontal whitespace gaps (>= 10pt)
        var ordered = panelWords.OrderBy(w => w.Left).ToList();
        var fields = new List<List<VisualWord>> { new() { ordered[0] } };
        for (int i = 1; i < ordered.Count; i++)
        {
            double gap = ordered[i].Left - ordered[i - 1].Right;
            if (gap >= 10.0) fields.Add(new List<VisualWord> { ordered[i] });
            else fields[^1].Add(ordered[i]);
        }
        return fields.Select(StrikeDetector.FormatCellWords).ToList();
    }
}
