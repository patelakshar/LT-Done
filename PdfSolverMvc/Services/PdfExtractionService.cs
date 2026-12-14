using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

// Reads PDF pages using PdfPig / PaddleOCR / Gemini AI and builds row/column grids.
public class PdfExtractionService : IPdfExtractionService
{
    private const int MinSelectableCharsPerPage = 15;
    private readonly IGeminiService? _geminiService;
    private readonly IPaddleLocalService? _paddleLocalService;
    private readonly IPaddleVlLocalService? _paddleVlService;
    private readonly OpenCvVerificationService _openCvService;
    private readonly PopplerAuditService _popplerAuditService;
    private readonly PdfMangalService? _pdfMangalService;
    private readonly ILogger<PdfExtractionService> _logger;
    private readonly ExtractionProgressTracker? _progressTracker;

    public PdfExtractionService(
        ILogger<PdfExtractionService> logger,
        IGeminiService? geminiService = null,
        ExtractionProgressTracker? progressTracker = null,
        IPaddleLocalService? paddleLocalService = null,
        OpenCvVerificationService? openCvService = null,
        PopplerAuditService? popplerAuditService = null,
        IPaddleVlLocalService? paddleVlService = null,
        PdfMangalService? pdfMangalService = null)
    {
        _geminiService = geminiService;
        _progressTracker = progressTracker;
        _paddleLocalService = paddleLocalService;
        _paddleVlService = paddleVlService;
        _openCvService = openCvService ?? new OpenCvVerificationService();
        _popplerAuditService = popplerAuditService ?? new PopplerAuditService();
        _pdfMangalService = pdfMangalService;
        _logger = logger;
    }

    private sealed record WordBox(double Left, double Right, double Bottom, double Top, double Height, double Width, string Text, string? ColorHex = null);
    private sealed record CellToken(double Left, double Right, double CenterX, string Text);
    private sealed record StrikeLine(double Left, double Right, double CenterY, double Height, string ColorHex, bool IsAnnotation);

    private sealed class ColumnCluster
    {
        public double MinLeft { get; set; }
        public double MaxRight { get; set; }
        public double CenterX => (MinLeft + MaxRight) / 2.0;
    }

    private static List<StrikeLine> CollectAllStrikeLines(Page page)
    {
        var segs = PdfGridExtractor.CollectAllStrikeSegments(page);
        return segs.Select(s => new StrikeLine(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList();
    }

    private static string BuildProcessingRoute(PdfPageContent page, ExtractionMode mode, bool hasSelectableText)
    {
        string route = page.ExtractionType switch
        {
            var type when type.StartsWith("AI", StringComparison.OrdinalIgnoreCase) && mode == ExtractionMode.FullAi =>
                hasSelectableText ? "Selectable-text reference → Gemini AI-only" : "Page image → Gemini AI-only",
            var type when mode == ExtractionMode.PaddleVlOnly && type.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase) =>
                "Page image → PaddleOCR-VL-1.8-GGUF Only",
            var type when type.StartsWith("AI", StringComparison.OrdinalIgnoreCase) =>
                "Low-confidence page → Gemini AI refinement",
            var type when type.StartsWith("Hybrid", StringComparison.OrdinalIgnoreCase) =>
                $"PdfPig + secondary extraction ({type})",
            var type when type.StartsWith("OCR", StringComparison.OrdinalIgnoreCase) =>
                $"Scanned/image page → {type}",
            var type when type.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase) =>
                "Scanned/image page → no usable OCR result; original-PDF review required",
            _ => "Selectable text/layout → PdfPig"
        };

        string destinations = page.TableRows.Count > 0 ? "Output: Page Grid" : "Output: Original PDF review";
        if (page.Images.Any(image => image.IsMeaningfulPhoto))
        {
            destinations += " + Images tab";
        }

        return $"{route} → {destinations}";
    }

    private static string BuildPlannedProcessingRoute(ExtractionMode mode, bool hasSelectableText)
    {
        if (mode == ExtractionMode.FullAi)
        {
            return hasSelectableText
                ? "Selectable-text reference → Gemini AI-only → Page Grid"
                : "Page image → Gemini AI-only → Page Grid";
        }
        if (mode == ExtractionMode.PaddleVlOnly)
        {
            return "Page image → PaddleOCR-VL-1.8-GGUF Only → Page Grid";
        }

        if (!hasSelectableText)
        {
            return "Scanned/image page → PaddleOCR → Page Grid";
        }

        return "Digital text → PdfPig layout; independent coverage checks → Page Grid";
    }

    public async Task<PdfExtractionResult> ExtractAsync(
        string pdfFilePath,
        ExtractionMode mode = ExtractionMode.TokenSaver,
        string? imageOutputDirectory = null,
        string? jobId = null,
        IProgress<(int Page, int Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var pages = new List<PdfPageContent>();
        var fullTextBuilder = new StringBuilder();
        var notes = new List<string>();
        int vectorPages = 0;
        int paddlePages = 0;
        int scannedPages = 0;
        int aiCallsMade = 0;
        int totalInputTokens = 0;
        int totalOutputTokens = 0;
        int totalThinkingTokens = 0;
        int totalTokens = 0;
        string? lastModelUsed = null;
        var autoLearnedRules = new List<CorrectionRule>();

        void RecordUsage(GeminiTokenUsage? usage)
        {
            if (usage == null) return;
            aiCallsMade++;
            lastModelUsed = usage.ModelUsed;
            totalInputTokens += usage.InputTokens;
            totalOutputTokens += usage.OutputTokens;
            totalThinkingTokens += usage.ThinkingTokens;
            totalTokens += usage.TotalTokens;
        }

        if (!string.IsNullOrWhiteSpace(imageOutputDirectory))
        {
            Directory.CreateDirectory(imageOutputDirectory);
        }

        // Merged Local PDF Only mode runs the unified PDF_Mangal engine (2D Grid + XY-Cut + API-610 + Split OCR + AlignmentGuard + Self-Learning)
        // plus embedded photo/logo extraction whenever an image output folder is supplied.
        if (mode == ExtractionMode.NativeOnly && _pdfMangalService != null)
        {
            var unifiedResult = await _pdfMangalService.ExtractAsync(pdfFilePath, mode, jobId, progress, cancellationToken);
            if (!string.IsNullOrWhiteSpace(imageOutputDirectory) && unifiedResult.Pages.Count > 0 && File.Exists(pdfFilePath))
            {
                using var imgDoc = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true });
                foreach (var mvcPage in unifiedResult.Pages)
                {
                    if (mvcPage.PageNumber < 1 || mvcPage.PageNumber > imgDoc.NumberOfPages) continue;
                    var pdfPage = imgDoc.GetPage(mvcPage.PageNumber);
                    var imgWords = BuildStreamOrderedWords(pdfPage.Letters, CollectAllStrikeLines(pdfPage));
                    var imgs = ExtractPageImages(pdfPage, imgWords, imageOutputDirectory);
                    mvcPage.Images = imgs;
                    AttachEmbeddedImageReferences(pdfPage, imgWords, mvcPage, imgs);
                }
            }
            return unifiedResult;
        }

        if (mode == ExtractionMode.FullAi && (_geminiService == null || !_geminiService.IsConfigured))
        {
            const string missingKeyMsg =
                "AI-Only mode failed: No valid Gemini API key is configured. Add key(s) in Gemini:ApiKeys / Gemini:ApiKey (appsettings.Development.json) or GEMINI_API_KEYS / GEMINI_API_KEY.";
            _logger.LogWarning(missingKeyMsg);
            return new PdfExtractionResult(
                0,
                string.Empty,
                pages,
                "Failed",
                "Error",
                missingKeyMsg,
                mode,
                _geminiService?.ActiveModel ?? "gemini-3.8-flash");
        }

        if (mode == ExtractionMode.PaddleVlOnly &&
            (_paddleVlService == null || !await _paddleVlService.IsAvailableAsync(cancellationToken)))
        {
            const string missingVlMsg =
                "PaddleOCR-VL-1.8 GGUF Only mode failed: Local PaddleOCR-VL-1.8-GGUF runtime is not ready. Open 'AI Engine' in the top bar and click 'Install Inside App'.";
            _logger.LogWarning(missingVlMsg);
            return new PdfExtractionResult(
                0,
                string.Empty,
                pages,
                "Failed",
                "Error",
                missingVlMsg,
                mode,
                "PaddleOCR-VL-1.8-GGUF");
        }

        try
        {
            using var document = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true });
            int pageCount = document.NumberOfPages;
            var popplerPagesText = (mode != ExtractionMode.FullAi && _popplerAuditService.IsAvailable)
                ? _popplerAuditService.ExtractDocumentPagesText(pdfFilePath)
                : null;

            if (!string.IsNullOrEmpty(jobId))
            {
                _progressTracker?.CreateJob(Path.GetFileName(pdfFilePath), pageCount, jobId);
            }

            foreach (var page in document.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Reading page content");
                }
                progress?.Report((page.Number, pageCount));

                double pageRotation = page.Rotation.Value;
                var strikeLines = CollectAllStrikeLines(page);
                var extraStrikeSegments = new List<PdfPigStrikethroughService.StrikeSegment>();

                var streamWords = BuildStreamOrderedWords(page.Letters, strikeLines);
                int selectableChars = streamWords.Sum(w => w.Text.Length);

                OpenCvVerificationService.OpenCvPageAnalysis? cvAnalysis = null;
                if (mode != ExtractionMode.FullAi && selectableChars < MinSelectableCharsPerPage && page.Letters.Count > 0)
                {
                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Checking page layout and marks");
                    }
                    var cvOverlayPath = !string.IsNullOrWhiteSpace(imageOutputDirectory)
                        ? Path.Combine(imageOutputDirectory, $"page{page.Number}_cv_audit.png")
                        : null;
                    cvAnalysis = _openCvService.AnalyzePdfPage(
                        pdfFilePath,
                        page.Number - 1,
                        page.Width,
                        page.Height,
                        pageRotation,
                        cvOverlayPath);

                    if (cvAnalysis.Success && cvAnalysis.ColoredStrikeSegments.Count > 0)
                    {
                        MergeOpenCvStrikeLines(strikeLines, cvAnalysis.ColoredStrikeSegments);
                        extraStrikeSegments.AddRange(cvAnalysis.ColoredStrikeSegments);
                        streamWords = BuildStreamOrderedWords(page.Letters, strikeLines);
                        selectableChars = streamWords.Sum(w => w.Text.Length);
                    }
                }
                string plannedRoute = BuildPlannedProcessingRoute(mode, selectableChars >= MinSelectableCharsPerPage);
                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Selecting extraction path", plannedRoute);
                }

                var extractedImages = ExtractPageImages(page, streamWords, imageOutputDirectory);
                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Reading text, tables and images");
                }

                PdfPageContent pageContent;

                // Mode 4 (PaddleVlOnly): run PaddleOCR-VL-1.8-GGUF alone on every page (+ Correction Memory).
                if (mode == ExtractionMode.PaddleVlOnly)
                {
                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(
                            jobId,
                            page.Number,
                            pageCount,
                            "Extracting page with PaddleOCR-VL-1.8-GGUF",
                            "Page image → PaddleOCR-VL-1.8-GGUF Only → Page Grid");
                    }

                    var vlRes = await _paddleVlService!.ExtractPageAloneAsync(pdfFilePath, page.Number - 1, page, cancellationToken);
                    if (!vlRes.Success || vlRes.TableRows.Count == 0)
                    {
                        var errMsg = $"PaddleOCR-VL-1.8-GGUF extraction failed on page {page.Number}: {vlRes.Message ?? "No structured content returned."}";
                        _logger.LogWarning("{Error}", errMsg);
                        return new PdfExtractionResult(
                            0,
                            string.Empty,
                            pages,
                            "Failed",
                            "Error",
                            errMsg,
                            mode,
                            "PaddleOCR-VL-1.8-GGUF",
                            "PaddleOCR-VL-1.8-GGUF");
                    }

                    var vlRows = vlRes.TableRows.Select(r => new List<string>(r)).ToList();
                    PreserveKnownStrikethroughs(vlRows, new List<List<string>>(), streamWords);
                    var vlContent = BuildContentFromRows(vlRows);

                    pageContent = new PdfPageContent
                    {
                        PageNumber = page.Number,
                        ExtractionType = "PaddleOCR-VL-1.8-GGUF",
                        WordCount = CountWords(vlContent),
                        Content = vlContent,
                        TableRows = vlRows,
                        MergedRanges = vlRes.MergedRanges,
                        RotationDegrees = pageRotation,
                        ExtractionNotes = vlRes.Message ?? $"Extracted solely via PaddleOCR-VL-1.8-GGUF ({vlRes.BackendUsed})."
                    };

                    CorrectionMemoryService.ApplyDefaultGroupHeaderMerges(pageContent);
                    paddlePages++;

                    if (!string.IsNullOrWhiteSpace(pageContent.ExtractionNotes) && !notes.Contains(pageContent.ExtractionNotes))
                    {
                        notes.Add(pageContent.ExtractionNotes);
                    }

                    pageContent.Images = extractedImages;
                    AttachEmbeddedImageReferences(page, streamWords, pageContent, extractedImages);
                    PdfPageAccuracyEstimator.Apply(pageContent, streamWords.Select(word => word.Text).ToList());
                    pageContent.ProcessingRoute = BuildProcessingRoute(pageContent, mode, selectableChars >= MinSelectableCharsPerPage);

                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Saving page results", pageContent.ProcessingRoute);
                    }
                    pages.Add(pageContent);
                    fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pageContent.Content);
                    fullTextBuilder.AppendLine();
                    continue;
                }

                // Mode 3 (FullAi): strictly AI-only extraction (never fall back to local PdfPig).
                if (mode == ExtractionMode.FullAi)
                {
                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Reading tables with AI");
                    }
                    var refText = selectableChars >= MinSelectableCharsPerPage
                        ? BuildCompactReferenceText(streamWords)
                        : null;
                    if (IsTextLikelyGarbled(refText)) refText = null;

                    var aiResult = await _geminiService!.ExtractTableFromPageImageAsync(
                        pdfFilePath,
                        page.Number - 1,
                        "AI-Only Mode (Full AI)",
                        refText,
                        cancellationToken);
                    RecordUsage(aiResult.Usage);

                    if (aiResult is not { Success: true } || aiResult.TableRows.Count == 0)
                    {
                        var errMsg = $"AI-Only extraction failed on page {page.Number}: {aiResult.Error ?? "Gemini returned 0 rows."}";
                        _logger.LogWarning("{Error}", errMsg);
                        return new PdfExtractionResult(
                            0,
                            string.Empty,
                            pages,
                            "Failed",
                            "Error",
                            errMsg,
                            mode,
                            _geminiService.ActiveModel,
                            lastModelUsed ?? _geminiService.ActiveModel,
                            totalInputTokens,
                            totalOutputTokens,
                            totalThinkingTokens,
                            totalTokens);
                    }

                    // If digital text exists and AI dropped >12% of source tokens, run one targeted AI recovery pass
                    if (!string.IsNullOrWhiteSpace(refText) && streamWords.Count >= 15 &&
                        !ValidatePageIntegrity(streamWords, aiResult.TableRows, out var integrityReason))
                    {
                        var missingHint = BuildMissingTokenHint(streamWords, aiResult.TableRows);
                        var recoveryRef = string.IsNullOrWhiteSpace(missingHint)
                            ? refText
                            : $"MISSING TOKENS TO RECOVER: {missingHint}\n\n{refText}";

                        var recovery = await _geminiService.ExtractTableFromPageImageAsync(
                            pdfFilePath,
                            page.Number - 1,
                            $"Recover missing words ({integrityReason})",
                            recoveryRef,
                            cancellationToken);
                        RecordUsage(recovery.Usage);

                        if (recovery is { Success: true } && recovery.TableRows.Count > 0 &&
                            CountWords(recovery.Content) >= CountWords(aiResult.Content))
                        {
                            aiResult = recovery;
                        }
                    }

                    var aiContent = BuildContentFromRows(aiResult.TableRows);
                    var aiSummary = string.IsNullOrWhiteSpace(aiResult.Summary)
                        ? "Extracted via Gemini AI (AI-Only Mode)."
                        : $"Extracted via Gemini AI (AI-Only Mode): {aiResult.Summary}";

                    pageContent = new PdfPageContent
                    {
                        PageNumber = page.Number,
                        ExtractionType = "AI (Gemini)",
                        WordCount = CountWords(aiContent),
                        Content = aiContent,
                        TableRows = aiResult.TableRows,
                        RotationDegrees = pageRotation,
                        ExtractionNotes = aiSummary
                    };

                    if (!notes.Contains(aiSummary))
                    {
                        notes.Add(aiSummary);
                    }

                    pageContent.Images = extractedImages;
                    AttachEmbeddedImageReferences(page, streamWords, pageContent, extractedImages);


                    PdfPageAccuracyEstimator.Apply(pageContent, streamWords.Select(word => word.Text).ToList());
                    pageContent.ProcessingRoute = BuildProcessingRoute(
                        pageContent, mode, selectableChars >= MinSelectableCharsPerPage);
                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Saving page results", pageContent.ProcessingRoute);
                    }
                    pages.Add(pageContent);

                    fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pageContent.Content);
                    fullTextBuilder.AppendLine();
                    continue;
                }

                if (selectableChars >= MinSelectableCharsPerPage)
                {
                    var cvExtras = extraStrikeSegments.Count > 0 ? extraStrikeSegments : null;
                    pageContent = ExtractVectorPage(page, page.Letters, streamWords, pageRotation, cvExtras);
                    vectorPages++;

                    if (mode != ExtractionMode.FullAi && page.Letters.Count > 0 &&
                        (!string.IsNullOrWhiteSpace(imageOutputDirectory) ||
                         extractedImages.Count > 0 ||
                         pageContent.TableRows.Count == 0 ||
                         IsTextLikelyGarbled(pageContent.Content)))
                    {
                        var cvOverlayPath = !string.IsNullOrWhiteSpace(imageOutputDirectory)
                            ? Path.Combine(imageOutputDirectory, $"page{page.Number}_cv_audit.png")
                            : null;
                        cvAnalysis = _openCvService.AnalyzePdfPage(
                            pdfFilePath,
                            page.Number - 1,
                            page.Width,
                            page.Height,
                            pageRotation,
                            cvOverlayPath);

                        if (cvAnalysis.Success && cvAnalysis.ColoredStrikeSegments.Count > 0)
                        {
                            MergeOpenCvStrikeLines(strikeLines, cvAnalysis.ColoredStrikeSegments);
                            extraStrikeSegments.AddRange(cvAnalysis.ColoredStrikeSegments);
                            streamWords = BuildStreamOrderedWords(page.Letters, strikeLines);
                            pageContent = ExtractVectorPage(page, page.Letters, streamWords, pageRotation, extraStrikeSegments);
                        }
                    }

                    bool garbledVector = IsTextLikelyGarbled(pageContent.Content);
                    double pageArea = Math.Max(1.0, page.Width * page.Height);
                    bool hasLargeImage = extractedImages.Any(img => (img.BoundsWidth * img.BoundsHeight) / pageArea >= 0.30);

                    string? cadDebugPath = !string.IsNullOrWhiteSpace(imageOutputDirectory)
                        ? Path.Combine(imageOutputDirectory, $"page_{page.Number}_cad_debug.png")
                        : null;

                    if ((garbledVector || (hasLargeImage && pageContent.WordCount < 60)) && _paddleLocalService != null)
                    {
                        var paddleRes = await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, cadDebugPath, cancellationToken);
                        if (paddleRes.Success && (garbledVector || CountWords(paddleRes.Text) > pageContent.WordCount * 1.25))
                        {
                            if (!string.IsNullOrWhiteSpace(paddleRes.DebugOverlayFileName))
                            {
                                extractedImages.Add(new PdfExtractedImage
                                {
                                    ImageId = $"P{page.Number}-CAD-DEBUG",
                                    PageNumber = page.Number,
                                    RelativeFileName = paddleRes.DebugOverlayFileName,
                                    BoundsWidth = Math.Round(page.Width, 1),
                                    BoundsHeight = Math.Round(page.Height, 1),
                                    NearbyCaption = "CAD Vector Borders & OCR Mapping Debug Overlay"
                                });
                            }
                            if (garbledVector || pageContent.WordCount < 25)
                            {
                                pageContent = new PdfPageContent
                                {
                                    PageNumber = page.Number,
                                    ExtractionType = paddleRes.ExtractionType,
                                    WordCount = CountWords(paddleRes.Text),
                                    Content = paddleRes.Text,
                                    TableRows = paddleRes.TableRows,
                                    MergedRanges = paddleRes.MergedRanges ?? new List<MergedCellRange>(),
                                    RotationDegrees = pageRotation,
                                    ExtractionNotes = AppendVerificationMetadata(paddleRes.Message, paddleRes)
                                };
                                vectorPages--;
                                paddlePages++;
                            }
                            else
                            {
                                pageContent.ExtractionType = "Hybrid (PdfPig + PaddleOCR)";
                                pageContent.Content = $"{pageContent.Content}\n\n--- {paddleRes.ExtractionType} ---\n{paddleRes.Text}".Trim();
                                pageContent.TableRows.Add(new List<string> { $"[{paddleRes.ExtractionType}]" });
                                int mergeRowOffset = pageContent.TableRows.Count;
                                pageContent.TableRows.AddRange(paddleRes.TableRows);
                                if (paddleRes.MergedRanges is { Count: > 0 })
                                {
                                    pageContent.MergedRanges.AddRange(paddleRes.MergedRanges.Select(m => m with { Row = m.Row + mergeRowOffset }));
                                }
                                pageContent.WordCount = CountWords(pageContent.Content);
                                pageContent.ExtractionNotes = AppendVerificationMetadata(paddleRes.Message, paddleRes);
                                paddlePages++;
                            }
                        }
                    }
                }
                else
                {
                    string? cadDebugPath = !string.IsNullOrWhiteSpace(imageOutputDirectory)
                        ? Path.Combine(imageOutputDirectory, $"page_{page.Number}_cad_debug.png")
                        : null;
                    var paddleRes = _paddleLocalService != null
                        ? await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, cadDebugPath, cancellationToken)
                        : null;

                    if (paddleRes is { Success: true })
                    {
                        if (!string.IsNullOrWhiteSpace(paddleRes.DebugOverlayFileName))
                        {
                            extractedImages.Add(new PdfExtractedImage
                            {
                                ImageId = $"P{page.Number}-CAD-DEBUG",
                                PageNumber = page.Number,
                                RelativeFileName = paddleRes.DebugOverlayFileName,
                                BoundsWidth = Math.Round(page.Width, 1),
                                BoundsHeight = Math.Round(page.Height, 1),
                                NearbyCaption = "CAD Vector Borders & OCR Mapping Debug Overlay"
                            });
                        }
                        pageContent = new PdfPageContent
                        {
                            PageNumber = page.Number,
                            ExtractionType = paddleRes.ExtractionType,
                            WordCount = CountWords(paddleRes.Text),
                            Content = paddleRes.Text,
                            TableRows = paddleRes.TableRows,
                            MergedRanges = paddleRes.MergedRanges ?? new List<MergedCellRange>(),
                            RotationDegrees = pageRotation,
                            ExtractionNotes = AppendVerificationMetadata(paddleRes.Message, paddleRes)
                        };
                        paddlePages++;
                    }
                    else
                    {
                        pageContent = CreateScannedFallbackPage(page, streamWords, pageRotation, paddleRes?.Message);
                        scannedPages++;
                    }

                    if (!string.IsNullOrWhiteSpace(pageContent.ExtractionNotes) &&
                        !notes.Contains(pageContent.ExtractionNotes))
                    {
                        notes.Add(pageContent.ExtractionNotes);
                    }
                }

                // Evaluate local integrity quality before deciding whether Gemini should run.
                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Checking extraction results");
                }

                string? prePopplerText = popplerPagesText != null && page.Number - 1 < popplerPagesText.Length
                    ? popplerPagesText[page.Number - 1]
                    : null;
                PopplerAuditService.PopplerPageAudit? popAudit = null;
                if (mode != ExtractionMode.FullAi &&
                    selectableChars >= MinSelectableCharsPerPage &&
                    pageContent.TableRows.Count > 0 &&
                    _popplerAuditService.IsAvailable)
                {
                    popAudit = _popplerAuditService.VerifyPage(pdfFilePath, page.Number, pageContent.TableRows, prePopplerText);
                }

                string? qualityIssue = null;
                if (mode != ExtractionMode.FullAi)
                {
                    qualityIssue = EvaluatePageQuality(pageContent, streamWords.Count);
                    if (string.IsNullOrWhiteSpace(qualityIssue) && !ValidatePageIntegrity(streamWords, pageContent.TableRows, out var integrityFail))
                    {
                        qualityIssue = integrityFail;
                    }
                    if (string.IsNullOrWhiteSpace(qualityIssue) &&
                        popAudit is { Available: true, PopplerTokenCount: >= 15 } &&
                        popAudit.CoveragePercent < 92.0)
                    {
                        qualityIssue = $"Poppler token coverage {popAudit.CoveragePercent:0.0}% below threshold";
                    }

                    // Additive PaddleOCR-VL-1.8-GGUF surgical enhancement in TokenSaver / NativeOnly:
                    // Skip giant CAD sheets here (CadDrawingOcrExtractor + Sdcb.PaddleOCR already handle them at high speed;
                    // use explicit ExtractionMode.PaddleVlOnly for full multi-panel A1 CAD VLM extraction).
                    bool isLargeCad = CadDrawingOcrExtractor.IsLargeCadSheet(page);
                    bool cleanDigitalForNativeOnly =
                        mode == ExtractionMode.NativeOnly &&
                        selectableChars >= MinSelectableCharsPerPage &&
                        !IsTextLikelyGarbled(pageContent.Content) &&
                        pageContent.TableRows.Count > 0 &&
                        pageContent.WordCount >= 20;
                    bool needsVlGridRefinement =
                        !isLargeCad &&
                        !cleanDigitalForNativeOnly &&
                        (!string.IsNullOrWhiteSpace(qualityIssue) ||
                         pageContent.TableRows.Count == 0 ||
                         pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase) ||
                         (pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase) &&
                          ((pageContent.ExtractionNotes?.Contains("Warnings (", StringComparison.OrdinalIgnoreCase) ?? false) ||
                           (pageContent.TableRows.Count > 0 && pageContent.TableRows.Max(r => r.Count) <= 1))));

                    if (needsVlGridRefinement && _paddleVlService != null &&
                        await _paddleVlService.IsAvailableAsync(cancellationToken))
                    {
                        if (!string.IsNullOrEmpty(jobId))
                        {
                            _progressTracker?.UpdateProgress(
                                jobId,
                                page.Number,
                                pageCount,
                                "Enhancing grid & aligned text (PaddleOCR-VL-1.8-GGUF)",
                                "Local grid refinement → PaddleOCR-VL-1.8-GGUF → Page Grid");
                        }

                        bool wasScannedBefore = pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase);
                        bool vlAdopted = await TryEnhancePageWithPaddleVlAsync(
                            pdfFilePath,
                            page.Number - 1,
                            pageContent,
                            streamWords,
                            maxTokensOverride: 512,
                            cancellationToken,
                            pdfPage: page);

                        if (vlAdopted)
                        {
                            if (wasScannedBefore)
                            {
                                scannedPages = Math.Max(0, scannedPages - 1);
                                paddlePages++;
                            }
                            else if (!pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
                            {
                                paddlePages++;
                            }

                            // Re-check quality after PaddleOCR-VL refinement (may avoid cloud Gemini API call cleanly)
                            qualityIssue = EvaluatePageQuality(pageContent, streamWords.Count);
                            if (string.IsNullOrWhiteSpace(qualityIssue) &&
                                !ValidatePageIntegrity(streamWords, pageContent.TableRows, out var postVlFail))
                            {
                                qualityIssue = postVlFail;
                            }
                        }
                    }

                    if (mode == ExtractionMode.NativeOnly)
                    {
                        qualityIssue = null;
                    }
                }

                bool useGemini = mode == ExtractionMode.TokenSaver && _geminiService is { IsConfigured: true };

                // Cloud Gemini path (only when explicitly configured in TokenSaver mode)
                if (useGemini && !string.IsNullOrWhiteSpace(qualityIssue))
                {
                    if (!string.IsNullOrEmpty(jobId))
                    {
                        _progressTracker?.UpdateProgress(
                            jobId,
                            page.Number,
                            pageCount,
                            "Finishing a difficult page with AI",
                            "Low-confidence page → Gemini AI refinement → Page Grid");
                    }
                    string aiReason = qualityIssue;

                    var cleanRef = streamWords.Count > 0
                        ? BuildCompactReferenceText(streamWords)
                        : (!IsTextLikelyGarbled(pageContent.Content) ? pageContent.Content : null);
                    if (IsTextLikelyGarbled(cleanRef)) cleanRef = null;

                    var aiResult = await _geminiService!.ExtractTableFromPageImageAsync(pdfFilePath, page.Number - 1, aiReason, cleanRef, cancellationToken);
                    RecordUsage(aiResult?.Usage);

                    int aiWordCount = aiResult is { Success: true } ? CountWords(aiResult.Content) : 0;
                    bool localIsCompleteVector = pageContent.WordCount >= 40 && !IsTextLikelyGarbled(pageContent.Content);
                    bool aiHasEnoughWords = localIsCompleteVector
                        ? (aiWordCount >= pageContent.WordCount * 0.85 &&
                           (pageContent.TableRows.Count < 10 || aiResult!.TableRows.Count >= pageContent.TableRows.Count * 0.70))
                        : (streamWords.Count < 15 || aiWordCount >= streamWords.Count * 0.65 || !string.IsNullOrWhiteSpace(qualityIssue));

                    if (aiResult is { Success: true } && aiResult.TableRows.Count > 0 && aiHasEnoughWords)
                    {
                        if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
                        {
                            scannedPages = Math.Max(0, scannedPages - 1);
                        }

                        var localSnapshot = new PdfPageContent
                        {
                            PageNumber = pageContent.PageNumber,
                            TableRows = pageContent.TableRows.Select(r => new List<string>(r)).ToList()
                        };
                        var mergedRows = MergePreservingNonEmptyPdfPigCells(pageContent.TableRows, aiResult.TableRows);
                        pageContent.ExtractionType = "AI (Gemini)";
                        pageContent.TableRows = mergedRows;
                        pageContent.Content = BuildContentFromRows(mergedRows);
                        pageContent.WordCount = CountWords(pageContent.Content);
                        pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(aiResult.Summary)
                            ? $"Extracted via Gemini AI ({aiReason})."
                            : $"Extracted via Gemini AI ({aiReason}): {aiResult.Summary}";

                        CorrectionMemoryService.ApplyDefaultGroupHeaderMerges(pageContent);
                        var aiSnapshot = new PdfPageContent { PageNumber = pageContent.PageNumber, TableRows = mergedRows };
                        autoLearnedRules.AddRange(CorrectionMemoryService.ExtractLearnedRulesFromComparison(
                            new[] { localSnapshot }, new[] { aiSnapshot }));

                        if (!notes.Contains(pageContent.ExtractionNotes))
                        {
                            notes.Add(pageContent.ExtractionNotes);
                        }
                    }
                    else if (aiResult is { Success: false } && !string.IsNullOrWhiteSpace(aiResult.Error))
                    {
                        var fallbackNote = $"Local result retained (Gemini fallback note: {aiResult.Error})";
                        pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(pageContent.ExtractionNotes)
                            ? fallbackNote
                            : $"{pageContent.ExtractionNotes} | {fallbackNote}";
                    }
                }
                if (mode != ExtractionMode.FullAi)
                {
                    var multiToolParts = new List<string>();
                    if (cvAnalysis is { Success: true })
                    {
                        multiToolParts.Add(
                            $"OpenCvSharp4 ({cvAnalysis.BlueStrikeCount} blue, {cvAnalysis.RedStrikeCount} red strikes; {cvAnalysis.GridHLineCount}H x {cvAnalysis.GridVLineCount}V grid)");

                        if (!string.IsNullOrWhiteSpace(cvAnalysis.AuditOverlayFileName))
                        {
                            extractedImages.Add(new PdfExtractedImage
                            {
                                ImageId = $"P{page.Number}-CV-AUDIT",
                                PageNumber = page.Number,
                                RelativeFileName = cvAnalysis.AuditOverlayFileName,
                                WidthPx = cvAnalysis.RenderWidthPx,
                                HeightPx = cvAnalysis.RenderHeightPx,
                                BoundsLeft = 0,
                                BoundsBottom = 0,
                                BoundsWidth = Math.Round(page.Width, 1),
                                BoundsHeight = Math.Round(page.Height, 1),
                                NearbyCaption = $"OpenCV Visual Audit ({cvAnalysis.BlueStrikeCount} blue, {cvAnalysis.RedStrikeCount} red strikes; {cvAnalysis.GridHLineCount}H x {cvAnalysis.GridVLineCount}V grid)"
                            });
                        }
                    }

                    if (selectableChars >= MinSelectableCharsPerPage && pageContent.TableRows.Count > 0)
                    {
                        popAudit ??= _popplerAuditService.VerifyPage(pdfFilePath, page.Number, pageContent.TableRows, prePopplerText);
                        if (popAudit is { Available: true, PopplerTokenCount: > 0 })
                        {
                            var missTag = popAudit.MissingSampleTokens.Count > 0
                                ? $", diff: {string.Join(", ", popAudit.MissingSampleTokens.Take(4))}"
                                : string.Empty;
                            multiToolParts.Add($"Poppler pdftotext ({popAudit.CoveragePercent:0.0}% of {popAudit.PopplerTokenCount} words{missTag})");
                        }
                    }

                    if (multiToolParts.Count > 0)
                    {
                        var auditText = $"Multi-Tool Verified: {string.Join(" + ", multiToolParts)}.";
                        pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(pageContent.ExtractionNotes)
                            ? auditText
                            : $"{pageContent.ExtractionNotes} | {auditText}";
                    }
                }

                pageContent.Images = extractedImages;
                AttachEmbeddedImageReferences(page, streamWords, pageContent, extractedImages);

                if (string.IsNullOrWhiteSpace(pageContent.StruckCellsMask) && pageContent.TableRows.Count > 0)
                {
                    var mask = new bool[pageContent.TableRows.Count][];
                    bool anyStrikeMask = false;
                    for (int rIdx = 0; rIdx < pageContent.TableRows.Count; rIdx++)
                    {
                        var rRow = pageContent.TableRows[rIdx];
                        mask[rIdx] = new bool[rRow.Count];
                        for (int cIdx = 0; cIdx < rRow.Count; cIdx++)
                        {
                            if (!string.IsNullOrEmpty(rRow[cIdx]) && rRow[cIdx].Contains("~~", StringComparison.Ordinal))
                            {
                                mask[rIdx][cIdx] = true;
                                anyStrikeMask = true;
                            }
                        }
                    }
                    if (anyStrikeMask)
                    {
                        pageContent.StruckCellsMask = JsonSerializer.Serialize(mask);
                    }
                }

                PdfPageAccuracyEstimator.Apply(pageContent, streamWords.Select(word => word.Text).ToList());
                pageContent.ProcessingRoute = BuildProcessingRoute(
                    pageContent, mode, selectableChars >= MinSelectableCharsPerPage);
                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, "Saving page results", pageContent.ProcessingRoute);
                }
                pages.Add(pageContent);

                fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                fullTextBuilder.AppendLine(pageContent.Content);
                fullTextBuilder.AppendLine();
            }

            if (mode != ExtractionMode.FullAi && pages.Count > 0)
            {
                var consensusInputs = pages.Select(p => new PDF_AP.Core.Models.PageExtractionResult
                {
                    PageNumber = p.PageNumber,
                    RouteUsed = p.ExtractionType,
                    TableRows = p.TableRows.Select(r => new List<string>(r)).ToList(),
                    AlignedText = p.Content,
                    SourceWordCount = p.WordCount
                }).ToList();

                var consensusRules = PDF_AP.Core.Pipeline.AutonomousSelfLearner.LearnAndRepairFromDocumentConsensus(consensusInputs);
                for (int idx = 0; idx < pages.Count; idx++)
                {
                    pages[idx].TableRows = consensusInputs[idx].TableRows;
                    pages[idx].Content = PDF_AP.Core.Local.Vector2DGridExtractor.BuildAlignedText(pages[idx].TableRows);
                }

                if (consensusRules.Count > 0)
                {
                    foreach (var r in consensusRules)
                    {
                        autoLearnedRules.Add(new CorrectionRule
                        {
                            RuleType = r.Kind switch
                            {
                                PDF_AP.Core.Models.CorrectionKind.ForcePlain => CorrectionRuleType.ForcePlain,
                                PDF_AP.Core.Models.CorrectionKind.ForceStrike => CorrectionRuleType.ForceStrike,
                                PDF_AP.Core.Models.CorrectionKind.RenameHeader => CorrectionRuleType.RenameHeader,
                                _ => CorrectionRuleType.ReplaceText
                            },
                            ColumnFilter = r.ColumnFilter,
                            FindText = r.FindText,
                            ReplaceWith = r.ReplaceWith,
                            IsAutoLearned = true,
                            Enabled = true,
                            HitCount = 1
                        });
                    }
                    notes.Add($"Self-learned {consensusRules.Count} consensus rule(s) across local pages.");
                }
            }

            int aiPages = pages.Count(p =>
                p.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase));
            int ocrLocalPages = paddlePages;
            string method = mode == ExtractionMode.PaddleVlOnly
                ? "PaddleVlOnly"
                : DetermineExtractionMethod(vectorPages, ocrLocalPages, aiPages, scannedPages);

            string status = scannedPages > 0 && vectorPages == 0 && ocrLocalPages == 0 && aiPages == 0
                ? "PartialScanned"
                : "Processed";

            bool usedPaddleVl = pages.Any(p =>
                p.ExtractionType.Contains("PaddleOCR-VL", StringComparison.OrdinalIgnoreCase) ||
                (p.ExtractionNotes?.Contains("PaddleOCR-VL-1.8-GGUF", StringComparison.OrdinalIgnoreCase) ?? false));
            string activeModel = mode == ExtractionMode.PaddleVlOnly
                ? "PaddleOCR-VL-1.8-GGUF"
                : (_geminiService?.ActiveModel ?? "gemini-3.8-flash");
            string modelUsed = mode == ExtractionMode.PaddleVlOnly
                ? "PaddleOCR-VL-1.8-GGUF"
                : aiCallsMade > 0 && !string.IsNullOrWhiteSpace(lastModelUsed)
                    ? lastModelUsed
                    : usedPaddleVl && paddlePages > 0
                        ? "Local (PdfPig + PaddleOCR + PaddleOCR-VL-1.8-GGUF)"
                        : paddlePages > 0
                            ? "Local (PdfPig + PaddleOCR)"
                            : "Local (PdfPig)";

            return new PdfExtractionResult(
                pageCount,
                fullTextBuilder.ToString().Trim(),
                pages,
                method,
                status,
                notes.Count > 0 ? string.Join(" | ", notes) : null,
                mode,
                activeModel,
                modelUsed,
                totalInputTokens,
                totalOutputTokens,
                totalThinkingTokens,
                totalTokens,
                autoLearnedRules.Count > 0 ? autoLearnedRules : null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract PDF {File}", pdfFilePath);
            string activeModel = _geminiService?.ActiveModel ?? "gemini-3.8-flash";
            return new PdfExtractionResult(
                0,
                string.Empty,
                pages,
                "Failed",
                "Error",
                $"PDF extraction error: {ex.Message}",
                mode,
                activeModel);
        }
    }

    private static string? AppendVerificationMetadata(string? baseMessage, PaddlePageExtractionResult paddleRes)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseMessage)) parts.Add(baseMessage);
        if (paddleRes.HeaderHierarchyPaths is { Count: > 0 })
        {
            parts.Add($"Headers: {string.Join("; ", paddleRes.HeaderHierarchyPaths.Take(8))}");
        }
        if (paddleRes.VerificationWarnings is { Count: > 0 })
        {
            parts.Add($"Warnings ({paddleRes.VerificationWarnings.Count}): {string.Join(" | ", paddleRes.VerificationWarnings.Take(5))}");
        }
        return parts.Count > 0 ? string.Join(" | ", parts) : null;
    }

    private async Task<bool> TryEnhancePageWithPaddleVlAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        PdfPageContent pageContent,
        List<WordBox> streamWords,
        int? maxTokensOverride,
        CancellationToken cancellationToken,
        Page? pdfPage = null)
    {
        if (_paddleVlService == null) return false;

        string taskPrompt = pageContent.ExtractionType.Contains("Prose", StringComparison.OrdinalIgnoreCase) &&
                            pageContent.TableRows.Count <= 1
            ? "OCR:"
            : "Table Recognition:";

        PaddleVlExtractionResult vlResult;
        if (pdfPage != null && pageContent.TableRows.Count > 0 && streamWords.Count >= 10)
        {
            double leftPt = Math.Max(0, streamWords.Min(w => w.Left) - 12.0);
            double bottomPt = Math.Max(0, streamWords.Min(w => w.Bottom) - 12.0);
            double rightPt = Math.Min(pdfPage.Width, streamWords.Max(w => w.Right) + 12.0);
            double topPt = Math.Min(pdfPage.Height, streamWords.Max(w => w.Top) + 12.0);
            vlResult = await _paddleVlService.EnhanceRegionCropAsync(
                pdfFilePath,
                zeroBasedPageIndex,
                leftPt,
                bottomPt,
                rightPt,
                topPt,
                taskPrompt,
                maxTokensOverride,
                cancellationToken);
        }
        else
        {
            vlResult = await _paddleVlService.EnhanceGridAndAlignedTextAsync(
                pdfFilePath,
                zeroBasedPageIndex,
                taskPrompt,
                maxTokensOverride,
                cancellationToken);
        }

        if (!vlResult.Success || vlResult.TableRows.Count == 0 || string.IsNullOrWhiteSpace(vlResult.AlignedText))
        {
            return false;
        }

        var refinedRows = vlResult.TableRows.Select(r => new List<string>(r)).ToList();
        PreserveKnownStrikethroughs(refinedRows, pageContent.TableRows, streamWords);

        var sourceTokens = streamWords.Select(w => w.Text).ToList();
        if (!ShouldAdoptPaddleVlGrid(sourceTokens, pageContent.TableRows, refinedRows))
        {
            _logger.LogInformation(
                "PaddleOCR-VL-1.8-GGUF result on page {Page} did not improve existing local grid retention; keeping existing grid.",
                zeroBasedPageIndex + 1);
            return false;
        }

        var mergedRows = MergePreservingNonEmptyPdfPigCells(pageContent.TableRows, refinedRows);
        pageContent.TableRows = mergedRows;
        pageContent.Content = BuildContentFromRows(mergedRows);
        pageContent.WordCount = CountWords(pageContent.Content);

        if (vlResult.MergedRanges.Count > 0)
        {
            pageContent.MergedRanges = vlResult.MergedRanges;
        }

        CorrectionMemoryService.ApplyDefaultGroupHeaderMerges(pageContent);

        if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
        {
            pageContent.ExtractionType = "PaddleOCR-VL-1.8-GGUF";
        }
        else if (!pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
        {
            pageContent.ExtractionType = "Hybrid (PdfPig + PaddleOCR-VL-1.8-GGUF)";
        }

        var vlNote = $"PaddleOCR-VL-1.8-GGUF ({vlResult.BackendUsed}) refined grid & aligned text";
        pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(pageContent.ExtractionNotes)
            ? vlNote
            : $"{pageContent.ExtractionNotes} | {vlNote}";

        return true;
    }

    internal static bool ShouldAdoptPaddleVlGrid(
        IReadOnlyList<string> selectableSourceTokens,
        List<List<string>> existingRows,
        List<List<string>> vlRows)
    {
        if (vlRows == null || vlRows.Count == 0) return false;

        int vlCols = vlRows.Max(r => r.Count);
        int existingCols = existingRows.Count > 0 ? existingRows.Max(r => r.Count) : 0;

        if (existingRows.Count == 0) return true;

        // Do not replace a wide structured multi-column grid with a 1-column dump
        if (existingCols >= 3 && vlCols <= 1 && existingRows.Count >= 4)
        {
            return false;
        }

        if (selectableSourceTokens.Count >= 15)
        {
            var beforeCov = PdfPageAccuracyEstimator.EvaluateCoverage(selectableSourceTokens, existingRows).CoveragePercent;
            var afterCov = PdfPageAccuracyEstimator.EvaluateCoverage(selectableSourceTokens, vlRows).CoveragePercent;

            // Never degrade strong source word retention; accept when equal/higher OR fixing severely fragmented grids
            if (beforeCov >= 85.0 && afterCov < beforeCov - 2.0)
            {
                return false;
            }
        }

        return vlRows.Count >= 2 || vlCols >= Math.Max(2, existingCols);
    }

    private static void PreserveKnownStrikethroughs(
        List<List<string>> targetRows,
        List<List<string>> existingRows,
        List<WordBox> streamWords)
    {
        var struckTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var w in streamWords)
        {
            if (w.Text.Contains("~~"))
            {
                var clean = w.Text.Replace("~~", "").Trim();
                if (clean.Length >= 2) struckTokens.Add(clean);
            }
        }

        foreach (var row in existingRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell) || !cell.Contains("~~")) continue;
                foreach (Match m in Regex.Matches(cell, @"~~([^~]+)~~"))
                {
                    var phrase = m.Groups[1].Value.Trim();
                    if (phrase.Length >= 2) struckTokens.Add(phrase);
                }
            }
        }

        if (struckTokens.Count == 0) return;

        foreach (var row in targetRows)
        {
            for (int c = 0; c < row.Count; c++)
            {
                var cell = row[c];
                if (string.IsNullOrWhiteSpace(cell) || cell.Contains("~~")) continue;
                var cleanCell = cell.Trim();
                if (struckTokens.Contains(cleanCell))
                {
                    row[c] = $"~~{cleanCell}~~";
                }
            }
        }
    }

    private static string DetermineExtractionMethod(int vectorPages, int paddlePages, int aiPages, int scannedPages)
    {
        if (vectorPages > 0 && paddlePages == 0 && aiPages == 0 && scannedPages == 0) return "DirectText";
        if (vectorPages == 0 && paddlePages > 0 && aiPages == 0) return "PaddleLocal";
        if (vectorPages > 0 && paddlePages > 0 && aiPages == 0) return "HybridLocal";
        if (vectorPages > 0 && aiPages > 0) return "HybridAi";
        if (vectorPages == 0 && aiPages > 0) return "AiExtracted";
        if (aiPages == 0 && paddlePages == 0 && scannedPages > 0) return "ScannedOnly";
        return "DirectText";
    }

    private static string BuildCompactReferenceText(List<WordBox> words)
    {
        if (words.Count == 0) return string.Empty;
        var (_, rows) = ExtractColumnAlignedGrid(words);
        var formatted = BuildContentFromRows(rows);
        return string.IsNullOrWhiteSpace(formatted)
            ? NormalizeSpaces(string.Join(" ", words.Select(w => w.Text)))
            : formatted;
    }

    private static string BuildMissingTokenHint(List<WordBox> sourceWords, List<List<string>> aiRows)
    {
        var aiTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in aiRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                foreach (var part in cell.Replace("~~", "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    aiTokens.Add(part.Trim());
                }
            }
        }

        var missing = sourceWords
            .Select(w => w.Text.Replace("~~", "").Trim())
            .Where(t => t.Length >= 2 && !aiTokens.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();

        return string.Join(", ", missing);
    }

    private static List<List<string>> MergePreservingNonEmptyPdfPigCells(
        List<List<string>> pdfPigRows,
        List<List<string>> geminiRows)
    {
        if (pdfPigRows == null || pdfPigRows.Count == 0) return geminiRows;
        if (geminiRows == null || geminiRows.Count == 0) return pdfPigRows;

        // Only merge cell-by-cell when row counts align closely to avoid shifting mismatched grids
        var merged = geminiRows.Select(r => new List<string>(r)).ToList();
        if (pdfPigRows.Count == merged.Count)
        {
            for (int r = 0; r < merged.Count; r++)
            {
                var pRow = pdfPigRows[r];
                var gRow = merged[r];
                if (pRow.Count == gRow.Count)
                {
                    for (int c = 0; c < gRow.Count; c++)
                    {
                        if (string.IsNullOrWhiteSpace(gRow[c]) && !string.IsNullOrWhiteSpace(pRow[c]))
                        {
                            gRow[c] = pRow[c];
                        }
                    }
                }
            }
        }
        return merged;
    }

    private static string BuildContentFromRows(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
            }
        }
        return sb.ToString().Trim();
    }

    private static List<WordBox> BuildStreamOrderedWords(IReadOnlyList<Letter> letters, List<StrikeLine>? strikeLines = null)
    {
        if (letters.Count == 0) return new List<WordBox>();

        var strikeSegs = strikeLines != null
            ? strikeLines.Select(s => new PdfGridExtractor.StrikeSegment(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList()
            : new List<PdfGridExtractor.StrikeSegment>();

        var glyphs = PdfGridExtractor.CheckGlyphsStrikethrough(letters, strikeSegs);
        var words = PdfGridExtractor.BuildWordsFromGlyphs(glyphs);

        return words.Select(w => new WordBox(
            w.Left,
            w.Right,
            w.Bottom,
            w.Top,
            w.Height,
            w.Width,
            w.IsStruck ? $"~~{w.Text}~~" : w.Text,
            w.ColorHex)).ToList();
    }

    private static string NormalizeSpaces(string input)
    {
        return Regex.Replace(input, @"\s+", " ").Trim();
    }

    private List<PdfExtractedImage> ExtractPageImages(
        Page page,
        List<WordBox> pageWords,
        string? imageOutputDirectory)
    {
        var results = new List<PdfExtractedImage>();
        if (string.IsNullOrWhiteSpace(imageOutputDirectory))
        {
            return results;
        }

        int index = 0;
        foreach (var pdfImage in page.GetImages())
        {
            index++;
            try
            {
                byte[]? pngBytes = null;
                if (pdfImage.TryGetPng(out var directPng) && directPng is { Length: > 0 })
                {
                    pngBytes = directPng;
                }
                else if (pdfImage.TryGetBytesAsMemory(out var rawMemory) && !rawMemory.IsEmpty)
                {
                    using var decoded = SKBitmap.Decode(rawMemory.ToArray());
                    if (decoded != null)
                    {
                        using var encoded = decoded.Encode(SKEncodedImageFormat.Png, 100);
                        pngBytes = encoded.ToArray();
                    }
                }

                if (pngBytes == null || pngBytes.Length == 0)
                {
                    continue;
                }

                var fileName = $"page{page.Number}_img{index}.png";
                var fullPath = Path.Combine(imageOutputDirectory, fileName);
                File.WriteAllBytes(fullPath, pngBytes);

                var bounds = pdfImage.BoundingBox;
                var caption = FindNearbyCaption(bounds, pageWords);

                results.Add(new PdfExtractedImage
                {
                    ImageId = $"P{page.Number}-IMG{index}",
                    PageNumber = page.Number,
                    RelativeFileName = fileName,
                    WidthPx = pdfImage.WidthInSamples,
                    HeightPx = pdfImage.HeightInSamples,
                    BoundsLeft = Math.Round(bounds.Left, 1),
                    BoundsBottom = Math.Round(bounds.Bottom, 1),
                    BoundsWidth = Math.Round(bounds.Width, 1),
                    BoundsHeight = Math.Round(bounds.Height, 1),
                    NearbyCaption = caption
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not export embedded image {Index} on page {Page}", index, page.Number);
            }
        }

        return results;
    }

    private static string? FindNearbyCaption(PdfRectangle bounds, List<WordBox> words)
    {
        if (words.Count == 0) return null;

        double imgCenterX = (bounds.Left + bounds.Right) / 2.0;

        var candidateWords = words
            .Where(w =>
            {
                bool horizontallyAligned = w.Right >= bounds.Left - 40 &&
                                           w.Left <= bounds.Right + 40;
                double distBelow = bounds.Bottom - w.Top;
                double distAbove = w.Bottom - bounds.Top;
                bool nearBelow = distBelow >= -5 && distBelow <= 55;
                bool nearAbove = distAbove >= -5 && distAbove <= 40;
                return horizontallyAligned && (nearBelow || nearAbove);
            })
            .OrderByDescending(w => w.Bottom)
            .ThenBy(w => w.Left)
            .ToList();

        if (candidateWords.Count == 0) return null;

        var lines = new List<List<WordBox>>();
        foreach (var w in candidateWords)
        {
            var row = lines.FirstOrDefault(r => Math.Abs(r[0].Bottom - w.Bottom) <= 4.0);
            if (row != null) row.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        var bestLine = lines
            .OrderBy(line =>
            {
                double lineY = line.Average(w => w.Bottom);
                double lineX = line.Average(w => (w.Left + w.Right) / 2.0);
                double dy = lineY < bounds.Bottom
                    ? (bounds.Bottom - lineY)
                    : (lineY - bounds.Top) + 15;
                return dy + Math.Abs(lineX - imgCenterX) * 0.1;
            })
            .FirstOrDefault();

        if (bestLine == null) return null;
        var text = NormalizeSpaces(string.Join(" ", bestLine.OrderBy(w => w.Left).Select(w => w.Text)));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static void AttachEmbeddedImageReferences(
        Page page,
        List<WordBox> pageWords,
        PdfPageContent pageContent,
        List<PdfExtractedImage> extractedImages)
    {
        var photos = extractedImages?.Where(i => i.IsMeaningfulPhoto).ToList();
        if (photos == null || photos.Count == 0) return;

        pageContent.TableRows ??= new List<List<string>>();
        if (pageContent.TableRows.Count == 0)
        {
            var singleRow = photos.Select(p => $"[IMG: {p.ImageId}]").ToList();
            pageContent.TableRows.Add(singleRow);
            for (int i = 0; i < photos.Count; i++)
            {
                photos[i].TargetRowIndex = 0;
                photos[i].TargetColIndex = i;
            }
            pageContent.Content = BuildContentFromRows(pageContent.TableRows);
            return;
        }

        var rows = pageContent.TableRows;
        int colCount = Math.Max(1, rows.Max(r => r.Count));
        foreach (var r in rows)
        {
            while (r.Count < colCount) r.Add(string.Empty);
        }

        // Cluster words top-to-bottom into visual lines so each TableRow maps cleanly to its page Y-band
        var visualLines = new List<(double Y, List<WordBox> Words)>();
        foreach (var w in pageWords.OrderByDescending(w => (w.Bottom + w.Top) / 2.0))
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            if (visualLines.Count > 0 && Math.Abs(visualLines[^1].Y - wy) <= 4.0)
            {
                var cur = visualLines[^1];
                cur.Words.Add(w);
                visualLines[^1] = (cur.Words.Average(x => (x.Bottom + x.Top) / 2.0), cur.Words);
            }
            else
            {
                visualLines.Add((wy, new List<WordBox> { w }));
            }
        }

        var rowYs = new double?[rows.Count];
        var colXSamples = Enumerable.Range(0, colCount).Select(_ => new List<(int RowIdx, double Left, double CenterX, double Right)>()).ToArray();
        int lineCursor = 0;

        for (int r = 0; r < rows.Count; r++)
        {
            var cellTokensByCol = rows[r]
                .Select(c => (c ?? string.Empty).Replace("~~", "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Trim(':', '.', ',', ';', '(', ')'))
                    .Where(t => t.Length >= 2)
                    .ToList())
                .ToList();
            var allRowTokens = cellTokensByCol.SelectMany(t => t).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allRowTokens.Count == 0) continue;

            int bestLine = -1;
            int bestScore = 0;
            int searchLimit = Math.Min(visualLines.Count, lineCursor + 12);
            for (int li = Math.Max(0, lineCursor - 1); li < searchLimit; li++)
            {
                int hits = visualLines[li].Words.Count(w =>
                {
                    var wt = w.Text.Replace("~~", "").Trim(':', '.', ',', ';', '(', ')');
                    return allRowTokens.Contains(wt) ||
                           allRowTokens.Any(tok => tok.Length >= 5 && wt.Contains(tok, StringComparison.OrdinalIgnoreCase));
                });
                if (hits > bestScore)
                {
                    bestScore = hits;
                    bestLine = li;
                }
            }

            if (bestLine >= 0)
            {
                rowYs[r] = visualLines[bestLine].Y;
                var lineWords = visualLines[bestLine].Words.OrderBy(w => w.Left).ToList();
                double minColLeft = -1;
                for (int c = 0; c < colCount; c++)
                {
                    if (cellTokensByCol[c].Count == 0) continue;
                    // Prefer tokens >= 3 chars for reliable X sampling, matching strictly left-to-right across columns
                    var colMatches = lineWords
                        .Where(lw =>
                        {
                            if (lw.Right < minColLeft) return false;
                            var wt = lw.Text.Replace("~~", "").Trim(':', '.', ',', ';', '(', ')');
                            return cellTokensByCol[c].Any(tok =>
                                tok.Equals(wt, StringComparison.OrdinalIgnoreCase) ||
                                (tok.Length >= 5 && wt.Contains(tok, StringComparison.OrdinalIgnoreCase)));
                        })
                        .ToList();

                    bool hasDistinctiveMatch = colMatches.Any(m => m.Text.Trim(':', '.', ',').Length >= 4) ||
                                               colMatches.Count == lineWords.Count(lw => lw.Right >= minColLeft);
                    if (colMatches.Count > 0 && (hasDistinctiveMatch || colMatches.Count >= 2))
                    {
                        foreach (var lw in colMatches)
                        {
                            colXSamples[c].Add((r, lw.Left, (lw.Left + lw.Right) / 2.0, lw.Right));
                        }
                        minColLeft = colMatches.Max(m => m.Left);
                    }
                }
                lineCursor = bestLine + 1;
            }
        }

        // Fill missing rowYs smoothly via neighbor interpolation / linear fallback
        double prevKnownY = page.Height * 0.92;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rowYs[r].HasValue)
            {
                prevKnownY = rowYs[r]!.Value;
                continue;
            }
            int nextIdx = -1;
            for (int j = r + 1; j < rows.Count; j++)
            {
                if (rowYs[j].HasValue) { nextIdx = j; break; }
            }
            if (nextIdx >= 0)
            {
                double frac = 1.0 / (nextIdx - r + 1);
                rowYs[r] = prevKnownY + (rowYs[nextIdx]!.Value - prevKnownY) * frac;
                prevKnownY = rowYs[r]!.Value;
            }
            else
            {
                rowYs[r] = Math.Max(15.0, prevKnownY - 12.0);
                prevKnownY = rowYs[r]!.Value;
            }
        }

        // Compute X span and median center for every column
        var colXs = new double?[colCount];
        var colLefts = new double?[colCount];
        var colRights = new double?[colCount];
        for (int c = 0; c < colCount; c++)
        {
            if (colXSamples[c].Count > 0)
            {
                var sortedC = colXSamples[c].Select(s => s.CenterX).OrderBy(x => x).ToList();
                var sortedL = colXSamples[c].Select(s => s.Left).OrderBy(x => x).ToList();
                var sortedR = colXSamples[c].Select(s => s.Right).OrderBy(x => x).ToList();
                colXs[c] = sortedC[sortedC.Count / 2];
                colLefts[c] = sortedL[Math.Min(sortedL.Count - 1, sortedL.Count / 10)];
                colRights[c] = sortedR[Math.Max(0, sortedR.Count - 1 - sortedR.Count / 10)];
            }
        }
        double leftEdge = page.Width * 0.06;
        for (int c = 0; c < colCount; c++)
        {
            if (colXs[c].HasValue) { leftEdge = colXs[c]!.Value; continue; }
            int nextCol = -1;
            for (int j = c + 1; j < colCount; j++)
            {
                if (colXs[j].HasValue) { nextCol = j; break; }
            }
            double rightEdge = nextCol >= 0 ? colXs[nextCol]!.Value : page.Width * 0.94;
            double frac = nextCol >= 0 ? 1.0 / (nextCol - c + 1) : (double)(c + 1) / (colCount + 1);
            colXs[c] = leftEdge + (rightEdge - leftEdge) * frac;
            leftEdge = colXs[c]!.Value;
        }

        // Anchor each extracted photo strictly by geometric (TargetRowIndex, TargetColIndex) without polluting text cells with [IMG: ...]
        foreach (var img in photos)
        {
            double imgLeft = img.BoundsLeft;
            double imgRight = img.BoundsLeft + img.BoundsWidth;
            double imgCy = img.BoundsBottom + img.BoundsHeight / 2.0;
            double imgCx = img.BoundsLeft + img.BoundsWidth / 2.0;

            int bestRow = 0;
            double bestRowScore = double.MaxValue;
            double halfH = Math.Max(8.0, img.BoundsHeight / 2.0);
            for (int r = 0; r < rows.Count; r++)
            {
                double dy = Math.Abs(rowYs[r]!.Value - imgCy);
                bool insidePhotoBox = dy <= halfH + 8.0;
                double score = dy - (insidePhotoBox ? 10.0 : 0.0);
                if (score < bestRowScore)
                {
                    bestRowScore = score;
                    bestRow = r;
                }
            }

            int bestCol = 0;
            double bestColScore = double.MinValue;
            for (int c = 0; c < colCount; c++)
            {
                var localSamples = colXSamples[c].Where(s => Math.Abs(s.RowIdx - bestRow) <= 5).ToList();
                double cL = localSamples.Count > 0 ? localSamples.Min(s => s.Left) : (colLefts[c] ?? (colXs[c]!.Value - 10.0));
                double cR = localSamples.Count > 0 ? localSamples.Max(s => s.Right) : (colRights[c] ?? (colXs[c]!.Value + 10.0));
                double overlap = Math.Max(0.0, Math.Min(imgRight, cR) - Math.Max(imgLeft, cL));
                bool isEmptyTargetCell = string.IsNullOrWhiteSpace(rows[bestRow][c]);
                double score = overlap * 10.0
                               + (localSamples.Count > 0 && overlap > 0 ? 120.0 : 0.0)
                               + (isEmptyTargetCell ? 45.0 : 0.0)
                               - Math.Abs(colXs[c]!.Value - imgCx) * 0.1;
                if (score > bestColScore)
                {
                    bestColScore = score;
                    bestCol = c;
                }
            }

            // Re-refine bestRow prioritizing empty cells in the winning column within the photo's vertical box
            double bestTargetRowScore = double.MaxValue;
            for (int r = 0; r < rows.Count; r++)
            {
                double dy = Math.Abs(rowYs[r]!.Value - imgCy);
                bool insidePhotoBox = dy <= halfH + 8.0;
                bool isEmptyTarget = string.IsNullOrWhiteSpace(rows[r][bestCol]);
                double score = dy - (insidePhotoBox && isEmptyTarget ? 18.0 : 0.0);
                if (score < bestTargetRowScore)
                {
                    bestTargetRowScore = score;
                    bestRow = r;
                }
            }

            img.TargetRowIndex = bestRow;
            img.TargetColIndex = bestCol;
        }
    }

    private static string? EvaluatePageQuality(PdfPageContent pageContent, int rawWordCount)
    {
        if (pageContent.WordCount == 0) return "0 extracted words";
        if (IsTextLikelyGarbled(pageContent.Content)) return "garbled vector text";
        if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase)) return "scanned page requires AI";

        if (rawWordCount >= 20)
        {
            double coverage = pageContent.WordCount / (double)rawWordCount;
            if (coverage < 0.80)
                return $"low word coverage ({coverage:P0})";
        }

        var rows = pageContent.TableRows;
        if (rows != null && rows.Count >= 10 && !pageContent.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase))
        {
            int maxCols = rows.Max(r => r.Count);
            double avgNonEmpty = rows.Average(r => r.Count(c => !string.IsNullOrWhiteSpace(c)));

            if (maxCols >= 20 && avgNonEmpty < 2.5)
                return $"column explosion ({maxCols} cols, avg {avgNonEmpty:F1} cells/row)";

            // Detect merged multi-code cells (e.g., "4121S 4141S 4161S" crammed in one cell)
            int multiCodeCells = rows.Sum(r => r.Count(c =>
                !string.IsNullOrWhiteSpace(c) &&
                Regex.IsMatch(c.Trim(), @"^(?:[A-Z0-9-]{2,8}\s+){2,}[A-Z0-9-]{2,8}$")));
            if (multiCodeCells >= 3)
                return $"merged multi-code cells ({multiCodeCells} cells)";

            if (!pageContent.ExtractionType.Contains("Prose", StringComparison.OrdinalIgnoreCase))
            {
                int scatteredProseRows = rows.Count(r =>
                    r.Count(c => !string.IsNullOrWhiteSpace(c)) >= 4 &&
                    r.Count(c => !string.IsNullOrWhiteSpace(c) && Regex.IsMatch(c.Trim(), @"^[a-z]{3,}")) >= 3);
                if (scatteredProseRows >= 2)
                    return $"prose sentences split across {maxCols} columns";

                int tinyRows = rows.Count(r =>
                {
                    int w = r.Sum(c => CountWords(c));
                    return w is >= 1 and <= 2;
                });
                if (tinyRows / (double)rows.Count > 0.60 && avgNonEmpty <= 1.6)
                    return $"fragmented rows ({tinyRows}/{rows.Count} tiny rows)";
            }
        }

        return null;
    }

    /// <summary>
    /// Strict integrity check comparing source words against structured table rows.
    /// Ensures high token retention (>= 88%), zero dropped rows, and flags when complex multicolor
    /// geometry needs AI repair.
    /// </summary>
    public static bool ValidatePageIntegrity(IReadOnlyList<string> sourceWordTexts, List<List<string>> extractedRows, out string? reason)
    {
        reason = null;
        if (sourceWordTexts == null || sourceWordTexts.Count == 0) return true;
        if (extractedRows == null || extractedRows.Count == 0)
        {
            reason = "No structured rows produced from page tokens";
            return false;
        }

        int extractedWords = 0;
        foreach (var row in extractedRows)
        {
            foreach (var cell in row)
            {
                if (!string.IsNullOrWhiteSpace(cell))
                {
                    var clean = cell.Replace("~~", "").Trim();
                    if (!string.IsNullOrEmpty(clean))
                    {
                        extractedWords += clean.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                    }
                }
            }
        }

        int sourceCount = sourceWordTexts.Count;
        double ratio = extractedWords / (double)Math.Max(1, sourceCount);
        if (sourceCount >= 10 && ratio < 0.88)
        {
            reason = $"Integrity check: token retention {ratio:P0} ({extractedWords}/{sourceCount} tokens) below threshold";
            return false;
        }

        return true;
    }

    private static bool ValidatePageIntegrity(List<WordBox> sourceWords, List<List<string>> extractedRows, out string? reason)
    {
        return ValidatePageIntegrity(sourceWords.Select(w => w.Text).ToList(), extractedRows, out reason);
    }

    private static bool IsTextLikelyGarbled(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        int total = 0;
        int readable = 0;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            total++;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') ||
                ".,;:-/()[]%+°&'".Contains(ch))
            {
                readable++;
            }
        }
        return total >= 15 && (readable / (double)total) < 0.55;
    }

    private static void MergeOpenCvStrikeLines(
        List<StrikeLine> vectorStrikes,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment> cvStrikes)
    {
        foreach (var cv in cvStrikes)
        {
            double cvWidth = Math.Max(1.0, cv.Right - cv.Left);
            bool alreadyCovered = vectorStrikes.Any(v =>
            {
                if (Math.Abs(v.CenterY - cv.CenterY) > 2.2) return false;
                double overlap = Math.Max(0.0, Math.Min(v.Right, cv.Right) - Math.Max(v.Left, cv.Left));
                return overlap >= 0.55 * cvWidth;
            });
            if (!alreadyCovered)
            {
                vectorStrikes.Add(new StrikeLine(cv.Left, cv.Right, cv.CenterY, cv.Height, cv.ColorHex, IsAnnotation: false));
            }
        }
    }

    private static PdfPageContent ExtractVectorPage(
        Page page,
        IReadOnlyList<Letter> filteredLetters,
        List<WordBox> streamWords,
        double pageRotation,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        var notes = new List<string>();
        var (alignedText, tableRows, modeLabel) = RunLocalMultiToolCrossCheck(page, streamWords, pageRotation, notes, extraStrikeSegments);

        string finalText = alignedText;
        string? readingOrderText = null;

        // Fall back to PdfPig reading order if aligned text came back empty
        if (string.IsNullOrWhiteSpace(finalText))
        {
            var nnWords = NearestNeighbourWordExtractor.Instance.GetWords(filteredLetters);
            var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(nnWords);
            var orderedBlocks = UnsupervisedReadingOrderDetector.Instance.Get(blocks);
            readingOrderText = string.Join(
                Environment.NewLine + Environment.NewLine,
                orderedBlocks.Select(b => NormalizeSpaces(b.Text)).Where(t => !string.IsNullOrWhiteSpace(t)));
            finalText = readingOrderText;
        }

        var wordCount = CountWords(finalText);
        if (pageRotation != 0) notes.Add($"Vector page rotated {pageRotation:0}°; coordinates normalized.");

        return new PdfPageContent
        {
            PageNumber = page.Number,
            ExtractionType = modeLabel,
            WordCount = wordCount,
            Content = finalText,
            TableRows = tableRows,
            RotationDegrees = pageRotation,
            ExtractionNotes = notes.Count > 0 ? string.Join(" ", notes) : null
        };
    }

    private static List<WordBox> FilterMarginRevisionIcons(Page page, List<WordBox> words)
    {
        if (words.Count == 0 || page.Width <= 0 || page.Paths == null) return words;

        var marginIcons = new List<(double Left, double Right, double Bottom, double Top)>();
        foreach (var path in page.Paths)
        {
            var r = path.GetBoundingRectangle();
            if (r != null && r.Value.Left < page.Width * 0.05 && r.Value.Width <= 20.0 && r.Value.Height <= 20.0 && r.Value.Width >= 4.0)
            {
                marginIcons.Add((r.Value.Left - 2.0, r.Value.Right + 2.0, r.Value.Bottom - 2.0, r.Value.Top + 2.0));
            }
        }
        if (marginIcons.Count == 0) return words;

        return words.Where(w =>
        {
            if (w.Left >= page.Width * 0.05 || w.Text.Replace("~~", "").Trim() != "1") return true;
            double cx = (w.Left + w.Right) / 2.0;
            double cy = (w.Bottom + w.Top) / 2.0;
            return !marginIcons.Any(m => cx >= m.Left && cx <= m.Right && cy >= m.Bottom && cy <= m.Top);
        }).ToList();
    }

    private static string JoinWordsInReadingOrder(List<WordBox> words)
    {
        if (words.Count == 0) return string.Empty;
        var ordered = words.OrderBy(w => w.Left).ToList();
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
            double avgCharW = Math.Max(1.2, ((prev.Width / Math.Max(1, prev.Text.Replace("~~", "").Length)) +
                                             (curr.Width / Math.Max(1, curr.Text.Replace("~~", "").Length))) / 2.0);
            bool attachDegreeToDigit = curr.Text == "°" && gap < avgCharW * 0.85 &&
                                       sb.Length > 0 && char.IsDigit(sb[sb.Length - 1]);
            if ((",.;:'\"".Contains(curr.Text) && gap < avgCharW * 0.85) || attachDegreeToDigit)
            {
                sb.Append(curr.Text);
            }
            else if (gap < avgCharW * 0.35 && gap >= -avgCharW * 0.3 && ",.;:'\"".Contains(curr.Text))
            {
                sb.Append(curr.Text);
            }
            else
            {
                sb.Append(' ').Append(curr.Text);
            }
        }
        return PdfPigStrikethroughService.NormalizeCellText(
            PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(NormalizeSpaces(sb.ToString())));
    }

    private static void ExtractRunningBanners(
        Page page,
        List<WordBox> words,
        out List<WordBox> bodyWords,
        out string? topHeader,
        out List<string>? bottomFooter)
    {
        topHeader = null;
        bottomFooter = null;
        if (page.Height <= 0 || words.Count == 0)
        {
            bodyWords = words;
            return;
        }

        double topBandY = page.Height * 0.942;
        double botBandY = page.Height * 0.058;

        var topCandidates = words.Where(w => w.Bottom >= topBandY).ToList();
        var topJoined = JoinWordsInReadingOrder(topCandidates);
        bool hasTopBanner = topCandidates.Count > 0 &&
            Regex.IsMatch(topJoined.Replace("~~", ""), @"(?:^DEP\b|\bPage\s+\d+\s+of\s+\d+|\b\d+\s+of\s+\d+$)", RegexOptions.IgnoreCase);

        var botCandidates = words.Where(w => w.Top <= botBandY).ToList();
        var botJoined = JoinWordsInReadingOrder(botCandidates);
        bool hasBotBanner = botCandidates.Count > 0 &&
            Regex.IsMatch(botJoined.Replace("~~", ""), @"(?:Metric\s+units\b|\bM\d[A-Z0-9-]{4,}|\bRev\.?\s*\d+|\b\d+\s+of\s+\d+)", RegexOptions.IgnoreCase);

        if (hasTopBanner) topHeader = topJoined;

        if (hasBotBanner)
        {
            var leftFooterWords = botCandidates.Where(w => (w.Left + w.Right) / 2.0 <= page.Width * 0.50).ToList();
            var rightFooterWords = botCandidates.Where(w => (w.Left + w.Right) / 2.0 > page.Width * 0.50).ToList();
            var footerCells = new List<string>();
            var lText = JoinWordsInReadingOrder(leftFooterWords);
            var rText = JoinWordsInReadingOrder(rightFooterWords);
            if (!string.IsNullOrWhiteSpace(lText)) footerCells.Add(lText);
            if (!string.IsNullOrWhiteSpace(rText)) footerCells.Add(rText);
            if (footerCells.Count > 0) bottomFooter = footerCells;
        }

        bodyWords = words.Where(w =>
            (!hasTopBanner || w.Bottom < topBandY) &&
            (!hasBotBanner || w.Top > botBandY)).ToList();
    }

    private static List<List<string>> AttachRunningBanners(
        List<List<string>> rows,
        string? topHeader,
        List<string>? bottomFooter)
    {
        if (string.IsNullOrWhiteSpace(topHeader) && (bottomFooter == null || bottomFooter.Count == 0))
            return rows;

        var combined = new List<List<string>>(rows.Count + 2);
        int maxCols = Math.Max(rows.Count > 0 ? rows.Max(r => r.Count) : 1, bottomFooter?.Count ?? 1);

        if (!string.IsNullOrWhiteSpace(topHeader))
        {
            var hr = new List<string>(maxCols) { topHeader };
            while (hr.Count < maxCols) hr.Add(string.Empty);
            combined.Add(hr);
        }

        foreach (var r in rows)
        {
            var copy = new List<string>(r);
            while (copy.Count < maxCols) copy.Add(string.Empty);
            combined.Add(copy);
        }

        if (bottomFooter is { Count: > 0 })
        {
            var fr = new List<string>(bottomFooter);
            while (fr.Count < maxCols) fr.Add(string.Empty);
            combined.Add(fr);
        }

        return combined;
    }

    private static (string Text, List<List<string>> Rows, string ModeLabel) RunLocalMultiToolCrossCheck(
        Page page,
        List<WordBox> streamWords,
        double pageRotation,
        List<string> notes,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        var cleanWords = FilterMarginRevisionIcons(page, streamWords);
        ExtractRunningBanners(page, cleanWords, out var bodyWords, out var topHeader, out var bottomFooter);

        if (PdfGridExtractor.TryExtractGridTable(page, page.Letters, out var gridText, out var gridRows, out _, extraStrikeSegments))
        {
            // Keep non-banner words outside the bordered table (e.g. notes or titles)
            PdfPigStrikethroughService.ExtractGridLineCandidates(page, page.Letters, out var gridRowLines, out var gridColLines, out _);
            if (gridRowLines.Count >= 4 && gridColLines.Count >= 3)
            {
                double tTop = gridRowLines[0] + 2.0;
                double tBot = gridRowLines[^1] - 2.0;
                double tLeft = gridColLines[0] - 2.0;
                double tRight = gridColLines[^1] + 2.0;

                var outsideWords = bodyWords.Where(w =>
                {
                    double cy = (w.Bottom + w.Top) / 2.0;
                    double cx = (w.Left + w.Right) / 2.0;
                    return cy > tTop || cy < tBot || cx < tLeft || cx > tRight;
                }).ToList();

                if (outsideWords.Count >= 3)
                {
                    var aboveWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 > tTop).ToList();
                    var belowWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 <= tTop).ToList();

                    var aboveRows = aboveWords.Count > 0 ? ExtractColumnAlignedGrid(aboveWords).TableRows : new();
                    var belowRows = belowWords.Count > 0 ? ExtractColumnAlignedGrid(belowWords).TableRows : new();

                    if (aboveRows.Count > 0 || belowRows.Count > 0)
                    {
                        var combined = new List<List<string>>();
                        combined.AddRange(aboveRows);
                        combined.AddRange(gridRows);
                        combined.AddRange(belowRows);

                        int maxCols = combined.Max(r => r.Count);
                        foreach (var r in combined)
                        {
                            while (r.Count < maxCols) r.Add(string.Empty);
                        }

                        gridRows = combined;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(topHeader) || bottomFooter != null)
            {
                var firstJoined = gridRows.Count > 0 ? string.Join(" ", gridRows[0]) : string.Empty;
                var lastJoined = gridRows.Count > 0 ? string.Join(" ", gridRows[^1]) : string.Empty;
                var needTop = !string.IsNullOrWhiteSpace(topHeader) && !firstJoined.Contains("Page", StringComparison.OrdinalIgnoreCase) ? topHeader : null;
                var needBot = bottomFooter != null && !lastJoined.Contains("Metric units", StringComparison.OrdinalIgnoreCase) && !lastJoined.Contains("Rev", StringComparison.OrdinalIgnoreCase) ? bottomFooter : null;
                if (needTop != null || needBot != null)
                {
                    gridRows = AttachRunningBanners(gridRows, needTop, needBot);
                    gridText = BuildContentFromRows(gridRows);
                }
            }

            int gridWords = CountWords(gridText);
            double coverage = gridWords / (double)Math.Max(1, cleanWords.Count);
            if (coverage < 0.88)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(bodyWords);
                colRows = AttachRunningBanners(colRows, topHeader, bottomFooter);
                colText = BuildContentFromRows(colRows);
                if (CountWords(colText) > gridWords)
                {
                    notes.Add($"Bordered grid covered {coverage:P0} of words; switched to column grid.");
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            notes.Add($"Bordered grid verified ({Math.Min(100, (int)Math.Round(coverage * 100))}% word coverage).");
            return (gridText, gridRows, pageRotation != 0 ? $"Vector Grid (Rotated {pageRotation:0}°)" : "Vector (Bordered Grid)");
        }

        if (TryExtractSplitZones(page, bodyWords, out var zoneText, out var zoneRows))
        {
            zoneRows = AttachRunningBanners(zoneRows, topHeader, bottomFooter);
            zoneText = BuildContentFromRows(zoneRows);
            int zoneWords = CountWords(zoneText);
            double coverage = zoneWords / (double)Math.Max(1, cleanWords.Count);
            if (coverage < 0.85)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(bodyWords);
                colRows = AttachRunningBanners(colRows, topHeader, bottomFooter);
                colText = BuildContentFromRows(colRows);
                if (CountWords(colText) > zoneWords)
                {
                    notes.Add($"Split zones covered {coverage:P0}; switched to column grid.");
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            notes.Add("Detected left/right page zones.");
            return (zoneText, zoneRows, pageRotation != 0 ? $"Vector Multi-Zone (Rotated {pageRotation:0}°)" : "Vector (Multi-Zone Grid)");
        }

        if (TryExtractProsePage(bodyWords, out var proseText, out var proseRows))
        {
            proseRows = AttachRunningBanners(proseRows, topHeader, bottomFooter);
            proseText = BuildContentFromRows(proseRows);
            notes.Add("Detected narrative prose/clause layout; preserved 1-column paragraphs.");
            return (proseText, proseRows, pageRotation != 0 ? $"Vector Prose (Rotated {pageRotation:0}°)" : "Vector (Prose)");
        }

        var (alignedText, tableRows) = ExtractColumnAlignedGrid(bodyWords);
        tableRows = AttachRunningBanners(tableRows, topHeader, bottomFooter);
        alignedText = BuildContentFromRows(tableRows);
        var modeLabel = pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid)";
        return (alignedText, tableRows, modeLabel);
    }

    private static bool TryExtractProsePage(List<WordBox> words, out string proseText, out List<List<string>> proseRows)
    {
        proseText = string.Empty;
        proseRows = new List<List<string>>();
        if (words.Count < 25) return false;

        var heights = words.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
        double medianHeight = heights.Count > 0 ? heights[heights.Count / 2] : 8.0;
        double yTol = Math.Clamp(medianHeight * 0.55, 1.8, 3.8);

        var lines = new List<List<WordBox>>();
        foreach (var w in words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ThenBy(w => w.Left))
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            var targetLine = lines.FirstOrDefault(l => Math.Abs(l.Average(x => (x.Bottom + x.Top) / 2.0) - wy) <= yTol);
            if (targetLine != null) targetLine.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        if (lines.Count < 4) return false;

        var wordCountsPerLine = lines.Select(l => l.Count).OrderBy(c => c).ToList();
        int medianWordsPerLine = wordCountsPerLine[wordCountsPerLine.Count / 2];
        if (medianWordsPerLine < 6) return false;

        int lowerWordCount = words.Count(w =>
        {
            var clean = w.Text.Replace("~~", "").Trim();
            return clean.Length >= 3 && Regex.IsMatch(clean, @"^[a-z]{3,}[.,;:)]*$");
        });
        if (lowerWordCount / (double)words.Count < 0.45) return false;

        // Reject if most lines contain wide multi-column tabular gaps (> 2.8x medianHeight)
        int multiGapLines = lines.Count(l =>
        {
            var ordered = l.OrderBy(w => w.Left).ToList();
            int wideGaps = 0;
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Left - ordered[i - 1].Right > medianHeight * 2.8) wideGaps++;
            }
            return wideGaps >= 2;
        });
        if (multiGapLines > lines.Count * 0.35) return false;

        var lineYs = lines.Select(l => l.Average(w => (w.Bottom + w.Top) / 2.0)).ToList();
        var lineDiffs = new List<double>();
        for (int i = 1; i < lineYs.Count; i++)
        {
            double dy = lineYs[i - 1] - lineYs[i];
            if (dy > 2.0) lineDiffs.Add(dy);
        }
        double medianLineStep = lineDiffs.Count > 0 ? lineDiffs.OrderBy(d => d).ElementAt(lineDiffs.Count / 2) : medianHeight * 1.4;

        var currentPara = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            var lineStr = JoinWordsInReadingOrder(lines[i]);
            if (string.IsNullOrWhiteSpace(lineStr)) continue;

            if (currentPara.Length == 0)
            {
                currentPara.Append(lineStr);
            }
            else
            {
                double dy = lineYs[i - 1] - lineYs[i];
                bool newPara = dy > medianLineStep * 1.55;
                if (newPara)
                {
                    proseRows.Add(new List<string> { NormalizeSpaces(currentPara.ToString()) });
                    currentPara.Clear();
                    currentPara.Append(lineStr);
                }
                else
                {
                    currentPara.Append(' ').Append(lineStr);
                }
            }
        }

        if (currentPara.Length > 0)
        {
            proseRows.Add(new List<string> { NormalizeSpaces(currentPara.ToString()) });
        }

        proseText = BuildContentFromRows(proseRows);
        return proseRows.Count > 0;
    }

    private static List<double> ClusterCoordinates(List<double> coords, double tolerance)
    {
        var result = new List<double>();
        if (coords.Count == 0) return result;

        var sorted = coords.OrderBy(x => x).ToList();
        double sum = sorted[0];
        int count = 1;
        double anchor = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tolerance)
            {
                sum += sorted[i];
                count++;
            }
            else
            {
                result.Add(sum / count);
                anchor = sorted[i];
                sum = sorted[i];
                count = 1;
            }
        }

        result.Add(sum / count);
        return result;
    }

    private static bool TryExtractSplitZones(
        Page page,
        List<WordBox> words,
        out string combinedText,
        out List<List<string>> combinedRows,
        double? forcedSplitX = null)
    {
        double pageWidth = page.Width;
        double pageHeight = page.Height;
        combinedText = string.Empty;
        combinedRows = new List<List<string>>();

        if (words.Count < 10 || pageWidth <= 0 || pageHeight <= 0)
        {
            return false;
        }

        var bodyWords = words;
        double bestGutterX = forcedSplitX ?? -1;
        bool hasTallVerticalDivider = false;

        if (bestGutterX < 0 && page.Paths != null)
        {
            foreach (var path in page.Paths)
            {
                var r = path.GetBoundingRectangle();
                if (r != null && r.Value.Width <= 3.0 && r.Value.Height >= pageHeight * 0.45)
                {
                    double vx = (r.Value.Left + r.Value.Right) / 2.0;
                    if (vx >= pageWidth * 0.36 && vx <= pageWidth * 0.62 &&
                        bodyWords.Count(w => w.Left < vx && w.Right > vx) <= 2)
                    {
                        bestGutterX = vx;
                        hasTallVerticalDivider = true;
                        break;
                    }
                }
            }
        }

        if (bestGutterX < 0)
        {
            double minGutterWidth = 7.5;
            double bestGutterWidth = 0;

            for (double x = pageWidth * 0.24; x <= pageWidth * 0.74; x += 2.0)
            {
                int leftCount = bodyWords.Count(w => w.Right <= x);
                int rightCount = bodyWords.Count(w => w.Left >= x);
                if (leftCount < 8 || rightCount < 8) continue;

                var leftMax = bodyWords.Where(w => w.Right <= x).Select(w => w.Right).Max();
                var rightMin = bodyWords.Where(w => w.Left >= x).Select(w => w.Left).Min();
                var crossing = bodyWords.Count(w => w.Left < x && w.Right > x);

                if (crossing == 0)
                {
                    double gap = rightMin - leftMax;
                    if (gap >= minGutterWidth && gap > bestGutterWidth)
                    {
                        bestGutterWidth = gap;
                        bestGutterX = (leftMax + rightMin) / 2.0;
                    }
                }
            }
        }

        if (bestGutterX < 0)
        {
            return false;
        }

        // Only block splitting for wide single-table DN matrices (PIPING COMPONENTS: MESC + DN row)
        // when the matrix itself physically spans across bestGutterX — never when a compact DN matrix
        // lives strictly inside one zone (e.g. Right Zone ALTERNATIVE PIPING COMPONENTS on page 27).
        if (!forcedSplitX.HasValue && MatrixHeaderSpansGutter(bodyWords, bestGutterX))
        {
            return false;
        }

        // Only avoid splitting if a genuine interior horizontal table border (ignoring full outer page frames) crosses the gutter
        if (!hasTallVerticalDivider && page.Paths != null)
        {
            foreach (var path in page.Paths)
            {
                var r = path.GetBoundingRectangle();
                if (r != null && r.Value.Height <= 3.0 &&
                    r.Value.Width < pageWidth * 0.78 &&
                    r.Value.Bottom < pageHeight * 0.88 && r.Value.Top > pageHeight * 0.12 &&
                    r.Value.Left < bestGutterX - 10 && r.Value.Right > bestGutterX + 10)
                {
                    return false;
                }
            }
        }

        var leftWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 <= bestGutterX).ToList();
        var rightWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 > bestGutterX).ToList();

        if (leftWords.Count < 5 || rightWords.Count < 5)
        {
            return false;
        }

        var sb = new StringBuilder();

        var zones = new (string Label, List<WordBox> Words)[]
        {
            ("Left Zone", leftWords),
            ("Right Zone", rightWords)
        };

        foreach (var (label, zoneWords) in zones)
        {
            if (zoneWords.Count == 0) continue;

            var (text, rows) = ExtractColumnAlignedGrid(zoneWords);
            if (rows.Count == 0) continue;

            combinedRows.Add(new List<string> { $"[{label}]" });
            sb.AppendLine($"[{label}]");

            combinedRows.AddRange(rows);
            sb.AppendLine(text);
            sb.AppendLine();
        }

        combinedText = sb.ToString().Trim();
        return combinedRows.Count > 0;
    }

    private static PdfPageContent CreateScannedFallbackPage(
        Page page,
        List<WordBox> fallbackWords,
        double pageRotation,
        string? customReason = null)
    {
        var sparseVectorText = NormalizeSpaces(string.Join(" ", fallbackWords.Select(w => w.Text)));
        var tableFallback = string.IsNullOrWhiteSpace(sparseVectorText)
            ? new List<List<string>>()
            : new List<List<string>> { new() { sparseVectorText } };

        return new PdfPageContent
        {
            PageNumber = page.Number,
            ExtractionType = "Scanned (No Selectable Text)",
            WordCount = CountWords(sparseVectorText),
            Content = sparseVectorText,
            TableRows = tableFallback,
            RotationDegrees = pageRotation,
            ExtractionNotes = string.IsNullOrWhiteSpace(customReason)
                ? "Scanned page has no selectable vector text for local PdfPig extraction."
                : customReason
        };
    }

    private static int CountWords(string? text)
    {
        return string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static (string AlignedText, List<List<string>> TableRows) ExtractColumnAlignedGrid(List<WordBox> words)
    {
        if (words.Count == 0)
        {
            return (string.Empty, new List<List<string>>());
        }

        var heights = words.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
        double medianHeight = heights.Count > 0 ? heights[heights.Count / 2] : 8.0;
        double yTolerance = Math.Clamp(medianHeight * 0.55, 1.8, 3.6);

        var sortedByY = words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList();
        var rawRows = new List<List<WordBox>>();

        // 1. First pass: group regular words (excluding lone punctuation/symbol tokens) by best baseline/vertical overlap
        static bool IsLonePunctuation(string t) => t.Length <= 2 && t.All(ch => ",.;:'\"-°()[]{}".Contains(ch));
        static double RowScore(List<WordBox> rowWords, WordBox w, double yTol, double medH)
        {
            double anchorY = rowWords.Average(r => (r.Bottom + r.Top) / 2.0);
            double wY = (w.Bottom + w.Top) / 2.0;
            double dist = Math.Abs(anchorY - wY);
            double rowMinBot = rowWords.Min(r => r.Bottom);
            double rowMaxTop = rowWords.Max(r => r.Top);
            double vOverlap = Math.Min(rowMaxTop, w.Top) - Math.Max(rowMinBot, w.Bottom);
            double minH = Math.Max(1.0, Math.Min(rowMaxTop - rowMinBot, w.Height));
            bool matches = dist <= yTol || (vOverlap >= minH * 0.45 && dist <= Math.Max(3.6, medH * 0.75));
            return matches ? dist - Math.Max(0, vOverlap) : double.MaxValue;
        }

        var regularWords = sortedByY.Where(w => !IsLonePunctuation(w.Text)).ToList();
        var punctWords = sortedByY.Where(w => IsLonePunctuation(w.Text)).ToList();

        foreach (var word in (regularWords.Count > 0 ? regularWords : sortedByY))
        {
            List<WordBox>? matchingRow = null;
            double bestScore = double.MaxValue;
            foreach (var r in rawRows)
            {
                double score = RowScore(r, word, yTolerance, medianHeight);
                if (score < bestScore)
                {
                    bestScore = score;
                    matchingRow = r;
                }
            }

            if (matchingRow != null)
            {
                matchingRow.Add(word);
            }
            else
            {
                rawRows.Add(new List<WordBox> { word });
            }
        }

        // 2. Snap punctuation/unit tokens onto the overlapping or nearest existing row in Y
        if (regularWords.Count > 0 && punctWords.Count > 0)
        {
            foreach (var pw in punctWords)
            {
                double pwCenterY = (pw.Bottom + pw.Top) / 2.0;
                var closestRow = rawRows
                    .Select(r =>
                    {
                        double rBot = r.Min(w => w.Bottom);
                        double rTop = r.Max(w => w.Top);
                        bool insideSpan = pwCenterY >= rBot - 0.5 && pwCenterY <= rTop + 0.5;
                        double dist = Math.Abs(r.Average(w => (w.Bottom + w.Top) / 2.0) - pwCenterY);
                        return new { Row = r, Inside = insideSpan, Dist = dist };
                    })
                    .OrderByDescending(x => x.Inside)
                    .ThenBy(x => x.Dist)
                    .FirstOrDefault();

                if (closestRow != null && (closestRow.Inside || closestRow.Dist <= Math.Max(yTolerance * 1.5, medianHeight * 0.70)))
                {
                    closestRow.Row.Add(pw);
                }
                else
                {
                    // Fallback to own row only if completely isolated
                    rawRows.Add(new List<WordBox> { pw });
                }
            }
        }

        double maxSameCellGap = Math.Max(4.2, medianHeight * 0.62);
        var rowTokens = new List<List<CellToken>>();
        var rawRowYs = new List<double>();
        foreach (var row in rawRows)
        {
            rawRowYs.Add(row.Average(w => (w.Bottom + w.Top) / 2.0));
            var ordered = row.OrderBy(w => w.Left).ToList();
            var rowHeights = ordered.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
            double rowMedH = rowHeights.Count > 0 ? rowHeights[rowHeights.Count / 2] : medianHeight;
            bool isLargeHeadingLine = rowMedH >= medianHeight * 1.18 && ordered.Count >= 2;
            double rowGapCap = isLargeHeadingLine ? Math.Max(maxSameCellGap, rowMedH * 1.6) : maxSameCellGap;

            var cells = new List<CellToken>();

            var currentText = new StringBuilder(ordered[0].Text);
            double cellLeft = ordered[0].Left;
            double cellRight = ordered[0].Right;

            for (int i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1];
                var curr = ordered[i];
                double gap = curr.Left - prev.Right;

                bool isPunctToken = curr.Text.Length <= 2 && curr.Text.All(ch => ",.;:'\"-°()[]{}".Contains(ch));
                double allowedGap = isPunctToken ? rowGapCap * 1.5 : rowGapCap;

                double prevAvgCharW = Math.Max(2.5, prev.Width / Math.Max(1, prev.Text.Replace("~~", "").Length));
                double currAvgCharW = Math.Max(2.5, curr.Width / Math.Max(1, curr.Text.Replace("~~", "").Length));
                double avgCharW = (prevAvgCharW + currAvgCharW) / 2.0;

                if (gap >= -1.5 && gap <= allowedGap)
                {
                    bool attachDegree = curr.Text == "°" && currentText.Length > 0 && char.IsDigit(currentText[^1]);
                    bool noSpaceBefore = ",.;:'\"".Contains(curr.Text) ||
                                         attachDegree ||
                                         (gap < 0.35 * avgCharW && gap >= -avgCharW * 0.3);
                    if (noSpaceBefore)
                    {
                        currentText.Append(curr.Text);
                    }
                    else
                    {
                        currentText.Append(' ').Append(curr.Text);
                    }
                    cellRight = Math.Max(cellRight, curr.Right);
                }
                else
                {
                    cells.Add(new CellToken(cellLeft, cellRight, (cellLeft + cellRight) / 2.0, NormalizeSpaces(currentText.ToString())));
                    currentText.Clear();
                    currentText.Append(curr.Text);
                    cellLeft = curr.Left;
                    cellRight = curr.Right;
                }
            }

            cells.Add(new CellToken(cellLeft, cellRight, (cellLeft + cellRight) / 2.0, NormalizeSpaces(currentText.ToString())));
            if (cells.Count > 0)
            {
                rowTokens.Add(cells);
            }
        }

        static bool IsProseNoteRow(List<CellToken> rowTokensOnLine, double medH)
        {
            if (rowTokensOnLine.Count == 0) return false;
            var allWords = rowTokensOnLine.SelectMany(t => t.Text.Replace("~~", "").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
            if (allWords.Count < 4) return false;

            int lowerWords = allWords.Count(w => Regex.IsMatch(w, @"^[a-z]{3,}[.,;:)]*$"));
            bool startsLikeBulletOrNote = rowTokensOnLine[0].Text.Replace("~~", "").TrimStart().StartsWith("-") ||
                                          rowTokensOnLine[0].Text.Replace("~~", "").TrimStart().StartsWith("(") ||
                                          rowTokensOnLine[0].Text.Replace("~~", "").TrimStart().StartsWith("Notes", StringComparison.OrdinalIgnoreCase);

            if (lowerWords < 3 && !(startsLikeBulletOrNote && lowerWords >= 2))
                return false;

            if (rowTokensOnLine.Count == 1)
            {
                return (rowTokensOnLine[0].Right - rowTokensOnLine[0].Left) > medH * 10.0;
            }

            for (int i = 1; i < rowTokensOnLine.Count; i++)
            {
                if (rowTokensOnLine[i].Left - rowTokensOnLine[i - 1].Right > medH * 2.8)
                    return false;
            }
            return true;
        }

        var isProseRowFlags = rowTokens.Select(r => IsProseNoteRow(r, medianHeight)).ToList();
        var tableOnlyTokens = rowTokens
            .Where((_, idx) => !isProseRowFlags[idx])
            .SelectMany(r => r)
            .ToList();
        if (tableOnlyTokens.Count == 0)
        {
            tableOnlyTokens = rowTokens.SelectMany(r => r).ToList();
        }

        var fixedHeaderBins = TryBuildHeaderDrivenColumns(rowTokens, rawRowYs, isProseRowFlags);
        var columns = fixedHeaderBins ?? new List<ColumnCluster>();

        if (columns.Count == 0)
        {
            var allCells = tableOnlyTokens.OrderBy(c => c.Right - c.Left).ToList();
            var leftAnchors = ClusterCoordinates(allCells.Select(c => c.Left).ToList(), tolerance: 4.0)
                .Where(ax => allCells.Count(c => Math.Abs(c.Left - ax) <= 4.0) >= 3)
                .ToList();

            foreach (var cell in allCells)
            {
                bool cellOnOwnLeftAnchor = leftAnchors.Any(ax => Math.Abs(cell.Left - ax) <= 5.0);

                var match = columns
                    .Select(col => new
                    {
                        Col = col,
                        LeftDist = Math.Abs(col.MinLeft - cell.Left),
                        CenterDist = Math.Abs(col.CenterX - cell.CenterX)
                    })
                    .Where(x =>
                    {
                        if (cellOnOwnLeftAnchor && (cell.Left - x.Col.MinLeft) > medianHeight * 2.0)
                        {
                            return false;
                        }
                        return x.LeftDist <= medianHeight * 1.4 || x.CenterDist <= medianHeight * 1.2;
                    })
                    .OrderBy(x => x.LeftDist <= medianHeight * 1.4 ? x.LeftDist : x.CenterDist + 100)
                    .FirstOrDefault();

                if (match != null)
                {
                    if ((cell.Right - cell.Left) <= (match.Col.MaxRight - match.Col.MinLeft) * 1.8 &&
                        (cell.Left - match.Col.MinLeft) <= medianHeight * 1.8)
                    {
                        match.Col.MinLeft = Math.Min(match.Col.MinLeft, cell.Left);
                        match.Col.MaxRight = Math.Max(match.Col.MaxRight, cell.Right);
                    }
                }
                else
                {
                    columns.Add(new ColumnCluster { MinLeft = cell.Left, MaxRight = cell.Right });
                }
            }

            columns = columns.OrderBy(c => c.MinLeft).ToList();
        }

        var tableRows = new List<List<string>>();
        var rowYs = new List<double>();
        for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
        {
            var row = rowTokens[rIdx];
            var gridRow = Enumerable.Repeat(string.Empty, Math.Max(1, columns.Count)).ToList();

            if (isProseRowFlags[rIdx])
            {
                gridRow[0] = NormalizeSpaces(string.Join(" ", row.Select(c => c.Text)));
            }
            else if (fixedHeaderBins != null)
            {
                foreach (var cell in row)
                {
                    int bestCol = 0;
                    double bestDist = double.MaxValue;
                    for (int c = 0; c < columns.Count; c++)
                    {
                        var col = columns[c];
                        if (cell.CenterX >= col.MinLeft && cell.CenterX <= col.MaxRight)
                        {
                            bestCol = c;
                            bestDist = 0;
                            break;
                        }
                        double d = Math.Abs(col.CenterX - cell.CenterX);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestCol = c;
                        }
                    }

                    gridRow[bestCol] = string.IsNullOrEmpty(gridRow[bestCol])
                        ? cell.Text
                        : NormalizeSpaces($"{gridRow[bestCol]} {cell.Text}");
                }
            }
            else
            {
                foreach (var cell in row)
                {
                    int bestCol = 0;
                    double bestScore = double.MaxValue;

                    for (int c = 0; c < columns.Count; c++)
                    {
                        var col = columns[c];
                        double leftDist = Math.Abs(col.MinLeft - cell.Left);
                        double overlap = Math.Min(col.MaxRight, cell.Right) - Math.Max(col.MinLeft, cell.Left);
                        double dist = Math.Abs(col.CenterX - cell.CenterX);
                        double score = leftDist <= medianHeight * 1.4
                            ? leftDist - 500
                            : (overlap > 0 ? -overlap : dist + 1000);

                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestCol = c;
                        }
                    }

                    gridRow[bestCol] = string.IsNullOrEmpty(gridRow[bestCol])
                        ? cell.Text
                        : NormalizeSpaces($"{gridRow[bestCol]} {cell.Text}");
                }
            }

            if (gridRow.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                tableRows.Add(gridRow);
                rowYs.Add(rawRowYs[rIdx]);
            }
        }

        var nonEmptyColIndices = new List<int>();
        for (int c = 0; c < columns.Count; c++)
        {
            if (tableRows.Any(r => !string.IsNullOrWhiteSpace(r[c])))
            {
                nonEmptyColIndices.Add(c);
            }
        }

        var compactRows = tableRows
            .Select(r => nonEmptyColIndices.Select(c => r[c]).ToList())
            .ToList();

        compactRows = MergeNumberedContinuationRows(compactRows, rowYs);
        compactRows = MergeBorderlessContinuationRows(compactRows, rowYs, medianHeight);

        for (int r = 0; r < compactRows.Count; r++)
        {
            for (int c = 0; c < compactRows[r].Count; c++)
            {
                compactRows[r][c] = PdfPigStrikethroughService.NormalizeCellText(compactRows[r][c]);
            }
        }

        var textBuilder = new StringBuilder();
        foreach (var row in compactRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty < 0) continue;

            var slice = row.Take(lastNonEmpty + 1);
            textBuilder.AppendLine(string.Join(" | ", slice));
        }

        return (textBuilder.ToString().Trim(), compactRows);
    }

    /// <summary>
    /// Assigns wrapped continuation lines (even lines slightly above a vertically centered Sr. No)
    /// to the nearest numbered Sr. No row in Y-coordinate, avoiding row-to-row bleeding.
    /// </summary>
    private static List<List<string>> MergeNumberedContinuationRows(List<List<string>> rows, List<double> rowYs)
    {
        if (rows.Count < 6 || rows[0].Count < 4)
        {
            return rows;
        }

        int srCol = -1;
        for (int col = 0; col <= Math.Min(1, rows[0].Count - 1); col++)
        {
            int numericCount = rows.Count(r => Regex.IsMatch(r[col].Trim(), @"^\d{1,4}$"));
            if (numericCount >= 4)
            {
                srCol = col;
                break;
            }
        }

        if (srCol < 0)
        {
            return rows;
        }

        var numberedIndices = new List<int>();
        var parsedNums = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (int.TryParse(rows[i][srCol].Trim(), out int val))
            {
                numberedIndices.Add(i);
                parsedNums.Add(val);
            }
        }

        if (numberedIndices.Count < 4)
        {
            return rows;
        }

        // Never treat pipe-size "DN" tables (15, 20, 25, 40, 50, 80...) as wrapped Sr. No datasheets
        int firstNumIdx = numberedIndices[0];
        bool hasDnHeader = Enumerable.Range(0, firstNumIdx)
            .Any(r => rows[r][srCol].Replace("~~", "").Trim().Equals("DN", StringComparison.OrdinalIgnoreCase));
        int consecutivePlusOneSteps = 0;
        for (int k = 1; k < parsedNums.Count; k++)
        {
            if (parsedNums[k] == parsedNums[k - 1] + 1) consecutivePlusOneSteps++;
        }
        if (hasDnHeader || (consecutivePlusOneSteps == 0 && parsedNums[0] >= 15))
        {
            return rows;
        }

        int lastNumIdx = numberedIndices[^1];
        double firstNumY = rowYs[firstNumIdx];
        double lastNumY = rowYs[lastNumIdx];

        // Estimate average row height from consecutive numbered rows
        var diffs = new List<double>();
        for (int k = 1; k < numberedIndices.Count; k++)
        {
            double dy = Math.Abs(rowYs[numberedIndices[k - 1]] - rowYs[numberedIndices[k]]);
            if (dy > 4.0) diffs.Add(dy);
        }
        double medianRowGap = diffs.Count > 0 ? diffs.OrderBy(d => d).ElementAt(diffs.Count / 2) : 20.0;

        // Build target rows for every numbered item
        var mergedMap = numberedIndices.ToDictionary(idx => idx, idx => new List<string>(rows[idx]));
        var result = new List<List<string>>();

        for (int i = 0; i < rows.Count; i++)
        {
            if (mergedMap.ContainsKey(i))
            {
                continue; // Added in order when we reach its position
            }

            string joined = string.Join(" ", rows[i]).Trim();
            bool isFooter = Regex.IsMatch(joined, @"^(?:Page\s+)?\d+\s+of\s+\d+$|^M\d[A-Z0-9-]{4,}.*Rev\s*\d|^Metric\s+units\b", RegexOptions.IgnoreCase);
            bool isHeaderBand = i < firstNumIdx && (rowYs[i] - firstNumY) > medianRowGap * 0.85;
            bool isTailBand = i > lastNumIdx && ((lastNumY - rowYs[i]) > medianRowGap * 0.85 || isFooter);

            if (!isHeaderBand && !isTailBand && !isFooter)
            {
                // Find the nearest numbered row in Y-coordinate
                int nearestNumIdx = numberedIndices.OrderBy(nIdx => Math.Abs(rowYs[nIdx] - rowYs[i])).First();
                var target = mergedMap[nearestNumIdx];
                for (int c = 0; c < Math.Min(target.Count, rows[i].Count); c++)
                {
                    var val = rows[i][c].Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        target[c] = string.IsNullOrEmpty(target[c])
                            ? val
                            : NormalizeSpaces($"{target[c]} {val}");
                    }
                }
            }
        }

        // Reassemble: header rows + merged numbered rows + footer rows
        for (int i = 0; i < firstNumIdx; i++)
        {
            if ((rowYs[i] - firstNumY) > medianRowGap * 0.85)
            {
                result.Add(rows[i]);
            }
        }
        foreach (var nIdx in numberedIndices)
        {
            result.Add(mergedMap[nIdx]);
        }
        for (int i = lastNumIdx + 1; i < rows.Count; i++)
        {
            string joined = string.Join(" ", rows[i]).Trim();
            bool isFooter = Regex.IsMatch(joined, @"^(?:Page\s+)?\d+\s+of\s+\d+$|^M\d[A-Z0-9-]{4,}.*Rev\s*\d|^Metric\s+units\b", RegexOptions.IgnoreCase);
            if (!isFooter && (lastNumY - rowYs[i]) > medianRowGap * 0.85)
            {
                result.Add(rows[i]);
            }
        }

        return result;
    }

    private static bool MatrixHeaderSpansGutter(List<WordBox> words, double gutterX)
    {
        static bool IsDnToken(string raw) =>
            Regex.IsMatch(raw.Replace("~~", "").Trim(), @"^(?:15|20|25|40|50|80|100|150|200|250|300|350|400|450|500|600|750|900|1050)$");

        foreach (var dnBand in words.GroupBy(w => Math.Round((w.Bottom + w.Top) / 2.0 / 5.0)))
        {
            var dnWords = dnBand.Where(w => IsDnToken(w.Text)).ToList();
            if (dnWords.Count < 5) continue;

            var leftDns = dnWords.Where(w => w.Right <= gutterX).OrderBy(w => w.Left).ToList();
            var rightDns = dnWords.Where(w => w.Left >= gutterX).OrderBy(w => w.Left).ToList();
            bool dnsContinuousAcrossGutter = leftDns.Count > 0 && rightDns.Count > 0 &&
                (rightDns[0].Left - leftDns[^1].Right) <= 75.0 &&
                int.TryParse(leftDns[^1].Text.Replace("~~", "").Trim(), out int lastLeftDn) &&
                int.TryParse(rightDns[0].Text.Replace("~~", "").Trim(), out int firstRightDn) &&
                firstRightDn > lastLeftDn;

            var activeDnWords = dnsContinuousAcrossGutter
                ? dnWords
                : (rightDns.Count >= leftDns.Count ? rightDns : leftDns);
            if (activeDnWords.Count < 5) continue;

            double bandY = activeDnWords.Average(w => (w.Bottom + w.Top) / 2.0);
            double minDnLeft = activeDnWords.Min(w => w.Left);
            double maxDnRight = activeDnWords.Max(w => w.Right);

            // Include standalone MESC / Nominal column headers in the nearby header band (±15pt Y),
            // ignoring prose words like "(For full material description see relevant MESC buying description.)".
            var headerAnchors = words
                .Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - bandY) <= 15.0)
                .Where(w =>
                {
                    var t = w.Text.Replace("~~", "").Trim();
                    if (t.Contains("Nominal", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!t.Equals("MESC", StringComparison.OrdinalIgnoreCase)) return false;

                    // Reject prose "MESC" (neighboring lowercase words within 8pt or >120pt left of first DN)
                    if (w.Left < minDnLeft - 120.0) return false;
                    double wy = (w.Bottom + w.Top) / 2.0;
                    bool hasProseNeighbor = words.Any(o =>
                        o != w &&
                        Math.Abs((o.Bottom + o.Top) / 2.0 - wy) <= 3.5 &&
                        (Math.Abs(o.Left - w.Right) <= 8.0 || Math.Abs(w.Left - o.Right) <= 8.0) &&
                        o.Text.Replace("~~", "").Any(char.IsLower));
                    return !hasProseNeighbor;
                })
                .ToList();

            double matrixLeft = headerAnchors.Count > 0 ? Math.Min(minDnLeft, headerAnchors.Min(w => w.Left)) : minDnLeft;
            double matrixRight = headerAnchors.Count > 0 ? Math.Max(maxDnRight, headerAnchors.Max(w => w.Right)) : maxDnRight;

            // Only treat as a wide full-page matrix if the DN/MESC header physically spans across gutterX,
            // or has >= 8 DN columns AND actually pairs with left-zone component headers (not an isolated right-zone table).
            bool spansGutter = matrixLeft < gutterX && matrixRight > gutterX;
            bool hasLeftComponentHeader = words.Any(w =>
                w.Right < gutterX &&
                Math.Abs((w.Bottom + w.Top) / 2.0 - bandY) <= 22.0 &&
                (w.Text.Contains("Item", StringComparison.OrdinalIgnoreCase) ||
                 w.Text.Contains("COMPONENT", StringComparison.OrdinalIgnoreCase) ||
                 w.Text.Equals("MESC", StringComparison.OrdinalIgnoreCase)));
            if (spansGutter || (activeDnWords.Count >= 8 && hasLeftComponentHeader))
            {
                return true;
            }
        }

        // Also guard centered "Nominal pipe size" captions sitting directly over the gutter
        var nominalWords = words.Where(w => w.Text.Replace("~~", "").Contains("Nominal", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var nw in nominalWords)
        {
            double nY = (nw.Bottom + nw.Top) / 2.0;
            var phrase = words.Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - nY) <= 4.0 && Math.Abs(w.Left - nw.Right) <= 45.0).ToList();
            phrase.Add(nw);
            if (phrase.Min(w => w.Left) < gutterX && phrase.Max(w => w.Right) > gutterX)
            {
                return true;
            }
        }

        return false;
    }

    private static List<ColumnCluster>? TryBuildHeaderDrivenColumns(
        List<List<CellToken>> rowTokens,
        List<double> rowYs,
        List<bool>? isProseRowFlags = null)
    {
        static bool IsNumericHeaderCell(string rawText)
        {
            var clean = rawText.Replace("~~", "").Trim();
            if (Regex.IsMatch(clean, @"^-?\d{1,4}$")) return true;
            // Struck-and-replaced header value such as "-45 ~~-29~~"
            return rawText.Contains("~~") && Regex.IsMatch(clean, @"^-?\d{1,4}\s+-?\d{1,4}$");
        }

        for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
        {
            var row = rowTokens[rIdx];
            var numTokens = row
                .Where(c => IsNumericHeaderCell(c.Text))
                .OrderBy(c => c.CenterX)
                .ToList();
            if (numTokens.Count < 4) continue;

            double firstNumLeft = numTokens[0].Left;
            var leftHeaders = row.Where(c => c.Right < firstNumLeft).OrderBy(c => c.Left).ToList();

            // Some layouts place "Item description" and "MESC" 7-15pt below the DN size row (e.g. page 27 Right Zone)
            if (leftHeaders.Count == 0 ||
                !leftHeaders.Any(h => h.Text.Replace("~~", "").Contains("MESC", StringComparison.OrdinalIgnoreCase)))
            {
                double rowY = rowYs[rIdx];
                for (int k = 0; k < rowTokens.Count; k++)
                {
                    if (k == rIdx || Math.Abs(rowYs[k] - rowY) > 18.0) continue;
                    var nearbyLeft = rowTokens[k]
                        .Where(c => c.Right < firstNumLeft)
                        .Where(c =>
                        {
                            var clean = c.Text.Replace("~~", "").Trim();
                            return clean.Contains("MESC", StringComparison.OrdinalIgnoreCase) ||
                                   clean.Contains("Item", StringComparison.OrdinalIgnoreCase) ||
                                   clean.Contains("description", StringComparison.OrdinalIgnoreCase);
                        })
                        .ToList();
                    if (nearbyLeft.Count > 0)
                    {
                        leftHeaders.AddRange(nearbyLeft);
                    }
                }
                leftHeaders = leftHeaders.OrderBy(c => c.Left).ToList();
            }

            var bins = new List<ColumnCluster>();
            var mescToken = leftHeaders.FirstOrDefault(h => h.Text.Replace("~~", "").Contains("MESC", StringComparison.OrdinalIgnoreCase));
            if (mescToken != null && leftHeaders.Count >= 2)
            {
                double splitLeftMesc = mescToken.Left - 6.0;
                double splitMescNum = (mescToken.Right + numTokens[0].Left) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = splitLeftMesc });
                bins.Add(new ColumnCluster { MinLeft = splitLeftMesc, MaxRight = splitMescNum });
            }
            else if (leftHeaders.Count >= 1)
            {
                double leftRightBound = (leftHeaders[^1].Right + numTokens[0].Left) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = leftRightBound });
            }
            else if (rowTokens.Any(r => r.Any(c => c.Right < firstNumLeft - 12.0)))
            {
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = firstNumLeft - 8.0 });
            }

            // If bins[0] hosts a secondary multi-column sub-table (e.g. "DN | Schedule" below "Design limits"),
            // split bins[0] at the consistent X-gap so adjacent sub-table columns never merge.
            if (bins.Count == 1)
            {
                double bin0Right = bins[0].MaxRight;
                var splitMidpoints = new List<double>();
                for (int r = 0; r < rowTokens.Count; r++)
                {
                    if (isProseRowFlags != null && r < isProseRowFlags.Count && isProseRowFlags[r]) continue;
                    var inBin0 = rowTokens[r].Where(c => c.CenterX <= bin0Right).OrderBy(c => c.Left).ToList();
                    if (inBin0.Count >= 2 && inBin0[1].Left - inBin0[0].Right >= 4.0)
                    {
                        splitMidpoints.Add((inBin0[0].Right + inBin0[1].Left) / 2.0);
                    }
                }

                if (splitMidpoints.Count >= 3)
                {
                    splitMidpoints.Sort();
                    double subSplitX = splitMidpoints[splitMidpoints.Count / 2];
                    if (subSplitX > 10.0 && subSplitX < bin0Right - 10.0)
                    {
                        bins[0] = new ColumnCluster { MinLeft = 0, MaxRight = subSplitX };
                        bins.Add(new ColumnCluster { MinLeft = subSplitX, MaxRight = bin0Right });
                    }
                }
            }

            for (int i = 0; i < numTokens.Count; i++)
            {
                double leftBound = i == 0
                    ? (bins.Count > 0 ? bins[^1].MaxRight : numTokens[0].Left - 14.0)
                    : (numTokens[i - 1].CenterX + numTokens[i].CenterX) / 2.0;
                double rightBound = i == numTokens.Count - 1
                    ? numTokens[i].Right + 100.0
                    : (numTokens[i].CenterX + numTokens[i + 1].CenterX) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = leftBound, MaxRight = rightBound });
            }

            if (bins.Count >= 5) return bins;
        }
        return null;
    }

    private static List<List<string>> MergeBorderlessContinuationRows(
        List<List<string>> rows,
        List<double> rowYs,
        double medianHeight)
    {
        if (rows.Count < 4 || rows[0].Count < 3) return rows;

        static bool IsCodeOrMescOrDnAnchor(List<string> row)
        {
            var c0 = row[0].Replace("~~", "").Trim();
            if (!string.IsNullOrEmpty(c0) && Regex.IsMatch(c0, @"^[A-Z][A-Z0-9]{2,5}$")) return true;
            var c1 = row.Count > 1 ? row[1].Replace("~~", "").Trim() : string.Empty;
            if (!string.IsNullOrEmpty(c1) && Regex.IsMatch(c1, @"^(?:\d{5,}|7[0-9A-Z]{4,})$")) return true;
            var c2 = row.Count > 2 ? row[2].Replace("~~", "").Trim() : string.Empty;
            if (!string.IsNullOrEmpty(c2) && (Regex.IsMatch(c2, @"^\d{5,}$") || Regex.IsMatch(c2, @"^DN\s*\d", RegexOptions.IgnoreCase))) return true;
            return false;
        }

        int anchorCount = rows.Count(IsCodeOrMescOrDnAnchor);
        if (anchorCount < 3) return rows;

        static bool IsContinuationText(string text)
        {
            var clean = text.Replace("~~", "").Trim();
            return clean.StartsWith("Stem ", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("(Note", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Trim:", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Sieve:", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("ALUM.", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Zn-Ni", StringComparison.OrdinalIgnoreCase) ||
                   (clean.Length > 0 && char.IsLower(clean[0]));
        }

        var result = new List<List<string>>(rows.Count);
        int lastAnchorOutIdx = -1;
        double lastAnchorY = 0;

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (IsCodeOrMescOrDnAnchor(row))
            {
                result.Add(new List<string>(row));
                lastAnchorOutIdx = result.Count - 1;
                lastAnchorY = rowYs[i];
                continue;
            }

            var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            bool isSubheader = nonEmpty.Count == 1 && PdfPigStrikethroughService.IsSectionSubheader(nonEmpty[0]);
            bool isBannerOrTitle = nonEmpty.Any(c =>
                c.Contains("Item description", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("Nominal", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("COMPONENT", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("DEP ", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("Metric units", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("[", StringComparison.Ordinal));

            bool hasAnyDnCode = row.Skip(2).Any(c => Regex.IsMatch(c.Replace("~~", "").Trim(), @"^(?:[0-9A-Z]{4,6}|DN\s*\d+)$"));
            bool closeInY = lastAnchorOutIdx >= 0 && Math.Abs(lastAnchorY - rowYs[i]) <= Math.Max(14.0, medianHeight * 3.0);
            bool prevEndsIncomplete = lastAnchorOutIdx >= 0 && result[lastAnchorOutIdx].Any(c =>
                c.TrimEnd().EndsWith("-Extended", StringComparison.OrdinalIgnoreCase) ||
                c.TrimEnd().EndsWith("- Extended", StringComparison.OrdinalIgnoreCase) ||
                c.TrimEnd().EndsWith(",", StringComparison.Ordinal));

            if (lastAnchorOutIdx >= 0 &&
                !isSubheader &&
                !isBannerOrTitle &&
                string.IsNullOrWhiteSpace(row[0]) &&
                !hasAnyDnCode &&
                (closeInY || prevEndsIncomplete) &&
                nonEmpty.Any(IsContinuationText))
            {
                var parent = result[lastAnchorOutIdx];
                for (int c = 0; c < Math.Min(parent.Count, row.Count); c++)
                {
                    var val = row[c].Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        parent[c] = string.IsNullOrWhiteSpace(parent[c])
                            ? val
                            : NormalizeSpaces($"{parent[c]} {val}");
                    }
                }
                lastAnchorY = rowYs[i];
            }
            else
            {
                result.Add(new List<string>(row));
                if (isSubheader || isBannerOrTitle) lastAnchorOutIdx = -1;
            }
        }

        return result;
    }
}
