using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace TokenSnip.App.Views;

/// <summary>
/// Cross-platform borderless fullscreen region-selection overlay.
/// Renders a dimmed mask with a bright selection cutout and live W × H pixel readout,
/// returning the cropped PNG bytes or null if cancelled.
/// </summary>
public sealed partial class SnipOverlayWindow : Window
{
    private readonly byte[] _backdropPngBytes;
    private readonly int _sourcePixelWidth;
    private readonly int _sourcePixelHeight;
    private readonly Bitmap _backdropBitmap;
    private readonly SelectionCanvasControl _selectionCanvas;
    private readonly TaskCompletionSource<byte[]?> _resultTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Point? _dragStart;
    private Rect _selectionRect;
    private bool _completed;

    public SnipOverlayWindow()
    {
        InitializeComponent();
        _backdropPngBytes = [];
        _backdropBitmap = CreatePlaceholderBitmap();
        _selectionCanvas = new SelectionCanvasControl();
    }

    public SnipOverlayWindow(byte[] backdropPngBytes)
    {
        InitializeComponent();

        _backdropPngBytes = backdropPngBytes ?? throw new ArgumentNullException(nameof(backdropPngBytes));

        using (var ms = new MemoryStream(backdropPngBytes, writable: false))
        {
            _backdropBitmap = new Bitmap(ms);
        }

        _sourcePixelWidth = _backdropBitmap.PixelSize.Width;
        _sourcePixelHeight = _backdropBitmap.PixelSize.Height;

        BackdropImage.Source = _backdropBitmap;

        _selectionCanvas = new SelectionCanvasControl
        {
            SourcePixelWidth = _sourcePixelWidth,
            SourcePixelHeight = _sourcePixelHeight
        };

        RootGrid.Children.Insert(1, _selectionCanvas);

        PointerPressed += OnOverlayPointerPressed;
        PointerMoved += OnOverlayPointerMoved;
        PointerReleased += OnOverlayPointerReleased;
        KeyDown += OnOverlayKeyDown;
        Closed += OnOverlayClosed;
    }

    public static async Task<byte[]?> ShowAndCropAsync(Window? owner, byte[] backdropPngBytes)
    {
        var window = new SnipOverlayWindow(backdropPngBytes);
        if (owner is not null && owner.IsVisible)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        window.Activate();
        window.Focus();
        return await window._resultTcs.Task;
    }

    private void OnOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            CompleteAndClose(null);
            return;
        }

        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        _dragStart = e.GetPosition(this);
        _selectionRect = new Rect(_dragStart.Value, new Size(0, 0));
        _selectionCanvas.SelectionRect = _selectionRect;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnOverlayPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStart is null)
        {
            return;
        }

        var current = e.GetPosition(this);
        var x = Math.Clamp(Math.Min(_dragStart.Value.X, current.X), 0, Bounds.Width);
        var y = Math.Clamp(Math.Min(_dragStart.Value.Y, current.Y), 0, Bounds.Height);
        var right = Math.Clamp(Math.Max(_dragStart.Value.X, current.X), 0, Bounds.Width);
        var bottom = Math.Clamp(Math.Max(_dragStart.Value.Y, current.Y), 0, Bounds.Height);

        _selectionRect = new Rect(x, y, right - x, bottom - y);
        _selectionCanvas.SelectionRect = _selectionRect;
        e.Handled = true;
    }

    private void OnOverlayPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragStart is null)
        {
            return;
        }

        e.Pointer.Capture(null);
        _dragStart = null;

        if (_selectionRect.Width < 8 || _selectionRect.Height < 8)
        {
            CompleteAndClose(null);
            return;
        }

        var cropped = CropBackdrop(_selectionRect);
        CompleteAndClose(cropped);
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CompleteAndClose(null);
        }
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        if (!_completed)
        {
            _completed = true;
            _resultTcs.TrySetResult(null);
        }

        _backdropBitmap.Dispose();
    }

    private void CompleteAndClose(byte[]? result)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _resultTcs.TrySetResult(result);
        Close();
    }

    private byte[]? CropBackdrop(Rect selectionDip)
    {
        if (_backdropPngBytes.Length == 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return null;
        }

        var scaleX = _sourcePixelWidth / Bounds.Width;
        var scaleY = _sourcePixelHeight / Bounds.Height;

        var px = Math.Clamp((int)Math.Round(selectionDip.X * scaleX), 0, _sourcePixelWidth - 1);
        var py = Math.Clamp((int)Math.Round(selectionDip.Y * scaleY), 0, _sourcePixelHeight - 1);
        var pw = Math.Clamp((int)Math.Round(selectionDip.Width * scaleX), 1, _sourcePixelWidth - px);
        var ph = Math.Clamp((int)Math.Round(selectionDip.Height * scaleY), 1, _sourcePixelHeight - py);

        using var source = SKBitmap.Decode(_backdropPngBytes);
        if (source is null)
        {
            return null;
        }

        using var cropped = new SKBitmap(pw, ph, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(cropped);
        canvas.DrawBitmap(
            source,
            new SKRect(px, py, px + pw, py + ph),
            new SKRect(0, 0, pw, ph));

        using var image = SKImage.FromBitmap(cropped);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }

    private static Bitmap CreatePlaceholderBitmap()
    {
        using var bmp = new SKBitmap(1, 1);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return new Bitmap(ms);
    }

    private sealed class SelectionCanvasControl : Control
    {
        private static readonly IBrush DimMaskBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x00, 0x00, 0x00));
        private static readonly IPen SelectionBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 2.0);
        private static readonly IBrush BadgeBg = new SolidColorBrush(Color.FromArgb(0xE6, 0x11, 0x13, 0x18));
        private static readonly IPen BadgeBorder = new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 1.0);
        private static readonly IBrush BadgeText = Brushes.White;

        private Rect _selectionRect;

        public int SourcePixelWidth { get; init; }
        public int SourcePixelHeight { get; init; }

        public Rect SelectionRect
        {
            get => _selectionRect;
            set
            {
                _selectionRect = value;
                InvalidateVisual();
            }
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            var full = new Rect(0, 0, Bounds.Width, Bounds.Height);
            if (_selectionRect.Width <= 1 || _selectionRect.Height <= 1)
            {
                context.FillRectangle(DimMaskBrush, full);
                return;
            }

            // Four dimmed rectangles surrounding the bright selection cutout.
            context.FillRectangle(DimMaskBrush, new Rect(0, 0, full.Width, _selectionRect.Y));
            context.FillRectangle(DimMaskBrush, new Rect(0, _selectionRect.Bottom, full.Width, Math.Max(0, full.Height - _selectionRect.Bottom)));
            context.FillRectangle(DimMaskBrush, new Rect(0, _selectionRect.Y, _selectionRect.X, _selectionRect.Height));
            context.FillRectangle(DimMaskBrush, new Rect(_selectionRect.Right, _selectionRect.Y, Math.Max(0, full.Width - _selectionRect.Right), _selectionRect.Height));

            context.DrawRectangle(SelectionBorderPen, _selectionRect);

            var scaleX = Bounds.Width > 0 ? SourcePixelWidth / Bounds.Width : 1.0;
            var scaleY = Bounds.Height > 0 ? SourcePixelHeight / Bounds.Height : 1.0;
            var pixelW = Math.Max(1, (int)Math.Round(_selectionRect.Width * scaleX));
            var pixelH = Math.Max(1, (int)Math.Round(_selectionRect.Height * scaleY));

            var label = $"{pixelW} × {pixelH} px";
            var formatted = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
                12.0,
                BadgeText);

            const double padX = 8.0;
            const double padY = 4.0;
            var pillW = formatted.Width + padX * 2;
            var pillH = formatted.Height + padY * 2;

            var pillX = Math.Clamp(_selectionRect.X, 8, Math.Max(8, full.Width - pillW - 8));
            var pillY = _selectionRect.Y - pillH - 8 >= 8
                ? _selectionRect.Y - pillH - 8
                : _selectionRect.Y + 8;

            var pillRect = new Rect(pillX, pillY, pillW, pillH);
            context.DrawRectangle(BadgeBg, BadgeBorder, pillRect, 6.0, 6.0);
            context.DrawText(formatted, new Point(pillRect.X + padX, pillRect.Y + padY));
        }
    }
}
