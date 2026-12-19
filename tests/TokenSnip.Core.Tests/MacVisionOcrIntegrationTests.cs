using TokenSnip.Core.Services;
using TokenSnip.Core.Tests.Helpers;
using TokenSnip.Platform.Mac;
using TokenSnip.Platform.Security;
using Xunit;
using Xunit.Abstractions;

namespace TokenSnip.Core.Tests;

public sealed class MacVisionOcrIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public MacVisionOcrIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task RecognizeAsync_OnReadableOcrTestCard_RecognizesTextWithValidBoundsAndZeroDiskWrites()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var scenario = SyntheticScreenshotFactory.CreateReadableOcrTestCard();
        var ephemeralStore = new SecureEphemeralStore();
        var filesBefore = Directory.Exists(ephemeralStore.DirectoryPath)
            ? Directory.GetFiles(ephemeralStore.DirectoryPath).OrderBy(f => f).ToArray()
            : Array.Empty<string>();

        var ocrService = new MacVisionOcrService();
        var result = await ocrService.RecognizeAsync(scenario.PngBytes);

        var filesAfter = Directory.Exists(ephemeralStore.DirectoryPath)
            ? Directory.GetFiles(ephemeralStore.DirectoryPath).OrderBy(f => f).ToArray()
            : Array.Empty<string>();

        _output.WriteLine($"Engine={result.EngineName}, Elapsed={result.Elapsed.TotalMilliseconds:F1}ms, Blocks={result.Blocks.Count}");
        foreach (var blk in result.Blocks)
        {
            _output.WriteLine($"  [{blk.Bounds.X},{blk.Bounds.Y} {blk.Bounds.Width}x{blk.Bounds.Height}] conf={blk.Confidence:F2} text=\"{blk.Text}\"");
        }

        // Zero temp files written to SecureEphemeralStore (bytes piped directly over stdin)
        Assert.Equal(filesBefore, filesAfter);

        Assert.True(result.Blocks.Count >= 2, $"Expected at least 2 OCR blocks, got {result.Blocks.Count}.");

        var combinedText = string.Join(" ", result.Blocks.Select(b => b.Text));
        Assert.Contains("TokenSnip", combinedText, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            combinedText.Contains("502", StringComparison.OrdinalIgnoreCase)
            || combinedText.Contains("Gateway", StringComparison.OrdinalIgnoreCase),
            $"Expected recognized text to contain '502' or 'Gateway'. Actual: '{combinedText}'");

        // Validate every bounding box is non-empty and strictly within the 900x320 card bounds
        foreach (var block in result.Blocks)
        {
            Assert.False(string.IsNullOrWhiteSpace(block.Text));
            Assert.False(block.Bounds.IsEmpty);
            Assert.InRange(block.Bounds.X, 0, scenario.Width - 1);
            Assert.InRange(block.Bounds.Y, 0, scenario.Height - 1);
            Assert.InRange(block.Bounds.Right, 1, scenario.Width);
            Assert.InRange(block.Bounds.Bottom, 1, scenario.Height);
            Assert.True(block.Confidence > 0f && block.Confidence <= 1.0f);
        }

        // End-to-end check: SecretPatternScanner catches the OCR-recognized API key!
        var scanner = new SecretPatternScanner();
        var secrets = scanner.Scan(result);
        Assert.NotEmpty(secrets);
        Assert.Contains(secrets, s => s.PatternName == "OpenAI/Anthropic API Key");
    }

    [Fact]
    public void MacGlobalHotkeyService_RegistersAndUnregistersOptionShiftS_CleanlyOnMacOS()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var hotkey = TokenSnip.Platform.PlatformServiceFactory.CreateGlobalHotkeyService();
        Assert.Equal("⌥⇧S", hotkey.ShortcutDisplay);

        var registered = hotkey.TryRegister();
        Assert.True(registered, $"Expected macOS global hotkey ⌥⇧S to register cleanly, got: {hotkey.StatusNote}");
        Assert.True(hotkey.IsRegistered);

        hotkey.Unregister();
        Assert.False(hotkey.IsRegistered);
    }
}
