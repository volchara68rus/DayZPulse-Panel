namespace DayZPulse.Service;

/// <summary>
/// Состояние системной службы панели — общий вид для Windows (SCM) и Linux
/// (systemd). Интерфейс различается текстом полей, поэтому значения готовятся
/// каждой реализацией отдельно.
/// </summary>
public sealed record ServiceStatusInfo(
    bool Installed,
    string Name,
    string DisplayName,
    string State,
    string StartMode,
    string? ExecutablePath,
    bool IsElevated);

/// <summary>
/// Управление системной службой панели. В Windows это служба SCM, в Linux —
/// юнит systemd. Позволяет общей логике (веб-API, жизненный цикл) не зависеть
/// от конкретной ОС.
/// </summary>
public interface IServiceManager
{
    /// <summary>Имя службы/юнита без суффикса: <c>DayZPulse</c>.</summary>
    string ServiceName { get; }

    /// <summary>Человекочитаемое название для интерфейса.</summary>
    string DisplayName { get; }

    /// <summary>Текущее состояние службы.</summary>
    ServiceStatusInfo GetStatus();

    /// <summary>Установить службу (в Linux перезаписывает юнит и делает daemon-reload).</summary>
    Task<string> InstallAsync(string? arguments, CancellationToken cancellationToken);

    /// <summary>Удалить службу.</summary>
    Task<string> UninstallAsync(CancellationToken cancellationToken);

    /// <summary>Запустить службу.</summary>
    Task<string> StartAsync(CancellationToken cancellationToken);

    /// <summary>Остановить службу.</summary>
    Task<string> StopAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Запланировать перезапуск текущего процесса службы после его завершения.
    /// В Windows — ожидание STOPPED и <c>sc start</c>, в Linux — <c>systemctl restart</c>.
    /// </summary>
    void ScheduleRestart();
}
