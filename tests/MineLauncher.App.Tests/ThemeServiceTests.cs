using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using CmlLib.Core;
using MineLauncher.App.Services;
using MineLauncher.App.ViewModels;
using MineLauncher.Core.Appearance;
using MineLauncher.Core.Configuration;
using MineLauncher.Core.Settings;

namespace MineLauncher.App.Tests;

/// <summary>
/// Theme switching is a runtime resource swap, so these tests check the real <see cref="Application.Resources"/>
/// instead of a mock: a token that stops resolving would break every view at once.
/// </summary>
public sealed class ThemeServiceTests
{
    private static async Task<(ThemeService Service, SettingsStore Store, string Folder)> CreateServiceAsync(
        LauncherTheme theme = LauncherTheme.Dark,
        string accent = ThemePalette.DefaultAccentHex)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-theme-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var store = new SettingsStore(Path.Combine(folder, "launcher.json"));
        await store.SaveAsync(store.Current with { Theme = theme, AccentColor = accent });

        return (new ThemeService(store), store, folder);
    }

    [AvaloniaFact]
    public async Task Apply_SwitchesToTheLightPalette()
    {
        var (service, _, folder) = await CreateServiceAsync();
        try
        {
            service.Apply(LauncherTheme.Light, "#6750A4");

            Assert.Equal(ThemeVariant.Light, Application.Current!.RequestedThemeVariant);
            Assert.True(TryGetColor("AppBackgroundBrush", out var background));
            Assert.True(background.R > 0xE0 && background.G > 0xE0 && background.B > 0xE0);

            Assert.True(TryGetColor("TextPrimaryBrush", out var text));
            Assert.True(text.R < 0x40 && text.G < 0x40 && text.B < 0x40);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Apply_RecomputesTheAccentFromTheSeedColour()
    {
        var (service, _, folder) = await CreateServiceAsync();
        try
        {
            service.Apply(LauncherTheme.Dark, "#E05A47");

            Assert.Equal("#E05A47", service.AccentHex);
            Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);

            // Dark scheme: a light primary tone with dark text on it.
            Assert.True(TryGetColor("AccentBrush", out var primary));
            Assert.True(primary.RelativeLuminance() > 0.5);
            Assert.True(TryGetColor("TextOnAccentBrush", out var onAccent));
            Assert.True(onAccent.RelativeLuminance() < 0.1);

            // The hue survives the tone mapping: red stays red.
            Assert.True(primary.R > primary.G + 40 && primary.R > primary.B + 40);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Apply_FallsBackToTheDefaultAccentOnGarbage()
    {
        var (service, _, folder) = await CreateServiceAsync();
        try
        {
            service.Apply(LauncherTheme.Dark, "не цвет");
            Assert.Equal(ThemePalette.DefaultAccentHex, service.AccentHex);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool TryGetColor(string key, out Color color)
    {
        color = default;
        if (Application.Current!.Resources.TryGetResource(key, null, out var value) &&
            value is ISolidColorBrush brush)
        {
            color = brush.Color;
            return true;
        }

        return false;
    }
}

public sealed class SettingsAppearanceTests
{
    private static async Task<(SettingsViewModel ViewModel, ThemeService Theme, string Folder)> CreateAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-settings-ui-{Guid.NewGuid():N}");
        var gameRoot = Path.Combine(folder, "game");
        Directory.CreateDirectory(gameRoot);

        var store = new SettingsStore(Path.Combine(folder, "launcher.json"));
        await store.SaveAsync(store.Current with
        {
            Theme = LauncherTheme.Light,
            AccentColor = "#4C6FFF"
        });

        var theme = new ThemeService(store);
        theme.ApplySaved();

        var viewModel = new SettingsViewModel(
            store,
            new FilePickerService(),
            new LogsViewModel(new LogDirectoryProvider()),
            new MinecraftPath(gameRoot),
            new LauncherConfigProvider(Path.Combine(folder, "missing.json")),
            theme);

        return (viewModel, theme, folder);
    }

    [AvaloniaFact]
    public async Task TheFormShowsTheStoredThemeAndAccent()
    {
        var (viewModel, theme, folder) = await CreateAsync();
        try
        {
            Assert.True(viewModel.IsLightTheme);
            Assert.False(viewModel.IsDarkTheme);
            Assert.Equal("#4C6FFF", viewModel.AccentHex);
            Assert.Equal(76, viewModel.AccentR);
            Assert.Equal(111, viewModel.AccentG);
            Assert.Equal(255, viewModel.AccentB);

            // Opening the screen must not repaint the window with the default colour.
            Assert.Equal("#4C6FFF", theme.AccentHex);
            Assert.Equal(LauncherTheme.Light, theme.Theme);

            var active = Assert.Single(viewModel.AccentPresets, p => p.IsActive);
            Assert.Equal("#4C6FFF", active.Hex);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ChoosingASwatchRepaintsAndMarksIt()
    {
        var (viewModel, theme, folder) = await CreateAsync();
        try
        {
            viewModel.ApplyAccentCommand.Execute("#E05A47");

            Assert.Equal("#E05A47", viewModel.AccentHex);
            Assert.Equal("#E05A47", theme.AccentHex);
            Assert.Equal(224, viewModel.AccentR);
            Assert.Equal(90, viewModel.AccentG);
            Assert.Equal(71, viewModel.AccentB);

            var active = Assert.Single(viewModel.AccentPresets, p => p.IsActive);
            Assert.Equal("Редстоун", active.Name);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SwitchingTheThemeRepaintsImmediately()
    {
        var (viewModel, theme, folder) = await CreateAsync();
        try
        {
            viewModel.SelectThemeCommand.Execute("dark");

            Assert.True(viewModel.IsDarkTheme);
            Assert.False(viewModel.IsLightTheme);
            Assert.Equal(LauncherTheme.Dark, theme.Theme);

            // The accent survives a theme switch and is re-toned, not reset.
            Assert.Equal("#4C6FFF", viewModel.AccentHex);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task TypingAnInvalidHexKeepsTheLastColour()
    {
        var (viewModel, theme, folder) = await CreateAsync();
        try
        {
            viewModel.AccentHex = "#12";

            Assert.False(viewModel.IsAccentHexValid);
            Assert.Equal("#4C6FFF", theme.AccentHex);

            // A valid value recovers and canonicalises.
            viewModel.AccentHex = "f00";
            Assert.True(viewModel.IsAccentHexValid);
            Assert.Equal("#FF0000", viewModel.AccentHex);
            Assert.Equal("#FF0000", theme.AccentHex);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

internal static class ColorTestExtensions
{
    /// <summary>WCAG luminance, mirroring <see cref="RgbColor.RelativeLuminance"/> for an Avalonia colour.</summary>
    public static double RelativeLuminance(this Color color)
        => new RgbColor(color.R, color.G, color.B).RelativeLuminance;
}
