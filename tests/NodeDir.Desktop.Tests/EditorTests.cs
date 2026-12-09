using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nodify;
using Xunit.Abstractions;

namespace NodeDir.Desktop.Tests;

public sealed class EditorTests(ITestOutputHelper output)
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            Assert.Empty(graph.Nodes);
            Assert.Empty(graph.Links);
            Assert.Empty(editor.Items);
            Assert.Null(editor.SelectedItem);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CaptionButtonsUseTheNativeWindowStatesAndKeepTheClientInsideTheWorkArea() => RunOnSta(() =>
    {
        const int clientHit = 1, captionHit = 2, topResizeHit = 12;
        var workArea = SystemParameters.WorkArea;
        var window = new MainWindow(new WatchFolderPlaceholderPreferences())
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = workArea.Left + 50, Top = workArea.Top + 50
        };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            window.UpdateLayout();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var region = CreateRectRgn(0, 0, 0, 0);
            try
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                    Assert.Equal(0, GetWindowRgn(hwnd, region)); // DWM owns the outline and clipping.
                else
                {
                    Assert.NotEqual(0, GetWindowRgn(hwnd, region));
                    var scale = VisualTreeHelper.GetDpi(window);
                    Assert.False(PtInRegion(region, (int)scale.DpiScaleX, (int)(2 * scale.DpiScaleY)));
                    Assert.True(PtInRegion(region, 0, (int)(16 * scale.DpiScaleY)));
                }
            }
            finally { DeleteObject(region); }
            var titleBar = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("TitleBar"));
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            Assert.Equal(Color.FromRgb(22, 22, 22), Assert.IsType<SolidColorBrush>(menu.Background).Color);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var canvas = Assert.IsType<DrawingBrush>(Assert.IsType<Grid>(editor.Parent).Background);
            var canvasFill = Assert.IsType<GeometryDrawing>(Assert.IsType<DrawingGroup>(canvas.Drawing).Children[0]);
            Assert.Equal(Color.FromRgb(18, 18, 18), Assert.IsType<SolidColorBrush>(canvasFill.Brush).Color);
            var minimize = Assert.IsType<Button>(window.FindName("CaptionMinimize"));
            var toggle = Assert.IsType<Button>(window.FindName("CaptionMaximizeRestore"));
            var close = Assert.IsType<Button>(window.FindName("CaptionClose"));
            foreach (var button in new[] { minimize, toggle, close })
            {
                Assert.Same(Cursors.Hand, button.Cursor);
                var plate = Assert.IsType<Border>(button.Template.FindName("Plate", button));
                Assert.Equal(new Thickness(0.85), plate.BorderThickness);
                Assert.False(plate.UseLayoutRounding);
                var hover = Assert.Single(button.Template.Triggers.OfType<Trigger>(), trigger =>
                    trigger.Property == UIElement.IsMouseOverProperty && Equals(trigger.Value, true));
                var outline = Assert.Single(hover.Setters.OfType<Setter>(), setter => setter.Property == Border.BorderBrushProperty);
                Assert.Equal("Plate", outline.TargetName);
                var resource = Assert.IsType<DynamicResourceExtension>(outline.Value);
                Assert.Equal(Color.FromRgb(190, 190, 190), Assert.IsType<SolidColorBrush>(plate.FindResource(resource.ResourceKey)).Color);
                Assert.DoesNotContain(button.Template.Triggers.OfType<Trigger>(), trigger =>
                    trigger.Property == UIElement.IsKeyboardFocusedProperty &&
                    trigger.Setters.OfType<Setter>().Any(setter => setter.Property == Border.BorderBrushProperty));
                Assert.NotNull(button.FocusVisualStyle);
            }
            var glyph = toggle.Content;
            Assert.NotNull(glyph);
            Assert.Equal("Maximize", System.Windows.Automation.AutomationProperties.GetName(toggle));
            Assert.All(new[] { minimize, toggle, close }, button =>
            {
                Assert.True(button.IsTabStop);
                Assert.NotNull(button.InputHitTest(new Point(button.ActualWidth / 2, button.ActualHeight / 2)));
                Assert.Equal(clientHit, HitTest(button, new Point(12, 12)));
            });
            Assert.Equal(topResizeHit, HitTest(titleBar, new Point(180, 2)));
            Assert.Equal(captionHit, HitTest(titleBar, new Point(180, 16)));
            Assert.Equal(clientHit, HitTest(menu, new Point(10, 12)));

            Invoke(toggle);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Maximized);
            Assert.Equal("Restore", System.Windows.Automation.AutomationProperties.GetName(toggle));
            Assert.NotEqual(glyph, toggle.Content);
            window.UpdateLayout();
            var client = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            var device = PresentationSource.FromVisual(window)!.CompositionTarget!.TransformFromDevice;
            var topLeft = device.Transform(client.PointToScreen(new Point()));
            var bottomRight = device.Transform(client.PointToScreen(new Point(client.ActualWidth, client.ActualHeight)));
            Assert.InRange(topLeft.X, workArea.Left - 1, workArea.Left + 1);
            Assert.InRange(topLeft.Y, workArea.Top - 1, workArea.Top + 1);
            Assert.InRange(bottomRight.X, workArea.Right - 1, workArea.Right + 1);
            Assert.InRange(bottomRight.Y, workArea.Bottom - 1, workArea.Bottom + 1);
            Assert.Equal(captionHit, HitTest(titleBar, new Point(180, titleBar.ActualHeight - 2)));
            Assert.Equal(clientHit, HitTest(toggle, new Point(12, 12)));
            Assert.Equal(clientHit, HitTest(menu, new Point(10, 12)));

            Invoke(toggle);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Normal);
            Assert.Equal(glyph, toggle.Content);
            Assert.Equal("Maximize", System.Windows.Automation.AutomationProperties.GetName(toggle));

            // Let Windows handle the title-bar double-click rather than calling the caption click handler.
            var captionPoint = PackPoint(titleBar.PointToScreen(new Point(180, 16)));
            SendMessage(hwnd, 0x00A3 /* WM_NCLBUTTONDBLCLK */, captionHit, captionPoint);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Maximized);
            Invoke(toggle);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Normal);

            Invoke(minimize);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Minimized);
            SystemCommands.RestoreWindow(window);
            PumpUntil(window.Dispatcher, () => window.WindowState == WindowState.Normal);

            Invoke(close);
            PumpUntil(window.Dispatcher, () => closed);

            int HitTest(Visual element, Point local) =>
                (int)SendMessage(hwnd, 0x0084 /* WM_NCHITTEST */, 0, PackPoint(element.PointToScreen(local)));
        }
        finally { if (!closed) window.Close(); }

        static void Invoke(Button button) =>
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
    });

    private static nint PackPoint(Point point) => (ushort)Math.Round(point.X) | ((int)(short)Math.Round(point.Y) << 16);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowRgn(nint window, nint region);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool PtInRegion(nint region, int x, int y);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(nint handle);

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
            Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).SelectedItem = active.Nodes[1];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            var fileRow = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "photo.png");
            var presenter = PreviewRowPresenter(list, fileRow);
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
    public Task SelectedReadPropertyShowsOriginalFilesBesideMoveAndRenameInPreview() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-sibling-move-preview-");
        var window = new MainWindow();
        try
        {
            var file = Path.Combine(folder.CreateSubdirectory("input").FullName, "original.txt");
            byte[] bytes = [0, 42, 255, 10];
            File.WriteAllBytes(file, bytes);
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = "input";
            var template = NodeDir.Core.SubnetTemplate.Move();
            template.Parameters["destination"] = "output";
            var move = graph.AddSaved(template, default);
            var rename = graph.Add("rename");
            rename.Value = "^.+$";
            rename.Replacement = "foto_{###}";
            var reader = graph.Add("read-property");
            Assert.True(graph.Connect(source.Output, move.InputPort("source")!));
            Assert.True(graph.Connect(move.OutputPort("moved")!, rename.Input));
            Assert.True(graph.Connect(source.Output, reader.Input));

            var project = Path.Combine(folder.FullName, "SiblingMove.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: true), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[3]));
            editor.SelectedItem = active.Nodes[3];
            var automatic = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            Assert.True(automatic.IsChecked);
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            Assert.Equal("1 file", $"{status.Text}{(message.Text.Length == 0 ? "" : $" · {message.Text}")}");
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            var original = Assert.Single(rows, row => row.Name == "original.txt");
            Assert.Equal(" ( Size = 4 )", original.Suffix);
            Assert.False(original.IsPlanned || original.IsChanged || original.IsRemoved);
            Assert.Single(rows, row => row.Name == "Size = 4 (From: original.txt)");
            Assert.Equal(bytes, File.ReadAllBytes(file));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "output")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task FileGroupsPreviewUsesTheNormalTreeWithoutInheritedCopyTint() => RunOnSta(() =>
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[5]));
            editor.SelectedItem = active.Nodes[5];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.ItemsSource is not null);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { "group: Planned", "output/", "└─ photo.png", "", "group: Originals", "input/", "└─ photo.png" },
                rows.Select(row => row.Text));

            var presenter = PreviewRowPresenter(list, rows[2]);
            Arrange(presenter);
            var text = VisualDescendants(presenter).OfType<TextBlock>().ToDictionary(block => block.Text);
            Assert.Equal(text["└─ "].Foreground, text["photo.png"].Foreground);
            Assert.Equal(Color.FromRgb(114, 175, 245), Assert.IsType<SolidColorBrush>(text[" ( Size = 3 )"].Foreground).Color);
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
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            Assert.True(graph.Connect(source.Output, set.Input));
            Assert.True(graph.Connect(set.Output, read.Input));
            Assert.True(graph.Connect(read.OutputPort("attribute")!, consumer.ValuePort));
            Assert.True(graph.Connect(read.Output, extensionFilter.Input));
            var subnet = graph.Collapse([read]);
            Assert.Equal(new[] { attributeFails ? PortType.String : PortType.Number, PortType.Files }, subnet.Outputs.Select(p => p.Type));

            var project = Path.Combine(folder.FullName, "Outputs.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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

    [Fact]
    public Task PreviewFilenameBrushPrecedenceIsRemovalThenDestinationThenChange() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var row = new PreviewRow("└─ ", "same.txt") { IsChanged = true };
            Assert.Equal(Color.FromRgb(230, 200, 112), Brush(row));
            row = row with { IsPlanned = true };
            Assert.Equal(Color.FromRgb(120, 214, 155), Brush(row));
            Assert.Equal(Color.FromRgb(228, 124, 124), Brush(row with { IsRemoved = true }));
            Color Brush(PreviewRow item) => Assert.IsType<SolidColorBrush>(RenderRow(list, item).Name.Foreground).Color;
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PartialReplacePreviewKeepsDuplicateAttributesAndOnlyTintsTheSuccessfulOccurrence() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-partial-replace-");
        var source = folder.CreateSubdirectory("source");
        var mixed = folder.CreateSubdirectory("mixed");
        var good = Path.Combine(mixed.FullName, "good.md");
        var blocked = Path.Combine(mixed.FullName, "blocked.txt");
        File.WriteAllText(Path.Combine(source.FullName, "pending.txt"), "pending");
        File.WriteAllText(good, "good");
        File.WriteAllText(blocked, "blocked");
        File.SetAttributes(blocked, FileAttributes.ReadOnly);
        var project = Path.Combine(folder.FullName, "Replace.ndir");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = source.FullName }),
            new("copy", 0, 0, new() { ["value"] = "copied" }), new("goto", 0, 0, new() { ["value"] = mixed.FullName }),
            new("file-set-operations", 0, 0, new()), new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "edited" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "unwritten" }),
            new("file-set-operations", 0, 0, new()), new("replace-text", 0, 0, new())],
            [new(0, 1, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(3, 4, "files", "files"),
                new(2, 5, "files", "files"), new(4, 6, "files", "files"), new(5, 6, "files", "files-b"), new(6, 7, "files", "files")]);
        NodeDir.Core.ProjectFile.Save(project, graph, new(FitOnOpen: false));
        var window = new MainWindow();
        try
        {
            window.OpenProject(project);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 8);
            editor.SelectedItem = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[7];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Count(row => row.Name == "good.md") == 2);
            var copies = list.Items.Cast<PreviewRow>().Where(row => row.Name == "good.md").ToArray();
            Assert.Equal(Color.FromRgb(230, 200, 112), Brush(Assert.Single(copies, row => row.Suffix.Contains("Text = edited"))));
            Assert.Equal(Color.FromRgb(240, 240, 240), Brush(Assert.Single(copies, row => row.Suffix.Contains("Tag = unwritten"))));
            Assert.All(list.Items.Cast<PreviewRow>().Where(row => row.Name == "blocked.txt"),
                row => Assert.Equal(Color.FromRgb(240, 240, 240), Brush(row)));
            Assert.Contains("Use Run", message.Text);
            Assert.Contains("1 non-.txt", message.Text);
            Assert.Contains($"Failed: {blocked}", message.Text);
            Assert.Equal("good", File.ReadAllText(good));
            Assert.Equal("blocked", File.ReadAllText(blocked));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "copied")));

            Color Brush(PreviewRow row) => Assert.IsType<SolidColorBrush>(RenderRow(list, row).Name.Foreground).Color;
        }
        finally
        {
            window.Close();
            File.SetAttributes(blocked, FileAttributes.Normal);
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PreviewTintsOnlySuccessfullyChangedFilenames(bool replace) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow();
        var changed = Path.Combine(folder.FullName, "a.txt");
        var untouched = Path.Combine(folder.FullName, "b.txt");
        File.WriteAllText(changed, "old contents");
        File.WriteAllText(untouched, "untouched");
        if (replace)
            File.SetAttributes(untouched, FileAttributes.ReadOnly);
        try
        {
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = folder.FullName;
            var attribute = graph.Add("set-attribute");
            attribute.Fields.Single(field => field.Definition.Id == "attribute").Value = "Text";
            attribute.Value = "edited";
            Assert.True(graph.Connect(source.Output, attribute.Input));
            var effect = graph.Add(replace ? "replace-text" : "rename");
            if (!replace)
            {
                effect.Value = "^a$";
                effect.Fields.Single(field => field.Definition.Id == "replacement").Value = "a-new";
            }
            Assert.True(graph.Connect(attribute.Output, effect.Input));
            var downstream = graph.Add("select-range");
            Assert.True(graph.Connect(effect.Output, downstream.Input));
            var results = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var rows = PreviewTree.Format(results[effect]);
            var edited = Assert.Single(rows, row => row.Name == (replace ? "a.txt" : "a-new.txt"));
            var kept = Assert.Single(rows, row => row.Name == "b.txt");
            Assert.Equal(" ( Text = edited )", kept.Suffix);
            var editedText = RenderRow(list, edited);
            var keptText = RenderRow(list, kept);
            Assert.Equal(Color.FromRgb(230, 200, 112), ColorOf(editedText.Name));
            Assert.Equal(Color.FromRgb(240, 240, 240), ColorOf(keptText.Name));
            foreach (var row in PreviewTree.Format(results[downstream]).Where(row => row.Name.EndsWith(".txt")))
            {
                var plain = RenderRow(list, row);
                Assert.Equal(ColorOf(plain.Prefix), ColorOf(plain.Name));
            }
            Assert.Equal("old contents", File.ReadAllText(changed));
            Assert.Equal("untouched", File.ReadAllText(untouched));
        }
        finally
        {
            window.Close();
            if (replace)
                File.SetAttributes(untouched, FileAttributes.Normal);
            folder.Delete(recursive: true);
        }

        static Color ColorOf(TextBlock text) => Assert.IsType<SolidColorBrush>(text.Foreground).Color;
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
                effect.Fields.Single(field => field.Definition.Id == "destination").Value = "out";
            Assert.True(graph.Connect(goTo.Output, attribute.Input));
            Assert.True(graph.Connect(attribute.Output, effect.Input));
            if (move)
            {
                var pass = graph.Add("null");
                Assert.True(graph.Connect(effect.Output, pass.Input));
                Assert.Equal(PortType.Files, pass.Output.Type);
            }

            var project = Path.Combine(folder.FullName, "Removal.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).SelectedItem = active.Nodes[2];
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
            {
                Assert.Single(rows, row => ColorOf(row.Name) is var color && color.G > color.R && color.G > color.B);
                Assert.Equal(PortType.Files, active.Nodes[3].Output.Type);
                Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).SelectedItem = active.Nodes[3];
                PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Count(row => row.Name == "photo.jpg") == 1);
                var through = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "photo.jpg");
                Assert.Equal(" ( Month = 12 )", through.Suffix);
                Assert.False(through.IsPlanned || through.IsRemoved);
                var plain = RenderRow(list, through);
                Assert.Equal(Color.FromRgb(240, 240, 240), ColorOf(plain.Name));
                Assert.Equal("1 file", status.Text);
            }
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }

        static Color ColorOf(TextBlock text) => Assert.IsType<SolidColorBrush>(text.Foreground).Color;
        static bool IsRed(Color color) => color.R > color.G && color.R > color.B;
    });

    [Fact]
    public Task PreviewViewButtonsInspectIndividualValuesAndReturnToTheSameList() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-attribute-view-");
        var window = new MainWindow();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var file = Path.Combine(source.FullName, "sample.json");
            var contents = " \t{\u000D\n  \"markup\": \"<Button>" + new string('x', 65) + "</Button>\"\n}\u000D \t";
            contents += new string('\n', 100);
            File.WriteAllText(file, contents);
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "source";
            var read = graph.Add("read-text");
            Assert.Equal("Text", read.Fields.Single().Value);
            Assert.Equal(PortType.String, read.OutputPort("text")!.Type);
            Assert.True(graph.Connect(goTo.Output, read.Input));
            var previous = read;
            foreach (var (name, value) in new[] { ("FortyOne", new string('b', 41)), ("Forty", new string('a', 40)), ("Small", "a\u000D\nb") })
            {
                var set = graph.Add("set-attribute");
                set.Fields.Single(field => field.Definition.Id == "attribute").Value = name;
                set.Fields.Single(field => field.Definition.Id == "type").Value = "String";
                set.Value = value;
                Assert.True(graph.Connect(previous.Output, set.Input));
                previous = set;
            }
            var group = graph.Add("group");
            Assert.True(graph.Connect(previous.Output, group.Input));
            var series = graph.Add("rename-attribute");
            series.Fields.Single().Value = "Body";
            Assert.True(graph.Connect(read.OutputPort("text")!, series.Input));
            var path = Path.Combine(folder.FullName, "read.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var otherPath = Path.Combine(folder.FullName, "other.ndir");
            ProjectFile.Save(otherPath, new WorkflowGraph(), new(), folder.FullName);

            window.OpenProject(path);
            window.Show();
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var manual = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            editor.SelectedItem = active.Nodes[^2];
            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "sample.json"));
            window.UpdateLayout();

            var header = Assert.IsType<TextBlock>(window.FindName("PreviewAttributeHeader"));
            var body = Assert.IsType<TextBox>(window.FindName("PreviewAttributeText"));
            var back = Assert.IsType<Button>(window.FindName("PreviewAttributeBack"));
            var views = ViewButtons();
            Assert.Equal(2, views.Length);
            Assert.All(views.Append(back), button =>
            {
                Assert.True(button.Focusable);
                Assert.True(button.IsTabStop);
                var hover = Assert.Single(button.Style.Triggers.OfType<Trigger>(), trigger => trigger.Property == UIElement.IsMouseOverProperty);
                var hoverSetter = Assert.IsType<Setter>(Assert.Single(hover.Setters));
                Assert.Equal(Control.FontWeightProperty, hoverSetter.Property);
                Assert.Equal(FontWeights.Bold, hoverSetter.Value);
                Assert.Contains(button.Style.Setters.OfType<Setter>(), setter => setter.Property == FrameworkElement.FocusVisualStyleProperty && setter.Value is Style);
            });
            var displayed = string.Concat(VisualDescendants(list).OfType<TextBlock>().Select(text => text.Text));
            Assert.Contains("Forty = " + new string('a', 40), displayed);
            Assert.Contains("Small = a" + (char)92 + "r" + (char)92 + "nb", displayed);
            Assert.DoesNotContain(new string('b', 41), displayed);

            list.SelectedItem = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "sample.json");
            var selected = list.SelectedItem;
            var items = list.ItemsSource;
            Click(Assert.Single(views, button => System.Windows.Automation.AutomationProperties.GetName(button) == "View Text from sample.json"));
            Assert.True(back.IsVisible);
            Assert.False(list.IsVisible);
            Assert.Equal("sample.json, attribute: Text", header.Text);
            Assert.Equal(contents, body.Text);
            Assert.True(body.IsReadOnly);
            window.UpdateLayout();
            Assert.True(body.ExtentHeight > body.ViewportHeight);
            Click(back);
            Assert.True(list.IsVisible);
            Assert.Same(items, list.ItemsSource);
            Assert.Same(selected, list.SelectedItem);
            Click(Assert.Single(views, button => System.Windows.Automation.AutomationProperties.GetName(button) == "View FortyOne from sample.json"));
            Assert.Equal("sample.json, attribute: FortyOne", header.Text);
            Assert.Equal(new string('b', 41), body.Text);

            editor.SelectedItem = active.Nodes[^1];
            Assert.True(list.IsVisible);
            window.UpdateLayout();
            Click(Assert.Single(ViewButtons()));
            Assert.Equal("sample.json, attribute: Body", header.Text);
            Assert.Equal(contents, body.Text);
            File.WriteAllText(file, "refreshed");
            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name.Contains("refreshed")));
            Assert.True(list.IsVisible);
            Assert.Empty(body.Text);

            editor.SelectedItem = active.Nodes[^2];
            window.UpdateLayout();
            Click(Assert.Single(ViewButtons()));
            Assert.False(list.IsVisible);
            window.OpenProject(otherPath);
            Assert.True(list.IsVisible);
            Assert.Empty(body.Text);
            Assert.False(back.IsVisible);

            Button[] ViewButtons() => VisualDescendants(list).OfType<Button>().Where(button => Equals(button.Content, "[View]")).ToArray();
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task ReplaceTextShowsPlannedAndCompletedOverwritesInTheCorrectMode() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-replace-preview-");
        var window = new MainWindow();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var file = Path.Combine(source.FullName, "sample.json");
            File.WriteAllText(file, "original");
            var replacement = "header\n" + new string('x', 60) + "\nfooter";
            var graph = new WorkflowGraph();
            var goTo = graph.Add(NodeKind.GoTo);
            goTo.Value = "source";
            var set = graph.Add("set-attribute");
            set.Fields.Single(field => field.Definition.Id == "attribute").Value = "Edited";
            set.Value = replacement;
            var writer = graph.Add("replace-text");
            writer.Fields.Single(field => field.Definition.Id == "attribute").Value = "Edited";
            Assert.True(graph.Connect(goTo.Output, set.Input));
            Assert.True(graph.Connect(set.Output, writer.Input));
            var path = Path.Combine(folder.FullName, "editing.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            window.OpenProject(path);
            window.Show();
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            editor.SelectedItem = active.Nodes[^1];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "sample.json"));
            window.UpdateLayout();
            Assert.Equal("1 file to overwrite on Run", Assert.IsType<TextBlock>(window.FindName("PreviewStatus")).Text);
            Assert.Contains("1 non-.txt file will be overwritten on Run", Assert.IsType<TextBlock>(window.FindName("PreviewMessage")).Text);
            var view = Assert.Single(VisualDescendants(list).OfType<Button>(), button => Equals(button.Content, "[View]"));
            view.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(replacement, Assert.IsType<TextBox>(window.FindName("PreviewAttributeText")).Text);
            Assert.Equal("original", File.ReadAllText(file));

            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => run.IsEnabled && list.Items.Cast<PreviewRow>().Any(row => row.Name == "sample.json"));
            Assert.Equal(replacement, File.ReadAllText(file));
            Assert.Equal("1 file overwritten", Assert.IsType<TextBlock>(window.FindName("PreviewStatus")).Text);
            Assert.DoesNotContain("will be overwritten on Run", Assert.IsType<TextBlock>(window.FindName("PreviewMessage")).Text);
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task PreviewTemplateDimsBothSyntheticMoveEffectColorsWithoutDimmingRealRows() => RunOnSta(() =>
    {
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("same.txt"));
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-colors-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            File.WriteAllText(Path.Combine(input.FullName, "same.txt"), "real");
            var graph = new WorkflowGraph();
            var watch = graph.Add("watch-folder");
            watch.Value = "input";
            var move = graph.AddSaved(SubnetTemplate.Move(), default);
            move.Fields.Single(field => field.Definition.Id == "destination").Value = "out";
            Assert.True(graph.Connect(watch.Output, move.Input));
            var result = graph.Capture(folder.FullName, pathBase: folder.FullName, watchPlaceholders: "same.txt")()[move];
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var effects = PreviewTree.Format(result).Where(row => row.Name == "same.txt").ToArray();
            Assert.Equal(4, effects.Length);
            foreach (var row in effects)
            {
                var text = RenderRow(list, row).Name;
                Assert.Equal(row.IsPlaceholder ? 0.5 : 1, Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(text)).Opacity);
                var color = Assert.IsType<SolidColorBrush>(text.Foreground).Color;
                Assert.Equal(row.IsRemoved ? Color.FromRgb(228, 124, 124) : Color.FromRgb(120, 214, 155), color);
            }
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SubnetTintsOnlyTheExportOfTheOverwrittenVersion(bool removeWrittenVersion) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-subnet-overwrite-");
        var window = new MainWindow();
        try
        {
            var file = Path.Combine(folder.CreateSubdirectory("source").FullName, "sample.txt");
            File.WriteAllText(file, "original");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "source";
            SavedNode[] nodes = [new("input", 0, 0, new()) { Port = new("source", "Source", PortType.Files) },
                new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "edited" }),
                new("replace-text", 0, 0, new()),
                new("output", 0, 0, new()) { Port = new("original", "Original", PortType.Files) },
                new("output", 0, 0, new()) { Port = new("written", "Written", PortType.Files) }];
            SavedLink[] links = [new(0, 1, "port", "files"), new(1, 2, "files", "files"), new(0, 3, "port", "port"), new(2, 4, "files", "port")];
            var subnet = graph.AddSaved(new("subnet", 0, 0, new())
            {
                Name = "Compare versions",
                Network = removeWrittenVersion ? new([.. nodes, new("remove", 0, 0, new())], [.. links, new(2, 5, "files", "files")])
                    : new(nodes, links)
            }, default);
            Assert.True(graph.Connect(source.Output, subnet.Input));

            var (list, _) = OpenSavedPreview(window, folder.FullName, graph, 1);
            var rows = list.Items.Cast<PreviewRow>().Where(row => row.Name == "sample.txt").ToArray();
            Assert.Collection(rows,
                original => Assert.Equal(Color.FromRgb(240, 240, 240), ColorOf(original)),
                written => Assert.Equal(removeWrittenVersion ? Color.FromRgb(228, 124, 124) : Color.FromRgb(230, 200, 112), ColorOf(written)));
            Assert.Equal("original", File.ReadAllText(file));

            Color ColorOf(PreviewRow row) => Assert.IsType<SolidColorBrush>(RenderRow(list, row).Name.Foreground).Color;
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task SubnetShowsKnownRowsInAPartiallyDeferredWriteExport() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-subnet-partial-write-");
        var window = new MainWindow();
        try
        {
            var pending = Path.Combine(folder.CreateSubdirectory("source").FullName, "pending.txt");
            var known = Path.Combine(folder.CreateSubdirectory("existing").FullName, "known.txt");
            File.WriteAllText(pending, "pending");
            File.WriteAllText(known, "original");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "source";
            var subnet = graph.AddSaved(new("subnet", 0, 0, new())
            {
                Name = "Write mixed files",
                Network = new GraphData([new("input", 0, 0, new()) { Port = new("source", "Source", PortType.Files) },
                    new("copy", 0, 0, new() { ["value"] = "staged" }), new("goto", 0, 0, new() { ["value"] = "existing" }),
                    new("file-set-operations", 0, 0, new()),
                    new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "edited" }),
                    new("replace-text", 0, 0, new()),
                    new("output", 0, 0, new()) { Port = new("original", "Original", PortType.Files) },
                    new("output", 0, 0, new()) { Port = new("written", "Written", PortType.Files) }],
                    [new(0, 1, "port", "files"), new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(3, 4, "files", "files"),
                        new(4, 5, "files", "files"), new(0, 6, "port", "port"), new(5, 7, "files", "port")])
            }, default);
            var downstream = graph.Add("copy");
            downstream.Value = "downstream";
            Assert.True(graph.Connect(source.Output, subnet.Input));
            Assert.True(graph.Connect(subnet.OutputPort("written")!, downstream.Input));

            var result = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.True(result[subnet].Ports["written"].PreviewDeferred);
            Assert.True(result[downstream].PreviewDeferred);
            Assert.Empty(result[downstream].Files);
            Assert.Null(result[downstream].Effect);

            var (list, _) = OpenSavedPreview(window, folder.FullName, graph, 1);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            var row = Assert.Single(rows, item => item.Name == "known.txt");
            Assert.True(row.IsChanged);
            Assert.Contains(rows, item => item.Name == "Original (1)");
            Assert.Contains(rows, item => item.Name == "Written (incomplete)");
            Assert.Equal("Some outputs unavailable", Assert.IsType<TextBlock>(window.FindName("PreviewStatus")).Text);
            Assert.Contains("Use Run", Assert.IsType<TextBlock>(window.FindName("PreviewMessage")).Text);
            Assert.Equal("original", File.ReadAllText(known));
            Assert.Equal("pending", File.ReadAllText(pending));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "staged")));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "downstream")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task SingleFileGroupsExportShowsEachRemovalOnce() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-group-removals-");
        var window = new MainWindow();
        try
        {
            var exported = Path.Combine(folder.CreateSubdirectory("grouped").FullName, "grouped.txt");
            var separate = Path.Combine(folder.CreateSubdirectory("separate").FullName, "separate.txt");
            File.WriteAllText(exported, "grouped");
            File.WriteAllText(separate, "separate");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "grouped";
            var subnet = graph.AddSaved(new("subnet", 0, 0, new())
            {
                Name = "Group and remove",
                Network = new GraphData([new("input", 0, 0, new()) { Port = new("source", "Source", PortType.Files) },
                    new("group", 0, 0, new() { ["value"] = "Kept group" }),
                    new("output", 0, 0, new()) { Port = new("groups", "Groups", PortType.FileGroups) },
                    new("remove", 0, 0, new()), new("goto", 0, 0, new() { ["value"] = "separate" }), new("remove", 0, 0, new())],
                    [new(0, 1, "port", "files"), new(1, 2, "groups", "port"), new(0, 3, "port", "files"), new(4, 5, "files", "files")])
            }, default);
            Assert.True(graph.Connect(source.Output, subnet.Input));
            var (list, _) = OpenSavedPreview(window, folder.FullName, graph, 1);
            var files = list.Items.Cast<PreviewRow>().Where(row => row.Name.EndsWith(".txt", StringComparison.Ordinal)).ToArray();
            Assert.Equal(new[] { "grouped.txt", "separate.txt" }, files.Select(row => row.Name));
            Assert.Contains(list.Items.Cast<PreviewRow>(), row => row.Name == "group: Kept group");
            Assert.All(files, row => Assert.Equal(Color.FromRgb(228, 124, 124),
                Assert.IsType<SolidColorBrush>(RenderRow(list, row).Name.Foreground).Color));
            Assert.Equal("grouped", File.ReadAllText(exported));
            Assert.Equal("separate", File.ReadAllText(separate));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyMoveOwnsBothTheRemovalAndCopyTint(bool builtInMove) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-related-copy-colors-");
        var window = new MainWindow();
        try
        {
            var original = Path.Combine(folder.CreateSubdirectory("source").FullName, "sample.txt");
            var destination = Path.Combine(folder.FullName, "out", "sample.txt");
            File.WriteAllText(original, "original");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "source";
            NodeCard effect;
            if (builtInMove)
            {
                effect = graph.AddSaved(NodeDir.Core.SubnetTemplate.Move(), default);
                effect.Fields.Single(field => field.Definition.Id == "destination").Value = "out";
                Assert.True(graph.Connect(source.Output, effect.Input));
            }
            else
            {
                var copy = graph.Add("copy");
                copy.Value = "out";
                effect = graph.Add("remove");
                Assert.True(graph.Connect(source.Output, copy.Input));
                Assert.True(graph.Connect(copy.OutputPort("copied-sources")!, effect.Input));
            }
            var passthrough = graph.Add("null");
            Assert.True(graph.Connect(effect.Output, passthrough.Input));

            var results = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(new[] { destination }, results[effect].Files);
            Assert.Equal(new[] { original }, results[effect].PlannedRemovals);
            var (list, editor) = OpenSavedPreview(window, folder.FullName, graph, builtInMove ? 1 : 2);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { folder.Name + "/", "out/", "sample.txt", "source/", "sample.txt" }, rows.Select(row => row.Name));
            var copied = RenderRow(list, rows[2]);
            if (builtInMove)
                Assert.Equal(Color.FromRgb(120, 214, 155), Assert.IsType<SolidColorBrush>(copied.Name.Foreground).Color);
            else
                Assert.Equal(copied.Prefix.Foreground, copied.Name.Foreground);
            Assert.Equal(Color.FromRgb(228, 124, 124), Assert.IsType<SolidColorBrush>(RenderRow(list, rows[4]).Name.Foreground).Color);

            editor.SelectedItem = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[^1];
            rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { "out/", "sample.txt" }, rows.Select(row => row.Name));
            var downstream = RenderRow(list, rows[1]);
            Assert.Equal(downstream.Prefix.Foreground, downstream.Name.Foreground);
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task RenamePreviewKeepsCollisionRowsPlainWithoutPassingThemDownstream() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-rename-collision-preview-");
        var window = new MainWindow();
        try
        {
            var sourceFolder = folder.CreateSubdirectory("source");
            var originals = new[] { "a-new.txt", "a.txt", "b.txt", "c.txt" };
            string FilePath(string name) => Path.Combine(sourceFolder.FullName, name);
            foreach (var name in originals)
                File.WriteAllText(FilePath(name), name);
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "source";
            var range = graph.Add("select-range");
            range.Value = "1";
            range.Fields.Single(field => field.Definition.Id == "end").Value = "3";
            var tag = graph.Add("set-attribute");
            tag.Fields.Single(field => field.Definition.Id == "attribute").Value = "Tag";
            tag.Value = "kept";
            var rename = graph.Add("rename");
            rename.Value = "^(a|c)$";
            rename.Fields.Single(field => field.Definition.Id == "replacement").Value = "$1-new";
            var downstream = graph.Add("null");
            Assert.True(graph.Connect(source.Output, range.Input));
            Assert.True(graph.Connect(range.Output, tag.Input));
            Assert.True(graph.Connect(tag.Output, rename.Input));
            Assert.True(graph.Connect(rename.Output, downstream.Input));

            var results = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            var expectedOutputs = new[] { FilePath("b.txt"), FilePath("c-new.txt") };
            Assert.Equal(expectedOutputs, results[rename].Files);
            Assert.Equal(expectedOutputs, results[downstream].Files);
            var (list, editor) = OpenSavedPreview(window, folder.FullName, graph, 3);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { "source/", "a.txt", "b.txt", "c-new.txt" }, rows.Select(row => row.Name));
            Assert.All(rows.Skip(1), row =>
            {
                Assert.Equal(" ( Tag = kept )", row.Suffix);
                var color = Assert.IsType<SolidColorBrush>(RenderRow(list, row).Name.Foreground).Color;
                Assert.Equal(row.Name == "c-new.txt" ? Color.FromRgb(230, 200, 112) : Color.FromRgb(240, 240, 240), color);
            });
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            Assert.Equal($"Skipped: {FilePath("a.txt")} — Destination already exists or is already planned: a-new.txt", message.Text);

            editor.SelectedItem = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[4];
            Assert.Equal(new[] { "source/", "b.txt", "c-new.txt" }, list.Items.Cast<PreviewRow>().Select(row => row.Name));
            Assert.Empty(message.Text);
            foreach (var name in originals)
                Assert.Equal(name, File.ReadAllText(FilePath(name)));
            Assert.False(File.Exists(FilePath("c-new.txt")));
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    private static (ListBox List, NodifyEditor Editor) OpenSavedPreview(MainWindow window, string folder, WorkflowGraph graph, int selection)
    {
        var path = Path.Combine(folder, "Preview.ndir");
        ProjectFile.Save(path, graph, new(AutomaticPreview: false), folder);
        window.OpenProject(path);
        var active = Assert.IsType<WorkflowGraph>(window.DataContext);
        var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
        PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[selection]));
        editor.SelectedItem = active.Nodes[selection];
        Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
        PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
        return (list, editor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ZipAndUnzipPreviewTintAndFilesPalette(bool remove) => RunOnSta(() =>
    {
        var root = Directory.CreateTempSubdirectory("nodedir-archive-");
        var window = new MainWindow();
        try
        {
            var source = root.CreateSubdirectory("input");
            var archives = root.CreateSubdirectory("archives");
            var original = Path.Combine(source.FullName, "source.txt");
            File.WriteAllText(original, "original");
            var incoming = Path.Combine(archives.FullName, "existing.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(incoming, System.IO.Compression.ZipArchiveMode.Create))
                using (var entry = new StreamWriter(archive.CreateEntry("nested/extracted.txt").Open()))
                    entry.Write("extracted");
            var graph = new GraphData([Node("goto", "input"), Node("zip", "packed.zip"), Node("goto", "archives"), Node("unzip", "out")],
                [new(0, 1, "files", "files"), new(2, 3, "files", "files")]);
            if (remove)
            {
                graph.Nodes[1].Parameters["remove-source-files"] = "true";
                graph.Nodes[3].Parameters["remove-archive"] = "true";
            }
            var project = Path.Combine(root.FullName, "Archive.ndir");
            NodeDir.Core.ProjectFile.Save(project, graph, new(FitOnOpen: false), root.FullName);
            window.OpenProject(project);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 4);
            editor.SelectedItem = active.Nodes[1];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "packed.zip"));
            AssertTint("source.txt", false);
            AssertTint("packed.zip", true);
            editor.SelectedItem = active.Nodes[3];
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "extracted.txt"));
            AssertTint("existing.zip", false);
            AssertTint("extracted.txt", true);
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(File.Exists(Path.Combine(root.FullName, "packed.zip")));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "out")));

            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(80, 100));
            ClickPaletteRow(matches, "Files");
            Assert.Contains("Zip", PaletteLabels(matches));
            Assert.Contains("Unzip", PaletteLabels(matches));

            void AssertTint(string name, bool green)
            {
                var row = Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == name);
                var rendered = RenderRow(list, row);
                var normal = Assert.IsType<SolidColorBrush>(rendered.Prefix.Foreground).Color;
                var tint = Assert.IsType<SolidColorBrush>(rendered.Name.Foreground).Color;
                Assert.Equal(remove && !green, row.IsRemoved);
                if (green)
                    Assert.True(tint.G > tint.R && tint.G > tint.B);
                else if (remove)
                    Assert.Equal(Color.FromRgb(228, 124, 124), tint);
                else
                    Assert.Equal(normal, tint);
            }
        }
        finally { window.Close(); root.Delete(recursive: true); }

        static SavedNode Node(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });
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
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            Assert.True(graph.Connect(goTo.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, extensionFilter.Input));
            var project = Path.Combine(folder.FullName, "Copy.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(destination, active.Nodes[1].Value);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            Assert.Equal(preview.Prefix.Foreground, preview.Name.Foreground);
            editor.SelectedItem = active.Nodes[1];
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.IsPlanned));
            preview = OutputRow(1);
            var green = Assert.IsType<SolidColorBrush>(preview.Name.Foreground).Color;
            Assert.True(green.G > green.R && green.G > green.B);
            Assert.NotEqual(green, Assert.IsType<SolidColorBrush>(preview.Prefix.Foreground).Color);

            manual.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Count == 2);
            Assert.False(Directory.Exists(destination));

            editor.SelectedItem = active.Nodes[2];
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
    public Task OrdinaryNodeParameterGrowsForSoftWrapWithoutChangingItsValue() => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add("replace-text", new Point(20, 20));
            var field = node.Fields.Single(parameter => parameter.Definition.Id == "attribute");
            window.Show();
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            NodeParameterTextBox? FindBox() => VisualDescendants(editor).OfType<NodeParameterTextBox>()
                .SingleOrDefault(box => ReferenceEquals(box.DataContext, field));
            PumpUntil(window.Dispatcher, () => FindBox() is { ActualHeight: > 0 });
            var box = Assert.IsType<NodeParameterTextBox>(FindBox());
            Assert.Equal(1, box.LineCount);
            var height = box.ActualHeight;
            var width = box.ActualWidth;
            var text = "a " + new string('x', 60) + "  tail";
            var single = MeasureTextInsets(box, "Text");
            var twoLineText = new string('x', 30);
            box.SetCurrentValue(TextBox.TextProperty, twoLineText);
            window.UpdateLayout();
            Assert.Equal(2, box.LineCount);
            var two = MeasureTextInsets(box, twoLineText);
            box.SetCurrentValue(TextBox.TextProperty, text);
            window.UpdateLayout();
            Assert.True(box.ActualHeight > height, $"Height {height} -> {box.ActualHeight}; width {width} -> {box.ActualWidth}; wrapping {box.TextWrapping}; lines {box.LineCount}; H-scroll {box.HorizontalScrollBarVisibility}; V-scroll {box.VerticalScrollBarVisibility}.");
            Assert.Equal(width, box.ActualWidth);
            Assert.True(box.GetRectFromCharacterIndex(text.Length - 1).Top > box.GetRectFromCharacterIndex(0).Top);
            Assert.False(box.AcceptsReturn);
            Assert.Equal(text, box.Text);
            Assert.Equal(text, Assert.Single(graph.CaptureData().Nodes).Parameters["attribute"]);
            box.Select(1, 8);
            Assert.Equal(text.Substring(1, 8), box.SelectedText);
            var wrapped = MeasureTextInsets(box, text);
            output.WriteLine($"Node text insets (DIP; L,T,B), 1 line: {single}; 2 lines: {two}; {box.LineCount} lines: {wrapped}.");
            foreach (var inset in new[] { single, two, wrapped })
            {
                Assert.InRange(inset.Left, 2.5, 3.5);
                Assert.InRange(inset.Top, 2.5, 3.5);
                Assert.InRange(inset.Bottom, 2.5, 3.5);
                Assert.InRange(Math.Abs(inset.Top - inset.Bottom), 0, 0.5);
                Assert.InRange(Math.Abs(inset.Left - inset.Top), 0, 0.5);
                Assert.InRange(Math.Abs(single.Top - inset.Top), 0, 0.5);
            }
            Assert.Equal(TextAlignment.Left, box.TextAlignment);
            for (int line = 1; line < box.LineCount; line++)
                Assert.InRange(Math.Abs(box.GetRectFromCharacterIndex(box.GetCharacterIndexFromLineIndex(line)).Left - single.Left), 0, 0.5);

            box.SetCurrentValue(TextBox.TextProperty, new string('a', 145));
            window.UpdateLayout();
            Assert.True(box.LineCount >= 4);
            var glyphAdvance = box.GetRectFromCharacterIndex(0, trailingEdge: true).Right
                - box.GetRectFromCharacterIndex(0).Left;
            for (int line = 0; line < box.LineCount - 1; line++)
            {
                var start = box.GetCharacterIndexFromLineIndex(line);
                var last = start + box.GetLineLength(line) - 1;
                var leading = box.GetRectFromCharacterIndex(start);
                var trailing = box.GetRectFromCharacterIndex(last, trailingEdge: true);
                var right = box.ActualWidth - trailing.Right;
                Assert.Equal(leading.Top, trailing.Top);
                Assert.True(Math.Abs(leading.Left - right) <= 1.5,
                    $"Line {line}: width {box.ActualWidth}, {box.GetLineLength(line)} glyphs at {glyphAdvance:F3} DIP (font {box.FontSize}), left {leading.Left:F3}, right {right:F3} DIP.");
                output.WriteLine($"Node full row {line}: {box.GetLineLength(line)} glyphs at {glyphAdvance:F3} DIP, margins {leading.Left:F3}/{right:F3} DIP.");
            }
            var partialStart = box.GetCharacterIndexFromLineIndex(box.LineCount - 1);
            Assert.InRange(Math.Abs(box.GetRectFromCharacterIndex(partialStart).Left - single.Left), 0, 0.5);
            Assert.True(box.ActualWidth - box.GetRectFromCharacterIndex(box.Text.Length - 1, trailingEdge: true).Right > single.Left + glyphAdvance);
            box.SetCurrentValue(TextBox.TextProperty, "Text");
            window.UpdateLayout();
            Assert.Equal(height, box.ActualHeight);
        }
        finally
        {
            while (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task MultilineNodeParameterKeepsItsReservedRowsAndScrollableCap() => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add("replace-match", new Point(20, 20));
            var field = node.Fields.Single(parameter => parameter.Definition.Id == "replacement");
            window.Show();
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            NodeParameterTextBox? FindBox() => VisualDescendants(editor).OfType<NodeParameterTextBox>()
                .SingleOrDefault(box => ReferenceEquals(box.DataContext, field));
            PumpUntil(window.Dispatcher, () => FindBox() is { ActualHeight: > 0 });
            var box = Assert.IsType<NodeParameterTextBox>(FindBox());
            Assert.True(box.AcceptsReturn);
            Assert.Equal(2, box.MinLines);
            Assert.Equal(5, box.MaxLines);
            var host = Assert.IsType<ScrollViewer>(box.Template.FindName("PART_ContentHost", box));

            SetText("first");
            var minimumHeight = box.ActualHeight;
            var top = box.GetRectFromCharacterIndex(0).Top;
            SetText("first\r\nsecond");
            Assert.Equal(2, box.LineCount);
            Assert.InRange(Math.Abs(minimumHeight - box.ActualHeight), 0, 1);
            var two = MeasureTextInsets(box, box.Text);
            Assert.InRange(Math.Abs(two.Top - top), 0, 1);
            Assert.InRange(Math.Abs(two.Top - two.Bottom), 0, 1);
            Assert.InRange(Math.Abs(two.Left - two.Top), 0, 0.5);
            SetText(string.Join("\r\n", Enumerable.Repeat("line", 5)));
            var maximumHeight = box.ActualHeight;
            Assert.True(maximumHeight > minimumHeight);
            Assert.InRange(host.ScrollableHeight, 0, 0.01); // Fractional font layout can leave subpixel residue.
            SetText(string.Join("\r\n", Enumerable.Repeat("line", 8)));
            Assert.InRange(Math.Abs(maximumHeight - box.ActualHeight), 0, 1);
            Assert.True(host.ScrollableHeight > 0);
            output.WriteLine($"Explicit multiline node: two-row minimum {minimumHeight} DIP, five-row cap {maximumHeight} DIP, {host.ScrollableHeight} DIP vertical overflow.");

            void SetText(string value)
            {
                box.SetCurrentValue(TextBox.TextProperty, value);
                window.UpdateLayout();
                Assert.Equal(value, field.Value);
            }
        }
        finally
        {
            while (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    private static (double Left, double Top, double Bottom) MeasureTextInsets(TextBox box, string text)
    {
        Assert.Equal(text, box.Text);
        var first = box.GetRectFromCharacterIndex(0);
        var last = box.GetRectFromCharacterIndex(text.Length - 1, trailingEdge: true);
        return (first.Left, first.Top, box.ActualHeight - last.Bottom);
    }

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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(move));
            var destination = Assert.Single(VisualDescendants(container).OfType<TextBlock>(),
                label => label.Name == "ParameterLabel" && label.Text == "DESTINATION FOLDER");
            var collisionToggle = Assert.Single(VisualDescendants(container).OfType<CheckBox>(), box => box.IsVisible &&
                VisualDescendants(box).OfType<TextBlock>().Any(label => label.Text == "RENAME ON COLLISION"));
            Assert.Equal(false, collisionToggle.IsChecked);
            Assert.False(move.Fields.Single(field => field.Definition.Id == "rename-on-collision").Checked);
            var rootMenu = OpenParameterMenu(destination);
            Assert.True(rootMenu.IsOpen);
            Assert.Equal(new[] { "Copy Parameter Name" }, VisibleParameterActions(rootMenu));
            rootMenu.IsOpen = false;
            Assert.All(VisualDescendants(container).OfType<Grid>().Where(row => row.Name == "ParameterRow"),
                row => Assert.Null(row.ContextMenu));
            Assert.Contains(VisualDescendants(container).OfType<Connector>(), c => c.DataContext == move.Output && c.IsVisible);
            Assert.Contains(VisualDescendants(container).OfType<Connector>(), c => c.DataContext == move.Fields[0].Port && c.IsVisible);
            container.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            Assert.Same(move.Network, window.DataContext);
            window.UpdateLayout();
            var child = Assert.IsType<WorkflowGraph>(window.DataContext);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(80, 100));
            ClickPaletteRow(matches, "Subnet");
            Assert.Equal(new[] { "Back to folders", "Input", "Output" }, PaletteLabels(matches));
            search.Text = "containing graph";
            Assert.Equal(new[] { "Input", "Output" }, PaletteLabels(matches));
            Assert.IsType<Popup>(window.FindName("NodePalette")).IsOpen = false;
            var copy = child.Nodes.Single(n => n.Definition.Id == NodeKind.Copy);
            var copyCard = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(copy));
            var connected = Assert.Single(VisualDescendants(copyCard).OfType<TextBlock>(),
                label => label.Name == "ParameterLabel" && label.Text == "DESTINATION FOLDER");
            var wiredMenu = OpenParameterMenu(connected);
            Assert.True(wiredMenu.IsOpen);
            Assert.Equal(new[] { "Copy Parameter Name" }, VisibleParameterActions(wiredMenu));
            wiredMenu.IsOpen = false;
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
                Assert.Equal(new[] { "Promote Parameter", "Promote Parameter As…", "Copy Parameter Name" },
                    VisibleParameterActions(menu));
                menu.IsOpen = false;
            }
            var flag = child.Add("variable", new Point(250, 400));
            flag.VariableType = PortType.Boolean;
            Assert.True(child.Connect(flag.Output, sort.Fields.Single(field => field.DisplayLabel == "DESCENDING").Port));
            window.UpdateLayout();
            var wiredCaption = Assert.Single(VisualDescendants(sortCard).OfType<TextBlock>(),
                label => label.IsVisible && label.Text == "DESCENDING");
            Assert.True(wiredCaption.IsEnabled);
            var wiredBooleanMenu = OpenParameterMenu(wiredCaption);
            Assert.True(wiredBooleanMenu.IsOpen);
            Assert.Equal(new[] { "Copy Parameter Name" }, VisibleParameterActions(wiredBooleanMenu));
            wiredBooleanMenu.IsOpen = false;
            var back = Assert.IsType<Button>(window.FindName("SubnetBackButton"));
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(root, window.DataContext);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ParameterMenuCopiesCanonicalNamesThroughTheFocusableCompactRows() => RunOnSta(() =>
    {
        var copied = new List<string>();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), copyParameterName: copied.Add);
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var schema = graph.Add("validate-json", new Point(60, 95));
            var regex = graph.Add("regex", new Point(280, 95));
            var move = graph.AddSaved(SubnetTemplate.Move(), new Vector(500, 95));
            var sort = Assert.IsType<WorkflowGraph>(move.Network).Add(NodeKind.Sort);
            graph.Promote(move, sort.ValuePort, "customPrefix");
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            CopyName(schema, "JSON SCHEMA (DRAFT 2020-12)");
            CopyName(regex, "TEXT");
            CopyName(move, "CUSTOMPREFIX");
            Assert.Equal(new[] { "JsonSchemaDraft202012", "Text", "CustomPrefix" }, copied);

            void CopyName(NodeCard node, string title)
            {
                var card = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
                var caption = Assert.Single(VisualDescendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == title);
                var priorFocus = Keyboard.FocusedElement;
                var menu = OpenParameterMenu(caption);
                Assert.True(menu.IsOpen);
                PumpUntil(window.Dispatcher, () => menu.IsOpen && PresentationSource.FromVisual(menu) is not null && menu.ActualHeight > 0);
                Assert.Same(caption, menu.PlacementTarget);
                Assert.Equal(PlacementMode.MousePoint, menu.Placement);
                Assert.Equal(PopupAnimation.None, Assert.IsType<Popup>(LogicalTreeHelper.GetParent(menu)).PopupAnimation);
                Assert.InRange(menu.ActualHeight, 28, 40);
                Assert.Equal(Color.FromRgb(43, 43, 43), Assert.IsType<SolidColorBrush>(menu.Background).Color);
                var plate = Assert.IsType<Border>(menu.Template.FindName("CompactMenuPlate", menu));
                Assert.Equal(new CornerRadius(8), plate.CornerRadius);
                var slide = Assert.IsType<TranslateTransform>(plate.RenderTransform);
                Assert.Equal(SystemParameters.ClientAreaAnimation, slide.HasAnimatedProperties);
                PumpUntil(window.Dispatcher, () => slide.Y == 0);
                var item = Assert.Single(menu.Items.OfType<MenuItem>(), action => action.Visibility == Visibility.Visible);
                Assert.True(item.Focus());
                Assert.True(item.IsKeyboardFocused);
                Assert.Equal(14, item.FontSize);
                Assert.Equal(FontWeights.Normal, item.FontWeight);
                Assert.Null(item.Icon);
                Assert.Empty(item.InputGestureText);
                var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(item);
                Assert.Equal("Copy Parameter Name", peer.GetName());
                var priorCopies = copied.Count;
                Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(
                    peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
                PumpUntil(window.Dispatcher, () => !menu.IsOpen && copied.Count > priorCopies);
                Assert.Same(priorFocus, Keyboard.FocusedElement);
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("WINDOWS PROPERTY", false)]
    [InlineData("WINDOWS PROPERTY", true)]
    [InlineData("DESCENDING", false)]
    [InlineData("DESCENDING", true)]
    public Task ParameterTitleOpensItsMenuFromTheKeyboard(string title, bool shiftF10) => RunOnSta(() =>
    {
        var copied = new List<string>();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), copyParameterName: copied.Add);
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add(NodeKind.Sort, new Point(80, 120));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            var card = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            var caption = Assert.Single(VisualDescendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == title);
            if (title == "WINDOWS PROPERTY")
            {
                var value = Assert.Single(VisualDescendants(card).OfType<NodeParameterTextBox>(), box => box.IsVisible);
                Assert.True(value.Focus());
                WithNativeShift(() => PressNativeKey(0x09, 0x00F)); // Tab back from the value editor.
            }
            else
                Assert.True(caption.Focus());
            Assert.True(caption.IsKeyboardFocused);
            var selection = editor.SelectedItem;
            var viewport = editor.ViewportLocation;
            var menu = Assert.IsType<ContextMenu>(caption.ContextMenu);

            if (shiftF10)
                WithNativeShift(() => PressNativeKey(0x79, 0x044, systemKey: true)); // F10
            else
                PressNativeKey(0x5D, 0x15D); // Menu key (VK_APPS)
            Assert.True(menu.IsOpen);
            Assert.Same(caption, menu.PlacementTarget);
            Assert.Equal(PlacementMode.Center, menu.Placement);
            Assert.Equal(new[] { "Copy Parameter Name" }, VisibleParameterActions(menu));
            PumpUntil(window.Dispatcher, () => menu.IsKeyboardFocusWithin);
            PressNativeKey(0x28, 0x150); // Down
            PressNativeKey(0x0D, 0x01C); // Enter
            PumpUntil(window.Dispatcher, () => !menu.IsOpen && copied.Count == 1);
            Assert.Equal(title == "DESCENDING" ? "Descending" : "WindowsProperty", Assert.Single(copied));
            Assert.True(caption.IsKeyboardFocused);
            Assert.Equal(selection, editor.SelectedItem);
            Assert.Equal(viewport, editor.ViewportLocation);
            Assert.Same(menu, OpenParameterMenu(caption));
            Assert.Equal(PlacementMode.MousePoint, menu.Placement);
            menu.IsOpen = false;
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PromoteParameterAsPreservesTheCanonicalNameWhenAcceptedUnchanged() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var copied = new List<string>();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), copyParameterName: copied.Add);
        try
        {
            var graph = new WorkflowGraph();
            var outer = graph.AddSaved(SubnetTemplate.Move(), new Vector(80, 120));
            var child = Assert.IsType<WorkflowGraph>(outer.Network);
            var inner = child.AddSaved(SubnetTemplate.Move(), new Vector(520, 120));
            var nested = Assert.IsType<WorkflowGraph>(inner.Network);
            var sort = nested.Add(NodeKind.Sort, new Point(520, 120));
            var property = Assert.Single(sort.Fields, field => field.DisplayLabel == "WINDOWS PROPERTY");
            property.Value = "System.Size";
            child.Promote(inner, property.Port, "customPrefix");
            var path = Path.Combine(folder.FullName, "Promotion.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            window.OpenProject(path);
            window.Show();
            window.UpdateLayout();
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            outer = Assert.Single(graph.Nodes);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            Card(outer).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            child = Assert.IsType<WorkflowGraph>(window.DataContext);
            inner = Assert.Single(child.Nodes, node => node.Network is not null);
            window.UpdateLayout();
            var menu = OpenParameterMenu(Caption(inner));
            var accept = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>());
                try
                {
                    var name = Assert.Single(VisualDescendants(dialog).OfType<TextBox>());
                    Assert.Equal("customPrefix", name.Text);
                    Assert.Same(dialog.FindResource("DialogInput"), name.Style);
                    Assert.Equal(new Thickness(7, 3, 7, 3), name.Padding);
                    Assert.Single(VisualDescendants(dialog).OfType<Button>(), button => button.IsDefault)
                        .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Promote Parameter As…"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(accept.Task.IsCompleted);
            accept.Task.GetAwaiter().GetResult();
            menu.IsOpen = false;

            ClickAction(window, "Save");
            Assert.IsType<Button>(window.FindName("SubnetBackButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            var promoted = Assert.Single(outer.Fields, field => field.Definition.Label == "customPrefix");
            Assert.Equal("System.Size", promoted.Value);
            var outerMenu = OpenParameterMenu(Caption(outer));
            Assert.Single(outerMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Copy Parameter Name"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("CustomPrefix", Assert.Single(copied));
            outerMenu.IsOpen = false;

            ItemContainer Card(NodeCard node) => Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            TextBlock Caption(NodeCard node) => Assert.Single(VisualDescendants(Card(node)).OfType<TextBlock>(),
                label => label.IsVisible && label.Text == "CUSTOMPREFIX");
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    private static void WithNativeShift(Action pressKey)
    {
        // Change only this STA's Win32 keyboard state; do not send globally focused input.
        var original = new byte[256];
        Assert.True(GetKeyboardState(original));
        var held = new byte[256];
        held[0x10 /* VK_SHIFT */] = held[0xA0 /* VK_LSHIFT */] = 0x80;
        Assert.True(SetKeyboardState(held));
        try
        {
            Assert.Equal(ModifierKeys.Shift, Keyboard.Modifiers);
            pressKey();
        }
        finally { Assert.True(SetKeyboardState(original)); }
    }

    private static void PressNativeKey(nint virtualKey, int scanCode, bool systemKey = false)
    {
        var hwnd = GetFocus();
        Assert.NotEqual(0, hwnd);
        var flags = (scanCode << 16) | 1;
        SendMessage(hwnd, systemKey ? 0x0104u /* WM_SYSKEYDOWN */ : 0x0100u /* WM_KEYDOWN */, virtualKey, flags);
        SendMessage(hwnd, systemKey ? 0x0105u /* WM_SYSKEYUP */ : 0x0101u /* WM_KEYUP */, virtualKey, unchecked((int)0xC0000000) | flags);
    }

    private static string[] VisibleParameterActions(ContextMenu menu) => menu.Items.OfType<MenuItem>()
        .Where(item => item.Visibility == Visibility.Visible).Select(item => Assert.IsType<string>(item.Header)).ToArray();

    private static ContextMenu OpenParameterMenu(TextBlock label)
    {
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent };
        var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = UIElement.MouseRightButtonUpEvent };
        label.RaiseEvent(down);
        label.RaiseEvent(up);
        var menu = Assert.IsType<ContextMenu>(label.ContextMenu);
        if (menu.IsOpen)
        {
            Assert.True(down.Handled);
            Assert.True(up.Handled);
        }
        return menu;
    }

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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            var canvas = Assert.IsType<Grid>(editor.Parent);
            var primary = Assert.IsType<SolidColorBrush>(window.FindResource("Surface")).Color;
            var frame = Assert.IsType<Border>(window.FindName("RunSplitFrame"));
            Assert.Equal(primary, Assert.IsType<SolidColorBrush>(frame.Background).Color);
            canvas.Measure(new Size(800, 500));
            canvas.Arrange(new Rect(0, 0, 800, 500));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(source));
            var surface = window.FindResource("GraphNodeSurface");
            var card = Assert.Single(VisualDescendants(editor).OfType<Border>(), border =>
                ReferenceEquals(border.DataContext, source) && ReferenceEquals(border.Background, surface));
            Assert.Equal(new Thickness(1.125), card.BorderThickness);
            editor.SelectedItem = source;
            Assert.InRange(frame.TranslatePoint(new Point(frame.ActualWidth, 0), canvas).X, 776, 799);
            Assert.InRange(run.TranslatePoint(new Point(), canvas).Y, 1, 24);
            Assert.True(toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), canvas).X < run.TranslatePoint(new Point(), canvas).X);
            Assert.InRange(run.ActualWidth, 80, 90);
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var play = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("RunPlayIcon"));
            Assert.Equal(FontWeights.Bold, label.FontWeight);
            Assert.True(play.ActualWidth > 0 && play.TranslatePoint(new Point(play.ActualWidth, 0), canvas).X < label.TranslatePoint(new Point(), canvas).X);
            Assert.Equal("Toggle Auto Preview", toggle.ToolTip);
            Assert.Null(toggle.FocusVisualStyle);
            Assert.Null(list.FocusVisualStyle);
            var chrome = Assert.IsType<Border>(toggle.Template.FindName("PreviewChrome", toggle));
            Assert.Equal(primary, Assert.IsType<SolidColorBrush>(chrome.Background).Color);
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
    public Task DebugControlSharesOneRunFrameAndSlidesMenuBelowChevron() => RunOnSta(() =>
    {
        var window = new MainWindow(new WatchFolderPlaceholderPreferences()) { ShowActivated = false };
        try
        {
            window.Show();
            window.UpdateLayout();
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var options = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
            var indicator = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("RunDebugIndicator"));
            var chevron = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("RunOptionsChevron"));
            var frame = Assert.IsType<Border>(window.FindName("RunSplitFrame"));
            var divider = Assert.IsType<Border>(window.FindName("RunSplitDivider"));

            Assert.Equal(34, frame.ActualHeight);
            Assert.True(frame.CornerRadius.TopLeft > 0 && frame.BorderThickness.Left > 0);
            Assert.Equal(new CornerRadius(), divider.CornerRadius);
            Assert.Equal(1, divider.ActualWidth);
            Assert.False(divider.IsHitTestVisible);
            Assert.Equal(Brushes.Transparent, run.Background);
            Assert.Equal(Brushes.Transparent, options.Background);
            Assert.True(options.ActualWidth < 28 && options.Focusable && run.Focusable);
            var left = Assert.IsType<Border>(run.Template.FindName("Segment", run)).CornerRadius;
            var right = Assert.IsType<Border>(options.Template.FindName("Segment", options)).CornerRadius;
            Assert.True(left.TopLeft > 0 && left.BottomLeft > 0 && left.TopRight == 0 && left.BottomRight == 0);
            Assert.True(right.TopRight > 0 && right.BottomRight > 0 && right.TopLeft == 0 && right.BottomLeft == 0);
            Assert.Null(window.FindName("RunDebugOutline"));
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            Assert.Equal(Visibility.Visible, chevron.Visibility);

            var menu = options.ContextMenu;
            var item = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
            var frameBrush = frame.BorderBrush;
            var optionsPlate = Assert.IsType<Border>(options.Template.FindName("Segment", options));
            var runPlate = Assert.IsType<Border>(run.Template.FindName("Segment", run));
            var runBackground = runPlate.Background;
            var optionsBackground = optionsPlate.Background;
            var debugStatus = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
            Assert.Equal(Visibility.Collapsed, debugStatus.Visibility);
            options.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => menu.IsOpen && PresentationSource.FromVisual(menu) is not null && menu.ActualWidth > 0 &&
                Equals(options.Tag, "RunOptionsOpen"));
            Assert.Same(menu.Background, optionsPlate.Background);
            Assert.Same(runBackground, runPlate.Background);
            Assert.Equal(0, optionsPlate.CornerRadius.BottomRight);
            Assert.Equal(0, frame.CornerRadius.BottomRight);
            var menuStart = menu.PointToScreen(new Point());
            var arrowBottom = options.PointToScreen(new Point(0, options.ActualHeight - 1));
            Assert.InRange(menuStart.X - arrowBottom.X, -2, 2);
            Assert.InRange(menuStart.Y - arrowBottom.Y, -1, 1);
            Assert.Equal(PopupAnimation.None, Assert.IsType<Popup>(LogicalTreeHelper.GetParent(menu)).PopupAnimation);
            var menuPlate = Assert.IsType<Border>(menu.Template.FindName("CompactMenuPlate", menu));
            Assert.Equal(0, menuPlate.CornerRadius.TopLeft);
            var slide = Assert.IsType<TranslateTransform>(menuPlate.RenderTransform);
            Assert.Equal(SystemParameters.ClientAreaAnimation, slide.HasAnimatedProperties);
            PumpUntil(window.Dispatcher, () => slide.Y == 0);
            Assert.InRange(menu.ActualHeight, 28, 40);
            Assert.Equal(Color.FromRgb(43, 43, 43), Assert.IsType<SolidColorBrush>(menu.Background).Color);
            Assert.Equal(0, menu.BorderThickness.Left);
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            Assert.Equal(label.FontSize, item.FontSize);
            Assert.Equal(FontWeights.Normal, item.FontWeight);
            var menuRow = Assert.IsType<Border>(item.Template.FindName("DebugMenuRow", item));
            var shortcut = Assert.IsType<TextBlock>(item.Template.FindName("DebugShortcutLabel", item));
            Assert.Equal("Ctrl+Shift+D", shortcut.Text);
            Assert.True(shortcut.IsVisible);
            Assert.Equal(8, menuRow.Padding.Left);
            Assert.Equal(menuRow.Padding.Left, menuRow.Padding.Right);
            var glyph = Assert.IsType<System.Windows.Shapes.Path>(item.Template.FindName("DebugBugGlyph", item));
            var inactiveStroke = glyph.Stroke;
            var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(item);
            var toggleProvider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IToggleProvider>(
                peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle));
            Assert.Equal(System.Windows.Automation.ToggleState.Off, toggleProvider.ToggleState);

            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(System.Windows.Automation.ToggleState.On, toggleProvider.ToggleState);
            Assert.Equal("Debug Mode on", System.Windows.Automation.AutomationProperties.GetItemStatus(options));
            Assert.NotEqual(inactiveStroke, glyph.Stroke);
            Assert.Equal(Visibility.Visible, indicator.Visibility);
            Assert.Equal(Visibility.Collapsed, chevron.Visibility);
            Assert.False(menu.IsOpen);
            PumpUntil(window.Dispatcher, () => frame.CornerRadius.BottomRight == 5);
            Assert.Same(runBackground, runPlate.Background);
            Assert.Same(optionsBackground, optionsPlate.Background);
            Assert.Equal(Color.FromRgb(114, 175, 245), Assert.IsType<SolidColorBrush>(Assert.IsType<System.Windows.Shapes.Path>(indicator).Stroke).Color);
            Assert.Equal(Visibility.Visible, debugStatus.Visibility);
            Assert.Equal("Debug Mode is active", debugStatus.Text);
            Assert.Equal(FontWeights.Bold, debugStatus.FontWeight);
            Assert.Equal(Color.FromRgb(114, 175, 245), Assert.IsType<SolidColorBrush>(debugStatus.Foreground).Color);
            var previewTitle = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            window.UpdateLayout();
            Assert.True(debugStatus.PointToScreen(new Point()).Y < previewTitle.PointToScreen(new Point()).Y);
            Assert.Equal(right.BottomRight, optionsPlate.CornerRadius.BottomRight);
            Assert.Equal(5, frame.CornerRadius.BottomRight);
            Assert.Same(frameBrush, frame.BorderBrush);
            options.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => !item.IsChecked);
            Assert.False(menu.IsOpen);
            Assert.Equal(Visibility.Collapsed, debugStatus.Visibility);
            Assert.Same(runBackground, runPlate.Background);
            Assert.Equal(inactiveStroke, glyph.Stroke);
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            Assert.Equal(Visibility.Visible, chevron.Visibility);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DebugHotkeyRoutesConfiguredShortcutWithoutConsumingTextInput(bool custom) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-hotkey-");
        var hotkeys = Path.Combine(folder.FullName, "hotkeys.json");
        if (custom)
            File.WriteAllText(hotkeys, System.Text.Json.JsonSerializer.Serialize(new
                { DebugMode = new { Key = (int)Key.J, Modifiers = ModifierKeys.Control | ModifierKeys.Shift } }));
        var graph = new WorkflowGraph();
        graph.Add("goto");
        var project = Path.Combine(folder.FullName, "hotkey.ndir");
        ProjectFile.Save(project, graph, new(AutomaticPreview: false, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), hotkeys) { ShowActivated = false };
        var previous = new byte[256];
        Assert.True(GetKeyboardState(previous));
        try
        {
            window.Show();
            window.OpenProject(project);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.UpdateLayout();
            var text = Assert.IsAssignableFrom<TextBox>(VisualDescendants(editor).OfType<TextBox>().First());
            var chevron = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
            var toggle = Assert.IsType<MenuItem>(Assert.Single(chevron.ContextMenu.Items));
            var shortcut = custom ? "Ctrl+Shift+J" : "Ctrl+Shift+D";
            Assert.Equal(shortcut, toggle.InputGestureText);
            Assert.Equal(shortcut, System.Windows.Automation.AutomationProperties.GetAcceleratorKey(toggle));
            Assert.Contains(shortcut, Assert.IsType<string>(chevron.ToolTip));
            var state = (byte[])previous.Clone();
            state[0x10] = state[0x11] = state[0xA0] = state[0xA2] = 0x80;
            Assert.True(SetKeyboardState(state));
            Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, Keyboard.Modifiers);
            var key = custom ? Key.J : Key.D;
            Assert.False(RaiseEditorKey(text, key));
            Assert.False(toggle.IsChecked);
            Assert.True(RaiseEditorKey(chevron, key));
            Assert.True(toggle.IsChecked);
        }
        finally
        {
            Assert.True(SetKeyboardState(previous));
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("Run")]
    [InlineData("Kill")]
    [InlineData("Close")]
    [InlineData("Tab")]
    [InlineData("Conflict")]
    public Task DebugControlRestoresMovedFileAfterRunKillOrClose(string action) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-editor-");
        var inbox = folder.CreateSubdirectory("input").FullName;
        var output = Path.Combine(folder.FullName, "out");
        var path = Path.Combine(folder.FullName, "debug.ndir");
        var sourcePath = Path.Combine(inbox, "arrival.txt");
        var graph = new WorkflowGraph();
        var watched = action is "Kill" or "Close" or "Tab";
        var source = graph.Add(watched ? "watch-folder" : "goto");
        source.Value = inbox;
        var copy = graph.Add("copy");
        copy.Value = output;
        var remove = graph.Add("remove");
        Assert.True(graph.Connect(source.Output, copy.Input));
        Assert.True(graph.Connect(copy.Outputs.Single(port => port.Id == "copied-sources"), remove.Input));
        ProjectFile.Save(path, graph, new(AutomaticPreview: false, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            window.OpenProject(path);
            var chevron = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
            chevron.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(chevron.ContextMenu.IsOpen);
            var toggle = Assert.IsType<MenuItem>(Assert.Single(chevron.ContextMenu.Items));
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            chevron.ContextMenu.IsOpen = false;
            Assert.True(toggle.IsChecked);
            var indicator = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("RunDebugIndicator"));
            Assert.Equal(Visibility.Visible, indicator.Visibility);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            tabs.SelectedIndex = 0;
            Assert.False(toggle.IsChecked);
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            tabs.SelectedIndex = 1;
            Assert.True(toggle.IsChecked);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            if (!watched) File.WriteAllText(sourcePath, "original");
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (watched)
            {
                var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
                PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal) &&
                    status.Text.Contains("Run finished.", StringComparison.Ordinal));
                File.WriteAllText(sourcePath, "original");
            }
            PumpUntil(window.Dispatcher, () => label.Text == (watched ? "Kill" : "Undo") &&
                File.Exists(Path.Combine(output, "arrival.txt")) && !File.Exists(sourcePath));
            if (!watched)
            {
                var undo = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("RunUndoIcon"));
                var play = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("RunPlayIcon"));
                Assert.Equal(Visibility.Visible, undo.Visibility);
                Assert.NotNull(undo.Stroke);
                Assert.Null(undo.Fill);
                Assert.Equal(Visibility.Collapsed, play.Visibility);
                Assert.Equal("Undo Debug Mode file operations", System.Windows.Automation.AutomationProperties.GetName(run));
                Assert.Contains("graph", Assert.IsType<string>(run.ToolTip));
            }
            if (action == "Close") window.Close();
            else if (action == "Tab")
            {
                var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
                menu.Items.OfType<MenuItem>().SelectMany(section => section.Items.OfType<MenuItem>())
                    .Single(item => Equals(item.Tag, "Close")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            else if (action == "Conflict")
            {
                File.WriteAllText(sourcePath, "external");
                window.Close();
                var debugStatus = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
                PumpUntil(window.Dispatcher, () => debugStatus.Text.Contains("Debug restore stopped", StringComparison.Ordinal));
                Assert.False(closed);
                Assert.Equal(2, tabs.Items.Count);
                Assert.Equal("external", File.ReadAllText(sourcePath));
                var preserved = Path.Combine(folder.FullName, "external.txt");
                File.Move(sourcePath, preserved);
                run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("external", File.ReadAllText(preserved));
            }
            else run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => action switch { "Close" => closed, "Tab" => tabs.Items.Count == 1, _ => label.Text == "Run" });
            Assert.Equal("original", File.ReadAllText(sourcePath));
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            if (!closed && action == "Conflict" && File.Exists(sourcePath) && File.ReadAllText(sourcePath) == "external")
                File.Move(sourcePath, Path.Combine(folder.FullName, "external-cleanup.txt"));
            if (!closed) window.Close();
            if (!closed) PumpUntil(window.Dispatcher, () => closed);
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DebugControlReportsCacheFailureAndRecoversAfterRearming(bool watched) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-cache-editor-");
        var inbox = folder.CreateSubdirectory("inbox").FullName;
        var file = Path.Combine(inbox, "large.txt");
        File.WriteAllBytes(file, new byte[2 * 1024 * 1024]);
        var graph = new WorkflowGraph();
        var source = graph.Add(watched ? "watch-folder" : "goto", new Point(45, 65));
        source.Value = inbox;
        var remove = graph.Add("remove", new Point(330, 65));
        if (watched)
        {
            var copy = graph.Add("copy");
            copy.Value = Path.Combine(folder.FullName, "output");
            Assert.True(graph.Connect(source.Output, copy.Input));
            Assert.True(graph.Connect(copy.Outputs.Single(port => port.Id == "copied-sources"), remove.Input));
        }
        else Assert.True(graph.Connect(source.Output, remove.Input));
        var project = Path.Combine(folder.FullName, "Cache limit.ndir");
        ProjectFile.Save(project, graph, new(AutomaticPreview: true, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt", MaxDebugCacheMiB: 1));
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            window.OpenProject(project);
            var options = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
            var autoPreview = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            // Opened projects require explicit authorization even when Auto Preview is saved on.
            autoPreview.IsChecked = true;
            autoPreview.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var toggle = Assert.IsType<MenuItem>(Assert.Single(options.ContextMenu.Items));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
            var icon = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("RunDebugIndicator"));
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            var message = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var blue = Assert.IsType<SolidColorBrush>(icon.Stroke).Color;
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => banner.Visibility == Visibility.Visible && label.Text == "Run");
            Assert.True(run.IsEnabled);
            Assert.True(autoPreview.IsChecked == true);
            Assert.Contains("Max Debug Cache", message.Text);
            Assert.Contains("Max Debug Cache", status.Text);
            Assert.Equal(FontWeights.Bold, status.FontWeight);
            var red = Assert.IsType<SolidColorBrush>(icon.Stroke).Color;
            Assert.True(red.R > red.G && red.R > red.B);
            Assert.Equal(red, Assert.IsType<SolidColorBrush>(status.Foreground).Color);
            Assert.Equal(2 * 1024 * 1024, new FileInfo(file).Length);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "output")));

            options.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => !toggle.IsChecked);
            File.WriteAllText(file, "small enough");
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(blue, Assert.IsType<SolidColorBrush>(icon.Stroke).Color);
            Assert.Equal("Debug Mode is active", status.Text);
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == (watched ? "Kill" : "Undo") && !File.Exists(file));
            Assert.Equal(blue, Assert.IsType<SolidColorBrush>(icon.Stroke).Color);
        }
        finally
        {
            window.Close();
            PumpUntil(window.Dispatcher, () => closed);
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task DebugWatchRollsBackAndReportsFailureOnTerminalErrorOrKillBeforeDelivery(bool killBeforeDelivery, bool conflict) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-watch-failure-");
        var inbox = folder.CreateSubdirectory("input").FullName;
        var output = Path.Combine(folder.FullName, "output");
        var movedInbox = Path.Combine(folder.FullName, "moved");
        var arrival = Path.Combine(inbox, "arrived.txt");
        var copied = Path.Combine(output, "arrived.txt");
        var preserved = Path.Combine(folder.FullName, "external.txt");
        var graph = new WorkflowGraph();
        var source = graph.Add("watch-folder");
        source.Value = inbox;
        var copy = graph.Add("copy");
        copy.Value = output;
        Assert.True(graph.Connect(source.Output, copy.Input));
        if (killBeforeDelivery)
        {
            var remove = graph.Add("remove");
            Assert.True(graph.Connect(copy.Outputs.Single(port => port.Id == "copied-sources"), remove.Input));
        }
        var path = Path.Combine(folder.FullName, "watch.ndir");
        ProjectFile.Save(path, graph, new(AutomaticPreview: true, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt", MaxDebugCacheMiB: 1));
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.OpenProject(path);
            var auto = EnableAutoPreview(window);
            ClickDebugMode(window);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var banner = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("Run finished.", StringComparison.Ordinal));
            if (killBeforeDelivery)
            {
                var staged = Path.Combine(folder.FullName, "large.txt");
                File.WriteAllBytes(staged, new byte[2 * 1024 * 1024]);
                var post = PostWatchArrival(window.Dispatcher, () => File.Move(staged, arrival), copied);
                post.Priority = DispatcherPriority.Inactive;
                try
                {
                    Assert.Equal("Kill", label.Text);
                    Assert.Equal("Debug Mode is active", status.Text);
                    run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(window.Dispatcher, () => label.Text == "Run");
                    Assert.Contains("Max Debug Cache", status.Text);
                    Assert.Contains("Max Debug Cache", banner.Text);
                }
                finally { post.Priority = DispatcherPriority.Background; }
                Assert.Equal(2 * 1024 * 1024, new FileInfo(arrival).Length);
            }
            else
            {
                File.WriteAllText(arrival, "arrival");
                PumpUntil(window.Dispatcher, () => File.Exists(copied) && message.Text.Contains("1 copied", StringComparison.Ordinal));
                if (conflict) File.WriteAllText(copied, "external");
                Directory.Move(inbox, movedInbox);
                PumpUntil(window.Dispatcher, () => label.Text is "Run" or "Undo");
                Assert.Equal(conflict ? "Undo" : "Run", label.Text);
                Assert.Contains("Watch Folder location changed", status.Text);
                Assert.Contains("Watch Folder location changed", banner.Text);
                Assert.Equal("arrival", File.ReadAllText(Path.Combine(movedInbox, "arrived.txt")));
                if (conflict)
                {
                    Assert.Contains("Debug restore stopped", status.Text);
                    Assert.Equal("external", File.ReadAllText(copied));
                    File.Move(copied, preserved);
                    run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(window.Dispatcher, () => label.Text == "Run");
                    Assert.Equal("external", File.ReadAllText(preserved));
                }
            }
            Assert.False(Directory.Exists(output));
            Assert.True(auto.IsChecked == true);
            if (!conflict)
            {
                var red = Assert.IsType<SolidColorBrush>(status.Foreground).Color;
                Assert.True(red.R > red.G && red.R > red.B);
            }
        }
        finally
        {
            if (conflict && File.Exists(copied) && File.ReadAllText(copied) == "external") File.Move(copied, preserved);
            window.Close();
            PumpUntil(window.Dispatcher, () => closed);
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingWatchWaitsForDrainBeforeRemovingTabOrWindow(bool quit) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-close-watch-drain-");
        var inbox = folder.CreateSubdirectory("input").FullName;
        var output = Path.Combine(folder.FullName, "out");
        var graph = new WorkflowGraph();
        var source = graph.Add("watch-folder");
        source.Value = inbox;
        var copy = graph.Add("copy");
        copy.Value = output;
        Assert.True(graph.Connect(source.Output, copy.Input));
        var path = Path.Combine(folder.FullName, "watch.ndir");
        ProjectFile.Save(path, graph, new(AutomaticPreview: true));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.OpenProject(path);
            EnableAutoPreview(window);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("Run finished.", StringComparison.Ordinal));
            var copied = Path.Combine(output, "arrived.txt");
            PostWatchArrival(window.Dispatcher, Path.Combine(inbox, "arrived.txt"), copied);

            // Do not pump between Close and Debug. The worker's drain has not been observed yet.
            if (quit)
            {
                window.Close();
                Assert.False(closed);
                PumpUntil(window.Dispatcher, () => closed);
            }
            else
            {
                ClickAction(window, "Close");
                tabs.SelectedIndex = 0;
                ClickDebugMode(window);
                Assert.Contains("Stop other watchers", status.Text);
                PumpUntil(window.Dispatcher, () => tabs.Items.Count == 1);
                ClickDebugMode(window);
                Assert.Equal("Debug Mode is active", status.Text);
            }
            Assert.Equal("arrival", File.ReadAllText(copied));
        }
        finally
        {
            if (!closed) window.Close();
            PumpUntil(window.Dispatcher, () => closed);
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task CancelingQuitAfterDebugRollbackRequeuesAuthorizedAutoPreview() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-quit-preview-");
        var inbox = folder.CreateSubdirectory("input").FullName;
        var file = Path.Combine(inbox, "source.txt");
        File.WriteAllText(file, "original");
        var output = Path.Combine(folder.FullName, "output");
        var graph = new WorkflowGraph();
        var source = graph.Add("goto");
        source.Value = inbox;
        var copy = graph.Add("copy");
        copy.Value = output;
        Assert.True(graph.Connect(source.Output, copy.Input));
        var path = Path.Combine(folder.FullName, "dirty.ndir");
        ProjectFile.Save(path, graph, new(AutomaticPreview: false, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt")) { ShowActivated = false };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            window.Show();
            window.OpenProject(path);
            var auto = EnableAutoPreview(window); // Also makes the tab dirty.
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 2);
            editor.SelectedItem = editor.Items[0];
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            ClickDebugMode(window);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Undo");
            Assert.True(File.Exists(Path.Combine(output, "source.txt")));
            var owner = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var canceled = false;
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (!window.OwnedWindows.OfType<Window>().Any(dialog => dialog.IsVisible)) return;
                timer.Stop();
                var dialog = ModalTestWindow.GetMessageDialog(window, owner);
                var cancel = Assert.IsType<Button>(dialog.FindName("CancelAction"));
                ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(cancel)).Invoke();
                canceled = true;
            };
            timer.Start();
            try
            {
                window.Close();
                PumpUntil(window.Dispatcher, () => canceled && label.Text == "Run");
            }
            finally { timer.Stop(); }
            Assert.False(closed);
            Assert.True(auto.IsChecked == true);
            Assert.False(Directory.Exists(output));
            Assert.Equal("original", File.ReadAllText(file));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
        }
        finally
        {
            if (!closed)
            {
                ClickAction(window, "Save");
                window.Close();
                PumpUntil(window.Dispatcher, () => closed);
            }
            folder.Delete(recursive: true);
        }
    });

    private static ToggleButton EnableAutoPreview(MainWindow window)
    {
        var auto = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
        auto.IsChecked = true;
        auto.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return auto;
    }

    private static void ClickDebugMode(MainWindow window)
    {
        var options = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
        Assert.IsType<MenuItem>(Assert.Single(options.ContextMenu.Items)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    [Fact]
    public Task WatchRunShowsKillRefreshesWithAutoPreviewOnAndStopsWithoutChangingTabs() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-editor-");
        var inbox = folder.CreateSubdirectory("input");
        var output = Path.Combine(folder.FullName, "out");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output;
            Assert.True(graph.Connect(source.Output, copy.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 2);
            editor.SelectedItem = source;
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Kill" && title.Text == "Watching.");
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.IsPlaceholder));
            PumpUntil(window.Dispatcher, () => title.Text == "Watching..");
            PumpUntil(window.Dispatcher, () => title.Text == "Watching...");
            File.WriteAllText(Path.Combine(inbox.FullName, "arrived.txt"), "arrival");
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "arrived.txt"));
            PumpUntil(window.Dispatcher, () => File.Exists(Path.Combine(output, "arrived.txt")));
            Assert.Equal("arrival", File.ReadAllText(Path.Combine(output, "arrived.txt")));
            Assert.False(File.Exists(Path.Combine(output, "sample.txt")));

            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            menu.Items.OfType<MenuItem>().SelectMany(section => section.Items.OfType<MenuItem>())
                .Single(item => Equals(item.Tag, "New")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("Run", label.Text);
            Assert.NotSame(graph, window.DataContext);
            File.WriteAllText(Path.Combine(inbox.FullName, "other-tab.txt"), "background arrival");
            PumpUntil(window.Dispatcher, () => File.Exists(Path.Combine(output, "other-tab.txt")));
            Assert.Empty(list.Items);
            tabs.SelectedIndex = 0;
            Assert.Equal("Kill", label.Text);
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "other-tab.txt"));
            Assert.Contains(list.Items.Cast<PreviewRow>(), row => row.Name == "sample.txt" && row.IsPlaceholder);
            Assert.True(toggle.IsChecked);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Run" && title.Text == "> Watch Folder");
            File.WriteAllText(Path.Combine(inbox.FullName, "after-kill.txt"), "not copied");
            var stoppedWindow = Task.Delay(TimeSpan.FromMilliseconds(750));
            PumpUntil(window.Dispatcher, () => stoppedWindow.IsCompleted);
            Assert.False(File.Exists(Path.Combine(output, "after-kill.txt")));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task LoopPreviewOnlyRendersEachRemovalOnceAcrossResultAndRemovalSections() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-loop-red-");
        var input = folder.CreateSubdirectory("input");
        var project = Path.Combine(folder.FullName, "Loop.ndir");
        File.WriteAllText(Path.Combine(input.FullName, "a.txt"), "a");
        File.WriteAllText(Path.Combine(input.FullName, "b.txt"), "b");
        var id = Guid.NewGuid();
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input.FullName }),
            new("for-each-in", 0, 0, new(), LoopId: id), new("for-each-metadata", 0, 0, new(), LoopId: id),
            new("remove", 0, 0, new()), new("for-each-out", 0, 0, new() { ["mode"] = "Feedback" }, LoopId: id)],
            [new(0, 1, "files", "items"), new(1, 3, "item", "files"), new(1, 4, "item", "result")]);
        NodeDir.Core.ProjectFile.Save(project, graph, new(FitOnOpen: false));
        var window = new MainWindow();
        try
        {
            window.OpenProject(project);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 5);
            editor.SelectedItem = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[4];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "b.txt"));
            var files = list.Items.Cast<PreviewRow>().Where(row => row.Name is "a.txt" or "b.txt").ToArray();
            Assert.Equal(new[] { "a.txt", "b.txt" }, files.Select(row => row.Name).Order());
            Assert.All(files, row => Assert.True(row.IsRemoved));
            Assert.Equal(2, Directory.GetFiles(input.FullName).Length);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task WatchNotificationsDoNotAuthorizePreviewInAnOpenedProject() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-paused-");
        var inbox = folder.CreateSubdirectory("input");
        var output = Path.Combine(folder.FullName, "out");
        var project = Path.Combine(folder.FullName, "Paused.ndir");
        File.WriteAllText(Path.Combine(inbox.FullName, "before-run.txt"), "already present");
        var graph = new WorkflowGraph();
        var source = graph.Add("watch-folder");
        source.Value = inbox.FullName;
        var copy = graph.Add("copy");
        copy.Value = output;
        Assert.True(graph.Connect(source.Output, copy.Input));
        NodeDir.Core.ProjectFile.Save(project, graph.CaptureData(), new(AutomaticPreview: true, FitOnOpen: false));
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            window.OpenProject(project);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var arrived = Path.Combine(inbox.FullName, "arrived.txt");
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 2);
            editor.SelectedItem = Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[0];
            Assert.False(toggle.IsChecked);
            Assert.False(Directory.Exists(output));

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal));
            var copiedBeforeRun = Path.Combine(output, "before-run.txt");
            PumpUntil(window.Dispatcher, () => File.Exists(copiedBeforeRun));
            Assert.Equal("already present", File.ReadAllText(copiedBeforeRun));
            Assert.Empty(list.Items);
            File.WriteAllText(arrived, "arrival");
            PumpUntil(window.Dispatcher, () => File.Exists(Path.Combine(output, "arrived.txt")));
            var previewWindow = Task.Delay(TimeSpan.FromMilliseconds(750));
            PumpUntil(window.Dispatcher, () => previewWindow.IsCompleted);
            Assert.False(toggle.IsChecked);
            Assert.Empty(list.Items);

            var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "arrived.txt"));
            Assert.True(toggle.IsChecked);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("Parameter")]
    [InlineData("Topology")]
    [InlineData("Undo")]
    [InlineData("Redo")]
    public Task WatchStopsWhenTheExecutableGraphChanges(string edit) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-edit-");
        var inbox = folder.CreateSubdirectory("input");
        var output = Path.Combine(folder.FullName, "out");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output;
            window.ConnectCommand.Execute(((object)source.Output, (object)copy.Input));
            // Put an executable edit on the Redo stack before starting the watcher.
            if (edit == "Redo")
            {
                window.DisconnectCommand.Execute(copy.Input);
                ClickAction(window, "Undo");
            }
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal));

            switch (edit)
            {
                case "Parameter": copy.Value = Path.Combine(folder.FullName, "new-output"); break;
                case "Topology": window.DisconnectCommand.Execute(copy.Input); break;
                default: ClickAction(window, edit); break;
            }
            File.WriteAllText(Path.Combine(inbox.FullName, "stale.txt"), "must not run");
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task WatchShowsBatchOutcomeAndDiagnosticsWithoutRefreshingDisabledPreview() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-outcome-");
        var inbox = folder.CreateSubdirectory("input");
        var output = folder.CreateSubdirectory("out");
        File.WriteAllText(Path.Combine(output.FullName, "arrived.txt"), "existing");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output.FullName;
            Assert.True(graph.Connect(source.Output, copy.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal));
            editor.SelectedItem = source;
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var oldPreview = list.ItemsSource;

            PumpUntil(window.Dispatcher, () => message.Text.Contains("Run finished.", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(inbox.FullName, "arrived.txt"), "arrival");
            PumpUntil(window.Dispatcher, () => message.Text.Contains("1 skipped", StringComparison.Ordinal));
            Assert.Contains("Run finished.", message.Text);
            Assert.Contains("arrived.txt", message.Text);
            Assert.Contains("already exists", message.Text);
            Assert.Same(oldPreview, list.ItemsSource);
            Assert.StartsWith("Watching", title.Text);
            Assert.False(toggle.IsChecked);

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.Contains("already exists", message.Text);
            Assert.Equal("existing", File.ReadAllText(Path.Combine(output.FullName, "arrived.txt")));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task WatchKeepsCompletedBatchWhenKillPrecedesDispatcherDelivery() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-immediate-kill-");
        var inbox = folder.CreateSubdirectory("input");
        var output = folder.CreateSubdirectory("out");
        var copied = Path.Combine(output.FullName, "arrived.txt");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output.FullName;
            Assert.True(graph.Connect(source.Output, copy.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 2);
            editor.SelectedItem = source;
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal) &&
                message.Text.Contains("Run finished.", StringComparison.Ordinal));
            // Replace the startup batch's queued refresh before holding the arrival's post.
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.IsPlaceholder));
            var oldPreview = list.ItemsSource;

            var completed = PostWatchArrival(window.Dispatcher, Path.Combine(inbox.FullName, "arrived.txt"), copied);
            Assert.Equal(DispatcherOperationStatus.Pending, completed.Status);
            completed.Priority = DispatcherPriority.Inactive;
            Assert.DoesNotContain("1 copied", message.Text);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.Contains("Run finished.", message.Text);
            Assert.Contains("1 copied", message.Text);
            Assert.Same(oldPreview, list.ItemsSource);
            Assert.Equal("arrival", File.ReadAllText(copied));

            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            const string batchLine = "Copy (node 2): 1 copied.";
            Assert.Contains("Watching.", TerminalText(terminal));
            Assert.Equal(1, TerminalText(terminal).Split(batchLine).Length - 1);

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal));
            completed.Priority = DispatcherPriority.Background;
            PumpUntil(window.Dispatcher, () => completed.Status == DispatcherOperationStatus.Completed);
            Assert.DoesNotContain("1 copied", message.Text);
            Assert.DoesNotContain(batchLine, TerminalText(terminal));
            Assert.DoesNotContain("Run stopped.", TerminalText(terminal));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("Parameter", false)]
    [InlineData("Parameter", true)]
    [InlineData("Undo", false)]
    [InlineData("Undo", true)]
    public Task WatchDiscardsUndeliveredBatchWhenTheExecutableGraphChanges(string edit, bool killFirst) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-stale-batch-");
        var inbox = folder.CreateSubdirectory("input");
        var output = Path.Combine(folder.FullName, "out");
        var copied = Path.Combine(output, "arrived.txt");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output;
            window.ConnectCommand.Execute(((object)source.Output, (object)copy.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 2);
            editor.SelectedItem = source;
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal) &&
                list.Items.Cast<PreviewRow>().Any(row => row.IsPlaceholder) && message.Text.Contains("Run finished.", StringComparison.Ordinal));

            var completed = PostWatchArrival(window.Dispatcher, Path.Combine(inbox.FullName, "arrived.txt"), copied);
            Assert.Equal(DispatcherOperationStatus.Pending, completed.Status);
            completed.Priority = DispatcherPriority.Inactive;
            Assert.DoesNotContain("1 copied", message.Text);
            if (killFirst)
                run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (edit == "Undo")
                ClickAction(window, "Undo");
            else
                copy.Value = Path.Combine(folder.FullName, "new-output");

            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.DoesNotContain("1 copied", message.Text);
            Assert.Contains("stopped because the graph changed", message.Text);
            completed.Priority = DispatcherPriority.Background;
            PumpUntil(window.Dispatcher, () => completed.Status == DispatcherOperationStatus.Completed);
            Assert.DoesNotContain("1 copied", message.Text);
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            Assert.Contains("stopped because the graph changed", TerminalText(terminal));
            Assert.DoesNotContain("1 copied", TerminalText(terminal));
            Assert.Equal("arrival", File.ReadAllText(copied));
            if (edit == "Undo")
            {
                var previewWindow = Task.Delay(TimeSpan.FromMilliseconds(750));
                PumpUntil(window.Dispatcher, () => previewWindow.IsCompleted);
                Assert.Empty(list.Items);
            }
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task BackgroundWatchKeepsThrowMessageErrorWithoutReplayingIt() => RunOnSta(() =>
    {
        const string error = "Background arrival rejected";
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-background-notice-");
        var inbox = folder.CreateSubdirectory("input");
        var output = folder.CreateSubdirectory("out");
        var copied = Path.Combine(output.FullName, "arrived.txt");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var copy = graph.Add("copy");
            copy.Value = output.FullName;
            var notice = graph.Add("throw-message");
            notice.Fields.Single(field => field.Definition.Id == "severity").SelectedChoiceIndex = 2;
            notice.Fields.Single(field => field.Definition.Id == "message").Value = error;
            Assert.True(graph.Connect(source.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, notice.Input));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal));
            ClickAction(window, "New");
            Assert.NotSame(graph, window.DataContext);

            var completed = PostWatchArrival(window.Dispatcher, Path.Combine(inbox.FullName, "arrived.txt"), copied);
            PumpUntil(window.Dispatcher, () => completed.Status == DispatcherOperationStatus.Completed);
            Assert.DoesNotContain(error, message.Text);
            Assert.Equal(Visibility.Collapsed, banner.Visibility);
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            Assert.Empty(TerminalText(terminal));
            File.Delete(copied);

            tabs.SelectedIndex = 0;
            Assert.Same(graph, window.DataContext);
            Assert.False(toggle.IsChecked);
            Assert.Contains("Node errors: 1.", message.Text);
            Assert.Contains("ERROR: " + error, message.Text);
            var transcript = TerminalText(terminal);
            Assert.Contains("ERROR: " + error, transcript);
            Assert.Contains("Run finished with errors.", transcript);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.Contains("ERROR: " + error, message.Text);
            Assert.Equal(transcript + "Run stopped." + Environment.NewLine, TerminalText(terminal));
            Assert.Equal(Visibility.Collapsed, banner.Visibility);
            Assert.False(File.Exists(copied));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RunSummaryExplainsAnUnusedOutputPortError(bool watching) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-run-port-error-");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences());
        var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
        var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "sample.txt"), "sample");
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add(watching ? "watch-folder" : "goto");
            source.Value = folder.FullName;
            var set = graph.Add("set-attribute");
            set.Fields.Single(field => field.Definition.Id == "attribute").Value = "Month";
            set.Fields.Single(field => field.Definition.Id == "type").Value = "Number";
            set.Value = "12";
            var read = graph.Add("read-attribute");
            read.Fields.Single(field => field.Definition.Id == "attribute").Value = "Month";
            read.Fields.Single(field => field.Definition.Id == "type").Value = "String";
            Assert.True(graph.Connect(source.Output, set.Input));
            Assert.True(graph.Connect(set.Output, read.Input));
            if (!watching)
            {
                var options = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
                var debug = Assert.IsType<MenuItem>(Assert.Single(options.ContextMenu.Items));
                debug.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.True(debug.IsChecked);
            }

            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("Run finished.", StringComparison.Ordinal));
            Assert.Contains("Node errors: 1.", message.Text);
            Assert.Contains("Attribute 'Month' on 'sample.txt' is not String.", message.Text);
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            Assert.Contains("Read Attribute (node 3) / ", TerminalText(terminal));
            Assert.Contains("Attribute 'Month' on 'sample.txt' is not String.", TerminalText(terminal));
            Assert.Contains("Run finished with errors.", TerminalText(terminal));
        }
        finally
        {
            if (label.Text == "Kill")
            {
                run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(window.Dispatcher, () => label.Text == "Run");
            }
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    private static DispatcherOperation PostWatchArrival(Dispatcher dispatcher, string arrival, string copied) =>
        PostWatchArrival(dispatcher, () => File.WriteAllText(arrival, "arrival"), copied);

    private static DispatcherOperation PostWatchArrival(Dispatcher dispatcher, Action arrive, string copied)
    {
        // Wait for the worker's completed-batch post without pumping the dispatcher.
        var posted = new TaskCompletionSource<DispatcherOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherHookEventHandler onPosted = (_, e) =>
        {
            if (!dispatcher.CheckAccess() && e.Operation.Priority == DispatcherPriority.Background && File.Exists(copied))
                posted.TrySetResult(e.Operation);
        };
        dispatcher.Hooks.OperationPosted += onPosted;
        try
        {
            arrive();
            return posted.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
        finally { dispatcher.Hooks.OperationPosted -= onPosted; }
    }

    [Fact]
    public Task WatchRefreshesPreviewOnRemovalWithoutRunningTheBranch() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-delete-");
        var inbox = folder.CreateSubdirectory("input");
        var removed = Path.Combine(inbox.FullName, "removed.txt");
        var survivor = Path.Combine(inbox.FullName, "survivor.txt");
        var output = Path.Combine(folder.FullName, "out");
        File.WriteAllText(removed, "remove");
        File.WriteAllText(survivor, "keep");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"));
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var properties = graph.Add("read-property");
            properties.Fields.Single(field => field.Definition.Id == "value").Value = "System.Size";
            properties.Fields.Single(field => field.Definition.Id == "attribute").Value = "Bytes";
            properties.Fields.Single(field => field.Definition.Id == "type").Value = "Number";
            var copy = graph.Add("copy");
            copy.Value = output;
            Assert.True(graph.Connect(source.Output, properties.Input));
            Assert.True(graph.Connect(properties.Output, copy.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 3);
            editor.SelectedItem = properties;
            var toggle = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            bool Has(string name) => list.Items.Cast<PreviewRow>().Any(row => row.Name == name);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => Has("removed.txt") && message.Text.Contains("2 copied", StringComparison.Ordinal));
            var copiedSurvivor = Path.Combine(output, "survivor.txt");
            File.Delete(copiedSurvivor);
            File.Delete(removed);
            PumpUntil(window.Dispatcher, () => !Has("removed.txt") && Has("survivor.txt") && Has("sample.txt"));
            Assert.Equal(" ( Bytes = 4 )", Assert.Single(list.Items.Cast<PreviewRow>(), row => row.Name == "survivor.txt").Suffix);
            File.AppendAllText(survivor, " more");
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "survivor.txt" && row.Suffix == " ( Bytes = 9 )"));
            Assert.False(File.Exists(copiedSurvivor));
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            File.Delete(survivor);
            var previewWindow = Task.Delay(TimeSpan.FromMilliseconds(750));
            PumpUntil(window.Dispatcher, () => previewWindow.IsCompleted);
            Assert.True(Has("survivor.txt"));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => !Has("survivor.txt") && Has("sample.txt"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            Assert.Equal(NodeKind.FilterByExtension, Assert.Single(second.Nodes).Definition.Id);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 1);
            editor.SelectedItem = second.Nodes[0];
            Click("Undo");
            Assert.Empty(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            tabs.SelectedIndex = 0;
            Assert.Same(initial, window.DataContext);
            Assert.Equal(4, initial.Nodes.Count);
            tabs.SelectedIndex = 1;
            Click("Redo");
            Assert.Equal(NodeKind.FilterByExtension, Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Definition.Id);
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var node = Current().Add(NodeKind.FilterByExtension);
            editor.SelectedItems!.Add(node);
            ClickAction(window, "Copy");
            var edit = Assert.IsType<MenuItem>(Assert.IsType<Menu>(window.FindName("MainMenu")).Items[1]);
            Assert.Equal(new[] { "Copy", "Paste", "Undo", "Redo", "Collapse", "Fit", "Preferences", "VisualScheme", "Hotkeys" },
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var first = Current().Add(NodeKind.FilterByExtension, new Point(120, 120));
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
            var target = Current().Add(NodeKind.FilterByExtension);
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            editor.SelectedItems!.Add(graph.Add(NodeKind.FilterByExtension));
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
            Assert.Equal(3, move.Fields.Count);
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
            Assert.Equal(3, restoredMove.Fields.Count);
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
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            graph.Connect(source.Output, extensionFilter.Input);
            ProjectFile.Save(path, graph, new(true, true));
            window.OpenProject(path);
            window.OpenProject(path);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            Assert.Equal(2, tabs.Items.Count);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
    public Task TopBandAlignsCaptionMenuAndTabsOnOneSurface() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            window.UpdateLayout();
            var title = Assert.IsType<DockPanel>(window.FindName("TitleBar"));
            var icon = Assert.IsType<Image>(window.FindName("CaptionIcon"));
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var file = Assert.IsType<MenuItem>(menu.Items[0]);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var selected = Assert.IsType<ListBoxItem>(tabs.ItemContainerGenerator.ContainerFromIndex(0));
            var tab = Assert.IsType<Border>(selected.Template.FindName("Tab", selected));
            Assert.Same(title.Background, menu.Background);
            Assert.Same(title.Background, tabs.Background);
            var left = icon.TranslatePoint(new Point(), window).X;
            Assert.InRange(Math.Abs(left - file.TranslatePoint(new Point(file.Padding.Left, 0), window).X), 0, 1);
            Assert.InRange(Math.Abs(left - tab.TranslatePoint(new Point(tab.Padding.Left, 0), window).X), 0, 1);
            Assert.Equal(new Thickness(0), tab.BorderThickness);
            Assert.Same(window.FindResource("SurfaceHover"), tab.Background);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task MainDropdownUsesCompactRowsAndKeepsShortcutText() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var file = Assert.IsType<MenuItem>(menu.Items[0]);
            file.IsSubmenuOpen = true;
            var save = ActionItem(window, "Save");
            PumpUntil(window.Dispatcher, () => save.IsVisible && save.ActualHeight > 0);
            var popup = Assert.IsType<Popup>(file.Template.FindName("PART_Popup", file));
            var plate = Assert.IsType<Border>(popup.Child);
            Assert.Same(window.FindResource("CompactMenuSurface"), plate.Background);
            Assert.Equal(new CornerRadius(8), plate.CornerRadius);
            Assert.Equal(30, save.ActualHeight);
            Assert.Equal(new Thickness(8, 0, 8, 0), save.Padding);
            var shortcut = Assert.IsType<TextBlock>(save.Template.FindName("ShortcutLabel", save));
            Assert.False(string.IsNullOrEmpty(save.InputGestureText));
            Assert.Equal(save.InputGestureText, shortcut.Text);
            file.IsSubmenuOpen = false;
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PaletteConnectsPendingOutputToFirstCompatibleInputInOneUndoStep() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var first = graph.Add(NodeKind.GoTo, new Point(-900, 90));
            var source = graph.Add("add", new Point(70, 90));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var connector = BoundConnector(editor, source.Output);
            editor.ViewportLocation = new Point(-1000, 0);
            Assert.True(editor.MoveFocus(FocusNavigationDirection.Next));
            Assert.Same(first, Assert.IsType<ItemContainer>(Keyboard.FocusedElement).Content);
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(source));
            editor.SelectedItem = source;
            Assert.True(container.Focus());
            WithUnmodifiedInput(() => Assert.True(RaiseEditorKey(container, Key.Tab)));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            PumpUntil(window.Dispatcher, () => search.IsKeyboardFocused);
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Escape));
            ResetCanvasViewport(editor);
            ClickCanvas(connector);
            Assert.True(connector.IsPendingConnection);
            var viewport = editor.ViewportLocation;
            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            var hwnd = ((HwndSource)PresentationSource.FromVisual(editor)!).Handle;
            SendUnmodifiedTab(hwnd);
            Assert.True(popup.IsOpen);
            Assert.True(connector.IsPendingConnection);
            Assert.True(Assert.Single(VisualDescendants(editor).OfType<PendingConnection>()).IsVisible);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(search.IsKeyboardFocused, $"Focused: {Keyboard.FocusedElement}; popup visible: {search.IsVisible}; editor active: {window.IsActive}");
            Assert.Same(source, editor.SelectedItem);
            Assert.Equal(viewport, editor.ViewportLocation);
            var keyboardHwnd = GetFocus();
            Assert.NotEqual(0, keyboardHwnd);
            foreach (var letter in "multiply")
                SendMessage(keyboardHwnd, 0x0102 /* WM_CHAR */, letter, 1);
            Assert.Equal("multiply", search.Text);
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Enter));

            var inserted = Assert.Single(graph.Nodes, node => node.Definition.Id == "multiply");
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Same(inserted, editor.SelectedItem);
            Assert.Same(inserted, Assert.IsType<ItemContainer>(Keyboard.FocusedElement).Content);
            Assert.Equal(viewport, editor.ViewportLocation);
            Assert.False(connector.IsPendingConnection);
            var wire = Assert.Single(graph.Links);
            Assert.Same(source.Output, wire.From);
            Assert.Same(inserted.Inputs[0], wire.To);
            ClickAction(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(new[] { "goto", "add" }, restored.Nodes.Select(node => node.Definition.Id));
            Assert.Empty(restored.Links);
            ClickAction(window, "Redo");
            var redone = Assert.IsType<WorkflowGraph>(window.DataContext);
            var restoredNode = Assert.Single(redone.Nodes, node => node.Definition.Id == "multiply");
            Assert.Same(restoredNode.Inputs[0], Assert.Single(redone.Links).To);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task NativeTabFromSortCheckboxFocusesPaletteSearchWithoutMovingViewport() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var sort = graph.Add(NodeKind.Sort, new Point(110, 90));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = sort;
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(sort));
            var checkbox = Assert.Single(VisualDescendants(container).OfType<CheckBox>(), box => box.IsVisible);
            var property = Assert.Single(VisualDescendants(container).OfType<NodeParameterTextBox>(), box => box.IsVisible);
            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var hwnd = ((HwndSource)PresentationSource.FromVisual(editor)!).Handle;

            Assert.True(property.Focus());
            SendUnmodifiedTab(hwnd);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(popup.IsOpen);

            Assert.True(checkbox.Focus());
            Assert.Same(checkbox, Keyboard.FocusedElement);
            var viewport = (editor.ViewportLocation, editor.ViewportZoom);
            SendUnmodifiedTab(hwnd);
            Assert.True(popup.IsOpen);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(search.IsKeyboardFocused, $"Focused: {Keyboard.FocusedElement}");
            var keyboardHwnd = GetFocus();
            Assert.NotEqual(0, keyboardHwnd);
            foreach (var letter in "multiply")
                SendMessage(keyboardHwnd, 0x0102 /* WM_CHAR */, letter, 1);
            Assert.Equal("multiply", search.Text);
            Assert.Equal(viewport, (editor.ViewportLocation, editor.ViewportZoom));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OutputClickArmsNativePendingWireAndInputClickCompletesIt() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var a = graph.Add("add", new Point(70, 90));
            var b = graph.Add("multiply", new Point(380, 90));
            var invalid = graph.Add("sort", new Point(650, 90));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, a.Output);
            var input = BoundConnector(editor, b.Inputs[0]);
            var wrongType = BoundConnector(editor, invalid.Input);
            var pending = Assert.Single(VisualDescendants(editor).OfType<PendingConnection>());

            MoveMouseTo(output);
            MouseButtonInput(output, MouseButton.Left, pressed: true);
            Assert.Equal(MouseButtonState.Pressed, Mouse.LeftButton);
            Assert.True(output.IsPendingConnection);
            Assert.True(output.IsMouseCaptured);
            MouseButtonInput(output, MouseButton.Left, pressed: false);
            Assert.True(output.IsPendingConnection);
            Assert.True(pending.IsVisible);
            Assert.False(editor.IsMouseCaptureWithin);
            pending.TargetAnchor = pending.SourceAnchor + new Vector(100, -40);
            window.UpdateLayout();
            var looseWire = Assert.Single(VisualDescendants(pending).OfType<Nodify.Connection>());
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(editor.ActualWidth), (int)Math.Ceiling(editor.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(editor);
            Assert.Equal(output.Anchor, pending.SourceAnchor);
            Assert.Equal(1, looseWire.Opacity);
            Assert.Equal(new[] { 1.5, 1.8 }, looseWire.StrokeDashArray.ToArray());
            Assert.Equal(PenLineCap.Round, looseWire.StrokeDashCap);
            var expectedStart = pending.SourceAnchor + new Vector(5.5, 0);
            var bounds = looseWire.RenderedGeometry.Bounds;
            Assert.InRange(Math.Abs(bounds.Left - expectedStart.X), 0, 0.01);
            Assert.InRange(Math.Abs(bounds.Bottom - expectedStart.Y), 0, 0.01);
            ClickCanvas(wrongType);
            Assert.True(output.IsPendingConnection);
            Assert.Empty(graph.Links);
            ClickCanvas(input);
            var wire = Assert.Single(graph.Links);
            Assert.Same(a.Output, wire.From);
            Assert.Same(b.Inputs[0], wire.To);
            Assert.False(output.IsPendingConnection);
            Assert.False(pending.IsVisible);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task WireDragStillCompletesOnFirstRelease() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var a = graph.Add("add", new Point(70, 90));
            var b = graph.Add("multiply", new Point(380, 90));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, a.Output);
            var input = BoundConnector(editor, b.Inputs[1]);
            MoveMouseTo(output);
            MouseButtonInput(output, MouseButton.Left, pressed: true);
            Assert.True(output.IsMouseCaptured);
            MoveMouseTo(input);
            MouseButtonInput(output, MouseButton.Left, pressed: false);

            Assert.Same(b.Inputs[1], Assert.Single(graph.Links).To);
            Assert.False(output.IsPendingConnection);
            Assert.False(editor.IsMouseCaptureWithin);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PaletteWaitsForLeftReleaseWithoutTakingCanvasCapture(bool onOutput) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var source = graph.Add("add", new Point(70, 90));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, source.Output);
            var origin = onOutput ? (FrameworkElement)output : editor;
            MoveMouseTo(origin);
            MouseButtonInput(origin, MouseButton.Left, pressed: true);
            Assert.True(editor.IsMouseCaptureWithin);
            Assert.Equal(onOutput, output.IsPendingConnection);

            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            WithUnmodifiedInput(() => Assert.True(RaiseEditorKey(origin, Key.Tab)));
            Assert.False(popup.IsOpen);
            Assert.False(output.IsPendingConnection);
            if (!onOutput)
                Assert.True(editor.IsSelecting);

            MouseButtonInput(origin, MouseButton.Left, pressed: false);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            PumpUntil(window.Dispatcher, () => popup.IsOpen && search.IsKeyboardFocused);
            Assert.Equal(onOutput, output.IsPendingConnection);
            search.Text = "multiply";
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Enter));
            Assert.False(popup.IsOpen);
            Assert.Contains(graph.Nodes, node => node.Definition.Id == "multiply");
            if (onOutput)
                Assert.Same(source.Output, Assert.Single(graph.Links).From);
            else
                Assert.Empty(graph.Links);
            Assert.False(editor.IsSelecting);
            Assert.False(editor.IsMouseCaptureWithin);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task RightPressCancelsLooseWireAndStartsNativePan() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var node = graph.Add("add", new Point(70, 90));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, node.Output);
            ClickCanvas(output);
            Assert.True(output.IsPendingConnection);

            MoveMouseTo(editor);
            MouseButtonInput(editor, MouseButton.Right, pressed: true);
            Assert.False(output.IsPendingConnection);
            Assert.True(editor.IsPanning);
            Assert.True(editor.IsMouseCaptureWithin);
            var before = editor.ViewportLocation;
            MoveMouseTo(editor, new Point(editor.ActualWidth / 2 + 60, editor.ActualHeight / 2 + 30));
            Assert.NotEqual(before, editor.ViewportLocation);
            MouseButtonInput(editor, MouseButton.Right, pressed: false);
            Assert.False(editor.IsPanning);
            Assert.False(editor.IsMouseCaptureWithin);
            Assert.Empty(graph.Links);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PendingWireCancelsOnEscapeBackgroundAndSourceDeletion() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var node = graph.Add("add", new Point(70, 90));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, node.Output);
            var pending = Assert.Single(VisualDescendants(editor).OfType<PendingConnection>());

            ClickCanvas(output);
            Assert.True(RaiseEditorKey(output, Key.Escape));
            Assert.False(pending.IsVisible);
            Assert.False(output.IsPendingConnection);

            ClickCanvas(output);
            ClickCanvas(editor);
            Assert.False(pending.IsVisible);
            Assert.False(output.IsPendingConnection);

            ClickCanvas(output);
            Assert.True(output.IsPendingConnection);
            graph.Remove(node);
            Assert.False(pending.IsVisible);
            Assert.False(output.IsPendingConnection);
            Assert.Empty(graph.Links);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task StartingAnotherNativeWireReplacesTheLooseWire() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var a = graph.Add("add", new Point(70, 90));
            var b = graph.Add("add", new Point(380, 90));
            ResetCanvasViewport(editor);
            var first = BoundConnector(editor, a.Output);
            var second = BoundConnector(editor, b.Output);
            var pending = Assert.Single(VisualDescendants(editor).OfType<PendingConnection>());

            ClickCanvas(first);
            Assert.True(first.IsPendingConnection);
            second.BeginConnecting(); // The same native entry point used by connection keyboard gestures.
            Assert.False(first.IsPendingConnection);
            Assert.True(second.IsPendingConnection);
            Assert.True(pending.IsVisible);
            Assert.Same(b.Output, pending.Source);
            Assert.Empty(graph.Links);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task IncompatiblePaletteNodeInsertsUnconnectedAndClearsPendingOutput() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var node = graph.Add("add", new Point(70, 90));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, node.Output);
            ClickCanvas(output);
            WithUnmodifiedInput(() => Assert.True(RaiseEditorKey(output, Key.Tab)));
            Choose("sort", "Sort");
            Assert.False(output.IsPendingConnection);
            Assert.Empty(graph.Links);
            Assert.Contains(graph.Nodes, item => item.Definition.Id == "sort");

            WithUnmodifiedInput(() => Assert.True(RaiseEditorKey(editor, Key.Tab)));
            Choose("multiply", "Multiply");
            Assert.Contains(graph.Nodes, item => item.Definition.Id == "multiply");
            Assert.Empty(graph.Links);

            void Choose(string query, string label)
            {
                PumpUntil(window.Dispatcher, () => search.IsKeyboardFocused);
                search.Text = query;
                ClickPaletteRow(Assert.IsType<ListBox>(window.FindName("NodeMatches")), label);
            }
        }
        finally
        {
            ClickAction(window, "Undo");
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task PendingWireAndPaletteTransferDoNotCrossProjectOrSubnetNavigation() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var root = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var rootTab = tabs.SelectedItem;
            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            var source = root.Add("add", new Point(70, 90));
            var subnet = root.AddSaved(SubnetTemplate.Move(), new Vector(380, 90));
            var child = Assert.IsType<WorkflowGraph>(subnet.Network);
            var inner = child.Add("add", new Point(70, 420));
            ResetCanvasViewport(editor);
            var output = BoundConnector(editor, source.Output);

            ClickCanvas(output);
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(subnet));
            container.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            Assert.Same(child, window.DataContext);
            Assert.False(output.IsPendingConnection);

            var innerOutput = BoundConnector(editor, inner.Output);
            innerOutput.BeginConnecting();
            Assert.True(RaiseEditorKey(innerOutput, Key.Escape));
            Assert.False(innerOutput.IsPendingConnection);
            Assert.Same(child, window.DataContext); // Escape cancels before leaving the subnet.
            innerOutput.BeginConnecting();
            var back = Assert.IsType<Button>(window.FindName("SubnetBackButton"));
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(root, window.DataContext);
            Assert.False(innerOutput.IsPendingConnection);

            output = BoundConnector(editor, source.Output);
            output.BeginConnecting();
            ClickAction(window, "New");
            Assert.NotSame(root, window.DataContext);
            Assert.False(output.IsPendingConnection);

            var otherTab = tabs.SelectedItem;
            tabs.SelectedItem = rootTab;
            output = BoundConnector(editor, source.Output);
            output.BeginConnecting();
            window.OpenNodePalette(new Point(270, 200));
            Assert.True(popup.IsOpen);
            tabs.SelectedItem = otherTab;
            Assert.False(popup.IsOpen);
            tabs.SelectedItem = rootTab;
            window.OpenNodePalette(new Point(270, 200));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            PumpUntil(window.Dispatcher, () => search.IsKeyboardFocused);
            search.Text = "multiply";
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Enter));
            Assert.Contains(root.Nodes, item => item.Definition.Id == "multiply");
            Assert.Empty(root.Links);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task CancellingPaletteDoesNotReuseTransferredWireOnNextInsertion() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var source = graph.Add("add", new Point(70, 90));
            var output = BoundConnector(editor, source.Output);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            output.BeginConnecting();
            window.OpenNodePalette(new Point(270, 200));
            PumpUntil(window.Dispatcher, () => search.IsKeyboardFocused);
            search.Text = "multiply";
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Escape));
            Assert.True(popup.IsOpen); // Keep existing Escape behavior while a query is present.
            Assert.Empty(search.Text);
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Escape));
            Assert.False(popup.IsOpen);
            Assert.False(output.IsPendingConnection);
            Assert.Single(graph.Nodes);

            window.OpenNodePalette(new Point(270, 200));
            PumpUntil(window.Dispatcher, () => search.IsKeyboardFocused);
            search.Text = "multiply";
            Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search)!, Key.Enter));
            Assert.Contains(graph.Nodes, item => item.Definition.Id == "multiply");
            Assert.Empty(graph.Links);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    private static void ResetCanvasViewport(NodifyEditor editor)
    {
        editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        editor.ViewportZoom = 1;
        editor.ViewportLocation = default;
        editor.UpdateLayout();
    }

    private static void ClickCanvas(FrameworkElement target)
    {
        MoveMouseTo(target);
        MouseButtonInput(target, MouseButton.Left, pressed: true);
        MouseButtonInput(target, MouseButton.Left, pressed: false);
    }

    private static void MoveMouseTo(FrameworkElement target) => MoveMouseTo(target, new(target.ActualWidth / 2, target.ActualHeight / 2));

    private static void MoveMouseTo(FrameworkElement target, Point point)
    {
        // Use an HWND mouse move so Nodify's real mouse device sees graph-space coordinates.
        // Temporary native capture activates WPF input without moving the desktop cursor.
        var source = (HwndSource)PresentationSource.FromVisual(target)!;
        if (Mouse.PrimaryDevice.ActiveSource != source)
            SetCapture(source.Handle);
        var device = source.CompositionTarget!.TransformToDevice.Transform(target.TranslatePoint(point, (UIElement)source.RootVisual));
        SendMessage(source.Handle, 0x0200 /* WM_MOUSEMOVE */, 0, PackPoint(device));
    }

    private static void MouseButtonInput(FrameworkElement target, MouseButton button, bool pressed)
    {
        var key = button switch
        {
            MouseButton.Left => 1,
            MouseButton.Right => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
        WithUnmodifiedInput(() =>
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button)
                { RoutedEvent = pressed ? Mouse.PreviewMouseDownEvent : Mouse.PreviewMouseUpEvent };
            Assert.Equal(pressed ? MouseButtonState.Pressed : MouseButtonState.Released, args.ButtonState);
            target.RaiseEvent(args);
            if (!args.Handled)
            {
                args.RoutedEvent = pressed ? Mouse.MouseDownEvent : Mouse.MouseUpEvent;
                target.RaiseEvent(args);
            }
        }, key, pressed);
        if (Mouse.Captured is null)
            ReleaseCapture();
    }

    private static void SendUnmodifiedTab(nint hwnd) => WithUnmodifiedInput(() =>
    {
        SendMessage(hwnd, 0x0100 /* WM_KEYDOWN */, 0x09 /* VK_TAB */, 0x000F0001);
        SendMessage(hwnd, 0x0101 /* WM_KEYUP */, 0x09 /* VK_TAB */, unchecked((int)0xC00F0001));
    });

    private static void WithUnmodifiedInput(Action dispatch, int button = 0, bool pressed = false)
    {
        var original = new byte[256];
        Assert.True(GetKeyboardState(original));
        // Keep the simulated button state between events, but never inherit physical modifiers.
        if (button != 0)
            original[button] = pressed ? (byte)0x80 : (byte)0;
        var input = (byte[])original.Clone();
        Array.Clear(input, 0x10 /* VK_SHIFT */, 3); // Shift, Control, Alt
        Array.Clear(input, 0x5B /* VK_LWIN */, 2);
        Array.Clear(input, 0xA0 /* VK_LSHIFT */, 6); // Left/right Shift, Control, Alt
        Assert.True(SetKeyboardState(input));
        try { dispatch(); }
        finally { Assert.True(SetKeyboardState(original)); }
    }


    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState(byte[] keys);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keys);

    private static Connector BoundConnector(NodifyEditor editor, NodePort port)
    {
        editor.UpdateLayout();
        var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(port.Node));
        return Assert.Single(VisualDescendants(container).OfType<Connector>(), connector => ReferenceEquals(connector.DataContext, port));
    }

    private static bool RaiseEditorKey(UIElement origin, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(origin)!, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        origin.RaiseEvent(args);
        return args.Handled;
    }

    [Theory]
    [InlineData("Contains", "contains", false)]
    [InlineData("Starts With", "starts-with", false)]
    [InlineData("Ends With", "ends-with", false)]
    [InlineData("Regex Match", "regex-match", false)]
    [InlineData("Attribute to Value", "attribute-to-value", false)]
    [InlineData("Has Attribute", "has-attribute", false)]
    [InlineData("Default Attribute", "default-attribute", false)]
    [InlineData("Split by Attribute Presence", "template:split-by-attribute-presence", true)]
    [InlineData("Rename Attribute", "rename-attribute", false)]
    [InlineData("Any True", "any-true", false)]
    [InlineData("All True", "template:all-true", true)]

    [InlineData("Is Blank", "template:is-blank", true)]
    [InlineData("Replace Text", "replace-text", false)]
    [InlineData("Open With", "open-with", false)]
    [InlineData("Replace Match", "replace-match", false)]
    [InlineData("Regex Replace", "regex-replace", false)]
    [InlineData("Prepend Text", "template:prepend-text", true)]
    [InlineData("Append Text", "template:append-text", true)]
    [InlineData("Trim Whitespace", "template:trim-whitespace", true)]
    [InlineData("Edit JSON", "edit-json", false)]
    [InlineData("Extract JSON Field", "extract-json-field", false)]
    [InlineData("Validate JSON", "validate-json", false)]
    [InlineData("Edit JSON File", "template:edit-json-file", true)]
    [InlineData("Check JSON Syntax", "template:check-json-syntax", true)]
    public Task PaletteInsertsCardsWithTheirOwnIcons(string label, string iconId, bool subnet) => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.OpenNodePalette(new Point(80, 100));
            search.Text = label;
            var entry = Assert.Single(matches.Items.Cast<NodeDir.Core.NodeDefinition>(), item => item.Name == label);
            var icon = Assert.IsType<DrawingImage>(window.TryFindResource("NodeIcon." + (subnet ? iconId["template:".Length..] : iconId)));
            var presenter = new ContentPresenter { Content = entry, ContentTemplate = matches.ItemTemplate };
            Arrange(presenter);
            Assert.Same(icon, Assert.Single(VisualDescendants(presenter).OfType<Image>()).Source);
            ClickPaletteRow(matches, label);
            var card = Assert.Single(graph.Nodes);
            Assert.Equal(subnet, card.Network is not null);
            Assert.Equal(iconId, card.IconId);
            PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Image>().Any(image => ReferenceEquals(icon, image.Source)));
            if (iconId == "open-with")
            {
                Assert.Equal(PortType.Files, card.Output.Type);
                Assert.Equal(PortType.Files, Assert.Single(card.Inputs, input => input.Id == "files").Type);
                Assert.Equal(PortType.String, Assert.Single(card.Inputs, input => input.Id == "application").Type);
                var title = new ContentPresenter { Content = card, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                Assert.True(FindParameterField(title, "APPLICATION").IsEnabled);
            }
            if (subnet)
            {
                Assert.True(card.Network!.Nodes.Count >= 3);
                Assert.Equal(iconId switch
                {
                    "template:all-true" or "template:is-blank" => PortType.Boolean,
                    "template:split-by-attribute-presence" or "template:edit-json-file" or "template:check-json-syntax" => PortType.Files,
                    _ => PortType.String
                }, card.Output.Type);
            }
            if (iconId == "template:split-by-attribute-presence")
            {
                Assert.Equal(new[] { "present", "missing" }, card.Outputs.Select(port => port.Id));
                Assert.All(card.Outputs, port => Assert.Equal(PortType.Files, port.Type));
                Assert.Contains(card.Network!.Nodes, node => node.Definition.Id == "has-attribute");
                Assert.Contains(card.Network!.Nodes, node => node.Definition.Id == "split");
                var title = new ContentPresenter { Content = card, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                var name = FindParameterField(title, "ATTRIBUTE NAME");
                Assert.Equal("Attribute", name.Text);
                name.Text = "Tag";
                Assert.Equal("Tag", Assert.Single(graph.CaptureData().Nodes).Parameters["attribute"]);
                name.Text = "Attribute";
            }
            else if (iconId == "template:edit-json-file")
            {
                Assert.Equal(new[] { "edit-json", "replace-text" }, card.Network!.Nodes.Where(node =>
                    node.Definition.Id is "edit-json" or "replace-text").Select(node => node.Definition.Id));
                var title = new ContentPresenter { Content = card, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                var field = FindParameterField(title, "FIELD (ROOT KEY OR /JSON/POINTER)");
                var value = FindParameterField(title, "JSON VALUE (QUOTE STRINGS)");
                Assert.True(value.AcceptsReturn);
                Assert.Equal("null", value.Text);
                field.Text = "/nested/0/enabled";
                value.Text = "false";
                var saved = Assert.Single(graph.CaptureData().Nodes);
                Assert.Equal("/nested/0/enabled", saved.Parameters["field"]);
                Assert.Equal("false", saved.Parameters["value"]);
            }
            else if (iconId is "template:check-json-syntax" or "validate-json")
            {
                Assert.Equal(new[] { "valid", "invalid" }, card.Outputs.Select(port => port.Id));
                Assert.All(card.Outputs, port => Assert.Equal(PortType.Files, port.Type));
                if (subnet)
                    Assert.Equal("true", card.Network!.Nodes.Single(node => node.Definition.Id == "validate-json").Fields.Single(field => field.Definition.Id == "schema").Value);
                else
                {
                    var title = new ContentPresenter { Content = card, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                    Assert.True(FindParameterField(title, "JSON SCHEMA (DRAFT 2020-12)").AcceptsReturn);
                    Assert.Equal(PortType.String, card.InputPort("schema")!.Type);
                }
            }
            else if (iconId == "has-attribute")
            {
                Assert.Equal(PortType.Boolean, Assert.Single(card.Outputs, port => port.Id == "present").Type);
                Assert.Equal(PortType.Files, card.Output.Type);
            }
            else if (iconId == "default-attribute")
            {
                Assert.Equal(PortType.Files, card.Output.Type);
                Assert.Equal(PortType.String, card.InputPort("value")!.Type);
                Assert.Equal("FALLBACK", card.Fields.Single(field => field.Definition.Id == "value").Definition.Label);
            }
        }
        finally
        {
            while (window.DataContext is WorkflowGraph { Nodes.Count: > 0 } && ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task TextEditingCardsBindMultilineFieldsAndTypedConnections() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-text-fields-");
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            var graph = new WorkflowGraph();
            var read = graph.Add("read-text", new Point(20, 20));
            var replace = graph.Add("replace-match", new Point(240, 20));
            var writer = graph.Add("replace-text", new Point(450, 20));
            Assert.True(graph.Connect(read.Output, writer.Input));
            Assert.False(graph.Connect(replace.Output, writer.Input));
            Assert.True(graph.Connect(read.OutputPort("text")!, replace.ValuePort));
            Assert.False(graph.Connect(read.Output, Field("replacement").Port));
            var path = Path.Combine(folder.FullName, "editing.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            window.OpenProject(path);
            window.Show();
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            replace = graph.Nodes[1];
            writer = graph.Nodes[2];
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            NodeParameterTextBox? FindBox(string key) => VisualDescendants(editor).OfType<NodeParameterTextBox>()
                .FirstOrDefault(box => ReferenceEquals(box.DataContext, Field(key)));
            PumpUntil(window.Dispatcher, () => FindBox("replacement") is not null);
            var box = Assert.IsType<NodeParameterTextBox>(FindBox("replacement"));
            Assert.True(box.AcceptsReturn);
            box.SetCurrentValue(TextBox.TextProperty, "line one\nline two");
            Assert.Equal("line one\nline two", Field("replacement").Value);
            Assert.False(Assert.IsType<NodeParameterTextBox>(FindBox("value")).IsEnabled);
            Assert.Equal("Text", writer.Fields.Single(field => field.Definition.Id == "attribute").Value);

            NodeField Field(string key) => replace.Fields.Single(field => field.Definition.Id == key);
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task AttributeToValueRetypesItsConnectorOnRewireAndReload() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-attribute-index-");
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            var initial = new WorkflowGraph();
            initial.Add("read-attribute", new Point(10, 20));
            var number = initial.Add("read-attribute", new Point(10, 180));
            number.Fields.Single(field => field.Definition.Id == "type").Value = "Number";
            var boolean = initial.Add("read-attribute", new Point(10, 340));
            boolean.Fields.Single(field => field.Definition.Id == "type").Value = "Boolean";
            initial.Add("attribute-to-value", new Point(240, 20));
            initial.Add("regex-replace", new Point(470, 20));
            initial.Add("add", new Point(470, 180));
            initial.Add("not", new Point(470, 340));
            var path = Path.Combine(folder.FullName, "attribute.ndir");
            ProjectFile.Save(path, initial, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(path);
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var extract = graph.Nodes[3];
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            PumpUntil(window.Dispatcher, () => editor.ConnectionCompletedCommand is not null &&
                editor.ItemContainerGenerator.ContainerFromItem(extract) is not null);
            var command = Assert.IsAssignableFrom<ICommand>(editor.ConnectionCompletedCommand);
            var connector = BoundConnector(editor, extract.Output);
            Assert.Equal("0", Assert.Single(extract.Fields).Value);
            Assert.Equal(PortType.Number, extract.InputPort("index")!.Type);

            Wire(graph.Nodes[0].OutputPort("attribute")!, extract.Input);
            Assert.Equal(PortType.String, extract.Output.Type);
            Wire(extract.Output, graph.Nodes[4].ValuePort);
            Wire(graph.Nodes[1].OutputPort("attribute")!, extract.Input);
            Assert.Equal(PortType.Number, extract.Output.Type);
            Assert.Single(graph.Links);
            Assert.Same(connector, BoundConnector(editor, extract.Output));
            Wire(extract.Output, graph.Nodes[5].ValuePort);
            Wire(graph.Nodes[2].OutputPort("attribute")!, extract.Input);
            Assert.Equal(PortType.Boolean, extract.Output.Type);
            Assert.Single(graph.Links);
            Assert.Same(connector, BoundConnector(editor, extract.Output));
            Wire(extract.Output, graph.Nodes[6].ValuePort);
            foreach (var node in graph.Nodes.Take(3))
                Assert.False(command.CanExecute(((object)node.Output, (object?)extract.Input)));

            ClickAction(window, "Save");
            var restored = ProjectFile.Load(path).Graph;
            Assert.Equal(PortType.Boolean, restored.Nodes[3].Output.Type);
            Assert.Equal(2, restored.Links.Count);
            Assert.True(restored.Disconnect(restored.Nodes[3].Input));
            Assert.Equal(PortType.String, restored.Nodes[3].Output.Type);
            Assert.Empty(restored.Links);

            void Wire(NodePort from, NodePort to)
            {
                (object, object?) connection = (from, to);
                Assert.True(command.CanExecute(connection));
                command.Execute(connection);
            }
        }
        finally
        {
            ClickAction(window, "Save");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task PaletteBrowsesFoldersWithoutEditingUntilANodeIsChosen() => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var popup = Assert.IsType<Popup>(window.FindName("NodePalette"));
            var undo = Assert.IsType<MenuItem>(window.FindName("UndoMenu"));
            window.OpenNodePalette(new Point(80, 100));
            PumpUntil(window.Dispatcher, () => PresentationSource.FromVisual(search) is not null);
            var source = PresentationSource.FromVisual(search)!;

            ClickPaletteRow(matches, "Logic");
            Assert.True(popup.IsOpen);
            Assert.Empty(graph.Nodes);
            Assert.False(undo.IsEnabled);
            Assert.Contains("Multiply", PaletteLabels(matches));
            Assert.DoesNotContain("Compare", PaletteLabels(matches));

            Press(Key.Back);
            Assert.Contains("Conditional", PaletteLabels(matches));
            Press(Key.Enter); // Return selects the folder just left.
            Assert.Contains("Max", PaletteLabels(matches));
            search.Text = "compare";
            Press(Key.Escape);
            Assert.Equal("", search.Text);
            Assert.Contains("Max", PaletteLabels(matches));
            Press(Key.Escape);
            Assert.Contains("Logic", PaletteLabels(matches));
            Press(Key.Escape);
            Assert.False(popup.IsOpen);
            Assert.False(undo.IsEnabled);

            window.OpenNodePalette(new Point(80, 100));
            ClickPaletteRow(matches, "Logic");
            Press(Key.Down);
            Press(Key.Up);
            Assert.Equal("Add", PaletteLabels(matches)[matches.SelectedIndex]);
            Press(Key.Enter);
            Assert.Equal("add", Assert.Single(graph.Nodes).Definition.Id);
            Assert.True(undo.IsEnabled);
            Assert.False(popup.IsOpen);
            PumpUntil(window.Dispatcher, () => PresentationSource.FromVisual(search) is null);
            window.OpenNodePalette(new Point(80, 100));
            PumpUntil(window.Dispatcher, () => popup.IsOpen && PresentationSource.FromVisual(search) is not null);
            Assert.Contains("Logic", PaletteLabels(matches));
            Assert.DoesNotContain("Add", PaletteLabels(matches));
            ClickPaletteRow(matches, "Conditional");
            Assert.Contains("Is String", PaletteLabels(matches));
            ClickPaletteRow(matches, "Back to folders");
            Assert.Contains("Logic", PaletteLabels(matches));

            void Press(Key key) => Assert.True(RaisePaletteKey(search, PresentationSource.FromVisual(search) ?? source, key));
        }
        finally
        {
            ClickAction(window, "Undo");
            window.Close();
        }
    });

    private static bool RaisePaletteKey(TextBox search, PresentationSource source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        search.RaiseEvent(args);
        return args.Handled;
    }

    private static string[] PaletteLabels(ListBox matches) => matches.Items.Cast<object>().Select(item =>
    {
        var presenter = new ContentPresenter { Content = item, ContentTemplate = matches.ItemTemplate };
        Arrange(presenter);
        return AutomationName(Assert.Single(VisualDescendants(presenter).OfType<Button>()));
    }).ToArray();

    private static string AutomationName(Button button) => System.Windows.Automation.AutomationProperties.GetName(button);

    private static void ClickPaletteRow(ListBox matches, string label)
    {
        var index = Array.IndexOf(PaletteLabels(matches), label);
        Assert.True(index >= 0, $"Missing palette row: {label}");
        matches.ScrollIntoView(matches.Items[index]);
        Arrange(matches);
        var container = Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(index));
        var button = Assert.Single(VisualDescendants(container).OfType<Button>());
        Assert.Equal(label, AutomationName(button));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public void PaletteFoldersAssignEachNodeAndBuiltInTemplateExactlyOnce()
    {
        var expected = NodeRegistry.All.Where(node => !node.Id.StartsWith("for-each-", StringComparison.Ordinal) &&
                !node.Id.StartsWith("for-loop-", StringComparison.Ordinal))
            .Concat(NodePaletteCatalog.LoopEntries).Select(node => node.Id)
            .Concat([SubnetTemplate.MovePaletteId, SubnetTemplate.HasFilesPaletteId, SubnetTemplate.FindDuplicatesPaletteId,
                SubnetTemplate.GoRecursivePaletteId, "template:split-by-attribute-presence", "template:is-blank", "template:all-true", "template:append-text",
                "template:prepend-text", "template:trim-whitespace", "template:edit-json-file", "template:check-json-syntax",
                SubnetTemplate.OpenFilesByExtensionPaletteId, SubnetTemplate.OpenFirstFilePaletteId,
                "template:filter-by-name", "template:filter-by-size", "template:filter-by-text",
                "template:rar", "template:unrar", "template:compress-image", "template:resize-image", "template:crop-image",
                "template:convert-image", "template:rotate-image", "template:flip-image", "template:change-colorspace-image",
                "template:strip-image-metadata", "template:image-to-pdf", "template:docs-to-pdf", "template:extract-pdf-page",
                "template:combine-pdf", "template:extract-pdf-text", "template:ocr-pdf", "template:rotate-pdf", "template:compress-pdf",
                "template:convert-audio", "template:convert-video", "template:extract-audio", "template:remove-audio-silence",
                "template:extract-frame", "template:add-subtitles", "template:transcribe-audio", "template:trim-media",
                "template:normalize-audio", "template:mute-video"]);
        var folders = NodePaletteCatalog.Folders;
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            folders.SelectMany(folder => folder.Nodes).Select(node => node.Id).Order(StringComparer.Ordinal));
        Assert.Contains(SubnetTemplate.GoRecursivePaletteEntry, Assert.Single(folders, folder => folder.Name == "Files").Nodes);
        Assert.Equal(new[] { GraphPorts.Input, GraphPorts.Output }, Assert.Single(folders, folder => folder.Name == "Subnet").Nodes.Select(node => node.Id));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public Task NodeResizeTracksThePointerWithoutWaitingForLayout(double zoom) => RunOnSta(() =>
    {
        var drag = new NodeResizeFixture();
        var window = drag.Window;
        var folder = Directory.CreateTempSubdirectory("ndir-width-");
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add("run-tool");
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.ViewportZoom = zoom;
            Assert.Equal(zoom, editor.ViewportZoom);
            editor.ViewportLocation = new Point(81, -31);
            var card = drag.Bind(node);
            void Layout()
            {
                card.UpdateLayout();
                Arrange(card);
            }
            var original = card.DesiredSize.Width;
            drag.Start();
            drag.Move(25 * zoom, thumbLocalChange: 25);
            Assert.Equal(original + 25, node.Width, 1);
            Assert.Equal(original, card.DesiredSize.Width, 1);
            // WPF still sees the Thumb at its original location until the card is arranged.
            drag.Move(60 * zoom, thumbLocalChange: 60);
            Assert.Equal(original + 60, node.Width, 1);
            Layout();
            Assert.Equal(original + 60, card.DesiredSize.Width, 1);
            drag.Move(78 * zoom, thumbLocalChange: 18);
            Assert.Equal(original + 78, node.Width, 1);
            drag.End(100 * zoom); // Release can bring the final movement without another delta.
            Assert.Equal(original + 100, node.Width, 1);
            Layout();
            Assert.Equal(original + 100, card.DesiredSize.Width, 1);
            drag.Start();
            drag.Move(-40 * zoom, thumbLocalChange: -40);
            Assert.Equal(original + 60, node.Width, 1);
            drag.End(-80 * zoom, cancel: true);
            Layout();
            Assert.Equal(original + 100, card.DesiredSize.Width, 1);
            var path = Path.Combine(folder.FullName, "resize.ndir");
            Core.ProjectFile.Save(path, graph.CaptureData(), new(), folder.FullName);
            var reopened = new WorkflowGraph();
            Core.ProjectFile.Load(path).Graph.Insert(reopened, default);
            Assert.Equal(original + 100, Assert.Single(reopened.Nodes).Width, 1);
            ClickAction(window, "Undo");
            var restored = Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            var restoredCard = new ContentPresenter { Content = restored, ContentTemplate = card.ContentTemplate };
            Arrange(restoredCard);
            Assert.Equal(original, restoredCard.DesiredSize.Width, 1);
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            ClickAction(window, "Redo");
            Assert.Equal(original + 100, Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Width, 1);
        }
        finally
        {
            drag.Cancel();
            if (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NodeResizeAutosavesOnlyTheCommittedWidth(bool cancel) => RunOnSta(() =>
    {
        var drag = new NodeResizeFixture();
        var window = drag.Window;
        var folder = Directory.CreateTempSubdirectory("ndir-width-autosave-");
        try
        {
            const double originalWidth = 230;
            var path = Path.Combine(folder.FullName, "resize.ndir");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = folder.FullName;
            var filter = graph.AddSaved(new SavedNode(NodeKind.FilterByExtension, 250, 0, new()) { Width = originalWidth }, default);
            Assert.True(graph.Connect(source.Output, filter.Input));
            ProjectFile.Save(path, graph, new(Autosave: true, AutomaticPreview: false));
            window.OpenProject(path);
            var current = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = current.Nodes[1];
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            drag.Bind(node);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            Assert.IsAssignableFrom<ICommand>(editor.DisconnectConnectorCommand).Execute(node.Input);
            Assert.Empty(current.Links);
            Assert.Single(ProjectFile.Load(path).Graph.Links);

            drag.Start();
            drag.Move(50, thumbLocalChange: 50);
            Assert.Equal(originalWidth + 50, node.Width);
            PumpUntil(window.Dispatcher, () => ProjectFile.Load(path).Graph.Links.Count == 0);
            Assert.Equal(originalWidth, ProjectFile.Load(path).Graph.Nodes[1].Width);
            Assert.Equal(originalWidth + 50, node.Width);

            drag.End(70, cancel);
            if (cancel)
            {
                Assert.Equal(originalWidth, node.Width);
                Assert.Equal(originalWidth, ProjectFile.Load(path).Graph.Nodes[1].Width);
                ClickAction(window, "Undo");
                // Cancellation did not add an undo step ahead of the disconnect.
                Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Links);
            }
            else
            {
                Assert.Equal(originalWidth + 70, node.Width);
                PumpUntil(window.Dispatcher, () => ProjectFile.Load(path).Graph.Nodes[1].Width == originalWidth + 70);
                Assert.Empty(ProjectFile.Load(path).Graph.Links);
            }
        }
        finally
        {
            drag.Cancel();
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    private sealed class NodeResizeFixture
    {
        private Thumb? _handle;
        private Point _pointer;
        private bool _dragging;

        public MainWindow Window { get; }

        public NodeResizeFixture() => Window = new() { ResizePointerPosition = target =>
        {
            Assert.IsAssignableFrom<NodifyEditor>(target);
            return _pointer;
        } };

        public ContentPresenter Bind(NodeCard node)
        {
            var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(Window.FindResource("GraphNode")) };
            Arrange(card);
            _handle = Assert.Single(VisualDescendants(card).OfType<Thumb>(), x => x.Name == "NodeResizeHandle");
            Assert.Same(node, _handle.DataContext);
            return card;
        }

        public void Start()
        {
            _pointer = new Point(230, 90);
            _dragging = true;
            _handle!.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        }

        public void Move(double viewportOffset, double thumbLocalChange)
        {
            _pointer.X = 230 + viewportOffset;
            _handle!.RaiseEvent(new DragDeltaEventArgs(thumbLocalChange, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        }

        public void End(double viewportOffset, bool cancel = false)
        {
            _pointer.X = 230 + viewportOffset;
            _dragging = false;
            _handle!.RaiseEvent(new DragCompletedEventArgs(viewportOffset, 0, cancel) { RoutedEvent = Thumb.DragCompletedEvent });
        }

        public void Cancel()
        {
            if (_dragging)
                End(0, cancel: true);
        }
    }

    [Fact]
    public Task LongCardLabelsWrapAtDefaultWidthInsteadOfShowingEllipses() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            const string name = "A deliberately long name for a custom processing subnet";
            const string port = "A deliberately long label for the primary file input";
            const string parameter = "A deliberately long label for this editable threshold parameter";
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.AddSaved(new SavedNode("subnet", 0, 0, new(), Name: name, Network: new([
                new("input", 0, 0, new(), Port: new("files", port, PortType.Files)),
                new("input", 0, 0, new(), Port: new("value", parameter, PortType.String, new("value", parameter, PortType.String, ""))),
                new("output", 0, 0, new(), Port: new("files", "Files", PortType.Files))], [])), default);
            var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(card);
            foreach (var text in new[] { name, port, parameter.ToUpperInvariant() })
            {
                var label = Assert.Single(VisualDescendants(card).OfType<TextBlock>(), label => label.Text == text);
                Assert.Equal(TextTrimming.None, label.TextTrimming);
                Assert.Equal(TextWrapping.Wrap, label.TextWrapping);
                Assert.True(label.ActualHeight > label.FontSize * 2, text);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PaletteSearchIsGlobalFromAFolderAndMatchesOnlyNameOrDescription() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            VirtualizingPanel.SetIsVirtualizing(matches, false);
            window.OpenNodePalette(new Point(80, 100));
            Assert.DoesNotContain("Subnet", PaletteLabels(matches));
            ClickPaletteRow(matches, "Conditional");

            search.Text = "mAX";
            Assert.Contains("Max", PaletteLabels(matches));
            search.Text = "logic max";
            Assert.Empty(matches.Items);
            search.Text = "logic";
            Assert.DoesNotContain("Max", PaletteLabels(matches));
            search.Text = "containing graph";
            Assert.Empty(matches.Items); // Boundary nodes are not searchable at the root.
            search.Clear();
            Assert.Contains("Compare", PaletteLabels(matches));
            Assert.DoesNotContain("Max", PaletteLabels(matches));

            search.Text = "regular expression";
            ClickPaletteRow(matches, "Rename"); // Only its description mentions the query.
            Assert.Equal("rename", Assert.Single(graph.Nodes).Definition.Id);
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
            ClickPaletteRow(matches, definition.Name);
            Assert.Equal(new Point(80, 100), graph.Nodes.Last().Location);
            Assert.Equal(NodeKind.Variable, graph.Nodes.Last().Definition.Id);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("For Each File", "for-each-in", PortType.Files)]
    [InlineData("For Each Group", "for-each-in", PortType.FileGroups)]
    [InlineData("For Loop", "for-loop-in", PortType.String)]
    public Task LoopPaletteInsertsThreeLinkedCardsInOneUndoWithoutMovingTheViewport(string label, string kind, PortType type) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.ViewportZoom = 1.5;
            editor.ViewportLocation = new Point(20, -50);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = label;
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            ClickPaletteRow(matches, label);

            Assert.Equal(3, graph.Nodes.Count);
            var start = Assert.Single(graph.Nodes, node => node.Definition.Id == kind);
            Assert.All(graph.Nodes, node => Assert.Null(node.Network));
            Assert.Same(start, editor.SelectedItem);
            Assert.Equal(new Point(20, -50) + new Vector(80, 100) / 1.5, start.Location);
            Assert.True(graph.Nodes.Single(node => node.Definition.Id.EndsWith("-out")).Location.X > start.Location.X);
            Assert.True(graph.Nodes.Single(node => node.Definition.Id.EndsWith("-metadata")).Location.Y > start.Location.Y);
            Assert.DoesNotContain(matches.Items.OfType<NodeDefinition>(), node => node.Id.EndsWith("-out") || node.Id.EndsWith("-metadata") || node.Id.EndsWith("-in"));
            Assert.Equal(type, start.Output.Type);
            Assert.Equal(1.5, editor.ViewportZoom);
            Assert.Equal(new Point(20, -50), editor.ViewportLocation);
            var undo = Assert.IsType<MenuItem>(window.FindName("UndoMenu"));
            undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Empty(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OnFailurePaletteWiresFailuresAndPreviewShowsOnlyFailedOriginals() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-recovery-preview-");
        var window = new MainWindow();
        try
        {
            var sourceFolder = folder.CreateSubdirectory("source");
            var occupied = folder.CreateSubdirectory("occupied");
            File.WriteAllText(Path.Combine(sourceFolder.FullName, "failed.txt"), "original");
            File.WriteAllText(Path.Combine(sourceFolder.FullName, "success.txt"), "success");
            File.WriteAllText(Path.Combine(occupied.FullName, "failed.txt"), "occupied");
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, new Point(200, 100));
            var end = graph.Nodes[2];
            var source = graph.Add(NodeKind.GoTo);
            source.Value = sourceFolder.FullName;
            var copy = graph.Add(NodeKind.Copy);
            copy.Value = occupied.FullName;
            Assert.True(graph.Connect(source.Output, start.Input));
            Assert.True(graph.Connect(start.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, end.Input));

            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            // This unshown fixture clicks a category that can start below the virtualized viewport.
            VirtualizingPanel.SetIsVirtualizing(matches, false);
            window.OpenNodePalette(new Point(80, 100));
            ClickPaletteRow(matches, "Loops");
            ClickPaletteRow(matches, "On Failure");
            var recovery = Assert.Single(graph.Nodes, node => node.Definition.Id == "on-failure");
            Assert.Same(window.FindResource("NodeIcon.on-failure"), window.FindResource($"NodeIcon.{recovery.IconId}"));
            Assert.Equal(PortType.IterationFailures, recovery.Input.Type);
            Assert.Equal(new[] { PortType.Files, PortType.FileGroups, PortType.Number, PortType.IterationFailures }, recovery.Outputs.Select(port => port.Type));
            Assert.False(graph.Connect(end.Output, recovery.Input));
            Assert.True(graph.Connect(end.OutputPort("failures")!, recovery.Input));
            var project = Path.Combine(folder.FullName, "Recovery.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var opened = Assert.Single(active.Nodes, node => node.Definition.Id == "on-failure");
            Assert.Equal("failures", Assert.Single(active.Links, wire => wire.To.Node == opened).From.Id);
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(opened));
            editor.SelectedItem = opened;
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewStatus"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            var rows = list.Items.Cast<PreviewRow>().Select(row => row.Text).ToArray();
            Assert.Equal("1 failed iteration", status.Text);
            Assert.Contains("Files (1)", rows);
            Assert.Contains("File Groups (inactive)", rows);
            Assert.Contains("Count", rows);
            Assert.Contains("Details", rows);
            Assert.Contains(rows, row => row.Contains("Iteration 0 (failed.txt):") && row.Contains("already"));
            Assert.DoesNotContain(rows, row => row.Contains("success.txt"));
            Assert.False(File.Exists(Path.Combine(occupied.FullName, "success.txt")));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task LoopOutlineSpansTheGapsAlongItsOuterSilhouette() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var layer = Assert.IsType<LoopOutlineLayer>(window.FindName("LoopOutlines"));
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, new Point(375, 160));
            PumpUntil(window.Dispatcher, () => layer.Outlines.Count == 1);
            var outline = Assert.Single(layer.Outlines);
            Assert.True(outline.FillContains(start.Location + new Vector(230, -5)));
            Assert.True(outline.FillContains(start.Location + new Vector(230, 195)));
            Assert.False(outline.FillContains(start.Location + new Vector(440, 245)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task LoopOutlineFollowsScopedCardsWithoutIncludingAnExternalDependency() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var layer = Assert.IsType<LoopOutlineLayer>(window.FindName("LoopOutlines"));
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, new Point(375, 160));
            var end = graph.Nodes[2];
            var copy = graph.Add(NodeKind.Copy, new Point(390, 450));
            // The independent card actually sits inside the outline's bounding box.
            var external = graph.Add("variable", new Point(610, 320));
            Assert.True(graph.Connect(start.Output, copy.Input));
            Assert.True(graph.Connect(copy.Output, end.Input));
            Assert.True(graph.Connect(external.Output, copy.ValuePort));
            Assert.False(layer.IsHitTestVisible);
            PumpUntil(window.Dispatcher, () => layer.Outlines.Count == 1 && editor.ItemContainerGenerator.ContainerFromItem(copy) is ItemContainer);
            var outline = Assert.Single(layer.Outlines);
            Assert.True(outline.FillContains(copy.Location + new Vector(25, 24)));
            var externalCenter = external.Location + new Vector(96, 45);
            Assert.True(outline.Bounds.Contains(externalCenter));
            Assert.False(outline.FillContains(externalCenter));
            var view = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(copy));
            var moved = new Point(850, 520);
            view.SetCurrentValue(ItemContainer.LocationProperty, moved);
            editor.ViewportZoom = 0.65;
            editor.ViewportLocation = new Point(-110, 65);
            PumpUntil(window.Dispatcher, () => layer.Outlines[0].FillContains(moved + new Vector(25, 24)));
            Assert.False(layer.Outlines[0].FillContains(externalCenter));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ForLoopPaletteRejectsInsertionInsideAForEachBodySubnet(bool deeper) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, default);
            var end = graph.Nodes[2];
            var subnet = graph.AddSaved(SubnetTemplate.Move(), new Vector(260, 0));
            var child = subnet.Network!;
            Assert.True(graph.Connect(start.Output, subnet.Input));
            Assert.True(graph.Connect(subnet.Output, end.Input));
            var enterSubnet = typeof(MainWindow).GetMethod("EnterSubnet", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            if (deeper)
            {
                var inner = child.AddSaved(SubnetTemplate.Move(), new Vector(260, 0));
                Assert.True((bool)enterSubnet.Invoke(window, [subnet])!);
                subnet = inner;
                child = inner.Network!;
            }
            Assert.True((bool)enterSubnet.Invoke(window, [subnet])!);
            var before = child.Nodes.ToArray();
            window.OpenNodePalette(new Point(275, 180));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            PumpUntil(window.Dispatcher, () => PresentationSource.FromVisual(search) is not null);
            search.Text = "For Loop";
            ClickPaletteRow(Assert.IsType<ListBox>(window.FindName("NodeMatches")), "For Loop");

            Assert.Equal(before, child.Nodes);
            Assert.False(ActionItem(window, "Undo").IsEnabled);
            Assert.Contains("Nested or overlapping loops are not supported", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            graph.CaptureData().Validate();
        }
        finally
        {
            while (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task ForLoopPaletteAdoptsACompatibleLooseWireAndUndoesItWithTheBlock() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            ResetCanvasViewport(editor);
            var source = graph.Add("add", new Point(60, 120));
            var connector = BoundConnector(editor, source.Output);
            ClickCanvas(connector);
            Assert.True(connector.IsPendingConnection);
            window.OpenNodePalette(new Point(275, 180));
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            PumpUntil(window.Dispatcher, () => PresentationSource.FromVisual(search) is not null);
            search.Text = "For Loop";
            ClickPaletteRow(Assert.IsType<ListBox>(window.FindName("NodeMatches")), "For Loop");
            Assert.Equal(4, graph.Nodes.Count);
            Assert.Equal(PortType.Number, graph.Nodes[3].Output.Type);
            var wire = Assert.Single(graph.Links);
            Assert.Same(source.Output, wire.From);
            Assert.Same(graph.Nodes[1].ValuePort, wire.To);
            ClickAction(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Single(restored.Nodes);
            Assert.Empty(restored.Links);
        }
        finally
        {
            if (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task ForLoopValueRetypesLivePortsAndRestoresTheLiteralOnDisconnect() => RunOnSta(() =>
    {
        var graph = new WorkflowGraph();
        var start = graph.AddLoop(NodePaletteCatalog.ForLoop, default);
        var end = graph.Nodes[2];
        Assert.Equal(new[] { "VALUE", "ITERATIONS" }, start.VisibleFields.Select(field => field.DisplayLabel));
        Assert.Empty(end.VisibleFields);
        Assert.Equal(PortType.String, start.Output.Type);
        var previous = start.OutputPort("previous")!;
        var item = start.Output;
        var result = end.Output;
        var window = new MainWindow();
        TextBox field;
        try
        {
            var presenter = new ContentPresenter { Content = start,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            field = FindParameterField(presenter, "VALUE");
            Assert.True(field.IsEnabled);
            field.Text = "  true  ";
            Assert.Equal("  true  ", start.Value);
            Assert.DoesNotContain(VisualDescendants(presenter).OfType<ComboBox>(), box => box.Visibility == Visibility.Visible);
        }
        finally { window.Close(); }
        Assert.True(graph.Connect(item, end.Input));
        var source = graph.Add(NodeKind.Variable);
        source.Value = "2";
        source.VariableType = PortType.Number;
        Assert.True(graph.Connect(source.Output, start.ValuePort));
        Assert.False(field.IsEnabled);
        Assert.All(new[] { item, previous, end.Input, result }, port => Assert.Equal(PortType.Number, port.Type));
        var add = graph.Add("add");
        Assert.True(graph.Connect(result, add.ValuePort));
        var boolean = graph.Add("is-bool");
        Assert.True(graph.Connect(result, boolean.ValuePort));
        Assert.Equal("false", graph.Capture(Environment.CurrentDirectory)()[boolean].Scalar);
        source.Value = "true";
        source.VariableType = PortType.Boolean;
        Assert.DoesNotContain(graph.Links, link => link.To == add.ValuePort);
        Assert.All(new[] { item, previous, end.Input, result }, port => Assert.Equal(PortType.Boolean, port.Type));
        Assert.Same(item, start.Output);
        Assert.Same(result, end.Output);
        Assert.Equal("true", graph.Capture(Environment.CurrentDirectory)()[boolean].Scalar);
        Assert.True(graph.Disconnect(start.ValuePort));
        Assert.True(field.IsEnabled);
        Assert.Equal("  true  ", field.Text);
        Assert.All(new[] { item, previous, end.Input, result }, port => Assert.Equal(PortType.String, port.Type));
        var preview = graph.Capture(Environment.CurrentDirectory)();
        Assert.Equal("  true  ", preview[end].Scalar);
        Assert.Equal("false", preview[boolean].Scalar);
    });

    [Theory]
    [InlineData("Has Files", "has-files", PortType.Boolean)]
    [InlineData("Find Duplicates", "duplicates", PortType.Files)]
    public Task PaletteInsertsEditableSubnetWithTypedPorts(string name, string output, PortType outputType) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = name;
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var definition = Assert.Single(matches.Items.Cast<NodeDefinition>(), entry => entry.Name == name);
            ClickPaletteRow(matches, definition.Name);
            var node = Assert.Single(graph.Nodes);
            Assert.NotNull(node.Network);
            Assert.Equal(PortType.Files, node.InputPort("files")!.Type);
            Assert.Equal(outputType, node.OutputPort(output)!.Type);
            if (name == "Find Duplicates")
            {
                var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                Arrange(card);
                var check = Assert.Single(VisualDescendants(card).OfType<CheckBox>(), box => box.Visibility == Visibility.Visible);
                Assert.Equal("INCLUDE ORIGINAL", Assert.Single(VisualDescendants(check).OfType<TextBlock>()).Text);
                Assert.False(check.IsChecked);
                check.IsChecked = true;
                Assert.Equal("true", graph.CaptureData().Nodes[0].Parameters["include-original"]);
            }
            window.OpenNodePalette(new Point(540, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = name;
            ClickPaletteRow(matches, definition.Name);
            var condition = node.Network!.Nodes.Single(child => child.Definition.Id == "compare").Fields.Single(field => field.Definition.Id == "condition");
            var otherCondition = graph.Nodes[1].Network!.Nodes.Single(child => child.Definition.Id == "compare").Fields.Single(field => field.Definition.Id == "condition");
            var original = otherCondition.Value;
            condition.Value = "InputA > 42";
            Assert.Equal(original, otherCondition.Value);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task JoinByAttributePaletteWiresTypedPortsAndPreviewsAllPartitions() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-join-");
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            var leftFolder = folder.CreateSubdirectory("left");
            var rightFolder = folder.CreateSubdirectory("right");
            foreach (var file in new[] { "clip.mp4", "missing.mp4", "two.mp4" })
                File.WriteAllText(Path.Combine(leftFolder.FullName, file), file);
            foreach (var file in new[] { "clip.srt", "two.srt", "two.vtt" })
                File.WriteAllText(Path.Combine(rightFolder.FullName, file), file);
            var project = Path.Combine(folder.FullName, "Join.ndir");
            var initial = new WorkflowGraph();
            AddKeyedFolder("left", 80);
            AddKeyedFolder("right", 260);
            initial.Add("variable", new Point(40, 440)).Value = "Name";
            var root = new WorkflowGraph();
            root.Add("goto").Value = "left";
            root.AddSaved(new SavedNode("subnet", 0, 0, new(), Name: "Pair files", Network: initial.CaptureData()), default);
            ProjectFile.Save(project, root, new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var outer = Assert.IsType<WorkflowGraph>(window.DataContext);
            var enterSubnet = typeof(MainWindow).GetMethod("EnterSubnet", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True((bool)enterSubnet.Invoke(window, [outer.Nodes[1]])!);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Same(outer.Nodes[1].Network, graph);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(580, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = "Join by Attribute";
            var definition = Assert.IsType<NodeDefinition>(Assert.Single(matches.Items.Cast<object>()));
            Assert.Contains(definition, NodePaletteCatalog.Folders.Single(folder => folder.Name == "Files").Nodes);
            var palette = new ContentPresenter { Content = definition, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var icon = Assert.IsType<DrawingImage>(window.FindResource("NodeIcon.join-by-attribute"));
            Assert.Same(icon, Assert.Single(VisualDescendants(palette).OfType<Image>()).Source);
            ClickPaletteRow(matches, definition.Name);
            var join = Assert.Single(graph.Nodes, node => node.Definition.Id == definition.Id);
            var card = new ContentPresenter { Content = join, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(card, "RIGHT ATTRIBUTE");
            Assert.Same(icon, Assert.Single(VisualDescendants(card).OfType<Image>()).Source);
            Assert.Equal("Name", FindParameterField(card, "LEFT ATTRIBUTE").Text);
            Assert.Equal("MatchedPath", FindParameterField(card, "MATCHED PATH ATTRIBUTE").Text);
            Assert.Equal(new[] { "Files Left", "Files Right" }, join.Inputs.Where(port => port.Type == PortType.Files).Select(port => port.Label));
            Assert.Equal(new[] { "Matched", "Unmatched", "Ambiguous" }, join.Outputs.Select(port => port.Label));
            Assert.All(join.Outputs, port => Assert.Equal(PortType.Files, port.Type));
            Assert.True(field.IsEnabled);
            window.Show();
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(join) && editor.ConnectionCompletedCommand is not null);
            var command = Assert.IsAssignableFrom<ICommand>(editor.ConnectionCompletedCommand);
            Assert.False(command.CanExecute(((object)graph.Nodes[4].Output, (object?)join.Input)));
            Assert.False(command.CanExecute(((object)outer.Nodes[0].Output, (object?)join.Input)));
            Connect(graph.Nodes[1].Output, "files-left");
            Connect(graph.Nodes[3].Output, "files-right");
            Connect(graph.Nodes[4].Output, "right-attribute");
            Assert.False(field.IsEnabled);
            ClickAction(window, "Save");
            var saved = ProjectFile.Load(project).Graph.Nodes[1].Network!;
            var savedJoin = saved.Nodes.Last();
            Assert.Equal("join-by-attribute", savedJoin.Definition.Id);
            Assert.Equal(new[] { "files-left", "files-right", "right-attribute" }, saved.Links.Where(wire => wire.To.Node == savedJoin).Select(wire => wire.To.Id));

            editor.SelectedItem = join;
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            var rows = list.Items.Cast<PreviewRow>().ToArray();
            Assert.Equal(new[] { "Matched (1)", "Unmatched (1)", "Ambiguous (1)" }, rows.Where(row => row.Name.EndsWith(" (1)")).Select(row => row.Name));
            Assert.Equal(new[] { "clip.mp4", "missing.mp4", "two.mp4" }, rows.Where(row => row.Name.EndsWith(".mp4")).Select(row => row.Name));
            var clip = Assert.Single(rows, row => row.Name == "clip.mp4");
            Assert.Equal(Path.Combine(rightFolder.FullName, "clip.srt"), Assert.Single(clip.Inline!, part => part.Attribute?.Name == "MatchedPath").Attribute!.Value);
            Assert.Equal("1 matched · 1 unmatched · 1 ambiguous", Assert.IsType<TextBlock>(window.FindName("PreviewStatus")).Text);
            Assert.Equal("clip.mp4", File.ReadAllText(Path.Combine(leftFolder.FullName, "clip.mp4")));

            void AddKeyedFolder(string path, double top)
            {
                var source = initial.Add("goto", new Point(40, top));
                source.Value = path;
                var reader = initial.Add("read-property", new Point(290, top));
                reader.Value = "Stem";
                reader.Fields.Single(field => field.Definition.Id == "attribute").Value = "Name";
                Assert.True(initial.Connect(source.Output, reader.Input));
            }

            void Connect(NodePort source, string destination)
            {
                (object, object?) pair = (source, Assert.IsType<NodePort>(join.InputPort(destination)));
                Assert.True(command.CanExecute(pair));
                command.Execute(pair);
            }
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
    public Task FolderToolsInsertWithTypedPortsAndCopyHasABoundOptionalToggle() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow();
        try
        {
            var project = Path.Combine(folder.FullName, "folder tools.ndir");
            ProjectFile.Save(project, new WorkflowGraph(), new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var path = Insert("Build Path");
            var comparison = Insert("Compare Folders");
            var copy = Insert("Copy");
            Assert.Equal(new[] { "base", "relative" }, path.Inputs.Select(port => port.Id));
            Assert.All(path.Inputs, port => Assert.Equal(PortType.String, port.Type));
            Assert.Equal(PortType.String, path.Output.Type);
            Assert.Equal(new[] { "only-a", "only-b", "common-a", "common-b" }, comparison.Outputs.Select(port => port.Id));
            Assert.All(comparison.Outputs, port => Assert.Equal(PortType.Files, port.Type));
            Assert.Equal(PortType.Number, comparison.InputPort("max-depth")!.Type);
            var comparePresenter = new ContentPresenter { Content = comparison,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Assert.Equal("-1", FindParameterField(comparePresenter, "MAX DEPTH (-1 = UNLIMITED)").Text);
            Assert.True(graph.Connect(path.Output, comparison.InputPort("folder-a")!));
            Assert.True(graph.Connect(comparison.Outputs.Single(p => p.Id == "only-b"), copy.Input));

            var presenter = new ContentPresenter { Content = copy,
                ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            Arrange(presenter);
            var toggle = Assert.Single(VisualDescendants(presenter).OfType<CheckBox>(), box => box.Visibility == Visibility.Visible &&
                VisualDescendants(box).OfType<TextBlock>().Any(label => label.Text == "PRESERVE RELATIVE PATHS"));
            Assert.Contains(VisualDescendants(toggle).OfType<TextBlock>(), label => label.Text == "PRESERVE RELATIVE PATHS");
            Assert.Equal(false, toggle.IsChecked);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(copy.Fields.Single(field => field.Definition.Id == "preserve-relative-paths").Checked);

            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var save = Assert.Single(menu.Items.OfType<MenuItem>().SelectMany(item => item.Items.OfType<MenuItem>()),
                item => Equals(item.Tag, "Save"));
            save.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var reloaded = ProjectFile.Load(project).Graph;
            Assert.True(reloaded.Nodes.Last().Fields.Single(field => field.Definition.Id == "preserve-relative-paths").Checked);
            Assert.Equal("only-b", reloaded.Links.Last().From.Id);

            NodeCard Insert(string label)
            {
                window.OpenNodePalette(new Point(80, 100));
                Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = label;
                var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
                ClickPaletteRow(matches, label);
                return graph.Nodes.Last();
            }
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task WatchFolderPathConnectorDisablesTheLiteralAndBrowseUntilDisconnected() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-watch-field-");
        var window = new MainWindow();
        try
        {
            var project = Path.Combine(folder.FullName, "watch.ndir");
            ProjectFile.Save(project, new WorkflowGraph(), new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var watch = graph.Add(NodeKind.WatchFolder);
            var source = graph.Add("variable");
            var card = new ContentPresenter { Content = watch, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(card, "FOLDER PATH");
            var browse = Assert.Single(VisualDescendants(card).OfType<Button>(), button =>
                button.Visibility == Visibility.Visible && Equals(button.Content, "Browse…"));
            var port = Assert.Single(watch.Inputs, input => input.Id == "value");
            Assert.Equal(PortType.String, port.Type);
            Assert.Single(VisualDescendants(card).OfType<WireConnector>(), connector => connector.Visibility == Visibility.Visible && ReferenceEquals(port, connector.DataContext));
            Assert.Equal("", field.Text);
            Assert.True(field.IsEnabled && browse.IsEnabled);
            field.Text = folder.FullName;
            Assert.True(graph.Connect(source.Output, port));
            Assert.False(field.IsEnabled || browse.IsEnabled);
            ClickAction(window, "Save");
            var loaded = ProjectFile.Load(project).Graph;
            Assert.Equal("value", Assert.Single(loaded.Links).To.Id);
            Assert.Equal(folder.FullName, loaded.Nodes[0].Value);
            graph.Disconnect(port);
            Assert.True(field.IsEnabled && browse.IsEnabled);
            Assert.Equal(folder.FullName, field.Text);

            var onlyNew = Assert.Single(watch.Fields, parameter => parameter.Definition.Id == "new-files-only");
            Assert.Equal(PortType.Boolean, onlyNew.Port.Type);
            Assert.Single(VisualDescendants(card).OfType<WireConnector>(), connector =>
                connector.Visibility == Visibility.Visible && ReferenceEquals(onlyNew.Port, connector.DataContext));
            var toggle = Assert.Single(VisualDescendants(card).OfType<CheckBox>(), box =>
                box.Visibility == Visibility.Visible && ReferenceEquals(onlyNew, box.DataContext));
            Assert.False(toggle.IsChecked);
            toggle.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            var flag = graph.Add("variable");
            flag.VariableType = PortType.Boolean;
            flag.Value = "false";
            Assert.True(graph.Connect(flag.Output, onlyNew.Port));
            Assert.False(toggle.IsEnabled);
            ClickAction(window, "Save");
            var restored = ProjectFile.Load(project).Graph;
            Assert.Equal("new-files-only", Assert.Single(restored.Links).To.Id);
            Assert.Equal("true", Assert.Single(restored.Nodes[0].Fields, parameter => parameter.Definition.Id == "new-files-only").Value);
            graph.Disconnect(onlyNew.Port);
            Assert.True(toggle.IsEnabled && toggle.IsChecked == true);
        }
        finally
        {
            ClickAction(window, "Save");
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task OpenWithApplicationConnectorDisablesTheLiteralAndBrowseUntilDisconnected() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var open = graph.Add("open-with");
            var source = graph.Add("variable");
            var parameter = Assert.Single(open.Fields, field => field.Definition.Id == "application");
            parameter.Value = @"C:\Apps\Literal Viewer.exe";
            var card = new ContentPresenter { Content = open, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(card, "APPLICATION");
            var browse = Assert.Single(VisualDescendants(card).OfType<Button>(), button =>
                button.Visibility == Visibility.Visible && Equals(button.Content, "Browse…"));
            Assert.Equal(PortType.String, parameter.Port.Type);
            Assert.Single(VisualDescendants(card).OfType<WireConnector>(), connector =>
                connector.Visibility == Visibility.Visible && ReferenceEquals(parameter.Port, connector.DataContext));
            Assert.True(field.IsEnabled && browse.IsEnabled);
            Assert.True(graph.Connect(source.Output, parameter.Port));
            Assert.False(field.IsEnabled || browse.IsEnabled);
            graph.Disconnect(parameter.Port);
            Assert.True(field.IsEnabled && browse.IsEnabled);
            Assert.Equal(parameter.Value, field.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Filter by Extension", "filter-by-extension", null, false)]
    [InlineData("Check Application", "check-application", null, true)]
    [InlineData("Open Files by Extension", "open-files-by-extension", "filter-by-extension", true)]
    [InlineData("Open First File", "open-first-file", "select-range", true)]
    public Task OpenWithHelpersInsertFromPaletteWithTypedEditorsAndDedicatedIcons(string label, string id, string? selector, bool executable) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = label;
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            var definition = Assert.Single(matches.Items.OfType<NodeDefinition>(), entry => entry.Name == label);
            var palette = new ContentPresenter { Content = definition, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var icon = Assert.Single(VisualDescendants(palette).OfType<Image>()).Source;
            Assert.Same(window.FindResource($"NodeIcon.{id}"), icon);
            Assert.False(Assert.IsType<DrawingImage>(icon).Drawing.Bounds.IsEmpty);
            ClickPaletteRow(matches, label);

            var node = Assert.Single(graph.Nodes);
            var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(card, executable ? "APPLICATION" : "EXTENSION");
            Assert.Same(icon, Assert.Single(VisualDescendants(card).OfType<Image>()).Source);
            var parameter = Assert.Single(node.Fields, field => field.Definition.Id == (executable ? "application" : "value"));
            Assert.Equal(PortType.String, parameter.Port.Type);
            Assert.Equal(executable, parameter.Definition.IsExecutable);
            var buttons = VisualDescendants(card).OfType<Button>().Where(button =>
                button.Visibility == Visibility.Visible && Equals(button.Content, "Browse…"));
            var browse = executable ? Assert.Single(buttons) : null;
            if (!executable)
                Assert.Empty(buttons);
            Assert.True(field.IsEnabled);
            field.Text = executable ? @"C:\Apps\Viewer.exe" : ".pdf";
            var variable = graph.Add("variable");
            Assert.True(graph.Connect(variable.Output, parameter.Port));
            Assert.False(field.IsEnabled);
            if (browse is not null)
                Assert.False(browse.IsEnabled);
            graph.Disconnect(parameter.Port);
            Assert.True(field.IsEnabled && browse?.IsEnabled != false);
            Assert.Equal(parameter.Value, field.Text);

            if (selector is not null)
            {
                Assert.Equal(id, node.TemplateId);
                Assert.Equal(PortType.Files, Assert.Single(node.Outputs).Type);
                Assert.Equal(PortType.Files, node.Input!.Type);
                var child = Assert.IsType<WorkflowGraph>(node.Network);
                Assert.Contains(child.Nodes, item => item.Definition.Id == selector);
                if (executable)
                    Assert.Contains(child.Links, link => link.From.Id == "port" && link.To.Id == "application" && link.To.Node.Definition.Id == "open-with");
                if (selector == "filter-by-extension")
                {
                    Assert.Equal(PortType.String, Assert.Single(node.Fields, item => item.Definition.Id == "extension").Port.Type);
                    Assert.Contains(child.Links, link => link.From.Node.Output.Id == "port" && link.To.Id == "value" && link.To.Node.Definition.Id == "filter-by-extension");
                }
            }
            else
            {
                Assert.Equal(id, node.Definition.Id);
                Assert.Equal(executable ? PortType.Boolean : PortType.Files, node.Output.Type);
                if (executable)
                    Assert.Equal("Available", node.Output.Label);
                else
                    Assert.Null(node.Network);
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Archives", "rar unrar")]
    [InlineData("Images", "compress-image resize-image crop-image convert-image rotate-image flip-image change-colorspace-image strip-image-metadata")]
    [InlineData("PDF", "image-to-pdf docs-to-pdf extract-pdf-page combine-pdf extract-pdf-text ocr-pdf rotate-pdf compress-pdf")]
    [InlineData("Audio and Video", "convert-audio convert-video extract-audio remove-audio-silence extract-frame add-subtitles transcribe-audio trim-media normalize-audio mute-video")]
    public Task MediaFolderListsEditableRunToolTemplatesWithArtwork(string folderName, string ids) => RunOnSta(() =>
    {
        var expected = ids.Split(' ');
        var folder = Assert.Single(NodePaletteCatalog.Folders, entry => entry.Name == folderName);
        Assert.Equal(expected.Select(id => "template:" + id), folder.Nodes.Select(node => node.Id));
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            foreach (var (id, definition) in expected.Zip(folder.Nodes))
            {
                window.OpenNodePalette(new Point(80, 100));
                Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = definition.Name;
                var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
                var palette = new ContentPresenter { Content = definition, ContentTemplate = matches.ItemTemplate };
                Arrange(palette);
                var icon = Assert.Single(VisualDescendants(palette).OfType<Image>()).Source;
                Assert.Same(window.FindResource($"NodeIcon.{id}"), icon);
                Assert.False(Assert.IsType<DrawingImage>(icon).Drawing.Bounds.IsEmpty);
                ClickPaletteRow(matches, definition.Name);
                var node = Assert.Single(graph.Nodes, candidate => candidate.TemplateId == id);
                Assert.Equal(PortType.Files, node.Input!.Type);
                Assert.Contains(Assert.IsType<WorkflowGraph>(node.Network).Nodes, child => child.Definition.Id == "run-tool");
                var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
                Arrange(card);
                Assert.Same(icon, Assert.Single(VisualDescendants(card).OfType<Image>()).Source);
                if (id == "transcribe-audio")
                {
                    var format = Assert.Single(node.Fields, field => field.Definition.Id == "format");
                    var picker = Assert.Single(VisualDescendants(card).OfType<ComboBox>(),
                        box => box.Visibility == Visibility.Visible && box.DataContext == format);
                    Assert.Equal(new[] { ".txt", ".srt" }, picker.Items.Cast<string>());
                    Assert.Equal(".txt", picker.SelectedItem);
                    picker.SelectedIndex = 1;
                    Assert.Equal("srt", format.Value);
                }
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Filter by Name", "filter-by-name", "SEARCH TEXT", PortType.String, "log", "")]
    [InlineData("Filter by Size", "filter-by-size", "MINIMUM BYTES", PortType.Number, "1024", "0")]
    [InlineData("Filter by Text", "filter-by-text", "SEARCH TEXT", PortType.String, "todo", "")]
    public Task FileFiltersInsertFromTheFilesFolderWithWireableSettingsAndSharedIcons(string label, string id,
        string settingLabel, PortType type, string literal, string defaultValue) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var search = Assert.IsType<TextBox>(window.FindName("NodeSearch"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(80, 100));
            search.Text = "filter by";
            Assert.Single(matches.Items.OfType<NodeDefinition>(), item => item.Name == "Filter by Extension");
            Assert.Contains(matches.Items.OfType<NodeDefinition>(), item => item.Name == label);
            search.Text = "";
            ClickPaletteRow(matches, "Files");
            var entry = Assert.Single(matches.Items.OfType<NodeDefinition>(), item => item.Name == label);
            var palette = new ContentPresenter { Content = entry, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var icon = Assert.IsType<DrawingImage>(Assert.Single(VisualDescendants(palette).OfType<Image>()).Source);
            Assert.Same(window.FindResource($"NodeIcon.{id}"), icon);
            Assert.False(icon.Drawing.Bounds.IsEmpty);
            ClickPaletteRow(matches, label);

            var node = Assert.Single(graph.Nodes);
            Assert.Equal(id, node.TemplateId);
            Assert.Equal(PortType.Files, Assert.Single(node.Inputs, input => input.Id == "files").Type);
            Assert.Equal(new[] { "Matched", "Unmatched" }, node.Outputs.Select(output => output.Label));
            Assert.All(node.Outputs, output => Assert.Equal(PortType.Files, output.Type));
            var card = new ContentPresenter { Content = node, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(card, settingLabel);
            Assert.Same(icon, Assert.Single(VisualDescendants(card).OfType<Image>()).Source);
            var parameter = Assert.Single(node.Fields);
            Assert.Equal(type, parameter.Port.Type);
            Assert.Equal(defaultValue, field.Text);
            field.Text = literal;
            Assert.Equal(literal, parameter.Value);
            var variable = graph.Add("variable");
            variable.VariableType = type;
            Assert.True(graph.Connect(variable.Output, parameter.Port));
            Assert.False(field.IsEnabled);
            Assert.True(graph.Disconnect(parameter.Port));
            Assert.True(field.IsEnabled);
            Assert.Equal(literal, field.Text);

            var child = Assert.IsType<WorkflowGraph>(node.Network);
            child.Add("not");
            window.OpenNodePalette(new Point(540, 100));
            search.Text = label;
            ClickPaletteRow(matches, label);
            var fresh = graph.Nodes[^1];
            Assert.NotSame(child, fresh.Network);
            Assert.DoesNotContain(fresh.Network!.Nodes, item => item.Definition.Id == "not");
            Assert.Equal(defaultValue, Assert.Single(fresh.Fields).Value);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task GoRecursivePaletteInsertsEditableSubnetWithFolderAndDepth() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow();
        try
        {
            var project = Path.Combine(folder.FullName, "recursive.ndir");
            ProjectFile.Save(project, new WorkflowGraph(), new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = "Go Recursive";
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            ClickPaletteRow(matches, "Go Recursive");

            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var recipe = Assert.Single(graph.Nodes);
            Assert.Equal("go-recursive", recipe.TemplateId);
            Assert.NotNull(recipe.Network);
            Assert.Equal(PortType.Files, Assert.Single(recipe.Outputs).Type);
            Assert.Equal(new[] { "folder", "max-depth" }, recipe.Fields.Select(field => field.Definition.Id));

            var card = new ContentPresenter { Content = recipe, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var folderText = FindParameterField(card, "FOLDER");
            var depthText = FindParameterField(card, "MAX DEPTH (-1 = UNLIMITED)");
            Assert.Single(VisualDescendants(card).OfType<Button>(), button => button.Visibility == Visibility.Visible && Equals(button.Content, "Browse…"));
            Assert.Equal("", folderText.Text);
            Assert.Equal("0", depthText.Text);
            folderText.Text = "./input";
            depthText.Text = "1";
            Assert.Equal("1", recipe.Fields[1].Value);

            ClickAction(window, "Save");
            var reloaded = Assert.Single(ProjectFile.Load(project).Graph.Nodes);
            Assert.Equal(Path.Combine(folder.FullName, "input"), reloaded.Fields[0].Value);
            Assert.Equal("1", reloaded.Fields[1].Value);

            var movedFolder = Directory.CreateDirectory(Path.Combine(folder.FullName, "moved"));
            var movedProject = Path.Combine(movedFolder.FullName, "recursive.ndir");
            ProjectFile.Save(movedProject, graph, new(AutomaticPreview: false), folder.FullName);
            Assert.Equal(reloaded.Fields[0].Value, Assert.Single(ProjectFile.Load(movedProject).Graph.Nodes).Fields[0].Value);
        }
        finally
        {
            ClickAction(window, "Save");
            window.Close();
            folder.Delete(recursive: true);
        }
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
            ClickPaletteRow(matches, definition.Name);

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

    [Theory]
    [InlineData("")]
    [InlineData("file")]
    public Task PaletteHoverMovesTheOnlyRoundedHighlight(string query) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = query;
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            Arrange(matches);
            var first = Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(0));
            var hovered = Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(3));

            hovered.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
            {
                RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent
            });

            Assert.Equal(3, matches.SelectedIndex);
            var mutedOutline = Assert.IsType<SolidColorBrush>(window.FindResource("Frame")).Color;
            AssertOutline(first, Colors.Transparent);
            AssertOutline(hovered, mutedOutline);
            matches.SelectedIndex = 1;
            AssertOutline(hovered, Colors.Transparent);
            AssertOutline(Assert.IsType<ListBoxItem>(matches.ItemContainerGenerator.ContainerFromIndex(1)), mutedOutline);
        }
        finally { window.Close(); }

        static void AssertOutline(ListBoxItem item, Color expected)
        {
            var frame = Assert.IsType<Border>(item.Template.FindName("PaletteRowFrame", item));
            Assert.Equal(new Thickness(1), frame.BorderThickness);
            Assert.Equal(new CornerRadius(4), frame.CornerRadius);
            Assert.True(frame.UseLayoutRounding);
            Assert.True(frame.SnapsToDevicePixels);
            Assert.Equal(expected, Assert.IsType<SolidColorBrush>(frame.BorderBrush).Color);
            var fill = expected == Colors.Transparent ? Colors.Transparent : Color.FromRgb(44, 44, 44);
            Assert.Equal(fill, Assert.IsType<SolidColorBrush>(frame.Background).Color);
        }
    });

    [Fact]
    public Task OutputFollowsTheMostRecentlySelectedNode() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            AddConnectedFileChain(graph);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 4);
            var selected = editor.SelectedItems!;
            selected.Clear();
            selected.Add(graph.Nodes[1]);
            selected.Add(graph.Nodes[2]);
            Assert.Equal("> Sort", title.Text);
            selected.Remove(graph.Nodes[2]);
            Assert.Equal("> Filter by Extension", title.Text);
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
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            var variable = graph.Add(NodeKind.Variable);
            var template = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var presenter = new ContentPresenter { Content = extensionFilter, ContentTemplate = template };
            presenter.ApplyTemplate();
            var field = FindParameterField(presenter, "EXTENSION");
            Assert.True(field.IsEnabled);
            Assert.True(graph.Connect(variable.Output, extensionFilter.ValuePort));
            PumpUntil(window.Dispatcher, () => !field.IsEnabled);
            Assert.True(graph.Disconnect(extensionFilter.ValuePort));
            PumpUntil(window.Dispatcher, () => field.IsEnabled);
            Assert.Equal(".jpg", field.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SplitConditionConnectorSharesTheTextFieldAndDisablesItWhileWired() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var split = graph.Add("split");
            var variable = graph.Add("variable");
            variable.VariableType = PortType.Boolean;
            var presenter = new ContentPresenter { Content = split, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            var field = FindParameterField(presenter, "CONDITION");
            var port = split.InputPort("condition")!;
            var connector = Assert.Single(VisualDescendants(presenter).OfType<Connector>(), item => ReferenceEquals(item.DataContext, port));
            Assert.Equal("ParameterConnector", connector.Name);
            Assert.Equal(Visibility.Visible, connector.Visibility);
            Assert.Equal(PortType.Boolean, port.DisplayType);
            field.Text = "Name == example";
            Assert.True(graph.Connect(variable.Output, port));
            PumpUntil(window.Dispatcher, () => !field.IsEnabled);
            Assert.True(graph.Disconnect(port));
            PumpUntil(window.Dispatcher, () => field.IsEnabled);
            Assert.Equal("Name == example", field.Text);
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
    public Task OpeningTerminalLeavesItsSurfaceClearAndTextSelectable() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var header = Assert.IsType<ToggleButton>(window.FindName("TerminalPaneToggle"));
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            Toggle(true);
            Assert.True(terminal.Selection.IsEmpty);
            var host = Assert.IsType<ScrollViewer>(terminal.Template.FindName("PART_ContentHost", terminal));
            var surface = Assert.IsType<Border>(VisualTreeHelper.GetParent(host));
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(surface.Background).Color);

            var text = new Run("first line");
            Assert.IsType<Paragraph>(terminal.Document.Blocks.FirstBlock).Inlines.Add(text);
            Assert.True(terminal.Focus());
            terminal.Selection.Select(text.ContentStart, text.ContentStart.GetPositionAtOffset(5)!);
            Assert.Equal("first", terminal.Selection.Text);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, terminal));

            Toggle(false);
            Toggle(true);
            Assert.True(terminal.Selection.IsEmpty);
            Assert.Equal("first line", text.Text);

            void Toggle(bool visible)
            {
                header.IsChecked = visible;
                header.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task WorkflowTerminalSplitRestoresBothRowsAfterEitherHeaderIsToggled() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var splitter = Assert.IsType<GridSplitter>(window.FindName("OutputDivider"));
            var grid = Assert.IsType<Grid>(splitter.Parent);
            var preview = Assert.IsType<ToggleButton>(window.FindName("PreviewPaneToggle"));
            var terminal = Assert.IsType<ToggleButton>(window.FindName("TerminalPaneToggle"));
            var previewBody = Assert.IsType<Border>(window.FindName("PreviewPaneBody"));
            var terminalBody = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            var size = new Size(430, 460);
            Layout();
            Assert.True(preview.IsChecked == true);
            Assert.False(terminal.IsChecked == true);
            Assert.Equal(Visibility.Collapsed, terminalBody.Visibility);
            Assert.Equal(Visibility.Collapsed, splitter.Visibility);
            Assert.True(previewBody.ActualHeight > size.Height / 2);
            Assert.Same(preview.Style, terminal.Style);
            Assert.Equal(previewBody.Padding.Top, terminalBody.Padding.Top);
            Assert.Equal(previewBody.Padding.Bottom, terminalBody.Padding.Bottom);
            foreach (var header in new[] { preview, terminal })
            {
                header.ApplyTemplate();
                var plate = Assert.IsType<Border>(header.Template.FindName("Plate", header));
                Assert.Equal(new Thickness(0, 0, 0, 1), plate.BorderThickness);
                Assert.Equal(new Thickness(10, 0, 10, 0), plate.Padding);
            }

            Toggle(terminal, true);
            Assert.Equal(previewBody.ActualHeight, terminalBody.ActualHeight, 1);
            splitter.ApplyTemplate();
            var rule = Assert.IsType<Border>(splitter.Template.FindName("Handle", splitter));
            Assert.Same(preview.BorderBrush, rule.Background);
            Assert.Equal(preview.BorderThickness.Bottom, rule.Height);
            var before = previewBody.ActualHeight;
            splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            splitter.RaiseEvent(new DragDeltaEventArgs(0, 65) { RoutedEvent = Thumb.DragDeltaEvent });
            splitter.RaiseEvent(new DragCompletedEventArgs(0, 65, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Layout();
            var split = previewBody.ActualHeight;
            Assert.Equal(before + 65, split, 1);
            Toggle(terminal, false);
            Assert.Equal(Visibility.Collapsed, terminalBody.Visibility);
            Assert.True(previewBody.ActualHeight > split);
            Assert.True(terminal.ActualHeight > 0);
            Assert.False(splitter.IsEnabled);
            Toggle(preview, false);
            Assert.True(preview.ActualHeight > 0);
            Assert.True(terminal.ActualHeight > 0);
            Toggle(terminal, true);
            Assert.Equal(Visibility.Collapsed, previewBody.Visibility);
            Assert.True(terminalBody.ActualHeight > split);
            Toggle(preview, true);
            Assert.True(splitter.IsEnabled);
            Assert.Equal(split, previewBody.ActualHeight, 1);

            void Layout()
            {
                grid.Measure(size);
                grid.Arrange(new Rect(size));
            }

            void Toggle(ToggleButton button, bool open)
            {
                button.IsChecked = open;
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout();
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WorkflowTerminalShowsActualRunWithNoSelectionAndSurvivesPreviewAndTabs(bool clearTerminal) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-terminal-run-");
        var input = folder.CreateSubdirectory("input");
        var output = folder.CreateSubdirectory("out");
        File.WriteAllText(Path.Combine(input.FullName, "one.txt"), "actual input");
        File.WriteAllText(Path.Combine(input.FullName, "existing.txt"), "do not overwrite");
        File.WriteAllText(Path.Combine(output.FullName, "existing.txt"), "original destination");
        var copied = Path.Combine(output.FullName, "one.txt");
        var graph = new WorkflowGraph();
        var source = graph.Add("goto");
        source.Value = input.FullName;
        var copy = graph.Add("copy");
        copy.Value = output.FullName;
        Assert.True(graph.Connect(source.Output, copy.Input));
        var notice = graph.Add("throw-message");
        notice.Fields.Single(field => field.Definition.Id == "message").Value = "Terminal warning text";
        var path = Path.Combine(folder.FullName, "run.ndir");
        ProjectFile.Save(path, graph, new(AutomaticPreview: false));
        // Omit the setting for the default case, as in an older project file.
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        if (clearTerminal)
            json["options"]!.AsObject().Remove("automaticallyClearTerminal");
        else
            json["options"]!["automaticallyClearTerminal"] = false;
        File.WriteAllText(path, json.ToJsonString());
        if (!clearTerminal)
        {
            var (loadedGraph, options) = ProjectFile.Load(path);
            ProjectFile.Save(path, loadedGraph, options);
        }
        var window = new MainWindow(new WatchFolderPlaceholderPreferences());
        try
        {
            window.OpenProjects([path]);
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            Assert.True(terminal.IsReadOnly);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var preview = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 3);
            editor.SelectedItem = editor.Items[1];
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "one.txt"));
            Assert.False(File.Exists(copied));
            Assert.Empty(TerminalText(terminal));

            editor.SelectedItem = null;
            Assert.Null(editor.SelectedItem);
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("Run finished", StringComparison.Ordinal));
            Assert.Equal("actual input", File.ReadAllText(copied));
            Assert.Equal("original destination", File.ReadAllText(Path.Combine(output.FullName, "existing.txt")));
            var report = TerminalText(terminal);
            Assert.Contains("Copy (node 2): 1 copied.", report);
            Assert.Contains("Copy (node 2): Skipped:", report);
            Assert.Contains("existing.txt", report);
            Assert.Contains("Terminal warning text", report);

            editor.SelectedItem = editor.Items[0];
            preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Cast<PreviewRow>().Any(row => row.Name == "one.txt"));
            Assert.Equal(report, TerminalText(terminal));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var active = tabs.SelectedIndex;
            ClickAction(window, "New");
            Assert.Empty(TerminalText(terminal));
            tabs.SelectedIndex = active;
            Assert.Equal(report, TerminalText(terminal));
            var toggle = Assert.IsType<ToggleButton>(window.FindName("TerminalPaneToggle"));
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(report, TerminalText(terminal));

            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(clearTerminal ? "" : report, TerminalText(terminal));
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).Length > (clearTerminal ? 0 : report.Length));
            var nextReport = clearTerminal ? TerminalText(terminal) : TerminalText(terminal)[report.Length..];
            Assert.DoesNotContain("Copy (node 2): 1 copied.", nextReport);
            Assert.Contains("Run finished", nextReport);
            Assert.Contains("Terminal warning text", TerminalText(terminal));
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public Task AdministratorProjectMenuHandsOffOnlyAfterAnyRequiredSave(bool dirty, bool save, bool declineUac, bool saveFails) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var executable = Path.Combine(AppContext.BaseDirectory, "NodeDir.Desktop.exe");
        var launches = new List<ProcessStartInfo>();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: new(false, () => executable, info =>
        {
            launches.Add(info);
            if (declineUac) throw new System.ComponentModel.Win32Exception(1223);
            if (info.ArgumentList.Count == 3)
            {
                using var acknowledged = EventWaitHandle.OpenExisting(info.ArgumentList[2]);
                acknowledged.Set();
            }
        }));
        try
        {
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var otherTab = Assert.Single(tabs.Items);
            window.OpenProjects([fixture.Path]);
            var sourceTab = tabs.SelectedItem;
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var before = File.ReadAllBytes(fixture.Path);
            var target = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "unsaved output");
            var item = ActionItem(window, "OpenAdministrator");
            Assert.Equal("Open with Administrator Privileges", item.Header);
            Assert.Equal("_Project", Assert.IsType<MenuItem>(item.Parent).Header);
            Assert.True(item.IsEnabled);
            if (dirty)
            {
                window.Show();
                window.UpdateLayout();
                var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
                var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(graph.Nodes[1]));
                var text = Assert.Single(VisualDescendants(container).OfType<NodeParameterTextBox>(), field => field.IsVisible);
                text.SetCurrentValue(TextBox.TextProperty, target);
                text.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                using var locked = saveFails ? File.Open(fixture.Path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                AdministratorRunFixture.ChooseInDialog(window, "Open with Administrator Privileges", "admin-request", save,
                    () => ClickAction(window, "OpenAdministrator"), () =>
                    {
                        Assert.Empty(launches);
                        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
                    });
            }
            else ClickAction(window, "OpenAdministrator");
            PumpUntil(window.Dispatcher, () => Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).IsEnabled);
            if (dirty && (!save || saveFails))
            {
                Assert.Empty(launches);
                Assert.Equal(before, File.ReadAllBytes(fixture.Path));
                Assert.Equal(target, graph.Nodes[1].Value);
            }
            else
            {
                var launch = Assert.Single(launches);
                Assert.Equal(executable, launch.FileName);
                Assert.Equal(Path.GetDirectoryName(executable), launch.WorkingDirectory);
                Assert.True(launch.UseShellExecute);
                Assert.Equal("runas", launch.Verb);
                Assert.Equal(3, launch.ArgumentList.Count);
                Assert.Equal("--administrator-open", launch.ArgumentList[0]);
                Assert.Equal(fixture.Path, launch.ArgumentList[1]);
                Assert.Matches(@"^Local\\NodeDir-Administrator-[a-f0-9]{32}$", launch.ArgumentList[2]);
                Assert.Empty(launch.Arguments);
                if (dirty) Assert.Equal(target, ProjectFile.Load(fixture.Path).Item1.Nodes[1].Value);
                else Assert.Equal(before, File.ReadAllBytes(fixture.Path));
                if (declineUac)
                    Assert.Contains("Windows elevation was declined", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            }
            if ((!dirty || (save && !saveFails)) && !declineUac)
            {
                // Do not mistake Process.Start returning for a successful transfer.
                PumpUntil(window.Dispatcher, () => !tabs.Items.Contains(sourceTab));
                Assert.Same(otherTab, Assert.Single(tabs.Items));
            }
            else Assert.Same(graph, window.DataContext);
            Assert.False(File.Exists(fixture.Copied));
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            if (dirty && (!save || saveFails)) ClickAction(window, "Save"); // Leave no dirty tab for cleanup.
            window.Close();
        }
    });

    [Theory]
    [InlineData("switched tab")]
    [InlineData("changed source")]
    [InlineData("no acknowledgment")]
    [InlineData("launch failure")]
    public Task AdministratorTransferClosesOnlyTheAcknowledgedUnchangedSource(string outcome) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var launched = new TaskCompletionSource<ProcessStartInfo>();
        var timeout = TimeSpan.FromSeconds(outcome == "no acknowledgment" ? 1 : 5);
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: new(false,
            () => Path.Combine(AppContext.BaseDirectory, "NodeDir.Desktop.exe"), info =>
            {
                launched.SetResult(info);
                if (outcome == "launch failure") throw new InvalidOperationException("Fake launch failure.");
            }, timeout));
        var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
        var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
        var banner = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
        try
        {
            window.Show();
            var otherTab = Assert.Single(tabs.Items);
            var otherGraph = Assert.IsType<WorkflowGraph>(window.DataContext);
            window.OpenProjects([fixture.Path]);
            var sourceTab = tabs.SelectedItem;
            var sourceGraph = Assert.IsType<WorkflowGraph>(window.DataContext);
            ClickAction(window, "OpenAdministrator");
            Assert.False(editor.IsEnabled);
            Assert.True(tabs.IsEnabled);
            PumpUntil(window.Dispatcher, () => launched.Task.IsCompleted);
            var arguments = launched.Task.GetAwaiter().GetResult().ArgumentList.ToArray();
            if (outcome == "switched tab")
            {
                tabs.SelectedItem = otherTab;
                Assert.True(editor.IsEnabled);
                Assert.Contains(sourceTab, tabs.Items.Cast<object>());
                // Run the actual child startup protocol on a separate STA; never launch or elevate a process.
                var child = RunOnSta(() =>
                {
                    var elevated = StartAdministratorFixture(true, arguments);
                    try { Assert.Equal(2, Assert.IsType<WorkflowGraph>(elevated.DataContext).Nodes.Count); }
                    finally { elevated.Close(); }
                });
                PumpUntil(window.Dispatcher, () => child.IsCompleted);
                child.GetAwaiter().GetResult();
                Assert.Same(otherGraph, window.DataContext);
                Assert.Same(otherTab, Assert.Single(tabs.Items));
            }
            else
            {
                if (outcome == "changed source")
                {
                    sourceGraph.Nodes[1].Value = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "changed output");
                    using var loaded = EventWaitHandle.OpenExisting(arguments[2]);
                    using var grant = EventWaitHandle.OpenExisting(arguments[2] + "-grant");
                    loaded.Set();
                    PumpUntil(window.Dispatcher, () => editor.IsEnabled);
                    Assert.False(grant.WaitOne(0));
                    Assert.Contains("could not be transferred safely", banner.Text);
                }
                else
                {
                    PumpUntil(window.Dispatcher, () => editor.IsEnabled);
                    Assert.Contains(outcome == "launch failure" ? "Fake launch failure" : "did not confirm opening", banner.Text);
                }
                Assert.Same(sourceGraph, window.DataContext);
                Assert.Same(sourceTab, tabs.SelectedItem);
                Assert.Equal(2, tabs.Items.Count);
            }
            Assert.True(window.IsVisible);
            Assert.False(File.Exists(fixture.Copied));
        }
        finally
        {
            if (outcome == "changed source") ClickAction(window, "Save");
            window.Close();
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AdministratorTransferRefusesAWatcherOrPendingDebugOperations(bool watching) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture(watching ? "Watch Folder" : null);
        var attempts = 0;
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: new(false,
            () => { Interlocked.Increment(ref attempts); return "unexpected.exe"; }, _ => { }));
        try
        {
            window.OpenProjects([fixture.Path]);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var sourceTab = tabs.SelectedItem;
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            if (!watching) ClickDebugMode(window);
            AdministratorRunFixture.Run(window);
            var busyLabel = watching ? "Kill" : "Undo";
            PumpUntil(window.Dispatcher, () => label.Text == busyLabel && File.Exists(fixture.Copied));
            ClickAction(window, "OpenAdministrator");
            Assert.Contains(watching ? "Stop Watch Folder" : "Undo pending Debug Mode file operations",
                Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            Assert.Equal(0, attempts);
            Assert.Same(sourceTab, tabs.SelectedItem);
            Assert.Equal(busyLabel, label.Text);
            AdministratorRunFixture.Run(window);
            PumpUntil(window.Dispatcher, () => label.Text == "Run");
            Assert.Equal(watching, File.Exists(fixture.Copied));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AdministratorProjectMenuPromptsToSaveAnUntitledTab() => RunOnSta(() =>
    {
        var window = StartAdministratorFixture(false, []);
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AdministratorRunFixture.ChooseInDialog(window, "Open with Administrator Privileges", "Untitled", approve: false,
                () => ClickAction(window, "OpenAdministrator"));
            Assert.Same(graph, window.DataContext);
            Assert.Single(Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false, "valid", false)]
    [InlineData(true, "none", false)]
    [InlineData(true, "valid", true)]
    [InlineData(true, "missing token", false)]
    [InlineData(true, "bad token", false)]
    [InlineData(true, "expired token", false)]
    [InlineData(true, "invalid document", false)]
    [InlineData(true, "extra", false)]
    [InlineData(true, "wrong flag", false)]
    [InlineData(true, "relative", false)]
    [InlineData(true, "noncanonical", false)]
    [InlineData(true, "UNC", false)]
    public Task AdministratorStartupOnlyOpensAnExactElevatedHandoff(bool elevated, string input, bool opens) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var before = File.ReadAllBytes(fixture.Path);
        var capability = @"Local\NodeDir-Administrator-" + Guid.NewGuid().ToString("N");
        using var loaded = new EventWaitHandle(false, EventResetMode.ManualReset, capability);
        using var grant = new EventWaitHandle(true, EventResetMode.ManualReset, capability + "-grant");
        var invalid = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "invalid.ndir");
        File.WriteAllText(invalid, "not a project");
        string[] args = input switch
        {
            "none" => [],
            "missing token" => ["--administrator-open", fixture.Path],
            "bad token" => ["--administrator-open", fixture.Path, capability + "-grant"],
            "expired token" => ["--administrator-open", fixture.Path, @"Local\NodeDir-Administrator-" + Guid.NewGuid().ToString("N")],
            "invalid document" => ["--administrator-open", invalid, capability],
            "extra" => ["--administrator-open", fixture.Path, capability, "--run"],
            "wrong flag" => ["--run", fixture.Path, capability],
            "relative" => ["--administrator-open", Path.GetFileName(fixture.Path), capability],
            "noncanonical" => ["--administrator-open", Path.GetDirectoryName(fixture.Path)! + @"\\" + Path.GetFileName(fixture.Path), capability],
            "UNC" => ["--administrator-open", @"\\invalid.invalid\share\test.ndir", capability],
            _ => ["--administrator-open", fixture.Path, capability]
        };
        var window = StartAdministratorFixture(elevated, args);
        try
        {
            window.Show();
            window.UpdateLayout();
            var title = elevated ? "NodeDir (Administrator)" : "NodeDir";
            Assert.Equal(title, window.Title);
            var captionIcon = Assert.IsType<Image>(window.FindName("CaptionIcon"));
            Assert.Equal(title, Assert.Single(Assert.IsType<DockPanel>(captionIcon.Parent).Children.OfType<TextBlock>()).Text);
            Assert.Equal(!elevated, ActionItem(window, "OpenAdministrator").IsEnabled);
            Assert.Single(Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(opens ? 2 : 0, graph.Nodes.Count);
            Assert.Equal(opens, loaded.WaitOne(0));
            if (elevated)
                Assert.False(Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle")).IsEnabled);
            if (opens)
            {
                Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).SelectedItems!.Add(graph.Nodes[1]);
                Assert.Empty(Assert.IsType<ListBox>(window.FindName("PreviewFiles")).Items);
            }
            Assert.Empty(fixture.Terminal(window));
            Assert.False(File.Exists(fixture.Copied));
            Assert.Equal(before, File.ReadAllBytes(fixture.Path));
        }
        finally { window.Close(); }
    });

    private static MainWindow StartAdministratorFixture(bool elevated, string[] args)
    {
        var elevation = new RunElevation(elevated,
            () => throw new InvalidOperationException("Startup must not resolve a launcher."),
            _ => throw new InvalidOperationException("Startup must not launch."));
        return new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: elevation, startupArguments: args);
    }

    [Fact]
    public Task ElevatedEditorRequiresConsentForEachManualSnapshotAndKeepsItsTerminalOutput() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var window = StartAdministratorFixture(true, []);
        try
        {
            window.OpenProjects([fixture.Path]);
            Assert.Contains("Administrator", window.Title);
            Assert.False(Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle")).IsEnabled);
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Contains("Preview is unavailable", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            Assert.Empty(fixture.Terminal(window));
            Assert.False(File.Exists(fixture.Copied));
            // A change while the modal is pumping invalidates the pending approval.
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var originalTarget = graph.Nodes[1].Value;
            fixture.RunWithConsent(window, "Run project as administrator", approve: true,
                inspect: () => graph.Nodes[1].Value = "");
            Assert.Contains("project changed during confirmation", fixture.Terminal(window));
            Assert.False(File.Exists(fixture.Copied));
            graph.Nodes[1].Value = originalTarget;
            fixture.RunWithConsent(window, "Run project as administrator", approve: true);
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run finished", StringComparison.Ordinal));
            Assert.Equal("test bytes", File.ReadAllText(fixture.Copied));
            Assert.Contains("Copy (node 2): 1 copied.", fixture.Terminal(window));
            File.Delete(fixture.Copied);
            fixture.RunWithConsent(window, "Run project as administrator", approve: false);
            Assert.False(File.Exists(fixture.Copied));
            Assert.Contains("not approved", fixture.Terminal(window));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("Watch Folder")]
    [InlineData("Debug Mode")]
    [InlineData("Open With")]
    public Task AdministratorRunRejectsUnsupportedModesBeforeLaunchingOrWriting(string feature) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture(feature);
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: new(true,
            () => throw new InvalidOperationException("Unsupported mode must not resolve an executable."),
            _ => throw new InvalidOperationException("Unsupported mode must not launch.")));
        try
        {
            window.OpenProjects([fixture.Path]);
            if (feature == "Debug Mode")
            {
                ClickDebugMode(window);
                Assert.Contains("Debug Mode is unavailable", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
                var menu = Assert.IsType<Button>(window.FindName("RunOptionsButton")).ContextMenu;
                Assert.False(Assert.IsType<MenuItem>(Assert.Single(menu.Items)).IsChecked);
            }
            else
            {
                AdministratorRunFixture.Run(window);
                Assert.Contains($"not supported with {feature}", fixture.Terminal(window));
            }
            Assert.False(File.Exists(fixture.Copied));
            Assert.Equal("Run", Assert.IsType<TextBlock>(window.FindName("RunProjectLabel")).Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ProjectPreferencesSaveTerminalOptionAndOmitLegacyAdministratorOption() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences());
        try
        {
            window.OpenProjects([fixture.Path]);
            new WindowInteropHelper(window).EnsureHandle();
            var apply = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>());
                try
                {
                    var form = Assert.Single(VisualDescendants(dialog).OfType<PreferencesForm>());
                    Assert.True(form.AutomaticallyClearTerminal.IsChecked);
                    Assert.Null(form.FindName("RunAsAdministrator"));
                    form.AutomaticallyClearTerminal.IsChecked = false;
                    Assert.Single(VisualDescendants(dialog).OfType<Button>(), button => button.IsDefault)
                        .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickAction(window, "Preferences");
            apply.Task.GetAwaiter().GetResult();
            ClickAction(window, "Save");
            var (_, options) = ProjectFile.Load(fixture.Path);
            Assert.False(options.AutomaticallyClearTerminal);
            Assert.DoesNotContain("runAsAdministrator", File.ReadAllText(fixture.Path));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task WatchPlaceholderEditorWrapsLongNamesAndScrollsOnlyVertically() => RunOnSta(() =>
    {
        var preferences = new WatchFolderPlaceholderPreferences();
        var window = new MainWindow(preferences) { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            new WindowInteropHelper(window).EnsureHandle();
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>());
                try
                {
                    var form = Assert.Single(VisualDescendants(dialog).OfType<PreferencesForm>());
                    var tabs = Assert.Single(VisualDescendants(form).OfType<TabControl>());
                    tabs.SelectedIndex = 1;
                    var box = form.PlaceholderFiles;
                    dialog.UpdateLayout();
                    var host = Assert.IsType<ScrollViewer>(box.Template.FindName("PART_ContentHost", box));
                    Assert.Equal(preferences.WatchFolderPlaceholders, box.Text);
                    SetText("IMAGE.png");
                    Assert.Equal(1, box.LineCount);
                    var oneLineHeight = box.ActualHeight;
                    var left = box.GetRectFromCharacterIndex(0).Left;
                    Assert.Equal(TextAlignment.Left, box.TextAlignment);
                    Assert.Equal(0, host.ScrollableHeight);

                    var name = new string('W', 100) + ".txt";
                    SetText(name);
                    var longNameLines = box.LineCount;
                    Assert.True(longNameLines > 1);
                    Assert.True(box.GetRectFromCharacterIndex(name.Length - 1).Top > box.GetRectFromCharacterIndex(0).Top);
                    Assert.InRange(box.ActualHeight, oneLineHeight + 1, box.MaxHeight);
                    Assert.Equal(0, host.ScrollableHeight);
                    CheckLineBounds();

                    const string prefix = "first.txt, ";
                    SetText(prefix + name + ", tail.txt");
                    var mixedLines = box.LineCount;
                    var firstLineY = box.GetRectFromCharacterIndex(0).Top;
                    var tokenStartLineY = box.GetRectFromCharacterIndex(prefix.Length).Top;
                    Assert.True(box.GetRectFromCharacterIndex(prefix.Length + name.Length - 1).Top > tokenStartLineY);
                    CheckLineBounds();

                    SetText(string.Join(", ", Enumerable.Repeat(prefix + name + ", tail.txt", 8)));
                    Assert.Equal(84, box.ActualHeight);
                    Assert.True(host.ScrollableHeight > 0);
                    var scrollableHeight = host.ScrollableHeight;
                    box.ScrollToEnd();
                    dialog.UpdateLayout();
                    Assert.True(host.VerticalOffset > 0);
                    Assert.Equal(0, host.ScrollableWidth);
                    output.WriteLine($"Preferences: single sample at {oneLineHeight} DIP, left inset {left} DIP; uninterrupted filename {longNameLines} lines; mixed {mixedLines} lines (prefix y={firstLineY}, token y={tokenStartLineY}); capped at {box.ActualHeight} DIP, scrollable height {scrollableHeight} DIP.");

                    SetText("IMAGE.png");
                    Assert.Equal(oneLineHeight, box.ActualHeight);
                    Assert.Equal(0, host.ScrollableHeight);

                    void SetText(string value)
                    {
                        box.Text = value;
                        dialog.UpdateLayout();
                        Assert.Equal(value, box.Text);
                        Assert.Equal(0, host.ScrollableWidth);
                    }

                    void CheckLineBounds()
                    {
                        var bounds = host.TransformToAncestor(box).TransformBounds(new Rect(host.RenderSize));
                        for (int line = 0; line < box.LineCount; ++line)
                        {
                            var start = box.GetCharacterIndexFromLineIndex(line);
                            var end = start + box.GetLineLength(line) - 1;
                            Assert.InRange(box.GetRectFromCharacterIndex(start).Left, bounds.Left, bounds.Right);
                            Assert.InRange(box.GetRectFromCharacterIndex(end, trailingEdge: true).Right, bounds.Left, bounds.Right);
                        }
                    }
                }
                finally { dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickAction(window, "Preferences");
            inspect.Task.GetAwaiter().GetResult();
        }
        finally { window.Close(); }
    });

    private sealed class AdministratorRunFixture : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-admin-run-");
        internal string Path { get; }
        internal string Copied { get; }

        internal AdministratorRunFixture(string? feature = null)
        {
            var input = _folder.CreateSubdirectory("input");
            File.WriteAllText(System.IO.Path.Combine(input.FullName, "file.txt"), "test bytes");
            var output = _folder.CreateSubdirectory("out");
            Copied = System.IO.Path.Combine(output.FullName, "file.txt");
            var graph = new WorkflowGraph();
            var source = graph.Add(feature == "Watch Folder" ? "watch-folder" : "goto", new Point(90, 100));
            source.Value = input.FullName;
            var copy = graph.Add("copy", new Point(400, 100));
            copy.Value = output.FullName;
            Assert.True(graph.Connect(source.Output, copy.Input));
            Path = System.IO.Path.Combine(_folder.FullName, "admin-request with spaces.ndir");
            if (feature == "Open With")
                Assert.True(graph.Connect(source.Output, graph.Add("open-with").Input));
            if (feature == "Run Tool")
            {
                var tool = graph.Add("run-tool");
                var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
                var app = System.IO.Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, "dotnet.exe");
                tool.Fields.Single(field => field.Definition.Id == "expression").Value = $"\"{app}\" --version";
                Assert.True(graph.Connect(source.Output, tool.Input));
                File.WriteAllText(System.IO.Path.Combine(input.FullName, "second.txt"), "second row");
                var later = graph.Add("copy");
                later.Value = System.IO.Path.Combine(_folder.FullName, "later");
                Assert.True(graph.Connect(source.Output, later.Input));
            }
            ProjectFile.Save(Path, graph, new(Autosave: true, FitOnOpen: false), _folder.FullName);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path))!;
            json["options"]!["runAsAdministrator"] = true;
            File.WriteAllText(Path, json.ToJsonString());
        }

        internal static void Run(MainWindow window) =>
            Assert.IsType<Button>(window.FindName("RunProjectButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        internal string Terminal(MainWindow window) => TerminalText(Assert.IsType<RichTextBox>(window.FindName("TerminalOutput")));

        internal void RunWithConsent(MainWindow window, string title, bool approve, Action? inspect = null) =>
            ChooseInDialog(window, title, "admin-request", approve, () => Run(window), inspect);

        internal static void ChooseInDialog(MainWindow window, string title, string projectName, bool approve, Action invoke, Action? inspect = null)
        {
            var ownerHandle = new WindowInteropHelper(window).EnsureHandle();
            var confirm = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                try
                {
                    Assert.Equal(title, dialog.Title);
                    Assert.True(Assert.IsType<Button>(dialog.FindName("CancelAction")).IsDefault);
                    Assert.Contains(projectName, Assert.IsType<TextBlock>(dialog.FindName("MessageText")).Text);
                    inspect?.Invoke();
                    if (approve)
                        Assert.IsType<Button>(dialog.FindName("PrimaryAction")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            invoke();
            PumpUntil(window.Dispatcher, () => confirm.Task.IsCompleted);
            confirm.Task.GetAwaiter().GetResult();
        }

        public void Dispose() => _folder.Delete(recursive: true);
    }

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
            var previewPanel = Assert.Single(grid.Children.OfType<Border>());
            Assert.Equal(Color.FromRgb(18, 18, 18), Assert.IsType<SolidColorBrush>(previewPanel.Background).Color);
            var preview = grid.ColumnDefinitions[Grid.GetColumn(splitter) + 1];
            var viewport = new Size(1100, 500);
            grid.Measure(viewport);
            grid.Arrange(new Rect(viewport));
            var handle = Assert.IsType<Border>(splitter.Template.FindName("Handle", splitter));
            Assert.Equal(1.6, handle.ActualWidth, 4);
            Assert.True(splitter.ActualWidth > handle.ActualWidth);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeleteRemovesSelectedWiresAndNodesTogether(bool includeNodes) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(graph);
            var links = graph.Links.Take(2).ToArray();
            var variable = graph.Add(NodeKind.Variable);
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
            Assert.True(graph.Connect(variable.Output, extensionFilter.ValuePort));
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
            var removedNodes = includeNodes ? new[] { links[0].From.Node, links[0].To.Node } : [];
            foreach (var node in removedNodes)
                editor.SelectedItems!.Add(node);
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
            Assert.Null(editor.FocusVisualStyle);
            editor.Focus();
            Assert.True(editor.IsKeyboardFocusWithin);
            var delete = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor)!, 0, Key.Delete)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            editor.RaiseEvent(delete);
            Assert.True(delete.Handled);
            Assert.Equal(keep.Where(link => !removedNodes.Contains(link.From.Node) && !removedNodes.Contains(link.To.Node)), graph.Links.ToArray());
            Assert.Equal(nodes.Except(removedNodes), graph.Nodes.ToArray());
            Assert.Empty(editor.SelectedConnections);
            ClickAction(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(4, restored.Links.Count);
            Assert.Equal(nodes.Length, restored.Nodes.Count);
        }
        finally
        {
            if (ActionItem(window, "Undo").IsEnabled)
                ClickAction(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task BranchedCanvasKeepsNodeSelectionDistinctWithoutMovingConnectors() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var folder = graph.Add(NodeKind.GoTo);
            var copy = graph.Add(NodeKind.Copy);
            var filter = graph.Add(NodeKind.FilterByExtension);
            var variable = graph.Add(NodeKind.Variable);
            Assert.True(graph.Connect(folder.Output, copy.Input));
            Assert.True(graph.Connect(folder.Output, filter.Input));
            Assert.True(graph.Connect(variable.Output, filter.ValuePort));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            PumpUntil(window.Dispatcher, () => graph.Nodes.All(node => editor.ItemContainerGenerator.ContainerFromItem(node) is ItemContainer));
            window.UpdateLayout();

            Border Frame(NodeCard node) => Assert.Single(VisualDescendants(
                Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node)))
                .OfType<Border>(), border => border.Name == "GraphNodeFrame");
            var frame = Frame(filter);
            var idle = Assert.IsType<SolidColorBrush>(frame.BorderBrush).Color;
            var fill = Assert.IsType<SolidColorBrush>(frame.Background).Color;
            var grid = Assert.IsType<DrawingBrush>(Assert.IsType<Grid>(editor.Parent).Background);
            var dots = Assert.IsType<SolidColorBrush>(Assert.IsType<GeometryDrawing>(Assert.IsType<DrawingGroup>(grid.Drawing).Children[1]).Brush).Color;
            Assert.True(dots.R < idle.R);
            Assert.True(fill.R < idle.R);
            var anchor = filter.ValuePort.Anchor;
            var bounds = frame.RenderSize;
            editor.SelectedItem = filter;
            window.UpdateLayout();
            var selected = Assert.IsType<SolidColorBrush>(frame.BorderBrush).Color;
            Assert.True(selected.R > idle.R);
            Assert.Equal(idle, Assert.IsType<SolidColorBrush>(Frame(copy).BorderBrush).Color);
            Assert.Equal(bounds, frame.RenderSize);
            Assert.Equal(anchor, filter.ValuePort.Anchor);
            Assert.Equal(3, graph.Links.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SelectedNodeKeepsKeyboardFocusWithoutAnExtraFocusOutline() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = graph.Add(NodeKind.GoTo);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            PumpUntil(window.Dispatcher, () => editor.ItemContainerGenerator.ContainerFromItem(node) is ItemContainer);
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            editor.SelectedItem = node;
            container.Focus();
            Assert.True(container.IsKeyboardFocused);

            // Exercise WPF's focus-adorner path without sending a system-wide Alt+Tab.
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var navigation = typeof(KeyboardNavigation);
            var showAlways = navigation.GetProperty("AlwaysShowFocusVisual", flags)!;
            var previous = showAlways.GetValue(null);
            try
            {
                showAlways.SetValue(null, true);
                navigation.GetMethod("ShowFocusVisual", flags)!.Invoke(null, null);
                var layer = AdornerLayer.GetAdornerLayer(container);
                Assert.NotNull(layer);
                Assert.Empty(layer.GetAdorners(container) ?? []);
                Assert.True(container.IsSelected);
            }
            finally { showAlways.SetValue(null, previous); }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task DragSelectionCrossingAWireSelectsItWithoutSelectingItsEndpoints() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
        var window = new MainWindow(new WatchFolderPlaceholderPreferences());
        try
        {
            var graph = new WorkflowGraph();
            var variable = graph.Add(NodeKind.Variable);
            var source = graph.Add(NodeKind.GoTo);
            var extensionFilter = graph.Add(NodeKind.FilterByExtension);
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
                (PortType.Files, extensionFilter.Input, Color.FromRgb(94, 167, 242)),
                (PortType.String, extensionFilter.ValuePort, Color.FromRgb(235, 198, 83)),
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
    public Task AboutMenuOpensTheOwnedNodeDirInformationDialog() => RunOnSta(() =>
    {
        var window = new MainWindow(new WatchFolderPlaceholderPreferences())
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            var ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                var dismissed = false;
                dialog.Closed += (_, _) => dismissed = true;
                try
                {
                    Assert.Same(window, dialog.Owner);
                    Assert.False(ModalTestWindow.IsWindowEnabled(ownerHandle));
                    Assert.Equal("About NodeDir", dialog.Title);
                    var surface = Assert.IsType<Border>(dialog.Content);
                    Assert.Equal(new Thickness(0.85), surface.BorderThickness);
                    Assert.False(surface.UseLayoutRounding);
                    Assert.Equal(Color.FromRgb(85, 85, 85), Assert.IsType<SolidColorBrush>(surface.BorderBrush).Color);
                    Assert.True(surface.CornerRadius.TopLeft >= 6);
                    Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(dialog.Background).Color);
                    Assert.Equal(Color.FromRgb(28, 28, 28), Assert.IsType<SolidColorBrush>(surface.Background).Color);
                    var caption = Assert.IsType<DialogCaption>(dialog.FindName("Caption"));
                    var icon = Assert.IsAssignableFrom<BitmapFrame>(window.Icon);
                    Assert.Contains(icon.Decoder.Frames, frame => frame.PixelWidth == 16 && frame.PixelHeight == 16);
                    Assert.Contains(icon.Decoder.Frames, frame => frame.PixelWidth == 256 && frame.PixelHeight == 256);
                    var mainIcon = Assert.IsType<Image>(window.FindName("CaptionIcon"));
                    var dialogIcon = Assert.IsType<Image>(caption.FindName("ApplicationIcon"));
                    var vector = Assert.IsType<DrawingImage>(mainIcon.Source);
                    Assert.Same(vector, dialogIcon.Source);
                    Assert.Equal(new Size(16, 16), new Size(mainIcon.Width, mainIcon.Height));
                    Assert.Equal(mainIcon.RenderSize, dialogIcon.RenderSize);
                    var mainTitle = Assert.IsType<TextBlock>(window.FindName("CaptionTitle"));
                    var dialogTitle = Assert.IsType<TextBlock>(caption.FindName("TitleText"));
                    Assert.Equal(13, mainTitle.FontSize);
                    Assert.Equal(mainTitle.FontSize, dialogTitle.FontSize);
                    Assert.Equal(mainTitle.FontFamily.Source, dialogTitle.FontFamily.Source);
                    Assert.Equal(mainTitle.FontWeight, dialogTitle.FontWeight);
                    foreach (var pixels in new[] { 16, 20 })
                    {
                        var visual = new DrawingVisual();
                        using (var context = visual.RenderOpen())
                            context.DrawImage(vector, new Rect(0, 0, pixels, pixels));
                        var bitmap = new RenderTargetBitmap(pixels, pixels, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        var bytes = new byte[pixels * pixels * 4];
                        bitmap.CopyPixels(bytes, pixels * 4, 0);
                        Assert.Contains(Enumerable.Range(0, pixels * pixels), index => bytes[index * 4 + 3] is > 0 and < 255);
                    }
                    Assert.Equal(FontWeights.Normal, Assert.IsType<TextBlock>(caption.FindName("TitleText")).FontWeight);
                    var message = Assert.IsType<TextBlock>(dialog.FindName("MessageText"));
                    Assert.Equal("NodeDir version 0.0.050", message.Text);
                    Assert.Equal(FontWeights.Normal, message.FontWeight);
                    var body = Assert.IsType<Grid>(dialog.FindName("MessagePanel"));
                    Assert.Equal(Color.FromRgb(22, 22, 22), Assert.IsType<SolidColorBrush>(body.Background).Color);
                    var ok = Assert.IsType<Button>(dialog.FindName("PrimaryAction"));
                    Assert.Equal("OK", ok.Content);
                    Assert.True(ok.IsDefault);
                    Assert.True(ok.IsCancel);
                    ok.ApplyTemplate();
                    var plate = Assert.IsType<Border>(VisualTreeHelper.GetChild(ok, 0));
                    var fill = Assert.IsType<SolidColorBrush>(plate.Background).Color;
                    Assert.InRange(fill.R, 30, 65);
                    Assert.Equal(fill.R, fill.G);
                    Assert.Equal(fill.R, fill.B);
                    Assert.False(Assert.IsType<Button>(dialog.FindName("SecondaryAction")).IsVisible);
                    Assert.False(Assert.IsType<Button>(dialog.FindName("CancelAction")).IsVisible);
                    var close = Assert.IsType<Button>(caption.FindName("TitleClose"));
                    var captionClose = Assert.IsType<Button>(window.FindName("CaptionClose"));
                    Assert.Same(close.FindResource("WindowCloseButton"), close.Style);
                    Assert.Equal(captionClose.Content.ToString(), close.Content.ToString());
                    ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(close)).Invoke();
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.True(dismissed);
                }
                finally { if (!dismissed) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickAction(window, "About");
            Assert.True(inspect.Task.IsCompleted);
            inspect.Task.GetAwaiter().GetResult();
            Assert.True(ModalTestWindow.IsWindowEnabled(ownerHandle));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HelpMenuListsOnlyTheSupportedEntries() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var help = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Help"));
            Assert.Equal(new[] { "_Documentation", "_Property Reference", "_About" },
                help.Items.OfType<MenuItem>().Select(item => Assert.IsType<string>(item.Header)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PresetsUseDistinctTonesOfTheDefaultSemanticColors() => RunOnSta(() =>
    {
        var names = new[] { "Light", "Slate", "Warm" };
        foreach (var role in VisualSchemeColor.All)
        {
            var colors = names.Select(name => VisualScheme.Presets.Single(preset => preset.Name == name).Scheme.ColorFor(role)).ToArray();
            var original = VisualScheme.Dark.ColorFor(role);
            Assert.DoesNotContain(original, colors);
            Assert.Equal(names.Length, colors.Distinct().Count());
            Assert.True(VisualScheme.Contrast(Color.FromRgb(239, 239, 239), colors[0]) >= (role.IsPort ? 3 : 4.5),
                $"Light {role.Label}: {colors[0]} does not contrast enough against the node surface.");
            Assert.True(VisualScheme.Contrast(Color.FromRgb(38, 44, 55), colors[1]) >= 6, $"Slate {role.Label}");
            Assert.True(VisualScheme.Contrast(Color.FromRgb(46, 39, 35), colors[2]) >= 6, $"Warm {role.Label}");
        }
        var light = VisualScheme.Presets.Single(preset => preset.Name == "Light").Scheme;
        var files = light.ColorFor(VisualSchemeColor.ByKey[nameof(PortType.Files)]);
        var number = light.ColorFor(VisualSchemeColor.ByKey[nameof(PortType.Number)]);
        Assert.True(files.B - files.R >= 190);
        Assert.True(number.R - number.G >= 140);
    });

    [Fact]
    public Task HighContrastPresetAppliesExactBaseAndLegibleSemanticColors() => RunOnSta(() =>
    {
        var scheme = Assert.Single(VisualScheme.Presets, preset => preset.Name == "High Contrast").Scheme;
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(VisualScheme: scheme), startupArguments: []);
        try
        {
            var form = new VisualSchemeForm(scheme);
            Assert.Equal("High Contrast", form.Preset.SelectedItem);
            Assert.Equal(Colors.Black, BrushColor("Surface"));
            Assert.Equal(Colors.White, BrushColor("UiText"));
            Assert.Equal(Color.FromRgb(0, 122, 255), BrushColor("UiAccent"));
            var surface = BrushColor("GraphNodeSurface");
            var ports = Assert.IsType<PortBrushConverter.Palette>(window.FindResource("PortColors"));
            Assert.Equal(ports.Colors.Count, ports.Colors.Values.Select(brush => brush.Color).Distinct().Count());
            foreach (var role in VisualSchemeColor.All)
            {
                var applied = role.IsPort ? ports.Colors[Enum.Parse<PortType>(role.Key)].Color : BrushColor(role.Key);
                Assert.True(VisualScheme.Contrast(surface, applied) >= 7, role.Label);
            }
        }
        finally { window.Close(); }

        Color BrushColor(string key) => Assert.IsType<SolidColorBrush>(window.FindResource(key)).Color;
    });

    [Fact]
    public Task VisualSchemeSavesLiveAndPreservesOtherPreferences() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-visual-scheme-");
        var path = Path.Combine(folder.FullName, "preferences.json");
        var initial = new WatchFolderPlaceholderPreferences("CUSTOM.txt", 512, 9, 350);
        initial.Save(path);
        var graph = new WorkflowGraph();
        graph.Add(NodeKind.GoTo);
        graph.Add(NodeKind.Variable);
        var project = Path.Combine(folder.FullName, "theme.ndir");
        ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
        var window = new MainWindow(initial, preferencesPath: path, startupArguments: [])
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            window.OpenProject(project);
            window.UpdateLayout();
            var caption = Assert.IsType<TextBlock>(window.FindName("CaptionTitle"));
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            var darkBackground = Assert.IsType<SolidColorBrush>(window.Background).Color;
            var darkNode = Assert.IsType<SolidColorBrush>(window.FindResource("GraphNodeSurface")).Color;
            var darkIcon = Assert.IsType<Image>(window.FindName("CaptionIcon")).Source;
            var activeGraph = window.DataContext;

            Edit((dialog, form) =>
            {
                Assert.Equal("Dark", form.Preset.SelectedItem);
                var pages = Assert.Single(VisualDescendants(form).OfType<TabControl>());
                Assert.Equal(new[] { "Main", "Others" }, pages.Items.OfType<TabItem>().Select(page => page.Header));
                Assert.IsType<DockPanel>(form.Preset.Parent);
                Assert.Same(form, ((DockPanel)form.Preset.Parent).Parent);
                Select(form.Preset, "Light");
                Select(form.UiFont, "Arial");
                Select(form.MonospaceFont, "Courier New");
                Assert.Equal(7, VisualDescendants(form).OfType<Border>().Count(border => border.OpacityMask is DrawingBrush));
                Assert.Equal(3, VisualDescendants(pages).OfType<VisualSchemeForm.ColorSwatch>().Count());
                pages.SelectedIndex = 1;
                dialog.UpdateLayout();
                Assert.True(form.Preset.IsVisible);
                Assert.False(form.BackgroundColor.IsVisible);
                Assert.Equal(VisualSchemeColor.All.Count, VisualDescendants(pages).OfType<VisualSchemeForm.ColorSwatch>().Count());
                PickColor(dialog, OtherSwatch(pages, "Files"), Color.FromRgb(160, 37, 120));
                Assert.Equal("Custom", form.Preset.SelectedItem);
                Select(form.Preset, "Light");
                Assert.Equal(1, pages.SelectedIndex);
                Assert.Equal(VisualScheme.Presets.Single(preset => preset.Name == "Light").Scheme.ColorFor(VisualSchemeColor.ByKey["Files"]),
                    OtherSwatch(pages, "Files").Color);
                Assert.Equal(darkBackground, Assert.IsType<SolidColorBrush>(window.Background).Color);
                dialog.Close();

                void Select(ComboBox box, string option)
                {
                    dialog.UpdateLayout();
                    Assert.True(box.Focus());
                    SendKey(Key.F4);
                    var popup = Assert.IsType<Popup>(box.Template.FindName("PART_Popup", box));
                    PumpUntil(dialog.Dispatcher, () => popup.IsOpen && PresentationSource.FromVisual(popup.Child) is not null);
                    var index = box.Items.IndexOf(option);
                    for (var step = 0; box.ItemContainerGenerator.ContainerFromIndex(index) is null && step < box.Items.Count; step++)
                    {
                        SendKey(Key.Down);
                        box.UpdateLayout();
                    }
                    var item = Assert.IsType<ComboBoxItem>(box.ItemContainerGenerator.ContainerFromIndex(index));
                    item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = item
                    });
                    Assert.Equal(option, box.SelectedItem);
                    Assert.False(box.IsDropDownOpen);

                    void SendKey(Key key) => InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(box)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent, Source = box });
                }
            });
            Assert.Equal(initial, WatchFolderPlaceholderPreferences.Load(path));

            Edit((dialog, form) =>
            {
                form.Preset.SelectedItem = "Light";
                Assert.Equal(Color.FromRgb(245, 245, 245), form.BackgroundColor.Color);
                var pages = Assert.Single(VisualDescendants(form).OfType<TabControl>());
                pages.SelectedIndex = 1;
                form.TextColor.Color = form.BackgroundColor.Color;
                dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(dialog.IsVisible);
                Assert.Equal(0, pages.SelectedIndex);
                Assert.Equal(initial, WatchFolderPlaceholderPreferences.Load(path));
                form.TextColor.Color = Color.FromRgb(32, 32, 32);
                var handle = new WindowInteropHelper(dialog).Handle;
                var originalAccent = form.AccentColor.Color;
                var chosen = Color.FromRgb(44, 100, 150);
                var dismiss = ModalTestWindow.ChooseColorAsync(handle, chosen, accept: false);
                form.AccentColor.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                dismiss.GetAwaiter().GetResult();
                Assert.Equal(originalAccent, form.AccentColor.Color);
                var pick = ModalTestWindow.ChooseColorAsync(handle, chosen, accept: true);
                form.AccentColor.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                pick.GetAwaiter().GetResult();
                Assert.Equal(chosen, form.AccentColor.Color);
                form.BaseSize.Text = "16";
                form.UiFont.SelectedItem = "Arial";
                form.MonospaceFont.SelectedItem = "Courier New";
                pages.SelectedIndex = 1;
                dialog.UpdateLayout();
                PickColor(dialog, OtherSwatch(pages, "Files"), Color.FromRgb(160, 37, 120));
                PickColor(dialog, OtherSwatch(pages, "Auto Preview on"), Color.FromRgb(22, 103, 92));
                PickColor(dialog, OtherSwatch(pages, "Debug Mode active"), Color.FromRgb(73, 49, 129));
                Assert.Equal(Color.FromRgb(94, 167, 242), Assert.IsType<PortBrushConverter.Palette>(window.FindResource("PortColors")).Colors[PortType.Files].Color);
                Assert.Equal("Custom", form.Preset.SelectedItem);
                dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            });
            Assert.Same(activeGraph, window.DataContext);
            Assert.Equal("Arial", caption.FontFamily.Source);
            Assert.Equal(16, caption.FontSize);
            Assert.Equal("Courier New", terminal.Document.FontFamily.Source);
            Assert.Equal(15, terminal.Document.FontSize);
            Assert.NotEqual(darkBackground, Assert.IsType<SolidColorBrush>(window.Background).Color);
            Assert.NotEqual(darkNode, Assert.IsType<SolidColorBrush>(window.FindResource("GraphNodeSurface")).Color);
            window.UpdateLayout();
            var editor = Assert.IsType<GraphEditor>(window.FindName("Editor"));
            var title = Assert.Single(VisualDescendants(editor).OfType<TextBlock>(), text =>
                text.Text == "Go To" && text.DataContext is NodeCard);
            var typeSelector = Assert.Single(VisualDescendants(editor).OfType<ComboBox>(), box =>
                box.IsVisible && System.Windows.Automation.AutomationProperties.GetName(box) == "Variable type");
            var textBrush = window.FindResource("UiText");
            Assert.Same(textBrush, title.Foreground);
            Assert.Equal("Arial", title.FontFamily.Source);
            Assert.Equal(16, title.FontSize);
            Assert.Same(textBrush, typeSelector.Foreground);
            Assert.Equal("Arial", typeSelector.FontFamily.Source);
            Assert.Equal(16, typeSelector.FontSize);
            var face = Assert.IsAssignableFrom<FrameworkElement>(typeSelector.Template.FindName("PART_ContentPresenter", typeSelector));
            Assert.Same(textBrush, face.GetValue(TextBlock.ForegroundProperty));
            var port = Assert.Single(VisualDescendants(editor).OfType<System.Windows.Shapes.Ellipse>(), item =>
                item.Name == "PART_Connector" && item.DataContext is NodePort { Type: PortType.Files });
            var lightPorts = Assert.IsType<PortBrushConverter.Palette>(window.FindResource("PortColors"));
            Assert.Same(lightPorts.Colors[PortType.Files], port.Stroke);
            Assert.Equal(Color.FromRgb(160, 37, 120), lightPorts.Colors[PortType.Files].Color);
            Assert.NotEqual(lightPorts.Colors[PortType.Files].Color, lightPorts.Colors[PortType.String].Color);
            var auto = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var outline = Assert.IsType<Border>(auto.Template.FindName("PreviewChrome", auto));
            var inactive = outline.BorderBrush;
            Assert.Same(window.FindResource("AutoPreviewOff"), inactive);
            auto.IsChecked = true;
            Assert.Equal(Color.FromRgb(22, 103, 92), Assert.IsType<SolidColorBrush>(outline.BorderBrush).Color);
            auto.IsChecked = false;
            Assert.Same(inactive, outline.BorderBrush);
            Assert.Equal(Color.FromRgb(73, 49, 129), Assert.IsType<SolidColorBrush>(Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus")).Foreground).Color);
            Assert.NotSame(darkIcon, Assert.IsType<Image>(window.FindName("CaptionIcon")).Source);
            var newPreferences = WatchFolderPlaceholderPreferences.Load(path);
            Assert.Equal(initial, newPreferences with { VisualScheme = null });
            var saved = Assert.IsType<VisualScheme>(newPreferences.VisualScheme);
            Assert.Equal(new VisualScheme("#F5F5F5", "#202020", "#2C6496", "Arial", "Courier New", 16), saved with { ColorOverrides = null });
            Assert.Equal(VisualSchemeColor.All.Count, saved.ColorOverrides!.Count);
            Assert.Equal("#A02578", saved.ColorOverrides[nameof(PortType.Files)]);
            var reopened = new MainWindow(newPreferences, startupArguments: []);
            try
            {
                Assert.Equal(16, reopened.FontSize);
                Assert.Equal(Assert.IsType<SolidColorBrush>(window.Background).Color, Assert.IsType<SolidColorBrush>(reopened.Background).Color);
            }
            finally { reopened.Close(); }

            Edit((dialog, form) =>
            {
                Assert.Equal(16, dialog.FontSize);
                Assert.Same(window.FindResource("Frame"), Assert.IsType<Border>(dialog.Content).BorderBrush);
                form.Preset.IsDropDownOpen = true;
                var dropdown = Assert.IsType<Popup>(form.Preset.Template.FindName("PART_Popup", form.Preset));
                PumpUntil(dialog.Dispatcher, () => dropdown.IsOpen && PresentationSource.FromVisual(dropdown.Child) is not null);
                var selected = Assert.IsType<ComboBoxItem>(form.Preset.ItemContainerGenerator.ContainerFromIndex(form.Preset.SelectedIndex));
                selected.UpdateLayout();
                var selectedLabel = Assert.Single(VisualDescendants(selected).OfType<TextBlock>(), block => block.Text == "Custom");
                Assert.Same(textBrush, selectedLabel.Foreground);
                form.Preset.IsDropDownOpen = false;
                form.Preset.SelectedItem = "Dark";
                dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            });
            Assert.Equal(darkBackground, Assert.IsType<SolidColorBrush>(window.Background).Color);
            Assert.Equal(13, caption.FontSize);
            Assert.Equal(initial, WatchFolderPlaceholderPreferences.Load(path));
        }
        finally { window.Close(); folder.Delete(recursive: true); }

        static VisualSchemeForm.ColorSwatch OtherSwatch(TabControl pages, string label) =>
            Assert.Single(VisualDescendants(pages).OfType<VisualSchemeForm.ColorSwatch>(), swatch =>
                System.Windows.Automation.AutomationProperties.GetLabeledBy(swatch) is TextBlock text && text.Text == label);

        static void PickColor(SettingsDialog owner, VisualSchemeForm.ColorSwatch swatch, Color color)
        {
            swatch.BringIntoView();
            var pick = ModalTestWindow.ChooseColorAsync(new WindowInteropHelper(owner).Handle, color, accept: true);
            swatch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            pick.GetAwaiter().GetResult();
            Assert.Equal(color, swatch.Color);
        }

        void Edit(Action<SettingsDialog, VisualSchemeForm> edit)
        {
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>(), item => item.IsVisible);
                try { edit(dialog, Assert.Single(VisualDescendants(dialog).OfType<VisualSchemeForm>())); }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickAction(window, "VisualScheme");
            Assert.True(inspect.Task.IsCompleted);
            inspect.Task.GetAwaiter().GetResult();
        }
    });

    [Theory]
    [InlineData("PropertyReference", "Property Reference")]
    [InlineData("Hotkeys", "Hotkeys")]
    [InlineData("Preferences", "Project Preferences")]
    [InlineData("VisualScheme", "Visual Scheme")]
    public Task EditorMenuDialogsUseTheOwnedNodeDirChrome(string action, string title) => RunOnSta(() =>
    {
        static void AssertDottedPreferenceRow(Label label, TextBox field)
        {
            var row = Assert.IsAssignableFrom<Panel>(field.Parent);
            var leader = Assert.Single(row.Children.OfType<Border>(), border => border.OpacityMask is DrawingBrush);
            var dots = Assert.IsType<DrawingBrush>(leader.OpacityMask);
            Assert.Equal(TileMode.Tile, dots.TileMode);
            var dot = Assert.IsType<GeometryDrawing>(dots.Drawing);
            Assert.IsType<EllipseGeometry>(dot.Geometry);
            Assert.Same(leader.FindResource("Muted"), leader.Background);
            Assert.InRange(leader.Opacity, 0.1, 0.6);
            Assert.False(leader.IsHitTestVisible);
            var start = leader.TranslatePoint(new Point(), row);
            Assert.True(start.Y > row.ActualHeight / 2);
            var labelEnd = label.TranslatePoint(new Point(label.ActualWidth, 0), row).X;
            var fieldStart = field.TranslatePoint(new Point(), row).X;
            Assert.True(start.X > labelEnd && start.X + leader.ActualWidth < fieldStart);
            Assert.True(leader.ActualWidth > field.ActualWidth);
            Assert.InRange(row.ActualWidth - fieldStart - field.ActualWidth, -1, 1);
        }

        var owner = new MainWindow(new WatchFolderPlaceholderPreferences())
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        try
        {
            owner.Show();
            var handle = new WindowInteropHelper(owner).EnsureHandle();
            var inspect = owner.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(owner.OwnedWindows.OfType<Window>(), window => window.IsVisible);
                var closed = false;
                dialog.Closed += (_, _) => closed = true;
                try
                {
                    Assert.Same(owner, dialog.Owner);
                    Assert.False(ModalTestWindow.IsWindowEnabled(handle));
                    Assert.Equal(title, dialog.Title);
                    Assert.Equal(WindowStartupLocation.CenterOwner, dialog.WindowStartupLocation);
                    Assert.False(dialog.ShowInTaskbar);
                    Assert.Equal(WindowStyle.None, dialog.WindowStyle);
                    Assert.True(dialog.AllowsTransparency);
                    var surface = Assert.IsType<Border>(dialog.Content);
                    Assert.Equal(new CornerRadius(8), surface.CornerRadius);
                    Assert.Equal(new Thickness(0.85), surface.BorderThickness);
                    Assert.False(surface.UseLayoutRounding);
                    Assert.Equal(Color.FromRgb(85, 85, 85), Assert.IsType<SolidColorBrush>(surface.BorderBrush).Color);
                    Assert.Equal(Color.FromRgb(28, 28, 28), Assert.IsType<SolidColorBrush>(surface.Background).Color);
                    Assert.Same(owner.Icon ?? WindowIcons.DefaultApplication, dialog.Icon);
                    Assert.Same(WindowIcons.Caption, Assert.Single(VisualDescendants(surface).OfType<Image>()).Source);
                    var close = Assert.Single(VisualDescendants(surface).OfType<Button>(), button => AutomationName(button) == "Close");
                    Assert.Same(close.FindResource("WindowCloseButton"), close.Style);
                    Assert.NotNull(close.InputHitTest(new Point(close.ActualWidth / 2, close.ActualHeight / 2)));
                    var cancel = Assert.Single(VisualDescendants(surface).OfType<Button>(), button => button.IsCancel);
                    switch (action)
                    {
                        case "PropertyReference":
                            var search = Assert.IsType<TextBox>(dialog.FindName("PropertyFilter"));
                            Assert.Same(search, FocusManager.GetFocusedElement(dialog));
                            Assert.True(search.IsKeyboardFocused);
                            var inputFrame = Assert.Single(VisualDescendants(search).OfType<Border>(), border => border.Name == "InputFrame");
                            Assert.Equal(Color.FromRgb(190, 190, 190), Assert.IsType<SolidColorBrush>(inputFrame.BorderBrush).Color);
                            var rightEdge = surface.PointToScreen(new Point(surface.ActualWidth - 2, surface.ActualHeight / 2));
                            Assert.Equal((nint)11, SendMessage(new WindowInteropHelper(dialog).Handle, 0x0084 /* WM_NCHITTEST */, 0,
                                PackPoint(rightEdge))); // HTRIGHT
                            var table = Assert.IsType<DataGrid>(dialog.FindName("Properties"));
                            PumpUntil(dialog.Dispatcher, () => table.Items.Count > 100);
                            search.Text = "System.Image.HorizontalSize";
                            Assert.Equal("System.Image.HorizontalSize", Assert.IsType<PropertyReferenceRow>(Assert.Single(table.Items.Cast<object>())).CanonicalName);
                            break;
                        case "Hotkeys":
                            var rows = VisualDescendants(surface).OfType<Button>().Where(button => button.Tag is string).ToArray();
                            Assert.NotEmpty(rows);
                            foreach (var shortcut in rows)
                            {
                                var shortcutRow = Assert.IsType<DockPanel>(shortcut.Parent);
                                var leader = Assert.Single(shortcutRow.Children.OfType<Border>());
                                Assert.Same(shortcut.FindResource("DialogDottedLeader"), leader.Style);
                                Assert.IsType<DrawingBrush>(leader.OpacityMask);
                                Assert.False(leader.IsHitTestVisible);
                            }
                            var first = rows[0];
                            var second = rows[1];
                            var secondOriginal = second.Content;
                            var freeKey = Enum.GetValues<Key>().First(key => key is >= Key.F1 and <= Key.F24 &&
                                rows.All(button => !Equals(button.Content, key.ToString())));
                            Assert.True(first.IsKeyboardFocused);
                            first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Assert.Equal("Press keys…", first.Content);
                            PressRecordingKey(first, freeKey);
                            Assert.Equal(freeKey.ToString(), first.Content);
                            second.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            PressRecordingKey(second, freeKey);
                            Assert.Equal("Press keys…", second.Content);
                            Assert.Contains(VisualDescendants(surface).OfType<TextBlock>(), block => block.Text.Contains("is already assigned"));
                            PressRecordingKey(second, Key.Escape);
                            Assert.True(dialog.IsVisible);
                            Assert.Equal(secondOriginal, second.Content);
                            first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            PressRecordingKey(first, Key.Back);
                            Assert.Equal("Unassigned", first.Content);
                            Assert.Equal("Apply", Assert.Single(VisualDescendants(surface).OfType<Button>(), button => button.IsDefault).Content);
                            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(close)).Invoke();
                            void PressRecordingKey(Button target, Key key) => target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                                PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                            break;
                        case "Preferences":
                            var form = Assert.Single(VisualDescendants(surface).OfType<PreferencesForm>());
                            var tabs = Assert.Single(VisualDescendants(form).OfType<TabControl>());
                            Assert.Equal(new[] { "Project", "Application" }, tabs.Items.OfType<TabItem>().Select(item => Assert.IsType<string>(item.Header)));
                            Assert.Equal(0, tabs.SelectedIndex);
                            Assert.True(form.UndoDepth.IsVisible);
                            Assert.False(form.DebugCache.IsVisible);
                            var projectTab = Assert.IsType<TabItem>(tabs.Items[0]);
                            var tabPlate = Assert.Single(VisualDescendants(projectTab).OfType<Border>());
                            Assert.Equal(default, tabPlate.CornerRadius);
                            Assert.Equal(30, projectTab.ActualHeight);
                            Assert.Same(form.FindResource("SurfaceHover"), tabPlate.Background);
                            AssertDottedPreferenceRow(form.UndoDepthLabel, form.UndoDepth);
                            var options = VisualDescendants(surface).OfType<CheckBox>().ToArray();
                            Assert.Equal(4, options.Length);
                            var clearTerminal = Assert.Single(options, option => Equals(option.Content, "Clear Terminal when starting a run"));
                            Assert.True(clearTerminal.IsChecked);
                            Assert.Contains("new Run or Watch session", Assert.IsType<string>(clearTerminal.ToolTip));
                            Assert.DoesNotContain(options, option => Equals(option.Content, "Run with administrator privileges"));
                            Assert.True(options[0].IsKeyboardFocused);
                            Assert.All(options, option =>
                            {
                                var caption = Assert.Single(VisualDescendants(option).OfType<TextBlock>());
                                var foreground = Assert.IsType<SolidColorBrush>(caption.Foreground).Color;
                                Assert.True(foreground.R >= 220 && foreground.R == foreground.G && foreground.G == foreground.B);
                            });
                            Assert.Equal(new Thickness(7, 3, 7, 3), form.UndoDepth.Padding);
                            form.UndoDepth.Text = "invalid";
                            tabs.SelectedIndex = 1;
                            dialog.UpdateLayout();
                            Assert.False(form.UndoDepth.IsVisible);
                            Assert.True(form.DebugCache.IsVisible);
                            AssertDottedPreferenceRow(form.DebugCacheLabel, form.DebugCache);
                            Assert.Same(form.FindResource("NodeIcon"), form.DebugCacheLabel.Foreground);
                            var autosaveDelay = Assert.Single(VisualDescendants(form).OfType<Label>(), label => Equals(label.Content, "Autosave delay (s)"));
                            var previewDelay = Assert.Single(VisualDescendants(form).OfType<Label>(), label => Equals(label.Content, "Auto Preview delay (ms)"));
                            Assert.Equal("2", Assert.IsType<TextBox>(autosaveDelay.Target).Text);
                            Assert.Equal("420", Assert.IsType<TextBox>(previewDelay.Target).Text);
                            AssertDottedPreferenceRow(autosaveDelay, form.AutosaveDelay);
                            AssertDottedPreferenceRow(previewDelay, form.AutoPreviewDelay);
                            var label = Assert.Single(VisualDescendants(surface).OfType<Label>(), control => Equals(control.Content, "Preview Placeholder Files"));
                            var placeholderFiles = Assert.IsType<TextBox>(label.Target);
                            Assert.Equal(WorkflowRunner.DefaultWatchPlaceholders, placeholderFiles.Text);
                            placeholderFiles.Text = "IMAGE.png";
                            dialog.UpdateLayout();
                            Assert.Equal(1, placeholderFiles.LineCount);
                            placeholderFiles.Text = "not-saved.txt";
                            dialog.UpdateLayout();
                            var singleLineHeight = placeholderFiles.ActualHeight;
                            Assert.InRange(singleLineHeight, 26, 36);
                            Assert.Equal(new Thickness(7, 3, 7, 3), placeholderFiles.Padding);
                            Assert.InRange(placeholderFiles.GetRectFromCharacterIndex(0).Left, placeholderFiles.Padding.Left, 20);
                            placeholderFiles.Text = string.Join(", ", Enumerable.Range(1, 80).Select(index => $"example-{index:00}.txt"));
                            dialog.UpdateLayout();
                            Assert.InRange(placeholderFiles.ActualHeight, singleLineHeight + 1, 84);
                            Assert.True(Assert.IsType<ScrollViewer>(placeholderFiles.Template.FindName("PART_ContentHost", placeholderFiles)).ScrollableHeight > 0);
                            var save = Assert.Single(VisualDescendants(surface).OfType<Button>(), button => button.IsDefault);
                            Assert.Equal("Save", save.Content);
                            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Assert.Equal(0, tabs.SelectedIndex);
                            Assert.Contains("Undo Depth", form.ValidationError.Text);
                            form.UndoDepth.Text = "0";
                            form.DebugCache.Text = "0";
                            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Assert.Equal(1, tabs.SelectedIndex);
                            Assert.Contains("Debug Cache", form.ValidationError.Text);
                            form.DebugCache.Text = "256";
                            Assert.IsType<TextBox>(previewDelay.Target).Text = "0";
                            tabs.SelectedIndex = 0;
                            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Assert.Equal(1, tabs.SelectedIndex);
                            Assert.Contains("Auto Preview delay", form.ValidationError.Text);
                            break;
                    }
                    if (action != "Hotkeys")
                    {
                        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!, 0, Key.Escape)
                        {
                            RoutedEvent = Keyboard.KeyDownEvent, Source = cancel
                        });
                    }
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.True(closed);
                }
                finally { if (!closed) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickAction(owner, action);
            Assert.True(inspect.Task.IsCompleted);
            inspect.Task.GetAwaiter().GetResult();
            Assert.True(ModalTestWindow.IsWindowEnabled(handle));
        }
        finally { owner.Close(); }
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpenWithConfirmsTheApplicationBeforeRunOrWatch(bool watch) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-open-with-");
        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        try
        {
            var input = folder.CreateSubdirectory("input");
            File.WriteAllText(Path.Combine(input.FullName, "note.txt"), "fixture");
            var application = Path.Combine(folder.FullName, "Missing Viewer.exe");
            var graph = new WorkflowGraph();
            var source = graph.Add(watch ? "watch-folder" : "goto");
            source.Value = input.FullName;
            var open = graph.Add("open-with");
            Assert.Single(open.Fields).Value = application;
            Assert.True(graph.Connect(source.Output, open.Input));
            var project = Path.Combine(folder.FullName, "Handoff.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: true), folder.FullName);
            window.Show();
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[1]));
            editor.SelectedItem = active.Nodes[1];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("would open"));
            Assert.Contains(application, message.Text);
            var automatic = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            automatic.IsChecked = false;
            automatic.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            automatic.IsChecked = true;
            automatic.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            PumpUntil(window.Dispatcher, () => message.Text.Contains("would open"));
            Assert.Empty(window.OwnedWindows.OfType<MessageDialog>());

            Confirm(allow: false);
            Assert.Equal("Run", label.Text);
            Assert.Contains("would open", message.Text);

            if (!watch)
            {
                Confirm(allow: true);
                PumpUntil(window.Dispatcher, () => message.Text.Contains("Application file does not exist"));
            }

            void Confirm(bool allow)
            {
                var ownerHandle = new WindowInteropHelper(window).EnsureHandle();
                var inspect = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                    try
                    {
                        Assert.Same(window, dialog.Owner);
                        Assert.False(ModalTestWindow.IsWindowEnabled(ownerHandle));
                        Assert.Equal("Allow Open With", dialog.Title);
                        var text = Assert.IsType<TextBlock>(dialog.FindName("MessageText"));
                        Assert.Contains(application, text.Text);
                        Assert.Contains(watch ? "Watch session" : "this run", text.Text);
                        var cancel = Assert.IsType<Button>(dialog.FindName("CancelAction"));
                        Assert.True(cancel.IsDefault);
                        if (allow)
                            Assert.IsType<Button>(dialog.FindName("PrimaryAction")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(inspect.Task.IsCompleted);
                inspect.Task.GetAwaiter().GetResult();
            }
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false, "CancelAction")]
    [InlineData(false, "PrimaryAction")]
    [InlineData(true, "Kill")]
    [InlineData(true, "Quit")]
    [InlineData(false, "Quit")]
    [InlineData(false, "CancelQuit")]
    [InlineData(false, "SaveAndQuit")]
    public Task OpenWithPromotedApplicationKeepsOwnerControlsUsable(bool watch, string action) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-wired-open-with-");
        var launches = new ConcurrentQueue<ProcessStartInfo>();
        var window = new MainWindow(new(), openWithStart: launches.Enqueue)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        var dirty = action is "CancelQuit" or "SaveAndQuit";
        var quits = action is "Quit" or "SaveAndQuit";
        try
        {
            var input = folder.CreateSubdirectory("input");
            var document = Path.Combine(input.FullName, "note.txt");
            File.WriteAllText(document, "fixture");
            var application = Path.Combine(folder.FullName, "Wired Viewer.exe");
            File.WriteAllText(application, "not an executable");
            var graph = new WorkflowGraph();
            var source = graph.Add(watch ? "watch-folder" : "goto");
            source.Value = input.FullName;
            var variable = graph.Add("variable");
            variable.Value = application;
            var open = graph.Add("open-with");
            var parameter = Assert.Single(open.Fields, field => field.Definition.Id == "application");
            parameter.Value = "invalid stale literal";
            Assert.True(graph.Connect(source.Output, open.Input));
            var subnet = graph.Collapse([open]);
            var innerOpen = Assert.Single(subnet.Network!.Nodes, node => node.Definition.Id == "open-with");
            graph.Promote(subnet, Assert.Single(innerOpen.Fields, field => field.Definition.Id == "application").Port);
            var promoted = Assert.Single(subnet.Fields);
            Assert.True(graph.Connect(variable.Output, promoted.Port));
            Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph.CaptureData()));
            var project = Path.Combine(folder.FullName, "Handoff.ndir");
            ProjectFile.Save(project, graph, new(Autosave: false, AutomaticPreview: false), folder.FullName);
            window.Show();
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            if (dirty)
            {
                var sink = active.Add("null");
                window.ConnectCommand.Execute(((object)active.Nodes[0].Output, (object)sink.Input));
            }
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var ownerHandle = new WindowInteropHelper(window).EnsureHandle();
            MessageDialog? clicked = null;
            Exception? inspectionError = null;
            var quitDecision = false;
            var restartingWatch = false;
            var detect = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
            detect.Tick += (_, _) =>
            {
                if (window.OwnedWindows.OfType<MessageDialog>().SingleOrDefault(dialog => dialog.IsVisible) is not { } dialog)
                    return;
                detect.Stop();
                if (dirty && clicked is not null)
                {
                    try
                    {
                        Assert.False(clicked.IsVisible);
                        Assert.Equal("Quit NodeDir", dialog.Title);
                        Assert.False(ModalTestWindow.IsWindowEnabled(ownerHandle));
                        Assert.Empty(launches);
                        quitDecision = true;
                        InvokeButton(Assert.IsType<Button>(dialog.FindName(quits ? "PrimaryAction" : "CancelAction")));
                    }
                    catch (Exception error) { inspectionError = error; dialog.Close(); }
                    return;
                }
                clicked = dialog;
                try
                {
                    Assert.Same(dialog, ModalTestWindow.GetMessageDialog(window, ownerHandle));
                    Assert.True(ModalTestWindow.IsWindowEnabled(ownerHandle));
                    Assert.Equal(watch, Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).IsEnabled);
                    var text = Assert.IsType<TextBlock>(dialog.FindName("MessageText"));
                    Assert.Contains(application, text.Text);
                    Assert.DoesNotContain("invalid stale literal", text.Text);
                    Assert.Empty(launches);
                    if (quits || dirty)
                    {
                        if (dirty) detect.Start();
                        InvokeButton(Assert.IsType<Button>(window.FindName("CaptionClose")));
                    }
                    else if (restartingWatch)
                        InvokeButton(Assert.IsType<Button>(dialog.FindName("PrimaryAction")));
                    else if (action == "Kill")
                        InvokeButton(run);
                    else
                        InvokeButton(Assert.IsType<Button>(dialog.FindName(action)));
                }
                catch (Exception error) { inspectionError = error; dialog.Close(); }
            };
            detect.Start();
            try
            {
                InvokeButton(run);
                PumpUntil(window.Dispatcher, () => inspectionError is not null || clicked is { IsVisible: false } &&
                    (!dirty || quitDecision) && (quits ? !window.IsVisible : run.IsEnabled && label.Text == "Run"));
                Assert.Null(inspectionError);
                Assert.Empty(window.OwnedWindows.OfType<MessageDialog>());
                if (action == "PrimaryAction")
                {
                    var launch = Assert.Single(launches);
                    Assert.Equal(application, launch.FileName);
                    Assert.Equal(document, Assert.Single(launch.ArgumentList));
                }
                else Assert.Empty(launches);
                if (dirty)
                {
                    Assert.Equal(4, active.Nodes.Count);
                    Assert.Equal(quits ? 4 : 3, ProjectFile.Load(project).Graph.Nodes.Count);
                }
                if (action == "Kill")
                {
                    var canceled = clicked;
                    clicked = null;
                    restartingWatch = true;
                    detect.Start();
                    InvokeButton(run);
                    PumpUntil(window.Dispatcher, () => inspectionError is not null || clicked is { IsVisible: false } && !launches.IsEmpty);
                    Assert.Null(inspectionError);
                    Assert.NotSame(canceled, clicked);
                    Assert.Empty(window.OwnedWindows.OfType<MessageDialog>());
                    Assert.Equal(document, Assert.Single(Assert.Single(launches).ArgumentList));
                    InvokeButton(run);
                    PumpUntil(window.Dispatcher, () => label.Text == "Run");
                }
            }
            finally { detect.Stop(); }
        }
        finally
        {
            if (window.IsVisible)
            {
                if (dirty)
                {
                    foreach (var dialog in window.OwnedWindows.OfType<MessageDialog>().ToArray()) dialog.Close();
                    var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
                    PumpUntil(window.Dispatcher, () => run.IsEnabled);
                    ClickAction(window, "Save");
                }
                window.Close();
                PumpUntil(window.Dispatcher, () => !window.IsVisible);
            }
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task OpenWithWatchPromptsOnTheNextArrivalAfterCancelingDirtyQuit() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-quit-open-with-");
        var launches = new ConcurrentQueue<ProcessStartInfo>();
        var window = new MainWindow(new(), openWithStart: launches.Enqueue)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        var projectOpened = false;
        try
        {
            var inbox = folder.CreateSubdirectory("input");
            var first = Path.Combine(inbox.FullName, "during-quit.txt");
            var second = Path.Combine(inbox.FullName, "after-cancel.txt");
            var application = Path.Combine(folder.FullName, "Viewer.exe");
            File.WriteAllText(application, "not an executable");
            var graph = new WorkflowGraph();
            var source = graph.Add("watch-folder");
            source.Value = inbox.FullName;
            var variable = graph.Add("variable");
            variable.Value = application;
            var open = graph.Add("open-with");
            Assert.True(graph.Connect(source.Output, open.Input));
            Assert.True(graph.Connect(variable.Output, Assert.Single(open.Fields).Port));
            var project = Path.Combine(folder.FullName, "Handoff.ndir");
            ProjectFile.Save(project, graph, new(Autosave: false, AutomaticPreview: false), folder.FullName);
            window.Show();
            window.OpenProject(project);
            projectOpened = true;
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var sink = active.Add("null");
            window.ConnectCommand.Execute(((object)active.Nodes[0].Output, (object)sink.Input));

            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var ownerHandle = new WindowInteropHelper(window).EnsureHandle();
            InvokeButton(run);
            PumpUntil(window.Dispatcher, () => title.Text.StartsWith("Watching", StringComparison.Ordinal) &&
                status.Text.Contains("Run finished.", StringComparison.Ordinal));

            InvokeButton(Assert.IsType<Button>(window.FindName("CaptionClose")));
            var cancelQuit = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                try
                {
                    Assert.Equal("Quit NodeDir", dialog.Title);
                    Assert.False(ModalTestWindow.IsWindowEnabled(ownerHandle));
                    File.WriteAllText(first, "during Quit");
                    // Wait for the real batch to reach Open With before letting Quit finish.
                    PumpUntil(window.Dispatcher, () => status.Text.Contains("requires explicit approval", StringComparison.Ordinal));
                    Assert.Same(dialog, Assert.Single(window.OwnedWindows.OfType<MessageDialog>()));
                    Assert.Empty(launches);
                    File.Delete(first);
                    InvokeButton(Assert.IsType<Button>(dialog.FindName("CancelAction")));
                    PumpUntil(window.Dispatcher, () => !dialog.IsVisible);
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            PumpUntil(window.Dispatcher, () => cancelQuit.Task.IsCompleted && run.IsEnabled);
            cancelQuit.Task.GetAwaiter().GetResult();
            Assert.Equal("Kill", label.Text);
            Assert.Equal(3, ProjectFile.Load(project).Graph.Nodes.Count);

            File.WriteAllText(second, "after Cancel");
            MessageDialog? consent = null;
            PumpUntil(window.Dispatcher, () => (consent = window.OwnedWindows.OfType<MessageDialog>().SingleOrDefault()) is not null);
            Assert.Equal("Allow Open With", consent!.Title);
            Assert.Contains(application, Assert.IsType<TextBlock>(consent.FindName("MessageText")).Text);
            Assert.Empty(launches);
            InvokeButton(Assert.IsType<Button>(consent.FindName("PrimaryAction")));
            PumpUntil(window.Dispatcher, () => !consent.IsVisible && !launches.IsEmpty);
            var launch = Assert.Single(launches);
            Assert.Equal(application, launch.FileName);
            Assert.Equal(second, Assert.Single(launch.ArgumentList));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<MessageDialog>().ToArray()) dialog.Close();
            if (projectOpened) ClickAction(window, "Save");
            window.Close();
            PumpUntil(window.Dispatcher, () => !window.IsVisible);
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task OpenWithUnwiredRecipeRequiresUpfrontConsentBeforeCopyOrWatch(bool watch, bool changeSettingsDuringConsent) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-open-recipe-");
        var launches = new ConcurrentQueue<ProcessStartInfo>();
        var window = new MainWindow(new(), openWithStart: launches.Enqueue)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            var document = Path.Combine(input, "note.txt");
            var copied = Path.Combine(output, "note.txt");
            var application = Path.Combine(folder.FullName, "Recipe Viewer.exe");
            File.WriteAllText(document, "original");
            File.WriteAllText(application, "test double");
            var project = Path.Combine(folder.FullName, "Recipe.ndir");
            var builder = new MainWindow(new());
            try
            {
                var graph = Assert.IsType<WorkflowGraph>(builder.DataContext);
                var source = graph.Add(watch ? "watch-folder" : "goto");
                source.Value = input;
                var copy = graph.Add("copy");
                copy.Value = output;
                Assert.True(graph.Connect(source.Output, copy.Input));
                builder.OpenNodePalette(new Point(80, 100));
                Assert.IsType<TextBox>(builder.FindName("NodeSearch")).Text = "Open First File";
                ClickPaletteRow(Assert.IsType<ListBox>(builder.FindName("NodeMatches")), "Open First File");
                var recipe = Assert.Single(graph.Nodes, node => node.TemplateId == "open-first-file");
                Assert.Single(recipe.Fields, field => field.Definition.Id == "application").Value = application;
                Assert.True(graph.Connect(source.Output, recipe.Input));
                ProjectFile.Save(project, graph, new(AutomaticPreview: changeSettingsDuringConsent), folder.FullName);
            }
            finally { builder.Close(); }

            window.Show();
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var automatic = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var label = Assert.IsType<TextBlock>(window.FindName("RunProjectLabel"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            var ownerHandle = new WindowInteropHelper(window).EnsureHandle();
            Decide(allow: false);
            Assert.Equal("Run", label.Text);
            Assert.False(File.Exists(copied));
            Assert.Empty(launches);
            Assert.False(automatic.IsChecked);

            Decide(allow: true);
            PumpUntil(window.Dispatcher, () => File.Exists(copied) && !launches.IsEmpty &&
                (watch ? title.Text.StartsWith("Watching", StringComparison.Ordinal) : label.Text == "Run"));
            Assert.Equal("original", File.ReadAllText(copied));
            var launch = Assert.Single(launches);
            Assert.Equal(application, launch.FileName);
            Assert.Equal(document, Assert.Single(launch.ArgumentList));
            Assert.False(automatic.IsChecked);
            if (changeSettingsDuringConsent)
                Assert.False(Directory.Exists(Path.Combine(folder.FullName, "unapproved-output")));
            Assert.Empty(window.OwnedWindows.OfType<MessageDialog>());
            if (watch)
            {
                InvokeButton(run);
                PumpUntil(window.Dispatcher, () => label.Text == "Run");
            }

            void Decide(bool allow)
            {
                // The click enters the real ShowDialog dispatcher loop only for upfront consent.
                var inspect = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                    try
                    {
                        Assert.False(ModalTestWindow.IsWindowEnabled(ownerHandle));
                        Assert.Equal("Run", label.Text);
                        Assert.DoesNotContain("Watching", title.Text);
                        Assert.Contains(application, Assert.IsType<TextBlock>(dialog.FindName("MessageText")).Text);
                        Assert.False(File.Exists(copied));
                        Assert.Empty(launches);
                        if (allow && changeSettingsDuringConsent)
                        {
                            // Model changes during the modal dispatcher loop must not replace the consented snapshot.
                            active.Nodes.Single(node => node.Definition.Id == "copy").Value = Path.Combine(folder.FullName, "unapproved-output");
                            var replacement = Path.Combine(folder.FullName, "Unapproved Viewer.exe");
                            File.WriteAllText(replacement, "test double");
                            Assert.Single(active.Nodes.Single(node => node.TemplateId == "open-first-file").Fields,
                                field => field.Definition.Id == "application").Value = replacement;
                        }
                        InvokeButton(Assert.IsType<Button>(dialog.FindName(allow ? "PrimaryAction" : "CancelAction")));
                    }
                    catch { dialog.Close(); throw; }
                }, DispatcherPriority.ApplicationIdle);
                run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                if (inspect.Abort()) Assert.Fail("Upfront consent did not open a modal dialog.");
                inspect.Task.GetAwaiter().GetResult();
            }
        }
        finally
        {
            window.Close();
            PumpUntil(window.Dispatcher, () => !window.IsVisible);
            folder.Delete(recursive: true);
        }
    });

    private static void InvokeButton(Button button)
    {
        Assert.True(button.IsVisible);
        Assert.True(button.IsEnabled);
        var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(peer).Invoke();
    }

    [Fact]
    public Task ElevatedRunToolStillRequiresSeparateConsent() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture("Run Tool");
        var window = StartAdministratorFixture(true, []);
        try
        {
            window.OpenProjects([fixture.Path]);
            AdministratorRunFixture.ChooseInDialog(window, "Allow Run Tool", "admin-request", approve: false,
                () => AdministratorRunFixture.Run(window));
            Assert.Contains("Run Tool was not approved", fixture.Terminal(window));
            Assert.False(File.Exists(fixture.Copied));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false, 740, false)]
    [InlineData(false, 740, true)]
    [InlineData(false, 5, false)]
    [InlineData(true, 740, false)]
    [InlineData(true, 0, false)]
    public Task RunToolOnlyHandsOffAnUnelevatedStartFailure740(bool elevated, int startError, bool acceptTransfer) => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture("Run Tool");
        var attemptedUac = new TaskCompletionSource<ProcessStartInfo>();
        var toolAttempts = 0;
        var uacAttempts = 0;
        var elevation = new RunElevation(elevated, () => typeof(MainWindow).Assembly.Location.Replace(".dll", ".exe"), start =>
        {
            Interlocked.Increment(ref uacAttempts);
            attemptedUac.TrySetResult(start);
            if (!acceptTransfer) throw new System.ComponentModel.Win32Exception(1223);
        });
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runElevation: elevation, runToolStart: start =>
        {
            Interlocked.Increment(ref toolAttempts);
            Assert.False(start.UseShellExecute);
            Assert.Equal(["--version"], start.ArgumentList);
            if (startError != 0) throw new System.ComponentModel.Win32Exception(startError);
            return Process.Start(start);
        });
        try
        {
            window.OpenProjects([fixture.Path]);
            var graph = window.DataContext;
            var later = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "later");
            DispatcherOperation? administrator = null;
            fixture.RunWithConsent(window, "Allow Run Tool", approve: true, inspect: () =>
            {
                if (elevated)
                    administrator = window.Dispatcher.InvokeAsync(() =>
                        AdministratorRunFixture.ChooseInDialog(window, "Run project as administrator", "admin-request",
                            approve: true, invoke: () => { }), DispatcherPriority.ApplicationIdle);
            });
            administrator?.Task.GetAwaiter().GetResult();

            var needsUac = !elevated && startError == 740;
            if (needsUac && acceptTransfer)
            {
                PumpUntil(window.Dispatcher, () => attemptedUac.Task.IsCompleted);
                var start = attemptedUac.Task.GetAwaiter().GetResult();
                Assert.Equal("runas", start.Verb);
                Assert.True(start.UseShellExecute);
                Assert.Equal("NodeDir.Desktop.exe", Path.GetFileName(start.FileName));
                Assert.Equal(fixture.Path, start.ArgumentList[1]);
                Assert.Contains("Start Run manually", fixture.Terminal(window));
                var child = RunOnSta(() =>
                {
                    var editor = StartAdministratorFixture(true, start.ArgumentList.ToArray());
                    try
                    {
                        Assert.Equal(4, Assert.IsType<WorkflowGraph>(editor.DataContext).Nodes.Count);
                        Assert.Contains("Start Run manually", fixture.Terminal(editor));
                        Assert.False(Directory.Exists(later));
                    }
                    finally { editor.Close(); }
                });
                PumpUntil(window.Dispatcher, () => child.IsCompleted);
                child.GetAwaiter().GetResult();
                Assert.NotSame(graph, window.DataContext);
            }
            else
            {
                var status = needsUac ? "Windows elevation was declined" : startError == 740 ? "already elevated" : "Run finished";
                PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains(status));
                Assert.Same(graph, window.DataContext);
                if (needsUac) Assert.Contains("Start Run manually", fixture.Terminal(window));
            }
            Assert.Equal(needsUac ? 1 : 0, uacAttempts);
            Assert.Equal(startError == 740 ? 1 : 2, toolAttempts);
            Assert.Equal("test bytes", File.ReadAllText(fixture.Copied));
            Assert.Equal(startError != 740, Directory.Exists(later));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task WatchRunToolUsesConsentForTheSessionAndStreamsOnArrival() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture("Run Tool");
        var folder = Path.GetDirectoryName(fixture.Path)!;
        var input = Directory.CreateDirectory(Path.Combine(folder, "watched"));
        File.WriteAllText(Path.Combine(input.FullName, "first.txt"), "watch-tool initial");
        var graph = new WorkflowGraph();
        var watcher = graph.Add("watch-folder");
        watcher.Value = input.FullName;
        var tool = graph.Add("run-tool");
        tool.Fields.Single(field => field.Definition.Id == "expression").Value =
            $"\"{Path.Combine(Environment.SystemDirectory, "findstr.exe")}\" /L /C:watch-tool {{FilesIn}}";
        Assert.True(graph.Connect(watcher.Output, tool.Input));
        ProjectFile.Save(fixture.Path, graph, new(AutomaticPreview: false), folder);
        var window = new MainWindow();
        try
        {
            window.OpenProjects([fixture.Path]);
            fixture.RunWithConsent(window, "Allow Run Tool", approve: false);
            Assert.DoesNotContain("Watching.", fixture.Terminal(window));
            fixture.RunWithConsent(window, "Allow Run Tool", approve: true, inspect: () =>
            {
                var owner = new WindowInteropHelper(window).EnsureHandle();
                var dialog = ModalTestWindow.GetMessageDialog(window, owner);
                Assert.Contains("this Watch session", Assert.IsType<TextBlock>(dialog.FindName("MessageText")).Text);
            });
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("watch-tool initial"));
            File.WriteAllText(Path.Combine(input.FullName, "second.txt"), "watch-tool arrival");
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("watch-tool arrival"));
            Assert.IsType<Button>(window.FindName("RunProjectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run stopped."));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RunToolShellConsentShowsTheExactPowerShellScriptBeforeEffects() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture("Run Tool");
        var (graph, options) = ProjectFile.Load(fixture.Path);
        var folder = Path.GetDirectoryName(fixture.Path)!;
        var tool = Assert.Single(graph.Nodes, node => node.Definition.Id == "run-tool");
        const string script = "& { Write-Output 'desktop-shell & literal' } | ForEach-Object { $_ }";
        tool.Fields.Single(field => field.Definition.Id == "expression").Value = script;
        tool.Fields.Single(field => field.Definition.Id == "use-shell").Checked = true;
        ProjectFile.Save(fixture.Path, graph, options, folder);
        var attempts = 0;
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runToolStart: start =>
        {
            Interlocked.Increment(ref attempts);
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), start.FileName);
            Assert.Equal(folder, start.WorkingDirectory);
            Assert.Equal(["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand"], start.ArgumentList.Take(4));
            var executed = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(start.ArgumentList[4]));
            Assert.Equal("[System.Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false);\n" + script, executed);
            return Process.Start(start);
        });
        try
        {
            window.OpenProjects([fixture.Path]);
            fixture.RunWithConsent(window, "Allow Run Tool PowerShell Commands", approve: false, inspect: Inspect);
            Assert.Contains("PowerShell commands were not approved", fixture.Terminal(window));
            Assert.False(File.Exists(fixture.Copied));
            Assert.Equal(0, attempts);

            fixture.RunWithConsent(window, "Allow Run Tool PowerShell Commands", approve: true, inspect: Inspect);
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run finished"));
            Assert.Contains("desktop-shell & literal", fixture.Terminal(window));
            Assert.Equal(2, attempts);
            Assert.Equal("test bytes", File.ReadAllText(fixture.Copied));

            void Inspect()
            {
                var handle = new WindowInteropHelper(window).EnsureHandle();
                var dialog = ModalTestWindow.GetMessageDialog(window, handle);
                Assert.Contains(script, Assert.IsType<TextBlock>(dialog.FindName("MessageText")).Text, StringComparison.Ordinal);
                Assert.False(File.Exists(fixture.Copied));
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunToolTerminalKeepsOutputFromIndependentCursors(bool nextInvocation)
    {
        var output = new ToolTerminalOutput();
        var first = new object();
        var cr = Environment.NewLine[0];
        if (nextInvocation)
        {
            output.Append(first, "\x1b[31mfirst file (no newline)\x1b[", false);
            output.Append(new object(), $"{cr}second\x1b[K\n", false);
            Assert.Equal(new[] { "first file (no newline)", "second" }, output.Lines.Select(line => line.GetText()));
            Assert.All(output.Lines[0].Cells, cell => Assert.NotNull(cell.Foreground));
            Assert.All(output.Lines[1].Cells, cell => Assert.Null(cell.Foreground));
        }
        else
        {
            output.Append(first, $"stdout marker{cr}", false);
            output.Append(first, "stderr marker" + Environment.NewLine, true);
            output.Append(first, "\n", false);
            Assert.Equal(new[] { "stdout marker", "stderr marker" }, output.Lines.Select(line => line.GetText()));
        }
    }

    [Theory]
    [InlineData("A\tB\u000d\x1b[2G", "X\n", "AX      B")]
    [InlineData("A\tB\u000d", "X\n", "X       B")]
    [InlineData("A\t\tB\u000d\x1b[10G", "X\n", "A        X      B")]
    [InlineData("A\tB\u000d\x1b[4C", "\x1b[K\n", "A   ")]
    [InlineData("A\tB\u000d\x1b[8C", "\x1b[6D\x1b[1K\n", "        B")]
    [InlineData("A\tB\u000d", "\n", "A\tB")]
    [InlineData("A\tB\u000d", "\x1b[2G\t\n", "A\tB")]
    [InlineData("ABCDEFGHIZ\u000d", "\tX\n", "ABCDEFGHXZ")]
    [InlineData(" \tA\t", "\x1b[31m \u000d\n", " \tA\t ")]
    [InlineData("e", "\u0301\bX\n", "X")]
    [InlineData("e\u0301B\u000d\x1b[2G", "X\n", "e\u0301X")]
    [InlineData("e\u0301B\u000d", "\x1b[K\n", "")]
    [InlineData("A界B\u000d\x1b[3G", "X\n", "A XB")]
    [InlineData("A界B\u000d\x1b[3G", "\x1b[K\n", "A ")]
    [InlineData("A界B\u000d\x1b[2G", "\x1b[1K\n", "   B")]
    [InlineData("A界\tB\u000d\x1b[4G", "X\n", "A界X    B")]
    [InlineData("A\tB\u000d\x1b[2G", "\x1b[2KX\n", " X")]
    [InlineData("A\t❤", "\uFE0F\n", "A\t❤️")]
    [InlineData("👩\u200d", "💻B\u000d\x1b[3GX\n", "👩\u200d💻X")]
    [InlineData("🟢B\u000d", "\x1b[3GX\n", "🟢X")]
    public void RunToolTerminalRedrawUsesVisualColumns(string first, string second, string expected)
    {
        var output = new ToolTerminalOutput();
        var invocation = new object();
        Assert.Null(output.Append(invocation, first, false));
        Assert.Equal(0, output.Append(invocation, second, false));
        var line = Assert.Single(output.Lines);
        Assert.True(line.Terminated);
        Assert.Equal(expected, line.GetText());
    }

    [Fact]
    public void RunToolTerminalRedrawPreservesSurrogateSplitAcrossChunks()
    {
        const string text = "A\U00010400B";
        var output = new ToolTerminalOutput();
        var invocation = new object();
        Assert.Null(output.Append(invocation, "\x1b[31m" + text[..2], false));
        Assert.Equal("A", Assert.Single(output.Lines).GetText());
        Assert.Null(output.Append(invocation, "e\u0301\n", true));
        Assert.Equal(0, output.Append(invocation, text[2..] + "\u000d\x1b[3G\x1b[0mX\n", false));
        Assert.Equal(new[] { "A\U00010400X", "e\u0301" }, output.Lines.Select(line => line.GetText()));
        Assert.NotNull(output.Lines[0].Cells[1].Foreground);
        Assert.Null(output.Lines[0].Cells[2].Foreground);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RunToolGroupsLiveMutedOutputUnderItsOwnStatus(bool killAfterStdout) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-run-tool-");
        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        var release = Path.Combine(folder.FullName, "child-can-exit.flag");
        var releaseSecond = Path.Combine(folder.FullName, "second-child-can-exit.flag");
        var childPid = Path.Combine(folder.FullName, "child.pid");
        try
        {
            var input = folder.CreateSubdirectory("input");
            File.WriteAllLines(Path.Combine(input.FullName, "note.txt"), ["fixture marker"]);
            var dotnetRoot = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!;
            var application = Path.Combine(dotnetRoot.FullName, "dotnet.exe");
            var fixture = typeof(NodeDir.RunToolFixture.Program).Assembly.Location;
            var runtime = Path.ChangeExtension(typeof(EditorTests).Assembly.Location, ".runtimeconfig.json");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = input.FullName;
            var copy = graph.Add("copy");
            var copies = folder.CreateSubdirectory("copies");
            copy.Value = copies.FullName;
            Assert.True(graph.Connect(source.Output, copy.Input));
            var tool = graph.Add("run-tool");
            tool.Fields.Single(field => field.Definition.Id == "expression").Value = $"\"{application}\" exec --runtimeconfig \"{runtime}\" \"{fixture}\" \"{release}\" \"{childPid}\" {{FilesIn}}";
            Assert.True(graph.Connect(copy.Output, tool.Input));
            var secondTool = graph.Add("run-tool");
            secondTool.Fields.Single(field => field.Definition.Id == "expression").Value = tool.Fields.Single(field => field.Definition.Id == "expression").Value.Replace(release, releaseSecond, StringComparison.Ordinal);
            Assert.True(graph.Connect(copy.Output, secondTool.Input));
            graph.Collapse([secondTool]);
            var zip = graph.Add("zip");
            zip.Value = Path.Combine(folder.FullName, "result.zip");
            Assert.True(graph.Connect(copy.Output, zip.Input));
            var project = Path.Combine(folder.FullName, "Run Tool.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: true), folder.FullName);
            window.Show();
            window.OpenProject(project);
            var active = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            var message = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            PumpUntil(window.Dispatcher, () => editor.Items.Contains(active.Nodes[2]));
            editor.SelectedItem = active.Nodes[2];
            Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => message.Text.Contains("did not launch"));
            Assert.Empty(window.OwnedWindows.OfType<MessageDialog>());
            Assert.Empty(TerminalText(terminal));

            Confirm(allow: false);
            Assert.Contains("Run Tool was not approved", TerminalText(terminal));
            Assert.DoesNotContain("[stdout fixture]", TerminalText(terminal));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var original = tabs.SelectedIndex;
            ClickAction(window, "New");
            var other = tabs.SelectedIndex;
            tabs.SelectedIndex = original;
            Confirm(allow: true);
            try
            {
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("starting progress"));
                Assert.Equal("Run Tool (node 3): output\r\nstarting progress", TerminalText(terminal));
                var toggle = Assert.IsType<ToggleButton>(window.FindName("TerminalPaneToggle"));
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                AssertOriginalTerminalTypography(terminal);
                Assert.False(tabs.IsEnabled);
                File.WriteAllText(release + ".redraw", "release");
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).EndsWith("default!"));
                Assert.Equal("Run Tool (node 3): output\r\n" + NodeDir.RunToolFixture.Program.RenderedProgress[..^2], TerminalText(terminal));
                var muted = BrushAt(terminal, "default!");
                Assert.True(BrushAt(terminal, "red").R > BrushAt(terminal, "red").G);
                Assert.True(BrushAt(terminal, "bright").G > BrushAt(terminal, "bright").R);
                Assert.True(BrushAt(terminal, "indexed").R > BrushAt(terminal, "indexed").G);
                Assert.True(BrushAt(terminal, "rgb").B > BrushAt(terminal, "rgb").R);
                Assert.Equal(muted, BrushAt(terminal, "default!"));
                File.WriteAllText(release + ".line", "release");
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains(NodeDir.RunToolFixture.Program.StdoutEnd));
                Assert.EndsWith(NodeDir.RunToolFixture.Program.StandardOutput, TerminalText(terminal));
                Assert.Equal(1, TerminalText(terminal).Split("[stdout fixture]", StringSplitOptions.None).Length - 1);
                Assert.DoesNotContain("[stderr fixture]", TerminalText(terminal));
                terminal.Width = 220;
                window.UpdateLayout();
                Assert.True(terminal.ExtentWidth > terminal.ViewportWidth);
                terminal.Width = double.NaN;
                if (killAfterStdout)
                {
                    using var child = Process.GetProcessById(int.Parse(File.ReadAllText(childPid), System.Globalization.CultureInfo.InvariantCulture));
                    Assert.True(run.IsEnabled);
                    Assert.Equal("Kill", System.Windows.Automation.AutomationProperties.GetName(run));
                    InvokeButton(run);
                    PumpUntil(window.Dispatcher, () => child.HasExited && TerminalText(terminal).Contains("Run stopped."));
                    Assert.DoesNotContain("[stderr fixture]", TerminalText(terminal));
                    Assert.Equal("Run Tool (node 3): output" + Environment.NewLine + NodeDir.RunToolFixture.Program.RenderedProgress +
                        NodeDir.RunToolFixture.Program.StandardOutput + Environment.NewLine + "Run stopped." + Environment.NewLine,
                        TerminalText(terminal));
                    return;
                }
            }
            finally { File.WriteAllText(release, "release"); }
            var fixtureText = NodeDir.RunToolFixture.Program.RenderedProgress + NodeDir.RunToolFixture.Program.StandardOutput + Environment.NewLine + NodeDir.RunToolFixture.Program.StandardError;
            try
            {
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).EndsWith(NodeDir.RunToolFixture.Program.StderrEnd));
                Assert.Equal("Run Tool (node 3): output" + Environment.NewLine + fixtureText, TerminalText(terminal));
            }
            finally { File.WriteAllText(release + ".finish", "release"); }
            try
            {
                File.WriteAllText(releaseSecond + ".redraw", "release");
                File.WriteAllText(releaseSecond + ".line", "release");
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("Subnet (node 4) / Run Tool (node 1): output") &&
                    TerminalText(terminal).EndsWith(NodeDir.RunToolFixture.Program.StdoutEnd));
                Assert.Equal(2, TerminalText(terminal).Split("[stdout fixture]", StringSplitOptions.None).Length - 1);
                Assert.Equal(1, TerminalText(terminal).Split("[stderr fixture]", StringSplitOptions.None).Length - 1);
            }
            finally
            {
                File.WriteAllText(releaseSecond, "release");
                File.WriteAllText(releaseSecond + ".finish", "release");
            }
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("Run finished with errors."));
            var report = TerminalText(terminal);
            Assert.StartsWith("Copy (node 2): 1 copied." + Environment.NewLine + "Run Tool (node 3): 0 succeeded." + Environment.NewLine +
                fixtureText + Environment.NewLine + "Run Tool (node 3): Failed:", report);
            const string second = "Subnet (node 4) / Run Tool (node 1): ";
            Assert.Contains(second + "0 succeeded." + Environment.NewLine + fixtureText + Environment.NewLine + second + "Failed:", report);
            Assert.EndsWith("Zip (node 5): 1 created.\r\nRun finished with errors.\r\n", report);
            Assert.Contains("exit code 7", report);
            Assert.Equal(2, report.Split("[stdout fixture]", StringSplitOptions.None).Length - 1);
            Assert.Equal(2, report.Split("[stderr fixture]", StringSplitOptions.None).Length - 1);
            var status = BrushAt(terminal, "0 succeeded.");
            var output = BrushAt(terminal, "[stdout fixture]");
            Assert.True(output.ScR < status.ScR);
            Assert.Equal(output, BrushAt(terminal, "[stderr fixture]"));
            Assert.Equal(output, BrushAt(terminal, "default!"));
            Assert.Equal(status, BrushAt(terminal, "Zip (node 5)"));

            tabs.SelectedIndex = other;
            Assert.Empty(TerminalText(terminal));
            tabs.SelectedIndex = original;
            Assert.Equal(report, TerminalText(terminal));
            Assert.Equal(output, BrushAt(terminal, "[stdout fixture]"));

            void Confirm(bool allow)
            {
                var owner = new WindowInteropHelper(window).EnsureHandle();
                var inspect = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = ModalTestWindow.GetMessageDialog(window, owner);
                    try
                    {
                        Assert.Equal("Allow Run Tool", dialog.Title);
                        Assert.Contains(application, Assert.IsType<TextBlock>(dialog.FindName("MessageText")).Text);
                        Assert.True(Assert.IsType<Button>(dialog.FindName("CancelAction")).IsDefault);
                        if (allow)
                            Assert.IsType<Button>(dialog.FindName("PrimaryAction")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(inspect.Task.IsCompleted);
                inspect.Task.GetAwaiter().GetResult();
            }
        }
        finally
        {
            try
            {
                // Unblock both invocations even when an assertion fails before their next gate.
                foreach (var gate in new[] { release, releaseSecond })
                    foreach (var suffix in new[] { ".redraw", ".line", "", ".finish" })
                        File.WriteAllText(gate + suffix, "release");
                if (window.FindName("RunProjectButton") is Button run)
                    PumpUntil(window.Dispatcher, () => System.Windows.Automation.AutomationProperties.GetName(run) == "Run");
            }
            finally
            {
                window.Close();
                folder.Delete(recursive: true);
            }
        }
    });

    [Fact]
    public Task RunToolTerminalRetainsScopedIterationHeadersOnKill() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-scoped-tool-");
        var completed = Path.Combine(folder.FullName, "completed");
        var blocked = Path.Combine(folder.FullName, "blocked");
        var launches = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var window = new MainWindow(new WatchFolderPlaceholderPreferences(), runToolStart: start =>
        {
            var first = launches.IsEmpty;
            launches.Enqueue(Path.GetFileName(start.ArgumentList[^1]));
            if (!first) start.ArgumentList[4] = blocked;
            return Process.Start(start);
        }) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        try
        {
            foreach (var suffix in new[] { ".redraw", ".line" })
                File.WriteAllText(completed + suffix, "release");
            var input = folder.CreateSubdirectory("input");
            File.WriteAllText(Path.Combine(input.FullName, "first.txt"), "first");
            File.WriteAllText(Path.Combine(input.FullName, "second.txt"), "second");
            var application = Path.Combine(new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName, "dotnet.exe");
            var fixture = typeof(NodeDir.RunToolFixture.Program).Assembly.Location;
            var runtime = Path.ChangeExtension(typeof(EditorTests).Assembly.Location, ".runtimeconfig.json");
            var pid = Path.Combine(folder.FullName, "child.pid");
            var expression = $"\"{application}\" exec --runtimeconfig \"{runtime}\" \"{fixture}\" \"{completed}\" \"{pid}\" {{FilesIn}}";
            var graph = new WorkflowGraph();
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, default);
            var end = graph.Nodes[2];
            var source = graph.Add(NodeKind.GoTo);
            source.Value = input.FullName;
            var tool = graph.AddSaved(new(GraphPorts.Subnet, 0, 0, new(), Name: "Process File", Network: new(
            [
                new("run-tool", 0, 0, new() { ["expression"] = expression }),
                new(GraphPorts.Input, 0, 0, new(), Port: new("files-in", "Files In", PortType.Files)),
                new(GraphPorts.Output, 0, 0, new(), Port: new("files", "Files", PortType.Files))
            ], [new(1, 0, GraphPorts.Boundary, NodeDefinition.FilesPort), new(0, 2, NodeDefinition.FilesPort, GraphPorts.Boundary)])), default);
            Assert.True(graph.Connect(source.Output, start.Input));
            Assert.True(graph.Connect(start.Output, tool.Input));
            Assert.True(graph.Connect(tool.Output, end.Input));
            var project = Path.Combine(folder.FullName, "Scoped Tool.ndir");
            ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
            window.Show();
            window.OpenProject(project);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            AdministratorRunFixture.ChooseInDialog(window, "Allow Run Tool", "Scoped Tool", approve: true, () => InvokeButton(run));
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).EndsWith(NodeDir.RunToolFixture.Program.StdoutEnd, StringComparison.Ordinal));
            File.WriteAllText(completed, "release");
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).EndsWith(NodeDir.RunToolFixture.Program.StderrEnd, StringComparison.Ordinal));
            File.WriteAllText(completed + ".finish", "release");
            PumpUntil(window.Dispatcher, () => launches.Count == 2 && TerminalText(terminal).EndsWith("starting progress", StringComparison.Ordinal));
            var live = TerminalText(terminal);
            InvokeButton(run);
            PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("Run stopped."));
            var names = launches.ToArray();
            Assert.Equal(2, names.Length);
            var expected = $"{Header(0)}\r\n{NodeDir.RunToolFixture.Program.RenderedProgress}";
            Assert.StartsWith(expected, live);
            Assert.EndsWith($"{Header(1)}\r\nstarting progress", live);
            Assert.Equal(live + "\r\nRun stopped.\r\n", TerminalText(terminal));
            Assert.Single(live.Split("[stdout fixture]", StringSplitOptions.None).Skip(1));
            Assert.Single(live.Split("[stderr fixture]", StringSplitOptions.None).Skip(1));
            var red = BrushAt(terminal, "red");
            Assert.True(red.R > red.G);

            string Header(int index) => $"For Each Out (node 3) / iteration {index} ({names[index]}) / Process File (node 5) / Run Tool (node 1): output";
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    private static void AssertOriginalTerminalTypography(RichTextBox terminal)
    {
        var previous = new TextBox
        {
            Text = TerminalText(terminal), FontFamily = new("Consolas"), FontSize = 12, Padding = new(10, 8, 10, 8),
            IsReadOnly = true, BorderThickness = new(0), TextWrapping = TextWrapping.NoWrap
        };
        var host = new Window { Content = previous, Width = 300, Height = 100, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            host.Show();
            host.UpdateLayout();
            CheckMetrics();
        }
        finally { host.Close(); }

        void CheckMetrics()
        {
            var status = RunAt(terminal, "Run Tool (node 3)");
            var output = RunAt(terminal, "starting progress");
            foreach (var run in new[] { status, output })
            {
                Assert.Equal(previous.FontFamily.Source, run.FontFamily.Source);
                Assert.Equal(previous.FontSize, run.FontSize);
                Assert.Equal(previous.FontWeight, run.FontWeight);
                Assert.Equal(previous.FontStretch, run.FontStretch);
                Assert.Equal(previous.FontStyle, run.FontStyle);
            }
            Assert.Equal(previous.TextAlignment, Assert.IsType<Paragraph>(terminal.Document.Blocks.FirstBlock).TextAlignment);
            var oldFirst = previous.GetRectFromCharacterIndex(0);
            var oldSecond = previous.GetRectFromCharacterIndex(previous.Text.IndexOf("starting progress", StringComparison.Ordinal));
            var newFirst = status.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            var newSecond = output.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            Assert.True(Math.Abs(oldFirst.X - newFirst.X) <= 0.5, $"Original origin {oldFirst}; rich origin {newFirst}.");
            Assert.InRange(Math.Abs(oldFirst.Y - newFirst.Y), 0, 0.5);
            Assert.InRange(Math.Abs(oldFirst.Height - newFirst.Height), 0, 0.5);
            Assert.InRange(Math.Abs((oldSecond.Y - oldFirst.Y) - (newSecond.Y - newFirst.Y)), 0, 0.5);
        }
    }

    private static Color BrushAt(RichTextBox terminal, string text) => Assert.IsType<SolidColorBrush>(RunAt(terminal, text).Foreground).Color;

    private static Run RunAt(RichTextBox terminal, string text)
    {
        for (var position = terminal.Document.ContentStart; position is not null; position = position.GetNextContextPosition(LogicalDirection.Forward))
            if (position.GetTextInRun(LogicalDirection.Forward).Contains(text, StringComparison.Ordinal))
                return Assert.IsType<Run>(position.Parent);
        throw new InvalidOperationException($"Could not find '{text}' in the Terminal document.");
    }

    private static string TerminalText(RichTextBox terminal) =>
        new TextRange(terminal.Document.ContentStart, terminal.Document.ContentEnd).Text[..^2];

    [Fact]
    public Task RunToolPaletteAndDynamicControlsKeepTheFilesWireAndExpression() => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(290, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = "Run Tool";
            var entry = Assert.Single(matches.Items.Cast<object>().OfType<NodeDefinition>(), item => item.Name == "Run Tool");
            var palette = new ContentPresenter { Content = entry, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var icon = Assert.IsType<DrawingImage>(window.FindResource("NodeIcon.run-tool"));
            Assert.Same(icon, Assert.Single(VisualDescendants(palette).OfType<Image>()).Source);
            ClickPaletteRow(matches, "Run Tool");
            var tool = Assert.Single(graph.Nodes);
            Assert.Same(tool.Input, Assert.Single(tool.Inputs, port => port.Id == "files"));
            Assert.Equal(PortType.String, Assert.Single(tool.Inputs, port => port.Id == "output-path").Type);
            Assert.Equal(PortType.Boolean, Assert.Single(tool.Inputs, port => port.Id == "batch").Type);
            Assert.Equal("Files In", tool.Input.Label);
            Assert.Equal("Files", tool.Output.Label);
            var expression = Assert.Single(tool.Fields, field => field.Definition.Id == "expression");
            var useShell = Assert.Single(tool.Fields, field => field.Definition.Id == "use-shell");
            var outputKind = Assert.Single(tool.Fields, field => field.Definition.Id == "output-kind");
            var kindPicker = Assert.Single(VisualDescendants(editor).OfType<ComboBox>(), box => box.IsVisible && box.DataContext == outputKind);
            Assert.Contains(VisualDescendants(editor).OfType<TextBlock>(), label =>
                label.IsVisible && label.DataContext == outputKind && label.Text == "OUTPUT KIND");
            Assert.Equal(new[] { "Original", "File", "Folder" }, kindPicker.Items.Cast<string>());
            kindPicker.SelectedIndex = 2;
            Assert.Equal("folder", outputKind.Value);
            kindPicker.SelectedIndex = 0;
            Assert.False(useShell.Checked);
            Assert.False(useShell.Definition.Connectable);
            var add = FindButton("Add input");
            var text = Assert.Single(VisualDescendants(editor).OfType<TextBox>(), box => box.IsVisible && box.DataContext == expression);
            Assert.True(text.AcceptsReturn);
            var shellToggle = Assert.Single(VisualDescendants(editor).OfType<CheckBox>(), check => check.IsVisible && check.DataContext == useShell);
            Assert.Equal(false, shellToggle.IsChecked);
            Assert.True(shellToggle.TranslatePoint(default, editor).Y >= text.TranslatePoint(new Point(0, text.ActualHeight), editor).Y);
            Assert.Equal(HorizontalAlignment.Left, add.HorizontalAlignment);
            var gap = add.TranslatePoint(default, editor).Y - shellToggle.TranslatePoint(new Point(0, shellToggle.ActualHeight), editor).Y;
            Assert.True(gap >= 5, $"Expected room between Expression and the Add input hover area, got {gap}.");
            Assert.Contains(VisualDescendants(editor).OfType<Image>(), image => ReferenceEquals(icon, image.Source));
            var files = graph.Add(NodeKind.GoTo, new Point(45, 100));
            Assert.True(graph.Connect(files.Output, tool.Input));
            var filesWire = Assert.Single(graph.Links);
            InvokeButton(add);
            PumpUntil(window.Dispatcher, () => tool.InputPort("input-a") is not null);
            var parameter = Assert.IsType<NodePort>(tool.InputPort("input-a"));
            var value = graph.Add(NodeKind.Variable, new Point(45, 260));
            Assert.True(graph.Connect(value.Output, parameter));
            Assert.False(parameter.IsEditable);
            InvokeButton(FindButton("Remove Input A"));
            PumpUntil(window.Dispatcher, () => tool.InputPort("input-a") is null);
            Assert.Same(filesWire, Assert.Single(graph.Links));
            Assert.Same(filesWire.To, Assert.Single(tool.Inputs, port => port.Id == "files"));
            Assert.Same(expression, Assert.Single(tool.Fields, field => field.Definition.Id == "expression"));
            Assert.True(FindButton("Add input").IsEnabled);
            ClickAction(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            var restoredTool = Assert.Single(restored.Nodes, node => node.Definition.Id == "run-tool");
            Assert.Contains(restored.Links, link => link.To == restoredTool.InputPort("input-a"));
            // Toggle through the actual WPF binding, then round-trip the saved graph.
            var restoredShell = Assert.Single(restoredTool.Fields, field => field.Definition.Id == "use-shell");
            PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<CheckBox>().Any(check => check.IsVisible && check.DataContext == restoredShell));
            var restoredToggle = Assert.Single(VisualDescendants(editor).OfType<CheckBox>(), check => check.IsVisible && check.DataContext == restoredShell);
            restoredToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(restoredShell.Checked);
            var folder = Directory.CreateTempSubdirectory("nodedir-run-tool-shell-layout-");
            try
            {
                var project = Path.Combine(folder.FullName, "shell.ndir");
                ProjectFile.Save(project, restored, new(), folder.FullName);
                var loadedTool = Assert.Single(ProjectFile.Load(project).Graph.Nodes, node => node.Definition.Id == "run-tool");
                Assert.True(Assert.Single(loadedTool.Fields, field => field.Definition.Id == "use-shell").Checked);
            }
            finally { folder.Delete(recursive: true); }

            Button FindButton(string name)
            {
                IEnumerable<Button> Matches() => VisualDescendants(editor).OfType<Button>().Where(button =>
                    button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == name);
                PumpUntil(window.Dispatcher, () => Matches().Any());
                return Assert.Single(Matches());
            }
        }
        finally
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(item => item.IsVisible);
                var discard = dialog is null ? null : VisualDescendants(dialog).OfType<Button>().SingleOrDefault(button => Equals(button.Content, "Discard and Quit"));
                discard?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            window.Close();
        }
    });

    [Fact]
    public Task BuildStringControlsKeepTypedInputsStableAndUndoRetyping() => RunOnSta(() =>
    {
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        var folder = Directory.CreateTempSubdirectory("nodedir-build-string-");
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var matches = Assert.IsType<ListBox>(window.FindName("NodeMatches"));
            window.OpenNodePalette(new Point(90, 100));
            ClickPaletteRow(matches, "String");
            var entry = Assert.Single(matches.Items.Cast<object>().OfType<NodeDefinition>(), item => item.Name == "Build String");
            var palette = new ContentPresenter { Content = entry, ContentTemplate = matches.ItemTemplate };
            Arrange(palette);
            var icon = Assert.IsType<DrawingImage>(window.FindResource("NodeIcon.build-string"));
            Assert.Same(icon, Assert.Single(VisualDescendants(palette).OfType<Image>()).Source);
            ClickPaletteRow(matches, "Build String");
            var node = Assert.Single(graph.Nodes);
            PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Button>().Any(IsAdd));
            Assert.Contains(VisualDescendants(editor).OfType<Image>(), image => ReferenceEquals(icon, image.Source));
            Assert.Equal(new[] { "input-a", "input-b" }, node.Inputs.Select(port => port.Id));
            Assert.All(node.Inputs, port => Assert.Equal(PortType.String, port.Type));
            var first = Assert.IsType<NodePort>(node.InputPort("input-a"));
            var second = node.InputPort("input-b")!;
            VerifyLayout();
            AddInput("Input A");
            Assert.Equal(new[] { "input-a", "input-c", "input-b" }, node.Inputs.Select(port => port.Id));
            window.UpdateLayout();
            Assert.Equal(new[] { "INPUT A", "INPUT C", "INPUT B" }, VisualDescendants(editor).OfType<TextBlock>()
                .Where(text => text.IsVisible && text.Text.StartsWith("INPUT ", StringComparison.Ordinal))
                .OrderBy(text => text.TranslatePoint(default, editor).Y).Select(text => text.Text));
            Assert.Same(second, node.InputPort("input-b"));
            AddInput("Input C");
            for (var count = 4; count < 28; count++) AddInput(node.Inputs[^1].Label);
            Assert.Same(first, node.InputPort("input-a"));
            Assert.Equal("Input Z", node.InputPort("input-z")!.Label);
            Assert.Equal("Input 0", node.InputPort("input-0")!.Label);
            Assert.Equal("Input 1", node.InputPort("input-1")!.Label);
            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            node = Assert.Single(graph.Nodes);
            Assert.Null(node.InputPort("input-1"));
            ClickAction(window, "Redo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            node = Assert.Single(graph.Nodes);
            Assert.NotNull(node.InputPort("input-1"));
            first = node.InputPort("input-a")!;
            var type = FindType();
            Assert.Equal(new[] { "String", "Number", "Boolean" }, type.Items.Cast<string>());
            type.SelectedItem = "Number";
            Assert.Same(first, node.InputPort("input-a"));
            Assert.Equal(PortType.Number, first.Type);
            var source = graph.Add(NodeKind.Variable);
            source.VariableType = PortType.Number;
            source.Value = "12";
            var field = node.Fields.Single(item => item.Definition.Id == first.Id);
            field.Value = "5";
            Assert.True(graph.Connect(source.Output, first));
            Assert.False(first.IsEditable);
            node.Value = "$({InputA} + 1)";
            type.SelectedItem = "Boolean";
            Assert.Equal(PortType.Boolean, first.Type);
            Assert.Empty(graph.Links);
            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            node = graph.Nodes[0];
            var wire = Assert.Single(graph.Links);
            Assert.Same(node.InputPort("input-a"), wire.To);
            Assert.Equal(PortType.Number, wire.To.Type);
            Assert.Equal("5", node.Fields.Single(item => item.Definition.Id == "input-a").Value);
            var path = Path.Combine(folder.FullName, "built.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var restored = ProjectFile.Load(path).Graph;
            var loaded = restored.Nodes[0];
            Assert.Equal(28, loaded.Inputs.Count);
            Assert.Equal(node.Inputs.Select(port => port.Id), loaded.Inputs.Select(port => port.Id));
            Assert.Equal(new[] { "input-a", "input-c", "input-d", "input-b" }, loaded.Inputs.Take(4).Select(port => port.Id));
            Assert.Equal("13", restored.Capture(folder.FullName)()[loaded].Scalar);
            Assert.True(restored.Disconnect(loaded.InputPort("input-a")!));
            Assert.Equal("6", restored.Capture(folder.FullName)()[loaded].Scalar);

            PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Button>().Any(IsAdd));
            var add = Assert.Single(VisualDescendants(editor).OfType<Button>(), IsAdd);
            Assert.Equal("Add after Input A", add.ToolTip);
            Assert.IsType<System.Windows.Shapes.Path>(add.Content);
            Assert.True(add.ActualWidth <= 24);
            Assert.True(add.Focusable);
            Assert.NotNull(add.FocusVisualStyle);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(add.Background).Color);

            node.Fields.Single(item => item.Definition.Id == "input-b-type").Value = "Number";
            node.Fields.Single(item => item.Definition.Id == "input-b").Value = "7";
            Assert.True(graph.Connect(wire.From, node.InputPort("input-b")!));
            node.Fields.Single(item => item.Definition.Id == "input-c").Value = "kept";
            node.Value = "{InputA}/{InputB}/{InputC}";
            Assert.Equal("12/12/kept", graph.Capture(folder.FullName)()[node].Scalar);
            var survivor = node.InputPort("input-c")!;
            RemoveInput("Input B");
            Assert.Null(node.InputPort("input-b"));
            Assert.DoesNotContain(node.Fields, item => item.Definition.Id is "input-b" or "input-b-type");
            Assert.Same(survivor, node.InputPort("input-c"));
            Assert.Same(wire, Assert.Single(graph.Links));
            Assert.Equal("{InputA}/{InputB}/{InputC}", node.Value);
            Assert.Contains("Unknown parameter reference {InputB}", graph.Capture(folder.FullName)()[node].Error);

            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            node = graph.Nodes[0];
            Assert.Equal(PortType.Number, node.InputPort("input-b")!.Type);
            Assert.Equal("7", node.Fields.Single(item => item.Definition.Id == "input-b").Value);
            Assert.Equal(2, graph.Links.Count);
            Assert.Equal("12/12/kept", graph.Capture(folder.FullName)()[node].Scalar);

            ClickAction(window, "Redo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            node = graph.Nodes[0];
            Assert.Null(node.InputPort("input-b"));
            RemoveInput("Input 1"); // Removing the last name must also survive a reload.
            var expectedOrder = node.Inputs.Select(port => port.Id).ToArray();
            ProjectFile.Save(path, graph, new(), folder.FullName);
            restored = ProjectFile.Load(path).Graph;
            loaded = restored.Nodes[0];
            Assert.Equal(expectedOrder, loaded.Inputs.Select(port => port.Id));
            Assert.Null(loaded.InputPort("input-b"));
            Assert.Null(loaded.InputPort("input-1"));
            Assert.Equal("input-a", Assert.Single(restored.Links).To.Id);
            AddInput("Input C");
            Assert.Equal(new[] { "input-a", "input-c", "input-b", "input-d" }, node.Inputs.Take(4).Select(port => port.Id));
            Assert.Equal(PortType.String, node.InputPort("input-b")!.Type);
            Assert.True(node.InputPort("input-b")!.IsEditable);
            Assert.Equal("12//kept", graph.Capture(folder.FullName)()[node].Scalar);

            void RemoveInput(string label)
            {
                string name = $"Remove {label}";
                bool IsRemove(Button button) => button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == name;
                var previous = node.Inputs.Count;
                PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Button>().Any(IsRemove));
                var remove = Assert.Single(VisualDescendants(editor).OfType<Button>(), IsRemove);
                Assert.Equal(name, remove.ToolTip);
                Assert.IsType<System.Windows.Shapes.Path>(remove.Content);
                Assert.True(remove.ActualWidth <= 24);
                Assert.True(remove.Focusable);
                Assert.NotNull(remove.FocusVisualStyle);
                Assert.DoesNotContain(VisualDescendants(editor).OfType<Button>(), button => button.IsVisible &&
                    System.Windows.Automation.AutomationProperties.GetName(button) == "Remove VALUE");
                InvokeButton(remove);
                PumpUntil(window.Dispatcher, () => node.Inputs.Count == previous - 1);
            }

            void AddInput(string label)
            {
                var previous = node.Inputs.Count;
                var name = $"Add after {label}";
                bool Match(Button button) => button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == name;
                PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Button>().Any(Match));
                InvokeButton(Assert.Single(VisualDescendants(editor).OfType<Button>(), Match));
                PumpUntil(window.Dispatcher, () => node.Inputs.Count == previous + 1);
            }
            bool IsAdd(Button button) => button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "Add after Input A";
            void VerifyLayout()
            {
                window.UpdateLayout();
                var elements = VisualDescendants(editor).OfType<FrameworkElement>().Where(element => element.IsVisible).ToArray();
                var card = Assert.Single(elements.OfType<ItemContainer>(), item => ReferenceEquals(item.DataContext, node));
                Rect Bounds(FrameworkElement control) => control.TransformToAncestor(card).TransformBounds(new Rect(control.RenderSize));
                static string? Name(DependencyObject control) => System.Windows.Automation.AutomationProperties.GetName(control);
                var title = Bounds(Assert.Single(elements.OfType<TextBlock>(), text => text.Text == "Build String"));
                var output = Bounds(Assert.Single(elements.OfType<TextBlock>(), text => text.Text == "Value"));
                var outputPort = Assert.Single(elements.OfType<WireConnector>(), connector => ReferenceEquals(connector.DataContext, node.Output));
                Assert.Equal(PortType.String, node.Output.Type);
                Assert.True(title.Bottom <= output.Top);
                Assert.InRange(output.Top + output.Height / 2, Bounds(outputPort).Top, Bounds(outputPort).Bottom);
                var end = output.Bottom;
                foreach (var suffix in new[] { "A", "B" })
                {
                    var label = $"INPUT {suffix}";
                    var header = Bounds(Assert.Single(elements.OfType<TextBlock>(), text => text.Text == label));
                    var port = node.InputPort($"input-{suffix.ToLowerInvariant()}");
                    var connector = Bounds(Assert.Single(elements.OfType<WireConnector>(), item => ReferenceEquals(item.DataContext, port)));
                    var plus = Bounds(Assert.Single(elements.OfType<Button>(), button => Name(button) == $"Add after Input {suffix}"));
                    var minus = Assert.Single(elements.OfType<Button>(), button => Name(button) == $"Remove Input {suffix}");
                    var value = Bounds(Assert.Single(elements.OfType<TextBox>(), box => Name(box) == label));
                    var type = Bounds(Assert.Single(elements.OfType<ComboBox>(), box => Name(box) == $"{label} TYPE"));
                    Assert.True(minus.IsEnabled);
                    Assert.DoesNotContain(elements.OfType<TextBlock>(), text => text.Text == $"{label} TYPE");
                    Assert.True(end <= header.Top && connector.Left < header.Left && header.Right < plus.Left);
                    Assert.InRange(header.Top + header.Height / 2, connector.Top, connector.Bottom);
                    Assert.InRange(header.Top + header.Height / 2, plus.Top, plus.Bottom);
                    Assert.Equal(plus.Top, Bounds(minus).Top, 2);
                    Assert.True(plus.Right <= Bounds(minus).Left);
                    Assert.Equal(value.Right, Bounds(minus).Right, 2);
                    Assert.True(plus.Bottom <= value.Top);
                    Assert.InRange(type.Top - value.Bottom, 0, 5);
                    end = type.Bottom;
                }
                var expression = Bounds(Assert.Single(elements.OfType<TextBlock>(), text => text.Text == "VALUE EXPRESSION"));
                Assert.True(end <= expression.Top);
            }
            ComboBox FindType()
            {
                PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<ComboBox>().Any(IsType));
                return Assert.Single(VisualDescendants(editor).OfType<ComboBox>(), IsType);
                bool IsType(ComboBox box) => box.IsVisible && System.Windows.Automation.AutomationProperties.GetName(box) == "INPUT A TYPE";
            }
        }
        finally
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(item => item.IsVisible);
                var discard = dialog is null ? null : VisualDescendants(dialog).OfType<Button>().SingleOrDefault(button => Equals(button.Content, "Discard and Quit"));
                discard?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task BuildStringKeyboardButtonsPreservePromotedSubnetInterface() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-build-string-promoted-");
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var build = graph.Add("build-string", new Point(300, 100));
            var subnet = graph.Collapse([build]);
            build = Assert.Single(subnet.Network!.Nodes);
            graph.Promote(subnet, build.InputPort("input-b")!, "Promoted input");
            var promoted = Assert.Single(subnet.Fields);
            promoted.Value = "fallback";
            var source = graph.Add(NodeKind.Variable, new Point(40, 100));
            source.Value = "wired";
            Assert.True(graph.Connect(source.Output, promoted.Port));
            var path = Path.Combine(folder.FullName, "promoted.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            window.OpenProject(path);
            window.Show();
            window.UpdateLayout();

            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            subnet = Assert.Single(graph.Nodes, node => node.Network is not null);
            var outerWire = Assert.Single(graph.Links);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var card = Assert.Single(VisualDescendants(editor).OfType<ItemContainer>(), item => ReferenceEquals(item.DataContext, subnet));
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            var child = Assert.IsType<WorkflowGraph>(window.DataContext);
            build = Assert.Single(child.Nodes, node => node.Definition.Id == "build-string");
            bool IsRemove(Button button) => button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "Remove Input B";
            PumpUntil(window.Dispatcher, () => VisualDescendants(editor).OfType<Button>().Any(IsRemove));
            var remove = Assert.Single(VisualDescendants(editor).OfType<Button>(), IsRemove);
            Assert.True(remove.Focus());
            Assert.True(remove.IsKeyboardFocused);
            PressNativeKey(0x20, 0x039); // Space
            Assert.Equal("input-a", Assert.Single(build.Inputs).Id);
            Assert.Empty(child.Links);
            Assert.Same(outerWire, Assert.Single(graph.Links));
            Assert.Equal("fallback", Assert.Single(subnet.Fields).Value);
            Assert.Contains(child.Nodes, node => node.Boundary?.Id == outerWire.To.Id);

            ClickAction(window, "Save");
            var loaded = ProjectFile.Load(path).Graph;
            var loadedSubnet = Assert.Single(loaded.Nodes, node => node.Network is not null);
            Assert.Single(loaded.Links);
            Assert.Empty(loadedSubnet.Network!.Links);
            Assert.Equal("fallback", Assert.Single(loadedSubnet.Fields).Value);

            var add = Assert.Single(VisualDescendants(editor).OfType<Button>(), button => button.IsVisible &&
                System.Windows.Automation.AutomationProperties.GetName(button) == "Add after Input A");
            Assert.True(add.Focus());
            PressNativeKey(0x20, 0x039); // Space
            Assert.True(add.IsKeyboardFocused);
            Assert.Equal(new[] { "input-a", "input-b" }, build.Inputs.Select(port => port.Id));
            Assert.Empty(child.Links);
            Assert.Same(outerWire, Assert.Single(graph.Links));
        }
        finally
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(item => item.IsVisible);
                var discard = dialog is null ? null : VisualDescendants(dialog).OfType<Button>().SingleOrDefault(button => Equals(button.Content, "Discard and Quit"));
                discard?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public Task BuildStringDeletesAllInputsAndRestartsFromOneAddButton() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-build-string-empty-");
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        var path = Path.Combine(folder.FullName, "empty.ndir");
        try
        {
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.Variable, new Point(40, 100));
            var build = graph.Add("build-string", new Point(300, 100));
            build.Value = "literal";
            Assert.True(graph.Connect(source.Output, build.InputPort("input-b")!));
            ProjectFile.Save(path, graph, new(), folder.FullName);
            window.OpenProject(path);
            window.Show();
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            build = graph.Nodes[1];
            var wire = Assert.Single(graph.Links);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = build;

            InvokeButton(FindButton("Remove Input A"));
            PumpUntil(window.Dispatcher, () => build.Inputs.Count == 1);
            Assert.Same(wire, Assert.Single(graph.Links));
            Assert.Same(wire.To, Assert.Single(build.Inputs));
            Assert.Equal("input-b", wire.To.Id);
            Assert.Same(build, editor.SelectedItem);
            InvokeButton(FindButton("Remove Input B"));
            PumpUntil(window.Dispatcher, () => build.Inputs.Count == 0);
            Assert.Empty(graph.Links);
            VerifyEmptyCard();
            ClickAction(window, "Save");
            var loaded = ProjectFile.Load(path).Graph;
            Assert.Empty(loaded.Nodes[1].Inputs);
            Assert.Equal("literal", loaded.Capture(folder.FullName)()[loaded.Nodes[1]].Scalar);

            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            build = graph.Nodes[1];
            Assert.Same(Assert.Single(build.Inputs), Assert.Single(graph.Links).To);
            Assert.Equal("input-b", Assert.Single(build.Inputs).Id);
            Assert.Same(build, editor.SelectedItem);
            ClickAction(window, "Redo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            build = graph.Nodes[1];
            VerifyEmptyCard();

            InvokeButton(FindButton("Add input"));
            PumpUntil(window.Dispatcher, () => build.Inputs.Count == 1);
            Assert.Equal("input-a", Assert.Single(build.Inputs).Id);
            Assert.Equal(PortType.String, Assert.Single(build.Inputs).Type);
            Assert.True(FindButton("Remove Input A").IsEnabled);
            Assert.True(FindButton("Add after Input A").IsEnabled);
            Assert.DoesNotContain(VisibleButtons(), button => Name(button) == "Add input");
            Assert.Same(build, editor.SelectedItem);
            ClickAction(window, "Undo");
            graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            build = graph.Nodes[1];
            VerifyEmptyCard();

            Button FindButton(string name)
            {
                PumpUntil(window.Dispatcher, () => VisibleButtons().Any(button => Name(button) == name));
                return Assert.Single(VisibleButtons(), button => Name(button) == name);
            }
            IEnumerable<Button> VisibleButtons() => VisualDescendants(editor).OfType<Button>().Where(button => button.IsVisible);
            static string Name(Button button) => System.Windows.Automation.AutomationProperties.GetName(button);
            void VerifyEmptyCard()
            {
                Assert.Empty(build.Inputs);
                var add = FindButton("Add input");
                Assert.Same(add, Assert.Single(VisibleButtons(), button =>
                    Name(button).StartsWith("Add ", StringComparison.Ordinal) || Name(button).StartsWith("Remove ", StringComparison.Ordinal)));
                Assert.IsType<System.Windows.Shapes.Path>(add.Content);
                Assert.Equal(HorizontalAlignment.Left, add.HorizontalAlignment);
                Assert.InRange(add.ActualWidth, 1, 24);
                Assert.True(add.Focusable);
                Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(add.Background).Color);
                var card = Assert.Single(VisualDescendants(editor).OfType<ItemContainer>(), item => ReferenceEquals(item.DataContext, build));
                Assert.Same(build.Output, Assert.Single(VisualDescendants(card).OfType<WireConnector>(), connector => connector.IsVisible).DataContext);
                Assert.Contains(VisualDescendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == "Value");
                Assert.Contains(VisualDescendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == "VALUE EXPRESSION");
            }
        }
        finally
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(item => item.IsVisible);
                var discard = dialog is null ? null : VisualDescendants(dialog).OfType<Button>().SingleOrDefault(button => Equals(button.Content, "Discard and Quit"));
                discard?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BuildStringReloadPreservesSparseInputOrderWithoutAddingA(bool explicitOrder) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-build-string-sparse-");
        try
        {
            var path = Path.Combine(folder.FullName, "sparse.ndir");
            var data = new GraphData([
                new("variable", 0, 0, new() { ["value"] = "wired" }),
                new("build-string", 0, 0, new() { ["value"] = "{InputC}/{InputE}",
                    ["input-c-type"] = "String", ["input-c"] = "fallback",
                    ["input-e-type"] = "Number", ["input-e"] = "8" })
                    { BuildStringInputOrder = explicitOrder ? [4, 2] : null }
            ], [new(0, 1, "value", "input-c")]);
            NodeDir.Core.ProjectFile.Save(path, data, new(), folder.FullName);
            var graph = ProjectFile.Load(path).Graph;
            Verify(graph);
            ProjectFile.Save(path, graph, new(), folder.FullName);
            Verify(ProjectFile.Load(path).Graph);

            void Verify(WorkflowGraph restored)
            {
                var card = restored.Nodes[1];
                Assert.Equal(explicitOrder ? ["input-e", "input-c"] : new[] { "input-c", "input-e" }, card.Inputs.Select(port => port.Id));
                Assert.Same(card.InputPort("input-c"), Assert.Single(restored.Links).To);
                Assert.Equal("wired/8", restored.Capture(folder.FullName)()[card].Scalar);
            }
        }
        finally { folder.Delete(recursive: true); }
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
        var extensionFilter = graph.Add("filter-by-extension");
        var compare = graph.Add("compare");
        var count = graph.Add("count-files");
        Assert.True(graph.Connect(extensionFilter.Output, branch.Input));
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
                .Select(kind => (kind, kind.StartsWith("for-each-", StringComparison.Ordinal) || kind.StartsWith("for-loop-", StringComparison.Ordinal)
                    ? graph.AddSaved(new SavedNode(kind, 0, 0, new()), default) : graph.Add(kind), NodeRegistry.Get(kind)))
                .Concat(new[] { GraphPorts.Input, GraphPorts.Output }.Select(kind =>
                    (kind, move.Network!.Nodes.First(node => node.Definition.Id == kind), NodeRegistry.Get(kind))))
                .Append(("move", move, SubnetTemplate.MovePaletteEntry))
                .Append(("has-files", graph.AddSaved(SubnetTemplate.HasFiles(), default), SubnetTemplate.HasFilesPaletteEntry))
                .Append(("find-duplicates", graph.AddSaved(SubnetTemplate.FindDuplicates(), default), SubnetTemplate.FindDuplicatesPaletteEntry))
                .Append(("go-recursive", graph.AddSaved(SubnetTemplate.GoRecursive(), default), SubnetTemplate.GoRecursivePaletteEntry)))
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
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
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
    [InlineData("aggregate", "operation", "value", PortType.Number, "Sum|Min|Max|Average|Median")]
    [InlineData("format-string", "operation", "value", PortType.String, "To Lowercase|To Uppercase|Extract Numbers|Normalize Whitespace")]
    [InlineData("throw-message", "severity", "message", PortType.String, "Message|Warning|Error")]
    public Task ValueNodeUsesAnEditableNumericDropdownAndTypedConnectors(string kind, string choiceId, string valueId, PortType type, string choices) => RunOnSta(() =>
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
                Assert.Single(node.Fields, field => field.Definition.Id == choiceId).Value);
            Assert.Equal(PortType.Number, node.InputPort(choiceId)!.Type);
            Assert.Equal(type, node.InputPort(valueId)!.Type);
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
            presenter.Resources.Add("TextSubtle", window.FindResource("TextSubtle"));
            presenter.Resources.Add("Muted", window.FindResource("Muted"));
            presenter.Resources.Add("UiSizeEyebrow", window.FindResource("UiSizeEyebrow"));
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
        var presenter = PreviewRowPresenter(list, item);
        presenter.ApplyTemplate();
        var row = Assert.IsType<StackPanel>(VisualTreeHelper.GetChild(presenter, 0));
        var name = Assert.IsType<TextBlock>(list.ItemTemplate.FindName("FileName", presenter));
        return (Assert.IsType<TextBlock>(row.Children[0]), name);
    }

    private static ContentPresenter PreviewRowPresenter(ListBox list, object item)
    {
        var presenter = new ContentPresenter { Content = item, ContentTemplate = list.ItemTemplate };
        // A detached presenter cannot walk up to the live window for its dynamic palette.
        foreach (var key in new[] { "StatusWarning", "StatusSuccess", "StatusError", "StatusInfo", "MonoFont", "UiSizeSmall" })
            presenter.Resources.Add(key, list.FindResource(key));
        presenter.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, list.Foreground);
        return presenter;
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
        var extensionFilter = graph.Add(NodeKind.FilterByExtension, new Point(225, 22));
        var sort = graph.Add(NodeKind.Sort, new Point(450, 0));
        var range = graph.Add(NodeKind.SelectRange, new Point(675, 22));
        Assert.True(graph.Connect(source.Output, extensionFilter.Input));
        Assert.True(graph.Connect(extensionFilter.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, range.Input));
    }

    private static void VerifyEditor()
    {
        var window = new MainWindow();
        try
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            AddConnectedFileChain(graph);
            var source = graph.Nodes[0];
            var range = graph.Nodes[3];
            Assert.Equal(4, editor.Items.Count);
            Assert.Equal(3, graph.Links.Count);

            var complete = Assert.IsAssignableFrom<System.Windows.Input.ICommand>(editor.ConnectionCompletedCommand);
            var sort = graph.Nodes[2];
            var extensionFilter = graph.Nodes[1];
            Assert.False(complete.CanExecute(((object)source.Output, (object)sort.Output)));
            Assert.False(complete.CanExecute(((object)sort.Output, (object)extensionFilter.Input)));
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
