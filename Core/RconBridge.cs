namespace DayZPulse.Core;

/// <summary>
/// Мост планировщика к RCON. Позволяет задачам расписания отправлять команды
/// серверу (сообщение игрокам, #lock/#unlock перед плановым перезапуском).
///
/// Реализацию (RconService) регистрирует AppBootstrap после сборки контейнера:
/// сам ScheduleRunner создаётся вместе с сервером и не получает RCON через DI.
/// </summary>
public interface IRconBridge
{
    /// <summary>Отправляет команду серверу. false — если RCON недоступен.</summary>
    Task<bool> TrySendAsync(string serverId, string command, CancellationToken cancellationToken);

    /// <summary>Связан ли мод DayZPulse с сервером (для выбора канала сообщения).</summary>
    bool IsModConnected(string serverId);
}

/// <summary>Точка доступа к мосту RCON для фоновых задач.</summary>
public static class RconBridgeHost
{
    public static IRconBridge? Current { get; set; }
}
