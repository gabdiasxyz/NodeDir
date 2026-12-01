using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class EditorTests
{
    [Fact]
    public Task StartupCanvasHasNoNodesOrConnections() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            window.UpdateLayout();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            Assert.Empty(graph.Nodes);
            Assert.Empty(graph.Links);
            Assert.Empty(editor.Items);
            Assert.Null(editor.SelectedItem);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ReadPropertyPreviewShowsBlueFileSuffixAndPlainAttributeRows() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-attribute-preview-");
        var window = new MainWindow();
        try
        {
            var file = Path.Combine(folder.CreateSubdirectory("input").FullName, "photo.png");
            File.WriteAllBytes(file, [1, 2, 3]);
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = "input";
            var reader = graph.Add("read-property");
            Assert.True(graph.Connect(source.Output, reader.Input));
            var project = Path.Combine(folder.FullName, "Attributes.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.IsType<NodifyEditor>(window.FindName("Editor")).SelectedItem = active.Nodes[1];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            var fileRow = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "photo.png");
            var presenter = new ContentPresenter { Content = fileRow, ContentTemplate = list.ItemTemplate };
            presenter.ApplyTemplate();
            var suffix = Assert.Single(VisualDescendants(presenter).OfType<TextBlock>(), text => text.Text == " ( Size = 3 )");
            var blue = Assert.IsType<SolidColorBrush>(suffix.Foreground).Color;
            Assert.True(blue.B > blue.G && blue.B > blue.R);
            var valueRow = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "Size = 3 (From: photo.png)");
            Assert.False(valueRow.IsPlanned || valueRow.IsRemoved);
            Assert.Equal("", valueRow.Prefix);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task FileGroupsPreviewUsesTheNormalTreeAndKeepsPlannedCopiesReadOnly() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-groups-preview-");
        var window = new MainWindow();
        try
        {
            var file = Path.Combine(folder.CreateSubdirectory("input").FullName, "photo.png");
            File.WriteAllBytes(file, [1, 2, 3]);
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "input";
            var reader = graph.Add("read-property");
            var copy = graph.Add("copy");
            copy.Value = "output";
            var planned = graph.Add("group");
            planned.Value = "Planned";
            var originals = graph.Add("group");
            originals.Value = "Originals";
            var merge = graph.Add("group-set-operations");
            Assert.True(graph.Connect(source.Output, reader.Input));
            Assert.True(graph.Connect(reader.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, planned.Input));
            Assert.True(graph.Connect(reader.Output, originals.Input));
            Assert.True(graph.Connect(planned.Output, merge.Input));
            Assert.True(graph.Connect(originals.Output, Assert.Single(merge.ExtraInputs)));

            var project = Path.Combine(folder.FullName, "Groups.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[5]));
            editor.SelectedItem = active.Nodes[5];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.ItemsSource is not null);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { "group: Planned", "output/", "└─ photo.png", "", "group: Originals", "input/", "└─ photo.png" },
                rows.Select(row => row.Text));

            var presenter = new ContentPresenter { Content = rows[2], ContentTemplate = list.ItemTemplate };
            Arrange(presenter);
            var text = VisualDescendants(presenter).OfType<TextBlock>().ToDictionary(block => block.Text);
            Assert.Equal(Color.FromRgb(120, 214, 155), Assert.IsType<SolidColorBrush>(text["photo.png"].Foreground).Color);
            Assert.Equal(Color.FromRgb(114, 175, 245), Assert.IsType<SolidColorBrush>(text[" ( Size = 3 )"].Foreground).Color);
            Assert.NotEqual(text["photo.png"].Foreground, text["└─ "].Foreground);
            Assert.False(rows[6].IsPlanned);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "output")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task FileGroupsRingsAreGreenBeforeWiringAndMatchBothWireTemplates() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var group = graph.Add("group");
            var select = graph.Add("select-group");
            var color = Color.FromRgb(120, 214, 155);
            Assert.Empty(graph.Links);
            var cardTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            foreach (var port in new[] { group.Output, select.Input })
            {
                var card = new ContentPresenter { Content = port.Node, ContentTemplate = cardTemplate };
                Arrange(card);
                var connector = Assert.Single(VisualDescendants(card).OfType<Connector>(), item => ReferenceEquals(item.DataContext, port));
                connector.ApplyTemplate();
                var ring = Assert.IsType<System.Windows.Shapes.Ellipse>(connector.Template.FindName("PART_Connector", connector));
                Assert.Equal(color, Assert.IsType<SolidColorBrush>(ring.Stroke).Color);
            }

            var pending = Assert.IsType<PendingConnection>(Assert.IsType<DataTemplate>(window.FindResource("PendingGraphLink")).LoadContent());
            pending.Source = group.Output;
            Assert.Equal(color, Assert.IsType<SolidColorBrush>(pending.Stroke).Color);
            Assert.True(graph.Connect(group.Output, select.Input));
            var link = new ContentPresenter { Content = Assert.Single(graph.Links), ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphLink")) };
            Arrange(link);
            var wire = Assert.IsType<Nodify.Connection>(VisualTreeHelper.GetChild(link, 0));
            Assert.Equal(color, Assert.IsType<SolidColorBrush>(wire.Stroke).Color);
            Assert.False(graph.Connect(group.Output, graph.Add("copy").Input));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ConvertTypeControlsUpdatePortsAndDropIncompatibleWires() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var convert = graph.Add("convert");
            var variable = graph.Add(NodeKind.Variable);
            Assert.True(graph.Connect(variable.Output, convert.ValuePort));
            var presenter = new ContentPresenter { Content = convert, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var input = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), box => System.Windows.Automation.AutomationProperties.GetName(box) == "INPUT TYPE");
            var output = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), box => System.Windows.Automation.AutomationProperties.GetName(box) == "OUTPUT TYPE");
            input.SelectedItem = "Boolean";
            output.SelectedItem = "Number";
            Arrange(presenter);
            Assert.Equal(PortType.Boolean, convert.ValuePort.Type);
            Assert.Equal(PortType.Number, convert.Output.Type);
            Assert.Empty(graph.Links);
            Assert.True(convert.ValuePort.IsEditable);
            Assert.Single(VisualDescendants(presenter).OfType<Connector>(), port => port.Visibility == Visibility.Visible && port.DataContext == convert.ValuePort);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("file-set-operations")]
    [InlineData("group-set-operations")]
    public Task SetOperationDropdownRetainsItsLocalChoiceWhileWired(string kind) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var node = graph.Add(kind);
            var field = Assert.Single(node.Fields);
            var presenter = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var combo = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "OPERATION");
            Assert.Equal(new[] { "Append", "Union", "Intersection", "A - B", "B - A" }, combo.Items.Cast<string>());
            Assert.Equal("Append", combo.SelectedItem);
            Assert.Equal(PortType.Number, field.Port.Type);

            combo.SetCurrentValue(ComboBox.SelectedIndexProperty, 4);
            Assert.Equal("4", node.CaptureNode().Parameters["operation"]);
            var number = graph.Add("add");
            Assert.True(graph.Connect(number.Output, field.Port));
            Assert.False(combo.IsEnabled);
            Assert.Equal("4", node.CaptureNode().Parameters["operation"]);
            Assert.True(graph.Disconnect(field.Port));
            Assert.True(combo.IsEnabled);
            Assert.Equal("B - A", combo.SelectedItem);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ReadPropertyAutoUpdatesWiresOnlyWhenTheEditLosesFocus() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var read = graph.Add("read-property");
            var add = graph.Add("add");
            var port = read.OutputPort("attribute")!;
            Assert.True(graph.Connect(port, add.ValuePort));
            var presenter = new ContentPresenter { Content = read, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var property = Assert.Single(VisualDescendants(presenter).OfType<NodeParameterTextBox>(), box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "WINDOWS PROPERTY");

            property.SetCurrentValue(TextBox.TextProperty, "System.");
            Assert.Equal("System.Size", read.Value);
            Assert.Equal(PortType.Number, port.Type);
            Assert.Single(graph.Links);

            property.SetCurrentValue(TextBox.TextProperty, "System.Image.HorizontalSize");
            property.RaiseEvent(new RoutedEventArgs(FocusManager.LostFocusEvent));
            Assert.Equal("System.Image.HorizontalSize", read.Value);
            Assert.Equal(PortType.Number, port.Type);
            Assert.Same(port, Assert.Single(graph.Links).From);

            property.SetCurrentValue(TextBox.TextProperty, "System.FileName");
            Assert.Single(graph.Links);
            property.RaiseEvent(new RoutedEventArgs(FocusManager.LostFocusEvent));
            Assert.Equal("System.FileName", read.Value);
            Assert.Equal(PortType.String, port.Type);
            Assert.Empty(graph.Links);

            var type = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "ATTRIBUTE TYPE");
            type.SelectedItem = "String";
            property.SetCurrentValue(TextBox.TextProperty, "System.Size");
            Assert.Equal("System.Size", read.Value);
            Assert.Equal(PortType.String, port.Type);
            type.SelectedItem = "Auto";
            Assert.Equal(PortType.Number, port.Type);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SubnetPreviewShowsFilesWhenAttributeIsTheFirstExport(bool attributeFails) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-subnet-outputs-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(folder.CreateSubdirectory("input").FullName, "sample.txt");
            File.WriteAllText(path, "sample");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = "input";
            var set = graph.Add("set-attribute");
            set.Fields.Single(f => f.Definition.Id == "attribute").Value = "Month";
            set.Fields.Single(f => f.Definition.Id == "type").Value = "Number";
            set.Value = "12";
            var read = graph.Add("read-attribute");
            read.Fields.Single(f => f.Definition.Id == "attribute").Value = "Month";
            read.Fields.Single(f => f.Definition.Id == "type").Value = attributeFails ? "String" : "Number";
            var consumer = graph.Add(attributeFails ? "concat" : "add");
            var scan = graph.Add(NodeKind.Scan);
            Assert.True(graph.Connect(source.Output, set.Input));
            Assert.True(graph.Connect(set.Output, read.Input));
            Assert.True(graph.Connect(read.OutputPort("attribute")!, consumer.ValuePort));
            Assert.True(graph.Connect(read.Output, scan.Input));
            var subnet = graph.Collapse([read]);
            Assert.Equal(new[] { attributeFails ? PortType.String : PortType.Number, PortType.Files }, subnet.Outputs.Select(p => p.Type));

            var project = Path.Combine(folder.FullName, "Outputs.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[2]));
            editor.SelectedItem = active.Nodes[2];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            PumpUntil(window.Dispatcher, () => status.Text != "Recalculating…" && !status.Text.Contains("Run Preview"));
            Assert.Equal(attributeFails ? "Some outputs unavailable" : "", status.Text);
            var rows = Assert.IsType<ListBox>(window.FindName("PreviewFiles")).Items.Cast<PreviewRow>().ToArray();
            Assert.Contains(rows, row => row.Name == "Files (1)");
            Assert.Equal(" ( Month = 12 )", Assert.Single(rows, row => row.Name == "sample.txt").Suffix);
            Assert.Contains(rows, row => attributeFails ? row.Name.Contains("is not String") : row.Name == "Month = 12 (From: sample.txt)");
            Assert.Equal("sample", File.ReadAllText(path));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task SplitPreviewShowsBothOutputsWithoutApplyingDownstreamCopies() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-split-");
        var window = new MainWindow();
        try
        {
            var source = folder.CreateSubdirectory("input").FullName;
            File.WriteAllText(Path.Combine(source, "image.PNG"), "image");
            File.WriteAllText(Path.Combine(source, "note.txt"), "note");
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "input";
            var split = graph.Add("split");
            split.Value = "Extension == .png";
            var merge = graph.Add("file-set-operations");
            var copy = graph.Add(NodeKind.Copy);
            copy.Value = "out";
            var read = graph.Add("read-property");
            read.Value = "System.FileExtension";
            read.Fields.Single(field => field.Definition.Id == "attribute").Value = "Extension";
            Assert.True(graph.Connect(goTo.Output, read.Input));
            Assert.True(graph.Connect(read.Output, split.Input));
            Assert.True(graph.Connect(split.Output, merge.Input));
            Assert.True(graph.Connect(Assert.Single(split.ExtraOutputs), Assert.Single(merge.ExtraInputs)));
            Assert.True(graph.Connect(merge.Output, copy.Input));
            var project = Path.Combine(folder.FullName, "Split.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = active.Nodes[1];
            var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var rows = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => rows.Items.Cast<PreviewRow>().Any(row => row.Name == "image.PNG"));
            Assert.Equal(new[] { "Matched (1)", "input/", "image.PNG", "Unmatched (1)", "input/", "note.txt" },
                rows.Items.Cast<PreviewRow>().Select(row => row.Name));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PreviewColorsRemovalRedAndMoveDestinationGreen(bool move) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-removal-preview-");
        var window = new MainWindow();
        try
        {
            var original = Path.Combine(folder.CreateSubdirectory("source").FullName, "photo.jpg");
            File.WriteAllText(original, "original");
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "source";
            var attribute = graph.Add("set-attribute");
            attribute.Fields.Single(field => field.Definition.Id == "attribute").Value = "Month";
            attribute.Fields.Single(field => field.Definition.Id == "type").Value = "Number";
            attribute.Value = "12";
            var effect = move ? graph.AddSaved(SubnetTemplate.Move(), default) : graph.Add("remove");
            if (move)
                effect.Fields.Single().Value = "out";
            Assert.True(graph.Connect(goTo.Output, attribute.Input));
            Assert.True(graph.Connect(attribute.Output, effect.Input));

            var project = Path.Combine(folder.FullName, "Removal.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.IsType<NodifyEditor>(window.FindName("Editor")).SelectedItem = active.Nodes[2];
            var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            PumpUntil(window.Dispatcher, () => status.Text.Contains("file", StringComparison.OrdinalIgnoreCase) &&
                !status.Text.Contains("Run Preview"));

            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var fileRows = list.Items.Cast<PreviewRow>().Where(row => row.Name == "photo.jpg").ToArray();
            Assert.All(fileRows, row => Assert.Equal(" ( Month = 12 )", row.Suffix));
            var rows = fileRows.Select(row => RenderRow(list, row)).ToArray();
            Assert.Equal(move ? 2 : 1, rows.Length);
            var removal = Assert.Single(rows, row => IsRed(ColorOf(row.Name)));
            Assert.False(IsRed(ColorOf(removal.Prefix)));
            if (move)
                Assert.Single(rows, row => ColorOf(row.Name) is var color && color.G > color.R && color.G > color.B);
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }

        static Color ColorOf(TextBlock text) => Assert.IsType<SolidColorBrush>(text.Foreground).Color;
        static bool IsRed(Color color) => color.R > color.G && color.R > color.B;
    });

    [Fact]
    public Task CopyPreviewsInGreenAndOnlyRunCreatesDownstreamFiles() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-copy-");
        var window = new MainWindow();
        try
        {
            var source = folder.CreateSubdirectory("source").FullName;
            var destination = Path.Combine(folder.FullName, "out");
            var original = Path.Combine(source, "photo.jpg");
            var copied = Path.Combine(destination, "photo.jpg");
            File.WriteAllText(original, "original");
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "source";
            var copy = graph.Add(NodeKind.Copy);
            copy.Value = "out";
            var scan = graph.Add(NodeKind.Scan);
            Assert.True(graph.Connect(goTo.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, scan.Input));
            var project = Path.Combine(folder.FullName, "Copy.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(destination, active.Nodes[1].Value);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = active.Nodes[2];
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var manual = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));

            Assert.False(toggle.IsChecked);
            Assert.Empty(list.Items);
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Count == 2);
            Assert.False(Directory.Exists(destination));
            Assert.Equal("out/", OutputRow(0).Name.Text);
            var preview = OutputRow(1);
            Assert.Equal("└─ ", preview.Prefix.Text);
            Assert.Equal("photo.jpg", preview.Name.Text);
            var green = Assert.IsType<SolidColorBrush>(preview.Name.Foreground).Color;
            Assert.True(green.G > green.R && green.G > green.B);
            Assert.NotEqual(green, Assert.IsType<SolidColorBrush>(preview.Prefix.Foreground).Color);

            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Count == 2);
            Assert.False(Directory.Exists(destination));

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && list.Items.Count == 2);
            Assert.Equal("original", File.ReadAllText(copied));
            Assert.Equal("original", File.ReadAllText(original));
            Assert.NotEqual(green, Assert.IsType<SolidColorBrush>(OutputRow(1).Name.Foreground).Color);

            File.WriteAllText(copied, "keep me");
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && list.Items.Count == 0);
            Assert.Equal("keep me", File.ReadAllText(copied));
            editor.SelectedItem = active.Nodes[1];
            Assert.Contains("already exists", Assert.IsType<TextBlock>(window.FindName("PreviewMessage")).Text);

            (TextBlock Prefix, TextBlock Name) OutputRow(int index) => RenderRow(list, list.Items[index]);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RunQueueAroundSortMakesPreviewAndRunChooseTheSameCollisionWinner(bool beforeSort) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-sort-");
        var window = new MainWindow();
        try
        {
            var slow = folder.CreateSubdirectory("slow");
            var fast = folder.CreateSubdirectory("fast");
            var slowFile = Path.Combine(slow.FullName, "a.txt");
            var fastFile = Path.Combine(fast.FullName, "a.txt");
            File.WriteAllText(slowFile, "saved first");
            File.WriteAllText(fastFile, "priority first");
            File.WriteAllText(Path.Combine(fast.FullName, "z.txt"), "second file");
            var output = Path.Combine(folder.FullName, "out");

            var graph = new WorkflowGraph();
            var slowCopy = graph.Add(NodeKind.Copy, new Point(10, 5));
            slowCopy.Value = "out";
            var slowSource = graph.Add(NodeKind.GoTo);
            slowSource.Value = "slow";
            var fastCopy = graph.Add(NodeKind.Copy, new Point(50, 300));
            fastCopy.Value = "out";
            var fastSource = graph.Add(NodeKind.GoTo);
            fastSource.Value = "fast";
            var sort = graph.Add(NodeKind.Sort);
            sort.Descending = true;
            var marker = graph.Add(NodeKind.RunQueue, new Point(400, 400));
            marker.Value = "-2";

            Assert.True(graph.Connect(slowSource.Output, slowCopy.Input));
            var (first, second) = beforeSort ? (marker, sort) : (sort, marker);
            Assert.True(graph.Connect(fastSource.Output, first.Input));
            Assert.True(graph.Connect(first.Output, second.Input));
            Assert.True(graph.Connect(second.Output, fastCopy.Input));

            var project = Path.Combine(folder.FullName, "Sort.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var manual = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            var rows = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            editor.SelectedItem = active.Nodes[0];
            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("already planned"));
            Assert.Empty(rows.Items);
            Assert.False(Directory.Exists(output));

            editor.SelectedItem = active.Nodes[2];
            Assert.Contains("2 planned", status.Text);
            Assert.Equal(new[] { "z.txt", "a.txt" }, rows.Items.Cast<object>().Skip(1).Select(row => RenderRow(rows, row).Name.Text));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && rows.Items.Count == 3);
            Assert.Equal("priority first", File.ReadAllText(Path.Combine(output, "a.txt")));
            Assert.Equal("saved first", File.ReadAllText(slowFile));
            Assert.Equal("priority first", File.ReadAllText(fastFile));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("wrong", "Queue Order must be a signed 32-bit integer")]
    [InlineData("2147483648", "Queue Order must be a signed 32-bit integer")]
    [InlineData("2", "Conflicting Queue Order values")]
    public Task RunQueueScheduleErrorsReachPreviewAndRunWithoutEffects(string secondOrder, string error) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-error-");
        var window = new MainWindow();
        try
        {
            var source = folder.CreateSubdirectory("source");
            File.WriteAllText(Path.Combine(source.FullName, "file.txt"), "source");
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "source";
            var independent = graph.Add(NodeKind.Copy);
            independent.Value = "independent";
            var copy = graph.Add(NodeKind.Copy);
            copy.Value = "out";
            var first = graph.Add("run-queue");
            first.Value = "1";
            var second = graph.Add("run-queue");
            second.Value = secondOrder;
            Assert.True(graph.Connect(goTo.Output, independent.Input));
            Assert.True(graph.Connect(goTo.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, first.Input));
            Assert.True(graph.Connect(first.Output, second.Input));
            var project = Path.Combine(folder.FullName, "Queue.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);

            var manual = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Length > 0);
            Assert.Contains(error, message.Text);

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && message.Text.Length > 0);
            Assert.Contains(error, message.Text);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "independent")));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task WindowBindsNodifyCommandsToTheWorkflowGraph() => RunOnSta(VerifyEditor);

    [Fact]
    public Task MoveCardDoubleClickOpensEditableCanvasWithTypedPortsAndReturn() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var root = Assert.IsType<WorkflowGraph>(window.DataContext);
            var move = root.AddSaved(SubnetTemplate.Move(), default);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(move));
            var destination = Assert.Single(VisualDescendants(container).OfType<TextBlock>(), label => label.Name == "ParameterLabel");
            Assert.Equal("DESTINATION FOLDER", destination.Text);
            Assert.False(OpenParameterMenu(destination).IsOpen);
            Assert.Null(Assert.Single(VisualDescendants(container).OfType<Grid>(), row => row.Name == "ParameterRow").ContextMenu);
            Assert.Contains(VisualDescendants(container).OfType<Connector>(), c => c.DataContext == move.Output && c.IsVisible);
            Assert.Contains(VisualDescendants(container).OfType<Connector>(), c => c.DataContext == move.Fields[0].Port && c.IsVisible);
            container.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            Assert.Same(move.Network, window.DataContext);
            window.UpdateLayout();
            var child = Assert.IsType<WorkflowGraph>(window.DataContext);
            var copy = child.Nodes.Single(n => n.Definition.Id == NodeKind.Copy);
            var copyCard = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(copy));
            var connected = Assert.Single(VisualDescendants(copyCard).OfType<TextBlock>(), label => label.Name == "ParameterLabel");
            Assert.False(OpenParameterMenu(connected).IsOpen);
            var sort = child.Add(NodeKind.Sort, new Point(500, 200));
            window.UpdateLayout();
            var sortCard = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(sort));
            var labels = VisualDescendants(sortCard).OfType<TextBlock>()
                .Where(label => label.IsVisible && (label.Text is "WINDOWS PROPERTY" or "DESCENDING")).ToArray();
            Assert.Equal(2, labels.Length);
            foreach (var label in labels)
            {
                var menu = OpenParameterMenu(label);
                Assert.True(menu.IsOpen);
                Assert.Equal("Promote Parameter", Assert.IsType<MenuItem>(menu.Items[0]).Header);
                menu.IsOpen = false;
            }
            var back = Assert.IsType<Button>(window.FindName("SubnetBackButton"));
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(root, window.DataContext);
        }
        finally { window.Close(); }

        static ContextMenu OpenParameterMenu(TextBlock label)
        {
            label.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Right) { RoutedEvent = UIElement.MouseRightButtonUpEvent });
            return Assert.IsType<ContextMenu>(label.ContextMenu);
        }
    });

    [Fact]
    public Task CanvasControlsKeepManualPreviewSeparateFromAutomaticPreview() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-controls-");
        var window = new MainWindow();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "photo.jpg"), "photo");
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add(NodeKind.GoTo);
            source.Value = folder.FullName;
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            var canvas = Assert.IsType<Grid>(editor.Parent);
            canvas.Measure(new Size(800, 500));
            canvas.Arrange(new Rect(0, 0, 800, 500));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(source));
            editor.SelectedItem = source;
            Assert.InRange(run.TranslatePoint(new Point(run.ActualWidth, 0), canvas).X, 776, 799);
            Assert.InRange(run.TranslatePoint(new Point(), canvas).Y, 1, 24);
            Assert.True(toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), canvas).X < run.TranslatePoint(new Point(), canvas).X);
            Assert.InRange(run.ActualWidth, 80, 90);
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var play = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("RunPlayIcon"));
            Assert.Equal(FontWeights.Bold, label.FontWeight);
            Assert.True(play.ActualWidth > 0 && play.TranslatePoint(new Point(play.ActualWidth, 0), canvas).X < label.TranslatePoint(new Point(), canvas).X);
            Assert.Equal("Toggle Auto Preview", toggle.ToolTip);
            var chrome = Assert.IsType<Border>(toggle.Template.FindName("PreviewChrome", toggle));
            var slash = Assert.IsType<System.Windows.Shapes.Path>(toggle.Template.FindName("PreviewSlash", toggle));

            Assert.True(toggle.IsChecked);
            var on = Assert.IsType<SolidColorBrush>(chrome.BorderBrush).Color;
            Assert.True(on.G > on.R && on.G > on.B);
            Assert.Equal(Visibility.Collapsed, slash.Visibility);
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var off = Assert.IsType<SolidColorBrush>(chrome.BorderBrush).Color;
            Assert.True(off.R > off.G && off.R > off.B);
            Assert.Equal(Visibility.Visible, slash.Visibility);
            Assert.Contains("Run Preview", status.Text);
            Assert.Empty(list.Items);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && list.Items.Count > 0);
            Assert.False(toggle.IsChecked);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task InspectingTheSameOutputKeepsItsListSelection() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-preview-");
        var window = new MainWindow();
        try
        {
            var file = Path.Combine(folder.FullName, "photo.jpg");
            File.WriteAllText(file, "photo");
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add(NodeKind.GoTo);
            source.Value = folder.FullName;
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = source;
            var run = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            Assert.Equal(new[] { folder.Name + "/", "└─ photo.jpg" }, list.Items.Cast<PreviewRow>().Select(row => row.Text));
            var selected = list.Items[1];
            var before = list.ItemsSource;
            list.SelectedItem = selected;

            editor.RaiseEvent(new SelectionChangedEventArgs(Selector.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));

            Assert.Same(before, list.ItemsSource);
            Assert.Same(selected, list.SelectedItem);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task ProjectTabsKeepSeparateGraphsAndUndoPasteOnlyInTheActiveTab() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var initial = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(initial);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 4);
            editor.SelectedItem = initial.Nodes[1];
            Assert.Same(initial.Nodes[1], editor.SelectedItem);
            Click("Copy");
            Click("New");
            var second = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.NotSame(initial, second);
            Assert.Empty(second.Nodes);
            Assert.Equal(2, tabs.Items.Count);
            Click("Paste");
            Assert.Equal(NodeKind.Scan, Assert.Single(second.Nodes).Definition.Id);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 1);
            editor.SelectedItem = second.Nodes[0];
            Click("Undo");
            Assert.Empty(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            tabs.SelectedIndex = 0;
            Assert.Same(initial, window.DataContext);
            Assert.Equal(4, initial.Nodes.Count);
            tabs.SelectedIndex = 1;
            Click("Redo");
            Assert.Equal(NodeKind.Scan, Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Definition.Id);
            tabs.SelectedIndex = 0;
            Click("Paste");
            Assert.Equal(5, initial.Nodes.Count);

            void Click(string id)
            {
                var item = menu.Items.OfType<MenuItem>().SelectMany(section => section.Items.OfType<MenuItem>())
                    .Single(item => Equals(item.Tag, id));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UndoAndRedoCancelPendingAutomaticPreviewWithoutQueuingAnother() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add("add");
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(node);
            var timer = Assert.IsType<DispatcherTimer>(typeof(MainWindow).GetField("_refresh",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window));
            ClickAction(window, "Copy");
            ClickAction(window, "Paste");
            Assert.True(timer.IsEnabled);
            ClickAction(window, "Undo");
            Assert.False(timer.IsEnabled);
            ClickAction(window, "Redo");
            Assert.False(timer.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CutRemainsAKeyboardActionAndCanBeUndoneOrPasted() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add("add");
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(node);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var shortcuts = Assert.IsType<(string Id, string Name, Key Key, ModifierKeys Modifiers)[]>(
                typeof(MainWindow).GetField("Actions", flags)!.GetValue(null));
            var cut = Assert.Single(shortcuts, entry => entry.Id == "Cut");
            Assert.Equal((Key.X, ModifierKeys.Control), (cut.Key, cut.Modifiers));

            // Dispatch the same action as the graph hotkey without changing machine keyboard state.
            typeof(MainWindow).GetMethod("ExecuteAction", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!.Invoke(window, [cut.Id]);
            Assert.Empty(graph.Nodes);
            ClickAction(window, "Undo");
            Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            ClickAction(window, "Paste");
            Assert.Equal(2, Assert.IsType<WorkflowGraph>(window.DataContext).Nodes.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UndoAndRedoKeepOnlyFiveStepsByDefaultAndBranchOnANewEdit() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var node = Current().Add(NodeKind.Scan);
            editor.SelectedItems!.Add(node);
            ClickAction(window, "Copy");
            var edit = Assert.IsType<MenuItem>(Assert.IsType<Menu>(window.FindName("MainMenu")).Items[1]);
            Assert.Equal(new[] { "Copy", "Paste", "Undo", "Redo", "Collapse", "Fit", "Preferences", "Hotkeys" },
                edit.Items.OfType<MenuItem>().Select(item => item.Tag));
            Assert.Equal("Ctrl+Z", ActionItem(window, "Undo").InputGestureText);
            Assert.Equal("Ctrl+Alt+Z", ActionItem(window, "Redo").InputGestureText);

            for (var i = 0; i < 6; i++)
                ClickAction(window, "Paste");
            Assert.Equal(7, Current().Nodes.Count);
            for (var count = 6; count >= 2; count--)
            {
                ClickAction(window, "Undo");
                Assert.Equal(count, Current().Nodes.Count);
            }
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            for (var count = 3; count <= 7; count++)
            {
                ClickAction(window, "Redo");
                Assert.Equal(count, Current().Nodes.Count);
            }
            Assert.False(ActionItem(window, "Redo").IsEnabled);
            ClickAction(window, "Undo");
            ClickAction(window, "Paste");
            Assert.False(ActionItem(window, "Redo").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NodifyMultiNodeDragIsOneHistoryStepAndCancelDoesNotRecord() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var first = Current().Add(NodeKind.Scan, new Point(120, 120));
            var second = Current().Add(NodeKind.Sort, new Point(360, 120));
            var before = Current().Nodes.Select(node => node.Location).ToArray();
            _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            Arrange(editor);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var containers = new[] { first, second }.Select(node =>
                Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node))).ToArray();
            editor.BeginDragging(containers);
            editor.UpdateDragging(new Vector(60, 40));
            editor.CancelDragging();
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            editor.BeginDragging(containers);
            editor.UpdateDragging(new Vector(60, 40));
            editor.UpdateDragging(new Vector(30, 20));
            editor.EndDragging();
            var after = Current().Nodes.Select(node => node.Location).ToArray();
            Assert.NotEqual(before, after);
            Assert.Equal(after[0] - before[0], after[1] - before[1]);
            ClickAction(window, "Undo");
            Assert.Equal(before, Current().Nodes.Select(node => node.Location));
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            ClickAction(window, "Redo");
            Assert.Equal(after, Current().Nodes.Select(node => node.Location));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UndoRestoresATypeChangeAndItsPrunedWireWithoutValidatingOtherDrafts() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            var draft = Current().Add(NodeKind.RunQueue);
            draft.Value = "-";
            var varNode = Current().Add(NodeKind.Variable);
            var target = Current().Add(NodeKind.Scan);
            Assert.True(Current().Connect(varNode.Output, target.ValuePort));
            var presenter = new ContentPresenter { Content = varNode,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var combo = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), item => item.Items.Contains(PortType.Number));
            combo.SelectedItem = PortType.Number;
            Assert.Equal(PortType.Number, varNode.Output.Type);
            Assert.Empty(Current().Links);
            ClickAction(window, "Undo");
            Assert.Equal("-", Current().Nodes[0].Value);
            Assert.Equal(PortType.String, Current().Nodes[1].Output.Type);
            var wire = Assert.Single(Current().Links);
            Assert.Same(Current().Nodes[1].Output, wire.From);
            Assert.Same(Current().Nodes[2].ValuePort, wire.To);
            ClickAction(window, "Redo");
            Assert.Equal(PortType.Number, Current().Nodes[1].Output.Type);
            Assert.Empty(Current().Links);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TypingInOneFocusedFieldIsOneUndoStepEvenAcrossASave() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-text-history-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(folder.FullName, "Focused.ndir");
            var graph = new WorkflowGraph();
            graph.Add(NodeKind.Variable, new Point(120, 120)).Value = "start";
            ProjectFile.Save(path, graph, new(AutomaticPreview: false, FitOnOpen: false));
            window.OpenProject(path);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var node = Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            window.Show();
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            var text = Assert.Single(VisualDescendants(container).OfType<NodeParameterTextBox>(), field => field.IsVisible);
            text.Focus();
            Assert.True(text.IsKeyboardFocused);
            text.SetCurrentValue(TextBox.TextProperty, "first");
            text.SetCurrentValue(TextBox.TextProperty, "first saved");
            ClickAction(window, "Save");
            Assert.Equal("first saved", Assert.Single(ProjectFile.Load(path).Graph.Nodes).Value);
            text.SetCurrentValue(TextBox.TextProperty, "final");
            Assert.EndsWith(" *", Assert.IsType<ListBoxItem>(tabs.ItemContainerGenerator.ContainerFromItem(tabs.SelectedItem))
                .GetValue(System.Windows.Automation.AutomationProperties.NameProperty) as string);
            editor.Focus();
            ClickAction(window, "Undo");
            Assert.Equal("start", Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Value);
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            ClickAction(window, "Redo");
            Assert.Equal("final", Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Value);
        }
        finally
        {
            if (window.IsLoaded)
                ClickAction(window, "Save");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task UndoDepthPreferenceCanDisableAndClearHistoryInEveryTab() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            editor.SelectedItems!.Add(graph.Add(NodeKind.Scan));
            ClickAction(window, "Copy");
            ClickAction(window, "Paste");
            ClickAction(window, "New");
            ClickAction(window, "Paste");
            Assert.True(ActionItem(window, "Undo").IsEnabled);

            _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            Exception? failure = null;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().Single(owned => owned.Title == "Project Preferences");
                try
                {
                    var field = Assert.Single(VisualDescendants(dialog).OfType<Label>(), label => Equals(label.Content, "_Undo Depth"));
                    var depth = Assert.IsType<TextBox>(field.Target);
                    Assert.Equal("5", depth.Text);
                    var apply = Assert.Single(VisualDescendants(dialog).OfType<Button>(), button => button.IsDefault);
                    depth.Text = "-1";
                    apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(dialog.IsVisible);
                    depth.Text = "0";
                    apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception error) { failure = error; dialog.Close(); }
            });
            ClickAction(window, "Preferences");
            Assert.Null(failure);
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            tabs.SelectedIndex = 0;
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            ClickAction(window, "Paste");
            Assert.Equal(3, graph.Nodes.Count);
            Assert.False(ActionItem(window, "Undo").IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UndoOfPromotedParameterKeepsTheSubnetViewAndRestoresBothGraphs() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var root = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var move = root.AddSaved(SubnetTemplate.Move(), default);
            var child = Assert.IsType<WorkflowGraph>(move.Network);
            var sort = child.Add(NodeKind.Sort, new Point(500, 200));
            window.Show();
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(move));
            container.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            Assert.Same(child, window.DataContext);
            window.UpdateLayout();
            var sortCard = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(sort));
            var label = Assert.Single(VisualDescendants(sortCard).OfType<TextBlock>(), text => text.Text == "WINDOWS PROPERTY");
            label.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                { RoutedEvent = UIElement.MouseRightButtonUpEvent });
            var menu = Assert.IsType<ContextMenu>(label.ContextMenu);
            Assert.True(menu.IsOpen);
            Assert.IsType<MenuItem>(menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            Assert.False(sort.ValuePort.IsEditable);
            Assert.Equal(2, move.Fields.Count);
            ClickAction(window, "Undo");
            var restoredChild = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.NotSame(child, restoredChild);
            Assert.True(Assert.Single(restoredChild.Nodes, node => node.Definition.Id == NodeKind.Sort).ValuePort.IsEditable);
            ClickAction(window, "Redo");
            var redoneChild = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.False(Assert.Single(redoneChild.Nodes, node => node.Definition.Id == NodeKind.Sort).ValuePort.IsEditable);
            Assert.IsType<Button>(window.FindName("SubnetBackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var restoredRoot = Assert.IsType<WorkflowGraph>(window.DataContext);
            var restoredMove = Assert.Single(restoredRoot.Nodes);
            Assert.Same(redoneChild, restoredMove.Network);
            Assert.Equal(2, restoredMove.Fields.Count);
        }
        finally
        {
            if (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    private static MenuItem ActionItem(MainWindow window, string tag) => Assert.IsType<Menu>(window.FindName("MainMenu"))
        .Items.OfType<MenuItem>().SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => Equals(item.Tag, tag));

    private static void ClickAction(MainWindow window, string tag) => ActionItem(window, tag)
        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [Fact]
    public Task OpeningAnAutosavingProjectWaitsForExplicitPreviewAndPersistsConnectionEdits() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-autosave-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(folder.FullName, "Auto.ndir");
            var picture = Path.Combine(folder.FullName, "picture.jpg");
            File.WriteAllText(picture, "photo");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = folder.FullName;
            var scan = graph.Add(NodeKind.Scan);
            graph.Connect(source.Output, scan.Input);
            ProjectFile.Save(path, graph, new(true, true));
            window.OpenProject(path);
            window.OpenProject(path);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            Assert.Equal(2, tabs.Items.Count);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var current = Assert.IsType<WorkflowGraph>(window.DataContext);
            editor.SelectedItem = current.Nodes[1];
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            PumpUntil(window.Dispatcher, () => status.Text != "Select a node.");
            Assert.Contains("Run Preview", status.Text);
            Assert.Empty(list.Items);
            var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Text == "└─ picture.jpg"));
            editor.DisconnectConnectorCommand!.Execute(current.Nodes[1].Input);
            PumpUntil(window.Dispatcher, () => ProjectFile.Load(path).Graph.Links.Count == 0);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task CloseButtonClosesItsOwnTabWithoutSwitchingAwayFromTheActiveProject() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var initial = tabs.SelectedItem;
            var newProject = ((MenuItem)menu.Items[0]).Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "New"));
            newProject.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var active = tabs.SelectedItem;
            var graph = window.DataContext;
            var tab = new ListBoxItem { Style = tabs.ItemContainerStyle, DataContext = initial };
            Assert.True(tab.ApplyTemplate());
            var button = Assert.IsType<Button>(tab.Template.FindName("CloseTabButton", tab));
            button.Measure(new Size(30, 22));
            button.Arrange(new Rect(0, 0, 30, 22));
            var plate = Assert.IsType<Border>(button.Template.FindName("ClosePlate", button));
            var glyph = Assert.IsType<System.Windows.Shapes.Path>(button.Template.FindName("CloseGlyph", button));
            var center = glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), plate);
            Assert.Equal(plate.ActualWidth / 2, center.X, 2);
            Assert.Equal(plate.ActualHeight / 2, center.Y, 2);

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Same(active, Assert.Single(tabs.Items.Cast<object>()));
            Assert.Same(active, tabs.SelectedItem);
            Assert.Same(graph, window.DataContext);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CompactMenuRendersAllFourLabelsInTheDarkTheme() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml")
            });
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            menu.Measure(new Size(400, 50));
            menu.Arrange(new Rect(0, 0, 400, menu.DesiredSize.Height));
            menu.UpdateLayout();
            Assert.InRange(menu.ActualHeight, 22, 28);
            var pixels = new RenderTargetBitmap(400, 28, 96, 96, PixelFormats.Pbgra32);
            pixels.Render(menu);
            foreach (var header in menu.Items.OfType<MenuItem>())
            {
                var x = (int)Math.Ceiling(header.TranslatePoint(new Point(), menu).X);
                var width = (int)header.ActualWidth - 1;
                Assert.True(width > 5, $"No space for {header.Header}.");
                var region = new byte[width * 28 * 4];
                pixels.CopyPixels(new Int32Rect(x, 0, width, 28), region, width * 4, 0);
                Assert.True(region.Where((_, index) => index % 4 == 0).Count(value => value > 120) > 10,
                    $"No visible text for {header.Header}.");
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PaletteSearchAddsAVariableToTheActiveCanvas() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenNodePalette(new Point(80, 100));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            search.Measure(new Size(234, 30));
            search.Arrange(new Rect(0, 0, 234, 30));
            var input = Assert.IsType<ScrollViewer>(search.Template.FindName("PART_ContentHost", search));
            var hint = Assert.IsType<TextBlock>(search.Template.FindName("SearchHint", search));
            Assert.Equal(0, search.CaretIndex);
            var caret = search.GetRectFromCharacterIndex(0);
            Assert.False(caret.IsEmpty);
            Assert.InRange(caret.X - input.TranslatePoint(new Point(), search).X, 0, 3);
            Assert.Equal(Visibility.Visible, hint.Visibility);
            var hintOrigin = hint.TranslatePoint(new Point(), search);
            Assert.InRange(hintOrigin.X - input.TranslatePoint(new Point(), search).X, 0, 3);
            Assert.Equal(search.ActualHeight / 2, hintOrigin.Y + hint.ActualHeight / 2, 1);
            search.Text = "vArI";
            Assert.Equal(Visibility.Collapsed, hint.Visibility);
            var definition = Assert.IsType<NodeDefinition>(Assert.Single(matches.Items.Cast<object>()));
            Assert.Equal(NodeKind.Variable, definition.Id);
            var button = Assert.IsType<Button>(matches.ItemTemplate.LoadContent());
            button.DataContext = definition;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new Point(80, 100), graph.Nodes.Last().Location);
            Assert.Equal(NodeKind.Variable, graph.Nodes.Last().Definition.Id);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PaletteInsertsHasFilesAsAnEditableSubnet() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = "has files";
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var definition = Assert.Single(matches.Items.Cast<NodeDefinition>(), entry => entry.Name == "Has Files");
            var button = Assert.IsType<Button>(matches.ItemTemplate.LoadContent());
            button.DataContext = definition;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var node = Assert.Single(graph.Nodes);
            Assert.NotNull(node.Network);
            Assert.Equal(PortType.Files, node.InputPort("files")!.Type);
            Assert.Equal(PortType.Boolean, node.OutputPort("has-files")!.Type);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RunQueuePaletteInsertsAnIconAndAnEditableLiteralThatRoundTrips() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-queue-palette-");
        var window = new MainWindow();
        try
        {
            var project = Path.Combine(folder.FullName, "Queue.ndir");
            var source = new WorkflowGraph();
            source.Add(NodeKind.GoTo).Value = ".";
            ProjectFile.Save(project, source, new(Autosave: true, AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = "run queue";
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var definition = Assert.IsType<NodeDefinition>(Assert.Single(matches.Items.Cast<object>()));
            var palette = new ContentPresenter { Content = definition, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var paletteIcon = Assert.Single(VisualDescendants(palette).OfType<Image>());
            Assert.NotSame(window.FindResource("NodeIcon.default"), paletteIcon.Source);
            Assert.False(Assert.IsType<DrawingImage>(paletteIcon.Source).Drawing.Bounds.IsEmpty);
            var button = Assert.IsType<Button>(matches.ItemTemplate.LoadContent());
            button.DataContext = definition;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var marker = graph.Nodes.Last();
            Assert.Equal("run-queue", marker.Definition.Id);
            var presenter = new ContentPresenter { Content = marker,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(presenter, "QUEUE ORDER");
            Assert.Same(paletteIcon.Source, Assert.Single(VisualDescendants(presenter).OfType<Image>()).Source);
            Assert.Equal("0", field.Text);
            Assert.True(field.IsEnabled);
            var parameter = Assert.Single(marker.Fields);
            Assert.Equal(PortType.Number, parameter.Definition.Type);
            Assert.Null(marker.InputPort(parameter.Definition.Id));
            Assert.Equal(2, VisualDescendants(presenter).OfType<Connector>().Count(c => c.Visibility == Visibility.Visible));
            field.Text = "-17";
            Assert.Equal("-17", marker.Value);
            Assert.True(graph.Connect(graph.Nodes[0].Output, marker.Input));

            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var save = Assert.Single(menu.Items.OfType<MenuItem>().SelectMany(item => item.Items.OfType<MenuItem>()),
                item => Equals(item.Tag, "Save"));
            save.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var reloaded = ProjectFile.Load(project).Graph;
            var savedMarker = reloaded.Nodes.Last();
            Assert.Equal(marker.Definition.Id, savedMarker.Definition.Id);
            Assert.Equal(marker.Location, savedMarker.Location);
            Assert.Equal("-17", savedMarker.Value);
            Assert.Same(savedMarker.Input, Assert.Single(reloaded.Links).To);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task PaletteHoverMovesTheOnlyWhiteOutlineWithoutChangingTheFill() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.OpenNodePalette(new Point(80, 100));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            Arrange(matches);
            var first = Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(0));
            var hovered = Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(3));

            hovered.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
            {
                RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent
            });

            Assert.Equal(3, matches.SelectedIndex);
            AssertOutline(first, Colors.Transparent);
            AssertOutline(hovered, Colors.White);
            matches.SelectedIndex = 1;
            AssertOutline(hovered, Colors.Transparent);
            AssertOutline(Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(1)), Colors.White);
        }
        finally { window.Close(); }

        static void AssertOutline(ListBoxItem item, Color expected)
        {
            var frame = Assert.IsType<Border>(item.Template.FindName("PaletteRowFrame", item));
            Assert.Equal(expected, Assert.IsType<SolidColorBrush>(frame.BorderBrush).Color);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(frame.Background).Color);
        }
    });

    [Fact]
    public Task OutputFollowsTheMostRecentlySelectedNode() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            AddConnectedFileChain(graph);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 4);
            var selected = editor.SelectedItems!;
            selected.Clear();
            selected.Add(graph.Nodes[1]);
            selected.Add(graph.Nodes[2]);
            Assert.Equal("> Sort", title.Text);
            selected.Remove(graph.Nodes[2]);
            Assert.Equal("> Scan", title.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ConnectingAVariableDisablesTheLiteralFieldUntilDisconnected() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var scan = graph.Add(NodeKind.Scan);
            var variable = graph.Add(NodeKind.Variable);
            var template = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var presenter = new ContentPresenter { Content = scan, ContentTemplate = template };
            presenter.ApplyTemplate();
            var field = FindParameterField(presenter, "EXTENSION");
            Assert.True(field.IsEnabled);
            Assert.True(graph.Connect(variable.Output, scan.ValuePort));
            PumpUntil(window.Dispatcher, () => !field.IsEnabled);
            Assert.True(graph.Disconnect(scan.ValuePort));
            PumpUntil(window.Dispatcher, () => field.IsEnabled);
            Assert.Equal(".jpg", field.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RenameReplacementFieldUsesAConnectableStringParameter() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var rename = graph.Add(NodeKind.Rename);
            var variable = graph.Add(NodeKind.Variable);
            var template = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var presenter = new ContentPresenter { Content = rename, ContentTemplate = template };
            presenter.ApplyTemplate();
            var field = FindParameterField(presenter, "REPLACEMENT");
            field.Text = "foto_{###}";
            Assert.Equal("foto_{###}", rename.Replacement);
            Assert.True(graph.Connect(variable.Output, rename.ReplacementPort));
            PumpUntil(window.Dispatcher, () => !field.IsEnabled);
            Assert.True(graph.Disconnect(rename.ReplacementPort));
            PumpUntil(window.Dispatcher, () => field.IsEnabled);
            Assert.Equal("foto_{###}", field.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PreviewDividerResizesThePanelAndRowsPreserveTreeText() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var (prefix, name) = RenderRow(list, new PreviewRow("│  └─ ", "lake.jpg"));
            Assert.Equal("│  └─ lake.jpg", prefix.Text + name.Text);

            var splitter = Assert.IsType<GridSplitter>(window.FindName("PreviewDivider"));
            var grid = Assert.IsType<Grid>(splitter.Parent);
            var preview = grid.ColumnDefinitions[Grid.GetColumn(splitter) + 1];
            var viewport = new Size(1100, 500);
            grid.Measure(viewport);
            grid.Arrange(new Rect(viewport));
            var initial = preview.ActualWidth;
            splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            splitter.RaiseEvent(new DragDeltaEventArgs(-100, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            splitter.RaiseEvent(new DragCompletedEventArgs(-100, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            grid.Measure(viewport);
            grid.Arrange(new Rect(viewport));
            Assert.Equal(initial + 100, preview.ActualWidth, 1);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SelectedConnectionsCanBeDeletedWithoutDeletingTheirNodes() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(graph);
            var links = graph.Links.Take(2).ToArray();
            var variable = graph.Add(NodeKind.Variable);
            var scan = graph.Add(NodeKind.Scan);
            Assert.True(graph.Connect(variable.Output, scan.ValuePort));
            var keep = graph.Links.Except(links).ToArray();
            var nodes = graph.Nodes.ToArray();
            window.Show();
            editor.ApplyTemplate();
            editor.Measure(new Size(900, 600));
            editor.Arrange(new Rect(0, 0, 900, 600));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var host = Assert.IsType<ConnectionsMultiSelector>(editor.Template.FindName("PART_ConnectionsHost", editor));
            host.ApplyTemplate();
            host.Measure(new Size(900, 600));
            host.Arrange(new Rect(0, 0, 900, 600));
            var wires = VisualDescendants(host).OfType<ConnectionContainer>().ToArray();
            Assert.Equal(graph.Links.Count, wires.Length);
            editor.SelectedItems!.Add(nodes[0]);
            foreach (var link in links)
            {
                var wire = Assert.Single(wires, candidate => ReferenceEquals(candidate.Content, link));
                Assert.True(wire.IsSelectable);
                wire.Select(SelectionType.Append);
                var connection = Assert.IsType<Nodify.Connection>(wire.Connection);
                Assert.True(BaseConnection.GetIsSelected(connection));
                Assert.Equal(4, connection.StrokeThickness);
            }
            Assert.NotNull(editor.SelectedConnections);
            Assert.Equal(2, editor.SelectedConnections.Count);
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var edit = Assert.IsType<MenuItem>(menu.Items[1]);
            Assert.DoesNotContain(edit.Items.OfType<MenuItem>(), item => Equals(item.Tag, "Delete"));
            editor.Focus();
            Assert.True(editor.IsKeyboardFocusWithin);
            var delete = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor)!, 0, Key.Delete)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            editor.RaiseEvent(delete);
            Assert.True(delete.Handled);
            Assert.Equal(keep, graph.Links.ToArray());
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Empty(editor.SelectedConnections);
            ClickAction(window, "Undo");
            Assert.Equal(4, Assert.IsType<WorkflowGraph>(window.DataContext).Links.Count);
        }
        finally
        {
            if (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task DragSelectionCrossingAWireSelectsItWithoutSelectingItsEndpoints() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(graph);
            var links = graph.Links.ToArray();
            foreach (var link in links.Skip(2))
                graph.Remove(link);
            _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            editor.ApplyTemplate();
            editor.Measure(new Size(900, 600));
            editor.Arrange(new Rect(0, 0, 900, 600));
            var host = Assert.IsType<ConnectionsMultiSelector>(editor.Template.FindName("PART_ConnectionsHost", editor));
            host.Measure(new Size(900, 600));
            host.Arrange(new Rect(0, 0, 900, 600));
            host.UpdateLayout();
            links[0].From.Anchor = new Point(300, 300);
            links[0].To.Anchor = new Point(500, 300);
            links[1].From.Anchor = new Point(300, 380);
            links[1].To.Anchor = new Point(500, 380);
            var wires = links.Take(2).Select(link => Assert.IsType<Nodify.Connection>(
                Assert.IsType<ConnectionContainer>(host.ItemContainerGenerator.ContainerFromItem(link)).Connection)).ToArray();
            foreach (var visual in wires)
            {
                visual.Measure(new Size(900, 600));
                visual.Arrange(new Rect(0, 0, 900, 600));
            }
            var wire = wires[0];
            Assert.Equal(new Point(300, 300), wire.Source);
            Assert.Equal(new Point(500, 300), wire.Target);

            editor.BeginSelecting(new Point(390, 290));
            editor.UpdateSelection(new Point(410, 310));
            Assert.Equal(new Rect(390, 290, 20, 20), editor.SelectedArea);
            var items = Assert.IsAssignableFrom<UIElement>(editor.Template.FindName("PART_ItemsHost", editor));
            var local = new Rect(items.TranslatePoint(editor.SelectedArea.TopLeft, wire), items.TranslatePoint(editor.SelectedArea.BottomRight, wire));
            Assert.True(wire.RenderedGeometry.StrokeContainsWithDetail(new Pen(wire.Stroke, wire.StrokeThickness), new RectangleGeometry(local)) != IntersectionDetail.Empty,
                $"Wire geometry {wire.RenderedGeometry.Bounds} did not cross {local}.");
            editor.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent
            });
            editor.EndSelecting();
            editor.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent
            });

            Assert.Same(links[0], Assert.Single(editor.SelectedConnections!.Cast<NodeLink>()));
            Assert.Empty(editor.SelectedItems!);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task WiresAndPortsUseTheSameColorForTheirDataType() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var variable = graph.Add(NodeKind.Variable);
            var source = graph.Add(NodeKind.GoTo);
            var scan = graph.Add(NodeKind.Scan);
            var range = graph.Add(NodeKind.SelectRange);
            var sort = graph.Add(NodeKind.Sort);
            var linkTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphLink"));
            var pendingTemplate = Assert.IsType<DataTemplate>(window.FindResource("PendingGraphLink"));
            var pending = Assert.IsType<PendingConnection>(pendingTemplate.LoadContent());
            var icon = Assert.IsType<SolidColorBrush>(window.FindResource("NodeIcon")).Color;
            Assert.Equal(icon.R, icon.G);
            Assert.Equal(icon.G, icon.B);
            var portStyle = Assert.IsType<Style>(window.FindResource("FileConnector"));
            var variableConnector = new Connector { Style = portStyle, DataContext = variable.Output };
            variableConnector.ApplyTemplate();
            var variableDot = Assert.IsType<System.Windows.Shapes.Ellipse>(variableConnector.Template.FindName("PART_Connector", variableConnector));
            foreach (var (type, target, color) in new[]
            {
                (PortType.Files, scan.Input, Color.FromRgb(94, 167, 242)),
                (PortType.String, scan.ValuePort, Color.FromRgb(235, 198, 83)),
                (PortType.Number, range.ValuePort, Color.FromRgb(239, 110, 110)),
                (PortType.Boolean, sort.DescendingPort, Color.FromRgb(177, 134, 245))
            })
            {
                variable.VariableType = type;
                var output = type == PortType.Files ? source.Output : variable.Output;
                pending.Source = output;
                Assert.Equal(color, Assert.IsType<SolidColorBrush>(pending.Stroke).Color);
                Assert.True(graph.Connect(output, target));
                var presenter = new ContentPresenter { Content = graph.Links.Last(), ContentTemplate = linkTemplate };
                presenter.ApplyTemplate();
                var wire = Assert.IsType<Nodify.Connection>(VisualTreeHelper.GetChild(presenter, 0));
                Assert.Equal(color, Assert.IsType<SolidColorBrush>(wire.Stroke).Color);
                if (type != PortType.Files)
                    Assert.Equal(color, Assert.IsType<SolidColorBrush>(variableDot.Stroke).Color);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelpMenuOpensTheRegexGuideBelowPropertyReference() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var help = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Help"));
            var entry = Assert.Single(help.Items.OfType<MenuItem>(), item => Equals(item.Header, "Regex Help"));
            var reference = help.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "PropertyReference"));
            Assert.Equal(help.Items.IndexOf(reference) + 1, help.Items.IndexOf(entry));
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            Window? guide = null;
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                guide = window.OwnedWindows.OfType<Window>().OfType<RegexHelpWindow>().FirstOrDefault();
                guide?.Close();
            }, DispatcherPriority.ApplicationIdle);
            entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(inspect.Task.IsCompletedSuccessfully);
            Assert.NotNull(guide);
            Assert.Equal("Regex Help", guide.Title);
            var viewer = Assert.IsType<FlowDocumentScrollViewer>(guide.Content);
            Assert.False(viewer.IsSelectionEnabled);
            Assert.Same(System.Windows.Input.Cursors.Arrow, viewer.Cursor);
            var document = viewer.Document;
            Assert.Equal(800d, viewer.MaxWidth);
            Assert.Equal(new Thickness(10, 18, 10, 18), document.PagePadding);
            Assert.Equal(TextAlignment.Left, document.TextAlignment);
            var text = new System.Windows.Documents.TextRange(document.ContentStart, document.ContentEnd).Text;
            Assert.Contains("Regex Pattern", text);
            Assert.Contains("Replacement", text);
            Assert.Contains("{#}", text);
            Assert.Contains("{##}", text);
            Assert.Contains("{###}", text);
            Assert.DoesNotContain("Rename", text);

            var runs = document.Blocks.OfType<System.Windows.Documents.Paragraph>()
                .SelectMany(paragraph => paragraph.Inlines.OfType<System.Windows.Documents.Run>()).ToArray();
            var body = Assert.Single(runs, run => run.Text.StartsWith("A regular expression"));
            Assert.Equal(12d, body.FontSize);
            Assert.Equal(new TextBox().FontFamily.Source, body.FontFamily.Source);
            foreach (var heading in new[] { "REGULAR EXPRESSIONS IN NODEDIR", "Regex Pattern: What to match", "Replacement: What to put in its place", "NUMBERING:" })
                Assert.Contains(runs, run => run.Text.StartsWith(heading) && run.FontWeight == FontWeights.Bold);
            var examples = runs.Where(run => run.Text == "Example:").ToArray();
            Assert.Equal(2, examples.Length);
            Assert.All(examples, run => Assert.Equal(FontWeights.Bold, run.FontWeight));
            foreach (var snippet in new[] { @"^draft-(\d+)$", @"\s+", "final-$1", "{###}", "$1_{###}" })
                Assert.Contains(runs, run => run.Text == snippet && run.FontFamily.Source == "Consolas" && run.Background is SolidColorBrush);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PropertyReferenceLoadsTheNativeTableAndFiltersByCanonicalName() => RunOnSta(() =>
    {
        var window = new PropertyReferenceWindow();
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var table = Assert.IsType<DataGrid>(window.FindName("Properties"));
            var search = Assert.IsType<TextBox>(window.FindName("PropertyFilter"));
            PumpUntil(window.Dispatcher, () => table.Items.Count > 100);
            var unsupported = WindowsPropertySort.GetPropertyCatalog().Where(property => property.SortType is null)
                .Select(property => property.CanonicalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.NotEmpty(unsupported);
            Assert.DoesNotContain(table.Items.Cast<PropertyReferenceRow>(), row => unsupported.Contains(row.CanonicalName));
            Assert.Equal(".exe, .dll, .sys, .bat, .cmd", FilePropertyGuide.FormatsFor("System.Software.Example"));
            Assert.Equal(".lnk, .url", FilePropertyGuide.FormatsFor("System.Link.Example"));
            search.Text = "System.Image.HorizontalSize";
            var row = Assert.IsType<PropertyReferenceRow>(Assert.Single(table.Items.Cast<object>()));
            Assert.Equal("Image width in pixels.", row.Purpose);
            Assert.DoesNotContain(table.Columns, column => Equals(column.Header, "Format family"));
            Assert.Equal(".jpg, .png, .bmp", row.FormatExamples);
            Assert.Null(window.FindName("InspectButton"));
            search.Text = "System.Size";
            var size = Assert.IsType<PropertyReferenceRow>(Assert.Single(table.Items.Cast<object>()));
            Assert.Equal("All", size.FormatExamples);
            var unknown = PropertyReferenceRow.Create(new("System.Test.Unknown", "Unknown", "Text"));
            Assert.Equal("", unknown.FormatExamples);
            search.Text = "System.Volume.";
            Assert.Empty(table.Items.Cast<object>());
            search.Text = "System.Devices.";
            Assert.Empty(table.Items.Cast<object>());
            search.Text = "System.Music.TrackNumber";
            var track = Assert.IsType<PropertyReferenceRow>(Assert.Single(table.Items.Cast<object>()));
            Assert.Equal("Track number within the album.", track.Purpose);
            Assert.Contains(".mp3", track.FormatExamples);
            var otherMusic = PropertyReferenceRow.Create(new("System.Music.UnlistedExample", "Other music metadata", "Text"));
            Assert.Equal(track.FormatExamples, otherMusic.FormatExamples);
            var otherVideo = PropertyReferenceRow.Create(new("System.Video.UnlistedExample", "Other video metadata", "Text"));
            Assert.Contains(".mp4", otherVideo.FormatExamples);
            Assert.False(FilePropertyGuide.IsFileProperty("System.VideoSomethingElse.Width"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NodeLabelsAndConnectorDotsFollowTheCardEdges() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            foreach (var kind in new[] { NodeKind.Sort, NodeKind.GoTo, NodeKind.Variable })
            {
                var node = graph.Add(kind);
                var presenter = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                Arrange(presenter);
                var card = Assert.IsType<Border>(VisualTreeHelper.GetChild(presenter, 0));
                var labels = VisualDescendants(card).OfType<TextBlock>().ToArray();
                var lanes = Assert.Single(VisualDescendants(card).OfType<Grid>(), grid => grid.Name == "FilePorts");
                var output = Assert.Single(lanes.Children.OfType<TextBlock>(), label => label.Text == (node.IsVariable ? node.VariableType.ToString() : "Files"));
                var bodyField = VisualDescendants(card).OfType<Control>().First(field => node.IsVariable ? field is ComboBox : field is TextBox);
                double Left(FrameworkElement item) => item.TranslatePoint(new Point(), card).X;
                var inset = Left(bodyField);
                Assert.Equal(inset, card.ActualWidth - Left(output) - output.ActualWidth, 1);
                if (node.HasFileInput)
                    Assert.Equal(inset, Left(Assert.Single(labels, label => label.Text == "Files in")), 1);
                var ports = VisualDescendants(card).OfType<Connector>().Where(port => port.Visibility == Visibility.Visible).ToArray();
                Assert.Equal(node.Fields.Count(field => field.Definition.Connectable) + (node.HasFileInput ? 2 : 1), ports.Length);
                foreach (var port in ports)
                {
                    var dot = Assert.IsType<System.Windows.Shapes.Ellipse>(port.Template.FindName("PART_Connector", port));
                    var center = dot.TranslatePoint(new Point(dot.ActualWidth / 2, dot.ActualHeight / 2), card);
                    var edge = ReferenceEquals(port.DataContext, node.Output) ? card.ActualWidth - card.BorderThickness.Right / 2 : card.BorderThickness.Left / 2;
                    Assert.InRange(center.X, edge - 0.1, edge + 0.1);
                    Assert.Equal(13, dot.ActualWidth);
                    Assert.Equal(13, dot.ActualHeight);
                    var outerHalf = new Point(center.X + (ReferenceEquals(port.DataContext, node.Output) ? 4 : -4), center.Y);
                    var hit = VisualTreeHelper.HitTest(presenter, card.TranslatePoint(outerHalf, presenter));
                    Assert.NotNull(hit);
                    Assert.True(ReferenceEquals(hit.VisualHit, port) || VisualDescendants(port).Contains(hit.VisualHit));
                }
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task BranchPreviewDistinguishesInactiveFromAnActiveEmptySelection() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-branch-preview-");
        var window = new MainWindow();
        try
        {
            var input = folder.CreateSubdirectory("empty");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = input.FullName;
            var branch = graph.Add("branch");
            var remove = graph.Add("remove");
            var copy = graph.Add("copy");
            copy.Value = "out";
            Assert.True(graph.Connect(source.Output, branch.Input));
            Assert.True(graph.Connect(branch.Output, remove.Input));
            Assert.True(graph.Connect(branch.OutputPort("false")!, copy.Input));
            var project = Path.Combine(folder.FullName, "Branch.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var rows = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[1]));
            editor.SelectedItem = active.Nodes[1];
            var manual = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => status.Text != "Recalculating…" && !status.Text.Contains("Run Preview"));
            Assert.Equal("False arm active", status.Text);
            Assert.Equal(new[] { "True (inactive)", "False (0)" }, rows.Items.Cast<PreviewRow>().Select(row => row.Text));
            editor.SelectedItem = active.Nodes[2];
            Assert.Equal("Inactive", status.Text);
            Assert.Empty(message.Text);
            Assert.Empty(rows.Items);
            editor.SelectedItem = active.Nodes[3];
            Assert.Equal("No matching files", status.Text);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task CompareUsesTheSameConditionTextEditorAsSplit() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var compare = graph.Add("compare");
            var split = graph.Add("split");
            var nodeTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var comparePresenter = new ContentPresenter { Content = compare, ContentTemplate = nodeTemplate };
            var splitPresenter = new ContentPresenter { Content = split, ContentTemplate = nodeTemplate };
            Arrange(comparePresenter);
            Arrange(splitPresenter);

            var condition = ConditionEditor(comparePresenter);
            Assert.Same(ConditionEditor(splitPresenter).Style.BasedOn, condition.Style.BasedOn);
            Assert.Equal("InputA == InputB", condition.Text);
            condition.SetCurrentValue(TextBox.TextProperty, "InputA != 1");
            Assert.Equal("InputA != 1", compare.CaptureNode().Parameters["condition"]);
            Assert.Equal(new[] { "INPUT A", "INPUT B" }, compare.Inputs.Select(port => port.Label));
            Assert.Null(compare.InputPort("condition"));
            Assert.DoesNotContain(compare.Fields, field => field.Definition.Id == "operation");
        }
        finally { window.Close(); }

        static NodeParameterTextBox ConditionEditor(ContentPresenter presenter) =>
            Assert.Single(VisualDescendants(presenter).OfType<NodeParameterTextBox>(),
                box => box.DataContext is NodeField { DisplayLabel: "CONDITION" } &&
                    box.Parent is StackPanel { Visibility: Visibility.Visible });
    });

    [Fact]
    public Task CompareTypeChangesResetOperandsInOneUndoStep() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var compare = graph.Add("compare");
            NodeField Field(NodeCard node, string id) => node.Fields.Single(field => field.Definition.Id == id);
            Field(compare, "type").Value = "Boolean";
            Field(compare, "value").Value = "true";
            var flag = graph.Add(NodeKind.Variable);
            flag.VariableType = PortType.Boolean;
            Assert.True(graph.Connect(flag.Output, compare.ValuePort));
            Field(compare, "type").Value = "String";
            Assert.Equal("", compare.Value);
            Assert.Equal("", Field(compare, "right").Value);
            Assert.Empty(graph.Links);

            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            compare = graph.Nodes[0];
            Assert.Equal("Boolean", Field(compare, "type").Value);
            Assert.Equal("true", compare.Value);
            Assert.Equal("false", Field(compare, "right").Value);
            Assert.Same(compare.ValuePort, Assert.Single(graph.Links).To);

            ClickAction(window, "Redo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            compare = graph.Nodes[0];
            Assert.Equal("String", Field(compare, "type").Value);
            Assert.Equal("", compare.Value);
            Assert.Empty(graph.Links);
            compare.Value = "preserve me only until the next type change";
            Field(compare, "type").Value = "Number";
            Assert.Equal("0", compare.Value);
            Assert.Equal("0", Field(compare, "right").Value);
            Field(compare, "type").Value = "Boolean";
            Assert.Equal("false", compare.Value);
            Assert.Equal("false", Field(compare, "right").Value);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task BranchRetypesItsSelectionPortsWithoutDisconnectingTheCondition() => RunOnSta(() =>
    {
        var graph = new WorkflowGraph();
        var branch = graph.Add("branch");
        var scan = graph.Add("scan");
        var compare = graph.Add("compare");
        var count = graph.Add("count-files");
        Assert.True(graph.Connect(scan.Output, branch.Input));
        Assert.True(graph.Connect(compare.Output, branch.InputPort("condition")!));
        Assert.True(graph.Connect(branch.OutputPort("false")!, count.Input));
        var input = branch.Input;
        var outputs = branch.Outputs.ToArray();

        branch.Fields.Single(field => field.Definition.Id == "type").SelectedChoiceIndex = 1;
        Assert.Same(input, branch.Input);
        Assert.Equal(PortType.FileGroups, input.Type);
        foreach (var port in outputs)
        {
            Assert.Same(port, branch.OutputPort(port.Id));
            Assert.Equal(PortType.FileGroups, port.Type);
        }
        Assert.Same(compare.Output, Assert.Single(graph.Links).From);
        var group = graph.Add("group");
        Assert.True(graph.Connect(group.Output, input));
        Assert.Equal("File Groups", graph.CaptureData().Nodes[0].Parameters["type"]);
    });

    [Fact]
    public Task NodeTitleAndPaletteUseCenteredIconImages() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var sources = new HashSet<ImageSource>();
            var move = graph.AddSaved(SubnetTemplate.Move(), default);
            foreach (var (kind, node, entry) in NodeRegistry.All.Select(node => node.Id)
                .Where(kind => kind is not (GraphPorts.Input or GraphPorts.Output))
                .Select(kind => (kind, graph.Add(kind), NodeRegistry.Get(kind)))
                .Concat(new[] { GraphPorts.Input, GraphPorts.Output }.Select(kind =>
                    (kind, move.Network!.Nodes.First(node => node.Definition.Id == kind), NodeRegistry.Get(kind))))
                .Append(("move", move, SubnetTemplate.MovePaletteEntry))
                .Append(("has-files", graph.AddSaved(SubnetTemplate.HasFiles(), default), SubnetTemplate.HasFilesPaletteEntry)))
            {
                var title = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                var palette = new ContentPresenter { Content = entry, ContentTemplate = matches.ItemTemplate };
                var asset = Assert.IsType<DrawingImage>(window.FindResource($"NodeIcon.{kind}"));
                Assert.True(sources.Add(asset));
                foreach (var surface in new[] { title, palette })
                {
                    Arrange(surface);
                    var icon = Assert.Single(VisualDescendants(surface).OfType<Image>());
                    var label = Assert.Single(VisualDescendants(surface).OfType<TextBlock>(), text => text.Text == (surface == title ? node.Definition.Name : entry.Name));
                    var drawing = Assert.IsType<DrawingImage>(icon.Source);
                    Assert.Same(asset, drawing);
                    Assert.False(drawing.Drawing.Bounds.IsEmpty);
                    double Center(FrameworkElement item) => item.TranslatePoint(new Point(0, item.ActualHeight / 2), surface).Y;
                    Assert.InRange(Center(icon) - Center(label), -0.1, 0.1);
                }
            }

            var futureNode = NodeRegistry.Get(NodeKind.GoTo) with { Id = "future-node" };
            var fallback = new ContentPresenter { Content = futureNode, ContentTemplate = matches.ItemTemplate };
            Arrange(fallback);
            Assert.Same(window.FindResource("NodeIcon.default"), Assert.Single(VisualDescendants(fallback).OfType<Image>()).Source);
            var custom = graph.AddSaved(new SavedNode(GraphPorts.Subnet, 0, 0, new(), Name: "Move", Network: new([], [])), default);
            var customTitle = new ContentPresenter { Content = custom, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(customTitle);
            Assert.Same(window.FindResource("NodeIcon.default"), Assert.Single(VisualDescendants(customTitle).OfType<Image>()).Source);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TypeCheckKeepsTheBoundConnectionAcrossScalarTypes() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow();
        try
        {
            var project = Path.Combine(folder.FullName, "types.ndir");
            var initial = new WorkflowGraph();
            initial.Add("is-number");
            initial.Add("variable");
            ProjectFile.Save(project, initial, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var check = graph.Nodes[0];
            var source = graph.Nodes[1];
            var target = Assert.Single(check.Inputs);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            PumpUntil(window.Dispatcher, () => editor.ConnectionCompletedCommand is not null);
            var command = Assert.IsAssignableFrom<ICommand>(editor.ConnectionCompletedCommand);
            (object, object?) connection = (target, source.Output);
            Assert.True(command.CanExecute(connection));
            command.Execute(connection);
            var wire = Assert.Single(graph.Links);
            source.VariableType = PortType.Number;
            source.Value = "123";
            Assert.Same(wire, Assert.Single(graph.Links));
            Assert.Equal("true", graph.Capture(Path.GetTempPath())()[check].Scalar);
            source.VariableType = PortType.Boolean;
            source.Value = "true";
            Assert.Same(wire, Assert.Single(graph.Links));
            Assert.Equal("false", graph.Capture(Path.GetTempPath())()[check].Scalar);
            Assert.False(graph.CanConnect(graph.Add("goto").Output, target));
            Assert.False(graph.CanConnect(graph.Add("group").Output, target));
            Assert.False(graph.CanConnect(source.Output, graph.Add("format-string").ValuePort));
            Assert.False(graph.CanConnect(check.Output, graph.Add("add").ValuePort));

            var presenter = new ContentPresenter { Content = check,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var connector = Assert.Single(VisualDescendants(presenter).OfType<Connector>(), item => ReferenceEquals(item.DataContext, target));
            connector.ApplyTemplate();
            var ring = Assert.IsType<System.Windows.Shapes.Ellipse>(connector.Template.FindName("PART_Connector", connector));
            Assert.Equal(Colors.LightGray, Assert.IsType<SolidColorBrush>(ring.Stroke).Color);

            ClickAction(window, "Save");
            var reloaded = ProjectFile.Load(project).Graph;
            var reloadedWire = Assert.Single(reloaded.Links);
            Assert.Equal(PortType.Boolean, reloadedWire.From.Type);
            Assert.Same(reloaded.Nodes[0].ValuePort, reloadedWire.To);
            Assert.Equal("false", reloaded.Capture(folder.FullName)()[reloaded.Nodes[0]].Scalar);
        }
        finally
        {
            ClickAction(window, "Save");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("aggregate", PortType.Number, "Sum|Min|Max|Average|Median")]
    [InlineData("format-string", PortType.String, "To Lowercase|To Uppercase|Extract Numbers|Normalize Whitespace")]
    public Task ValueNodeUsesAnEditableNumericOperationDropdownAndTypedConnectors(string kind, PortType type, string choices) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var node = graph.Add(kind);
            var presenter = new ContentPresenter { Content = node,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var choice = Assert.Single(VisualDescendants(presenter).OfType<ComboBox>(), box => box.Visibility == Visibility.Visible);
            Assert.Equal(choices.Split('|'), choice.Items.Cast<string>());
            Assert.Equal(0, choice.SelectedIndex);
            var last = choice.Items.Count - 1;
            choice.SelectedIndex = last;
            Assert.Equal(last.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Assert.Single(node.Fields, field => field.Definition.Id == "operation").Value);
            Assert.Equal(PortType.Number, node.InputPort("operation")!.Type);
            Assert.Equal(type, node.InputPort("value")!.Type);
            Assert.Equal(type, node.Output.Type);
        }
        finally { window.Close(); }
    });

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(320, 420));
        element.Arrange(new Rect(0, 0, 320, 420));
    }

    [Fact]
    public Task GeneratedBooleanFieldHasOnlyOneConnectionAnchor() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var sort = graph.Add(NodeKind.Sort);
            var presenter = new ContentPresenter { Content = sort, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            presenter.Measure(new Size(320, 420));
            presenter.Arrange(new Rect(0, 0, 320, 420));
            Assert.Single(VisualDescendants(presenter).OfType<Connector>(), connector => ReferenceEquals(connector.DataContext, sort.DescendingPort));
            var check = Assert.Single(VisualDescendants(presenter).OfType<CheckBox>(), item => item.Visibility == Visibility.Visible);
            var property = Assert.Single(VisualDescendants(presenter).OfType<TextBlock>(), label => label.Text == "Windows Property" || label.Text == "WINDOWS PROPERTY");
            var label = Assert.Single(VisualDescendants(check).OfType<TextBlock>());
            Assert.Equal("DESCENDING", label.Text);
            Assert.Equal(property.FontFamily, label.FontFamily);
            Assert.Equal(property.FontSize, label.FontSize);
            Assert.Equal(property.FontWeight, label.FontWeight);
            Assert.Equal(property.FontStretch, label.FontStretch);
            Assert.Equal(property.FontStyle, label.FontStyle);
            Assert.Equal(property.ActualHeight, label.ActualHeight, 1);
            Assert.Equal(property.Foreground, label.Foreground);
            var box = Assert.IsType<Border>(check.Template.FindName("CheckFrame", check));
            var mark = Assert.IsType<System.Windows.Shapes.Path>(check.Template.FindName("CheckMark", check));
            Assert.Equal(12, box.ActualWidth);
            Assert.Equal(12, box.ActualHeight);
            Assert.Equal(Visibility.Collapsed, mark.Visibility);
            Assert.False(sort.Descending);
            check.IsChecked = true;
            Assert.Equal(Visibility.Visible, mark.Visibility);
            Assert.True(sort.Descending);
            check.IsChecked = false;
            Assert.Equal(Visibility.Collapsed, mark.Visibility);
            Assert.False(sort.Descending);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SortPropertyAutocompleteCommitsTheCanonicalName() => RunOnSta(() =>
    {
        var window = new MainWindow();
        var host = new Window { ShowInTaskbar = false, Width = 420, Height = 320 };
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var sort = graph.Add(NodeKind.Sort);
            var template = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var presenter = new ContentPresenter { Content = sort, ContentTemplate = template };
            host.Content = presenter;
            host.Show();
            var field = FindParameterField(presenter, "WINDOWS PROPERTY");
            var autocomplete = Assert.IsType<NodeParameterTextBox>(field);
            field.Focus();
            Assert.True(field.IsKeyboardFocusWithin);
            field.SetCurrentValue(TextBox.TextProperty, "horizontalSi");
            PumpUntil(window.Dispatcher, () => autocomplete.SuggestionPopup?.IsOpen == true);
            var popup = Assert.IsType<Popup>(autocomplete.SuggestionPopup);
            var options = Assert.IsType<ListBox>(popup.Child);
            Assert.Equal("System.Image.HorizontalSize", Assert.IsType<string>(options.Items[0]));
            Press(System.Windows.Input.Key.Escape);
            Assert.False(popup.IsOpen);
            Assert.Equal("horizontalSi", sort.Value);
            Press(System.Windows.Input.Key.Down);
            PumpUntil(window.Dispatcher, () => popup.IsOpen);
            Press(System.Windows.Input.Key.Enter);
            Assert.Equal("System.Image.HorizontalSize", sort.Value);
            Assert.False(popup.IsOpen);
            field.SetCurrentValue(TextBox.TextProperty, "System.Custom.Manual");
            Assert.Equal("System.Custom.Manual", sort.Value);

            void Press(System.Windows.Input.Key key) => field.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(field)!, 0, key)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        }
        finally { host.Close(); window.Close(); }
    });

    [Fact]
    public Task AutocompleteUsesAnInjectedSourceWithoutANodeContext() => RunOnSta(() =>
    {
        var field = new NodeParameterTextBox();
        var host = new Window { ShowInTaskbar = false, Width = 360, Height = 180, Content = field };
        try
        {
            field.SuggestionSource = query => Task.FromResult<IReadOnlyList<string>>([query + "-completed"]);
            host.Show();
            field.Focus();
            Assert.True(field.IsKeyboardFocusWithin);
            field.Text = "example";
            PumpUntil(host.Dispatcher, () => field.SuggestionPopup?.IsOpen == true);
            var options = Assert.IsType<ListBox>(field.SuggestionPopup!.Child);
            Assert.Equal("example-completed", Assert.Single(options.Items.Cast<string>()));
            field.SuggestionSource = null;
            Assert.False(field.SuggestionPopup.IsOpen);
        }
        finally { host.Close(); }
    });

    private static TextBox FindParameterField(ContentPresenter presenter, string name)
    {
        presenter.Measure(new Size(320, 420));
        presenter.Arrange(new Rect(0, 0, 320, 420));
        return Assert.Single(VisualDescendants(presenter).OfType<TextBox>(), text =>
            System.Windows.Automation.AutomationProperties.GetName(text) == name);
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in VisualDescendants(child))
                yield return descendant;
        }
    }

    private static (TextBlock Prefix, TextBlock Name) RenderRow(ListBox list, object item)
    {
        var presenter = new ContentPresenter { Content = item, ContentTemplate = list.ItemTemplate };
        presenter.ApplyTemplate();
        var row = Assert.IsType<StackPanel>(VisualTreeHelper.GetChild(presenter, 0));
        return (Assert.IsType<TextBlock>(row.Children[0]), Assert.IsType<TextBlock>(row.Children[1]));
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready() && elapsed.Elapsed < TimeSpan.FromSeconds(3))
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
        Assert.True(ready(), "The preview did not update.");
    }

    private static async Task RunOnSta(Action verify)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                verify();
                completed.SetResult();
            }
            catch (Exception error)
            {
                completed.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void AddConnectedFileChain(WorkflowGraph graph)
    {
        var source = graph.Add(NodeKind.GoTo, new Point(0, 0));
        var scan = graph.Add(NodeKind.Scan, new Point(225, 22));
        var sort = graph.Add(NodeKind.Sort, new Point(450, 0));
        var range = graph.Add(NodeKind.SelectRange, new Point(675, 22));
        Assert.True(graph.Connect(source.Output, scan.Input));
        Assert.True(graph.Connect(scan.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, range.Input));
    }

    private static void VerifyEditor()
    {
        var window = new MainWindow();
        try
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(graph);
            var source = graph.Nodes[0];
            var range = graph.Nodes[3];
            Assert.Equal(4, editor.Items.Count);
            Assert.Equal(3, graph.Links.Count);

            var complete = Assert.IsAssignableFrom<System.Windows.Input.ICommand>(editor.ConnectionCompletedCommand);
            var sort = graph.Nodes[2];
            var scan = graph.Nodes[1];
            Assert.False(complete.CanExecute(((object)source.Output, (object)sort.Output)));
            Assert.False(complete.CanExecute(((object)sort.Output, (object)scan.Input)));
            Assert.False(complete.CanExecute(((object)sort.Output, (object)range.Input)));
            Assert.True(complete.CanExecute(((object)source.Output, (object)range.Input)));
            complete.Execute(((object)source.Output, (object)range.Input));
            Assert.Contains(graph.Links, link => link.From == source.Output && link.To == range.Input);
            Assert.Equal(3, graph.Links.Count);
            ClickAction(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Contains(restored.Links, link => link.From.Node == restored.Nodes[2] && link.To.Node == restored.Nodes[3]);
            ClickAction(window, "Redo");
            var replaced = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Contains(replaced.Links, link => link.From.Node == replaced.Nodes[0] && link.To.Node == replaced.Nodes[3]);
            editor.DisconnectConnectorCommand!.Execute(replaced.Nodes[3].Input);
            Assert.DoesNotContain(replaced.Links, link => link.To == replaced.Nodes[3].Input);
            ClickAction(window, "Undo");
            var reconnected = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Contains(reconnected.Links, link => link.From.Node == reconnected.Nodes[0] && link.To.Node == reconnected.Nodes[3]);
        }
        finally
        {
            window.Close();
        }
    }
}
