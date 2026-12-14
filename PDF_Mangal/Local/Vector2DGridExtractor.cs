using System.Text;
using System.Text.RegularExpressions;
using PDF_AP.Core.Models;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PDF_AP.Core.Local;

/// <summary>
/// True 2D (HSeg x VSeg) local vector table extractor:
/// - Resolves active vertical dividers per horizontal row band (no global colLines bleed across mixed sub-tables).
/// - Uses per-band/per-row font height tolerances for borderless fallback.
/// - Guarantees 100% word conservation (never drops outside words or small notes).
/// </summary>
public static class Vector2DGridExtractor
{
    public sealed record HSeg(double Y, double Left, double Right, bool Dashed = false);
    public sealed record VSeg(double X, double Bottom, double Top);

    public static (List<HSeg> HSegs, List<VSeg> VSegs, int DashedHCount) ExtractVectorSegments(
        Page page,
        IReadOnlyList<Letter> letters)
    {
        var rawH = new List<HSeg>();
        var rawV = new List<VSeg>();
        int dashedH = 0;

        foreach (var path in StrikeDetector.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
        {
            bool dashed = path.LineDashPattern is { Array.Count: > 0 };
            var pr = path.GetBoundingRectangle();
            if (pr != null)
            {
                if (pr.Value.Height <= 2.8 && pr.Value.Width >= 8.0)
                    rawH.Add(new HSeg((pr.Value.Bottom + pr.Value.Top) / 2.0, pr.Value.Left, pr.Value.Right, dashed));
                if (pr.Value.Width <= 2.8 && pr.Value.Height >= 6.0)
                    rawV.Add(new VSeg((pr.Value.Left + pr.Value.Right) / 2.0, pr.Value.Bottom, pr.Value.Top));
            }

            foreach (var sp in path)
            {
                foreach (var cmd in sp.Commands)
                {
                    if (cmd is PdfSubpath.Line l)
                    {
                        double dx = Math.Abs(l.To.X - l.From.X);
                        double dy = Math.Abs(l.To.Y - l.From.Y);
                        if (dy <= 1.5 && dx >= 6.0)
                        {
                            rawH.Add(new HSeg((l.From.Y + l.To.Y) / 2.0, Math.Min(l.From.X, l.To.X), Math.Max(l.From.X, l.To.X), dashed));
                            if (dashed && dx >= 8.0) dashedH++;
                        }
                        else if (dx <= 1.5 && dy >= 5.0)
                        {
                            rawV.Add(new VSeg((l.From.X + l.To.X) / 2.0, Math.Min(l.From.Y, l.To.Y), Math.Max(l.From.Y, l.To.Y)));
                        }
                    }
                }
            }
        }

        bool CrossesTextMidBand(double y, double left, double right)
        {
            if (letters.Count == 0) return false;
            int crossed = 0, near = 0;
            foreach (var l in letters)
            {
                if (string.IsNullOrEmpty(l.Value) || !char.IsLetterOrDigit(l.Value[0])) continue;
                var b = l.BoundingBox;
                double cx = (b.Left + b.Right) / 2.0;
                if (cx < left || cx > right) continue;
                double lh = Math.Max(0.5, b.Top - b.Bottom);
                if (y >= b.Bottom - 2.0 && y <= b.Top + 2.0) near++;
                if (y >= b.Bottom + 0.20 * lh && y <= b.Bottom + 0.80 * lh) crossed++;
            }
            return crossed >= 2 && (near <= 4 || crossed >= near * 0.55);
        }

        var mergedH = MergeHorizontalSegments(rawH)
            .Where(h => !CrossesTextMidBand(h.Y, h.Left, h.Right))
            .ToList();
        var mergedV = MergeVerticalSegments(rawV);
        return (mergedH, mergedV, dashedH);
    }

    public static bool TryExtract2DTable(
        Page page,
        IReadOnlyList<StrikeBox> strikes,
        out List<List<string>> rows,
        out List<MergedCellRange> merges,
        out List<VisualWord> allWords,
        out string modeLabel)
    {
        rows = new();
        merges = new();
        modeLabel = "Local2D";
        var letters = page.Letters ?? Array.Empty<Letter>();
        if (letters.Count == 0)
        {
            allWords = new();
            return false;
        }

        var (hSegs, vSegs, _) = ExtractVectorSegments(page, letters);

        // Build words visually FIRST (without slicing across unrelated sub-table lines globally)
        allWords = VisualWordBuilder.BuildVisualWords(page, strikes);
        if (allWords.Count == 0) return false;

        double pageW = page.Width > 0 ? page.Width : 600.0;
        double pageH = page.Height > 0 ? page.Height : 800.0;

        // Identify major table row lines (wide horizontal borders spanning >= 16% of page width)
        var tableH = hSegs
            .Where(h => h.Right - h.Left >= pageW * 0.16)
            .ToList();
        var rowYs = ClusterCoords(tableH.Select(h => h.Y).ToList(), 2.2)
            .OrderByDescending(y => y)
            .ToList();

        // Require a real bordered grid; otherwise check API-610 2-panel datasheet or fall back
        var tallVs = vSegs.Where(v => v.Top - v.Bottom >= Math.Min(18.0, pageH * 0.025)).ToList();
        var globalColXs = ClusterCoords(tallVs.Select(v => v.X).ToList(), 2.5).OrderBy(x => x).ToList();

        // Only try API-610 2-panel datasheet extractor when the page is NOT already a multi-column (>=6) bordered grid
        if (!(rowYs.Count >= 4 && globalColXs.Count >= 6) &&
            Api610DatasheetExtractor.TryExtract(page, allWords, hSegs, vSegs, out rows, out merges, out modeLabel))
        {
            return true;
        }

        if (rowYs.Count >= 4 && globalColXs.Count >= 3)
        {
            double tableTop = rowYs[0];
            double tableBot = rowYs[^1];
            double tableLeft = globalColXs[0];
            double tableRight = globalColXs[^1];

            // Pre-check that the bordered grid actually covers >= 45% of words (not just a corner page-number box)
            // AND does not clip prose horizontally across a missing outer border (e.g. cover/notes pages).
            int wordsInYRange = allWords.Count(w =>
            {
                double cy = (w.Bottom + w.Top) / 2.0;
                return cy <= tableTop + 2.5 && cy >= tableBot - 2.5;
            });
            int approxInside = allWords.Count(w =>
            {
                double cx = (w.Left + w.Right) / 2.0;
                double cy = (w.Bottom + w.Top) / 2.0;
                return cy <= tableTop + 2.5 && cy >= tableBot - 2.5 && cx >= tableLeft - 3.0 && cx <= tableRight + 3.0;
            });
            int outsideHorizontally = Math.Max(0, wordsInYRange - approxInside);

            if (approxInside >= Math.Max(8, allWords.Count * 0.45) &&
                outsideHorizontally <= Math.Max(6, (int)(wordsInYRange * 0.12)))
            {
                // Re-build words with table vertical columns so tight adjacent cells never merge across a column border
                var gridWords = VisualWordBuilder.BuildVisualWords(
                    page,
                    strikes,
                    globalColXs,
                    vSegs.Select(v => (v.X, v.Bottom, v.Top)).ToList(),
                    rowYs);

                var assigned = new HashSet<int>();
                var grid = new List<List<string>>();

                var aboveWords = new List<VisualWord>();
                var belowWords = new List<VisualWord>();
                var insideIndices = new List<int>();

                for (int i = 0; i < gridWords.Count; i++)
                {
                    var w = gridWords[i];
                    double cx = (w.Left + w.Right) / 2.0;
                    double cy = (w.Bottom + w.Top) / 2.0;
                    if (cy > tableTop + 2.5) { aboveWords.Add(w); assigned.Add(i); }
                    else if (cy < tableBot - 2.5) { belowWords.Add(w); assigned.Add(i); }
                    else if (cx >= tableLeft - 3.0 && cx <= tableRight + 3.0) { insideIndices.Add(i); }
                }

                if (aboveWords.Count > 0)
                {
                    grid.AddRange(ExtractColumnAlignedRows(aboveWords));
                }

                int canonicalCols = globalColXs.Count - 1;
                int populatedBands = 0;
                int bandsWithInternalV = 0;
                int smashedMultiTokenCells = 0;
                int maxBandWordCount = 0;

                for (int r = 0; r < rowYs.Count - 1; r++)
                {
                    double yTop = rowYs[r];
                    double yBot = r == rowYs.Count - 2 ? rowYs[r + 1] - 2.0 : rowYs[r + 1];
                    double bandH = yTop - yBot;

                    var bandWordIndices = insideIndices
                        .Where(idx => !assigned.Contains(idx))
                        .Where(idx =>
                        {
                            double cy = (gridWords[idx].Bottom + gridWords[idx].Top) / 2.0;
                            return cy >= yBot && cy <= yTop + 1.5;
                        })
                        .ToList();

                    if (bandWordIndices.Count == 0) continue;
                    populatedBands++;
                    if (bandWordIndices.Count > maxBandWordCount) maxBandWordCount = bandWordIndices.Count;

                    double minVOverlap = r == 0 ? Math.Min(bandH * 0.20, 2.5) : Math.Min(bandH * 0.45, 6.0);
                    var activeBandV = tallVs
                        .Where(v => Math.Min(v.Top, yTop) - Math.Max(v.Bottom, yBot) >= minVOverlap)
                        .Select(v => v.X)
                        .ToList();
                    if (activeBandV.Any(vx => vx > tableLeft + 2.5 && vx < tableRight - 2.5))
                    {
                        bandsWithInternalV++;
                    }
                    activeBandV.Add(tableLeft);
                    activeBandV.Add(tableRight);
                    var bandCols = ClusterCoords(activeBandV, 2.5).OrderBy(x => x).ToList();
                    if (bandCols.Count < 2) bandCols = globalColXs;

                    var visualSlices = r == 0
                        ? new List<List<int>> { bandWordIndices }
                        : SplitBandIfAnchorColumnHasMultipleRows(bandWordIndices, gridWords, bandCols, bandH);
                    foreach (var slice in visualSlices)
                    {
                        var cellWords = Enumerable.Range(0, canonicalCols).Select(_ => new List<VisualWord>()).ToList();

                        int bandColCount = Math.Max(1, bandCols.Count - 1);
                        var bandBuckets = Enumerable.Range(0, bandColCount).Select(_ => new List<VisualWord>()).ToList();
                        foreach (int idx in slice)
                        {
                            var w = gridWords[idx];
                            double cx = (w.Left + w.Right) / 2.0;
                            int bCol = ResolveCol(cx, bandCols);
                            bandBuckets[bCol].Add(w);
                            assigned.Add(idx);
                        }

                        for (int bc = 0; bc < bandColCount; bc++)
                        {
                            if (bandBuckets[bc].Count == 0) continue;
                            // Detect unruled multi-column matrix/table smashed into one wide cell container (e.g. "500 N N N N P E E...")
                            var lineY0 = (bandBuckets[bc][0].Bottom + bandBuckets[bc][0].Top) / 2.0;
                            var firstLine = bandBuckets[bc]
                                .Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - lineY0) <= Math.Max(2.5, w.Height * 0.7))
                                .OrderBy(w => w.Left)
                                .ToList();
                            if (firstLine.Count >= 5)
                            {
                                double medW = firstLine.Select(w => w.Height).OrderBy(h => h).ElementAt(firstLine.Count / 2);
                                int wideColGaps = 0;
                                for (int k = 1; k < firstLine.Count; k++)
                                {
                                    if (firstLine[k].Left - firstLine[k - 1].Right >= Math.Max(4.5, medW * 1.15))
                                        wideColGaps++;
                                }
                                if (wideColGaps >= 4 && firstLine.Average(w => w.Text.Length) <= 6.0)
                                    smashedMultiTokenCells++;
                            }

                            double spanMidX = (bandCols[bc] + Math.Min(bandCols[bc] + 8.0, (bandCols[bc] + bandCols[bc + 1]) / 2.0)) / 2.0;
                            double firstWordCx = bandBuckets[bc].Min(w => (w.Left + w.Right) / 2.0);
                            int canonCol = ResolveCol(Math.Max(bandCols[bc] + 0.5, Math.Min(firstWordCx, spanMidX)), globalColXs);
                            cellWords[canonCol].AddRange(bandBuckets[bc]);
                        }

                        var rowCells = cellWords.Select(StrikeDetector.FormatCellWords).ToList();
                        if (rowCells.Any(c => !string.IsNullOrWhiteSpace(c)))
                        {
                            grid.Add(rowCells);
                        }
                    }
                }

                // Reject global 2D grid if too few rows share vertical dividers, one unruled prose box dominates a sparse grid, or cells smashed multi-column rows!
                bool unruledProseFrame = insideIndices.Count >= 30 && populatedBands <= 3 && globalColXs.Count <= 4 &&
                                         maxBandWordCount > insideIndices.Count * 0.70;
                bool realGridStructure = !unruledProseFrame &&
                                         (populatedBands < 6 || bandsWithInternalV >= populatedBands * 0.40) &&
                                         smashedMultiTokenCells < 3;
                if (realGridStructure)
                {
                    var orphanWords = new List<VisualWord>();
                    for (int i = 0; i < gridWords.Count; i++)
                    {
                        if (!assigned.Contains(i)) orphanWords.Add(gridWords[i]);
                    }
                    if (orphanWords.Count > 0) belowWords.AddRange(orphanWords);
                    if (belowWords.Count > 0) grid.AddRange(ExtractColumnAlignedRows(belowWords));

                    NormalizeGridWidth(grid);
                    if (grid.Count > 0)
                    {
                        allWords = gridWords;
                        rows = grid;
                        StrikeDetector.ApplyRowLevelConsistency(rows);
                        modeLabel = "Local2D (Vector Grid + Per-Band Columns)";
                        return true;
                    }
                }
            }
        }

        // If bordered 2D grid did not claim the page (e.g. API-610 datasheet with dense header lines but unruled dashed rows), check API-610 extractor now
        if (Api610DatasheetExtractor.TryExtract(page, allWords, hSegs, vSegs, out rows, out merges, out modeLabel))
        {
            return true;
        }

        // Multi-block XY-cut spatial layout splitter for mixed >=3-block pages (e.g. DEP Rating + Matrix + Notes + Titleblock)
        if (TryExtractSpatialRegions(page, allWords, hSegs, vSegs, out var regionRows, requireThreeBlocks: true))
        {
            rows = regionRows;
            NormalizeGridWidth(rows);
            StrikeDetector.ApplyRowLevelConsistency(rows);
            modeLabel = "Local2D (XY-Cut Spatial Regions)";
            return true;
        }

        // Clean 2-zone vertical split (Left Zone / Right Zone)
        if (TryExtractTwoZones(page, allWords, hSegs, vSegs, out var zoneRows))
        {
            rows = zoneRows;
            NormalizeGridWidth(rows);
            StrikeDetector.ApplyRowLevelConsistency(rows);
            modeLabel = "Local2D (Two-Zone)";
            return true;
        }

        // Header/Footer + single table body XY-cut split (prevents top-right page number box from shifting body cols!)
        if (TryExtractSpatialRegions(page, allWords, hSegs, vSegs, out var singleBodyRows, requireThreeBlocks: false))
        {
            rows = singleBodyRows;
            NormalizeGridWidth(rows);
            StrikeDetector.ApplyRowLevelConsistency(rows);
            modeLabel = "Local2D (XY-Cut Spatial Regions)";
            return true;
        }

        rows = ExtractColumnAlignedRows(allWords);
        NormalizeGridWidth(rows);
        StrikeDetector.ApplyRowLevelConsistency(rows);
        modeLabel = "Local2D (Column Aligned)";
        return rows.Count > 0;
    }

    public static List<List<string>> ExtractColumnAlignedRows(List<VisualWord> words)
    {
        if (words.Count == 0) return new List<List<string>>();

        // Group into visual Y lines using per-line height (not a single global font height!)
        var orderedY = words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ThenBy(w => w.Left).ToList();
        var visualLines = new List<List<VisualWord>>();

        foreach (var w in orderedY)
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            List<VisualWord>? target = null;
            double bestDist = double.MaxValue;
            for (int i = visualLines.Count - 1; i >= 0; i--)
            {
                var line = visualLines[i];
                double seedY = (line[0].Bottom + line[0].Top) / 2.0;
                double lineY = line.Average(x => (x.Bottom + x.Top) / 2.0);
                double dist = Math.Abs(lineY - cy);
                if (dist > 14.0) break;

                double localH = line.Select(x => x.Height).OrderBy(h => h).ElementAt(line.Count / 2);
                double effH = Math.Max(w.Height, localH);
                double tol = Math.Clamp(effH * 0.52, 1.8, 4.0);
                if (Math.Abs(seedY - cy) > Math.Max(tol + 0.5, 4.5)) continue;

                // Measure vertical overlap against median line band (prevents one tall token from snowballing 10+ adjacent rows)
                double anchorTop = lineY + localH * 0.5;
                double anchorBot = lineY - localH * 0.5;
                double overlap = Math.Min(anchorTop, w.Top) - Math.Max(anchorBot, w.Bottom);
                if ((dist <= tol || overlap >= Math.Min(w.Height, localH) * 0.55) && dist < bestDist)
                {
                    bestDist = dist;
                    target = line;
                }
            }
            if (target != null) target.Add(w);
            else visualLines.Add(new List<VisualWord> { w });
        }

        // Merge horizontally adjacent words within the same cell using per-row local font height
        var rowTokens = new List<List<(double Left, double Right, List<VisualWord> Words)>>();
        foreach (var line in visualLines)
        {
            var sorted = line.OrderBy(w => w.Left).ToList();
            double rowMedH = sorted.Select(w => w.Height).OrderBy(h => h).ElementAt(sorted.Count / 2);
            bool compactMatrixLine = rowMedH <= 8.5 && sorted.Count >= 6 &&
                sorted.Count(w => w.Text.Length <= 5) >= Math.Max(6, (int)(sorted.Count * 0.55));
            double sameCellGap = compactMatrixLine
                ? Math.Clamp(rowMedH * 0.85, 3.2, 4.8)
                : Math.Max(5.5, rowMedH * 1.35);

            var cells = new List<(double Left, double Right, List<VisualWord> Words)>();
            var curWords = new List<VisualWord> { sorted[0] };
            double cL = sorted[0].Left, cR = sorted[0].Right;

            for (int i = 1; i < sorted.Count; i++)
            {
                double gap = sorted[i].Left - sorted[i - 1].Right;
                if (gap >= -1.5 && gap <= sameCellGap)
                {
                    curWords.Add(sorted[i]);
                    cR = Math.Max(cR, sorted[i].Right);
                }
                else
                {
                    cells.Add((cL, cR, curWords));
                    curWords = new List<VisualWord> { sorted[i] };
                    cL = sorted[i].Left;
                    cR = sorted[i].Right;
                }
            }
            cells.Add((cL, cR, curWords));
            if (cells.Count > 0) rowTokens.Add(cells);
        }

        // Cluster column left-edges cleanly (NEVER expand column MaxRight across wide subtitle rows!)
        var colAnchors = ClusterCoords(rowTokens.SelectMany(r => r.Select(c => c.Left)).ToList(), 10.0).OrderBy(x => x).ToList();
        if (colAnchors.Count == 0) return new List<List<string>>();

        // Re-split dense tabular cells whose internal word gaps (>= 0.55 * h) land directly onto distinct column anchors
        // (e.g. narrow 5-char matrix codes like "5001S 5011S 5021S" with 3.3-5.3pt gap aligning under "15 | 20 | 25" or "181S | 261S | 341S" columns).
        if (colAnchors.Count >= 4 && rowTokens.Count >= 2)
        {
            var anchorSupport = new int[colAnchors.Count];
            foreach (var rLine in rowTokens)
            {
                var seenCols = new HashSet<int>();
                foreach (var c in rLine)
                {
                    int col = NearestColAnchor(c.Left, colAnchors);
                    if (Math.Abs(c.Left - colAnchors[col]) <= 6.5) seenCols.Add(col);
                }
                foreach (int col in seenCols) anchorSupport[col]++;
            }

            int minSupport = rowTokens.Count <= 3 ? 1 : 2;
            for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
            {
                var refined = new List<(double Left, double Right, List<VisualWord> Words)>();
                foreach (var cell in rowTokens[rIdx])
                {
                    if (cell.Words.Count < 2) { refined.Add(cell); continue; }
                    bool isTabularCodeRun = cell.Words.Count(w =>
                        w.Text.Any(char.IsDigit) ||
                        (w.Text.Length <= 4 && w.Text.All(ch => char.IsUpper(ch) || ch == '-' || ch == '/'))) >= Math.Max(2, (int)(cell.Words.Count * 0.70));
                    if (!isTabularCodeRun) { refined.Add(cell); continue; }

                    double cellH = cell.Words.Select(w => w.Height).OrderBy(h => h).ElementAt(cell.Words.Count / 2);
                    double minSubGap = Math.Max(2.6, cellH * 0.55);

                    var part = new List<VisualWord> { cell.Words[0] };
                    int curCol = NearestColAnchor(cell.Words[0].Left, colAnchors);
                    for (int k = 1; k < cell.Words.Count; k++)
                    {
                        var prev = cell.Words[k - 1];
                        var cur = cell.Words[k];
                        double gap = cur.Left - prev.Right;
                        int candCol = NearestColAnchor(cur.Left, colAnchors);
                        double anchorDist = Math.Min(
                            Math.Abs(cur.Left - colAnchors[candCol]),
                            Math.Abs((cur.Left + cur.Right) / 2.0 - colAnchors[candCol]));

                        if (gap >= minSubGap && candCol > curCol && anchorSupport[candCol] >= 1 &&
                            (anchorSupport[candCol] >= minSupport ? anchorDist <= 6.5 : anchorDist <= 4.5))
                        {
                            refined.Add((part[0].Left, part[^1].Right, part));
                            part = new List<VisualWord> { cur };
                            curCol = candCol;
                        }
                        else
                        {
                            part.Add(cur);
                        }
                    }
                    refined.Add((part[0].Left, part[^1].Right, part));
                }
                rowTokens[rIdx] = refined;
            }
        }

        var result = new List<List<string>>(rowTokens.Count);
        foreach (var line in rowTokens)
        {
            var row = Enumerable.Repeat(string.Empty, colAnchors.Count).ToList();
            foreach (var cell in line)
            {
                int bestCol = NearestColAnchor(cell.Left, colAnchors);
                string cellText = StrikeDetector.FormatCellWords(cell.Words);
                row[bestCol] = string.IsNullOrWhiteSpace(row[bestCol]) ? cellText : $"{row[bestCol]} {cellText}";
            }
            if (row.Any(c => !string.IsNullOrWhiteSpace(c))) result.Add(row);
        }
        return result;
    }

    private static int NearestColAnchor(double x, List<double> colAnchors)
    {
        int bestCol = 0;
        double bestD = double.MaxValue;
        for (int c = 0; c < colAnchors.Count; c++)
        {
            double d = Math.Abs(x - colAnchors[c]);
            if (d < bestD) { bestD = d; bestCol = c; }
        }
        return bestCol;
    }

    private static bool TryExtractSpatialRegions(
        Page page,
        List<VisualWord> words,
        List<HSeg> hSegs,
        List<VSeg> vSegs,
        out List<List<string>> rows,
        bool requireThreeBlocks)
    {
        rows = new();
        if (words.Count < 10 || page.Width <= 0) return false;

        double medH = words.Select(w => w.Height).OrderBy(h => h).ElementAt(words.Count / 2);
        double minYGap = Math.Max(22.0, medH * 3.8);
        double minXGap = Math.Max(15.0, page.Width * 0.018);

        var blocks = SplitWordsByXyCut(words, hSegs, vSegs, minXGap, minYGap, depth: 0);
        int substantialBlocks = blocks.Count(b => b.Count >= 6);
        if (requireThreeBlocks ? substantialBlocks < 3 : blocks.Count < 2)
            return false;

        foreach (var block in blocks)
        {
            if (block.Count == 0) continue;
            double bL = block.Min(w => w.Left) - 4.0, bR = block.Max(w => w.Right) + 4.0;
            double bB = block.Min(w => w.Bottom) - 4.0, bT = block.Max(w => w.Top) + 4.0;
            double blockMedH = block.Select(w => w.Height).OrderBy(h => h).ElementAt(block.Count / 2);

            var localHs = hSegs.Where(h => h.Right >= bL && h.Left <= bR && h.Y >= bB && h.Y <= bT && h.Right - h.Left >= (bR - bL) * 0.35).ToList();
            var localVs = vSegs.Where(v => v.X >= bL && v.X <= bR && v.Top >= bB && v.Bottom <= bT && v.Top - v.Bottom >= Math.Min(20.0, (bT - bB) * 0.35)).ToList();

            var localRowYs = ClusterCoords(localHs.Select(h => h.Y).ToList(), 2.2).OrderByDescending(y => y).ToList();
            var localColXs = ClusterCoords(localVs.Select(v => v.X).ToList(), 2.5).OrderBy(x => x).ToList();

            if (localRowYs.Count >= 3 && localColXs.Count >= 3 && block.Count >= 6)
            {
                var candidateRows = new List<List<string>>();
                int smashedXCells = 0;
                int multiYBands = 0;

                for (int r = 0; r < localRowYs.Count - 1; r++)
                {
                    double yT = localRowYs[r], yB = r == localRowYs.Count - 2 ? localRowYs[r + 1] - 2.0 : localRowYs[r + 1];
                    var bandW = block.Where(w => { double cy = (w.Bottom + w.Top) / 2.0; return cy >= yB && cy <= yT + 1.5; }).ToList();
                    if (bandW.Count == 0) continue;
                    var buckets = Enumerable.Range(0, localColXs.Count - 1).Select(_ => new List<VisualWord>()).ToList();
                    foreach (var w in bandW)
                    {
                        int col = ResolveCol((w.Left + w.Right) / 2.0, localColXs);
                        buckets[col].Add(w);
                    }

                    bool bandHasMultiY = false;
                    foreach (var bucket in buckets)
                    {
                        if (bucket.Count == 0) continue;
                        var yLines = ClusterCoords(bucket.Select(w => (w.Bottom + w.Top) / 2.0).ToList(), Math.Clamp(blockMedH * 0.65, 2.0, 4.2));
                        if ((yT - yB) >= Math.Max(14.0, blockMedH * 3.0) && yLines.Count >= 3)
                            bandHasMultiY = true;

                        double y0 = (bucket[0].Bottom + bucket[0].Top) / 2.0;
                        var firstLine = bucket
                            .Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - y0) <= Math.Max(2.5, w.Height * 0.7))
                            .OrderBy(w => w.Left)
                            .ToList();
                        if (firstLine.Count >= 4)
                        {
                            int wideGaps = 0;
                            for (int k = 1; k < firstLine.Count; k++)
                            {
                                if (firstLine[k].Left - firstLine[k - 1].Right >= Math.Max(4.5, blockMedH * 1.05))
                                    wideGaps++;
                            }
                            if (wideGaps >= 3 && firstLine.Average(w => w.Text.Length) <= 6.5)
                                smashedXCells++;
                        }
                    }
                    if (bandHasMultiY) multiYBands++;

                    var rowCells = buckets.Select(StrikeDetector.FormatCellWords).ToList();
                    if (rowCells.Any(c => !string.IsNullOrWhiteSpace(c))) candidateRows.Add(rowCells);
                }

                if (smashedXCells == 0 && multiYBands <= 1 && candidateRows.Count > 0)
                {
                    rows.AddRange(candidateRows);
                    continue;
                }
            }

            rows.AddRange(ExtractColumnAlignedRows(block));
        }

        return rows.Count > 0;
    }

    private static List<List<VisualWord>> SplitWordsByXyCut(
        List<VisualWord> words,
        List<HSeg> hSegs,
        List<VSeg> vSegs,
        double minXGap,
        double minYGap,
        int depth)
    {
        if (words.Count <= 4 || depth >= 5) return new List<List<VisualWord>> { words };

        // 1. Horizontal Y-cut across clear empty full-width bands (peels page header/footer & stacked mini-tables)
        var byY = words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList();
        double minBotSoFar = byY[0].Bottom;
        for (int i = 1; i < byY.Count; i++)
        {
            if (minBotSoFar - byY[i].Top >= minYGap)
            {
                var res = new List<List<VisualWord>>();
                res.AddRange(SplitWordsByXyCut(byY.Take(i).ToList(), hSegs, vSegs, minXGap, minYGap, depth + 1));
                res.AddRange(SplitWordsByXyCut(byY.Skip(i).ToList(), hSegs, vSegs, minXGap, minYGap, depth + 1));
                return res;
            }
            minBotSoFar = Math.Min(minBotSoFar, byY[i].Bottom);
        }

        // 2. Vertical X-cut across clear gutters ONLY when geometry confirms independent side-by-side panels (not a single wide table!)
        double blkBot = words.Min(w => w.Bottom), blkTop = words.Max(w => w.Top);
        var byX = words.OrderBy(w => w.Left).ToList();
        double maxRightSoFar = byX[0].Right;
        for (int i = 1; i < byX.Count; i++)
        {
            double gap = byX[i].Left - maxRightSoFar;
            bool hasVerticalBoxDivider = gap >= 1.5 && vSegs.Any(v =>
                v.X >= maxRightSoFar - 2.5 && v.X <= byX[i].Left + 2.5 &&
                Math.Min(v.Top, blkTop) - Math.Max(v.Bottom, blkBot) >= Math.Max(28.0, (blkTop - blkBot) * 0.22));
            if ((gap >= minXGap || hasVerticalBoxDivider) && i >= 6 && byX.Count - i >= 6)
            {
                double splitX = (maxRightSoFar + byX[i].Left) / 2.0;
                var leftW = byX.Take(i).ToList();
                var rightW = byX.Skip(i).ToList();
                if (ShouldAllowVerticalSplit(leftW, rightW, splitX, gap, hSegs, vSegs, blkBot, blkTop))
                {
                    var res = new List<List<VisualWord>>();
                    res.AddRange(SplitWordsByXyCut(leftW, hSegs, vSegs, minXGap, minYGap, depth + 1));
                    res.AddRange(SplitWordsByXyCut(rightW, hSegs, vSegs, minXGap, minYGap, depth + 1));
                    return res;
                }
            }
            maxRightSoFar = Math.Max(maxRightSoFar, byX[i].Right);
        }

        return new List<List<VisualWord>> { words };
    }

    private static bool ShouldAllowVerticalSplit(
        List<VisualWord> leftWords,
        List<VisualWord> rightWords,
        double splitX,
        double gap,
        List<HSeg> hSegs,
        List<VSeg> vSegs,
        double blkBot,
        double blkTop)
    {
        var leftCols = ClusterCoords(leftWords.Select(w => w.Left).ToList(), 12.0).Count;
        var rightCols = ClusterCoords(rightWords.Select(w => w.Left).ToList(), 12.0).Count;

        // Never peel a narrow sequential row-number column (e.g. 1..67 datasheet gutter) off a multi-column body
        double leftSpanW = leftWords.Max(w => w.Right) - leftWords.Min(w => w.Left);
        if (leftSpanW <= 42.0 &&
            leftWords.Count(w => w.Text.Trim('.').All(char.IsDigit)) >= Math.Max(4, (int)(leftWords.Count * 0.60)))
            return false;

        var crossingHs = hSegs.Where(h =>
            h.Y >= blkBot && h.Y <= blkTop &&
            h.Left < splitX - 8.0 && h.Right > splitX + 8.0).ToList();

        if (crossingHs.Count == 0) return true;

        var leftYs = ClusterCoords(leftWords.Select(w => (w.Bottom + w.Top) / 2.0).ToList(), 3.2);
        var rightYs = ClusterCoords(rightWords.Select(w => (w.Bottom + w.Top) / 2.0).ToList(), 3.2);
        double syncRatio = 1.0;
        if (leftYs.Count >= 4 && rightYs.Count >= 4)
        {
            int matched = leftYs.Count(ly => rightYs.Any(ry => Math.Abs(ly - ry) <= 3.5));
            syncRatio = (double)matched / Math.Max(leftYs.Count, rightYs.Count);
        }

        // Never peel a single synchronized column (e.g. "Sr. No 1..74") off a wide table bounded by H-rules
        if ((leftCols <= 1 || rightCols <= 1) && syncRatio >= 0.70)
            return false;

        // Vertical boundary divider inside the gutter separates two distinct panels even on ledger paper
        bool hasVerticalDivider = vSegs.Any(v =>
            Math.Abs(v.X - splitX) <= 26.0 &&
            Math.Min(v.Top, blkTop) - Math.Max(v.Bottom, blkBot) >= Math.Max(28.0, (blkTop - blkBot) * 0.22));
        if (hasVerticalDivider) return true;

        double maxSpan = crossingHs.Max(h => h.Right - h.Left);
        var innerHs = hSegs.Where(h =>
            h.Y >= blkBot && h.Y <= blkTop &&
            h.Right - h.Left >= 45.0 &&
            h.Right - h.Left < maxSpan - 12.0).ToList();

        // An inner (non-page-frame) rule crossing splitX proves left and right belong to ONE unified table
        if (innerHs.Any(h => h.Left < splitX - 10.0 && h.Right > splitX + 10.0))
            return false;

        // Disjoint sub-table rules sitting purely on Left or purely on Right prove two independent tables over ledger paper
        bool hasDisjointSideRules = innerHs.Any(h => h.Right <= splitX + 10.0 || h.Left >= splitX - 10.0);
        if (hasDisjointSideRules && gap >= 16.0 && leftWords.Count >= 10 && rightWords.Count >= 10)
            return true;

        // Even with uniform page-width ledger rules only, independent multi-column tables have mismatched Y rows
        if (leftCols >= 2 && rightCols >= 2 && leftYs.Count >= 4 && rightYs.Count >= 4 && syncRatio < 0.65)
            return true;

        return false;
    }

    private static bool TryExtractTwoZones(Page page, List<VisualWord> words, List<HSeg> hSegs, List<VSeg> vSegs, out List<List<string>> rows)
    {
        rows = new();
        if (words.Count < 16 || page.Width <= 0) return false;

        double splitX = -1;
        var centerV = vSegs
            .Where(v => v.X >= page.Width * 0.36 && v.X <= page.Width * 0.64 && v.Top - v.Bottom >= page.Height * 0.40)
            .OrderByDescending(v => v.Top - v.Bottom)
            .FirstOrDefault();

        double minGap = Math.Max(16.0, page.Width * 0.020);
        if (centerV != null && words.Count(w => w.Left < centerV.X && w.Right > centerV.X) <= 2)
        {
            splitX = centerV.X;
        }
        else
        {
            double bestGap = 0;
            double blkBot = words.Min(w => w.Bottom), blkTop = words.Max(w => w.Top);
            for (double x = page.Width * 0.32; x <= page.Width * 0.68; x += 3.0)
            {
                var leftW = words.Where(w => w.Right <= x).ToList();
                var rightW = words.Where(w => w.Left >= x).ToList();
                if (leftW.Count < 8 || rightW.Count < 8) continue;
                if (words.Any(w => w.Left < x && w.Right > x)) continue;
                double gap = rightW.Min(w => w.Left) - leftW.Max(w => w.Right);
                if (gap >= minGap && gap > bestGap &&
                    ShouldAllowVerticalSplit(leftW, rightW, x, gap, hSegs, vSegs, blkBot, blkTop))
                {
                    bestGap = gap;
                    splitX = x;
                }
            }
        }

        if (splitX < 0) return false;

        var leftWords = words.Where(w => (w.Left + w.Right) / 2.0 <= splitX).ToList();
        var rightWords = words.Where(w => (w.Left + w.Right) / 2.0 > splitX).ToList();
        if (leftWords.Count < 5 || rightWords.Count < 5) return false;

        rows.Add(new List<string> { "[Left Zone]" });
        rows.AddRange(ExtractColumnAlignedRows(leftWords));
        rows.Add(new List<string> { "[Right Zone]" });
        rows.AddRange(ExtractColumnAlignedRows(rightWords));
        return rows.Count > 2;
    }

    private static List<List<int>> SplitBandIfAnchorColumnHasMultipleRows(
        List<int> indices,
        List<VisualWord> allWords,
        List<double> bandCols,
        double bandH)
    {
        if (indices.Count <= 1 || bandCols.Count < 2)
            return new List<List<int>> { indices };

        // Check if column 0 itself contains >= 2 distinct vertical row anchors (not just wrapped text in a description column!)
        double col0MaxX = bandCols[1];
        var col0Words = indices
            .Select(i => allWords[i])
            .Where(w => (w.Left + w.Right) / 2.0 < col0MaxX)
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        if (col0Words.Count < 2)
            return new List<List<int>> { indices };

        double col0H = col0Words.Average(w => w.Height);
        if (bandH < Math.Max(14.0, col0H * 3.5))
            return new List<List<int>> { indices };

        var col0Ys = col0Words.Select(w => (w.Bottom + w.Top) / 2.0).ToList();
        double minRowPitch = Math.Max(3.2, col0H * 1.45);
        int distinctCol0Lines = 1;
        double anchorY = col0Ys[0];
        for (int i = 1; i < col0Ys.Count; i++)
        {
            if (anchorY - col0Ys[i] > minRowPitch)
            {
                distinctCol0Lines++;
                anchorY = col0Ys[i];
            }
        }

        if (distinctCol0Lines < 2)
            return new List<List<int>> { indices };

        var sorted = indices.OrderByDescending(i => (allWords[i].Bottom + allWords[i].Top) / 2.0).ToList();
        var groups = new List<List<int>>();
        foreach (int idx in sorted)
        {
            var w = allWords[idx];
            double cy = (w.Bottom + w.Top) / 2.0;
            if (groups.Count > 0)
            {
                double lastY = groups[^1].Average(i => (allWords[i].Bottom + allWords[i].Top) / 2.0);
                double tol = Math.Clamp(w.Height * 0.60, 2.0, 5.0);
                if (Math.Abs(lastY - cy) <= tol)
                {
                    groups[^1].Add(idx);
                    continue;
                }
            }
            groups.Add(new List<int> { idx });
        }
        return groups.Count >= 2 ? groups : new List<List<int>> { indices };
    }

    private static int ResolveCol(double cx, List<double> colBounds)
    {
        int numCols = Math.Max(1, colBounds.Count - 1);
        if (cx < colBounds[0]) return 0;
        if (cx >= colBounds[^1]) return numCols - 1;
        for (int c = 0; c < numCols; c++)
        {
            bool last = c == numCols - 1;
            if (cx >= colBounds[c] && (last ? cx <= colBounds[c + 1] : cx < colBounds[c + 1])) return c;
        }
        return numCols - 1;
    }

    private static List<HSeg> MergeHorizontalSegments(List<HSeg> raw)
    {
        var result = new List<HSeg>();
        foreach (var g in raw.GroupBy(h => Math.Round(h.Y * 2.0) / 2.0))
        {
            var ordered = g.OrderBy(x => x.Left).ToList();
            double l = ordered[0].Left, r = ordered[0].Right, sumY = ordered[0].Y;
            int cnt = 1;
            bool dashed = ordered[0].Dashed;
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Left <= r + 4.0)
                {
                    r = Math.Max(r, ordered[i].Right);
                    sumY += ordered[i].Y;
                    cnt++;
                    dashed |= ordered[i].Dashed;
                }
                else
                {
                    result.Add(new HSeg(sumY / cnt, l, r, dashed));
                    l = ordered[i].Left; r = ordered[i].Right; sumY = ordered[i].Y; cnt = 1; dashed = ordered[i].Dashed;
                }
            }
            result.Add(new HSeg(sumY / cnt, l, r, dashed));
        }
        return result;
    }

    private static List<VSeg> MergeVerticalSegments(List<VSeg> raw)
    {
        var result = new List<VSeg>();
        foreach (var g in raw.GroupBy(v => Math.Round(v.X * 2.0) / 2.0))
        {
            var ordered = g.OrderBy(v => v.Bottom).ToList();
            double b = ordered[0].Bottom, t = ordered[0].Top, sumX = ordered[0].X;
            int cnt = 1;
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Bottom <= t + 4.0)
                {
                    t = Math.Max(t, ordered[i].Top);
                    sumX += ordered[i].X;
                    cnt++;
                }
                else
                {
                    result.Add(new VSeg(sumX / cnt, b, t));
                    b = ordered[i].Bottom; t = ordered[i].Top; sumX = ordered[i].X; cnt = 1;
                }
            }
            result.Add(new VSeg(sumX / cnt, b, t));
        }
        return result;
    }

    public static List<double> ClusterCoords(List<double> coords, double tolerance)
    {
        var res = new List<double>();
        if (coords.Count == 0) return res;
        var sorted = coords.OrderBy(x => x).ToList();
        double sum = sorted[0], anchor = sorted[0];
        int cnt = 1;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tolerance) { sum += sorted[i]; cnt++; }
            else { res.Add(sum / cnt); anchor = sorted[i]; sum = sorted[i]; cnt = 1; }
        }
        res.Add(sum / cnt);
        return res;
    }

    public static void NormalizeGridWidth(List<List<string>> rows)
    {
        if (rows.Count == 0) return;
        int maxCols = rows.Max(r => r.Count);
        foreach (var r in rows)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }
    }

    public static string BuildAlignedText(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
        }
        return sb.ToString().Trim();
    }
}
