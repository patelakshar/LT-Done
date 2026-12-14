using System.Diagnostics;
using System.Text.RegularExpressions;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Local;

/// <summary>
/// Batched Poppler (`pdftotext`) auditor: runs ONE process for the entire PDF (split by \f)
/// instead of spawning hundreds of per-page processes, and computes exact token conservation.
/// </summary>
public static class PopplerBatchAuditor
{
    private static readonly Lazy<string?> PdfToTextBinary = new(FindBinary);
    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\/#°]+|\.{2,}", RegexOptions.Compiled);

    public static bool IsAvailable => PdfToTextBinary.Value != null;

    public static Dictionary<int, string> ExtractAllPagesText(string pdfFilePath)
    {
        var result = new Dictionary<int, string>();
        var bin = PdfToTextBinary.Value;
        if (bin == null || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
            return result;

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
            if (proc == null) return result;

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(30_000) || proc.ExitCode != 0 || string.IsNullOrEmpty(output))
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                return result;
            }

            var pages = output.Split('\f');
            for (int i = 0; i < pages.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(pages[i]))
                    result[i + 1] = pages[i];
            }
        }
        catch { }

        return result;
    }

    public static (double ConservationPercent, List<string> MissingSamples) EvaluateWordConservation(
        IReadOnlyList<VisualWord> sourceWords,
        string? popplerPageText,
        IReadOnlyList<List<string>> extractedRows)
    {
        var refTokens = new List<string>();
        foreach (var w in sourceWords)
            refTokens.AddRange(Tokenize(w.Text));

        if (refTokens.Count == 0 && !string.IsNullOrWhiteSpace(popplerPageText))
            refTokens.AddRange(Tokenize(popplerPageText));

        if (refTokens.Count == 0) return (100.0, new List<string>());

        var extFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in extractedRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                foreach (var tok in Tokenize(cell))
                    extFreq[tok] = extFreq.TryGetValue(tok, out int n) ? n + 1 : 1;
            }
        }

        int matched = 0;
        var missing = new List<string>();
        foreach (var tok in refTokens)
        {
            if (extFreq.TryGetValue(tok, out int cnt) && cnt > 0)
            {
                extFreq[tok] = cnt - 1;
                matched++;
            }
            else if (missing.Count < 10)
            {
                missing.Add(tok);
            }
        }

        double pct = Math.Round((matched * 100.0) / refTokens.Count, 1);
        return (pct, missing);
    }

    public static List<string> Tokenize(string text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in TokenSplitRegex.Split(text.Replace("~~", " ").Replace("’’", "\"")))
        {
            var t = part.Trim('.', ',', ';', ':');
            if (t.Length > 0 && t.Any(char.IsLetterOrDigit)) list.Add(t);
        }
        return list;
    }

    private static string? FindBinary()
    {
        string exe = OperatingSystem.IsWindows() ? "pdftotext.exe" : "pdftotext";
        string[] known = OperatingSystem.IsWindows()
            ? [@"C:\Program Files\poppler\Library\bin\pdftotext.exe", @"C:\Program Files\poppler\bin\pdftotext.exe"]
            : ["/opt/homebrew/bin/pdftotext", "/usr/local/bin/pdftotext", "/usr/bin/pdftotext"];

        foreach (var p in known)
            if (File.Exists(p)) return p;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cand = Path.Combine(dir.Trim('"'), exe);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }
}
