using System.Collections.Specialized;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Nodify;
using Nodify.Events;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private Connector? _pendingWire;

    private void ConfigurePendingWires()
    {
        Editor.AddHandler(Connector.PendingConnectionStartedEvent, new PendingConnectionEventHandler((_, e) =>
        {
            if (!e.Canceled && e.OriginalSource is Connector connector && connector != _pendingWire)
            {
                CancelPendingWire();
                _pendingWire = connector;
            }
        }), handledEventsToo: true);
        Editor.AddHandler(Connector.PendingConnectionCompletedEvent, new PendingConnectionEventHandler((_, e) =>
        {
            if (e.OriginalSource == _pendingWire)
                _pendingWire = null;
        }), handledEventsToo: true);
        Editor.PreviewMouseDown += HandlePendingWireMouseDown;
        Editor.PreviewMouseMove += (_, e) =>
        {
            if (_pendingWire is { IsPendingConnection: true, IsMouseCaptured: false } source)
                source.UpdatePendingConnection(Editor.ViewportLocation + (Vector)e.GetPosition(Editor) / Editor.ViewportZoom);
        };
        Deactivated += (_, _) => CancelPendingWire();
    }

    private void HandlePendingWireMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            CancelPendingWire();
            CancelDeferredPalette();
            return; // Leave the same press available to Nodify's pan gesture.
        }
        if (e.ChangedButton != MouseButton.Left || _pendingWire is not
            { IsPendingConnection: true, IsMouseCaptured: false, DataContext: NodePort { IsOutput: true } from } source)
            return;

        var target = FindConnector(e.OriginalSource);
        if (target is null || !Editor.ActualGestures.Connector.Connect.Matches(target, e))
        {
            CancelPendingWire();
            return; // Background selection and modified gestures (such as Alt-click) are still native.
        }
        if (target == source)
        {
            CancelPendingWire();
            e.Handled = true;
            return;
        }
        if (target.DataContext is NodePort to && _graph.CanConnect(from, to))
            source.EndConnecting(target); // Executes the same bound command as a native drag.
        e.Handled = true; // An invalid port must not start a new wire or drag a node.
    }

    private static Connector? FindConnector(object originalSource)
    {
        for (var current = originalSource as Visual; current is not null; current = VisualTreeHelper.GetParent(current) as Visual)
            if (current is Connector connector)
                return connector;
        return null;
    }

    private bool CancelPendingWire()
    {
        if (_pendingWire is not { } source)
            return false;
        _pendingWire = null;
        var wasPending = source.IsPendingConnection;
        source.CancelConnecting();
        source.ReleaseMouseCapture();
        return wasPending;
    }

    private void CheckPendingOutput(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_pendingWire?.DataContext is NodePort port && !_graph.Nodes.Contains(port.Node))
            CancelPendingWire();
    }

    private static bool OwnsOutput(WorkflowGraph graph, NodePort port) =>
        graph.Nodes.Contains(port.Node) && port.Node.OutputPort(port.Id) == port;
}
