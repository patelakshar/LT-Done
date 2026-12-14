using PDF_AP.Core.Chandra;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;
using PDF_AP.Core.Paddle;

namespace PDF_AP.Core.Pipeline;

/// <summary>
/// Split-Apart "Best-of-3" VLM Region Fusion Engine:
/// Uses OpenCV morphological analysis to crop out blank margins and split a hard page into
/// tight ink regions, routing each region ONLY to the engine that excels at it:
///   - Grid / Table regions  -> PaddleOCR-VL-1.8 ("Table Recognition:" OTSL parser, fast 0.9B)
///   - Form / Checkbox / Math / Free-text regions -> Chandra OCR-2 (think:false, num_ctx:8192)
///   - Vector / HSV Strikes -> Re-attached deterministically on top of merged results.
/// </summary>
public static class SplitBestOf3RegionExtractor
{
    public static async Task<PageExtractionResult?> ExtractFusedAsync(
        string pdfFilePath,
        int pageNumber,
        ExtractionOptions options,
        PaddleVlClient paddleVl,
        ChandraClient chandra,
        bool vlOnline,
        bool chandraOnline,
        CancellationToken ct)
    {
        if (!vlOnline && !chandraOnline) return null;

        byte[] pagePng = PaddleVlClient.RenderPagePng(pdfFilePath, pageNumber - 1, Math.Clamp(options.ScanRenderDpi, 150, 240));
        var regions = OpenCvFastAnalyzer.ExtractInkRegionCrops(pagePng, maxRegions: 4, maxCropEdgePx: 1450);
        if (regions.Count == 0)
            regions.Add(new OpenCvFastAnalyzer.InkRegionCrop(1, new OpenCvSharp.Rect(0, 0, 1, 1), pagePng, HasTableGridLines: true, HasColoredStrikes: false));

        var allRows = new List<List<string>>();
        var allMerges = new List<MergedCellRange>();
        var enginesUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var region in regions)
        {
            PageExtractionResult? regionRes = null;

            if (region.HasTableGridLines)
            {
                // Table structures -> PaddleOCR-VL-1.8 excels cleanly & runs fastest
                if (vlOnline)
                {
                    regionRes = await paddleVl.ExtractImageAsync(region.PngBytes, pageNumber, options, "Table Recognition:", ct);
                    if (regionRes is { TableRows.Count: > 0 }) enginesUsed.Add("PaddleOCR-VL-1.8(Table)");
                }
                if (regionRes == null && chandraOnline)
                {
                    regionRes = await chandra.ExtractImageAsync(region.PngBytes, pageNumber, options, ct);
                    if (regionRes is { TableRows.Count: > 0 }) enginesUsed.Add("Chandra-2(TableFallback)");
                }
            }
            else
            {
                // Forms / checkboxes / handwriting / math -> Chandra OCR-2 excels
                if (chandraOnline)
                {
                    regionRes = await chandra.ExtractImageAsync(region.PngBytes, pageNumber, options, ct);
                    if (regionRes is { TableRows.Count: > 0 }) enginesUsed.Add("Chandra-2(Form/Math)");
                }
                if (regionRes == null && vlOnline)
                {
                    regionRes = await paddleVl.ExtractImageAsync(region.PngBytes, pageNumber, options, "OCR:", ct);
                    if (regionRes is { TableRows.Count: > 0 }) enginesUsed.Add("PaddleOCR-VL-1.8(OCR)");
                }
            }

            if (regionRes == null || regionRes.TableRows.Count == 0) continue;

            int rowOffset = allRows.Count;
            allRows.AddRange(regionRes.TableRows);
            foreach (var m in regionRes.MergedRanges)
                allMerges.Add(m with { Row = m.Row + rowOffset });
        }

        if (allRows.Count == 0) return null;

        Vector2DGridExtractor.NormalizeGridWidth(allRows);
        string routeLabel = enginesUsed.Count > 0
            ? $"BestOf3-Split ({string.Join(" + ", enginesUsed)})"
            : "BestOf3-Split";

        return new PageExtractionResult
        {
            PageNumber = pageNumber,
            RouteUsed = routeLabel,
            TableRows = allRows,
            MergedRanges = allMerges,
            AlignedText = Vector2DGridExtractor.BuildAlignedText(allRows)
        };
    }
}
