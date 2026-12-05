using CmlLib.Core.Installers;
using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The status bar must always say what is downloading: a stage appears before the first byte, its counters
/// only grow, and it disappears once the install reports "done" and the scope is disposed.
/// </summary>
public sealed class InstallProgressHubTests
{
    [Fact]
    public void Begin_NamesTheVersionBeforeAnyProgress()
    {
        var hub = new InstallProgressHub();

        using var scope = hub.Begin("k", "Версия игры", "Minecraft 1.21.11");

        var snapshot = hub.Current;
        Assert.True(snapshot.IsActive);
        Assert.Single(snapshot.Entries);
        Assert.Contains("Minecraft 1.21.11", snapshot.Summary);
        Assert.Equal(0, snapshot.Entries[0].Percent);
    }

    [Fact]
    public void Report_PublishesCounters_AndSurvivesBackwardsValues()
    {
        var hub = new InstallProgressHub();
        var changes = 0;
        hub.Changed += (_, _) => changes++;

        using var scope = hub.Begin("k", "Скачивание", "Minecraft 1.21.11");
        hub.Report("k", "Скачивание", new InstallerProgressChangedEventArgs(100, 40, "libraries/x.jar", InstallerEventType.Queued));
        hub.Report("k", "Скачивание", new InstallerProgressChangedEventArgs(100, 10, "libraries/y.jar", InstallerEventType.Queued));

        var entry = Assert.Single(hub.Current.Entries);
        Assert.Equal(40, entry.Current);
        Assert.Equal(100, entry.Total);
        Assert.Equal(40, entry.Percent, 3);
        Assert.Equal("y.jar", entry.Detail);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void Scope_RemovesTheStage_WhenDisposed()
    {
        var hub = new InstallProgressHub();

        var scope = hub.Begin("k", "Скачивание", "Minecraft 1.21.11");
        Assert.True(hub.Current.IsActive);

        scope.Dispose();
        Assert.False(hub.Current.IsActive);
        Assert.Empty(hub.Current.Entries);

        // A second dispose is harmless (the scope may be closed twice by a using + explicit call).
        scope.Dispose();
        Assert.False(hub.Current.IsActive);
    }

    [Fact]
    public void TwoStages_AreBothListed_FirstOneSummarised()
    {
        var hub = new InstallProgressHub();

        using var baseScope = hub.Begin("base", "Версия игры", "Minecraft 1.21.11");
        using var loaderScope = hub.Begin("loader", "fabric 0.20.1", "Загрузчик");

        var snapshot = hub.Current;
        Assert.Equal(2, snapshot.Entries.Count);
        Assert.StartsWith("Minecraft 1.21.11: Версия игры", snapshot.Summary);
        Assert.Contains("+1", snapshot.Summary);
    }

    [Fact]
    public void HubProgress_ForwardsToBothTheHubAndTheCaller()
    {
        var hub = new InstallProgressHub();
        var reported = new List<int>();
        var inner = new SyncProgress(args => reported.Add(args.ProgressedTasks));

        using var scope = hub.Begin("k", "Скачивание", "Minecraft 1.21.11");
        var progress = new HubProgress(hub, "k", "Скачивание", inner);
        progress.Report(new InstallerProgressChangedEventArgs(9, 7, "a.jar", InstallerEventType.Queued));

        Assert.Equal(new[] { 7 }, reported);
        Assert.Equal(7, hub.Current.Entries[0].Current);
    }

    /// <summary>Progress without a synchronization context: the values are asserted right after the call.</summary>
    private sealed class SyncProgress : IProgress<InstallerProgressChangedEventArgs>
    {
        private readonly Action<InstallerProgressChangedEventArgs> _onReport;

        public SyncProgress(Action<InstallerProgressChangedEventArgs> onReport) => _onReport = onReport;

        public void Report(InstallerProgressChangedEventArgs value) => _onReport(value);
    }
}
