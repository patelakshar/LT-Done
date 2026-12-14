using System.Text;
using System.Text.RegularExpressions;
using PDF_AP.Core.Models;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Colors;

namespace PDF_AP.Core.Local;

/// <summary>
/// Preserved and upgraded strikethrough engine:
/// detects vector strokes (horizontal, slanted, thin rects, Beziers), /StrikeOut annotations,
/// and OpenCV HSV/dark pixel strikes with strict cell/row isolation and row-level consistency.
/// </summary>
public static class StrikeDetector
{
    public sealed record GlyphBox(
        char Character,
        double Left,
        double Right,
        double Bottom,
        double Top,
        double CenterX,
        double CenterY,
        double Height,
        double Width,
        string ColorHex,
        bool IsStruck,
        StrikeBox? MatchedStrike = null,
        string? FullValue = null,
        bool IsRotated = false);

    private static readonly Regex SplitPunctSpanRegex = new(@"~~([^~]+)~~\s*([.,;:])\s*~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex AdjacentSpanRegex = new(@"~~([^~]+)~~\s+~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex SepPatternRegex = new(@"~~([^~]+)~~\s*([–—-]|/|,)\s*~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex QuoteSepSpanRegex = new(@"~~([^~]+)~~(\s*['""“”’]\s*)~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex SpaceInsideDegreeUnitRegex = new(@"°\s+([CF])\b", RegexOptions.Compiled);
    private static readonly Regex SpaceBeforePunctRegex = new(@"\s+([,.;:\)])", RegexOptions.Compiled);
    private static readonly Regex SpaceAfterParenRegex = new(@"\(\s+", RegexOptions.Compiled);
    private static readonly Regex CommaBeforeSpaceDigitsRegex = new(@"(\d)\s+,\s*(\d)", RegexOptions.Compiled);
    private static readonly Regex InvertedUnitRegex = new(@"(?<=^|\s)³/h\s*m\b", RegexOptions.Compiled);
    private static readonly Regex SmartDoublePrimeRegex = new(@"(\d)\s*’\s*’", RegexOptions.Compiled);
    private static readonly Regex LeadingNegBeforeStrikeRegex = new(@"(?<=^|\s)-~~(\d[^~]*)~~", RegexOptions.Compiled);
    private static readonly Regex AccidentalDashRegex = new(@"~~\s*([–—-]|/|\.)\s*~~", RegexOptions.Compiled);
    private static readonly Regex NonAlnumStruckRegex = new(@"~~([^~]*?)~~", RegexOptions.Compiled);
    private static readonly Regex AlnumRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);

    public static string ColorToHex(IColor? color)
    {
        if (color == null) return "#000000";
        var (r, g, b) = color.ToRGBValues();
        int ri = (int)Math.Round(Math.Clamp(r, 0.0, 1.0) * 255.0);
        int gi = (int)Math.Round(Math.Clamp(g, 0.0, 1.0) * 255.0);
        int bi = (int)Math.Round(Math.Clamp(b, 0.0, 1.0) * 255.0);
        return $"#{ri:X2}{gi:X2}{bi:X2}";
    }

    public static IReadOnlyList<PdfPath>? GetPagePaths(Page page)
    {
        if (page.Paths != null && page.Paths.Count > 0) return page.Paths;
#pragma warning disable CS0618
        return page.ExperimentalAccess?.Paths;
#pragma warning restore CS0618
    }

    public static List<StrikeBox> CollectStrikeSegments(
        Page page,
        IReadOnlyList<double>? horizontalBorders = null,
        double? tableWidth = null)
    {
        var raw = new List<StrikeBox>();
        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        var letters = page.Letters ?? Array.Empty<Letter>();

        double maxStrikeWidth = tableWidth.HasValue && tableWidth.Value > 0
            ? Math.Min(tableWidth.Value * 0.95, pageWidth * 0.85)
            : pageWidth * 0.82;

        bool CrossesTextMidBand(double left, double right, double y0, double y1)
        {
            if (letters.Count == 0) return false;
            int crossed = 0;
            foreach (var letter in letters)
            {
                if (string.IsNullOrEmpty(letter.Value) || !char.IsLetterOrDigit(letter.Value[0])) continue;
                var b = letter.BoundingBox;
                double cx = (b.Left + b.Right) / 2.0;
                if (cx < left || cx > right) continue;
                double lh = Math.Max(0.5, b.Top - b.Bottom);
                double segY = Math.Abs(y1 - y0) <= 0.5 || right <= left
                    ? (y0 + y1) / 2.0
                    : y0 + (y1 - y0) * ((cx - left) / (right - left));
                if (segY >= b.Bottom + 0.18 * lh && segY <= b.Bottom + 0.82 * lh)
                {
                    if (++crossed >= 2) return true;
                }
            }
            return false;
        }

        bool IsTableBorder(double left, double right, double cy, double y0, double y1, double width, bool isAnnotation)
        {
            if (isAnnotation) return false;
            if (horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - cy) <= 2.5))
            {
                if (horizontalBorders.Any(by => Math.Abs(by - cy) <= 0.6) || !CrossesTextMidBand(left, right, y0, y1))
                    return true;
            }
            bool borderWidth = width >= maxStrikeWidth || (tableWidth.HasValue && tableWidth.Value > 0 && width >= tableWidth.Value * 0.92);
            return borderWidth && !CrossesTextMidBand(left, right, y0, y1);
        }

        void AddIfValid(double left, double right, double cy, double height, string hex, bool isAnnotation, double? sY = null, double? eY = null)
        {
            double w = right - left;
            if (w >= 3.0 && w > height * 1.35 && !IsTableBorder(left, right, cy, sY ?? cy, eY ?? cy, w, isAnnotation))
            {
                raw.Add(new StrikeBox(left, right, cy, height, hex, isAnnotation, sY, eY));
            }
        }

        void TryAddLine(PdfPoint from, PdfPoint to, string hex, double? boxTop = null, double? boxBot = null)
        {
            double dx = Math.Abs(to.X - from.X);
            double dy = Math.Abs(to.Y - from.Y);
            if (dx < 3.0) return;

            bool horizOrGentlySlanted = dy <= 5.0 && dx > Math.Max(0.5, dy) * 1.5;
            bool wordDiagonal = dy > 0.5 && dy <= 40.0 && dx >= 5.0 && dy <= dx * 1.6;
            if (!horizOrGentlySlanted && !wordDiagonal) return;

            double cy = (from.Y + to.Y) / 2.0;
            if (boxTop.HasValue && boxBot.HasValue && dy <= 1.5 &&
                (Math.Abs(cy - boxTop.Value) <= 1.2 || Math.Abs(cy - boxBot.Value) <= 1.2))
            {
                return;
            }

            bool fromLeft = from.X <= to.X;
            double left = fromLeft ? from.X : to.X;
            double right = fromLeft ? to.X : from.X;
            double sY = fromLeft ? from.Y : to.Y;
            double eY = fromLeft ? to.Y : from.Y;
            bool sloped = dy > 0.5;
            AddIfValid(left, right, cy, Math.Max(0.12, dy), hex, isAnnotation: false, sloped ? sY : null, sloped ? eY : null);
        }

        try
        {
            foreach (var annot in page.GetAnnotations())
            {
                if (annot.Type != AnnotationType.StrikeOut) continue;
                if (annot.QuadPoints is { Count: > 0 })
                {
                    foreach (var q in annot.QuadPoints)
                    {
                        if (q.Points.Length < 4) continue;
                        double minX = double.MaxValue, maxX = double.MinValue;
                        double minY = double.MaxValue, maxY = double.MinValue;
                        foreach (var pt in q.Points)
                        {
                            if (pt.X < minX) minX = pt.X;
                            if (pt.X > maxX) maxX = pt.X;
                            if (pt.Y < minY) minY = pt.Y;
                            if (pt.Y > maxY) maxY = pt.Y;
                        }
                        if (maxX - minX >= 3.0)
                            raw.Add(new StrikeBox(minX, maxX, (minY + maxY) / 2.0, Math.Max(0.5, maxY - minY), "#FF0000", IsAnnotation: true));
                    }
                    continue;
                }

                var rect = annot.Rectangle;
                if (rect.Width >= 3.0 && rect.Height > 0.5)
                    raw.Add(new StrikeBox(rect.Left, rect.Right, (rect.Bottom + rect.Top) / 2.0, rect.Height, "#FF0000", IsAnnotation: true));
            }
        }
        catch { }

        var paths = GetPagePaths(page);
        if (paths != null)
        {
            foreach (var path in paths)
            {
                // Skip invisible PDF clipping paths (neither stroked nor filled)
                if (!path.IsFilled && !path.IsStroked) continue;

                var strokeHex = ColorToHex(path.StrokeColor);
                var fillHex = ColorToHex(path.FillColor);
                var pathHex = (path.IsFilled && !path.IsStroked) ? fillHex : (strokeHex != "#000000" ? strokeHex : fillHex);

                var pathRect = path.GetBoundingRectangle();
                if (pathRect != null)
                {
                    var r = pathRect.Value;
                    if (r.Height <= 1.2 && r.Width >= 3.0 && r.Width > r.Height * 2.5)
                        AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex, false);
                }

                foreach (var sp in path)
                {
                    var subRect = sp.GetBoundingRectangle();
                    if (subRect != null)
                    {
                        var r = subRect.Value;
                        if (r.Height <= 1.2 && r.Width >= 3.0 && r.Width > r.Height * 2.5)
                            AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex, false);
                    }

                    bool isBoxSubpath = subRect != null && subRect.Value.Height > 1.5 &&
                                        sp.Commands.OfType<PdfSubpath.Line>().Any(l => Math.Abs(l.To.X - l.From.X) <= 2.0 && Math.Abs(l.To.Y - l.From.Y) > 1.5);
                    double? boxTop = isBoxSubpath ? subRect!.Value.Top : null;
                    double? boxBot = isBoxSubpath ? subRect!.Value.Bottom : null;

                    foreach (var cmd in sp.Commands)
                    {
                        if (cmd is PdfSubpath.Line lineCmd)
                            TryAddLine(lineCmd.From, lineCmd.To, pathHex, boxTop, boxBot);
                        else if (cmd is PdfSubpath.CubicBezierCurve bezier)
                        {
                            foreach (var seg in bezier.ToLines(6))
                                TryAddLine(seg.From, seg.To, pathHex, boxTop, boxBot);
                        }
                    }
                }
            }
        }

        if (raw.Count == 0) return raw;

        var sorted = raw.OrderBy(s => s.CenterY).ThenBy(s => s.Left).ToList();
        var merged = new List<StrikeBox>(sorted.Count);
        foreach (var seg in sorted)
        {
            bool mergedInto = false;
            if (seg.StartY == null)
            {
                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    var last = merged[i];
                    if (seg.CenterY - last.CenterY > 0.5) break;
                    if (last.StartY != null) continue;
                    if (last.IsAnnotation == seg.IsAnnotation && seg.Left <= last.Right + 2.5 && last.Left <= seg.Right + 2.5)
                    {
                        merged[i] = new StrikeBox(
                            Math.Min(last.Left, seg.Left),
                            Math.Max(last.Right, seg.Right),
                            (last.CenterY + seg.CenterY) / 2.0,
                            Math.Max(last.Height, seg.Height),
                            last.ColorHex != "#000000" ? last.ColorHex : seg.ColorHex,
                            last.IsAnnotation);
                        mergedInto = true;
                        break;
                    }
                }
            }
            if (!mergedInto) merged.Add(seg);
        }

        return merged
            .Where(s => !IsTableBorder(s.Left, s.Right, s.CenterY, s.StartY ?? s.CenterY, s.EndY ?? s.CenterY, s.Right - s.Left, s.IsAnnotation))
            .OrderBy(s => s.CenterY)
            .ToList();
    }

    public static void MergeExternalStrikes(List<StrikeBox> target, IEnumerable<StrikeBox> extras, IReadOnlyList<double>? horizontalBorders = null)
    {
        foreach (var ex in extras)
        {
            if (horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - ex.CenterY) <= 2.5))
                continue;
            bool exists = target.Any(t => Math.Abs(t.CenterY - ex.CenterY) <= 3.0 && t.Left <= ex.Right + 2.0 && ex.Left <= t.Right + 2.0);
            if (!exists) target.Add(ex);
        }
    }

    public static double GetSegmentYAt(StrikeBox seg, double x)
    {
        if (seg.StartY.HasValue && seg.EndY.HasValue && seg.Right > seg.Left)
        {
            double t = Math.Clamp((x - seg.Left) / (seg.Right - seg.Left), 0.0, 1.0);
            return seg.StartY.Value + (seg.EndY.Value - seg.StartY.Value) * t;
        }
        return seg.CenterY;
    }

    public static List<GlyphBox> CheckGlyphsStrikethrough(
        IReadOnlyList<Letter> letters,
        IReadOnlyList<StrikeBox> strikeSegments,
        IReadOnlyList<double>? verticalColumnGrid = null,
        IReadOnlyList<double>? horizontalRowGrid = null)
    {
        var result = new List<GlyphBox>(letters.Count);
        if (letters.Count == 0) return result;

        var sortedCols = verticalColumnGrid is { Count: >= 2 } ? verticalColumnGrid.OrderBy(x => x).ToList() : null;
        var sortedRows = horizontalRowGrid is { Count: >= 2 } ? horizontalRowGrid.OrderByDescending(y => y).ToList() : null;

        foreach (var letter in letters)
        {
            if (string.IsNullOrEmpty(letter.Value)) continue;
            var b = letter.BoundingBox;
            double lx0 = b.Left, lx1 = b.Right;
            double lw = Math.Max(0.2, lx1 - lx0);
            double cx = (lx0 + lx1) / 2.0;
            double lh = Math.Max(0.5, b.Top - b.Bottom);
            double cy = (b.Bottom + b.Top) / 2.0;

            double midBot = b.Bottom + 0.15 * lh;
            double midTop = b.Bottom + 0.85 * lh;

            double rowBot = double.NegativeInfinity, rowTop = double.PositiveInfinity;
            if (sortedRows != null)
            {
                for (int r = 0; r < sortedRows.Count - 1; r++)
                {
                    bool inUpper = r == 0 ? cy <= sortedRows[0] + 2.0 : cy < sortedRows[r];
                    if (cy >= sortedRows[r + 1] && inUpper)
                    {
                        rowBot = sortedRows[r + 1];
                        rowTop = r == 0 ? sortedRows[0] + 2.0 : sortedRows[r];
                        break;
                    }
                }
            }

            double colMinX = double.NegativeInfinity, colMaxX = double.PositiveInfinity;
            if (sortedCols != null)
            {
                for (int c = 0; c < sortedCols.Count - 1; c++)
                {
                    bool last = c == sortedCols.Count - 2;
                    if (cx >= sortedCols[c] && (last ? cx <= sortedCols[c + 1] : cx < sortedCols[c + 1]))
                    {
                        colMinX = sortedCols[c];
                        colMaxX = sortedCols[c + 1];
                        break;
                    }
                }
            }

            bool isAlnum = letter.Value.Any(char.IsLetterOrDigit);
            bool isStruck = false;
            StrikeBox? matched = null;

            foreach (var seg in strikeSegments)
            {
                if (cx < seg.Left - lw || cx > seg.Right + lw) continue;
                double segY = GetSegmentYAt(seg, cx);

                if (sortedRows != null && (segY < rowBot - 0.5 || segY > rowTop + 0.5)) continue;

                double halfBand = seg.IsAnnotation ? Math.Max(0.5, seg.Height / 2.0) : Math.Min(0.85, Math.Max(0.15, seg.Height / 2.0));
                if (segY + halfBand < midBot || segY - halfBand > midTop) continue;

                double segW = seg.Right - seg.Left;
                if (!isAlnum && !seg.IsAnnotation && segW < Math.Max(lw * 0.75, 6.0)) continue;

                double effL = Math.Max(seg.Left, colMinX);
                double effR = Math.Min(seg.Right, colMaxX);
                if (effL >= effR) continue;

                double overlap = Math.Max(0.0, Math.Min(effR, lx1) - Math.Max(effL, lx0));
                if (overlap >= 0.55 * lw)
                {
                    isStruck = true;
                    matched = seg;
                    break;
                }
            }

            result.Add(new GlyphBox(
                letter.Value[0], b.Left, b.Right, b.Bottom, b.Top, cx, cy, lh, lw,
                ColorToHex(letter.Color), isStruck, matched,
                letter.Value.Length > 1 ? letter.Value : null,
                letter.TextOrientation != TextOrientation.Horizontal));
        }

        return result;
    }

    public static string MergeAdjacentStruckMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("~~", StringComparison.Ordinal))
            return text;

        var res = text;
        string prev;
        do
        {
            prev = res;
            res = AdjacentSpanRegex.Replace(res, "~~$1 $2~~");
            res = SplitPunctSpanRegex.Replace(res, "~~$1$2 $3~~");
            res = SepPatternRegex.Replace(res, "~~$1$2$3~~");
            res = QuoteSepSpanRegex.Replace(res, "~~$1$2$3~~");
        } while (res != prev);

        return res;
    }

    public static string NormalizeCellText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var s = MergeAdjacentStruckMarkdown(text);
        s = s.Replace('\uF8E7', '—').Replace('\uF0B7', '•').Replace('\uF0A7', '▪').Replace('\uF0D8', '▸');
        s = LeadingNegBeforeStrikeRegex.Replace(s, "~~-$1~~");
        s = AccidentalDashRegex.Replace(s, "$1");
        s = NonAlnumStruckRegex.Replace(s, m => AlnumRegex.IsMatch(m.Groups[1].Value) ? m.Value : m.Groups[1].Value);
        s = SpaceInsideDegreeUnitRegex.Replace(s, "°$1");
        s = SpaceBeforePunctRegex.Replace(s, "$1");
        s = SpaceAfterParenRegex.Replace(s, "(");
        s = CommaBeforeSpaceDigitsRegex.Replace(s, "$1,$2");
        s = InvertedUnitRegex.Replace(s, "m³/h");
        s = SmartDoublePrimeRegex.Replace(s, "$1\"");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    public static string FormatCellWords(List<VisualWord> cellWords)
    {
        if (cellWords.Count == 0) return string.Empty;

        // Group into visual Y lines using baseline tolerance (never divide by per-word height!)
        var byY = cellWords.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList();
        var lines = new List<List<VisualWord>>();
        foreach (var w in byY)
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            if (lines.Count > 0)
            {
                double lineY = lines[^1].Average(x => (x.Bottom + x.Top) / 2.0);
                double lineH = lines[^1].Max(x => x.Height);
                double tol = Math.Clamp(Math.Max(lineH, w.Height) * 0.55, 2.0, 5.0);
                if (Math.Abs(lineY - cy) <= tol)
                {
                    lines[^1].Add(w);
                    continue;
                }
            }
            lines.Add(new List<VisualWord> { w });
        }

        var ordered = new List<VisualWord>(cellWords.Count);
        foreach (var line in lines)
        {
            line.Sort((a, b) => a.Left.CompareTo(b.Left));
            ordered.AddRange(line);
        }

        var sb = new StringBuilder();
        for (int i = 0; i < ordered.Count; i++)
        {
            var curr = ordered[i];
            if (i == 0)
            {
                sb.Append(curr.Text);
                continue;
            }
            var prev = ordered[i - 1];
            double gap = curr.Left - prev.Right;
            bool sameLine = Math.Abs((curr.Bottom + curr.Top) / 2.0 - (prev.Bottom + prev.Top) / 2.0) <= Math.Max(prev.Height, curr.Height) * 0.65;
            bool tightPunct = sameLine && ",.;:'\"".Contains(curr.Text) && gap < Math.Max(2.0, curr.Height * 0.5);
            sb.Append(tightPunct ? curr.Text : $" {curr.Text}");
        }

        return NormalizeCellText(sb.ToString());
    }

    public static void ApplyRowLevelConsistency(List<List<string>> rows)
    {
        if (rows.Count <= 1) return;

        foreach (var row in rows)
        {
            int nonEmpty = 0, struckCells = 0;
            for (int c = 0; c < row.Count; c++)
            {
                if (string.IsNullOrWhiteSpace(row[c])) continue;
                nonEmpty++;
                if (row[c].Contains("~~", StringComparison.Ordinal)) struckCells++;
            }

            if (nonEmpty >= 3 && struckCells >= Math.Max(2, (int)Math.Ceiling(nonEmpty * 0.60)))
            {
                for (int c = 0; c < row.Count; c++)
                {
                    var cell = row[c]?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cell) || cell.Contains("~~", StringComparison.Ordinal)) continue;
                    if (cell.Equals("Deleted", StringComparison.OrdinalIgnoreCase) || !AlnumRegex.IsMatch(cell)) continue;
                    row[c] = $"~~{cell}~~";
                }
            }
        }
    }

    /// <summary>
    /// Re-attaches known struck tokens onto VLM-extracted rows (so VL-1.8 / Chandra never drop ~~deleted~~ marks).
    /// </summary>
    public static void PreserveStrikethroughsOnExternalRows(List<List<string>> rows, IReadOnlyList<VisualWord> sourceWords)
    {
        var struckTokens = sourceWords
            .Where(w => w.IsStruck)
            .Select(w => w.Text.Replace("~~", "").Trim())
            .Where(t => t.Length >= 2 && AlnumRegex.IsMatch(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (struckTokens.Count == 0) return;

        foreach (var row in rows)
        {
            for (int c = 0; c < row.Count; c++)
            {
                var cell = row[c];
                if (string.IsNullOrWhiteSpace(cell) || cell.Contains("~~", StringComparison.Ordinal)) continue;

                foreach (var tok in struckTokens)
                {
                    if (string.Equals(cell.Trim(), tok, StringComparison.OrdinalIgnoreCase))
                    {
                        row[c] = $"~~{cell.Trim()}~~";
                        break;
                    }
                }
            }
        }

        ApplyRowLevelConsistency(rows);
    }
}
