using OpenCvSharp;
using PDF_AP.Core.Models;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig.Content;

namespace PDF_AP.Core.Local;

/// <summary>
/// Fast local OpenCV vision tool:
/// 1) Lightweight 135 DPI HSV red/blue pen-strike audit (only when a digital page has raster overlays).
/// 2) Scan deskew + strike cleaning (preserving strike boxes to re-apply ~~strike~~).
/// 3) Morphological (H x V) grid cell finder so PaddleOCR `rec` can run standalone on cropped cells.
/// </summary>
public static class OpenCvFastAnalyzer
{
    public sealed record CellCropBox(int Row, int Col, Rect Rect);

    public sealed record ScanPreprocessBundle(
        Mat DeskewedMat,
        Mat CleanOcrMat,
        List<Rect> StrikeRects,
        List<CellCropBox> GridCells,
        double SkewAngleDegrees) : IDisposable
    {
        public void Dispose()
        {
            DeskewedMat.Dispose();
            CleanOcrMat.Dispose();
        }
    }

    public static bool ShouldAuditDigitalPageWithOpenCv(Page page)
    {
        if (page.Letters == null || page.Letters.Count == 0) return false;
        double pageArea = Math.Max(1.0, page.Width * page.Height);
        // Only spend render time on digital pages if a meaningful raster image (e.g. stamped/pen scan overlay) exists
        foreach (var img in page.GetImages())
        {
            var b = img.BoundingBox;
            if (b.Width >= 24.0 && b.Height >= 24.0 && (b.Width * b.Height) / pageArea >= 0.03)
            {
                return true;
            }
        }
        return false;
    }

    public static List<StrikeBox> DetectDigitalColoredStrikesFast(
        string pdfFilePath,
        int zeroBasedPageIndex,
        double pageWidthPt,
        double pageHeightPt,
        double pageRotationDegrees,
        int dpi = 135)
    {
        var results = new List<StrikeBox>();
        if (Math.Abs(pageRotationDegrees % 360.0) >= 0.01 || pageWidthPt <= 0 || pageHeightPt <= 0)
            return results;

        try
        {
            using var stream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bmp = Conversion.ToImage(stream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
            using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 90);
            using var mat = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
            if (mat.Empty()) return results;

            double sx = pageWidthPt / mat.Width;
            double sy = pageHeightPt / mat.Height;

            void AddRects(List<Rect> rects, string hex)
            {
                foreach (var r in rects)
                {
                    double l = r.Left * sx, right = r.Right * sx;
                    double cy = pageHeightPt - ((r.Top + r.Bottom) / 2.0) * sy;
                    double h = Math.Max(0.15, r.Height * sy);
                    if (right - l >= 3.0 && h <= 4.0)
                    {
                        results.Add(new StrikeBox(l, right, cy, h, hex, IsAnnotation: false));
                    }
                }
            }

            AddRects(DetectHsvHorizontalStrikes(mat, isBlue: true), "#0000FF");
            AddRects(DetectHsvHorizontalStrikes(mat, isBlue: false), "#FF0000");
        }
        catch { }

        return results;
    }

    public static ScanPreprocessBundle PreprocessScanAndFindCells(SKBitmap bitmap, bool skipDarkStrikes = false, bool skipDeskew = false)
    {
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        using var rawMat = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        return PreprocessMatAndFindCells(rawMat, skipDarkStrikes, skipDeskew);
    }

    public static ScanPreprocessBundle PreprocessMatAndFindCells(Mat rawMat, bool skipDarkStrikes = false, bool skipDeskew = false)
    {
        if (rawMat.Empty())
        {
            return new ScanPreprocessBundle(new Mat(), new Mat(), new(), new(), 0);
        }

        double skew = skipDeskew ? 0.0 : EstimateSkewAngle(rawMat);
        bool doDeskew = !skipDeskew && Math.Abs(skew) >= 0.4 && Math.Abs(skew) <= 12.0;
        var deskewed = doDeskew ? RotateKeepWhite(rawMat, -skew) : rawMat.Clone();

        // 1. Detect colored (red/blue) pen strikes FIRST and erase them before finding table borders,
        //    so a wide red/blue strike bar is never mistaken for a horizontal table row divider.
        var blueStrikes = DetectHsvHorizontalStrikes(deskewed, isBlue: true);
        var redStrikes = DetectHsvHorizontalStrikes(deskewed, isBlue: false);

        var noColorStrikeMat = deskewed.Clone();
        var coloredStrikes = new List<Rect>(blueStrikes.Count + redStrikes.Count);
        coloredStrikes.AddRange(blueStrikes);
        coloredStrikes.AddRange(redStrikes);
        InpaintStrikesInPlace(noColorStrikeMat, coloredStrikes);

        // 2. Find morphological grid cells on the colored-strike-free image
        var cells = ExtractMorphologicalCellBoxes(noColorStrikeMat, out var hLineYs);

        // 3. Detect dark strikes (excluding table row borders) and inpaint them for clean OCR
        var darkStrikes = skipDarkStrikes
            ? new List<Rect>()
            : DetectShortDarkStrikes(noColorStrikeMat)
                .Where(sr => !hLineYs.Any(hy => Math.Abs((sr.Y + sr.Height / 2.0) - hy) <= 8.0))
                .ToList();

        var strikes = new List<Rect>(coloredStrikes.Count + darkStrikes.Count);
        strikes.AddRange(coloredStrikes);
        strikes.AddRange(darkStrikes);

        var cleanOcr = noColorStrikeMat;
        InpaintStrikesInPlace(cleanOcr, darkStrikes);

        return new ScanPreprocessBundle(deskewed, cleanOcr, strikes, cells, doDeskew ? skew : 0);
    }

    private static void InpaintStrikesInPlace(Mat mat, List<Rect> rects)
    {
        if (rects.Count == 0 || mat.Empty()) return;
        try
        {
            using var mask = new Mat(mat.Size(), MatType.CV_8UC1, Scalar.All(0));
            foreach (var r in rects)
            {
                var pad = ExpandRect(r, mat.Size(), 1, 1);
                Cv2.Rectangle(mask, pad, Scalar.All(255), -1);
            }
            Cv2.Inpaint(mat, mask, mat, 2.0, InpaintMethod.Telea);
        }
        catch
        {
            foreach (var r in rects)
                Cv2.Rectangle(mat, r, new Scalar(255, 255, 255), -1);
        }
    }

    public static List<CellCropBox> ExtractMorphologicalCellBoxes(Mat bgr) =>
        ExtractMorphologicalCellBoxes(bgr, out _);

    public static List<CellCropBox> ExtractMorphologicalCellBoxes(Mat bgr, out List<int> hYs)
    {
        var cells = new List<CellCropBox>();
        hYs = new List<int>();
        if (bgr.Empty()) return cells;

        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 210, 255, ThresholdTypes.BinaryInv);

        int hLen = Math.Max(40, bgr.Width / 22);
        int vLen = Math.Max(28, bgr.Height / 26);
        using var hK = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(hLen, 1));
        using var vK = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, vLen));
        using var hMat = new Mat();
        using var vMat = new Mat();
        Cv2.MorphologyEx(bin, hMat, MorphTypes.Open, hK);
        Cv2.MorphologyEx(bin, vMat, MorphTypes.Open, vK);

        Cv2.FindContours(hMat, out var hC, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Cv2.FindContours(vMat, out var vC, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        hYs = ClusterInts(hC.Select(Cv2.BoundingRect).Where(r => r.Width >= hLen && r.Height <= 18).Select(r => r.Y + r.Height / 2), 8);
        var vXs = ClusterInts(vC.Select(Cv2.BoundingRect).Where(r => r.Height >= vLen && r.Width <= 18).Select(r => r.X + r.Width / 2), 8);

        if (hYs.Count < 3 || vXs.Count < 3) return cells;

        for (int r = 0; r < hYs.Count - 1; r++)
        {
            int y0 = hYs[r] + 2, y1 = hYs[r + 1] - 2;
            if (y1 - y0 < 12) continue;
            for (int c = 0; c < vXs.Count - 1; c++)
            {
                int x0 = vXs[c] + 2, x1 = vXs[c + 1] - 2;
                if (x1 - x0 < 14) continue;
                var rect = new Rect(x0, y0, x1 - x0, y1 - y0);
                // Skip completely empty white cells in < 1 ms using pixel count
                using var roi = new Mat(bin, rect);
                if (Cv2.CountNonZero(roi) >= 12)
                {
                    cells.Add(new CellCropBox(r, c, rect));
                }
            }
        }
        return cells;
    }

    internal static List<Rect> DetectHsvHorizontalStrikes(Mat bgr, bool isBlue)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        if (isBlue)
        {
            Cv2.InRange(hsv, new Scalar(90, 55, 45), new Scalar(140, 255, 255), mask);
        }
        else
        {
            using var r1 = new Mat();
            using var r2 = new Mat();
            Cv2.InRange(hsv, new Scalar(0, 55, 45), new Scalar(14, 255, 255), r1);
            Cv2.InRange(hsv, new Scalar(166, 55, 45), new Scalar(180, 255, 255), r2);
            Cv2.BitwiseOr(r1, r2, mask);
        }

        int minW = Math.Max(28, (int)Math.Round(bgr.Width * 0.014));
        using var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(minW, 1));
        using var hMask = new Mat();
        Cv2.MorphologyEx(mask, hMask, MorphTypes.Open, k);

        Cv2.FindContours(hMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int maxH = Math.Max(10, (int)Math.Round(bgr.Height * 0.007));
        var list = new List<Rect>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.Width >= minW && r.Height <= maxH && r.Width >= r.Height * 3.5)
                list.Add(r);
        }
        return list;
    }

    private static List<Rect> DetectShortDarkStrikes(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 165, 255, ThresholdTypes.BinaryInv);

        int minW = Math.Max(36, bgr.Width / 32), maxW = (int)(bgr.Width * 0.35);
        using var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(minW, 1));
        using var hMask = new Mat();
        Cv2.MorphologyEx(bin, hMask, MorphTypes.Open, k);

        Cv2.FindContours(hMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int maxH = Math.Max(6, (int)Math.Round(bgr.Height * 0.004));
        var list = new List<Rect>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.Width >= minW && r.Width <= maxW && r.Height <= maxH && r.Width >= r.Height * 5.0)
                list.Add(r);
        }
        return list;
    }

    private static double EstimateSkewAngle(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        using var dk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(Math.Max(15, bgr.Width / 80), 2));
        using var dil = new Mat();
        Cv2.Dilate(bin, dil, dk);

        Cv2.FindContours(dil, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var angles = new List<double>();
        foreach (var c in contours)
        {
            var br = Cv2.BoundingRect(c);
            if (br.Width < 60 || br.Width < br.Height * 3) continue;
            var box = Cv2.MinAreaRect(c);
            double a = box.Angle;
            if (box.Size.Width < box.Size.Height) a += 90.0;
            while (a > 45.0) a -= 90.0;
            while (a < -45.0) a += 90.0;
            if (Math.Abs(a) <= 15.0) angles.Add(a);
        }
        if (angles.Count < 4) return 0.0;
        angles.Sort();
        return angles[angles.Count / 2];
    }

    private static Mat RotateKeepWhite(Mat src, double deg)
    {
        var center = new Point2f(src.Width / 2f, src.Height / 2f);
        using var rot = Cv2.GetRotationMatrix2D(center, deg, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, rot, src.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, new Scalar(255, 255, 255));
        return dst;
    }

    private static Rect ExpandRect(Rect r, Size bounds, int px, int py)
    {
        int x0 = Math.Max(0, r.X - px), y0 = Math.Max(0, r.Y - py);
        int x1 = Math.Min(bounds.Width, r.Right + px), y1 = Math.Min(bounds.Height, r.Bottom + py);
        return new Rect(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
    }

    public sealed record InkRegionCrop(
        int Index,
        Rect Rect,
        byte[] PngBytes,
        bool HasTableGridLines,
        bool HasColoredStrikes);

    /// <summary>
    /// Crops out empty page margins and splits disjoint ink blocks (tables, key boxes, notes, handwriting)
    /// into tight VLM-ready PNG crops, tagging whether each block has morphological HxV grid lines.
    /// </summary>
    public static List<InkRegionCrop> ExtractInkRegionCrops(byte[] pagePngBytes, int maxRegions = 6, int maxCropEdgePx = 1560)
    {
        var regions = new List<InkRegionCrop>();
        try
        {
            using var src = Cv2.ImDecode(pagePngBytes, ImreadModes.Color);
            if (src.Empty()) return regions;

            using var gray = new Mat();
            Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
            using var ink = new Mat();
            Cv2.Threshold(gray, ink, 240, 255, ThresholdTypes.BinaryInv);

            // Dilate gently to bind table rows/columns into cohesive region blocks without merging distant tables
            int kw = Math.Max(18, src.Width / 55);
            int kh = Math.Max(12, src.Height / 80);
            using var dk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kw, kh));
            using var dilated = new Mat();
            Cv2.Dilate(ink, dilated, dk);

            Cv2.FindContours(dilated, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            var rawBoxes = contours
                .Select(Cv2.BoundingRect)
                .Where(r => r.Width >= 40 && r.Height >= 20 && r.Width * r.Height >= 1500)
                .ToList();
            var boxes = SortBoxesByXyCut(rawBoxes);

            // If there's only 1 tight bounding box (or too many fragments), coalesce into <= maxRegions or whole ink bbox
            if (boxes.Count == 0)
            {
                using var nz = new Mat();
                Cv2.FindNonZero(ink, nz);
                if (!nz.Empty())
                    boxes.Add(Cv2.BoundingRect(nz));
                else
                    boxes.Add(new Rect(0, 0, src.Width, src.Height));
            }
            else if (boxes.Count > maxRegions)
            {
                int x0 = boxes.Min(b => b.Left), y0 = boxes.Min(b => b.Top);
                int x1 = boxes.Max(b => b.Right), y1 = boxes.Max(b => b.Bottom);
                boxes = new List<Rect> { new(x0, y0, x1 - x0, y1 - y0) };
            }

            // Detect colored strikes across the full page once
            var blueStrikes = DetectHsvHorizontalStrikes(src, isBlue: true);
            var redStrikes = DetectHsvHorizontalStrikes(src, isBlue: false);

            for (int i = 0; i < boxes.Count; i++)
            {
                var padded = ExpandRect(boxes[i], src.Size(), 16, 14);
                using var roi = new Mat(src, padded);
                Mat exportMat = roi;
                Mat? resized = null;
                try
                {
                    int longest = Math.Max(roi.Width, roi.Height);
                    if (longest > maxCropEdgePx)
                    {
                        double scale = (double)maxCropEdgePx / longest;
                        resized = new Mat();
                        Cv2.Resize(roi, resized, new Size((int)(roi.Width * scale), (int)(roi.Height * scale)), 0, 0, InterpolationFlags.Area);
                        exportMat = resized;
                    }

                    Cv2.ImEncode(".png", exportMat, out var png);
                    var roiCells = ExtractMorphologicalCellBoxes(roi);
                    bool hasStrike = blueStrikes.Concat(redStrikes).Any(s =>
                        s.Right >= padded.Left && s.Left <= padded.Right &&
                        s.Bottom >= padded.Top && s.Top <= padded.Bottom);

                    regions.Add(new InkRegionCrop(i + 1, padded, png, roiCells.Count >= 2, hasStrike));
                }
                finally
                {
                    resized?.Dispose();
                }
            }
        }
        catch { }
        return regions;
    }

    /// <summary>
    /// Recursive XY-Cut reading order (core PP-DocLayout / Chandra region-ordering logic):
    /// Splits horizontally across full-width white rivers first, then vertically across column gutters,
    /// ensuring left-column prose or panels are never interleaved row-by-row with right columns.
    /// </summary>
    public static List<Rect> SortBoxesByXyCut(List<Rect> boxes)
    {
        if (boxes.Count <= 1) return boxes;

        // 1. Try vertical X-cut first along clean column gutters (>= 18 px) when multi-row columns exist side-by-side
        var byX = boxes.OrderBy(b => b.Left).ToList();
        int runningMaxRight = byX[0].Right;
        for (int i = 1; i < byX.Count; i++)
        {
            if (byX[i].Left - runningMaxRight >= 18)
            {
                var res = new List<Rect>(boxes.Count);
                res.AddRange(SortBoxesByXyCut(byX.Take(i).ToList()));
                res.AddRange(SortBoxesByXyCut(byX.Skip(i).ToList()));
                return res;
            }
            runningMaxRight = Math.Max(runningMaxRight, byX[i].Right);
        }

        // 2. Try horizontal Y-cut along clean horizontal bands (>= 14 px)
        var byY = boxes.OrderBy(b => b.Top).ToList();
        int runningMaxBottom = byY[0].Bottom;
        for (int i = 1; i < byY.Count; i++)
        {
            if (byY[i].Top - runningMaxBottom >= 14)
            {
                var res = new List<Rect>(boxes.Count);
                res.AddRange(SortBoxesByXyCut(byY.Take(i).ToList()));
                res.AddRange(SortBoxesByXyCut(byY.Skip(i).ToList()));
                return res;
            }
            runningMaxBottom = Math.Max(runningMaxBottom, byY[i].Bottom);
        }

        return byY.OrderBy(b => b.Top).ThenBy(b => b.Left).ToList();
    }

    private static List<int> ClusterInts(IEnumerable<int> values, int tol)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var res = new List<int>();
        if (sorted.Count == 0) return res;
        int sum = sorted[0], cnt = 1, anchor = sorted[0];
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tol) { sum += sorted[i]; cnt++; }
            else { res.Add(sum / cnt); anchor = sorted[i]; sum = sorted[i]; cnt = 1; }
        }
        res.Add(sum / cnt);
        return res;
    }
}
