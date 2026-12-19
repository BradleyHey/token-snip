namespace TokenSnip.Core.Models;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public static PixelRect Empty => new(0, 0, 0, 0);

    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    public long Area => Math.Max(0L, Width) * Math.Max(0L, Height);
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int px, int py)
        => !IsEmpty && px >= X && px < Right && py >= Y && py < Bottom;

    public bool IntersectsWith(PixelRect other)
        => !IsEmpty && !other.IsEmpty
           && X < other.Right && Right > other.X
           && Y < other.Bottom && Bottom > other.Y;

    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var minX = Math.Min(X, other.X);
        var minY = Math.Min(Y, other.Y);
        var maxR = Math.Max(Right, other.Right);
        var maxB = Math.Max(Bottom, other.Bottom);
        return new PixelRect(minX, minY, maxR - minX, maxB - minY);
    }

    public PixelRect Intersect(PixelRect other)
    {
        if (!IntersectsWith(other)) return Empty;
        var minX = Math.Max(X, other.X);
        var minY = Math.Max(Y, other.Y);
        var maxR = Math.Min(Right, other.Right);
        var maxB = Math.Min(Bottom, other.Bottom);
        return new PixelRect(minX, minY, maxR - minX, maxB - minY);
    }

    public PixelRect Expand(int padding, int maxWidth, int maxHeight)
        => new PixelRect(X - padding, Y - padding, Width + padding * 2, Height + padding * 2)
            .Clamp(maxWidth, maxHeight);

    public PixelRect Clamp(int maxWidth, int maxHeight)
    {
        if (maxWidth <= 0 || maxHeight <= 0) return Empty;
        var x = Math.Clamp(X, 0, maxWidth);
        var y = Math.Clamp(Y, 0, maxHeight);
        var r = Math.Clamp(Right, x, maxWidth);
        var b = Math.Clamp(Bottom, y, maxHeight);
        return new PixelRect(x, y, r - x, b - y);
    }

    public PixelRect Translate(int dx, int dy)
        => new(X + dx, Y + dy, Width, Height);
}

public enum AppLayoutKind
{
    Auto,
    Unknown,
    ModalDialog,
    CenteredDocument,
    SidebarAndMain,
    BrowserOrAppChrome,
    MultiPaneDashboard,
    DenseTextOrTerminal
}

public enum RegionKind
{
    AlertOrError,
    PrimaryContent,
    VisualGraphic,
    NavigationSidebar,
    AppChrome,
    DimmedBackdrop,
    SensitiveData
}

public enum RegionOverride
{
    Auto,
    Keep,
    Cut,
    Redact
}

public enum OutputMode
{
    CompactImage,
    Hybrid,
    OcrMarkdown
}

public enum CompactionPreset
{
    Light,
    Balanced,
    Aggressive,
    Focus,
    Custom
}

public enum CaptureMode
{
    InteractiveRegion,
    Window,
    FullScreen
}

public sealed record OcrBlock(string Text, PixelRect Bounds, float Confidence);

public sealed record OcrResult(
    IReadOnlyList<OcrBlock> Blocks,
    TimeSpan Elapsed,
    string EngineName)
{
    public static OcrResult Empty(string engineName = "None")
        => new(Array.Empty<OcrBlock>(), TimeSpan.Zero, engineName);
}

public sealed record LayoutAnalysis(
    AppLayoutKind DetectedLayout,
    float Confidence,
    PixelRect PrimaryContentBounds,
    IReadOnlyList<PixelRect> ChromeRegions,
    IReadOnlyList<PixelRect> SidebarRegions,
    PixelRect? ModalCardBounds,
    string Reason);

public sealed record SensitiveMatch(
    string PatternName,
    string MaskedPreview,
    PixelRect Bounds,
    int BlockIndex);

public sealed record AnalyzedRegion(
    string Id,
    PixelRect Bounds,
    RegionKind Kind,
    float SalienceScore,
    string? Label,
    bool IsKept,
    bool IsRedacted,
    RegionOverride UserOverride = RegionOverride.Auto);

public sealed record TokenEstimate(
    int ClaudeTokens,
    int OpenAiTokens,
    int GeminiTokens,
    int TextTokens)
{
    public int TotalClaude => ClaudeTokens + TextTokens;
    public int TotalOpenAi => OpenAiTokens + TextTokens;
    public int TotalGemini => GeminiTokens + TextTokens;
}

public sealed record CompactionResult(
    byte[] CompactedPngBytes,
    int OriginalWidth,
    int OriginalHeight,
    int OutputWidth,
    int OutputHeight,
    LayoutAnalysis Layout,
    IReadOnlyList<PixelRect> CutBandsHorizontal,
    IReadOnlyList<PixelRect> CutBandsVertical,
    IReadOnlyList<AnalyzedRegion> Regions,
    IReadOnlyList<SensitiveMatch> DetectedSecrets,
    string ExtractedMarkdown,
    byte[]? HybridVisualOnlyPngBytes,
    int HybridVisualWidth,
    int HybridVisualHeight,
    TokenEstimate OriginalEstimate,
    TokenEstimate CompactedEstimate,
    TokenEstimate HybridEstimate,
    TokenEstimate OcrOnlyEstimate,
    TimeSpan Elapsed)
{
    public double AreaReductionPercent
    {
        get
        {
            var origArea = (double)OriginalWidth * OriginalHeight;
            if (origArea <= 0) return 0;
            var outArea = (double)OutputWidth * OutputHeight;
            return Math.Clamp((1.0 - outArea / origArea) * 100.0, 0.0, 100.0);
        }
    }
}
