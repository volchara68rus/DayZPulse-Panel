using System.Diagnostics;
using DayZPulse.Hosting;
using DayZPulse.Platform;

namespace DayZPulse.Service;

/// <summary>
/// Управление системной службой панели в Linux через systemd. Реализует общий
/// <see cref="IServiceManager"/>: пишет юнит <c>dayzpulse.service</c> и вызывает
/// <c>systemctl</c>. Файл компилируется только в Linux-сборке
/// (см. DayZPulse.csproj).
///
/// Юнит намеренно запускает панель в режиме <c>--service</c>, который в Linux
/// означает просто «работать без трея, в фоне» — панель целиком управляется
/// через веб-интерфейс.
/// </summary>
public sealed class LinuxServiceManager : IServiceManager
{
    private readonly ILogger<LinuxServiceManager> _logger;

    public LinuxServiceManager(ILogger<LinuxServiceManager> logger)
    {
        _logger = logger;
    }

    public string ServiceName => PlatformInfo.ServiceUnitName;

    public string DisplayName => ServiceHost.DisplayName;

    public bool SupportsServiceControl => true;

    /// <summary>Путь к файлу юнита systemd.</summary>
    public static string UnitPath => $"/etc/systemd/system/{PlatformInfo.ServiceUnitName}.service";

    /// <summary>
    /// В Linux панель запускается службой, поэтому «сервисный хост» — это
    /// любой неконсольный запуск. Используется помощником самообновления.
    /// </summary>
    public static bool IsSystemdHost() => !Environment.UserInteractive;

    private bool IsRoot => Environment.UserName == "root" ||
                           (Environment.GetEnvironmentVariable("USER") ?? "") == "root";

    public ServiceStatusInfo GetStatus()
    {
        var installed = File.Exists(UnitPath);
        var state = installed ? RunSystemctl(["is-active", ServiceName]) : "Не установлена";
        var startMode = installed ? RunSystemctl(["is-enabled", ServiceName]) : "—";
        var path = installed ? UnitPath : null;

        return new ServiceStatusInfo(
            installed,
            ServiceName,
            DisplayName,
            string.IsNullOrWhiteSpace(state) ? "unknown" : state,
            string.IsNullOrWhiteSpace(startMode) ? "—" : startMode,
            path,
            IsRoot);
    }

    public async Task<string> InstallAsync(string? arguments, CancellationToken cancellationToken)
    {
        if (!IsRoot)
        {
            throw new UnauthorizedAccessException(
                "Для установки службы нужны права root: выполните `sudo dayzpulse install-service`.");
        }

        var exe = Environment.ProcessPath
                  ?? throw new InvalidOperationException("Не удалось определить путь к исполняемому файлу панели.");

        var dataDir = Infrastructure.AppPaths.BaseDirectory;
        var unit = BuildUnitFile(exe, dataDir);

        Directory.CreateDirectory("/etc/systemd/system");
        await File.WriteAllTextAsync(UnitPath, unit, cancellationToken);
        _logger.LogInformation("Юнит systemd записан: {Path}", UnitPath);

        await RunSystemctlAsync(["daemon-reload"], cancellationToken);
        await RunSystemctlAsync(["enable", "--now", ServiceName], cancellationToken, ignoreErrors: true);

        return $"Служба «{ServiceName}» установлена и запущена. Управление: systemctl status {ServiceName}.";
    }

    public async Task<string> UninstallAsync(CancellationToken cancellationToken)
    {
        if (!IsRoot)
        {
            throw new UnauthorizedAccessException(
                "Для удаления службы нужны права root: выполните `sudo dayzpulse uninstall-service`.");
        }

        await RunSystemctlAsync(["disable", "--now", ServiceName], cancellationToken, ignoreErrors: true);

        if (File.Exists(UnitPath))
        {
            File.Delete(UnitPath);
        }

        await RunSystemctlAsync(["daemon-reload"], cancellationToken, ignoreErrors: true);
        _logger.LogInformation("Служба удалена.");
        return $"Служба «{ServiceName}» удалена.";
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken)
    {
        await RunSystemctlAsync(["start", ServiceName], cancellationToken);
        return $"Отправлена команда запуска службы «{ServiceName}».";
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken)
    {
        await RunSystemctlAsync(["stop", ServiceName], cancellationToken);
        return $"Отправлена команда остановки службы «{ServiceName}».";
    }

    /// <summary>
    /// Перезапуск через systemd. Панель нельзя поднять поверх себя (порт занят),
    /// поэтому планируем <c>systemctl restart</c> отдельным процессом — он
    /// дождётся выхода и поднимет службу заново.
    /// </summary>
    public void ScheduleRestart()
    {
        AppLifecycle.ScheduleSystemdRestart(ServiceName);
    }

    /// <summary>Собирает текст юнита systemd.</summary>
    internal static string BuildUnitFile(string executable, string dataDirectory)
    {
        // Restart=always — панель должна подниматься после сбоя. Пауза 5 секунд,
        // чтобы не крутиться в цикле при ошибке конфигурации.
        return $"""
            [Unit]
            Description={ServiceHost.DisplayName}
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart="{executable}" --service --no-browser --data-dir="{dataDirectory}"
            WorkingDirectory="{dataDirectory}"
            Restart=always
            RestartSec=5
            KillSignal=SIGINT
            TimeoutStopSec=20
            # Серверы DayZ запускаются отдельными юнитами и не должны гибнуть
            # вместе с панелью при её остановке или перезапуске.
            KillMode=process

            [Install]
            WantedBy=multi-user.target
            """;
    }

    private string RunSystemctl(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "systemctl",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return "";
            }

            var stdout = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(5000);
            return stdout;
        }
        catch
        {
            return "";
        }
    }

    private async Task RunSystemctlAsync(string[] args, CancellationToken cancellationToken, bool ignoreErrors = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "systemctl",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
                            ?? throw new InvalidOperationException("Не удалось запустить systemctl.");

        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode != 0 && !ignoreErrors)
        {
            throw new InvalidOperationException(
                $"systemctl {string.Join(' ', args)} завершился с кодом {process.ExitCode}: {stderr.Trim()} {stdout.Trim()}");
        }
    }
}
