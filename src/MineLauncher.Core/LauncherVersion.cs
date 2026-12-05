namespace MineLauncher.Core;

/// <summary>
/// Версия лаунчера для тех мест, где строка нужна во время работы: статус-бар и User-Agent.
/// Номер приходит из Directory.Build.props, поэтому зашитых "1.7.4"/"1.7.8" в коде больше нет —
/// именно они расходились с версией сборки и вводили Modrinth и логи в заблуждение.
/// </summary>
public static class LauncherVersion
{
    /// <summary>"1.8.6": Major.Minor.Build ассамблеи, без ревизии.</summary>
    public static string Short => typeof(LauncherVersion).Assembly.GetName().Version is { } version
        ? $"{version.Major}.{version.Minor}.{version.Build}"
        : "0.0.0";

    /// <summary>Описательный User-Agent, который требует Modrinth; версия в нём — версия этой сборки.</summary>
    public static string UserAgent => $"MineLauncher/{Short} (contact@example.com)";
}
