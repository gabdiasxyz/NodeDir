using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using NodeDir.Desktop;
using Xunit;

namespace NodeDir.Desktop.Tests;

public sealed class DocumentationTests
{
    [Fact]
    public async Task HelpOpensOneReadOnlyLoopbackHostThatStopsWhenWindowCloses()
    {
        using var http = Client();
        Uri? address = null;
        await OnSta(() =>
        {
            var launches = new List<ProcessStartInfo>();
            var window = new MainWindow(new(), startupArguments: []);
            try
            {
                var action = DocumentationItem(window);
                window.DocumentationBrowserStart = launches.Add;
                action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(2, launches.Count);
                Assert.Equal(launches[0].FileName, launches[1].FileName);
                Assert.All(launches, item => Assert.True(item.UseShellExecute));
                address = new Uri(launches[0].FileName);
                Assert.Equal("http", address.Scheme);
                Assert.Equal("127.0.0.1", address.Host);
                Assert.False(address.IsDefaultPort);

                using var get = http.GetAsync(new Uri(address, "/theme.css")).GetAwaiter().GetResult();
                Assert.Equal(HttpStatusCode.OK, get.StatusCode);
                Assert.StartsWith("text/css", get.Content.Headers.ContentType!.ToString());
                using var head = http.Send(new(HttpMethod.Head, new Uri(address, "/theme.css")));
                Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
                Assert.Empty(head.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
                using var post = http.Send(new(HttpMethod.Post, new Uri(address, "/theme.css")));
                Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
                using var unknown = http.GetAsync(new Uri(address, "/private.json")).GetAwaiter().GetResult();
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
                using var outOfScope = http.GetAsync(new Uri(address, "/examples/..%2fNodeDir.Desktop.csproj")).GetAwaiter().GetResult();
                Assert.Equal(HttpStatusCode.NotFound, outOfScope.StatusCode);
                using var wrongHost = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "/theme.css"));
                wrongHost.Headers.Host = $"other.invalid:{address.Port}";
                using var rejected = http.Send(wrongHost);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            finally { window.Close(); }
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(address!));
    }

    [Fact]
    public Task CatalogServesPaletteArtworkAndOpenableBundledExamples() => OnSta(() =>
    {
        using var http = Client();
        var window = new MainWindow(new(), startupArguments: []);
        try
        {
            var address = Open(window);
            Assert.Contains("NodeDir Documentation", Get("/"));
            Assert.Equal(Get("/"), Get("/index.html"));
            using var logo = http.GetAsync(new Uri(address, "/nodedir.ico")).GetAwaiter().GetResult();
            logo.EnsureSuccessStatusCode();
            Assert.Equal("image/x-icon", logo.Content.Headers.ContentType?.MediaType);
            var officialIcon = Application.GetResourceStream(new Uri("pack://application:,,,/NodeDir.Desktop;component/Assets/NodeDir.ico"))!;
            using (officialIcon.Stream)
            using (var bytes = new System.IO.MemoryStream())
            {
                officialIcon.Stream.CopyTo(bytes);
                Assert.Equal(bytes.ToArray(), logo.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            }
            Assert.NotEmpty(Get("/app.js"));
            Assert.NotEmpty(Get("/styles.css"));
            using var guide = JsonDocument.Parse(Get("/nodes-guide.json"));
            using var manual = JsonDocument.Parse(Get("/manual.json"));
            using var typed = JsonDocument.Parse(Get("/examples/typed.ndir"));
            Assert.Equal("batch-count", typed.RootElement.GetProperty("graph").GetProperty("nodes")[0]
                .GetProperty("port").GetProperty("id").GetString());
            foreach (var article in manual.RootElement.GetProperty("cli").EnumerateArray())
            {
                var usesTyped = article.GetProperty("sections").GetRawText().Contains("typed.ndir", StringComparison.Ordinal);
                Assert.Equal(usesTyped, article.TryGetProperty("download", out var download));
                if (usesTyped) Assert.Equal("typed", download.GetString());
            }
            using var motion = http.GetAsync(new Uri(address, "/motion/add.gif")).GetAwaiter().GetResult();
            motion.EnsureSuccessStatusCode();
            Assert.Equal("image/gif", motion.Content.Headers.ContentType?.MediaType);
            Assert.True(motion.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().AsSpan().StartsWith("GIF8"u8));
            using var catalog = JsonDocument.Parse(Get("/catalog.json"));
            Assert.Matches(@"^\d+\.\d+\.\d+$", catalog.RootElement.GetProperty("version").GetString()!);
            Assert.Equal(App.ProductVersion, catalog.RootElement.GetProperty("version").GetString());
            var nodes = catalog.RootElement.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("id").GetString()!);
            var group = nodes[NodePaletteCatalog.ForEachGroup].GetProperty("components");
            Assert.Equal("FileGroups", ReadPort(group.GetProperty("in"), "inputs", "Items"));
            Assert.Equal("FileGroups", ReadPort(group.GetProperty("in"), "outputs", "Item"));
            Assert.Equal("Files", ReadPort(group.GetProperty("in"), "outputs", "Files"));
            Assert.Equal("FileGroups", ReadPort(group.GetProperty("out"), "outputs", "Result"));
            Assert.Equal("Files", ReadPort(nodes["for-each-in"], "outputs", "Item"));
            foreach (var name in new[] { "typed.ndir", "for-each-group.ndir" })
            {
                using var embedded = typeof(DocumentationHost).Assembly.GetManifestResourceStream("NodeDir.Documentation.Examples." + name)!;
                using var expected = new System.IO.MemoryStream();
                embedded.CopyTo(expected);
                Assert.Equal(expected.ToArray(), http.GetByteArrayAsync(new Uri(address, "/examples/" + name)).GetAwaiter().GetResult());
            }
            var guides = guide.RootElement.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value);
            var documentedIds = NodeRegistry.All.Select(node => node.Id).Append("subnet").Append(NodePaletteCatalog.ForEachGroup);
            Assert.Equal(documentedIds.Order(StringComparer.Ordinal), guides.Keys.Order(StringComparer.Ordinal));
            Assert.All(NodePaletteCatalog.Folders.SelectMany(folder => folder.Nodes).Where(node => !node.Id.StartsWith("template:", StringComparison.Ordinal)),
                node => Assert.Contains(node.Id, nodes.Keys));
            Assert.All(NodeRegistry.All, node => Assert.Contains(node.Id, nodes.Keys));
            Assert.DoesNotContain(nodes.Keys, id => id.StartsWith("template:", StringComparison.Ordinal));

            var add = nodes["add"];
            Assert.Equal("Logic", add.GetProperty("category").GetString());
            Assert.Contains(add.GetProperty("inputs").EnumerateArray(), port =>
                port.GetProperty("id").GetString() == "right" && port.GetProperty("type").GetString() == "Number");
            var icon = XDocument.Parse(Get(add.GetProperty("icon").GetString()!));
            var path = Assert.Single(icon.Root!.Elements());
            var drawing = Assert.IsType<GeometryDrawing>(Assert.IsType<DrawingImage>(window.FindResource("NodeIcon.add")).Drawing);
            var svgGeometry = Geometry.Parse(path.Attribute("d")!.Value);
            Assert.Equal(drawing.Geometry.Bounds, svgGeometry.Bounds);

            var node = ReadExample(add);
            Assert.Contains(node.GetProperty("graph").GetProperty("nodes").EnumerateArray(), item => item.GetProperty("kind").GetString() == "add");
            var groups = ReadExample(nodes[NodePaletteCatalog.ForEachGroup]);
            Assert.Contains(groups.GetProperty("graph").GetProperty("nodes").EnumerateArray(), item =>
                item.GetProperty("kind").GetString() == "for-each-in" &&
                item.GetProperty("parameters").GetProperty("type").GetString() == "File Groups");
            using var excluded = http.GetAsync(new Uri(address, "/examples/template%3Acombine-pdf.ndir")).GetAwaiter().GetResult();
            Assert.Equal(HttpStatusCode.NotFound, excluded.StatusCode);
            foreach (var entry in nodes.Values)
            {
                var document = ReadExample(entry);
                var id = entry.GetProperty("id").GetString()!;
                if (guides.TryGetValue(id, out var article))
                {
                    Assert.NotEmpty(article.GetProperty("input").EnumerateArray());
                    Assert.NotEmpty(article.GetProperty("output").EnumerateArray());
                    var steps = article.GetProperty("walkthrough");
                    Assert.Equal(SavedNodeCount(document.GetProperty("graph")), steps.GetArrayLength());
                    Assert.All(steps.EnumerateArray(), step =>
                    {
                        Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("node").GetString()));
                        Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("text").GetString()));
                    });
                }
                using var svg = http.Send(new(HttpMethod.Head, new Uri(address, entry.GetProperty("icon").GetString()!)));
                Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType?.MediaType);
            }

            string Get(string path) => http.GetStringAsync(new Uri(address, path)).GetAwaiter().GetResult();
            static string? ReadPort(JsonElement node, string direction, string label) => node.GetProperty(direction).EnumerateArray()
                .Single(port => port.GetProperty("label").GetString() == label).GetProperty("type").GetString();
            static int SavedNodeCount(JsonElement graph) => graph.GetProperty("nodes").EnumerateArray()
                .Sum(node => 1 + (node.TryGetProperty("network", out var network) ? SavedNodeCount(network) : 0));
            JsonElement ReadExample(JsonElement entry)
            {
                var url = entry.GetProperty("example").GetProperty("url").GetString()!;
                using var response = http.GetAsync(new Uri(address, url)).GetAwaiter().GetResult();
                response.EnsureSuccessStatusCode();
                Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
                var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                NodeDir.Core.ProjectFile.ValidateDocument(json);
                using var document = JsonDocument.Parse(json);
                return document.RootElement.Clone();
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ReopeningDocsUsesTheActiveCustomSchemeIncludingAdjustedPortColors() => OnSta(() =>
    {
        using var http = Client();
        var window = new MainWindow(new(VisualScheme: VisualScheme.Presets.Single(preset => preset.Name == "Light").Scheme), startupArguments: []);
        try
        {
            var first = Open(window);
            var theme = new Uri(first, "/theme.css");
            var light = http.GetStringAsync(theme).GetAwaiter().GetResult();
            Assert.Contains("color-scheme: light;", light);
            VisualSchemeResources.Apply(window, VisualScheme.Dark with { Background = "#242D36", Text = "#FCECE4",
                ColorOverrides = new Dictionary<string, string> { [nameof(PortType.Number)] = "#333E40" } });
            Assert.Equal(first, Open(window));
            var custom = http.GetStringAsync(theme).GetAwaiter().GetResult();
            Assert.NotEqual(light, custom);
            Assert.Contains("color-scheme: dark;", custom);
            Assert.Contains($"--text: {Hex((SolidColorBrush)window.FindResource("UiText"))};", custom);
            var number = Hex(((PortBrushConverter.Palette)window.FindResource("PortColors")).Colors[PortType.Number]);
            Assert.Contains($"--port-number: {number};", custom);
            using var catalog = JsonDocument.Parse(http.GetStringAsync(new Uri(first, "/catalog.json")).GetAwaiter().GetResult());
            Assert.Equal(number, catalog.RootElement.GetProperty("theme").GetProperty("number").GetString());
        }
        finally { window.Close(); }

        static string Hex(SolidColorBrush brush) => $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
    });

    private static Uri Open(MainWindow window)
    {
        ProcessStartInfo? start = null;
        window.DocumentationBrowserStart = value => start = value;
        DocumentationItem(window).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.NotNull(start);
        return new Uri(start.FileName);
    }

    private static MenuItem DocumentationItem(MainWindow window) => Assert.Single(
        Assert.Single(Assert.IsType<Menu>(window.FindName("MainMenu")).Items.OfType<MenuItem>(), item => Equals(item.Header, "_Help"))
            .Items.OfType<MenuItem>(), item => Equals(item.Tag, "Documentation"));

    private static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };

    private static Task OnSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
