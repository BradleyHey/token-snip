using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;
#if WINDOWS
using System.Runtime.InteropServices;
using SkiaSharp;
#endif

namespace TokenSnip.Platform.Windows;

/// <summary>
/// Windows screen capture service using Win32 GDI (<c>GetSystemMetrics</c>, <c>GetDC</c>,
/// <c>CreateCompatibleDC</c>, <c>BitBlt</c>) to capture directly to PNG bytes in memory.
/// </summary>
public sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    public bool SupportsInteractiveRegion => false;

    public Task<byte[]?> CaptureAsync(CaptureMode mode, CancellationToken ct = default)
    {
#if WINDOWS
        ct.ThrowIfCancellationRequested();
        return Task.Run(() => CaptureInMemory(mode), ct);
#else
        throw new PlatformNotSupportedException("WindowsScreenCaptureService is only supported on Windows.");
#endif
    }

#if WINDOWS
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;

    private static byte[]? CaptureInMemory(CaptureMode mode)
    {
        var virtX = GetSystemMetrics(SmXVirtualScreen);
        var virtY = GetSystemMetrics(SmYVirtualScreen);
        var virtW = GetSystemMetrics(SmCxVirtualScreen);
        var virtH = GetSystemMetrics(SmCyVirtualScreen);

        if (virtW <= 0 || virtH <= 0)
            return null;

        var srcX = virtX;
        var srcY = virtY;
        var width = virtW;
        var height = virtH;

        if (mode == CaptureMode.Window)
        {
            var hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
            {
                var clampedLeft = Math.Clamp(rect.Left, virtX, virtX + virtW);
                var clampedTop = Math.Clamp(rect.Top, virtY, virtY + virtH);
                var clampedRight = Math.Clamp(rect.Right, clampedLeft, virtX + virtW);
                var clampedBottom = Math.Clamp(rect.Bottom, clampedTop, virtY + virtH);
                var winW = clampedRight - clampedLeft;
                var winH = clampedBottom - clampedTop;

                if (winW > 0 && winH > 0)
                {
                    srcX = clampedLeft;
                    srcY = clampedTop;
                    width = winW;
                    height = winH;
                }
            }
        }

        var hDesktopDc = IntPtr.Zero;
        var hMemoryDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var hOldBitmap = IntPtr.Zero;

        try
        {
            hDesktopDc = GetDC(IntPtr.Zero);
            if (hDesktopDc == IntPtr.Zero)
                throw new InvalidOperationException("Win32 GetDC(NULL) returned a null device context.");

            hMemoryDc = CreateCompatibleDC(hDesktopDc);
            if (hMemoryDc == IntPtr.Zero)
                throw new InvalidOperationException("Win32 CreateCompatibleDC failed.");

            hBitmap = CreateCompatibleBitmap(hDesktopDc, width, height);
            if (hBitmap == IntPtr.Zero)
                throw new InvalidOperationException("Win32 CreateCompatibleBitmap failed.");

            hOldBitmap = SelectObject(hMemoryDc, hBitmap);

            if (!BitBlt(hMemoryDc, 0, 0, width, height, hDesktopDc, srcX, srcY, SrcCopy | CaptureBlt))
                throw new InvalidOperationException("Win32 BitBlt screen capture failed.");

            var bmi = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    BiWidth = width,
                    BiHeight = -height, // Top-down DIB
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = BiRgb
                }
            };

            var byteCount = checked(width * height * 4);
            var pixels = new byte[byteCount];

            var scanLines = GetDIBits(hMemoryDc, hBitmap, 0, (uint)height, pixels, ref bmi, DibRgbColors);
            if (scanLines == 0)
                throw new InvalidOperationException("Win32 GetDIBits failed to copy screen pixels.");

            // GDI BitBlt leaves alpha channel zeroed on opaque screen surfaces; force opaque alpha.
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }
        finally
        {
            if (hMemoryDc != IntPtr.Zero && hOldBitmap != IntPtr.Zero)
                SelectObject(hMemoryDc, hOldBitmap);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (hMemoryDc != IntPtr.Zero)
                DeleteDC(hMemoryDc);
            if (hDesktopDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, hDesktopDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint BmiColors;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int nXDest,
        int nYDest,
        int nWidth,
        int nHeight,
        IntPtr hdcSrc,
        int nXSrc,
        int nYSrc,
        uint dwRop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        [Out] byte[] lpvBits,
        ref BitmapInfo lpbi,
        uint uUsage);
#endif
}
