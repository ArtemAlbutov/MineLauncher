using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using MineLauncher.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Modrinth;

namespace MineLauncher.App.ViewModels;

/// <summary>One screenshot of the project gallery; the bitmap loads in the background.</summary>
public partial class GalleryImageViewModel : ObservableObject
{
    private static readonly HttpClient Images = ImageLoader.CreateClient();

    public GalleryImageViewModel(string url, string title)
    {
        Url = url;
        Title = title;
        _ = LoadAsync();
    }

    public string Url { get; }

    public string Title { get; }

    [ObservableProperty]
    private Bitmap? _image;

    private async Task LoadAsync()
    {
        var bitmap = await ImageLoader.GetOrLoadAsync(Url, Images).ConfigureAwait(true);
        if (bitmap is not null)
            Image = bitmap;
    }
}

/// <summary>
/// Details page of a Modrinth project: description, author, downloads, screenshots and
/// "install into the selected build" (with required dependencies).
/// </summary>
public partial class ModDetailsViewModel : ObservableObject
{
    private const int DescriptionLimit = 60_000;

    private readonly ModrinthClient _client;
    private readonly ModInstaller _installer;
    private readonly TranslateService _translator;
    private readonly Func<ModpackManifest?> _getModpack;
    private readonly Func<ModpackManifest, string> _getModpackFolder;

    /// <summary>The page can be re-opened while a translation is still running: a newer load cancels the old one.</summary>
    private CancellationTokenSource? _translation;

    /// <summary>Navigation cancels the previous page load: a slow answer must not repaint another mod.</summary>
    private CancellationTokenSource? _load;

    public ModDetailsViewModel(
        ModrinthClient client,
        ModInstaller installer,
        TranslateService translator,
        Func<ModpackManifest?> getModpack,
        Func<ModpackManifest, string> getModpackFolder)
    {
        _client = client;
        _installer = installer;
        _translator = translator;
        _getModpack = getModpack;
        _getModpackFolder = getModpackFolder;
    }

    public ObservableCollection<GalleryImageViewModel> Gallery { get; } = new();

    [ObservableProperty]
    private string _projectId = string.Empty;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string? _iconUrl;

    [ObservableProperty]
    private Bitmap? _iconBitmap;

    private static readonly HttpClient Images = ImageLoader.CreateClient();

    [ObservableProperty]
    private string _author = string.Empty;

    [ObservableProperty]
    private string _downloads = string.Empty;

    [ObservableProperty]
    private string _followers = string.Empty;

    [ObservableProperty]
    private string _categories = string.Empty;

    /// <summary>Plain-text fallback (used when the Markdown renderer is not available).</summary>
    [ObservableProperty]
    private string _description = string.Empty;

    /// <summary>Rendered body (Markdown + HTML, dead images and dead links already removed).</summary>
    [ObservableProperty]
    private string _descriptionMarkdown = string.Empty;

    /// <summary>The body as Modrinth wrote it and as the translator receives it.</summary>
    private string _originalMarkdown = string.Empty;

    /// <summary>Original body with the broken images already removed (what "Вернуть оригинал" shows).</summary>
    private string _renderedOriginal = string.Empty;

    /// <summary>Translation of <see cref="_originalMarkdown"/>, kept so switching back costs nothing.</summary>
    private string? _translatedMarkdown;

    /// <summary>True while the description is shown in Russian.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOriginalShown))]
    private bool _isTranslated;

    /// <summary>True while the free translation endpoint works on the body.</summary>
    [ObservableProperty]
    private bool _isTranslating;

    /// <summary>"Перевести на русский" / "Русская версия" while the translation is on screen.</summary>
    public string TranslateButtonLabel => IsTranslating
        ? "Перевод..."
        : _translatedMarkdown is not null ? "Русская версия" : "Перевести на русский";

    /// <summary>"Вернуть оригинал" is offered only while the translated text is on screen.</summary>
    public bool IsOriginalShown => IsTranslated;

    [RelayCommand(CanExecute = nameof(CanTranslate))]
    private async Task TranslateAsync()
    {
        if (string.IsNullOrWhiteSpace(_originalMarkdown))
            return;

        // Already translated once: switching back and forth is instant.
        if (_translatedMarkdown is not null)
        {
            DescriptionMarkdown = _translatedMarkdown;
            IsTranslated = true;
            Status = "Описание переведено на русский";
            return;
        }

        _translation?.Cancel();
        _translation?.Dispose();
        _translation = new CancellationTokenSource();
        var token = _translation.Token;

        IsTranslating = true;
        Status = "Перевод описания на русский...";

        try
        {
            var result = await _translator.TranslateToRussianAsync(_originalMarkdown, token).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                Status = result.Failure == TranslationFailure.MarkupBroken
                    ? "Не удалось перевести без потери форматирования"
                    : "Не удалось перевести описание: сервис перевода не ответил";
                return;
            }

            // The translation keeps the Markdown, but a token inside a URL (or inside an image link) is fair
            // game for the service: images are checked again, and a dead one leaves no frame on the page.
            var sanitized = ModrinthMarkdown.SanitizeHtml(result.Text!);
            _translatedMarkdown = MarkdownImagePlugin.StripBrokenImageLinks(
                await MarkdownImagePlugin.PruneBrokenImagesAsync(sanitized, token).ConfigureAwait(true));
            DescriptionMarkdown = _translatedMarkdown;
            IsTranslated = true;
            Status = "Описание переведено на русский";
        }
        catch (OperationCanceledException)
        {
            Status = "Перевод отменён";
        }
        catch (Exception ex) when (ex is HttpRequestException or ArgumentException or InvalidOperationException)
        {
            Status = $"Не удалось перевести описание: {ex.Message}";
        }
        finally
        {
            IsTranslating = false;
        }
    }

    private bool CanTranslate() => !IsTranslating && !IsTranslated && !string.IsNullOrWhiteSpace(_originalMarkdown);

    [RelayCommand(CanExecute = nameof(CanRestoreOriginal))]
    private void RestoreOriginal()
    {
        if (!IsTranslated)
            return;

        DescriptionMarkdown = _renderedOriginal;
        IsTranslated = false;
        Status = "Показан оригинал описания";
    }

    private bool CanRestoreOriginal() => IsTranslated && !IsTranslating;

    [ObservableProperty]
    private string _versionInfo = string.Empty;

    [ObservableProperty]
    private string _targetBuild = "Сборка не выбрана";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallButtonLabel))]
    private bool _isInstalled;

    /// <summary>An installed project can be downloaded again: the button offers "Переустановить".</summary>
    public string InstallButtonLabel => IsInstalled ? "Переустановить" : "Установить";

    [ObservableProperty]
    private bool _hasGallery;

    /// <summary>Версии проекта под выбранную сборку; ставится именно выбранная, а не всегда последняя.</summary>
    public ObservableCollection<ModVersionOption> Versions { get; } = new();

    [ObservableProperty]
    private ModVersionOption? _selectedVersion;

    [ObservableProperty]
    private bool _hasVersions;

    partial void OnSelectedVersionChanged(ModVersionOption? value)
    {
        if (value is not null)
            VersionInfo = $"Выбрана версия {value.VersionNumber}";
    }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private bool _isInstalling;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _status = string.Empty;

    partial void OnIsTranslatedChanged(bool value)
    {
        TranslateCommand.NotifyCanExecuteChanged();
        RestoreOriginalCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsTranslatingChanged(bool value)
    {
        OnPropertyChanged(nameof(TranslateButtonLabel));
        TranslateCommand.NotifyCanExecuteChanged();
        RestoreOriginalCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Raised after the mod was installed, so the catalog can refresh its badges.</summary>
    public event EventHandler<string>? Installed;

    /// <summary>Set by the host: returns to the catalog list.</summary>
    public Action? BackRequested { get; set; }

    /// <summary>
    /// Set by the host: opens the page of another project. A Modrinth link inside a description ("this", "here")
    /// points at another mod of the same site; such a link moves the launcher's page instead of throwing the user
    /// into a browser.
    /// </summary>
    public Action<string>? OpenProjectRequested { get; set; }

    /// <summary>
    /// Handles a click on a link of the description. Returns true when the link was taken over (a Modrinth
    /// project page is opened inside the launcher); false means the host must open it in a browser.
    /// </summary>
    public bool TryOpenDescriptionLink(string? url)
    {
        if (!ModrinthProjectLink.TryParse(url, out var slug))
            return false;

        OpenProjectRequested?.Invoke(slug);
        return true;
    }

    /// <summary>A click on a Modrinth project link opens that project page inside the catalog.</summary>
    [RelayCommand]
    private void OpenDescriptionLink(object? target)
    {
        // Markdown.Avalonia hands the link over as a string (or a Uri, depending on the release).
        var url = target switch
        {
            string text => text,
            Uri uri => uri.ToString(),
            _ => null,
        };

        if (!TryOpenDescriptionLink(url))
            MainWindowViewModel.OpenWebPage(url);
    }

    /// <summary>Set by the host: opens a screenshot full-window.</summary>
    public Action<GalleryImageViewModel>? OpenImageRequested { get; set; }

    [RelayCommand]
    private void OpenImage(GalleryImageViewModel? image)
    {
        if (image is not null)
            OpenImageRequested?.Invoke(image);
    }

    /// <summary>Kept in the view model: a raw "&lt;" in XAML markup is not valid XML.</summary>
    public string BackLabel => "\u2190 Назад";

    [RelayCommand]
    private void Back() => BackRequested?.Invoke();

    /// <summary>Title of the last installed version, used for the "installed" badge.</summary>
    public string InstalledVersionName { get; private set; } = string.Empty;

    /// <summary>Loads the project page (also called when navigating back to an already opened mod).</summary>
    public async Task LoadAsync(string projectId, CancellationToken cancellationToken = default)
    {
        // Clicking through a list of mods used to race: the answer for A could arrive after B was opened and
        // repaint the page with the wrong project. A newer navigation cancels the older load.
        _load?.Cancel();
        _load?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _load = cts;
        var token = cts.Token;

        // A new page never inherits the previous mod's translated body.
        _translation?.Cancel();
        _translatedMarkdown = null;
        IsTranslated = false;
        OnPropertyChanged(nameof(TranslateButtonLabel));

        ProjectId = projectId;
        IsBusy = true;
        Status = "Загрузка информации о моде...";
        UpdateTargetBuild();

        // The page must not show the previous project (title, icon, screenshots, description) while the
        // request for the new one is in flight.
        Title = string.Empty;
        IconUrl = null;
        IconBitmap = null;
        Author = string.Empty;
        Downloads = string.Empty;
        Followers = string.Empty;
        Categories = string.Empty;
        Description = string.Empty;
        DescriptionMarkdown = string.Empty;
        _originalMarkdown = string.Empty;
        _renderedOriginal = string.Empty;
        Gallery.Clear();
        HasGallery = false;
        Versions.Clear();
        HasVersions = false;
        SelectedVersion = null;
        VersionInfo = string.Empty;
        IsInstalled = false;

        try
        {
            var project = await _client.GetProjectAsync(projectId, token).ConfigureAwait(true);
            if (project is null)
            {
                if (!token.IsCancellationRequested)
                    Status = "Мод не найден на Modrinth";
                return;
            }

            Title = project.Title;
            IconUrl = project.IconUrl;

            var icon = await ImageLoader.GetOrLoadAsync(project.IconUrl, Images).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;

            if (icon is not null)
                IconBitmap = icon;
            Downloads = ModCardViewModel.FormatDownloads(project.Downloads);
            Followers = project.Followers > 0 ? $"{project.Followers} подписчиков" : string.Empty;
            Categories = string.Join(" · ", project.Categories.Take(6));

            // One sanitize pass: the sanitized body is both what is translated and what is rendered.
            _originalMarkdown = ModrinthMarkdown.Prepare(project.Body);
            Description = TrimDescription(project.Body);
            _renderedOriginal = await RenderAsync(_originalMarkdown, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;

            DescriptionMarkdown = _renderedOriginal;
            OnPropertyChanged(nameof(TranslateButtonLabel));
            TranslateCommand.NotifyCanExecuteChanged();

            await RefreshInstalledAsync(token).ConfigureAwait(true);

            // Both calls are independent: author and the matching version fill the page in parallel.
            await Task.WhenAll(
                    LoadAuthorAsync(project, token),
                    LoadVersionAsync(project, token))
                .ConfigureAwait(true);

            if (!token.IsCancellationRequested)
                Status = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Another page owns the view now.
        }
        catch (ModrinthException ex)
        {
            if (!token.IsCancellationRequested)
                Status = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (!token.IsCancellationRequested)
                Status = "Нет связи с Modrinth. Проверьте интернет и повторите.";
        }
        finally
        {
            // Only the load that is still current may clear the busy state; a newer one is already running.
            if (ReferenceEquals(_load, cts))
            {
                IsBusy = false;
                // The button state follows "is there anything to translate", which is known only now.
                TranslateCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Called by the catalog whenever the target build changes.</summary>
    public void UpdateTargetBuild()
    {
        var modpack = _getModpack?.Invoke();
        TargetBuild = modpack is null ? "Сборка не выбрана" : modpack.Name;
        InstallCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadAuthorAsync(ModrinthProject project, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(project.Author))
        {
            Author = "автор неизвестен";
            return;
        }

        try
        {
            Author = await _client.GetTeamOwnerAsync(project.Author, cancellationToken).ConfigureAwait(true)
                     ?? "автор неизвестен";
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException)
        {
            Author = "автор неизвестен";
        }
    }

    private async Task LoadVersionAsync(ModrinthProject project, CancellationToken cancellationToken)
    {
        // The gallery travels with the project payload: no extra request needed.
        // Every gallery image Modrinth returns is shown; Featured only decides the order.
        Gallery.Clear();
        foreach (var image in project.Gallery.Where(g => !string.IsNullOrWhiteSpace(g.Url)).OrderByDescending(g => g.Featured))
            Gallery.Add(new GalleryImageViewModel(image.Url, image.Title ?? string.Empty));
        HasGallery = Gallery.Count > 0;

        Versions.Clear();
        HasVersions = false;
        SelectedVersion = null;

        var modpack = _getModpack?.Invoke();
        if (modpack is null)
        {
            VersionInfo = "Выберите сборку, чтобы увидеть подходящую версию";
            return;
        }

        try
        {
            var versions = await _client
                .GetProjectVersionsAsync(project.Id, modpack.McVersion, modpack.Loader, cancellationToken)
                .ConfigureAwait(true);

            if (cancellationToken.IsCancellationRequested)
                return;

            foreach (var version in versions)
            {
                var file = version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.FirstOrDefault();
                if (file is null || string.IsNullOrWhiteSpace(version.Id))
                    continue;

                Versions.Add(new ModVersionOption(version.Id, version.VersionNumber, file.FileName));
            }

            HasVersions = Versions.Count > 0;

            // Preselect what the build already has: the picker shows the installed version, not just the newest.
            string? installedVersionId = null;
            var folder = _getModpackFolder(modpack);
            if (Directory.Exists(folder))
            {
                var registry = await ModInstaller.ReadRegistryAsync(folder, cancellationToken).ConfigureAwait(true);
                installedVersionId = registry
                    .FirstOrDefault(entry => string.Equals(entry.ProjectId, ProjectId, StringComparison.OrdinalIgnoreCase))
                    ?.VersionId;
            }

            SelectedVersion = Versions.FirstOrDefault(version =>
                                  string.Equals(version.Id, installedVersionId, StringComparison.OrdinalIgnoreCase))
                              ?? Versions.FirstOrDefault();

            VersionInfo = Versions.Count == 0
                ? $"Нет версии под Minecraft {modpack.McVersion} · {modpack.Loader}"
                : $"Версий под сборку: {Versions.Count}. Ставится выбранная.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException)
        {
            VersionInfo = "Не удалось загрузить список версий";
        }
    }

    /// <summary>
    /// Folder the install writes to. A project already in the build keeps the folder it was installed into
    /// (mods/, resourcepacks/ or shaderpacks/), so a reinstall replaces that file instead of adding a second copy.
    /// A project of another type (a pack tagged both ways) stays out of the register unless it is installed already.
    /// </summary>
    private async Task<string> ResolveProjectTypeAsync(string folder, CancellationToken cancellationToken)
    {
        var registry = await ModInstaller.ReadRegistryAsync(folder, cancellationToken).ConfigureAwait(true);
        var entry = registry.FirstOrDefault(m => string.Equals(m.ProjectId, ProjectId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(entry?.ProjectType))
            return entry.ProjectType;

        try
        {
            var project = await _client.GetProjectAsync(ProjectId, cancellationToken).ConfigureAwait(true);
            if (ModrinthProjectTypes.IsKnown(project?.ProjectType))
                return project!.ProjectType;
        }
        catch (Exception ex) when (ex is ModrinthException or HttpRequestException or TaskCanceledException)
        {
            // Unknown type falls back to a mod: the registry page is never blocked by this lookup.
        }

        return ModrinthProjectTypes.Mod;
    }

    private async Task RefreshInstalledAsync(CancellationToken cancellationToken)
    {
        var modpack = _getModpack?.Invoke();
        if (modpack is null)
        {
            IsInstalled = false;
            return;
        }

        var folder = _getModpackFolder(modpack);
        // Pruned read: a mod whose file was deleted by hand loses its "Установлен" badge instead of keeping it.
        var registry = await _installer.PrunePhantomEntriesAsync(folder, cancellationToken).ConfigureAwait(true);
        IsInstalled = registry.Any(m =>
            string.Equals(m.ProjectId, ProjectId, StringComparison.OrdinalIgnoreCase) &&
            ModInstaller.IsEntryFilePresent(m, folder));
    }

    private bool CanInstall() => !IsInstalling && _getModpack?.Invoke() is not null;

    /// <summary>
    /// "Установить", or "Переустановить" when the project already sits in the build: in that case the install runs
    /// with <c>force</c>, so Modrinth's newest file is downloaded again and replaces the old one.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync(CancellationToken cancellationToken)
    {
        var modpack = _getModpack?.Invoke();
        if (modpack is null)
        {
            Status = "Сначала выберите сборку";
            return;
        }

        var folder = _getModpackFolder(modpack);
        var force = IsInstalled;
        var verb = force ? "Переустановка" : "Установка";

        IsInstalling = true;
        Progress = 0;
        Status = $"{verb} «{Title}» в сборку «{modpack.Name}»...";

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                Progress = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0;
                if (p.CurrentFile.Length > 0)
                    Status = $"{verb}: {p.CurrentFile}";
            });

            // The type decides the folder (mods/, resourcepacks/ or shaderpacks/); an installed project keeps its own.
            var projectType = await ResolveProjectTypeAsync(folder, cancellationToken).ConfigureAwait(true);

            var result = await _installer
                .InstallModAsync(ProjectId, folder, new ModpackContext(modpack.McVersion, modpack.Loader), progress,
                    cancellationToken, projectType, force, SelectedVersion?.Id)
                .ConfigureAwait(true);

            if (!result.Success)
            {
                Progress = 0;
                Status = result.ErrorMessage ?? "Не удалось установить мод";
                return;
            }

            // Only an unforced install may end as "already there": with force the file is always written.
            if (!force && (result.InstalledMods?.Count ?? 0) == 0 && (result.SkippedMods?.Count ?? 0) > 0)
            {
                Progress = 100;
                await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
                Status = IsInstalled
                    ? $"«{Title}»: файл уже находится в сборке, скачивание не требуется"
                    : $"«{Title}» не установлен: в реестре сборки осталась только старая запись, повторите установку";
                return;
            }

            Progress = 100;
            var count = result.InstalledMods?.Count ?? 0;
            var dependencies = Math.Max(0, count - 1);

            Status = count == 0
                ? "Мод уже установлен в эту сборку"
                : dependencies > 0
                    ? $"{(force ? "Переустановлено" : "Установлено")} {count} модов (включая {dependencies} зависимостей) в «{modpack.Name}»"
                    : force
                        ? $"«{Title}» переустановлен в «{modpack.Name}»"
                        : $"«{Title}» установлен в «{modpack.Name}»";

            // The badge comes from the folder, not from "the call succeeded".
            await RefreshInstalledAsync(cancellationToken).ConfigureAwait(true);
            if (IsInstalled)
                InstalledVersionName = Title;
            Installed?.Invoke(this, ProjectId);
        }
        catch (OperationCanceledException)
        {
            Status = "Установка отменена";
        }
        catch (ModrinthException ex)
        {
            Progress = 0;
            Status = $"Не удалось установить «{Title}»: {ex.Message}";
        }
        catch (HttpRequestException)
        {
            Progress = 0;
            Status = "Нет связи с Modrinth. Проверьте интернет и повторите.";
        }
        finally
        {
            IsInstalling = false;
        }
    }

    /// <summary>
    /// Prepares a body for the renderer: images that cannot be decoded are erased first (a dead link would
    /// otherwise paint the library's "not found" bitmap or a red frame), then the scheme-less leftovers go.
    /// </summary>
    private static async Task<string> RenderAsync(string sanitized, CancellationToken cancellationToken)
    {
        try
        {
            var pruned = await MarkdownImagePlugin.PruneBrokenImagesAsync(sanitized, cancellationToken).ConfigureAwait(true);
            return MarkdownImagePlugin.StripBrokenImageLinks(pruned);
        }
        catch (OperationCanceledException)
        {
            // A slow image must not blank the whole description: the page shows it with what is cached.
            return MarkdownImagePlugin.StripBrokenImageLinks(sanitized);
        }
    }

    /// <summary>Markdown bodies can be hundreds of KB; the page needs a readable excerpt.</summary>
    private static string TrimDescription(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "У мода нет описания.";

        // Markdown headers emphasise lines; strip images because raw ![](url) is unreadable as text.
        var text = Regex.Replace(body, @"!\[[^\]]*\]\([^)]*\)", string.Empty);
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();

        return text.Length <= DescriptionLimit
            ? text
            : text[..DescriptionLimit] + "\n\n…описание сокращено";
    }
}
