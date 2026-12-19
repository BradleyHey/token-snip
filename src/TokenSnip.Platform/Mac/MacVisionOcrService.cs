using System.Diagnostics;
using System.Text.Json;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Platform.Mac;

/// <summary>
/// macOS OCR service backed by Apple Vision via the native <c>MacVisionOcr</c> Swift helper.
/// Pipes image bytes directly over stdin with zero disk writes.
/// </summary>
public sealed class MacVisionOcrService : IOcrService
{
    private const string HelperBinaryName = "MacVisionOcr";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _explicitHelperPath;

    public string EngineName => "Apple Vision (macOS)";

    public MacVisionOcrService(string? helperExecutablePath = null)
    {
        _explicitHelperPath = helperExecutablePath;
    }

    public async Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> pngBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (pngBytes.IsEmpty)
            return OcrResult.Empty(EngineName);

        var helperPath = ResolveHelperPath();
        var sw = Stopwatch.StartNew();

        var startInfo = new ProcessStartInfo
        {
            FileName = helperPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{helperPath}'.");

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

        try
        {
            await process.StandardInput.BaseStream.WriteAsync(pngBytes, ct).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException) when (process.HasExited)
        {
            // Helper exited early (for example on corrupt image bytes); inspect stderr & exit code below.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (ObjectDisposedException)
            {
                // Already closed
            }
        }

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        sw.Stop();

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? "(no error output)" : stderr.Trim();
            throw new InvalidOperationException(
                $"MacVisionOcr exited with code {process.ExitCode}: {detail}");
        }

        var blocks = ParseBlocks(stdout);
        return new OcrResult(blocks, sw.Elapsed, EngineName);
    }

    private string ResolveHelperPath()
    {
        if (!string.IsNullOrWhiteSpace(_explicitHelperPath))
        {
            if (File.Exists(_explicitHelperPath))
                return _explicitHelperPath;

            throw new FileNotFoundException(
                $"Configured MacVisionOcr helper was not found at '{_explicitHelperPath}'.",
                _explicitHelperPath);
        }

        var candidates = new List<string>(4)
        {
            Path.Combine(AppContext.BaseDirectory, HelperBinaryName)
        };

        var assemblyDir = Path.GetDirectoryName(typeof(MacVisionOcrService).Assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir))
        {
            var sibling = Path.Combine(assemblyDir, HelperBinaryName);
            if (!candidates.Contains(sibling, StringComparer.Ordinal))
                candidates.Add(sibling);
        }

        var parentDir = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName;
        if (!string.IsNullOrEmpty(parentDir))
        {
            candidates.Add(Path.Combine(parentDir, "Helpers", HelperBinaryName));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException(
            $"Unable to locate '{HelperBinaryName}' binary. Searched: {string.Join(", ", candidates)}",
            candidates[0]);
    }

    private static IReadOnlyList<OcrBlock> ParseBlocks(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<OcrBlock>();

        var dtos = JsonSerializer.Deserialize<List<MacOcrBlockDto>>(json, JsonOptions);
        if (dtos is null || dtos.Count == 0)
            return Array.Empty<OcrBlock>();

        var blocks = new List<OcrBlock>(dtos.Count);
        foreach (var dto in dtos)
        {
            if (string.IsNullOrEmpty(dto.Text))
                continue;

            var bounds = new PixelRect(
                Math.Max(0, dto.X),
                Math.Max(0, dto.Y),
                Math.Max(0, dto.Width),
                Math.Max(0, dto.Height));

            blocks.Add(new OcrBlock(dto.Text, bounds, dto.Confidence));
        }

        return blocks;
    }

    private sealed record MacOcrBlockDto(
        string? Text,
        int X,
        int Y,
        int Width,
        int Height,
        float Confidence);
}
