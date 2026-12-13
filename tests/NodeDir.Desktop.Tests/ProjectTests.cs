using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class ProjectTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task VisualSchemeSaveDoesNotOverwriteNewerOperationalPreferencesOrApplyThemLocally(bool fileExists) => RunOnSta(() =>
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-scheme-merge-");
        var path = Path.Combine(directory.FullName, "preferences.json");
        var initial = new WatchFolderPlaceholderPreferences("initial.txt", 512, 9, 350);
        var latest = new WatchFolderPlaceholderPreferences("newer.txt", 640, 12, 900);
        var window = CreatePreferencesWindow(directory, initial);
        try
        {
            window.Show();
            UsePreferencesDialog<VisualSchemeForm>(window, "VisualScheme", (dialog, form) =>
            {
                if (fileExists)
                    latest.Save(path);
                form.BaseSize.Text = "16";
                dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            var saved = WatchFolderPlaceholderPreferences.Load(path);
            Assert.Equal(VisualScheme.Dark with { FontSize = 16 }, saved.VisualScheme);
            Assert.Equal(fileExists ? latest : initial, saved with { VisualScheme = null });
            Assert.Equal(16, window.FontSize);
            AssertPreferenceIntervals(window, 9, 350);
            UsePreferencesDialog<PreferencesForm>(window, "Preferences", (_, form) =>
            {
                Assert.Equal("initial.txt", form.PlaceholderFiles.Text);
                Assert.Equal("512", form.DebugCache.Text);
                Assert.Equal("9", form.AutosaveDelay.Text);
                Assert.Equal("350", form.AutoPreviewDelay.Text);
            });
        }
        finally { window.Close(); directory.Delete(recursive: true); }
    });

    [Fact]
    public Task OperationalPreferencesSaveKeepsNewerSchemeAndUneditedFieldsOnDiskOnly() => RunOnSta(() =>
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-operational-merge-");
        var path = Path.Combine(directory.FullName, "preferences.json");
        var initial = new WatchFolderPlaceholderPreferences("initial.txt", 512, 9, 350);
        var latest = new WatchFolderPlaceholderPreferences("newer.txt", 640, 12, 900, VisualScheme.Dark with { FontSize = 16 });
        var window = CreatePreferencesWindow(directory, initial);
        try
        {
            window.Show();
            UsePreferencesDialog<PreferencesForm>(window, "Preferences", (dialog, form) =>
            {
                latest.Save(path);
                form.AutosaveDelay.Text = "20";
                dialog.PrimaryAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            Assert.Equal(latest with { AutosaveDelaySeconds = 20 }, WatchFolderPlaceholderPreferences.Load(path));
            Assert.Equal(13, window.FontSize);
            AssertPreferenceIntervals(window, 20, 350);
            UsePreferencesDialog<VisualSchemeForm>(window, "VisualScheme", (_, form) => Assert.Equal("13", form.BaseSize.Text));
            UsePreferencesDialog<PreferencesForm>(window, "Preferences", (_, form) =>
            {
                Assert.Equal("initial.txt", form.PlaceholderFiles.Text);
                Assert.Equal("512", form.DebugCache.Text);
                Assert.Equal("20", form.AutosaveDelay.Text);
                Assert.Equal("350", form.AutoPreviewDelay.Text);
            });
        }
        finally { window.Close(); directory.Delete(recursive: true); }
    });

    private static MainWindow CreatePreferencesWindow(DirectoryInfo directory, WatchFolderPlaceholderPreferences initial) =>
        new(initial, shortcutPath: Path.Combine(directory.FullName, "hotkeys.json"),
            preferencesPath: Path.Combine(directory.FullName, "preferences.json"), startupArguments: [])
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };

    private static void AssertPreferenceIntervals(MainWindow window, int autosaveSeconds, int previewMilliseconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(autosaveSeconds), Interval("_autosave"));
        Assert.Equal(TimeSpan.FromMilliseconds(previewMilliseconds), Interval("_refresh"));

        TimeSpan Interval(string field) => Assert.IsType<DispatcherTimer>(typeof(MainWindow).GetField(field,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window)).Interval;
    }

    private static void UsePreferencesDialog<TForm>(MainWindow window, string action, Action<SettingsDialog, TForm> edit)
        where TForm : FrameworkElement
    {
        var inspect = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = Assert.Single(window.OwnedWindows.OfType<SettingsDialog>(), item => item.IsVisible);
            try { edit(dialog, Assert.IsType<TForm>(Assert.IsType<ContentPresenter>(dialog.FindName("Body")).Content)); }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        ClickMenu(window, action);
        Assert.True(inspect.Task.IsCompleted);
        inspect.Task.GetAwaiter().GetResult();
    }

    [Fact]
    public void RoundTripRestoresGraphAndPreferencesWithPortablePaths()
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-project-");
        try
        {
            var file = Path.Combine(directory.FullName, "Test.ndir");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo, new Point(12, 34));
            source.Value = Path.Combine(directory.FullName, "photos", "trip");
            var range = graph.Add(NodeKind.SelectRange);
            range.End = "9";
            Assert.True(graph.Connect(source.Output, range.Input));
            ProjectFile.Save(file, graph, new(true, false));
            Assert.Contains("photos/trip", File.ReadAllText(file));
            using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)))
            {
                var root = document.RootElement;
                Assert.Equal(4, root.GetProperty("version").GetInt32());
                var saved = root.GetProperty("graph");
                var nodes = saved.GetProperty("nodes");
                Assert.Equal("goto", nodes[0].GetProperty("kind").GetString());
                Assert.Equal("select-range", nodes[1].GetProperty("kind").GetString());
                Assert.Equal("9", nodes[1].GetProperty("parameters").GetProperty("end").GetString());
                Assert.Equal("files", saved.GetProperty("links")[0].GetProperty("source").GetString());
                Assert.Equal("files", saved.GetProperty("links")[0].GetProperty("target").GetString());
            }
            Assert.DoesNotContain(directory.FullName.Replace("\\", "\\\\"), File.ReadAllText(file));

            var restored = ProjectFile.Load(file);
            Assert.Equal(new ProjectOptions(true, false), restored.Options);
            Assert.Equal(source.Value, restored.Graph.Nodes[0].Value);
            Assert.Equal(source.Location, restored.Graph.Nodes[0].Location);
            Assert.Equal("9", restored.Graph.Nodes[1].End);
            Assert.Single(restored.Graph.Links);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public Task CopyingAndDeletingALoopBoundaryKeepsTheWholeScopeAtomic() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add(NodeKind.GoTo);
            var start = graph.AddLoop("for-each-file", new Point(240, 0));
            var end = graph.Nodes.Last();
            var body = graph.Add(NodeKind.FilterByExtension);
            Assert.True(graph.Connect(source.Output, start.Input));
            Assert.True(graph.Connect(start.Output, body.Input));
            Assert.True(graph.Connect(body.Output, end.Input));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(start);
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            Assert.Equal(9, graph.Nodes.Count);
            var saved = graph.CaptureData();
            saved.Validate();
            Assert.Equal(2, saved.Nodes.Where(node => node.LoopId.HasValue).Select(node => node.LoopId).Distinct().Count());
            var duplicate = graph.Nodes[5];
            Assert.True(duplicate.Input.IsEditable);
            editor.SelectedItems.Clear();
            editor.SelectedItems.Add(duplicate);
            editor.Focus();
            var delete = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor)!, 0, Key.Delete)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            editor.RaiseEvent(delete);
            Assert.True(delete.Handled);
            Assert.Equal(5, graph.Nodes.Count);
            Assert.Contains(source, graph.Nodes);
            Assert.Contains(body, graph.Nodes);
            graph.CaptureData().Validate();
            ClickMenu(window, "Undo");
            var restored = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Equal(9, restored.Nodes.Count);
            Assert.Equal(saved.Links, restored.CaptureData().Links);
        }
        finally
        {
            var undo = Assert.IsType<MenuItem>(window.FindName("UndoMenu"));
            while (undo.IsEnabled)
                ClickMenu(window, "Undo");
            window.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClipboardPreservesCountedLoopWiresWithoutCopyingTheExternalSupplier(bool cut) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var source = graph.Add(NodeKind.Variable);
            source.VariableType = PortType.Number;
            source.Value = "77";
            var start = graph.AddLoop(NodePaletteCatalog.ForLoop, new Point(240, 0));
            start.Value = "fallback";
            var end = graph.Nodes.Last();
            var add = graph.Add("add", new Point(480, 140));
            Assert.True(graph.Connect(source.Output, start.ValuePort));
            Assert.True(graph.Connect(start.Output, add.ValuePort));
            Assert.True(graph.Connect(add.Output, end.Input));

            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(end);
            if (cut)
                typeof(MainWindow).GetMethod("CopyNodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(window, [true]);
            else
                ClickMenu(window, "Copy");
            Assert.Equal(cut ? 1 : 5, graph.Nodes.Count);
            Assert.Contains(source, graph.Nodes);
            ClickMenu(window, "Paste");

            Assert.Equal(cut ? 6 : 10, graph.Nodes.Count);
            var pasted = graph.Nodes.TakeLast(5).ToArray();
            var pasteStart = pasted.Single(node => node.Definition.Id == "for-loop-in");
            var pasteEnd = pasted.Single(node => node.Definition.Id == "for-loop-out");
            var pasteAdd = pasted.Single(node => node.Definition.Id == "add");
            var anchor = pasted.Single(node => node.Definition.Id == "variable");
            Assert.NotEqual(start.LoopId, pasteStart.LoopId);
            Assert.Equal("fallback", pasteStart.Value);
            Assert.Equal(PortType.Number, anchor.VariableType);
            Assert.Equal("", anchor.Value);
            Assert.Contains(graph.Links, wire => wire.From == anchor.Output && wire.To == pasteStart.ValuePort);
            Assert.Contains(graph.Links, wire => wire.From == pasteStart.Output && wire.To == pasteAdd.ValuePort);
            Assert.Contains(graph.Links, wire => wire.From == pasteAdd.Output && wire.To == pasteEnd.Input);
            graph.CaptureData().Validate();
            Assert.NotNull(graph.Capture(Environment.CurrentDirectory)()[pasteEnd].Error);
            Assert.True(graph.Connect(source.Output, pasteStart.ValuePort));
            Assert.Equal("77", graph.Capture(Environment.CurrentDirectory)()[pasteEnd].Scalar);
        }
        finally
        {
            while (Assert.IsType<MenuItem>(window.FindName("UndoMenu")).IsEnabled)
                ClickMenu(window, "Undo");
            window.Close();
        }
    });

    [Fact]
    public Task CrossProjectPasteRejectsComputedFoldersWithoutInsertingNodes() => RunOnSta(VerifyCrossProjectPaste);

    [Fact]
    public void RepeatedRootPromotionOfTheSameFieldKindCanBeSaved()
    {
        var fixture = Directory.CreateTempSubdirectory("promoted-ids-");
        try
        {
            var graph = new WorkflowGraph();
            var first = graph.Add("copy");
            var second = graph.Add("copy");
            graph.PromoteRoot(first.Fields.Single(field => field.Definition.Id == "value"), "Primary Destination");
            graph.PromoteRoot(second.Fields.Single(field => field.Definition.Id == "value"), "Backup Destination");
            var path = Path.Combine(fixture.FullName, "destinations.ndir");
            ProjectFile.Save(path, graph, new());
            var restored = ProjectFile.Load(path).Graph;
            Assert.Equal(2, restored.Nodes.Where(node => node.Boundary != null).Select(node => node.Boundary!.Id).Distinct().Count());
            Assert.Equal(2, restored.Links.Count);
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public Task PastingRootInputsKeepsTheProjectSavableAndUndoable() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("paste-input-");
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            graph.AddBoundary(GraphPorts.Input, "Source Folder", PortType.String, default);
            graph.AddBoundary(GraphPorts.Input, "Source Folder 2", PortType.String, default);
            var path = Path.Combine(fixture.FullName, "inputs.ndir");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            var current = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(current.Nodes[0]);
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            ProjectFile.Save(path, current, new(AutomaticPreview: false));
            Assert.Equal("Source Folder 3", ProjectFile.Load(path).Graph.Nodes[2].Boundary!.Label);
            ClickMenu(window, "Undo");
            Assert.Equal(2, Assert.IsType<WorkflowGraph>(window.DataContext).Nodes.Count);
            ClickMenu(window, "Redo");
            Assert.Equal("Source Folder 3", Assert.IsType<WorkflowGraph>(window.DataContext).Nodes[2].Boundary!.Label);
        }
        finally
        {
            foreach (var tab in Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items.Cast<object>())
                tab.GetType().GetMethod("MarkSaved")!.Invoke(tab, ["fixture"]);
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData("Save")]
    [InlineData("SaveAs")]
    [InlineData("Autosave")]
    public Task ResavingAnOpenedSubnetExportKeepsItsCliInterface(string command) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("resave-subnet-export-");
        var path = Path.Combine(fixture.FullName, "export.ndir");
        var copy = Path.Combine(fixture.CreateSubdirectory("moved").FullName, "copy.ndir");
        var window = CreateProjectTestWindow(fixture, copy);
        try
        {
            var (_, subnet) = CreateGreetingSubnet();
            MainWindow.ExportSubnet(path, subnet, fixture.FullName);
            Assert.True(ReadExportMarker(path));
            EnableFixtureAutosave(path);
            var original = File.ReadAllText(path);
            window.OpenProject(path);
            EnterProjectSubnet(window, Assert.Single(CurrentCanvas(window).Nodes));
            EditRightOperand("!");
            ClickMenu(window, "Undo");
            ClickMenu(window, "Redo");
            if (command == "Autosave")
            {
                // Undo/Redo intentionally suppresses autosave until another edit is made.
                EditRightOperand("?");
                InvokeProjectAction(window, "AutosaveDue");
            }
            else
                ClickMenu(window, command);

            var saved = command == "SaveAs" ? copy : path;
            if (command == "SaveAs")
                Assert.Equal(original, File.ReadAllText(path));
            Assert.Equal(command == "Autosave" ? "?" : "!", Assert.Single(ProjectFile.Load(saved).Graph.Nodes)
                .Network!.Nodes.Single(node => node.Definition.Id == "concat").Fields.Single(field => field.Definition.Id == "right").Value);
            Assert.True(ReadExportMarker(saved));

            void EditRightOperand(string value)
            {
                CurrentCanvas(window).Nodes.Single(node => node.Definition.Id == "concat").Fields
                    .Single(field => field.Definition.Id == "right").Value = value;
                InvokeProjectAction(window, "GraphEdited"); // SourceUpdated when the bound field is edited.
            }
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task OversizedProjectSaveReportsTheLimitAndKeepsUnsavedChanges() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("oversized-project-save-");
        var path = Path.Combine(fixture.FullName, "Large.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("variable");
            ProjectFile.Save(path, graph, new(Autosave: true, AutomaticPreview: false));
            var original = File.ReadAllBytes(path);
            window.OpenProject(path);
            var tab = Assert.IsType<ListBox>(window.FindName("ProjectTabs")).SelectedItem;
            var field = Assert.Single(CurrentCanvas(window).Nodes).Fields.Single(field => field.Definition.Id == "value");
            var largeLiteral = new string('x', 16 * 1024 * 1024);
            field.Value = largeLiteral;
            InvokeProjectAction(window, "GraphEdited");

            ClickMenu(window, "Save");
            Assert.Contains("may not exceed", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            InvokeProjectAction(window, "AutosaveDue");
            var preview = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            Assert.Contains("Autosave failed", preview.Text);
            Assert.Contains("may not exceed", preview.Text);
            Assert.True(Assert.IsType<bool>(tab.GetType().GetProperty("Dirty")!.GetValue(tab)));
            Assert.Same(largeLiteral, field.Value);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task LargeLegacyProjectCanBeOpenedReloadedAndReducedInPlace() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("legacy-project-recovery-");
        var path = Path.Combine(fixture.FullName, "Legacy.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("variable").Fields.Single(field => field.Definition.Id == "value").Value = "fixture-marker";
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            var template = File.ReadAllText(path).Insert(1, "\"alias\":\"legacy\",");
            var large = new string('x', 16 * 1024 * 1024);
            File.WriteAllText(path, template.Replace("fixture-marker", large));
            window.OpenProject(path);
            Assert.Equal(large, ValueField().Value);

            var external = large + "y";
            File.WriteAllText(path, template.Replace("fixture-marker", external));
            var original = File.ReadAllBytes(path);
            ClickMenu(window, "Reload");
            Assert.Equal(external, ValueField().Value);

            Edit(large);
            ClickMenu(window, "Save");
            Assert.Contains("may not exceed", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            var tab = Assert.IsType<ListBox>(window.FindName("ProjectTabs")).SelectedItem;
            var dirty = tab.GetType().GetProperty("Dirty")!;
            Assert.Equal(true, dirty.GetValue(tab));
            Assert.Equal(original, File.ReadAllBytes(path));

            Edit("recovered");
            ClickMenu(window, "Save");
            Assert.Equal(false, dirty.GetValue(tab));
            Assert.InRange(new FileInfo(path).Length, 1, 16 * 1024 * 1024);
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.Equal("legacy", saved.RootElement.GetProperty("alias").GetString());
            Assert.Equal("recovered", Assert.Single(ProjectFile.Load(path).Graph.Nodes)
                .Fields.Single(field => field.Definition.Id == "value").Value);

            NodeField ValueField() => Assert.Single(CurrentCanvas(window).Nodes).Fields.Single(field => field.Definition.Id == "value");
            void Edit(string value)
            {
                ValueField().Value = value;
                InvokeProjectAction(window, "GraphEdited");
            }
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task AutosaveDoesNotReplaceAnExportAfterItsStandaloneInterfaceIsRemoved() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("invalidated-subnet-export-");
        var path = Path.Combine(fixture.FullName, "export.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var (_, subnet) = CreateGreetingSubnet();
            MainWindow.ExportSubnet(path, subnet, fixture.FullName);
            EnableFixtureAutosave(path);
            var original = File.ReadAllText(path);
            window.OpenProject(path);
            ProjectEditor(window).SelectedItems!.Add(Assert.Single(CurrentCanvas(window).Nodes));
            InvokeProjectAction(window, "ExecuteAction", "Delete"); // Same action as the Delete shortcut.
            Assert.Empty(CurrentCanvas(window).Nodes);
            InvokeProjectAction(window, "AutosaveDue");
            Assert.Equal(original, File.ReadAllText(path));
            var tab = Assert.IsType<ListBox>(window.FindName("ProjectTabs")).SelectedItem;
            Assert.Contains("A subnet export must contain a single standalone subnet.",
                Assert.IsType<string>(tab.GetType().GetProperty("SaveError")!.GetValue(tab)));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UndoClearsAutosaveFailureOnlyWhenTheProjectIsClean(bool unsavedOptions) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("undo-autosave-");
        var path = Path.Combine(fixture.FullName, "Original.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("variable");
            ProjectFile.Save(path, graph, new(Autosave: true, AutomaticPreview: false));
            var original = File.ReadAllBytes(path);
            window.OpenProject(path);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var tab = tabs.SelectedItem;
            var title = tab.GetType().GetProperty("Title")!;
            var preview = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var timer = Assert.IsType<DispatcherTimer>(typeof(MainWindow).GetField("_autosave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window));
            timer.Interval = TimeSpan.FromMilliseconds(25);

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Edit("first");
                Edit("second");
                Assert.True(timer.IsEnabled);
                PumpUntil(() => !timer.IsEnabled, TimeSpan.FromSeconds(3));
            }
            Assert.Contains("Autosave failed", preview.Text);
            ClickMenu(window, "Undo");
            Assert.Equal("first", ValueField().Value);
            Assert.Equal("Original *", title.GetValue(tab));
            Assert.Contains("Autosave failed", preview.Text);

            var autoPreview = Assert.IsType<ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            if (unsavedOptions)
                SetAutoPreview(true);
            ClickMenu(window, "Undo");
            if (unsavedOptions)
            {
                Assert.Equal("Original *", title.GetValue(tab));
                Assert.Contains("Autosave failed", preview.Text);
                SetAutoPreview(false);
            }
            Assert.Equal("Original", title.GetValue(tab));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.DoesNotContain("Autosave failed", preview.Text);
            ClickMenu(window, "New");
            tabs.SelectedItem = tab;
            Assert.DoesNotContain("Autosave failed", preview.Text);

            ClickMenu(window, "Redo");
            Assert.Equal("Original *", title.GetValue(tab));
            Assert.DoesNotContain("Autosave failed", preview.Text);
            ClickMenu(window, "Save");
            Assert.Equal("Original", title.GetValue(tab));
            Assert.Equal("first", Assert.Single(ProjectFile.Load(path).Graph.Nodes).Fields.Single(field => field.Definition.Id == "value").Value);

            void SetAutoPreview(bool enabled)
            {
                autoPreview.IsChecked = enabled;
                autoPreview.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, autoPreview));
            }

            NodeField ValueField() => Assert.Single(CurrentCanvas(window).Nodes).Fields.Single(field => field.Definition.Id == "value");
            void Edit(string value)
            {
                ValueField().Value = value;
                InvokeProjectAction(window, "GraphEdited");
            }
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task SavingANewProjectWithASoleWrapperDoesNotMakeItAnExport() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("ordinary-wrapper-");
        var export = Path.Combine(fixture.FullName, "export.ndir");
        var ordinary = Path.Combine(fixture.FullName, "ordinary.ndir");
        var window = CreateProjectTestWindow(fixture, ordinary);
        try
        {
            var (_, subnet) = CreateGreetingSubnet();
            MainWindow.ExportSubnet(export, subnet, fixture.FullName);
            window.OpenProject(export);
            ClickMenu(window, "New");
            var root = CurrentCanvas(window);
            var concat = root.Add("concat");
            ProjectEditor(window).SelectedItems!.Add(concat);
            ClickMenu(window, "Collapse");
            var wrapper = Assert.Single(root.Nodes);
            Assert.Equal(GraphPorts.Subnet, wrapper.Definition.Id);
            root.Promote(wrapper, Assert.Single(wrapper.Network!.Nodes).InputPort("value")!, "Greeting");
            ClickMenu(window, "Save");

            Assert.False(ReadExportMarker(ordinary));
            Assert.True(ReadExportMarker(export));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    private static (WorkflowGraph Root, NodeCard Subnet) CreateGreetingSubnet()
    {
        var root = new WorkflowGraph();
        var subnet = root.Collapse([root.Add("concat")]);
        var child = subnet.Network!;
        var concat = Assert.Single(child.Nodes);
        concat.Fields.Single(field => field.Definition.Id == "value").Value = "Hello";
        root.Promote(subnet, concat.InputPort("value")!, "Greeting");
        var output = child.AddBoundary(GraphPorts.Output, "Message", PortType.String, default);
        Assert.True(child.Connect(concat.Output, output.Input));
        root.RefreshSubnet(subnet);
        return (root, subnet);
    }

    private static MainWindow CreateProjectTestWindow(DirectoryInfo fixture, string? savePath = null) =>
        new(new(), startupArguments: [], shortcutPath: Path.Combine(fixture.FullName, "hotkeys.json"),
            runElevation: new RunElevation(false, () => throw new InvalidOperationException(), _ => throw new InvalidOperationException()),
            showDestinationFileDialog: dialog => { dialog.FileName = savePath ?? throw new InvalidOperationException(); return true; });

    private static void CloseProjectTestWindow(MainWindow window)
    {
        foreach (var tab in Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items.Cast<object>())
            tab.GetType().GetMethod("MarkSaved")!.Invoke(tab, ["fixture"]);
        window.Close();
    }

    private static WorkflowGraph CurrentCanvas(MainWindow window) => Assert.IsType<WorkflowGraph>(window.DataContext);
    private static NodifyEditor ProjectEditor(MainWindow window) => Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
    private static object? InvokeProjectAction(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(window, args);
    private static void EnterProjectSubnet(MainWindow window, NodeCard subnet) =>
        Assert.True(Assert.IsType<bool>(InvokeProjectAction(window, "EnterSubnet", subnet)));

    private static bool ReadExportMarker(string path)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("subnetExport").GetBoolean();
    }

    private static void EnableFixtureAutosave(string path)
    {
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        document["options"]!["autosave"] = true;
        document["options"]!["automaticPreview"] = false;
        File.WriteAllText(path, document.ToJsonString());
    }

    [Fact]
    public Task PastingAPromotedInputRenamesItsParentFieldWithoutRewiringEitherConsumer() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("paste-promoted-input-");
        var path = Path.Combine(fixture.FullName, "project.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var (root, subnet) = CreateGreetingSubnet();
            var originalId = Assert.Single(subnet.Fields).Definition.Id;
            var supplier = root.Add("variable");
            supplier.Value = "Live";
            Assert.True(root.Connect(supplier.Output, subnet.InputPort(originalId)!));
            ProjectFile.Save(path, root, new(AutomaticPreview: false));
            window.OpenProject(path);
            EnterProjectSubnet(window, CurrentCanvas(window).Nodes[0]);
            var child = CurrentCanvas(window);
            var selected = ProjectEditor(window).SelectedItems!;
            selected.Add(child.Nodes.Single(node => node.Definition.Id == GraphPorts.Input));
            selected.Add(child.Nodes.Single(node => node.Definition.Id == "concat"));
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");

            var pastedId = CheckLiveInterface(pasted: true).Last();
            Assert.NotEqual(originalId, pastedId);
            ClickMenu(window, "Undo");
            Assert.Equal([originalId], CheckLiveInterface(pasted: false));
            ClickMenu(window, "Redo");
            Assert.Equal([originalId, pastedId], CheckLiveInterface(pasted: true));
            ClickMenu(window, "Save");
            ClickMenu(window, "Close");
            window.OpenProject(path);
            Assert.Equal([originalId, pastedId], CheckInterface(CurrentCanvas(window), pasted: true));

            string[] CheckLiveInterface(bool pasted)
            {
                Assert.True(Assert.IsType<bool>(InvokeProjectAction(window, "LeaveSubnet")));
                var parent = CurrentCanvas(window);
                var ids = CheckInterface(parent, pasted);
                EnterProjectSubnet(window, parent.Nodes[0]);
                return ids;
            }

            string[] CheckInterface(WorkflowGraph parent, bool pasted)
            {
                var wrapper = parent.Nodes[0];
                var network = wrapper.Network!;
                var inputs = network.Nodes.Where(node => node.Definition.Id == GraphPorts.Input).ToArray();
                var consumers = network.Nodes.Where(node => node.Definition.Id == "concat").ToArray();
                Assert.Equal(pasted ? ["Greeting", "Greeting 2"] : new[] { "Greeting" }, inputs.Select(node => node.Boundary!.Label));
                Assert.Equal(pasted ? ["GREETING", "GREETING 2"] : new[] { "GREETING" }, wrapper.Fields.Select(field => field.DisplayLabel));
                Assert.Equal(inputs.Length, consumers.Length);
                var ids = inputs.Select(node => node.Boundary!.Id).ToArray();
                Assert.Equal(ids, wrapper.Fields.Select(field => field.Definition.Id));
                Assert.Equal(originalId, ids[0]);
                var parentWire = Assert.Single(parent.Links);
                Assert.Same(parent.Nodes[1].Output, parentWire.From);
                Assert.Same(wrapper.InputPort(originalId), parentWire.To);
                for (var i = 0; i < inputs.Length; i++)
                {
                    var wire = Assert.Single(network.Links, link => link.From == inputs[i].Output);
                    Assert.Same(consumers[i].InputPort("value"), wire.To);
                    Assert.Equal("Hello", wrapper.Fields[i].Value);
                }
                return ids;
            }
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task PastingSubnetInputsKeepsExportedCliNamesUnique() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("paste-subnet-input-");
        var window = new MainWindow();
        try
        {
            var graph = new WorkflowGraph();
            var subnet = graph.Collapse([graph.Add("add")]);
            var child = subnet.Network!;
            var source = child.AddBoundary(GraphPorts.Input, "Source", PortType.String, default);
            var reserved = child.AddBoundary(GraphPorts.Input, "sOuRcE 2 (reserved)", PortType.String, default);
            var path = Path.Combine(fixture.FullName, "project.ndir");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            var current = Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes);
            Assert.True(Assert.IsType<bool>(typeof(MainWindow).GetMethod("EnterSubnet",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [current])));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(current.Network!.Nodes.Single(node => node.Boundary == source.Boundary));
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            ClickMenu(window, "Save");

            var exportedPath = Path.Combine(fixture.FullName, "export.ndir");
            MainWindow.ExportSubnet(exportedPath, current, fixture.FullName);
            var inputs = ReadInputs(exportedPath);
            Assert.Equal(new[] { source.Boundary, reserved.Boundary }, inputs.Take(2));
            // The second existing label normalizes to "source-2", so the paste must skip it.
            Assert.Equal("Source 3", inputs[2].Label);
            Assert.NotEqual(source.Boundary!.Id, inputs[2].Id);
            Assert.Equal(inputs, ReadInputs(path));

            static BoundaryPort[] ReadInputs(string file) => Assert.Single(ProjectFile.Load(file).Graph.Nodes)
                .Network!.Nodes.Where(node => node.Definition.Id == GraphPorts.Input).Select(node => node.Boundary!).ToArray();
        }
        finally
        {
            foreach (var tab in Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items.Cast<object>())
                tab.GetType().GetMethod("MarkSaved")!.Invoke(tab, ["fixture"]);
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public Task PastingAPromotedInputAtRootPreservesTheSelectedDefaultSyntaxAfterSave(bool? useLocalDefault) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-local-default-");
        var source = Path.Combine(fixture.FullName, "export.ndir");
        var target = Path.Combine(fixture.FullName, "root.ndir");
        var window = CreateProjectTestWindow(fixture, target);
        const string local = "Local literal {##} $(2+3)";
        const string parent = "Parent template {##} $(2+3)";
        var expected = useLocalDefault == true ? local : "Parent template 00 5";
        try
        {
            var (_, subnet) = CreateGreetingSubnet();
            var originalInput = subnet.Network!.Nodes.Single(node => node.Definition.Id == GraphPorts.Input);
            subnet.Fields.Single().Value = parent;
            if (useLocalDefault is { } enabled)
            {
                originalInput.Fields.Single(field => field.Definition.Id == "set-default").Value = enabled ? "true" : "false";
                originalInput.Fields.Single(field => field.Definition.Id == "default-value").Value = local;
            }
            MainWindow.ExportSubnet(source, subnet, fixture.FullName);
            var original = File.ReadAllBytes(source);
            var exported = ProjectFile.Load(source).Graph;
            Assert.Equal(expected, exported.CaptureRun(fixture.FullName, default, fixture.FullName)()[Assert.Single(exported.Nodes)].Scalar);

            window.OpenProject(source);
            EnterProjectSubnet(window, Assert.Single(CurrentCanvas(window).Nodes));
            foreach (var card in CurrentCanvas(window).Nodes.Where(card => card.Definition.Id != GraphPorts.Output))
                ProjectEditor(window).SelectedItems!.Add(card);
            ClickMenu(window, "Copy");
            ClickMenu(window, "New");
            ClickMenu(window, "Paste");
            Assert.Equal(2, CurrentCanvas(window).Nodes.Count);
            ClickMenu(window, "Save");

            var reopened = ProjectFile.Load(target).Graph;
            var input = Assert.Single(reopened.Nodes, node => node.Definition.Id == GraphPorts.Input);
            Assert.Equal("Greeting", input.Boundary!.Label);
            Assert.NotEqual(originalInput.Boundary!.Id, input.Boundary.Id);
            Assert.Null(input.Boundary.Parameter);
            Assert.Equal("true", input.Fields.Single(field => field.Definition.Id == "set-default").Value);
            Assert.Equal(useLocalDefault == true ? local : parent, input.Fields.Single(field => field.Definition.Id == "default-value").Value);
            var receiver = Assert.Single(reopened.Nodes, node => node.Definition.Id == "concat");
            Assert.Equal(expected, reopened.CaptureRun(fixture.FullName, default, fixture.FullName)()[receiver].Scalar);
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task RootPromotionPreservesTheReceivingTextGrammarAfterSave() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("root-promoted-template-");
        try
        {
            var path = Path.Combine(fixture.FullName, "project.ndir");
            var graph = new WorkflowGraph();
            var concat = graph.Add("concat");
            var field = concat.Fields.Single(field => field.Definition.Id == "value");
            field.Value = "Template {##} $(2+3)";
            graph.PromoteRoot(field);
            var input = Assert.Single(graph.Nodes, node => node.Definition.Id == GraphPorts.Input);
            input.Fields.Single(field => field.Definition.Id == "set-default").Value = "true";
            ProjectFile.Save(path, graph, new(AutomaticPreview: false), fixture.FullName);

            var reopened = ProjectFile.Load(path).Graph;
            var receiver = Assert.Single(reopened.Nodes, node => node.Definition.Id == "concat");
            Assert.Equal("Template 00 5", reopened.CaptureRun(fixture.FullName, default, fixture.FullName)()[receiver].Scalar);
        }
        finally { fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData("set-default", true)]
    [InlineData("default-value", true)]
    [InlineData("default-value", false)]
    public Task RootPasteDoesNotFlattenAPromotedInputWithAWiredDefault(string port, bool copySupplier) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-wired-default-");
        var source = Path.Combine(fixture.FullName, "export.ndir");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var (root, subnet) = CreateGreetingSubnet();
            var child = subnet.Network!;
            var input = child.Nodes.Single(node => node.Definition.Id == GraphPorts.Input);
            input.Fields.Single(field => field.Definition.Id == "set-default").Value = "true";
            input.Fields.Single(field => field.Definition.Id == "default-value").Value = "Local literal";
            var supplier = child.Add("variable");
            supplier.VariableType = port == "set-default" ? PortType.Boolean : PortType.String;
            supplier.Value = port == "set-default" ? "false" : "Wired value";
            Assert.True(child.Connect(supplier.Output, input.InputPort(port)!));
            MainWindow.ExportSubnet(source, subnet, fixture.FullName);

            window.OpenProject(source);
            EnterProjectSubnet(window, Assert.Single(CurrentCanvas(window).Nodes));
            foreach (var card in CurrentCanvas(window).Nodes.Where(card => copySupplier || card.Definition.Id != "variable"))
                ProjectEditor(window).SelectedItems!.Add(card);
            ClickMenu(window, "Copy");
            ClickMenu(window, "New");
            ClickMenu(window, "Paste");
            Assert.Empty(CurrentCanvas(window).Nodes);
            Assert.Contains("not subnet parameter metadata", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            Assert.False(Assert.IsType<MenuItem>(window.FindName("UndoMenu")).IsEnabled);
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public Task CrossProjectPasteCarriesThePromotedLiteralWithoutItsParentSupplier(bool wired, bool pasteAtRoot, bool localDefault) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-promoted-folder-");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var source = fixture.CreateSubdirectory("source{#}");
            var target = fixture.CreateSubdirectory("target");
            var expected = Path.Combine(source.CreateSubdirectory("edited").FullName, "original.txt");
            File.WriteAllText(expected, "original");
            var escapedSource = fixture.CreateSubdirectory("source{{#}}");
            File.WriteAllText(Path.Combine(escapedSource.CreateSubdirectory("edited").FullName, "escaped-decoy.txt"), "escaped decoy");
            File.WriteAllText(Path.Combine(target.CreateSubdirectory("edited").FullName, "decoy.txt"), "decoy");
            var root = new WorkflowGraph();
            var goTo = root.Add("goto");
            goTo.Value = "initial";
            var subnet = root.Collapse([goTo]);
            root.Promote(subnet, subnet.Network!.Nodes[0].ValuePort, "Source");
            var originalId = subnet.Fields.Single().Definition.Id;
            var sourcePath = Path.Combine(source.FullName, "source.ndir");
            ProjectFile.Save(sourcePath, root, new(AutomaticPreview: false), source.FullName);
            var receiving = new WorkflowGraph();
            if (pasteAtRoot)
            {
                var original = receiving.Add("goto");
                receiving.PromoteRoot(original.Fields.Single(), "Source");
            }
            else
            {
                var receiver = receiving.Collapse([receiving.Add("goto")]);
                receiving.Promote(receiver, receiver.Network!.Nodes[0].ValuePort, "Source");
            }
            var targetPath = Path.Combine(target.FullName, "target.ndir");
            ProjectFile.Save(targetPath, receiving, new(AutomaticPreview: false), target.FullName);

            window.OpenProject(sourcePath);
            root = CurrentCanvas(window);
            subnet = root.Nodes[0];
            subnet.Fields.Single().Value = "edited";
            if (wired)
            {
                var supplier = root.Add("concat");
                supplier.Value = "not-the-literal";
                Assert.True(root.Connect(supplier.Output, subnet.InputPort(originalId)!));
            }
            EnterProjectSubnet(window, subnet);
            if (localDefault)
            {
                subnet.Fields.Single().Value = "initial";
                var input = CurrentCanvas(window).Nodes.Single(node => node.Definition.Id == GraphPorts.Input);
                input.Fields.Single(field => field.Definition.Id == "set-default").Value = "true";
                input.Fields.Single(field => field.Definition.Id == "default-value").Value = "edited";
            }
            foreach (var card in CurrentCanvas(window).Nodes)
                ProjectEditor(window).SelectedItems!.Add(card);
            ClickMenu(window, "Copy");
            window.OpenProject(targetPath);
            if (!pasteAtRoot)
                EnterProjectSubnet(window, Assert.Single(CurrentCanvas(window).Nodes));
            ClickMenu(window, "Paste");
            var pastedId = CheckPaste();
            Assert.NotEqual(originalId, pastedId);
            ClickMenu(window, "Undo");
            Assert.Equal(2, CurrentCanvas(window).Nodes.Count);
            ClickMenu(window, "Redo");
            Assert.Equal(pastedId, CheckPaste());
            ClickMenu(window, "Save");
            Assert.Equal(pastedId, CheckPaste(ProjectFile.Load(targetPath).Graph));

            string CheckPaste(WorkflowGraph? saved = null)
            {
                if (pasteAtRoot)
                {
                    var canvas = saved ?? CurrentCanvas(window);
                    Assert.Equal(4, canvas.Nodes.Count);
                    var rootInput = canvas.Nodes.Single(node => node.Boundary?.Label == "Source 2");
                    var rootConsumer = Assert.Single(canvas.Links, wire => wire.From == rootInput.Output).To.Node;
                    Assert.Equal(expected, Assert.Single(canvas.Capture(target.FullName, pathBase: target.FullName)()[rootConsumer].Files));
                    return rootInput.Boundary!.Id;
                }
                var child = saved?.Nodes[0].Network ?? CurrentCanvas(window);
                Assert.Equal(4, child.Nodes.Count);
                var pasted = child.Nodes.Single(node => node.Boundary?.Label == "Source 2");
                var consumer = Assert.Single(child.Links, wire => wire.From == pasted.Output).To.Node;
                if (saved is null)
                {
                    Assert.True(Assert.IsType<bool>(InvokeProjectAction(window, "LeaveSubnet")));
                    saved = CurrentCanvas(window);
                }
                var wrapper = Assert.Single(saved.Nodes);
                Assert.Empty(saved.Links);
                Assert.Equal("SOURCE 2", wrapper.Fields.Single(field => field.Definition.Id == pasted.Boundary!.Id).DisplayLabel);
                var result = saved.Capture(target.FullName, pathBase: target.FullName)()[wrapper].Children![Array.IndexOf(child.Nodes.ToArray(), consumer)];
                Assert.Equal(expected, Assert.Single(result.Files));
                if (CurrentCanvas(window) == saved)
                    EnterProjectSubnet(window, wrapper);
                return pasted.Boundary!.Id;
            }
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SavingInAnotherFolderKeepsUndoAndRedoOperands(bool firstSave) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("save-history-paths-");
        var source = firstSave ? new DirectoryInfo(Environment.CurrentDirectory) : fixture.CreateSubdirectory("source");
        var target = fixture.CreateSubdirectory("target");
        var original = Path.Combine(source.FullName, "source.ndir");
        var destination = Path.Combine(target.FullName, "target.ndir");
        var window = CreateProjectTestWindow(fixture, destination);
        try
        {
            if (!firstSave)
            {
                var graph = new WorkflowGraph();
                graph.Add("goto");
                ProjectFile.Save(original, graph, new(AutomaticPreview: false), source.FullName);
                window.OpenProject(original);
            }
            else
                CurrentCanvas(window).Add("goto");
            var goTo = Assert.Single(CurrentCanvas(window).Nodes);
            goTo.Value = "before";
            goTo.Value = "saved";
            goTo.Value = "after";
            ClickMenu(window, "Undo");
            var beforeSave = firstSave ? null : File.ReadAllBytes(original);
            ClickMenu(window, firstSave ? "Save" : "SaveAs");
            Assert.Equal(Path.Combine(source.FullName, "saved"), Assert.Single(ProjectFile.Load(destination).Graph.Nodes).Value);
            if (beforeSave is not null)
                Assert.Equal(beforeSave, File.ReadAllBytes(original));
            Assert.True(Assert.IsType<MenuItem>(window.FindName("UndoMenu")).IsEnabled);
            Assert.True(Assert.IsType<MenuItem>(window.FindName("RedoMenu")).IsEnabled);
            ClickMenu(window, "Undo");
            AssertValue("before");
            ClickMenu(window, "Redo");
            AssertValue("saved");
            ClickMenu(window, "Redo");
            AssertValue("after");

            void AssertValue(string name) => Assert.Equal(Path.Combine(source.FullName, name), Assert.Single(CurrentCanvas(window).Nodes).Value);
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CrossProjectPastePreservesPromotedCopyDestinationPerRow(bool pasteAtRoot) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-promoted-copy-");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var source = fixture.CreateSubdirectory("source{#}");
            var target = fixture.CreateSubdirectory("target");
            var original = Path.Combine(source.FullName, "source.ndir");
            var destination = Path.Combine(target.FullName, "target.ndir");
            var files = source.CreateSubdirectory("files");
            File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "first");
            File.WriteAllText(Path.Combine(files.FullName, "b.txt"), "second");
            var graph = new WorkflowGraph();
            var input = graph.Add("goto");
            input.Value = "files";
            var copy = graph.Add("copy");
            Assert.True(graph.Connect(input.Output, copy.Input));
            var subnet = graph.Collapse([input, copy]);
            graph.Promote(subnet, subnet.Network!.Nodes.Single(node => node.Definition.Id == "copy").ValuePort, "Destination");
            ProjectFile.Save(original, graph, new(AutomaticPreview: false), source.FullName);
            var receiving = new WorkflowGraph();
            if (!pasteAtRoot)
                receiving.Collapse([receiving.Add("goto")]);
            ProjectFile.Save(destination, receiving, new(AutomaticPreview: false), target.FullName);
            window.OpenProject(original);
            subnet = Assert.Single(CurrentCanvas(window).Nodes);
            subnet.Fields.Single().Value = "row-{##}";
            EnterProjectSubnet(window, subnet);
            foreach (var card in CurrentCanvas(window).Nodes)
                ProjectEditor(window).SelectedItems!.Add(card);
            ClickMenu(window, "Copy");
            window.OpenProject(destination);
            if (!pasteAtRoot)
                EnterProjectSubnet(window, Assert.Single(CurrentCanvas(window).Nodes));
            ClickMenu(window, "Paste");
            ClickMenu(window, "Save");

            var reopened = ProjectFile.Load(destination).Graph;
            reopened.CaptureRun(target.FullName, default, target.FullName)();
            Assert.Equal("first", File.ReadAllText(Path.Combine(source.FullName, "row-00", "a.txt")));
            Assert.Equal("second", File.ReadAllText(Path.Combine(source.FullName, "row-01", "b.txt")));
            Assert.Equal(["files", "row-00", "row-01"], source.GetDirectories().Select(folder => folder.Name).Order().ToArray());
            Assert.Empty(target.GetDirectories());
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData("select-files", null, "relative.txt", "Select Files paths")]
    [InlineData("goto", "concat", "relative", "separate variables for folder paths and text")]
    [InlineData("goto", "copy", "row-{##}", "separate inputs for authored and literal folder paths")]
    public Task CrossProjectPasteRejectsAmbiguousPromotedPaths(string kind, string? otherKind, string operand, string error) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-promoted-selection-");
        var window = CreateProjectTestWindow(fixture);
        try
        {
            var source = fixture.CreateSubdirectory("source").FullName;
            var target = fixture.CreateSubdirectory("target").FullName;
            var original = Path.Combine(source, "source.ndir");
            var destination = Path.Combine(target, "target.ndir");
            var graph = new WorkflowGraph();
            var consumer = graph.Add(kind);
            var other = otherKind is null ? null : graph.Add(otherKind);
            var subnet = other is null ? graph.Collapse([consumer]) : graph.Collapse([consumer, other]);
            graph.Promote(subnet, subnet.Network!.Nodes[0].ValuePort, "Selection");
            if (otherKind is not null)
            {
                var child = subnet.Network;
                Assert.True(child.Connect(child.Nodes.Single(node => node.Definition.Id == "input").Output,
                    child.Nodes.Single(node => node.Definition.Id == otherKind).ValuePort));
            }
            ProjectFile.Save(original, graph, new(AutomaticPreview: false), source);
            ProjectFile.Save(destination, new WorkflowGraph(), new(AutomaticPreview: false), target);
            window.OpenProject(original);
            subnet = Assert.Single(CurrentCanvas(window).Nodes);
            subnet.Fields.Single().Value = operand;
            EnterProjectSubnet(window, subnet);
            foreach (var card in CurrentCanvas(window).Nodes)
                ProjectEditor(window).SelectedItems!.Add(card);
            ClickMenu(window, "Copy");
            window.OpenProject(destination);
            ClickMenu(window, "Paste");
            Assert.Contains(error, Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            Assert.Empty(CurrentCanvas(window).Nodes);
            Assert.False(Assert.IsType<MenuItem>(window.FindName("UndoMenu")).IsEnabled);
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task SaveAsRefusesAmbiguousCurrentPathsButSkipsAmbiguousHistoryWithAWarning() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("save-history-ambiguous-");
        var source = fixture.CreateSubdirectory("source").FullName;
        var target = fixture.CreateSubdirectory("target").FullName;
        var original = Path.Combine(source, "original.ndir");
        var destination = Path.Combine(target, "replacement.ndir");
        var window = CreateProjectTestWindow(fixture, destination);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("goto");
            graph.Add("select-files");
            ProjectFile.Save(original, graph, new(AutomaticPreview: false), source);
            File.WriteAllBytes(destination, [1, 2, 3]);
            var originalBytes = File.ReadAllBytes(original);
            window.OpenProject(original);
            CurrentCanvas(window).Nodes[0].Value = "safe";
            CurrentCanvas(window).Nodes[1].Value = "relative.txt";
            ClickMenu(window, "SaveAs");
            var banner = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            Assert.Contains("Select Files paths", banner.Text);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(destination));
            ClickMenu(window, "Undo");
            Assert.Equal("safe", CurrentCanvas(window).Nodes[0].Value);
            Assert.Equal("", CurrentCanvas(window).Nodes[1].Value);
            ClickMenu(window, "Redo");
            Assert.Equal("relative.txt", CurrentCanvas(window).Nodes[1].Value);

            CurrentCanvas(window).Nodes[1].Value = "";
            InvokeProjectAction(window, "ClearErrorBanner");
            ClickMenu(window, "SaveAs");
            Assert.Contains("Undo or Redo steps were skipped", banner.Text);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.Equal(Path.Combine(source, "safe"), ProjectFile.Load(destination).Graph.Nodes[0].Value);
            ClickMenu(window, "Undo");
            Assert.Equal(Path.Combine(source, "safe"), CurrentCanvas(window).Nodes[0].Value);
            Assert.Equal("", CurrentCanvas(window).Nodes[1].Value);
            ClickMenu(window, "Undo");
            Assert.Equal("", CurrentCanvas(window).Nodes[0].Value);
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public void SaveAsPreservesTheTargetOfADormantPromotedFolder()
    {
        var fixture = Directory.CreateTempSubdirectory("dormant-folder-");
        try
        {
            var source = fixture.CreateSubdirectory("source");
            var target = fixture.CreateSubdirectory("target");
            var expected = Path.Combine(source.CreateSubdirectory("data").FullName, "original.txt");
            File.WriteAllText(expected, "original");
            File.WriteAllText(Path.Combine(target.CreateSubdirectory("data").FullName, "decoy.txt"), "decoy");
            var graph = new WorkflowGraph();
            var goTo = graph.Add("goto");
            goTo.Value = "data";
            graph.PromoteRoot(goTo.Fields.Single(field => field.Definition.Id == "value"), "Source");
            var original = Path.Combine(source.FullName, "project.ndir");
            ProjectFile.Save(original, graph, new(), source.FullName);
            var moved = Path.Combine(target.FullName, "project.ndir");
            ProjectFile.Save(moved, ProjectFile.Load(original).Graph, new(), source.FullName);
            var restored = ProjectFile.Load(moved).Graph;
            var input = restored.Nodes[1];
            var toggle = input.Fields.Single(field => field.Definition.Id == "set-default");
            Assert.Equal("false", toggle.Value);
            toggle.Value = "true";
            Assert.Equal(expected, Assert.Single(restored.Capture(target.FullName, pathBase: target.FullName)()[restored.Nodes[0]].Files));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("literal")]
    [InlineData("outer-wire")]
    [InlineData("toggle-wire")]
    [InlineData("default-wire")]
    public void OpenWithConsentRespectsNestedInputPrecedenceWithoutLaunching(string binding)
    {
        var fixture = Directory.CreateTempSubdirectory("nested-open-consent-");
        try
        {
            var documents = fixture.CreateSubdirectory("documents");
            var document = Path.Combine(documents.FullName, "report.txt");
            File.WriteAllText(document, "document");
            var application = Path.Combine(fixture.FullName, "viewer-{Name}.exe");
            File.WriteAllText(application, "inert test fixture");
            var alternate = Path.Combine(fixture.FullName, "alternate.exe");
            File.WriteAllText(alternate, "inert test fixture");
            var graph = new WorkflowGraph();
            var goTo = graph.Add("goto");
            goTo.Value = documents.FullName;
            var open = graph.Add("open-with");
            Assert.True(graph.Connect(goTo.Output, open.Input));
            var wrapper = graph.Collapse([goTo, open]);
            var middle = wrapper.Network!;
            var nested = middle.Collapse(middle.Nodes.ToArray());
            var inner = nested.Network!;
            inner.Nodes[1].Fields.Single().Value = application;
            middle.Promote(nested, inner.Nodes[1].Fields.Single().Port);
            var nestedInput = inner.Nodes.Single(node => node.Boundary is not null);
            nestedInput.Fields.Single(field => field.Definition.Id == "set-default").Value = "true";
            nestedInput.Fields.Single(field => field.Definition.Id == "default-value").Value = application;
            nested.Fields.Single().Value = "";
            switch (binding)
            {
                case "outer-wire":
                    var outerValue = middle.Add("variable");
                    outerValue.Value = alternate;
                    Assert.True(middle.Connect(outerValue.Output, nested.Fields.Single().Port));
                    break;
                case "toggle-wire":
                    var toggle = inner.Add("variable");
                    toggle.VariableType = PortType.Boolean;
                    toggle.Value = "true";
                    Assert.True(inner.Connect(toggle.Output, nestedInput.InputPort("set-default")!));
                    break;
                case "default-wire":
                    var fallback = inner.Add("variable");
                    fallback.Value = alternate;
                    Assert.True(inner.Connect(fallback.Output, nestedInput.InputPort("default-value")!));
                    break;
            }

            var path = Path.Combine(fixture.FullName, "nested.ndir");
            ProjectFile.Save(path, graph, new(), fixture.FullName);
            var restored = ProjectFile.Load(path).Graph;
            var snapshot = restored.CaptureData();
            var preview = restored.Capture(fixture.FullName, pathBase: fixture.FullName)()[restored.Nodes[0]];
            var openResult = preview.Children![0].Children![1];
            Assert.Null(openResult.Error);
            Assert.Equal(1, openResult.Effect!.Succeeded);
            var approved = OpenWithAuthorization.ConfiguredApplications(snapshot);
            if (binding == "literal") Assert.Equal(application, Assert.Single(approved));
            else Assert.Empty(approved);
            var requested = new List<string>();
            var authorization = OpenWithAuthorization.ForSession([], (candidate, _) => { requested.Add(candidate); return false; });
            restored.CaptureRun(fixture.FullName, default, fixture.FullName, openWith: authorization)();
            Assert.Equal(binding is "outer-wire" or "default-wire" ? alternate : application, Assert.Single(requested));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public Task BooleanSplitWiringAndAttributeTypeSurviveReloadAndDisconnectRestoresExpression() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-boolean-split-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var original = Path.Combine(input.FullName, "only.txt");
            File.WriteAllText(original, "keep");
            var graph = new WorkflowGraph();
            var source = graph.Add("goto");
            source.Value = "input";
            var tag = graph.Add("set-attribute");
            tag.Value = "local";
            var condition = graph.Add("variable");
            condition.VariableType = Core.PortType.Boolean;
            condition.Value = "false";
            var renamed = graph.Add("rename-attribute");
            var split = graph.Add("split");
            split.Value = "Attribute == 'local'";
            var copy = graph.Add("copy");
            copy.Value = "output";
            Assert.Null(split.InputPort("value"));
            Assert.False(graph.Connect(source.Output, renamed.Input));
            Assert.True(graph.Connect(condition.Output, renamed.Input));
            var port = renamed.Output;
            Assert.Equal(Core.PortType.Boolean, port.Type);
            Assert.True(graph.Connect(renamed.Output, split.InputPort("condition")!));
            Assert.True(graph.Connect(source.Output, tag.Input));
            Assert.True(graph.Connect(tag.Output, split.Input));
            Assert.True(graph.Connect(split.OutputPort("unmatched")!, copy.Input));
            var path = Path.Combine(folder.FullName, "filter.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var reopened = ProjectFile.Load(path).Graph;
            var reopenedSplit = reopened.Nodes[4];
            Assert.Equal("Attribute == 'local'", reopenedSplit.Value);
            Assert.Equal(Core.PortType.Boolean, reopened.Nodes[3].Output.Type);
            Assert.Equal(Core.PortType.Boolean, reopenedSplit.InputPort("condition")!.Type);
            var result = reopened.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(original, Assert.Single(result[reopenedSplit].Ports["unmatched"].Files));
            var destination = Path.Combine(folder.FullName, "output", "only.txt");
            Assert.False(File.Exists(destination));
            reopened.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal("keep", File.ReadAllText(destination));
            Assert.True(reopened.Disconnect(reopenedSplit.InputPort("condition")!));
            result = reopened.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(original, Assert.Single(result[reopenedSplit].Files));
        }
        finally { folder.Delete(recursive: true); }
    });

    [Fact]
    public Task OpeningMultipleProjectsReportsEachFailureAndOpensValidFiles() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-open-batch-");
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            var first = Path.Combine(fixture.FullName, "Broken First.ndir");
            var valid = Path.Combine(fixture.FullName, "Valid.ndir");
            var last = Path.Combine(fixture.FullName, "Broken Last.ndir");
            File.WriteAllText(first, "{");
            File.WriteAllText(last, "{");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(valid, graph, new());
            window.Show();

            window.OpenProjects([first, valid, last]);

            Assert.Equal("add", Assert.Single(Assert.IsType<WorkflowGraph>(window.DataContext).Nodes).Definition.Id);
            Assert.Equal(2, Assert.IsType<ListBox>(window.FindName("ProjectTabs")).Items.Count);
            var message = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            Assert.Contains("Broken First.ndir", message.Text);
            PumpUntil(() => message.Text.Contains("Broken Last.ndir", StringComparison.Ordinal), TimeSpan.FromSeconds(6));
        }
        finally
        {
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    [Fact]
    public Task CollapsingAForwardedNumberPreservesItsWireThroughSaveAndHistory() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-collapse-number-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(fixture.FullName, "Number.ndir");
            var graph = new WorkflowGraph();
            var variable = graph.Add("variable");
            variable.VariableType = Core.PortType.Number;
            variable.Value = "42";
            var forwarder = graph.Add("null");
            var add = graph.Add("add");
            Assert.True(graph.Connect(variable.Output, forwarder.Input));
            Assert.True(graph.Connect(forwarder.Output, add.Fields[0].Port));
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(Current().Nodes[0]);
            var downstream = Current().Links.Single(link => link.From.Node == Current().Nodes[1]);

            ClickMenu(window, "Collapse");
            ClickMenu(window, "Save");
            AssertChain(ProjectFile.Load(path).Graph, "subnet");
            Assert.Contains(downstream, Current().Links);
            Assert.Equal(Core.PortType.Number, downstream.From.Type);
            ClickMenu(window, "Undo");
            AssertChain(Current(), "variable");
            ClickMenu(window, "Redo");
            AssertChain(Current(), "subnet");

            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            void AssertChain(WorkflowGraph canvas, string supplier)
            {
                Assert.Equal(supplier, canvas.Nodes[0].Definition.Id);
                var result = canvas.CaptureRun(fixture.FullName, default, fixture.FullName)();
                Assert.Equal("42", result[canvas.Nodes[2]].Scalar);
                Assert.Contains(canvas.Links, link => link.From == canvas.Nodes[1].Output && link.To == canvas.Nodes[2].Fields[0].Port);
            }
        }
        finally { window.Close(); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData("changed")]
    [InlineData("unchanged")]
    [InlineData("invalid")]
    [InlineData("missing")]
    [InlineData("dirty")]
    [InlineData("debug")]
    [InlineData("run")]
    [InlineData("watch")]
    public Task ReloadProjectMenuProtectsTheLiveDocument(string scenario) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-reload-");
        var window = CreateProjectTestWindow(fixture);
        Button? watchButton = null;
        Func<bool>? watching = null;
        try
        {
            var menu = Assert.IsType<Menu>(window.FindName("MainMenu"));
            var projectMenu = menu.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "_Project"));
            var reload = Assert.Single(projectMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Reload Project"));
            Assert.False(reload.IsEnabled);

            var path = Path.Combine(fixture.FullName, "Reload.ndir");
            var graph = new WorkflowGraph();
            graph.Add("add");
            if (scenario == "watch")
                graph.Add("watch-folder").Value = fixture.CreateSubdirectory("inbox").FullName;
            ProjectFile.Save(path, graph, new(AutomaticPreview: true));
            window.OpenProject(path);
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var tab = tabs.SelectedItem;
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var preview = Assert.IsAssignableFrom<System.Windows.Controls.Primitives.ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var undo = Assert.IsType<MenuItem>(window.FindName("UndoMenu"));
            var redo = Assert.IsType<MenuItem>(window.FindName("RedoMenu"));
            var message = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));

            editor.SelectedItems!.Add(Current().Nodes[0]);
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            ClickMenu(window, "Paste");
            ClickMenu(window, "Undo");
            ClickMenu(window, "Save");
            ClickMenu(window, "Preview");
            Assert.True(preview.IsChecked);
            Assert.True(undo.IsEnabled);
            Assert.True(redo.IsEnabled);
            if (scenario == "dirty")
                ClickMenu(window, "Paste");
            if (scenario == "debug")
            {
                var debug = Assert.IsType<MenuItem>(Assert.IsType<Button>(window.FindName("RunOptionsButton")).ContextMenu.Items[0]);
                debug.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.True(debug.IsChecked);
            }
            var live = Current();
            var selection = live.Nodes[0];
            editor.SelectedItems.Clear();
            editor.SelectedItems.Add(selection);
            editor.ViewportZoom = 1.5;
            var previousRedo = redo.IsEnabled;

            if (scenario == "invalid")
                File.WriteAllText(path, "{");
            else if (scenario == "missing")
                File.Delete(path);
            else if (scenario == "unchanged")
                File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            else
            {
                var (external, _) = CreateGreetingSubnet();
                var externalPath = Path.Combine(fixture.FullName, "External authoring.ndir");
                ProjectFile.Save(externalPath, external, new(AutomaticPreview: true, Autosave: true), subnetExport: true);
                var (json, _) = NodeDir.Core.ProjectFile.ReadDocument(externalPath);
                var (_, revision) = NodeDir.Core.ProjectFile.ReadDocument(path);
                NodeDir.Core.ProjectFile.WriteDocument(path, json, revision);
            }
            var disk = File.Exists(path) ? File.ReadAllBytes(path) : null;
            Assert.True(reload.IsEnabled);
            if (scenario is "run" or "watch")
            {
                var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
                run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (scenario == "watch")
                {
                    watchButton = run;
                    watching = () => tab.GetType().GetProperty("Watcher")!.GetValue(tab) is not null;
                    Assert.True(watching());
                }
            }
            Assert.Equal(scenario != "run", menu.IsEnabled);
            reload.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(tab, tabs.SelectedItem);
            Assert.Equal(2, tabs.Items.Count);
            Assert.Equal(disk, File.Exists(path) ? File.ReadAllBytes(path) : null);

            switch (scenario)
            {
                case "changed":
                    Assert.NotSame(live, Current());
                    Assert.Equal(GraphPorts.Subnet, Assert.Single(Current().Nodes).Definition.Id);
                    Assert.False(undo.IsEnabled);
                    Assert.False(redo.IsEnabled);
                    Assert.False(preview.IsChecked);
                    window.OpenProject(path);
                    Assert.Same(tab, tabs.SelectedItem);
                    var concat = Assert.Single(Current().Nodes).Network!.Nodes.Single(node => node.Definition.Id == "concat");
                    var right = concat.Fields.Single(field => field.Definition.Id == "right");
                    right.Value = "!";
                    ClickMenu(window, "Save");
                    Assert.True(ReadExportMarker(path));
                    var saved = ProjectFile.Load(path);
                    Assert.True(saved.Options.Autosave);
                    var savedConcat = Assert.Single(saved.Graph.Nodes).Network!.Nodes.Single(node => node.Definition.Id == "concat");
                    Assert.Equal("!", savedConcat.Fields.Single(field => field.Definition.Id == "right").Value);
                    break;
                default:
                    Assert.Same(live, Current());
                    Assert.Same(selection, Assert.Single(editor.SelectedItems.Cast<object>()));
                    Assert.Equal(1.5, editor.ViewportZoom);
                    Assert.True(undo.IsEnabled);
                    Assert.Equal(previousRedo, redo.IsEnabled);
                    if (scenario is "missing" or "invalid") Assert.Contains("Could not reload", message.Text);
                    if (scenario == "dirty") Assert.Contains("unsaved changes", message.Text);
                    if (scenario == "debug") Assert.Contains("Debug Mode", message.Text);
                    if (scenario == "watch") Assert.Contains("Stop Watch", message.Text);
                    if (scenario == "unchanged") Assert.True(preview.IsChecked);
                    break;
            }
            if (scenario == "run")
                PumpUntil(() => menu.IsEnabled, TimeSpan.FromSeconds(3));
        }
        finally
        {
            if (watching?.Invoke() == true)
            {
                watchButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => !watching(), TimeSpan.FromSeconds(3));
            }
            CloseProjectTestWindow(window);
            fixture.Delete(recursive: true);
        }

        WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SavingDoesNotOverwriteAnExternalProjectEdit(bool autosave) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-stale-save-");
        var path = Path.Combine(fixture.FullName, "External.ndir");
        var copy = Path.Combine(fixture.FullName, "Copy.ndir");
        var window = CreateProjectTestWindow(fixture, copy);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(Autosave: autosave, AutomaticPreview: false));
            window.OpenProject(path);
            var timer = Assert.IsType<DispatcherTimer>(typeof(MainWindow).GetField("_autosave",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window));
            timer.Interval = TimeSpan.FromMilliseconds(25);
            ProjectEditor(window).SelectedItems!.Add(Assert.Single(CurrentCanvas(window).Nodes));
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            Assert.Equal(2, CurrentCanvas(window).Nodes.Count);
            Assert.Equal(autosave, timer.IsEnabled);

            graph.Add("variable");
            ProjectFile.Save(path, graph, new());
            var external = File.ReadAllBytes(path);
            var diagnostic = autosave
                ? (Func<string>)(() => Assert.IsType<TextBlock>(window.FindName("PreviewMessage")).Text)
                : () => Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text;
            if (autosave)
                PumpUntil(() => !timer.IsEnabled, TimeSpan.FromSeconds(3));
            else
                ClickMenu(window, "Save");
            Assert.Equal(external, File.ReadAllBytes(path));
            Assert.Contains("changed outside NodeDir", diagnostic());
            ClickMenu(window, "SaveAs");
            Assert.Equal(external, File.ReadAllBytes(path));
            var copyNodes = ProjectFile.Load(copy).Graph.Nodes;
            Assert.Equal(2, copyNodes.Count);
            Assert.All(copyNodes, node => Assert.Equal("add", node.Definition.Id));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task SaveAsThroughDirectoryJunctionRespectsOriginalProjectSlot(bool sameSlot, bool externallyChanged) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-junction-save-as-");
        var alias = fixture.FullName + "-alias";
        MainWindow? window = null;
        try
        {
            using var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{alias}\" \"{fixture.FullName}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
            junction.WaitForExit();
            Assert.True(junction.ExitCode == 0, junction.StandardError.ReadToEnd());
            var path = Path.Combine(fixture.FullName, "Original.ndir");
            var destination = Path.Combine(alias, sameSlot ? "Original.ndir" : "Copy.ndir");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            if (!sameSlot)
            {
                File.Copy(path, destination);
                File.WriteAllText(destination, File.ReadAllText(destination).Insert(1, "\"alias\":\"destination-alias\","));
            }
            File.WriteAllText(path, File.ReadAllText(path).Insert(1, "\"alias\":\"original-alias\","));

            window = new(new(), startupArguments: [], shortcutPath: Path.Combine(fixture.FullName, "hotkeys.json"),
                runElevation: new RunElevation(false, () => throw new InvalidOperationException(), _ => throw new InvalidOperationException()),
                showDestinationFileDialog: dialog =>
                {
                    Assert.True(dialog.OverwritePrompt);
                    Assert.True(File.Exists(destination));
                    dialog.FileName = destination;
                    return true;
                });
            window.OpenProject(path);
            ProjectEditor(window).SelectedItems!.Add(Assert.Single(CurrentCanvas(window).Nodes));
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            Assert.Equal(2, CurrentCanvas(window).Nodes.Count);

            if (externallyChanged)
            {
                graph.Add("variable");
                ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            }
            var before = File.ReadAllBytes(path);
            ClickMenu(window, "SaveAs");

            if (externallyChanged)
                Assert.Equal(before, File.ReadAllBytes(path));
            if (sameSlot && externallyChanged)
                Assert.Contains("changed outside NodeDir", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            else
            {
                var savedNodes = ProjectFile.Load(destination).Graph.Nodes;
                Assert.Equal(2, savedNodes.Count);
                Assert.All(savedNodes, node => Assert.Equal("add", node.Definition.Id));
                using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(destination));
                var savedAlias = saved.RootElement.TryGetProperty("alias", out var property) ? property.GetString() : null;
                Assert.Equal(sameSlot ? "original-alias" : null, savedAlias);
            }
        }
        finally
        {
            if (window is not null) CloseProjectTestWindow(window);
            if (Directory.Exists(alias)) Directory.Delete(alias);
            fixture.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SaveAsAtTheOriginalNameRequiresItToBeVacantOrUnchanged(bool occupied) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-same-name-save-as-");
        var path = Path.Combine(fixture.FullName, "Original.ndir");
        var moved = Path.Combine(fixture.FullName, "Renamed.ndir");
        var spelling = @"\\?\" + path;
        var window = CreateProjectTestWindow(fixture, spelling);
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            File.WriteAllText(path, File.ReadAllText(path).Insert(1, "\"alias\":\"original-alias\","));
            window.OpenProject(path);
            ProjectEditor(window).SelectedItems!.Add(Assert.Single(CurrentCanvas(window).Nodes));
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            Assert.Equal(2, CurrentCanvas(window).Nodes.Count);
            // An equivalent spelling of the original is an in-place save, including the alias.
            ClickMenu(window, "SaveAs");
            Assert.Equal(2, ProjectFile.Load(path).Graph.Nodes.Count);
            Assert.Contains("original-alias", File.ReadAllText(path));

            ClickMenu(window, "Paste");
            Assert.Equal(3, CurrentCanvas(window).Nodes.Count);
            File.Move(path, moved);
            var original = File.ReadAllBytes(moved);
            ClickMenu(window, "Save");
            Assert.False(File.Exists(path));
            if (occupied)
            {
                File.Copy(moved, path);
                ClickMenu(window, "SaveAs");
                Assert.Equal(original, File.ReadAllBytes(path));
            }
            else
            {
                ClickMenu(window, "SaveAs");
                Assert.Equal(3, ProjectFile.Load(path).Graph.Nodes.Count);
                Assert.DoesNotContain("original-alias", File.ReadAllText(path));
            }
            Assert.Equal(original, File.ReadAllBytes(moved));
        }
        finally { CloseProjectTestWindow(window); fixture.Delete(recursive: true); }
    });

    [Fact]
    public Task SavingKeepsUndoAndRedoUntilTheProjectIsClosed() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-session-history-");
        var window = new MainWindow();
        try
        {
            var path = Path.Combine(fixture.FullName, "History.ndir");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(Current().Nodes[0]);
            Click("Copy");
            Click("Paste");
            Click("Paste");
            Assert.Equal(3, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Save");
            Click("Undo");
            Assert.Single(Current().Nodes);
            Click("Redo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Redo");
            Assert.Equal(3, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Save");
            Click("Close");
            window.OpenProject(path);

            Assert.Equal(2, Current().Nodes.Count);
            Click("Undo");
            Assert.Equal(2, Current().Nodes.Count);
            Click("Redo");
            Assert.Equal(2, Current().Nodes.Count);
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(new[] { "graph", "options", "subnetExport", "version" }, document.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.False(document.RootElement.GetProperty("subnetExport").GetBoolean());
            Assert.Equal(4, document.RootElement.GetProperty("version").GetInt32());

            WorkflowGraph Current() => Assert.IsType<WorkflowGraph>(window.DataContext);
            void Click(string tag) => ClickMenu(window, tag);
        }
        finally { window.Close(); fixture.Delete(recursive: true); }
    });

    [Theory]
    [InlineData("SaveAction", 2, true)]
    [InlineData("Enter", 2, true)]
    [InlineData("DiscardAction", 1, true)]
    [InlineData("QuitDiscard", 1, true)]
    [InlineData("CaptionQuitDiscard", 1, true)]
    [InlineData("CaptionQuitCancel", 1, false)]
    [InlineData("CancelAction", 1, false)]
    [InlineData("Escape", 1, false)]
    [InlineData("TitleClose", 1, false)]
    [InlineData("WindowClose", 1, false)]
    [InlineData("SaveFailed", 1, false)]
    [InlineData("DiscardAction", 1, true, true)]
    [InlineData("QuitDiscard", 1, true, true)]
    [InlineData("CancelAction", 1, false, true)]
    [InlineData("CaptionQuitCancel", 1, false, true)]
    public Task DirtyProjectCloseRespectsTheDialogDecision(string action, int savedNodes, bool closes, bool autosave = false) => RunOnSta(() =>
    {
        var captionQuit = action.StartsWith("CaptionQuit", StringComparison.Ordinal);
        var quitting = captionQuit || action == "QuitDiscard";
        var fixture = Directory.CreateTempSubdirectory("nodedir-close-");
        var preferences = new WatchFolderPlaceholderPreferences(AutosaveDelaySeconds: 4);
        var window = new MainWindow(preferences)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        var quitCompleted = false;
        try
        {
            if (quitting)
            {
                window.Closed += (_, _) => quitCompleted = true;
                window.Show();
            }
            var path = Path.Combine(fixture.FullName, "Draft.ndir");
            var graph = new WorkflowGraph();
            graph.Add("add");
            ProjectFile.Save(path, graph, new(Autosave: autosave, AutomaticPreview: false));
            var original = autosave ? File.ReadAllBytes(path) : [];
            byte[]? whileConfirming = null;
            window.OpenProject(path);
            var edited = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(edited.Nodes[0]);
            ClickMenu(window, "Copy");
            ClickMenu(window, "Paste");
            Assert.Equal(2, edited.Nodes.Count);
            using var lockedFile = action == "SaveFailed" ? File.OpenRead(path) : null;

            var ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                var dismissed = false;
                dialog.Closed += (_, _) => dismissed = true;
                try
                {
                    Assert.Same(window, dialog.Owner);
                    Assert.Equal(WindowStartupLocation.CenterOwner, dialog.WindowStartupLocation);
                    Assert.False(dialog.ShowInTaskbar);
                    Assert.Equal(quitting ? "Quit NodeDir" : "Close Project", dialog.Title);
                    var prompt = Assert.IsType<TextBlock>(dialog.FindName("MessageText"));
                    Assert.Equal("Save changes to Draft?", prompt.Text);
                    Assert.Equal(FontWeights.Normal, prompt.FontWeight);
                    var primary = Button("PrimaryAction");
                    var secondary = Button("SecondaryAction");
                    var cancel = Button("CancelAction");
                    var caption = Assert.IsType<DialogCaption>(dialog.FindName("Caption"));
                    var close = Assert.IsType<Button>(caption.FindName("TitleClose"));
                    Assert.Equal(quitting ? "Save and Quit" : "Save and Close", primary.Content);
                    Assert.Equal(quitting ? "Discard and Quit" : "Discard and Close", secondary.Content);
                    Assert.Equal("Cancel", cancel.Content);
                    Assert.True(primary.IsDefault);
                    Assert.True(cancel.IsCancel);
                    Assert.False(secondary.IsDefault);
                    Assert.Equal("Close", System.Windows.Automation.AutomationProperties.GetName(close));
                    var captionClose = Assert.IsType<Button>(window.FindName("CaptionClose"));
                    Assert.Same(close.FindResource("WindowCloseButton"), close.Style);
                    Assert.Equal(captionClose.Content.ToString(), close.Content.ToString());
                    Assert.True(close.IsTabStop);
                    Assert.NotNull(close.InputHitTest(new Point(close.ActualWidth / 2, close.ActualHeight / 2)));

                    if (autosave)
                    {
                        // Let a real autosave tick become due while the decision is pending.
                        var elapsed = Stopwatch.StartNew();
                        PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(preferences.AutosaveDelaySeconds + 0.15), TimeSpan.FromSeconds(5));
                        whileConfirming = File.ReadAllBytes(path);
                    }

                    if (action is "Escape" or "Enter")
                    {
                        var key = action == "Escape" ? Key.Escape : Key.Enter;
                        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, key)
                        {
                            RoutedEvent = Keyboard.KeyDownEvent,
                            Source = primary
                        });
                    }
                    else if (action == "WindowClose")
                        SystemCommands.CloseWindow(dialog);
                    else
                    {
                        var target = action switch
                        {
                            "SaveAction" or "SaveFailed" => primary,
                            "DiscardAction" or "QuitDiscard" or "CaptionQuitDiscard" => secondary,
                            "CancelAction" or "CaptionQuitCancel" => cancel,
                            _ => close
                        };
                        // The automation peer executes the WPF button action, including IsCancel's command.
                        ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(target)).Invoke();
                    }
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.True(dismissed);

                    Button Button(string name) => Assert.IsType<Button>(dialog.FindName(name));
                }
                finally { if (!dismissed) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            if (captionQuit)
            {
                var captionClose = Assert.IsType<Button>(window.FindName("CaptionClose"));
                ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(captionClose)).Invoke();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
            }
            else
                ClickMenu(window, quitting ? "Quit" : "Close");
            Assert.True(inspect.Task.IsCompleted);
            inspect.Task.GetAwaiter().GetResult();
            Assert.Equal(closes, quitting ? quitCompleted : !ReferenceEquals(edited, window.DataContext));
            if (autosave)
            {
                Assert.Equal(original, whileConfirming);
                if (closes)
                {
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(original, File.ReadAllBytes(path));
                }
                else
                    PumpUntil(() => ProjectFile.Load(path).Graph.Nodes.Count == 2, TimeSpan.FromSeconds(1));
            }
            else
                Assert.Equal(savedNodes, ProjectFile.Load(path).Graph.Nodes.Count);
        }
        finally
        {
            if (!quitCompleted)
            {
                if (quitting)
                    ClickMenu(window, "Save"); // Clean the fixture before closing the shown owner after a failed assertion.
                window.Close();
            }
            fixture.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CloseCancellationPreservesManualPreviewUnlessTheFocusedFieldHasAPendingEdit(bool pendingEdit) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-focused-close-");
        var window = new MainWindow { ShowInTaskbar = false };
        WorkflowGraph? edited = null;
        try
        {
            var path = Path.Combine(fixture.FullName, "Draft.ndir");
            var graph = new WorkflowGraph();
            var kind = pendingEdit ? "read-property" : "variable";
            var original = graph.Add(kind, new Point(100, 90));
            if (!pendingEdit) original.Value = "saved value";
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            var originalBytes = File.ReadAllBytes(path);
            window.Show();
            window.OpenProject(path);

            edited = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = Assert.Single(edited.Nodes);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.UpdateLayout();
            editor.SelectedItem = node;
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            var value = node.Fields.Single(field => field.Definition.Id == "value");
            var text = Assert.Single(TextBoxes(container), box => box.IsVisible && ReferenceEquals(box.DataContext, value));
            Assert.True(text.Focus());
            Assert.True(editor.IsKeyboardFocusWithin);
            var binding = Assert.IsType<System.Windows.Data.BindingExpression>(text.GetBindingExpression(TextBox.TextProperty));
            var preview = Assert.IsType<ListBox>(window.FindName("PreviewFiles"));
            var newValue = pendingEdit ? "System.FileName" : "manually previewed value";
            text.SetCurrentValue(TextBox.TextProperty, newValue);
            Assert.Equal(pendingEdit, binding.IsDirty);
            Assert.Equal(pendingEdit ? original.Value : newValue, value.Value);

            System.Collections.IEnumerable? previewRows = null;
            if (!pendingEdit)
            {
                ClickMenu(window, "Preview");
                PumpUntil(() => preview.Items.Count > 0, TimeSpan.FromSeconds(3));
                previewRows = preview.ItemsSource;
            }
            Assert.Same(text, Keyboard.FocusedElement);

            var ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var cancel = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                try
                {
                    Assert.Equal("Close Project", dialog.Title);
                    var button = Assert.IsType<Button>(dialog.FindName("CancelAction"));
                    var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
                    Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(
                        peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.False(dialog.IsVisible);
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            try { ClickMenu(window, "Close"); } // Same action as Ctrl+W, without moving keyboard focus.
            finally { if (cancel.Status == DispatcherOperationStatus.Pending) cancel.Abort(); }

            Assert.Equal(DispatcherOperationStatus.Completed, cancel.Status);
            cancel.Task.GetAwaiter().GetResult();
            Assert.Same(edited, window.DataContext);
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Equal(newValue, value.Value);
            if (!pendingEdit)
                Assert.Same(previewRows, preview.ItemsSource);
        }
        finally
        {
            if (edited is not null && ReferenceEquals(edited, window.DataContext))
                ClickMenu(window, "Save");
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConfirmedCloseLocksEditingUntilTheWatcherDrains(bool quitting) => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-close-drain-");
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000
        };
        var closed = false;
        var needsSaveForCleanup = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            var path = Path.Combine(fixture.FullName, "Watched.ndir");
            var inbox = fixture.CreateSubdirectory("Inbox");
            var graph = new WorkflowGraph();
            graph.Add("watch-folder").Fields.Single(field => field.Definition.Id == "value").Value = inbox.FullName;
            ProjectFile.Save(path, graph, new(AutomaticPreview: false));
            window.OpenProject(path);
            window.Show();
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            var tab = tabs.SelectedItem;
            var watched = window.DataContext;
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var toggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            var run = Assert.IsType<Button>(window.FindName("RunProjectButton"));
            var title = Assert.IsType<TextBlock>(window.FindName("PreviewTitle"));
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => title.Text.StartsWith("Watching", StringComparison.Ordinal), TimeSpan.FromSeconds(3));
            Assert.True(editor.IsEnabled);
            Assert.True(toggle.IsEnabled);
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // Dirty the saved tab without stopping the watcher.
            needsSaveForCleanup = true;

            Decide("CancelAction");
            Assert.False(closed);
            Assert.Same(watched, window.DataContext);
            Assert.True(editor.IsEnabled);
            Assert.True(toggle.IsEnabled);
            Assert.True(toggle.IsChecked);
            Assert.Contains("Watching", title.Text);

            Decide("SecondaryAction");
            needsSaveForCleanup = false;
            Assert.False(closed);
            Assert.Same(watched, window.DataContext);
            Assert.False(editor.IsEnabled);
            Assert.False(toggle.IsEnabled);

            if (!quitting)
            {
                tabs.SelectedIndex = 0;

                Assert.True(editor.IsEnabled);
                Assert.True(toggle.IsEnabled);
                tabs.SelectedItem = tab;
                Assert.False(editor.IsEnabled);
                Assert.False(toggle.IsEnabled);
            }

            PumpUntil(() => quitting ? closed : !tabs.Items.Contains(tab), TimeSpan.FromSeconds(3));
            if (!quitting)
            {
                Assert.True(editor.IsEnabled);
                Assert.True(toggle.IsEnabled);
            }
            Assert.False(ProjectFile.Load(path).Options.AutomaticPreview);

            void Decide(string buttonName)
            {
                var ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                var frame = new DispatcherFrame();
                var choose = window.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var dialog = ModalTestWindow.GetMessageDialog(window, ownerHandle);
                        try { Assert.IsType<Button>(dialog.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                        finally { if (dialog.IsVisible) dialog.Close(); }
                    }
                    finally
                    {
                        // Stop the outer pump after the decision but before the worker completion is delivered.
                        if (quitting)
                            window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => frame.Continue = false);
                    }
                }, DispatcherPriority.ApplicationIdle);
                ClickMenu(window, quitting ? "Quit" : "Close");
                if (quitting)
                    Dispatcher.PushFrame(frame);
                Assert.True(choose.Task.IsCompleted);
                choose.Task.GetAwaiter().GetResult();
            }
        }
        finally
        {
            if (!closed)
            {
                if (needsSaveForCleanup)
                    ClickMenu(window, "Save");
                window.Close();
                PumpUntil(() => closed, TimeSpan.FromSeconds(3));
            }
            fixture.Delete(recursive: true);
        }
    });

    private static async Task RunOnSta(Action action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { action(); completed.SetResult(); }
            catch (Exception error) { completed.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        if (condition())
            return;
        var elapsed = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => { if (condition() || elapsed.Elapsed >= timeout) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition());
    }

    [Fact]
    public Task ExplicitSaveCommitsTheFocusedPropertyNameButAutosaveDoesNot() => RunOnSta(() =>
    {
        var fixture = Directory.CreateTempSubdirectory("nodedir-focused-save-");
        var window = new MainWindow { ShowInTaskbar = false };
        try
        {
            var path = Path.Combine(fixture.FullName, "Draft.ndir");
            var graph = new WorkflowGraph();
            var original = graph.Add("read-property", new Point(100, 90));
            original.Value = "System.Size";
            ProjectFile.Save(path, graph, new(Autosave: true, AutomaticPreview: false));
            window.Show();
            window.OpenProject(path);

            var edited = Assert.IsType<WorkflowGraph>(window.DataContext);
            var node = Assert.Single(edited.Nodes);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            window.UpdateLayout();
            var container = Assert.IsType<ItemContainer>(editor.ItemContainerGenerator.ContainerFromItem(node));
            var value = node.Fields.Single(field => field.Definition.Id == "value");
            var text = Assert.Single(TextBoxes(container), box => box.IsVisible && ReferenceEquals(box.DataContext, value));
            var attribute = node.Fields.Single(field => field.Definition.Id == "attribute");
            var attributeText = Assert.Single(TextBoxes(container), box => box.IsVisible && ReferenceEquals(box.DataContext, attribute));
            attributeText.SetCurrentValue(TextBox.TextProperty, "Bytes");
            Assert.Equal("Bytes", attribute.Value); // Give Autosave an already-committed change to write.
            Assert.True(text.Focus());
            var binding = Assert.IsType<System.Windows.Data.BindingExpression>(text.GetBindingExpression(TextBox.TextProperty));
            text.SetCurrentValue(TextBox.TextProperty, "System.FileName");
            Assert.True(binding.IsDirty);
            Assert.Equal("System.Size", value.Value);

            typeof(MainWindow).GetMethod("AutosaveDue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, null);
            var autosaved = Assert.Single(ProjectFile.Load(path).Graph.Nodes);
            Assert.Equal("Bytes", autosaved.Fields.Single(field => field.Definition.Id == "attribute").Value);
            Assert.Equal("System.Size", autosaved.Value);
            Assert.True(binding.IsDirty);
            Assert.Same(text, Keyboard.FocusedElement);

            ClickMenu(window, "Save"); // Same action as Ctrl+S without injecting native keyboard input.
            Assert.Same(text, Keyboard.FocusedElement);
            Assert.Equal("System.FileName", Assert.Single(ProjectFile.Load(path).Graph.Nodes).Value);
        }
        finally
        {
            Keyboard.ClearFocus();
            ClickMenu(window, "Save");
            window.Close();
            fixture.Delete(recursive: true);
        }
    });

    private static IEnumerable<TextBox> TextBoxes(DependencyObject parent)
    {
        if (parent is TextBox text) yield return text;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var descendant in TextBoxes(System.Windows.Media.VisualTreeHelper.GetChild(parent, i)))
                yield return descendant;
    }

    private static void ClickMenu(MainWindow window, string tag) =>
        Assert.IsType<Menu>(window.FindName("MainMenu")).Items.OfType<MenuItem>()
            .SelectMany(item => item.Items.OfType<MenuItem>()).Single(item => Equals(item.Tag, tag))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static void VerifyCrossProjectPaste()
    {
        var fixture = Directory.CreateTempSubdirectory("clipboard-paths-");
        var window = new MainWindow();
        try
        {
            var source = fixture.CreateSubdirectory("source");
            var target = fixture.CreateSubdirectory("target");
            File.WriteAllText(Path.Combine(source.CreateSubdirectory("data").FullName, "source.txt"), "source");
            File.WriteAllText(Path.Combine(target.CreateSubdirectory("data").FullName, "target.txt"), "target");
            var sourcePath = Path.Combine(source.FullName, "source.ndir");
            var targetPath = Path.Combine(target.FullName, "target.ndir");
            var graph = new WorkflowGraph();
            var concat = graph.Add("concat");
            concat.Value = "da";
            concat.Fields.Single(field => field.Definition.Id == "right").Value = "ta";
            var goTo = graph.Add("goto");
            Assert.True(graph.Connect(concat.Output, goTo.ValuePort));
            ProjectFile.Save(sourcePath, graph, new(AutomaticPreview: false), source.FullName);
            ProjectFile.Save(targetPath, new WorkflowGraph(), new(AutomaticPreview: false), target.FullName);

            window.OpenProject(sourcePath);
            var current = Assert.IsType<WorkflowGraph>(window.DataContext);
            var results = current.Capture(source.FullName, pathBase: source.FullName)();
            Assert.Equal("source.txt", Path.GetFileName(Assert.Single(results[current.Nodes[1]].Files)));
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            var selection = editor.SelectedItems;
            Assert.NotNull(selection);
            foreach (var card in current.Nodes)
                selection.Add(card);
            ClickMenu(window, "Copy");

            window.OpenProject(targetPath);
            ClickMenu(window, "Paste");
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Contains("computed folder paths", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            var receiving = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.Empty(receiving.Nodes);
            Assert.Empty(receiving.Links);
        }
        finally
        {
            // The red case inserts nodes; avoid a Save Changes dialog during cleanup.
            var tabs = Assert.IsType<ListBox>(window.FindName("ProjectTabs"));
            foreach (var tab in tabs.Items.Cast<object>())
                tab.GetType().GetMethod("MarkSaved")!.Invoke(tab, ["fixture"]);
            window.Close();
            fixture.Delete(recursive: true);
        }
    }
}
