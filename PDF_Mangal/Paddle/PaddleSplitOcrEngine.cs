using OpenCvSharp;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;
using PDFtoImage;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models.Local;
using SkiaSharp;

namespace PDF_AP.Core.Paddle;

/// <summary>
/// Modular split Classic PaddleOCR (PP-OCRv5):
/// 1) `rec`-only batched cell recognizer (fed by OpenCV morphological cell crops — skips DBNet, cls, and SLANet!)
/// 2) `det` + `rec` borderless recognizer (skips cls and SLANet, clusters boxes via our X/Y engine)
/// 3) Always preserves OpenCV-detected red/blue/dark ~~strikethrough~~ marks.
/// </summary>
public sealed class PaddleSplitOcrEngine : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PaddleOcrRecognizer? _recognizerOnly;
    private PaddleOcrDetector? _detectorOnly;
    private bool _disposed;

    public async Task<PageExtractionResult> ExtractScannedPageAsync(
        string pdfFilePath,
        int pageNumber,
        int dpi,
        CancellationToken ct)
    {
        using var mat = RenderPageToBgrSafe(pdfFilePath, pageNumber, dpi);
        if (mat.Empty())
            return new PageExtractionResult { PageNumber = pageNumber, RouteUsed = "PaddleSplit (RenderFailed)" };

        using var pre = OpenCvFastAnalyzer.PreprocessMatAndFindCells(mat);
        var res = await ExtractFromPreprocessedAsync(pre, pageNumber, ct);

        // Automatic CLAHE contrast + higher-DPI retry if faint/damaged scan yielded <= 1 row on a non-blank image
        if (res.TableRows.Count <= 1 && HasMeaningfulInk(mat))
        {
            int hiDpi = Math.Clamp(dpi + 65, 280, 320);
            using var hiMat = hiDpi != dpi ? RenderPageToBgrSafe(pdfFilePath, pageNumber, hiDpi) : mat.Clone();
            if (!hiMat.Empty())
            {
                using var enhanced = EnhanceScanContrastForOcr(hiMat);
                using var retryPre = OpenCvFastAnalyzer.PreprocessMatAndFindCells(enhanced, skipDeskew: false);
                var retryRes = await ExtractFromPreprocessedAsync(retryPre, pageNumber, ct, forceDetAndRec: retryPre.GridCells.Count < 4);
                if (retryRes.TableRows.Count > res.TableRows.Count)
                {
                    retryRes.RouteUsed = $"{retryRes.RouteUsed} [CLAHE-Retry@{hiDpi}dpi]";
                    return retryRes;
                }
            }
        }

        return res;
    }

    internal static Mat RenderPageToBgrSafe(string pdfFilePath, int pageNumber, int dpi)
    {
        try
        {
            using var stream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(stream, page: new Index(pageNumber - 1), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 94);
            return Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        }
        catch
        {
            // Fallback to Poppler pdftoppm when PDFtoImage rejects a damaged PDF object
            try
            {
                string prefix = Path.Combine(Path.GetTempPath(), $"pdfap_ppm_{Guid.NewGuid():N}");
                string pngOut = $"{prefix}.png";
                var psi = new System.Diagnostics.ProcessStartInfo("pdftoppm")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("-png");
                psi.ArgumentList.Add("-r");
                psi.ArgumentList.Add(dpi.ToString());
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(pageNumber.ToString());
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(pageNumber.ToString());
                psi.ArgumentList.Add("-singlefile");
                psi.ArgumentList.Add(pdfFilePath);
                psi.ArgumentList.Add(prefix);

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc != null && proc.WaitForExit(30_000) && File.Exists(pngOut))
                {
                    var m = Cv2.ImRead(pngOut, ImreadModes.Color);
                    try { File.Delete(pngOut); } catch { }
                    return m;
                }
            }
            catch { }
            return new Mat();
        }
    }

    private static bool HasMeaningfulInk(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var ink = new Mat();
        Cv2.Threshold(gray, ink, 225, 255, ThresholdTypes.BinaryInv);
        double ratio = Cv2.CountNonZero(ink) / (double)Math.Max(1, bgr.Width * bgr.Height);
        return ratio >= 0.002;
    }

    private static Mat EnhanceScanContrastForOcr(Mat bgr)
    {
        using var lab = new Mat();
        Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
        var channels = Cv2.Split(lab);
        using var clahe = Cv2.CreateCLAHE(clipLimit: 2.5, tileGridSize: new Size(8, 8));
        clahe.Apply(channels[0], channels[0]);
        Cv2.Merge(channels, lab);
        foreach (var c in channels) c.Dispose();
        var enhanced = new Mat();
        Cv2.CvtColor(lab, enhanced, ColorConversionCodes.Lab2BGR);
        return enhanced;
    }

    public async Task<PageExtractionResult> ExtractCadSheetAsync(
        string pdfFilePath,
        UglyToad.PdfPig.Content.Page page,
        CancellationToken ct,
        Action<string>? trace = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var panels = CadPanelHelper.DetectPanels(page);
        trace?.Invoke($"  -> CadPanelHelper detected {panels.Count} panel(s) in {sw.ElapsedMilliseconds} ms.");
        if (panels.Count < 2)
        {
            int fallbackDpi = (int)Math.Clamp(Math.Round(3600.0 * 72.0 / Math.Max(page.Width, page.Height)), 110, 150);
            return await ExtractScannedPageAsync(pdfFilePath, page.Number, fallbackDpi, ct);
        }

        int sheetDpi = (int)Math.Clamp(Math.Round(4400.0 * 72.0 / Math.Max(page.Width, page.Height)), 110, 150);
        using var stream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
        using var fullBmp = Conversion.ToImage(stream, page: new Index(page.Number - 1), options: new RenderOptions(Dpi: sheetDpi));
#pragma warning restore CA1416
        using var encoded = fullBmp.Encode(SKEncodedImageFormat.Png, 92);
        using var fullMat = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        trace?.Invoke($"  -> Rendered A1/A0 sheet @ {sheetDpi} DPI ({fullMat.Width}x{fullMat.Height} px) at {sw.ElapsedMilliseconds} ms.");
        if (fullMat.Empty())
        {
            return new PageExtractionResult { PageNumber = page.Number, RouteUsed = "PaddleCAD (Empty)", ElapsedMs = sw.ElapsedMilliseconds };
        }

        double sx = fullMat.Width / page.Width;
        double sy = fullMat.Height / page.Height;
        var allRows = new List<List<string>>();
        int totalStrikes = 0;

        foreach (var panel in panels)
        {
            ct.ThrowIfCancellationRequested();
            var pSw = System.Diagnostics.Stopwatch.StartNew();
            int x1 = Math.Clamp((int)Math.Floor(panel.Left * sx), 0, fullMat.Width - 2);
            int x2 = Math.Clamp((int)Math.Ceiling(panel.Right * sx), x1 + 2, fullMat.Width);
            int y1 = Math.Clamp((int)Math.Floor((page.Height - panel.Top) * sy), 0, fullMat.Height - 2);
            int y2 = Math.Clamp((int)Math.Ceiling((page.Height - panel.Bottom) * sy), y1 + 2, fullMat.Height);

            using var panelCrop = new Mat(fullMat, new Rect(x1, y1, x2 - x1, y2 - y1));
            using var upscaled = new Mat();
            double scale = Math.Min(1.5, Math.Min(1800.0 / panelCrop.Width, 1800.0 / panelCrop.Height));
            if (scale > 1.05) Cv2.Resize(panelCrop, upscaled, new Size(), scale, scale, InterpolationFlags.Cubic);
            else panelCrop.CopyTo(upscaled);

            // Vector CAD sheets have 0° tilt; skip deskew & dark strike detection (keep red/blue HSV strike check!)
            using var pre = OpenCvFastAnalyzer.PreprocessMatAndFindCells(upscaled, skipDarkStrikes: true, skipDeskew: true);
            trace?.Invoke($"  -> Panel '{panel.Name}' ({upscaled.Width}x{upscaled.Height}): OpenCV found {pre.GridCells.Count} grid cells, {pre.StrikeRects.Count} color strikes in {pSw.ElapsedMilliseconds} ms.");

            // Use RecOnly on clean uniform bordered tables (<=200 cells); use Det+Rec on dense mixed CAD/schematic panels so characters are never sliced
            bool useRecOnly = !panel.IsNotes && pre.GridCells.Count >= 4 && pre.GridCells.Count <= 200;
            var panelRes = await ExtractFromPreprocessedAsync(pre, page.Number, ct, forceDetAndRec: !useRecOnly);
            totalStrikes += panelRes.StrikeCount;
            trace?.Invoke($"  -> Panel '{panel.Name}' OCR ({panelRes.RouteUsed}) -> {panelRes.TableRows.Count} rows in {pSw.ElapsedMilliseconds} ms.");

            if (panelRes.TableRows.Count > 0)
            {
                allRows.Add(new List<string> { $"[{panel.Name}]" });
                allRows.AddRange(panelRes.TableRows);
            }
        }

        Vector2DGridExtractor.NormalizeGridWidth(allRows);
        StrikeDetector.ApplyRowLevelConsistency(allRows);
        sw.Stop();

        return new PageExtractionResult
        {
            PageNumber = page.Number,
            RouteUsed = $"PaddleOCR-CADPanels ({panels.Count} panels)",
            TableRows = allRows,
            AlignedText = Vector2DGridExtractor.BuildAlignedText(allRows),
            StrikeCount = totalStrikes,
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    private async Task<PageExtractionResult> ExtractFromPreprocessedAsync(
        OpenCvFastAnalyzer.ScanPreprocessBundle pre,
        int pageNumber,
        CancellationToken ct,
        bool forceDetAndRec = false)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (pre.CleanOcrMat.Empty())
        {
            return new PageExtractionResult { PageNumber = pageNumber, RouteUsed = "PaddleSplit (Empty)", ElapsedMs = sw.ElapsedMilliseconds };
        }

        await _gate.WaitAsync(ct);
        try
        {
            EnsureInitialized();

            // Fast Path A: OpenCV found clean bordered table cells -> run ONLY `rec` (SVTR) in batch!
            if (!forceDetAndRec && pre.GridCells.Count >= 4)
            {
                int maxR = pre.GridCells.Max(c => c.Row) + 1;
                int maxC = pre.GridCells.Max(c => c.Col) + 1;
                var grid = Enumerable.Range(0, maxR).Select(_ => Enumerable.Repeat(string.Empty, maxC).ToList()).ToList();

                var cellMats = new Mat[pre.GridCells.Count];
                var inkPageRects = new Rect[pre.GridCells.Count];
                try
                {
                    for (int i = 0; i < pre.GridCells.Count; i++)
                    {
                        var cellRect = pre.GridCells[i].Rect;
                        using var rawCell = new Mat(pre.CleanOcrMat, cellRect);
                        cellMats[i] = TightCropCellInk(rawCell, cellRect, out inkPageRects[i]);
                    }

                    var recResults = RunRecognizerWidthBucketed(_recognizerOnly!, cellMats);
                    for (int i = 0; i < pre.GridCells.Count; i++)
                    {
                        var cell = pre.GridCells[i];
                        var text = StrikeDetector.NormalizeCellText(recResults[i].Text ?? string.Empty);
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        if (OverlapsAnyStrike(inkPageRects[i], pre.StrikeRects))
                        {
                            text = $"~~{text}~~";
                        }
                        grid[cell.Row][cell.Col] = text;
                    }
                }
                finally
                {
                    foreach (var m in cellMats) m?.Dispose();
                }

                grid = grid.Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).ToList();
                Vector2DGridExtractor.NormalizeGridWidth(grid);
                StrikeDetector.ApplyRowLevelConsistency(grid);

                sw.Stop();
                return new PageExtractionResult
                {
                    PageNumber = pageNumber,
                    RouteUsed = $"PaddleOCR-RecOnly ({pre.GridCells.Count} cells)",
                    TableRows = grid,
                    AlignedText = Vector2DGridExtractor.BuildAlignedText(grid),
                    StrikeCount = pre.StrikeRects.Count,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            // Path B: Borderless scan -> run `det` + `rec` (skip `cls` and `SLANet`) + X/Y column clustering
            var detRects = _detectorOnly!.Run(pre.CleanOcrMat);
            if (detRects.Length == 0)
            {
                sw.Stop();
                return new PageExtractionResult
                {
                    PageNumber = pageNumber,
                    RouteUsed = "PaddleOCR-DetRec (0 boxes)",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            var lineMats = new Mat[detRects.Length];
            var boxBounds = new Rect[detRects.Length];
            var words = new List<VisualWord>(detRects.Length);

            try
            {
                for (int i = 0; i < detRects.Length; i++)
                {
                    var br = ClampRect(detRects[i].BoundingRect(), pre.CleanOcrMat.Size());
                    boxBounds[i] = br;
                    lineMats[i] = new Mat(pre.CleanOcrMat, br).Clone();
                }

                var recResults = RunRecognizerWidthBucketed(_recognizerOnly!, lineMats);
                int imgH = pre.CleanOcrMat.Height;

                for (int i = 0; i < detRects.Length; i++)
                {
                    var txt = StrikeDetector.NormalizeCellText(recResults[i].Text ?? string.Empty);
                    if (string.IsNullOrWhiteSpace(txt)) continue;

                    var br = boxBounds[i];
                    bool struck = OverlapsAnyStrike(br, pre.StrikeRects);
                    if (struck) txt = $"~~{txt}~~";

                    // Convert image Y (top-down) into bottom-up coordinates for Vector2DGridExtractor
                    double bottom = imgH - (br.Y + br.Height);
                    double top = imgH - br.Y;
                    words.Add(new VisualWord(br.X, br.Right, bottom, top, br.Height, br.Width, txt, "#000000", struck));
                }
            }
            finally
            {
                foreach (var m in lineMats) m?.Dispose();
            }

            var rows = Vector2DGridExtractor.ExtractColumnAlignedRows(words);
            Vector2DGridExtractor.NormalizeGridWidth(rows);
            StrikeDetector.ApplyRowLevelConsistency(rows);

            sw.Stop();
            return new PageExtractionResult
            {
                PageNumber = pageNumber,
                RouteUsed = $"PaddleOCR-Det+Rec ({words.Count} lines)",
                TableRows = rows,
                AlignedText = Vector2DGridExtractor.BuildAlignedText(rows),
                StrikeCount = pre.StrikeRects.Count,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureInitialized()
    {
        if (_recognizerOnly == null)
        {
            _recognizerOnly = new PaddleOcrRecognizer(LocalFullModels.EnglishV5.RecognizationModel, PaddleDevice.PlatformDefault);
        }
        if (_detectorOnly == null)
        {
            _detectorOnly = new PaddleOcrDetector(LocalFullModels.EnglishV5.DetectionModel, PaddleDevice.PlatformDefault)
            {
                MaxSize = 3200,
                UnclipRatio = 1.8f
            };
        }
    }

    /// <summary>
    /// Sorts crops by width before batching so short words aren't padded out to the widest line in the batch.
    /// </summary>
    private static PaddleOcrRecognizerResult[] RunRecognizerWidthBucketed(PaddleOcrRecognizer recognizer, Mat[] mats)
    {
        if (mats.Length <= 8) return recognizer.Run(mats, batchSize: mats.Length);

        var indices = Enumerable.Range(0, mats.Length)
            .OrderBy(i => mats[i].Width)
            .ToArray();

        var output = new PaddleOcrRecognizerResult[mats.Length];
        const int chunkSize = 8;
        for (int start = 0; start < indices.Length; start += chunkSize)
        {
            int len = Math.Min(chunkSize, indices.Length - start);
            var batch = new Mat[len];
            for (int k = 0; k < len; k++) batch[k] = mats[indices[start + k]];

            var res = recognizer.Run(batch, batchSize: len);
            for (int k = 0; k < len; k++) output[indices[start + k]] = res[k];
        }
        return output;
    }

    private static Mat TightCropCellInk(Mat cellMat, Rect cellPageRect, out Rect inkPageRect)
    {
        inkPageRect = cellPageRect;
        if (cellMat.Empty() || cellMat.Width < 4 || cellMat.Height < 4)
            return cellMat.Clone();

        using var gray = new Mat();
        Cv2.CvtColor(cellMat, gray, ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 215, 255, ThresholdTypes.BinaryInv);
        using var nonZero = new Mat();
        Cv2.FindNonZero(bin, nonZero);
        if (nonZero.Empty() || nonZero.Rows < 4)
            return cellMat.Clone();

        var ink = Cv2.BoundingRect(nonZero);
        inkPageRect = new Rect(cellPageRect.X + ink.X, cellPageRect.Y + ink.Y, Math.Max(1, ink.Width), Math.Max(1, ink.Height));

        int pad = Math.Clamp(Math.Max(6, ink.Height / 4), 6, 16);
        int x0 = Math.Max(0, ink.X - pad);
        int y0 = Math.Max(0, ink.Y - pad);
        int x1 = Math.Min(cellMat.Width, ink.Right + pad);
        int y1 = Math.Min(cellMat.Height, ink.Bottom + pad);
        return new Mat(cellMat, new Rect(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0))).Clone();
    }

    private static bool OverlapsAnyStrike(Rect cell, List<Rect> strikes)
    {
        if (strikes.Count == 0) return false;
        double midBot = cell.Y + cell.Height * 0.15;
        double midTop = cell.Y + cell.Height * 0.85;
        foreach (var sr in strikes)
        {
            double srCy = sr.Y + sr.Height / 2.0;
            if (srCy < midBot || srCy > midTop) continue;
            int overlap = Math.Min(cell.Right, sr.Right) - Math.Max(cell.X, sr.X);
            if (overlap >= Math.Max(8, cell.Width * 0.45)) return true;
        }
        return false;
    }

    private static Rect ClampRect(Rect r, Size size)
    {
        int x = Math.Clamp(r.X, 0, Math.Max(0, size.Width - 2));
        int y = Math.Clamp(r.Y, 0, Math.Max(0, size.Height - 2));
        int w = Math.Clamp(r.Width, 1, size.Width - x);
        int h = Math.Clamp(r.Height, 1, size.Height - y);
        return new Rect(x, y, w, h);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _recognizerOnly?.Dispose();
        _detectorOnly?.Dispose();
        _gate.Dispose();
    }
}
