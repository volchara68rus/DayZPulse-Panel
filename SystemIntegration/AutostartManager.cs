using DayZPulse.Infrastructure;
using DayZPulse.Platform;

namespace DayZPulse.SystemIntegration;

/// <summary>
/// Автозапуск панели при входе пользователя в систему.
///
/// Windows — ветка <c>Run</c> в реестре (HKCU/HKLM).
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

    // ----------------------------------------------------------------- Windows

    private static bool IsEnabledWindows()
    {
        using var current = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        if (!string.IsNullOrWhiteSpace(current?.GetValue(ValueName) as string))
        {
            return true;
        }

        using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, writable: false);
        return !string.IsNullOrWhiteSpace(machine?.GetValue(ValueName) as string);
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

        // Пишем одну запись в HKCU и убираем возможную запись HKLM от установщика:
        // две записи (HKLM + HKCU) запускали бы два значка в трее при входе.
        try
        {
            using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, writable: true);
            machine?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Нет прав на HKLM — не критично: останется только запись HKCU.
        }

        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        key.SetValue(ValueName, command);
    }

    private static void DisableWindows()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);

        // Чистим и запись установщика в HKLM — иначе автозапуск остался бы включён.
        try
        {
            using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, writable: true);
            machine?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Нет прав на HKLM — не критично: запись уберётся при удалении панели.
        }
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
