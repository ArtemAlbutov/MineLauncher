using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.App.ViewModels;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.Tests;

/// <summary>
/// View-model behaviour of the catalog screen: build selection gates the commands, the installed column follows
/// the open tab and the local search, and the visible list groups libraries separately. No network is used.
/// </summary>
public sealed class ModsCatalogViewModelTests
{
    private static ModsCatalogViewModel CreateViewModel()
    {
        var http = new HttpClient(new EmptyJsonHandler());
        var client = new ModrinthClient(http, "test-agent");
        var installer = new ModInstaller(client, new HttpClient(new EmptyJsonHandler()), NullLogger<ModInstaller>.Instance);
        return new ModsCatalogViewModel(client, installer);
    }

    private static ModpackManifest Manifest(string name = "My Build") => new(
        Name: name,
        Source: "custom",
        VersionId: "1.0.0",
        McVersion: "1.21.1",
        Loader: "fabric",
        LoaderVersion: "0.16.9",
        LaunchVersionName: "fabric-loader-0.16.9-1.21.1",
        FolderName: "my-build",
        OriginalFileName: "my-build.zip",
        ImportedAt: DateTimeOffset.UtcNow,
        Junction: false,
        CopyFallback: false,
        FilesOk: 0,
        FilesFailed: 0);

    private static InstalledModViewModel Installed(
        string title,
        string fileName,
        string projectType = ModrinthProjectTypes.Mod,
        bool library = false,
        bool local = false)
        => new(
            new InstalledMod(
                ProjectId: local ? "local:" + title : "project-" + title,
                VersionId: "v1",
                FileName: fileName,
                Title: title,
                InstalledAt: DateTimeOffset.UtcNow,
                IconUrl: null,
                ProjectType: projectType,
                IsLocal: local,
                IsLibrary: library),
            fileExists: true);

    [AvaloniaFact]
    public void InitialState_HasNoBuildAndDisablesCommands()
    {
        var vm = CreateViewModel();

        Assert.False(vm.CanInstall);
        Assert.True(vm.ShowNoBuildHint);
        Assert.Equal(ModrinthProjectTypes.Mod, vm.SelectedProjectType);
        Assert.Equal("mods", vm.SelectedFolderName);
        Assert.False(vm.SearchCommand.CanExecute(null));
        Assert.False(vm.InstallModCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void SetModpack_EnablesInstallAndSearch()
    {
        var vm = CreateViewModel();

        vm.SetModpack(Manifest());

        Assert.True(vm.CanInstall);
        Assert.False(vm.ShowNoBuildHint);
        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.False(string.IsNullOrWhiteSpace(vm.ModpackLabel));
    }

    [AvaloniaFact]
    public void SetModpack_Null_DisablesAgain()
    {
        var vm = CreateViewModel();
        vm.SetModpack(Manifest());

        vm.SetModpack(null);

        Assert.False(vm.CanInstall);
        Assert.True(vm.ShowNoBuildHint);
    }

    [AvaloniaFact]
    public void InstalledQuery_FiltersByTitleAndFileName()
    {
        var vm = CreateViewModel();
        vm.InstalledDirect.Add(Installed("Sodium", "sodium-0.5.jar"));
        vm.InstalledDirect.Add(Installed("Iris", "iris-1.7.jar"));

        vm.InstalledQuery = "sod";

        var visible = Assert.Single(vm.VisibleInstalledDirect);
        Assert.Equal("Sodium", visible.Title);
        Assert.True(vm.HasInstalledDirect);

        vm.InstalledQuery = string.Empty;

        Assert.Equal(2, vm.VisibleInstalledDirect.Count);
    }

    [AvaloniaFact]
    public void InstalledQuery_MatchesFileNameAsWell()
    {
        var vm = CreateViewModel();
        vm.InstalledDirect.Add(Installed("Sodium", "sodium-0.5.jar"));

        vm.InstalledQuery = "0.5";

        Assert.Single(vm.VisibleInstalledDirect);
    }

    [AvaloniaFact]
    public void TabSwitch_ShowsOnlyContentOfThatType()
    {
        var vm = CreateViewModel();
        vm.InstalledDirect.Add(Installed("Sodium", "sodium.jar"));
        vm.InstalledDirect.Add(Installed("Stay True", "staytrue.zip", ModrinthProjectTypes.ResourcePack));
        vm.InstalledDirect.Add(Installed("Complementary", "complementary.zip", ModrinthProjectTypes.Shader));

        vm.SelectedType = vm.CatalogTypes.Single(t => t.ProjectType == ModrinthProjectTypes.ResourcePack);

        var visible = Assert.Single(vm.VisibleInstalledDirect);
        Assert.Equal("Stay True", visible.Title);
    }

    [AvaloniaFact]
    public void VisibleInstalled_PutsLibrariesUnderAHeader()
    {
        var vm = CreateViewModel();
        vm.InstalledDirect.Add(Installed("Sodium", "sodium.jar"));
        vm.InstalledDependencies.Add(Installed("Fabric API", "fabric-api.jar", library: true));

        // The visible list is rebuilt by the scan/tab change in the app; a whitespace query is an equivalent
        // refresh trigger here and still matches everything.
        vm.InstalledQuery = " ";

        var entries = vm.VisibleInstalled.ToList();

        Assert.Collection(
            entries,
            first => Assert.Equal("Sodium", Assert.IsType<InstalledModViewModel>(first).Title),
            second => Assert.IsType<InstalledSectionHeader>(second),
            third => Assert.Equal("Fabric API", Assert.IsType<InstalledModViewModel>(third).Title));
        Assert.True(vm.HasInstalledDependencies);
    }

    [AvaloniaFact]
    public void ClearQuery_RestoresFullInstalledList_AndDisablesItself()
    {
        var vm = CreateViewModel();
        vm.InstalledDirect.Add(Installed("Sodium", "sodium.jar"));

        vm.InstalledQuery = "nothing-matches";

        Assert.Empty(vm.VisibleInstalledDirect);
        Assert.False(vm.HasInstalled);
        Assert.True(vm.ClearInstalledQueryCommand.CanExecute(null));

        vm.ClearInstalledQueryCommand.Execute(null);

        Assert.Equal(string.Empty, vm.InstalledQuery);
        Assert.Single(vm.VisibleInstalledDirect);
    }

    [AvaloniaFact]
    public void CatalogLoading_DrivesSkeletonAndEmptyStates()
    {
        var vm = CreateViewModel();

        Assert.False(vm.ShowCatalogSkeleton);
        Assert.True(vm.ShowCatalogEmpty);

        vm.IsCatalogLoading = true;

        Assert.True(vm.ShowCatalogSkeleton);
        Assert.False(vm.ShowCatalogEmpty);
    }

    [AvaloniaFact]
    public void InstalledModViewModel_DescribesLibraryLocalAndLinkableContent()
    {
        var library = Installed("Fabric API", "fabric-api.jar", library: true);
        var local = Installed("Mystery", "mystery.jar", local: true);
        var regular = Installed("Sodium", "sodium.jar");

        Assert.True(library.IsLibrary);
        Assert.False(library.IsLocal);

        Assert.True(local.IsLocal);
        Assert.False(local.IsLinkable);
        Assert.StartsWith("Локальный", local.KindLabel);

        Assert.True(regular.IsLinkable);
    }

    [AvaloniaFact]
    public void CatalogTypes_AgreeWithSharedFolderRules()
    {
        foreach (var type in CreateViewModel().CatalogTypes)
            Assert.Equal(CatalogSemantics.FolderName(type.ProjectType), type.FolderName);
    }

    private sealed class EmptyJsonHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
    }
}