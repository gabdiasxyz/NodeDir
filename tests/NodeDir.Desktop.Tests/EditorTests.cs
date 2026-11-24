using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nodify;

using NodeDir.Core;

namespace NodeDir.Desktop.Tests;

public sealed class EditorTests
{
    [Fact]
    public Task WindowBindsNodifyCommandsToTheWorkflowGraph() => RunOnSta(VerifyEditor);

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
            graph.Nodes[0].Value = folder.FullName;
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var run = Assert.IsType<MenuItem>(window.FindName("RunButton"));
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            run.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(window.Dispatcher, () => list.Items.Count > 0);
            Assert.Equal(new[] { folder.Name + "/", "└─ photo.jpg" }, list.Items.Cast<string>());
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
    public Task ProjectTabsKeepSeparateGraphsAndAllowCutCopyPasteBetweenThem() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var initial = Assert.IsType<WorkflowGraph>(window.DataContext);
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
            Assert.Equal(NodeKind.Scan, Assert.Single(second.Nodes).Definition.Kind);
            PumpUntil(window.Dispatcher, () => editor.Items.Count == 1);
            editor.SelectedItem = second.Nodes[0];
            Click("Cut");
            Assert.Empty(second.Nodes);
            tabs.SelectedIndex = 0;
            Assert.Same(initial, window.DataContext);
            Assert.Equal(4, initial.Nodes.Count);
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
            PumpUntil(window.Dispatcher, () => list.Items.Contains("└─ picture.jpg"));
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
            Assert.Equal(NodeKind.Variable, definition.Kind);
            var button = Assert.IsType<Button>(matches.ItemTemplate.LoadContent());
            button.DataContext = definition;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new Point(80, 100), graph.Nodes.Last().Location);
            Assert.Equal(NodeKind.Variable, graph.Nodes.Last().Definition.Kind);
        }
        finally { window.Close(); }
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
            var scan = graph.Nodes[1];
            var variable = graph.Add(NodeKind.Variable);
            var template = Assert.IsType<DataTemplate>(window.FindResource("GraphNode"));
            var presenter = new ContentPresenter { Content = scan, ContentTemplate = template };
            presenter.ApplyTemplate();
            var field = Assert.IsType<TextBox>(template.FindName("ValueField", presenter));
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
    public Task PreviewDividerResizesThePanelAndRowsPreserveTreeText() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var list = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var row = new ContentPresenter { Content = "│  └─ lake.jpg", ContentTemplate = list.ItemTemplate };
            row.ApplyTemplate();
            var text = Assert.IsType<TextBlock>(VisualTreeHelper.GetChild(row, 0));
            Assert.Equal("│  └─ lake.jpg", text.Text);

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
    public Task WiresAndPortsUseTheSameColorForTheirDataType() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var variable = graph.Add(NodeKind.Variable);
            var source = graph.Add(NodeKind.GoTo);
            var scan = graph.Add(NodeKind.Scan);
            var range = graph.Add(NodeKind.GroupRange);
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
                (PortType.Integer, range.ValuePort, Color.FromRgb(239, 110, 110)),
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

    private static void VerifyEditor()
    {
        var window = new MainWindow();
        try
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var editor = Assert.IsType<NodifyEditor>(window.FindName("Editor"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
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
            editor.DisconnectConnectorCommand!.Execute(range.Input);
            Assert.DoesNotContain(graph.Links, link => link.To == range.Input);
        }
        finally
        {
            window.Close();
        }
    }
}
