using System.Text;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

/// <summary>
/// Reconstructs clean reading-order Markdown from OCR blocks, applying region filtering,
/// secret redactions, alert prioritization, and layout-aware formatting.
/// </summary>
public sealed class MarkdownFormatter : IMarkdownFormatter
{
    private const string RedactedPlaceholder = "[REDACTED]";

    private sealed record PositionedBlock(
        string Text,
        PixelRect Bounds,
        bool IsAlert);

    private sealed class TextLine
    {
        public List<PositionedBlock> Blocks { get; } = [];
        public double CenterY { get; set; }
        public double AverageHeight { get; set; }
        public int Top => Blocks.Min(b => b.Bounds.Y);
        public int Bottom => Blocks.Max(b => b.Bounds.Bottom);
        public bool IsAlert => Blocks.Any(b => b.IsAlert);
    }

    public string Format(
        OcrResult ocr,
        LayoutAnalysis layout,
        IReadOnlyList<AnalyzedRegion> regions,
        IReadOnlyList<SensitiveMatch> secrets,
        CompactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(ocr);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(options);

        var sb = new StringBuilder();
        sb.Append("<!-- Layout: ")
          .Append(layout.DetectedLayout)
          .Append(" -->");

        if (ocr.Blocks.Count == 0)
        {
            return sb.ToString();
        }

        var secretBlockIndices = new HashSet<int>();
        if (options.AutoRedactSecrets && secrets is not null)
        {
            foreach (var secret in secrets)
            {
                if (secret.BlockIndex >= 0)
                {
                    secretBlockIndices.Add(secret.BlockIndex);
                }
            }
        }

        var includeCutBlocksInMarkdown = options.Mode == OutputMode.OcrMarkdown && options.Compactness < 60;
        var alertBlocks = new List<PositionedBlock>();
        var bodyBlocks = new List<PositionedBlock>();

        for (var i = 0; i < ocr.Blocks.Count; i++)
        {
            var block = ocr.Blocks[i];
            if (string.IsNullOrWhiteSpace(block.Text))
            {
                continue;
            }

            var (shouldInclude, isRedacted, isAlert) = EvaluateBlock(
                i,
                block,
                regions,
                secrets,
                secretBlockIndices,
                options,
                includeCutBlocksInMarkdown);

            if (!shouldInclude)
            {
                continue;
            }

            var text = isRedacted ? RedactedPlaceholder : block.Text.Trim();
            var positioned = new PositionedBlock(text, block.Bounds, isAlert);

            if (isAlert)
            {
                alertBlocks.Add(positioned);
            }
            else
            {
                bodyBlocks.Add(positioned);
            }
        }

        if (alertBlocks.Count > 0)
        {
            var alertLines = GroupIntoLines(alertBlocks);
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("### Alerts / Errors");

            foreach (var line in alertLines)
            {
                var lineText = RenderLineText(line);
                if (!string.IsNullOrWhiteSpace(lineText))
                {
                    sb.Append("- ").AppendLine(lineText);
                }
            }
        }

        if (bodyBlocks.Count > 0)
        {
            var bodyLines = GroupIntoLines(bodyBlocks);
            sb.AppendLine();
            sb.AppendLine();

            if (layout.DetectedLayout == AppLayoutKind.DenseTextOrTerminal)
            {
                RenderCodeBlock(sb, bodyLines);
            }
            else
            {
                RenderProseLines(sb, bodyLines);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static (bool ShouldInclude, bool IsRedacted, bool IsAlert) EvaluateBlock(
        int blockIndex,
        OcrBlock block,
        IReadOnlyList<AnalyzedRegion>? regions,
        IReadOnlyList<SensitiveMatch>? secrets,
        HashSet<int> secretBlockIndices,
        CompactionOptions options,
        bool includeCutBlocksInMarkdown)
    {
        var isRedacted = false;
        var isAlert = false;
        var explicitKeep = false;
        var explicitCut = false;

        AnalyzedRegion? bestRegion = null;
        long bestOverlap = 0;

        if (regions is not null)
        {
            foreach (var region in regions)
            {
                var overlap = block.Bounds.Intersect(region.Bounds).Area;
                if (overlap <= 0)
                {
                    continue;
                }

                if (region.IsRedacted || region.UserOverride == RegionOverride.Redact)
                {
                    isRedacted = true;
                }

                if (region.UserOverride == RegionOverride.Keep)
                {
                    explicitKeep = true;
                }
                else if (region.UserOverride == RegionOverride.Cut)
                {
                    explicitCut = true;
                }

                if (region.Kind == RegionKind.AlertOrError && region.IsKept)
                {
                    isAlert = true;
                }

                if (region.Kind == RegionKind.SensitiveData && options.AutoRedactSecrets && !explicitKeep)
                {
                    isRedacted = true;
                }

                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    bestRegion = region;
                }
            }
        }

        if (options.AutoRedactSecrets && !explicitKeep)
        {
            if (secretBlockIndices.Contains(blockIndex))
            {
                isRedacted = true;
            }
            else if (secrets is not null)
            {
                foreach (var secret in secrets)
                {
                    if (!secret.Bounds.IsEmpty && secret.Bounds.IntersectsWith(block.Bounds))
                    {
                        isRedacted = true;
                        break;
                    }
                }
            }
        }

        bool shouldInclude;
        if (explicitCut)
        {
            shouldInclude = false;
        }
        else if (explicitKeep || isAlert)
        {
            shouldInclude = true;
        }
        else if (bestRegion is not null && !bestRegion.IsKept)
        {
            shouldInclude = includeCutBlocksInMarkdown;
        }
        else
        {
            shouldInclude = true;
        }

        return (shouldInclude, isRedacted, isAlert);
    }

    private static List<TextLine> GroupIntoLines(List<PositionedBlock> blocks)
    {
        var sorted = blocks
            .OrderBy(b => b.Bounds.CenterY)
            .ThenBy(b => b.Bounds.X)
            .ToList();

        var lines = new List<TextLine>();

        foreach (var block in sorted)
        {
            TextLine? bestLine = null;
            var bestDy = double.MaxValue;

            foreach (var line in lines)
            {
                var refHeight = Math.Max(8.0, Math.Max(line.AverageHeight, block.Bounds.Height));
                var threshold = 0.6 * refHeight;
                var dy = Math.Abs(block.Bounds.CenterY - line.CenterY);

                if (dy <= threshold && dy < bestDy)
                {
                    bestDy = dy;
                    bestLine = line;
                }
            }

            if (bestLine is null)
            {
                var newLine = new TextLine
                {
                    CenterY = block.Bounds.CenterY,
                    AverageHeight = Math.Max(1.0, block.Bounds.Height)
                };
                newLine.Blocks.Add(block);
                lines.Add(newLine);
            }
            else
            {
                var count = bestLine.Blocks.Count;
                bestLine.Blocks.Add(block);
                bestLine.CenterY = (bestLine.CenterY * count + block.Bounds.CenterY) / (count + 1);
                bestLine.AverageHeight = (bestLine.AverageHeight * count + Math.Max(1.0, block.Bounds.Height)) / (count + 1);
            }
        }

        foreach (var line in lines)
        {
            line.Blocks.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
        }

        lines.Sort((a, b) => a.CenterY.CompareTo(b.CenterY));
        return lines;
    }

    private static string RenderLineText(TextLine line)
    {
        if (line.Blocks.Count == 0)
        {
            return string.Empty;
        }

        if (line.Blocks.Count == 1)
        {
            return line.Blocks[0].Text;
        }

        var sb = new StringBuilder();
        var refHeight = Math.Max(8.0, line.AverageHeight);

        for (var i = 0; i < line.Blocks.Count; i++)
        {
            var current = line.Blocks[i];
            if (i > 0)
            {
                var prev = line.Blocks[i - 1];
                var gap = current.Bounds.X - prev.Bounds.Right;
                sb.Append(gap > refHeight * 2.5 ? "  " : " ");
            }

            sb.Append(current.Text);
        }

        return sb.ToString();
    }

    private static void RenderProseLines(StringBuilder sb, List<TextLine> lines)
    {
        var medianHeight = ComputeMedianLineHeight(lines);

        for (var i = 0; i < lines.Count; i++)
        {
            var lineText = RenderLineText(lines[i]);
            if (string.IsNullOrWhiteSpace(lineText))
            {
                continue;
            }

            if (i > 0)
            {
                var verticalGap = lines[i].Top - lines[i - 1].Bottom;
                if (verticalGap > medianHeight * 1.35)
                {
                    sb.AppendLine();
                }
            }

            sb.AppendLine(lineText);
        }
    }

    private static void RenderCodeBlock(StringBuilder sb, List<TextLine> lines)
    {
        var rendered = new List<string>(lines.Count);
        var minX = lines.Where(l => l.Blocks.Count > 0).Select(l => l.Blocks[0].Bounds.X).DefaultIfEmpty(0).Min();
        var medianHeight = ComputeMedianLineHeight(lines);
        var charWidthEstimate = Math.Max(4.0, medianHeight * 0.55);

        var containsTripleBackticks = false;
        foreach (var line in lines)
        {
            var text = RenderLineText(line);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var indentPx = Math.Max(0, line.Blocks[0].Bounds.X - minX);
            var indentSpaces = Math.Min(16, (int)Math.Round(indentPx / charWidthEstimate));
            var fullLine = indentSpaces > 0 ? new string(' ', indentSpaces) + text : text;

            if (fullLine.Contains("```", StringComparison.Ordinal))
            {
                containsTripleBackticks = true;
            }

            rendered.Add(fullLine);
        }

        var fence = containsTripleBackticks ? "````" : "```";
        sb.Append(fence).AppendLine("text");
        foreach (var line in rendered)
        {
            sb.AppendLine(line);
        }

        sb.Append(fence);
    }

    private static double ComputeMedianLineHeight(List<TextLine> lines)
    {
        if (lines.Count == 0)
        {
            return 14.0;
        }

        var heights = lines
            .Select(l => l.AverageHeight)
            .Where(h => h > 0)
            .OrderBy(h => h)
            .ToList();

        if (heights.Count == 0)
        {
            return 14.0;
        }

        var mid = heights.Count / 2;
        return heights.Count % 2 == 1
            ? heights[mid]
            : (heights[mid - 1] + heights[mid]) / 2.0;
    }
}
