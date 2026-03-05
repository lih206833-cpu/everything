using System.Text;
using System.Text.RegularExpressions;

namespace FastSearch.Core.Query;

public static partial class SearchTermParser
{
    private static readonly Regex WhiteSpaceRegex = WhiteSpaceRegexFactory();

    public static IReadOnlyList<string> ParseTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var normalized = WhiteSpaceRegex.Replace(text.Trim(), " ");
        var split = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(split.Length);
        foreach (var token in split)
        {
            var cleaned = new string(token.Where(IsAllowedTokenChar).ToArray());
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                result.Add(cleaned);
            }
        }

        return result;
    }

    public static string BuildFtsPrefixMatchExpression(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" AND ");
            }

            sb.Append('"').Append(tokens[i]).Append('*').Append('"');
        }

        return sb.ToString();
    }

    private static bool IsAllowedTokenChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.';

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpaceRegexFactory();
}
