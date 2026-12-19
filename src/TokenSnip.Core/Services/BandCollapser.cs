using SkiaSharp;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

/// <summary>
/// Collapses uniform or empty horizontal and vertical whitespace bands inside a cropped screenshot
/// while protecting kept regions and drawing subtle dashed seam indicators between kept slabs.
/// </summary>
public sealed class BandCollapser : IBandCollapser
{
    private readonly record struct BandRun(int Start, int End)
    {
        public int Length => End - Start;
    }

    public (SKBitmap CollapsedBitmap, IReadOnlyList<PixelRect> CutHorizontal, IReadOnlyList<PixelRect> CutVertical) Collapse(
        SKBitmap croppedBitmap,
        PixelRect cropOriginInSource,
        IReadOnlyList<AnalyzedRegion> keptRegionsInSourceCoords,
        CompactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(croppedBitmap);
        ArgumentNullException.ThrowIfNull(options);

        var w = croppedBitmap.Width;
        var h = croppedBitmap.Height;

        if (w <= 0 || h <= 0 || !options.CollapseEmptyBands || options.Compactness < 15)
        {
            return (croppedBitmap.Copy(), Array.Empty<PixelRect>(), Array.Empty<PixelRect>());
        }

        var compactness = Math.Clamp(options.Compactness, 0, 100);
        var t = Math.Clamp((compactness - 20.0) / 75.0, 0.0, 1.0);

        var regionPad = (int)Math.Round(10.0 - 4.0 * t); // 10px at C=20 -> 6px at C=95
        var minEmptyRunPx = Math.Max(12, (int)Math.Round(52.0 - 40.0 * t)); // 52px at C=20 -> 12px at C=95
        var seamPx = compactness >= 70 ? 4 : (compactness >= 45 ? 5 : 6);

        var regionProtectedRows = new bool[h];
        var regionProtectedCols = new bool[w];
        var hasKeptRegion = false;
        var keptMinX = w;
        var keptMaxX = 0;

        if (keptRegionsInSourceCoords is not null)
        {
            foreach (var region in keptRegionsInSourceCoords)
            {
                if (!region.IsKept || region.Bounds.IsEmpty)
                {
                    continue;
                }

                // Scale padding proportionally to text/region height so ascenders, descenders,
                // and edge characters on HiDPI/Retina displays are never clipped by seams.
                var padX = Math.Max(regionPad, Math.Clamp(region.Bounds.Height / 3, 8, 16));
                var padY = Math.Max(regionPad, Math.Clamp(region.Bounds.Height / 4, 6, 14));

                var translated = region.Bounds.Translate(-cropOriginInSource.X, -cropOriginInSource.Y);
                var local = new PixelRect(
                    translated.X - padX,
                    translated.Y - padY,
                    translated.Width + padX * 2,
                    translated.Height + padY * 2).Clamp(w, h);

                if (local.IsEmpty)
                {
                    continue;
                }

                hasKeptRegion = true;
                if (local.X < keptMinX) keptMinX = local.X;
                if (local.Right > keptMaxX) keptMaxX = local.Right;

                for (var y = local.Y; y < local.Bottom; y++)
                {
                    regionProtectedRows[y] = true;
                }

                for (var x = local.X; x < local.Right; x++)
                {
                    regionProtectedCols[x] = true;
                }
            }
        }

        // Ignore narrow outer wallpaper fringes (up to 8% on each edge) when no kept content sits there,
        // so desktop wallpaper peeking behind a window never blocks collapsing empty interior rows.
        var defaultRowXStart = w > 12 ? 2 : 0;
        var defaultRowXEnd = w > 12 ? w - 2 : w;
        var rowScanXStart = defaultRowXStart;
        var rowScanXEnd = defaultRowXEnd;
        if (hasKeptRegion && keptMaxX > keptMinX)
        {
            var maxFringe = (int)(w * 0.08);
            rowScanXStart = Math.Max(defaultRowXStart, Math.Min(keptMinX, maxFringe));
            rowScanXEnd = Math.Min(defaultRowXEnd, Math.Max(keptMaxX, w - maxFringe));
            if (rowScanXEnd - rowScanXStart < Math.Max(16, w / 3))
            {
                rowScanXStart = defaultRowXStart;
                rowScanXEnd = defaultRowXEnd;
            }
        }

        // Read RGB channels once for fast row and column uniformity scans.
        var pixels = croppedBitmap.Pixels;
        var rowUniform = AnalyzeRowUniformity(pixels, w, h, t, rowScanXStart, rowScanXEnd);
        var colUniform = AnalyzeColUniformity(pixels, w, h, t);

        // Only allow collapsing non-empty detail rows outside kept OCR regions in Focus mode (>= 90),
        // so dark-mode code blocks or subtle text lines missed by OCR are preserved in Light/Balanced/Aggressive.
        var allowUnkeptDetailCollapse = compactness >= 90 && hasKeptRegion;

        var protectedRows = new bool[h];
        for (var y = 0; y < h; y++)
        {
            protectedRows[y] = regionProtectedRows[y] || (!rowUniform[y] && !allowUnkeptDetailCollapse);
        }

        var protectedCols = new bool[w];
        for (var x = 0; x < w; x++)
        {
            protectedCols[x] = regionProtectedCols[x] || (!colUniform[x] && !allowUnkeptDetailCollapse);
        }

        var rowCuts = FindCollapsibleRuns(protectedRows, minEmptyRunPx, seamPx);
        var colCuts = FindCollapsibleRuns(protectedCols, minEmptyRunPx, seamPx);

        if (rowCuts.Count == 0 && colCuts.Count == 0)
        {
            return (croppedBitmap.Copy(), Array.Empty<PixelRect>(), Array.Empty<PixelRect>());
        }

        var keptRowSlabs = BuildKeptSlabs(h, rowCuts);
        var keptColSlabs = BuildKeptSlabs(w, colCuts);

        // Safety guard: never collapse an entire axis down to empty.
        if (keptRowSlabs.Count == 0)
        {
            rowCuts.Clear();
            keptRowSlabs.Add(new BandRun(0, h));
        }

        if (keptColSlabs.Count == 0)
        {
            colCuts.Clear();
            keptColSlabs.Add(new BandRun(0, w));
        }

        if (rowCuts.Count == 0 && colCuts.Count == 0)
        {
            return (croppedBitmap.Copy(), Array.Empty<PixelRect>(), Array.Empty<PixelRect>());
        }

        var destH = ComputeCollapsedLength(keptRowSlabs, seamPx);
        var destW = ComputeCollapsedLength(keptColSlabs, seamPx);

        if (destW <= 0 || destH <= 0 || (destW >= w && destH >= h))
        {
            return (croppedBitmap.Copy(), Array.Empty<PixelRect>(), Array.Empty<PixelRect>());
        }

        var avgLuma = EstimateAverageLuminance(pixels, w, h);
        var isDarkTheme = avgLuma < 120.0;
        var seamBgColor = isDarkTheme ? new SKColor(52, 56, 63) : new SKColor(232, 235, 240);
        var seamDashColor = isDarkTheme ? new SKColor(122, 128, 138) : new SKColor(156, 163, 175);

        var collapsed = new SKBitmap(destW, destH, croppedBitmap.ColorType, croppedBitmap.AlphaType);
        using (var canvas = new SKCanvas(collapsed))
        {
            canvas.Clear(seamBgColor);

            // Copy all kept (rowSlab x colSlab) tiles cleanly at 1:1 pixel fidelity.
            var dstY = 0;
            for (var rIdx = 0; rIdx < keptRowSlabs.Count; rIdx++)
            {
                var rowSlab = keptRowSlabs[rIdx];
                var dstX = 0;

                for (var cIdx = 0; cIdx < keptColSlabs.Count; cIdx++)
                {
                    var colSlab = keptColSlabs[cIdx];

                    var srcRect = new SKRect(colSlab.Start, rowSlab.Start, colSlab.End, rowSlab.End);
                    var dstRect = new SKRect(dstX, dstY, dstX + colSlab.Length, dstY + rowSlab.Length);
                    canvas.DrawBitmap(croppedBitmap, srcRect, dstRect);

                    dstX += colSlab.Length + seamPx;
                }

                dstY += rowSlab.Length + seamPx;
            }

            // Draw subtle dashed neutral-gray seam indicators so AI models visually see collapsed gaps.
            using var dashEffect = SKPathEffect.CreateDash([6f, 4f], 0f);
            using var seamLinePaint = new SKPaint
            {
                Color = seamDashColor,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = false,
                PathEffect = dashEffect
            };

            // Horizontal seams between kept row slabs.
            var seamY = 0;
            for (var rIdx = 0; rIdx < keptRowSlabs.Count - 1; rIdx++)
            {
                seamY += keptRowSlabs[rIdx].Length;
                var midY = seamY + seamPx / 2f;
                canvas.DrawLine(0, midY, destW, midY, seamLinePaint);
                seamY += seamPx;
            }

            // Vertical seams between kept column slabs.
            var seamX = 0;
            for (var cIdx = 0; cIdx < keptColSlabs.Count - 1; cIdx++)
            {
                seamX += keptColSlabs[cIdx].Length;
                var midX = seamX + seamPx / 2f;
                canvas.DrawLine(midX, 0, midX, destH, seamLinePaint);
                seamX += seamPx;
            }
        }

        // Map collapsed runs back to exact original source screenshot coordinates for the Cut-Map UI.
        var cutHorizontal = new List<PixelRect>(rowCuts.Count);
        foreach (var run in rowCuts)
        {
            cutHorizontal.Add(new PixelRect(
                cropOriginInSource.X,
                cropOriginInSource.Y + run.Start,
                w,
                run.Length));
        }

        var cutVertical = new List<PixelRect>(colCuts.Count);
        foreach (var run in colCuts)
        {
            cutVertical.Add(new PixelRect(
                cropOriginInSource.X + run.Start,
                cropOriginInSource.Y,
                run.Length,
                h));
        }

        return (collapsed, cutHorizontal, cutVertical);
    }

    private static bool[] AnalyzeRowUniformity(SKColor[] pixels, int w, int h, double t, int xStart, int xEnd)
    {
        var intraUniform = new bool[h];
        var meanR = new float[h];
        var meanG = new float[h];
        var meanB = new float[h];

        xStart = Math.Clamp(xStart, 0, Math.Max(0, w - 1));
        xEnd = Math.Clamp(xEnd, xStart + 1, w);
        var span = Math.Max(1, xEnd - xStart);

        var madThreshold = 2.2 + 2.8 * t;
        var maxOutliers = Math.Clamp((int)(span * (0.001 + 0.002 * t)), 2, 6);
        var maxEdges = Math.Clamp((int)(span * (0.001 + 0.0015 * t)), 1, 5);

        for (var y = 0; y < h; y++)
        {
            var rowOffset = y * w;
            long sumR = 0, sumG = 0, sumB = 0;

            for (var x = xStart; x < xEnd; x++)
            {
                var p = pixels[rowOffset + x];
                sumR += p.Red;
                sumG += p.Green;
                sumB += p.Blue;
            }

            var mr = (float)sumR / span;
            var mg = (float)sumG / span;
            var mb = (float)sumB / span;
            meanR[y] = mr;
            meanG[y] = mg;
            meanB[y] = mb;

            double sumDev = 0;
            var outliers = 0;
            var edges = 0;

            var prev = pixels[rowOffset + xStart];
            for (var x = xStart; x < xEnd; x++)
            {
                var p = pixels[rowOffset + x];
                var dev = Math.Abs(p.Red - mr) + Math.Abs(p.Green - mg) + Math.Abs(p.Blue - mb);
                sumDev += dev;

                // Lower threshold (20 across R+G+B ≈ 7/channel) catches muted dark-mode text and code blocks.
                if (dev > 20f)
                {
                    outliers++;
                }

                if (x > xStart)
                {
                    var step = Math.Abs(p.Red - prev.Red)
                             + Math.Abs(p.Green - prev.Green)
                             + Math.Abs(p.Blue - prev.Blue);
                    if (step > 20)
                    {
                        edges++;
                    }
                }

                prev = p;
            }

            var mad = sumDev / (span * 3.0);
            intraUniform[y] = mad <= madThreshold && outliers <= maxOutliers && edges <= maxEdges;
        }

        // A row is collapsible/empty only if intra-uniform AND closely matches adjacent uniform background rows
        // (this preserves thin horizontal dividers and rule lines).
        var adjThreshold = (float)(15.0 + 12.0 * t);
        var result = new bool[h];

        for (var y = 0; y < h; y++)
        {
            if (!intraUniform[y])
            {
                continue;
            }

            var matchesPrev = y > 0 && intraUniform[y - 1]
                && ColorDist(meanR[y], meanG[y], meanB[y], meanR[y - 1], meanG[y - 1], meanB[y - 1]) <= adjThreshold;
            var matchesNext = y + 1 < h && intraUniform[y + 1]
                && ColorDist(meanR[y], meanG[y], meanB[y], meanR[y + 1], meanG[y + 1], meanB[y + 1]) <= adjThreshold;

            result[y] = matchesPrev || matchesNext;
        }

        return result;
    }

    private static bool[] AnalyzeColUniformity(SKColor[] pixels, int w, int h, double t)
    {
        var intraUniform = new bool[w];
        var meanR = new float[w];
        var meanG = new float[w];
        var meanB = new float[w];

        var yStart = h > 12 ? 2 : 0;
        var yEnd = h > 12 ? h - 2 : h;
        var span = Math.Max(1, yEnd - yStart);

        var madThreshold = 2.2 + 2.8 * t;
        var maxOutliers = Math.Clamp((int)(span * (0.001 + 0.002 * t)), 2, 6);
        var maxEdges = Math.Clamp((int)(span * (0.001 + 0.0015 * t)), 1, 5);

        for (var x = 0; x < w; x++)
        {
            long sumR = 0, sumG = 0, sumB = 0;

            for (var y = yStart; y < yEnd; y++)
            {
                var p = pixels[y * w + x];
                sumR += p.Red;
                sumG += p.Green;
                sumB += p.Blue;
            }

            var mr = (float)sumR / span;
            var mg = (float)sumG / span;
            var mb = (float)sumB / span;
            meanR[x] = mr;
            meanG[x] = mg;
            meanB[x] = mb;

            double sumDev = 0;
            var outliers = 0;
            var edges = 0;

            var prev = pixels[yStart * w + x];
            for (var y = yStart; y < yEnd; y++)
            {
                var p = pixels[y * w + x];
                var dev = Math.Abs(p.Red - mr) + Math.Abs(p.Green - mg) + Math.Abs(p.Blue - mb);
                sumDev += dev;

                if (dev > 20f)
                {
                    outliers++;
                }

                if (y > yStart)
                {
                    var step = Math.Abs(p.Red - prev.Red)
                             + Math.Abs(p.Green - prev.Green)
                             + Math.Abs(p.Blue - prev.Blue);
                    if (step > 20)
                    {
                        edges++;
                    }
                }

                prev = p;
            }

            var mad = sumDev / (span * 3.0);
            intraUniform[x] = mad <= madThreshold && outliers <= maxOutliers && edges <= maxEdges;
        }

        var adjThreshold = (float)(15.0 + 12.0 * t);
        var result = new bool[w];

        for (var x = 0; x < w; x++)
        {
            if (!intraUniform[x])
            {
                continue;
            }

            var matchesPrev = x > 0 && intraUniform[x - 1]
                && ColorDist(meanR[x], meanG[x], meanB[x], meanR[x - 1], meanG[x - 1], meanB[x - 1]) <= adjThreshold;
            var matchesNext = x + 1 < w && intraUniform[x + 1]
                && ColorDist(meanR[x], meanG[x], meanB[x], meanR[x + 1], meanG[x + 1], meanB[x + 1]) <= adjThreshold;

            result[x] = matchesPrev || matchesNext;
        }

        return result;
    }

    private static List<BandRun> FindCollapsibleRuns(bool[] protectedMask, int minRunPx, int seamPx)
    {
        var runs = new List<BandRun>();
        var len = protectedMask.Length;
        var effectiveMin = Math.Max(minRunPx, seamPx + 4);

        var i = 0;
        while (i < len)
        {
            if (protectedMask[i])
            {
                i++;
                continue;
            }

            var start = i;
            while (i < len && !protectedMask[i])
            {
                i++;
            }

            var end = i;
            if (end - start >= effectiveMin)
            {
                runs.Add(new BandRun(start, end));
            }
        }

        return runs;
    }

    private static List<BandRun> BuildKeptSlabs(int totalLength, List<BandRun> cuts)
    {
        var slabs = new List<BandRun>();
        var cursor = 0;

        foreach (var cut in cuts)
        {
            if (cut.Start > cursor)
            {
                slabs.Add(new BandRun(cursor, cut.Start));
            }

            cursor = cut.End;
        }

        if (cursor < totalLength)
        {
            slabs.Add(new BandRun(cursor, totalLength));
        }

        return slabs;
    }

    private static int ComputeCollapsedLength(List<BandRun> keptSlabs, int seamPx)
    {
        if (keptSlabs.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var slab in keptSlabs)
        {
            total += slab.Length;
        }

        total += (keptSlabs.Count - 1) * seamPx;
        return total;
    }

    private static float ColorDist(float r1, float g1, float b1, float r2, float g2, float b2)
        => Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2);

    private static double EstimateAverageLuminance(SKColor[] pixels, int w, int h)
    {
        var stepX = Math.Max(1, w / 32);
        var stepY = Math.Max(1, h / 32);
        double sum = 0;
        var count = 0;

        for (var y = 0; y < h; y += stepY)
        {
            var rowOffset = y * w;
            for (var x = 0; x < w; x += stepX)
            {
                var p = pixels[rowOffset + x];
                sum += 0.299 * p.Red + 0.587 * p.Green + 0.114 * p.Blue;
                count++;
            }
        }

        return count > 0 ? sum / count : 240.0;
    }
}
