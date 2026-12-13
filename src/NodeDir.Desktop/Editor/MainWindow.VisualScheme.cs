namespace NodeDir.Desktop;

public partial class MainWindow
{
    private void ShowVisualScheme()
    {
        var current = _watchFolderPlaceholderPreferences.VisualScheme ?? VisualScheme.Dark;
        var form = new VisualSchemeForm(current);
        var candidate = _watchFolderPlaceholderPreferences;
        var dialog = new SettingsDialog(this, "Visual Scheme", form, 460, primary: "Save",
            initialFocus: form.Preset, canApply: TrySave);
        if (dialog.ShowDialog() == true && candidate != _watchFolderPlaceholderPreferences)
        {
            _watchFolderPlaceholderPreferences = candidate;
            VisualSchemeResources.Apply(this, candidate.VisualScheme ?? VisualScheme.Dark);
            _documentationHost?.UpdateTheme(DocumentationTheme.Capture(this));
            RefreshTerminalTypography();
        }

        bool TrySave()
        {
            if (!form.TryRead(out var scheme))
                return false;
            if (scheme.Matches(current))
                return true;
            try
            {
                var selected = scheme == VisualScheme.Dark ? null : scheme;
                _watchFolderPlaceholderPreferences.SaveVisualScheme(_preferencesPath, selected);
                candidate = _watchFolderPlaceholderPreferences with { VisualScheme = selected };
                return true;
            }
            catch (Exception error) when (IsDocumentError(error))
            {
                form.ShowError(error.Message);
                return false;
            }
        }
    }
}
