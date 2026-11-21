using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Steam;

/// <summary>Доступное обновление сервера DayZ (по buildid в Steam).</summary>
public sealed record ServerUpdateInfo(bool Checked, bool UpdateAvailable, string? LocalBuild, string? RemoteBuild, DateTimeOffset? RemoteUpdated);

/// <summary>Обновление конкретного мода из Workshop.</summary>
public sealed record ModUpdateInfo(string Id, string WorkshopId, string Name, DateTimeOffset? UpdatedAt, bool UpdateAvailable);

/// <summary>Итог проверки обновлений сервера и модов.</summary>
public sealed record UpdatesInfo(
    DateTimeOffset CheckedAt,
    bool ServerCheckFailed,
    ServerUpdateInfo Server,
    IReadOnlyList<ModUpdateInfo> Mods)
{
    public bool AnyAvailable => Server.UpdateAvailable || Mods.Any(m => m.UpdateAvailable);
    public int ModsAvailable => Mods.Count(m => m.UpdateAvailable);
}

/// <summary>
/// Проверяет, есть ли обновления установленного сервера DayZ и модов из
/// Workshop. Сервер сверяется по buildid (локальный appmanifest против
/// каталога Steam), моды — по времени последнего изменения предмета в Workshop
/// (time_updated) против момента их установки.
/// </summary>
public sealed class SteamUpdateService
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly ILogger<SteamUpdateService> _logger;

    // Кэш результатов: ключ — id сервера. Не долбим Steam на каждый запрос.
    private readonly Dictionary<string, (DateTimeOffset At, UpdatesInfo Info)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    public SteamUpdateService(ILogger<SteamUpdateService> logger)
    {
        _logger = logger;
    }

    /// <summary>Проверяет обновления, по возможности используя свежий кэш.</summary>
    public async Task<UpdatesInfo> CheckAsync(ServerProfile profile, bool force, CancellationToken ct)
    {
        lock (_cache)
        {
            if (!force && _cache.TryGetValue(profile.Id, out var cached) &&
                DateTimeOffset.Now - cached.At < CacheTtl)
            {
                return cached.Info;
            }
        }

        var info = await CheckCoreAsync(profile, ct);

        lock (_cache)
        {
            _cache[profile.Id] = (info.CheckedAt, info);
        }

        return info;
    }

    private async Task<UpdatesInfo> CheckCoreAsync(ServerProfile profile, CancellationToken ct)
    {
        var server = await CheckServerAsync(profile, ct);
        var mods = await CheckModsAsync(profile, ct);

        return new UpdatesInfo(DateTimeOffset.Now, server.Checked == false, server, mods);
    }

    // ----------------------------------------------------------------- сервер

    private async Task<ServerUpdateInfo> CheckServerAsync(ServerProfile profile, CancellationToken ct)
    {
        var localBuild = ReadLocalBuildId(profile);

        try
        {
            var json = await Http.GetStringAsync(
                $"https://api.steamcmd.net/v1/info/{SteamCmdService.DayZServerAppId}", ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("data", out var data) ||
                !data.TryGetProperty(SteamCmdService.DayZServerAppId, out var app) ||
                !app.TryGetProperty("depots", out var depots) ||
                !depots.TryGetProperty("branches", out var branches) ||
                !branches.TryGetProperty("public", out var pub))
            {
                return new ServerUpdateInfo(false, false, localBuild, null, null);
            }

            var remoteBuild = GetString(pub, "buildid");
            DateTimeOffset? remoteUpdated = null;

            var timeUpdated = GetString(pub, "timeupdated");
            if (long.TryParse(timeUpdated, out var ts) && ts > 0)
            {
                remoteUpdated = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
            }

            // Сервер не установлен — сравнивать нечего.
            if (string.IsNullOrEmpty(localBuild) || string.IsNullOrEmpty(remoteBuild))
            {
                return new ServerUpdateInfo(true, false, localBuild, remoteBuild, remoteUpdated);
            }

            var available = !string.Equals(localBuild, remoteBuild, StringComparison.Ordinal);
            return new ServerUpdateInfo(true, available, localBuild, remoteBuild, remoteUpdated);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Не удалось проверить обновление сервера DayZ.");
            return new ServerUpdateInfo(false, false, localBuild, null, null);
        }
    }

    /// <summary>buildid установленного сервера из appmanifest SteamCMD.</summary>
    private static string? ReadLocalBuildId(ServerProfile profile)
    {
        try
        {
            var root = ServerPaths.WorkingDirectory(profile.Server);
            var manifest = Path.Combine(root, "steamapps", $"appmanifest_{SteamCmdService.DayZServerAppId}.acf");

            if (!File.Exists(manifest))
            {
                return null;
            }

            var text = File.ReadAllText(manifest);
            var match = Regex.Match(text, "\"buildid\"\\s+\"(\\d+)\"");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------- моды

    /// <summary>Читает значение JSON как строку независимо от типа (строка/число).</summary>
    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private async Task<IReadOnlyList<ModUpdateInfo>> CheckModsAsync(ServerProfile profile, CancellationToken ct)
    {
        var workshopMods = profile.ModList
            .Where(m => m.Source == ModSource.Workshop && !string.IsNullOrWhiteSpace(m.WorkshopId))
            .ToArray();

        if (workshopMods.Length == 0)
        {
            return [];
        }

        var remoteTimes = await FetchWorkshopTimesAsync(workshopMods.Select(m => m.WorkshopId), ct);

        var result = new List<ModUpdateInfo>(workshopMods.Length);

        foreach (var mod in workshopMods)
        {
            var installedAt = mod.UpdatedAt ?? mod.InstalledAt;

            var available = remoteTimes.TryGetValue(mod.WorkshopId, out var remoteUpdated)
                && installedAt is not null
                && remoteUpdated > installedAt.Value;

            result.Add(new ModUpdateInfo(mod.Id, mod.WorkshopId, mod.Name, installedAt, available));
        }

        return result;
    }

    /// <summary>Время последнего изменения предметов Workshop (time_updated).</summary>
    private async Task<Dictionary<string, DateTimeOffset>> FetchWorkshopTimesAsync(
        IEnumerable<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var list = ids.Distinct(StringComparer.Ordinal).ToArray();

        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("itemcount", list.Length.ToString())
            };

            for (var i = 0; i < list.Length; i++)
            {
                form.Add(new KeyValuePair<string, string>($"publishedfileids[{i}]", list[i]));
            }

            using var content = new FormUrlEncodedContent(form);
            using var response = await Http.PostAsync(
                "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/", content, ct);

            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                !resp.TryGetProperty("publishedfiledetails", out var details))
            {
                return result;
            }

            foreach (var item in details.EnumerateArray())
            {
                var id = item.TryGetProperty("publishedfileid", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                // time_updated приходит и числом, и строкой — читаем безопасно.
                var updated = GetString(item, "time_updated");
                if (long.TryParse(updated, out var ts) && ts > 0)
                {
                    result[id] = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Не удалось получить время обновления модов Workshop.");
        }

        return result;
    }
}
