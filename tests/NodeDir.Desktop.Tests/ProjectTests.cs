using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Nodify;

namespace NodeDir.Desktop.Tests;

public sealed class ProjectTests
{
    [Fact]
    public void WatchFolderPlaceholderPreferencesTrimNamesAndCanDisableSamples()
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-watch-prefs-");
        try
        {
            var path = Path.Combine(directory.FullName, "preferences.json");
            Assert.Equal("IMAGE.png, PROGRAM.exe, VIDEO.mp4, AUDIO.mp3, TEXT.txt, CODE.cpp, DOCS.pdf, ARCHIVE.zip", WatchFolderPlaceholderPreferences.Load(path).WatchFolderPlaceholders);
            new WatchFolderPlaceholderPreferences("  custom.png, movie.mp4 ,  ").Save(path);
            Assert.Equal("custom.png, movie.mp4", WatchFolderPlaceholderPreferences.Load(path).WatchFolderPlaceholders);
            new WatchFolderPlaceholderPreferences("").Save(path);
            Assert.Equal("", WatchFolderPlaceholderPreferences.Load(path).WatchFolderPlaceholders);
            var defaults = new WatchFolderPlaceholderPreferences(MaxDebugCacheMiB: 64);
            defaults.Save(path);
            Assert.DoesNotContain("WatchFolderPlaceholders", File.ReadAllText(path));
            Assert.Equal(defaults, WatchFolderPlaceholderPreferences.Load(path));
            File.WriteAllText(path, "{\"WatchFolderPlaceholders\":\"old.txt\"}");
            Assert.Equal(new WatchFolderPlaceholderPreferences("old.txt", 256), WatchFolderPlaceholderPreferences.Load(path));
            new WatchFolderPlaceholderPreferences("new.txt", 64).Save(path);
            Assert.Equal(new WatchFolderPlaceholderPreferences("new.txt", 64), WatchFolderPlaceholderPreferences.Load(path));
            var preferences = new WatchFolderPlaceholderPreferences("new.txt", 64, 10, 800);
            preferences.Save(path);
            Assert.Equal(preferences, WatchFolderPlaceholderPreferences.Load(path));
            (preferences with { AutosaveDelaySeconds = 0, AutoPreviewDelayMilliseconds = 6000 }).Save(path);
            Assert.Equal(new WatchFolderPlaceholderPreferences("new.txt", 64), WatchFolderPlaceholderPreferences.Load(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("{\"FontSize\":\"large\"}")]
    [InlineData("[]")]
    public void PreferencesLoadKeepsOperationalSettingsWhenVisualSchemeHasWrongJsonTypes(string scheme)
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-malformed-scheme-");
        try
        {
            var path = Path.Combine(directory.FullName, "preferences.json");
            File.WriteAllText(path, $$"""
                {"WatchFolderPlaceholders":"custom.txt","MaxDebugCacheMiB":640,"AutosaveDelaySeconds":12,
                 "AutoPreviewDelayMilliseconds":900,"VisualScheme":{{scheme}}}
                """);
            Assert.Equal(new WatchFolderPlaceholderPreferences("custom.txt", 640, 12, 900),
                WatchFolderPlaceholderPreferences.Load(path));
        }
        finally { directory.Delete(recursive: true); }
    }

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
    public void PreferencesSaveDoesNotBypassABusyPathLock()
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-preferences-lock-");
        try
        {
            var path = Path.Combine(directory.FullName, "preferences.json");
            var otherPath = Path.Combine(directory.FullName, "other-preferences.json");
            var initial = new WatchFolderPlaceholderPreferences("initial.txt");
            var theme = VisualScheme.Dark with { FontSize = 16 };
            initial.Save(path);
            using (File.Open(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                initial.Save(otherPath);
                Assert.Equal(initial, WatchFolderPlaceholderPreferences.Load(otherPath));
                Assert.Throws<IOException>(() => initial.SaveVisualScheme(path, theme));
                Assert.Equal(initial, WatchFolderPlaceholderPreferences.Load(path));
            }
            initial.SaveVisualScheme(path, theme);
            Assert.Equal(initial with { VisualScheme = theme }, WatchFolderPlaceholderPreferences.Load(path));
        }
        finally { directory.Delete(recursive: true); }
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
                Assert.Equal(3, root.GetProperty("version").GetInt32());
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void UnsupportedProjectFormatsAndRemovedNodeIdsAreRejected(int version)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-legacy-");
        try
        {
            var path = Path.Combine(folder.FullName, "Legacy.ndir");
            var node = version < 3
                ? """{"kind":"GroupRange","value":"1","end":"9"}"""
                : """{"kind":"group-range","parameters":{"value":"1","end":"9"}}""";
            File.WriteAllText(path, $$$"""
                {"version":{{{version}}},"options":{},"graph":{"nodes":[{{{node}}}],"links":[]}}
                """);

            Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CountedLoopTypesAreRestoredBeforeAttachingSavedWires()
    {
        var directory = Directory.CreateTempSubdirectory("nodedir-loop-project-");
        try
        {
            var graph = new WorkflowGraph();
            var second = graph.AddLoop(NodePaletteCatalog.ForLoop, default);
            var secondEnd = graph.Nodes[2];
            var first = graph.AddLoop(NodePaletteCatalog.ForLoop, default);
            var firstEnd = graph.Nodes[5];
            var number = graph.Add(NodeKind.Variable);
            number.Value = "7";
            number.VariableType = PortType.Number;
            Assert.True(graph.Connect(number.Output, first.ValuePort));
            Assert.True(graph.Connect(first.Output, firstEnd.Input));
            Assert.True(graph.Connect(firstEnd.Output, second.ValuePort));
            Assert.True(graph.Connect(second.Output, secondEnd.Input));
            var add = graph.Add("add");
            Assert.True(graph.Connect(secondEnd.Output, add.ValuePort));
            var saved = graph.CaptureData();
            var file = Path.Combine(directory.FullName, "loop.ndir");
            Core.ProjectFile.Save(file, saved with { Links = saved.Links.Reverse().ToArray() }, new(), directory.FullName);
            var reopened = ProjectFile.Load(file).Graph;
            Assert.Equal(saved.Links.Reverse(), reopened.CaptureData().Links);
            Assert.Equal(PortType.Number, reopened.Nodes[2].Output.Type);
            Assert.Equal("7", reopened.Capture(directory.FullName)()[reopened.Nodes[7]].Scalar);
            Assert.True(reopened.Remove(reopened.Links.Last()));
            Assert.Equal(PortType.String, reopened.Nodes[2].Output.Type);
            Assert.DoesNotContain(reopened.Links, wire => wire.To.Node == reopened.Nodes[7]);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void PastingASelectionCopiesOnlyItsInternalLinksAndOffsetsTheNodes()
    {
        var source = new WorkflowGraph();
        var folder = source.Add(NodeKind.GoTo);
        var extensionFilter = source.Add(NodeKind.FilterByExtension);
        var sort = source.Add(NodeKind.Sort);
        source.Connect(folder.Output, extensionFilter.Input);
        source.Connect(extensionFilter.Output, sort.Input);
        var dest = new WorkflowGraph();

        var pasted = source.CaptureData([extensionFilter, sort]).Insert(dest, new Vector(20, 40));
        Assert.Equal(new Point(20, 40), pasted[0].Location);
        Assert.NotSame(extensionFilter, pasted[0]);
        var link = Assert.Single(dest.Links);
        Assert.Same(pasted[0], link.From.Node);
        Assert.Same(pasted[1], link.To.Node);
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

    [Theory]
    [InlineData("compare", PortType.Boolean, "variable")]
    [InlineData("select-range", PortType.Files, "file-set-operations")]
    [InlineData("group-by-attribute", PortType.FileGroups, "group-set-operations")]
    public void OmittedCountedLoopSourcesUseUnconfiguredPlaceholders(string sourceKind, PortType type, string placeholder)
    {
        var graph = new WorkflowGraph();
        var source = graph.Add(sourceKind);
        var start = graph.AddLoop(NodePaletteCatalog.ForLoop, default);
        var end = graph.Nodes.Last();
        Assert.True(graph.Connect(source.Output, start.ValuePort));
        Assert.True(graph.Connect(start.Output, end.Input));
        var data = graph.CaptureClipboardData(graph.IncludeSelectedLoopBodies([start]));
        data.Validate();

        var pasted = new WorkflowGraph();
        var inserted = data.Insert(pasted, default);
        Assert.Equal(placeholder, inserted[3].Definition.Id);
        Assert.Equal(type, inserted[2].Output.Type);
        Assert.NotNull(pasted.Capture(Environment.CurrentDirectory)()[inserted[2]].Error);
    }

    [Theory]
    [InlineData("CopyNodes")]
    [InlineData("DeleteSelection")]
    public Task BoundaryCommandsReportAnInvalidScopeWithoutMutatingIt(string method) => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var start = graph.AddLoop(NodePaletteCatalog.ForEachFile, default);
            var subnet = graph.AddSaved(SubnetTemplate.Move(), default);
            subnet.Network!.AddLoop(NodePaletteCatalog.ForLoop, default);
            // Inject a stale invalid scope by bypassing the normal authoring guard.
            Assert.True(graph.Connect(start.Output, subnet.Input, validateScope: false));
            var before = graph.CaptureData();
            Assert.Throws<InvalidDataException>(() => before.Validate());
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(start);
            typeof(MainWindow).GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, method == "CopyNodes" ? [false] : []);

            Assert.Contains("Nested or overlapping loops are not supported", Assert.IsType<Run>(window.FindName("ErrorBannerMessage")).Text);
            Assert.Equal(before.Nodes.Length, graph.Nodes.Count);
            Assert.Equal(before.Links, graph.CaptureData().Links);
            Assert.Contains(start, editor.SelectedItems.OfType<NodeCard>());
            Assert.False(Assert.IsType<MenuItem>(window.FindName("UndoMenu")).IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CrossProjectPasteRejectsComputedFoldersWithoutInsertingNodes() => RunOnSta(VerifyCrossProjectPaste);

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
            split.Value = "Attribute == local";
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
            Assert.Equal("Attribute == local", reopenedSplit.Value);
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
    public Task ThrowMessageRestoresItsInferredTypeAndPreservesFolderPathOnSaveAs() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-notice-path-");
        try
        {
            var graph = new WorkflowGraph();
            var path = graph.Add("variable");
            path.Value = "destination";
            var first = graph.Add("throw-message");
            var second = graph.Add("throw-message");
            var create = graph.Add("create-folder");
            Assert.True(graph.Connect(path.Output, first.Input));
            Assert.True(graph.Connect(first.Output, second.Input));
            Assert.True(graph.Connect(second.Output, create.ValuePort));
            var port = second.Output;
            path.VariableType = Core.PortType.Number;
            Assert.Same(port, second.Output);
            Assert.Equal(Core.PortType.Number, second.Output.Type);
            Assert.Equal(2, graph.Links.Count);
            path.VariableType = Core.PortType.String;
            Assert.Equal(Core.PortType.String, second.Output.Type);
            Assert.True(graph.Connect(second.Output, create.ValuePort));
            var originalFolder = folder.CreateSubdirectory("original");
            var saved = Path.Combine(folder.FullName, "notice.ndir");
            ProjectFile.Save(saved, graph, new(), originalFolder.FullName);
            var reopened = ProjectFile.Load(saved).Graph;
            Assert.Equal(Path.Combine(originalFolder.FullName, "destination"), reopened.Nodes[0].Value);
            Assert.Equal(3, reopened.Links.Count);
            var number = reopened.Add("variable");
            number.VariableType = Core.PortType.Number;
            Assert.True(reopened.Connect(number.Output, reopened.Nodes[1].Input));
            ProjectFile.Save(saved, reopened, new());
            reopened = ProjectFile.Load(saved).Graph;
            Assert.Equal(Core.PortType.Number, reopened.Nodes[2].Output.Type);
            var receiver = reopened.Add("add");
            Assert.True(reopened.Connect(reopened.Nodes[2].Output, receiver.ValuePort));
            var clipboard = reopened.CaptureClipboardData([reopened.Nodes[1], reopened.Nodes[2], receiver]);
            clipboard.Validate();
            Assert.Single(clipboard.Links); // The external Number supplier was not copied.
            Assert.True(reopened.Disconnect(reopened.Nodes[1].Input));
            Assert.Equal(Core.PortType.String, reopened.Nodes[2].Output.Type);
        }
        finally { folder.Delete(recursive: true); }
    });

    [Fact]
    public Task ThrowMessageRunQueuesStyledNoticesButAutoPreviewDoesNotShowABanner() => RunOnSta(() =>
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-notice-banner-");
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            var saved = Path.Combine(folder.FullName, "notice.ndir");
            var graph = new WorkflowGraph();
            var values = new[] { "first notice", "second notice", "third notice" };
            for (var i = 0; i < values.Length; i++)
            {
                var node = graph.Add("throw-message", new Point(i * 240, 0));
                node.SetParameters(new Dictionary<string, string> { ["severity"] = i.ToString(), ["message"] = values[i] });
            }
            ProjectFile.Save(saved, graph, new(AutomaticPreview: true));
            window.Show();
            window.OpenProjects([saved]);
            var opened = Assert.IsType<WorkflowGraph>(window.DataContext);
            Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor")).SelectedItems!.Add(opened.Nodes[1]);
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            var text = Assert.IsType<TextBlock>(banner.Child);
            var message = Assert.IsType<Run>(window.FindName("ErrorBannerMessage"));
            var preview = Assert.IsType<TextBlock>(window.FindName("PreviewMessage"));
            var auto = Assert.IsAssignableFrom<System.Windows.Controls.Primitives.ToggleButton>(window.FindName("AutomaticPreviewToggle"));
            if (auto.IsChecked != true)
            {
                auto.IsChecked = true;
                auto.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            PumpUntil(() => preview.Text.Contains("WARNING: second notice", StringComparison.Ordinal), TimeSpan.FromSeconds(6));
            Assert.Equal(Visibility.Collapsed, banner.Visibility);

            Assert.IsType<Button>(window.FindName("RunProjectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            VerifyNotice("first notice", "", "#FF5D9A6C", "#FF222722");
            VerifyNotice(" second notice", "WARNING:", "#FFC5A858", "#FF2B2820");
            VerifyNotice(" third notice", "ERROR:", "#FFA75D5D", "#FF272222");
            Assert.Contains("Node errors: 1", preview.Text);
            Assert.Contains(NodePaletteCatalog.Folders.Single(folder => folder.Name == "Utilities").Nodes, node => node.Id == "throw-message");
            Assert.DoesNotContain(NodePaletteCatalog.Folders.Single(folder => folder.Name == "Conditional").Nodes, node => node.Id == "throw-message");
            Assert.NotNull(window.TryFindResource("NodeIcon.throw-message"));

            void VerifyNotice(string body, string prefix, string stroke, string background)
            {
                PumpUntil(() => message.Text == body, TimeSpan.FromSeconds(6));
                Assert.Equal(Visibility.Visible, banner.Visibility);
                Assert.False(banner.IsHitTestVisible);
                Assert.Equal(VerticalAlignment.Bottom, banner.VerticalAlignment);
                Assert.Equal(stroke, banner.BorderBrush.ToString());
                Assert.Equal(background, banner.Background.ToString());
                var label = Assert.IsType<Run>(text.Inlines.FirstInline);
                Assert.Equal(prefix, label.Text);
                Assert.Equal(FontWeights.Bold, label.FontWeight);
            }
        }
        finally { window.Close(); folder.Delete(recursive: true); }
    });

    [Fact]
    public Task RejectedCollapseShowsANonModalErrorBanner() => RunOnSta(() =>
    {
        var window = new MainWindow();
        try
        {
            // Check the in-app surface before invoking the command, so a modal regression
            // on the original implementation cannot leave this test waiting for input.
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            Assert.Equal(Visibility.Collapsed, banner.Visibility);
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var branch = graph.Add("branch");
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(branch);
            var expected = Assert.Throws<InvalidDataException>(() => graph.Collapse([branch])).Message;
            ClickMenu(window, "Collapse");

            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal(VerticalAlignment.Bottom, banner.VerticalAlignment);
            Assert.False(banner.IsHitTestVisible);
            Assert.Equal("#FFA75D5D", banner.BorderBrush.ToString());
            Assert.Equal("#FF272222", banner.Background.ToString());
            var text = Assert.IsType<TextBlock>(banner.Child);
            Assert.Collection(text.Inlines,
                prefix =>
                {
                    var label = Assert.IsType<Run>(prefix);
                    Assert.Equal("ERROR:", label.Text);
                    Assert.Equal(FontWeights.Bold, label.FontWeight);
                },
                message => Assert.Equal(" " + expected, Assert.IsType<Run>(message).Text));
            Assert.Same(branch, Assert.Single(graph.Nodes));
        }
        finally { window.Close(); }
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
    public Task RepeatedErrorsRestartTheBannerLifetime() => RunOnSta(() =>
    {
        var window = new MainWindow
        {
            ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            var banner = Assert.IsType<Border>(window.FindName("ErrorBanner"));
            var graph = Assert.IsType<WorkflowGraph>(window.DataContext);
            var editor = Assert.IsAssignableFrom<NodifyEditor>(window.FindName("Editor"));
            editor.SelectedItems!.Add(graph.Add("branch"));

            ClickMenu(window, "Collapse");
            Assert.True(banner.HasAnimatedProperties);
            PumpUntil(() => banner.Opacity == 1, TimeSpan.FromSeconds(2));
            var elapsed = Stopwatch.StartNew();
            PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2));
            ClickMenu(window, "Collapse");

            // Check after the first notification would have expired, while the second is still holding.
            PumpUntil(() => elapsed.Elapsed >= TimeSpan.FromSeconds(3.45), TimeSpan.FromSeconds(3));
            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal(1, banner.Opacity);
            PumpUntil(() => banner.Opacity is > 0 and < 1, TimeSpan.FromSeconds(2));
            PumpUntil(() => banner.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(2));
            Assert.False(banner.HasAnimatedProperties);
        }
        finally { window.Close(); }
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
            Assert.Equal(new[] { "graph", "options", "version" }, document.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(3, document.RootElement.GetProperty("version").GetInt32());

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

        static IEnumerable<TextBox> TextBoxes(DependencyObject parent)
        {
            if (parent is TextBox text) yield return text;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var descendant in TextBoxes(System.Windows.Media.VisualTreeHelper.GetChild(parent, i)))
                    yield return descendant;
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
