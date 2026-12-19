using SkiaSharp;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Abstractions;

public interface ILayoutDetector
{
    LayoutAnalysis Detect(SKBitmap bitmap, OcrResult ocr);
}

public interface ISecretPatternScanner
{
    IReadOnlyList<SensitiveMatch> Scan(OcrResult ocr);
}

public interface ISalienceAnalyzer
{
    IReadOnlyList<AnalyzedRegion> Analyze(
        SKBitmap bitmap,
        OcrResult ocr,
        LayoutAnalysis layout,
        IReadOnlyList<SensitiveMatch> secrets,
        CompactionOptions options);
}

public interface IBandCollapser
{
    (SKBitmap CollapsedBitmap, IReadOnlyList<PixelRect> CutHorizontal, IReadOnlyList<PixelRect> CutVertical) Collapse(
        SKBitmap croppedBitmap,
        PixelRect cropOriginInSource,
        IReadOnlyList<AnalyzedRegion> keptRegionsInSourceCoords,
        CompactionOptions options);
}

public interface IMarkdownFormatter
{
    string Format(
        OcrResult ocr,
        LayoutAnalysis layout,
        IReadOnlyList<AnalyzedRegion> regions,
        IReadOnlyList<SensitiveMatch> secrets,
        CompactionOptions options);
}

public interface IImageCompactor
{
    CompactionResult Compact(
        ReadOnlySpan<byte> sourcePngBytes,
        OcrResult ocr,
        CompactionOptions options);
}
