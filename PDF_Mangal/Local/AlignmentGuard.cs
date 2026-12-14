using PDF_AP.Core.Models;

namespace PDF_AP.Core.Local;

/// <summary>
/// Deterministic Alignment Guard for PDF_Mangal:
/// Prevents and repairs column/row shifts without losing data:
///   1) Trims phantom all-empty trailing columns caused by stray margin lines.
///   2) Realigns accidental leading-empty row shifts when row width exceeds canonical table headers.
///   3) Harmonizes continuation pages to match their parent table column schema.
/// </summary>
public static class AlignmentGuard
{
    public static void RepairPageAlignment(PageExtractionResult page)
    {
        if (page.TableRows.Count < 2) return;

        int repairs = 0;

        // 1. Detect effective populated header width and realign rows shifted +1 right into empty col 0
        int headerLastPop = -1;
        for (int c = page.TableRows[0].Count - 1; c >= 0; c--)
        {
            if (!string.IsNullOrWhiteSpace(page.TableRows[0][c])) { headerLastPop = c; break; }
        }
        int effectiveHeaderWidth = headerLastPop + 1;
        int headerCols = page.TableRows[0].Count(c => !string.IsNullOrWhiteSpace(c));
        int populatedCol0Rows = page.TableRows.Skip(1).Count(r => r.Count > 0 && !string.IsNullOrWhiteSpace(r[0]));

        if (headerCols >= 4 && effectiveHeaderWidth >= 4 &&
            populatedCol0Rows >= Math.Max(2, (page.TableRows.Count - 1) * 0.60))
        {
            for (int r = 1; r < page.TableRows.Count; r++)
            {
                var row = page.TableRows[r];
                int rowLastPop = -1;
                for (int c = row.Count - 1; c >= 0; c--)
                {
                    if (!string.IsNullOrWhiteSpace(row[c])) { rowLastPop = c; break; }
                }
                if (rowLastPop >= effectiveHeaderWidth &&
                    row.Count > 1 &&
                    string.IsNullOrWhiteSpace(row[0]) &&
                    !string.IsNullOrWhiteSpace(row[1]))
                {
                    row.RemoveAt(0);
                    repairs++;
                }
            }
        }

        // 2. Trim phantom all-empty rightmost columns (leaving clean canonical grid width)
        int maxCols = page.TableRows.Max(r => r.Count);
        while (maxCols > 1 && page.TableRows.All(r => r.Count < maxCols || string.IsNullOrWhiteSpace(r[maxCols - 1])))
        {
            foreach (var r in page.TableRows)
            {
                if (r.Count >= maxCols) r.RemoveAt(maxCols - 1);
            }
            maxCols--;
            repairs++;
        }

        if (repairs > 0)
        {
            Vector2DGridExtractor.NormalizeGridWidth(page.TableRows);
            page.AlignedText = Vector2DGridExtractor.BuildAlignedText(page.TableRows);
            page.AutoRepairsApplied.Add($"AlignmentGuardRepairs:{repairs}");
        }
    }

    public static void HarmonizeContinuationPages(IList<PageExtractionResult> pages)
    {
        if (pages.Count < 2) return;

        // Identify dominant bordered vector grid width across multi-page tables
        var gridWidths = pages
            .Where(p => p.RouteUsed.Contains("Vector Grid", StringComparison.OrdinalIgnoreCase) && p.TableRows.Count >= 6)
            .Select(p => p.TableRows[0].Count)
            .Where(w => w >= 4)
            .GroupBy(w => w)
            .OrderByDescending(g => g.Count())
            .ToList();

        if (gridWidths.Count == 0) return;
        int dominantWidth = gridWidths[0].Key;

        foreach (var p in pages)
        {
            if (!p.RouteUsed.Contains("Vector Grid", StringComparison.OrdinalIgnoreCase) || p.TableRows.Count < 4)
                continue;
            int w = p.TableRows[0].Count;
            if (w == dominantWidth + 1 && p.TableRows.All(r => r.Count <= dominantWidth || string.IsNullOrWhiteSpace(r[^1])))
            {
                foreach (var r in p.TableRows)
                    if (r.Count > dominantWidth) r.RemoveAt(r.Count - 1);
                p.AlignedText = Vector2DGridExtractor.BuildAlignedText(p.TableRows);
                p.AutoRepairsApplied.Add("ContinuationColumnHarmonized");
            }
        }
    }
}
