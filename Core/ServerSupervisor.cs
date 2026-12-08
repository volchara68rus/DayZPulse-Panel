using System.Diagnostics;
using System.Text;
using DayZPulse.Infrastructure;
using DayZPulse.Models;
using DayZPulse.Tracker;

namespace DayZPulse.Core;

public sealed record ServerOutputEventArgs(string ServerId, ConsoleLine Line);

public sealed record ServerStateChangedEventArgs(string ServerId, ServerStatus Status, ServerState Previous);

public sealed class ServerStartException(string message) : Exception(message);

/// <summary>
/// Жизненный цикл процесса одного сервера DayZ: запуск, остановка, перезапуск,
/// захват вывода, автоперезапуск после сбоя и снятие метрик.
/// </summary>
public sealed class ServerSupervisor
{
    private readonly object _gate = new();
    private readonly ILogger<ServerSupervisor> _logger;
    private readonly SettingsStore _settings;
    private readonly IEncodingResolver _encodings;
    private readonly ConsoleBuffer _buffer;

    private readonly List<DateTimeOffset> _restartHistory = [];
    private readonly Queue<string> _recentErrors = [];
    private readonly SemaphoreSlim _operations = new(1, 1);

    private ServerProfile _profile;
    private Process? _process;
    private ServerStatus _status = new();
    private bool _intentionalStop;
    private string? _lastLaunchCommandLine;
    private CancellationTokenSource? _autoRestartCts;
    private FileStream? _logFile;

    // Чтение вывода сервера из файла (Linux/systemd): панель не держит канал,
    // поэтому обрыв её соединения сервер не убивает.
    private CancellationTokenSource? _consoleTailCts;
    private long _consoleTailOffset;

    /// <summary>Замок файла журнала сервера: пишут несколько потоков сразу.</summary>
    private readonly object _logGate = new();

    // Процесс найден на диске, а не запущен панелью: вывод и stdin недоступны,
    // но состояние, ресурсы и остановка/перезапуск работают.
    private bool _external;

    // Юнит systemd, которым управляется сервер в Linux. Панель не владеет
    // процессом — его ведёт systemd, поэтому сервер живёт при перезапуске панели.
    /// <summary>
    /// Хост сервера: способ запускать/останавливать его НЕЗАВИСИМО от панели.
    /// В Linux — юнит systemd, в Windows — отдельный отсоединённый процесс с
    /// выводом в файл. Панель процессом не владеет: переживает свой перезапуск
    /// и обновление, а сервер продолжает работать (панель и сервер на одной
    /// машине не мешают друг другу).
    /// </summary>
    private readonly IServerHost? _host;

    /// <summary>В Linux сервером управляет отдельный юнит systemd.</summary>
    private static bool UseSystemd => Platform.PlatformInfo.IsLinux;

    public ServerSupervisor(ILogger<ServerSupervisor> logger, SettingsStore settings,
        IEncodingResolver encodings, ServerProfile profile, ConsoleBuffer buffer)
    {
        _logger = logger;
        _settings = settings;
        _encodings = encodings;
        _profile = profile;
        _buffer = buffer;

        if (UseSystemd)
        {
            _host = new SystemdServerUnit(() => Profile);
        }
        else if (Platform.PlatformInfo.IsWindows)
        {
            _host = new WindowsServerHost(() => Profile);
        }
    }

    public event EventHandler<ServerOutputEventArgs>? Output;
    public event EventHandler<ServerStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Вызывается перед запуском процесса сервера, пока сервер ещё остановлен
    /// (например, чтобы сохранить мир). Обработчик может быть асинхронным:
    /// запуск ждёт его завершения.
    /// </summary>
    public Func<CancellationToken, Task>? PrepareForStart;

    public string Id => _profile.Id;
    public string Name => string.IsNullOrWhiteSpace(_profile.Name) ? _profile.Id : _profile.Name;

    public ServerProfile Profile
    {
        get
        {
            lock (_gate)
            {
                return _profile;
            }
        }
    }

    public void UpdateProfile(ServerProfile profile)
    {
        lock (_gate)
        {
            _profile = profile;
        }

        // Юнит читает профиль динамически, а файл юнита перезаписывается при
        // следующем запуске (EnsureInstalledAsync). Работающий сервер правкой
        // настроек не перезапускаем.
    }

    public ServerStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public ConsoleBuffer Console => _buffer;

    public string? LastLaunchCommandLine
    {
        get
        {
            lock (_gate)
            {
                return _lastLaunchCommandLine;
            }
        }
    }

    public IReadOnlyList<string> RecentErrors
    {
        get
        {
            lock (_gate)
            {
                return _recentErrors.ToArray();
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            // В Linux состоянием владеет systemd: процесс панель не держит.
            if (_host is not null)
            {
                return _status.State == ServerState.Running;
            }

            lock (_gate)
            {
                return IsAlive(_process);
            }
        }
    }

    /// <summary>Сервер найден на диске, а не запущен панелью.</summary>
    public bool IsExternal
    {
        get
        {
            lock (_gate)
            {
                return _external && IsAlive(_process);
            }
        }
    }

    /// <summary>
    /// Жив ли процесс. Обращение к чужому процессу (другой пользователь) может
    /// бросить «Отказано в доступе» — тогда считаем, что он ещё работает:
    /// так безопаснее, чем принять работающий сервер за остановленный.
    /// </summary>
    private static bool IsAlive(Process? process)
    {
        if (process is null)
        {
            return false;
        }

        try
        {
            return !process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    public ServerSettings Options => _profile.Server;

    // ---------------------------------------------------------------- запуск

    /// <summary>
    /// Перед запуском упаковывает существующие логи сервера в zip и переносит
    /// их в резервные копии, чтобы новый запуск начался с пустых логов.
    /// Управляется настройкой <see cref="Models.LogBackupSettings.OnStart"/>.
    /// </summary>
    private void ArchiveLogsBeforeStart(ServerProfile profile)
    {
        try
        {
            var settings = profile.Backups?.Logs;
            if (settings is null || !settings.OnStart)
            {
                return;
            }

            var result = ServerLogArchiver.Archive(profile);
            if (result.HasArchive)
            {
                AddSystemLine($"Логи упакованы в резервные копии: {result.FileName} " +
                              $"({result.FileCount} файл(ов), удалено {result.RemovedCount}).");
                _logger.LogInformation("[{Server}] Стартовая архивация логов: {Message}", Name, result.Message);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Server}] Не удалось архивировать логи при запуске.", Name);
        }
    }

    /// <summary>
    /// Обновляет config.json мода перед запуском: актуальный адрес панели
    /// (порт мог смениться) и токен. Иначе мод шлёт данные на устаревший порт,
    /// и «связь с модом» не появляется.
    /// </summary>
    private void WriteModConfigBeforeStart(ServerProfile profile)
    {
        try
        {
            var tracker = profile.Tracker;
            if (tracker is null || !tracker.Enabled || !tracker.AutoConfigureMod)
            {
                return;
            }

            if (ModConfigWriter.TryWrite(_settings, profile, out var error))
            {
                var info = ModConfigWriter.Describe(profile);
                AddSystemLine($"Конфигурация мода обновлена: {info.Path}");
            }
            else if (error is not null)
            {
                AddSystemLine($"Не удалось обновить config.json мода: {error}");
                _logger.LogWarning("[{Server}] {Error}", Name, error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Server}] Не удалось записать config.json мода перед запуском.", Name);
        }
    }

    /// <summary>
    /// Включает в serverDZ.cfg запись метрик движка (FPS, память, игроки,
    /// зомби, животные) — те же данные, что показывает <c>#monitor</c>.
    /// Панель читает их из RPT-лога.
    /// </summary>
    private void EnableEngineMetricsBeforeStart(ServerProfile profile)
    {
        try
        {
            var options = profile.Server;
            var configFile = string.IsNullOrWhiteSpace(options.ConfigFile) ? "serverDZ.cfg" : options.ConfigFile;
            QuickConfig.EnableEngineMetrics(ServerPaths.WorkingDirectory(options), configFile, 5);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось включить метрики движка.", Name);
        }
    }

    public async Task<ServerStatus> StartAsync(string actor, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken);
        try
        {
            var profile = _profile;
            if (IsRunning)
            {
                throw new ServerStartException("Сервер уже запущен.");
            }

            var options = profile.Server;
            var workingDirectory = ServerPaths.WorkingDirectory(options);

            // Применяем отложенные правки конфигурации до запуска: они сделаны,
            // пока сервер работал, и должны вступить в силу сейчас.
            if (PendingConfig.HasAny(options))
            {
                var applied = PendingConfig.Apply(options);
                SetState(ServerState.Starting, $"Применены отложенные правки ({applied})", null);
            }

            // Обновляем config.json мода перед каждым запуском: там адрес панели
            // (актуальный порт) и токен. Иначе мод подключается к устаревшему порту.
            WriteModConfigBeforeStart(profile);

            // Включаем запись метрик движка в RPT (аналог #monitor): панель
            // читает оттуда FPS, память, игроков, зомби и животных.
            EnableEngineMetricsBeforeStart(profile);

            // Каждый запуск — с чистыми логами: существующие логи упаковываем
            // в zip, переносим в резервные копии и удаляем исходники.
            ArchiveLogsBeforeStart(profile);

            // Внешняя подготовка (например, автосохранение мира): сервер ещё
            // остановлен, файлы сохранения не заняты — момент подходящий.
            if (PrepareForStart is { } prepare)
            {
                try
                {
                    await prepare(cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[{Server}] Ошибка подготовки к запуску.", Name);
                }
            }

            var executable = ResolveExecutable(options);
            var commandLine = BuildArguments(options, executable, workingDirectory);

            SetState(ServerState.Starting, "Запуск сервера", null);

            // В Linux сервер поднимает отдельный юнит systemd: панель не владеет
            // процессом, поэтому сервер переживает её перезапуск и обновление.
            if (_host is not null)
            {
                return await StartViaHostAsync(actor, options, executable, commandLine, cancellationToken);
            }

            var encoding = _encodings.Resolve(options.ConsoleEncoding);

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = commandLine,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = options.RedirectStandardInput,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };

            foreach (var (key, value) in options.EnvironmentVariables)
            {
                psi.Environment[key] = value;
            }

            lock (_gate)
            {
                _intentionalStop = false;
                _external = false;
                _lastLaunchCommandLine = $"{Quote(executable)} {commandLine}";
            }

            if (options.ClearConsoleOnStart)
            {
                _buffer.Clear();
            }

            AddSystemLine($"Запуск: {Quote(executable)} {commandLine}", ownerOnly: true);
            AddSystemLine($"Рабочий каталог: {workingDirectory}", ownerOnly: true);

            Process process;
            var attached = false;
            try
            {
                process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) => OnOutput("out", e.Data);
                process.ErrorDataReceived += (_, e) => OnOutput("err", e.Data);
                process.Exited += (_, _) => OnProcessExited(process);

                if (!process.Start())
                {
                    throw new ServerStartException("Не удалось запустить процесс сервера.");
                }

                // Фиксируем процесс сразу после старта, до чтения вывода: если
                // сервер упадёт моментально, обработчик Exited должен увидеть
                // именно этот процесс (иначе состояние «зависнет» как Running,
                // а процесс останется неотслеживаемым).
                lock (_gate)
                {
                    _process = process;
                    attached = true;
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                // Если процесс успел закрепиться за нами (Start прошёл,
                // BeginOutputReadLine упал), снимаем его, чтобы не оставить
                // висящую ссылку.
                if (attached)
                {
                    lock (_gate)
                    {
                        _process = null;
                    }
                }

                SetState(ServerState.Failed, $"Ошибка запуска: {ex.Message}", ex.Message);
                AddSystemLine($"ОШИБКА запуска: {ex.Message}");
                throw new ServerStartException($"Не удалось запустить сервер: {ex.Message}");
            }

            ApplyPriority(process, options.ProcessPriority);

            // Если процесс уже успел завершиться, состояние выставит обработчик
            // Exited (он увидит _process == process). Здесь только «живой» запуск
            // переводим в Running, чтобы не перетереть Crashed обратно.
            var running = false;
            lock (_gate)
            {
                // ReferenceEquals проверяем первым: если обработчик уже отработал,
                // он обнулил _process и освободил объект, и обращение к HasExited
                // бросило бы исключение.
                if (ReferenceEquals(process, _process) && !process.HasExited)
                {
                    running = true;
                    _status = _status with
                    {
                        State = ServerState.Running,
                        ProcessId = process.Id,
                        StartedAt = DateTimeOffset.Now,
                        StoppedAt = null,
                        ExitCode = null,
                        LastError = null,
                        LastMessage = "Сервер запущен"
                    };
                }
            }

            if (running)
            {
                RaiseStateChanged(ServerState.Starting);
                AddSystemLine($"Сервер запущен, PID {process.Id}.", ownerOnly: true);
                _logger.LogInformation("[{Server}] Сервер запущен (PID {Pid}) пользователем {Actor}. Команда: {Command}",
                    Name, process.Id, actor, _lastLaunchCommandLine);
            }

            return Status;
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>
    /// Запуск сервера отдельным хостом (Linux — юнит systemd, Windows —
    /// отсоединённый процесс с выводом в файл). Хост пишет конфигурацию по
    /// настройкам, поднимает сервер, фиксирует PID для метрик и заводит чтение
    /// вывода из файла (как консоль). Процессом владеет хост, а не панель —
    /// сервер не зависит от того, запущена ли панель.
    /// </summary>
    private async Task<ServerStatus> StartViaHostAsync(string actor, ServerSettings options,
        string executable, string commandLine, CancellationToken cancellationToken)
    {
        var unit = _host!;

        lock (_gate)
        {
            _intentionalStop = false;
            _external = false;
            _lastLaunchCommandLine = $"{Quote(executable)} {commandLine}";
        }

        if (options.ClearConsoleOnStart)
        {
            _buffer.Clear();
        }

        AddSystemLine($"Запуск: {Quote(executable)} {commandLine}", ownerOnly: true);
        AddSystemLine($"Рабочий каталог: {ServerPaths.WorkingDirectory(options)}", ownerOnly: true);

        await unit.EnsureInstalledAsync(cancellationToken);
        await unit.ResetFailedAsync(cancellationToken);

        // Обнуляем файл консоли, чтобы в интерфейсе не смешивались запуски.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(unit.LogPath)!);
            await File.WriteAllTextAsync(unit.LogPath, "", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось очистить файл консоли.", Name);
        }

        var pid = await unit.StartAsync(cancellationToken);

        // Ждём, пока сервер реально станет активным: пользователю важно видеть
        // работающий сервер, а не промежуточное «запускается».
        for (var attempt = 0; attempt < 30 && !await unit.IsActiveAsync(cancellationToken); attempt++)
        {
            try { await Task.Delay(300, cancellationToken); } catch (OperationCanceledException) { break; }
        }

        if (!await unit.IsActiveAsync(cancellationToken))
        {
            SetState(ServerState.Failed, "Сервер не запустился.",
                "Процесс сервера не перешёл в состояние active.");
            throw new ServerStartException("Сервер не запустился: проверьте журнал сервера.");
        }

        pid ??= await unit.MainPidAsync(cancellationToken);

        lock (_gate)
        {
            _status = _status with
            {
                State = ServerState.Running,
                ProcessId = pid,
                StartedAt = DateTimeOffset.Now,
                StoppedAt = null,
                ExitCode = null,
                LastError = null,
                LastMessage = "Сервер запущен"
            };
        }

        StartConsoleTail();
        RaiseStateChanged(ServerState.Starting);
        AddSystemLine(pid is int p ? $"Сервер запущен, PID {p}." : "Сервер запущен.", ownerOnly: true);
        _logger.LogInformation("[{Server}] Сервер запущен (PID {Pid}) пользователем {Actor}.", Name, pid, actor);

        return Status;
    }

    public async Task<ServerStatus> StopAsync(string actor, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken);
        try
        {
            // В Linux сервером владеет systemd: останавливаем службу — она
            // пришлёт сигнал и, при упорстве процесса, добьёт его.
            if (_host is not null)
            {
                await StopViaHostAsync(actor, cancellationToken);
                return Status;
            }

            Process? process;
            lock (_gate)
            {
                _intentionalStop = true;
                process = _process;
            }

            CancelAutoRestart();

            if (process is null || !IsAlive(process))
            {
                lock (_gate)
                {
                    _process?.Dispose();
                    _process = null;
                    _status = _status with
                    {
                        State = ServerState.Stopped,
                        ProcessId = null,
                        StoppedAt = DateTimeOffset.Now,
                        LastMessage = "Сервер остановлен",
                        CpuPercent = 0,
                        WorkingSetBytes = 0,
                        PrivateBytes = 0,
                        ThreadCount = 0,
                        LastSampleAt = null
                    };
                }

                AddSystemLine("Сервер уже остановлен.");
                RaiseStateChanged(ServerState.Stopping);
                return Status;
            }

            var options = _profile.Server;
            SetState(ServerState.Stopping, "Остановка сервера", null);

            bool external;
            lock (_gate)
            {
                external = _external;
            }

            // Внешнему процессу команду в stdin не передать: его ввод не
            // перенаправлялся панелью.
            if (!external && options.UseStopCommand && options.RedirectStandardInput && !string.IsNullOrWhiteSpace(options.StopCommand))
            {
                try
                {
                    await process.StandardInput.WriteLineAsync(options.StopCommand);
                    await process.StandardInput.FlushAsync(cancellationToken);
                    AddSystemLine($"Отправлена команда остановки: {options.StopCommand}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[{Server}] Не удалось отправить команду остановки.", Name);
                }
            }

            var timeout = TimeSpan.FromSeconds(Math.Max(1, options.GracefulStopSeconds));

            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(timeout, CancellationToken.None);
                AddSystemLine("Процесс сервера завершился корректно.");
            }
            catch (TimeoutException)
            {
                AddSystemLine($"Сервер не завершился за {timeout.TotalSeconds:0} с, принудительное завершение.");
                KillTree(process);
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[{Server}] Процесс не завершился даже после Kill.", Name);
                }
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                throw;
            }
        }
        finally
        {
            // При отмене мы выходим через throw, минуя очистку ниже: без неё
            // супервизор остался бы со ссылкой на убитый процесс и статусом
            // «Остановка». Приводим состояние к «остановлен» в любом случае.
            CleanupAfterStop();

            _operations.Release();
        }

        _logger.LogInformation("[{Server}] Сервер остановлен пользователем {Actor}.", Name, actor);
        RaiseStateChanged(ServerState.Stopping);
        return Status;
    }

    /// <summary>
    /// Остановка сервера через его хост (Linux — служба systemd, Windows —
    /// процесс сервера). Хост гасит сервер; если тот не завершится за
    /// отведённое время, процесс будет добит — висеть не останется.
    /// </summary>
    private async Task StopViaHostAsync(string actor, CancellationToken cancellationToken)
    {
        var unit = _host!;

        lock (_gate)
        {
            _intentionalStop = true;
        }

        CancelAutoRestart();
        StopConsoleTail();

        var wasActive = await unit.IsActiveAsync(cancellationToken);
        if (!wasActive)
        {
            CleanupAfterStop();
            AddSystemLine("Сервер уже остановлен.");
            RaiseStateChanged(ServerState.Stopping);
            return;
        }

        SetState(ServerState.Stopping, "Остановка сервера", null);
        await unit.StopAsync(cancellationToken);

        // Ждём, пока сервер действительно остановится.
        for (var attempt = 0; attempt < 40 && await unit.IsActiveAsync(cancellationToken); attempt++)
        {
            try { await Task.Delay(250, cancellationToken); } catch (OperationCanceledException) { break; }
        }

        CleanupAfterStop();
        _logger.LogInformation("[{Server}] Сервер остановлен хостом пользователем {Actor}.", Name, actor);
        RaiseStateChanged(ServerState.Stopping);
    }

    /// <summary>
    /// Снимает ссылку на процесс и переводит статус в «остановлен». Идемпотентно;
    /// нужно и при нормальной остановке, и при отмене операции.
    /// </summary>
    private void CleanupAfterStop()
    {
        lock (_gate)
        {
            _process?.Dispose();
            _process = null;

            if (_status.State != ServerState.Stopped)
            {
                _status = _status with
                {
                    State = ServerState.Stopped,
                    ProcessId = null,
                    StoppedAt = DateTimeOffset.Now,
                    LastMessage = "Сервер остановлен",
                    CpuPercent = 0,
                    WorkingSetBytes = 0,
                    PrivateBytes = 0,
                    ThreadCount = 0,
                    LastSampleAt = null
                };
            }
        }
    }

    public async Task<ServerStatus> RestartAsync(string actor, CancellationToken cancellationToken)
    {
        SetState(ServerState.Restarting, "Перезапуск сервера", null);
        await StopAsync(actor, cancellationToken);
        AddSystemLine("Перезапуск: запуск новой копии сервера.");

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Запускаем, даже если хост останавливается.
        }

        return await StartAsync(actor, cancellationToken);
    }

    public async Task SendCommandAsync(string command, CancellationToken cancellationToken)
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
        }

        if (process is null || !IsAlive(process))
        {
            throw new InvalidOperationException("Сервер не запущен, отправить команду невозможно.");
        }

        if (!_profile.Server.RedirectStandardInput)
        {
            throw new InvalidOperationException("Перенаправление ввода отключено в настройках, отправка команд недоступна.");
        }

        // Внешнему процессу stdin не перенаправлялся — обращение к
        // StandardInput бросило бы InvalidOperationException вместо понятного
        // сообщения.
        lock (_gate)
        {
            if (_external)
            {
                throw new InvalidOperationException(
                    "Сервер запущен вне панели: отправка команд в его консоль недоступна.");
            }
        }

        await process.StandardInput.WriteLineAsync(command.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
        AddSystemLine($">> {command}");
    }

    // ------------------------------------------------------------- обработчики

    private void OnOutput(string stream, string? data)
    {
        if (data is null)
        {
            return;
        }

        // Строки движка с метриками (#monitor): FPS, память, игроки, зомби,
        // животные. Панель показывает их на графиках дашборда, а в консоли
        // они засоряют вывод каждые несколько секунд — не показываем.
        if (IsEngineMetricOutput(data))
        {
            return;
        }

        // Шум загрузки карты: предупреждения геометрии, физики, сущностей,
        // таблицы спавна. Это сотни строк на старте сервера — в консоли они
        // бесполезны и мешают читать команды, чат и события мода.
        if (IsEngineNoiseOutput(data))
        {
            return;
        }

        // Движок печатает большинство строк по два-три раза подряд (та же
        // строка с тем же временем). Гасим такие повторы: без этого консоль
        // наполовину состоит из дублей. Повтор через заметное время (когда
        // строка действительно повторилась позже) показываем снова.
        if (IsImmediateDuplicate(data))
        {
            return;
        }

        // Служебные строки Steam/движка содержат SteamID и пути — их не
        // показываем администраторам с ограниченными правами.
        var line = _buffer.Add(stream, data, ownerOnly: IsTechnicalOutput(data));
        AppendToLogFile(line);

        if (stream == "err" || LooksLikeError(data))
        {
            lock (_gate)
            {
                _recentErrors.Enqueue($"{line.Timestamp:HH:mm:ss} {data}");
                while (_recentErrors.Count > 50)
                {
                    _recentErrors.Dequeue();
                }
            }
        }

        Output?.Invoke(this, new ServerOutputEventArgs(Id, line));
    }

    // Последняя пропущенная в консоль строка и время — для подавления дублей,
    // которыми движок повторяет один и тот же текст подряд.
    private readonly object _dupGate = new();
    private string? _lastOutputText;
    private DateTimeOffset _lastOutputAt;

    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Та же строка, что и предыдущая, и пришла почти сразу — движок дублирует
    /// вывод. Повтор через несколько секунд и позже считаем настоящим событием.
    /// Строки нашего мода (<c>[DayZPulse…]</c>) не подавляем: под ними идёт чат
    /// и события игроков, где одинаковый текст — это два разных сообщения.
    /// </summary>
    private bool IsImmediateDuplicate(string data)
    {
        if (data.Contains("[DayZPulse", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var now = DateTimeOffset.Now;

        lock (_dupGate)
        {
            if (string.Equals(data, _lastOutputText, StringComparison.Ordinal) &&
                now - _lastOutputAt < DuplicateWindow)
            {
                return true;
            }

            _lastOutputText = data;
            _lastOutputAt = now;
            return false;
        }
    }


    /// <summary>
    /// Служебные строки метрик движка (аналог <c>#monitor</c>), которые тот
    /// пишет в консоль по таймеру: «Average server FPS: …», «Used memory: …»,
    /// «Players: N in total», «Infected: …», «Animals: …». Движок добавляет к
    /// ним префикс времени, поэтому ищем подстроку, а не начало строки.
    /// Панель читает эти данные из RPT для графиков, в консоли они лишние.
    /// </summary>
    private static bool IsEngineMetricOutput(string text) =>
        text.Contains("Average server FPS:", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Used memory:", StringComparison.OrdinalIgnoreCase) ||
        (text.Contains("Players:", StringComparison.OrdinalIgnoreCase) &&
         text.Contains("in total", StringComparison.OrdinalIgnoreCase)) ||
        (text.Contains("Infected:", StringComparison.OrdinalIgnoreCase) &&
         text.Contains("alive=", StringComparison.OrdinalIgnoreCase)) ||
        (text.Contains("Animals:", StringComparison.OrdinalIgnoreCase) &&
         text.Contains("alive=", StringComparison.OrdinalIgnoreCase));

    // Начало строки шума (после префикса времени): предупреждения и таблицы,
    // которые движок печатает сотнями строк при загрузке карты.
    private static readonly string[] NoisePrefixes =
    [
        "Warning", "PerfWarning", "Warn:", "Warn ", "!!!", "String ", "Stats ",
        "Updating base class", "Primary Spawner", "Secondary Spawner", "Localization",
        "Initializing ", "pcs:", "===", "100 %", "Terrain ", "Loading landscape",
        "Roles assigned", "Reading mission", "Atmosphere ", "Dedicated host",
        "Server description", "Hostname of server", "DayZ Console", "Config:",
        "Person  :", "player ", "<LOAD", "<RESPAWN", "charID", "playerID", "dpnid",
        "uid ", "Saved ", "CHAR_DEBUG", "Vehicle:", "Path graph", "No lifetime",
        "Identity:", "Ban check timed out",
        // Одноразовые строки старта: «Mission read.», «Connected to Steam»,
        // «Steam policy response» — в консоли они не несут пользы и движок
        // повторяет их по нескольку раз.
        "Mission read", "Connected to Steam", "Steam policy response"
    ];

    // Подстроки шума: предупреждения геометрии, физики и сущностей.
    private static readonly string[] NoiseContains =
    [
        "dispatches,", " items loaded.", ".pbo - ", ".ebo - ",
        "selection faces are less then", "must be >", "Accessing static object outside landscape",
        "keep height animation", "slopelandcontact", "Unrecognized", "unknown animation source",
        "Second driver found", "is obsolete:", "doesn't exists in fire geometry", "% min:",
        "Invalid parent bone", "Bad uvSource", "Unknown hit sound", "pathgraph", "tests:",
        "Ambient", "Building: ", "repeats:", "Config entry:",
        // Сводка загрузки прототипов: «N containers, M points», «total pcs: N».
        " containers, ", "total pcs:",
        // Вход RCON-админов BattlEye: технический шум переподключений.
        "RCon admin ",
        // Ошибки движка при старте карты: сокет-порт, отсутствующие модели,
        // дефолты прототипов, несохраняемые категории и события. Это не ошибки
        // сервера, а диагностика загрузки мода/карты — в консоли бесполезна.
        "CreateBoundSocket", "LODShape::Preload", "check prototype defaults",
        "non-saveable", "spawns loot or dispatch"
    ];

    // Шум, в котором случайно встречается слово «error»/«warning», но который
    // ошибкой не является. Проверяется ДО исключения для настоящих ошибок —
    // иначе движок сыплет сотнями строк вида «Warning Message: Trying to
    // access error value», и они просачиваются в консоль из-за слова «error».
    // Сюда же — служебные строки запуска Steam/BattlEye и спам пресетов.
    private static readonly string[] HardNoiseContains =
    [
        "Warning Message:", "Trying to access error value",
        "Setting breakpad minidump", "SteamInternal_", "minidump",
        "BattlEye Server: Initialized", "PRESET LOAD ERROR", "PRESET LOAD WARNING",
        // «Localization not present: STR_…ERROR» — не ошибка, а отсутствующая
        // строка локализации; слово «error» в имени ключа ловило ложное исключение.
        "Localization not present", "not present: STR_"
    ];

    /// <summary>
    /// Шум загрузки карты, который движок сыплет сотнями строк: предупреждения
    /// геометрии и физики (PHYSICS, ENTITY (W), Warning, PerfWarning, Convex),
    /// таблицы спавна, служебные категории (ENGINE, WORLD, NETWORK). В консоли
    /// это бесполезно и мешает читать команды, чат и события мода. Строчки
    /// нашего мода и сообщения об ошибках не скрываем.
    /// </summary>
    private static bool IsEngineNoiseOutput(string text)
    {
        var body = StripTimestamp(text);

        // После снятия префикса времени ничего не осталось — движок напечатал
        // «пустую» строку-разделитель с одним таймстампом. В консоли она лишняя.
        if (body.Length == 0)
        {
            return true;
        }

        // Наш мод — всегда показываем, что бы там ни было.
        if (body.Contains("[DayZPulse", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Явный шум, который может содержать слово «error»/«warning» в тексте.
        // Проверяем раньше настоящих ошибок, иначе такие строки проскакивают.
        foreach (var needle in HardNoiseContains)
        {
            if (body.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Настоящие ошибки важны — их в консоли оставляем.
        if (body.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("fatal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var prefix in NoisePrefixes)
        {
            if (body.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var needle in NoiseContains)
        {
            if (body.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Категория движка: "PHYSICS :", "ENTITY (W):", "PLAYER :", "NETWORK :".
        if (IsEngineCategory(body))
        {
            return true;
        }

        // Тег в квадратных скобках: "[CE] : WARNING", "[Inputs]", "[StateMachine]".
        if (body.Length > 1 && body[0] == '[' && char.IsAsciiLetterOrDigit(body[1]))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Строка начинается с категории движка — слово из заглавных букв
    /// (не меньше трёх), после которого идёт «:» или «(». Так отсеиваются
    /// «PHYSICS : …», «ENTITY (W): …», «SCRIPT : …», но не «BattlEye …».
    /// </summary>
    private static bool IsEngineCategory(string body)
    {
        var i = 0;

        if (i >= body.Length || !char.IsAsciiLetterUpper(body[i]))
        {
            return false;
        }

        i++;
        var upperRun = 0;

        while (i < body.Length && (char.IsAsciiLetterUpper(body[i]) || body[i] == '_'))
        {
            i++;
            upperRun++;
        }

        if (upperRun < 2)
        {
            return false;
        }

        while (i < body.Length && body[i] == ' ')
        {
            i++;
        }

        return i < body.Length && (body[i] == ':' || body[i] == '(');
    }

    /// <summary>Убирает префикс времени («0:14:22 ») из строки движка.</summary>
    private static string StripTimestamp(string text)
    {
        var s = text.TrimStart();
        var i = 0;

        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
        }

        // Часы: 1–2 цифры, потом «:».
        if (i == 0 || i > 2 || i >= s.Length || s[i] != ':')
        {
            return s.TrimEnd();
        }

        i++;

        // Минуты и секунды: ровно по две цифры.
        for (var part = 0; part < 2; part++)
        {
            var start = i;

            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            if (i - start != 2)
            {
                return s.TrimEnd();
            }

            if (part == 0)
            {
                if (i >= s.Length || s[i] != ':')
                {
                    return s.TrimEnd();
                }

                i++;
            }
        }

        while (i < s.Length && s[i] == ' ')
        {
            i++;
        }

        return s[i..].TrimEnd();
    }

    /// <summary>
    /// Технические строки движка и Steam (SteamID, breakpad, minidump):
    /// видны только владельцу панели.
    /// </summary>
    private static bool IsTechnicalOutput(string text) =>
        text.Contains("SteamInternal_", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("SteamID", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("breakpad", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("minidump", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeError(string text) =>
        text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("fatal", StringComparison.OrdinalIgnoreCase);

    private void OnProcessExited(Process process)
    {
        int exitCode;
        try
        {
            exitCode = process.ExitCode;
        }
        catch
        {
            exitCode = -1;
        }

        bool intentional;
        int restartsInWindow;
        ServerSettings options;
        lock (_gate)
        {
            // Обработчик Exited приходит из пула потоков и может сработать уже
            // после перезапуска, когда установлен новый _process. Реагируем
            // только на завершение текущего процесса — иначе можно было бы
            // «убить» состояние и ресурсы уже нового, живого сервера.
            if (!ReferenceEquals(process, _process))
            {
                return;
            }

            intentional = _intentionalStop;
            options = _profile.Server;
            _restartHistory.RemoveAll(t => DateTimeOffset.Now - t >
                TimeSpan.FromMinutes(Math.Max(1, options.AutoRestartWindowMinutes)));
            restartsInWindow = _restartHistory.Count;
        }

        var crashed = !intentional && exitCode != 0;
        var previousState = _status.State;

        AddSystemLine($"Процесс сервера завершился с кодом {exitCode}.");

        var willRestart = false;
        lock (_gate)
        {
            // Повторная проверка под тем же замком: между первым локом и этим
            // процесс мог быть заменён (например, рестартом).
            if (!ReferenceEquals(process, _process))
            {
                return;
            }

            process.Dispose();
            _process = null;
            _status = _status with
            {
                State = intentional ? ServerState.Stopped : ServerState.Crashed,
                ProcessId = null,
                StoppedAt = DateTimeOffset.Now,
                ExitCode = exitCode,
                LastError = crashed ? $"Процесс завершился с кодом {exitCode}" : null,
                LastMessage = intentional ? "Сервер остановлен" : $"Сервер завершился (код {exitCode})",
                CpuPercent = 0,
                WorkingSetBytes = 0,
                PrivateBytes = 0,
                ThreadCount = 0,
                LastSampleAt = null
            };

            if (!intentional && options.AutoRestartOnCrash)
            {
                if (restartsInWindow >= Math.Max(1, options.MaxAutoRestarts))
                {
                    _status = _status with
                    {
                        LastError = $"Автоперезапуск остановлен: превышен лимит ({options.MaxAutoRestarts} за {options.AutoRestartWindowMinutes} мин)."
                    };
                }
                else
                {
                    willRestart = true;
                    _status = _status with { AutoRestartArmed = true };
                }
            }
        }

        RaiseStateChanged(previousState);

        if (willRestart)
        {
            _logger.LogWarning("[{Server}] Сервер завершился неожиданно (код {Code}), запланирован автоперезапуск.",
                Name, exitCode);
            ScheduleAutoRestart(options.AutoRestartDelaySeconds);
        }
        else if (!intentional)
        {
            _logger.LogWarning("[{Server}] Сервер завершился (код {Code}), автоперезапуск не будет выполнен.", Name, exitCode);
        }
    }

    /// <summary>
    /// Планирует автоперезапуск, если он включён и лимит не превышен.
    /// Используется в host-режиме (Linux/Windows), где панель не ловит событие
    /// завершения процесса напрямую.
    /// </summary>
    private void MaybeAutoRestart(ServerSettings options)
    {
        var shouldRestart = false;

        lock (_gate)
        {
            _restartHistory.RemoveAll(t => DateTimeOffset.Now - t >
                TimeSpan.FromMinutes(Math.Max(1, options.AutoRestartWindowMinutes)));

            if (options.AutoRestartOnCrash)
            {
                if (_restartHistory.Count >= Math.Max(1, options.MaxAutoRestarts))
                {
                    _status = _status with
                    {
                        LastError = $"Автоперезапуск остановлен: превышен лимит ({options.MaxAutoRestarts} за {options.AutoRestartWindowMinutes} мин)."
                    };
                }
                else
                {
                    shouldRestart = true;
                    _status = _status with { AutoRestartArmed = true };
                }
            }
        }

        if (shouldRestart)
        {
            _logger.LogWarning("[{Server}] Сервер завершился неожиданно, запланирован автоперезапуск.", Name);
            ScheduleAutoRestart(options.AutoRestartDelaySeconds);
        }
    }

    private void ScheduleAutoRestart(int delaySeconds)
    {
        CancelAutoRestart(clearArmed: false);
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _autoRestartCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                AddSystemLine($"Автоперезапуск через {delaySeconds} с...");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, delaySeconds)), cts.Token);

                lock (_gate)
                {
                    if (_intentionalStop || !_status.AutoRestartArmed)
                    {
                        return;
                    }

                    _restartHistory.Add(DateTimeOffset.Now);
                    _status = _status with { AutoRestartArmed = false, AutoRestartsInWindow = _restartHistory.Count };
                }

                // Сервер уже поднялся сам (например, его запустил пользователь
                // или внешний супервизор, пока шла задержка) — перезапуск не
                // нужен, это не ошибка.
                if (IsRunning)
                {
                    AddSystemLine("Автоперезапуск не требуется: сервер уже работает.");
                    return;
                }

                AddSystemLine("Выполняется автоперезапуск сервера.");
                await StartAsync("автоперезапуск", cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Отменено вручную.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Server}] Автоперезапуск не удался.", Name);
                AddSystemLine($"Автоперезапуск не удался: {ex.Message}");
                lock (_gate)
                {
                    _status = _status with { AutoRestartArmed = false, LastError = ex.Message };
                }
            }
        }, CancellationToken.None);
    }

    private void CancelAutoRestart(bool clearArmed = true)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _autoRestartCts;
            _autoRestartCts = null;

            if (clearArmed)
            {
                _status = _status with { AutoRestartArmed = false };
            }
        }

        cts?.Cancel();
        cts?.Dispose();
    }

    // ---------------------------------------------------------------- метрики

    public void SampleResources()
    {
        // В Linux состояние ведёт systemd: проверяем службу и, если она стала
        // неактивной, переводим сервер в «остановлен» (мод мог упасть).
        if (_host is not null)
        {
            SampleHostResources();
            return;
        }

        Process? process;
        lock (_gate)
        {
            process = _process;
        }

        // Панель не запускала сервер: возможно, он был запущен раньше или извне.
        // Пробуем найти его процесс и «подхватить», чтобы состояние и ресурсы
        // были видны — иначе сервер выглядел бы остановленным, хотя работает.
        if (process is null)
        {
            TryAttachExternal();
            lock (_gate)
            {
                process = _process;
            }

            if (process is null)
            {
                return;
            }
        }

        try
        {
            if (!IsAlive(process))
            {
                // Внешний процесс (запущенный не панелью) не шлёт событие Exited:
                // замечаем его завершение здесь и переводим сервер в «остановлен».
                bool wasExternal;
                lock (_gate)
                {
                    wasExternal = _external;
                }

                if (wasExternal)
                {
                    HandleExternalExit();
                    return;
                }

                // Процесс завершился, но метрики в статусе остались от прошлого
                // замера — обнуляем, иначе «Ресурсы» висели бы на последних
                // значениях (память, потоки, CPU) при остановленном сервере.
                ClearResourceMetrics();
                return;
            }

            process.Refresh();
            double cpu = 0;
            try
            {
                cpu = CpuSampler.Sample(process);
            }
            catch
            {
                // Некоторые системы запрещают чтение счётчиков.
            }

            lock (_gate)
            {
                _status = _status with
                {
                    CpuPercent = cpu,
                    WorkingSetBytes = process.WorkingSet64,
                    PrivateBytes = process.PrivateMemorySize64,
                    ThreadCount = process.Threads.Count,
                    LastSampleAt = DateTimeOffset.Now
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось снять метрики процесса.", Name);
            ClearResourceMetrics();
        }
    }

    /// <summary>
    /// Метрики и состояние сервера в Linux: берём PID у systemd, снимаем
    /// ресурсы процесса и, если служба перестала быть активной, помечаем
    /// сервер остановленным (перезапуск при сбое делает systemd по настройке
    /// <c>Restart=</c>).
    /// </summary>
    private void SampleHostResources()
    {
        var unit = _host!;

        try
        {
            var active = unit.IsActiveAsync(CancellationToken.None).GetAwaiter().GetResult();
            var pid = active ? unit.MainPidAsync(CancellationToken.None).GetAwaiter().GetResult() : null;

            if (!active)
            {
                // Сервер перестал быть активным. Если панель его не гасила —
                // это сбой: при включённом автоперезапуске поднимаем снова
                // (как делал обработчик Exited при владении процессом).
                var intentional = false;
                var previousState = _status.State;
                var stateChanged = false;
                ServerSettings options;

                lock (_gate)
                {
                    intentional = _intentionalStop;
                    options = _profile.Server;

                    if (_status.State is ServerState.Running or ServerState.Starting or ServerState.Stopping)
                    {
                        _status = _status with
                        {
                            State = intentional ? ServerState.Stopped : ServerState.Crashed,
                            ProcessId = null,
                            StoppedAt = DateTimeOffset.Now,
                            LastMessage = intentional ? "Сервер остановлен" : "Сервер завершился",
                            CpuPercent = 0,
                            WorkingSetBytes = 0,
                            PrivateBytes = 0,
                            ThreadCount = 0,
                            LastSampleAt = null
                        };
                        stateChanged = true;
                    }
                }

                // Сервер уже был остановлен — событие не поднимаем: иначе консоль
                // каждые 3 секунды забивается строкой «Состояние сервера: Остановлен».
                if (!stateChanged)
                {
                    return;
                }

                StopConsoleTail();

                if (!intentional)
                {
                    RaiseStateChanged(previousState);

                    // В Linux перезапуск после сбоя делает сам systemd
                    // (Restart=on-failure). Панель не вмешивается — иначе две
                    // системы поднимают сервер, и одна падает с «Сервер уже
                    // запущен». Просто сообщаем состояние; если systemd поднимет
                    // сервер, следующий опрос это увидит.
                    if (!unit.ManagesRestart)
                    {
                        MaybeAutoRestart(options);
                    }
                }
                else
                {
                    RaiseStateChanged(ServerState.Running);
                }

                return;
            }

            // Переход в «работает»: берём реальное время старта у systemd,
            // иначе аптайм считался бы от момента подключения панели.
            var needsStart = false;
            lock (_gate)
            {
                needsStart = _status.State != ServerState.Running;
            }

            var startTime = needsStart
                ? unit.StartTimeAsync(CancellationToken.None).GetAwaiter().GetResult()
                : null;

            lock (_gate)
            {
                // Служба активна, а панель может считать сервер остановленным
                // (например, сразу после своего перезапуска) — приводим состояние
                // к «работает», чтобы интерфейс не показывал его выключенным.
                if (_status.State != ServerState.Running)
                {
                    _status = _status with
                    {
                        State = ServerState.Running,
                        StartedAt = startTime ?? _status.StartedAt ?? DateTimeOffset.Now,
                        StoppedAt = null,
                        LastMessage = "Сервер работает (служба systemd)",
                        LastError = null
                    };

                    RaiseStateChanged(ServerState.Stopped);
                }

                _status = _status with { ProcessId = pid };
            }

            // Панель перезапустилась — возобновляем чтение консоли сервера.
            StartConsoleTail();

            if (pid is not int processId)
            {
                return;
            }

            try
            {
                using var process = Process.GetProcessById(processId);
                process.Refresh();

                var cpu = 0.0;
                try { cpu = CpuSampler.Sample(process); } catch { /* недоступно */ }

                lock (_gate)
                {
                    _status = _status with
                    {
                        CpuPercent = cpu,
                        WorkingSetBytes = process.WorkingSet64,
                        PrivateBytes = process.PrivateMemorySize64,
                        ThreadCount = process.Threads.Count,
                        LastSampleAt = DateTimeOffset.Now
                    };
                }
            }
            catch
            {
                // Процесс мог перезапуститься между вызовами systemctl и чтением.
                ClearResourceMetrics();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось опросить службу сервера.", Name);
        }
    }

    /// <summary>
    /// В Linux сервер ведёт systemd. Если служба активна — считаем сервер
    /// работающим и подключаемся к её выводу (файл консоли). Так панель после
    /// перезапуска снова видит уже работающий сервер, не перезапуская его.
    /// </summary>
    private void TryAttachHost()
    {
        var unit = _host!;

        try
        {
            if (!unit.Exists)
            {
                return;
            }

            var active = unit.IsActiveAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!active)
            {
                return;
            }

            var pid = unit.MainPidAsync(CancellationToken.None).GetAwaiter().GetResult();

            // Реальное время старта службы: панель могла подключиться к уже
            // работающему серверу, и «сейчас» дало бы неверный аптайм.
            var startTime = unit.StartTimeAsync(CancellationToken.None).GetAwaiter().GetResult();

            lock (_gate)
            {
                if (_status.State == ServerState.Running && _status.ProcessId == pid)
                {
                    return; // Уже подключены.
                }

                _external = false;
                _status = _status with
                {
                    State = ServerState.Running,
                    ProcessId = pid,
                    StartedAt = startTime ?? _status.StartedAt ?? DateTimeOffset.Now,
                    StoppedAt = null,
                    LastMessage = "Сервер работает (служба systemd)",
                    LastError = null
                };
            }

            StartConsoleTail();
            AddSystemLine("Сервер работает — панель подключилась к службе systemd.");
            _logger.LogInformation("[{Server}] Подключено к службе сервера (PID {Pid}).", Name, pid);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось подключиться к службе сервера.", Name);
        }
    }

    /// <summary>
    /// Заводит чтение вывода сервера из файла консоли (Linux/systemd). Строки
    /// попадают в консоль интерфейса так же, как если бы шли из канала процесса.
    /// </summary>
    private void StartConsoleTail()
    {
        if (_host is null || _consoleTailCts is not null)
        {
            return;
        }

        var unit = _host;
        var cts = new CancellationTokenSource();
        _consoleTailCts = cts;

        try
        {
            _consoleTailOffset = File.Exists(unit.LogPath) ? new FileInfo(unit.LogPath).Length : 0;
        }
        catch
        {
            _consoleTailOffset = 0;
        }

        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    var text = ReadConsoleTail(unit.LogPath, ref _consoleTailOffset);
                    if (text.Length > 0)
                    {
                        foreach (var line in text.Split('\n'))
                        {
                            var trimmed = line.TrimEnd('\r');
                            if (trimmed.Length > 0)
                            {
                                OnOutput("out", trimmed);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[{Server}] Не удалось прочитать консоль сервера.", Name);
                }
            }
        }, cts.Token);
    }

    private void StopConsoleTail()
    {
        var cts = _consoleTailCts;
        _consoleTailCts = null;

        try { cts?.Cancel(); } catch { /* уже остановлен */ }
        try { cts?.Dispose(); } catch { /* уже освобождён */ }
    }

    /// <summary>Дочитывает новые строки файла консоли сервера.</summary>
    private static string ReadConsoleTail(string path, ref long offset)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "";
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= offset)
            {
                if (stream.Length < offset)
                {
                    offset = 0; // файл пересоздан
                }
                else
                {
                    return "";
                }
            }

            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            offset = stream.Length;
            return text;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Ищет процесс сервера DayZ, запущенный не панелью, и подключается к нему:
    /// выставляет состояние «работает», PID и время старта. Это позволяет
    /// видеть сервер (и останавливать его) после перезапуска панели или если
    /// сервер был запущен вручную.
    /// </summary>
    private void TryAttachExternal()
    {
        // В Linux состояние сервера определяет systemd, а не поиск процесса:
        // служба может быть активна, а процесс — перезапускаться.
        if (_host is not null)
        {
            TryAttachHost();
            return;
        }

        try
        {
            var expected = Path.GetFileName(ServerPaths.Executable(_profile.Server));
            if (string.IsNullOrWhiteSpace(expected))
            {
                return;
            }

            var name = Path.GetFileNameWithoutExtension(expected);
            var workingDirectory = ServerPaths.WorkingDirectory(_profile.Server);

            // GetProcessesByName возвращает массив, который нужно освобождать:
            // иначе каждая проверка (раз в несколько секунд) течёт дескрипторами
            // по всем одноимённым процессам. Оставляем только выбранный.
            var processes = Process.GetProcessesByName(name);
            Process? candidate = null;

            try
            {
                foreach (var p in processes)
                {
                    if (candidate is not null)
                    {
                        p.Dispose();
                        continue;
                    }

                    try
                    {
                        // Чужой сервер с таким же exe в другой папке не наш.
                        var dir = Path.GetDirectoryName(p.MainModule?.FileName ?? "");
                        if (!string.IsNullOrEmpty(dir) &&
                            Path.GetFullPath(dir).Equals(Path.GetFullPath(workingDirectory), StringComparison.OrdinalIgnoreCase))
                        {
                            candidate = p;
                        }
                        else
                        {
                            p.Dispose();
                        }
                    }
                    catch
                    {
                        // Нет прав на чтение модуля (чужой пользователь) — считаем своим.
                        candidate = p;
                    }
                }
            }
            catch
            {
                foreach (var p in processes)
                {
                    if (!ReferenceEquals(p, candidate)) p.Dispose();
                }

                throw;
            }

            if (candidate is null)
            {
                return;
            }

            DateTimeOffset? startedAt = null;
            try
            {
                startedAt = new DateTimeOffset(candidate.StartTime);
            }
            catch
            {
                // Время старта недоступно без прав.
            }

            lock (_gate)
            {
                _external = true;
                _process = candidate;
                _status = _status with
                {
                    State = ServerState.Running,
                    ProcessId = candidate.Id,
                    StartedAt = startedAt,
                    StoppedAt = null,
                    LastMessage = "Сервер работает (запущен вне панели)",
                    LastError = null
                };
            }

            AddSystemLine("Сервер DayZ уже запущен — панель подключилась к работающему процессу.");
            _logger.LogInformation("[{Server}] Подключено к работающему серверу (PID {Pid}).", Name, candidate.Id);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось найти внешний процесс сервера.", Name);
        }
    }

    /// <summary>Обнуляет метрики процесса (память, потоки, CPU) при остановке.</summary>
    private void ClearResourceMetrics()
    {
        lock (_gate)
        {
            if (_status.CpuPercent == 0 && _status.WorkingSetBytes == 0 &&
                _status.PrivateBytes == 0 && _status.ThreadCount == 0)
            {
                return;
            }

            _status = _status with
            {
                CpuPercent = 0,
                WorkingSetBytes = 0,
                PrivateBytes = 0,
                ThreadCount = 0,
                LastSampleAt = null
            };
        }
    }

    /// <summary>Внешний процесс сервера завершился: переводим в «остановлен».</summary>
    private void HandleExternalExit()
    {
        ServerState previous;
        lock (_gate)
        {
            if (!_external)
            {
                return;
            }

            previous = _status.State;
            _external = false;
            _process?.Dispose();
            _process = null;
            _status = _status with
            {
                State = ServerState.Stopped,
                ProcessId = null,
                StoppedAt = DateTimeOffset.Now,
                LastMessage = "Сервер остановлен",
                CpuPercent = 0,
                WorkingSetBytes = 0,
                PrivateBytes = 0,
                ThreadCount = 0,
                LastSampleAt = null
            };
        }

        AddSystemLine("Процесс сервера завершился.");
        RaiseStateChanged(previous);
    }

    // ------------------------------------------------------------- вспомогательное

    private void SetState(ServerState state, string message, string? error)
    {
        ServerState previous;
        lock (_gate)
        {
            previous = _status.State;
            _status = _status with { State = state, LastMessage = message, LastError = error };
        }

        RaiseStateChanged(previous);
    }

    private void RaiseStateChanged(ServerState previous) =>
        StateChanged?.Invoke(this, new ServerStateChangedEventArgs(Id, Status, previous));

    public void ClearConsole() => _buffer.Clear();

    /// <summary>Пишет системную строку в консоль сервера (и в его журнал).</summary>
    public void AddSystemLine(string text, bool ownerOnly = false)
    {
        var line = _buffer.Add("sys", text, ownerOnly);
        AppendToLogFile(line);
        Output?.Invoke(this, new ServerOutputEventArgs(Id, line));
    }

    private static string ResolveExecutable(ServerSettings options)
    {
        var path = ServerPaths.Executable(options);

        if (!File.Exists(path))
        {
            throw new ServerStartException(
                $"Исполняемый файл сервера не найден: {path}. " +
                "Проверьте базовую папку и имя файла в настройках.");
        }

        return path;
    }

    /// <summary>
    /// Собирает строку аргументов запуска из настроек сервера. Используется и
    /// при запуске, и для предпросмотра «Итоговой команды» в панели.
    /// </summary>
    public static string BuildArguments(ServerSettings options, string executable, string workingDirectory)
    {
        // Конфиг обычно лежит рядом с исполняемым файлом сервера.
        var exeDirectory = string.IsNullOrWhiteSpace(executable)
            ? workingDirectory
            : Path.GetDirectoryName(executable) ?? workingDirectory;

        var config = options.ConfigFile;
        var configFull = string.IsNullOrWhiteSpace(config)
            ? ""
            : Path.IsPathRooted(config)
                ? config
                : ResolveNextToExe(config, workingDirectory, exeDirectory);

        var profiles = string.IsNullOrWhiteSpace(options.ProfilesDirectory)
            ? Path.Combine(workingDirectory, "profiles")
            : Path.IsPathRooted(options.ProfilesDirectory)
                ? options.ProfilesDirectory
                : Path.Combine(workingDirectory, options.ProfilesDirectory);

        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{exe}"] = Quote(executable),
            ["{workingDir}"] = Quote(workingDirectory),
            ["{port}"] = options.Port.ToString(),
            // Пути часто содержат пробелы (например «C:\DayZ Server»):
            // без кавычек такой аргумент развалился бы на несколько параметров.
            ["{config}"] = Quote(configFull),
            ["{profiles}"] = Quote(profiles),
            ["{mods}"] = options.Mods,
            ["{servermods}"] = options.ServerMods
        };

        var arguments = options.Arguments ?? "";
        foreach (var (token, value) in tokens)
        {
            arguments = arguments.Replace(token, value, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(options.Mods) &&
            !arguments.Contains("-mod=", StringComparison.OrdinalIgnoreCase))
        {
            arguments = $"{arguments} -mod={options.Mods}".Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.ServerMods) &&
            !arguments.Contains("-serverMod=", StringComparison.OrdinalIgnoreCase))
        {
            arguments = $"{arguments} -serverMod={options.ServerMods}".Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.ExtraArguments))
        {
            arguments = $"{arguments} {options.ExtraArguments}".Trim();
        }

        return arguments.Trim();
    }

    private static string Quote(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

    /// <summary>
    /// Ищет файл рядом с исполняемым файлом сервера, затем в рабочем каталоге.
    /// Конфиг DayZ обычно лежит в папке с DayZServer_x64.exe.
    /// </summary>
    private static string ResolveNextToExe(string fileName, string workingDirectory, string exeDirectory)
    {
        var nearExe = Path.Combine(exeDirectory, fileName);
        if (File.Exists(nearExe))
        {
            return nearExe;
        }

        var inWorking = Path.Combine(workingDirectory, fileName);
        if (File.Exists(inWorking))
        {
            return inWorking;
        }

        // Файла ещё нет — считаем, что он появится рядом с exe.
        return nearExe;
    }

    private void ApplyPriority(Process process, string priority)
    {
        try
        {
            process.PriorityClass = priority?.ToLowerInvariant() switch
            {
                "high" => ProcessPriorityClass.High,
                "abovenormal" => ProcessPriorityClass.AboveNormal,
                "belownormal" => ProcessPriorityClass.BelowNormal,
                "idle" or "low" => ProcessPriorityClass.Idle,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось установить приоритет процесса.", Name);
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (IsAlive(process))
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Процесс мог уже завершиться.
        }
    }

    private void OpenLogFile()
    {
        try
        {
            var directory = ServerPaths.ServerLogsDirectory(_profile.Server);
            Directory.CreateDirectory(directory);

            var safe = Id.Length > 0 ? Id : "server";
            var path = Path.Combine(directory, $"server-{safe}-{DateTime.Now:yyyyMMdd}.log");

            lock (_logGate)
            {
                _logFile = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Server}] Не удалось открыть файл журнала сервера.", Name);
        }
    }

    private void AppendToLogFile(ConsoleLine line)
    {
        if (_logFile is null)
        {
            return;
        }

        try
        {
            var text = $"{line.Timestamp:yyyy-MM-dd HH:mm:ss} [{line.Stream}] {line.Text}{Environment.NewLine}";

            // Пишут сразу несколько потоков (stdout/stderr/RPT), а FileStream
            // не потокобезопасен: без замка строки могли перемешиваться.
            lock (_logGate)
            {
                if (_logFile is null)
                {
                    return;
                }

                _logFile.Write(Encoding.UTF8.GetBytes(text));
                _logFile.Flush();
            }
        }
        catch
        {
            // Журналирование не должно ломать работу.
        }
    }

    /// <summary>Подготавливает журнал и выполняет автозапуск, если он включён в профиле.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_settings.Current.Logging.WriteServerLogFile)
        {
            OpenLogFile();
        }

        if (_profile.Server.StartOnLaunch)
        {
            try
            {
                await StartAsync("автозапуск при старте приложения", cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Server}] Не удалось выполнить автозапуск.", Name);
                AddSystemLine($"Автозапуск не удался: {ex.Message}");
            }
        }
    }

    /// <summary>Корректно останавливает сервер при завершении приложения.</summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken)    {
        CancelAutoRestart();
        StopConsoleTail();

        // В Linux сервером владеет systemd: при остановке панели сервер должен
        // продолжать работать (иначе перезапуск панели ронял бы игровой сервер).
        // Поэтому здесь его не гасим — просто закрываем чтение его консоли.
        if (_host is not null)
        {
            lock (_logGate)
            {
                _logFile?.Dispose();
                _logFile = null;
            }

            return;
        }

        try
        {
            if (IsRunning)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(_profile.Server.GracefulStopSeconds + 20));
                await StopAsync("остановка панели", cts.Token);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Server}] Не удалось корректно остановить сервер.", Name);

            Process? process;
            lock (_gate)
            {
                process = _process;
            }

            if (process is not null)
            {
                KillTree(process);
            }
        }

        lock (_logGate)
        {
            _logFile?.Dispose();
            _logFile = null;
        }
    }

    /// <summary>
    /// Закрывает файл журнала сервера. Нужно перед удалением папки сервера:
    /// иначе Windows не даст удалить файл, который держит открытым панель.
    /// </summary>
    public void CloseLogFile()
    {
        lock (_logGate)
        {
            try
            {
                _logFile?.Dispose();
            }
            catch
            {
                // Файл мог быть уже закрыт.
            }
            finally
            {
                _logFile = null;
            }
        }
    }
}
