using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private bool _closingDebug;
    private bool _readyToClose;

    private void ConfigureRunOptions()
    {
        var menu = RunOptionsButton.ContextMenu;
        menu.PlacementTarget = RunOptionsButton;
        RunOptionsButton.Resources[SystemParameters.MenuPopupAnimationKey] = PopupAnimation.None;
        menu.Opened += (_, _) =>
        {
            RunOptionsButton.Tag = "RunOptionsOpen";
            RunSplitFrame.CornerRadius = new CornerRadius(5, 5, 0, 5);
            if (SystemParameters.ClientAreaAnimation &&
                menu.Template.FindName("RunMenuPlate", menu) is Border plate)
            {
                var slide = new TranslateTransform();
                plate.RenderTransform = slide;
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-plate.ActualHeight, 0,
                    TimeSpan.FromMilliseconds(190)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
            }
        };
        menu.Closed += (_, _) =>
        {
            RunOptionsButton.Tag = null;
            RunSplitFrame.CornerRadius = new CornerRadius(5);
        };
        menu.CustomPopupPlacementCallback = (_, arrow, _) =>
            [new CustomPopupPlacement(new Point(0, arrow.Height - 1), PopupPrimaryAxis.Horizontal)];
    }

    private async void OpenRunOptions(object sender, RoutedEventArgs e)
    {
        if (!RunOptionsButton.IsEnabled || RunOptionsButton.ContextMenu is not { } menu)
            return;
        if (_active?.Journal is not null)
        {
            await ToggleDebug();
            return;
        }
        menu.IsOpen = true;
    }

    private void RunOptionsMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_active?.Journal is not null)
            e.Handled = true;
    }

    private MenuItem DebugMenuItem => (MenuItem)RunOptionsButton.ContextMenu.Items[0];

    private async void DebugMenuClicked(object sender, RoutedEventArgs e) => await ToggleDebug();

    private async Task ToggleDebug()
    {
        if (_active is not { } tab || _closingDebug || _running || _dragEdit is not null || tab.DebugRestoring || tab.Closing)
        {
            ShowPreview();
            return;
        }
        if (tab.Journal is not null)
        {
            if (await RestoreDebug(tab)) tab.Journal = null;
        }
        else if (_projects.Any(other => other.Journal is not null || other.Watcher is not null))
        {
            ReportDebugFailure(tab, "Stop other watchers and disable Debug Mode in the other project before enabling it here.");
        }
        else
        {
            // Arming establishes an empty transaction. Actual writer operands capture
            // their before-state on first touch, including dynamically resolved inputs.
            tab.Journal = new DebugFileJournal(_watchFolderPlaceholderPreferences.MaxDebugCacheMiB * 1024L * 1024);
            tab.DebugError = null;
        }
        ShowPreview();
    }

    private void UpdateDebugControls(ProjectTab? tab)
    {
        var enabled = tab?.Journal is not null;
        var error = tab?.DebugError;
        var showIndicator = enabled || error is not null;
        var brush = (Brush)FindResource(error is null ? "DebugStatusText" : "DebugErrorText");
        PreviewDebugStatus.Text = error is null ? "Debug Mode is active" : $"Debug Mode error: {error}";
        PreviewDebugStatus.Foreground = RunDebugIndicator.Stroke = brush;
        PreviewDebugStatus.Visibility = RunDebugIndicator.Visibility = showIndicator ? Visibility.Visible : Visibility.Collapsed;
        RunOptionsChevron.Visibility = showIndicator ? Visibility.Collapsed : Visibility.Visible;
        RunOptionsButton.IsEnabled = tab is { DebugRestoring: false, Closing: false } && !_running && !_closingDebug;
        DebugMenuItem.IsChecked = enabled;
        if (enabled)
            RunOptionsButton.ContextMenu.IsOpen = false;

        var gesture = _shortcuts["DebugMode"] is { Key: not Key.None } key ? key.Label : "";
        var status = error is not null ? "Debug Mode error" : enabled ? "Debug Mode on" : "Debug Mode off";
        var action = enabled ? "Disable Debug Mode" : "Run options";
        RunOptionsButton.ToolTip = gesture.Length == 0 ? action : $"{action} ({gesture})";
        AutomationProperties.SetName(RunOptionsButton, action);
        AutomationProperties.SetItemStatus(RunOptionsButton, status);
        DebugMenuItem.InputGestureText = gesture;
        AutomationProperties.SetAcceleratorKey(DebugMenuItem, gesture);
    }

    private void ReportDebugFailure(ProjectTab tab, string error)
    {
        tab.DebugError = error;
        if (_active == tab)
            ReportError($"Debug Mode ({tab.Name})", error);
    }

    private async Task CompleteDebugRun(ProjectTab tab, string? terminalFailure = null)
    {
        if (tab.Journal is not { } journal || tab.DebugRestoring) return;
        tab.DebugPending = journal.HasChanges;
        if ((journal.Failure ?? terminalFailure) is { } failure)
            await RestoreDebug(tab, failure);
    }

    private async Task<bool> RestoreDebug(ProjectTab tab, string? runFailure = null)
    {
        if (tab.Journal is not { } journal) return true;
        if (tab.DebugRestoring) return false;
        tab.DebugRestoring = true;
        if (tab == _active)
        {
            InvalidatePreview();
            ShowPreview();
        }
        try
        {
            if (tab.Watcher is { } session)
            {
                await session.StopAndDrain();
                // The worker can record a refusal before its dispatcher completion runs.
                // Capture it only after draining, and before Revert clears it.
                runFailure ??= journal.Failure ?? session.TerminalFailure;
            }
            if (journal.HasChanges) await Task.Run(journal.Revert);
            else journal.Revert();
            tab.DebugPending = false;
            tab.DebugError = null;
            if (runFailure is not null)
                ReportDebugFailure(tab, runFailure);
            return true;
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            tab.DebugPending = journal.HasChanges;
            ReportDebugFailure(tab, runFailure is null ? error.Message : $"{runFailure}\n{error.Message}");
            return false;
        }
        finally
        {
            tab.DebugRestoring = false;
            if (tab == _active)
            {
                ShowPreview();
                if (!tab.DebugPending) QueueAutomaticPreview();
            }
        }
    }

    private async void CloseWindowWithDebug(object? sender, CancelEventArgs e)
    {
        if (_readyToClose) return;
        var consentRun = _awaitingRunConsent ? _oneShotRun : null;
        if ((_running && consentRun is null) || _closingDebug || _confirmingClose || _projects.Any(tab => tab.DebugRestoring))
        {
            e.Cancel = true;
            return;
        }
        var pending = _projects.Where(tab => tab.DebugPending).ToArray();
        if (consentRun is null && pending.Length == 0 && !_projects.Any(tab => tab.Watcher is not null))
        {
            if (!ConfirmQuit()) e.Cancel = true;
            return;
        }
        e.Cancel = true;
        CommitFocusedFieldEdit();
        _closingDebug = true;
        ShowPreview();
        try
        {
            if (consentRun is not null)
            {
                // Abandon consent before the unsaved-changes modal can pump messages. Even if Quit is
                // canceled, this run stays canceled and the user can explicitly start it again.
                CancelPreview();
                await consentRun;
            }
            foreach (var tab in pending)
                if (!await RestoreDebug(tab)) return;
            // WPF does not allow a nested Close during the original Closing event.
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (!ConfirmQuit()) return;
            await Task.WhenAll(_projects.Select(tab => tab.Watcher?.StopAndDrain() ?? Task.CompletedTask));
            _readyToClose = true;
            Close();
        }
        finally
        {
            _readyToClose = false;
            _closingDebug = false;
            if (!_watchWindowClosed)
            {
                ShowPreview();
                if (_active is { DebugPending: false }) QueueAutomaticPreview();
            }
        }

        bool ConfirmQuit() => !IsLoaded || ConfirmClose(_projects.Where(tab => !tab.Closing).ToArray(), quitting: true);
    }
}
