using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

/// <summary>
/// Estimates multimodal vision and text token counts for major AI providers
/// (Claude, OpenAI, and Gemini).
/// </summary>
public static class TokenEstimator
{
    private const double ClaudeMaxEdge = 1568.0;
    private const double ClaudePixelsPerToken = 750.0;

    private const double OpenAiMaxEdge = 2048.0;
    private const double OpenAiShortSideCap = 768.0;
    private const double OpenAiTileSize = 512.0;
    private const int OpenAiBaseTokens = 85;
    private const int OpenAiTokensPerTile = 170;

    private const int GeminiSmallThreshold = 384;
    private const double GeminiTileSize = 768.0;
    private const int GeminiTokensPerTile = 258;

    private const double CharsPerTextToken = 4.0;

    /// <summary>
    /// Estimates Claude vision tokens: fits within 1568x1568 preserving aspect ratio
    /// (downscaling only), then returns ceil((w * h) / 750).
    /// </summary>
    public static int EstimateClaudeImageTokens(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        double w = width;
        double h = height;

        if (w > ClaudeMaxEdge || h > ClaudeMaxEdge)
        {
            var scale = Math.Min(ClaudeMaxEdge / w, ClaudeMaxEdge / h);
            w *= scale;
            h *= scale;
        }

        return Math.Max(1, (int)Math.Ceiling((w * h) / ClaudePixelsPerToken));
    }

    /// <summary>
    /// Estimates OpenAI high-detail vision tokens: fits within 2048x2048 preserving aspect ratio,
    /// caps the shortest side at 768px, then returns 85 + 170 * ceil(w / 512) * ceil(h / 512).
    /// </summary>
    public static int EstimateOpenAiHighDetailTokens(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        double w = width;
        double h = height;

        if (w > OpenAiMaxEdge || h > OpenAiMaxEdge)
        {
            var scale = Math.Min(OpenAiMaxEdge / w, OpenAiMaxEdge / h);
            w *= scale;
            h *= scale;
        }

        var shortestSide = Math.Min(w, h);
        if (shortestSide > OpenAiShortSideCap)
        {
            var scale = OpenAiShortSideCap / shortestSide;
            w *= scale;
            h *= scale;
        }

        var tilesX = Math.Max(1, (int)Math.Ceiling(w / OpenAiTileSize - 1e-9));
        var tilesY = Math.Max(1, (int)Math.Ceiling(h / OpenAiTileSize - 1e-9));

        return OpenAiBaseTokens + OpenAiTokensPerTile * tilesX * tilesY;
    }

    /// <summary>
    /// Estimates Gemini vision tokens: 258 for images up to 384x384, otherwise
    /// 258 * ceil(w / 768) * ceil(h / 768).
    /// </summary>
    public static int EstimateGeminiImageTokens(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        if (width <= GeminiSmallThreshold && height <= GeminiSmallThreshold)
        {
            return GeminiTokensPerTile;
        }

        var tilesX = Math.Max(1, (int)Math.Ceiling(width / GeminiTileSize));
        var tilesY = Math.Max(1, (int)Math.Ceiling(height / GeminiTileSize));

        return GeminiTokensPerTile * tilesX * tilesY;
    }

    /// <summary>
    /// Estimates text token count using the ~4 characters per token heuristic.
    /// </summary>
    public static int EstimateTextTokens(string? text)
        => string.IsNullOrEmpty(text)
            ? 0
            : Math.Max(1, (int)Math.Ceiling(text.Length / CharsPerTextToken));

    /// <summary>
    /// Computes combined vision + optional text token estimates for an image of the given dimensions.
    /// </summary>
    public static TokenEstimate EstimateImage(int width, int height, int textTokens = 0)
        => new(
            EstimateClaudeImageTokens(width, height),
            EstimateOpenAiHighDetailTokens(width, height),
            EstimateGeminiImageTokens(width, height),
            Math.Max(0, textTokens));

    /// <summary>
    /// Computes a text-only token estimate with zero vision tokens.
    /// </summary>
    public static TokenEstimate EstimateTextOnly(string text)
        => new(0, 0, 0, EstimateTextTokens(text));

    /// <summary>
    /// Computes percentage token savings clamped to [0, 100].
    /// </summary>
    public static double SavingsPercent(int original, int compacted)
    {
        if (original <= 0)
        {
            return 0.0;
        }

        var ratio = (double)Math.Max(0, compacted) / original;
        return Math.Clamp((1.0 - ratio) * 100.0, 0.0, 100.0);
    }
}
