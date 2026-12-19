using System.Text.RegularExpressions;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;

namespace TokenSnip.Core.Services;

public sealed class SecretPatternScanner : ISecretPatternScanner
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private sealed record PatternRule(
        string Name,
        Regex Regex,
        int SecretGroupIndex = 0,
        Func<string, bool>? Validator = null);

    private static readonly PatternRule[] Rules =
    [
        new(
            "OpenAI/Anthropic API Key",
            new Regex(@"(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])", RegexOptions.Compiled, RegexTimeout)),
        new(
            "AWS Access Key ID",
            new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.Compiled, RegexTimeout)),
        new(
            "GitHub Token",
            new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.Compiled, RegexTimeout)),
        new(
            "Google API Key",
            new Regex(@"\bAIza[0-9A-Za-z_-]{20,}\b", RegexOptions.Compiled, RegexTimeout)),
        new(
            "JWT Token",
            new Regex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.Compiled, RegexTimeout)),
        new(
            "Bearer Token",
            new Regex(@"\bBearer\s+([A-Za-z0-9._~+/=-]{16,})", RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout),
            SecretGroupIndex: 1),
        new(
            "Private Key",
            new Regex(@"BEGIN [A-Z ]*PRIVATE KEY", RegexOptions.Compiled, RegexTimeout)),
        new(
            "US SSN",
            new Regex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled, RegexTimeout)),
        new(
            "Credit Card Number",
            new Regex(@"(?<![A-Za-z0-9])(?:\d[ -]?){12,18}\d(?![A-Za-z0-9])", RegexOptions.Compiled, RegexTimeout),
            Validator: IsValidCreditCard),
        new(
            "Credential Assignment",
            new Regex(
                @"\b(?:password|passwd|pwd|api[_-]?key|secret(?:[_-]?key)?|access[_-]?token|auth[_-]?token|client[_-]?secret|token)\s*[:=]\s*[""']?([^\s""',;}\)\]]+)[""']?",
                RegexOptions.Compiled | RegexOptions.IgnoreCase,
                RegexTimeout),
            SecretGroupIndex: 1,
            Validator: IsNonTrivialSecretValue)
    ];

    public IReadOnlyList<SensitiveMatch> Scan(OcrResult ocr)
    {
        if (ocr is null || ocr.Blocks.Count == 0)
            return Array.Empty<SensitiveMatch>();

        var results = new List<SensitiveMatch>();
        var occupiedSpans = new List<(int Start, int End)>();

        for (var blockIndex = 0; blockIndex < ocr.Blocks.Count; blockIndex++)
        {
            var block = ocr.Blocks[blockIndex];
            if (string.IsNullOrWhiteSpace(block.Text))
                continue;

            occupiedSpans.Clear();
            var text = block.Text;

            foreach (var rule in Rules)
            {
                MatchCollection matches;
                try
                {
                    matches = rule.Regex.Matches(text);
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }

                for (var m = 0; m < matches.Count; m++)
                {
                    var match = matches[m];
                    if (!match.Success)
                        continue;

                    var start = match.Index;
                    var end = match.Index + match.Length;

                    if (OverlapsExisting(occupiedSpans, start, end))
                        continue;

                    var secretValue = rule.SecretGroupIndex > 0 && rule.SecretGroupIndex < match.Groups.Count
                        ? match.Groups[rule.SecretGroupIndex].Value
                        : match.Value;

                    if (string.IsNullOrWhiteSpace(secretValue))
                        continue;

                    if (rule.Validator is not null && !rule.Validator(secretValue))
                        continue;

                    occupiedSpans.Add((start, end));
                    results.Add(new SensitiveMatch(
                        PatternName: rule.Name,
                        MaskedPreview: MaskSecret(secretValue),
                        Bounds: block.Bounds,
                        BlockIndex: blockIndex));
                }
            }
        }

        return results;
    }

    private static bool OverlapsExisting(List<(int Start, int End)> spans, int start, int end)
    {
        for (var i = 0; i < spans.Count; i++)
        {
            var existing = spans[i];
            if (start < existing.End && end > existing.Start)
                return true;
        }

        return false;
    }

    private static bool IsValidCreditCard(string candidate)
    {
        Span<char> digits = stackalloc char[24];
        var len = 0;

        for (var i = 0; i < candidate.Length; i++)
        {
            var c = candidate[i];
            if (c is >= '0' and <= '9')
            {
                if (len >= digits.Length)
                    return false;
                digits[len++] = c;
            }
            else if (c is not (' ' or '-'))
            {
                return false;
            }
        }

        if (len is < 13 or > 19)
            return false;

        var sum = 0;
        var doubleNext = false;
        var allSame = true;
        var first = digits[0];

        for (var i = len - 1; i >= 0; i--)
        {
            var c = digits[i];
            if (c != first)
                allSame = false;

            var d = c - '0';
            if (doubleNext)
            {
                d *= 2;
                if (d > 9)
                    d -= 9;
            }

            sum += d;
            doubleNext = !doubleNext;
        }

        return !allSame && sum % 10 == 0;
    }

    private static bool IsNonTrivialSecretValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length < 2)
            return false;

        if (trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("undefined", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var allMaskChars = true;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c is not ('*' or '•' or 'x' or 'X' or '.'))
            {
                allMaskChars = false;
                break;
            }
        }

        return !allMaskChars;
    }

    private static string MaskSecret(string secret)
    {
        var trimmed = secret.Trim();
        if (trimmed.Length >= 10)
            return $"{trimmed[..4]}••••{trimmed[^2..]}";

        if (trimmed.Length >= 7)
            return $"{trimmed[..3]}••••{trimmed[^2..]}";

        if (trimmed.Length >= 4)
            return $"{trimmed[..1]}••••{trimmed[^1..]}";

        return "••••";
    }
}
