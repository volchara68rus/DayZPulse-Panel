using DayZPulse.Core;
using DayZPulse.Infrastructure;
using DayZPulse.Models;

namespace DayZPulse.SystemIntegration;

/// <summary>
/// Ограничивает показ и создание папок в браузере только «своими» каталогами:
/// папками серверов и данными панели. Без этого угнанная учётная запись могла
/// бы свободно просматривать (и создавать папки) по всему диску.
/// Открывать весь диск можно явной настройкой панели
/// (<see cref="SystemIntegrationSettings.AllowFileSystemBrowse"/>).
/// </summary>
public static class FileSystemScope
{
    /// <summary>
    /// Лежит ли путь внутри разрешённых каталогов (папок серверов и данных
    /// панели). Решение о полном доступе к диску принимает вызывающий код
    /// (только владелец и только при включённой настройке).
    /// Для <paramref name="settings"/> = null доступны только данные панели
    /// (первый запуск, серверов ещё нет).
    /// </summary>
    public static bool IsAllowed(AppSettings? settings, string requestedPath)
    {
        string full;
        try
        {
            full = Path.GetFullPath(requestedPath.Trim());
        }
        catch
        {
            return false;
        }

        return Roots(settings).Any(root => IsInside(root, full));
    }

    /// <summary>Базовые каталоги, которые всегда доступны для просмотра.</summary>
    public static IReadOnlyList<string> Roots(AppSettings? settings)
    {
        var roots = new List<string>
        {
            // Данные панели: настройки, логи, обновлённая веб-часть, SteamCMD.
            AppPaths.DataRoot,
            AppPaths.BaseDirectory
        };

        if (settings is not null)
        {
            foreach (var profile in settings.Servers)
            {
                roots.Add(ServerPaths.BaseDirectory(profile.Server));
                roots.Add(ServerPaths.WorkingDirectory(profile.Server));
                roots.Add(ServerPaths.DataDirectory(profile.Server));
            }

            var defaultDirectory = (settings.DefaultServerDirectory ?? "").Trim();
            if (defaultDirectory.Length > 0)
            {
                roots.Add(defaultDirectory);
            }
        }

        return roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(TryFullPath)
            .Where(r => r is not null)
            .Select(r => r!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Лежит ли путь внутри корня (или совпадает с ним).</summary>
    private static bool IsInside(string root, string full)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Корень диска («C:\») сам заканчивается разделителем — сравниваем как есть.
        if (trimmed.Length == 0)
        {
            return true;
        }

        return full.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(trimmed + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }
}
