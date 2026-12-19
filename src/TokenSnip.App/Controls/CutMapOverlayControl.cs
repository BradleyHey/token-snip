using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TokenSnip.Core.Models;
using CorePixelRect = TokenSnip.Core.Models.PixelRect;

namespace TokenSnip.App.Controls;

/// <summary>
/// Interactive Cut-Map overlay rendered on top of the original screenshot preview.
/// Displays collapsed/trimmed cut bands, kept primary/visual regions, protected alerts,
/// redacted regions, and allows clicking any region box to cycle Auto -> Keep -> Cut -> Redact.
/// </summary>
public sealed class CutMapOverlayControl : Control
{
    public static readonly StyledProperty<int> SourceWidthProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, int>(nameof(SourceWidth));

    public static readonly StyledProperty<int> SourceHeightProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, int>(nameof(SourceHeight));

    public static readonly StyledProperty<IReadOnlyList<CorePixelRect>?> CutBandsHorizontalProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, IReadOnlyList<CorePixelRect>?>(nameof(CutBandsHorizontal));

    public static readonly StyledProperty<IReadOnlyList<CorePixelRect>?> CutBandsVerticalProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, IReadOnlyList<CorePixelRect>?>(nameof(CutBandsVertical));

    public static readonly StyledProperty<IReadOnlyList<AnalyzedRegion>?> RegionsProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, IReadOnlyList<AnalyzedRegion>?>(nameof(Regions));

    public static readonly StyledProperty<bool> ShowOverlayProperty =
        AvaloniaProperty.Register<CutMapOverlayControl, bool>(nameof(ShowOverlay), defaultValue: true);

    private static readonly IBrush CutBandFill = new SolidColorBrush(Color.FromArgb(0x44, 0xEF, 0x44, 0x44));
    private static readonly IPen CutBandHatchPen = new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xEF, 0x44, 0x44)), 1.0);
    private static readonly IPen CutBandBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0xEF, 0x44, 0x44)), 0.75);

    private static readonly IPen KeptRegionPen = new Pen(
        new SolidColorBrush(Color.FromArgb(0xCC, 0x22, 0xC5, 0x5E)),
        1.5,
        new DashStyle([5.0, 3.0], 0));

    private static readonly IPen KeptRegionExplicitPen = new Pen(
        new SolidColorBrush(Color.FromArgb(0xEE, 0x22, 0xC5, 0x5E)),
        2.0);

    private static readonly IBrush KeptHoverFill = new SolidColorBrush(Color.FromArgb(0x18, 0x22, 0xC5, 0x5E));

    private static readonly IBrush AlertFill = new SolidColorBrush(Color.FromArgb(0x1E, 0xF5, 0x9E, 0x0B));
    private static readonly IPen AlertPen = new Pen(new SolidColorBrush(Color.FromArgb(0xEE, 0xF5, 0x9E, 0x0B)), 2.0);
    private static readonly IBrush AlertBadgeBg = new SolidColorBrush(Color.FromArgb(0xE6, 0xF5, 0x9E, 0x0B));
    private static readonly IBrush DarkBadgeText = new SolidColorBrush(Color.FromRgb(0x11, 0x13, 0x18));

    private static readonly IBrush SecretFill = new SolidColorBrush(Color.FromArgb(0x20, 0xF5, 0x9E, 0x0B));
    private static readonly IPen SecretPen = new Pen(
        new SolidColorBrush(Color.FromArgb(0xEE, 0xF5, 0x9E, 0x0B)),
        1.75,
        new DashStyle([4.0, 2.5], 0));

    private static readonly IBrush CutRegionFill = new SolidColorBrush(Color.FromArgb(0x28, 0xEF, 0x44, 0x44));
    private static readonly IPen CutRegionPen = new Pen(
        new SolidColorBrush(Color.FromArgb(0xAA, 0xEF, 0x44, 0x44)),
        1.35,
        new DashStyle([3.0, 3.0], 0));
    private static readonly IBrush CutBadgeBg = new SolidColorBrush(Color.FromArgb(0xDD, 0xEF, 0x44, 0x44));

    private static readonly IBrush RedactedFill = new SolidColorBrush(Color.FromArgb(0xEE, 0x0B, 0x0D, 0x12));
    private static readonly IPen RedactedPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0xF5, 0x9E, 0x0B)), 1.5);
    private static readonly IBrush RedactedTextBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));

    private static readonly IBrush KeepBadgeBg = new SolidColorBrush(Color.FromArgb(0xDD, 0x16, 0xA3, 0x4A));
    private static readonly IBrush WhiteBadgeText = Brushes.White;
    private static readonly IPen HoverHighlightPen = new Pen(new SolidColorBrush(Color.FromArgb(0xEE, 0x38, 0xBD, 0xF8)), 2.25);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private string? _hoveredRegionId;

    static CutMapOverlayControl()
    {
        AffectsRender<CutMapOverlayControl>(
            SourceWidthProperty,
            SourceHeightProperty,
            CutBandsHorizontalProperty,
            CutBandsVerticalProperty,
            RegionsProperty,
            ShowOverlayProperty);
    }

    public event EventHandler<string>? RegionClicked;

    public int SourceWidth
    {
        get => GetValue(SourceWidthProperty);
        set => SetValue(SourceWidthProperty, value);
    }

    public int SourceHeight
    {
        get => GetValue(SourceHeightProperty);
        set => SetValue(SourceHeightProperty, value);
    }

    public IReadOnlyList<CorePixelRect>? CutBandsHorizontal
    {
        get => GetValue(CutBandsHorizontalProperty);
        set => SetValue(CutBandsHorizontalProperty, value);
    }

    public IReadOnlyList<CorePixelRect>? CutBandsVertical
    {
        get => GetValue(CutBandsVerticalProperty);
        set => SetValue(CutBandsVerticalProperty, value);
    }

    public IReadOnlyList<AnalyzedRegion>? Regions
    {
        get => GetValue(RegionsProperty);
        set => SetValue(RegionsProperty, value);
    }

    public bool ShowOverlay
    {
        get => GetValue(ShowOverlayProperty);
        set => SetValue(ShowOverlayProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (!ShowOverlay || !TryGetImageViewport(out var viewport, out var scale))
        {
            return;
        }

        using (context.PushClip(viewport))
        {
            DrawCutBands(context, CutBandsHorizontal, viewport, scale);
            DrawCutBands(context, CutBandsVertical, viewport, scale);
            DrawRegions(context, Regions, viewport, scale);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var matched = ShowOverlay ? HitTestRegion(e.GetPosition(this)) : null;
        var nextId = matched?.Id;
        if (!string.Equals(_hoveredRegionId, nextId, StringComparison.Ordinal))
        {
            _hoveredRegionId = nextId;
            Cursor = nextId is not null ? HandCursor : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_hoveredRegionId is not null)
        {
            _hoveredRegionId = null;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!ShowOverlay || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var matched = HitTestRegion(e.GetPosition(this));
        if (matched is not null)
        {
            RegionClicked?.Invoke(this, matched.Id);
            e.Handled = true;
        }
    }

    private AnalyzedRegion? HitTestRegion(Point controlPoint)
    {
        if (Regions is null || Regions.Count == 0 || !TryGetImageViewport(out var viewport, out var scale))
        {
            return null;
        }

        if (!viewport.Contains(controlPoint))
        {
            return null;
        }

        var srcX = (int)Math.Floor((controlPoint.X - viewport.X) / scale);
        var srcY = (int)Math.Floor((controlPoint.Y - viewport.Y) / scale);

        AnalyzedRegion? smallest = null;
        foreach (var region in Regions)
        {
            if (region.Bounds.Contains(srcX, srcY))
            {
                if (smallest is null || region.Bounds.Area < smallest.Bounds.Area)
                {
                    smallest = region;
                }
            }
        }

        return smallest;
    }

    private bool TryGetImageViewport(out Rect viewport, out double scale)
    {
        var sw = SourceWidth;
        var sh = SourceHeight;
        var bw = Bounds.Width;
        var bh = Bounds.Height;

        if (sw <= 0 || sh <= 0 || bw <= 0 || bh <= 0)
        {
            viewport = default;
            scale = 1.0;
            return false;
        }

        scale = Math.Min(bw / sw, bh / sh);
        var drawW = sw * scale;
        var drawH = sh * scale;
        var offsetX = (bw - drawW) * 0.5;
        var offsetY = (bh - drawH) * 0.5;

        viewport = new Rect(offsetX, offsetY, drawW, drawH);
        return true;
    }

    private static Rect MapRect(CorePixelRect rect, Rect viewport, double scale)
        => new(
            viewport.X + rect.X * scale,
            viewport.Y + rect.Y * scale,
            Math.Max(1.0, rect.Width * scale),
            Math.Max(1.0, rect.Height * scale));

    private static void DrawCutBands(
        DrawingContext context,
        IReadOnlyList<CorePixelRect>? bands,
        Rect viewport,
        double scale)
    {
        if (bands is null || bands.Count == 0)
        {
            return;
        }

        const double hatchSpacing = 11.0;

        foreach (var band in bands)
        {
            if (band.IsEmpty)
            {
                continue;
            }

            var r = MapRect(band, viewport, scale);
            context.FillRectangle(CutBandFill, r);

            using (context.PushClip(r))
            {
                var span = r.Width + r.Height;
                for (var offset = -r.Height; offset < span; offset += hatchSpacing)
                {
                    var p1 = new Point(r.X + offset, r.Y);
                    var p2 = new Point(r.X + offset + r.Height, r.Bottom);
                    context.DrawLine(CutBandHatchPen, p1, p2);
                }
            }

            context.DrawRectangle(CutBandBorderPen, r);
        }
    }

    private void DrawRegions(
        DrawingContext context,
        IReadOnlyList<AnalyzedRegion>? regions,
        Rect viewport,
        double scale)
    {
        if (regions is null || regions.Count == 0)
        {
            return;
        }

        // Draw larger background regions first so smaller foreground boxes (alerts, secrets) sit crisply on top.
        var ordered = regions
            .Where(r => !r.Bounds.IsEmpty)
            .OrderByDescending(r => r.Bounds.Area);

        foreach (var region in ordered)
        {
            var r = MapRect(region.Bounds, viewport, scale);
            var isHovered = string.Equals(region.Id, _hoveredRegionId, StringComparison.Ordinal);

            if (region.IsRedacted)
            {
                context.FillRectangle(RedactedFill, r);
                context.DrawRectangle(isHovered ? HoverHighlightPen : RedactedPen, r);

                if (r.Width >= 48 && r.Height >= 14)
                {
                    DrawCenteredTag(context, "[REDACTED]", r, RedactedTextBrush, fontSize: Math.Clamp(r.Height * 0.48, 8.5, 11.5));
                }

                continue;
            }

            if (region.Kind == RegionKind.AlertOrError && region.IsKept)
            {
                context.FillRectangle(AlertFill, r);
                context.DrawRectangle(isHovered ? HoverHighlightPen : AlertPen, r);

                var badgeText = region.UserOverride == RegionOverride.Keep ? "ALERT · KEEP" : "ALERT";
                if (r.Width >= 42 && r.Height >= 16)
                {
                    DrawCornerBadge(context, badgeText, r, AlertBadgeBg, DarkBadgeText);
                }

                continue;
            }

            if (region.Kind == RegionKind.SensitiveData)
            {
                context.FillRectangle(SecretFill, r);
                context.DrawRectangle(isHovered ? HoverHighlightPen : SecretPen, r);

                if (r.Width >= 44 && r.Height >= 15)
                {
                    DrawCornerBadge(context, "SECRET", r, AlertBadgeBg, DarkBadgeText);
                }

                continue;
            }

            if (region.IsKept)
            {
                if (isHovered)
                {
                    context.FillRectangle(KeptHoverFill, r);
                }

                var pen = isHovered
                    ? HoverHighlightPen
                    : region.UserOverride == RegionOverride.Keep
                        ? KeptRegionExplicitPen
                        : KeptRegionPen;

                context.DrawRectangle(pen, r);

                if (region.UserOverride == RegionOverride.Keep && r.Width >= 38 && r.Height >= 16)
                {
                    DrawCornerBadge(context, "KEEP", r, KeepBadgeBg, WhiteBadgeText);
                }
                else if (region.Kind == RegionKind.VisualGraphic && r.Width >= 48 && r.Height >= 18)
                {
                    DrawCornerBadge(context, "VISUAL", r, KeepBadgeBg, WhiteBadgeText);
                }

                continue;
            }

            // Cut / dropped region
            context.FillRectangle(CutRegionFill, r);
            context.DrawRectangle(isHovered ? HoverHighlightPen : CutRegionPen, r);

            if (region.UserOverride == RegionOverride.Cut && r.Width >= 34 && r.Height >= 16)
            {
                DrawCornerBadge(context, "CUT", r, CutBadgeBg, WhiteBadgeText);
            }
        }
    }

    private static void DrawCornerBadge(
        DrawingContext context,
        string text,
        Rect regionRect,
        IBrush background,
        IBrush foreground)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
            9.5,
            foreground);

        const double padX = 5.0;
        const double padY = 1.5;
        var badgeW = formatted.Width + padX * 2;
        var badgeH = formatted.Height + padY * 2;

        if (badgeW > regionRect.Width + 24)
        {
            return;
        }

        var badgeRect = new Rect(regionRect.X + 2, regionRect.Y + 2, badgeW, badgeH);
        context.DrawRectangle(background, null, badgeRect, 3.0, 3.0);
        context.DrawText(formatted, new Point(badgeRect.X + padX, badgeRect.Y + padY));
    }

    private static void DrawCenteredTag(
        DrawingContext context,
        string text,
        Rect rect,
        IBrush foreground,
        double fontSize)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
            fontSize,
            foreground);

        if (formatted.Width + 6 > rect.Width)
        {
            return;
        }

        var x = rect.X + (rect.Width - formatted.Width) * 0.5;
        var y = rect.Y + (rect.Height - formatted.Height) * 0.5;
        context.DrawText(formatted, new Point(x, y));
    }
}
