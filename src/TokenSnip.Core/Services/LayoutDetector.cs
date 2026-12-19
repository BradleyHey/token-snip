using SkiaSharp;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

public sealed class LayoutDetector : ILayoutDetector
{
    public LayoutAnalysis Detect(SKBitmap bitmap, OcrResult ocr)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new LayoutAnalysis(
                AppLayoutKind.Unknown,
                0f,
                PixelRect.Empty,
                Array.Empty<PixelRect>(),
                Array.Empty<PixelRect>(),
                null,
                "Empty bitmap.");
        }

        var w = bitmap.Width;
        var h = bitmap.Height;
        var fullRect = new PixelRect(0, 0, w, h);

        if (w < 32 || h < 32)
        {
            return new LayoutAnalysis(
                AppLayoutKind.Unknown,
                0.2f,
                fullRect,
                Array.Empty<PixelRect>(),
                Array.Empty<PixelRect>(),
                null,
                "Image too small for layout classification.");
        }

        var blocks = ocr?.Blocks ?? Array.Empty<OcrBlock>();
        var pixels = new FastPixelView(bitmap);

        // 1. ModalDialog check first (floats over any underlying app layout).
        if (TryDetectModalDialog(pixels, w, h, out var modalBounds, out var modalConfidence, out var modalReason))
        {
            var clampedModal = modalBounds.Clamp(w, h);
            if (!clampedModal.IsEmpty)
            {
                return new LayoutAnalysis(
                    AppLayoutKind.ModalDialog,
                    modalConfidence,
                    clampedModal,
                    Array.Empty<PixelRect>(),
                    Array.Empty<PixelRect>(),
                    clampedModal,
                    modalReason);
            }
        }

        // 2. Detect horizontal top chrome & bottom status bar on all non-modal layouts.
        var chromeRegions = DetectChromeRegions(pixels, w, h, out var contentTop, out var contentBottom);
        if (contentBottom <= contentTop + 16)
        {
            contentTop = 0;
            contentBottom = h;
            chromeRegions = Array.Empty<PixelRect>();
        }

        var viewportBounds = new PixelRect(0, contentTop, w, contentBottom - contentTop).Clamp(w, h);

        // 3. Detect SidebarAndMain (with symmetric empty-margin guard for CenteredDocument).
        var sidebarRegions = DetectSidebarRegions(
            pixels,
            w,
            h,
            contentTop,
            contentBottom,
            blocks,
            out var mainLeft,
            out var mainRight,
            out var sidebarConfidence,
            out var sidebarReason);

        if (sidebarRegions.Count > 0)
        {
            var primaryBounds = new PixelRect(mainLeft, contentTop, mainRight - mainLeft, contentBottom - contentTop).Clamp(w, h);
            if (primaryBounds.IsEmpty)
                primaryBounds = viewportBounds;

            var reason = chromeRegions.Count > 0
                ? $"{sidebarReason} with {chromeRegions.Count} chrome band(s)."
                : sidebarReason;

            return new LayoutAnalysis(
                AppLayoutKind.SidebarAndMain,
                sidebarConfidence,
                primaryBounds,
                chromeRegions,
                sidebarRegions,
                null,
                reason);
        }

        // 4. Detect CenteredDocument (wide balanced uniform margins >= 16% on both sides).
        if (TryDetectCenteredDocument(
                pixels,
                w,
                h,
                contentTop,
                contentBottom,
                blocks,
                out var centeredBounds,
                out var centeredConfidence,
                out var centeredReason))
        {
            var clampedCentered = centeredBounds.Clamp(w, h);
            if (!clampedCentered.IsEmpty)
            {
                return new LayoutAnalysis(
                    AppLayoutKind.CenteredDocument,
                    centeredConfidence,
                    clampedCentered,
                    chromeRegions,
                    Array.Empty<PixelRect>(),
                    null,
                    centeredReason);
            }
        }

        // 5. Evaluate DenseTextOrTerminal vs MultiPaneDashboard.
        var isDenseText = TryDetectDenseTextOrTerminal(
            pixels,
            w,
            h,
            contentTop,
            contentBottom,
            blocks,
            out var denseConfidence,
            out var denseReason);

        var isDashboard = TryDetectMultiPaneDashboard(
            pixels,
            w,
            h,
            contentTop,
            contentBottom,
            out var dashboardConfidence,
            out var dashboardReason);

        if (isDenseText && (!isDashboard || denseConfidence >= dashboardConfidence))
        {
            return new LayoutAnalysis(
                AppLayoutKind.DenseTextOrTerminal,
                denseConfidence,
                viewportBounds,
                chromeRegions,
                Array.Empty<PixelRect>(),
                null,
                denseReason);
        }

        if (isDashboard)
        {
            return new LayoutAnalysis(
                AppLayoutKind.MultiPaneDashboard,
                dashboardConfidence,
                viewportBounds,
                chromeRegions,
                Array.Empty<PixelRect>(),
                null,
                dashboardReason);
        }

        // 6. Fallback: BrowserOrAppChrome if chrome strips were found, otherwise Unknown.
        if (chromeRegions.Count > 0)
        {
            return new LayoutAnalysis(
                AppLayoutKind.BrowserOrAppChrome,
                0.76f,
                viewportBounds,
                chromeRegions,
                Array.Empty<PixelRect>(),
                null,
                $"Detected {chromeRegions.Count} horizontal app chrome band(s).");
        }

        return new LayoutAnalysis(
            AppLayoutKind.Unknown,
            0.35f,
            fullRect,
            Array.Empty<PixelRect>(),
            Array.Empty<PixelRect>(),
            null,
            "No dominant structural layout pattern detected.");
    }

    private static bool TryDetectModalDialog(
        FastPixelView pixels,
        int w,
        int h,
        out PixelRect modalBounds,
        out float confidence,
        out string reason)
    {
        modalBounds = PixelRect.Empty;
        confidence = 0f;
        reason = string.Empty;

        if (w < 120 || h < 120)
            return false;

        // Sample the outer 4% border ring to estimate backdrop luminance & color.
        var borderX = Math.Max(4, w / 25);
        var borderY = Math.Max(4, h / 25);
        var edgeStepX = Math.Max(1, w / 160);
        var edgeStepY = Math.Max(1, h / 120);

        long sumR = 0, sumG = 0, sumB = 0, sumLum = 0, sumLumSq = 0;
        var count = 0;

        AccumulateBorderRect(pixels, 0, 0, w, borderY, edgeStepX, edgeStepY, ref sumR, ref sumG, ref sumB, ref sumLum, ref sumLumSq, ref count);
        AccumulateBorderRect(pixels, 0, h - borderY, w, h, edgeStepX, edgeStepY, ref sumR, ref sumG, ref sumB, ref sumLum, ref sumLumSq, ref count);
        AccumulateBorderRect(pixels, 0, borderY, borderX, h - borderY, edgeStepX, edgeStepY, ref sumR, ref sumG, ref sumB, ref sumLum, ref sumLumSq, ref count);
        AccumulateBorderRect(pixels, w - borderX, borderY, w, h - borderY, edgeStepX, edgeStepY, ref sumR, ref sumG, ref sumB, ref sumLum, ref sumLumSq, ref count);

        if (count == 0)
            return false;

        var bgR = (int)(sumR / count);
        var bgG = (int)(sumG / count);
        var bgB = (int)(sumB / count);
        var bgLum = (double)sumLum / count;
        var bgVar = Math.Max(0.0, (double)sumLumSq / count - bgLum * bgLum);
        var bgStd = Math.Sqrt(bgVar);

        // Build a 32x24 coarse grid over the image.
        const int gxCount = 32;
        const int gyCount = 24;
        var cellLum = new double[gxCount, gyCount];
        var cellColorDist = new double[gxCount, gyCount];

        var sampleStepX = Math.Max(2, w / 320);
        var sampleStepY = Math.Max(2, h / 240);

        for (var gy = 0; gy < gyCount; gy++)
        {
            var y0 = gy * h / gyCount;
            var y1 = (gy + 1) * h / gyCount;
            for (var gx = 0; gx < gxCount; gx++)
            {
                var x0 = gx * w / gxCount;
                var x1 = (gx + 1) * w / gxCount;

                long cLum = 0, cDist = 0;
                var cCount = 0;
                for (var y = y0; y < y1; y += sampleStepY)
                {
                    for (var x = x0; x < x1; x += sampleStepX)
                    {
                        pixels.GetRgb(x, y, out var r, out var g, out var b);
                        cLum += FastPixelView.Lum(r, g, b);
                        cDist += Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
                        cCount++;
                    }
                }

                if (cCount > 0)
                {
                    cellLum[gx, gy] = (double)cLum / cCount;
                    cellColorDist[gx, gy] = (double)cDist / cCount;
                }
            }
        }

        // Try brighter-card-on-dimmed-backdrop first (most common), then darker-card-on-uniform-light-backdrop.
        if (TryExtractModalComponent(cellLum, cellColorDist, bgLum, bgStd, brighterCard: true, pixels, w, h,
                out modalBounds, out confidence, out reason))
        {
            return true;
        }

        if (bgStd < 30.0 && bgLum > 120.0
            && TryExtractModalComponent(cellLum, cellColorDist, bgLum, bgStd, brighterCard: false, pixels, w, h,
                out modalBounds, out confidence, out reason))
        {
            return true;
        }

        return false;
    }

    private static void AccumulateBorderRect(
        FastPixelView pixels,
        int x0,
        int y0,
        int x1,
        int y1,
        int stepX,
        int stepY,
        ref long sumR,
        ref long sumG,
        ref long sumB,
        ref long sumLum,
        ref long sumLumSq,
        ref int count)
    {
        for (var y = y0; y < y1; y += stepY)
        {
            for (var x = x0; x < x1; x += stepX)
            {
                pixels.GetRgb(x, y, out var r, out var g, out var b);
                var lum = FastPixelView.Lum(r, g, b);
                sumR += r;
                sumG += g;
                sumB += b;
                sumLum += lum;
                sumLumSq += (long)lum * lum;
                count++;
            }
        }
    }

    private static bool TryExtractModalComponent(
        double[,] cellLum,
        double[,] cellColorDist,
        double bgLum,
        double bgStd,
        bool brighterCard,
        FastPixelView pixels,
        int w,
        int h,
        out PixelRect modalBounds,
        out float confidence,
        out string reason)
    {
        modalBounds = PixelRect.Empty;
        confidence = 0f;
        reason = string.Empty;

        var gxCount = cellLum.GetLength(0);
        var gyCount = cellLum.GetLength(1);
        var active = new bool[gxCount, gyCount];

        for (var gy = 0; gy < gyCount; gy++)
        {
            for (var gx = 0; gx < gxCount; gx++)
            {
                var diff = brighterCard ? cellLum[gx, gy] - bgLum : bgLum - cellLum[gx, gy];
                var isDistinct = brighterCard
                    ? (diff >= 26.0 || (bgStd < 24.0 && cellColorDist[gx, gy] >= 65.0 && diff >= 12.0))
                    : (diff >= 36.0 && bgStd < 28.0);
                active[gx, gy] = isDistinct;
            }
        }

        var visited = new bool[gxCount, gyCount];
        var queue = new Queue<(int X, int Y)>();

        var bestCount = 0;
        var secondBestCount = 0;
        var bestMinX = 0;
        var bestMaxX = 0;
        var bestMinY = 0;
        var bestMaxY = 0;
        var bestTouchesBorder = true;

        for (var gy = 0; gy < gyCount; gy++)
        {
            for (var gx = 0; gx < gxCount; gx++)
            {
                if (!active[gx, gy] || visited[gx, gy])
                    continue;

                var compCount = 0;
                var minX = gx;
                var maxX = gx;
                var minY = gy;
                var maxY = gy;
                var touchesBorder = false;

                visited[gx, gy] = true;
                queue.Enqueue((gx, gy));

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    compCount++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;
                    if (cx == 0 || cx == gxCount - 1 || cy == 0 || cy == gyCount - 1)
                        touchesBorder = true;

                    EnqueueIfActive(cx - 1, cy);
                    EnqueueIfActive(cx + 1, cy);
                    EnqueueIfActive(cx, cy - 1);
                    EnqueueIfActive(cx, cy + 1);
                }

                if (compCount > bestCount)
                {
                    secondBestCount = bestCount;
                    bestCount = compCount;
                    bestMinX = minX;
                    bestMaxX = maxX;
                    bestMinY = minY;
                    bestMaxY = maxY;
                    bestTouchesBorder = touchesBorder;
                }
                else if (compCount > secondBestCount)
                {
                    secondBestCount = compCount;
                }
            }
        }

        void EnqueueIfActive(int nx, int ny)
        {
            if (nx >= 0 && nx < gxCount && ny >= 0 && ny < gyCount && active[nx, ny] && !visited[nx, ny])
            {
                visited[nx, ny] = true;
                queue.Enqueue((nx, ny));
            }
        }

        if (bestCount < 12 || bestTouchesBorder)
            return false;

        // Disqualify multi-card layouts where a second large bright island exists.
        if (secondBestCount >= bestCount * 0.35 && secondBestCount >= 6)
            return false;

        var bboxCells = (bestMaxX - bestMinX + 1) * (bestMaxY - bestMinY + 1);
        var fillRatio = (double)bestCount / bboxCells;
        if (fillRatio < 0.72)
            return false;

        // Check active cells outside the modal bounding box (backdrop must remain mostly dimmed/uniform).
        var outsideActive = 0;
        var outsideTotal = 0;
        for (var gy = 0; gy < gyCount; gy++)
        {
            for (var gx = 0; gx < gxCount; gx++)
            {
                if (gx >= bestMinX && gx <= bestMaxX && gy >= bestMinY && gy <= bestMaxY)
                    continue;
                outsideTotal++;
                if (active[gx, gy])
                    outsideActive++;
            }
        }

        if (outsideTotal == 0 || (double)outsideActive / outsideTotal > 0.14)
            return false;

        // Coarse pixel bounds, then refine edges to pixel accuracy.
        var approxLeft = bestMinX * w / gxCount;
        var approxRight = (bestMaxX + 1) * w / gxCount;
        var approxTop = bestMinY * h / gyCount;
        var approxBottom = (bestMaxY + 1) * h / gyCount;

        var cellW = Math.Max(4, w / gxCount);
        var cellH = Math.Max(4, h / gyCount);

        var threshold = brighterCard ? bgLum + 22.0 : bgLum - 26.0;
        var refinedLeft = RefineVerticalEdge(pixels, approxLeft, cellW, approxTop, approxBottom, w, h, threshold, brighterCard, scanRightward: true);
        var refinedRight = RefineVerticalEdge(pixels, approxRight, cellW, approxTop, approxBottom, w, h, threshold, brighterCard, scanRightward: false);
        var refinedTop = RefineHorizontalEdge(pixels, approxTop, cellH, refinedLeft, refinedRight, w, h, threshold, brighterCard, scanDownward: true);
        var refinedBottom = RefineHorizontalEdge(pixels, approxBottom, cellH, refinedLeft, refinedRight, w, h, threshold, brighterCard, scanDownward: false);

        if (refinedRight <= refinedLeft + 24 || refinedBottom <= refinedTop + 24)
            return false;

        var cardW = refinedRight - refinedLeft;
        var cardH = refinedBottom - refinedTop;
        var wRatio = (double)cardW / w;
        var hRatio = (double)cardH / h;

        // Modal must occupy ~15%-75% (with slight tolerance) and be inset from all 4 edges.
        if (wRatio is < 0.14 or > 0.78 || hRatio is < 0.14 or > 0.78)
            return false;

        var leftMargin = (double)refinedLeft / w;
        var rightMargin = (double)(w - refinedRight) / w;
        var topMargin = (double)refinedTop / h;
        var bottomMargin = (double)(h - refinedBottom) / h;

        if (leftMargin < 0.05 || rightMargin < 0.05 || topMargin < 0.05 || bottomMargin < 0.05)
            return false;

        // Confirm ALL 4 surrounding backdrop regions contrast clearly with BOTH card mean and card median luminance.
        // Checking median luminance prevents a light document containing dark text lines from masquerading as a dark modal card.
        var cardMeanLum = MeasureMeanLum(pixels, refinedLeft + cardW / 10, refinedTop + cardH / 10,
            refinedRight - cardW / 10, refinedBottom - cardH / 10);
        var cardMedRgb = EstimateRegionMedianRgb(pixels, refinedLeft + cardW / 10, refinedTop + cardH / 10,
            refinedRight - cardW / 10, refinedBottom - cardH / 10);
        var cardMedLum = FastPixelView.Lum(cardMedRgb.R, cardMedRgb.G, cardMedRgb.B);

        var aboveLum = MeasureMeanLum(pixels, refinedLeft, Math.Max(0, refinedTop / 3), refinedRight, Math.Max(1, refinedTop - 4));
        var belowLum = MeasureMeanLum(pixels, refinedLeft, Math.Min(h - 1, refinedBottom + 4), refinedRight, Math.Min(h, refinedBottom + (h - refinedBottom) * 2 / 3));
        var leftLum = MeasureMeanLum(pixels, Math.Max(0, refinedLeft / 3), refinedTop, Math.Max(1, refinedLeft - 4), refinedBottom);
        var rightLum = MeasureMeanLum(pixels, Math.Min(w - 1, refinedRight + 4), refinedTop, Math.Min(w, refinedRight + (w - refinedRight) * 2 / 3), refinedBottom);

        const double minBackdropContrast = 22.0;
        var allFourDistinct = brighterCard
            ? (cardMeanLum - aboveLum >= minBackdropContrast
               && cardMeanLum - belowLum >= minBackdropContrast
               && cardMeanLum - leftLum >= minBackdropContrast
               && cardMeanLum - rightLum >= minBackdropContrast
               && cardMedLum - bgLum >= minBackdropContrast)
            : (aboveLum - cardMeanLum >= minBackdropContrast
               && belowLum - cardMeanLum >= minBackdropContrast
               && leftLum - cardMeanLum >= minBackdropContrast
               && rightLum - cardMeanLum >= minBackdropContrast
               && bgLum - cardMedLum >= minBackdropContrast);

        if (!allFourDistinct)
            return false;

        modalBounds = new PixelRect(refinedLeft, refinedTop, cardW, cardH).Clamp(w, h);
        var contrastStrength = Math.Clamp((Math.Abs(cardMeanLum - bgLum) - 20.0) / 100.0, 0.0, 1.0);
        confidence = (float)Math.Clamp(0.80 + 0.16 * contrastStrength * fillRatio, 0.78, 0.96);
        reason = $"Detected modal dialog card ({(int)(wRatio * 100)}%x{(int)(hRatio * 100)}%) surrounded by dimmed/uniform backdrop.";
        return true;
    }

    private static int RefineVerticalEdge(
        FastPixelView pixels,
        int approxX,
        int searchRadius,
        int yTop,
        int yBottom,
        int w,
        int h,
        double threshold,
        bool brighterCard,
        bool scanRightward)
    {
        var y0 = Math.Clamp(yTop + (yBottom - yTop) / 8, 0, h - 1);
        var y1 = Math.Clamp(yBottom - (yBottom - yTop) / 8, y0 + 1, h);
        var stepY = Math.Max(1, (y1 - y0) / 64);

        var startX = Math.Clamp(approxX - searchRadius, 0, w - 1);
        var endX = Math.Clamp(approxX + searchRadius, 0, w - 1);

        if (scanRightward)
        {
            for (var x = startX; x <= endX; x++)
            {
                if (ColumnMatchesCard(pixels, x, y0, y1, stepY, threshold, brighterCard))
                    return x;
            }
        }
        else
        {
            for (var x = endX; x >= startX; x--)
            {
                if (ColumnMatchesCard(pixels, x, y0, y1, stepY, threshold, brighterCard))
                    return Math.Min(w, x + 1);
            }
        }

        return Math.Clamp(approxX, 0, w);
    }

    private static int RefineHorizontalEdge(
        FastPixelView pixels,
        int approxY,
        int searchRadius,
        int xLeft,
        int xRight,
        int w,
        int h,
        double threshold,
        bool brighterCard,
        bool scanDownward)
    {
        var x0 = Math.Clamp(xLeft + (xRight - xLeft) / 8, 0, w - 1);
        var x1 = Math.Clamp(xRight - (xRight - xLeft) / 8, x0 + 1, w);
        var stepX = Math.Max(1, (x1 - x0) / 64);

        var startY = Math.Clamp(approxY - searchRadius, 0, h - 1);
        var endY = Math.Clamp(approxY + searchRadius, 0, h - 1);

        if (scanDownward)
        {
            for (var y = startY; y <= endY; y++)
            {
                if (RowMatchesCard(pixels, y, x0, x1, stepX, threshold, brighterCard))
                    return y;
            }
        }
        else
        {
            for (var y = endY; y >= startY; y--)
            {
                if (RowMatchesCard(pixels, y, x0, x1, stepX, threshold, brighterCard))
                    return Math.Min(h, y + 1);
            }
        }

        return Math.Clamp(approxY, 0, h);
    }

    private static bool ColumnMatchesCard(
        FastPixelView pixels, int x, int y0, int y1, int stepY, double threshold, bool brighterCard)
    {
        var hits = 0;
        var total = 0;
        for (var y = y0; y < y1; y += stepY)
        {
            var lum = pixels.GetLum(x, y);
            if (brighterCard ? lum >= threshold : lum <= threshold)
                hits++;
            total++;
        }

        return total > 0 && (double)hits / total >= 0.55;
    }

    private static bool RowMatchesCard(
        FastPixelView pixels, int y, int x0, int x1, int stepX, double threshold, bool brighterCard)
    {
        var hits = 0;
        var total = 0;
        for (var x = x0; x < x1; x += stepX)
        {
            var lum = pixels.GetLum(x, y);
            if (brighterCard ? lum >= threshold : lum <= threshold)
                hits++;
            total++;
        }

        return total > 0 && (double)hits / total >= 0.55;
    }

    private static double MeasureMeanLum(FastPixelView pixels, int x0, int y0, int x1, int y1)
    {
        if (x1 <= x0 || y1 <= y0)
            return 0;

        var stepX = Math.Max(1, (x1 - x0) / 32);
        var stepY = Math.Max(1, (y1 - y0) / 32);
        long sum = 0;
        var count = 0;

        for (var y = y0; y < y1; y += stepY)
        {
            for (var x = x0; x < x1; x += stepX)
            {
                sum += pixels.GetLum(x, y);
                count++;
            }
        }

        return count > 0 ? (double)sum / count : 0;
    }

    private static IReadOnlyList<PixelRect> DetectChromeRegions(
        FastPixelView pixels,
        int w,
        int h,
        out int contentTop,
        out int contentBottom)
    {
        contentTop = 0;
        contentBottom = h;

        if (h < 120 || w < 80)
            return Array.Empty<PixelRect>();

        var regions = new List<PixelRect>(2);
        var stepX = Math.Max(1, w / 240);

        // Top chrome band: 4% to 14.5% of viewport height.
        var minTopY = Math.Max(14, (int)(h * 0.038));
        var maxTopY = Math.Min(h / 3, (int)(h * 0.15));
        var bestTopY = -1;

        for (var y = minTopY; y <= maxTopY; y++)
        {
            if (IsHorizontalChromeBoundary(pixels, w, h, y, stepX))
                bestTopY = y; // Prefer bottom-most divider within top chrome band (captures tabs + toolbar).
        }

        if (bestTopY > 0)
        {
            var topH = Math.Min(h, bestTopY + 1);
            regions.Add(new PixelRect(0, 0, w, topH));
            contentTop = topH;
        }

        // Bottom status bar: bottom 2% to 7.5% of viewport height.
        var minBotY = Math.Max(contentTop + 32, (int)(h * 0.92));
        var maxBotY = Math.Min(h - 8, (int)(h * 0.982));
        var bestBotY = -1;

        for (var y = minBotY; y <= maxBotY; y++)
        {
            if (IsHorizontalChromeBoundary(pixels, w, h, y, stepX))
            {
                bestBotY = y; // Prefer top-most divider within thin bottom status band.
                break;
            }
        }

        if (bestBotY > contentTop + 16 && bestBotY < h)
        {
            // Guard: don't treat blank outer canvas padding at the bottom of a card dashboard as a bottom status bar
            // if the strip matches the outer left & right viewport margins and has virtually zero edges.
            var botStripBg = EstimateRegionMedianRgb(pixels, 0, bestBotY, w, h);
            var sideMarginW = Math.Max(4, w / 40);
            var leftMarginBg = EstimateRegionMedianRgb(pixels, 0, contentTop + 8, sideMarginW, bestBotY - 8);
            var rightMarginBg = EstimateRegionMedianRgb(pixels, w - sideMarginW, contentTop + 8, w, bestBotY - 8);
            var botEdgeDensity = MeasureEdgeDensity(pixels, 4, bestBotY + 2, w - 4, h - 2);
            var isBlankCanvasPadding = ColorDist(botStripBg, leftMarginBg) <= 14
                && ColorDist(botStripBg, rightMarginBg) <= 14
                && botEdgeDensity < 0.01;

            if (!isBlankCanvasPadding)
            {
                regions.Add(new PixelRect(0, bestBotY, w, h - bestBotY));
                contentBottom = bestBotY;
            }
        }

        return regions;
    }

    private static bool IsHorizontalChromeBoundary(FastPixelView pixels, int w, int h, int y, int stepX)
    {
        var yAbove = Math.Max(0, y - 1);
        var yBelow = Math.Min(h - 1, y + 1);
        var yAbove2 = Math.Max(0, y - 2);
        var yBelow2 = Math.Min(h - 1, y + 2);
        if (yAbove == yBelow)
            return false;

        var posJump = 0;
        var negJump = 0;
        var colorJump = 0;
        var lineContrast = 0;
        var total = 0;

        long sumRowR = 0, sumRowG = 0, sumRowB = 0;
        long sumAboveR = 0, sumAboveG = 0, sumAboveB = 0;
        long sumBelowR = 0, sumBelowG = 0, sumBelowB = 0;

        for (var x = 0; x < w; x += stepX)
        {
            pixels.GetRgb(x, yAbove, out var ar, out var ag, out var ab);
            pixels.GetRgb(x, y, out var cr, out var cg, out var cb);
            pixels.GetRgb(x, yBelow, out var br, out var bg, out var bb);
            pixels.GetRgb(x, yAbove2, out var a2r, out var a2g, out var a2b);
            pixels.GetRgb(x, yBelow2, out var b2r, out var b2g, out var b2b);

            var aLum = (FastPixelView.Lum(ar, ag, ab) + FastPixelView.Lum(a2r, a2g, a2b)) >> 1;
            var cLum = FastPixelView.Lum(cr, cg, cb);
            var bLum = (FastPixelView.Lum(br, bg, bb) + FastPixelView.Lum(b2r, b2g, b2b)) >> 1;

            sumRowR += cr; sumRowG += cg; sumRowB += cb;
            sumAboveR += ar; sumAboveG += ag; sumAboveB += ab;
            sumBelowR += br; sumBelowG += bg; sumBelowB += bb;

            var lumDelta = bLum - aLum;
            if (lumDelta >= 8) posJump++;
            else if (lumDelta <= -8) negJump++;

            var abColorDist = Math.Abs(ar - br) + Math.Abs(ag - bg) + Math.Abs(ab - bb);
            if (abColorDist >= 20) colorJump++;

            var diffAbove = Math.Abs(cLum - aLum) >= 8
                || Math.Abs(cr - ar) + Math.Abs(cg - ag) + Math.Abs(cb - ab) >= 20;
            var diffBelow = Math.Abs(cLum - bLum) >= 8
                || Math.Abs(cr - br) + Math.Abs(cg - bg) + Math.Abs(cb - bb) >= 20;
            if (diffAbove && diffBelow)
                lineContrast++;

            total++;
        }

        if (total == 0)
            return false;

        var meanAboveR = (int)(sumAboveR / total);
        var meanAboveG = (int)(sumAboveG / total);
        var meanAboveB = (int)(sumAboveB / total);
        var meanBelowR = (int)(sumBelowR / total);
        var meanBelowG = (int)(sumBelowG / total);
        var meanBelowB = (int)(sumBelowB / total);
        var bandColorDiff = Math.Abs(meanAboveR - meanBelowR)
            + Math.Abs(meanAboveG - meanBelowG)
            + Math.Abs(meanAboveB - meanBelowB);

        var consistentStepFrac = (double)Math.Max(posJump, negJump) / total;
        var colorStepFrac = (double)colorJump / total;

        // Real window/browser chrome spans edge-to-edge (unlike inset cards/panels inside a dashboard).
        var edgeSpan = Math.Clamp(w / 50, 4, 24);
        var hasEdgeToEdgeBoundary = HasHorizontalTransitionInSpan(pixels, 2, edgeSpan, y, h)
            && HasHorizontalTransitionInSpan(pixels, w - edgeSpan, w - 2, y, h);
        if (!hasEdgeToEdgeBoundary)
            return false;

        // Check broader strips above/below to confirm real background band transition (not a single text row).
        if ((consistentStepFrac >= 0.70 && bandColorDiff >= 12)
            || (colorStepFrac >= 0.74 && bandColorDiff >= 20))
        {
            var stripAbove = SampleBandMeanRgb(pixels, 0, Math.Max(0, y - 10), w, Math.Max(1, y - 1), stepX);
            var stripBelow = SampleBandMeanRgb(pixels, 0, Math.Min(h - 1, y + 2), w, Math.Min(h, y + 14), stepX);
            var stripDist = Math.Abs(stripAbove.R - stripBelow.R)
                + Math.Abs(stripAbove.G - stripBelow.G)
                + Math.Abs(stripAbove.B - stripBelow.B);
            if (stripDist >= 12)
                return true;
        }

        // Check crisp 1-2px horizontal separator line across >= 70% of width.
        var lineContrastFrac = (double)lineContrast / total;
        if (lineContrastFrac >= 0.70)
        {
            var meanRowR = (int)(sumRowR / total);
            var meanRowG = (int)(sumRowG / total);
            var meanRowB = (int)(sumRowB / total);
            var uniform = 0;

            for (var x = 0; x < w; x += stepX)
            {
                pixels.GetRgb(x, y, out var cr, out var cg, out var cb);
                if (Math.Abs(cr - meanRowR) + Math.Abs(cg - meanRowG) + Math.Abs(cb - meanRowB) <= 28)
                    uniform++;
            }

            if ((double)uniform / total >= 0.74)
                return true;
        }

        return false;
    }

    private static bool HasHorizontalTransitionInSpan(FastPixelView pixels, int x0, int x1, int y, int h)
    {
        if (x1 <= x0)
            return false;

        var yAbove = Math.Max(0, y - 2);
        var yBelow = Math.Min(h - 1, y + 2);
        var step = Math.Max(1, (x1 - x0) / 8);
        var hits = 0;
        var total = 0;

        for (var x = x0; x < x1; x += step)
        {
            pixels.GetRgb(x, yAbove, out var ar, out var ag, out var ab);
            pixels.GetRgb(x, y, out var cr, out var cg, out var cb);
            pixels.GetRgb(x, yBelow, out var br, out var bg, out var bb);

            var abDist = Math.Abs(ar - br) + Math.Abs(ag - bg) + Math.Abs(ab - bb);
            var caDist = Math.Abs(cr - ar) + Math.Abs(cg - ag) + Math.Abs(cb - ab);
            var cbDist = Math.Abs(cr - br) + Math.Abs(cg - bg) + Math.Abs(cb - bb);

            if (abDist >= 16 || (caDist >= 16 && cbDist >= 16))
                hits++;
            total++;
        }

        return total > 0 && (double)hits / total >= 0.50;
    }

    private static (int R, int G, int B) SampleBandMeanRgb(
        FastPixelView pixels, int x0, int y0, int x1, int y1, int stepX)
    {
        if (x1 <= x0 || y1 <= y0)
            return (0, 0, 0);

        var stepY = Math.Max(1, (y1 - y0) / 4);
        long sr = 0, sg = 0, sb = 0;
        var count = 0;

        for (var y = y0; y < y1; y += stepY)
        {
            for (var x = x0; x < x1; x += stepX)
            {
                pixels.GetRgb(x, y, out var r, out var g, out var b);
                sr += r; sg += g; sb += b;
                count++;
            }
        }

        return count > 0 ? ((int)(sr / count), (int)(sg / count), (int)(sb / count)) : (0, 0, 0);
    }

    private static IReadOnlyList<PixelRect> DetectSidebarRegions(
        FastPixelView pixels,
        int w,
        int h,
        int contentTop,
        int contentBottom,
        IReadOnlyList<OcrBlock> blocks,
        out int mainLeft,
        out int mainRight,
        out float confidence,
        out string reason)
    {
        mainLeft = 0;
        mainRight = w;
        confidence = 0f;
        reason = string.Empty;

        var contentH = contentBottom - contentTop;
        if (w < 160 || contentH < 60)
            return Array.Empty<PixelRect>();

        var stepY = Math.Max(2, contentH / 120);

        var leftMinX = Math.Max(20, (int)(w * 0.115));
        var leftMaxX = (int)(w * 0.345);
        var hasLeft = TryFindBestVerticalSplit(
            pixels, w, h, contentTop, contentBottom, leftMinX, leftMaxX, stepY, isLeft: true,
            out var leftX, out var leftScore, out var leftHasLine);

        var rightMinX = (int)(w * 0.695);
        var rightMaxX = Math.Min(w - 20, (int)(w * 0.885));
        var hasRight = TryFindBestVerticalSplit(
            pixels, w, h, contentTop, contentBottom, rightMinX, rightMaxX, stepY, isLeft: false,
            out var rightX, out var rightScore, out var rightHasLine);

        if (!hasLeft && !hasRight)
            return Array.Empty<PixelRect>();

        // Symmetric empty-margin guard: avoid confusing a CenteredDocument (blank gray margins on both sides)
        // with a SidebarAndMain layout.
        if (hasLeft && hasRight)
        {
            var leftWidth = leftX;
            var rightWidth = w - rightX;
            var symmetricWidths = Math.Abs(leftWidth - rightWidth) <= w * 0.10;
            if (symmetricWidths)
            {
                var leftBg = EstimateRegionMedianRgb(pixels, 0, contentTop, leftX, contentBottom);
                var rightBg = EstimateRegionMedianRgb(pixels, rightX, contentTop, w, contentBottom);
                var sameMarginColor = Math.Abs(leftBg.R - rightBg.R)
                    + Math.Abs(leftBg.G - rightBg.G)
                    + Math.Abs(leftBg.B - rightBg.B) <= 28;

                if (sameMarginColor)
                {
                    var leftRect = new PixelRect(0, contentTop, leftX, contentH);
                    var rightRect = new PixelRect(rightX, contentTop, w - rightX, contentH);
                    var leftOcr = CountBlocksInRect(blocks, leftRect);
                    var rightOcr = CountBlocksInRect(blocks, rightRect);
                    var leftEdge = MeasureEdgeDensity(pixels, 2, contentTop + 2, Math.Max(3, leftX - 4), contentBottom - 2);
                    var rightEdge = MeasureEdgeDensity(pixels, Math.Min(w - 3, rightX + 4), contentTop + 2, w - 2, contentBottom - 2);

                    if (leftOcr == 0 && rightOcr == 0 && leftEdge < 0.025 && rightEdge < 0.025)
                        return Array.Empty<PixelRect>();
                }
            }
        }

        var sidebars = new List<PixelRect>(2);
        var parts = new List<string>(2);

        if (hasLeft)
        {
            sidebars.Add(new PixelRect(0, contentTop, leftX, contentH));
            mainLeft = leftX;
            var pct = (int)Math.Round(100.0 * leftX / w);
            parts.Add($"left sidebar ({pct}% width{(leftHasLine ? ", vertical divider" : "")})");
        }

        if (hasRight)
        {
            sidebars.Add(new PixelRect(rightX, contentTop, w - rightX, contentH));
            mainRight = rightX;
            var pct = (int)Math.Round(100.0 * (w - rightX) / w);
            parts.Add($"right sidebar ({pct}% width{(rightHasLine ? ", vertical divider" : "")})");
        }

        if (mainRight - mainLeft < w * 0.30)
            return Array.Empty<PixelRect>();

        var bestScore = Math.Max(hasLeft ? leftScore : 0f, hasRight ? rightScore : 0f);
        confidence = Math.Clamp(0.74f + 0.22f * bestScore, 0.74f, 0.96f);
        reason = $"Detected {string.Join(" and ", parts)}";
        return sidebars;
    }

    private static bool TryFindBestVerticalSplit(
        FastPixelView pixels,
        int w,
        int h,
        int contentTop,
        int contentBottom,
        int minX,
        int maxX,
        int stepY,
        bool isLeft,
        out int bestX,
        out float bestScore,
        out bool hasDividerLine)
    {
        bestX = -1;
        bestScore = 0f;
        hasDividerLine = false;

        if (maxX <= minX)
            return false;

        var contentH = contentBottom - contentTop;
        var heightCoverageFactor = (double)contentH / h;

        var bestLineX = -1;
        var bestLineScore = 0f;
        var bestStepX = -1;
        var bestStepScore = 0f;

        for (var x = minX; x <= maxX; x++)
        {
            var xLeft1 = Math.Max(0, x - 1);
            var xLeft2 = Math.Max(0, x - 4);
            var xRight1 = Math.Min(w - 1, x + 1);
            var xRight2 = Math.Min(w - 1, x + 4);

            var posJump = 0;
            var negJump = 0;
            var colorJump = 0;
            var lineContrast = 0;
            var total = 0;

            long sumColR = 0, sumColG = 0, sumColB = 0;
            long sumLeftR = 0, sumLeftG = 0, sumLeftB = 0;
            long sumRightR = 0, sumRightG = 0, sumRightB = 0;

            for (var y = contentTop; y < contentBottom; y += stepY)
            {
                pixels.GetRgb(xLeft1, y, out var l1r, out var l1g, out var l1b);
                pixels.GetRgb(xLeft2, y, out var l2r, out var l2g, out var l2b);
                pixels.GetRgb(x, y, out var cr, out var cg, out var cb);
                pixels.GetRgb(xRight1, y, out var r1r, out var r1g, out var r1b);
                pixels.GetRgb(xRight2, y, out var r2r, out var r2g, out var r2b);

                var lr = (l1r + l2r) >> 1;
                var lg = (l1g + l2g) >> 1;
                var lb = (l1b + l2b) >> 1;
                var rr = (r1r + r2r) >> 1;
                var rg = (r1g + r2g) >> 1;
                var rb = (r1b + r2b) >> 1;

                var lLum = FastPixelView.Lum(lr, lg, lb);
                var cLum = FastPixelView.Lum(cr, cg, cb);
                var rLum = FastPixelView.Lum(rr, rg, rb);

                sumColR += cr; sumColG += cg; sumColB += cb;
                sumLeftR += lr; sumLeftG += lg; sumLeftB += lb;
                sumRightR += rr; sumRightG += rg; sumRightB += rb;

                // Both near and far samples on each side must agree for a true background step
                // (prevents a 1px vertical separator line from falsely registering as a step 3px away).
                var nearDelta = FastPixelView.Lum(r1r, r1g, r1b) - FastPixelView.Lum(l1r, l1g, l1b);
                var farDelta = FastPixelView.Lum(r2r, r2g, r2b) - FastPixelView.Lum(l2r, l2g, l2b);
                if (nearDelta >= 8 && farDelta >= 8) posJump++;
                else if (nearDelta <= -8 && farDelta <= -8) negJump++;

                var nearColorDist = Math.Abs(l1r - r1r) + Math.Abs(l1g - r1g) + Math.Abs(l1b - r1b);
                var farColorDist = Math.Abs(l2r - r2r) + Math.Abs(l2g - r2g) + Math.Abs(l2b - r2b);
                if (nearColorDist >= 20 && farColorDist >= 20) colorJump++;

                var diffL = Math.Abs(cLum - lLum) >= 8
                    || Math.Abs(cr - lr) + Math.Abs(cg - lg) + Math.Abs(cb - lb) >= 20;
                var diffR = Math.Abs(cLum - rLum) >= 8
                    || Math.Abs(cr - rr) + Math.Abs(cg - rg) + Math.Abs(cb - rb) >= 20;
                if (diffL && diffR)
                    lineContrast++;

                total++;
            }

            if (total == 0)
                continue;

            var consistentJumpFrac = (double)Math.Max(posJump, negJump) / total;
            var colorJumpFrac = (double)colorJump / total;
            var lineContrastFrac = (double)lineContrast / total;

            var meanLeftR = (int)(sumLeftR / total);
            var meanLeftG = (int)(sumLeftG / total);
            var meanLeftB = (int)(sumLeftB / total);
            var meanRightR = (int)(sumRightR / total);
            var meanRightG = (int)(sumRightG / total);
            var meanRightB = (int)(sumRightB / total);
            var edgeColorDiff = Math.Abs(meanLeftR - meanRightR)
                + Math.Abs(meanLeftG - meanRightG)
                + Math.Abs(meanLeftB - meanRightB);

            if (lineContrastFrac >= 0.60 && lineContrastFrac * heightCoverageFactor >= 0.50)
            {
                var meanColR = (int)(sumColR / total);
                var meanColG = (int)(sumColG / total);
                var meanColB = (int)(sumColB / total);
                var uniform = 0;

                for (var y = contentTop; y < contentBottom; y += stepY)
                {
                    pixels.GetRgb(x, y, out var cr, out var cg, out var cb);
                    if (Math.Abs(cr - meanColR) + Math.Abs(cg - meanColG) + Math.Abs(cb - meanColB) <= 28)
                        uniform++;
                }

                var uniformFrac = (double)uniform / total;
                if (uniformFrac >= 0.65)
                {
                    var lineScore = (float)(lineContrastFrac * 0.7 + uniformFrac * 0.3);
                    if (lineScore > bestLineScore)
                    {
                        bestLineScore = lineScore;
                        bestLineX = x;
                    }
                }
            }

            if ((consistentJumpFrac >= 0.62 && edgeColorDiff >= 12)
                || (colorJumpFrac >= 0.65 && edgeColorDiff >= 20))
            {
                var stepScore = (float)(Math.Max(consistentJumpFrac, colorJumpFrac) * 0.75
                    + Math.Min(1.0, edgeColorDiff / 120.0) * 0.25);
                if (stepScore > bestStepScore)
                {
                    bestStepScore = stepScore;
                    bestStepX = x;
                }
            }
        }

        // Validate step candidate against full sidebar/main median background colors.
        var stepValid = false;
        if (bestStepX >= 0)
        {
            var sideBg = isLeft
                ? EstimateRegionMedianRgb(pixels, 0, contentTop, bestStepX, contentBottom)
                : EstimateRegionMedianRgb(pixels, bestStepX, contentTop, w, contentBottom);
            var mainBg = isLeft
                ? EstimateRegionMedianRgb(pixels, bestStepX, contentTop, w, contentBottom)
                : EstimateRegionMedianRgb(pixels, 0, contentTop, bestStepX, contentBottom);

            var lumDiff = Math.Abs(FastPixelView.Lum(sideBg.R, sideBg.G, sideBg.B)
                - FastPixelView.Lum(mainBg.R, mainBg.G, mainBg.B));
            var colorDiff = Math.Abs(sideBg.R - mainBg.R)
                + Math.Abs(sideBg.G - mainBg.G)
                + Math.Abs(sideBg.B - mainBg.B);

            stepValid = lumDiff >= 8 || colorDiff >= 20;
        }

        if (bestLineX >= 0 && (!stepValid || bestLineScore >= bestStepScore))
        {
            bestX = bestLineX;
            bestScore = bestLineScore;
            hasDividerLine = true;
            return true;
        }

        if (stepValid)
        {
            bestX = bestStepX;
            bestScore = bestStepScore;
            hasDividerLine = bestLineX >= 0 && Math.Abs(bestLineX - bestStepX) <= 3;
            return true;
        }

        return false;
    }

    private static bool TryDetectCenteredDocument(
        FastPixelView pixels,
        int w,
        int h,
        int contentTop,
        int contentBottom,
        IReadOnlyList<OcrBlock> blocks,
        out PixelRect primaryBounds,
        out float confidence,
        out string reason)
    {
        primaryBounds = PixelRect.Empty;
        confidence = 0f;
        reason = string.Empty;

        var contentH = contentBottom - contentTop;
        if (w < 160 || contentH < 80)
            return false;

        var edgeStripW = Math.Max(4, w / 30);
        var leftEdgeBg = EstimateRegionMedianRgb(pixels, 0, contentTop, edgeStripW, contentBottom);
        var rightEdgeBg = EstimateRegionMedianRgb(pixels, w - edgeStripW, contentTop, w, contentBottom);

        var outerColorDiff = Math.Abs(leftEdgeBg.R - rightEdgeBg.R)
            + Math.Abs(leftEdgeBg.G - rightEdgeBg.G)
            + Math.Abs(leftEdgeBg.B - rightEdgeBg.B);
        if (outerColorDiff > 30)
            return false;

        var marginBgR = (leftEdgeBg.R + rightEdgeBg.R) / 2;
        var marginBgG = (leftEdgeBg.G + rightEdgeBg.G) / 2;
        var marginBgB = (leftEdgeBg.B + rightEdgeBg.B) / 2;

        // Mark columns active by OCR coverage or pixel activity/variance/color-shift from outer margin.
        var colActive = new bool[w];
        var viewportRect = new PixelRect(0, contentTop, w, contentH);
        var ocrInContent = 0;

        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i].Bounds.Clamp(w, h);
            if (b.IsEmpty || !viewportRect.Contains(b.CenterX, b.CenterY))
                continue;

            ocrInContent++;
            var bx0 = Math.Clamp(b.X, 0, w - 1);
            var bx1 = Math.Clamp(b.Right, 0, w);
            for (var x = bx0; x < bx1; x++)
                colActive[x] = true;
        }

        var stepY = Math.Max(2, contentH / 140);
        var stepX = w >= 900 ? 2 : 1;

        for (var x = 0; x < w; x += stepX)
        {
            if (colActive[x])
                continue;

            var activePixels = 0;
            var edges = 0;
            var total = 0;
            var prevLum = -1;

            for (var y = contentTop; y < contentBottom; y += stepY)
            {
                pixels.GetRgb(x, y, out var r, out var g, out var b);
                var lum = FastPixelView.Lum(r, g, b);
                var dist = Math.Abs(r - marginBgR) + Math.Abs(g - marginBgG) + Math.Abs(b - marginBgB);

                if (dist >= 18)
                    activePixels++;

                if (prevLum >= 0 && Math.Abs(lum - prevLum) >= 12)
                    edges++;

                prevLum = lum;
                total++;
            }

            if (total > 0 && ((double)activePixels / total >= 0.04 || (double)edges / total >= 0.035))
            {
                colActive[x] = true;
                if (stepX == 2 && x + 1 < w)
                    colActive[x + 1] = true;
            }
        }

        // Find sustained active column span [activeLeft, activeRight] ignoring isolated 1-2px noise.
        var activeLeft = -1;
        for (var x = 0; x <= w - 4; x++)
        {
            if (colActive[x] && colActive[x + 1] && (colActive[x + 2] || colActive[x + 3]))
            {
                activeLeft = x;
                break;
            }
        }

        var activeRight = -1;
        for (var x = w - 1; x >= 3; x--)
        {
            if (colActive[x] && colActive[x - 1] && (colActive[x - 2] || colActive[x - 3]))
            {
                activeRight = x + 1;
                break;
            }
        }

        if (activeLeft < 0 || activeRight <= activeLeft)
            return false;

        var leftMarginRatio = (double)activeLeft / w;
        var rightMarginRatio = (double)(w - activeRight) / w;
        var contentRatio = (double)(activeRight - activeLeft) / w;

        // Require >= 16% margin on BOTH sides, reasonably balanced, and meaningful central column.
        if (leftMarginRatio < 0.16 || rightMarginRatio < 0.16)
            return false;

        if (Math.Abs(leftMarginRatio - rightMarginRatio) > 0.14)
            return false;

        if (contentRatio is < 0.20 or > 0.68)
            return false;

        // Verify both margins are genuinely low-variance/uniform.
        var leftEdgeDensity = MeasureEdgeDensity(pixels, 2, contentTop + 2, Math.Max(3, activeLeft - 4), contentBottom - 2);
        var rightEdgeDensity = MeasureEdgeDensity(pixels, Math.Min(w - 3, activeRight + 4), contentTop + 2, w - 2, contentBottom - 2);
        if (leftEdgeDensity > 0.025 || rightEdgeDensity > 0.025)
            return false;

        // Verify the centered column actually contains visual/text content.
        var centerEdgeDensity = MeasureEdgeDensity(pixels, activeLeft, contentTop + 2, activeRight, contentBottom - 2);
        var centerBg = EstimateRegionMedianRgb(pixels, activeLeft, contentTop, activeRight, contentBottom);
        var centerColorDist = Math.Abs(centerBg.R - marginBgR)
            + Math.Abs(centerBg.G - marginBgG)
            + Math.Abs(centerBg.B - marginBgB);

        if (ocrInContent == 0 && centerEdgeDensity < 0.015 && centerColorDist < 18)
            return false;

        var pad = Math.Min(12, Math.Max(4, w / 160));
        var px = Math.Max(0, activeLeft - pad);
        var pr = Math.Min(w, activeRight + pad);
        primaryBounds = new PixelRect(px, contentTop, pr - px, contentH).Clamp(w, h);

        var balanceScore = 1.0 - Math.Abs(leftMarginRatio - rightMarginRatio) / 0.16;
        confidence = (float)Math.Clamp(0.76 + 0.16 * balanceScore, 0.76, 0.94);
        reason = $"Detected centered document column ({(int)(contentRatio * 100)}% width) with {(int)(leftMarginRatio * 100)}% left and {(int)(rightMarginRatio * 100)}% right uniform margins.";
        return true;
    }

    private static bool TryDetectDenseTextOrTerminal(
        FastPixelView pixels,
        int w,
        int h,
        int contentTop,
        int contentBottom,
        IReadOnlyList<OcrBlock> blocks,
        out float confidence,
        out string reason)
    {
        confidence = 0f;
        reason = string.Empty;

        var contentH = contentBottom - contentTop;
        if (w < 80 || contentH < 60 || blocks.Count < 5)
            return false;

        var viewport = new PixelRect(0, contentTop, w, contentH);
        var inContent = new List<OcrBlock>(blocks.Count);
        var heights = new List<int>(blocks.Count);

        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var rect = b.Bounds.Clamp(w, h);
            if (rect.IsEmpty || !viewport.Contains(rect.CenterX, rect.CenterY))
                continue;
            inContent.Add(b with { Bounds = rect });
            heights.Add(rect.Height);
        }

        if (inContent.Count < 6)
            return false;

        // Check uniform background across the 4 quadrants of the content area.
        var midX = w / 2;
        var midY = contentTop + contentH / 2;
        var q1 = EstimateRegionMedianRgb(pixels, 0, contentTop, midX, midY);
        var q2 = EstimateRegionMedianRgb(pixels, midX, contentTop, w, midY);
        var q3 = EstimateRegionMedianRgb(pixels, 0, midY, midX, contentBottom);
        var q4 = EstimateRegionMedianRgb(pixels, midX, midY, w, contentBottom);

        var maxQuadDiff = Math.Max(
            Math.Max(ColorDist(q1, q2), ColorDist(q1, q3)),
            Math.Max(ColorDist(q1, q4), Math.Max(ColorDist(q2, q3), Math.Max(ColorDist(q2, q4), ColorDist(q3, q4)))));
        if (maxQuadDiff > 36)
            return false;

        heights.Sort();
        var medianBlockH = Math.Max(6, heights[heights.Count / 2]);
        if (medianBlockH > contentH * 0.09)
            return false;

        // Group blocks into horizontal text lines.
        inContent.Sort(static (a, b) =>
        {
            var cmp = a.Bounds.CenterY.CompareTo(b.Bounds.CenterY);
            return cmp != 0 ? cmp : a.Bounds.X.CompareTo(b.Bounds.X);
        });

        var lineMergeTol = Math.Max(6, (int)(medianBlockH * 0.65));
        var lines = new List<(int Top, int Bottom, int CenterY, int MinX, int MaxR, int BlockCount, bool HasWideGap)>();

        foreach (var blk in inContent)
        {
            var r = blk.Bounds;
            if (lines.Count > 0 && Math.Abs(r.CenterY - lines[^1].CenterY) <= lineMergeTol)
            {
                var last = lines[^1];
                var hasGap = last.HasWideGap || (r.X - last.MaxR > w * 0.22);
                lines[^1] = (
                    Math.Min(last.Top, r.Y),
                    Math.Max(last.Bottom, r.Bottom),
                    (last.CenterY * last.BlockCount + r.CenterY) / (last.BlockCount + 1),
                    Math.Min(last.MinX, r.X),
                    Math.Max(last.MaxR, r.Right),
                    last.BlockCount + 1,
                    hasGap);
            }
            else
            {
                lines.Add((r.Y, r.Bottom, r.CenterY, r.X, r.Right, 1, false));
            }
        }

        if (lines.Count < 6)
            return false;

        // Reject strongly multi-column layouts (e.g. dashboard KPI/table columns with big horizontal gaps).
        var wideGapLines = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].HasWideGap)
                wideGapLines++;
        }

        if ((double)wideGapLines / lines.Count > 0.35)
            return false;

        // Check left-alignment of text lines.
        var startXs = new int[lines.Count];
        for (var i = 0; i < lines.Count; i++)
            startXs[i] = lines[i].MinX;
        Array.Sort(startXs);

        var anchorLeftX = startXs[lines.Count / 6]; // ~16th percentile allows a few indented/right lines.
        if (anchorLeftX > w * 0.28)
            return false;

        var leftAlignedCount = 0;
        var alignBand = Math.Max(24, (int)(w * 0.22));
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].MinX <= anchorLeftX + alignBand)
                leftAlignedCount++;
        }

        var leftAlignedRatio = (double)leftAlignedCount / lines.Count;
        if (leftAlignedRatio < 0.65)
            return false;

        // Check tight vertical line spacing.
        var gaps = new List<int>(lines.Count - 1);
        for (var i = 1; i < lines.Count; i++)
            gaps.Add(Math.Max(0, lines[i].Top - lines[i - 1].Bottom));

        gaps.Sort();
        var medianGap = gaps[gaps.Count / 2];
        var maxTightGap = Math.Max(22, (int)(medianBlockH * 2.0));
        if (medianGap > maxTightGap)
            return false;

        confidence = (float)Math.Clamp(0.75 + 0.18 * Math.Min(1.0, lines.Count / 16.0) * leftAlignedRatio, 0.75, 0.94);
        reason = $"Detected uniform background with {lines.Count} tightly spaced left-aligned text lines.";
        return true;
    }

    private static bool TryDetectMultiPaneDashboard(
        FastPixelView pixels,
        int w,
        int h,
        int contentTop,
        int contentBottom,
        out float confidence,
        out string reason)
    {
        confidence = 0f;
        reason = string.Empty;

        var contentH = contentBottom - contentTop;
        if (w < 200 || contentH < 120)
            return false;

        const int gxCount = 32;
        const int gyCount = 20;

        // Estimate canvas/gutter background color from the outer perimeter padding of the content viewport
        // (avoids mistaking large cards that cover >50% of the viewport for the canvas background).
        var padW = Math.Max(4, w / 48);
        var padH = Math.Max(4, contentH / 36);
        var leftEdgeBg = EstimateRegionMedianRgb(pixels, 0, contentTop, padW, contentBottom);
        var rightEdgeBg = EstimateRegionMedianRgb(pixels, w - padW, contentTop, w, contentBottom);
        var topEdgeBg = EstimateRegionMedianRgb(pixels, 0, contentTop, w, contentTop + padH);
        var canvasBg = (
            (leftEdgeBg.R + rightEdgeBg.R + topEdgeBg.R) / 3,
            (leftEdgeBg.G + rightEdgeBg.G + topEdgeBg.G) / 3,
            (leftEdgeBg.B + rightEdgeBg.B + topEdgeBg.B) / 3);

        var active = new bool[gxCount, gyCount];
        var cellHasVisualDetail = new bool[gxCount, gyCount];

        var stepX = Math.Max(2, w / 360);
        var stepY = Math.Max(2, contentH / 240);

        for (var gy = 0; gy < gyCount; gy++)
        {
            var y0 = contentTop + gy * contentH / gyCount;
            var y1 = contentTop + (gy + 1) * contentH / gyCount;
            for (var gx = 0; gx < gxCount; gx++)
            {
                var x0 = gx * w / gxCount;
                var x1 = (gx + 1) * w / gxCount;

                long sumLum = 0, sumLumSq = 0;
                var hEdges = 0;
                var hPairs = 0;
                var vEdges = 0;
                var vPairs = 0;
                var distinctFromCanvas = 0;
                var count = 0;

                for (var y = y0; y < y1; y += stepY)
                {
                    var prevLum = -1;
                    for (var x = x0; x < x1; x += stepX)
                    {
                        pixels.GetRgb(x, y, out var r, out var g, out var b);
                        var lum = FastPixelView.Lum(r, g, b);
                        sumLum += lum;
                        sumLumSq += (long)lum * lum;
                        var dist = Math.Abs(r - canvasBg.Item1) + Math.Abs(g - canvasBg.Item2) + Math.Abs(b - canvasBg.Item3);
                        if (dist >= 16)
                            distinctFromCanvas++;
                        if (prevLum >= 0)
                        {
                            if (Math.Abs(lum - prevLum) >= 12)
                                hEdges++;
                            hPairs++;
                        }
                        if (y + stepY < y1)
                        {
                            var downLum = pixels.GetLum(x, y + stepY);
                            if (Math.Abs(lum - downLum) >= 12)
                                vEdges++;
                            vPairs++;
                        }
                        prevLum = lum;
                        count++;
                    }
                }

                if (count == 0)
                    continue;

                var meanLum = (double)sumLum / count;
                var lumVar = Math.Max(0.0, (double)sumLumSq / count - meanLum * meanLum);
                var hEdgeDensity = hPairs > 0 ? (double)hEdges / hPairs : 0.0;
                var vEdgeDensity = vPairs > 0 ? (double)vEdges / vPairs : 0.0;
                var distinctFrac = (double)distinctFromCanvas / count;

                var isCardCell = distinctFrac >= 0.65;
                // Require 2D visual detail (both horizontal and vertical transitions) so a straight
                // card border encroaching on a gutter cell never bridges adjacent dashboard cards.
                var has2dEdges = hEdgeDensity >= 0.04 && vEdgeDensity >= 0.04;
                var hasDetail = (has2dEdges && (hEdgeDensity + vEdgeDensity >= 0.14 || lumVar >= 180.0))
                    || (lumVar >= 350.0 && distinctFrac >= 0.25 && hEdgeDensity >= 0.02 && vEdgeDensity >= 0.02);
                cellHasVisualDetail[gx, gy] = hasDetail;
                // Keep narrow gutters between cards inactive: a cell is active if it is predominantly
                // card/panel surface (>= 65% distinct from canvas) OR has genuinely high 2D visual detail.
                active[gx, gy] = isCardCell || hasDetail;
            }
        }

        // Extract 4-connected islands.
        var visited = new bool[gxCount, gyCount];
        var queue = new Queue<(int X, int Y)>();
        var islands = new List<(int MinX, int MaxX, int MinY, int MaxY, int Cells)>();

        for (var gy = 0; gy < gyCount; gy++)
        {
            for (var gx = 0; gx < gxCount; gx++)
            {
                if (!active[gx, gy] || visited[gx, gy])
                    continue;

                var minX = gx;
                var maxX = gx;
                var minY = gy;
                var maxY = gy;
                var cells = 0;
                var detailCells = 0;

                visited[gx, gy] = true;
                queue.Enqueue((gx, gy));

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    cells++;
                    if (cellHasVisualDetail[cx, cy]) detailCells++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    TryEnqueue(cx - 1, cy);
                    TryEnqueue(cx + 1, cy);
                    TryEnqueue(cx, cy - 1);
                    TryEnqueue(cx, cy + 1);
                }

                // Keep meaningful cards/widgets (>= 3 cells or >= 2 cells with real visual detail).
                if (cells >= 3 || (cells >= 2 && detailCells >= 1))
                    islands.Add((minX, maxX, minY, maxY, cells));
            }
        }

        void TryEnqueue(int nx, int ny)
        {
            if (nx >= 0 && nx < gxCount && ny >= 0 && ny < gyCount && active[nx, ny] && !visited[nx, ny])
            {
                visited[nx, ny] = true;
                queue.Enqueue((nx, ny));
            }
        }

        if (islands.Count < 2)
            return false;

        // Check horizontal (multi-column) and vertical (multi-row) separation between non-overlapping islands.
        var hasMultiCol = false;
        var hasMultiRow = false;
        var totalCells = 0;

        for (var i = 0; i < islands.Count; i++)
        {
            totalCells += islands[i].Cells;
            var a = islands[i];
            var aW = a.MaxX - a.MinX + 1;
            var aH = a.MaxY - a.MinY + 1;

            for (var j = i + 1; j < islands.Count; j++)
            {
                var b = islands[j];
                var bW = b.MaxX - b.MinX + 1;
                var bH = b.MaxY - b.MinY + 1;

                var overlapX = Math.Max(0, Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX) + 1);
                var overlapY = Math.Max(0, Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY) + 1);

                if (overlapX <= Math.Min(aW, bW) * 0.25)
                    hasMultiCol = true;
                if (overlapY <= Math.Min(aH, bH) * 0.25)
                    hasMultiRow = true;
            }
        }

        var coverage = (double)totalCells / (gxCount * gyCount);
        if (coverage < 0.08)
            return false;

        if (hasMultiCol && hasMultiRow && islands.Count >= 3)
        {
            confidence = (float)Math.Clamp(0.80 + 0.14 * Math.Min(1.0, islands.Count / 6.0), 0.80, 0.94);
            reason = $"Detected multi-pane dashboard with {islands.Count} visual islands across multiple rows and columns.";
            return true;
        }

        if (hasMultiCol && islands.Count >= 2 && coverage >= 0.14)
        {
            confidence = (float)Math.Clamp(0.74 + 0.12 * Math.Min(1.0, islands.Count / 4.0), 0.74, 0.86);
            reason = $"Detected multi-column dashboard with {islands.Count} distinct visual panes.";
            return true;
        }

        return false;
    }

    private static int CountBlocksInRect(IReadOnlyList<OcrBlock> blocks, PixelRect rect)
    {
        var count = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i].Bounds;
            if (!b.IsEmpty && rect.Contains(b.CenterX, b.CenterY))
                count++;
        }

        return count;
    }

    private static double MeasureEdgeDensity(FastPixelView pixels, int x0, int y0, int x1, int y1)
    {
        if (x1 <= x0 + 2 || y1 <= y0 + 2)
            return 0;

        var stepX = Math.Max(1, (x1 - x0) / 48);
        var stepY = Math.Max(1, (y1 - y0) / 48);
        var edges = 0;
        var total = 0;

        for (var y = y0; y < y1; y += stepY)
        {
            var prevLum = -1;
            for (var x = x0; x < x1; x += stepX)
            {
                var lum = pixels.GetLum(x, y);
                if (prevLum >= 0 && Math.Abs(lum - prevLum) >= 12)
                    edges++;
                prevLum = lum;
                total++;
            }
        }

        return total > 0 ? (double)edges / total : 0;
    }

    private static (int R, int G, int B) EstimateRegionMedianRgb(FastPixelView pixels, int x0, int y0, int x1, int y1)
    {
        if (x1 <= x0 || y1 <= y0)
            return (0, 0, 0);

        Span<int> histR = stackalloc int[256];
        Span<int> histG = stackalloc int[256];
        Span<int> histB = stackalloc int[256];

        var stepX = Math.Max(1, (x1 - x0) / 36);
        var stepY = Math.Max(1, (y1 - y0) / 36);
        var count = 0;

        for (var y = y0; y < y1; y += stepY)
        {
            for (var x = x0; x < x1; x += stepX)
            {
                pixels.GetRgb(x, y, out var r, out var g, out var b);
                histR[r]++;
                histG[g]++;
                histB[b]++;
                count++;
            }
        }

        if (count == 0)
            return (0, 0, 0);

        var half = count / 2;
        return (HistogramMedian(histR, half), HistogramMedian(histG, half), HistogramMedian(histB, half));
    }

    private static int HistogramMedian(ReadOnlySpan<int> hist, int half)
    {
        var acc = 0;
        for (var i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= half)
                return i;
        }

        return 0;
    }

    private static int ColorDist((int R, int G, int B) a, (int R, int G, int B) b)
        => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private readonly ref struct FastPixelView
    {
        private readonly SKBitmap _bitmap;
        private readonly ReadOnlySpan<byte> _span;
        private readonly int _rowBytes;
        private readonly SKColorType _colorType;
        private readonly bool _fastBgra;
        private readonly bool _fastRgba;
        private readonly bool _fastGray;

        public FastPixelView(SKBitmap bitmap)
        {
            _bitmap = bitmap;
            _span = bitmap.GetPixelSpan();
            _rowBytes = bitmap.RowBytes;
            _colorType = bitmap.ColorType;
            var hasSpan = !_span.IsEmpty && _rowBytes > 0;
            _fastBgra = hasSpan && _colorType == SKColorType.Bgra8888;
            _fastRgba = hasSpan && _colorType == SKColorType.Rgba8888;
            _fastGray = hasSpan && _colorType == SKColorType.Gray8;
        }

        public void GetRgb(int x, int y, out int r, out int g, out int b)
        {
            if (_fastBgra)
            {
                var idx = y * _rowBytes + (x << 2);
                b = _span[idx];
                g = _span[idx + 1];
                r = _span[idx + 2];
                return;
            }

            if (_fastRgba)
            {
                var idx = y * _rowBytes + (x << 2);
                r = _span[idx];
                g = _span[idx + 1];
                b = _span[idx + 2];
                return;
            }

            if (_fastGray)
            {
                var v = _span[y * _rowBytes + x];
                r = v;
                g = v;
                b = v;
                return;
            }

            var c = _bitmap.GetPixel(x, y);
            r = c.Red;
            g = c.Green;
            b = c.Blue;
        }

        public int GetLum(int x, int y)
        {
            GetRgb(x, y, out var r, out var g, out var b);
            return Lum(r, g, b);
        }

        public static int Lum(int r, int g, int b) => (r * 77 + g * 150 + b * 29) >> 8;
    }
}
