using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;

namespace NodeDir.Desktop;

internal sealed class DocumentationCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string JsonType = "application/json; charset=utf-8";
    private readonly (Node Entry, Icon Artwork)[] _entries;

    internal DocumentationCatalog(Window owner)
    {
        var style = (Style)owner.FindResource("CenteredNodeIcon");
        var examples = DocumentationExamples.Bundled.ById;
        var definitions = NodePaletteCatalog.Folders.SelectMany(folder => folder.Nodes
                .Where(node => !SubnetTemplate.IsPaletteEntry(node.Id)).Select(node => (node, category: folder.Name)))
            .Concat(NodeRegistry.All.Where(node => LoopScopes.IsBoundary(node.Id)).Select(node => (node, category: "Loops")));
        _entries = definitions.Select(item =>
        {
            var (node, category) = item;
            var (inputs, outputs, parameters) = Shape(node);
            return (new Node(node.Id, node.Name, node.Description, category, IconUrl(node.Id), inputs, outputs, parameters,
                examples.GetValueOrDefault(node.Id)?.Metadata,
                node.Id == NodePaletteCatalog.ForEachGroup ? GroupComponents() : null), Icon.Capture(style, node.Id));
        }).Append((new Node(GraphPorts.Subnet, "Subnet", "An editable graph with a promoted, typed interface.", "Subnet",
            IconUrl(GraphPorts.Subnet), [], [], [], examples[GraphPorts.Subnet].Metadata), Icon.Capture(style, GraphPorts.Subnet))).ToArray();
    }

    internal void AddRoutes(Dictionary<string, DocumentationHost.Asset> routes, DocumentationTheme theme)
    {
        routes.Add("/catalog.json", new(JsonType, JsonSerializer.SerializeToUtf8Bytes(
            new { Version = App.ProductVersion, Nodes = _entries.Select(entry => entry.Entry), Theme = theme.Colors }, Json)));
        foreach (var (entry, artwork) in _entries)
        {
            var asset = new DocumentationHost.Asset("image/svg+xml", artwork.Encode(theme.Colors["icon"]));
            routes.Add(entry.Icon, asset);
            routes.TryAdd($"/icon/{entry.Id}.svg", asset);
        }
        foreach (var (id, entry) in DocumentationExamples.Bundled.ById)
        {
            var asset = new DocumentationHost.Asset(JsonType, entry.Bytes, id.Replace(':', '_') + ".ndir");
            routes.Add(entry.Metadata.Url, asset);
            routes.TryAdd($"/examples/{id}.ndir", asset);
        }
    }

    private static string IconUrl(string id) => "/icon/" + Uri.EscapeDataString(id) + ".svg";

    private static Dictionary<string, Component> GroupComponents() => new(StringComparer.Ordinal)
    {
        ["in"] = DescribeComponent(ForEachInNode.Id),
        ["out"] = DescribeComponent(ForEachOutNode.Id)
    };

    private static Component DescribeComponent(string kind)
    {
        var (inputs, outputs, parameters) = Shape(NodeRegistry.Get(kind), fileGroups: true);
        return new(inputs, outputs, parameters);
    }

    private static (Port[] Inputs, Port[] Outputs, Parameter[] Parameters) Shape(NodeDefinition definition, bool fileGroups = false)
    {
        var id = definition.Id;
        var startsLoop = id is NodePaletteCatalog.ForEachFile or NodePaletteCatalog.ForEachGroup or NodePaletteCatalog.ForLoop;
        var saved = DefaultNode(startsLoop ? id == NodePaletteCatalog.ForLoop ? ForLoopInNode.Id : ForEachInNode.Id : id);
        var ending = startsLoop ? DefaultNode(id == NodePaletteCatalog.ForLoop ? ForLoopOutNode.Id : ForEachOutNode.Id) : saved;
        return (GraphPorts.Inputs(saved).Select(MapPort).ToArray(), GraphPorts.Outputs(ending).Select(MapPort).ToArray(),
            GraphPorts.Describe(saved).Parameters.Select(parameter => new Parameter(parameter.Id, parameter.Label,
                parameter.Type.ToString(), parameter.DefaultValue, !parameter.Optional, parameter.Connectable,
                parameter.Choices ?? [], parameter.Choices?.Select((_, index) => parameter.ChoiceValue(index)).ToArray() ?? [])).ToArray());

        SavedNode DefaultNode(string kind)
        {
            var defaults = NodeRegistry.Get(kind).Parameters.ToDictionary(parameter => parameter.Id, parameter => parameter.DefaultValue);
            if (fileGroups || id == NodePaletteCatalog.ForEachGroup)
                defaults[ForEachInNode.Type] = "File Groups";
            var boundary = kind is GraphPorts.Input or GraphPorts.Output ? new BoundaryPort(GraphPorts.Boundary, "Port", PortType.Files) : null;
            return new(kind, 0, 0, defaults, Port: boundary);
        }

        static Port MapPort(GraphPort port) => new(port.Id, port.Label, port.Type.ToString());
    }

    private sealed record Node(string Id, string Title, string Description, string Category, string Icon, Port[] Inputs,
        Port[] Outputs, Parameter[] Parameters, DocumentationExamples.Info? Example, Dictionary<string, Component>? Components = null);
    private sealed record Component(Port[] Inputs, Port[] Outputs, Parameter[] Parameters);
    private sealed record Port(string Id, string Label, string Type);
    private sealed record Parameter(string Id, string Label, string Type, string DefaultValue, bool Required, bool Connectable,
        IReadOnlyList<string> Choices, IReadOnlyList<string> ChoiceValues);

    private sealed record Icon(string ViewBox, string Path, string FillRule, bool Filled, double Stroke)
    {
        internal static Icon Capture(Style style, string id)
        {
            // Resolve the same style and Tag triggers as the Desktop palette, including template IDs.
            var image = new Image { Style = style, Tag = id };
            var drawing = (GeometryDrawing)((DrawingImage)image.Source).Drawing;
            var path = drawing.Geometry.ToString(CultureInfo.InvariantCulture);
            var nonzero = path.StartsWith("F1", StringComparison.Ordinal);
            if (path.StartsWith("F0", StringComparison.Ordinal) || nonzero) path = path[2..].TrimStart();
            var bounds = drawing.Bounds;
            return new(FormattableString.Invariant($"{bounds.X} {bounds.Y} {bounds.Width} {bounds.Height}"), path,
                nonzero ? "nonzero" : "evenodd", drawing.Brush is not null, drawing.Pen?.Thickness ?? 0);
        }

        internal byte[] Encode(string ink) => Encoding.UTF8.GetBytes(new XElement(XName.Get("svg", "http://www.w3.org/2000/svg"),
            new XAttribute("viewBox", ViewBox), new XElement(XName.Get("path", "http://www.w3.org/2000/svg"),
                new XAttribute("d", Path), new XAttribute("fill", Filled ? ink : "none"), new XAttribute("fill-rule", FillRule),
                new XAttribute("stroke", Stroke > 0 ? ink : "none"), new XAttribute("stroke-width", Stroke),
                new XAttribute("stroke-linecap", "round"), new XAttribute("stroke-linejoin", "round"))).ToString(SaveOptions.DisableFormatting));
    }
}
