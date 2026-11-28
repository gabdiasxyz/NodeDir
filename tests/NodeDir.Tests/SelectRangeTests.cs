using NodeDir.Core;

namespace NodeDir.Tests;

public class SelectRangeTests
{
    [Theory]
    [InlineData(0, 2, new[] { 40, 10, 30 })]
    [InlineData(1, 2, new[] { 10, 30 })]
    [InlineData(2, 2, new[] { 30 })]
    public void SelectRange_IncludesBothEndpointsAndKeepsInputOrder(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30, 20];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Theory]
    [InlineData(1, 6, new[] { 10, 30 })]
    [InlineData(1, int.MaxValue, new[] { 10, 30 })]
    [InlineData(3, 6, new int[0])]
    public void SelectRange_SelectsOnlyIndicesThatExist(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRange_ReturnsEmptyForEmptyInput()
        => Assert.Empty(ListNodes.SelectRange(Array.Empty<int>(), 0, 2));

    [Theory]
    [InlineData(-1, 0, "start")]
    [InlineData(0, -1, "end")]
    [InlineData(2, 1, "end")]
    public void SelectRange_RejectsInvalidBounds(int start, int end, string parameter)
    {
        int[] input = [40, 10, 30];

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => ListNodes.SelectRange(input, start, end));
    }
}