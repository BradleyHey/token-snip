using TokenSnip.Core.Abstractions;

namespace TokenSnip.Core.Services;

public static class TokenSnipPipeline
{
    public static IImageCompactor CreateDefaultCompactor()
        => new ImageCompactor(
            new LayoutDetector(),
            new SecretPatternScanner(),
            new SalienceAnalyzer(),
            new BandCollapser(),
            new MarkdownFormatter());
}
