using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Platform.Fallback;

/// <summary>
/// No-op OCR service used on platforms without a native OCR integration.
/// </summary>
public sealed class NoOpOcrService : IOcrService
{
    public string EngineName => "None";

    public Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> pngBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(OcrResult.Empty(EngineName));
    }
}

/// <summary>
/// No-op screen capture service used on platforms without a native capture integration.
/// </summary>
public sealed class NoOpScreenCaptureService : IScreenCaptureService
{
    public bool SupportsInteractiveRegion => false;

    public Task<byte[]?> CaptureAsync(CaptureMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<byte[]?>(null);
    }
}

/// <summary>
/// No-op global hotkey service used on unsupported platforms.
/// </summary>
public sealed class NoOpGlobalHotkeyService : IGlobalHotkeyService
{
    public string ShortcutDisplay => "Alt+Shift+S";
    public bool IsRegistered => false;
    public string? StatusNote => "Global hotkey not supported on this platform.";

#pragma warning disable CS0067
    public event EventHandler? HotkeyPressed;
#pragma warning restore CS0067

    public bool TryRegister() => false;
    public void Unregister() { }
    public void Dispose() { }
}
