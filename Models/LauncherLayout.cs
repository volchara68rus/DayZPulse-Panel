namespace DayZPulse.Models;

/// <summary>
/// Раскладка интерфейса лаунчера: экраны и блоки на них. Панель — графический
/// конструктор, который её пишет; лаунчер рисует окно по этому описанию.
/// Блоки обладают «зашитым» поведением (список серверов, магазин и т.д.),
/// владелец лишь расставляет их и настраивает свойства.
/// </summary>
public sealed class LauncherLayout
{
    public int Width { get; set; } = 980;
    public int Height { get; set; } = 664;

    public List<LauncherScreen> Screens { get; set; } = [];
}

/// <summary>Экран (пункт меню слева) и его блоки.</summary>
public sealed class LauncherScreen
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Icon { get; set; } = "";
    public List<LauncherBlock> Blocks { get; set; } = [];
}

/// <summary>Один блок на экране. Тип задаёт «зашитое» поведение.</summary>
public sealed class LauncherBlock
{
    public string Id { get; set; } = System.Guid.NewGuid().ToString("n");

    /// <summary>
    /// header | serverList | news | shop | support | checks | settings |
    /// serverPanel | text | image | button | spacer
    /// </summary>
    public string Type { get; set; } = "";

    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = 300;
    public int H { get; set; } = 120;

    /// <summary>Свойства блока (заголовок, вид, ссылка и т.п.).</summary>
    public Dictionary<string, string> Props { get; set; } = [];
}

/// <summary>Описание типа блока для палитры конструктора.</summary>
public static class LauncherBlockCatalog
{
    /// <summary>Все типы блоков: id, название, иконка, размер по умолчанию.</summary>
    public static readonly (string Type, string Title, string Icon, int W, int H)[] All =
    [
        ("header", "Шапка (лого, название)", "▤", 940, 56),
        ("serverList", "Список серверов", "🖧", 940, 480),
        ("news", "Новости", "📰", 460, 260),
        ("shop", "Магазин", "🛒", 940, 480),
        ("support", "Поддержка", "☎", 940, 420),
        ("checks", "Обновление файлов", "⭳", 940, 420),
        ("settings", "Настройки", "⚙", 940, 420),
        ("serverPanel", "Панель сервера (онлайн)", "📊", 300, 120),
        ("text", "Текст", "T", 300, 60),
        ("image", "Картинка", "🖼", 300, 180),
        ("button", "Кнопка", "🔘", 200, 44),
        ("spacer", "Отступ (пусто)", "▭", 940, 24)
    ];

    /// <summary>Название типа блока (для списка/подсказок).</summary>
    public static string Title(string type) =>
        All.FirstOrDefault(b => b.Type == type).Title ?? type;
}
