using System;
using System.Text.RegularExpressions;

namespace Folio.Security;

/// <summary>
/// Scrubs Windows absolute, UNC, and extended-length file paths from text before logging (Rules.md PRIV-01, PRIV-02).
/// </summary>
public static partial class PathRedactor
{
    public const string RedactedToken = "[REDACTED_PATH]";

    // Matches quoted Windows drive/UNC paths (including spaces inside quotes) first
    [GeneratedRegex(@"(['""])(?:\\\\\?\\(?:UNC\\[^'""<>|]+|[A-Za-z]:\\[^'""<>|]*)|\\\\[^'""<>|\s]+\\[^'""<>|]+|[A-Za-z]:\\[^'""<>|]+)\1", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedWindowsPathRegex();

    // Matches extended-length Win32 paths such as \\?\C:\... or \\?\UNC\server\share\...
    [GeneratedRegex(@"\\\\\?\\(?:UNC\\[^\s""'<>|]+|[A-Za-z]:\\[^\s""'<>|]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ExtendedWindowsPathRegex();

    // Matches UNC network paths such as \\server\share\...
    [GeneratedRegex(@"\\\\[^\s""'<>|\\]+\\[^\s""'<>|]*", RegexOptions.CultureInvariant)]
    private static partial Regex UncPathRegex();

    // Matches standard Windows absolute paths with backslashes or forward slashes
    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""'<>|]*", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePathRegex();

    public static string Scrub(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        string scrubbed = QuotedWindowsPathRegex().Replace(input, match =>
        {
            char quote = match.Groups[1].Value[0];
            return string.Concat(quote, RedactedToken, quote);
        });

        scrubbed = ExtendedWindowsPathRegex().Replace(scrubbed, RedactedToken);
        scrubbed = UncPathRegex().Replace(scrubbed, RedactedToken);
        scrubbed = DrivePathRegex().Replace(scrubbed, RedactedToken);

        return scrubbed;
    }
}
