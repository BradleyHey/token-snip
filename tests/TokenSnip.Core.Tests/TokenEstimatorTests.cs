using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using Xunit;

namespace TokenSnip.Core.Tests;

public sealed class TokenEstimatorTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 800)]
    [InlineData(800, 0)]
    [InlineData(-100, 500)]
    [InlineData(500, -100)]
    [InlineData(-1, -1)]
    public void InvalidOrZeroDimensions_ReturnZeroTokensAcrossAllProviders(int width, int height)
    {
        Assert.Equal(0, TokenEstimator.EstimateClaudeImageTokens(width, height));
        Assert.Equal(0, TokenEstimator.EstimateOpenAiHighDetailTokens(width, height));
        Assert.Equal(0, TokenEstimator.EstimateGeminiImageTokens(width, height));

        var estimate = TokenEstimator.EstimateImage(width, height);
        Assert.Equal(0, estimate.ClaudeTokens);
        Assert.Equal(0, estimate.OpenAiTokens);
        Assert.Equal(0, estimate.GeminiTokens);
        Assert.Equal(0, estimate.TextTokens);
    }

    [Theory]
    // Under 1568px cap: ceil(W * H / 750)
    [InlineData(750, 1000, 1000)]        // exact 750,000 / 750 = 1000
    [InlineData(1000, 1000, 1334)]       // ceil(1,000,000 / 750) = 1334
    [InlineData(1440, 900, 1728)]        // 1,296,000 / 750 = 1728
    [InlineData(512, 512, 350)]          // ceil(262,144 / 750) = 350
    [InlineData(1, 1, 1)]                // minimum 1 token for valid 1x1 image
    // At exact 1568px cap: no downscaling
    [InlineData(1568, 1568, 3279)]       // ceil(1568*1568 / 750) = ceil(3278.165) = 3279
    // Above 1568px cap: downscale preserving aspect ratio to max edge 1568
    [InlineData(3136, 1568, 1640)]       // scales by 0.5 -> 1568 x 784 -> ceil(1,229,312 / 750) = 1640
    [InlineData(2880, 1800, 2049)]       // scales to 1568 x 980 -> ceil(1,536,640 / 750) = 2049
    public void EstimateClaudeImageTokens_MatchesSpecFormulaAnd1568Cap(int width, int height, int expected)
    {
        Assert.Equal(expected, TokenEstimator.EstimateClaudeImageTokens(width, height));
    }

    [Theory]
    // Single 512x512 tile: 85 + 170 * 1 = 255
    [InlineData(512, 512, 255)]
    [InlineData(300, 400, 255)]
    // Overhang past 512: 513x512 -> 2x1 tiles = 85 + 340 = 425
    [InlineData(513, 512, 425)]
    // 1024x1024 -> shortest side capped to 768 -> 768x768 -> 2x2 tiles -> 85 + 170*4 = 765
    [InlineData(1024, 1024, 765)]
    // 1440x900 -> shortest side 900 capped to 768 -> 1228.8x768 -> 3x2 tiles -> 85 + 170*6 = 1105
    [InlineData(1440, 900, 1105)]
    // 4096x1024 -> fit within 2048 -> 2048x512 -> shortest side 512 <= 768 -> 4x1 tiles -> 85 + 170*4 = 765
    [InlineData(4096, 1024, 765)]
    // 2048x2048 -> shortest side capped to 768 -> 768x768 -> 2x2 tiles -> 85 + 170*4 = 765
    [InlineData(2048, 2048, 765)]
    public void EstimateOpenAiHighDetailTokens_Matches2048And768ShortSideAndTileFormula(int width, int height, int expected)
    {
        Assert.Equal(expected, TokenEstimator.EstimateOpenAiHighDetailTokens(width, height));
    }

    [Theory]
    // <= 384 on both axes -> single tile (258)
    [InlineData(1, 1, 258)]
    [InlineData(384, 384, 258)]
    [InlineData(200, 384, 258)]
    // > 384 on at least one axis -> 768px tiling: ceil(w/768)*ceil(h/768)*258
    [InlineData(385, 384, 258)]          // ceil(385/768)=1, ceil(384/768)=1 -> 258
    [InlineData(768, 768, 258)]          // 1x1 tile -> 258
    [InlineData(769, 768, 516)]          // 2x1 tiles -> 516
    [InlineData(1440, 900, 1032)]        // ceil(1440/768)=2, ceil(900/768)=2 -> 4 tiles = 1032
    [InlineData(1536, 1536, 1032)]       // 2x2 tiles -> 1032
    [InlineData(1537, 768, 774)]         // 3x1 tiles -> 774
    public void EstimateGeminiImageTokens_MatchesSmallThresholdAnd768Tiling(int width, int height, int expected)
    {
        Assert.Equal(expected, TokenEstimator.EstimateGeminiImageTokens(width, height));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("12345678", 2)]
    [InlineData("123456789", 3)]
    public void EstimateTextTokens_ComputesCeilCharsDiv4(string? text, int expected)
    {
        Assert.Equal(expected, TokenEstimator.EstimateTextTokens(text));
    }

    [Fact]
    public void EstimateImageAndTextOnly_ComputeTotalsCorrectly()
    {
        var hybrid = TokenEstimator.EstimateImage(512, 512, textTokens: 120);
        Assert.Equal(350, hybrid.ClaudeTokens);
        Assert.Equal(255, hybrid.OpenAiTokens);
        Assert.Equal(258, hybrid.GeminiTokens);
        Assert.Equal(120, hybrid.TextTokens);
        Assert.Equal(470, hybrid.TotalClaude);
        Assert.Equal(375, hybrid.TotalOpenAi);
        Assert.Equal(378, hybrid.TotalGemini);

        var clampedText = TokenEstimator.EstimateImage(512, 512, textTokens: -50);
        Assert.Equal(0, clampedText.TextTokens);

        var textOnly = TokenEstimator.EstimateTextOnly("Hello world from TokenSnip!");
        Assert.Equal(0, textOnly.ClaudeTokens);
        Assert.Equal(0, textOnly.OpenAiTokens);
        Assert.Equal(0, textOnly.GeminiTokens);
        Assert.Equal(7, textOnly.TextTokens); // ceil(27 / 4.0) = 7
        Assert.Equal(7, textOnly.TotalClaude);
    }

    [Theory]
    [InlineData(1000, 250, 75.0)]
    [InlineData(1000, 1000, 0.0)]
    [InlineData(1000, 0, 100.0)]
    [InlineData(1000, 1500, 0.0)]     // clamped to 0 when compacted > original
    [InlineData(1000, -50, 100.0)]    // negative compacted clamped to 0 -> 100% savings
    [InlineData(0, 0, 0.0)]           // zero original -> 0%
    [InlineData(-100, 50, 0.0)]       // negative original -> 0%
    public void SavingsPercent_ClampsAndHandlesEdgeCases(int original, int compacted, double expected)
    {
        Assert.Equal(expected, TokenEstimator.SavingsPercent(original, compacted), precision: 4);
    }
}
