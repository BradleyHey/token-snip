using System.Security.Cryptography;
using TokenSnip.Core.Abstractions;

namespace TokenSnip.Platform.Security;

/// <summary>
/// Hardened, owner-only ephemeral scratch storage for OS tools that require a file path
/// (such as macOS <c>screencapture</c>). Never uses <c>/tmp</c> or cloud-synced directories,
/// excludes files from OS indexers, zero-overwrites before unlinking, and supports orphan sweeps.
/// </summary>
public sealed class SecureEphemeralStore : ISecureEphemeralStore
{
    private const string SpotlightMarkerFileName = ".metadata_never_index";
    private const int RandomHexLength = 24;
    private const int ZeroBufferSize = 65_536;

    public string DirectoryPath { get; }

    public SecureEphemeralStore(string? customDirectoryPath = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(customDirectoryPath)
            ? GetDefaultDirectoryPath()
            : Path.GetFullPath(customDirectoryPath);

        EnsureHardenedDirectory();
    }

    public ISecureTempFile CreateTempFile(string extension = ".png")
    {
        EnsureHardenedDirectory();

        var sanitizedExt = SanitizeExtension(extension);
        var fileName = RandomNumberGenerator.GetHexString(RandomHexLength) + sanitizedExt;
        var fullPath = Path.Combine(DirectoryPath, fileName);

        PreCreateHardenedFile(fullPath);

        return new SecureTempFile(fullPath);
    }

    public void PurgeAll()
    {
        if (!Directory.Exists(DirectoryPath))
            return;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(DirectoryPath);
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, SpotlightMarkerFileName, StringComparison.Ordinal))
                continue;

            SecureDeleteFile(file);
        }
    }

    private static string GetDefaultDirectoryPath()
    {
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Caches",
                "com.tokensnip.app",
                "ephemeral");
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TokenSnip",
                "ephemeral");
        }

        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(xdgRuntime)
            ? xdgRuntime
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TokenSnip");

        return Path.Combine(baseDir, "tokensnip-ephemeral");
    }

    private void EnsureHardenedDirectory()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            const UnixFileMode ownerDirMode =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

            if (!Directory.Exists(DirectoryPath))
            {
                Directory.CreateDirectory(DirectoryPath, ownerDirMode);
            }

            File.SetUnixFileMode(DirectoryPath, ownerDirMode);

            if (OperatingSystem.IsMacOS())
            {
                EnsureSpotlightExcludeMarker();
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(DirectoryPath);

            try
            {
                var attrs = File.GetAttributes(DirectoryPath);
                if ((attrs & FileAttributes.NotContentIndexed) == 0)
                {
                    File.SetAttributes(DirectoryPath, attrs | FileAttributes.NotContentIndexed);
                }
            }
            catch (IOException)
            {
                // Best-effort attribute application
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort attribute application
            }
        }
        else
        {
            Directory.CreateDirectory(DirectoryPath);
        }
    }

    private void EnsureSpotlightExcludeMarker()
    {
        var markerPath = Path.Combine(DirectoryPath, SpotlightMarkerFileName);
        if (File.Exists(markerPath))
            return;

        try
        {
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.Write,
                    Share = FileShare.ReadWrite,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                };
                using var _ = new FileStream(markerPath, options);
            }
            else
            {
                using var _ = new FileStream(markerPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            }
        }
        catch (IOException)
        {
            // Ignore race if created concurrently
        }
    }

    private static void PreCreateHardenedFile(string fullPath)
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using var _ = new FileStream(fullPath, options);
            File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        else
        {
            using (var _ = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var attrs = File.GetAttributes(fullPath);
                    File.SetAttributes(
                        fullPath,
                        attrs | FileAttributes.Temporary | FileAttributes.NotContentIndexed);
                }
                catch (IOException)
                {
                    // Best-effort attribute application
                }
                catch (UnauthorizedAccessException)
                {
                    // Best-effort attribute application
                }
            }
        }
    }

    private static string SanitizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return string.Empty;

        var trimmed = extension.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(".."))
            throw new ArgumentException("File extension cannot contain path separators or traversal sequences.", nameof(extension));

        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    internal static void SecureDeleteFile(string path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        try
        {
            if (!File.Exists(path))
                return;

            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }

                using var fs = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.None);

                var length = fs.Length;
                if (length > 0)
                {
                    var zeroBuffer = new byte[Math.Min(length, ZeroBufferSize)];
                    var remaining = length;
                    while (remaining > 0)
                    {
                        var toWrite = (int)Math.Min(remaining, zeroBuffer.Length);
                        fs.Write(zeroBuffer, 0, toWrite);
                        remaining -= toWrite;
                    }

                    fs.Flush(flushToDisk: true);
                }

                fs.SetLength(0);
            }
            catch (IOException)
            {
                // Best-effort zero-overwrite before delete
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort zero-overwrite before delete
            }

            File.Delete(path);
        }
        catch (FileNotFoundException)
        {
            // Already gone
        }
        catch (DirectoryNotFoundException)
        {
            // Directory already gone
        }
        catch (IOException)
        {
            // Best-effort deletion
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort deletion
        }
    }

    private sealed class SecureTempFile : ISecureTempFile
    {
        private int _disposed;

        public string FilePath { get; }

        public SecureTempFile(string filePath)
        {
            FilePath = filePath;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            SecureDeleteFile(FilePath);
            GC.SuppressFinalize(this);
        }

        ~SecureTempFile()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                SecureDeleteFile(FilePath);
            }
        }
    }
}
