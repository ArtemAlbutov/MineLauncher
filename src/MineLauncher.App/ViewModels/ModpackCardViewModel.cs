using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MineLauncher.App.Services;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.ViewModels;

/// <summary>Карточка модпака в каталоге Modrinth.</summary>
public partial class ModpackCardViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();
    private readonly ModrinthSearchHit _hit;

    public ModpackCardViewModel(ModrinthSearchHit hit)
    {
        _hit = hit;
        _ = LoadIconAsync();
    }

    public string ProjectId => _hit.ProjectId;

    public string? IconUrl => _hit.IconUrl;

    public string Slug => string.IsNullOrWhiteSpace(_hit.Slug) ? _hit.ProjectId : _hit.Slug!;

    public string Title => string.IsNullOrWhiteSpace(_hit.Title) ? Slug : _hit.Title;

    public string Description => _hit.Description;

    public string Downloads => ModCardViewModel.FormatDownloads(_hit.Downloads);

    public bool HasIcon => !string.IsNullOrWhiteSpace(_hit.IconUrl);

    [ObservableProperty]
    private Bitmap? _icon;

    private async Task LoadIconAsync()
    {
        var bitmap = await ImageLoader.GetOrLoadAsync(_hit.IconUrl, Images).ConfigureAwait(true);
        if (bitmap is not null)
            Icon = bitmap;
    }
}

/// <summary>Сборка в корзине, как её видит список.</summary>
public sealed class TrashItemViewModel(TrashedModpack entry)
{
    public TrashedModpack Entry { get; } = entry;

    public string Name => Entry.Name;

    public string Initials => Name.Length >= 2 ? Name[..2].ToUpperInvariant() : Name.ToUpperInvariant();

    public string Summary => Entry.Manifest.Loader == "vanilla"
        ? $"Minecraft {Entry.Manifest.McVersion} · vanilla"
        : $"Minecraft {Entry.Manifest.McVersion} · {Entry.Manifest.Loader} {Entry.Manifest.LoaderVersion}";

    public string DeletedAt => $"Удалена {Entry.DeletedAt.ToLocalTime():dd.MM.yyyy HH:mm}";
}

/// <summary>Одна версия проекта на странице мода.</summary>
public sealed record ModVersionOption(string Id, string VersionNumber, string FileName)
{
    public string Label => string.IsNullOrWhiteSpace(FileName)
        ? VersionNumber
        : $"{VersionNumber} · {FileName}";

    public override string ToString() => Label;
}
