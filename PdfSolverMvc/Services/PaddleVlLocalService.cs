using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDFtoImage;
using PdfSolverMvc.Models;
using SkiaSharp;

namespace PdfSolverMvc.Services;

/// <summary>
/// Additive local Vision-Language grid and aligned-text enhancement service backed by
/// PaddleOCR-VL-1.8-GGUF (via llama.cpp auto-managed <c>llama-server</c> or direct <c>llama-mtmd-cli</c>).
/// Runs completely inside the PdfSolverMvc application lifecycle with no separate terminal or Python needed.
/// </summary>
public sealed class PaddleVlLocalService : IPaddleVlLocalService, IDisposable
{
    private const string DefaultServerUrl = "http://127.0.0.1:8118/v1";
    private const string DefaultModelAlias = "PaddleOCR-VL-1.8-0.9B";
    private const string HfModelUrl = "https://huggingface.co/PaddlePaddle/PaddleOCR-VL-1.8-GGUF/resolve/main/PaddleOCR-VL-1.8-GGUF.gguf?download=true";
    private const string HfMmprojUrl = "https://huggingface.co/PaddlePaddle/PaddleOCR-VL-1.8-GGUF/resolve/main/PaddleOCR-VL-1.8-GGUF-mmproj.gguf?download=true";
    private const string LlamaCppReleasesApi = "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=5";

    private static readonly Regex TableBlockRegex = new(@"<table\b[^>]*>.*?</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RowRegex = new(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CellRegex = new(@"<(td|th)\b([^>]*)>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ColSpanRegex = new(@"colspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RowSpanRegex = new(@"rowspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BrTagRegex = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceSplitRegex = new(@"\s{2,}|\t+", RegexOptions.Compiled);
    private static readonly Regex MarkdownDividerRegex = new(@"^[\s\|:\-]+$", RegexOptions.Compiled);
    private static readonly Regex OtslTokenRegex = new(@"<(fcel|ecel|lcel|ucel|xcel)>([^<]*)", RegexOptions.Compiled);
    private static readonly Regex InlineLatexRegex = new(@"\\\((.*?)\\\)", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AlnumEmDashRegex = new(@"(?<=[A-Z0-9])\s*[—–]\s*(?=[A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotesBleedTokenRegex = new(@"^(?:TOG|EL\.?\s*\+?[\d\.\*]+M?|0\d\.\d{3}M)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<PaddleVlLocalService> _logger;
    private readonly bool _enabled;
    private readonly bool _autoStartServer;
    private readonly string _modelDirectory;
    private readonly string _preferredModelName;
    private readonly string _preferredMmprojName;
    private readonly string? _configuredCliPath;
    private readonly string _toolsDir;
    private readonly string _serverUrl;
    private readonly string _modelAlias;
    private readonly int _renderDpi;
    private readonly int _timeoutSeconds;
    private readonly int _threads;
    private readonly int _maxTokens;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private string? _modelPath;
    private string? _mmprojPath;
    private string? _cliExecutablePath;
    private string? _serverExecutablePath;
    private Process? _managedServerProcess;
    private DateTime _lastServerProbeUtc = DateTime.MinValue;
    private bool _lastServerReachable;
    private bool _disposed;

    public PaddleVlLocalService(
        HttpClient httpClient,
        IConfiguration configuration,
        IWebHostEnvironment env,
        ILogger<PaddleVlLocalService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        var section = configuration.GetSection("PaddleVl");
        _enabled = section.GetValue<bool?>("Enabled") ?? true;
        _autoStartServer = section.GetValue<bool?>("AutoStartServer") ?? true;

        var configuredDir = section["ModelDirectory"] ?? Path.Combine("Models", "PaddleOCR-VL-1.8-GGUF");
        _modelDirectory = Path.IsPathRooted(configuredDir)
            ? configuredDir
            : Path.Combine(env.ContentRootPath, configuredDir);

        _preferredModelName = section["ModelFileName"] ?? "PaddleOCR-VL-1.8-GGUF.gguf";
        _preferredMmprojName = section["MmprojFileName"] ?? "PaddleOCR-VL-1.8-GGUF-mmproj.gguf";
        _configuredCliPath = section["CliExecutablePath"];
        _toolsDir = Path.Combine(env.ContentRootPath, "Tools", "llama.cpp");

        RefreshDiscoveredArtifacts();

        _serverUrl = (section["ServerUrl"] ?? DefaultServerUrl).Trim().TrimEnd('/');
        _modelAlias = string.IsNullOrWhiteSpace(section["ModelAlias"]) ? DefaultModelAlias : section["ModelAlias"]!.Trim();
        _renderDpi = Math.Clamp(section.GetValue<int?>("RenderDpi") ?? 170, 120, 260);
        _timeoutSeconds = Math.Clamp(section.GetValue<int?>("TimeoutSeconds") ?? 120, 15, 600);
        _threads = Math.Clamp(section.GetValue<int?>("Threads") ?? Math.Clamp(Environment.ProcessorCount - 1, 2, 8), 1, 32);
        _maxTokens = Math.Clamp(section.GetValue<int?>("MaxTokens") ?? 4096, 512, 16384);
        _httpClient.Timeout = TimeSpan.FromMinutes(30);
    }

    public bool HasLocalWeights =>
        !string.IsNullOrWhiteSpace(_modelPath) &&
        !string.IsNullOrWhiteSpace(_mmprojPath);

    public bool HasManagedServerArtifacts =>
        _enabled &&
        HasLocalWeights &&
        !string.IsNullOrWhiteSpace(_serverExecutablePath);

    public bool HasLocalCliArtifacts =>
        _enabled &&
        HasLocalWeights &&
        !string.IsNullOrWhiteSpace(_cliExecutablePath);

    public bool IsConfigured =>
        HasManagedServerArtifacts ||
        HasLocalCliArtifacts ||
        (_enabled && !string.IsNullOrWhiteSpace(_serverUrl) && _lastServerReachable);

    public string BackendDescription
    {
        get
        {
            if (!_enabled) return "Disabled";
            if (_managedServerProcess is { HasExited: false } || _lastServerReachable)
                return $"PaddleOCR-VL-1.8-GGUF (In-App Server @ {_serverUrl})";
            if (HasManagedServerArtifacts)
                return "PaddleOCR-VL-1.8-GGUF (Auto-Start Ready Inside App)";
            if (HasLocalCliArtifacts)
                return $"PaddleOCR-VL-1.8-GGUF (In-App CLI: {Path.GetFileName(_cliExecutablePath)})";
            return "Not installed yet (click Install & Auto-Start in Engine Status modal)";
        }
    }

    private void RefreshDiscoveredArtifacts()
    {
        (_modelPath, _mmprojPath) = ResolveGgufArtifacts(_modelDirectory, _preferredModelName, _preferredMmprojName);
        _cliExecutablePath = FindLlamaCliBinary(
            _configuredCliPath,
            _modelDirectory,
            _toolsDir,
            AppContext.BaseDirectory);
        _serverExecutablePath = FindLlamaServerBinary(
            _modelDirectory,
            _toolsDir,
            AppContext.BaseDirectory);
    }

    public async Task EnsureRuntimeStartedAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled || !_autoStartServer || !HasManagedServerArtifacts)
        {
            return;
        }

        if (await ProbeServerAsync(cancellationToken))
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_managedServerProcess is { HasExited: false } && await ProbeServerAsync(cancellationToken))
            {
                return;
            }

            RefreshDiscoveredArtifacts();
            if (string.IsNullOrWhiteSpace(_serverExecutablePath) ||
                string.IsNullOrWhiteSpace(_modelPath) ||
                string.IsNullOrWhiteSpace(_mmprojPath))
            {
                return;
            }

            if (!Uri.TryCreate(_serverUrl, UriKind.Absolute, out var serverUri))
            {
                return;
            }

            int port = serverUri.Port > 0 ? serverUri.Port : 8118;
            ProcessStartInfo BuildServerPsi(bool cpuFallback)
            {
                var serverPsi = new ProcessStartInfo(_serverExecutablePath)
                {
                    WorkingDirectory = Path.GetDirectoryName(_serverExecutablePath) ?? _modelDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                serverPsi.ArgumentList.Add("--model");
                serverPsi.ArgumentList.Add(_modelPath);
                serverPsi.ArgumentList.Add("--mmproj");
                serverPsi.ArgumentList.Add(_mmprojPath);
                serverPsi.ArgumentList.Add("--alias");
                serverPsi.ArgumentList.Add(_modelAlias);
                serverPsi.ArgumentList.Add("--host");
                serverPsi.ArgumentList.Add("127.0.0.1");
                serverPsi.ArgumentList.Add("--port");
                serverPsi.ArgumentList.Add(port.ToString());
                serverPsi.ArgumentList.Add("--ctx-size");
                serverPsi.ArgumentList.Add("2048");
                serverPsi.ArgumentList.Add("--threads");
                serverPsi.ArgumentList.Add(_threads.ToString());
                serverPsi.ArgumentList.Add("--parallel");
                serverPsi.ArgumentList.Add("1");
                serverPsi.ArgumentList.Add("--jinja");
                if (cpuFallback)
                {
                    serverPsi.ArgumentList.Add("--device");
                    serverPsi.ArgumentList.Add("none");
                    serverPsi.ArgumentList.Add("--no-mmproj-offload");
                }
                return serverPsi;
            }

            foreach (bool cpuFallback in new[] { false, true })
            {
                _logger.LogInformation("Starting managed in-app PaddleOCR-VL-1.8-GGUF runtime on 127.0.0.1:{Port} (cpuFallback={CpuFallback})...", port, cpuFallback);
                _managedServerProcess = Process.Start(BuildServerPsi(cpuFallback));
                if (_managedServerProcess == null)
                {
                    return;
                }

                _managedServerProcess.BeginOutputReadLine();
                _managedServerProcess.BeginErrorReadLine();

                // Wait up to 25 seconds for GGUF weights to finish loading into RAM
                for (int attempt = 0; attempt < 50; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_managedServerProcess.HasExited)
                    {
                        _logger.LogWarning("Managed PaddleOCR-VL-1.8-GGUF server exited early with code {Code}", _managedServerProcess.ExitCode);
                        try { _managedServerProcess.Kill(entireProcessTree: true); } catch { }
                        _managedServerProcess.Dispose();
                        _managedServerProcess = null;
                        break;
                    }

                    _lastServerProbeUtc = DateTime.MinValue;
                    if (await ProbeServerAsync(cancellationToken))
                    {
                        _logger.LogInformation("PaddleOCR-VL-1.8-GGUF in-app server is online.");
                        return;
                    }

                    await Task.Delay(500, cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not auto-start managed PaddleOCR-VL-1.8-GGUF runtime.");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<(bool Success, string Message)> InstallLocalRuntimeAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return (false, "PaddleVl is disabled in configuration.");
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_modelDirectory);

            // 1. Download GGUF weights + multimodal projector if missing
            RefreshDiscoveredArtifacts();
            if (string.IsNullOrWhiteSpace(_modelPath))
            {
                var targetModel = Path.Combine(_modelDirectory, _preferredModelName);
                await DownloadFileAtomicAsync(HfModelUrl, targetModel, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(_mmprojPath))
            {
                var targetMmproj = Path.Combine(_modelDirectory, _preferredMmprojName);
                await DownloadFileAtomicAsync(HfMmprojUrl, targetMmproj, cancellationToken);
            }

            // 2. Download official Windows llama.cpp binaries if neither llama-server nor llama-mtmd-cli exists
            RefreshDiscoveredArtifacts();
            if (string.IsNullOrWhiteSpace(_serverExecutablePath) && string.IsNullOrWhiteSpace(_cliExecutablePath))
            {
                await DownloadAndExtractLlamaCppWindowsAsync(_modelDirectory, cancellationToken);
            }

            RefreshDiscoveredArtifacts();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to download PaddleOCR-VL-1.8-GGUF runtime into {Dir}", _modelDirectory);
            return (false, $"Install failed: {ex.Message}");
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (!HasManagedServerArtifacts && !HasLocalCliArtifacts)
        {
            return (false, $"Files were not detected cleanly in {_modelDirectory}.");
        }

        await EnsureRuntimeStartedAsync(cancellationToken);
        bool serverUp = await ProbeServerAsync(cancellationToken);
        return (true, serverUp
            ? "PaddleOCR-VL-1.8-GGUF installed and started automatically inside the app."
            : "PaddleOCR-VL-1.8-GGUF installed locally inside Models/PaddleOCR-VL-1.8-GGUF.");
    }

    public void StopManagedServer()
    {
        try
        {
            if (_managedServerProcess is { HasExited: false })
            {
                _logger.LogInformation("Stopping managed PaddleOCR-VL-1.8-GGUF runtime...");
                _managedServerProcess.Kill(entireProcessTree: true);
                _managedServerProcess.WaitForExit(3000);
            }
        }
        catch
        {
            // Ignore shutdown kill errors
        }
        finally
        {
            _managedServerProcess?.Dispose();
            _managedServerProcess = null;
            _lastServerReachable = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopManagedServer();
        _lifecycleGate.Dispose();
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled) return false;
        if (await ProbeServerAsync(cancellationToken)) return true;

        if (_autoStartServer && HasManagedServerArtifacts)
        {
            await EnsureRuntimeStartedAsync(cancellationToken);
            if (await ProbeServerAsync(cancellationToken)) return true;
        }

        return HasLocalCliArtifacts;
    }

    public async Task<PaddleVlExtractionResult> EnhanceGridAndAlignedTextAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "PDF file not found or PaddleVL disabled.");
        }

        try
        {
            byte[] pngBytes = await RenderPagePngAsync(pdfFilePath, zeroBasedPageIndex, _renderDpi, cancellationToken);
            return await EnhanceImageCropAsync(pngBytes, taskPrompt, maxTokensOverride, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PaddleOCR-VL-1.8-GGUF page rendering failed on page {Page}", zeroBasedPageIndex + 1);
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: ex.Message);
        }
    }

    public async Task<PaddleVlExtractionResult> ExtractPageAloneAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        UglyToad.PdfPig.Content.Page? cadGeometryPage = null,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "PDF file not found or PaddleVL disabled.");
        }

        // For giant A1/A0 CAD drawings, crop perimeter & stacked sub-tables sharply via vector frame coordinates
        // so dense tables & general notes stay crisp instead of getting blurred in a full-sheet downscale.
        if (cadGeometryPage != null && CadDrawingOcrExtractor.IsLargeCadSheet(cadGeometryPage))
        {
            var panels = CadDrawingOcrExtractor.DetectCadPanelRects(cadGeometryPage, splitUpperLeftSubTables: true);
            if (panels.Count >= 3)
            {
                try
                {
                    int sheetDpi = (int)Math.Clamp(Math.Round(4200.0 * 72.0 / Math.Max(cadGeometryPage.Width, cadGeometryPage.Height)), 110, 150);
                    using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
                    using var fullBmp = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: sheetDpi));
#pragma warning restore CA1416

                    var upperLeftRows = new List<List<string>>();
                    var upperLeftMerges = new List<MergedCellRange>();
                    var upperRightRows = new List<List<string>>();
                    var bottomPanels = new List<(List<List<string>> Rows, List<MergedCellRange> Merges)>();
                    string backendUsed = "PaddleOCR-VL-1.8-GGUF";

                    foreach (var panel in panels)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        double insetLeftPt = panel.IsNotes ? 3.0 : 0.0;
                        var cropPng = CropPanelPng(fullBmp, cadGeometryPage, panel, insetLeftPt);
                        if (cropPng == null || cropPng.Length == 0) continue;

                        string prompt = panel.IsNotes ? "OCR:" : "Table Recognition:";
                        var panelRes = await EnhanceImageCropAsync(cropPng, prompt, maxTokensOverride: null, cancellationToken);
                        if (!panelRes.Success || panelRes.TableRows.Count == 0) continue;

                        backendUsed = panelRes.BackendUsed;
                        if (panel.Name.Equals("UpperLeft", StringComparison.OrdinalIgnoreCase))
                        {
                            int rowOffset = upperLeftRows.Count;
                            upperLeftRows.AddRange(panelRes.TableRows);
                            if (panelRes.MergedRanges.Count > 0)
                            {
                                upperLeftMerges.AddRange(panelRes.MergedRanges.Select(m => m with { Row = m.Row + rowOffset }));
                            }
                        }
                        else if (panel.IsNotes)
                        {
                            upperRightRows = CleanCadNotesBleedRows(panelRes.TableRows);
                        }
                        else
                        {
                            var cleanedRows = CleanCadBomLeadBleedRows(panelRes.TableRows, panelRes.MergedRanges, out var cleanedMerges);
                            bottomPanels.Add((cleanedRows, cleanedMerges));
                        }
                    }

                    CadDrawingOcrExtractor.AssembleCadPanelsFromExternal(
                        upperLeftRows, upperLeftMerges, upperRightRows, bottomPanels,
                        out var combinedRows, out var combinedMerges);

                    if (combinedRows.Count > 0)
                    {
                        var sb = new StringBuilder();
                        foreach (var row in combinedRows)
                        {
                            int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
                            if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
                        }
                        var aligned = sb.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(aligned))
                        {
                            return new PaddleVlExtractionResult(
                                true,
                                aligned,
                                combinedRows,
                                combinedMerges,
                                backendUsed,
                                Message: $"Extracted CAD sheet panels solely via PaddleOCR-VL-1.8-GGUF ({backendUsed}, {panels.Count} panels, {combinedRows.Count} rows).");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "CAD panel-crop PaddleOCR-VL extraction fell back to full-page mode on page {Page}", zeroBasedPageIndex + 1);
                }
            }
        }

        return await EnhanceGridAndAlignedTextAsync(pdfFilePath, zeroBasedPageIndex, "Table Recognition:", null, cancellationToken);
    }

    private static byte[]? CropPanelPng(
        SKBitmap fullBmp,
        UglyToad.PdfPig.Content.Page page,
        CadDrawingOcrExtractor.CadPanelRect panel,
        double insetLeftPt = 0.0)
    {
        if (fullBmp.Width <= 0 || fullBmp.Height <= 0 || page.Width <= 0 || page.Height <= 0) return null;

        double sx = fullBmp.Width / page.Width;
        double sy = fullBmp.Height / page.Height;
        int x1 = Math.Clamp((int)Math.Floor((panel.Left + insetLeftPt) * sx), 0, fullBmp.Width - 2);
        int x2 = Math.Clamp((int)Math.Ceiling(panel.Right * sx), x1 + 2, fullBmp.Width);
        int y1 = Math.Clamp((int)Math.Floor((page.Height - panel.Top) * sy), 0, fullBmp.Height - 2);
        int y2 = Math.Clamp((int)Math.Ceiling((page.Height - panel.Bottom) * sy), y1 + 2, fullBmp.Height);

        int w = x2 - x1;
        int h = y2 - y1;
        if (w < 16 || h < 16) return null;

        double scale = Math.Min(1.5, Math.Min(1600.0 / w, 1600.0 / h));
        int outW = Math.Max(32, (int)Math.Round(w * scale));
        int outH = Math.Max(32, (int)Math.Round(h * scale));

        using var outBmp = new SKBitmap(outW, outH);
        using (var canvas = new SKCanvas(outBmp))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(fullBmp, new SKRectI(x1, y1, x2, y2), new SKRect(0, 0, outW, outH));
        }
        using var data = outBmp.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    public async Task<PaddleVlExtractionResult> EnhanceRegionCropAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        double leftPt,
        double bottomPt,
        double rightPt,
        double topPt,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "PDF file not found or PaddleVL disabled.");
        }

        try
        {
            double pageW;
            double pageH;
            using (var doc = UglyToad.PdfPig.PdfDocument.Open(pdfFilePath, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true }))
            {
                if (zeroBasedPageIndex < 0 || zeroBasedPageIndex >= doc.NumberOfPages)
                {
                    return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "Page index out of range.");
                }
                var p = doc.GetPage(zeroBasedPageIndex + 1);
                pageW = p.Width;
                pageH = p.Height;
            }

            if (pageW <= 0 || pageH <= 0)
            {
                return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "Invalid PDF page dimensions.");
            }

            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var fullBmp = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: 155));
#pragma warning restore CA1416

            double sx = fullBmp.Width / pageW;
            double sy = fullBmp.Height / pageH;
            double clampedLeft = Math.Clamp(leftPt, 0, pageW - 4);
            double clampedRight = Math.Clamp(rightPt, clampedLeft + 4, pageW);
            double clampedBottom = Math.Clamp(bottomPt, 0, pageH - 4);
            double clampedTop = Math.Clamp(topPt, clampedBottom + 4, pageH);

            int x1 = Math.Clamp((int)Math.Floor(clampedLeft * sx), 0, Math.Max(0, fullBmp.Width - 2));
            int x2 = Math.Clamp((int)Math.Ceiling(clampedRight * sx), x1 + 2, fullBmp.Width);
            int y1 = Math.Clamp((int)Math.Floor((pageH - clampedTop) * sy), 0, Math.Max(0, fullBmp.Height - 2));
            int y2 = Math.Clamp((int)Math.Ceiling((pageH - clampedBottom) * sy), y1 + 2, fullBmp.Height);

            int w = x2 - x1;
            int h = y2 - y1;
            if (w < 16 || h < 16)
            {
                return await EnhanceGridAndAlignedTextAsync(pdfFilePath, zeroBasedPageIndex, taskPrompt, maxTokensOverride, cancellationToken);
            }

            double scale = Math.Min(1.0, 1280.0 / Math.Max(w, h));
            int outW = Math.Max(32, (int)Math.Round(w * scale));
            int outH = Math.Max(32, (int)Math.Round(h * scale));

            using var cropBmp = new SKBitmap(outW, outH);
            using (var canvas = new SKCanvas(cropBmp))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(fullBmp, new SKRectI(x1, y1, x2, y2), new SKRect(0, 0, outW, outH));
            }
            using var encoded = cropBmp.Encode(SKEncodedImageFormat.Png, 95);
            return await EnhanceImageCropAsync(encoded.ToArray(), taskPrompt, maxTokensOverride ?? 512, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "PaddleOCR-VL-1.8-GGUF region crop failed on page {Page}", zeroBasedPageIndex + 1);
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: ex.Message);
        }
    }

    public async Task<PaddleVlExtractionResult> EnhanceImageCropAsync(
        byte[] pngBytes,
        string taskPrompt = "Table Recognition:",
        int? maxTokensOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!_enabled || pngBytes == null || pngBytes.Length == 0)
        {
            return new PaddleVlExtractionResult(false, string.Empty, new(), new(), "None", Message: "Image payload is empty or PaddleVL is disabled.");
        }

        string prompt = string.IsNullOrWhiteSpace(taskPrompt) ? "Table Recognition:" : taskPrompt.Trim();
        string? rawText = null;
        string backendUsed = "None";

        if (!await ProbeServerAsync(cancellationToken) && _autoStartServer && HasManagedServerArtifacts)
        {
            await EnsureRuntimeStartedAsync(cancellationToken);
        }

        if (await ProbeServerAsync(cancellationToken))
        {
            rawText = await RunLlamaServerAsync(pngBytes, prompt, maxTokensOverride, cancellationToken);
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                backendUsed = _managedServerProcess is { HasExited: false } ? "in-app-server" : "llama-server";
            }
        }

        if (string.IsNullOrWhiteSpace(rawText) && HasLocalCliArtifacts)
        {
            rawText = await RunLlamaCliAsync(pngBytes, prompt, maxTokensOverride, cancellationToken);
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                backendUsed = "llama-mtmd-cli";
            }
        }

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new PaddleVlExtractionResult(
                false,
                string.Empty,
                new(),
                new(),
                backendUsed,
                Message: "No output returned by PaddleOCR-VL-1.8-GGUF.");
        }

        var (rows, merged, alignedText) = ParseStructuredOutput(rawText);
        if (rows.Count == 0 || string.IsNullOrWhiteSpace(alignedText))
        {
            return new PaddleVlExtractionResult(
                false,
                string.Empty,
                new(),
                new(),
                backendUsed,
                rawText,
                "PaddleOCR-VL-1.8-GGUF output did not contain structured rows.");
        }

        return new PaddleVlExtractionResult(
            true,
            alignedText,
            rows,
            merged,
            backendUsed,
            rawText,
            $"Grid & aligned text refined via PaddleOCR-VL-1.8-GGUF ({backendUsed}, {rows.Count} rows).");
    }

    internal static (string? ModelPath, string? MmprojPath) ResolveGgufArtifacts(
        string directory,
        string? preferredModelName = null,
        string? preferredMmprojName = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return (null, null);
        }

        string? modelPath = null;
        string? mmprojPath = null;

        if (!string.IsNullOrWhiteSpace(preferredModelName))
        {
            var candidate = Path.Combine(directory, preferredModelName.Trim());
            if (File.Exists(candidate)) modelPath = candidate;
        }

        if (!string.IsNullOrWhiteSpace(preferredMmprojName))
        {
            var candidate = Path.Combine(directory, preferredMmprojName.Trim());
            if (File.Exists(candidate)) mmprojPath = candidate;
        }

        var allGgufs = Directory.GetFiles(directory, "*.gguf", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        mmprojPath ??= allGgufs.FirstOrDefault(f =>
            Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase));

        modelPath ??= allGgufs.FirstOrDefault(f =>
        {
            var name = Path.GetFileName(f);
            return !name.Contains("mmproj", StringComparison.OrdinalIgnoreCase) &&
                   name.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase);
        }) ?? allGgufs.FirstOrDefault(f =>
            !Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase));

        return (modelPath, mmprojPath);
    }

    internal static string? FindLlamaServerBinary(
        string? modelDir = null,
        string? toolsDir = null,
        string? appBaseDir = null,
        string? pathEnvOverride = null)
    {
        bool isWindows = pathEnvOverride == null
            ? OperatingSystem.IsWindows()
            : pathEnvOverride.Contains(';') || pathEnvOverride.Contains('\\');

        string[] exeNames = isWindows
            ? ["llama-server.exe", "llama-server"]
            : ["llama-server"];

        return SearchExecutable(exeNames, [modelDir, toolsDir, appBaseDir], pathEnvOverride, isWindows);
    }

    internal static string? FindLlamaCliBinary(
        string? explicitPath = null,
        string? modelDir = null,
        string? toolsDir = null,
        string? appBaseDir = null,
        string? pathEnvOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return explicitPath;
        }

        bool isWindows = pathEnvOverride == null
            ? OperatingSystem.IsWindows()
            : pathEnvOverride.Contains(';') || pathEnvOverride.Contains('\\');

        string[] exeNames = isWindows
            ? ["llama-mtmd-cli.exe", "llama-cli.exe", "llama-mtmd-cli", "llama-cli"]
            : ["llama-mtmd-cli", "llama-cli"];

        return SearchExecutable(exeNames, [modelDir, toolsDir, appBaseDir], pathEnvOverride, isWindows);
    }

    private static string? SearchExecutable(
        string[] exeNames,
        string?[] candidateDirs,
        string? pathEnvOverride,
        bool isWindows)
    {
        if (pathEnvOverride == null)
        {
            foreach (var dir in candidateDirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                foreach (var exe in exeNames)
                {
                    var candidate = Path.Combine(dir, exe);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }

        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            char sep = isWindows ? ';' : Path.PathSeparator;
            foreach (var rawDir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var dir = rawDir.Trim('"');
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    foreach (var exe in exeNames)
                    {
                        var candidate = Path.Combine(dir, exe);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                catch
                {
                    // Ignore invalid PATH segments
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Parses HTML table markup (including rowspan/colspan), Markdown pipe tables,
    /// or space/tab-aligned plain text returned by PaddleOCR-VL-1.8-GGUF into a normalized grid.
    /// </summary>
    internal static (List<List<string>> TableRows, List<MergedCellRange> MergedRanges, string AlignedText) ParseStructuredOutput(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return (new(), new(), string.Empty);
        }

        string cleaned = StripOuterCodeFence(rawOutput.Trim());
        var allRows = new List<List<string>>();
        var allMerges = new List<MergedCellRange>();

        if (TryParseOtslTable(cleaned, out var otslRows, out var otslMerges))
        {
            allRows.AddRange(otslRows);
            allMerges.AddRange(otslMerges);
        }
        else if (TableBlockRegex.Matches(cleaned) is { Count: > 0 } htmlMatches)
        {
            foreach (Match tableMatch in htmlMatches)
            {
                var (tRows, tMerges) = ParseHtmlTableWithSpans(tableMatch.Value);
                if (tRows.Count == 0) continue;

                int rowOffset = allRows.Count;
                allRows.AddRange(tRows);
                allMerges.AddRange(tMerges.Select(m => m with { Row = m.Row + rowOffset }));
            }
        }
        else if (cleaned.Contains("<tr", StringComparison.OrdinalIgnoreCase))
        {
            var (tRows, tMerges) = ParseHtmlTableWithSpans(cleaned);
            allRows.AddRange(tRows);
            allMerges.AddRange(tMerges);
        }
        else if (LooksLikeMarkdownTable(cleaned))
        {
            allRows.AddRange(ParseMarkdownPipeTable(cleaned));
        }
        else
        {
            allRows.AddRange(ParseAlignedTextLines(cleaned));
        }

        if (allRows.Count == 0)
        {
            return (new(), new(), string.Empty);
        }

        int maxCols = Math.Max(1, allRows.Max(r => r.Count));
        foreach (var r in allRows)
        {
            for (int c = 0; c < r.Count; c++)
            {
                r[c] = string.IsNullOrWhiteSpace(r[c])
                    ? string.Empty
                    : PdfPigStrikethroughService.NormalizeCellText(CleanVlmCellText(r[c]));
            }
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        var trimmedRows = TrimEmptySpacerColumns(allRows, allMerges, out var adjustedMerges);
        var sb = new StringBuilder();
        foreach (var row in trimmedRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
            }
        }

        return (trimmedRows, adjustedMerges, sb.ToString().Trim());
    }

    /// <summary>
    /// Parses PaddleOCR-VL OTSL table markup (&lt;fcel&gt;, &lt;ecel&gt;, &lt;lcel&gt;, &lt;ucel&gt;, &lt;xcel&gt;, &lt;nl&gt;)
    /// into structured rows plus horizontal/vertical MergedCellRange spans.
    /// </summary>
    public static bool TryParseOtslTable(string rawOutput, out List<List<string>> grid, out List<MergedCellRange> merges)
    {
        grid = new();
        merges = new();
        if (string.IsNullOrWhiteSpace(rawOutput) || !rawOutput.Contains("<fcel>", StringComparison.Ordinal))
        {
            return false;
        }

        string otslBody = rawOutput.Replace("\r\n", "\n");
        int firstOtsl = otslBody.IndexOf("<fcel>", StringComparison.Ordinal);
        if (firstOtsl > 0)
        {
            // Keep only lines from the start of the first OTSL table row (drop lead CAD drawing noise)
            int lineStart = otslBody.LastIndexOf('\n', firstOtsl);
            otslBody = lineStart >= 0 ? otslBody[(lineStart + 1)..] : otslBody[firstOtsl..];
        }

        var rowTokens = otslBody.Split("<nl>", StringSplitOptions.RemoveEmptyEntries);
        var cellMeta = new List<List<(string Tag, int AnchorRow, int AnchorCol, int RowSpan, int ColSpan)>>();

        foreach (var rawRow in rowTokens)
        {
            var matches = OtslTokenRegex.Matches(rawRow);
            if (matches.Count == 0) continue;

            int rIdx = grid.Count;
            var rowVals = new List<string>();
            var rowMeta = new List<(string Tag, int AnchorRow, int AnchorCol, int RowSpan, int ColSpan)>();

            foreach (Match m in matches)
            {
                int cIdx = rowVals.Count;
                string tag = m.Groups[1].Value;
                string val = CleanVlmCellText(m.Groups[2].Value);

                switch (tag)
                {
                    case "fcel":
                        rowVals.Add(val);
                        rowMeta.Add(("fcel", rIdx, cIdx, 1, 1));
                        break;

                    case "ecel":
                        rowVals.Add(string.Empty);
                        rowMeta.Add(("ecel", rIdx, cIdx, 1, 1));
                        break;

                    case "lcel":
                    {
                        rowVals.Add(string.Empty);
                        int anchorR = rIdx;
                        int anchorC = cIdx - 1;
                        if (anchorC >= 0)
                        {
                            var prev = rowMeta[anchorC];
                            anchorR = prev.AnchorRow;
                            anchorC = prev.AnchorCol;
                            if (anchorR < cellMeta.Count)
                            {
                                var a = cellMeta[anchorR][anchorC];
                                cellMeta[anchorR][anchorC] = a with { ColSpan = Math.Max(a.ColSpan, cIdx - anchorC + 1) };
                            }
                            else
                            {
                                var a = rowMeta[anchorC];
                                rowMeta[anchorC] = a with { ColSpan = Math.Max(a.ColSpan, cIdx - anchorC + 1) };
                            }
                        }
                        rowMeta.Add(("lcel", anchorR, Math.Max(0, anchorC), 1, 1));
                        break;
                    }

                    case "ucel":
                    case "xcel":
                    {
                        rowVals.Add(string.Empty);
                        int anchorR = rIdx - 1;
                        int anchorC = cIdx;
                        while (anchorR > 0 && anchorR < cellMeta.Count &&
                               anchorC < cellMeta[anchorR].Count &&
                               cellMeta[anchorR][anchorC].Tag is "ucel" or "xcel" or "lcel")
                        {
                            var up = cellMeta[anchorR][anchorC];
                            anchorR = up.AnchorRow;
                            anchorC = up.AnchorCol;
                        }
                        if (anchorR >= 0 && anchorR < cellMeta.Count && anchorC < cellMeta[anchorR].Count)
                        {
                            var a = cellMeta[anchorR][anchorC];
                            cellMeta[anchorR][anchorC] = a with
                            {
                                RowSpan = Math.Max(a.RowSpan, rIdx - anchorR + 1),
                                ColSpan = Math.Max(a.ColSpan, cIdx - anchorC + 1)
                            };
                        }
                        rowMeta.Add((tag, Math.Max(0, anchorR), Math.Max(0, anchorC), 1, 1));
                        break;
                    }
                }
            }

            if (rowVals.Count > 0)
            {
                grid.Add(rowVals);
                cellMeta.Add(rowMeta);
            }
        }

        if (grid.Count == 0) return false;

        int maxCols = grid.Max(r => r.Count);
        foreach (var row in grid)
        {
            while (row.Count < maxCols) row.Add(string.Empty);
        }

        for (int r = 0; r < cellMeta.Count; r++)
        {
            for (int c = 0; c < cellMeta[r].Count; c++)
            {
                var m = cellMeta[r][c];
                if (m.AnchorRow == r && m.AnchorCol == c && (m.RowSpan > 1 || m.ColSpan > 1))
                {
                    bool centerAlign = m.ColSpan > 1 || r <= 2;
                    merges.Add(new MergedCellRange(r, c, m.RowSpan, m.ColSpan, centerAlign));
                }
            }
        }

        return true;
    }

    internal static string CleanVlmCellText(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;

        string cleaned = WebUtility.HtmlDecode(s);
        // Strip inline LaTeX wrappers like \(\pm5MM\) -> ±5MM
        cleaned = InlineLatexRegex.Replace(cleaned, m =>
            m.Groups[1].Value
                .Replace(@"\pm", "±")
                .Replace(@"\times", "×")
                .Replace(@"\degree", "°")
                .Replace(@"^\circ", "°"));
        cleaned = cleaned.Replace(@"\pm", "±").Replace(@"\(", "").Replace(@"\)", "");
        // Normalize em-dashes / en-dashes inside engineering codes & dates (e.g. SAES-L—132, 03—06—2025)
        cleaned = AlnumEmDashRegex.Replace(cleaned, "-");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    private static List<List<string>> CleanCadNotesBleedRows(List<List<string>> rows)
    {
        if (rows.Count == 0) return rows;

        var filtered = new List<List<string>>(rows.Count);
        foreach (var row in rows)
        {
            string joined = string.Join(" ", row.Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
            if (string.IsNullOrWhiteSpace(joined)) continue;
            if (NotesBleedTokenRegex.IsMatch(joined)) continue;
            filtered.Add(row);
        }
        return filtered.Count > 0 ? filtered : rows;
    }

    private static List<List<string>> CleanCadBomLeadBleedRows(
        List<List<string>> rows,
        List<MergedCellRange> merges,
        out List<MergedCellRange> adjustedMerges)
    {
        adjustedMerges = merges;
        if (rows.Count < 3) return rows;

        int headerIdx = rows.FindIndex(r =>
            r.Any(c => c.Contains("ITEM NO", StringComparison.OrdinalIgnoreCase) ||
                       c.Contains("BILL OF MATERIAL", StringComparison.OrdinalIgnoreCase)));

        if (headerIdx <= 0 || headerIdx > 4) return rows;

        // Strip short drawing bleed callouts (e.g., 12294, 12537, ELEVATION VIEW) immediately above BOM table header
        bool leadIsBleed = rows.Take(headerIdx).All(r =>
        {
            string joined = string.Join(" ", r.Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
            return joined.Length <= 24 && !joined.Contains("GENERAL", StringComparison.OrdinalIgnoreCase);
        });
        if (!leadIsBleed) return rows;

        adjustedMerges = merges
            .Where(m => m.Row >= headerIdx)
            .Select(m => m with { Row = m.Row - headerIdx })
            .ToList();
        return rows.Skip(headerIdx).ToList();
    }

    internal static (List<List<string>> Rows, List<MergedCellRange> MergedRanges) ParseHtmlTableWithSpans(string html)
    {
        var rowMatches = RowRegex.Matches(html);
        if (rowMatches.Count == 0) return (new(), new());

        var grid = new List<List<string>>();
        var merges = new List<MergedCellRange>();
        var occupied = new HashSet<(int Row, int Col)>();

        for (int rIdx = 0; rIdx < rowMatches.Count; rIdx++)
        {
            while (grid.Count <= rIdx) grid.Add(new List<string>());
            int cIdx = 0;

            var cellMatches = CellRegex.Matches(rowMatches[rIdx].Groups[1].Value);
            foreach (Match cm in cellMatches)
            {
                while (occupied.Contains((rIdx, cIdx))) cIdx++;

                string tag = cm.Groups[1].Value;
                string attrs = cm.Groups[2].Value;
                string rawBody = cm.Groups[3].Value;

                int colSpan = 1;
                var csMatch = ColSpanRegex.Match(attrs);
                if (csMatch.Success && int.TryParse(csMatch.Groups[1].Value, out int parsedCs))
                    colSpan = Math.Clamp(parsedCs, 1, 32);

                int rowSpan = 1;
                var rsMatch = RowSpanRegex.Match(attrs);
                if (rsMatch.Success && int.TryParse(rsMatch.Groups[1].Value, out int parsedRs))
                    rowSpan = Math.Clamp(parsedRs, 1, 32);

                string inner = BrTagRegex.Replace(rawBody, " ");
                inner = TagStripRegex.Replace(inner, " ");
                inner = Regex.Replace(WebUtility.HtmlDecode(inner), @"\s+", " ").Trim();

                for (int rr = rIdx; rr < rIdx + rowSpan; rr++)
                {
                    while (grid.Count <= rr) grid.Add(new List<string>());
                    while (grid[rr].Count < cIdx + colSpan) grid[rr].Add(string.Empty);

                    for (int cc = cIdx; cc < cIdx + colSpan; cc++)
                    {
                        occupied.Add((rr, cc));
                        grid[rr][cc] = (rr == rIdx && cc == cIdx) ? inner : string.Empty;
                    }
                }

                if (colSpan > 1 || rowSpan > 1)
                {
                    bool centerAlign = tag.Equals("th", StringComparison.OrdinalIgnoreCase) || colSpan > 1;
                    merges.Add(new MergedCellRange(rIdx, cIdx, rowSpan, colSpan, centerAlign));
                }

                cIdx += colSpan;
            }
        }

        while (grid.Count > 0 && grid[^1].All(string.IsNullOrWhiteSpace))
        {
            int lastRow = grid.Count - 1;
            merges.RemoveAll(m => m.Row >= lastRow);
            grid.RemoveAt(lastRow);
        }

        return (grid, merges);
    }

    private static List<List<string>> ParseMarkdownPipeTable(string text)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || !line.Contains('|')) continue;
            if (MarkdownDividerRegex.IsMatch(line)) continue;

            if (line.StartsWith('|')) line = line[1..];
            if (line.EndsWith('|') && !line.EndsWith("\\|")) line = line[..^1];

            var cells = Regex.Split(line, @"(?<!\\)\|")
                .Select(c => c.Replace(@"\|", "|").Trim())
                .ToList();

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                rows.Add(cells);
            }
        }
        return rows;
    }

    private static List<List<string>> ParseAlignedTextLines(string text)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var parts = MultiSpaceSplitRegex.Split(line.Trim())
                .Select(p => p.Trim())
                .ToList();
            if (parts.Count == 1 && parts[0].Contains(" | "))
            {
                parts = parts[0].Split(" | ", StringSplitOptions.None).Select(p => p.Trim()).ToList();
            }
            if (parts.Any(p => !string.IsNullOrWhiteSpace(p)))
            {
                rows.Add(parts);
            }
        }
        return rows;
    }

    private static bool LooksLikeMarkdownTable(string text) =>
        text.Split('\n').Count(l => l.Contains('|')) >= 2;

    private static List<List<string>> TrimEmptySpacerColumns(
        List<List<string>> rows,
        List<MergedCellRange> merges,
        out List<MergedCellRange> adjustedMerges)
    {
        if (rows.Count == 0 || rows[0].Count == 0)
        {
            adjustedMerges = new();
            return rows;
        }

        int colCount = rows[0].Count;
        var keepCols = new List<int>();
        var oldToNew = new Dictionary<int, int>();

        for (int c = 0; c < colCount; c++)
        {
            bool hasData = rows.Any(r => c < r.Count && !string.IsNullOrWhiteSpace(r[c]));
            bool insideSpan = merges.Any(m => c >= m.Col && c < m.Col + m.ColSpan);
            if (hasData || insideSpan)
            {
                oldToNew[c] = keepCols.Count;
                keepCols.Add(c);
            }
        }

        if (keepCols.Count == 0 || keepCols.Count == colCount)
        {
            adjustedMerges = merges;
            return rows;
        }

        var trimmed = rows
            .Select(r => keepCols.Select(c => c < r.Count ? r[c] : string.Empty).ToList())
            .ToList();

        adjustedMerges = merges
            .Where(m => oldToNew.ContainsKey(m.Col))
            .Select(m => m with { Col = oldToNew[m.Col] })
            .ToList();

        return trimmed;
    }

    private async Task<bool> ProbeServerAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_serverUrl)) return false;

        if ((DateTime.UtcNow - _lastServerProbeUtc).TotalSeconds < 20)
        {
            return _lastServerReachable;
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var resp = await _httpClient.GetAsync($"{_serverUrl}/models", probeCts.Token);
            _lastServerReachable = resp.IsSuccessStatusCode;
        }
        catch
        {
            _lastServerReachable = false;
        }
        finally
        {
            _lastServerProbeUtc = DateTime.UtcNow;
        }

        return _lastServerReachable;
    }

    private async Task DownloadFileAtomicAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        var tmpPath = destinationPath + ".tmp";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("PdfSolverMvc/1.0");
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        resp.EnsureSuccessStatusCode();

        await using (var remote = await resp.Content.ReadAsStreamAsync(cancellationToken))
        await using (var local = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await remote.CopyToAsync(local, cancellationToken);
        }

        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        File.Move(tmpPath, destinationPath);
    }

    private async Task DownloadAndExtractLlamaCppWindowsAsync(string targetDir, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LlamaCppReleasesApi);
        req.Headers.UserAgent.ParseAdd("PdfSolverMvc/1.0");
        using var resp = await _httpClient.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();

        var releaseJson = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(releaseJson);
        var releases = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().ToList()
            : [doc.RootElement];

        string? assetUrl = null;
        foreach (var rel in releases)
        {
            if (!rel.TryGetProperty("assets", out var assets)) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (name.Contains("bin-win-cpu-x64.zip", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("bin-win-avx2-x64.zip", StringComparison.OrdinalIgnoreCase))
                {
                    assetUrl = asset.GetProperty("browser_download_url").GetString();
                    if (name.Contains("bin-win-cpu-x64.zip", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
            if (!string.IsNullOrWhiteSpace(assetUrl)) break;
        }

        if (string.IsNullOrWhiteSpace(assetUrl))
            throw new InvalidOperationException("Could not find Windows CPU binary zip in latest llama.cpp release.");

        var zipTmp = Path.Combine(Path.GetTempPath(), $"llamacpp_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileAtomicAsync(assetUrl, zipTmp, cancellationToken);
            using var archive = ZipFile.OpenRead(zipTmp);
            foreach (var entry in archive.Entries)
            {
                var fileName = Path.GetFileName(entry.FullName);
                if (string.IsNullOrWhiteSpace(fileName)) continue;
                bool keep = fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("llama-mtmd-cli.exe", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("llama-cli.exe", StringComparison.OrdinalIgnoreCase);
                if (!keep) continue;

                var dest = Path.Combine(targetDir, fileName);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }
        finally
        {
            try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }
        }
    }

    private async Task<string?> RunLlamaServerAsync(byte[] pngBytes, string taskPrompt, int? maxTokensOverride, CancellationToken cancellationToken)
    {
        var dataUri = "data:image/png;base64," + Convert.ToBase64String(pngBytes);
        int effectiveMaxTokens = Math.Clamp(maxTokensOverride ?? _maxTokens, 256, 16384);
        var payload = new
        {
            model = _modelAlias,
            temperature = 0.0,
            max_tokens = effectiveMaxTokens,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = dataUri } },
                        new { type = "text", text = taskPrompt }
                    }
                }
            }
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_serverUrl}/chat/completions");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("PaddleOCR-VL llama-server returned HTTP {Status}", (int)resp.StatusCode);
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;

            if (choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var contentEl) &&
                contentEl.ValueKind == JsonValueKind.String)
            {
                return contentEl.GetString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PaddleOCR-VL llama-server request failed");
        }

        return null;
    }

    private async Task<string?> RunLlamaCliAsync(byte[] pngBytes, string taskPrompt, int? maxTokensOverride, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_cliExecutablePath) ||
            string.IsNullOrWhiteSpace(_modelPath) ||
            string.IsNullOrWhiteSpace(_mmprojPath))
        {
            return null;
        }

        int effectiveMaxTokens = Math.Clamp(maxTokensOverride ?? _maxTokens, 256, 16384);
        var tempImg = Path.Combine(Path.GetTempPath(), $"paddlevl_{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(tempImg, pngBytes, cancellationToken);

            ProcessStartInfo BuildCliPsi(bool cpuFallback)
            {
                var cliPsi = new ProcessStartInfo(_cliExecutablePath)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                cliPsi.ArgumentList.Add("-m");
                cliPsi.ArgumentList.Add(_modelPath);
                cliPsi.ArgumentList.Add("--mmproj");
                cliPsi.ArgumentList.Add(_mmprojPath);
                cliPsi.ArgumentList.Add("--image");
                cliPsi.ArgumentList.Add(tempImg);
                cliPsi.ArgumentList.Add("-p");
                cliPsi.ArgumentList.Add(taskPrompt);
                cliPsi.ArgumentList.Add("-t");
                cliPsi.ArgumentList.Add(_threads.ToString());
                cliPsi.ArgumentList.Add("-n");
                cliPsi.ArgumentList.Add(effectiveMaxTokens.ToString());
                cliPsi.ArgumentList.Add("--temp");
                cliPsi.ArgumentList.Add("0");
                cliPsi.ArgumentList.Add("--jinja");
                cliPsi.ArgumentList.Add("--log-disable");
                if (cpuFallback)
                {
                    cliPsi.ArgumentList.Add("--device");
                    cliPsi.ArgumentList.Add("none");
                    cliPsi.ArgumentList.Add("--no-mmproj-offload");
                }
                return cliPsi;
            }

            foreach (bool cpuFallback in new[] { false, true })
            {
                using var proc = Process.Start(BuildCliPsi(cpuFallback));
                if (proc == null) return null;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));

                var stdOutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stdErrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token);
                }
                catch
                {
                    try { proc.Kill(true); } catch { }
                    throw;
                }

                var output = await stdOutTask;
                var err = await stdErrTask;
                if (proc.ExitCode == 0 || !string.IsNullOrWhiteSpace(output))
                {
                    return output;
                }

                _logger.LogWarning("PaddleOCR-VL CLI (cpuFallback={CpuFallback}) exited with {Code}: {Err}", cpuFallback, proc.ExitCode, err);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PaddleOCR-VL direct CLI execution failed");
            return null;
        }
        finally
        {
            try { if (File.Exists(tempImg)) File.Delete(tempImg); } catch { }
        }
    }

    private static Task<byte[]> RenderPagePngAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        int dpi,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
            const int maxImageDim = 1536;
            if (bitmap.Width > maxImageDim || bitmap.Height > maxImageDim)
            {
                double scale = Math.Min((double)maxImageDim / bitmap.Width, (double)maxImageDim / bitmap.Height);
                int targetW = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
                int targetH = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
                using var resized = new SKBitmap(targetW, targetH);
                using (var canvas = new SKCanvas(resized))
                {
                    canvas.DrawBitmap(bitmap, new SKRect(0, 0, targetW, targetH));
                }
                using var resizedData = resized.Encode(SKEncodedImageFormat.Png, 95);
                return resizedData.ToArray();
            }

            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 95);
            return data.ToArray();
        }, cancellationToken);
    }

    private static string StripOuterCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        int firstNewline = text.IndexOf('\n');
        int lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline > 0 && lastFence > firstNewline
            ? text[(firstNewline + 1)..lastFence].Trim()
            : text;
    }
}

/// <summary>
/// Manages the in-app PaddleOCR-VL-1.8-GGUF child runtime automatically alongside ASP.NET Core startup/shutdown.
/// </summary>
public sealed class PaddleVlHostedLifecycle : IHostedService
{
    private readonly IPaddleVlLocalService _paddleVl;

    public PaddleVlHostedLifecycle(IPaddleVlLocalService paddleVl)
    {
        _paddleVl = paddleVl;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Speed Balanced: lazy-start managed llama-server on first Mode 4 / surgical micro-crop request
        // instead of holding ~1.5 GB RAM idle when processing digital PdfPig / standard Hybrid pages.
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _paddleVl.StopManagedServer();
        return Task.CompletedTask;
    }
}
