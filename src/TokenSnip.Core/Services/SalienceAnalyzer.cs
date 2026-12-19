using System.Text.RegularExpressions;
using SkiaSharp;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

public sealed class SalienceAnalyzer : ISalienceAnalyzer
{
    private const int GridCols = 16;
    private const int GridRows = 16;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex HighSeverityAlertRegex = new(
        @"\b(?:error|errors|exception|failed|failure|critical|fatal|traceback|unhandled|panic|crash)\b|\b(?:CS|TS)\d{4}\b|\bHTTP[/\s]*5\d{2}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex MediumSeverityAlertRegex = new(
        @"\b(?:warning|warn|denied|invalid|unauthorized|forbidden|timeout)\b|\bHTTP[/\s]*4\d{2}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private sealed class CandidateRegion
    {
        public required string Id { get; init; }
        public required PixelRect Bounds { get; init; }
        public required RegionKind Kind { get; init; }
        public required float SalienceScore { get; init; }
        public string? Label { get; init; }
        public bool IsKept { get; set; }
        public bool IsRedacted { get; set; }
        public RegionOverride UserOverride { get; set; } = RegionOverride.Auto;
    }

    public IReadOnlyList<AnalyzedRegion> Analyze(
        SKBitmap bitmap,
        OcrResult ocr,
        LayoutAnalysis layout,
        IReadOnlyList<SensitiveMatch> secrets,
        CompactionOptions options)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return Array.Empty<AnalyzedRegion>();

        var w = bitmap.Width;
        var h = bitmap.Height;
        options ??= new CompactionOptions();
        var blocks = ocr?.Blocks ?? Array.Empty<OcrBlock>();
        var secretList = secrets ?? Array.Empty<SensitiveMatch>();
        var chromeRegions = layout?.ChromeRegions ?? Array.Empty<PixelRect>();
        var sidebarRegions = layout?.SidebarRegions ?? Array.Empty<PixelRect>();
        var modalBounds = layout?.DetectedLayout == AppLayoutKind.ModalDialog
            ? layout.ModalCardBounds
            : null;
        var primaryBounds = layout is not null && !layout.PrimaryContentBounds.IsEmpty
            ? layout.PrimaryContentBounds.Clamp(w, h)
            : new PixelRect(0, 0, w, h);

        var pixels = new FastPixelView(bitmap);

        // Map secrets by OCR block index for O(1) lookup.
        var secretsByBlock = new Dictionary<int, SensitiveMatch>();
        for (var i = 0; i < secretList.Count; i++)
        {
            var s = secretList[i];
            if (s.BlockIndex >= 0 && !secretsByBlock.ContainsKey(s.BlockIndex))
                secretsByBlock[s.BlockIndex] = s;
        }

        var candidates = new List<CandidateRegion>(blocks.Count + 8);
        var clampedOcrRects = new List<PixelRect>(blocks.Count);

        // 1. Classify OCR blocks with deterministic IDs: ocr-0, ocr-1, ...
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var bounds = block.Bounds.Clamp(w, h);
            if (bounds.IsEmpty)
                continue;

            clampedOcrRects.Add(bounds);
            var id = $"ocr-{i}";
            var inChrome = IsInsideAny(bounds, chromeRegions);
            var inSidebar = IsInsideAny(bounds, sidebarRegions);
            var outsideModal = modalBounds is { IsEmpty: false } mb && OverlapFraction(bounds, mb) < 0.35;

            if (secretsByBlock.TryGetValue(i, out var secretMatch))
            {
                candidates.Add(new CandidateRegion
                {
                    Id = id,
                    Bounds = bounds,
                    Kind = RegionKind.SensitiveData,
                    SalienceScore = 0.85f,
                    Label = $"{secretMatch.PatternName}: {secretMatch.MaskedPreview}"
                });
                continue;
            }

            var text = block.Text ?? string.Empty;
            var hasHighAlertKeyword = MatchesSafe(HighSeverityAlertRegex, text);
            var hasMedAlertKeyword = !hasHighAlertKeyword && MatchesSafe(MediumSeverityAlertRegex, text);
            var hasKeywordAlert = hasHighAlertKeyword || hasMedAlertKeyword;

            var hasVisualAlert = !outsideModal && HasAlertPixelAccent(pixels, w, h, bounds, inChrome);

            if (hasKeywordAlert || hasVisualAlert)
            {
                var alertSalience = (hasKeywordAlert && hasVisualAlert) ? 1.00f
                    : hasHighAlertKeyword ? 0.98f
                    : hasMedAlertKeyword ? 0.96f
                    : 0.95f;

                candidates.Add(new CandidateRegion
                {
                    Id = id,
                    Bounds = bounds,
                    Kind = RegionKind.AlertOrError,
                    SalienceScore = alertSalience,
                    Label = FormatLabel(text)
                });
                continue;
            }

            if (outsideModal)
            {
                candidates.Add(new CandidateRegion
                {
                    Id = id,
                    Bounds = bounds,
                    Kind = RegionKind.DimmedBackdrop,
                    SalienceScore = 0.12f,
                    Label = FormatLabel(text)
                });
                continue;
            }

            if (inChrome)
            {
                candidates.Add(new CandidateRegion
                {
                    Id = id,
                    Bounds = bounds,
                    Kind = RegionKind.AppChrome,
                    SalienceScore = 0.20f,
                    Label = FormatLabel(text)
                });
                continue;
            }

            if (inSidebar)
            {
                candidates.Add(new CandidateRegion
                {
                    Id = id,
                    Bounds = bounds,
                    Kind = RegionKind.NavigationSidebar,
                    SalienceScore = 0.32f,
                    Label = FormatLabel(text)
                });
                continue;
            }

            candidates.Add(new CandidateRegion
            {
                Id = id,
                Bounds = bounds,
                Kind = RegionKind.PrimaryContent,
                SalienceScore = 0.72f,
                Label = FormatLabel(text)
            });
        }

        // 2. Coarse 16x16 pixel edge-density / variance grid to detect non-text VisualGraphic islands (vis-0, vis-1, ...).
        DetectVisualGraphicIslands(
            pixels,
            w,
            h,
            clampedOcrRects,
            chromeRegions,
            sidebarRegions,
            modalBounds,
            primaryBounds,
            candidates);

        // 3. Apply heuristic keep/redact policy (Focus mode vs standard modes).
        ApplyHeuristics(candidates, h, primaryBounds, options);

        // 4. Apply user RegionOverrides last (Keep, Cut, Redact always win over heuristics).
        ApplyOverrides(candidates, options.RegionOverrides);

        // 5. Materialize immutable AnalyzedRegion records.
        var output = new AnalyzedRegion[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            output[i] = new AnalyzedRegion(
                Id: c.Id,
                Bounds: c.Bounds,
                Kind: c.Kind,
                SalienceScore: c.SalienceScore,
                Label: c.Label,
                IsKept: c.IsKept,
                IsRedacted: c.IsRedacted,
                UserOverride: c.UserOverride);
        }

        return output;
    }

    private static void DetectVisualGraphicIslands(
        FastPixelView pixels,
        int w,
        int h,
        List<PixelRect> ocrRects,
        IReadOnlyList<PixelRect> chromeRegions,
        IReadOnlyList<PixelRect> sidebarRegions,
        PixelRect? modalBounds,
        PixelRect primaryBounds,
        List<CandidateRegion> candidates)
    {
        if (w < 48 || h < 48)
            return;

        var active = new bool[GridCols, GridRows];
        var cellEdge = new double[GridCols, GridRows];
        var cellVar = new double[GridCols, GridRows];
        var cellColor = new double[GridCols, GridRows];
        var cellRects = new PixelRect[GridCols, GridRows];

        var sampleBounds = primaryBounds.IsEmpty
            ? new PixelRect(0, 0, w, h)
            : primaryBounds.Clamp(w, h);

        // Inset sampling bounds by 3px along internal edges (chrome/sidebar/modal borders)
        // so grid cells never straddle high-contrast layout dividers.
        var insetLeft = sampleBounds.X > 0 ? Math.Min(sampleBounds.Right, sampleBounds.X + 3) : sampleBounds.X;
        var insetTop = sampleBounds.Y > 0 ? Math.Min(sampleBounds.Bottom, sampleBounds.Y + 3) : sampleBounds.Y;
        var insetRight = sampleBounds.Right < w ? Math.Max(insetLeft, sampleBounds.Right - 3) : sampleBounds.Right;
        var insetBottom = sampleBounds.Bottom < h ? Math.Max(insetTop, sampleBounds.Bottom - 3) : sampleBounds.Bottom;
        var safePrimary = new PixelRect(insetLeft, insetTop, insetRight - insetLeft, insetBottom - insetTop);
        if (safePrimary.Width < 24 || safePrimary.Height < 24)
            return;

        // Expand OCR boxes slightly to account for padded badges/banners containing text.
        var paddedOcrRects = new List<PixelRect>(ocrRects.Count);
        for (var i = 0; i < ocrRects.Count; i++)
        {
            var r = ocrRects[i];
            var pad = Math.Clamp(r.Height / 2, 4, 12);
            paddedOcrRects.Add(r.Expand(pad, w, h));
        }

        for (var gy = 0; gy < GridRows; gy++)
        {
            var y0 = gy * h / GridRows;
            var y1 = (gy + 1) * h / GridRows;
            var cellH = y1 - y0;
            if (cellH <= 0)
                continue;

            for (var gx = 0; gx < GridCols; gx++)
            {
                var x0 = gx * w / GridCols;
                var x1 = (gx + 1) * w / GridCols;
                var cellW = x1 - x0;
                if (cellW <= 0)
                    continue;

                var rawRect = new PixelRect(x0, y0, cellW, cellH);

                // Do not promote chrome, sidebar, or dimmed backdrop areas into protected visual graphics.
                if (IsInsideAny(rawRect, chromeRegions) || IsInsideAny(rawRect, sidebarRegions))
                    continue;

                if (modalBounds is { IsEmpty: false } mb && OverlapFraction(rawRect, mb) < 0.40)
                    continue;

                var rect = rawRect.Intersect(safePrimary);
                if (rect.Width < 8 || rect.Height < 8)
                    continue;

                cellRects[gx, gy] = rect;

                // Skip cells already heavily covered by OCR text (including padded banners/buttons).
                if (ComputeOcrCoverage(rect, paddedOcrRects) >= 0.45)
                    continue;

                var sx0 = rect.X;
                var sx1 = rect.Right;
                var sy0 = rect.Y;
                var sy1 = rect.Bottom;
                var stepX = Math.Max(1, rect.Width / 16);
                var stepY = Math.Max(1, rect.Height / 16);

                long sumLum = 0;
                long sumLumSq = 0;
                var edges = 0;
                var edgePairs = 0;
                var colorful = 0;
                var samples = 0;

                for (var y = sy0; y < sy1; y += stepY)
                {
                    var prevLum = -1;
                    for (var x = sx0; x < sx1; x += stepX)
                    {
                        pixels.GetRgb(x, y, out var r, out var g, out var b);
                        var lum = FastPixelView.Lum(r, g, b);

                        sumLum += lum;
                        sumLumSq += (long)lum * lum;

                        var maxC = Math.Max(r, Math.Max(g, b));
                        var minC = Math.Min(r, Math.Min(g, b));
                        if (maxC - minC >= 35)
                            colorful++;

                        if (prevLum >= 0)
                        {
                            if (Math.Abs(lum - prevLum) >= 14)
                                edges++;
                            edgePairs++;
                        }

                        if (y + stepY < sy1)
                        {
                            var downLum = pixels.GetLum(x, y + stepY);
                            if (Math.Abs(lum - downLum) >= 14)
                                edges++;
                            edgePairs++;
                        }

                        prevLum = lum;
                        samples++;
                    }
                }

                if (samples == 0)
                    continue;

                var meanLum = (double)sumLum / samples;
                var lumVar = Math.Max(0.0, (double)sumLumSq / samples - meanLum * meanLum);
                var edgeDensity = edgePairs > 0 ? (double)edges / edgePairs : 0.0;
                var colorDensity = (double)colorful / samples;

                cellEdge[gx, gy] = edgeDensity;
                cellVar[gx, gy] = lumVar;
                cellColor[gx, gy] = colorDensity;

                var isHighVarianceVisual =
                    (edgeDensity >= 0.09 && lumVar >= 160.0)
                    || (edgeDensity >= 0.05 && colorDensity >= 0.16 && lumVar >= 110.0)
                    || lumVar >= 620.0;

                active[gx, gy] = isHighVarianceVisual;
            }
        }

        // Group adjacent cells via 4-connected components in deterministic row-major order.
        var visited = new bool[GridCols, GridRows];
        var queue = new Queue<(int X, int Y)>();
        var visIndex = 0;

        for (var gy = 0; gy < GridRows; gy++)
        {
            for (var gx = 0; gx < GridCols; gx++)
            {
                if (!active[gx, gy] || visited[gx, gy])
                    continue;

                var unionRect = PixelRect.Empty;
                long occupiedArea = 0;
                var cellCount = 0;
                var borderCellCount = 0;
                var maxEdge = 0.0;
                var maxVar = 0.0;
                var maxColor = 0.0;

                visited[gx, gy] = true;
                queue.Enqueue((gx, gy));

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    cellCount++;
                    var cr = cellRects[cx, cy];
                    occupiedArea += cr.Area;
                    unionRect = unionRect.Union(cr);

                    if (cx == 0 || cx == GridCols - 1 || cy == 0 || cy == GridRows - 1)
                        borderCellCount++;

                    if (cellEdge[cx, cy] > maxEdge) maxEdge = cellEdge[cx, cy];
                    if (cellVar[cx, cy] > maxVar) maxVar = cellVar[cx, cy];
                    if (cellColor[cx, cy] > maxColor) maxColor = cellColor[cx, cy];

                    TryEnqueue(cx - 1, cy);
                    TryEnqueue(cx + 1, cy);
                    TryEnqueue(cx, cy - 1);
                    TryEnqueue(cx, cy + 1);
                }

                // Filter weak single-cell border artifacts.
                if (cellCount == 1 && maxEdge < 0.12 && !(maxColor >= 0.22 && maxVar >= 220.0) && maxVar < 900.0)
                    continue;

                // Reject outer-perimeter-only strips (e.g., desktop wallpaper peeking around a window
                // or a bottom OS dock/taskbar framing the screenshot — never a real in-app chart/graphic).
                if (cellCount >= 2 && (double)borderCellCount / cellCount >= 0.70)
                    continue;

                // Reject hollow L-shaped / U-shaped components whose axis-aligned bounding box mostly
                // encloses empty space (otherwise their unionRect falsely protects empty interior bands).
                var fillRatio = unionRect.Area > 0 ? (double)occupiedArea / unionRect.Area : 0.0;
                if (cellCount >= 3 && fillRatio < 0.45)
                    continue;

                var clamped = unionRect.Clamp(w, h);
                if (!primaryBounds.IsEmpty && clamped.IntersectsWith(primaryBounds))
                {
                    var clippedToPrimary = clamped.Intersect(primaryBounds);
                    if (!clippedToPrimary.IsEmpty && clippedToPrimary.Area >= clamped.Area / 2)
                        clamped = clippedToPrimary;
                }

                if (clamped.IsEmpty || clamped.Width < 12 || clamped.Height < 12)
                    continue;

                // Ensure the merged bounding box isn't mostly OCR text.
                if (ComputeOcrCoverage(clamped, ocrRects) >= 0.65)
                    continue;

                candidates.Add(new CandidateRegion
                {
                    Id = $"vis-{visIndex++}",
                    Bounds = clamped,
                    Kind = RegionKind.VisualGraphic,
                    SalienceScore = 0.78f,
                    Label = $"Visual graphic ({clamped.Width}x{clamped.Height})"
                });
            }
        }

        void TryEnqueue(int nx, int ny)
        {
            if (nx >= 0 && nx < GridCols && ny >= 0 && ny < GridRows && active[nx, ny] && !visited[nx, ny])
            {
                visited[nx, ny] = true;
                queue.Enqueue((nx, ny));
            }
        }
    }

    private static void ApplyHeuristics(
        List<CandidateRegion> candidates,
        int imageHeight,
        PixelRect primaryBounds,
        CompactionOptions options)
    {
        if (candidates.Count == 0)
            return;

        // Default auto-redaction for sensitive data.
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            c.IsRedacted = c.Kind == RegionKind.SensitiveData && options.AutoRedactSecrets;
        }

        // Focus mode (Compactness >= 90).
        if (options.Compactness >= 90)
        {
            ApplyFocusModeHeuristics(candidates, imageHeight, primaryBounds, options);
            return;
        }

        // Standard modes (Light / Balanced / Aggressive / Custom < 90).
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            c.IsKept = c.Kind switch
            {
                RegionKind.AlertOrError => options.ProtectAlertsAndVisuals || options.Compactness < 88,
                RegionKind.VisualGraphic => options.ProtectAlertsAndVisuals || options.Compactness < 75,
                RegionKind.SensitiveData => true,
                RegionKind.PrimaryContent => true,
                RegionKind.DimmedBackdrop => !options.TrimLayoutChrome && options.Compactness < 30,
                RegionKind.AppChrome => !options.TrimLayoutChrome && options.Compactness < 70,
                RegionKind.NavigationSidebar => options.TrimLayoutChrome
                    ? options.Compactness < 35
                    : options.Compactness < 75,
                _ => true
            };
        }
    }

    private static void ApplyFocusModeHeuristics(
        List<CandidateRegion> candidates,
        int imageHeight,
        PixelRect primaryBounds,
        CompactionOptions options)
    {
        var alerts = new List<CandidateRegion>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Kind == RegionKind.AlertOrError)
                alerts.Add(candidates[i]);
        }

        if (alerts.Count > 0)
        {
            var verticalWindow = Math.Max(140, (int)(imageHeight * 0.16));

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c.Kind == RegionKind.AlertOrError)
                {
                    c.IsKept = true;
                    continue;
                }

                if (c.Kind == RegionKind.DimmedBackdrop)
                {
                    c.IsKept = false;
                    continue;
                }

                if ((c.Kind is RegionKind.AppChrome or RegionKind.NavigationSidebar) && options.TrimLayoutChrome)
                {
                    c.IsKept = false;
                    continue;
                }

                // Keep nearby context regions within a generous vertical window of any alert.
                var nearAlert = false;
                for (var a = 0; a < alerts.Count; a++)
                {
                    var ab = alerts[a].Bounds;
                    var winTop = ab.Y - verticalWindow;
                    var winBottom = ab.Bottom + verticalWindow;
                    if (c.Bounds.Bottom >= winTop && c.Bounds.Y <= winBottom)
                    {
                        nearAlert = true;
                        break;
                    }
                }

                c.IsKept = nearAlert;
            }

            return;
        }

        // No alerts exist: keep highest-salience primary/visual regions.
        var eligible = new List<CandidateRegion>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            c.IsKept = false;

            if (c.Kind == RegionKind.DimmedBackdrop)
                continue;

            if ((c.Kind is RegionKind.AppChrome or RegionKind.NavigationSidebar) && options.TrimLayoutChrome)
                continue;

            eligible.Add(c);
        }

        if (eligible.Count == 0)
            eligible.AddRange(candidates);

        var centerX = primaryBounds.CenterX;
        var centerY = primaryBounds.CenterY;

        eligible.Sort((a, b) =>
        {
            var salCmp = b.SalienceScore.CompareTo(a.SalienceScore);
            if (salCmp != 0) return salCmp;

            // Tie-break: larger area & closer to primary content center.
            var areaCmp = b.Bounds.Area.CompareTo(a.Bounds.Area);
            if (areaCmp != 0) return areaCmp;

            var distA = Math.Abs(a.Bounds.CenterX - centerX) + Math.Abs(a.Bounds.CenterY - centerY);
            var distB = Math.Abs(b.Bounds.CenterX - centerX) + Math.Abs(b.Bounds.CenterY - centerY);
            return distA.CompareTo(distB);
        });

        var keepCount = Math.Max(1, (int)Math.Ceiling(eligible.Count * 0.40));
        for (var i = 0; i < eligible.Count; i++)
        {
            var c = eligible[i];
            if (i < keepCount || (options.ProtectAlertsAndVisuals && c.Kind == RegionKind.VisualGraphic))
                c.IsKept = true;
        }
    }

    private static void ApplyOverrides(
        List<CandidateRegion> candidates,
        IReadOnlyDictionary<string, RegionOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return;

        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (!overrides.TryGetValue(c.Id, out var ov) || ov == RegionOverride.Auto)
                continue;

            c.UserOverride = ov;
            switch (ov)
            {
                case RegionOverride.Keep:
                    c.IsKept = true;
                    c.IsRedacted = false;
                    break;
                case RegionOverride.Cut:
                    c.IsKept = false;
                    c.IsRedacted = false;
                    break;
                case RegionOverride.Redact:
                    c.IsKept = true;
                    c.IsRedacted = true;
                    break;
            }
        }
    }

    private static bool HasAlertPixelAccent(FastPixelView pixels, int w, int h, PixelRect bounds, bool inChrome)
    {
        // Inside chrome bars, only flag full red/amber banners (avoids false positives on OS close buttons).
        if (inChrome)
            return MeasureAlertAccentFraction(pixels, bounds) >= 0.25f;

        var padX = Math.Clamp(bounds.Height, 6, 22);
        var padY = Math.Clamp(bounds.Height / 2, 4, 12);
        var expanded = new PixelRect(
            bounds.X - padX,
            bounds.Y - padY,
            bounds.Width + padX * 2,
            bounds.Height + padY * 2).Clamp(w, h);

        if (MeasureAlertAccentFraction(pixels, expanded) >= 0.08f)
            return true;

        // Also check compact left-adjacent zone for red/amber error icons next to wide text lines.
        if (bounds.Height <= 64 && bounds.Width > bounds.Height * 3)
        {
            var iconProbe = new PixelRect(
                bounds.X - Math.Max(18, bounds.Height),
                bounds.Y - 4,
                Math.Max(24, bounds.Height + 12),
                bounds.Height + 8).Clamp(w, h);

            if (MeasureAlertAccentFraction(pixels, iconProbe) >= 0.20f)
                return true;
        }

        return false;
    }

    private static float MeasureAlertAccentFraction(FastPixelView pixels, PixelRect rect)
    {
        if (rect.IsEmpty)
            return 0f;

        var stepX = Math.Max(1, rect.Width / 40);
        var stepY = Math.Max(1, rect.Height / 24);
        var alertPixels = 0;
        var total = 0;

        for (var y = rect.Y; y < rect.Bottom; y += stepY)
        {
            for (var x = rect.X; x < rect.Right; x += stepX)
            {
                pixels.GetRgb(x, y, out var r, out var g, out var b);

                var isAlertRed = r >= 165 && (r - g) >= 55 && (r - b) >= 55;
                var isAlertAmber = r >= 185 && g >= 105 && g <= 215 && b <= 95 && (r - b) >= 90 && (r - g) >= 12;

                if (isAlertRed || isAlertAmber)
                    alertPixels++;

                total++;
            }
        }

        return total > 0 ? (float)alertPixels / total : 0f;
    }

    private static bool IsInsideAny(PixelRect rect, IReadOnlyList<PixelRect> containers)
    {
        for (var i = 0; i < containers.Count; i++)
        {
            var container = containers[i];
            if (container.IsEmpty)
                continue;

            if (container.Contains(rect.CenterX, rect.CenterY) || OverlapFraction(rect, container) >= 0.50)
                return true;
        }

        return false;
    }

    private static double OverlapFraction(PixelRect rect, PixelRect container)
    {
        var area = rect.Area;
        if (area <= 0 || container.IsEmpty)
            return 0.0;

        var inter = rect.Intersect(container);
        return inter.IsEmpty ? 0.0 : (double)inter.Area / area;
    }

    private static double ComputeOcrCoverage(PixelRect cell, List<PixelRect> ocrRects)
    {
        var cellArea = cell.Area;
        if (cellArea <= 0 || ocrRects.Count == 0)
            return 0.0;

        long covered = 0;
        for (var i = 0; i < ocrRects.Count; i++)
        {
            var inter = cell.Intersect(ocrRects[i]);
            if (!inter.IsEmpty)
                covered += inter.Area;
        }

        return Math.Min(1.0, (double)covered / cellArea);
    }

    private static bool MatchesSafe(Regex regex, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? FormatLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var compact = Regex.Replace(text.Trim(), @"\s+", " ");
        return compact.Length <= 64 ? compact : compact[..61] + "...";
    }

    private readonly ref struct FastPixelView
    {
        private readonly SKBitmap _bitmap;
        private readonly ReadOnlySpan<byte> _span;
        private readonly int _rowBytes;
        private readonly bool _fastBgra;
        private readonly bool _fastRgba;
        private readonly bool _fastGray;

        public FastPixelView(SKBitmap bitmap)
        {
            _bitmap = bitmap;
            _span = bitmap.GetPixelSpan();
            _rowBytes = bitmap.RowBytes;
            var colorType = bitmap.ColorType;
            var hasSpan = !_span.IsEmpty && _rowBytes > 0;
            _fastBgra = hasSpan && colorType == SKColorType.Bgra8888;
            _fastRgba = hasSpan && colorType == SKColorType.Rgba8888;
            _fastGray = hasSpan && colorType == SKColorType.Gray8;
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
