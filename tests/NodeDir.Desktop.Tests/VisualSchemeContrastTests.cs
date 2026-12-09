using System.Windows;
using System.Windows.Media;

namespace NodeDir.Desktop.Tests;

public sealed class VisualSchemeContrastTests
{
    [Theory]
    [InlineData("#767676", "#000000")]
    [InlineData("#757575", "#FFFFFF")]
    public void CustomSchemeRejectsTextThatOnlyContrastsWithBaseBackground(string background, string text)
    {
        var scheme = VisualScheme.Dark with { Background = background, Text = text };
        Assert.True(VisualScheme.TryColor(background, out var bg));
        Assert.True(VisualScheme.TryColor(text, out var fg));
        Assert.True(VisualScheme.Contrast(bg, fg) >= 4.5);

        Assert.False(scheme.TryValidate(out _, out var field, out var error));
        Assert.Equal(nameof(VisualScheme.Text), field);
        Assert.Contains("control", error);
    }

    [Theory]
    [InlineData("#969696", "#00001F")]
    [InlineData("#4B4B4B", "#FFFFDC")]
    public Task CustomSchemeKeepsAutoPreviewStateColorsDistinct(string background, string text) => RunOnSta(() =>
    {
        var scheme = VisualScheme.Dark with { Background = background, Text = text };
        Assert.True(scheme.TryValidate(out var validated, out _, out var error), error);
        var window = new Window();
        VisualSchemeResources.Apply(window, validated);

        var on = Find(window, "AutoPreviewOn");
        var off = Find(window, "AutoPreviewOff");
        Assert.True(on.G > on.R && on.G > on.B, $"Expected green, got {on}");
        Assert.True(off.R > off.G && off.R > off.B, $"Expected red, got {off}");
        foreach (var state in new[] { "Surface", "SurfaceHover", "ControlFocused" })
        {
            Assert.True(VisualScheme.Contrast(Find(window, state), on) >= 3, $"On: {state}");
            Assert.True(VisualScheme.Contrast(Find(window, state), off) >= 3, $"Off: {state}");
        }
    });

    [Theory]
    [InlineData("#969696", "#00001F")]
    [InlineData("#4B4B4B", "#FFFFDC")]
    public Task AcceptedCustomSchemeKeepsDerivedTextReadable(string background, string text) => RunOnSta(() =>
    {
        var scheme = VisualScheme.Dark with { Background = background, Text = text, Accent = text };
        Assert.True(scheme.TryValidate(out var validated, out _, out var error), error);
        var window = new Window();
        VisualSchemeResources.Apply(window, validated);

        foreach (var (backgroundKey, textKey) in new[]
        {
            ("GraphNodeSurface", "TextDim"), ("SurfaceRecessed", "Muted"), ("ChoiceHighlight", "NodeIcon"),
            ("CompactMenuHighlight", "UiText"), ("ControlFocused", "UiText"), ("ControlPressed", "UiText"),
            ("NoticeMessageBackground", "UiText"), ("NoticeWarningBackground", "UiText"), ("NoticeErrorBackground", "UiText"),
            ("AccentFillColorSelectedTextBackgroundBrush", "TextOnAccentFillColorSelectedTextBrush")
        })
            Assert.True(VisualScheme.Contrast(Find(window, backgroundKey), Find(window, textKey)) >= 4.5, $"{textKey} on {backgroundKey}");
    });

    [Fact]
    public void CustomSchemeRejectsAutoPreviewColorsThatRenderIdentically()
    {
        var scheme = VisualScheme.Dark with { ColorOverrides = new Dictionary<string, string>
        {
            ["AutoPreviewOn"] = "#000000", ["AutoPreviewOff"] = "#181818"
        } };
        Assert.False(scheme.TryValidate(out _, out var field, out var error));
        Assert.Equal("AutoPreviewOff", field);
        Assert.Contains("distinct", error);
    }

    [Theory]
    [InlineData("Dark", "#78D69B", "#E47C7C")]
    [InlineData("Light", "#007C49", "#C62958")]
    [InlineData("Slate", "#81D7A2", "#EE9BAE")]
    [InlineData("Warm", "#AFCB8C", "#E99581")]
    [InlineData("High Contrast", "#4DFF68", "#FF8499")]
    public Task BuiltInPaletteKeepsExactAutoPreviewColors(string name, string on, string off) => RunOnSta(() =>
    {
        var scheme = Assert.Single(VisualScheme.Presets, preset => preset.Name == name).Scheme;
        Assert.True(scheme.TryValidate(out var validated, out _, out var error), error);
        var window = new Window();
        VisualSchemeResources.Apply(window, validated);

        Assert.Equal(on, VisualScheme.Hex(Find(window, "AutoPreviewOn")));
        Assert.Equal(off, VisualScheme.Hex(Find(window, "AutoPreviewOff")));
    });

    private static Color Find(Window window, string key) => Assert.IsType<SolidColorBrush>(window.Resources[key]).Color;

    private static Task RunOnSta(Action verify)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { verify(); result.SetResult(); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
