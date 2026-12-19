using SkiaSharp;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using TokenSnip.Core.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace TokenSnip.Core.Tests;

public sealed class ImageCompactorTests
{
    private readonly IImageCompactor _compactor = TokenSnipPipeline.CreateDefaultCompactor();
    private readonly ITestOutputHelper _output;

    public ImageCompactorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static SKBitmap DecodePng(byte[] pngBytes)
    {
        using var data = SKData.CreateCopy(pngBytes);
        return SKBitmap.Decode(data)
            ?? throw new InvalidOperationException("Failed to decode output PNG bytes.");
    }

    [Theory]
    [InlineData("CenteredDocument")]
    [InlineData("SidebarAndMain")]
    [InlineData("DenseTextOrTerminal")]
    [InlineData("ModalDialog")]
    [InlineData("MultiPaneDashboard")]
    public void Compact_ProgressivePresets_AchieveMeaningfulPixelAndTokenReductions(string scenarioName)
    {
        var scenario = scenarioName switch
        {
            "CenteredDocument" => SyntheticScreenshotFactory.CreateCenteredDocument(),
            "SidebarAndMain" => SyntheticScreenshotFactory.CreateSidebarAndMain(),
            "DenseTextOrTerminal" => SyntheticScreenshotFactory.CreateDenseTextOrTerminal(),
            "ModalDialog" => SyntheticScreenshotFactory.CreateModalDialog(),
            "MultiPaneDashboard" => SyntheticScreenshotFactory.CreateMultiPaneDashboard(),
            _ => throw new ArgumentOutOfRangeException(nameof(scenarioName))
        };

        var light = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Light));
        var balanced = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Balanced));
        var aggressive = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Aggressive));
        var focus = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Focus));

        _output.WriteLine(
            $"[{scenarioName}] Layout={balanced.Layout.DetectedLayout} | Orig={scenario.Width}x{scenario.Height} " +
            $"(Claude={balanced.OriginalEstimate.ClaudeTokens}, OpenAI={balanced.OriginalEstimate.OpenAiTokens}, Gemini={balanced.OriginalEstimate.GeminiTokens})");
        _output.WriteLine(
            $"  Light:      {light.OutputWidth}x{light.OutputHeight} ({light.AreaReductionPercent:F1}% area) | Claude={light.CompactedEstimate.ClaudeTokens} ({TokenEstimator.SavingsPercent(light.OriginalEstimate.ClaudeTokens, light.CompactedEstimate.ClaudeTokens):F1}% saved)");
        _output.WriteLine(
            $"  Balanced:   {balanced.OutputWidth}x{balanced.OutputHeight} ({balanced.AreaReductionPercent:F1}% area) | Claude={balanced.CompactedEstimate.ClaudeTokens} ({TokenEstimator.SavingsPercent(balanced.OriginalEstimate.ClaudeTokens, balanced.CompactedEstimate.ClaudeTokens):F1}% saved)");
        _output.WriteLine(
            $"  Aggressive: {aggressive.OutputWidth}x{aggressive.OutputHeight} ({aggressive.AreaReductionPercent:F1}% area) | Claude={aggressive.CompactedEstimate.ClaudeTokens} ({TokenEstimator.SavingsPercent(aggressive.OriginalEstimate.ClaudeTokens, aggressive.CompactedEstimate.ClaudeTokens):F1}% saved)");
        _output.WriteLine(
            $"  Focus:      {focus.OutputWidth}x{focus.OutputHeight} ({focus.AreaReductionPercent:F1}% area) | Claude={focus.CompactedEstimate.ClaudeTokens} ({TokenEstimator.SavingsPercent(focus.OriginalEstimate.ClaudeTokens, focus.CompactedEstimate.ClaudeTokens):F1}% saved)");

        // Valid PNG outputs with non-zero dimensions
        Assert.NotEmpty(light.CompactedPngBytes);
        Assert.NotEmpty(balanced.CompactedPngBytes);
        Assert.NotEmpty(aggressive.CompactedPngBytes);
        Assert.NotEmpty(focus.CompactedPngBytes);

        // Progressive non-increasing pixel area & Claude vision tokens from Light -> Balanced -> Aggressive -> Focus
        long origArea = (long)scenario.Width * scenario.Height;
        long lightArea = (long)light.OutputWidth * light.OutputHeight;
        long balancedArea = (long)balanced.OutputWidth * balanced.OutputHeight;
        long aggressiveArea = (long)aggressive.OutputWidth * aggressive.OutputHeight;
        long focusArea = (long)focus.OutputWidth * focus.OutputHeight;

        Assert.True(balancedArea < origArea, $"[{scenarioName}] Expected Balanced area ({balancedArea}) < original ({origArea}).");
        Assert.True(balancedArea <= lightArea, $"[{scenarioName}] Expected Balanced area ({balancedArea}) <= Light ({lightArea}).");
        Assert.True(aggressiveArea <= balancedArea, $"[{scenarioName}] Expected Aggressive area ({aggressiveArea}) <= Balanced ({balancedArea}).");
        Assert.True(focusArea <= aggressiveArea, $"[{scenarioName}] Expected Focus area ({focusArea}) <= Aggressive ({aggressiveArea}).");

        Assert.True(balanced.CompactedEstimate.ClaudeTokens < balanced.OriginalEstimate.ClaudeTokens,
            $"[{scenarioName}] Expected Balanced Claude tokens ({balanced.CompactedEstimate.ClaudeTokens}) < original ({balanced.OriginalEstimate.ClaudeTokens}).");
        Assert.True(aggressive.CompactedEstimate.ClaudeTokens <= balanced.CompactedEstimate.ClaudeTokens);
        Assert.True(focus.CompactedEstimate.ClaudeTokens <= aggressive.CompactedEstimate.ClaudeTokens);

        // Focus mode should save significant tokens vs Light/Original
        Assert.True(focus.CompactedEstimate.ClaudeTokens < light.CompactedEstimate.ClaudeTokens
                    || focusArea < lightArea,
            $"[{scenarioName}] Expected Focus ({focus.OutputWidth}x{focus.OutputHeight}) to compact further than Light ({light.OutputWidth}x{light.OutputHeight}).");
    }

    [Fact]
    public void Compact_ModalDialog_TrimsDimmedBackdropCleanlyAtBalancedAndAbove()
    {
        var scenario = SyntheticScreenshotFactory.CreateModalDialog();
        var balanced = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Balanced));

        Assert.Equal(AppLayoutKind.ModalDialog, balanced.Layout.DetectedLayout);

        // Original is 1440x900; modal card is 560x300. Output should be trimmed tightly near modal card size!
        Assert.True(balanced.OutputWidth <= 620, $"Expected modal output width <= 620, got {balanced.OutputWidth}");
        Assert.True(balanced.OutputHeight <= 360, $"Expected modal output height <= 360, got {balanced.OutputHeight}");
        Assert.True(balanced.AreaReductionPercent >= 75.0,
            $"Expected >= 75% area reduction on modal backdrop trim, got {balanced.AreaReductionPercent:F1}%");

        // Dimmed backdrop text should not appear in extracted Markdown, while modal error title MUST appear.
        Assert.DoesNotContain("Dimmed Background", balanced.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.Contains("Unable to save changes", balanced.ExtractedMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Compact_MultiPaneDashboard_PreservesVisualGraphicsAndGeneratesHybridVisualOnlyPng()
    {
        var scenario = SyntheticScreenshotFactory.CreateMultiPaneDashboard();
        var hybridOptions = CompactionOptions.FromPreset(CompactionPreset.Balanced, OutputMode.Hybrid);

        var result = _compactor.Compact(scenario.PngBytes, scenario.Ocr, hybridOptions);

        Assert.Equal(AppLayoutKind.MultiPaneDashboard, result.Layout.DetectedLayout);
        Assert.Contains(result.Regions, r => r.Kind == RegionKind.VisualGraphic && r.IsKept);

        // Hybrid visual-only PNG must be non-null, decodable, and capped to <= 512px max edge
        Assert.NotNull(result.HybridVisualOnlyPngBytes);
        Assert.NotEmpty(result.HybridVisualOnlyPngBytes!);
        Assert.True(result.HybridVisualWidth > 0 && result.HybridVisualWidth <= 512,
            $"Expected HybridVisualWidth in (0, 512], got {result.HybridVisualWidth}");
        Assert.True(result.HybridVisualHeight > 0 && result.HybridVisualHeight <= 512,
            $"Expected HybridVisualHeight in (0, 512], got {result.HybridVisualHeight}");

        using var hybridBmp = DecodePng(result.HybridVisualOnlyPngBytes!);
        Assert.Equal(result.HybridVisualWidth, hybridBmp.Width);
        Assert.Equal(result.HybridVisualHeight, hybridBmp.Height);

        // Hybrid total tokens should beat original full-image tokens
        Assert.True(result.HybridEstimate.TotalClaude < result.OriginalEstimate.ClaudeTokens,
            $"Expected Hybrid Claude tokens ({result.HybridEstimate.TotalClaude}) < Original ({result.OriginalEstimate.ClaudeTokens}).");
    }

    [Fact]
    public void Compact_AutoRedactSecrets_PermanentlyDestroysPixelsAndRedactsMarkdown()
    {
        var (scenario, secretBox, normalBox, rawSecret) = SyntheticScreenshotFactory.CreateRedactionVerificationCard();

        // Keep layout & coordinates 1:1 (no downscaling or band collapsing) so we can probe exact pixel coordinates!
        var options = new CompactionOptions
        {
            Compactness = 5,
            CollapseEmptyBands = false,
            TrimLayoutChrome = false,
            SnapToAiTileBoundaries = false,
            EnhanceTextContrast = false,
            AutoRedactSecrets = true
        };

        var result = _compactor.Compact(scenario.PngBytes, scenario.Ocr, options);

        Assert.NotEmpty(result.DetectedSecrets);
        Assert.Contains(result.Regions, r => r.Kind == RegionKind.SensitiveData && r.IsRedacted);

        // Markdown must contain [REDACTED] and NEVER contain the raw secret
        Assert.Contains("[REDACTED]", result.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain(rawSecret, result.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.Contains("ENVIRONMENT=staging-west", result.ExtractedMarkdown, StringComparison.Ordinal);

        // Verify original vivid cyan pixels inside secretBox are completely destroyed (replaced with black / neutral gray label)
        using var outputBmp = DecodePng(result.CompactedPngBytes);
        Assert.Equal(scenario.Width, outputBmp.Width);
        Assert.Equal(scenario.Height, outputBmp.Height);

        var survivingCyanPixels = 0;
        var darkPixels = 0;
        var totalSampled = 0;

        for (var y = secretBox.Y + 4; y < secretBox.Bottom - 4; y += 2)
        {
            for (var x = secretBox.X + 4; x < secretBox.Right - 4; x += 2)
            {
                var px = outputBmp.GetPixel(x, y);
                totalSampled++;
                // Original background was pure cyan (0, 255, 255); redacted box is black (0,0,0) with neutral gray text (<=160).
                if (px.Green > 180 && px.Blue > 180 && px.Red < 80)
                    survivingCyanPixels++;
                if (px.Red <= 20 && px.Green <= 20 && px.Blue <= 20)
                    darkPixels++;
            }
        }

        Assert.Equal(0, survivingCyanPixels);
        Assert.True((double)darkPixels / totalSampled >= 0.85,
            $"Expected >= 85% pure black pixels inside redacted box, got {(double)darkPixels / totalSampled:P1}");

        // Sanity check: unredacted normalBox still retains its vivid magenta pixels!
        var normalPixel = outputBmp.GetPixel(normalBox.X + 4, normalBox.Y + 4);
        Assert.True(normalPixel.Red > 200 && normalPixel.Green < 40 && normalPixel.Blue > 200,
            $"Expected normal unredacted box to stay magenta, got {normalPixel}");
    }

    [Fact]
    public void Compact_RegionOverrideRedact_DestroysPixelsAndRedactsMarkdownEvenWhenAutoRedactIsFalse()
    {
        var (scenario, _, normalBox, _) = SyntheticScreenshotFactory.CreateRedactionVerificationCard();
        // Block index 2 is "ENVIRONMENT=staging-west" -> deterministic ID "ocr-2"
        var overrides = new Dictionary<string, RegionOverride>
        {
            ["ocr-2"] = RegionOverride.Redact
        };

        var options = new CompactionOptions
        {
            Compactness = 5,
            CollapseEmptyBands = false,
            TrimLayoutChrome = false,
            SnapToAiTileBoundaries = false,
            EnhanceTextContrast = false,
            AutoRedactSecrets = false,
            RegionOverrides = overrides
        };

        var result = _compactor.Compact(scenario.PngBytes, scenario.Ocr, options);

        var region = Assert.Single(result.Regions, r => r.Id == "ocr-2");
        Assert.True(region.IsRedacted);
        Assert.Equal(RegionOverride.Redact, region.UserOverride);

        Assert.Contains("[REDACTED]", result.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("ENVIRONMENT=staging-west", result.ExtractedMarkdown, StringComparison.Ordinal);

        using var outputBmp = DecodePng(result.CompactedPngBytes);
        Assert.Equal(scenario.Width, outputBmp.Width);
        Assert.Equal(scenario.Height, outputBmp.Height);

        var survivingMagentaPixels = 0;
        var darkPixels = 0;
        var totalSampled = 0;
        for (var y = normalBox.Y + 4; y < normalBox.Bottom - 4; y += 2)
        {
            for (var x = normalBox.X + 4; x < normalBox.Right - 4; x += 2)
            {
                var px = outputBmp.GetPixel(x, y);
                totalSampled++;
                if (px.Red > 180 && px.Blue > 180 && px.Green < 80)
                    survivingMagentaPixels++;
                if (px.Red <= 20 && px.Green <= 20 && px.Blue <= 20)
                    darkPixels++;
            }
        }

        Assert.Equal(0, survivingMagentaPixels);
        Assert.True((double)darkPixels / totalSampled >= 0.85,
            $"Expected >= 85% pure black pixels inside overridden redacted box, got {(double)darkPixels / totalSampled:P1}");
    }

    [Fact]
    public void Compact_RegionOverridesKeepAndCut_AreRespectedInRegionsMarkdownAndCrop()
    {
        var scenario = SyntheticScreenshotFactory.CreateSidebarAndMain();

        // First run Aggressive without overrides: sidebar blocks ("ocr-2" = "Inbox") are trimmed,
        // and main block ("ocr-11" = "3. Publish signed binaries...") is kept.
        var baseline = _compactor.Compact(scenario.PngBytes, scenario.Ocr, CompactionOptions.FromPreset(CompactionPreset.Aggressive));
        var sidebarInboxBaseline = Assert.Single(baseline.Regions, r => r.Label == "Inbox");
        var mainStep3Baseline = Assert.Single(baseline.Regions, r => r.Label is not null && r.Label.Contains("Publish signed binaries"));

        Assert.False(sidebarInboxBaseline.IsKept);
        Assert.True(mainStep3Baseline.IsKept);
        Assert.DoesNotContain("Inbox", baseline.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.Contains("Publish signed binaries", baseline.ExtractedMarkdown, StringComparison.Ordinal);

        // Now override: Keep the sidebar item, and Cut step 3 in main workspace!
        var overriddenOptions = CompactionOptions.FromPreset(CompactionPreset.Aggressive) with
        {
            RegionOverrides = new Dictionary<string, RegionOverride>
            {
                [sidebarInboxBaseline.Id] = RegionOverride.Keep,
                [mainStep3Baseline.Id] = RegionOverride.Cut
            }
        };

        var overridden = _compactor.Compact(scenario.PngBytes, scenario.Ocr, overriddenOptions);

        var sidebarInboxAfter = Assert.Single(overridden.Regions, r => r.Id == sidebarInboxBaseline.Id);
        var mainStep3After = Assert.Single(overridden.Regions, r => r.Id == mainStep3Baseline.Id);

        Assert.True(sidebarInboxAfter.IsKept);
        Assert.Equal(RegionOverride.Keep, sidebarInboxAfter.UserOverride);

        Assert.False(mainStep3After.IsKept);
        Assert.Equal(RegionOverride.Cut, mainStep3After.UserOverride);

        Assert.Contains("Inbox", overridden.ExtractedMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Publish signed binaries", overridden.ExtractedMarkdown, StringComparison.Ordinal);

        // Because the left sidebar was forced Keep, the output must preserve the sidebar width (wider than trimmed baseline)
        Assert.True(overridden.OutputWidth > baseline.OutputWidth,
            $"Expected Keeping sidebar item to preserve wider crop ({overridden.OutputWidth}) than trimmed baseline ({baseline.OutputWidth}).");
    }

    [Fact]
    public void Compact_AiTileBoundarySnapping_Pulls540pxOverhangDownTo512pxAndSavesTile()
    {
        // 540x320 has a 5.5% overhang past 512px (well within the 12% snap tolerance).
        var scenario = SyntheticScreenshotFactory.CreateDenseTexturedCard(540, 320);

        var withoutSnap = _compactor.Compact(scenario.PngBytes, scenario.Ocr, new CompactionOptions
        {
            Compactness = 25,
            CollapseEmptyBands = false,
            TrimLayoutChrome = false,
            SnapToAiTileBoundaries = false,
            EnhanceTextContrast = false
        });

        var withSnap = _compactor.Compact(scenario.PngBytes, scenario.Ocr, new CompactionOptions
        {
            Compactness = 25,
            CollapseEmptyBands = false,
            TrimLayoutChrome = false,
            SnapToAiTileBoundaries = true,
            EnhanceTextContrast = false
        });

        Assert.Equal(540, withoutSnap.OutputWidth);
        Assert.Equal(512, withSnap.OutputWidth);
        Assert.True(withSnap.OutputHeight < withoutSnap.OutputHeight);

        // Snapping 540 -> 512 drops OpenAI high-detail cost from 2 tiles (425) to 1 tile (255)!
        Assert.Equal(425, withoutSnap.CompactedEstimate.OpenAiTokens);
        Assert.Equal(255, withSnap.CompactedEstimate.OpenAiTokens);
    }

    [Fact]
    public void Compact_FullScreenTerminalWithWallpaperEdgeAndDock_CollapsesGiantEmptyBlackTop()
    {
        // Reproduces a real macOS full-screen screenshot:
        // - Top menu bar + terminal title bar (y=0..64)
        // - Giant empty black terminal upper half (y=64..540)
        // - Terminal text + amber NU1903 warnings in lower area (y=560..790)
        // - Thin colorful forest wallpaper peeking out on the far right (x=1392..1440)
        // - Colorful macOS Dock icons along the bottom (y=830..900)
        const int w = 1440;
        const int h = 900;
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var blocks = new List<OcrBlock>();

        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColor.Parse("#141517"));

            // Top menu bar / chrome
            using var barPaint = new SKPaint { Color = SKColor.Parse("#2B262C"), Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, w, 62, barPaint);

            // Colorful wallpaper strip along right 44px edge (x=1396..1440)
            var rng = new Random(42);
            using var leafPaint = new SKPaint { Style = SKPaintStyle.Fill };
            for (var y = 62; y < h; y += 6)
            {
                for (var x = 1396; x < w; x += 6)
                {
                    leafPaint.Color = new SKColor(
                        (byte)rng.Next(20, 140),
                        (byte)rng.Next(90, 210),
                        (byte)rng.Next(20, 110));
                    canvas.DrawRect(x, y, 6, 6, leafPaint);
                }
            }

            // Colorful macOS Dock along bottom (y=835..895)
            using var dockBg = new SKPaint { Color = SKColor.Parse("#2B342E"), Style = SKPaintStyle.Fill };
            canvas.DrawRect(40, 835, 1340, 60, dockBg);
            SKColor[] dockColors = [SKColors.DodgerBlue, SKColors.LimeGreen, SKColors.OrangeRed, SKColors.Gold, SKColors.MediumPurple, SKColors.DeepSkyBlue];
            for (var i = 0; i < 18; i++)
            {
                leafPaint.Color = dockColors[i % dockColors.Length];
                canvas.DrawRect(80 + i * 68, 845, 42, 42, leafPaint);
            }

            // Terminal text lines in the lower portion (y=560..790)
            using var textPaint = new SKPaint { Color = SKColor.Parse("#E5E7EB"), IsAntialias = true };
            using var warnPaint = new SKPaint { Color = SKColor.Parse("#F59E0B"), IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 18);

            string[] lines =
            [
                "Last login: Fri Dec 18 21:37:31 on ttys000",
                "-> token-snip git:(main) dotnet run --project src/TokenSnip.App/TokenSnip.App.csproj",
                "TokenSnip.App.csproj : warning NU1903: Package 'Tmds.DBus.Protocol' 0.21.2 has a known high severity vulnerability",
                "TokenSnip.App succeeded with 1 warning(s) (0.5s)",
                "TokenSnip.App.csproj : warning NU1903: Package 'Tmds.DBus.Protocol' 0.21.2 has a known high severity vulnerability",
                "Build succeeded in 1.2s"
            ];

            for (var i = 0; i < lines.Length; i++)
            {
                var y = 580 + i * 34;
                var isWarn = lines[i].Contains("warning", StringComparison.OrdinalIgnoreCase);
                canvas.DrawText(lines[i], 28, y, font, isWarn ? warnPaint : textPaint);
                blocks.Add(new OcrBlock(lines[i], new PixelRect(28, y - 18, Math.Min(1280, lines[i].Length * 10), 22), 0.99f));
            }
        }

        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        var pngBytes = data.ToArray();
        var ocr = new OcrResult(blocks, TimeSpan.FromMilliseconds(20), "Synthetic");

        foreach (var compactness in new[] { 55, 80, 100 })
        {
            var result = _compactor.Compact(pngBytes, ocr, new CompactionOptions
            {
                Compactness = compactness,
                CollapseEmptyBands = true,
                TrimLayoutChrome = true,
                ProtectAlertsAndVisuals = true,
                SnapToAiTileBoundaries = true
            });

            _output.WriteLine($"[Terminal+Wallpaper+Dock C={compactness}] {result.OriginalWidth}x{result.OriginalHeight} -> {result.OutputWidth}x{result.OutputHeight} ({result.AreaReductionPercent:F1}% area cut, Claude {result.OriginalEstimate.ClaudeTokens}->{result.CompactedEstimate.ClaudeTokens})");

            // Must NOT create a giant hollow L-shaped VisualGraphic spanning the empty black top half!
            Assert.DoesNotContain(result.Regions, r =>
                r.Kind == RegionKind.VisualGraphic && r.Bounds.Height > h / 2 && r.Bounds.Width > w / 2);

            // Empty black top half (y=64..540, ~476px tall) MUST be collapsed away, producing a compact strip!
            Assert.True(result.OutputHeight < 360,
                $"[C={compactness}] Expected giant empty black top to collapse (OutputHeight < 360), got {result.OutputWidth}x{result.OutputHeight}");
            Assert.True(result.AreaReductionPercent >= 70.0,
                $"[C={compactness}] Expected >= 70% area reduction, got {result.AreaReductionPercent:F1}%");
        }
    }
}
