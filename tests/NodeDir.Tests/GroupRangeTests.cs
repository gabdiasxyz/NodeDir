using NodeDir.Core;

namespace NodeDir.Tests;

public class GroupRangeTests
{
    [Theory]
    [InlineData(0, 2, new[] { 40, 10, 30 })]
    [InlineData(1, 2, new[] { 10, 30 })]
    [InlineData(2, 2, new[] { 30 })]
    public void GroupRange_IncludesBothEndpointsAndKeepsInputOrder(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30, 20];

        Assert.Equal(expected, ListNodes.GroupRange(input, start, end));
    }

    [Theory]
    [InlineData(1, 6, new[] { 10, 30 })]
    [InlineData(1, int.MaxValue, new[] { 10, 30 })]
    [InlineData(3, 6, new int[0])]
    public void GroupRange_SelectsOnlyIndicesThatExist(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30];

        Assert.Equal(expected, ListNodes.GroupRange(input, start, end));
    }

    [Fact]
    public void GroupRange_ReturnsEmptyForEmptyInput()
        => Assert.Empty(ListNodes.GroupRange(Array.Empty<int>(), 0, 2));

    [Theory]
    [InlineData(-1, 0, "start")]
    [InlineData(0, -1, "end")]
    [InlineData(2, 1, "end")]
    public void GroupRange_RejectsInvalidBounds(int start, int end, string parameter)
    {
        int[] input = [40, 10, 30];

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => ListNodes.GroupRange(input, start, end));
    }
}