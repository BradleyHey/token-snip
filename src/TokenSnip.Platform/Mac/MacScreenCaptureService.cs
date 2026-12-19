using System.Diagnostics;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Platform.Mac;

/// <summary>
/// macOS screen capture service backed by <c>/usr/sbin/screencapture</c> using
/// <see cref="ISecureEphemeralStore"/> so captures are immediately read into RAM,
/// zero-overwritten, and deleted on dispose.
/// </summary>
public sealed class MacScreenCaptureService : IScreenCaptureService
{
    private const string ScreenCaptureExecutable = "/usr/sbin/screencapture";

    private readonly ISecureEphemeralStore _ephemeralStore;

    public bool SupportsInteractiveRegion => true;

    public MacScreenCaptureService(ISecureEphemeralStore ephemeralStore)
    {
        _ephemeralStore = ephemeralStore ?? throw new ArgumentNullException(nameof(ephemeralStore));
    }

    public async Task<byte[]?> CaptureAsync(CaptureMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        using var tempFile = _ephemeralStore.CreateTempFile(".png");

        var startInfo = new ProcessStartInfo
        {
            FileName = ScreenCaptureExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        switch (mode)
        {
            case CaptureMode.InteractiveRegion:
                startInfo.ArgumentList.Add("-i");
                startInfo.ArgumentList.Add("-r");
                startInfo.ArgumentList.Add(tempFile.FilePath);
                break;

            case CaptureMode.Window:
                startInfo.ArgumentList.Add("-i");
                startInfo.ArgumentList.Add("-W");
                startInfo.ArgumentList.Add("-r");
                startInfo.ArgumentList.Add(tempFile.FilePath);
                break;

            case CaptureMode.FullScreen:
                startInfo.ArgumentList.Add("-x");
                startInfo.ArgumentList.Add("-r");
                startInfo.ArgumentList.Add(tempFile.FilePath);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported capture mode.");
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{ScreenCaptureExecutable}'.");

        using var cancelRegistration = ct.Register(static state =>
        {
            var proc = (Process)state!;
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort termination on cancellation
            }
        }, process);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (!File.Exists(tempFile.FilePath))
            return null;

        var fileInfo = new FileInfo(tempFile.FilePath);
        if (fileInfo.Length == 0)
        {
            // User cancelled with Esc (file stays 0 bytes)
            if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
            {
                throw new InvalidOperationException(
                    $"screencapture failed with exit code {process.ExitCode}: {stderr.Trim()}");
            }

            return null;
        }

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? "(no error output)" : stderr.Trim();
            throw new InvalidOperationException(
                $"screencapture exited with code {process.ExitCode}: {detail}");
        }

        var bytes = await File.ReadAllBytesAsync(tempFile.FilePath, ct).ConfigureAwait(false);
        return bytes.Length == 0 ? null : bytes;
    }
}
