using System.Text.Json;
using Avalonia.Platform;

namespace MineLauncher.App.Services;

/// <summary>Одна версия в <c>Assets/changelog.json</c>.</summary>
public sealed class ChangelogEntry
{
    public string Version { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Image { get; set; }

    public IReadOnlyList<ChangelogSection> Sections { get; set; } = Array.Empty<ChangelogSection>();
}

/// <summary>Заголовок и пункты одного блока: «НОВОЕ», «ИСПРАВЛЕНО» и т. п.</summary>
public sealed class ChangelogSection
{
    public string Heading { get; set; } = string.Empty;

    public IReadOnlyList<string> Items { get; set; } = Array.Empty<string>();
}

/// <summary>
/// Читает встроенный список изменений для окна «Что нового». Битый или отсутствующий файл просто
/// оставляет лаунчер без окна: обновление не должно падать из-за текста.
/// </summary>
public static class Changelog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly Lazy<IReadOnlyList<ChangelogEntry>> Entries = new(Load);

    /// <summary>Вся история изменений, от новой версии к старой.</summary>
    public static IReadOnlyList<ChangelogEntry> All => Entries.Value;

    /// <summary>Запись для точной версии или null, если её нет в списке.</summary>
    public static ChangelogEntry? Find(string version)
        => Entries.Value.FirstOrDefault(entry => string.Equals(entry.Version, version, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ChangelogEntry> Load()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://MineLauncher/Assets/changelog.json"));
            var file = JsonSerializer.Deserialize<ChangelogFile>(stream, JsonOptions);
            return file is null ? Array.Empty<ChangelogEntry>() : file.Entries.ToArray();
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<ChangelogEntry>();
        }
    }

    private sealed class ChangelogFile
    {
        public List<ChangelogEntry> Entries { get; set; } = new();
    }
}
