using OpenCvSharp;
using PDFtoImage;
using SkiaSharp;

namespace PdfSolverMvc.Services;

// 100% local Computer Vision engine powered by OpenCvSharp4:
// verifies colored strikethroughs (HSV), morphological grid lines, scan deskew/cleanup, and audit overlays.
public class OpenCvVerificationService
{
    public sealed record OpenCvPageAnalysis(
        bool Success,
        int RenderWidthPx,
        int RenderHeightPx,
        int BlueStrikeCount,
        int RedStrikeCount,
        int GridHLineCount,
        int GridVLineCount,
        List<PdfPigStrikethroughService.StrikeSegment> ColoredStrikeSegments,
        List<double> HorizontalBorderYs,
        List<double> VerticalBorderXs,
        string? AuditOverlayFileName = null,
        string? Error = null);

    public sealed record ScanPreprocessResult(
        SKBitmap DeskewedBitmap,
        SKBitmap StrikeCleanedOcrBitmap,
        List<Rect> StrikePixelRects,
        double SkewAngleDegrees,
        bool AppliedDeskew,
        int ColoredStrikesRemoved,
        int DarkStrikesRemoved) : IDisposable
    {
        public void Dispose()
        {
            DeskewedBitmap.Dispose();
            StrikeCleanedOcrBitmap.Dispose();
        }
    }

    /// <summary>
    /// Renders a PDF page locally and extracts pixel-verified HSV red/blue strike strokes
    /// plus morphological table borders in PDF point coordinates.
    /// </summary>
    public OpenCvPageAnalysis AnalyzePdfPage(
        string? pdfFilePath,
        int zeroBasedPageIndex,
        double pageWidthPt,
        double pageHeightPt,
        double pageRotationDegrees = 0,
        string? auditOverlayOutputPath = null,
        int dpi = 140)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath) ||
            pageWidthPt <= 0 || pageHeightPt <= 0)
        {
            return new OpenCvPageAnalysis(false, 0, 0, 0, 0, 0, 0, new(), new(), new());
        }

        try
        {
            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bmp = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
            using var src = BitmapToBgrMat(bmp);
            if (src.Empty())
            {
                return new OpenCvPageAnalysis(false, 0, 0, 0, 0, 0, 0, new(), new(), new(), Error: "Empty rendered image.");
            }

            var bluePx = DetectHsvHorizontalStrikes(src, isBlue: true);
            var redPx = DetectHsvHorizontalStrikes(src, isBlue: false);
            DetectMorphologicalGridPx(src, out var hGridPx, out var vGridPx);

            // Pixel -> PDF point mapping matches directly when page rotation is 0°
            var coloredSegments = new List<PdfPigStrikethroughService.StrikeSegment>();
            var hBorderYs = new List<double>();
            var vBorderXs = new List<double>();

            if (Math.Abs(pageRotationDegrees % 360.0) < 0.01)
            {
                double sx = pageWidthPt / src.Width;
                double sy = pageHeightPt / src.Height;

                void AddPxStrikes(List<Rect> rects, string hex)
                {
                    foreach (var r in rects)
                    {
                        double leftPt = r.Left * sx;
                        double rightPt = r.Right * sx;
                        double cyPt = pageHeightPt - ((r.Top + r.Bottom) / 2.0) * sy;
                        double hPt = Math.Max(0.15, r.Height * sy);
                        if (rightPt - leftPt >= 3.0 && hPt <= 4.0)
                        {
                            coloredSegments.Add(new PdfPigStrikethroughService.StrikeSegment(
                                leftPt, rightPt, cyPt, hPt, hex, IsAnnotation: false));
                        }
                    }
                }

                AddPxStrikes(bluePx, "#0000FF");
                AddPxStrikes(redPx, "#FF0000");

                hBorderYs = ClusterValues(
                    hGridPx.Select(r => pageHeightPt - ((r.Top + r.Bottom) / 2.0) * sy).ToList(),
                    tolerance: 2.5)
                    .OrderByDescending(y => y)
                    .ToList();

                vBorderXs = ClusterValues(
                    vGridPx.Select(r => ((r.Left + r.Right) / 2.0) * sx).ToList(),
                    tolerance: 2.5)
                    .OrderBy(x => x)
                    .ToList();
            }

            string? savedName = null;
            if (!string.IsNullOrWhiteSpace(auditOverlayOutputPath))
            {
                using var overlay = src.Clone();
                foreach (var r in hGridPx) Cv2.Rectangle(overlay, r, new Scalar(0, 180, 0), 2);
                foreach (var r in vGridPx) Cv2.Rectangle(overlay, r, new Scalar(0, 180, 0), 2);
                foreach (var r in bluePx) Cv2.Rectangle(overlay, ExpandRect(r, overlay.Size(), 2, 3), new Scalar(255, 0, 255), 2);
                foreach (var r in redPx) Cv2.Rectangle(overlay, ExpandRect(r, overlay.Size(), 2, 3), new Scalar(0, 0, 255), 2);

                var dir = Path.GetDirectoryName(auditOverlayOutputPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                Cv2.ImWrite(auditOverlayOutputPath, overlay);
                savedName = Path.GetFileName(auditOverlayOutputPath);
            }

            return new OpenCvPageAnalysis(
                true,
                src.Width,
                src.Height,
                bluePx.Count,
                redPx.Count,
                hGridPx.Count,
                vGridPx.Count,
                coloredSegments,
                hBorderYs,
                vBorderXs,
                savedName);
        }
        catch (Exception ex)
        {
            return new OpenCvPageAnalysis(false, 0, 0, 0, 0, 0, 0, new(), new(), new(), Error: ex.Message);
        }
    }

    /// <summary>
    /// Preprocesses scanned page bitmaps before PaddleOCR:
    /// deskews tilted scans, normalizes contrast, records strike bounding rects, and cleanly inpaints
    /// thin colored/short horizontal strike bars so characters remain sharp for OCR.
    /// </summary>
    public static ScanPreprocessResult PreprocessScanForOcr(SKBitmap bitmap, bool skipDarkStrikeDetection = false)
    {
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 95);
        using var rawMat = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        if (rawMat.Empty())
        {
            return new ScanPreprocessResult(bitmap.Copy(), bitmap.Copy(), new(), 0, false, 0, 0);
        }

        // 1. Estimate tilt from wide horizontal text/grid components and deskew if noticeable (0.4°..12°)
        double skewAngle = EstimateSkewAngle(rawMat);
        bool appliedDeskew = Math.Abs(skewAngle) >= 0.4 && Math.Abs(skewAngle) <= 12.0;

        using var deskewed = appliedDeskew ? RotateKeepWhite(rawMat, -skewAngle) : rawMat.Clone();
        using var enhanced = ApplyGentleClahe(deskewed);

        // 2. Detect HSV colored strikes and isolated short dark horizontal strikes (never full table gridlines)
        var blueStrikes = DetectHsvHorizontalStrikes(enhanced, isBlue: true);
        var redStrikes = DetectHsvHorizontalStrikes(enhanced, isBlue: false);
        // On dense CAD engineering sheets, thin dark vector borders/dimension arrows cause false dark strike positives & erode glyphs
        var darkShortStrikes = skipDarkStrikeDetection ? new List<Rect>() : DetectShortDarkStrikes(enhanced);

        var allStrikeRects = new List<Rect>(blueStrikes.Count + redStrikes.Count + darkShortStrikes.Count);
        allStrikeRects.AddRange(blueStrikes);
        allStrikeRects.AddRange(redStrikes);
        allStrikeRects.AddRange(darkShortStrikes);

        // 3. Build an OCR-only image with colored & short horizontal strike lines cleanly inpainted
        // while keeping full table borders intact on the deskewed image for SLANet structure recognition.
        using var ocrClean = enhanced.Clone();
        if (allStrikeRects.Count > 0)
        {
            // Cleanly erase horizontal strike pixels only when a stroke isn't part of tall vertical strokes:
            // Inpaint with OpenCvSharp InpaintMethod.Telea (or white-fill fallback if mini runtime omits photo module).
            try
            {
                using var inpaintMask = new Mat(ocrClean.Size(), MatType.CV_8UC1, Scalar.All(0));
                foreach (var r in allStrikeRects)
                {
                    var padded = ExpandRect(r, ocrClean.Size(), padX: 1, padY: 1);
                    Cv2.Rectangle(inpaintMask, padded, Scalar.All(255), thickness: -1);
                }
                Cv2.Inpaint(ocrClean, inpaintMask, ocrClean, 2.0, InpaintMethod.Telea);
            }
            catch
            {
                foreach (var r in allStrikeRects)
                {
                    Cv2.Rectangle(ocrClean, r, new Scalar(255, 255, 255), thickness: -1);
                }
            }
        }

        return new ScanPreprocessResult(
            MatToSkBitmap(enhanced),
            MatToSkBitmap(ocrClean),
            allStrikeRects,
            skewAngle,
            appliedDeskew,
            blueStrikes.Count + redStrikes.Count,
            darkShortStrikes.Count);
    }

    internal static List<Rect> DetectHsvHorizontalStrikes(Mat bgr, bool isBlue)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        using var colorMask = new Mat();
        if (isBlue)
        {
            Cv2.InRange(hsv, new Scalar(90, 55, 45), new Scalar(140, 255, 255), colorMask);
        }
        else
        {
            using var r1 = new Mat();
            using var r2 = new Mat();
            Cv2.InRange(hsv, new Scalar(0, 55, 45), new Scalar(14, 255, 255), r1);
            Cv2.InRange(hsv, new Scalar(166, 55, 45), new Scalar(180, 255, 255), r2);
            Cv2.BitwiseOr(r1, r2, colorMask);
        }

        int minKernelW = Math.Max(32, (int)Math.Round(bgr.Width * 0.015));
        using var hKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(minKernelW, 1));
        using var hMask = new Mat();
        Cv2.MorphologyEx(colorMask, hMask, MorphTypes.Open, hKernel);

        Cv2.FindContours(hMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int maxH = Math.Max(5, (int)Math.Round(bgr.Height * 0.0028));

        var results = new List<Rect>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.Width >= minKernelW && r.Height <= maxH && r.Width >= r.Height * 5.0)
            {
                results.Add(r);
            }
        }
        return MergeCollinearRects(results);
    }

    internal static void DetectMorphologicalGridPx(Mat bgr, out List<Rect> hLines, out List<Rect> vLines)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 195, 255, ThresholdTypes.BinaryInv);

        int hLen = Math.Max(36, bgr.Width / 25);
        int vLen = Math.Max(28, bgr.Height / 28);
        using var hKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(hLen, 1));
        using var vKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, vLen));

        using var hMat = new Mat();
        using var vMat = new Mat();
        Cv2.MorphologyEx(bin, hMat, MorphTypes.Open, hKernel);
        Cv2.MorphologyEx(bin, vMat, MorphTypes.Open, vKernel);

        Cv2.FindContours(hMat, out var hContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Cv2.FindContours(vMat, out var vContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        hLines = hContours
            .Select(Cv2.BoundingRect)
            .Where(r => r.Width >= hLen && r.Height <= 10)
            .ToList();
        vLines = vContours
            .Select(Cv2.BoundingRect)
            .Where(r => r.Height >= vLen && r.Width <= 10)
            .ToList();
    }

    private static List<Rect> DetectShortDarkStrikes(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 165, 255, ThresholdTypes.BinaryInv);

        int minStrikeW = Math.Max(20, bgr.Width / 55);
        int maxStrikeW = (int)(bgr.Width * 0.42);
        using var hKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(minStrikeW, 1));
        using var hMask = new Mat();
        Cv2.MorphologyEx(bin, hMask, MorphTypes.Open, hKernel);

        Cv2.FindContours(hMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int maxH = Math.Max(6, (int)Math.Round(bgr.Height * 0.004));

        var results = new List<Rect>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.Width >= minStrikeW && r.Width <= maxStrikeW && r.Height <= maxH && r.Width >= r.Height * 4.0)
            {
                results.Add(r);
            }
        }
        return MergeCollinearRects(results);
    }

    private static double EstimateSkewAngle(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);

        using var dilateK = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(Math.Max(15, bgr.Width / 80), 2));
        using var dilated = new Mat();
        Cv2.Dilate(bin, dilated, dilateK);

        Cv2.FindContours(dilated, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var angles = new List<double>();
        foreach (var c in contours)
        {
            var br = Cv2.BoundingRect(c);
            if (br.Width < 60 || br.Width < br.Height * 3) continue;
            var box = Cv2.MinAreaRect(c);
            double angle = box.Angle;
            if (box.Size.Width < box.Size.Height) angle += 90.0;
            while (angle > 45.0) angle -= 90.0;
            while (angle < -45.0) angle += 90.0;
            if (Math.Abs(angle) <= 15.0) angles.Add(angle);
        }

        if (angles.Count < 4) return 0.0;
        angles.Sort();
        return angles[angles.Count / 2];
    }

    private static Mat RotateKeepWhite(Mat src, double angleDegrees)
    {
        var center = new Point2f(src.Width / 2.0f, src.Height / 2.0f);
        using var rot = Cv2.GetRotationMatrix2D(center, angleDegrees, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, rot, src.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, new Scalar(255, 255, 255));
        return dst;
    }

    private static Mat ApplyGentleClahe(Mat bgr)
    {
        using var lab = new Mat();
        Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
        var channels = Cv2.Split(lab);
        using var clahe = Cv2.CreateCLAHE(clipLimit: 1.8, tileGridSize: new Size(8, 8));
        using var lEnhanced = new Mat();
        clahe.Apply(channels[0], lEnhanced);
        channels[0].Dispose();
        channels[0] = lEnhanced.Clone();
        using var merged = new Mat();
        Cv2.Merge(channels, merged);
        foreach (var ch in channels) ch.Dispose();
        var result = new Mat();
        Cv2.CvtColor(merged, result, ColorConversionCodes.Lab2BGR);
        return result;
    }

    private static Mat BitmapToBgrMat(SKBitmap bmp)
    {
        if (bmp.ColorType == SKColorType.Bgra8888 || bmp.ColorType == SKColorType.Rgba8888)
        {
            using var raw = Mat.FromPixelData(bmp.Height, bmp.Width, MatType.CV_8UC4, bmp.GetPixels(), bmp.RowBytes);
            var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, bmp.ColorType == SKColorType.Bgra8888 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.RGBA2BGR);
            return bgr;
        }

        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 95);
        return Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
    }

    private static SKBitmap MatToSkBitmap(Mat bgr)
    {
        Cv2.ImEncode(".png", bgr, out var bytes);
        return SKBitmap.Decode(bytes);
    }

    private static Rect ExpandRect(Rect r, Size bounds, int padX, int padY)
    {
        int x1 = Math.Max(0, r.Left - padX);
        int y1 = Math.Max(0, r.Top - padY);
        int x2 = Math.Min(bounds.Width, r.Right + padX);
        int y2 = Math.Min(bounds.Height, r.Bottom + padY);
        return new Rect(x1, y1, Math.Max(1, x2 - x1), Math.Max(1, y2 - y1));
    }

    private static List<Rect> MergeCollinearRects(List<Rect> rects)
    {
        if (rects.Count <= 1) return rects;
        var sorted = rects.OrderBy(r => r.Top).ThenBy(r => r.Left).ToList();
        var merged = new List<Rect>(sorted.Count);
        foreach (var r in sorted)
        {
            bool mergedIn = false;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var m = merged[i];
                if (r.Top - m.Top > 4) break;
                int mMidY = (m.Top + m.Bottom) / 2;
                int rMidY = (r.Top + r.Bottom) / 2;
                if (Math.Abs(mMidY - rMidY) <= 3 && r.Left <= m.Right + 6 && m.Left <= r.Right + 6)
                {
                    int x1 = Math.Min(m.Left, r.Left);
                    int y1 = Math.Min(m.Top, r.Top);
                    int x2 = Math.Max(m.Right, r.Right);
                    int y2 = Math.Max(m.Bottom, r.Bottom);
                    merged[i] = new Rect(x1, y1, x2 - x1, y2 - y1);
                    mergedIn = true;
                    break;
                }
            }
            if (!mergedIn) merged.Add(r);
        }
        return merged;
    }

    private static List<double> ClusterValues(List<double> values, double tolerance)
    {
        if (values.Count == 0) return new List<double>();
        values.Sort();
        var result = new List<double>();
        double sum = values[0];
        int count = 1;
        double anchor = values[0];
        for (int i = 1; i < values.Count; i++)
        {
            if (values[i] - anchor <= tolerance)
            {
                sum += values[i];
                count++;
            }
            else
            {
                result.Add(sum / count);
                anchor = values[i];
                sum = values[i];
                count = 1;
            }
        }
        result.Add(sum / count);
        return result;
    }
}
