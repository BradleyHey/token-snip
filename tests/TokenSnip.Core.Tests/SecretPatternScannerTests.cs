using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using Xunit;

namespace TokenSnip.Core.Tests;

public sealed class SecretPatternScannerTests
{
    private readonly SecretPatternScanner _scanner = new();

    private static OcrResult MakeOcr(params string[] lines)
    {
        var blocks = new List<OcrBlock>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            blocks.Add(new OcrBlock(lines[i], new PixelRect(20, 20 + i * 30, 500, 22), 0.99f));
        }
        return new OcrResult(blocks, TimeSpan.Zero, "Test");
    }

    [Theory]
    [InlineData("export OPENAI_KEY=sk-proj-1234567890abcdef1234", "sk-proj-1234567890abcdef1234", "OpenAI/Anthropic API Key")]
    [InlineData("ANTHROPIC=sk-ant-api03-abcdefghijklmnopqrstuvwx", "sk-ant-api03-abcdefghijklmnopqrstuvwx", "OpenAI/Anthropic API Key")]
    [InlineData("aws_access_key_id = AKIAIOSFODNN7EXAMPLE", "AKIAIOSFODNN7EXAMPLE", "AWS Access Key ID")]
    [InlineData("temp key ASIAIOSFODNN7EXAMPLE", "ASIAIOSFODNN7EXAMPLE", "AWS Access Key ID")]
    [InlineData("token ghp_1234567890abcdefghijklmnopqrstuvwxyz", "ghp_1234567890abcdefghijklmnopqrstuvwxyz", "GitHub Token")]
    [InlineData("pat github_pat_11ABCDEFG0123456789_xyz987654321", "github_pat_11ABCDEFG0123456789_xyz987654321", "GitHub Token")]
    [InlineData("key AIzaSyD-9876543210abcdefghijklmno", "AIzaSyD-9876543210abcdefghijklmno", "Google API Key")]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U",
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", "JWT Token")]
    [InlineData("Authorization: Bearer abcdef1234567890XYZ987654", "abcdef1234567890XYZ987654", "Bearer Token")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----", "BEGIN RSA PRIVATE KEY", "Private Key")]
    [InlineData("-----BEGIN PRIVATE KEY-----", "BEGIN PRIVATE KEY", "Private Key")]
    [InlineData("SSN: 123-45-6789", "123-45-6789", "US SSN")]
    [InlineData("Card: 4532-0151-1283-0366", "4532-0151-1283-0366", "Credit Card Number")]
    [InlineData("Card: 4532 0151 1283 0366", "4532 0151 1283 0366", "Credit Card Number")]
    [InlineData("password=SuperSecretValue99!", "SuperSecretValue99!", "Credential Assignment")]
    [InlineData("api_key: myInternalServiceKey42", "myInternalServiceKey42", "Credential Assignment")]
    [InlineData("client_secret=\"topSecretClient987\"", "topSecretClient987", "Credential Assignment")]
    public void Scan_DetectsSecretAndMasksPreviewWithoutLeakingFullSecret(
        string line,
        string rawSecret,
        string expectedPattern)
    {
        var matches = _scanner.Scan(MakeOcr(line));

        Assert.NotEmpty(matches);
        var match = Assert.Single(matches, m => m.PatternName == expectedPattern);
        Assert.Equal(0, match.BlockIndex);
        Assert.False(match.Bounds.IsEmpty);

        // MaskedPreview must NEVER leak the full secret string
        Assert.DoesNotContain(rawSecret, match.MaskedPreview, StringComparison.Ordinal);
        Assert.Contains("••••", match.MaskedPreview, StringComparison.Ordinal);
        Assert.True(match.MaskedPreview.Length < rawSecret.Length,
            $"Expected masked preview '{match.MaskedPreview}' to be shorter than raw secret '{rawSecret}'.");
    }

    [Theory]
    [InlineData("Card: 4532-0151-1283-0367")] // invalid Luhn check digit
    [InlineData("Card: 4111-1111-1111-1112")] // invalid Luhn check digit
    [InlineData("ID: 0000-0000-0000-0000")]   // all same digits rejected
    [InlineData("ID: 1111111111111111")]      // all same digits rejected
    public void Scan_RejectsInvalidLuhnAndRepeatedDigitCardNumbers(string line)
    {
        var matches = _scanner.Scan(MakeOcr(line));
        Assert.DoesNotContain(matches, m => m.PatternName == "Credit Card Number");
    }

    [Theory]
    [InlineData("password=null")]
    [InlineData("password=true")]
    [InlineData("password=false")]
    [InlineData("api_key=undefined")]
    [InlineData("secret=********")]
    [InlineData("token=••••••••")]
    [InlineData("Regular log line with status 200 OK and latency 14ms")]
    public void Scan_IgnoresTrivialPlaceholdersAndBenignText(string line)
    {
        var matches = _scanner.Scan(MakeOcr(line));
        Assert.Empty(matches);
    }

    [Fact]
    public void Scan_EmptyOrNullOcr_ReturnsEmpty()
    {
        Assert.Empty(_scanner.Scan(null!));
        Assert.Empty(_scanner.Scan(OcrResult.Empty()));
    }
}
