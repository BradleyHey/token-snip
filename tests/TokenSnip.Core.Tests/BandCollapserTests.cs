using SkiaSharp;
using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using Xunit;

namespace TokenSnip.Core.Tests;

public sealed class BandCollapserTests
{
    private readonly BandCollapser _collapser = new();

    private static (SKBitmap Bitmap, PixelRect CropOrigin, List<AnalyzedRegion> KeptRegions) CreateGappedCanvas()
    {
        // Cropped bitmap is 800x600 positioned at source offset (120, 80).
        const int w = 800;
        const int h = 600;
        var cropOrigin = new PixelRect(120, 80, w, h);

        var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        // Four distinct colored content blocks separated by huge empty horizontal (y=120..440)
        // and vertical (x=220..560) white bands.
        using var bluePaint = new SKPaint { Color = SKColor.Parse("#2563EB"), Style = SKPaintStyle.Fill };
        using var greenPaint = new SKPaint { Color = SKColor.Parse("#16A34A"), Style = SKPaintStyle.Fill };
        using var redPaint = new SKPaint { Color = SKColor.Parse("#DC2626"), Style = SKPaintStyle.Fill };
        using var purplePaint = new SKPaint { Color = SKColor.Parse("#7C3AED"), Style = SKPaintStyle.Fill };

        var localTopLeft = new PixelRect(30, 30, 180, 80);
        var localTopRight = new PixelRect(580, 30, 180, 80);
        var localBotLeft = new PixelRect(30, 460, 180, 90);
        var localBotRight = new PixelRect(580, 460, 180, 90);

        canvas.DrawRect(localTopLeft.X, localTopLeft.Y, localTopLeft.Width, localTopLeft.Height, bluePaint);
        canvas.DrawRect(localTopRight.X, localTopRight.Y, localTopRight.Width, localTopRight.Height, greenPaint);
        canvas.DrawRect(localBotLeft.X, localBotLeft.Y, localBotLeft.Width, localBotLeft.Height, redPaint);
        canvas.DrawRect(localBotRight.X, localBotRight.Y, localBotRight.Width, localBotRight.Height, purplePaint);

        var keptRegions = new List<AnalyzedRegion>
        {
            new("r-tl", localTopLeft.Translate(cropOrigin.X, cropOrigin.Y), RegionKind.PrimaryContent, 0.8f, "TopLeft", true, false),
            new("r-tr", localTopRight.Translate(cropOrigin.X, cropOrigin.Y), RegionKind.VisualGraphic, 0.8f, "TopRight", true, false),
            new("r-bl", localBotLeft.Translate(cropOrigin.X, cropOrigin.Y), RegionKind.AlertOrError, 1.0f, "BotLeft", true, false),
            new("r-br", localBotRight.Translate(cropOrigin.X, cropOrigin.Y), RegionKind.PrimaryContent, 0.8f, "BotRight", true, false)
        };

        return (bitmap, cropOrigin, keptRegions);
    }

    [Fact]
    public void Collapse_RemovesEmptyHorizontalAndVerticalBands_ProtectsKeptRegions_AndReportsSourceCoords()
    {
        var (cropped, cropOrigin, keptRegions) = CreateGappedCanvas();
        using var _ = cropped;

        var options = new CompactionOptions
        {
            Compactness = 60,
            CollapseEmptyBands = true
        };

        var (collapsed, cutH, cutV) = _collapser.Collapse(cropped, cropOrigin, keptRegions, options);
        using var __ = collapsed;

        // Dimensions should shrink substantially on BOTH axes (320px vertical gap & 340px horizontal gap removed).
        Assert.True(collapsed.Width < cropped.Width - 200,
            $"Expected significant width reduction; original={cropped.Width}, collapsed={collapsed.Width}");
        Assert.True(collapsed.Height < cropped.Height - 200,
            $"Expected significant height reduction; original={cropped.Height}, collapsed={collapsed.Height}");

        Assert.NotEmpty(cutH);
        Assert.NotEmpty(cutV);

        // Every cut band must be in source coordinates (within cropOrigin) and must NOT intersect any kept region!
        foreach (var hBand in cutH)
        {
            Assert.Equal(cropOrigin.X, hBand.X);
            Assert.Equal(cropOrigin.Width, hBand.Width);
            Assert.True(hBand.Y >= cropOrigin.Y && hBand.Bottom <= cropOrigin.Bottom,
                $"Horizontal cut {hBand} fell outside cropOrigin {cropOrigin}.");

            foreach (var kept in keptRegions)
            {
                Assert.False(hBand.IntersectsWith(kept.Bounds),
                    $"Horizontal cut {hBand} intersected protected kept region {kept.Id} ({kept.Bounds}).");
            }
        }

        foreach (var vBand in cutV)
        {
            Assert.Equal(cropOrigin.Y, vBand.Y);
            Assert.Equal(cropOrigin.Height, vBand.Height);
            Assert.True(vBand.X >= cropOrigin.X && vBand.Right <= cropOrigin.Right,
                $"Vertical cut {vBand} fell outside cropOrigin {cropOrigin}.");

            foreach (var kept in keptRegions)
            {
                Assert.False(vBand.IntersectsWith(kept.Bounds),
                    $"Vertical cut {vBand} intersected protected kept region {kept.Id} ({kept.Bounds}).");
            }
        }

        // Verify all 4 colored blocks actually survived in the collapsed output bitmap!
        var pixels = collapsed.Pixels;
        Assert.Contains(pixels, p => p.Red == 0x25 && p.Green == 0x63 && p.Blue == 0xEB); // Blue block
        Assert.Contains(pixels, p => p.Red == 0x16 && p.Green == 0xA3 && p.Blue == 0x4A); // Green block
        Assert.Contains(pixels, p => p.Red == 0xDC && p.Green == 0x26 && p.Blue == 0x26); // Red block
        Assert.Contains(pixels, p => p.Red == 0x7C && p.Green == 0x3A && p.Blue == 0xED); // Purple block
    }

    [Fact]
    public void Collapse_WhenCollapseEmptyBandsIsFalse_IsNoOp()
    {
        var (cropped, cropOrigin, keptRegions) = CreateGappedCanvas();
        using var _ = cropped;

        var options = new CompactionOptions
        {
            Compactness = 80,
            CollapseEmptyBands = false
        };

        var (collapsed, cutH, cutV) = _collapser.Collapse(cropped, cropOrigin, keptRegions, options);
        using var __ = collapsed;

        Assert.Equal(cropped.Width, collapsed.Width);
        Assert.Equal(cropped.Height, collapsed.Height);
        Assert.Empty(cutH);
        Assert.Empty(cutV);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(14)]
    public void Collapse_WhenCompactnessBelow15_IsNoOp(int compactness)
    {
        var (cropped, cropOrigin, keptRegions) = CreateGappedCanvas();
        using var _ = cropped;

        var options = new CompactionOptions
        {
            Compactness = compactness,
            CollapseEmptyBands = true
        };

        var (collapsed, cutH, cutV) = _collapser.Collapse(cropped, cropOrigin, keptRegions, options);
        using var __ = collapsed;

        Assert.Equal(cropped.Width, collapsed.Width);
        Assert.Equal(cropped.Height, collapsed.Height);
        Assert.Empty(cutH);
        Assert.Empty(cutV);
    }

    [Fact]
    public void Collapse_CompletelyUniformBlankImage_NeverCollapsesToEmpty()
    {
        using var blank = new SKBitmap(400, 300, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(blank))
        {
            canvas.Clear(SKColors.White);
        }

        var options = new CompactionOptions { Compactness = 80, CollapseEmptyBands = true };
        var (collapsed, cutH, cutV) = _collapser.Collapse(
            blank,
            new PixelRect(0, 0, 400, 300),
            Array.Empty<AnalyzedRegion>(),
            options);
        using var _ = collapsed;

        Assert.Equal(400, collapsed.Width);
        Assert.Equal(300, collapsed.Height);
        Assert.Empty(cutH);
        Assert.Empty(cutV);
    }

    [Fact]
    public void Collapse_DarkModeMutedCodeBlockWithoutOcr_IsNeverCollapsedAtBalancedOrAggressive()
    {
        // Reproduces dark-mode UI (like a chat/IDE) where a muted gray code block sits inside a dark card
        // and OCR did not produce a region for it, with a huge empty gap above and below.
        const int w = 1200;
        const int h = 520;
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColor.Parse("#111318"));

            // Bright heading at top (covered by OCR)
            using var whitePaint = new SKPaint { Color = SKColor.Parse("#F1F5F9"), IsAntialias = true };
            using var headingFont = new SKFont(SKTypeface.Default, 22);
            canvas.DrawText("Try the app:", 60, 48, headingFont, whitePaint);

            // Muted dark code card at y=220..290 with subtle gray bash command (NOT covered by OCR)
            using var cardPaint = new SKPaint { Color = SKColor.Parse("#191C23"), Style = SKPaintStyle.Fill };
            canvas.DrawRect(60, 220, 560, 68, cardPaint);

            using var mutedCodePaint = new SKPaint { Color = SKColor.Parse("#5A6270"), IsAntialias = true };
            using var codeFont = new SKFont(SKTypeface.Default, 16);
            canvas.DrawText("cd ~/Developer/personal/token-snip", 80, 258, codeFont, mutedCodePaint);

            // Bright footer at bottom (covered by OCR)
            canvas.DrawText("Workspace tip: ready to commit.", 60, 470, headingFont, whitePaint);
        }

        var keptRegions = new List<AnalyzedRegion>
        {
            new("ocr-0", new PixelRect(60, 26, 150, 26), RegionKind.PrimaryContent, 0.72f, "Try the app:", true, false),
            new("ocr-1", new PixelRect(60, 448, 340, 26), RegionKind.PrimaryContent, 0.72f, "Workspace tip", true, false)
        };

        var codeCardRect = new PixelRect(60, 220, 560, 68);

        foreach (var preset in new[] { CompactionPreset.Balanced, CompactionPreset.Aggressive })
        {
            var (collapsed, cutH, _) = _collapser.Collapse(
                bmp,
                new PixelRect(0, 0, w, h),
                keptRegions,
                CompactionOptions.FromPreset(preset));
            using var __ = collapsed;

            // Empty gaps above and below should still collapse significantly
            Assert.True(collapsed.Height < h - 120,
                $"[{preset}] Expected empty gaps to collapse; orig={h}, collapsed={collapsed.Height}");

            // None of the horizontal cuts may slice through the muted code text row (y=244..264)!
            var textBand = new PixelRect(0, 244, w, 20);
            foreach (var cut in cutH)
            {
                Assert.False(cut.IntersectsWith(textBand),
                    $"[{preset}] Horizontal cut {cut} sliced through muted dark-mode code text band {textBand}!");
            }

            // Verify muted code pixels actually survived in the collapsed output!
            Assert.Contains(collapsed.Pixels, p => p.Red >= 70 && p.Green >= 80 && p.Blue >= 95 && p.Red <= 120);
            _ = codeCardRect;
        }
    }
}
