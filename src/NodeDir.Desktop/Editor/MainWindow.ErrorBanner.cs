using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media.Animation;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private DoubleAnimationUsingKeyFrames? _errorBannerAnimation;
    private readonly Queue<(string Title, string Message)> _queuedErrors = new();

    private void ReportError(string title, Exception error) => ReportError(title, error.Message);

    private void ReportErrors(string title, IEnumerable<string> messages)
    {
        foreach (var message in messages)
            _queuedErrors.Enqueue((title, message));
        ShowNextError();
    }

    private void ShowNextError()
    {
        if (_errorBannerAnimation is null && _queuedErrors.TryDequeue(out var error))
            ReportError(error.Title, error.Message);
    }

    private void ReportError(string title, string message)
    {
        ErrorBannerMessage.Text = " " + message;
        AutomationProperties.SetName(ErrorBannerText, "ERROR:" + ErrorBannerMessage.Text);
        AutomationProperties.SetHelpText(ErrorBannerText, title);

        var fade = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(ErrorBanner.Opacity, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.4))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.2))));
        fade.Completed += (_, _) =>
        {
            if (_errorBannerAnimation == fade)
            {
                ClearErrorBanner();
                ShowNextError();
            }
        };
        _errorBannerAnimation = fade;
        ErrorBanner.Visibility = Visibility.Visible;
        ErrorBanner.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(ErrorBannerText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ClearErrorBanner()
    {
        _errorBannerAnimation = null;
        ErrorBanner.Visibility = Visibility.Collapsed;
        ErrorBanner.BeginAnimation(OpacityProperty, null);
        ErrorBannerMessage.Text = "";
        AutomationProperties.SetName(ErrorBannerText, "");
    }

    protected override void OnClosed(EventArgs e)
    {
        _queuedErrors.Clear();
        ClearErrorBanner();
        base.OnClosed(e);
    }
}
