using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private DoubleAnimationUsingKeyFrames? _errorBannerAnimation;
    private readonly Queue<(string Title, WorkflowNotice Notice)> _queuedNotices = new();
    private static readonly (Brush Border, Brush Background) MessageColors = (BannerBrush(0x5D9A6C), BannerBrush(0x222722));
    private static readonly (Brush Border, Brush Background) WarningColors = (BannerBrush(0xC5A858), BannerBrush(0x2B2820));
    private static readonly (Brush Border, Brush Background) ErrorColors = (BannerBrush(0xA75D5D), BannerBrush(0x272222));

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
        var (border, background) = notice.Severity switch
        {
            NoticeSeverity.Message => MessageColors,
            NoticeSeverity.Warning => WarningColors,
            _ => ErrorColors
        };
        var prefix = notice.Prefix;
        ErrorBanner.BorderBrush = border;
        ErrorBanner.Background = background;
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

    private static Brush BannerBrush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    protected override void OnClosed(EventArgs e)
    {
        _queuedNotices.Clear();
        ClearErrorBanner();
        base.OnClosed(e);
    }
}
