using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MineLauncher.App.Services;

namespace MineLauncher.App.ViewModels;

/// <summary>Окно «Что нового»: одна версия после обновления или вся история изменений.</summary>
public sealed class WhatsNewViewModel
{
    public WhatsNewViewModel(IEnumerable<ChangelogEntry> entries, string? currentVersion)
    {
        Entries = entries
            .Where(entry => entry.Sections.Any(section => section.Items.Count > 0))
            .Select(entry => new WhatsNewEntryViewModel(entry, currentVersion))
            .ToArray();
    }

    public IReadOnlyList<WhatsNewEntryViewModel> Entries { get; }
}

/// <summary>Одна версия истории: заголовок, отметка «текущая», картинка и блоки.</summary>
public sealed class WhatsNewEntryViewModel
{
    public WhatsNewEntryViewModel(ChangelogEntry entry, string? currentVersion)
    {
        Title = string.IsNullOrWhiteSpace(entry.Title) ? $"MineLauncher {entry.Version}" : entry.Title;
        Version = entry.Version;
        IsCurrent = currentVersion is { Length: > 0 } &&
                    string.Equals(entry.Version, currentVersion, StringComparison.OrdinalIgnoreCase);
        Sections = entry.Sections
            .Where(section => section.Items.Count > 0)
            .Select(section => new WhatsNewSectionViewModel(section.Heading, section.Items))
            .ToArray();
        Image = LoadImage(entry.Image);
    }

    public string Title { get; }

    public string Version { get; }

    public bool IsCurrent { get; }

    public Bitmap? Image { get; }

    public bool HasImage => Image is not null;

    public IReadOnlyList<WhatsNewSectionViewModel> Sections { get; }

    private static Bitmap? LoadImage(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return null;

        try
        {
            using var stream = AssetLoader.Open(new Uri(uri));
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>Один блок списка изменений с пунктами.</summary>
public sealed class WhatsNewSectionViewModel
{
    public WhatsNewSectionViewModel(string heading, IReadOnlyList<string> items)
    {
        Heading = heading;
        Items = items;
    }

    public string Heading { get; }

    public IReadOnlyList<string> Items { get; }
}
