using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nodify;
using Nodify.Interactivity;

namespace NodeDir.Desktop;

public sealed class GraphEditor : NodifyEditor
{
    private bool _explicitFocus;
    private bool _restoringFocus;

    internal void FocusWithoutNavigation(UIElement target)
    {
        _explicitFocus = true;
        try { target.Focus(); }
        finally { _explicitFocus = false; }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        // Nodify can restore a different node when focus enters from a popup. Keep focus on a title when its menu closes.
        if (_explicitFocus || _restoringFocus || e.NewFocus is TextBlock { DataContext: NodeField, ContextMenu: not null })
            return;
        _restoringFocus = true;
        try { base.OnGotKeyboardFocus(e); }
        finally { _restoringFocus = false; }
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        // Nodify normally redirects focus leaving a field back to its card. Let a title's menu take it instead.
        if (e.OldFocus is TextBlock { DataContext: NodeField, ContextMenu: { } menu } && ReferenceEquals(e.NewFocus, menu))
            return;

        base.OnLostKeyboardFocus(e);
    }

    protected override void OnElementFocused(IKeyboardFocusTarget<ItemContainer> target)
    {
        // Keep explicit keyboard navigation, but don't pan on passive focus restoration.
        if (!_restoringFocus && !_explicitFocus)
            base.OnElementFocused(target);
    }
}
