using UglyToad.PdfPig.Content;

namespace PDF_AP.Core.Local;

/// <summary>
/// Detects perimeter table &amp; notes panels on large A1/A0 CAD drawings from vector frame lines,
/// avoiding blurring tiny 5pt text in full-sheet downscales or scanning the empty middle 2D drawing canvas.
/// </summary>
public static class CadPanelHelper
{
    public sealed record CadPanel(string Name, double Left, double Right, double Bottom, double Top, bool IsNotes);

    public static bool IsLargeCadSheet(Page page)
    {
        if (page.Width <= 0 || page.Height <= 0) return false;
        bool large = Math.Max(page.Width, page.Height) >= 1100.0 && Math.Min(page.Width, page.Height) >= 700.0;
        if (!large) return false;
        int pathCount = StrikeDetector.GetPagePaths(page)?.Count ?? 0;
        return pathCount >= 400;
    }

    public static List<CadPanel> DetectPanels(Page page)
    {
        var (hSegs, vSegs, _) = Vector2DGridExtractor.ExtractVectorSegments(page, page.Letters ?? Array.Empty<Letter>());
        if (hSegs.Count < 10 || vSegs.Count < 10) return new List<CadPanel>();

        double w = page.Width, h = page.Height;
        var frameH = hSegs.Where(s => s.Right - s.Left >= w * 0.72).ToList();
        var frameV = vSegs.Where(s => s.Top - s.Bottom >= h * 0.72).ToList();

        double inL = frameV.Where(v => v.X >= w * 0.012 && v.X <= w * 0.06).Select(v => v.X).DefaultIfEmpty(w * 0.022).Max();
        double inR = frameV.Where(v => v.X <= w * 0.988 && v.X >= w * 0.94).Select(v => v.X).DefaultIfEmpty(w * 0.978).Min();
        double inB = frameH.Where(s => s.Y >= h * 0.012 && s.Y <= h * 0.07).Select(s => s.Y).DefaultIfEmpty(h * 0.03).Max();
        double inT = frameH.Where(s => s.Y <= h * 0.988 && s.Y >= h * 0.93).Select(s => s.Y).DefaultIfEmpty(h * 0.97).Min();

        double frameW = Math.Max(1.0, inR - inL);
        double frameHgt = Math.Max(1.0, inT - inB);
        if (frameW < 400 || frameHgt < 300) return new List<CadPanel>();

        var innerH = hSegs.Where(s => s.Right > inL - 2 && s.Left < inR + 2 && s.Y > inB - 2 && s.Y < inT + 2).ToList();
        var innerV = vSegs.Where(v => v.Top > inB - 2 && v.Bottom < inT + 2 && v.X > inL - 2 && v.X < inR + 2).ToList();

        double bottomTopY = DetectBottomBandTopY(innerH, inB, frameW, frameHgt);
        double? leftMaxX = DetectLeftWall(innerH, innerV, bottomTopY, inT, inL, frameW);
        double? rightMinX = DetectRightNotesWall(innerV, bottomTopY, inT, inL + frameW * 0.62, inR - frameW * 0.12);
        var bottomDivs = DetectBottomDividers(innerH, innerV, inB, bottomTopY, inL, inR, frameW);

        var panels = new List<CadPanel>();
        if (leftMaxX.HasValue && leftMaxX.Value > inL + 60)
            panels.Add(new CadPanel("UpperLeft", inL, leftMaxX.Value, bottomTopY, inT, IsNotes: false));
        if (rightMinX.HasValue && rightMinX.Value < inR - 60)
            panels.Add(new CadPanel("UpperRight-Notes", rightMinX.Value, inR, bottomTopY, inT, IsNotes: true));

        double cursorX = inL;
        int bIdx = 0;
        foreach (var divX in bottomDivs)
        {
            if (divX - cursorX >= 80.0)
            {
                panels.Add(new CadPanel($"BottomPanel{++bIdx}", cursorX, divX, inB, bottomTopY, IsNotes: false));
                cursorX = divX;
            }
        }
        if (inR - cursorX >= 80.0)
            panels.Add(new CadPanel($"BottomPanel{++bIdx}", cursorX, inR, inB, bottomTopY, IsNotes: false));

        return panels;
    }

    private static double DetectBottomBandTopY(List<Vector2DGridExtractor.HSeg> innerH, double inB, double frameW, double frameH)
    {
        double minY = inB + frameH * 0.14, maxY = inB + frameH * 0.56;
        var candidates = innerH
            .Where(s => s.Y >= minY && s.Y <= maxY && (s.Right - s.Left) >= frameW * 0.12)
            .GroupBy(s => Math.Round(s.Y / 3.0) * 3.0)
            .Select(g => (Y: g.Average(s => s.Y), Span: MergeSpan(g.Select(s => (s.Left, s.Right)))))
            .Where(x => x.Span >= frameW * 0.50)
            .OrderByDescending(x => x.Span)
            .ToList();

        if (candidates.Count == 0) return inB + frameH * 0.34;
        double bestSpan = candidates[0].Span;
        return candidates.Where(c => c.Span >= bestSpan * 0.85).Max(c => c.Y);
    }

    private static double? DetectLeftWall(List<Vector2DGridExtractor.HSeg> innerH, List<Vector2DGridExtractor.VSeg> innerV, double minY, double maxY, double inL, double frameW)
    {
        double minX = inL + frameW * 0.16, maxX = inL + frameW * 0.42;
        var edges = innerH
            .Where(h => h.Y > minY + 40 && h.Y < maxY - 2 && h.Left <= inL + frameW * 0.06 && h.Right >= minX && h.Right <= maxX)
            .Select(h => h.Right)
            .ToList();
        if (edges.Count >= 4)
        {
            double maxEdge = edges.OrderByDescending(x => x).Take(Math.Max(2, edges.Count / 3)).Average();
            var nearV = innerV.Where(v => Math.Abs(v.X - maxEdge) <= 18.0 && v.Top > minY && v.Bottom < maxY).Select(v => v.X).ToList();
            return nearV.Count > 0 ? nearV.Max() : maxEdge + 4.0;
        }

        double bandH = maxY - minY;
        var vCands = innerV
            .Where(v => v.X >= minX && v.X <= maxX && v.Top > minY && v.Bottom < maxY)
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .Select(g => (X: g.Average(v => v.X), Span: MergeSpan(g.Select(v => (Math.Max(v.Bottom, minY), Math.Min(v.Top, maxY))))))
            .Where(c => c.Span >= bandH * 0.35)
            .OrderByDescending(c => c.X)
            .ToList();
        return vCands.Count > 0 ? vCands[0].X : null;
    }

    private static double? DetectRightNotesWall(List<Vector2DGridExtractor.VSeg> innerV, double minY, double maxY, double searchMinX, double searchMaxX)
    {
        double bandH = maxY - minY;
        var cands = innerV
            .Where(v => v.X >= searchMinX && v.X <= searchMaxX && v.Top > minY && v.Bottom < maxY)
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .Select(g => (X: g.Average(v => v.X), Span: MergeSpan(g.Select(v => (Math.Max(v.Bottom, minY), Math.Min(v.Top, maxY))))))
            .Where(c => c.Span >= bandH * 0.45)
            .ToList();
        if (cands.Count == 0) return null;
        double maxSpan = cands.Max(c => c.Span);
        return cands.Where(c => c.Span >= maxSpan * 0.78).Min(c => c.X);
    }

    private static List<double> DetectBottomDividers(List<Vector2DGridExtractor.HSeg> innerH, List<Vector2DGridExtractor.VSeg> innerV, double inB, double topY, double inL, double inR, double frameW)
    {
        double bandH = topY - inB;
        return innerV
            .Where(v => v.X > inL + frameW * 0.22 && v.X < inR - frameW * 0.16 && v.Top > inB && v.Bottom < topY)
            .GroupBy(v => Math.Round(v.X / 4.0) * 4.0)
            .Select(g => (X: g.Average(v => v.X), Span: MergeSpan(g.Select(v => (Math.Max(v.Bottom, inB), Math.Min(v.Top, topY))))))
            .Where(c => c.Span >= bandH * 0.85)
            .OrderBy(c => c.X)
            .Select(c => c.X)
            .ToList();
    }

    private static double MergeSpan(IEnumerable<(double A, double B)> intervals)
    {
        var sorted = intervals.OrderBy(i => i.A).ToList();
        if (sorted.Count == 0) return 0;
        double total = 0, curA = sorted[0].A, curB = sorted[0].B;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].A <= curB + 4.0) curB = Math.Max(curB, sorted[i].B);
            else { total += Math.Max(0, curB - curA); curA = sorted[i].A; curB = sorted[i].B; }
        }
        return total + Math.Max(0, curB - curA);
    }
}
