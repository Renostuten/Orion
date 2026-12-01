using System.Text.RegularExpressions;

namespace Orion.Infrastructure;

internal static partial class CodexDiagnosticText
{
    private const string Redacted = "[Redacted credential]";

    public static string Sanitize(string text)
    {
        text = TerminalEscape().Replace(text, "");
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = string.Concat(text.Where(c => c is '\n' or '\t' ||
            !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format));
        text = PrivateKey().Replace(text, Redacted);
        text = CredentialLine().Replace(text, Redacted);
        return Token().Replace(text, Redacted);
    }

    // A command or path that identifies credential material may produce bare values on another line.
    public static bool HideToolOutput(string target) =>
        CredentialLine().IsMatch(target) || Token().IsMatch(target) || PrivateKey().IsMatch(target) ||
        CredentialSource().IsMatch(target);

    public static string Bound(string text, int limit, bool keepEnd = false)
    {
        if (text.Length <= limit)
            return text;
        const string marker = "\n[Truncated]";
        var start = keepEnd ? (limit - marker.Length - 1) / 2 : limit - marker.Length;
        if (char.IsHighSurrogate(text[start - 1]))
            start--;
        if (!keepEnd)
            return text[..start] + marker;
        var end = text.Length - (limit - marker.Length - start - 1);
        if (char.IsLowSurrogate(text[end]))
            end++;
        return text[..start] + marker + "\n" + text[end..];
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))")]
    private static partial Regex TerminalEscape();

    [GeneratedRegex(@"-----BEGIN [^\n-]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\n-]*PRIVATE KEY-----|\z)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex PrivateKey();

    [GeneratedRegex("""(?im)^.*(?:\b[\w.-]*(?:api[_-]?key|access[_-]?key(?:[_-]?id)?|secret|pass(?:word|wd|phrase)|token|credential|authorization|cookie|private[_-]?key|dashboardkey|eventkey|toolkey)["']?[ \t]*[:=]|\b(?:bearer|basic)[ \t]+[a-z0-9+/_.=-]{8,}|--(?:api-key|password|token|secret|auth)\b|[a-z][a-z0-9+.-]*://[^ /@\s]+:[^ /@\s]+@).*$""",
        RegexOptions.NonBacktracking)]
    private static partial Regex CredentialLine();

    [GeneratedRegex(@"\b(?:sk-[a-zA-Z0-9_-]{8,}|gh[pousr]_[a-zA-Z0-9_]{8,}|github_pat_[a-zA-Z0-9_]{8,}|xox[baprs]-[a-zA-Z0-9-]{8,}|(?:AKIA|ASIA)[A-Z0-9]{16}|eyJ[a-zA-Z0-9_-]+\.[a-zA-Z0-9_-]+\.[a-zA-Z0-9_-]+)",
        RegexOptions.NonBacktracking)]
    private static partial Regex Token();

    [GeneratedRegex("""(?i)(?:\b(?:auth\.json|id_rsa|id_ed25519)\b|(?:^|[/\s'"])\.(?:env|npmrc|netrc|git-credentials)(?=$|[.\s'"/])|\bprintenv[ \t]+[^\r\n]*(?:key|token|secret|password))""")]
    private static partial Regex CredentialSource();
}
