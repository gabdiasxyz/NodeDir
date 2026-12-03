using System.Windows;
using System.Windows.Controls;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private Button? _attributeViewButton;

    private void ViewPreviewAttribute(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PreviewInline { Attribute: { } attribute } } button ||
            !button.IsVisible || ItemsControl.ContainerFromElement(PreviewFiles, button) is null)
            return;

        _attributeViewButton = button;
        PreviewAttributeHeader.Text = attribute.Header;
        PreviewAttributeText.Text = attribute.Value;
        PreviewAttributeText.Select(0, 0);
        PreviewListPane.Visibility = Visibility.Hidden;
        PreviewAttributePane.Visibility = Visibility.Visible;
        PreviewAttributeText.ScrollToHome();
        PreviewAttributeBack.Focus();
    }

    private void BackToPreviewList(object sender, RoutedEventArgs e)
    {
        var button = _attributeViewButton;
        ClosePreviewAttribute();
        if (button is not { IsVisible: true } || !button.Focus())
            PreviewFiles.Focus();
    }

    private void ClosePreviewAttribute()
    {
        if (_attributeViewButton is null)
            return;
        _attributeViewButton = null;
        PreviewAttributePane.Visibility = Visibility.Collapsed;
        PreviewAttributeHeader.Text = PreviewAttributeText.Text = "";
        PreviewListPane.Visibility = Visibility.Visible;
    }
}