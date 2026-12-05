using CmlLib.Core;
using CmlLib.Core.Version;
using CmlLib.Core.VersionMetadata;
using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>
/// A version that already sits in <c>versions/</c> is reported by CmlLib with <c>Type = "local"</c> and is
/// merged before the Mojang manifest, so it shadows the release entry of the same name. The picker must still
/// offer it: otherwise creating a second build on an installed version is impossible.
/// </summary>
public sealed class VersionPickerTests
{
    [Fact]
    public void InstalledVersionWithLocalTypeStaysInThePicker()
    {
        IVersionMetadata[] merged =
        [
            new FakeVersionMetadata("1.21.11", "local"),   // versions/1.21.11 exists
            new FakeVersionMetadata("1.20.1", "local"),    // versions/1.20.1 exists
            new FakeVersionMetadata("1.21.10", "release"), // manifest only
            new FakeVersionMetadata("23w45a", "local"),    // local snapshot folder
            new FakeVersionMetadata("1.20.1-forge-47.2.0", "local"),
        ];

        var picker = MinecraftLaunchService.SelectPickerVersions(merged);

        Assert.Equal(["1.21.11", "1.21.10", "1.20.1"], picker);
    }

    [Fact]
    public void PickersStillDropsSnapshotsAndLoaderBuilds()
    {
        IVersionMetadata[] merged =
        [
            new FakeVersionMetadata("26.1", "release"),
            new FakeVersionMetadata("1.21.11", "local"),
            new FakeVersionMetadata("1.21.11-pre1", "local"),
            new FakeVersionMetadata("fabric-loader-0.16.9-1.21.11", "local"),
            new FakeVersionMetadata("rd-132211", "local"),
        ];

        Assert.Equal(["26.1", "1.21.11"], MinecraftLaunchService.SelectPickerVersions(merged));
    }

    private sealed class FakeVersionMetadata(string name, string type) : IVersionMetadata
    {
        public string Name { get; } = name;

        public string? Type { get; } = type;

        public DateTimeOffset ReleaseTime => DateTimeOffset.UnixEpoch;

        public Task<IVersion> GetVersionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IVersion> GetAndSaveVersionAsync(MinecraftPath minecraftPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveVersionAsync(MinecraftPath minecraftPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
