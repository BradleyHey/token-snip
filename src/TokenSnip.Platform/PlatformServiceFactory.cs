using TokenSnip.Core.Abstractions;
using TokenSnip.Platform.Fallback;
using TokenSnip.Platform.Mac;
using TokenSnip.Platform.Security;
using TokenSnip.Platform.Windows;

namespace TokenSnip.Platform;

/// <summary>
/// Resolves platform-specific implementations for secure ephemeral storage,
/// OCR, and native screen capture.
/// </summary>
public static class PlatformServiceFactory
{
    public static (ISecureEphemeralStore Store, IOcrService Ocr, IScreenCaptureService Capture) CreateDefault(
        ISecureEphemeralStore? store = null)
    {
        var ephemeralStore = store ?? new SecureEphemeralStore();

        if (OperatingSystem.IsMacOS())
        {
            return (
                ephemeralStore,
                new MacVisionOcrService(),
                new MacScreenCaptureService(ephemeralStore));
        }

        if (OperatingSystem.IsWindows())
        {
            return (
                ephemeralStore,
                new WindowsOcrService(),
                new WindowsScreenCaptureService());
        }

        return (
            ephemeralStore,
            new NoOpOcrService(),
            new NoOpScreenCaptureService());
    }

    public static IGlobalHotkeyService CreateGlobalHotkeyService()
    {
        if (OperatingSystem.IsMacOS())
        {
            return new MacGlobalHotkeyService();
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsGlobalHotkeyService();
        }

        return new NoOpGlobalHotkeyService();
    }
}
