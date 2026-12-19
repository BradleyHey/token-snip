using SkiaSharp;
using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using TokenSnip.Core.Tests.Helpers;
using Xunit;

namespace TokenSnip.Core.Tests;

public sealed class LayoutDetectorTests
{
    private readonly LayoutDetector _detector = new();

    private static void AssertValidClampedRect(PixelRect rect, int imageW, int imageH)
    {
        Assert.False(rect.IsEmpty, "Expected non-empty rect.");
        Assert.InRange(rect.X, 0, imageW - 1);
        Assert.InRange(rect.Y, 0, imageH - 1);
        Assert.InRange(rect.Right, 1, imageW);
        Assert.InRange(rect.Bottom, 1, imageH);
    }

    [Fact]
    public void Detect_ModalDialog_IdentifiesCenteredModalCardBounds()
    {
        var scenario = SyntheticScreenshotFactory.CreateModalDialog();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.ModalDialog, result.DetectedLayout);
        Assert.True(result.Confidence >= 0.75f, $"Expected high confidence, got {result.Confidence}");
        Assert.NotNull(result.ModalCardBounds);

        var modal = result.ModalCardBounds!.Value;
        AssertValidClampedRect(modal, scenario.Width, scenario.Height);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);

        // Synthetic modal card is 560x300 at (440, 300)
        Assert.InRange(modal.X, 410, 470);
        Assert.InRange(modal.Y, 275, 325);
        Assert.InRange(modal.Width, 520, 600);
        Assert.InRange(modal.Height, 265, 335);
    }

    [Fact]
    public void Detect_CenteredDocument_IdentifiesCenteredColumnAndExcludesMargins()
    {
        var scenario = SyntheticScreenshotFactory.CreateCenteredDocument();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.CenteredDocument, result.DetectedLayout);
        Assert.Null(result.ModalCardBounds);
        Assert.Empty(result.SidebarRegions);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);

        // Synthetic centered column sits at X=350..1090 (margins >= 22% each side).
        Assert.True(result.PrimaryContentBounds.X >= 280,
            $"Expected left margin trimmed (X >= 280), got X={result.PrimaryContentBounds.X}");
        Assert.True(result.PrimaryContentBounds.Right <= 1160,
            $"Expected right margin trimmed (Right <= 1160), got Right={result.PrimaryContentBounds.Right}");
        Assert.True(result.PrimaryContentBounds.Width < scenario.Width * 0.65);
    }

    [Fact]
    public void Detect_SidebarAndMain_IdentifiesChromeSidebarAndMainWorkspace()
    {
        var scenario = SyntheticScreenshotFactory.CreateSidebarAndMain();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.SidebarAndMain, result.DetectedLayout);
        Assert.Null(result.ModalCardBounds);
        Assert.NotEmpty(result.SidebarRegions);
        Assert.NotEmpty(result.ChromeRegions);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);

        // Left sidebar is 280px wide
        var sidebar = result.SidebarRegions[0];
        AssertValidClampedRect(sidebar, scenario.Width, scenario.Height);
        Assert.Equal(0, sidebar.X);
        Assert.InRange(sidebar.Width, 250, 310);

        // Top toolbar chrome is 60px tall
        var topChrome = result.ChromeRegions[0];
        AssertValidClampedRect(topChrome, scenario.Width, scenario.Height);
        Assert.Equal(0, topChrome.Y);
        Assert.InRange(topChrome.Height, 50, 72);

        // Main workspace starts after sidebar and below top chrome
        Assert.True(result.PrimaryContentBounds.X >= sidebar.Width - 4);
        Assert.True(result.PrimaryContentBounds.Y >= topChrome.Height - 4);
    }

    [Fact]
    public void Detect_BrowserOrAppChrome_IdentifiesHorizontalChromeBands()
    {
        var scenario = SyntheticScreenshotFactory.CreateBrowserOrAppChrome();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.BrowserOrAppChrome, result.DetectedLayout);
        Assert.NotEmpty(result.ChromeRegions);
        Assert.Empty(result.SidebarRegions);
        Assert.Null(result.ModalCardBounds);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);

        foreach (var chrome in result.ChromeRegions)
        {
            AssertValidClampedRect(chrome, scenario.Width, scenario.Height);
        }

        // Top chrome (84px) should shift primary content down
        Assert.True(result.PrimaryContentBounds.Y >= 70);
    }

    [Fact]
    public void Detect_MultiPaneDashboard_IdentifiesMultiCardLayout()
    {
        var scenario = SyntheticScreenshotFactory.CreateMultiPaneDashboard();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.MultiPaneDashboard, result.DetectedLayout);
        Assert.Null(result.ModalCardBounds);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);
    }

    [Fact]
    public void Detect_DenseTextOrTerminal_IdentifiesTerminalLayout()
    {
        var scenario = SyntheticScreenshotFactory.CreateDenseTextOrTerminal();
        using var bitmap = scenario.DecodeBitmap();

        var result = _detector.Detect(bitmap, scenario.Ocr);

        Assert.Equal(AppLayoutKind.DenseTextOrTerminal, result.DetectedLayout);
        Assert.Null(result.ModalCardBounds);
        AssertValidClampedRect(result.PrimaryContentBounds, scenario.Width, scenario.Height);
    }

    [Fact]
    public void Detect_TinyOrNullBitmap_ReturnsUnknownSafely()
    {
        var nullResult = _detector.Detect(null!, OcrResult.Empty());
        Assert.Equal(AppLayoutKind.Unknown, nullResult.DetectedLayout);
        Assert.True(nullResult.PrimaryContentBounds.IsEmpty);

        using var tiny = new SKBitmap(16, 16);
        var tinyResult = _detector.Detect(tiny, OcrResult.Empty());
        Assert.Equal(AppLayoutKind.Unknown, tinyResult.DetectedLayout);
        Assert.Equal(new PixelRect(0, 0, 16, 16), tinyResult.PrimaryContentBounds);
    }
}
