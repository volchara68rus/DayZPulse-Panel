using System.Text.Json;
using DayZPulse.Infrastructure;
using DayZPulse.Models;

namespace DayZPulse.Core;

public sealed record JobExecution(string JobId, string Name, string Type, DateTimeOffset At, bool Success, string Message);

/// <summary>
/// Выполняет задачи расписания одного сервера: запуск, остановка, перезапуск,
/// резервное копирование и команды.
/// </summary>
public sealed class ScheduleRunner
{
    private readonly ILogger _logger;
    private readonly Tracker.CommandQueue _commands;
    private readonly ServerSupervisor _supervisor;
    private readonly BackupManager _backups;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<JobExecution> _history = new();

    /// <summary>
    /// Задачи-перезапуски, для которых уже отправлена предупреждающая
    /// блокировка (#lock). Чтобы не слать её повторно и не разлочить сервер
    /// раньше времени, помним ожидаемый перезапуск по id задачи.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _lockArmed = new(StringComparer.OrdinalIgnoreCase);

    private ServerProfile _profile;

    /// <summary>
    /// Допуск для суточной задачи: если панель запустилась позже указанного
    /// времени больше чем на этот срок, «догонять» задачу не нужно.
    /// </summary>
    private static readonly TimeSpan DailyGrace = TimeSpan.FromMinutes(10);

    public ScheduleRunner(ILogger logger, ServerProfile profile, ServerSupervisor supervisor,
        BackupManager backups, Tracker.CommandQueue commands)
    {
        _logger = logger;
        _profile = profile;
        _supervisor = supervisor;
        _backups = backups;
        _commands = commands;
        LoadState();
    }

    public void UpdateProfile(ServerProfile profile) => _profile = profile;

    public string ServerId => _profile.Id;

    public IReadOnlyList<JobExecution> History
    {
        get
        {
            lock (_gate)
            {
                return _history.ToArray();
            }
        }
    }

    public DateTimeOffset? LastRunOf(string jobId)
    {
        lock (_gate)
        {
            return _lastRun.TryGetValue(jobId, out var value) ? value : null;
        }
    }

    /// <summary>
    /// За сколько минут до срабатывания задачи нужно предупредить игроков
    /// и закрыть вход. Для перезапуска — настраиваемое поле задачи (по
    /// умолчанию 4 минуты); 0 или отрицательное — предупреждения нет.
    /// </summary>
    private static int LeadMinutesOf(ScheduledJob job) =>
        job.Type == "restart" ? Math.Clamp(job.LockLeadMinutes, 0, 60) : 0;

    /// <summary>Момент срабатывания задачи в текущем окне, если он известен.</summary>
    private bool TryNextRun(ScheduledJob job, DateTimeOffset now, out DateTimeOffset next)
    {
        next = default;

        if (job.Mode == "interval")
        {
            DateTimeOffset? last;
            lock (_gate)
            {
                last = _lastRun.TryGetValue(job.Id, out var value) ? value : job.LastRun;
            }

            if (last is null)
            {
                return false;
            }

            next = last.Value + TimeSpan.FromMinutes(Math.Max(1, job.IntervalMinutes));
            return true;
        }

        if (!TimeOnly.TryParse(job.Time, out var target))
        {
            return false;
        }

        var today = now.Date.Add(target.ToTimeSpan());

        // Если время уже прошло, ближайший запуск — завтра.
        next = today > now ? today : today.AddDays(1);
        return true;
    }

    /// <summary>
    /// Предупреждает игроков и закрывает вход за несколько минут до планового
    /// перезапуска: сообщение в чат с обратным отсчётом и DayZ-команда
    /// <c>#lock</c> (новые подключения запрещены). Перед самим перезапуском
    /// сервер поднимается заново, и вход снова открыт.
    /// </summary>
    private async Task HandlePreRestartAsync(ScheduledJob job, DateTimeOffset now, CancellationToken ct)
    {
        var lead = LeadMinutesOf(job);
        if (lead <= 0)
        {
            return;
        }

        if (!TryNextRun(job, now, out var next))
        {
            return;
        }

        var minutesLeft = Math.Ceiling((next - now).TotalMinutes);

        // Ещё рано — не трогаем сервер.
        if (minutesLeft > lead)
        {
            return;
        }

        var bridge = RconBridgeHost.Current;

        lock (_gate)
        {
            // Уже готовились к этому перезапуску — не дублируем.
            if (_lockArmed.TryGetValue(job.Id, out var armed) && armed == next)
            {
                return;
            }

            _lockArmed[job.Id] = next;
        }

        var text = $"Внимание: сервер перезапустится через {minutesLeft:0} мин. Новые игроки временно не подключаются.";

        // 1) Сообщение игрокам — через мод (работает и без BattlEye).
        _commands.Enqueue("broadcast", new Dictionary<string, string> { ["text"] = text });

        // 2) Закрываем вход новым игрокам: #lock — RCON-команда DayZ.
        // Сервер при перезапуске стартует заново, поэтому вход снова открыт;
        // на случай «мягкой» остановки без рестарта разлочим явно.
        if (bridge is not null)
        {
            await bridge.TrySendAsync(ServerId, "#lock", ct);
        }
    }

    /// <summary>Проверяет расписание и выполняет наступившие задачи.</summary>
    public async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.Now;

        foreach (var job in _profile.Schedule.Where(j => j.Enabled).ToArray())
        {
            // Перезапуск: за несколько минут до срабатывания предупреждаем
            // игроков и закрываем вход новым (#lock).
            if (job.Type == "restart")
            {
                await HandlePreRestartAsync(job, now, cancellationToken);
            }

            if (!IsDue(job, now))
            {
                continue;
            }

            await RunAsync(job, "расписание", cancellationToken);
        }
    }

    private bool IsDue(ScheduledJob job, DateTimeOffset now)
    {
        DateTimeOffset? last;
        lock (_gate)
        {
            last = _lastRun.TryGetValue(job.Id, out var value) ? value : job.LastRun;
        }

        if (job.Mode == "interval")
        {
            // Интервальная задача без отметки (панель только что стартовала или
            // задача создана): не запускаем сразу, а ждём полный интервал —
            // иначе после каждого старта панели они срабатывали бы скопом.
            if (last is null)
            {
                lock (_gate)
                {
                    _lastRun[job.Id] = now;
                }

                SaveState();
                return false;
            }

            var interval = TimeSpan.FromMinutes(Math.Max(1, job.IntervalMinutes));
            return now - last.Value >= interval;
        }

        if (!TimeOnly.TryParse(job.Time, out var target))
        {
            return false;
        }

        var today = now.Date.Add(target.ToTimeSpan());
        if (now < today)
        {
            return false;
        }

        // Время задачи уже прошло больше чем на допуск: это не «опоздание на
        // секунды», а пропуск (панель перезапускалась). «Догонять» пачкой
        // нельзя — иначе при каждом старте панели все суточные задачи
        // срабатывали бы подряд (например, два перезапуска). Помечаем день
        // отработанным и ждём следующего.
        if (now - today > DailyGrace)
        {
            lock (_gate)
            {
                _lastRun[job.Id] = now;
            }

            SaveState();
            return false;
        }

        // Сегодня уже запускали — не повторяем.
        return last is null || last.Value.Date < now.Date;
    }

    public async Task<JobExecution> RunAsync(ScheduledJob job, string actor, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.Now;
        var message = "";
        var success = true;

        try
        {
            switch (job.Type)
            {
                case "start":
                    await _supervisor.StartAsync($"{actor}:{job.Name}", cancellationToken);
                    message = "Сервер запущен.";
                    break;

                case "stop":
                    await _supervisor.StopAsync($"{actor}:{job.Name}", cancellationToken);
                    message = "Сервер остановлен.";
                    break;

                case "restart":
                    await _supervisor.RestartAsync($"{actor}:{job.Name}", cancellationToken);
                    message = "Сервер перезапущен.";
                    break;

                case "backup":
                    var result = await _backups.CreateAsync($"schedule:{job.Name}", cancellationToken);
                    success = result.Success;
                    message = result.Message;
                    break;

                case "command":
                    if (string.IsNullOrWhiteSpace(job.Payload))
                    {
                        throw new InvalidOperationException("Не задан текст команды.");
                    }

                    // Команда уходит моду через очередь трекера.
                    _commands.Enqueue("message", new Dictionary<string, string> { ["text"] = job.Payload });
                    message = $"Отправлено моду: {job.Payload}";
                    break;

                case "message":
                    if (string.IsNullOrWhiteSpace(job.Payload))
                    {
                        throw new InvalidOperationException("Не задан текст сообщения.");
                    }

                    // Сообщение всем игрокам. Основной путь — мод (ванильный
                    // RPC, работает и без BattlEye); запасной — RCON (say -1).
                    // Дважды не шлём: иначе игроки увидят текст два раза.
                    var bridge = RconBridgeHost.Current;
                    var viaMod = bridge is not null && bridge.IsModConnected(ServerId);

                    if (viaMod)
                    {
                        _commands.Enqueue("broadcast", new Dictionary<string, string> { ["text"] = job.Payload });
                        message = $"Сообщение отправлено (мод): {job.Payload}";
                    }
                    else if (bridge is not null &&
                             await bridge.TrySendAsync(ServerId, "say -1 " + job.Payload, cancellationToken))
                    {
                        message = $"Сообщение отправлено (RCON): {job.Payload}";
                    }
                    else
                    {
                        // Мод недоступен — ставим в очередь: уйдёт, как только
                        // появится связь.
                        _commands.Enqueue("broadcast", new Dictionary<string, string> { ["text"] = job.Payload });
                        message = $"Сообщение поставлено в очередь: {job.Payload}";
                    }

                    break;

                default:
                    throw new InvalidOperationException($"Неизвестный тип задачи: {job.Type}");
            }
        }
        catch (Exception ex)
        {
            success = false;
            message = ex.Message;
            _logger.LogWarning(ex, "[{Server}] Задача расписания «{Name}» завершилась с ошибкой.", _profile.Name, job.Name);
        }

        var execution = new JobExecution(job.Id, job.Name, job.Type, startedAt, success, message);

        lock (_gate)
        {
            _lastRun[job.Id] = DateTimeOffset.Now;
            _lockArmed.Remove(job.Id);
            _history.Enqueue(execution);
            while (_history.Count > 100)
            {
                _history.Dequeue();
            }
        }

        _supervisor.Console.Add("sys",
            $"Задача «{job.Name}» ({job.Type}): {(success ? "выполнена" : "ошибка")} — {message}");

        SaveState();
        return execution;
    }

    /// <summary>Состояние расписания хранится в папке сервера.</summary>
    private string StatePath => ServerPaths.StateFile(_profile.Server, "schedule.json");

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return;
            }

            var data = Json.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(StatePath));
            if (data is null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var (key, value) in data)
                {
                    _lastRun[key] = value;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось загрузить состояние расписания.", _profile.Name);
        }
    }

    private void SaveState()
    {
        try
        {
            Dictionary<string, DateTimeOffset> copy;
            lock (_gate)
            {
                copy = new Dictionary<string, DateTimeOffset>(_lastRun, StringComparer.OrdinalIgnoreCase);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath,
                JsonSerializer.Serialize(copy, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{Server}] Не удалось сохранить состояние расписания.", _profile.Name);
        }
    }
}
