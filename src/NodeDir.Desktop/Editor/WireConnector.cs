using System.Windows;
using System.Windows.Input;
using Nodify;
using Nodify.Interactivity;

namespace NodeDir.Desktop;

public sealed class WireConnector : Connector
{
    public WireConnector()
    {
        // Nodify's toggled mode requires a second click even after a full drag and holds
        // mouse capture the whole time. Reuse its drag state, but let a click leave the wire loose.
        InputProcessor.Clear();
        InputProcessor.AddHandler(new ConnectorState.Disconnect(this));
        InputProcessor.AddHandler(new ClickOrDrag(this));
        InputProcessor.AddHandler(new ConnectorState.Default(this));
    }

    private sealed class ClickOrDrag(Connector connector) : ConnectorState.Connecting(connector)
    {
        private Point? _press;

        protected override bool IsToggle => false;

        protected override void OnBegin(InputEventArgs e)
        {
            PositionElement = (IInputElement?)Element.Editor ?? Element;
            _press = e is MouseButtonEventArgs { ChangedButton: MouseButton.Left } mouse &&
                Element.DataContext is NodePort { IsOutput: true } ? mouse.GetPosition(PositionElement) : null;
            base.OnBegin(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!IsClick(e))
                _press = null;
            base.OnMouseMove(e);
        }

        protected override void OnEnd(InputEventArgs e)
        {
            if (e.RoutedEvent == LostMouseCaptureEvent)
                Element.CancelConnecting();
            else if (e is not MouseButtonEventArgs mouse || !IsClick(mouse))
                base.OnEnd(e);
            // On a click, Nodify releases capture, but its pending connection remains visible.
            _press = null;
        }

        private bool IsClick(MouseEventArgs e) => _press is { } press &&
            Math.Abs(e.GetPosition(PositionElement).X - press.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(e.GetPosition(PositionElement).Y - press.Y) < SystemParameters.MinimumVerticalDragDistance;
    }
}
