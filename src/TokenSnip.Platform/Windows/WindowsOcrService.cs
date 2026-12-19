using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;
using CoreOcrResult = TokenSnip.Core.Models.OcrResult;
#if WINDOWS
using System.Diagnostics;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
#endif

namespace TokenSnip.Platform.Windows;

/// <summary>
/// Windows OCR service backed by WinRT <c>Windows.Media.Ocr.OcrEngine</c> over an
/// <c>InMemoryRandomAccessStream</c> (zero disk writes).
/// </summary>
public sealed class WindowsOcrService : IOcrService
{
    public string EngineName => "Windows OCR (WinRT)";

    public Task<CoreOcrResult> RecognizeAsync(ReadOnlyMemory<byte> pngBytes, CancellationToken ct = default)
    {
#if WINDOWS
        return RecognizeWindowsAsync(pngBytes, ct);
#else
        throw new PlatformNotSupportedException("WindowsOcrService is only supported on Windows.");
#endif
    }

#if WINDOWS
    private async Task<CoreOcrResult> RecognizeWindowsAsync(ReadOnlyMemory<byte> pngBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (pngBytes.IsEmpty)
            return CoreOcrResult.Empty(EngineName);

        var sw = Stopwatch.StartNew();

        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new InvalidOperationException(
                "No Windows OCR language pack is available for the current user profile.");

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes.ToArray());
            await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
            await writer.FlushAsync().AsTask(ct).ConfigureAwait(false);
            writer.DetachStream();
        }

        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);

        var winResult = await engine.RecognizeAsync(softwareBitmap).AsTask(ct).ConfigureAwait(false);
        sw.Stop();

        var blocks = new List<OcrBlock>(winResult.Lines.Count);
        foreach (var line in winResult.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0)
                continue;

            var minX = double.MaxValue;
            var minY = double.MaxValue;
            var maxR = double.MinValue;
            var maxB = double.MinValue;

            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                if (r.X < minX) minX = r.X;
                if (r.Y < minY) minY = r.Y;
                if (r.X + r.Width > maxR) maxR = r.X + r.Width;
                if (r.Y + r.Height > maxB) maxB = r.Y + r.Height;
            }

            var x = Math.Max(0, (int)Math.Round(minX));
            var y = Math.Max(0, (int)Math.Round(minY));
            var w = Math.Max(0, (int)Math.Round(maxR - minX));
            var h = Math.Max(0, (int)Math.Round(maxB - minY));

            // Windows.Media.Ocr does not expose per-word confidence; report 1.0f.
            blocks.Add(new OcrBlock(line.Text, new PixelRect(x, y, w, h), 1.0f));
        }

        return new CoreOcrResult(blocks, sw.Elapsed, EngineName);
    }
#endif
}
