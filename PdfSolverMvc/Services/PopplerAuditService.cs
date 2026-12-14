using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PdfSolverMvc.Services;

// Independent deterministic C++ Poppler (`pdftotext`) cross-verification engine.
// Audits extracted table word coverage without any AI/LLM calls.
public class PopplerAuditService
{
    public sealed record PopplerPageAudit(
        bool Available,
        int PopplerTokenCount,
        int MatchedTokenCount,
        double CoveragePercent,
        List<string> MissingSampleTokens);

    private static readonly Lazy<string?> PdfToTextBinary = new(() => FindPdfToTextBinary());

    internal static string? FindPdfToTextBinary(string? pathEnvOverride = null)
    {
        bool isWindows = pathEnvOverride == null
            ? OperatingSystem.IsWindows()
            : pathEnvOverride.Contains(';') || pathEnvOverride.Contains('\\');
        string exeName = isWindows ? "pdftotext.exe" : "pdftotext";

        if (pathEnvOverride == null)
        {
            string[] candidates = isWindows
                ?
                [
                    @"C:\Program Files\poppler\Library\bin\pdftotext.exe",
                    @"C:\Program Files\poppler\bin\pdftotext.exe",
                    @"C:\ProgramData\chocolatey\bin\pdftotext.exe",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "pdftotext.exe")
                ]
                :
                [
                    "/opt/homebrew/bin/pdftotext",
                    "/usr/local/bin/pdftotext",
                    "/usr/bin/pdftotext"
                ];

            foreach (var path in candidates)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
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

                    var candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate)) return candidate;

                    if (isWindows)
                    {
                        var fallbackNoExt = Path.Combine(dir, "pdftotext");
                        if (File.Exists(fallbackNoExt)) return fallbackNoExt;
                    }
                }
                catch
                {
                    // Ignore malformed PATH directories
                }
            }
        }

        return null;
    }

    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);

    public bool IsAvailable => PdfToTextBinary.Value != null;

    public string[]? ExtractDocumentPagesText(string? pdfFilePath)
    {
        var bin = PdfToTextBinary.Value;
        if (bin == null || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return null;
        }

        try
        {
            var psi = new ProcessStartInfo(bin)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-raw");
            psi.ArgumentList.Add(pdfFilePath);
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            var popplerText = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(true); } catch { }
                return null;
            }
            if (proc.ExitCode != 0 || string.IsNullOrEmpty(popplerText))
            {
                return null;
            }

            return popplerText.Split('\f');
        }
        catch
        {
            return null;
        }
    }

    public PopplerPageAudit VerifyPage(
        string? pdfFilePath,
        int oneBasedPageNumber,
        IEnumerable<List<string>> extractedRows,
        string? preExtractedPageText = null)
    {
        if (preExtractedPageText == null &&
            (PdfToTextBinary.Value == null || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath)))
        {
            return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
        }

        try
        {
            string popplerText;
            if (preExtractedPageText != null)
            {
                popplerText = preExtractedPageText;
            }
            else
            {
                var bin = PdfToTextBinary.Value!;
                var psi = new ProcessStartInfo(bin)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(oneBasedPageNumber.ToString());
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(oneBasedPageNumber.ToString());
                psi.ArgumentList.Add("-raw");
                psi.ArgumentList.Add(pdfFilePath!);
                psi.ArgumentList.Add("-");

                using var proc = Process.Start(psi);
                if (proc == null) return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());

                popplerText = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(3500))
                {
                    try { proc.Kill(true); } catch { }
                    return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
                }
                if (proc.ExitCode != 0)
                {
                    return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
                }
            }

            if (string.IsNullOrWhiteSpace(popplerText))
            {
                return new PopplerPageAudit(preExtractedPageText != null, 0, 0, 100.0, new List<string>());
            }

            var popTokens = TokenizeNormalized(popplerText);
            if (popTokens.Count == 0)
            {
                return new PopplerPageAudit(true, 0, 0, 100.0, new List<string>());
            }

            var rowText = string.Join(" ", extractedRows.SelectMany(r => r).Select(c => c ?? string.Empty));
            // Normalize spacing artifacts that our extractor legitimately repairs (- 300# vs -300#, Temperature °C vs Temperature°C, ’’ vs ")
            var compactOur = Regex.Replace(
                rowText.Replace("~~", "").Replace("’’", "\"").Replace(" ", ""),
                @"[^\w\.\-\/#°""]+",
                "");
            var ourTokens = TokenizeNormalized(rowText);

            var missing = new List<string>();
            int matched = 0;
            foreach (var tok in popTokens)
            {
                if (ourTokens.Contains(tok) || compactOur.Contains(tok.Replace("’’", "\""), StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                }
                else
                {
                    missing.Add(tok);
                }
            }

            double pct = Math.Round((matched / (double)popTokens.Count) * 100.0, 1);
            return new PopplerPageAudit(true, popTokens.Count, matched, pct, missing.Take(10).ToList());
        }
        catch
        {
            return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
        }
    }

    private static HashSet<string> TokenizeNormalized(string text)
    {
        var clean = TokenSplitRegex.Replace(text.Replace("~~", " ").Replace("’’", "\""), " ");
        return clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.', ',', ';', ':'))
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
