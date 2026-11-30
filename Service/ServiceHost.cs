namespace DayZPulse.Service;

/// <summary>
/// Имя службы панели, общее для Windows (SCM) и Linux (systemd). Отдельный
/// статический класс — чтобы код, которому нужна лишь строка имени (журнал,
/// скрипты), не зависел от конкретной реализации <see cref="IServiceManager"/>.
/// </summary>
public static class ServiceHost
{
    /// <summary>Имя службы Windows / юнита systemd без суффикса <c>.service</c>.</summary>
    public const string Name = "DayZPulse";

    /// <summary>Человекочитаемое название для интерфейса.</summary>
    public const string DisplayName = "DayZPulse — панель управления игровым сервером";

    /// <summary>Описание службы.</summary>
    public const string Description =
        "Запускает локальный веб-интерфейс для управления игровым сервером и следит за его процессом.";

    /// <summary>
    /// Запущен ли текущий процесс как системная служба (Windows SCM или
    /// systemd без интерактивной консоли). Нужно помощнику самообновления.
    /// </summary>
    public static bool IsServiceHost()
    {
#if WINDOWS
        return WindowsServiceManager.IsWindowsServiceHost();
#else
        return !Environment.UserInteractive;
#endif
    }
}
