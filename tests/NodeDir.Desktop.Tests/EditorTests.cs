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


namespace NodeDir.Desktop.Tests;

public sealed class EditorTests
{
    private static nint PackPoint(Point point) => (ushort)Math.Round(point.X) | ((int)(short)Math.Round(point.Y) << 16);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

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
            split.Value = "[Extension] = '.png'";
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

    [Fact]
    public Task PromotedRootParameterUsesExistingInputWithBoundDefaultControls() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var copy = graph.Add(NodeKind.Copy);
            copy.Value = "xyz";
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(copy));
            var title = Assert.Single(VisualDescendants(container).OfType<TextBlock>(),
                label => label.Name == "ParameterLabel" && label.Text == "DESTINATION FOLDER");
            var menu = OpenParameterMenu(title);
            var promote = Assert.Single(menu.Items.OfType<MenuItem>(), item =>
                item.Visibility == Visibility.Visible && (string)item.Header == "Promote Parameter");
            menu.IsOpen = false;
            promote.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.UpdateLayout();
            var input = Assert.Single(graph.Nodes, card => card.Definition.Id == GraphPorts.Input);
            var inputCard = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(input));
            Assert.False(Assert.Single(VisualDescendants(inputCard).OfType<CheckBox>(), box => box.IsVisible).IsChecked);
            var fallback = Assert.Single(VisualDescendants(inputCard).OfType<TextBox>(), box => box.IsVisible);
            Assert.Equal("xyz", fallback.Text);
            Assert.False(fallback.IsEnabled);
            Assert.Equal(PortType.Boolean, input.InputPort("set-default")!.Type);
            Assert.Equal(PortType.String, input.InputPort("default-value")!.Type);
            Assert.Same(input.Output, Assert.Single(graph.Links).From);
        }
        finally { CloseDiscardingEdits(window); }
    });

    private static void CloseDiscardingEdits(MainWindow window)
    {
        var dismiss = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        dismiss.Tick += (_, _) =>
        {
            var dialog = window.OwnedWindows.OfType<Window>().SingleOrDefault(item => item.IsVisible);
            if (dialog is not null)
                VisualDescendants(dialog).OfType<Button>().SingleOrDefault(button => Equals(button.Content, "Discard and Quit"))
                    ?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        dismiss.Start();
        try { window.Close(); } finally { dismiss.Stop(); }
    }

    [Fact]
    public Task PromotedInputDefaultEditorTracksToggleAndWiresWithoutLosingValue() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var input = graph.AddBoundary(GraphPorts.Input, "Source", PortType.Files, default);
            var flag = graph.Add(NodeKind.Variable);
            flag.VariableType = PortType.Boolean;
            var files = graph.Add(NodeKind.GoTo);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.Show();
            window.UpdateLayout();
            var card = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(input));
            var toggle = Assert.Single(VisualDescendants(card).OfType<CheckBox>(), box => box.IsVisible);
            var text = Assert.Single(VisualDescendants(card).OfType<TextBox>(), box => box.IsVisible);
            var valuePort = input.InputPort("default-value")!;
            var togglePort = input.InputPort("set-default")!;
            var connector = Assert.Single(VisualDescendants(card).OfType<Connector>(), c => c.DataContext == valuePort && c.IsVisible);
            Assert.False(toggle.IsChecked);
            Assert.False(text.IsEnabled);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(text.IsEnabled);
            text.SetCurrentValue(TextBox.TextProperty, "saved folder");
            Assert.True(graph.Connect(files.Output, valuePort));
            Assert.False(text.IsEnabled);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Assert.Same(valuePort, Assert.Single(graph.Links).To);
            Assert.True(connector.IsVisible && connector.IsEnabled);
            Assert.True(graph.Disconnect(valuePort));
            Assert.False(text.IsEnabled);
            Assert.Equal("saved folder", text.Text);
            Assert.True(graph.Connect(flag.Output, togglePort));
            Assert.False(toggle.IsEnabled);
            Assert.True(text.IsEnabled);
            Assert.Equal("saved folder", text.Text);
            Assert.True(graph.Disconnect(togglePort));
            Assert.False(text.IsEnabled);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(text.IsEnabled);
            Assert.Equal("saved folder", text.Text);
        }
        finally { CloseDiscardingEdits(window); }
    });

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
            Assert.Equal(new[] { "Promote Parameter", "Promote Parameter As…", "Copy Parameter Name" }, VisibleParameterActions(rootMenu));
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
            OpenPalette(window, new Point(80, 100));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExplicitPreviewUsesTheFocusedPropertyDraft(bool shortcut) => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-focused-preview-");
        var window = new MainWindow(new(AutoPreviewDelayMilliseconds: 100), shortcutPath: Path.Combine(folder.FullName, "hotkeys.json"))
            { ShowInTaskbar = false };
        try
        {
            var input = folder.CreateSubdirectory("input");
            File.WriteAllText(Path.Combine(input.FullName, "evidence.txt"), "abc");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto", new Point(70, 70));
            source.Value = input.FullName;
            var property = graph.Add("read-property", new Point(300, 70));
            property.Value = "System.FileName";
            property.Fields.Single(field => field.Definition.Id == "attribute").Value = "Observed";
            Assert.True(graph.Connect(source.Output, property.Input));
            var path = Path.Combine(folder.FullName, "preview.ndir");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.Show();
            window.OpenProject(path);
            var loaded = Assert.IsType<WorkflowGraph>(window.DataContext);
            var reader = loaded.Nodes[1];
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItem = reader;
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(reader));
            var value = reader.Fields.Single(field => field.Definition.Id == "value");
            var text = Assert.Single(VisualDescendants(container).OfType<TextBox>(),
                box => box.IsVisible && ReferenceEquals(box.DataContext, value));
            Assert.True(text.Focus());
            var binding = text.GetBindingExpression(TextBox.TextProperty)!;

            text.SetCurrentValue(TextBox.TextProperty, "System.SizeX");
            text.Select(text.Text.Length - 1, 1);
            WithUnmodifiedInput(() => PressNativeKey(0x2E /* VK_DELETE */, 0x153));
            Assert.Equal("System.Size", text.Text);
            Assert.Equal(2, loaded.Nodes.Count);
            Assert.True(binding.IsDirty);
            Assert.Equal("System.FileName", value.Value);
            Assert.Same(text, Keyboard.FocusedElement);

            var preview = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            if (shortcut)
            {
                EnableAutoPreview(window);
                PumpUntil(window.Dispatcher, () => preview.Items.OfType<PreviewRow>().Any(row => row.Suffix.Contains("Observed = evidence.txt")));
                Assert.True(binding.IsDirty);
                Assert.Equal("System.FileName", value.Value);
                Assert.Same(text, Keyboard.FocusedElement);
                WithUnmodifiedInput(() => PressNativeKey(0x74 /* VK_F5 */, 0x3F));
            }
            else
                Assert.IsType<MenuItem>(window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal("System.Size", value.Value);
            Assert.False(binding.IsDirty);
            Assert.Same(text, Keyboard.FocusedElement);
            PumpUntil(window.Dispatcher, () => preview.Items.OfType<PreviewRow>().Any(row => row.Suffix.Contains("Observed = 3")));
            Assert.Equal(shortcut, Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle")).IsChecked);
        }
        finally
        {
            Keyboard.ClearFocus();
            ClickAction(window, "Save");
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
    public Task DebugRefusesTextWriterAtDesktopRunEntry() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-debug-writer-");
        var project = Path.Combine(folder.FullName, "debug.ndir");
        var earlier = Path.Combine(folder.FullName, "earlier");
        var graph = new WorkflowGraph();
        graph.Add("create-folder").Value = earlier;
        graph.Add("write-text-file").Value = Path.Combine(folder.FullName, "message.txt");
        ProjectFile.Save(project, graph, new(AutomaticPreview: false), folder.FullName);
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"),
            runElevation: new(false, () => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        try
        {
            window.OpenProject(project);
            ClickDebugMode(window);
            var status = Assert.IsType<TextBlock>(window.FindName("PreviewDebugStatus"));
            Assert.Equal("Debug Mode is active", status.Text);
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Contains("Write Text File cannot run in Debug Mode", status.Text);
            var options = Assert.IsType<Button>(window.FindName("RunOptionsButton"));
            Assert.True(Assert.IsType<MenuItem>(Assert.Single(options.ContextMenu.Items)).IsChecked);
            Assert.False(Directory.Exists(earlier));
        }
        finally
        {
            window.Close();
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
            EnsureCanvasMouseSource(editor, new Point(100, 100));
            WithUnmodifiedInput(() => Assert.True(RaiseEditorKey(container, Key.Tab)), pressedButton: 0);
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
            WithAmbientKeyDown(0x41 /* VK_A */, () => MouseButtonInput(output, MouseButton.Left, pressed: true,
                verify: () => Assert.Equal(MouseButtonState.Pressed, Mouse.LeftButton)));
            Assert.True(output.IsPendingConnection);
            Assert.True(output.IsMouseCaptured);
            WithAmbientKeyDown(0x02 /* VK_RBUTTON */, () => MouseButtonInput(output, MouseButton.Left, pressed: false));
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
            MoveMouseTo(input, leftPressed: true);
            WithAmbientKeyDown(0x02 /* VK_RBUTTON */, () => MouseButtonInput(output, MouseButton.Left, pressed: false));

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
            OpenPalette(window, new Point(270, 200));
            Assert.True(popup.IsOpen);
            tabs.SelectedItem = otherTab;
            Assert.False(popup.IsOpen);
            tabs.SelectedItem = rootTab;
            OpenPalette(window, new Point(270, 200));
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

    private static void ResetCanvasViewport(NodifyEditor editor)
    {
        editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        editor.ViewportZoom = 1;
        editor.ViewportLocation = default;
        editor.UpdateLayout();
    }

    private static void OpenPalette(MainWindow window, Point point)
    {
        var editor = (NodifyEditor)window.FindName("Editor");
        EnsureCanvasMouseSource(editor, point);
        WithUnmodifiedInput(() => window.OpenNodePalette(point), pressedButton: 0);
    }

    private static void EnsureCanvasMouseSource(NodifyEditor editor, Point point)
    {
        // Without a WPF mouse source the palette falls back to physical button state.
        // Seed the source with a local mouse move before simulating a button-free request.
        if (Mouse.PrimaryDevice.ActiveSource is not null)
            return;
        MoveMouseTo(editor, point);
        if (Mouse.Captured is null)
            ReleaseCapture();
    }

    private static void ClickCanvas(FrameworkElement target)
    {
        MoveMouseTo(target);
        MouseButtonInput(target, MouseButton.Left, pressed: true);
        MouseButtonInput(target, MouseButton.Left, pressed: false);
    }

    private static void MoveMouseTo(FrameworkElement target, bool leftPressed = false) =>
        MoveMouseTo(target, new(target.ActualWidth / 2, target.ActualHeight / 2), leftPressed);

    private static void MoveMouseTo(FrameworkElement target, Point point, bool leftPressed = false)
    {
        // Use an HWND mouse move so Nodify's real mouse device sees graph-space coordinates.
        // Temporary native capture activates WPF input without moving the desktop cursor.
        var source = (HwndSource)PresentationSource.FromVisual(target)!;
        if (Mouse.PrimaryDevice.ActiveSource != source)
            SetCapture(source.Handle);
        var device = source.CompositionTarget!.TransformToDevice.Transform(target.TranslatePoint(point, (UIElement)source.RootVisual));
        WithUnmodifiedInput(() => SendMessage(source.Handle, 0x0200 /* WM_MOUSEMOVE */, leftPressed ? 1 /* MK_LBUTTON */ : 0, PackPoint(device)),
            pressedButton: leftPressed ? 1 : 0);
    }

    private static void MouseButtonInput(FrameworkElement target, MouseButton button, bool pressed, Action? verify = null)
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
            verify?.Invoke();
        }, pressedButton: pressed ? key : 0);
        if (Mouse.Captured is null)
            ReleaseCapture();
    }

    private static void SendUnmodifiedTab(nint hwnd) => WithUnmodifiedInput(() =>
    {
        SendMessage(hwnd, 0x0100 /* WM_KEYDOWN */, 0x09 /* VK_TAB */, 0x000F0001);
        SendMessage(hwnd, 0x0101 /* WM_KEYUP */, 0x09 /* VK_TAB */, unchecked((int)0xC00F0001));
    }, pressedButton: 0);

    // Model interference in this STA only; never send physical input.
    private static void WithAmbientKeyDown(int key, Action dispatch)
    {
        var original = new byte[256];
        Assert.True(GetKeyboardState(original));
        var input = (byte[])original.Clone();
        input[key] |= 0x80;
        Assert.True(SetKeyboardState(input));
        try { dispatch(); }
        finally { Assert.True(SetKeyboardState(original)); }
    }

    private static void WithUnmodifiedInput(Action dispatch, int? pressedButton = null)
    {
        var original = new byte[256];
        Assert.True(GetKeyboardState(original));
        var input = (byte[])original.Clone();
        if (pressedButton is { } button)
        {
            // Nodify matches plain clicks only when no keyboard key is down, and releases
            // wire capture only when all mouse buttons are up. Keep toggle bits, not ambient presses.
            for (var i = 0; i < input.Length; i++)
                input[i] &= 0x7F;
            if (button != 0)
                input[button] |= 0x80;
        }
        else
        {
            Array.Clear(input, 0x10 /* VK_SHIFT */, 3); // Shift, Control, Alt
            Array.Clear(input, 0x5B /* VK_LWIN */, 2);
            Array.Clear(input, 0xA0 /* VK_LSHIFT */, 6); // Left/right Shift, Control, Alt
        }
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

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task AddBoundaryUsesPortTypeSelectedInDialog(bool nested, bool input) => RunOnSta(() =>
    {
        var scheme = VisualScheme.Presets.Single(preset => preset.Name == (nested ? "Light" : "Dark")).Scheme;
        var window = new MainWindow(new(VisualScheme: scheme), startupArguments: []) { ShowInTaskbar = false };
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var subnet = nested ? graph.AddSaved(SubnetTemplate.Move(), default) : null;
            window.Show();
            window.UpdateLayout();
            if (subnet is not null)
            {
                var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
                var card = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(subnet));
                card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Control.MouseDoubleClickEvent });
                graph = Assert.IsType<WorkflowGraph>(subnet.Network);
                Assert.Same(graph, window.DataContext);
            }
            var previous = graph.Nodes.ToArray();
            var label = input ? "Input" : "Output";
            OpenPalette(window, new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = label;
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>(), item => item.IsVisible);
                try
                {
                    Assert.Equal($"Add {label}", dialog.Title);
                    var type = Assert.Single(VisualDescendants(dialog).OfType<ComboBox>());
                    Assert.Equal(PortType.Files, type.SelectedItem);
                    // The preset chooser uses the native control with the active scheme's item template.
                    Assert.Same(dialog.FindResource("SchemeChoiceLabel"), type.ItemTemplate);
                    var text = Assert.Single(VisualDescendants(type).OfType<TextBlock>(), item => item.Text == "Files");
                    Assert.Same(dialog.FindResource("UiText"), text.Foreground);
                    var useKeyboard = nested == input;
                    if (useKeyboard)
                    {
                        WithUnmodifiedInput(() => PressNativeKey(0x09, 0x0F)); // Tab
                        Assert.True(type.IsKeyboardFocused);
                        WithUnmodifiedInput(() => PressNativeKey(0x73, 0x3E)); // F4
                    }
                    else
                    {
                        var toggle = Assert.Single(VisualDescendants(type).OfType<ToggleButton>());
                        MoveMouseTo(toggle);
                        MouseButtonInput(toggle, MouseButton.Left, pressed: true);
                        MouseButtonInput(toggle, MouseButton.Left, pressed: false);
                    }
                    var popup = Assert.IsType<Popup>(type.Template.FindName("PART_Popup", type));
                    PumpUntil(dialog.Dispatcher, () => popup.IsOpen && PresentationSource.FromVisual(popup.Child) is not null &&
                        type.ItemContainerGenerator.ContainerFromItem(PortType.Files) is ComboBoxItem { IsHighlighted: true });
                    if (useKeyboard)
                    {
                        WithUnmodifiedInput(() => PressNativeKey(0x28, 0x150)); // Down
                        WithUnmodifiedInput(() => PressNativeKey(0x0D, 0x1C)); // Enter
                    }
                    else
                    {
                        var item = Assert.IsType<ComboBoxItem>(type.ItemContainerGenerator.ContainerFromItem(PortType.String));
                        item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = item });
                    }
                    Assert.Equal(PortType.String, type.SelectedItem);
                    Assert.False(type.IsDropDownOpen);
                    dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            ClickPaletteRow(Assert.IsType<ListBox>(window.FindName("NodeMatches")), label);
            Assert.True(inspect.Task.IsCompleted);
            inspect.Task.GetAwaiter().GetResult();
            var boundary = Assert.Single(graph.Nodes.Except(previous));
            Assert.Equal(input ? GraphPorts.Input : GraphPorts.Output, boundary.Definition.Id);
            Assert.Equal(PortType.String, (input ? boundary.Output : boundary.Input).Type);
            Assert.Equal(PortType.String, boundary.CaptureNode().Port?.Type);
        }
        finally { CloseDiscardingEdits(window); }
    });

    [Fact]
    public void PaletteFoldersAssignEachNodeAndBuiltInTemplateExactlyOnce()
    {
        var expected = NodeRegistry.All.Where(node => !node.Id.StartsWith("for-each-", StringComparison.Ordinal) &&
                !node.Id.StartsWith("for-loop-", StringComparison.Ordinal))
            .Concat(NodePaletteCatalog.LoopEntries).Select(node => node.Id)
            .Concat([SubnetTemplate.MovePaletteId, SubnetTemplate.HasFilesPaletteId, SubnetTemplate.FindDuplicatesPaletteId,
                SubnetTemplate.GoRecursivePaletteId, SubnetTemplate.CopyMissingFilesPaletteId, SubnetTemplate.PrepareHandoffPaletteId,
                SubnetTemplate.SelectFileGroupPaletteId,
                "template:split-by-attribute-presence", "template:is-blank", "template:all-true", "template:append-text",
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
    [InlineData("Copy Missing Files", "copy-missing-files", "compare-folders")]
    [InlineData("Prepare Handoff", "prepare-handoff", "zip")]
    [InlineData("Select File Group", "select-file-group", "select-files")]
    public Task HandoffRecipesInsertAsEditableSubnets(string label, string template, string primitive) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.OpenNodePalette(new Point(80, 100));
            Assert.IsType<TextBox>(window.FindName("NodeSearch")).Text = label;
            ClickPaletteRow(Assert.IsType<ListBox>(window.FindName("NodeMatches")), label);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var subnet = Assert.Single(graph.Nodes);
            Assert.Equal(template, subnet.TemplateId);
            Assert.Contains(Assert.IsType<WorkflowGraph>(subnet.Network).Nodes, node => node.Definition.Id == primitive);
        }
        finally { window.Close(); }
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
    public Task WriteTextFileBrowseKeepsLiteralPathAcrossSaveAndLoad() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-writer-picker-");
        var project = Path.Combine(folder.FullName, "writer.ndir");
        var literal = Path.Combine(folder.FullName, "report{##}.txt");
        var authored = Path.Combine(folder.FullName, "authored{##}.txt");
        var window = new MainWindow(new WatchFolderPlaceholderPreferences("sample.txt"),
            showDestinationFileDialog: dialog => { dialog.FileName = literal; return true; });
        try
        {
            ProjectFile.Save(project, new WorkflowGraph(), new(AutomaticPreview: false), folder.FullName);
            window.OpenProject(project);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var writer = graph.Add("write-text-file");
            graph.Add("write-text-file").Value = authored;
            var card = new ContentPresenter { Content = writer, ContentTemplate = Assert.IsType<DataTemplate>(window.FindResource("GraphNode")) };
            _ = FindParameterField(card, "DESTINATION PATH");
            var browse = Assert.Single(VisualDescendants(card).OfType<Button>(), button =>
                button.Visibility == Visibility.Visible && Equals(button.Content, "Browse…"));
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ClickAction(window, "Save");

            var loaded = NodeDir.Core.ProjectFile.Load(project);
            var preview = WorkflowRunner.Preview(loaded.Graph, folder.FullName, folder.FullName);
            Assert.Equal(literal, Assert.Single(preview[0].Files));
            var run = WorkflowRunner.Run(loaded.Graph, folder.FullName, folder.FullName);
            Assert.Equal(literal, Assert.Single(run[0].Files));
            Assert.Equal(Path.Combine(folder.FullName, "authored00.txt"), Assert.Single(run[1].Files));
            Assert.True(File.Exists(literal));
            Assert.False(File.Exists(Path.Combine(folder.FullName, "report00.txt")));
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

    [Fact]
    public Task RunRefusedByDebugInAnotherTabAppendsToTheExistingTerminal() => RunOnSta(() =>
    {
        using var fixture = new AdministratorRunFixture();
        var window = new MainWindow(new(), runElevation: new(false, () => throw new NotSupportedException(),
            _ => throw new NotSupportedException()));
        try
        {
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var otherTab = Assert.Single(tabs.Items);
            window.OpenProject(fixture.Path);
            var runTab = tabs.SelectedItem;
            AdministratorRunFixture.Run(window);
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run finished."));
            var report = fixture.Terminal(window);

            tabs.SelectedItem = otherTab;
            ClickDebugMode(window);
            tabs.SelectedItem = runTab;
            AdministratorRunFixture.Run(window);

            const string refusal = "Disable Debug Mode in the other project before running this one.";
            Assert.Equal(report + refusal + Environment.NewLine, fixture.Terminal(window));
            Assert.Contains(refusal, Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
        }
        finally { window.Close(); }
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
            WithAmbientKeyDown(0xA2 /* VK_LCONTROL */, () =>
            {
                Assert.True(Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
                WithUnmodifiedInput(() => editor.RaiseEvent(delete));
            });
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

            if (!changeSettingsDuringConsent)
            {
                var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
                PumpUntil(window.Dispatcher, () => TerminalText(terminal).Contains("Run finished."));
                var report = TerminalText(terminal);
                Decide(allow: false, previousRun: true);
                Assert.Equal(report + "Run canceled: Open With was not approved." + Environment.NewLine, TerminalText(terminal));
                Assert.Equal("Run", label.Text);
                Assert.Single(launches);
            }

            void Decide(bool allow, bool previousRun = false)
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
                        Assert.Equal(previousRun, File.Exists(copied));
                        Assert.Equal(previousRun ? 1 : 0, launches.Count);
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
        File.WriteAllText(Path.Combine(input.FullName, "first.txt"), "initial");
        var gate = Path.Combine(folder, "release");
        var application = Path.Combine(new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName, "dotnet.exe");
        var toolFixture = typeof(NodeDir.RunToolFixture.Program).Assembly.Location;
        var runtime = Path.ChangeExtension(typeof(EditorTests).Assembly.Location, ".runtimeconfig.json");
        var pid = Path.Combine(folder, "child.pid");
        var graph = new WorkflowGraph();
        var watcher = graph.Add("watch-folder");
        watcher.Value = input.FullName;
        watcher.Fields.Single(field => field.Definition.Id == "new-files-only").Value = "true";
        watcher.Fields.Single(field => field.Definition.Id == "process-existing-files").Value = "true";
        var tool = graph.Add("run-tool");
        tool.Fields.Single(field => field.Definition.Id == "expression").Value =
            $"\"{application}\" exec --runtimeconfig \"{runtime}\" \"{toolFixture}\" \"{gate}\" \"{pid}\" {{FilesIn}}";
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
            const string header = "Run Tool (node 2): output\r\n";
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("starting progress"));
            var opening = "Watching.\r\n" + header;
            Assert.Equal(opening + "starting progress", fixture.Terminal(window));
            foreach (var suffix in new[] { ".redraw", ".line", "" }) File.WriteAllText(gate + suffix, "release");
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains(NodeDir.RunToolFixture.Program.StderrEnd));
            File.WriteAllText(gate + ".finish", "release");
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run finished with errors."));
            var completed = fixture.Terminal(window);
            Assert.StartsWith(opening + NodeDir.RunToolFixture.Program.RenderedProgress, completed);
            Assert.Contains(NodeDir.RunToolFixture.Program.StderrEnd + "\r\nRun Tool (node 2):", completed);

            var terminal = Assert.IsType<RichTextBox>(window.FindName("TerminalOutput"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var watchIndex = tabs.SelectedIndex;
            ClickAction(window, "New");
            Assert.Empty(TerminalText(terminal));
            File.Delete(gate + ".redraw"); // Hold the next invocation after its first partial line.
            File.WriteAllText(Path.Combine(input.FullName, "second.txt"), "arrival");
            tabs.SelectedIndex = watchIndex;
            var red = BrushAt(terminal, "red");
            Assert.True(red.R > red.G);
            Assert.Equal(Assert.IsType<SolidColorBrush>(window.FindResource("Muted")).Color,
                BrushAt(terminal, NodeDir.RunToolFixture.Program.StderrEnd));
            var arrival = completed + header + "starting progress";
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).EndsWith("starting progress"));
            Assert.Equal(arrival, fixture.Terminal(window));
            AdministratorRunFixture.Run(window);
            PumpUntil(window.Dispatcher, () => fixture.Terminal(window).Contains("Run stopped."));
            Assert.Equal(arrival + "\r\nRun stopped.\r\n", fixture.Terminal(window));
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
            var point = new Point(90, 100);
            EnsureCanvasMouseSource(editor, point);
            Assert.Same(PresentationSource.FromVisual(editor), Mouse.PrimaryDevice.ActiveSource);
            WithAmbientKeyDown(0x02 /* VK_RBUTTON */, () => OpenPalette(window, point));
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

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(320, 420));
        element.Arrange(new Rect(0, 0, 320, 420));
    }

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


    [Theory]
    [InlineData(true, "Kill")]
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
    public Task UndoAfterKillDiscardsAnUndeliveredWatchBatch() => RunOnSta(() =>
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
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            ClickAction(window, "Undo");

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
            var previewWindow = Task.Delay(TimeSpan.FromMilliseconds(750));
            PumpUntil(window.Dispatcher, () => previewWindow.IsCompleted);
            Assert.Empty(list.Items);
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(true, true, false, false)]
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
}
