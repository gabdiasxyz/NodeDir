using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class PromotedProjectFieldTests
{
    [Theory]
    [InlineData("String", "default")]
    [InlineData("Number", "1")]
    [InlineData("Boolean", "false")]
    public void LoadRejectsMissingPromotedValueEvenIfBoundaryMarksItOptional(string type, string defaultValue)
    {
        var folder = Directory.CreateTempSubdirectory("promoted-field-");
        try
        {
            var path = Path.Combine(folder.FullName, "promoted.ndir");
            File.WriteAllText(path, $$$"""
                {
                  "version": 4, "options": {}, "graph": {
                    "nodes": [{"kind": "subnet", "name": "Example", "parameters": {}, "network": {
                      "nodes": [{"kind": "input", "parameters": {}, "port": {
                        "id": "setting", "label": "Setting", "type": "{{{type}}}", "parameter": {
                          "id": "setting", "label": "Setting", "type": "{{{type}}}", "defaultValue": "{{{defaultValue}}}", "optional": true
                        }
                      }}], "links": []
                    }}], "links": []
                  }
                }
                """);
            var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
            Assert.Contains("invalid nodes or subnet ports", error.Message);
        }
        finally { folder.Delete(recursive: true); }
    }
}
