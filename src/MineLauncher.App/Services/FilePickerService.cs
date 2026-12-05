using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace MineLauncher.App.Services;

/// <summary>Thin wrapper over the Avalonia file picker so view models stay free of window code.</summary>
public sealed class FilePickerService
{
    public async Task<string?> PickMrpackAsync()
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите модпак Modrinth",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Modrinth modpack") { Patterns = new[] { "*.mrpack", "*.zip" } }
            }
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>Save dialog for exporting a build as a Modrinth .mrpack.</summary>
    public async Task<string?> SaveMrpackAsync(string suggestedFileName)
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить сборку как .mrpack",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "mrpack",
            ShowOverwritePrompt = true,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Modrinth modpack") { Patterns = new[] { "*.mrpack" } }
            }
        });

        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickSkinPngAsync()
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите скин (PNG 64×64 или 64×32)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Изображение PNG") { Patterns = new[] { "*.png" }, MimeTypes = new[] { "image/png" } }
            }
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>Cover picture for a build: the user's own artwork instead of the Modrinth icon.</summary>
    public async Task<string?> PickBuildCoverAsync()
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите обложку сборки",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Изображение")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
                    MimeTypes = new[] { "image/png", "image/jpeg", "image/webp", "image/bmp" }
                }
            }
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickJavaExecutableAsync()
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите java.exe",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Java") { Patterns = new[] { "java.exe", "javaw.exe" } },
                new FilePickerFileType("Все файлы") { Patterns = new[] { "*" } }
            }
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>Folder picker for the game root ("mcPath"): a friend's existing .minecraft can be chosen as is.</summary>
    public async Task<string?> PickFolderAsync(string title = "Выберите папку игры")
    {
        var storage = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;
        if (storage is null)
            return null;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
