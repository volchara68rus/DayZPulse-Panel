using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>
/// Собирает <c>launcher.json</c> — конфиг клиентского лаунчера. Один файл
/// обслуживает все серверы панели: общая часть (оформление, проверки,
/// телеметрия) берётся из <see cref="AppSettings.Launcher"/>, а список
/// серверов — из профилей, где включена запись в лаунчере.
/// Панель здесь — редактор; готовый файл админ кладёт на свой сайт или
/// вшивает в exe кнопкой «Собрать лаунчер».
/// </summary>
public static class LauncherService
{
    /// <summary>Клиентские моды сервера (не «только сервер», включённые).</summary>
    public static IReadOnlyList<(string Id, string Name)> ClientMods(ServerProfile profile) =>
        profile.ModList
            .Where(m => m.Enabled && !m.ServerOnly)
            .Select(m => (m.WorkshopId, m.Name))
            .Where(m => m.WorkshopId.Length > 0 || m.Name.Length > 0)
            .ToArray();

    /// <summary>Собирает объект конфига лаунчера по всем серверам панели.</summary>
    public static object Build(AppSettings settings, string baseUrl)
    {
        var shared = settings.Launcher ?? new LauncherSharedSettings();

        var servers = settings.Servers
            .Where(p => p.Launcher?.Enabled == true)
            .Select(p => BuildServer(p, shared, baseUrl))
            .ToArray();

        return new
        {
            version = 2,
            title = string.IsNullOrWhiteSpace(shared.Title) ? "DayZ Pulse" : shared.Title,
            description = shared.Description,
            showSubtitle = shared.ShowSubtitle,
            news = shared.News,

            // Лента новостей тянется с панели онлайн, чтобы правки в панели
            // сразу видели игроки — без пересборки exe. Этот адрес — резервный.
            newsUrl = string.IsNullOrWhiteSpace(shared.TelemetryBaseUrl)
                ? $"{(string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1" : baseUrl.TrimEnd('/'))}/launcher/news"
                : $"{shared.TelemetryBaseUrl.TrimEnd('/')}/launcher/news",

            newsItems = shared.NewsItems
                .Where(n => n.Enabled)
                .OrderByDescending(n => n.Pinned)
                .ThenByDescending(n => n.CreatedAt)
                .Select(n => new
                {
                    title = n.Title,
                    text = n.Text,
                    date = n.Date,
                    tag = n.Tag,
                    image = n.Image,
                    pinned = n.Pinned
                })
                .ToArray(),

            links = new
            {
                website = shared.WebsiteUrl,
                community = shared.CommunityUrl
            },

            ui = new
            {
                logo = shared.LogoUrl,
                background = shared.BackgroundUrl,
                accent = string.IsNullOrWhiteSpace(shared.AccentColor) ? "#3fb950" : shared.AccentColor,
                defaultName = shared.DefaultName
            },

            // Проверки в лаунчере (целостность файлов, процессы).
            check = new
            {
                enabled = shared.CheckEnabled,
                required = shared.CheckRequired,
                gameFiles = shared.CheckGameFiles,
                processes = shared.CheckProcesses,
                systemInfo = shared.CollectSystemInfo,
                blockedProcesses = shared.BlockedProcesses
            },

            // Раскладка интерфейса: экраны и блоки (графический конструктор).
            // Пусто — лаунчер нарисует встроенную раскладку по умолчанию.
            layout = shared.Layout,

            shop = new
            {
                title = shared.ShopTitle,
                note = shared.ShopNote,
                items = shared.ShopItems.Select(i => new
                {
                    name = i.Name,
                    description = i.Description,
                    price = i.Price,
                    image = i.Image,
                    url = i.Url
                }).ToArray()
            },

            support = new
            {
                title = shared.SupportTitle,
                text = shared.SupportText,
                discord = shared.SupportDiscord,
                website = shared.SupportWebsite,
                donate = shared.SupportDonate
            },

            servers
        };
    }

    /// <summary>Одна запись сервера в общем лаунчере.</summary>
    private static object BuildServer(ServerProfile profile, LauncherSharedSettings shared, string baseUrl)
    {
        var launcher = profile.Launcher ?? new ServerLauncherSettings();

        var mods = launcher.ModsFromServer
            ? ClientMods(profile)
                .Select(m => new { id = m.Id, name = m.Name, optional = false })
                .ToArray()
            : launcher.Mods
                .Where(m => m.Id.Length > 0 || m.Name.Length > 0)
                .Select(m => new { id = m.Id, name = m.Name, optional = m.Optional })
                .ToArray();

        var host = !string.IsNullOrWhiteSpace(launcher.ConnectHost)
            ? launcher.ConnectHost.Trim()
            : "(укажите адрес сервера)";

        var port = launcher.ConnectPort > 0 ? launcher.ConnectPort : profile.Server.Port;

        return new
        {
            id = profile.Id,
            name = profile.Name,
            map = profile.Map,
            description = launcher.Description,
            cover = launcher.Cover,
            color = string.IsNullOrWhiteSpace(profile.Color) ? "#3fb950" : profile.Color,

            connect = host,
            port,
            password = launcher.Password,
            extraArguments = shared.ExtraArguments,

            mods,
            modsRequired = !launcher.AllowWithoutMods,

            // Телеметрия: куда лаунчер шлёт данные игрока и каким токеном.
            // Адрес — внешний (лаунчер работает у игрока, не на localhost).
            telemetry = new
            {
                enabled = shared.TelemetryEnabled,
                url = string.IsNullOrWhiteSpace(shared.TelemetryBaseUrl)
                    ? $"{baseUrl}/launcher/ingest"
                    : $"{shared.TelemetryBaseUrl.TrimEnd('/')}/launcher/ingest",
                token = profile.Tracker.LauncherToken,
                serverId = string.IsNullOrWhiteSpace(profile.Tracker.ServerId) ? profile.Id : profile.Tracker.ServerId,
                sendMods = shared.SendModList,
                sendSystemInfo = shared.SendSystemInfo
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
                "DayZPulseCore/launcher_tickets.json");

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

    /// <summary>Сводка для интерфейса: общая часть + записи серверов и предупреждения.</summary>
    public static object Describe(AppSettings settings)
    {
        var shared = settings.Launcher ?? new LauncherSharedSettings();

        // В форме показываем ВСЕ серверы (включённые и нет), иначе выключенный
        // сервер не вернуть в лаунчер. В launcher.json попадут только включённые
        // (см. Build).
        var servers = settings.Servers
            .Select(DescribeServer)
            .ToArray();

        var enabledCount = settings.Servers.Count(p => p.Launcher?.Enabled == true);

        var warnings = new List<string>();

        if (shared.Enabled && enabledCount == 0)
        {
            warnings.Add("Лаунчер включён, но ни у одного сервера не отмечен вход через лаунчер — игрокам нечего выбирать.");
        }

        if (shared.Enabled && shared.TelemetryEnabled && string.IsNullOrWhiteSpace(shared.TelemetryBaseUrl))
        {
            warnings.Add("Телеметрия включена, но не указан публичный адрес панели — у игроков данные не дойдут (localhost на их ПК не работает).");
        }

        foreach (var (name, warning) in ServerWarnings(settings))
        {
            warnings.Add($"[{name}] {warning}");
        }

        return new
        {
            enabled = shared.Enabled,
            settings = shared,
            servers,
            warnings
        };
    }

    /// <summary>Сводка по одному серверу для формы списка.</summary>
    private static object DescribeServer(ServerProfile profile)
    {
        var launcher = profile.Launcher ?? new ServerLauncherSettings();

        return new
        {
            id = profile.Id,
            name = profile.Name,
            color = profile.Color,
            map = profile.Map,
            mapLabel = MapLabel(profile.Map),

            enabled = launcher.Enabled,
            connectHost = launcher.ConnectHost,
            connectPort = launcher.ConnectPort > 0 ? launcher.ConnectPort : profile.Server.Port,
            password = launcher.Password,
            description = launcher.Description,
            cover = launcher.Cover,
            modsFromServer = launcher.ModsFromServer,
            allowWithoutMods = launcher.AllowWithoutMods,
            requireLauncher = launcher.RequireLauncher,
            launcherTicketSeconds = launcher.LauncherTicketSeconds,

            mods = launcher.Mods,
            serverMods = ClientMods(profile)
                .Select(m => new { id = m.Id, name = m.Name })
                .ToArray(),

            hasLauncherToken = !string.IsNullOrEmpty(profile.Tracker.LauncherToken)
        };
    }

    /// <summary>Предупреждения по каждому включённому серверу.</summary>
    private static IEnumerable<(string Name, string Warning)> ServerWarnings(AppSettings settings)
    {
        var shared = settings.Launcher ?? new LauncherSharedSettings();

        foreach (var profile in settings.Servers)
        {
            if (profile.Launcher?.Enabled != true)
            {
                continue;
            }

            var launcher = profile.Launcher;

            if (string.IsNullOrWhiteSpace(launcher.ConnectHost))
            {
                yield return (profile.Name, "Не указан адрес сервера для подключения — в launcher.json попадёт заглушка.");
            }

            if (launcher.ModsFromServer && ClientMods(profile).Count == 0)
            {
                yield return (profile.Name, "Нет клиентских модов — игроки смогут зайти только на ванильную сборку.");
            }

            if (launcher.RequireLauncher && string.IsNullOrWhiteSpace(shared.WebsiteUrl))
            {
                yield return (profile.Name, "Включён вход «только через лаунчер», но не указан сайт — где взять лаунчер, игроки не узнают.");
            }

            if (shared.TelemetryEnabled && string.IsNullOrEmpty(profile.Tracker.LauncherToken))
            {
                yield return (profile.Name, "Нет токена лаунчера — телеметрия не сможет авторизоваться в панели.");
            }
        }
    }

    /// <summary>Понятное название карты из идентификатора.</summary>
    private static string MapLabel(string? map) => map switch
    {
        "chernarusplus" => "Черноруссия",
        "enoch" => "Ливония",
        "sakhal" => "Сахалин",
        "namalsk" => "Намальск",
        "deerisle" => "Дир-Айл",
        "livonia" => "Ливония",
        _ => map ?? ""
    };
}
