using NodeDir.Core;

namespace NodeDir.Desktop.Tests;

public sealed class PropertyReferenceTests
{
    [Fact]
    public void NativeCatalogContainsNamedAndTypedDefinitionsBeyondTheCommonExamples()
    {
        var properties = WindowsPropertySort.GetPropertyCatalog();
        Assert.True(properties.Count > 100);
        Assert.Equal(properties.Count, properties.Select(property => property.CanonicalName).Distinct().Count());
        var size = Assert.Single(properties, property => property.CanonicalName == "System.Size");
        Assert.False(string.IsNullOrWhiteSpace(size.DisplayName));
        Assert.Equal("Number", size.SortType);
        Assert.Contains(properties, property => property.CanonicalName == "System.Image.HorizontalSize");
    }
}
