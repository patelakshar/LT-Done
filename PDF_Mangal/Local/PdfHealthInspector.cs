using UglyToad.PdfPig.Content;

namespace PDF_AP.Core.Local;

public sealed record PageHealthReport(
    int RawLetterCount,
    int UsableCharCount,
    bool IsEncodingCorrupted,
    bool HasOutlinedVectorText,
    bool IsLargeCadSheet,
    bool HasLargeRasterImage,
    int RotationDegrees,
    double RotatedLetterRatio,
    bool IsDigitalUsable,
    List<string> Warnings);

/// <summary>
/// Pre-extraction PDF page health diagnostics:
/// Automatically detects corrupt ToUnicode CMaps, outlined vector fonts (paths with ~0 letters),
/// scanned raster pages, CAD titleblock-only sheets, and rotated page coordinates without human hints.
/// </summary>
public static class PdfHealthInspector
{
    public static PageHealthReport Inspect(Page page)
    {
        var letters = page.Letters ?? Array.Empty<Letter>();
        var warnings = new List<string>();

        int rawCount = letters.Count;
        int usableChars = 0;
        int corruptChars = 0;
        int rotatedCount = 0;

        foreach (var l in letters)
        {
            if (string.IsNullOrEmpty(l.Value)) continue;
            if (l.TextOrientation != TextOrientation.Horizontal) rotatedCount++;

            foreach (char ch in l.Value)
            {
                if (char.IsWhiteSpace(ch)) continue;
                usableChars++;
                if (ch == '\uFFFD' ||
                    (ch < 0x20 && ch != '\t' && ch != '\n' && ch != '\r') ||
                    (ch >= '\uE000' && ch <= '\uF8FF' && ch is not ('\uF8E7' or '\uF0B7' or '\uF0A7' or '\uF0D8')))
                {
                    corruptChars++;
                }
            }
        }

        double corruptRatio = usableChars > 0 ? (double)corruptChars / usableChars : 0.0;
        bool isCorrupt = usableChars >= 10 && (corruptRatio >= 0.08 || corruptChars >= 8);
        if (isCorrupt) warnings.Add($"CorruptToUnicode({corruptChars}/{usableChars})");

        // Detect PDFs whose text was converted to tiny vector outline strokes/fills (common in CAD exports)
        int tinyGlyphPaths = 0;
        if (usableChars < 60)
        {
            foreach (var path in StrikeDetector.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
            {
                var r = path.GetBoundingRectangle();
                if (r is { } box &&
                    box.Width >= 0.6 && box.Width <= 14.0 &&
                    box.Height >= 0.6 && box.Height <= 14.0 &&
                    (path.IsFilled || path.IsStroked))
                {
                    tinyGlyphPaths++;
                    if (tinyGlyphPaths >= 180) break;
                }
            }
        }

        bool hasOutlinedText = tinyGlyphPaths >= 150 && usableChars < 60;
        if (hasOutlinedText) warnings.Add($"OutlinedVectorFonts({tinyGlyphPaths} paths)");

        bool isLargeCad = CadPanelHelper.IsLargeCadSheet(page);
        double pageArea = Math.Max(1.0, page.Width * page.Height);
        bool hasLargeImage = page.GetImages().Any(img =>
            (img.BoundingBox.Width * img.BoundingBox.Height) / pageArea >= 0.30);

        if (usableChars < 15 && !hasOutlinedText)
            warnings.Add(isLargeCad ? "VectorOrScannedCadSheet" : "ScannedOrImageOnly");
        else if (hasLargeImage && usableChars < 35)
            warnings.Add("HybridLowDigitalTextWithLargeImage");

        int rot = page.Rotation.Value;
        double rotRatio = rawCount > 0 ? (double)rotatedCount / rawCount : 0.0;
        if (rot != 0) warnings.Add($"PageRotation:{rot}");
        if (rotRatio >= 0.60 && rawCount >= 20) warnings.Add($"MostlyRotatedText({rotRatio:P0})");

        bool isDigitalUsable = usableChars >= 15 && !isCorrupt && !hasOutlinedText;

        return new PageHealthReport(
            RawLetterCount: rawCount,
            UsableCharCount: usableChars,
            IsEncodingCorrupted: isCorrupt,
            HasOutlinedVectorText: hasOutlinedText,
            IsLargeCadSheet: isLargeCad,
            HasLargeRasterImage: hasLargeImage,
            RotationDegrees: rot,
            RotatedLetterRatio: rotRatio,
            IsDigitalUsable: isDigitalUsable,
            Warnings: warnings);
    }
}
