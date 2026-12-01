using System.Text.RegularExpressions;

namespace MatryoshkaMind.Library;

/// <summary>
/// Best-effort scrubber applied to anything from the library before it reaches the model.
/// It's a safety net, not a guarantee — the exclusion list is the primary control.
/// </summary>
public static partial class SecretRedactor
{
    public const string Mask = "[redacted]";

    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = PrivateKeyBlock().Replace(text, "[redacted private key]");
        text = KeyValueSecret().Replace(text, m => m.Groups["k"].Value + m.Groups["sep"].Value + Mask);
        text = ConnStringPassword().Replace(text, m => m.Groups["k"].Value + Mask);
        text = KnownTokenShapes().Replace(text, Mask);
        text = UrlCredentials().Replace(text, m => m.Groups["scheme"].Value + Mask + "@");
        return text;
    }

    /// <summary>
    /// The same net for source code. There, "token = cancellationToken" is logic rather than a secret, so only quoted
    /// literals (and bare values in .env-style KEY=value lines) are masked. Line numbering is preserved.
    /// </summary>
    public static string RedactCode(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = PrivateKeyBlock().Replace(text, m => "[redacted private key]" + new string('\n', m.Value.Count(c => c == '\n')));
        text = QuotedSecret().Replace(text, m => m.Groups["k"].Value + Mask + m.Groups["q"].Value);
        text = EnvSecret().Replace(text, m => m.Groups["k"].Value + Mask);
        text = ConnStringInCode().Replace(text, m => m.Groups["k"].Value + Mask);
        text = KnownTokenShapes().Replace(text, Mask);
        text = UrlCredentials().Replace(text, m => m.Groups["scheme"].Value + Mask + "@");
        return text;
    }

    // apiKey = "abc" / "DbPassword": "x" / client_secret='y' / password="z" (XML attribute)
    [GeneratedRegex(@"(?<k>(?:password|passwd|passphrase|pwd|secret|api[_-]?key|access[_-]?key|account[_-]?key|private[_-]?key|token)[""']?[ \t]*(?::|=(?!=))[ \t]*@?(?<q>[""']))[^""'\r\n]{4,}\k<q>", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedSecret();

    // DB_PASSWORD=hunter2 (a whole line: an upper-case name and no spaces around the equals sign)
    [GeneratedRegex(@"(?<k>^[ \t]*(?:export[ \t]+)?[A-Z0-9_]*(?:PASSWORD|PASSWD|PWD|SECRET|API_?KEY|ACCESS_?KEY|TOKEN)=)[^\s""'$][^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex EnvSecret();

    // "Server=x;Password=hunter2;…" and "…;AccountKey=abc"
    [GeneratedRegex(@"(?<k>[;""'][ ]*(?:Password|Pwd|AccountKey|SharedAccessKey)[ ]*=[ ]*)[^;""'\r\n]+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnStringInCode();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyBlock();

    // password: hunter2 / pwd = "x" / api_key: abc / client secret - xyz / token=...
    [GeneratedRegex(@"(?<k>\b(?:pass(?:word|wd|phrase)?|pwd|secret|client[_ -]?secret|api[_ -]?key|access[_ -]?key|secret[_ -]?key|auth[_ -]?token|access[_ -]?token|bearer|token)\b)(?<sep>\s*(?:[:=]|\s-\s)\s*[""']?)(?<v>[^\s""',;]{3,})",
        RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"(?<k>\b(?:Password|Pwd)\s*=\s*)[^;""']+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnStringPassword();

    // AWS access keys, GitHub tokens, Slack tokens, Anthropic/OpenAI-style keys, JWTs
    [GeneratedRegex(@"\b(?:AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9]{30,}|xox[abprs]-[A-Za-z0-9-]{10,}|sk-(?:ant-)?[A-Za-z0-9_-]{20,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})")]
    private static partial Regex KnownTokenShapes();

    [GeneratedRegex(@"(?<scheme>\b[a-z][a-z0-9+.-]*://)[^/\s:@]+:[^/\s@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlCredentials();
}
