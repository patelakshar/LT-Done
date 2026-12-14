using System.Collections.Concurrent;
using System.Diagnostics;
using PDF_AP.Core.Chandra;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;
using PDF_AP.Core.Paddle;
using UglyToad.PdfPig;

namespace PDF_AP.Core.Pipeline;

/// <summary>
/// Unified Best-of-3 PDF extraction engine:
/// - Parallel per-worker PdfDocument reads for 300-400 page throughput
/// - Stage 1: Local 2D Vector / API-610 + Preserved Strikethrough Engine
/// - Stage 2: Fast OpenCV cell crop + Split PaddleOCR (`rec`-only or `det+rec`)
/// - Stage 3: Quality/Conservation Gate -> PaddleOCR-VL-1.8 (tables) or Chandra (handwriting/forms/complex layouts)
/// - Stage 4: Token grounding + Strike re-attachment + Correction Memory
/// </summary>
public sealed class UnifiedPdfExtractor : IDisposable
{
    private readonly PaddleSplitOcrEngine _paddleSplit;
    private readonly PaddleVlClient _paddleVl;
    private readonly ChandraClient _chandra;

    public UnifiedPdfExtractor(
        PaddleSplitOcrEngine? paddleSplit = null,
        PaddleVlClient? paddleVl = null,
        ChandraClient? chandra = null)
    {
        _paddleSplit = paddleSplit ?? new PaddleSplitOcrEngine();
        _paddleVl = paddleVl ?? new PaddleVlClient();
        _chandra = chandra ?? new ChandraClient();
    }

    public async Task<DocumentExtractionResult> ExtractDocumentAsync(
        string pdfFilePath,
        ExtractionOptions? options = null,
        IProgress<(int Done, int Total, string Route)>? progress = null,
        CancellationToken ct = default,
        Action<string>? traceLog = null)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
            throw new FileNotFoundException("PDF file not found.", pdfFilePath);

        options ??= new ExtractionOptions();
        var totalSw = Stopwatch.StartNew();
        void Log(string msg) => traceLog?.Invoke(msg);

        Log($"[START] Input PDF: {Path.GetFullPath(pdfFilePath)}");
        var rules = CorrectionApplier.LoadRules(options.CorrectionRulesJsonPath);
        if (options.InlineRules is { Count: > 0 })
        {
            foreach (var r in options.InlineRules)
            {
                if (r.Enabled && !rules.Any(x => x.Kind == r.Kind && x.FindText == r.FindText && x.ColumnFilter == r.ColumnFilter))
                    rules.Add(r);
            }
        }
        Log($"[INIT] Loaded {rules.Count} CorrectionMemory rules | Profile={options.Profile} | Workers={options.MaxDegreeOfParallelism}");

        // Run Poppler batch audit ONCE for the whole PDF (1 process instead of N processes)
        Dictionary<int, string> popplerPages = options.EnablePopplerBatchAudit
            ? await Task.Run(() => PopplerBatchAuditor.ExtractAllPagesText(pdfFilePath), ct)
            : new Dictionary<int, string>();
        Log($"[POPPLER] Batched pdftotext extracted reference tokens for {popplerPages.Count} page(s) in 1 call.");

        int pageCount = 0;
        bool pdfPigHealthy = true;
        try
        {
            using var probeDoc = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true });
            pageCount = probeDoc.NumberOfPages;
        }
        catch (Exception ex)
        {
            pdfPigHealthy = false;
            pageCount = ProbePageCountWithPoppler(pdfFilePath, popplerPages);
            Log($"[RESCUE] PdfPig failed to open malformed PDF ({ex.Message}); falling back to Poppler+OpenCV visual pipeline ({pageCount} page(s)).");
        }
        if (pageCount <= 0)
            throw new InvalidDataException($"Unable to read any pages from PDF: {pdfFilePath}");

        Log($"[PROBE] Detected {pageCount} page(s). Checking optional VLM servers once...");

        // Probe optional VLM endpoints once per document (auto-starting local PaddleOCR-VL llama-server if artifacts exist)
        bool vlOnline = options.Profile is ExtractionProfile.SmartBestOf3 or ExtractionProfile.PaddleVlOnly
            && await _paddleVl.TryEnsureLocalServerStartedAsync(options.PaddleVlServerUrl, options.PaddleVlModelAlias, ct);
        var (chandraOnline, chandraUrl, chandraModel) = options.Profile is ExtractionProfile.SmartBestOf3 or ExtractionProfile.ChandraOnly
            ? await _chandra.ResolveEndpointAsync(options.ChandraServerUrl, options.ChandraModelName, ct)
            : (false, options.ChandraServerUrl, options.ChandraModelName);
        Log($"[SERVERS] PaddleOCR-VL-1.8={(vlOnline ? "ONLINE" : "OFFLINE")} | Chandra={(chandraOnline ? $"ONLINE ({chandraModel} @ {chandraUrl})" : "OFFLINE")}");

        var results = new PageExtractionResult[pageCount];
        var stageLearnedRules = new ConcurrentBag<CorrectionRuleEntry>();
        int completedCount = 0;

        // Partition pages across parallel workers; each worker opens its own thread-safe PdfDocument handle
        int workerCount = Math.Clamp(options.MaxDegreeOfParallelism, 1, Math.Max(1, pageCount));
        var pageQueue = new ConcurrentQueue<int>(Enumerable.Range(1, pageCount));

        var workers = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(async () =>
        {
            PdfDocument? doc = null;
            if (pdfPigHealthy)
            {
                try { doc = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true }); }
                catch { doc = null; }
            }
            using (doc)
            while (pageQueue.TryDequeue(out int pageNum))
            {
                ct.ThrowIfCancellationRequested();
                popplerPages.TryGetValue(pageNum, out var popText);

                var pageRes = await ProcessSinglePageSafeAsync(
                    doc, pdfFilePath, pageNum, workerId + 1, popText, options, rules, vlOnline, chandraOnline, stageLearnedRules, Log, ct);

                results[pageNum - 1] = pageRes;
                int done = Interlocked.Increment(ref completedCount);
                progress?.Report((done, pageCount, pageRes.RouteUsed));
            }
        }, ct)).ToArray();

        await Task.WhenAll(workers);
        totalSw.Stop();
        Log($"[DONE] All {pageCount} page(s) finished in {totalSw.ElapsedMilliseconds} ms.");

        var orderedPages = results.ToList();
        AlignmentGuard.HarmonizeContinuationPages(orderedPages);
        var consensusRules = AutonomousSelfLearner.LearnAndRepairFromDocumentConsensus(
            orderedPages,
            popplerPages.Values.ToList());
        var allLearned = stageLearnedRules
            .Concat(consensusRules)
            .GroupBy(r => $"{r.Kind}|{r.ColumnFilter}|{r.FindText}->{r.ReplaceWith}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (allLearned.Count > 0)
        {
            Log($"[SELF-LEARN] Discovered & verified {allLearned.Count} safe CorrectionMemory rule(s) automatically.");
        }

        var routeCounts = orderedPages
            .GroupBy(p => p.RouteUsed)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        double avgCov = orderedPages.Count > 0
            ? Math.Round(orderedPages.Average(p => p.WordConservationPercent), 1)
            : 100.0;
        double avgQual = orderedPages.Count > 0
            ? Math.Round(orderedPages.Average(p => p.QualityScore), 1)
            : 100.0;
        int lowQualPages = orderedPages.Count(p => p.QualityScore < 75 || p.QualityIssues.Count > 0);

        return new DocumentExtractionResult
        {
            FilePath = Path.GetFullPath(pdfFilePath),
            TotalPages = pageCount,
            TotalElapsedMs = totalSw.ElapsedMilliseconds,
            ProfileUsed = options.Profile,
            Pages = orderedPages,
            RouteCounts = routeCounts,
            AverageWordConservationPercent = avgCov,
            AverageQualityScore = avgQual,
            LowQualityPageCount = lowQualPages,
            AutoLearnedRules = allLearned
        };
    }

    private async Task<PageExtractionResult> ProcessSinglePageSafeAsync(
        PdfDocument? doc,
        string pdfFilePath,
        int pageNumber,
        int workerId,
        string? popplerPageText,
        ExtractionOptions options,
        IReadOnlyList<CorrectionRuleEntry> rules,
        bool vlOnline,
        bool chandraOnline,
        ConcurrentBag<CorrectionRuleEntry> learnedBag,
        Action<string> trace,
        CancellationToken ct)
    {
        try
        {
            if (doc != null)
            {
                return await ProcessSinglePageAsync(
                    doc, pdfFilePath, pageNumber, workerId, popplerPageText, options, rules, vlOnline, chandraOnline, learnedBag, trace, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            trace($"[Page {pageNumber} | W{workerId}] Caught page error ({ex.Message}); running visual OCR/Poppler rescue...");
        }

        // Visual-only fallback for malformed PDF objects where PdfPig cannot read the page stream
        var scanRes = await _paddleSplit.ExtractScannedPageAsync(pdfFilePath, pageNumber, options.ScanRenderDpi, ct);
        if (scanRes.TableRows.Count == 0 && !string.IsNullOrWhiteSpace(popplerPageText))
        {
            var lines = popplerPageText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => new List<string> { l })
                .ToList();
            scanRes = new PageExtractionResult
            {
                PageNumber = pageNumber,
                RouteUsed = "Poppler-TextRescue",
                TableRows = lines,
                AlignedText = Vector2DGridExtractor.BuildAlignedText(lines)
            };
        }
        CorrectionApplier.ApplyRules(scanRes, rules);
        return scanRes;
    }

    private static int ProbePageCountWithPoppler(string pdfFilePath, Dictionary<int, string> popplerPages)
    {
        try
        {
            var psi = new ProcessStartInfo("pdfinfo")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(pdfFilePath);
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string outStr = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(10_000);
                var m = System.Text.RegularExpressions.Regex.Match(outStr, @"Pages:\s+(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n > 0)
                    return n;
            }
        }
        catch { }
        return Math.Max(1, popplerPages.Count > 0 ? popplerPages.Keys.Max() : 0);
    }

    private async Task<PageExtractionResult> ProcessSinglePageAsync(
        PdfDocument doc,
        string pdfFilePath,
        int pageNumber,
        int workerId,
        string? popplerPageText,
        ExtractionOptions options,
        IReadOnlyList<CorrectionRuleEntry> rules,
        bool vlOnline,
        bool chandraOnline,
        ConcurrentBag<CorrectionRuleEntry> learnedBag,
        Action<string> trace,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string msg)
        {
            var line = $"[Page {pageNumber} | W{workerId}] {msg}";
            steps.Add(line);
            trace(line);
        }

        var page = doc.GetPage(pageNumber);
        var health = PdfHealthInspector.Inspect(page);
        bool isLargeCad = health.IsLargeCadSheet;
        int realSelectableChars = health.UsableCharCount;
        bool isDigital = health.IsDigitalUsable;
        if (health.Warnings.Count > 0)
        {
            Step($"Step 0 (PDF Health Audit): {string.Join(", ", health.Warnings)}");
        }

        // 1. Collect all deterministic strikes (vector lines, slanted strikes, /StrikeOut annotations).
        //    For vector-outlined CAD sheets with <15 real letters, schematic geometry lines are NOT text strikes
        //    (red/blue strikes on CAD panels are detected accurately in image space via OpenCV HSV!).
        var strikes = (!isDigital && isLargeCad)
            ? new List<StrikeBox>()
            : StrikeDetector.CollectStrikeSegments(page);
        Step($"Step 1 (Strike Check): found {strikes.Count} vector/annotation strike line(s){(!isDigital && isLargeCad ? " (vector-outlined CAD sheet -> HSV strike check on panels)" : "")}.");

        // Only pay OpenCV render cost on digital pages if raster image overlays exist (keeps 300-400 pages fast!)
        if (isDigital && options.EnableOpenCvStrikeAuditOnDigitalPages && OpenCvFastAnalyzer.ShouldAuditDigitalPageWithOpenCv(page))
        {
            var cvStrikes = OpenCvFastAnalyzer.DetectDigitalColoredStrikesFast(
                pdfFilePath, pageNumber - 1, page.Width, page.Height, page.Rotation.Value);
            Step($"Step 1b (OpenCV Raster Strike Audit): page has image overlay -> checked HSV red/blue strikes, found {cvStrikes.Count}.");
            if (cvStrikes.Count > 0)
            {
                StrikeDetector.MergeExternalStrikes(strikes, cvStrikes);
            }
        }
        else
        {
            Step("Step 1b (OpenCV Strike Audit): skipped pre-render (clean digital or handled in Stage 2).");
        }

        // Build baseline visual words once (used for extraction + conservation + strike preservation)
        var baselineWords = isDigital ? VisualWordBuilder.BuildVisualWords(page, strikes) : new List<VisualWord>();
        bool hasLargeImage = health.HasLargeRasterImage;
        Step($"Step 2 (Page Type Check): {(isDigital ? $"Digital PDF ({baselineWords.Count} visual words, {realSelectableChars} chars)" : (health.IsEncodingCorrupted ? $"Corrupt ToUnicode PDF ({realSelectableChars} raw chars -> forcing visual OCR)" : (health.HasOutlinedVectorText ? "Outlined Vector-Font PDF (paths as text -> forcing visual OCR)" : (isLargeCad ? $"Large A1/A0 Vector-Outlined CAD Sheet ({page.Width:0}x{page.Height:0} pt, {realSelectableChars} text chars)" : "Scanned / Image PDF (0 usable digital text)"))))} | LargeImage={hasLargeImage}.");

        PageExtractionResult? result = null;

        // Explicit forced VLM modes
        if (options.Profile == ExtractionProfile.ChandraOnly && chandraOnline)
        {
            Step("Step 3 (Forced Route): sending page to Chandra VLM...");
            result = await _chandra.ExtractPageAsync(pdfFilePath, pageNumber, options, ct);
        }
        else if (options.Profile == ExtractionProfile.PaddleVlOnly && vlOnline)
        {
            Step("Step 3 (Forced Route): sending page to PaddleOCR-VL-1.8...");
            result = await _paddleVl.ExtractPageAsync(pdfFilePath, pageNumber, options, "Table Recognition:", ct);
        }

        // Stage 1: Local 2D Vector / API-610 Engine
        if (result == null && isDigital)
        {
            if (Vector2DGridExtractor.TryExtract2DTable(page, strikes, out var rows, out var merges, out var wordsUsed, out var label))
            {
                baselineWords = wordsUsed;
                result = new PageExtractionResult
                {
                    PageNumber = pageNumber,
                    RouteUsed = label,
                    TableRows = rows,
                    MergedRanges = merges,
                    AlignedText = Vector2DGridExtractor.BuildAlignedText(rows),
                    SourceWordCount = baselineWords.Count,
                    StrikeCount = strikes.Count
                };
                Step($"Step 3 (Stage 1 - Local 2D / API-610): extracted {rows.Count} rows via '{label}' ({sw.ElapsedMilliseconds} ms).");
            }
        }

        // Stage 2: CAD Panel Crop + Split PaddleOCR OR Scanned OpenCV + Split PaddleOCR
        if (result == null || (!isDigital && result.TableRows.Count == 0) || (hasLargeImage && result.SourceWordCount < 35))
        {
            PageExtractionResult scanRes;
            if (!isDigital && isLargeCad)
            {
                Step("Step 3b (Stage 2 - CAD Panel Crop + OpenCV + Split PaddleOCR): detecting perimeter panels from vector borders -> cropping -> PaddleOCR rec/det...");
                scanRes = await _paddleSplit.ExtractCadSheetAsync(pdfFilePath, page, ct, Step);
            }
            else
            {
                Step("Step 3b (Stage 2 - OpenCV + Split PaddleOCR): rendering scan -> deskew + HSV/dark strike clean + cell-crop -> PaddleOCR rec/det...");
                scanRes = await _paddleSplit.ExtractScannedPageAsync(pdfFilePath, pageNumber, options.ScanRenderDpi, ct);
            }
            Step($"Step 3b Result: '{scanRes.RouteUsed}' returned {scanRes.TableRows.Count} rows, {scanRes.StrikeCount} scan strike(s) ({scanRes.ElapsedMs} ms).");
            if (scanRes.TableRows.Count > 0 && (result == null || scanRes.TableRows.Count >= result.TableRows.Count))
            {
                result = scanRes;
            }
        }

        // Never-fail final rescue before giving up: recover from baselineWords or Poppler text if visual + grid both failed
        if (result == null || result.TableRows.Count == 0)
        {
            if (baselineWords.Count > 0)
            {
                var rescuedRows = Vector2DGridExtractor.ExtractColumnAlignedRows(baselineWords);
                if (rescuedRows.Count > 0)
                {
                    result = new PageExtractionResult
                    {
                        PageNumber = pageNumber,
                        RouteUsed = "Local2D (NeverFail-WordRescue)",
                        TableRows = rescuedRows,
                        AlignedText = Vector2DGridExtractor.BuildAlignedText(rescuedRows),
                        SourceWordCount = baselineWords.Count,
                        StrikeCount = strikes.Count
                    };
                }
            }
            else if (!string.IsNullOrWhiteSpace(popplerPageText))
            {
                var rescuedRows = popplerPageText
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => new List<string> { l })
                    .ToList();
                if (rescuedRows.Count > 0)
                {
                    result = new PageExtractionResult
                    {
                        PageNumber = pageNumber,
                        RouteUsed = "Poppler (NeverFail-TextRescue)",
                        TableRows = rescuedRows,
                        AlignedText = Vector2DGridExtractor.BuildAlignedText(rescuedRows),
                        StrikeCount = strikes.Count
                    };
                }
            }
        }

        result ??= new PageExtractionResult
        {
            PageNumber = pageNumber,
            RouteUsed = "Empty",
            SourceWordCount = baselineWords.Count,
            StrikeCount = strikes.Count
        };

        // Evaluate word conservation against visual PdfPig words + batched Poppler text, then self-audit & auto-repair
        var (covPct, missing) = PopplerBatchAuditor.EvaluateWordConservation(baselineWords, popplerPageText, result.TableRows);
        result.SourceWordCount = Math.Max(result.SourceWordCount, baselineWords.Count);
        result.WordConservationPercent = covPct;
        result.UnmatchedSampleTokens = missing;
        PageQualityAuditor.AuditAndRepair(result, health, options);
        Step($"Step 4 (Self-Audit & Auto-Repair Gate): score={result.QualityScore}/100 | cons={covPct:0.0}% (missing={missing.Count})" +
             (result.AutoRepairsApplied.Count > 0 ? $" | repairs=[{string.Join(", ", result.AutoRepairsApplied)}]" : string.Empty) +
             (result.QualityIssues.Count > 0 ? $" | issues=[{string.Join(", ", result.QualityIssues)}]" : string.Empty) + ".");

        // Stage 3: Smart Selective VLM Escalation (ONLY if local + split PaddleOCR missed content/structure)
        if (options.Profile == ExtractionProfile.SmartBestOf3)
        {
            var target = WordConservationGate.EvaluateEscalation(result, options, isScannedPage: !isDigital, hasLargeImage, health);
            if (target == EscalationTarget.None)
            {
                Step("Step 5 (VLM Escalation Check): PASSED locally -> skipping PaddleOCR-VL-1.8 & Chandra (saves time!).");
            }
            if (target != EscalationTarget.None)
            {
                Step($"Step 5 (VLM Escalation Check): needs {target} (PaddleVL={(vlOnline ? "ONLINE" : "OFFLINE")}, Chandra={(chandraOnline ? "ONLINE" : "OFFLINE")}).");

                PageExtractionResult? escalated = null;
                if (vlOnline && chandraOnline)
                {
                    escalated = await SplitBestOf3RegionExtractor.ExtractFusedAsync(
                        pdfFilePath, pageNumber, options, _paddleVl, _chandra, vlOnline, chandraOnline, ct);
                }
                else if (target == EscalationTarget.PaddleVlTable && vlOnline)
                {
                    escalated = await _paddleVl.ExtractPageAsync(pdfFilePath, pageNumber, options, "Table Recognition:", ct);
                }
                else if (target == EscalationTarget.ChandraComplexLayout && chandraOnline)
                {
                    escalated = await _chandra.ExtractPageAsync(pdfFilePath, pageNumber, options, ct);
                }
                else
                {
                    if (vlOnline) escalated = await _paddleVl.ExtractPageAsync(pdfFilePath, pageNumber, options, "Table Recognition:", ct);
                    else if (chandraOnline) escalated = await _chandra.ExtractPageAsync(pdfFilePath, pageNumber, options, ct);
                }

                if (escalated is { TableRows.Count: > 0 })
                {
                    var (escPct, escMissing) = PopplerBatchAuditor.EvaluateWordConservation(baselineWords, popplerPageText, escalated.TableRows);
                    escalated.SourceWordCount = result.SourceWordCount;
                    escalated.WordConservationPercent = escPct;
                    escalated.UnmatchedSampleTokens = escMissing;
                    PageQualityAuditor.AuditAndRepair(escalated, health, options);
                    if (escalated.QualityScore > result.QualityScore || escPct >= result.WordConservationPercent || result.TableRows.Count == 0)
                    {
                        foreach (var r in AutonomousSelfLearner.LearnFromStageUpgrade(result.TableRows, escalated.TableRows))
                            learnedBag.Add(r);
                        result = escalated;
                        Step($"Step 5b (Escalation Adopted): '{result.RouteUsed}' -> score={result.QualityScore}/100, cons={escPct:0.0}%.");
                    }
                }
            }
        }

        // Stage 4: Re-attach strikes ONLY onto external VLM outputs (which lack ~~strike~~ markup);
        // Local2D and PaddleSplit already detect exact (X,Y) strikes per cell without smearing across rows!
        if (result.RouteUsed.StartsWith("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase) ||
            result.RouteUsed.StartsWith("Chandra", StringComparison.OrdinalIgnoreCase) ||
            result.RouteUsed.StartsWith("BestOf3-Split", StringComparison.OrdinalIgnoreCase))
        {
            StrikeDetector.PreserveStrikethroughsOnExternalRows(result.TableRows, baselineWords);
        }
        result.StrikeCount = Math.Max(result.StrikeCount, strikes.Count);
        CorrectionApplier.ApplyRules(result, rules);

        sw.Stop();
        result.ElapsedMs = sw.ElapsedMilliseconds;
        Step($"Step 6 (Final Cleanup & Output Ready): applied strikes ({result.StrikeCount}) + CorrectionMemory -> {result.TableRows.Count} rows ready in {result.ElapsedMs} ms.");
        result.Diagnostics = steps;
        return result;
    }

    public void Dispose()
    {
        _paddleSplit.Dispose();
    }
}
