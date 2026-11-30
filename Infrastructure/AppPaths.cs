namespace DayZPulse.Infrastructure;

/// <summary>
/// Пути самой панели. Всё, что относится к панели — настройки, аудит,
/// журналы, временные файлы — лежит рядом с её исполняемым файлом,
/// чтобы переустановка и перенос панели были предсказуемыми.
/// Данные игровых серверов хранятся отдельно, в папке сервера.
/// </summary>
public static class AppPaths
{
    private static string? _baseDirectory;

    /// <summary>Каталог панели: рядом с исполняемым файлом.</summary>
    public static string BaseDirectory => _baseDirectory ??= ResolveBaseDirectory();

    /// <summary>Данные панели: подкаталог <c>data</c> рядом с панелью.</summary>
    public static string DataRoot => Path.Combine(BaseDirectory, "data");

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string AuditFile => Path.Combine(DataRoot, "audit.log");
    public static string LogsDirectory => Path.Combine(DataRoot, "logs");
    public static string TempDirectory => Path.Combine(DataRoot, "temp");

    /// <summary>
    /// Каталог SteamCMD: рядом с панелью, в подкаталоге <c>steamcmd</c>.
    /// Клиент общий для панели и не зависит от папки конкретного сервера.
    /// </summary>
    public static string SteamCmdDirectory => Path.Combine(BaseDirectory, "steamcmd");

    /// <summary>Веб-интерфейс панели (встроен рядом с исполняемым файлом).</summary>
    public static string WebRoot => Path.Combine(BaseDirectory, "wwwroot");

    /// <summary>
    /// Эталонный (не настроенный) exe клиентского лаунчера: рядом с панелью,
    /// в подкаталоге <c>launcher</c>. Кнопка «Собрать лаунчер» дописывает в
    /// его копию готовый конфиг и отдаёт админу файл для игроков.
    /// </summary>
    public static string LauncherTemplateDirectory => Path.Combine(BaseDirectory, "launcher");

    /// <summary>Куда складываются собранные exe лаунчера (доступно на запись).</summary>
    public static string LauncherBuildDirectory => Path.Combine(DataRoot, "launcher");

    /// <summary>
    /// Встроенная копия веб-части: всегда рядом с исполняемым файлом, даже
    /// если каталог данных вынесен флагом <c>--data-dir</c>. Служит основой,
    /// которую дополняет обновлённая веб-часть из <see cref="WebUiOverride"/>.
    /// </summary>
    public static string EmbeddedWebRoot => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>
    /// Обновляемая веб-часть в каталоге данных. Если она есть, панель отдаёт
    /// статику отсюда, а не из встроенной копии рядом с исполняемым файлом.
    /// Каталог данных (ProgramData) доступен для записи без прав администратора,
    /// поэтому веб-часть обновляется независимо от установщика.
    /// </summary>
    public static string WebUiOverride => Path.Combine(DataRoot, "wwwroot");

    public static void Initialize(string? overrideBaseDirectory = null, bool ensure = true)
    {
        if (!string.IsNullOrWhiteSpace(overrideBaseDirectory))
        {
            _baseDirectory = Path.GetFullPath(overrideBaseDirectory!);
        }
        else
        {
            _baseDirectory ??= ResolveBaseDirectory();
        }

        if (!ensure)
        {
            return;
        }

        foreach (var dir in new[] { DataRoot, LogsDirectory, TempDirectory })
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>
    /// Каталог панели: явная настройка (<c>--data-dir</c> или переменная окружения),
    /// иначе — папка исполняемого файла. Если она недоступна для записи
    /// (например, программа установлена в защищённый каталог), берём каталог
    /// пользователя: в Windows — LocalAppData, в Linux — XDG-каталог данных.
    /// </summary>
    private static string ResolveBaseDirectory()
    {
        var fromEnv = Environment.GetEnvironmentVariable("DAYZPULSE_HOME");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return Path.GetFullPath(fromEnv!);
        }

        var nearExe = AppContext.BaseDirectory;

        if (IsWritable(nearExe))
        {
            return nearExe;
        }

        var fallback = DefaultDataDirectory();

        Directory.CreateDirectory(fallback);
        return fallback;
    }

    /// <summary>
    /// Каталог данных по умолчанию для текущего пользователя. В Linux это
    /// <c>$XDG_DATA_HOME/dayzpulse</c> (обычно <c>~/.local/share/dayzpulse</c>),
    /// в Windows — <c>LocalAppData\DayZPulse</c>.
    /// </summary>
    private static string DefaultDataDirectory()
    {
        if (Platform.PlatformInfo.IsWindows)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayZPulse");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var root = !string.IsNullOrWhiteSpace(xdg)
            ? xdg!
            : Path.Combine(home, ".local", "share");

        return Path.Combine(root, "dayzpulse");
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():n}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Переносит настройки из прежнего расположения (%ProgramData% и подобных)
    /// к панели, если там уже есть файл, а рядом с панелью его ещё нет.
    /// </summary>
    public static void MigrateLegacySettings()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                return;
            }

            foreach (var legacy in LegacyCandidates())
            {
                if (!File.Exists(legacy))
                {
                    continue;
                }

                Directory.CreateDirectory(DataRoot);
                File.Copy(legacy, SettingsFile, overwrite: false);

                // Журналы и аудит переносим рядом.
                var legacyRoot = Path.GetDirectoryName(legacy)!;
                CopyIfExists(Path.Combine(legacyRoot, "audit.log"), AuditFile);

                var legacyLogs = Path.Combine(legacyRoot, "logs");
                if (Directory.Exists(legacyLogs))
                {
                    Directory.CreateDirectory(LogsDirectory);
                    foreach (var file in Directory.EnumerateFiles(legacyLogs, "*.log"))
                    {
                        CopyIfExists(file, Path.Combine(LogsDirectory, Path.GetFileName(file)));
                    }
                }

                return;
            }
        }
        catch
        {
            // Перенос не критичен: панель просто создаст настройки заново.
        }
    }

    private static IEnumerable<string> LegacyCandidates()
    {
        var fromEnv = Environment.GetEnvironmentVariable("DAYZPULSE_DATA");

        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            yield return Path.Combine(fromEnv!, "settings.json");
        }

        if (Platform.PlatformInfo.IsWindows)
        {
            var programData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DayZPulse");
            var localAppData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayZPulse");

            yield return Path.Combine(programData, "settings.json");
            yield return Path.Combine(localAppData, "settings.json");
        }
        else
        {
            // Запуск по старой инструкции из /opt: переносим данные в XDG-каталог.
            yield return "/var/lib/dayzpulse/settings.json";
            yield return "/etc/dayzpulse/settings.json";
            yield return Path.Combine(DefaultDataDirectory(), "settings.json");
        }
    }

    private static void CopyIfExists(string from, string to)
    {
        try
        {
            if (File.Exists(from) && !File.Exists(to))
            {
                File.Copy(from, to);
            }
        }
        catch
        {
            // Игнорируем: часть файлов может быть занята.
        }
    }
}
