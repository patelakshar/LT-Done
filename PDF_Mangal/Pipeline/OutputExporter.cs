using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDF_AP.Core.Local;
using PDF_AP.Core.Models;

namespace PDF_AP.Core.Pipeline;

/// <summary>
/// Exports unified extraction results to:
/// - Excel (.xlsx) with native &lt;strike/&gt; runs, merged cells, and header styling (zero paid Office libs)
/// - CSV (.csv) with UTF-8 BOM
/// - Markdown (.md)
/// - Audit JSON (.json) with per-page route, timing, and word conservation %
/// </summary>
public static class OutputExporter
{
    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);

    public static void ExportAll(DocumentExtractionResult doc, string outputDirectory, bool excludeStruck = false)
    {
        Directory.CreateDirectory(outputDirectory);
        string baseName = Path.GetFileNameWithoutExtension(doc.FilePath);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "output";

        File.WriteAllBytes(Path.Combine(outputDirectory, $"{baseName}.xlsx"), BuildExcelBytes(doc, excludeStruck));
        File.WriteAllBytes(Path.Combine(outputDirectory, $"{baseName}.csv"), BuildCsvBytes(doc, excludeStruck));
        File.WriteAllText(Path.Combine(outputDirectory, $"{baseName}.md"), BuildMarkdown(doc, excludeStruck), Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(outputDirectory, $"{baseName}.audit.json"),
            JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }),
            Encoding.UTF8);
    }

    public static byte[] BuildCsvBytes(DocumentExtractionResult doc, bool excludeStruck = false)
    {
        var sb = new StringBuilder();
        foreach (var page in doc.Pages)
        {
            if (page.TableRows.Count == 0) continue;
            sb.AppendLine(EscapeCsv($"--- Page {page.PageNumber} ({page.RouteUsed}) ---"));
            foreach (var row in page.TableRows)
            {
                var formatted = row.Select(c =>
                {
                    var t = StrikeDetector.NormalizeCellText(c ?? string.Empty);
                    if (excludeStruck) t = StruckSpanRegex.Replace(t, string.Empty).Trim();
                    return EscapeCsv(t);
                });
                sb.AppendLine(string.Join(",", formatted));
            }
        }
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        return bytes;
    }

    public static string BuildMarkdown(DocumentExtractionResult doc, bool excludeStruck = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {Path.GetFileName(doc.FilePath)}");
        sb.AppendLine();
        sb.AppendLine($"- Profile: `{doc.ProfileUsed}` | Pages: **{doc.TotalPages}** | Elapsed: **{doc.TotalElapsedMs} ms** | Avg Word Conservation: **{doc.AverageWordConservationPercent:0.0}%**");
        sb.AppendLine();

        foreach (var page in doc.Pages)
        {
            if (page.TableRows.Count == 0) continue;
            int cols = page.TableRows.Max(r => r.Count);
            if (cols == 0) continue;

            sb.AppendLine($"## Page {page.PageNumber} — `{page.RouteUsed}` ({page.WordConservationPercent:0.0}%, {page.ElapsedMs} ms)");
            sb.AppendLine();

            for (int r = 0; r < page.TableRows.Count; r++)
            {
                var row = page.TableRows[r];
                var cells = Enumerable.Range(0, cols).Select(c =>
                {
                    var t = c < row.Count ? StrikeDetector.NormalizeCellText(row[c]) : string.Empty;
                    if (excludeStruck) t = StruckSpanRegex.Replace(t, string.Empty).Trim();
                    return t.Replace("|", "\\|");
                });
                sb.AppendLine($"| {string.Join(" | ", cells)} |");
                if (r == 0)
                    sb.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", cols))} |");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static byte[] BuildExcelBytes(DocumentExtractionResult doc, bool excludeStruck = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);

            WriteEntry(zip, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);

            WriteEntry(zip, "xl/workbook.xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                    <sheet name="Extracted" sheetId="1" r:id="rId1"/>
                  </sheets>
                </workbook>
                """);

            WriteEntry(zip, "xl/_rels/workbook.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);

            WriteEntry(zip, "xl/styles.xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <fonts count="2">
                    <font><sz val="10"/><name val="Calibri"/></font>
                    <font><b/><sz val="10"/><name val="Calibri"/></font>
                  </fonts>
                  <fills count="3">
                    <fill><patternFill patternType="none"/></fill>
                    <fill><patternFill patternType="gray125"/></fill>
                    <fill><patternFill patternType="solid"><fgColor rgb="FFE8EEF5"/></patternFill></fill>
                  </fills>
                  <borders count="2">
                    <border><left/><right/><top/><bottom/><diagonal/></border>
                    <border>
                      <left style="thin"><color rgb="FFD0D7DE"/></left>
                      <right style="thin"><color rgb="FFD0D7DE"/></right>
                      <top style="thin"><color rgb="FFD0D7DE"/></top>
                      <bottom style="thin"><color rgb="FFD0D7DE"/></bottom>
                    </border>
                  </borders>
                  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                  <cellXfs count="2">
                    <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1" applyAlignment="1"><alignment wrapText="1" vertical="top"/></xf>
                    <xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment wrapText="1" vertical="center"/></xf>
                  </cellXfs>
                </styleSheet>
                """);

            WriteEntry(zip, "xl/worksheets/sheet1.xml", BuildWorksheetXml(doc, excludeStruck));
        }
        return ms.ToArray();
    }

    private static string BuildWorksheetXml(DocumentExtractionResult doc, bool excludeStruck)
    {
        var sheetSb = new StringBuilder();
        var merges = new List<string>();
        sheetSb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sheetSb.Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");

        int excelRow = 1;
        foreach (var page in doc.Pages)
        {
            if (page.TableRows.Count == 0) continue;

            sheetSb.Append($"<row r=\"{excelRow}\"><c r=\"A{excelRow}\" t=\"inlineStr\" s=\"1\"><is><t>{XmlEscape($"Page {page.PageNumber} — {page.RouteUsed}")}</t></is></c></row>");
            excelRow++;

            int pageStartRow = excelRow;
            foreach (var row in page.TableRows)
            {
                sheetSb.Append($"<row r=\"{excelRow}\">");
                for (int c = 0; c < row.Count; c++)
                {
                    string raw = StrikeDetector.NormalizeCellText(row[c] ?? string.Empty);
                    if (excludeStruck) raw = StruckSpanRegex.Replace(raw, string.Empty).Trim();
                    if (string.IsNullOrEmpty(raw)) continue;

                    string cellRef = $"{ColName(c)}{excelRow}";
                    sheetSb.Append($"<c r=\"{cellRef}\" t=\"inlineStr\" s=\"0\"><is>{BuildInlineRuns(raw)}</is></c>");
                }
                sheetSb.Append("</row>");
                excelRow++;
            }

            foreach (var mg in page.MergedRanges)
            {
                if (mg.RowSpan <= 1 && mg.ColSpan <= 1) continue;
                int r1 = pageStartRow + mg.Row;
                int r2 = r1 + mg.RowSpan - 1;
                string c1 = ColName(mg.Col);
                string c2 = ColName(mg.Col + mg.ColSpan - 1);
                merges.Add($"<mergeCell ref=\"{c1}{r1}:{c2}{r2}\"/>");
            }
            excelRow++;
        }

        sheetSb.Append("</sheetData>");
        if (merges.Count > 0)
        {
            sheetSb.Append($"<mergeCells count=\"{merges.Count}\">{string.Join("", merges)}</mergeCells>");
        }
        sheetSb.Append("</worksheet>");
        return sheetSb.ToString();
    }

    private static string BuildInlineRuns(string text)
    {
        if (!text.Contains("~~", StringComparison.Ordinal))
            return $"<t xml:space=\"preserve\">{XmlEscape(text)}</t>";

        var sb = new StringBuilder();
        int idx = 0;
        foreach (Match m in StruckSpanRegex.Matches(text))
        {
            if (m.Index > idx)
                sb.Append($"<r><rPr><sz val=\"10\"/><rFont val=\"Calibri\"/></rPr><t xml:space=\"preserve\">{XmlEscape(text[idx..m.Index])}</t></r>");
            sb.Append($"<r><rPr><strike/><sz val=\"10\"/><color rgb=\"FFB91C1C\"/><rFont val=\"Calibri\"/></rPr><t xml:space=\"preserve\">{XmlEscape(m.Groups[1].Value)}</t></r>");
            idx = m.Index + m.Length;
        }
        if (idx < text.Length)
            sb.Append($"<r><rPr><sz val=\"10\"/><rFont val=\"Calibri\"/></rPr><t xml:space=\"preserve\">{XmlEscape(text[idx..])}</t></r>");
        return sb.ToString();
    }

    private static string ColName(int zeroBased)
    {
        int n = zeroBased + 1;
        var s = new StringBuilder();
        while (n > 0)
        {
            n--;
            s.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return s.ToString();
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    private static string XmlEscape(string text) => SecurityElement.Escape(text) ?? string.Empty;

    private static void WriteEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}
