using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MineLauncher.App.Services;
using MineLauncher.Core.Modpacks;

namespace MineLauncher.App.ViewModels;

/// <summary>One imported modpack in the list: display strings plus the underlying manifest.</summary>
public partial class ModpackItemViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();
    private static readonly string ModpacksRoot = ModpackPaths.GetRootDirectory();
    private bool _loadingIcon;

    /// <summary>A picture the user dropped on the build; it lives inside the build folder and wins over the manifest icon.</summary>
    public const string CoverFileName = ".minelauncher-cover.png";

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

    /// <summary>The user's own picture for this build, when one was chosen.</summary>
    public string? CoverPath
    {
        get
        {
            var folder = ModpackManifest.ResolveFolder(ModpacksRoot, Manifest.FolderName);
            if (folder is null)
                return null;

            var path = Path.Combine(folder, CoverFileName);
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>Re-reads the picture after the user chose or removed one.</summary>
    public void ReloadIcon()
    {
        Icon = null;
        _ = LoadIconAsync();
    }

    private async Task LoadIconAsync()
    {
        if (_loadingIcon)
            return;

        _loadingIcon = true;
        try
        {
            var bitmap = await LoadBitmapAsync().ConfigureAwait(true);
            if (bitmap is not null)
                Icon = bitmap;
        }
        finally
        {
            _loadingIcon = false;
        }
    }

    /// <summary>
    /// Own picture, then the Modrinth icon, then the loader artwork: an imported pack without an icon still
    /// looks like a Forge or Fabric build instead of two letters.
    /// </summary>
    private async Task<Bitmap?> LoadBitmapAsync()
    {
        if (CoverPath is { } cover)
        {
            try
            {
                using var stream = File.OpenRead(cover);
                return new Bitmap(stream);
            }
            catch (Exception)
            {
                // A broken picture must not hide the build: fall back to the loader art.
            }
        }

        return await ImageLoader.GetOrLoadAsync(Manifest.IconUrl, Images).ConfigureAwait(true);
    }
}
