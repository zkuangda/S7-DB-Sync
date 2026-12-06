using System;
using S7DbSync.Services;
using Xunit;

namespace S7DbSync.Tests;

public class DbExpressionParserTests
{
    [Fact]
    public void Parse_SingleDbNumber_ReturnsSingleItem()
    {
        var result = DbExpressionParser.Parse("100");
        Assert.Equal(new[] { 100 }, result);
    }

    [Fact]
    public void Parse_WithDbPrefixAndSpaces_ReturnsSingleItem()
    {
        var result = DbExpressionParser.Parse("  DB105 ");
        Assert.Equal(new[] { 105 }, result);
    }

    [Fact]
    public void Parse_CommaSeparatedAndChineseComma_DeduplicatesAndSorts()
    {
        var result = DbExpressionParser.Parse("105, 100，101, 100");
        Assert.Equal(new[] { 100, 101, 105 }, result);
    }

    [Fact]
    public void Parse_RangeAndMixedExpression_ExpandsAndDeduplicates()
    {
        var result = DbExpressionParser.Parse("100-103, 102, DB105, 101-102");
        Assert.Equal(new[] { 100, 101, 102, 103, 105 }, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("65536")]
    [InlineData("105-100")]
    [InlineData("100-102-104")]
    [InlineData("DBabc")]
    [InlineData("1-1000")]
    public void Parse_InvalidExpressions_ThrowsException(string expr)
    {
        Assert.False(DbExpressionParser.TryParse(expr, out _, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
