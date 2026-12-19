using System.Diagnostics;
using SkiaSharp;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

/// <summary>
/// Orchestrates the full screenshot compaction pipeline: layout analysis, secret redaction,
/// chrome/margin cropping, empty-band collapsing, OCR-guided downscaling with AI tile boundary
/// snapping, Markdown extraction, hybrid visual-only cropping, and multi-provider token estimation.
/// </summary>
public sealed class ImageCompactor : IImageCompactor
{
    private const double AiTileSnapTolerance = 0.12;
    private const int HybridMaxEdgePx = 512;
    private const int HybridTileGapPx = 6;
    private const float LowConfidenceOcrThreshold = 0.80f;

    private readonly ILayoutDetector _layoutDetector;
    private readonly ISecretPatternScanner _secretScanner;
    private readonly ISalienceAnalyzer _salienceAnalyzer;
    private readonly IBandCollapser _bandCollapser;
    private readonly IMarkdownFormatter _markdownFormatter;

    public ImageCompactor(
        ILayoutDetector layoutDetector,
        ISecretPatternScanner secretScanner,
        ISalienceAnalyzer salienceAnalyzer,
        IBandCollapser bandCollapser,
        IMarkdownFormatter markdownFormatter)
    {
        _layoutDetector = layoutDetector ?? throw new ArgumentNullException(nameof(layoutDetector));
        _secretScanner = secretScanner ?? throw new ArgumentNullException(nameof(secretScanner));
        _salienceAnalyzer = salienceAnalyzer ?? throw new ArgumentNullException(nameof(salienceAnalyzer));
        _bandCollapser = bandCollapser ?? throw new ArgumentNullException(nameof(bandCollapser));
        _markdownFormatter = markdownFormatter ?? throw new ArgumentNullException(nameof(markdownFormatter));
    }

    public CompactionResult Compact(
        ReadOnlySpan<byte> sourcePngBytes,
        OcrResult ocr,
        CompactionOptions options)
    {
        if (sourcePngBytes.IsEmpty)
        {
            throw new ArgumentException("Source PNG image bytes cannot be empty.", nameof(sourcePngBytes));
        }

        ocr ??= OcrResult.Empty();
        options ??= new CompactionOptions();

        var sw = Stopwatch.StartNew();

        // 1. Decode source PNG bitmap.
        using var sourceData = SKData.CreateCopy(sourcePngBytes);
        using var sourceBitmap = SKBitmap.Decode(sourceData)
            ?? throw new InvalidOperationException("Failed to decode source PNG bytes into a bitmap.");

        var origW = sourceBitmap.Width;
        var origH = sourceBitmap.Height;
        var compactness = Math.Clamp(options.Compactness, 0, 100);

        // 2. Detect layout, honoring explicit LayoutOverride when set.
        var detectedLayout = _layoutDetector.Detect(sourceBitmap, ocr);
        var layout = options.LayoutOverride != AppLayoutKind.Auto
            ? detectedLayout with
            {
                DetectedLayout = options.LayoutOverride,
                Reason = $"{detectedLayout.Reason} (manual override: {options.LayoutOverride})"
            }
            : detectedLayout;

        // 3. Scan for secrets and analyze region salience.
        var secrets = _secretScanner.Scan(ocr);
        var regions = _salienceAnalyzer.Analyze(sourceBitmap, ocr, layout, secrets, options);

        // 4. Clone working bitmap and permanently destroy pixels under redacted regions BEFORE cropping/scaling.
        using var workingBitmap = sourceBitmap.Copy();
        ApplyPermanentRedactions(workingBitmap, regions, secrets, options);

        // 5. Compute active crop rectangle (outer margins, modal dialog crop, chrome/sidebar trim).
        var keptRegions = regions.Where(r => r.IsKept).ToList();
        var activeCrop = ComputeActiveCrop(workingBitmap, layout, regions, keptRegions, options, compactness);

        var cutHorizontal = new List<PixelRect>();
        var cutVertical = new List<PixelRect>();
        RecordTrimmedMarginCuts(origW, origH, activeCrop, cutHorizontal, cutVertical);

        using var croppedBitmap = CropBitmap(workingBitmap, activeCrop);

        // 6. Collapse empty horizontal and vertical whitespace bands.
        var (collapsedBitmap, bandCutH, bandCutV) = _bandCollapser.Collapse(
            croppedBitmap,
            activeCrop,
            keptRegions,
            options);

        using (collapsedBitmap)
        {
            cutHorizontal.AddRange(bandCutH);
            cutVertical.AddRange(bandCutV);

            // 7. OCR-guided safe downscaling, AI tile boundary snapping, and optional text contrast boost.
            using var finalBitmap = DownscaleAndEnhance(collapsedBitmap, ocr, regions, options, compactness);

            // 8. Encode compacted image to PNG bytes.
            var compactedPngBytes = EncodePng(finalBitmap);
            var outW = finalBitmap.Width;
            var outH = finalBitmap.Height;

            // 9. Extract reading-order Markdown.
            var extractedMarkdown = _markdownFormatter.Format(ocr, layout, regions, secrets, options);

            // 10. Build Hybrid Visual-Only Crop (visuals, alerts, and low-confidence OCR regions).
            var (hybridVisualBytes, hybridW, hybridH) = BuildHybridVisualCrop(
                workingBitmap,
                activeCrop,
                ocr,
                regions);

            // 11. Estimate tokens across Claude, OpenAI, and Gemini.
            var originalEstimate = TokenEstimator.EstimateImage(origW, origH);
            var compactedEstimate = TokenEstimator.EstimateImage(outW, outH);
            var ocrOnlyEstimate = TokenEstimator.EstimateTextOnly(extractedMarkdown);
            var hybridEstimate = hybridVisualBytes is not null
                ? TokenEstimator.EstimateImage(hybridW, hybridH, ocrOnlyEstimate.TextTokens)
                : ocrOnlyEstimate;

            sw.Stop();

            return new CompactionResult(
                CompactedPngBytes: compactedPngBytes,
                OriginalWidth: origW,
                OriginalHeight: origH,
                OutputWidth: outW,
                OutputHeight: outH,
                Layout: layout,
                CutBandsHorizontal: cutHorizontal,
                CutBandsVertical: cutVertical,
                Regions: regions,
                DetectedSecrets: secrets,
                ExtractedMarkdown: extractedMarkdown,
                HybridVisualOnlyPngBytes: hybridVisualBytes,
                HybridVisualWidth: hybridW,
                HybridVisualHeight: hybridH,
                OriginalEstimate: originalEstimate,
                CompactedEstimate: compactedEstimate,
                HybridEstimate: hybridEstimate,
                OcrOnlyEstimate: ocrOnlyEstimate,
                Elapsed: sw.Elapsed);
        }
    }

    private static void ApplyPermanentRedactions(
        SKBitmap bitmap,
        IReadOnlyList<AnalyzedRegion> regions,
        IReadOnlyList<SensitiveMatch> secrets,
        CompactionOptions options)
    {
        var redactionRects = new List<PixelRect>();

        foreach (var region in regions)
        {
            if (region.IsRedacted && !region.Bounds.IsEmpty)
            {
                redactionRects.Add(region.Bounds.Expand(2, bitmap.Width, bitmap.Height));
            }
        }

        // Fallback: if AutoRedactSecrets is enabled and salience produced no region covering a detected secret,
        // still redact it unless explicitly overridden to Keep.
        if (options.AutoRedactSecrets && secrets.Count > 0)
        {
            foreach (var secret in secrets)
            {
                if (secret.Bounds.IsEmpty)
                {
                    continue;
                }

                var explicitlyKept = regions.Any(r =>
                    r.UserOverride == RegionOverride.Keep && r.Bounds.IntersectsWith(secret.Bounds));
                if (explicitlyKept)
                {
                    continue;
                }

                var alreadyCovered = redactionRects.Any(r =>
                    r.Intersect(secret.Bounds).Area >= secret.Bounds.Area * 0.8);
                if (!alreadyCovered)
                {
                    redactionRects.Add(secret.Bounds.Expand(2, bitmap.Width, bitmap.Height));
                }
            }
        }

        if (redactionRects.Count == 0)
        {
            return;
        }

        using var canvas = new SKCanvas(bitmap);
        using var blackFill = new SKPaint
        {
            Color = SKColors.Black,
            Style = SKPaintStyle.Fill,
            IsAntialias = false
        };
        using var labelPaint = new SKPaint
        {
            Color = new SKColor(150, 150, 150),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        foreach (var rect in redactionRects)
        {
            if (rect.IsEmpty)
            {
                continue;
            }

            var skRect = new SKRect(rect.X, rect.Y, rect.Right, rect.Bottom);
            canvas.DrawRect(skRect, blackFill);

            if (rect.Width >= 44 && rect.Height >= 11)
            {
                var fontSize = Math.Clamp(rect.Height * 0.55f, 8f, 13f);
                using var font = new SKFont(SKTypeface.Default, fontSize);
                const string label = "[REDACTED]";
                var textWidth = font.MeasureText(label);

                if (textWidth + 6f <= rect.Width)
                {
                    canvas.Save();
                    canvas.ClipRect(skRect);
                    var textX = rect.X + (rect.Width - textWidth) / 2f;
                    var textY = rect.Y + (rect.Height + fontSize * 0.72f) / 2f;
                    canvas.DrawText(label, textX, textY, font, labelPaint);
                    canvas.Restore();
                }
            }
        }
    }

    private static PixelRect ComputeActiveCrop(
        SKBitmap bitmap,
        LayoutAnalysis layout,
        IReadOnlyList<AnalyzedRegion> allRegions,
        List<AnalyzedRegion> keptRegions,
        CompactionOptions options,
        int compactness)
    {
        var w = bitmap.Width;
        var h = bitmap.Height;
        var fullRect = new PixelRect(0, 0, w, h);
        var activeCrop = fullRect;

        // 5a. Trim uniform solid outer margins when Compactness >= 10 (keep comfortable edge breathing room).
        if (compactness >= 10)
        {
            var pad = compactness >= 75 ? 6 : (compactness >= 45 ? 8 : 12);
            var trimmed = TrimUniformOuterMargins(bitmap, pad);
            if (!trimmed.IsEmpty)
            {
                activeCrop = trimmed;
            }
        }

        // 5b. Modal dialog tight crop.
        var isModalCrop = layout.DetectedLayout == AppLayoutKind.ModalDialog
            && layout.ModalCardBounds is { IsEmpty: false }
            && compactness >= 15;

        if (isModalCrop)
        {
            var modalBounds = layout.ModalCardBounds!.Value;
            var modalPad = compactness >= 75 ? 4 : (compactness >= 45 ? 8 : 12);
            activeCrop = modalBounds.Expand(modalPad, w, h);

            foreach (var region in allRegions)
            {
                if (region.UserOverride == RegionOverride.Keep && !region.Bounds.IsEmpty)
                {
                    activeCrop = activeCrop.Union(region.Bounds);
                }
            }
        }

        // 5c. Exclude chrome (>= 40) and sidebar (>= 70) regions unless protected by AlertOrError or user Keep.
        if (options.TrimLayoutChrome && compactness >= 40)
        {
            var exclusions = new List<PixelRect>();
            if (layout.ChromeRegions is not null)
            {
                exclusions.AddRange(layout.ChromeRegions);
            }

            if (compactness >= 70 && layout.SidebarRegions is not null)
            {
                exclusions.AddRange(layout.SidebarRegions);
            }

            foreach (var excl in exclusions)
            {
                if (excl.IsEmpty)
                {
                    continue;
                }

                if (ContainsProtectedRegion(excl, allRegions, options.ProtectAlertsAndVisuals))
                {
                    continue;
                }

                activeCrop = TrimEdgeExclusion(activeCrop, excl);
            }
        }

        // 5d. Ensure kept content is never clipped at any edge (with proportional character-safety padding).
        foreach (var kept in keptRegions)
        {
            if (kept.Bounds.IsEmpty)
            {
                continue;
            }

            if (isModalCrop
                && kept.UserOverride != RegionOverride.Keep
                && kept.Kind == RegionKind.DimmedBackdrop)
            {
                continue;
            }

            var padX = Math.Clamp(kept.Bounds.Height / 3, 8, 16);
            var padY = Math.Clamp(kept.Bounds.Height / 4, 6, 12);
            var paddedBounds = new PixelRect(
                kept.Bounds.X - padX,
                kept.Bounds.Y - padY,
                kept.Bounds.Width + padX * 2,
                kept.Bounds.Height + padY * 2).Clamp(w, h);

            activeCrop = activeCrop.Union(paddedBounds);
        }

        activeCrop = activeCrop.Clamp(w, h);
        return activeCrop.IsEmpty ? fullRect : activeCrop;
    }

    private static bool ContainsProtectedRegion(
        PixelRect candidateExclusion,
        IReadOnlyList<AnalyzedRegion> allRegions,
        bool protectAlertsAndVisuals)
    {
        foreach (var region in allRegions)
        {
            if (region.Bounds.IsEmpty || !candidateExclusion.IntersectsWith(region.Bounds))
            {
                continue;
            }

            if (region.UserOverride == RegionOverride.Keep)
            {
                return true;
            }

            if (protectAlertsAndVisuals && region.Kind == RegionKind.AlertOrError && region.IsKept)
            {
                return true;
            }
        }

        return false;
    }

    private static PixelRect TrimEdgeExclusion(PixelRect crop, PixelRect excl)
    {
        var intersection = crop.Intersect(excl);
        if (intersection.IsEmpty)
        {
            return crop;
        }

        var touchesTop = intersection.Y <= crop.Y + 4 && intersection.Bottom < crop.Bottom;
        var touchesBottom = intersection.Bottom >= crop.Bottom - 4 && intersection.Y > crop.Y;
        var touchesLeft = intersection.X <= crop.X + 4 && intersection.Right < crop.Right;
        var touchesRight = intersection.Right >= crop.Right - 4 && intersection.X > crop.X;

        var isHorizontalBar = intersection.Width >= crop.Width * 0.50;
        var isVerticalBar = intersection.Height >= crop.Height * 0.45;

        if (isHorizontalBar && touchesTop && !touchesBottom)
        {
            var newY = intersection.Bottom;
            if (crop.Bottom - newY >= 16)
            {
                return new PixelRect(crop.X, newY, crop.Width, crop.Bottom - newY);
            }
        }

        if (isHorizontalBar && touchesBottom && !touchesTop)
        {
            var newH = intersection.Y - crop.Y;
            if (newH >= 16)
            {
                return new PixelRect(crop.X, crop.Y, crop.Width, newH);
            }
        }

        if (isVerticalBar && touchesLeft && !touchesRight)
        {
            var newX = intersection.Right;
            if (crop.Right - newX >= 16)
            {
                return new PixelRect(newX, crop.Y, crop.Right - newX, crop.Height);
            }
        }

        if (isVerticalBar && touchesRight && !touchesLeft)
        {
            var newW = intersection.X - crop.X;
            if (newW >= 16)
            {
                return new PixelRect(crop.X, crop.Y, newW, crop.Height);
            }
        }

        return crop;
    }

    private static PixelRect TrimUniformOuterMargins(SKBitmap bitmap, int padding)
    {
        var w = bitmap.Width;
        var h = bitmap.Height;
        if (w < 16 || h < 16)
        {
            return new PixelRect(0, 0, w, h);
        }

        var pixels = bitmap.Pixels;
        const int tolerance = 18; // sum of |dR| + |dG| + |dB|

        bool IsUniformRow(int y, SKColor refColor)
        {
            var offset = y * w;
            for (var x = 0; x < w; x++)
            {
                var p = pixels[offset + x];
                if (Math.Abs(p.Red - refColor.Red) + Math.Abs(p.Green - refColor.Green) + Math.Abs(p.Blue - refColor.Blue) > tolerance)
                {
                    return false;
                }
            }
            return true;
        }

        bool IsUniformCol(int x, int y0, int y1, SKColor refColor)
        {
            for (var y = y0; y < y1; y++)
            {
                var p = pixels[y * w + x];
                if (Math.Abs(p.Red - refColor.Red) + Math.Abs(p.Green - refColor.Green) + Math.Abs(p.Blue - refColor.Blue) > tolerance)
                {
                    return false;
                }
            }
            return true;
        }

        var top = 0;
        var topColor = pixels[0];
        while (top < h - 1 && IsUniformRow(top, topColor))
        {
            top++;
        }

        var bottom = h;
        var bottomColor = pixels[(h - 1) * w];
        while (bottom > top + 1 && IsUniformRow(bottom - 1, bottomColor))
        {
            bottom--;
        }

        var left = 0;
        var leftColor = pixels[top * w];
        while (left < w - 1 && IsUniformCol(left, top, bottom, leftColor))
        {
            left++;
        }

        var right = w;
        var rightColor = pixels[top * w + (w - 1)];
        while (right > left + 1 && IsUniformCol(right - 1, top, bottom, rightColor))
        {
            right--;
        }

        // If the entire image is uniform, do not collapse to 1x1.
        if (right - left <= 2 || bottom - top <= 2)
        {
            return new PixelRect(0, 0, w, h);
        }

        // Only apply padding where a margin was actually trimmed.
        var finalLeft = left > 0 ? Math.Max(0, left - padding) : 0;
        var finalTop = top > 0 ? Math.Max(0, top - padding) : 0;
        var finalRight = right < w ? Math.Min(w, right + padding) : w;
        var finalBottom = bottom < h ? Math.Min(h, bottom + padding) : h;

        return new PixelRect(finalLeft, finalTop, finalRight - finalLeft, finalBottom - finalTop);
    }

    private static void RecordTrimmedMarginCuts(
        int origW,
        int origH,
        PixelRect activeCrop,
        List<PixelRect> cutHorizontal,
        List<PixelRect> cutVertical)
    {
        if (activeCrop.Y > 0)
        {
            cutHorizontal.Add(new PixelRect(0, 0, origW, activeCrop.Y));
        }

        if (activeCrop.Bottom < origH)
        {
            cutHorizontal.Add(new PixelRect(0, activeCrop.Bottom, origW, origH - activeCrop.Bottom));
        }

        if (activeCrop.X > 0 && activeCrop.Height > 0)
        {
            cutVertical.Add(new PixelRect(0, activeCrop.Y, activeCrop.X, activeCrop.Height));
        }

        if (activeCrop.Right < origW && activeCrop.Height > 0)
        {
            cutVertical.Add(new PixelRect(activeCrop.Right, activeCrop.Y, origW - activeCrop.Right, activeCrop.Height));
        }
    }

    private static SKBitmap CropBitmap(SKBitmap source, PixelRect crop)
    {
        if (crop.X == 0 && crop.Y == 0 && crop.Width == source.Width && crop.Height == source.Height)
        {
            return source.Copy();
        }

        var cropped = new SKBitmap(crop.Width, crop.Height, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(cropped);
        var srcRect = new SKRect(crop.X, crop.Y, crop.Right, crop.Bottom);
        var dstRect = new SKRect(0, 0, crop.Width, crop.Height);
        canvas.DrawBitmap(source, srcRect, dstRect);
        return cropped;
    }

    private static SKBitmap DownscaleAndEnhance(
        SKBitmap collapsedBitmap,
        OcrResult ocr,
        IReadOnlyList<AnalyzedRegion> regions,
        CompactionOptions options,
        int compactness)
    {
        var curW = collapsedBitmap.Width;
        var curH = collapsedBitmap.Height;
        var t = Math.Clamp((compactness - 20.0) / 75.0, 0.0, 1.0);

        // Max long-edge cap scales from 1568px at low compactness down to 768px at high compactness.
        var maxLongEdge = 1568.0 - (1568.0 - 768.0) * t;
        var curLong = Math.Max(curW, curH);
        var scaleFromEdge = curLong > maxLongEdge ? maxLongEdge / curLong : 1.0;

        // OCR-guided target text height scales from 18px at Compactness 20 down to 11px at Compactness 95.
        var targetTextPx = 18.0 - 7.0 * t;
        var minReadablePx = 13.0 - 3.5 * t; // 13px -> 9.5px safety floor for small 1x fonts
        var medianLinePx = ComputeMedianOcrLineHeight(ocr, regions);

        double scale;
        if (compactness < 15)
        {
            // Below compactness 15, preserve 1:1 pixel dimensions (matching BandCollapser/ModalCrop no-op threshold).
            scale = 1.0;
        }
        else if (medianLinePx > 0)
        {
            var ocrScale = Math.Min(1.0, targetTextPx / medianLinePx);
            var minSafeScale = Math.Min(1.0, minReadablePx / medianLinePx);
            scale = Math.Min(scaleFromEdge, ocrScale);
            scale = Math.Max(scale, minSafeScale);

            // Always respect the 1568px Claude max ceiling even for small fonts.
            if (curLong * scale > 1568.0)
            {
                scale = 1568.0 / curLong;
            }
        }
        else
        {
            scale = scaleFromEdge;
        }

        // Never upscale.
        scale = Math.Clamp(scale, 0.05, 1.0);

        var targetW = Math.Max(1, (int)Math.Round(curW * scale));
        var targetH = Math.Max(1, (int)Math.Round(curH * scale));

        if (options.SnapToAiTileBoundaries)
        {
            (targetW, targetH) = SnapToAiTileBoundaries(targetW, targetH, curW, curH);
        }

        // Never upscale after snapping either.
        targetW = Math.Clamp(targetW, 1, curW);
        targetH = Math.Clamp(targetH, 1, curH);

        SKBitmap resized;
        if (targetW < curW || targetH < curH)
        {
            var effectiveScale = Math.Min((double)targetW / curW, (double)targetH / curH);
            var sampling = effectiveScale < 0.5
                ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                : new SKSamplingOptions(SKCubicResampler.CatmullRom);

            var targetInfo = new SKImageInfo(targetW, targetH, collapsedBitmap.ColorType, collapsedBitmap.AlphaType);
            resized = collapsedBitmap.Resize(targetInfo, sampling) ?? collapsedBitmap.Copy();
        }
        else
        {
            resized = collapsedBitmap.Copy();
        }

        if (options.EnhanceTextContrast && compactness >= 45)
        {
            using (resized)
            {
                return ApplyTextContrastBoost(resized, compactness);
            }
        }

        return resized;
    }

    private static (int Width, int Height) SnapToAiTileBoundaries(int targetW, int targetH, int curW, int curH)
    {
        var bestScale = 1.0;

        // Check Gemini's 384x384 single-tile boundary if both dimensions are just above 384.
        var maxDim = Math.Max(targetW, targetH);
        if (maxDim > 384 && (maxDim - 384) / 384.0 <= AiTileSnapTolerance)
        {
            bestScale = Math.Min(bestScale, 384.0 / maxDim);
        }

        // Check 512 (OpenAI tile) and 768 (Gemini tile) multiples on both axes.
        var snapW = ComputeBestAxisSnapScale(targetW);
        var snapH = ComputeBestAxisSnapScale(targetH);

        var combined = Math.Min(bestScale, Math.Min(snapW, snapH));

        // Guard against excessive combined shrinkage from snapping.
        if (combined < 1.0 && combined >= 0.85)
        {
            var snappedW = Math.Max(1, (int)Math.Floor(targetW * combined + 1e-6));
            var snappedH = Math.Max(1, (int)Math.Floor(targetH * combined + 1e-6));

            // Snap cleanly onto exact boundary if rounding landed 1-2px over.
            snappedW = ClampExactBoundary(snappedW, targetW);
            snappedH = ClampExactBoundary(snappedH, targetH);

            return (Math.Min(snappedW, curW), Math.Min(snappedH, curH));
        }

        return (targetW, targetH);
    }

    private static double ComputeBestAxisSnapScale(int dim)
    {
        var bestScale = 1.0;

        ReadOnlySpan<int> tileSizes = [512, 768];
        foreach (var tile in tileSizes)
        {
            if (dim <= tile)
            {
                continue;
            }

            var snapped = (dim / tile) * tile;
            if (snapped <= 0 || dim == snapped)
            {
                continue;
            }

            var overhangRatio = (double)(dim - snapped) / snapped;
            if (overhangRatio <= AiTileSnapTolerance)
            {
                var candidateScale = (double)snapped / dim;
                if (candidateScale < bestScale)
                {
                    bestScale = candidateScale;
                }
            }
        }

        return bestScale;
    }

    private static int ClampExactBoundary(int value, int original)
    {
        ReadOnlySpan<int> tileSizes = [512, 768, 384];
        foreach (var tile in tileSizes)
        {
            if (value > tile && value % tile <= 2 && original > value)
            {
                return (value / tile) * tile;
            }
        }

        return value;
    }

    private static SKBitmap ApplyTextContrastBoost(SKBitmap bitmap, int compactness)
    {
        // Subtle contrast boost: 1.08 at Compactness 45 up to 1.15 at Compactness 95.
        var factor = (float)(1.08 + 0.07 * Math.Clamp((compactness - 45.0) / 50.0, 0.0, 1.0));
        var translate = (1f - factor) * 0.5f;

        float[] colorMatrix =
        [
            factor, 0f, 0f, 0f, translate,
            0f, factor, 0f, 0f, translate,
            0f, 0f, factor, 0f, translate,
            0f, 0f, 0f, 1f, 0f
        ];

        var enhanced = new SKBitmap(bitmap.Width, bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(enhanced);
        using var filter = SKColorFilter.CreateColorMatrix(colorMatrix);
        using var paint = new SKPaint { ColorFilter = filter };
        canvas.DrawBitmap(bitmap, 0, 0, paint);
        return enhanced;
    }

    private static double ComputeMedianOcrLineHeight(OcrResult ocr, IReadOnlyList<AnalyzedRegion> regions)
    {
        if (ocr.Blocks.Count == 0)
        {
            return 0.0;
        }

        var keptHeights = new List<int>();
        var allHeights = new List<int>();

        foreach (var block in ocr.Blocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text) || block.Bounds.Height < 6)
            {
                continue;
            }

            allHeights.Add(block.Bounds.Height);

            var isInCutRegion = false;
            var matchedAny = false;
            foreach (var region in regions)
            {
                if (region.Bounds.IntersectsWith(block.Bounds))
                {
                    matchedAny = true;
                    if (!region.IsKept)
                    {
                        isInCutRegion = true;
                    }
                    else
                    {
                        isInCutRegion = false;
                        break;
                    }
                }
            }

            if (!matchedAny || !isInCutRegion)
            {
                keptHeights.Add(block.Bounds.Height);
            }
        }

        var source = keptHeights.Count > 0 ? keptHeights : allHeights;
        if (source.Count == 0)
        {
            return 0.0;
        }

        source.Sort();
        var mid = source.Count / 2;
        return source.Count % 2 == 1
            ? source[mid]
            : (source[mid - 1] + source[mid]) / 2.0;
    }

    private static (byte[]? PngBytes, int Width, int Height) BuildHybridVisualCrop(
        SKBitmap redactedWorkingBitmap,
        PixelRect activeCrop,
        OcrResult ocr,
        IReadOnlyList<AnalyzedRegion> regions)
    {
        var w = redactedWorkingBitmap.Width;
        var h = redactedWorkingBitmap.Height;
        var candidates = new List<PixelRect>();

        // Kept VisualGraphic and AlertOrError regions.
        foreach (var region in regions)
        {
            if (!region.IsKept || region.Bounds.IsEmpty)
            {
                continue;
            }

            if (region.Kind is RegionKind.VisualGraphic or RegionKind.AlertOrError)
            {
                candidates.Add(region.Bounds.Clamp(w, h));
            }
        }

        // Low-confidence OCR blocks (< 0.80) that belong to kept regions (or active crop if unregioned).
        foreach (var block in ocr.Blocks)
        {
            if (block.Confidence >= LowConfidenceOcrThreshold || block.Bounds.IsEmpty)
            {
                continue;
            }

            var matchingRegion = regions
                .Where(r => r.Bounds.IntersectsWith(block.Bounds))
                .OrderByDescending(r => r.Bounds.Intersect(block.Bounds).Area)
                .FirstOrDefault();

            if (matchingRegion is not null)
            {
                if (matchingRegion.IsKept && !matchingRegion.IsRedacted)
                {
                    candidates.Add(matchingRegion.Bounds.Clamp(w, h));
                }
            }
            else if (activeCrop.IntersectsWith(block.Bounds))
            {
                candidates.Add(block.Bounds.Expand(6, w, h));
            }
        }

        if (candidates.Count == 0)
        {
            return (null, 0, 0);
        }

        var merged = MergeOverlappingRects(candidates);
        if (merged.Count == 0)
        {
            return (null, 0, 0);
        }

        // Pack merged visual crops vertically into a clean composite bitmap.
        merged.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));

        var packedW = merged.Max(r => r.Width);
        var packedH = merged.Sum(r => r.Height) + (merged.Count - 1) * HybridTileGapPx;

        if (packedW <= 0 || packedH <= 0)
        {
            return (null, 0, 0);
        }

        using var packed = new SKBitmap(packedW, packedH, redactedWorkingBitmap.ColorType, redactedWorkingBitmap.AlphaType);
        using (var canvas = new SKCanvas(packed))
        {
            canvas.Clear(new SKColor(240, 242, 245));
            var y = 0;

            foreach (var rect in merged)
            {
                var srcRect = new SKRect(rect.X, rect.Y, rect.Right, rect.Bottom);
                var dstRect = new SKRect(0, y, rect.Width, y + rect.Height);
                canvas.DrawBitmap(redactedWorkingBitmap, srcRect, dstRect);
                y += rect.Height + HybridTileGapPx;
            }
        }

        // Downscale hybrid visual crop to <= 512px max edge (never upscale).
        var maxEdge = Math.Max(packedW, packedH);
        if (maxEdge > HybridMaxEdgePx)
        {
            var scale = (double)HybridMaxEdgePx / maxEdge;
            var targetW = Math.Max(1, (int)Math.Round(packedW * scale));
            var targetH = Math.Max(1, (int)Math.Round(packedH * scale));
            var sampling = scale < 0.5
                ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                : new SKSamplingOptions(SKCubicResampler.CatmullRom);

            using var resized = packed.Resize(new SKImageInfo(targetW, targetH, packed.ColorType, packed.AlphaType), sampling)
                ?? packed.Copy();

            return (EncodePng(resized), resized.Width, resized.Height);
        }

        return (EncodePng(packed), packed.Width, packed.Height);
    }

    private static List<PixelRect> MergeOverlappingRects(List<PixelRect> rects)
    {
        var result = new List<PixelRect>();
        foreach (var rect in rects)
        {
            if (rect.IsEmpty)
            {
                continue;
            }

            var current = rect;
            var merged = true;
            while (merged)
            {
                merged = false;
                for (var i = result.Count - 1; i >= 0; i--)
                {
                    if (result[i].Expand(8, int.MaxValue / 2, int.MaxValue / 2).IntersectsWith(current))
                    {
                        current = current.Union(result[i]);
                        result.RemoveAt(i);
                        merged = true;
                    }
                }
            }

            result.Add(current);
        }

        return result;
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Failed to encode bitmap to PNG.");
        return data.ToArray();
    }
}
