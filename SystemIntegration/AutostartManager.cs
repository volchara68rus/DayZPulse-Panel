using DayZPulse.Infrastructure;
using DayZPulse.Platform;

namespace DayZPulse.SystemIntegration;

/// <summary>
/// Автозапуск панели при входе пользователя в систему.
///
/// Windows — ветка <c>Run</c> в реестре. Пишем в HKLM (машинно, для всех
/// пользователей): служба работает в сессии 0 под SYSTEM, и её HKCU — чужой
/// профиль. HKLM видел бы и значок в трее при входе пользователя. Если прав
/// на HKLM нет (например, траж без админа), падаем на HKCU.
///
/// Linux — файл <c>~/.config/autostart/dayzpulse.desktop</c> (спецификация
/// XDG autostart). При этом в Linux обычно используется systemd-служба, и
/// автозапуск нужен только для «ручного» режима без службы.
/// </summary>
public static class AutostartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DayZPulse";

    /// <summary>Автозапуск включён.</summary>
    public static bool IsEnabled() =>
        PlatformInfo.IsWindows ? IsEnabledWindows() : File.Exists(DesktopFile());

    /// <summary>Включить автозапуск значка в трее (аргументы по умолчанию).</summary>
    public static void Enable(bool minimized = true) =>
        Enable(minimized, Array.Empty<string>());

    /// <summary>
    /// Включает автозапуск. <paramref name="extraArguments"/> — дополнительные
    /// флаги командной строки (например, <c>--data-dir=...</c>).
    /// </summary>
    public static void Enable(bool minimized, string[] extraArguments)
    {
        if (PlatformInfo.IsWindows)
        {
            EnableWindows(minimized, extraArguments);
        }
        else
        {
            EnableLinux(extraArguments);
        }
    }

    public static void Disable()
    {
        if (PlatformInfo.IsWindows)
        {
            DisableWindows();
        }
        else if (File.Exists(DesktopFile()))
        {
            File.Delete(DesktopFile());
        }
    }

    public static void Set(bool enabled)
    {
        if (enabled)
        {
            Enable();
        }
        else
        {
            Disable();
        }
    }

    /// <summary>
    /// Самовосстановление автозапуска трея (Windows): если запись пропала
    /// (например, её удалили или служба обновилась), заводим её снова.
    /// Вызывается службой при старте: она работает от SYSTEM и может писать
    /// в HKLM, поэтому трей появится при следующем входе пользователя.
    /// </summary>
    public static void EnsureWindowsTray(bool minimized, string[] extraArguments)
    {
        if (!PlatformInfo.IsWindows || IsEnabledWindows())
        {
            return;
        }

        EnableWindows(minimized, extraArguments);
    }

    // ----------------------------------------------------------------- Windows

    private static bool IsEnabledWindows()
    {
        if (!string.IsNullOrWhiteSpace(ReadRunValue(Microsoft.Win32.RegistryHive.CurrentUser)))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(ReadRunValue(Microsoft.Win32.RegistryHive.LocalMachine));
    }

    private static string? ReadRunValue(Microsoft.Win32.RegistryHive hive)
    {
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Default);
            using var key = baseKey.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void EnableWindows(bool minimized, string[] extraArguments)
    {
        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("Не удалось определить путь к приложению.");

        var args = new List<string>();
        if (minimized)
        {
            args.Add("--tray");
            args.Add("--no-browser");
        }

        args.AddRange(extraArguments);

        var command = $"\"{exe}\"" + (args.Count > 0 ? " " + string.Join(' ', args) : "");

        // Сначала пишем в HKLM (машинно): так трей поднимается при входе ЛЮБОГО
        // пользователя, и его видит служба, работающая под SYSTEM. Если прав
        // нет (обычный пользователь без UAC) — падаем на HKCU.
        var wroteMachine = TryWriteRunValue(Microsoft.Win32.RegistryHive.LocalMachine, command);

        if (wroteMachine)
        {
            // Убираем возможную запись HKCU, чтобы не запускалось два значка.
            TryDeleteRunValue(Microsoft.Win32.RegistryHive.CurrentUser);
        }
        else
        {
            // Нет прав на HKLM — пишем в HKCU и убираем HKLM, если была.
            TryDeleteRunValue(Microsoft.Win32.RegistryHive.LocalMachine);
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.SetValue(ValueName, command);
        }
    }

    private static bool TryWriteRunValue(Microsoft.Win32.RegistryHive hive, string command)
    {
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Default);
            using var key = baseKey.CreateSubKey(RunKey, writable: true);
            key.SetValue(ValueName, command);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteRunValue(Microsoft.Win32.RegistryHive hive)
    {
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Default);
            using var key = baseKey.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Нет прав или записи нет — не критично.
        }
    }

    private static void DisableWindows()
    {
        TryDeleteRunValue(Microsoft.Win32.RegistryHive.CurrentUser);
        TryDeleteRunValue(Microsoft.Win32.RegistryHive.LocalMachine);
    }

    // ------------------------------------------------------------------- Linux

    /// <summary>Путь к файлу autostart (XDG).</summary>
    public static string DesktopFile()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var root = !string.IsNullOrWhiteSpace(config)
            ? config!
            : Path.Combine(home, ".config");

        return Path.Combine(root, "autostart", "dayzpulse.desktop");
    }

    private static void EnableLinux(string[] extraArguments)
    {
        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("Не удалось определить путь к приложению.");

        var args = new List<string> { "--no-browser" };
        args.AddRange(extraArguments);

        var exec = $"\"{exe}\" " + string.Join(' ', args);

        var content = $"""
            [Desktop Entry]
            Type=Application
            Name=DayZPulse
            Comment=Панель управления игровым сервером
            Exec={exec}
            Terminal=false
            X-GNOME-Autostart-enabled=true
            """;

        var path = DesktopFile();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
    }
}
