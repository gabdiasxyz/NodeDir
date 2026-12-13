using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private DoubleAnimationUsingKeyFrames? _errorBannerAnimation;
    private readonly Queue<(string Title, WorkflowNotice Notice)> _queuedNotices = new();

    private void ReportError(string title, Exception error) => ReportError(title, error.Message);

    private void ReportErrors(string title, IEnumerable<string> messages) =>
        ReportNotices(title, messages.Select(message => new WorkflowNotice(NoticeSeverity.Error, message)));

    private void ReportNotices(string title, IEnumerable<WorkflowNotice> notices)
    {
        foreach (var notice in notices)
            _queuedNotices.Enqueue((title, notice));
        ShowNextNotice();
    }

    private void ShowNextNotice()
    {
        if (_errorBannerAnimation is null && _queuedNotices.TryDequeue(out var next))
            ShowNotice(next.Title, next.Notice);
    }

    private void ReportError(string title, string message) => ShowNotice(title, new(NoticeSeverity.Error, message));

    private void ShowNotice(string title, WorkflowNotice notice)
    {
        var palette = notice.Severity switch
        {
            NoticeSeverity.Message => "NoticeMessage",
            NoticeSeverity.Warning => "NoticeWarning",
            _ => "NoticeError"
        };
        var prefix = notice.Prefix;
        ErrorBanner.SetResourceReference(Border.BorderBrushProperty, palette + "Border");
        ErrorBanner.SetResourceReference(Border.BackgroundProperty, palette + "Background");
        ErrorBannerPrefix.Text = prefix;
        ErrorBannerMessage.Text = prefix.Length == 0 ? notice.Message : " " + notice.Message;
        AutomationProperties.SetName(ErrorBannerText, notice.DisplayText);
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
                ShowNextNotice();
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
        _documentationHost?.Dispose();
        _queuedNotices.Clear();
        ClearErrorBanner();
        base.OnClosed(e);
    }
}
