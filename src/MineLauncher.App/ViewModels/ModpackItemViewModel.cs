using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MineLauncher.App.Services;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.App.ViewModels;

/// <summary>One imported modpack in the list: display strings plus the underlying manifest.</summary>
public partial class ModpackItemViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();
    private bool _loadingIcon;

    public ModpackItemViewModel(ModpackManifest manifest)
    {
        Manifest = manifest;
        _ = LoadIconAsync();
    }

    public ModpackManifest Manifest { get; private set; }

    public string Name => Manifest.Name;

    /// <summary>Two letters for the build tile, taken from the loader word: FORGE → FO.</summary>
    public string Initials
    {
        get
        {
            var word = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? Name;
            return word.Length >= 2 ? word[..2].ToUpperInvariant() : word.ToUpperInvariant();
        }
    }

    public string Loader => Manifest.Loader;

    public string Summary => Manifest.Loader == "vanilla"
        ? $"Minecraft {Manifest.McVersion} · vanilla"
        : string.IsNullOrWhiteSpace(Manifest.LoaderVersion)
            ? $"Minecraft {Manifest.McVersion} · {Manifest.Loader}"
            : $"Minecraft {Manifest.McVersion} · {Manifest.Loader} {Manifest.LoaderVersion}";

    /// <summary>Stored in UTC; the user sees their local time.</summary>
    public string ImportedAt => $"{ImportedLabel} {Manifest.ImportedAt.ToLocalTime():dd.MM.yyyy HH:mm}";

    /// <summary>Imported .mrpack files can miss downloads; launcher-created builds have no files to check.</summary>
    public string? FileWarning => Manifest.IsCustom
        ? null
        : Manifest.FilesFailed > 0
            ? $"При импорте {Manifest.FilesFailed} файлов не скачались, модпак может работать нестабильно. Переимпортируйте модпак."
            : null;

    public bool HasFileWarning => FileWarning is not null;

    public bool IsCustom => Manifest.IsCustom;

    /// <summary>Сборка — папка на диске пользователя: удаление только отвязывает её.</summary>
    public bool IsLinked => Manifest.IsLinked;

    /// <summary>Marks the build that the launch screen currently has selected.</summary>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>Badge text: "своя сборка" for builds created in the launcher, "Modrinth" for imports.</summary>
    public string SourceLabel => Manifest.IsLinked ? "Папка" : Manifest.IsCustom ? "Своя сборка" : "Modrinth";

    /// <summary>Empty when the build uses the launcher default, so the card simply omits the line.</summary>
    public string RamLabel => Manifest.MaxRamMb is { } ram ? $"RAM: {ram} MB" : string.Empty;

    public bool HasCustomRam => Manifest.MaxRamMb is not null;

    public string ImportedLabel => Manifest.IsLinked ? "Подключена" : Manifest.IsCustom ? "Создана" : "Импортирован";

    public bool HasIcon => Icon is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private Bitmap? _icon;

    /// <summary>Applies an icon URL resolved after the list was loaded (backfill for older manifests).</summary>
    public void ApplyIcon(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl) || HasIcon)
            return;

        Manifest = Manifest with { IconUrl = iconUrl };
        _ = LoadIconAsync();
    }

    private async Task LoadIconAsync()
    {
        if (_loadingIcon)
            return;

        _loadingIcon = true;
        try
        {
            var bitmap = await ImageLoader.GetOrLoadAsync(Manifest.IconUrl, Images).ConfigureAwait(true);
            if (bitmap is not null)
                Icon = bitmap;
        }
        finally
        {
            _loadingIcon = false;
        }
    }
}
