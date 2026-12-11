using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private sealed record SubnetFrame(WorkflowGraph Parent, NodeCard Subnet, Point Viewport, double Zoom);
    private sealed record ParameterMenuContext(NodeField Field, bool CanPromote);

    private void OpenSubnetOnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not FrameworkElement { DataContext: NodeCard node })
            return;
        for (var current = e.OriginalSource as Visual; current is not null && current != sender; current = VisualTreeHelper.GetParent(current) as Visual)
            if (current is TextBoxBase or ButtonBase or ComboBox or Nodify.Connector)
                return;
        if (EnterSubnet(node))
            e.Handled = true;
    }

    private bool EnterSubnet(NodeCard? node)
    {
        if (_running || _active is not { } tab || node?.Network is null || !_graph.Nodes.Contains(node))
            return false;
        tab.Subnets.Add(new(_graph, node, Editor.ViewportLocation, Editor.ViewportZoom));
        ShowCanvas(null, default, 1);
        if (Editor.ActualWidth > 0)
            Editor.FitToScreen();
        return true;
    }

    private void BackFromSubnet(object sender, RoutedEventArgs e) => LeaveSubnet();

    private bool LeaveSubnet()
    {
        if (_running || _active is not { Subnets.Count: > 0 } tab)
            return false;
        var frame = tab.Subnets[^1];
        tab.Subnets.RemoveAt(tab.Subnets.Count - 1);
        ShowCanvas(frame.Subnet, frame.Viewport, frame.Zoom);
        return true;
    }

    private void ShowCanvas(NodeCard? selected, Point viewport, double zoom)
    {
        ResetEditGrouping();
        _switching = true;
        try
        {
            _selectionOrder.Clear();
            _selectedNodes.Clear();
            _selectedLinks.Clear();
            BindCanvas();
            Editor.SelectedItem = selected;
            if (selected is not null)
                _selectionOrder.Add(selected);
            Editor.ViewportZoom = zoom;
            Editor.ViewportLocation = viewport;
        }
        finally { _switching = false; }
        UpdateSubnetNavigation();
        ShowPreview();
        Editor.Focus();
    }

    private void UpdateSubnetNavigation()
    {
        var frames = _active?.Subnets;
        SubnetNavigation.Visibility = frames is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        SubnetBreadcrumb.Text = frames is null ? "" : string.Join(" / ", frames.Select(f => f.Subnet.Definition.Name));
    }

    private void CollapseSelection()
    {
        var nodes = SelectedNodes();
        if (nodes.Length == 0)
            return;
        try
        {
            var before = CaptureEdit();
            var subnet = _graph.Collapse(nodes);
            Editor.SelectedItem = subnet;
            CommitEdit(before);
        }
        catch (InvalidDataException error) { ReportError("Collapse into Subnet", error); }
    }

    private bool CanPromote(NodeField field) => !_running && !CloseEditsLocked && _active is not null && field.Port.Node.Definition.Id != GraphPorts.Input &&
        field.Definition.Connectable && !field.Definition.AcceptsAnyValueType && field.Port.IsEditable;

    private void ParameterMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu, DataContext: NodeField field })
            menu.DataContext = new ParameterMenuContext(field, CanPromote(field));
    }

    private void ParameterRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Keep Nodify's right-drag pan from taking capture from the parameter title.
        if (sender is FrameworkElement { ContextMenu: not null, DataContext: NodeField })
            e.Handled = true;
    }

    private void ParameterRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu, DataContext: NodeField field } label)
            return;
        menu.DataContext = new ParameterMenuContext(field, CanPromote(field));
        menu.PlacementTarget = label;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void CopyParameterName(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ParameterMenuContext { Field: var field } })
            return;
        // Use the title's source label; the UI's uppercasing hides camel-case word boundaries.
        try { _copyParameterName(Core.ParameterReferences.Name(field.Definition.Label)); }
        catch (ExternalException error) { ReportError("Copy Parameter Name", error); }
    }

    private void PromoteParameter(object sender, RoutedEventArgs e) => PromoteFromMenu(sender, askForName: false);

    private void PromoteParameterWithName(object sender, RoutedEventArgs e) => PromoteFromMenu(sender, askForName: true);

    private void PromoteFromMenu(object sender, bool askForName)
    {
        if (_active is not { } tab ||
            sender is not MenuItem { DataContext: ParameterMenuContext { Field: var field } } || !CanPromote(field))
            return;
        string? name = null;
        if (askForName)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "Parameter name" });
            var input = new TextBox { Text = field.Definition.Label, Margin = new Thickness(0, 4, 0, 8) };
            input.SetResourceReference(StyleProperty, "DialogInput");
            panel.Children.Add(input);
            var dialog = new SettingsDialog(this, "Promote Parameter", new Border { Child = panel, Padding = new Thickness(16) }, 300);
            dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(input.Text))
                return;
            name = input.Text.Trim();
        }
        try
        {
            var before = CaptureEdit();
            if (tab.Subnets.Count == 0) _graph.PromoteRoot(field, name);
            else
            {
                var frame = tab.Subnets[^1];
                frame.Parent.Promote(frame.Subnet, field.Port, name);
            }
            CommitEdit(before);
        }
        catch (InvalidDataException error) { ReportError("Promote Parameter", error); }
    }

    private NodeCard? CreateBoundary(string kind, Point location)
    {
        var label = new TextBox { Text = kind == GraphPorts.Input ? "Input" : "Output", Margin = new Thickness(0, 4, 0, 8) };
        var type = new ComboBox
        {
            ItemsSource = Enum.GetValues<PortType>(), SelectedItem = PortType.Files,
            Margin = new Thickness(0, 4, 0, 0), MinHeight = 28, MaxDropDownHeight = 240
        };
        label.SetResourceReference(StyleProperty, "DialogInput");
        // Match the Visual Scheme chooser without replacing WPF's native dropdown template.
        type.SetResourceReference(ItemsControl.ItemTemplateProperty, "SchemeChoiceLabel");
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Port label" });
        panel.Children.Add(label);
        panel.Children.Add(new TextBlock { Text = "Port type" });
        panel.Children.Add(type);
        return new SettingsDialog(this, kind == GraphPorts.Input ? "Add Input" : "Add Output",
            new Border { Child = panel, Padding = new Thickness(16) }, 300, initialFocus: label).ShowDialog() == true &&
            type.SelectedItem is PortType value && !string.IsNullOrWhiteSpace(label.Text)
            ? _graph.AddBoundary(kind, label.Text.Trim(), value, location) : null;
    }

    private void SaveSubnet()
    {
        var subnet = LastSelectedNode is { Network: not null } selected ? selected : _active?.Subnets.LastOrDefault()?.Subnet;
        if (subnet is null)
            return;
        var dialog = new SaveFileDialog { Filter = ProjectFilter, DefaultExt = ".ndir", AddExtension = true, OverwritePrompt = true,
            FileName = subnet.Definition.Name };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            if (!string.Equals(Path.GetExtension(dialog.FileName), ".ndir", StringComparison.OrdinalIgnoreCase) || FindProject(dialog.FileName) is not null)
                throw new InvalidDataException("Choose a .ndir file that is not open in NodeDir.");
            ExportSubnet(dialog.FileName, subnet, ProjectFolder(_active));
        }
        catch (Exception error) when (IsDocumentError(error)) { ReportError("Save Subnet", error); }
    }

    internal static void ExportSubnet(string path, NodeCard subnet, string pathBase)
    {
        var saved = subnet.CaptureNode() with { X = 0, Y = 0 };
        Core.ProjectFile.Save(path, new([saved], []), new(), pathBase, preserveAlias: false, subnetExport: true);
    }

    private void AddSubnet()
    {
        if (_active is not { } tab)
            return;
        var dialog = new OpenFileDialog { Filter = ProjectFilter };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            var before = CaptureEdit();
            Editor.SelectedItem = ImportSubnet(dialog.FileName, _graph, Editor.ViewportLocation + new Vector(48, 80), ProjectFolder(tab));
            // Importing a file is not consent to evaluate the paths it contains.
            tab.PreviewAuthorized = false;
            tab.ImportContext = Guid.NewGuid();
            CommitEdit(before);
        }
        catch (Exception error) when (IsDocumentError(error)) { ReportError("Add Subnet", error); }
    }

    internal static NodeCard ImportSubnet(string path, WorkflowGraph graph, Point location, string targetBase)
    {
        var (data, _, sourceFolder) = Core.ProjectFile.Load(path);
        if (data.Nodes is not [ { Kind: GraphPorts.Subnet } saved ] || data.Links.Length != 0)
            throw new InvalidDataException("Choose a standalone file created with Save Subnet.");
        var working = Core.ProjectFile.ResolveWorkingPaths(data, sourceFolder, depth: graph.Depth, targetBase: targetBase);
        return graph.AddSaved(working.Nodes[0] with { X = location.X, Y = location.Y }, default);
    }
}
