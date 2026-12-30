using System.Text.RegularExpressions;

namespace Kestrel.Core.Text;

/// <summary>One part of a message: plain text, or a web link when Url is set.</summary>
public sealed record LinkSegment(string Text, string? Url);

/// <summary>Split message text into plain text and http/https links.</summary>
public static class TextLinks
{
    // Stop before the next link so "https://a.com,https://b.com" gives two links.
    private static readonly Regex LinkPattern = new(
        "https?://(?:(?!https?://)[^\\s<>\"])+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<LinkSegment> Split(string? text)
    {
        var result = new List<LinkSegment>();
        if (string.IsNullOrEmpty(text)) return result;

        var pos = 0;
        foreach (Match match in LinkPattern.Matches(text))
        {
            var start = match.Index;
            // Do not pull a link out of a word, for example "abchttps://example.com".
            if (start > 0 && IsWordChar(text[start - 1])) continue;
            var url = TrimTrailing(match.Value);
            if (!IsWebUrl(url)) continue;
            if (start > pos) AddPlain(result, text[pos..start]);
            result.Add(new LinkSegment(url, url));
            pos = start + url.Length;
        }
        if (pos < text.Length) AddPlain(result, text[pos..]);
        return result;
    }

    /// <summary>True for an absolute http or https address with a host name.</summary>
    public static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsWebUri(uri);

    public static bool IsWebUri(Uri? uri) =>
        uri is not null &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        uri.Host.Length > 0;

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static void AddPlain(List<LinkSegment> result, string text)
    {
        if (text.Length == 0) return;
        if (result.Count > 0 && result[^1].Url is null)
            result[^1] = new LinkSegment(result[^1].Text + text, null);
        else
            result.Add(new LinkSegment(text, null));
    }

    private static string TrimTrailing(string value)
    {
        var end = value.Length;
        while (end > 0)
        {
            var c = value[end - 1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '’' or '”' or '…')
            {
                end--;
                continue;
            }
            if (c == ')' && IsUnbalanced(value, end, '(', ')')) { end--; continue; }
            if (c == ']' && IsUnbalanced(value, end, '[', ']')) { end--; continue; }
            if (c == '}' && IsUnbalanced(value, end, '{', '}')) { end--; continue; }
            break;
        }
        return value[..end];
    }

    private static bool IsUnbalanced(string value, int end, char open, char close)
    {
        var opens = 0;
        var closes = 0;
        for (var i = 0; i < end; i++)
        {
            if (value[i] == open) opens++;
            else if (value[i] == close) closes++;
        }
        return closes > opens;
    }
}
