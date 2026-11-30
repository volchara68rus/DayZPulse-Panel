using System.Runtime.InteropServices;

namespace DayZPulse.Platform;

/// <summary>
/// Сведения о текущей ОС и платформенные значения по умолчанию. Позволяет
/// коду обходиться без прямых <c>#if WINDOWS</c> там, где различие — это лишь
/// другая строка (имя файла, каталог), а не другой API.
/// </summary>
public static class PlatformInfo
{
    /// <summary>Панель запущена под Windows.</summary>
    public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>Панель запущена под Linux.</summary>
    public static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <summary>«Windows» или «Linux» — для интерфейса и журналов.</summary>
    public static string Name => IsWindows ? "Windows" : IsLinux ? "Linux" : RuntimeInformation.OSDescription;

    /// <summary>
    /// Имя исполняемого файла сервера DayZ по умолчанию. В Windows это
    /// <c>DayZServer_x64.exe</c>; Linux-сборка кладёт файл <c>DayZServer</c>.
    /// </summary>
    public static string DefaultServerExecutable => IsWindows ? "DayZServer_x64.exe" : "DayZServer";

    /// <summary>
    /// Имя исполняемого файла SteamCMD. В Windows — <c>steamcmd.exe</c>,
    /// в Linux — скрипт <c>steamcmd.sh</c>.
    /// </summary>
    public static string SteamCmdExecutable => IsWindows ? "steamcmd.exe" : "steamcmd.sh";

    /// <summary>Имя юнита systemd (Linux) — без суффикса <c>.service</c>.</summary>
    public const string ServiceUnitName = "dayzpulse";
}
