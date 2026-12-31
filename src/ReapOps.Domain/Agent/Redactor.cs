using System.Text.RegularExpressions;

namespace ReapOps.Domain.Agent;

public static partial class Redactor
{
    [GeneratedRegex(@"(?i)(password|passwd|pwd|secret|token|api[_-]?key)(\s*[=:]\s*|""\s*:\s*"")[^\s;,""']+")]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|\z)")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"(?i)\b([a-z][a-z0-9+.\-]*://)[^\s/@""']+@")]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?i)\b((?:set-)?cookie\s*[:=]\s*)[^\r\n]+")]
    private static partial Regex Cookie();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]+(\.[A-Za-z0-9_\-]*)?")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})")]
    private static partial Regex CloudKey();

    [GeneratedRegex(@"(?<![\d.])(?!(?:10|127|0)\.|192\.168\.|169\.254\.|172\.(?:1[6-9]|2\d|3[01])\.)(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.]*\d)")]
    private static partial Regex PublicAddress();

    [GeneratedRegex(@"(?i)(authorization\s*[:=]\s*)[^\r\n]+")]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(?i)(bearer|basic)\s+[a-z0-9\-._~+/]+=*")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b(sk|pk|ck|rk|whsec|sk_test|sk_live)[-_][A-Za-z0-9_\-]{8,}")]
    private static partial Regex PrefixedKey();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<!\d)(?!(?:19|20)\d{2}-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12]\d|3[01])(?: \d{2}:\d{2}|(?![\d\-]| \d)))(\+?\d[\d \-]{8,}\d)(?!\d)")]
    private static partial Regex Phone();

    [GeneratedRegex(@"\b\d{4}[ \-]?\d{4}[ \-]?\d{4}[ \-]?\d{4}\b")]
    private static partial Regex Card();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = PrivateKey().Replace(text, "[redacted key]");
        s = UrlCredentials().Replace(s, m => $"{m.Groups[1].Value}[redacted]@");
        s = Cookie().Replace(s, m => $"{m.Groups[1].Value}[redacted]");
        s = AuthorizationHeader().Replace(s, m => $"{m.Groups[1].Value}[redacted]");
        s = Bearer().Replace(s, m => $"{m.Groups[1].Value} [redacted]");
        s = KeyValue().Replace(s, m => $"{m.Groups[1].Value}{m.Groups[2].Value}[redacted]");
        s = PrefixedKey().Replace(s, "[redacted key]");
        s = Jwt().Replace(s, "[redacted token]");
        s = CloudKey().Replace(s, "[redacted key]");
        s = Card().Replace(s, "[redacted card]");
        s = Email().Replace(s, "[redacted email]");
        s = PublicAddress().Replace(s, "[redacted ip]");
        s = Phone().Replace(s, "[redacted phone]");
        return s;
    }
}
