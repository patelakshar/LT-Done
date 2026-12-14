using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;
using PdfSolverMvc.Models.ViewModels;
using PdfSolverMvc.Services;

namespace PdfSolverMvc.Controllers;

public class PdfController : Controller
{
    private readonly AppDbContext _db;
    private readonly IPdfExtractionService _extractionService;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ExtractionProgressTracker _progressTracker;
    private readonly ExcelExportService _excelExportService;
    private readonly ExportService _exportService;
    private readonly IGeminiService? _geminiService;
    private readonly CorrectionMemoryService? _correctionMemory;
    private readonly IPaddleVlLocalService? _paddleVlService;

    public PdfController(
        AppDbContext db,
        IPdfExtractionService extractionService,
        IWebHostEnvironment env,
        IConfiguration configuration,
        ExtractionProgressTracker progressTracker,
        ExcelExportService excelExportService,
        IGeminiService? geminiService = null,
        ExportService? exportService = null,
        CorrectionMemoryService? correctionMemory = null,
        IPaddleVlLocalService? paddleVlService = null)
    {
        _db = db;
        _extractionService = extractionService;
        _env = env;
        _configuration = configuration;
        _progressTracker = progressTracker;
        _excelExportService = excelExportService;
        _exportService = exportService ?? new ExportService();
        _geminiService = geminiService;
        _correctionMemory = correctionMemory;
        _paddleVlService = paddleVlService;
    }

    private string GetActiveModelName()
    {
        return _geminiService is { IsConfigured: true }
            ? _geminiService.ActiveModel
            : "Local Deterministic";
    }

    private string GetUploadFolder()
    {
        var configured = _configuration["Storage:UploadFolder"] ?? "UploadedPdfs";
        var folder = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(_env.ContentRootPath, configured);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private string GetJsonExportFolder()
    {
        var configured = _configuration["Storage:JsonExportFolder"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Desktop", "PdfPageJsonResponses");
        var folder = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(_env.ContentRootPath, configured);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private async Task<byte[]> SavePageClassificationJsonAsync(
        PdfDocumentRecord document,
        IEnumerable<PdfPageContent> pages,
        CancellationToken cancellationToken)
    {
        var response = pages.OrderBy(page => page.PageNumber).Select(page => new
        {
            page = page.PageNumber,
            pageClassification = string.Join(" + ", page.GetPageClassifications()),
            toolSelected = string.Join(" + ", page.GetToolsUsed(document.ModelUsed))
        });
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions { WriteIndented = true });
        var bytes = new UTF8Encoding(false).GetBytes(json);
        var fileName = $"document_{document.Id}_page_classification.json";
        var outputPath = Path.Combine(GetJsonExportFolder(), fileName);
        await System.IO.File.WriteAllBytesAsync(outputPath, bytes, cancellationToken);
        return bytes;
    }

    private string GetImageFolderForStoredFile(string storedFileName)
    {
        var key = storedFileName.Split('_')[0];
        return Path.Combine(GetUploadFolder(), "ExtractedImages", key);
    }

    // Live Per-Page Upload Progress Endpoint
    [HttpGet]
    public IActionResult Progress(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Json(new { found = false });
        }

        var prog = _progressTracker.GetProgress(jobId);
        if (prog == null)
        {
            return Json(new { found = false });
        }

        return Json(new
        {
            found = true,
            jobId = prog.JobId,
            fileName = prog.FileName,
            currentPage = prog.CurrentPage,
            totalPages = prog.TotalPages,
            stage = prog.Stage,
            pageRoute = prog.PageRoute,
            isComplete = prog.IsComplete,
            errorMessage = prog.ErrorMessage,
            redirectUrl = prog.RedirectUrl
        });
    }

    [HttpGet]
    public async Task<IActionResult> EngineStatus(CancellationToken cancellationToken)
    {
        string vlUrl = (_configuration["PaddleVl:ServerUrl"] ?? "http://127.0.0.1:8118/v1").Trim().TrimEnd('/');
        var vlClient = new PDF_AP.Core.Paddle.PaddleVlClient();
        var chandraClient = new PDF_AP.Core.Chandra.ChandraClient();

        var vlProbeTask = vlClient.IsServerOnlineAsync(vlUrl, cancellationToken);
        var chandraProbeTask = chandraClient.ResolveEndpointAsync("http://127.0.0.1:8000/v1", "datalab-to/chandra", cancellationToken);
        await Task.WhenAll(vlProbeTask, chandraProbeTask);

        bool vlRunning = vlProbeTask.Result;
        bool vlInstalled = _paddleVlService?.IsConfigured ?? false;
        var (chandraRunning, chandraUrl, chandraModel) = chandraProbeTask.Result;
        bool popplerReady = PopplerAuditService.FindPdfToTextBinary() != null;
        bool ollamaInstalled = FindOllamaBinary() != null;

        return Json(new
        {
            local2D = true,
            openCv = true,
            paddleClassic = true,
            poppler = popplerReady,
            paddleVlInstalled = vlInstalled,
            paddleVlRunning = vlRunning,
            paddleVlUrl = vlUrl,
            paddleVlDescription = _paddleVlService?.BackendDescription ?? "PaddleOCR-VL-1.8-GGUF",
            chandraRunning,
            chandraModel = chandraRunning ? chandraModel : "ahmgam/chandra-ocr-2:q3",
            chandraUrl = chandraRunning ? chandraUrl : "http://127.0.0.1:11434/v1",
            ollamaInstalled,
            geminiConfigured = _geminiService?.IsConfigured ?? false,
            geminiKeyCount = _geminiService?.ConfiguredKeyCount ?? 0,
            geminiChain = _geminiService != null ? string.Join(" → ", _geminiService.ModelChain) : string.Empty
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> InstallPaddleVlRuntime(CancellationToken cancellationToken)
    {
        if (_paddleVlService == null)
        {
            return Json(new { success = false, message = "PaddleOCR-VL service is not registered." });
        }

        var (success, message) = await _paddleVlService.InstallLocalRuntimeAsync(cancellationToken);
        string vlUrl = (_configuration["PaddleVl:ServerUrl"] ?? "http://127.0.0.1:8118/v1").Trim().TrimEnd('/');
        bool running = success && await new PDF_AP.Core.Paddle.PaddleVlClient().IsServerOnlineAsync(vlUrl, cancellationToken);
        return Json(new
        {
            success,
            running,
            message,
            isConfigured = _paddleVlService.IsConfigured,
            backendDescription = _paddleVlService.BackendDescription
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartPaddleVlRuntime(CancellationToken cancellationToken)
    {
        if (_paddleVlService == null)
        {
            return Json(new { success = false, running = false, message = "PaddleOCR-VL service is not registered." });
        }

        await _paddleVlService.EnsureRuntimeStartedAsync(cancellationToken);
        string vlUrl = (_configuration["PaddleVl:ServerUrl"] ?? "http://127.0.0.1:8118/v1").Trim().TrimEnd('/');
        bool running = await new PDF_AP.Core.Paddle.PaddleVlClient().IsServerOnlineAsync(vlUrl, cancellationToken);
        return Json(new
        {
            success = running,
            running,
            message = running
                ? $"PaddleOCR-VL-1.8 server is running on {vlUrl}"
                : "Runtime files exist, but server did not start yet. Check Tools/llama.cpp logs or click Install Inside App.",
            backendDescription = _paddleVlService.BackendDescription
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> InstallChandraRuntime(CancellationToken cancellationToken)
    {
        string? ollama = FindOllamaBinary();
        if (string.IsNullOrWhiteSpace(ollama))
        {
            return Json(new
            {
                success = false,
                ollamaInstalled = false,
                message = "Ollama CLI was not found on PATH. Install Ollama from https://ollama.com first, then click 1-Click Install Chandra."
            });
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(ollama)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("pull");
            psi.ArgumentList.Add("ahmgam/chandra-ocr-2:q3");

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null)
            {
                return Json(new { success = false, ollamaInstalled = true, message = "Failed to launch ollama pull." });
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
            var stdErrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stdOutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            string err = await stdErrTask;
            string outText = await stdOutTask;

            var chandraClient = new PDF_AP.Core.Chandra.ChandraClient();
            var (running, url, model) = await chandraClient.ResolveEndpointAsync("http://127.0.0.1:8000/v1", "datalab-to/chandra", cancellationToken);

            return Json(new
            {
                success = proc.ExitCode == 0 || running,
                running,
                ollamaInstalled = true,
                chandraUrl = url,
                chandraModel = model,
                message = running
                    ? $"Chandra OCR-2 ready & running ({model} @ {url})"
                    : (proc.ExitCode == 0
                        ? "Pulled ahmgam/chandra-ocr-2:q3. Start Ollama desktop/service so http://127.0.0.1:11434 is listening."
                        : $"ollama pull failed (exit {proc.ExitCode}): {(string.IsNullOrWhiteSpace(err) ? outText : err).Trim()}")
            });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, ollamaInstalled = true, message = $"Chandra install failed: {ex.Message}" });
        }
    }

    private static string? FindOllamaBinary()
    {
        string exe = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
        string[] candidates = OperatingSystem.IsWindows()
            ?
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"),
                @"C:\Program Files\Ollama\ollama.exe"
            ]
            :
            [
                "/opt/homebrew/bin/ollama",
                "/usr/local/bin/ollama",
                "/usr/bin/ollama",
                "/Applications/Ollama.app/Contents/Resources/ollama"
            ];

        foreach (var c in candidates)
        {
            if (System.IO.File.Exists(c)) return c;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string full = Path.Combine(dir.Trim(), exe);
                if (System.IO.File.Exists(full)) return full;
            }
        }
        return null;
    }

    [HttpGet]
    public IActionResult Upload()
    {
        return View(new PdfUploadViewModel
        {
            ActiveGeminiModel = GetActiveModelName(),
            ExtractionMode = ExtractionMode.TokenSaver
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(PdfUploadViewModel model, [FromForm] string? jobId, CancellationToken cancellationToken)
    {
        if (model.Files == null || model.Files.Count == 0)
        {
            ModelState.AddModelError(nameof(model.Files), "Please select at least one PDF file.");
            model.ActiveGeminiModel = GetActiveModelName();
            return View(model);
        }

        var uploadFolder = GetUploadFolder();
        var createdIds = new List<int>();
        var warnings = new List<string>();

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.CreateJob(model.Files[0].FileName, 1, jobId);
        }

        foreach (var file in model.Files)
        {
            if (file.Length == 0) continue;

            if (!Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Skipped '{file.FileName}' because it is not a .pdf file.");
                continue;
            }

            var storedFileName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
            var fullPath = Path.Combine(uploadFolder, storedFileName);

            await using (var stream = new FileStream(fullPath, FileMode.Create))
            {
                await file.CopyToAsync(stream, cancellationToken);
            }

            var imageFolder = GetImageFolderForStoredFile(storedFileName);

            PdfExtractionResult extraction;
            try
            {
                extraction = await _extractionService.ExtractAsync(
                    fullPath,
                    model.ExtractionMode,
                    imageFolder,
                    jobId,
                    null,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                TryDeleteFileAndImages(fullPath, imageFolder);
                if (!string.IsNullOrWhiteSpace(jobId))
                {
                    _progressTracker.FailJob(jobId, $"Extraction failed: {ex.Message}");
                }
                throw;
            }

            if (extraction.Status == "Error")
            {
                TryDeleteFileAndImages(fullPath, imageFolder);
                warnings.Add($"Failed to process '{file.FileName}': {extraction.Notes}");
                continue;
            }

            if (_correctionMemory != null)
            {
                if (extraction.AutoLearnedRules is { Count: > 0 })
                {
                    int savedLearned = await _correctionMemory.SaveLearnedRulesAsync(extraction.AutoLearnedRules, cancellationToken);
                    if (savedLearned > 0)
                    {
                        extraction = extraction with
                        {
                            Notes = string.IsNullOrWhiteSpace(extraction.Notes)
                                ? $"Self-learned {savedLearned} Correction Memory rule(s) from AI diff."
                                : $"{extraction.Notes} | Self-learned {savedLearned} Correction Memory rule(s)."
                        };
                    }
                }
                await _correctionMemory.ApplyEnabledRulesAsync(extraction.Pages, cancellationToken);
            }

            var rawText = BuildRawTextFromPages(extraction.Pages, extraction.RawText);

            var record = new PdfDocumentRecord
            {
                OriginalFileName = Path.GetFileName(file.FileName),
                StoredFileName = storedFileName,
                FileSizeBytes = file.Length,
                PageCount = extraction.PageCount,
                ExtractionMethod = extraction.ExtractionMethod,
                Status = extraction.Status,
                UploadedAtUtc = DateTime.UtcNow,
                RawExtractedText = rawText,
                PageTextsJson = JsonSerializer.Serialize(extraction.Pages),
                Notes = extraction.Notes,
                Mode = extraction.Mode,
                ActiveGeminiModel = extraction.ActiveGeminiModel ?? GetActiveModelName(),
                ModelUsed = string.IsNullOrWhiteSpace(extraction.ModelUsed) ? "Local (PdfPig)" : extraction.ModelUsed,
                InputTokens = extraction.InputTokens,
                OutputTokens = extraction.OutputTokens,
                ThinkingTokens = extraction.ThinkingTokens,
                TotalTokens = extraction.TotalTokens
            };

            _db.PdfDocuments.Add(record);
            await _db.SaveChangesAsync(cancellationToken);
            await SavePageClassificationJsonAsync(record, extraction.Pages, cancellationToken);
            createdIds.Add(record.Id);
        }

        await CleanupStaleTempAndCacheFilesAsync(uploadFolder, cancellationToken);

        if (createdIds.Count == 0)
        {
            var errSummary = warnings.Count > 0 ? string.Join(" ", warnings) : "No valid PDF files were uploaded.";
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker.FailJob(jobId, errSummary);
            }
            ModelState.AddModelError(string.Empty, errSummary);
            model.ActiveGeminiModel = GetActiveModelName();
            return View(model);
        }

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            string? redirectUrl = createdIds.Count == 1 ? Url.Action(nameof(Details), new { id = createdIds[0] }) : Url.Action(nameof(Index));
            _progressTracker.CompleteJob(jobId, redirectUrl);
        }

        if (warnings.Count > 0)
        {
            TempData["Warning"] = string.Join(" ", warnings);
        }

        if (createdIds.Count == 1)
        {
            return RedirectToAction(nameof(Details), new { id = createdIds[0] });
        }

        TempData["Success"] = $"Successfully processed {createdIds.Count} PDF files.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? searchQuery, string? filterStatus, CancellationToken cancellationToken)
    {
        var allDocs = await _db.PdfDocuments
            .OrderByDescending(d => d.UploadedAtUtc)
            .ToListAsync(cancellationToken);

        var filtered = allDocs.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            filtered = filtered.Where(d =>
                d.OriginalFileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.RawExtractedText.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filterStatus) && !filterStatus.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(d =>
                d.Status.Equals(filterStatus, StringComparison.OrdinalIgnoreCase) ||
                d.ExtractionMethod.Equals(filterStatus, StringComparison.OrdinalIgnoreCase));
        }

        var vm = new PdfListViewModel
        {
            Documents = filtered.ToList(),
            SearchQuery = searchQuery,
            FilterStatus = filterStatus ?? "All",
            TotalFiles = allDocs.Count,
            TotalPages = allDocs.Sum(d => d.PageCount),
            AiProcessedCount = allDocs.Count(d =>
                d.ExtractionMethod.Contains("Ai", StringComparison.OrdinalIgnoreCase) ||
                !d.ModelUsed.Equals("Local (PdfPig)", StringComparison.OrdinalIgnoreCase))
        };

        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var rawMd = _exportService.RenderMarkdownDocument(doc, pages);
        var vm = new PdfDetailsViewModel
        {
            Document = doc,
            Pages = pages,
            ActiveGeminiModel = doc.ActiveGeminiModel ?? GetActiveModelName(),
            CorrectionRules = _correctionMemory != null
                ? await _correctionMemory.GetAllRulesAsync(cancellationToken)
                : new List<CorrectionRule>(),
            RawMarkdown = rawMd,
            RenderedMarkdownHtml = ExportService.RenderMarkdownToHtml(rawMd)
        };

        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> ExportExcel(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        var bytes = _excelExportService.ExportToExcel(doc, pages, excludeStruckCells: excludeStruck, imageFolder: imageFolder);
        var xlsxName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.xlsx";
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsxName);
    }

    [HttpGet]
    public async Task<IActionResult> ViewImage(int id, string fileName, bool download = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var safeName = Path.GetFileName(fileName);
        var fullPath = Path.Combine(GetImageFolderForStoredFile(doc.StoredFileName), safeName);
        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound("Extracted image was not found.");
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(fullPath, cancellationToken);
        return download
            ? File(bytes, "image/png", safeName)
            : File(bytes, "image/png");
    }

    [HttpGet]
    public async Task<IActionResult> ExportText(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(doc.RawExtractedText ?? string.Empty)).ToArray();
        var txtName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.txt";
        return File(bytes, "text/plain; charset=utf-8", txtName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportCsv(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var bytes = _exportService.ExportToCsv(pages, excludeStruck: excludeStruck, includePageHeaders: false);
        var csvName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.csv";
        return File(bytes, "text/csv; charset=utf-8", csvName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportPageClassificationJson(int id, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        var bytes = await SavePageClassificationJsonAsync(doc, pages, cancellationToken);
        var fileName = $"document_{doc.Id}_page_classification.json";
        return File(bytes, "application/json; charset=utf-8", fileName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportMarkdown(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var bytes = _exportService.ExportToMarkdown(doc, pages, excludeStruck: excludeStruck);
        var mdName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.md";
        return File(bytes, "text/markdown; charset=utf-8", mdName);
    }

    [HttpGet]
    public async Task<IActionResult> ViewFile(int id, bool download = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var fullPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound("Stored PDF file was not found on disk.");
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(fullPath, cancellationToken);
        return download
            ? File(bytes, "application/pdf", doc.OriginalFileName)
            : File(bytes, "application/pdf");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc != null)
        {
            var fullPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
            if (System.IO.File.Exists(fullPath))
            {
                System.IO.File.Delete(fullPath);
            }

            var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
            if (Directory.Exists(imageFolder))
            {
                Directory.Delete(imageFolder, recursive: true);
            }

            _db.PdfDocuments.Remove(doc);
            await _db.SaveChangesAsync(cancellationToken);
            TempData["Success"] = $"Deleted '{doc.OriginalFileName}'.";
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAll(CancellationToken cancellationToken)
    {
        var allDocs = await _db.PdfDocuments.ToListAsync(cancellationToken);
        if (allDocs.Count > 0)
        {
            _db.PdfDocuments.RemoveRange(allDocs);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var uploadFolder = GetUploadFolder();
        if (Directory.Exists(uploadFolder))
        {
            foreach (var file in Directory.GetFiles(uploadFolder))
            {
                System.IO.File.Delete(file);
            }
            var imagesDir = Path.Combine(uploadFolder, "ExtractedImages");
            if (Directory.Exists(imagesDir))
            {
                Directory.Delete(imagesDir, recursive: true);
            }
        }

        TempData["Success"] = "Cleared all uploaded PDFs and extracted data.";
        return RedirectToAction(nameof(Index));
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return Content("An unexpected error occurred while processing your request.");
    }

    private static void TryDeleteFileAndImages(string pdfPath, string imageFolder)
    {
        try
        {
            if (System.IO.File.Exists(pdfPath))
            {
                System.IO.File.Delete(pdfPath);
            }
            if (Directory.Exists(imageFolder))
            {
                Directory.Delete(imageFolder, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors
        }
    }

    private async Task CleanupStaleTempAndCacheFilesAsync(string uploadFolder, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(uploadFolder)) return;

            var cacheFile = Path.Combine(uploadFolder, "layout_patterns.json");
            if (System.IO.File.Exists(cacheFile))
            {
                System.IO.File.Delete(cacheFile);
            }

            var knownStoredFiles = await _db.PdfDocuments
                .Select(d => d.StoredFileName)
                .ToListAsync(cancellationToken);
            var knownSet = new HashSet<string>(knownStoredFiles, StringComparer.OrdinalIgnoreCase);
            var knownKeys = new HashSet<string>(
                knownStoredFiles.Select(f => f.Split('_')[0]),
                StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.GetFiles(uploadFolder))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(".gitkeep", StringComparison.OrdinalIgnoreCase)) continue;
                if (!knownSet.Contains(name))
                {
                    var age = DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(file);
                    if (age.TotalMinutes >= 10 || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        System.IO.File.Delete(file);
                    }
                }
            }

            var imagesRoot = Path.Combine(uploadFolder, "ExtractedImages");
            if (Directory.Exists(imagesRoot))
            {
                foreach (var dir in Directory.GetDirectories(imagesRoot))
                {
                    var key = Path.GetFileName(dir);
                    if (!knownKeys.Contains(key))
                    {
                        var age = DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir);
                        if (age.TotalMinutes >= 10)
                        {
                            Directory.Delete(dir, recursive: true);
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort stale file cleanup
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditCellAndLearn(
        int docId,
        int pageNumber,
        int rowIndex,
        int colIndex,
        string? newText,
        string? quickAction,
        int mergeCount = 2,
        bool learnRule = true,
        CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return BadRequest("Unable to read stored page grid.");
        }

        var page = pages.FirstOrDefault(p => p.PageNumber == pageNumber) ?? pages.FirstOrDefault();
        if (page?.TableRows == null || rowIndex < 0 || rowIndex >= page.TableRows.Count)
        {
            TempData["Warning"] = "Target cell row was out of range.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        // Map visible trimmed column index back to raw TableRows column index
        CsvExportService.BuildNormalizedCsvRows(page, includeImageColumns: true, out var colMap);
        int rawCol = (colMap != null && colIndex >= 0 && colIndex < colMap.Length) ? colMap[colIndex] : colIndex;
        var row = page.TableRows[rowIndex];
        if (rawCol < 0 || rawCol >= row.Count)
        {
            TempData["Warning"] = "Target cell column was out of range.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        string oldRaw = row[rawCol] ?? string.Empty;
        string updatedRaw = PdfPigStrikethroughService.NormalizeCellText(newText ?? oldRaw);
        string? colHeader = (page.TableRows.Count > 0 && rawCol < page.TableRows[0].Count)
            ? page.TableRows[0][rawCol].Replace("~~", "").Trim()
            : null;
        string? colFilter = !string.IsNullOrWhiteSpace(colHeader) ? colHeader : $"Col {rawCol + 1}";

        page.MergedRanges ??= new List<MergedCellRange>();
        page.CenteredRows ??= new List<int>();
        page.CenteredColumns ??= new List<int>();

        CorrectionRule? learned = null;
        string actionStatus = "Updated cell";

        switch (quickAction)
        {
            case "merge_center_right":
            case "merge_right":
            {
                bool center = quickAction == "merge_center_right";
                int span = Math.Max(1, Math.Min(row.Count - rawCol, mergeCount));
                // Expand across contiguous trailing empty cells if mergeCount <= 1
                if (mergeCount <= 1)
                {
                    span = 1;
                    while (rawCol + span < row.Count && string.IsNullOrWhiteSpace(row[rawCol + span])) span++;
                }
                else
                {
                    bool anchorEdited = !string.IsNullOrWhiteSpace(newText) && updatedRaw != oldRaw;
                    var parts = new List<string>();
                    string firstVal = anchorEdited ? updatedRaw : row[rawCol];
                    if (!string.IsNullOrWhiteSpace(firstVal)) parts.Add(firstVal.Trim());
                    for (int k = rawCol + 1; k < rawCol + span; k++)
                    {
                        if (!anchorEdited && !string.IsNullOrWhiteSpace(row[k]))
                        {
                            parts.Add(row[k].Trim());
                        }
                        row[k] = string.Empty;
                    }
                    updatedRaw = parts.Count > 0
                        ? PdfPigStrikethroughService.NormalizeCellText(string.Join(" ", parts))
                        : string.Empty;
                }
                row[rawCol] = updatedRaw;
                page.MergedRanges.RemoveAll(m => m.Row == rowIndex && m.Col >= rawCol && m.Col < rawCol + span);
                page.MergedRanges.Add(new MergedCellRange(rowIndex, rawCol, 1, Math.Max(1, span), center));
                actionStatus = center ? $"Merged {span} cell(s) & centered" : $"Merged {span} cell(s)";

                if (learnRule && _correctionMemory != null && !string.IsNullOrWhiteSpace(updatedRaw.Replace("~~", "")))
                {
                    learned = await _correctionMemory.LearnFromCellEditAsync(
                        null,
                        updatedRaw,
                        span.ToString(),
                        center ? CorrectionRuleType.MergeAndCenterBlock : CorrectionRuleType.MergeCells,
                        explicitFind: updatedRaw.Replace("~~", "").Trim(),
                        explicitReplace: span.ToString(),
                        cancellationToken: cancellationToken);
                }
                break;
            }
            case "center_row":
            {
                if (!page.CenteredRows.Contains(rowIndex)) page.CenteredRows.Add(rowIndex);
                actionStatus = $"Centered row {rowIndex + 1}";
                if (learnRule && _correctionMemory != null && !string.IsNullOrWhiteSpace(updatedRaw.Replace("~~", "")))
                {
                    learned = await _correctionMemory.LearnFromCellEditAsync(
                        null,
                        updatedRaw,
                        string.Empty,
                        CorrectionRuleType.CenterAlignRow,
                        explicitFind: updatedRaw.Replace("~~", "").Trim(),
                        cancellationToken: cancellationToken);
                }
                break;
            }
            case "center_col":
            {
                if (!page.CenteredColumns.Contains(rawCol)) page.CenteredColumns.Add(rawCol);
                actionStatus = $"Centered column {colFilter}";
                if (learnRule && _correctionMemory != null && !string.IsNullOrWhiteSpace(colHeader))
                {
                    learned = await _correctionMemory.LearnFromCellEditAsync(
                        colHeader,
                        colHeader,
                        string.Empty,
                        CorrectionRuleType.CenterAlignColumn,
                        explicitFind: colHeader,
                        cancellationToken: cancellationToken);
                }
                break;
            }
            case "toggle_strike":
            {
                bool wasStruck = oldRaw.Contains("~~");
                updatedRaw = wasStruck
                    ? PdfPigStrikethroughService.NormalizeCellText(oldRaw.Replace("~~", ""))
                    : PdfPigStrikethroughService.NormalizeCellText($"~~{oldRaw.Trim()}~~");
                row[rawCol] = updatedRaw;
                actionStatus = wasStruck ? "Removed strikethrough" : "Marked strikethrough";
                if (learnRule && _correctionMemory != null)
                {
                    learned = await _correctionMemory.LearnFromCellEditAsync(
                        rowIndex == 0 ? null : colFilter,
                        oldRaw,
                        updatedRaw,
                        wasStruck ? CorrectionRuleType.ForcePlain : CorrectionRuleType.ForceStrike,
                        explicitFind: updatedRaw.Replace("~~", "").Trim(),
                        cancellationToken: cancellationToken);
                }
                break;
            }
            default:
            {
                row[rawCol] = updatedRaw;
                if (learnRule && _correctionMemory != null && oldRaw != updatedRaw)
                {
                    var rType = rowIndex == 0 ? CorrectionRuleType.RenameHeader : CorrectionRuleType.ReplaceText;
                    learned = await _correctionMemory.LearnFromCellEditAsync(
                        rowIndex == 0 ? null : colFilter,
                        oldRaw,
                        updatedRaw,
                        rType,
                        cancellationToken: cancellationToken);
                }
                break;
            }
        }

        var pageSb = new StringBuilder();
        foreach (var pr in page.TableRows)
        {
            int last = pr.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (last >= 0) pageSb.AppendLine(string.Join(" | ", pr.Take(last + 1)));
        }
        page.Content = pageSb.ToString().Trim();
        page.WordCount = page.TableRows
            .SelectMany(r => r)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Sum(c => c.Replace("~~", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        doc.PageTextsJson = JsonSerializer.Serialize(pages);
        doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
        await _db.SaveChangesAsync(cancellationToken);

        TempData["Success"] = learned != null
            ? $"{actionStatus} & auto-learned rule: '{learned.FindText}'{(string.IsNullOrEmpty(learned.ReplaceWith) ? "" : $" → '{learned.ReplaceWith}'")}'."
            : $"{actionStatus}.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveCorrectionRule(
        int docId,
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(findText))
        {
            TempData["Warning"] = "Rule text cannot be empty.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        if (ruleType >= CorrectionRuleType.MoveRowUp)
        {
            replaceWith = int.TryParse(replaceWith?.Trim(), out int steps) && steps > 0
                ? steps.ToString()
                : "1";
        }

        _db.CorrectionRules.Add(new CorrectionRule
        {
            RuleType = ruleType,
            ColumnFilter = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim(),
            FindText = findText.Trim(),
            ReplaceWith = replaceWith,
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        int hits = await ApplyCorrectionsAndSaveDocumentAsync(docId, cancellationToken);
        TempData["Success"] = $"Saved Correction Memory rule and applied {hits} fix(es) to this document.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleCorrectionRule(int id, int docId, CancellationToken cancellationToken)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule != null)
        {
            rule.Enabled = !rule.Enabled;
            await _db.SaveChangesAsync(cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCorrectionRule(int id, int docId, CancellationToken cancellationToken)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule != null)
        {
            _db.CorrectionRules.Remove(rule);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReapplyCorrections(int id, CancellationToken cancellationToken)
    {
        int hits = await ApplyCorrectionsAndSaveDocumentAsync(id, cancellationToken);
        TempData["Success"] = hits > 0
            ? $"Re-applied Correction Memory rules: {hits} cell(s) updated."
            : "All enabled Correction Memory rules checked — no further changes needed.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<int> ApplyCorrectionsAndSaveDocumentAsync(int docId, CancellationToken cancellationToken)
    {
        if (_correctionMemory == null) return 0;

        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return 0;

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return 0;
        }

        int hits = await _correctionMemory.ApplyEnabledRulesAsync(pages, cancellationToken);
        if (hits > 0)
        {
            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
    }

    private static string BuildRawTextFromPages(IList<PdfPageContent> pages, string fallbackText)
    {
        if (pages == null || pages.Count == 0) return fallbackText;
        var sb = new StringBuilder();
        foreach (var p in pages)
        {
            sb.AppendLine($"=== PAGE {p.PageNumber} ({p.ExtractionType}) ===");
            sb.AppendLine(p.Content);
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }
}
