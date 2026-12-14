using System.Text;
using System.Text.RegularExpressions;
using PDF_AP.Core.Models;
using SkiaSharp;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;

namespace PDF_AP.Core.Local;

/// <summary>
/// Fixes the stream-order word-splitting bug:
/// clusters letters into visual (Y, X) bands before forming words,
/// recovers AcroForm widget text &amp; vector/raster checkbox/radio symbols globally.
/// </summary>
public static class VisualWordBuilder
{
    private static readonly Regex AlnumRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);

    public static List<VisualWord> BuildVisualWords(
        Page page,
        IReadOnlyList<StrikeBox> strikes,
        IReadOnlyList<double>? verticalColumnGrid = null,
        IReadOnlyList<(double X, double YBottom, double YTop)>? verticalSegments = null,
        IReadOnlyList<double>? horizontalRowGrid = null,
        bool includeSymbolsAndAnnotations = true)
    {
        var letters = page.Letters ?? Array.Empty<Letter>();
        if (letters.Count == 0) return new List<VisualWord>();

        var glyphs = StrikeDetector.CheckGlyphsStrikethrough(letters, strikes, verticalColumnGrid, horizontalRowGrid);
        var visualSorted = SortGlyphsVisually(glyphs);
        var words = GroupGlyphsIntoWords(visualSorted, verticalColumnGrid, verticalSegments);

        if (includeSymbolsAndAnnotations)
        {
            InjectWidgetAnnotationText(page, words);
            // Only inject vector/raster circle symbols on standard pages with real digital text;
            // large CAD sheets draw letters as small Bezier curves (which must NOT become ○).
            bool allowCircleSymbols = letters.Count >= 20 && Math.Max(page.Width, page.Height) < 1100.0;
            if (allowCircleSymbols)
            {
                InjectTinyVectorCircleSymbols(page, words);
                InjectTinyRasterCircleSymbols(page, words);
            }
        }

        return words;
    }

    /// <summary>
    /// Sorts horizontal glyphs into visual line bands (top-to-bottom, left-to-right),
    /// keeping rotated vertical glyphs grouped cleanly afterward.
    /// </summary>
    private static List<StrikeDetector.GlyphBox> SortGlyphsVisually(List<StrikeDetector.GlyphBox> glyphs)
    {
        if (glyphs.Count <= 1) return glyphs;

        var horiz = new List<StrikeDetector.GlyphBox>(glyphs.Count);
        var rotated = new List<StrikeDetector.GlyphBox>();
        foreach (var g in glyphs)
        {
            if (g.IsRotated) rotated.Add(g);
            else horiz.Add(g);
        }

        horiz.Sort((a, b) =>
        {
            int cmpY = b.CenterY.CompareTo(a.CenterY);
            return cmpY != 0 ? cmpY : a.Left.CompareTo(b.Left);
        });

        var bands = new List<(double AnchorY, double AnchorH, double AnchorBot, double AnchorTop, int AnchorCount, List<StrikeDetector.GlyphBox> Items)>();
        foreach (var g in horiz)
        {
            bool gIsMinor = char.IsWhiteSpace(g.Character) || g.Height <= 0.65;
            int matchIdx = -1;
            double bestDist = double.MaxValue;
            for (int i = bands.Count - 1; i >= 0; i--)
            {
                var b = bands[i];
                double dy = Math.Abs(b.AnchorY - g.CenterY);
                if (dy > 18.0) break;

                double refH = Math.Max(0.8, Math.Max(g.Height, b.AnchorH));
                double tol = Math.Clamp(refH * 0.42, 0.55, 4.2);
                double baseDiff = Math.Abs(g.Bottom - b.AnchorBot);
                bool baselineMatch = (gIsMinor || g.Height <= b.AnchorH * 0.68) &&
                                     baseDiff <= Math.Clamp(refH * 0.38, 0.60, 2.2);
                bool enclosedMatch = (gIsMinor || g.Height <= b.AnchorH * 0.72) &&
                                     g.CenterY >= b.AnchorBot - 0.55 && g.CenterY <= b.AnchorTop + 0.55;
                // If a tiny superscript (like °) opened a band just above its parent line, allow the taller parent glyph to claim it
                bool minorBandOverlap = b.AnchorH < g.Height * 0.65 &&
                                        b.AnchorBot <= g.Top + 0.50 && b.AnchorTop >= g.Bottom - 0.50;

                if (dy <= tol || baselineMatch || enclosedMatch || minorBandOverlap)
                {
                    double dist = dy <= tol ? dy : Math.Min(dy, baseDiff);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        matchIdx = i;
                    }
                }
            }

            if (matchIdx >= 0)
            {
                var b = bands[matchIdx];
                b.Items.Add(g);
                if (!gIsMinor && g.Height >= b.AnchorH * 0.55)
                {
                    // Promote anchor metrics when first real full-height glyph replaces a tiny superscript opener
                    if (b.AnchorH < g.Height * 0.65)
                    {
                        bands[matchIdx] = (g.CenterY, g.Height, g.Bottom, g.Top, 1, b.Items);
                    }
                    else
                    {
                        int nc = b.AnchorCount + 1;
                        bands[matchIdx] = (
                            (b.AnchorY * b.AnchorCount + g.CenterY) / nc,
                            (b.AnchorH * b.AnchorCount + g.Height) / nc,
                            (b.AnchorBot * b.AnchorCount + g.Bottom) / nc,
                            (b.AnchorTop * b.AnchorCount + g.Top) / nc,
                            nc,
                            b.Items);
                    }
                }
            }
            else
            {
                bands.Add((g.CenterY, g.Height, g.Bottom, g.Top, 1, new List<StrikeDetector.GlyphBox> { g }));
            }
        }

        var ordered = new List<StrikeDetector.GlyphBox>(glyphs.Count);
        foreach (var band in bands.OrderByDescending(b => b.AnchorY))
        {
            band.Items.Sort((a, b) => a.Left.CompareTo(b.Left));
            ordered.AddRange(band.Items);
        }

        if (rotated.Count > 0)
        {
            rotated.Sort((a, b) =>
            {
                int cmpX = a.CenterX.CompareTo(b.CenterX);
                return cmpX != 0 ? cmpX : a.Bottom.CompareTo(b.Bottom);
            });
            ordered.AddRange(rotated);
        }

        return ordered;
    }

    private static List<VisualWord> GroupGlyphsIntoWords(
        List<StrikeDetector.GlyphBox> glyphs,
        IReadOnlyList<double>? verticalColumnGrid,
        IReadOnlyList<(double X, double YBottom, double YTop)>? verticalSegments)
    {
        var sortedColGrid = verticalColumnGrid is { Count: >= 2 } ? verticalColumnGrid.OrderBy(x => x).ToList() : null;

        bool CrossesColumnBorder(double x1, double x2, double cy)
        {
            double lo = Math.Min(x1, x2), hi = Math.Max(x1, x2);
            if (verticalSegments is { Count: > 0 })
            {
                foreach (var seg in verticalSegments)
                {
                    if (seg.X > lo + 0.5 && seg.X < hi - 0.5 && cy >= seg.YBottom - 2.0 && cy <= seg.YTop + 2.0)
                        return true;
                }
                return false;
            }
            if (sortedColGrid == null) return false;
            return sortedColGrid.Any(colX => colX > lo + 0.5 && colX < hi - 0.5);
        }

        var words = new List<VisualWord>();
        var current = new List<StrikeDetector.GlyphBox>();

        void Flush()
        {
            if (current.Count == 0) return;

            var sb = new StringBuilder();
            bool inStrike = false;
            int struckAlnum = 0, totalAlnum = 0;

            foreach (var c in current)
            {
                string val = c.FullValue ?? c.Character.ToString();
                if (AlnumRegex.IsMatch(val))
                {
                    totalAlnum++;
                    if (c.IsStruck) struckAlnum++;
                }
            }

            bool wholeWordStruck = totalAlnum > 0 && struckAlnum >= Math.Ceiling(totalAlnum * 0.65);

            foreach (var c in current)
            {
                string val = c.FullValue ?? c.Character.ToString();
                bool charStruck = wholeWordStruck || c.IsStruck;
                if (charStruck && !inStrike) { sb.Append("~~"); inStrike = true; }
                else if (!charStruck && inStrike) { sb.Append("~~"); inStrike = false; }
                sb.Append(val);
            }
            if (inStrike) sb.Append("~~");

            string text = StrikeDetector.NormalizeCellText(sb.ToString());
            bool allRotated = current.All(c => c.IsRotated);
            bool rotatedOcrJunk = allRotated && text.Length >= 2 && !text.Any(char.IsLetterOrDigit) &&
                                  Regex.IsMatch(text, @"^[,\.`\-_\s~'\""|]{2,}$");
            if (!string.IsNullOrWhiteSpace(text) && !rotatedOcrJunk)
            {
                double left = current.Min(c => c.Left);
                double right = current.Max(c => c.Right);
                double bot = current.Min(c => c.Bottom);
                double top = current.Max(c => c.Top);
                string hex = current.FirstOrDefault(c => c.ColorHex != "#000000")?.ColorHex ?? current[0].ColorHex;

                words.Add(new VisualWord(
                    left, right, bot, top,
                    Math.Max(1.0, top - bot),
                    Math.Max(1.0, right - left),
                    text, hex, wholeWordStruck || text.Contains("~~", StringComparison.Ordinal)));
            }
            current.Clear();
        }

        StrikeDetector.GlyphBox? prev = null;
        foreach (var g in glyphs)
        {
            if (char.IsWhiteSpace(g.Character) && string.IsNullOrWhiteSpace(g.FullValue))
            {
                Flush();
                prev = null;
                continue;
            }

            if (prev == null)
            {
                current.Add(g);
                prev = g;
                continue;
            }

            double charH = Math.Max(1.2, Math.Max(prev.Height, g.Height));
            double clampedPrevW = Math.Min(charH * 0.75, Math.Max(0.8, prev.Width));
            double avgW = Math.Max(charH * 0.50, clampedPrevW);
            double dy = Math.Abs(g.Bottom - prev.Bottom);
            double dx = g.Left - prev.Right;

            bool bothRotatedSame = prev.IsRotated && g.IsRotated &&
                                   Math.Abs(g.CenterX - prev.CenterX) <= Math.Max(6.0, avgW * 2.0) &&
                                   Math.Abs(g.CenterY - prev.CenterY) <= Math.Max(10.0, avgW * 3.0);

            // Allow superscripts/subscripts like m³/h or °C that sit slightly higher than baseline
            bool superOrSub = !prev.IsRotated && !g.IsRotated &&
                              dx >= -avgW * 0.35 && dx <= avgW * 0.70 &&
                              (g.Height <= prev.Height * 0.85 || prev.Height <= g.Height * 0.85) &&
                              Math.Abs(g.CenterY - prev.CenterY) <= charH * 0.75;

            bool isPunctBefore = g.Character is '-' or ',' or '.' or '/' or ')' or ':';
            bool isPunctAfter = prev.Character is '-' or '/' or '(' or '.';
            bool isNumCont = ((char.IsDigit(prev.Character) || prev.Character == '.') && (char.IsDigit(g.Character) || g.Character == '.'))
                             || (prev.Character == '1' && char.IsLetter(g.Character));
            bool isLetterPair = char.IsLetter(prev.Character) && char.IsLetter(g.Character) &&
                                Math.Abs(prev.Height - g.Height) <= charH * 0.25;
            double maxDx = isNumCont
                ? avgW * 0.88
                : (isPunctBefore ? avgW * 0.78 : (isPunctAfter ? avgW * 0.55 : Math.Min(avgW * (isLetterPair ? 0.68 : 0.62), charH * (isLetterPair ? 0.43 : 0.36))));

            bool sameWord = !CrossesColumnBorder(prev.CenterX, g.CenterX, (prev.CenterY + g.CenterY) / 2.0) &&
                            (bothRotatedSame || superOrSub ||
                             (prev.IsRotated == g.IsRotated &&
                              dy <= charH * 0.48 &&
                              dx >= -avgW * 0.45 &&
                              dx <= maxDx));

            if (sameWord) current.Add(g);
            else { Flush(); current.Add(g); }

            prev = g;
        }
        Flush();
        return words;
    }

    private static void InjectWidgetAnnotationText(Page page, List<VisualWord> words)
    {
        try
        {
            foreach (var annot in page.GetAnnotations())
            {
                if (annot.Type != AnnotationType.Widget) continue;
                var val = annot.Content?.Trim();
                if (string.IsNullOrWhiteSpace(val)) continue;
                var r = annot.Rectangle;
                if (r.Width <= 0 || r.Height <= 0) continue;

                double cx = (r.Left + r.Right) / 2.0, cy = (r.Bottom + r.Top) / 2.0;
                bool duplicate = words.Any(w =>
                    Math.Abs((w.Left + w.Right) / 2.0 - cx) <= r.Width * 0.6 &&
                    Math.Abs((w.Bottom + w.Top) / 2.0 - cy) <= Math.Max(6.0, r.Height) &&
                    w.Text.Contains(val, StringComparison.OrdinalIgnoreCase));
                if (!duplicate)
                {
                    words.Add(new VisualWord(r.Left, r.Right, r.Bottom, r.Top, r.Height, r.Width, val));
                }
            }
        }
        catch { }
    }

    private static void InjectTinyVectorCircleSymbols(Page page, List<VisualWord> words)
    {
        var candidates = new List<(PdfRectangle Bounds, bool Filled)>();
        foreach (var path in StrikeDetector.GetPagePaths(page) ?? Array.Empty<PdfPath>())
        {
            foreach (var sp in path)
            {
                bool hasCurve = sp.Commands.Any(c => c is PdfSubpath.BezierCurve);
                int lineCount = sp.Commands.Count(c => c is PdfSubpath.Line);
                if (!hasCurve && lineCount < 6) continue;

                var rect = sp.GetBoundingRectangle();
                if (!rect.HasValue) continue;
                var b = rect.Value;
                if (b.Width < 3.5 || b.Width > 14.0 || b.Height < 3.5 || b.Height > 14.0) continue;
                if (Math.Abs(b.Width - b.Height) > 2.5) continue;

                candidates.Add((b, path.IsFilled));
            }
        }
        if (candidates.Count == 0 || candidates.Count > 120) return;

        var consumed = new bool[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            if (consumed[i]) continue;
            var outer = candidates[i];
            double ox = (outer.Bounds.Left + outer.Bounds.Right) / 2.0;
            double oy = (outer.Bounds.Bottom + outer.Bounds.Top) / 2.0;
            if (words.Any(w => Math.Abs((w.Left + w.Right) / 2.0 - ox) <= 3.0 && Math.Abs((w.Bottom + w.Top) / 2.0 - oy) <= 3.0))
                continue;

            bool concentric = false;
            for (int j = 0; j < candidates.Count; j++)
            {
                if (i == j || consumed[j]) continue;
                var inner = candidates[j];
                double ix = (inner.Bounds.Left + inner.Bounds.Right) / 2.0;
                double iy = (inner.Bounds.Bottom + inner.Bounds.Top) / 2.0;
                if (Math.Abs(ox - ix) <= 2.0 && Math.Abs(oy - iy) <= 2.0 && inner.Bounds.Width < outer.Bounds.Width * 0.72)
                {
                    concentric = true;
                    consumed[j] = true;
                }
            }
            string sym = concentric ? "◎" : (outer.Filled ? "●" : "○");
            words.Add(new VisualWord(outer.Bounds.Left, outer.Bounds.Right, outer.Bounds.Bottom, outer.Bounds.Top, outer.Bounds.Height, outer.Bounds.Width, sym));
        }
    }

    private static void InjectTinyRasterCircleSymbols(Page page, List<VisualWord> words)
    {
        foreach (var img in page.GetImages())
        {
            var b = img.BoundingBox;
            if (b.Width < 2.0 || b.Width > 16.0 || b.Height < 2.0 || b.Height > 16.0) continue;
            byte[]? raw = null;
            if (img.TryGetPng(out var png) && png is { Length: > 0 }) raw = png;
            else if (img.TryGetBytesAsMemory(out var mem) && !mem.IsEmpty) raw = mem.ToArray();
            if (raw == null || raw.Length == 0) continue;

            try
            {
                using var bmp = SKBitmap.Decode(raw);
                if (bmp == null || bmp.Width < 4 || bmp.Height < 4) continue;
                double cx = (bmp.Width - 1) / 2.0, cy = (bmp.Height - 1) / 2.0;
                double rad = Math.Max(1.5, Math.Min(bmp.Width, bmp.Height) / 2.0);
                double centerSum = 0; int centerCnt = 0, outerDark = 0, outerCnt = 0;
                bool qTL = false, qTR = false, qBL = false, qBR = false;

                for (int y = 0; y < bmp.Height; y++)
                {
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        var px = bmp.GetPixel(x, y);
                        double lum = 0.299 * px.Red + 0.587 * px.Green + 0.114 * px.Blue;
                        double dist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / rad;
                        if (dist <= 0.30) { centerSum += lum; centerCnt++; }
                        else if (dist >= 0.55 && dist <= 1.20)
                        {
                            outerCnt++;
                            if (lum < 185)
                            {
                                outerDark++;
                                if (y < cy && x < cx) qTL = true;
                                if (y < cy && x >= cx) qTR = true;
                                if (y >= cy && x < cx) qBL = true;
                                if (y >= cy && x >= cx) qBR = true;
                            }
                        }
                    }
                }
                if (centerCnt == 0 || outerCnt == 0) continue;
                int quadHits = (qTL ? 1 : 0) + (qTR ? 1 : 0) + (qBL ? 1 : 0) + (qBR ? 1 : 0);
                if (quadHits < 3 || outerDark / (double)outerCnt < 0.15) continue;

                string sym = (centerSum / centerCnt) >= 185 ? "○" : "◎";
                words.Add(new VisualWord(b.Left, b.Right, b.Bottom, b.Top, b.Height, b.Width, sym));
            }
            catch { }
        }
    }
}
