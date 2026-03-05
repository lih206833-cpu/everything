using FastSearch.Core.Query;

namespace FastSearch.Core.Tests;

public sealed class SearchTermParserTests
{
    [Fact]
    public void ParseTokens_ShouldSplitByWhitespace_AndRemoveSpecialChars()
    {
        var tokens = SearchTermParser.ParseTokens("  report   q1#2026  foo/bar  ");

        Assert.Equal(["report", "q12026", "foobar"], tokens);
    }

    [Fact]
    public void BuildFtsPrefixMatchExpression_ShouldBuildAndExpression()
    {
        var expression = SearchTermParser.BuildFtsPrefixMatchExpression(["invoice", "2026"]);

        Assert.Equal("\"invoice*\" AND \"2026*\"", expression);
    }
}
