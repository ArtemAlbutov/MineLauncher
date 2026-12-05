using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

[assembly: AvaloniaTestApplication(typeof(MineLauncher.App.Tests.TestAppBuilder))]

namespace MineLauncher.App.Tests;

/// <summary>
/// A minimal headless application: the real <see cref="App"/> loads its XAML and builds the DI-hosted main
/// window on framework init, which a unit test neither needs nor can host. View-model tests only require the
/// Avalonia platform (dispatcher, bitmap types) to exist.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<TestApp>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class TestApp : Application
{
}