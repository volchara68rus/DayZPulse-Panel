using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>
/// Готовит <c>launcher.json</c> — конфиг клиентского лаунчера, который админ
/// кладёт на свой сайт рядом с самим лаунчером. Панель здесь — редактор:
/// собирает актуальный адрес подключения, клиентские моды и параметры связи.
/// </summary>
public static class LauncherService
{
    /// <summary>Собирает объект конфига лаунчера для сервера.</summary>
    public static object Build(ServerProfile profile, string baseUrl)
    {
        var launcher = profile.Launcher ?? new LauncherSettings();
        var server = profile.Server;

        // Моды: либо клиентские из списка модов сервера, либо заданные вручную.
        var mods = launcher.ModsFromServer
            ? profile.ModList
                .Where(m => m.Enabled && !m.ServerOnly)
                .Select(m => new { id = m.WorkshopId, name = m.Name, optional = false })
                .Where(m => m.id.Length > 0 || m.name.Length > 0)
                .ToArray()
            : launcher.Mods
                .Where(m => m.Id.Length > 0 || m.Name.Length > 0)
                .Select(m => new { id = m.Id, name = m.Name, optional = m.Optional })
                .ToArray();

        var host = !string.IsNullOrWhiteSpace(launcher.ConnectHost)
            ? launcher.ConnectHost.Trim()
            : "(укажите адрес сервера)";

        var port = launcher.ConnectPort > 0 ? launcher.ConnectPort : server.Port;

        return new
        {
            version = 1,
            title = string.IsNullOrWhiteSpace(launcher.Title) ? profile.Name : launcher.Title,
            description = launcher.Description,
            news = launcher.News,

            server = new
            {
                connect = host,
                port,
                password = launcher.Password,
                defaultName = launcher.DefaultName,
                extraArguments = launcher.ExtraArguments
            },

            mods,
            modsRequired = !launcher.AllowWithoutMods,

            links = new
            {
                website = launcher.WebsiteUrl,
                community = launcher.CommunityUrl
            },

            ui = new
            {
                logo = launcher.LogoUrl,
                background = launcher.BackgroundUrl,
                accent = string.IsNullOrWhiteSpace(launcher.AccentColor) ? "#3fb950" : launcher.AccentColor
            },

            // Проверки в лаунчере (целостность файлов, процессы).
            check = new
            {
                enabled = launcher.CheckEnabled,
                required = launcher.CheckRequired,
                gameFiles = launcher.CheckGameFiles,
                processes = launcher.CheckProcesses,
                systemInfo = launcher.CollectSystemInfo,
                blockedProcesses = launcher.BlockedProcesses
            },

            // Телеметрия: куда лаунчер шлёт данные игрока и каким токеном.
            // Адрес — внешний (лаунчер работает у игрока, не на localhost).
            telemetry = new
            {
                enabled = launcher.TelemetryEnabled,
                url = string.IsNullOrWhiteSpace(launcher.TelemetryBaseUrl)
                    ? $"{baseUrl}/launcher/ingest"
                    : $"{launcher.TelemetryBaseUrl.TrimEnd('/')}/launcher/ingest",
                token = profile.Tracker.LauncherToken,
                serverId = string.IsNullOrWhiteSpace(profile.Tracker.ServerId) ? profile.Id : profile.Tracker.ServerId,
                sendMods = launcher.SendModList,
                sendSystemInfo = launcher.SendSystemInfo
            }
        };
    }

    /// <summary>
    /// Пишет файл активных «меток» входа, который читает серверный мод:
    /// <c>profiles/DayZPulseCore/launcher_tickets.json</c>. Формат — массив
    /// объектов <c>{ "key": "...", "name": "..." }</c>. Атомарная запись.
    /// </summary>
    public static void WriteTickets(ServerProfile profile, IReadOnlyList<(string Key, string Name)> tickets)
    {
        try
        {
            var path = Path.Combine(ModConfigWriter.ProfilesRoot(profile),
                @"DayZPulseCore\launcher_tickets.json");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var payload = new
            {
                updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                tickets = tickets.Select(t => new { key = t.Key, name = t.Name }).ToArray()
            };

            var temp = path + ".tmp";
            File.WriteAllText(temp, Infrastructure.Json.Serialize(payload));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Метки не критичны: мод просто не пустит игрока.
        }
    }

    /// <summary>Сводка для интерфейса: состояние и предупреждения конфигурации.</summary>
    public static object Describe(ServerProfile profile)    {
        var launcher = profile.Launcher ?? new LauncherSettings();
        var warnings = new List<string>();

        if (launcher.Enabled)
        {
            if (string.IsNullOrWhiteSpace(launcher.ConnectHost))
            {
                warnings.Add("Не указан адрес сервера для подключения — в launcher.json попадёт заглушка.");
            }

            var serverMods = profile.ModList.Count(m => m.Enabled && !m.ServerOnly);
            if (launcher.ModsFromServer && serverMods == 0)
            {
                warnings.Add("У сервера нет клиентских модов — игроки смогут зайти только на ванильный сервер.");
            }

            if (launcher.CheckEnabled && !launcher.CheckRequired)
            {
                warnings.Add("Проверки включены, но не обязательны: нарушения отправляются, игрока не блокируют.");
            }

            if (launcher.RequireLauncher && string.IsNullOrWhiteSpace(launcher.WebsiteUrl))
            {
                warnings.Add("Включён вход «только через лаунчер», но не указан сайт — игроки без лаунчера не узнают, где его взять.");
            }

            if (launcher.TelemetryEnabled && string.IsNullOrWhiteSpace(launcher.TelemetryBaseUrl))
            {
                warnings.Add("Телеметрия включена, но не указан публичный адрес панели — у игроков данные не дойдут (localhost на их ПК не работает).");
            }

            if (launcher.TelemetryEnabled && string.IsNullOrEmpty(profile.Tracker.LauncherToken))
            {
                warnings.Add("Нет токена лаунчера — телеметрия не сможет авторизоваться в панели.");
            }
        }

        return new
        {
            enabled = launcher.Enabled,
            settings = launcher,
            serverMods = profile.ModList
                .Where(m => m.Enabled && !m.ServerOnly)
                .Select(m => new { id = m.WorkshopId, name = m.Name })
                .ToArray(),
            warnings
        };
    }
}
