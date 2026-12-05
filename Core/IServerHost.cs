namespace DayZPulse.Core;

/// <summary>
/// Хост игрового сервера: способ запускать/останавливать сервер так, чтобы он
/// НЕ зависел от панели. Панель может перезапускаться и обновляться — сервер
/// продолжает работать, а панель лишь подключается к нему и читает его вывод.
///
/// Реализации: <see cref="SystemdServerUnit"/> (Linux — отдельный юнит systemd)
/// и <see cref="WindowsServerHost"/> (Windows — отдельный отсоединённый процесс
/// с выводом в файл). Панель не владеет процессом ни в одном случае.
/// </summary>
public interface IServerHost
{
    /// <summary>Файл, куда сервер пишет свой вывод (панель читает его как консоль).</summary>
    string LogPath { get; }

    /// <summary>Есть ли хост на диске (для Linux — файл юнита).</summary>
    bool Exists { get; }

    /// <summary>
    /// Сам ли хост перезапускает сервер после сбоя. В Linux это делает systemd
    /// (<c>Restart=on-failure</c>) — панель тогда НЕ должна вмешиваться, иначе
    /// две системы перезапуска конфликтуют («Сервер уже запущен»). В Windows
    /// внешнего супервизора нет, поэтому перезапуск планирует панель.
    /// </summary>
    bool ManagesRestart { get; }

    /// <summary>Подготовить хост по текущим настройкам (для Linux — записать юнит).</summary>
    Task EnsureInstalledAsync(CancellationToken ct);

    /// <summary>Сбросить счётчик сбоев (для Linux — systemctl reset-failed).</summary>
    Task ResetFailedAsync(CancellationToken ct);

    /// <summary>Запустить сервер. Возвращает PID, если известен.</summary>
    Task<int?> StartAsync(CancellationToken ct);

    /// <summary>Остановить сервер (хост пришлёт сигнал и, при упорстве, добьёт).</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>Активен ли сервер (работает).</summary>
    Task<bool> IsActiveAsync(CancellationToken ct);

    /// <summary>PID основного процесса сервера (для метрик).</summary>
    Task<int?> MainPidAsync(CancellationToken ct);

    /// <summary>Реальное время старта сервера (для корректного аптайма).</summary>
    Task<DateTimeOffset?> StartTimeAsync(CancellationToken ct);

    /// <summary>Удалить хост и остановить сервер (при удалении сервера из панели).</summary>
    Task RemoveAsync(CancellationToken ct);
}
