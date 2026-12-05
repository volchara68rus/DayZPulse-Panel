using System.Diagnostics;
using System.Text;
using DayZPulse.Models;

namespace DayZPulse.Core;

/// <summary>
/// Хост сервера для Windows: сервер запускается ОТДЕЛЬНЫМ процессом с выводом
/// в файл, а панель им НЕ владеет. Так сервер переживает перезапуск и обновление
/// панели (что и нужно, когда панель и сервер работают на одной машине).
///
/// Почему не как раньше: раньше панель запускала сервер дочерним процессом с
/// перенаправленными потоками. При остановке панели канал рвался, и сервер
/// погибал. Здесь вывод идёт в файл (панель его читает), а соединение с панелью
/// сервер не держит — как в Linux/systemd.
///
/// Команды в консоль сервера панель не шлёт через stdin (их нет): управление
/// идёт через RCON и серверный мод. Поэтому потеря stdin ничего не ломает.
/// </summary>
public sealed class WindowsServerHost : IServerHost
{
    private readonly Func<ServerProfile> _profile;

    public WindowsServerHost(Func<ServerProfile> profile)
    {
        _profile = profile;
    }

    private ServerProfile Current => _profile();
    private ServerSettings Options => Current.Server;

    /// <summary>Файл, куда сервер пишет вывод (панель читает его как консоль).</summary>
    public string LogPath => Path.Combine(ServerPaths.DataDirectory(Options), "console.log");

    /// <summary>Для Windows «хост на диске» — всегда есть (это сам exe сервера).</summary>
    public bool Exists => !string.IsNullOrWhiteSpace(ServerPaths.Executable(Options));

    /// <summary>
    /// В Windows внешнего супервизора нет, поэтому перезапуск после сбоя
    /// планирует сама панель.
    /// </summary>
    public bool ManagesRestart => false;

    // Для Windows отдельного «файла юнита» нет — установка не требуется.
    public Task EnsureInstalledAsync(CancellationToken ct) => Task.CompletedTask;
    public Task ResetFailedAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Запускает сервер через <c>cmd.exe</c> с редиректом вывода в файл, как
    /// <c>sh -c 'exec … >> file 2>&1'</c> в Linux. Панель процесс не удерживает:
    /// найденный PID фиксируется отдельно, командный процесс можно отпустить.
    /// </summary>
    public async Task<int?> StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

        var working = ServerPaths.WorkingDirectory(Options);
        var executable = ServerPaths.Executable(Options);
        var arguments = ServerSupervisor.BuildArguments(Options, executable, working);

        // cmd /c "<exe> <args> >> <log> 2>&1": редирект делает сам обёрточный
        // процесс, а сервер наследует файл. Канал с панелью не используется —
        // обрыв панели сервер не убивает.
        //
        // ВАЖНО: команда для /c обёрнута в ДОПОЛНИТЕЛЬНЫЕ кавычки. Без них cmd
        // срезает первую кавычку пути и разбирает команду неверно (а пути с
        // пробелами ломаются вовсе).
        var line = $"\"{executable}\" {arguments} >> \"{LogPath}\" 2>&1";

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c \"" + line + "\"",
            WorkingDirectory = working,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var starter = Process.Start(psi);

        if (starter is null)
        {
            return null;
        }

        // Ищем настоящий процесс сервера по имени exe и рабочему каталогу.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var pid = FindServerPid();
            if (pid is > 0)
            {
                // Освобождаем обёртку: она продолжит жить как родитель сервера,
                // но панели её дескриптор не нужен.
                try { starter.Dispose(); } catch { /* уже освобождён */ }
                return pid;
            }

            try { await Task.Delay(300, ct); } catch (OperationCanceledException) { break; }
        }

        try { starter.Dispose(); } catch { /* уже освобождён */ }
        return null;
    }

    /// <summary>Останавливает сервер (с деревом процессов сервера).</summary>
    public Task StopAsync(CancellationToken ct)
    {
        var pid = FindServerPid();
        if (pid is not > 0)
        {
            return Task.CompletedTask;
        }

        try
        {
            using var process = Process.GetProcessById(pid.Value);
            KillTree(process);
        }
        catch
        {
            // Процесс уже завершился или недоступен.
        }

        return Task.CompletedTask;
    }

    /// <summary>Активен ли сервер: его процесс найден.</summary>
    public Task<bool> IsActiveAsync(CancellationToken ct) => Task.FromResult(FindServerPid() is > 0);

    /// <summary>PID процесса сервера.</summary>
    public Task<int?> MainPidAsync(CancellationToken ct) => Task.FromResult(FindServerPid());

    /// <summary>Время старта процесса сервера (для аптайма).</summary>
    public Task<DateTimeOffset?> StartTimeAsync(CancellationToken ct)
    {
        var pid = FindServerPid();
        if (pid is not > 0)
        {
            return Task.FromResult<DateTimeOffset?>(null);
        }

        try
        {
            using var process = Process.GetProcessById(pid.Value);
            return Task.FromResult<DateTimeOffset?>(new DateTimeOffset(process.StartTime));
        }
        catch
        {
            return Task.FromResult<DateTimeOffset?>(null);
        }
    }

    /// <summary>Останавливает сервер при удалении сервера из панели.</summary>
    public Task RemoveAsync(CancellationToken ct) => StopAsync(ct);

    // ------------------------------------------------------------------ поиск

    /// <summary>
    /// Находит PID процесса сервера по имени exe и рабочему каталогу, чтобы
    /// панель могла снимать метрики и останавливать его независимо от запуска.
    /// </summary>
    private int? FindServerPid()
    {
        try
        {
            var expected = Path.GetFileName(ServerPaths.Executable(Options));
            if (string.IsNullOrWhiteSpace(expected))
            {
                return null;
            }

            var name = Path.GetFileNameWithoutExtension(expected);
            var working = Path.GetFullPath(ServerPaths.WorkingDirectory(Options));

            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(process.MainModule?.FileName ?? "");
                        if (!string.IsNullOrEmpty(dir) &&
                            Path.GetFullPath(dir).Equals(working, StringComparison.OrdinalIgnoreCase))
                        {
                            return process.Id;
                        }
                    }
                    catch
                    {
                        // Нет прав на чтение модуля — считаем своим (как в attach).
                        return process.Id;
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            try { process.Kill(); } catch { /* уже мёртв */ }
        }
    }
}
