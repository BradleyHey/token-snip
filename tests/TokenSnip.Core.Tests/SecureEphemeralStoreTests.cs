using TokenSnip.Platform.Security;
using Xunit;

namespace TokenSnip.Core.Tests;

public sealed class SecureEphemeralStoreTests
{
    private static string CreatePrivateTestDirPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library",
            "Caches",
            "com.tokensnip.app",
            "test-ephemeral-" + Guid.NewGuid().ToString("N"));

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup
        }
    }

    [Fact]
    public void DefaultDirectory_IsNeverUnderTmpDesktopOrDocuments()
    {
        var store = new SecureEphemeralStore();
        var dir = store.DirectoryPath;
        var normalized = dir.Replace('\\', '/');

        Assert.False(string.IsNullOrWhiteSpace(dir));
        Assert.DoesNotContain("/tmp/", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.False(normalized.StartsWith("/tmp", StringComparison.OrdinalIgnoreCase),
            $"Default ephemeral store path must never be in /tmp: {dir}");
        Assert.DoesNotContain("/private/tmp", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Desktop", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Documents", normalized, StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsMacOS())
        {
            Assert.Contains("/Library/Caches/com.tokensnip.app/", normalized, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PermissionsAndSpotlightExclusion_AreHardenedOnUnix()
    {
        var testDir = CreatePrivateTestDirPath();
        try
        {
            var store = new SecureEphemeralStore(testDir);
            Assert.True(Directory.Exists(testDir));

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                const UnixFileMode expectedDirMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                const UnixFileMode expectedFileMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite;

                var actualDirMode = File.GetUnixFileMode(testDir);
                Assert.Equal(expectedDirMode, actualDirMode);

                using var tempFile = store.CreateTempFile(".png");
                Assert.True(File.Exists(tempFile.FilePath));
                var actualFileMode = File.GetUnixFileMode(tempFile.FilePath);
                Assert.Equal(expectedFileMode, actualFileMode);
            }

            if (OperatingSystem.IsMacOS())
            {
                var markerPath = Path.Combine(testDir, ".metadata_never_index");
                Assert.True(File.Exists(markerPath),
                    "Expected .metadata_never_index Spotlight exclusion marker on macOS.");
            }
        }
        finally
        {
            CleanupDirectory(testDir);
        }
    }

    [Fact]
    public void Dispose_ImmediatelyDeletesFile_AndIsIdempotent()
    {
        var testDir = CreatePrivateTestDirPath();
        try
        {
            var store = new SecureEphemeralStore(testDir);
            var tempFile = store.CreateTempFile(".png");
            var path = tempFile.FilePath;

            // Write sensitive payload bytes to verify zero-fill + unlink works on non-empty files
            File.WriteAllBytes(path, new byte[4096]);
            Assert.True(File.Exists(path));

            tempFile.Dispose();
            Assert.False(File.Exists(path), "Expected Dispose() to immediately delete the ephemeral file.");

            // Calling Dispose() a second time must be idempotent and never throw
            var ex = Record.Exception(() => tempFile.Dispose());
            Assert.Null(ex);
        }
        finally
        {
            CleanupDirectory(testDir);
        }
    }

    [Fact]
    public void PurgeAll_RemovesOrphanedFiles_WhilePreservingMetadataNeverIndex()
    {
        var testDir = CreatePrivateTestDirPath();
        try
        {
            var store = new SecureEphemeralStore(testDir);

            // Simulate orphaned files left behind after a crash
            var orphan1 = Path.Combine(testDir, "orphan-capture-1.png");
            var orphan2 = Path.Combine(testDir, "orphan-capture-2.png");
            File.WriteAllBytes(orphan1, [1, 2, 3, 4, 5, 6, 7, 8]);
            File.WriteAllBytes(orphan2, [9, 8, 7, 6, 5, 4, 3, 2]);

            Assert.True(File.Exists(orphan1));
            Assert.True(File.Exists(orphan2));

            store.PurgeAll();

            Assert.False(File.Exists(orphan1));
            Assert.False(File.Exists(orphan2));

            if (OperatingSystem.IsMacOS())
            {
                var markerPath = Path.Combine(testDir, ".metadata_never_index");
                Assert.True(File.Exists(markerPath),
                    "PurgeAll() must leave .metadata_never_index intact.");
            }
        }
        finally
        {
            CleanupDirectory(testDir);
        }
    }

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("/etc/passwd")]
    [InlineData(@"..\windows\evil.png")]
    public void CreateTempFile_RejectsPathTraversalExtensions(string maliciousExt)
    {
        var testDir = CreatePrivateTestDirPath();
        try
        {
            var store = new SecureEphemeralStore(testDir);
            Assert.Throws<ArgumentException>(() => store.CreateTempFile(maliciousExt));
        }
        finally
        {
            CleanupDirectory(testDir);
        }
    }
}
