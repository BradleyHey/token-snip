using TokenSnip.Core.Models;

namespace TokenSnip.Core.Abstractions;

public interface IOcrService
{
    string EngineName { get; }
    Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> pngBytes, CancellationToken ct = default);
}

public interface IScreenCaptureService
{
    bool SupportsInteractiveRegion { get; }
    Task<byte[]?> CaptureAsync(CaptureMode mode, CancellationToken ct = default);
}

public interface ISecureTempFile : IDisposable
{
    string FilePath { get; }
}

public interface ISecureEphemeralStore
{
    string DirectoryPath { get; }
    ISecureTempFile CreateTempFile(string extension = ".png");
    void PurgeAll();
}

public interface IGlobalHotkeyService : IDisposable
{
    string ShortcutDisplay { get; }
    bool IsRegistered { get; }
    string? StatusNote { get; }
    event EventHandler? HotkeyPressed;
    bool TryRegister();
    void Unregister();
}
