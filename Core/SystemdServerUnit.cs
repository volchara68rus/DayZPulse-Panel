using System.Diagnostics;
using System.Text;
using DayZPulse.Models;

namespace DayZPulse.Core;

/// <summary>
/// Управление сервером DayZ отдельным юнитом systemd (Linux).
///
/// Панель НЕ владеет процессом сервера: его запускает собственная служба
/// <c>dayzpulse-server-&lt;id&gt;.service</c>. Поэтому сервер переживает
/// перезапуск и обновление панели, а при сбое его поднимает systemd, а не
/// супервизор панели. Вывод сервера идёт в файл — панель читает его как консоль.
/// </summary>
public sealed class SystemdServerUnit : IServerHost
{
    private readonly Func<ServerProfile> _profile;

    public SystemdServerUnit(Func<ServerProfile> profile)
    {
        _profile = profile;
    }

    private ServerProfile Current => _profile();
    private ServerSettings Options => Current.Server;

    /// <summary>Имя юнита без суффикса <c>.service</c>.</summary>
    public string UnitName => $"dayzpulse-server-{Sanitize(Current.Id)}";

    /// <summary>Путь к файлу юнита.</summary>
    public string UnitPath => $"/etc/systemd/system/{UnitName}.service";

    /// <summary>Юнит записан на диск.</summary>
    public bool Exists => File.Exists(UnitPath);

    /// <summary>
    /// В Linux перезапуск после сбоя делает systemd (<c>Restart=on-failure</c>
    /// в юните). Панель в это не вмешивается, чтобы не запускать сервер второй
    /// раз (иначе «Сервер уже запущен»).
    /// </summary>
    public bool ManagesRestart => true;

    /// <summary>
    /// Файл, куда сервер пишет свой вывод. Панель читает его как консоль
    /// сервера, поэтому он же — источник строк в интерфейсе.
    /// </summary>
    public string LogPath =>
        Path.Combine(ServerPaths.DataDirectory(Options), "console.log");

    /// <summary>Собирает текст юнита по настройкам сервера.</summary>
    internal string BuildUnitFile()
    {
        var working = ServerPaths.WorkingDirectory(Options);
        var executable = ServerPaths.Executable(Options);
        var arguments = ServerSupervisor.BuildArguments(Options, executable, working);

        // Restart=on-failure и StartLimit*: при частых падениях systemd
        // не крутит процесс бесконечно (защита от цикла), как и панель.
        var windowSeconds = Math.Max(60, Options.AutoRestartWindowMinutes * 60);
        var burst = Math.Max(1, Options.MaxAutoRestarts);

        var restart = Options.AutoRestartOnCrash ? "on-failure" : "no";
        var restartSec = Math.Max(1, Options.AutoRestartDelaySeconds);

        var builder = new StringBuilder();
        builder.AppendLine("[Unit]");
        builder.AppendLine($"Description=DayZ Pulse server: {Escape(Current.Name)}");
        builder.AppendLine("After=network-online.target");
        builder.AppendLine("Wants=network-online.target");
        builder.AppendLine($"StartLimitIntervalSec={windowSeconds}");
        builder.AppendLine($"StartLimitBurst={burst}");
        builder.AppendLine();
        builder.AppendLine("[Service]");
        builder.AppendLine("Type=simple");
        builder.AppendLine($"WorkingDirectory={Quote(working)}");

        // Вывод направляем редиректом внутри sh, а НЕ через StandardOutput=append:.
        // Причина: systemd запускается в домене init_t, и SELinux (Fedora)
        // запрещает ему открывать файлы в /home (user_home_t) — юнит падал с
        // «Failed to set up standard output: Permission denied» (209/STDOUT).
        // Редирект делает сам процесс сервера со своими правами — работает.
        var log = LogPath;
        var exec = $"{Quote(executable)} {arguments}".TrimEnd();
        var wrapper = $"exec {exec} >> {Quote(log)} 2>&1";
        builder.AppendLine($"ExecStart=/bin/sh -c {ShQuote(wrapper)}");

        builder.AppendLine($"Restart={restart}");
        builder.AppendLine($"RestartSec={restartSec}");
        // DayZ не завершается по SIGTERM сразу; даём время на мягкую остановку,
        // затем systemd пришлёт SIGKILL.
        builder.AppendLine($"TimeoutStopSec={Math.Max(20, Options.GracefulStopSeconds + 10)}");
        builder.AppendLine();
        builder.AppendLine("[Install]");
        builder.AppendLine("WantedBy=multi-user.target");

        return builder.ToString();
    }

    /// <summary>Юнит записан и включён (для автозапуска при загрузке).</summary>
    public async Task EnsureInstalledAsync(CancellationToken ct)
    {
        var desired = BuildUnitFile();

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

        var current = File.Exists(UnitPath) ? await File.ReadAllTextAsync(UnitPath, ct) : null;
        if (current != desired)
        {
            await File.WriteAllTextAsync(UnitPath, desired, new UTF8Encoding(false), ct);
            await RunSystemctlAsync(["daemon-reload"], ct, ignoreErrors: true);
        }
    }

    /// <summary>Включает автозапуск сервера при загрузке системы.</summary>
    public Task EnableAsync(CancellationToken ct) =>
        RunSystemctlAsync(["enable", UnitName], ct, ignoreErrors: true);

    /// <summary>Отключает автозапуск сервера при загрузке системы.</summary>
    public Task DisableAsync(CancellationToken ct) =>
        RunSystemctlAsync(["disable", UnitName], ct, ignoreErrors: true);

    /// <summary>Запускает сервер службой. Возвращает PID, если известен.</summary>
    public async Task<int?> StartAsync(CancellationToken ct)
    {
        await EnsureInstalledAsync(ct);
        await RunSystemctlAsync(["start", UnitName], ct);

        // Небольшая пауза: сразу после start systemd может ещё не знать PID.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var pid = await MainPidAsync(ct);
            if (pid is > 0)
            {
                return pid;
            }

            try { await Task.Delay(200, ct); } catch (OperationCanceledException) { break; }
        }

        return null;
    }

    /// <summary>Останавливает сервер (systemd пришлёт сигнал и, при упорстве, SIGKILL).</summary>
    public Task StopAsync(CancellationToken ct) =>
        RunSystemctlAsync(["stop", UnitName], ct, ignoreErrors: true);

    /// <summary>Активен ли юнит (сервер работает).</summary>
    public async Task<bool> IsActiveAsync(CancellationToken ct)
    {
        if (!File.Exists(UnitPath))
        {
            return false;
        }

        var output = await RunSystemctlAsync(["is-active", UnitName], ct, ignoreErrors: true);
        return output.Trim().Equals("active", StringComparison.OrdinalIgnoreCase) ||
               output.Trim().Equals("activating", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>После падения сервера сбрасывает счётчик сбоев systemd.</summary>
    public Task ResetFailedAsync(CancellationToken ct) =>
        RunSystemctlAsync(["reset-failed", UnitName], ct, ignoreErrors: true);

    /// <summary>Главный PID службы (для метрик процесса и ресурсов).</summary>
    public async Task<int?> MainPidAsync(CancellationToken ct)
    {
        if (!File.Exists(UnitPath))
        {
            return null;
        }

        var output = await RunSystemctlAsync(["show", UnitName, "-p", "MainPID", "--value"], ct, ignoreErrors: true);
        return int.TryParse(output.Trim(), out var pid) && pid > 0 ? pid : null;
    }

    /// <summary>
    /// Реальное время старта службы (когда systemd запустил процесс сервера).
    /// Нужно для корректного аптайма: панель может подключиться к уже
    /// работающему серверу, и тогда «сейчас» — не время старта.
    /// </summary>
    public async Task<DateTimeOffset?> StartTimeAsync(CancellationToken ct)
    {
        if (!File.Exists(UnitPath))
        {
            return null;
        }

        // ExecMainStartTimestamp — запуск основного процесса; если systemd его
        // не отдал, берём ActiveEnterTimestamp (когда юнит стал активным).
        var output = await RunSystemctlAsync(
            ["show", UnitName, "-p", "ExecMainStartTimestamp", "--value"], ct, ignoreErrors: true);

        if (!TryParseSystemdTime(output, out var started))
        {
            output = await RunSystemctlAsync(
                ["show", UnitName, "-p", "ActiveEnterTimestamp", "--value"], ct, ignoreErrors: true);
            TryParseSystemdTime(output, out started);
        }

        return started;
    }

    /// <summary>
    /// Разбирает время systemd вида «Sun 2026-11-29 12:54:18 MSK» (или пустую
    /// строку, когда служба ещё не запускалась).
    /// </summary>
    private static bool TryParseSystemdTime(string value, out DateTimeOffset result)
    {
        result = default;
        var text = value.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        // Отбрасываем день недели в начале и аббревиатуру зоны (MSK/CET/UTC).
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var datePart = parts.FirstOrDefault(p => p.Contains('-') && p.Length == 10);
        var timePart = parts.FirstOrDefault(p => p.Contains(':') && p.Length == 8);

        if (datePart is null || timePart is null ||
            !DateTime.TryParse($"{datePart} {timePart}",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var local))
        {
            return false;
        }

        result = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local));
        return true;
    }

    /// <summary>Удаляет юнит и останавливает сервер (при удалении сервера из панели).</summary>
    public async Task RemoveAsync(CancellationToken ct)
    {
        await RunSystemctlAsync(["disable", "--now", UnitName], ct, ignoreErrors: true);

        if (File.Exists(UnitPath))
        {
            try { File.Delete(UnitPath); } catch { /* нет прав или занят */ }
        }

        await RunSystemctlAsync(["daemon-reload"], ct, ignoreErrors: true);
    }

    // --------------------------------------------------------------- systemctl

    private static async Task<string> RunSystemctlAsync(string[] args, CancellationToken ct, bool ignoreErrors = false)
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

            var stdout = await process.StandardOutput.ReadToEndAsync(ct);
            var stderr = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            if (process.ExitCode != 0 && !ignoreErrors)
            {
                throw new InvalidOperationException(
                    $"systemctl {string.Join(' ', args)} завершился с кодом {process.ExitCode}: {stderr.Trim()} {stdout.Trim()}");
            }

            return stdout;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception) when (ignoreErrors)
        {
            return "";
        }
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }

        return builder.Length > 0 ? builder.ToString() : "server";
    }

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    /// <summary>
    /// Оборачивает строку в одинарные кавычки для <c>sh -c</c>: одинарная
    /// кавычка внутри заменяется на <c>'\''</c>. Нужно, чтобы пробелы и
    /// спецсимволы в пути не разбивали команду.
    /// </summary>
    private static string ShQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string Escape(string text) => text.Replace('\n', ' ').Replace('\r', ' ');
}
