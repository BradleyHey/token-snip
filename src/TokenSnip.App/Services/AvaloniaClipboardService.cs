using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using SkiaSharp;

namespace TokenSnip.App.Services;

public interface IClipboardService
{
    Task SetTextAsync(string text);
    Task<bool> SetPngImageAsync(byte[] pngBytes);
    Task<byte[]?> GetImagePngBytesAsync();
    Task<string?> GetTextAsync();
    Task ClearAsync();
}

/// <summary>
/// Cross-platform clipboard service that copies/reads text and PNG images purely in memory
/// (zero temporary files on disk).
/// </summary>
public sealed class AvaloniaClipboardService : IClipboardService
{
    private static readonly string[] PreferredImageFormats =
    [
        "public.png",
        "PNG",
        "image/png",
        "public.tiff",
        "TIFF",
        "image/tiff",
        "image/bmp",
        "Bitmap"
    ];

    private readonly Func<TopLevel?> _topLevelProvider;

    public AvaloniaClipboardService(Func<TopLevel?> topLevelProvider)
    {
        _topLevelProvider = topLevelProvider ?? throw new ArgumentNullException(nameof(topLevelProvider));
    }

    public async Task SetTextAsync(string text)
    {
        var clipboard = _topLevelProvider()?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        await clipboard.SetTextAsync(text);
    }

    public async Task<bool> SetPngImageAsync(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0)
        {
            return false;
        }

        // On macOS, writing directly to NSPasteboard in memory ensures native compatibility with
        // browsers, Claude Desktop, Preview, Slack, and other macOS apps with zero temp files.
        if (OperatingSystem.IsMacOS() && MacPasteboardInterop.TrySetPngBytes(pngBytes))
        {
            return true;
        }

        var clipboard = _topLevelProvider()?.Clipboard;
        if (clipboard is null)
        {
            return false;
        }

        var dataObject = new DataObject();
        dataObject.Set("public.png", pngBytes);
        dataObject.Set("PNG", pngBytes);
        dataObject.Set("image/png", pngBytes);

        await clipboard.SetDataObjectAsync(dataObject);
        return true;
    }

    public async Task<byte[]?> GetImagePngBytesAsync()
    {
        // Try native in-memory macOS NSPasteboard first for reliable PNG/TIFF screenshot pasting.
        if (OperatingSystem.IsMacOS())
        {
            var macRaw = MacPasteboardInterop.TryGetImageBytes();
            if (macRaw is { Length: > 0 })
            {
                var converted = EnsurePngBytes(macRaw);
                if (converted is not null)
                {
                    return converted;
                }
            }
        }

        var clipboard = _topLevelProvider()?.Clipboard;
        if (clipboard is null)
        {
            return null;
        }

        string[]? formats;
        try
        {
            formats = await clipboard.GetFormatsAsync();
        }
        catch
        {
            return null;
        }

        if (formats is null || formats.Length == 0)
        {
            return null;
        }

        var available = new HashSet<string>(formats, StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in PreferredImageFormats)
        {
            if (!available.Contains(candidate))
            {
                continue;
            }

            // Use the exact format string reported by the platform clipboard.
            var exactFormat = formats.FirstOrDefault(f => string.Equals(f, candidate, StringComparison.OrdinalIgnoreCase))
                ?? candidate;

            try
            {
                var raw = await clipboard.GetDataAsync(exactFormat);
                var rawBytes = ExtractBytes(raw);
                if (rawBytes is { Length: > 0 })
                {
                    var png = EnsurePngBytes(rawBytes);
                    if (png is not null)
                    {
                        return png;
                    }
                }
            }
            catch
            {
                // Try the next available image format.
            }
        }

        return null;
    }

    public async Task<string?> GetTextAsync()
    {
        var clipboard = _topLevelProvider()?.Clipboard;
        if (clipboard is null)
        {
            return null;
        }

        return await clipboard.GetTextAsync();
    }

    public async Task ClearAsync()
    {
        var clipboard = _topLevelProvider()?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        await clipboard.ClearAsync();
    }

    private static byte[]? ExtractBytes(object? data)
    {
        switch (data)
        {
            case byte[] bytes:
                return bytes;
            case ReadOnlyMemory<byte> memory:
                return memory.ToArray();
            case Stream stream:
                using (var ms = new MemoryStream())
                {
                    if (stream.CanSeek)
                    {
                        stream.Position = 0;
                    }

                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
            default:
                return null;
        }
    }

    internal static byte[]? EnsurePngBytes(byte[] rawBytes)
    {
        if (rawBytes.Length < 8)
        {
            return null;
        }

        // Fast path: already a PNG (signature 89 50 4E 47 0D 0A 1A 0A).
        if (rawBytes[0] == 0x89 && rawBytes[1] == 0x50 && rawBytes[2] == 0x4E && rawBytes[3] == 0x47
            && rawBytes[4] == 0x0D && rawBytes[5] == 0x0A && rawBytes[6] == 0x1A && rawBytes[7] == 0x0A)
        {
            return rawBytes;
        }

        // Decode TIFF / BMP / JPEG / WebP in memory and re-encode as PNG via SkiaSharp.
        try
        {
            using var bitmap = SKBitmap.Decode(rawBytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return null;
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Minimal in-memory AppKit NSPasteboard bridge via Objective-C runtime on macOS.
    /// Avoids temporary files while ensuring native PNG/TIFF clipboard fidelity.
    /// </summary>
    private static class MacPasteboardInterop
    {
        private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

        [DllImport(ObjCLib)]
        private static extern nint objc_getClass(string name);

        [DllImport(ObjCLib)]
        private static extern nint sel_registerName(string name);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern nint MsgSendIntPtr(nint receiver, nint selector);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern nint MsgSendIntPtr_IntPtr(nint receiver, nint selector, nint arg1);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern nint MsgSendIntPtr_IntPtr_NInt(nint receiver, nint selector, nint arg1, nint arg2);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern byte MsgSendBool_IntPtr_IntPtr(nint receiver, nint selector, nint arg1, nint arg2);

        [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
        private static extern void MsgSendVoid(nint receiver, nint selector);

        public static bool TrySetPngBytes(byte[] pngBytes)
        {
            nint pool = 0;
            try
            {
                pool = CreateAutoreleasePool();
                var pasteboard = GetGeneralPasteboard();
                if (pasteboard == 0)
                {
                    return false;
                }

                MsgSendIntPtr(pasteboard, sel_registerName("clearContents"));

                var nsData = CreateNsData(pngBytes);
                var utiPng = CreateNsString("public.png");
                if (nsData == 0 || utiPng == 0)
                {
                    return false;
                }

                var ok = MsgSendBool_IntPtr_IntPtr(pasteboard, sel_registerName("setData:forType:"), nsData, utiPng);
                return ok != 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                DrainAutoreleasePool(pool);
            }
        }

        public static byte[]? TryGetImageBytes()
        {
            nint pool = 0;
            try
            {
                pool = CreateAutoreleasePool();
                var pasteboard = GetGeneralPasteboard();
                if (pasteboard == 0)
                {
                    return null;
                }

                ReadOnlySpan<string> utis = ["public.png", "public.tiff", "public.jpeg"];
                var selDataForType = sel_registerName("dataForType:");
                var selBytes = sel_registerName("bytes");
                var selLength = sel_registerName("length");

                foreach (var uti in utis)
                {
                    var nsType = CreateNsString(uti);
                    if (nsType == 0)
                    {
                        continue;
                    }

                    var nsData = MsgSendIntPtr_IntPtr(pasteboard, selDataForType, nsType);
                    if (nsData == 0)
                    {
                        continue;
                    }

                    var length = MsgSendIntPtr(nsData, selLength);
                    if (length <= 0 || length > 100 * 1024 * 1024)
                    {
                        continue;
                    }

                    var ptr = MsgSendIntPtr(nsData, selBytes);
                    if (ptr == 0)
                    {
                        continue;
                    }

                    var managed = new byte[(int)length];
                    Marshal.Copy(ptr, managed, 0, managed.Length);
                    return managed;
                }

                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                DrainAutoreleasePool(pool);
            }
        }

        private static nint GetGeneralPasteboard()
        {
            var cls = objc_getClass("NSPasteboard");
            return cls == 0 ? 0 : MsgSendIntPtr(cls, sel_registerName("generalPasteboard"));
        }

        private static nint CreateNsString(string value)
        {
            var cls = objc_getClass("NSString");
            if (cls == 0)
            {
                return 0;
            }

            var utf8Ptr = Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                return MsgSendIntPtr_IntPtr(cls, sel_registerName("stringWithUTF8String:"), utf8Ptr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(utf8Ptr);
            }
        }

        private static nint CreateNsData(byte[] bytes)
        {
            var cls = objc_getClass("NSData");
            if (cls == 0)
            {
                return 0;
            }

            var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                return MsgSendIntPtr_IntPtr_NInt(
                    cls,
                    sel_registerName("dataWithBytes:length:"),
                    pinned.AddrOfPinnedObject(),
                    bytes.Length);
            }
            finally
            {
                pinned.Free();
            }
        }

        private static nint CreateAutoreleasePool()
        {
            var cls = objc_getClass("NSAutoreleasePool");
            if (cls == 0)
            {
                return 0;
            }

            var allocated = MsgSendIntPtr(cls, sel_registerName("alloc"));
            return allocated == 0 ? 0 : MsgSendIntPtr(allocated, sel_registerName("init"));
        }

        private static void DrainAutoreleasePool(nint pool)
        {
            if (pool != 0)
            {
                MsgSendVoid(pool, sel_registerName("drain"));
            }
        }
    }
}
