namespace DayZPulse.Models;

/// <summary>
/// Полный набор настроек приложения. Общие параметры (веб-интерфейс, владелец,
/// журналирование) хранятся здесь, а всё, что относится к конкретному серверу
/// DayZ, живёт в <see cref="ServerProfile"/>.
/// </summary>
public sealed class AppSettings
{
    public WebSettings Web { get; set; } = new();
    public PanelUpdateSettings PanelUpdate { get; set; } = new();
    public AuthSettings Auth { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();
    public SteamSettings Steam { get; set; } = new();

    /// <summary>Системная интеграция: автозапуск трея, ярлык (Windows/Linux).</summary>
    public SystemIntegrationSettings System { get; set; } = new();

    /// <summary>Общие заметки панели для администраторов.</summary>
    public List<PanelNote> Notes { get; set; } = [];

    /// <summary>
    /// Клиентский лаунчер: <b>один exe на всю панель</b>, обслуживающий
    /// несколько серверов списком. Здесь общая часть — оформление, проверки,
    /// телеметрия; всё, что относится к конкретному серверу (адрес, моды,
    /// метка входа), хранится в профиле сервера.
    /// </summary>
    public LauncherSharedSettings Launcher { get; set; } = new();

    /// <summary>Серверы DayZ, которыми управляет панель. Может быть пустым до добавления первого.</summary>
    public List<ServerProfile> Servers { get; set; } = [];

    /// <summary>Идентификатор сервера, открытого по умолчанию.</summary>
    public string? DefaultServerId { get; set; }

    /// <summary>
    /// Папка сервера, выбранная при первом запуске. Пустая по умолчанию:
    /// пользователь указывает её сам, и она же задаёт каталог SteamCMD.
    /// </summary>
    public string DefaultServerDirectory { get; set; } = "";

    /// <summary>
    /// Настройки одиночного сервера из версий до мультисерверности.
    /// Читаются только для переноса и больше не записываются.
    /// </summary>
    public ServerSettings? Server { get; set; }
    public TrackerSettings? Tracker { get; set; }
    public BackupSettings? Backups { get; set; }
    public List<ConfigFileEntry>? ConfigFiles { get; set; }
    public List<ScheduledJob>? Schedule { get; set; }
}

/// <summary>Один сервер DayZ: свои настройки, мод, копии и расписание.</summary>
public sealed class ServerProfile
{
    /// <summary>Короткий идентификатор для API и адресов (латиница, цифры, «-», «_»).</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "Сервер DayZ";

    public bool Enabled { get; set; } = true;

    /// <summary>Цвет метки в интерфейсе (HEX).</summary>
    public string Color { get; set; } = "#3fb950";

    /// <summary>Карта сервера: chernarusplus, enoch, sakhal, namalsk и т.п.</summary>
    public string Map { get; set; } = "chernarusplus";

    public ServerSettings Server { get; set; } = new();
    public TrackerSettings Tracker { get; set; } = new();
    public BackupSettings Backups { get; set; } = new();
    public List<ConfigFileEntry> ConfigFiles { get; set; } = CreateDefaultConfigFiles();
    public List<ScheduledJob> Schedule { get; set; } = [];

    /// <summary>Список модов сервера: Workshop и локальные.</summary>
    public List<ServerMod> ModList { get; set; } = [];

    /// <summary>Настройки работы с модами (автообновление и т.п.).</summary>
    public ModSettings ModSettings { get; set; } = new();

    /// <summary>Стартовые наборы новых игроков (общий и по полу).</summary>
    public SpawnKits SpawnKits { get; set; } = new();

    /// <summary>Пресеты для выдачи игрокам на время.</summary>
    public List<GrantPreset> GrantPresets { get; set; } = [];

    /// <summary>Запись этого сервера в общем лаунчере (адрес, моды, метки входа).</summary>
    public ServerLauncherSettings Launcher { get; set; } = new();

    public static List<ConfigFileEntry> CreateDefaultConfigFiles() =>
    [
        new ConfigFileEntry { Name = "Конфигурация сервера", Path = "serverDZ.cfg", Description = "Основной файл настроек DayZ" },
        new ConfigFileEntry { Name = "Бан-лист", Path = "bans.txt", Description = "Список забаненных игроков" },
        new ConfigFileEntry { Name = "Погода", Path = "cfggameplay.json", Description = "Игровые настройки" }
    ];

    /// <summary>Приводит идентификатор к безопасному виду.</summary>
    public static string Slugify(string value, string fallback = "server")
    {
        var builder = new System.Text.StringBuilder();
        foreach (var ch in (value ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
            else if (ch is '-' or '_' or ' ' or '.')
            {
                if (builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length is 0 or > 40)
        {
            slug = slug.Length > 40 ? slug[..40].Trim('-') : fallback;
        }

        return slug.Length > 0 ? slug : fallback;
    }
}

/// <summary>Источник мода: из Steam Workshop или локальная папка.</summary>
public enum ModSource
{
    Workshop,
    Local
}

/// <summary>Один мод сервера: ссылка/папка, папка установки, автообновление.</summary>
public sealed class ServerMod
{
    /// <summary>Стабильный идентификатор записи.</summary>
    public string Id { get; set; } = "";

    /// <summary>Workshop ID (для модов из мастерской).</summary>
    public string WorkshopId { get; set; } = "";

    /// <summary>Человеческое название мода.</summary>
    public string Name { get; set; } = "";

    public ModSource Source { get; set; } = ModSource.Workshop;

    /// <summary>
    /// Символическая папка мода на сервере (например <c>@CF</c>). Именно она
    /// идёт в <c>-mod=</c>. Пусто — папка ещё не определена.
    /// </summary>
    public string Folder { get; set; } = "";

    /// <summary>Для локального мода — исходный путь, откуда он подключён/скопирован.</summary>
    public string LocalPath { get; set; } = "";

    /// <summary>
    /// Серверный мод: подключается через <c>-serverMod=</c> и нужен только серверу.
    /// Иначе — клиентский мод (<c>-mod=</c>), его должны поставить и игроки.
    /// </summary>
    public bool ServerOnly { get; set; }

    /// <summary>Автоматически обновлять из Workshop.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Подключать в параметры запуска сервера (-mod= / -serverMod=).</summary>
    public bool Enabled { get; set; } = true;

    public DateTimeOffset? InstalledAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Общие настройки модов сервера.</summary>
public sealed class ModSettings
{
    /// <summary>Обновлять моды из Workshop при запуске сервера.</summary>
    public bool UpdateOnStart { get; set; } = true;

    /// <summary>Проверять обновления раз в сутки в фоне.</summary>
    public bool AutoUpdateDaily { get; set; } = true;

    /// <summary>Удалять временные файлы Steam после загрузки.</summary>
    public bool CleanupAfterDownload { get; set; } = true;
}

/// <summary>
/// Общая часть настроек клиентского лаунчера: <b>один exe на всю панель</b>,
/// который показывает игроку список серверов. Здесь оформление, проверки и
/// телеметрия. Адрес, моды и метки входа — у каждого сервера свои
/// (<see cref="ServerLauncherSettings"/>).
/// </summary>
public sealed class LauncherSharedSettings
{
    /// <summary>Готовить и показывать раздел лаунчера (иначе он скрыт).</summary>
    public bool Enabled { get; set; }

    /// <summary>Заголовок в лаунчере (обычно название проекта/сети).</summary>
    public string Title { get; set; } = "";

    /// <summary>Описание/подзаголовок под названием.</summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// Показывать подзаголовок (Description) под названием проекта в верхней
    /// полосе. По умолчанию выключено: обычно достаточно одного названия.
    /// </summary>
    public bool ShowSubtitle { get; set; }

    /// <summary>Новости в формате Markdown (старое поле, для совместимости).</summary>
    public string News { get; set; } = "";

    /// <summary>Список новостей проекта: заголовок, дата, текст, картинка.</summary>
    public List<NewsItem> NewsItems { get; set; } = [];

    /// <summary>Предлагать игроку собственный ник (его можно менять в лаунчере).</summary>
    public string DefaultName { get; set; } = "";

    /// <summary>Дополнительные аргументы запуска DayZ для всех серверов (пробелом).</summary>
    public string ExtraArguments { get; set; } = "";

    // ------------------------------------------------------------------ ссылки

    /// <summary>Сайт проекта (ссылка в лаунчере).</summary>
    public string WebsiteUrl { get; set; } = "";

    /// <summary>Discord/форум (ссылка в лаунчере).</summary>
    public string CommunityUrl { get; set; } = "";

    /// <summary>URL логотипа для шапки лаунчера.</summary>
    public string LogoUrl { get; set; } = "";

    /// <summary>URL фоновой картинки.</summary>
    public string BackgroundUrl { get; set; } = "";

    /// <summary>Акцентный цвет интерфейса лаунчера (HEX).</summary>
    public string AccentColor { get; set; } = "#3fb950";

    // ---------------------------------------------------------------- античит

    /// <summary>Включить клиентские проверки в лаунчере (целостность, процессы).</summary>
    public bool CheckEnabled { get; set; }

    /// <summary>
    /// Обязательные проверки: игрок не сможет зайти без согласия и успешных
    /// проверок. Иначе нарушения только отправляются в панель.
    /// </summary>
    public bool CheckRequired { get; set; }

    /// <summary>Сверять хеши файлов игры (обнаружение правленых данных).</summary>
    public bool CheckGameFiles { get; set; } = true;

    /// <summary>Искать известные читы/инжекторы среди процессов.</summary>
    public bool CheckProcesses { get; set; } = true;

    /// <summary>Собирать сведения о системе (для корреляции аккаунтов).</summary>
    public bool CollectSystemInfo { get; set; } = true;

    /// <summary>
    /// Список имён процессов-читы/инжекторов (по строке в файле проверок,
    /// здесь дублируется для правки из панели). Пусто — берётся встроенный список.
    /// </summary>
    public List<string> BlockedProcesses { get; set; } = [];

    // -------------------------------------------------------------- телеметрия

    /// <summary>Собирать и отправлять данные игрока в панель.</summary>
    public bool TelemetryEnabled { get; set; } = true;

    /// <summary>
    /// Публичный адрес панели для телеметрии (например, <c>https://panel.example.com</c>
    /// или <c>http://1.2.3.4:8730</c>). Лаунчер работает у игрока на другом
    /// компьютере, поэтому 127.0.0.1 ему не подходит — укажите внешний адрес.
    /// Пусто — в launcher.json попадёт localhost (годится только для тестов).
    /// </summary>
    public string TelemetryBaseUrl { get; set; } = "";

    /// <summary>Отправлять в панель список модов клиента (для сверки с сервером).</summary>
    public bool SendModList { get; set; } = true;

    /// <summary>Отправлять сведения о системе (HWID, железо).</summary>
    public bool SendSystemInfo { get; set; } = true;

    /// <summary>
    /// Имя собранного exe лаунчера: админ скачивает его из панели — это
    /// готовый файл с вшитым конфигом. Нужно, чтобы подпись и имя файла
    /// совпадали у всех серверов.
    /// </summary>
    public string ExeName { get; set; } = "DayZPulseLauncher.exe";

    /// <summary>Папка, куда складывается собранный exe (по умолчанию — каталог данных).</summary>
    public string BuildDirectory { get; set; } = "";

    /// <summary>
    /// Раскладка интерфейса лаунчера (экраны и блоки). Пусто — лаунчер
    /// использует встроенную раскладку по умолчанию.
    /// </summary>
    public LauncherLayout? Layout { get; set; }

    // ------------------------------------------------------------------ магазин

    public string ShopTitle { get; set; } = "Магазин сервера";
    public string ShopNote { get; set; } = "";
    public List<LauncherShopItem> ShopItems { get; set; } = [];

    // --------------------------------------------------------------- поддержка

    public string SupportTitle { get; set; } = "Поддержка";
    public string SupportText { get; set; } = "";
    public string SupportDiscord { get; set; } = "";
    public string SupportWebsite { get; set; } = "";
    public string SupportDonate { get; set; } = "";
}

/// <summary>Товар/услуга в магазине лаунчера.</summary>
public sealed class LauncherShopItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Price { get; set; } = "";
    public string Image { get; set; } = "";
    public string Url { get; set; } = "";
}

/// <summary>
/// Настройки лаунчера для одного сервера: адрес подключения, клиентские моды
/// и фильтр «только через лаунчер». Эти записи образуют список серверов
/// внутри одного <c>launcher.json</c>.
/// </summary>
public sealed class ServerLauncherSettings
{
    /// <summary>Показывать этот сервер в лаунчере.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Адрес сервера для -connect. Пусто — берём внешний адрес, указанный админом,
    /// или (если его нет) подставляем localhost как заглушку.
    /// </summary>
    public string ConnectHost { get; set; } = "";

    /// <summary>Порт подключения (обычно игровой порт сервера).</summary>
    public int ConnectPort { get; set; }

    /// <summary>Пароль сервера (если задан в конфиге сервера).</summary>
    public string Password { get; set; } = "";

    /// <summary>Короткое описание сервера в списке лаунчера.</summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// Обложка карточки сервера в лаунчере: URL картинки (рекомендуется,
    /// например 1200×800) или локальный путь. Пусто — градиент от цвета сервера.
    /// </summary>
    public string Cover { get; set; } = "";

    // ------------------------------------------------------------- моды и запуск

    /// <summary>
    /// Клиентские моды для лаунчера: id (Workshop) и имя. Формируется из
    /// списка модов сервера, но можно переопределить (например, убрать служебные).
    /// </summary>
    public List<LauncherMod> Mods { get; set; } = [];

    /// <summary>Автоматически подставлять клиентские моды из списка модов сервера.</summary>
    public bool ModsFromServer { get; set; } = true;

    /// <summary>Разрешить вход без мода/с урезанным набором (предупреждение, но пустить).</summary>
    public bool AllowWithoutMods { get; set; } = true;

    /// <summary>
    /// Пускать на сервер только игроков, запустивших игру через лаунчер.
    /// Мод при входе сверяет свежую «метку» лаунчера для этого игрока и кикает
    /// остальных. Это фильтр, а не запрет на уровне протокола DayZ.
    /// </summary>
    public bool RequireLauncher { get; set; }

    /// <summary>Сколько секунд действует метка входа через лаунчер.</summary>
    public int LauncherTicketSeconds { get; set; } = 180;
}

/// <summary>Мод для лаунчера: id в Workshop и отображаемое имя.</summary>
public sealed class LauncherMod
{
    /// <summary>Workshop ID.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Необязательный мод: можно не ставить (например, клиентские удобства).</summary>
    public bool Optional { get; set; }
}


public sealed class TrackerSettings
{
    /// <summary>Принимать данные от мода DayZPulse.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Токен, который мод передаёт в заголовке X-Api-Token. У каждого сервера свой.</summary>
    public string ApiToken { get; set; } = "";

    /// <summary>
    /// Отдельный токен для лаунчера: он попадает в launcher.json, который
    /// скачивают игроки, поэтому не должен совпадать с ApiToken (тот даёт
    /// доступ к командам сервера). По этому токену принимается только
    /// телеметрия лаунчера.
    /// </summary>
    public string LauncherToken { get; set; } = "";

    /// <summary>Идентификатор сервера в моде (SERVER_ID в config.json).</summary>
    public string ServerId { get; set; } = "";

    /// <summary>Считать данные устаревшими через столько секунд.</summary>
    public int StaleSeconds { get; set; } = 30;

    /// <summary>Хранить историю позиций, дней.</summary>
    public int RetentionDays { get; set; } = 14;

    /// <summary>Автоматически писать config.json для мода в profiles/DayZPulseCore.</summary>
    public bool AutoConfigureMod { get; set; } = true;

    /// <summary>Читать админ-логи для килфида и чата.</summary>
    public bool ReadAdminLogs { get; set; } = true;
}

public sealed class SteamSettings
{
    /// <summary>Аккаунт Steam, под которым выполняется вход (для SteamCMD).</summary>
    public string Username { get; set; } = "";
    /// <summary>Вход выполнен и сессия сохранена.</summary>
    public bool LoggedIn { get; set; }

    /// <summary>Когда выполнялся последний удачный вход.</summary>
    public DateTimeOffset? LoggedInAt { get; set; }

    /// <summary>Последняя ошибка входа (например, требуется код Steam Guard).</summary>
    public string? LastError { get; set; }

    /// <summary>Каталог SteamCMD. Пусто = каталог данных панели + steamcmd.</summary>
    public string Directory { get; set; } = "";

    /// <summary>Скачивать и обновлять SteamCMD автоматически.</summary>
    public bool AutoInstall { get; set; } = true;

    /// <summary>SteamCMD установлен и готов к работе (по версии файла).</summary>
    public bool Installed { get; set; }

    public DateTimeOffset? InstalledAt { get; set; }

    /// <summary>Базовый адрес сайта с модом панели (dayzpulse.ru по умолчанию).</summary>
    public string PanelModBaseUrl { get; set; } = "https://dayzpulse.ru";

    /// <summary>Установленная версия мода панели.</summary>
    public string PanelModVersion { get; set; } = "";

    public DateTimeOffset? PanelModUpdatedAt { get; set; }
}

public sealed class WebSettings
{
    /// <summary>Порт локального веб-интерфейса.</summary>
    public int Port { get; set; } = 8730;

    /// <summary>Адрес прослушивания. По умолчанию только локальная машина.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>Разрешить доступ из локальной сети (не только с этой машины).</summary>
    public bool AllowRemote { get; set; }

    /// <summary>Открывать браузер при старте в режиме трея.</summary>
    public bool OpenBrowserOnStart { get; set; } = true;

    public string Url => $"http://{(AllowRemote ? "0.0.0.0" : BindAddress)}:{Port}";
}

/// <summary>
/// Обновление самой панели (код и веб-часть) без установщика.
/// </summary>
public sealed class PanelUpdateSettings
{
    /// <summary>Версия, до которой панель обновлялась в последний раз.</summary>
    public string LastVersion { get; set; } = "";

    /// <summary>Когда панель обновлялась в последний раз.</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Проверять наличие обновления панели автоматически при запуске.</summary>
    public bool AutoCheck { get; set; } = true;
}

/// <summary>
/// Системная интеграция панели: настройки, не привязанные к конкретному
/// серверу (автозапуск значка в трее, ярлык на рабочем столе в Linux).
/// </summary>
public sealed class SystemIntegrationSettings
{
    /// <summary>
    /// Автозапускать значок панели в трее при входе пользователя (Windows).
    /// Это намерение пользователя: служба при старте восстанавливает запись
    /// автозапуска, только если здесь включено (иначе выключенный вручную
    /// автозапуск включался бы снова).
    /// </summary>
    public bool TrayAutostart { get; set; } = true;

    /// <summary>
    /// Создавать ярлык панели на рабочем столе / в меню приложений (Linux).
    /// Нужно для headless-сервера: без трея это единственный быстрый способ
    /// открыть панель.
    /// </summary>
    public bool DesktopShortcut { get; set; } = true;

    /// <summary>
    /// Разрешить в браузерном выборе папки просматривать всю файловую систему,
    /// а не только папки серверов и данные панели. По умолчанию выключено:
    /// угнанная учётная запись не должна свободно ходить по всему диску.
    /// </summary>
    public bool AllowFileSystemBrowse { get; set; }
}

/// <summary>
/// Заметка администраторов панели. Общая для всей панели: любой админ видит и
/// оставляет заметки. Прочтение — по имени пользователя: кто открыл ленту,
/// тот и отметился прочитавшим.
/// </summary>
public sealed class PanelNote
{
    /// <summary>Стабильный идентификатор заметки.</summary>
    public string Id { get; set; } = "";

    /// <summary>Автор заметки.</summary>
    public string Author { get; set; } = "";

    /// <summary>Текст заметки.</summary>
    public string Text { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Пользователи, которые прочли заметку.</summary>
    public List<NoteRead> Reads { get; set; } = [];
}

/// <summary>Отметка о прочтении заметки конкретным пользователем.</summary>
public sealed class NoteRead
{
    public string User { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Новость проекта для клиентского лаунчера: заголовок, дата, текст и
/// необязательная картинка. Хранится в настройках панели, попадает в
/// <c>launcher.json</c> и показывается игрокам в ленте новостей.
/// </summary>
public sealed class NewsItem
{
    public string Id { get; set; } = "";

    public string Title { get; set; } = "";
    public string Text { get; set; } = "";

    /// <summary>Дата новости в свободной форме («12 декабря»).</summary>
    public string Date { get; set; } = "";

    /// <summary>Метка/категория («Обновление», «Событие»).</summary>
    public string Tag { get; set; } = "";

    /// <summary>URL картинки (необязательно).</summary>
    public string Image { get; set; } = "";

    /// <summary>Закреплена наверху ленты.</summary>
    public bool Pinned { get; set; }

    /// <summary>Показывать в лаунчере.</summary>
    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Учётная запись администратора панели с ограниченными правами.</summary>
public sealed class AdminAccount
{
    /// <summary>Стабильный идентификатор (латиница/цифры), по нему правят запись.</summary>
    public string Id { get; set; } = "";

    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
    public int PasswordIterations { get; set; } = 210_000;

    public bool Enabled { get; set; } = true;

    /// <summary>Доступ ко всем разделам (владелец всегда).</summary>
    public bool AllSections { get; set; }

    /// <summary>Разрешённые разделы панели (ключи из VIEWS: dashboard, console, …).</summary>
    public List<string> Sections { get; set; } = [];

    /// <summary>
    /// Разрешённые серверы (id профиля). Пусто и <see cref="AllServers"/> = false —
    /// доступ ко всем серверам панели.
    /// </summary>
    public List<string> Servers { get; set; } = [];

    /// <summary>Доступ ко всем серверам панели.</summary>
    public bool AllServers { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class AuthSettings
{
    public bool Enabled { get; set; } = true;
    public string Username { get; set; } = "admin";
    public string PasswordHash { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
    public int PasswordIterations { get; set; } = 600_000;
    public int SessionHours { get; set; } = 12;

    /// <summary>Владелец панели создан (первый запуск пройден).</summary>
    public bool OwnerCreated { get; set; }

    public string? OwnerName { get; set; }
    public DateTimeOffset? OwnerCreatedAt { get; set; }

    /// <summary>Администраторы с ограниченными правами (владелец хранится отдельно).</summary>
    public List<AdminAccount> Admins { get; set; } = [];
}

public sealed class ServerSettings
{
    /// <summary>
    /// Базовая папка сервера DayZ по умолчанию. Подставляется, только когда
    /// владелец не указал свой путь. В Windows — <c>C:\DayZServer</c>,
    /// в Linux — <c>~/dayz_server</c>.
    /// </summary>
    public static string DefaultBaseDirectory =>
        Platform.PlatformInfo.IsWindows
            ? @"C:\DayZServer"
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dayz_server");

    /// <summary>Путь к исполняемому файлу сервера. Пусто = файл ищется в базовой папке.</summary>
    public string ExecutablePath { get; set; } = "";

    /// <summary>Базовая папка сервера. Пусто = значение по умолчанию C:\DayZServer.</summary>
    public string BaseDirectory { get; set; } = DefaultBaseDirectory;

    /// <summary>
    /// Разрешить каталоги вне базовой папки
    /// (например, чтобы указать exe в другом месте на диске).
    /// </summary>
    public bool AllowDirectoryOutsideBase { get; set; }

    /// <summary>Рабочий каталог. Пусто = базовая папка.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>Имя исполняемого файла в базовой папке, если путь не задан явно.</summary>
    public string ExecutableName { get; set; } = Platform.PlatformInfo.DefaultServerExecutable;

    /// <summary>Аргументы запуска. Поддерживаются токены {exe} {workingDir} {port} {config} {profiles} {mods}.</summary>
    public string Arguments { get; set; } = "-config={config} -port={port} -profiles={profiles} -dologs -adminlog -netlog -freezecheck";

    public string ConfigFile { get; set; } = "serverDZ.cfg";
    public string ProfilesDirectory { get; set; } = "profiles";
    public int Port { get; set; } = 2302;
    public string Mods { get; set; } = "";

    /// <summary>Серверные моды (<c>-serverMod=</c>): только на сервере.</summary>
    public string ServerMods { get; set; } = "";

    public string ExtraArguments { get; set; } = "";

    /// <summary>Команда, отправляемая в stdin процесса при корректной остановке.</summary>
    public string StopCommand { get; set; } = "quit";
    public bool UseStopCommand { get; set; }
    public bool RedirectStandardInput { get; set; } = true;
    public int GracefulStopSeconds { get; set; } = 20;

    // ------------------------------------------------------------- RCON
    // BattlEye RCON: живая консоль сервера, команды (say, kick, ban…),
    // список игроков. Пароль и порт хранятся в battleye\beserver_x64.cfg.

    /// <summary>Порт RCON. 0 = порт игры + 4.</summary>
    public int RconPort { get; set; }

    /// <summary>Пароль RCON. Пусто = сгенерировать и записать в beserver_x64.cfg.</summary>
    public string RconPassword { get; set; } = "";

    /// <summary>Подключаться к RCON автоматически при запуске сервера.</summary>
    public bool RconEnabled { get; set; } = true;

    public bool StartOnLaunch { get; set; }
    public bool AutoRestartOnCrash { get; set; } = true;
    public int AutoRestartDelaySeconds { get; set; } = 15;
    public int MaxAutoRestarts { get; set; } = 5;
    public int AutoRestartWindowMinutes { get; set; } = 30;

    /// <summary>Кодировка вывода сервера: utf-8, windows-1251, oem (866) или system.</summary>
    public string ConsoleEncoding { get; set; } = "utf-8";

    /// <summary>Приоритет процесса: Normal, AboveNormal, High, BelowNormal, Idle.</summary>
    public string ProcessPriority { get; set; } = "AboveNormal";

    public bool ClearConsoleOnStart { get; set; } = true;

    public Dictionary<string, string> EnvironmentVariables { get; set; } = new();
}

public sealed class BackupSettings
{
    public bool Enabled { get; set; } = true;
    public int RetentionCount { get; set; } = 10;

    /// <summary>Что включать в архив: пути относительно рабочего каталога сервера.</summary>
    public List<string> Includes { get; set; } = ["serverDZ.cfg", "profiles", "mpmissions", "bans.txt"];

    public List<string> ExcludePatterns { get; set; } = ["*.tmp", "*.pid", "*.rpt.tmp"];

    /// <summary>Fastest, Optimal или SmallestSize.</summary>
    public string CompressionLevel { get; set; } = "Fastest";

    /// <summary>Останавливать сервер на время создания резервной копии.</summary>
    public bool StopServerDuringBackup { get; set; }

    /// <summary>Резервное копирование логов сервера.</summary>
    public LogBackupSettings Logs { get; set; } = new();

    /// <summary>Сколько копий сохранения мира хранить.</summary>
    public int WorldRetentionCount { get; set; } = 10;

    /// <summary>
    /// Сохранять мир автоматически перед запуском и перезапуском сервера
    /// (копия делается, пока сервер остановлен, — до старта).
    /// </summary>
    public bool WorldBackupOnStart { get; set; }
}

/// <summary>Настройки бэкапов и хранения логов сервера.</summary>
public sealed class LogBackupSettings
{
    /// <summary>Включить резервное копирование логов.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Архивировать существующие логи при запуске сервера и начинать с чистых:
    /// старые логи упаковываются в zip и переносятся в резервные копии.
    /// </summary>
    public bool OnStart { get; set; } = true;

    /// <summary>Создавать копию по расписанию (интервал в часах).</summary>
    public int IntervalHours { get; set; } = 12;

    /// <summary>Хранить копий логов.</summary>
    public int RetentionCount { get; set; } = 5;

    /// <summary>Хранить сами логи сервера, дней (0 — не удалять).</summary>
    public int LogRetentionDays { get; set; } = 14;

    /// <summary>Сжимать копии логов в zip.</summary>
    public bool Compress { get; set; } = true;
}

public sealed class LoggingSettings
{
    public int MaxConsoleLines { get; set; } = 5000;
    public bool WriteServerLogFile { get; set; } = true;
    public int LogRetentionDays { get; set; } = 14;
    public string MinimumLevel { get; set; } = "Information";
}

public sealed class ConfigFileEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Editable { get; set; } = true;
    public bool ReadOnly { get; set; }
}

public sealed class ScheduledJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public string Name { get; set; } = "";
    /// <summary>start | stop | restart | backup | command | message</summary>
    public string Type { get; set; } = "backup";
    public bool Enabled { get; set; }
    /// <summary>daily | interval</summary>
    public string Mode { get; set; } = "daily";
    /// <summary>Время запуска в формате HH:mm (для режима daily).</summary>
    public string Time { get; set; } = "04:00";
    public int IntervalMinutes { get; set; } = 360;
    /// <summary>Доп. данные: текст команды (command) или сообщение (message).</summary>
    public string Payload { get; set; } = "";

    /// <summary>
    /// За сколько минут до планового перезапуска заблокировать вход новым
    /// игрокам (#lock). 0 — не блокировать. Работает только для типа restart.
    /// </summary>
    public int LockLeadMinutes { get; set; } = 4;
    public DateTimeOffset? LastRun { get; set; }
}
