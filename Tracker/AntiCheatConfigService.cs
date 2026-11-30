using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>
/// Настройки серверного аддона @DayZPulseAntiCheat: чтение и запись
/// <c>profiles/DayZPulseAntiCheat/config.json</c>.
///
/// Схема повторяет AC_ConfigData из мода: значения по умолчанию совпадают,
/// поэтому поля с описаниями можно показывать в панели как есть. Адрес панели,
/// токен и идентификатор сервера контролирует сама панель — их не трогаем при
/// сохранении (см. ModConfigWriter.WriteAntiCheatConfig).
/// </summary>
public static class AntiCheatConfigService
{
    /// <summary>Поле, которым управляет панель (не редактируется вручную).</summary>
    private static readonly HashSet<string> PanelOwned = new(StringComparer.Ordinal)
    {
        "HTTP_URL", "API_TOKEN", "SERVER_ID"
    };

    /// <summary>Описание одного поля конфига античита для интерфейса.</summary>
    public sealed record Field(string Key, string Label, string Desc, FieldKind Kind,
        string Group, double? Min = null, double? Max = null, string[]? Options = null);

    /// <summary>Схема всех настраиваемых полей с описаниями (порядок — как в моде).</summary>
    public static readonly Field[] Schema =
    [
        // --- Общее ---
        new("ENABLED", "Античит включён", "Главный выключатель аддона. Выключенный античит не проверяет ничего и не пишет нарушения.", FieldKind.Bool, "Общее"),
        new("ENFORCEMENT", "Режим наказаний", "0 — только запись в журнал, 1 — кик при достижении порога, 2 — бан и кик.", FieldKind.Select, "Общее", Options: ["0|Только журнал", "1|Кик", "2|Бан и кик"]),
        new("KICK_POINTS", "Порог кика, очки", "Сколько очков нарушений накопить игроку, чтобы его кикнуло (при режиме 1 или 2).", FieldKind.Int, "Общее", 1, 1000),
        new("BAN_POINTS", "Порог бана, очки", "Сколько очков накопить, чтобы игрока забанить (только при режиме 2).", FieldKind.Int, "Общее", 1, 10000),
        new("POINT_WINDOW_MS", "Окно накопления очков, мс", "Через сколько миллисекунд без нарушений накопленные очки сбрасываются.", FieldKind.Int, "Общее", 1000, 86400000),
        new("VIOLATION_COOLDOWN_MS", "Пауза между срабатываниями, мс", "Не повторять одно и то же нарушение чаще, чем раз в это время — защита от спама в журнале.", FieldKind.Int, "Общее", 0, 600000),
        new("STATE_TTL_MS", "Хранить состояние игрока, мс", "Сколько помнить очки и статистику ушедшего игрока (переживает переподключение).", FieldKind.Int, "Общее", 10000, 86400000),
        new("STARTUP_GRACE_MS", "Льготный период при входе, мс", "Первое время после подключения проверки движения не применяются (загрузка, телепорт спавна).", FieldKind.Int, "Общее", 0, 600000),
        new("RESPAWN_GRACE_MS", "Льготный период после респавна, мс", "Пауза проверок после возрождения — персонаж появляется в случайной точке.", FieldKind.Int, "Общее", 0, 600000),

        // --- Движение ---
        new("CHECK_MOVEMENT", "Проверять движение", "Ловить телепорты, бег быстрее возможного, полёт и нахождение под землёй.", FieldKind.Bool, "Движение"),
        new("CHECK_INTERVAL_MS", "Частота проверок движения, мс", "Как часто сверять позицию игрока. Меньше — точнее, но дороже для сервера.", FieldKind.Int, "Движение", 100, 10000),
        new("MAX_HORIZONTAL_SPEED", "Максимальная скорость, м/с", "Порог горизонтальной скорости. Бег DayZ даёт ~6–8 м/с; ставится с запасом.", FieldKind.Float, "Движение", 1, 200),
        new("MAX_UP_SPEED", "Максимальная скорость вверх, м/с", "Порог вертикальной скорости — выше значит полёт (прыжок кратковременный).", FieldKind.Float, "Движение", 1, 200),
        new("TELEPORT_DISTANCE", "Порог телепорта, м", "Скачок на такое расстояние быстрее TELEPORT_SPEED считается телепортом.", FieldKind.Float, "Движение", 1, 10000),
        new("TELEPORT_SPEED", "Скорость телепорта, м/с", "Скорость, выше которой большой скачок считается телепортом.", FieldKind.Float, "Движение", 1, 10000),
        new("SPEED_STRIKES", "Срабатываний до нарушения", "Сколько подряд проверок с превышением скорости нужно, чтобы засчитать нарушение (сглаживает лаги).", FieldKind.Int, "Движение", 1, 50),
        new("CHECK_UNDERGROUND", "Проверять нахождение под землёй", "Сообщать, если игрок оказался ниже поверхности (базы под полом).", FieldKind.Bool, "Движение"),
        new("MAX_UNDERGROUND_DEPTH", "Глубина под землёй, м", "Насколько ниже поверхности считать нарушением.", FieldKind.Float, "Движение", 0, 500),
        new("REVERT_TELEPORT", "Возвращать при телепорте", "Откатывать игрока к последней безопасной позиции при обнаружении телепорта.", FieldKind.Bool, "Движение"),

        // --- Бой ---
        new("CHECK_COMBAT", "Проверять бой", "Ловить попадания и убийства с невозможной дистанции, без оружия, сквозь стены.", FieldKind.Bool, "Бой"),
        new("MAX_MELEE_HIT_DISTANCE", "Дальность удара в ближнем бою, м", "Порог дистанции рукопашной атаки.", FieldKind.Float, "Бой", 1, 100),
        new("MAX_FIREARM_HIT_DISTANCE", "Дальность выстрела, м", "Максимальная разумная дистанция попадания из огнестрела.", FieldKind.Float, "Бой", 1, 10000),
        new("MAX_KILL_DISTANCE", "Дальность убийства, м", "Максимальная разумная дистанция убийства.", FieldKind.Float, "Бой", 1, 10000),
        new("HIT_WINDOW_MS", "Окно частоты попаданий, мс", "За какое время считать число попаданий для проверки на аим.", FieldKind.Int, "Бой", 1000, 600000),
        new("MAX_HITS_PER_WINDOW", "Максимум попаданий за окно", "Больше этого числа попаданий за окно — подозрение на аим.", FieldKind.Int, "Бой", 1, 100000),
        new("KILL_WINDOW_MS", "Окно частоты убийств, мс", "За какое время считать число убийств.", FieldKind.Int, "Бой", 1000, 600000),
        new("MAX_KILLS_PER_WINDOW", "Максимум убийств за окно", "Больше этого числа убийств за окно — подозрение.", FieldKind.Int, "Бой", 1, 10000),
        new("CHECK_WEAPON_IN_HANDS", "Проверять оружие в руках", "Сообщать, если попадание нанесено без оружия в руках.", FieldKind.Bool, "Бой"),
        new("CHECK_DEAD_ATTACKER", "Проверять мёртвого атакующего", "Сообщать, если урон нанёс мёртвый или без сознания игрок.", FieldKind.Bool, "Бой"),
        new("CHECK_LINE_OF_SIGHT", "Проверять прострелы сквозь стены", "Дорогая проверка трассировкой: попадание через стену. По умолчанию выключена.", FieldKind.Bool, "Бой"),

        // --- Очки за нарушения ---
        new("POINTS_SPEED", "Очки: превышение скорости", "Сколько очков начислять за нарушение скорости.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_FLY", "Очки: полёт", "Сколько очков начислять за полёт.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_TELEPORT", "Очки: телепорт", "Сколько очков начислять за телепорт.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_UNDERGROUND", "Очки: под землёй", "Сколько очков начислять за нахождение под землёй.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_HIT_DISTANCE", "Очки: попадание с дистанции", "Сколько очков начислять за попадание с невозможной дистанции.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_DEAD_ATTACKER", "Очки: мёртвый атакующий", "Сколько очков начислять за урон от мёртвого игрока.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_NO_WEAPON", "Очки: без оружия", "Сколько очков начислять за попадание без оружия.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_WALLBANG", "Очки: сквозь стену", "Сколько очков начислять за прострел сквозь стену.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_HIT_RATE", "Очки: частота попаданий", "Сколько очков начислять при превышении частоты попаданий.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_KILL_DISTANCE", "Очки: дистанция убийства", "Сколько очков начислять за убийство с невозможной дистанции.", FieldKind.Int, "Очки за нарушения", 0, 1000),
        new("POINTS_KILL_RATE", "Очки: частота убийств", "Сколько очков начислять при превышении частоты убийств.", FieldKind.Int, "Очки за нарушения", 0, 1000),

        // --- Списки и журнал ---
        new("RELOAD_LISTS_MS", "Перечитывать списки, мс", "Как часто перечитывать bans.txt и whitelist.txt из профилей.", FieldKind.Int, "Списки и журнал", 1000, 3600000),
        new("COMMAND_INTERVAL_MS", "Опрос команд панели, мс", "Как часто античит проверяет файл команд от панели.", FieldKind.Int, "Списки и журнал", 500, 60000),
        new("LOG_TO_FILE", "Писать нарушения в файл", "Журнал violations.log в профилях античита.", FieldKind.Bool, "Списки и журнал"),
        new("LOG_TO_CONSOLE", "Писать нарушения в консоль", "Показывать нарушения в консоли сервера (RPT).", FieldKind.Bool, "Списки и журнал"),
        new("LOG_CONNECTS", "Писать вход/выход игроков", "Дополнительно журналировать подключения и отключения.", FieldKind.Bool, "Списки и журнал"),
        new("BAN_BY_PLAIN_ID", "Банить по SteamID64", "Хранить бан по стабильному SteamID64, а не по внутреннему id DayZ.", FieldKind.Bool, "Списки и журнал"),

        // --- Отправка нарушений в панель ---
        new("HTTP_INTERVAL_MS", "Интервал отправки в панель, мс", "Как часто пачка нарушений уходит в панель (по HTTP на localhost).", FieldKind.Int, "Отправка в панель", 1000, 600000),
        new("HTTP_MAX_BATCH", "Максимум нарушений в пачке", "Сколько нарушений отправлять за один запрос.", FieldKind.Int, "Отправка в панель", 1, 1000),
        new("HTTP_QUEUE_LIMIT", "Очередь отправки", "Сколько нарушений держать в очереди при недоступности панели.", FieldKind.Int, "Отправка в панель", 1, 100000)
    ];

    /// <summary>Значения по умолчанию (совпадают с AC_ConfigData в моде).</summary>
    public static readonly Dictionary<string, object> Defaults = new()
    {
        ["ENABLED"] = true,
        ["ENFORCEMENT"] = 1,
        ["KICK_POINTS"] = 60,
        ["BAN_POINTS"] = 150,
        ["POINT_WINDOW_MS"] = 300000,
        ["VIOLATION_COOLDOWN_MS"] = 5000,
        ["STATE_TTL_MS"] = 900000,
        ["STARTUP_GRACE_MS"] = 20000,
        ["RESPAWN_GRACE_MS"] = 10000,
        ["CHECK_MOVEMENT"] = true,
        ["CHECK_INTERVAL_MS"] = 1000,
        ["MAX_HORIZONTAL_SPEED"] = 12.0,
        ["MAX_UP_SPEED"] = 10.0,
        ["TELEPORT_DISTANCE"] = 40.0,
        ["TELEPORT_SPEED"] = 30.0,
        ["SPEED_STRIKES"] = 3,
        ["CHECK_UNDERGROUND"] = true,
        ["MAX_UNDERGROUND_DEPTH"] = 30.0,
        ["REVERT_TELEPORT"] = false,
        ["CHECK_COMBAT"] = true,
        ["MAX_MELEE_HIT_DISTANCE"] = 5.0,
        ["MAX_FIREARM_HIT_DISTANCE"] = 1500.0,
        ["MAX_KILL_DISTANCE"] = 1500.0,
        ["HIT_WINDOW_MS"] = 10000,
        ["MAX_HITS_PER_WINDOW"] = 250,
        ["KILL_WINDOW_MS"] = 10000,
        ["MAX_KILLS_PER_WINDOW"] = 10,
        ["CHECK_WEAPON_IN_HANDS"] = true,
        ["CHECK_DEAD_ATTACKER"] = true,
        ["CHECK_LINE_OF_SIGHT"] = false,
        ["POINTS_SPEED"] = 10,
        ["POINTS_FLY"] = 15,
        ["POINTS_TELEPORT"] = 10,
        ["POINTS_UNDERGROUND"] = 20,
        ["POINTS_HIT_DISTANCE"] = 20,
        ["POINTS_DEAD_ATTACKER"] = 25,
        ["POINTS_NO_WEAPON"] = 15,
        ["POINTS_WALLBANG"] = 20,
        ["POINTS_HIT_RATE"] = 15,
        ["POINTS_KILL_DISTANCE"] = 15,
        ["POINTS_KILL_RATE"] = 10,
        ["RELOAD_LISTS_MS"] = 60000,
        ["COMMAND_INTERVAL_MS"] = 5000,
        ["LOG_TO_FILE"] = true,
        ["LOG_TO_CONSOLE"] = true,
        ["LOG_CONNECTS"] = false,
        ["BAN_BY_PLAIN_ID"] = true,
        ["HTTP_INTERVAL_MS"] = 10000,
        ["HTTP_MAX_BATCH"] = 50,
        ["HTTP_QUEUE_LIMIT"] = 1000
    };

    private static string PathFor(ServerProfile profile) =>
        Path.Combine(ModConfigWriter.ProfilesRoot(profile), "DayZPulseAntiCheat", "config.json");

    /// <summary>Установлен ли аддон античита на сервере.</summary>
    public static bool IsInstalled(ServerProfile profile)
    {
        try
        {
            var working = ServerPaths.WorkingDirectory(profile.Server);
            return File.Exists(PathFor(profile)) ||
                   Directory.Exists(Path.Combine(working, "@DayZPulseAntiCheat")) ||
                   Directory.Exists(Path.Combine(working, "@DayZPulse"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Прочитанные значения (панельные поля отфильтрованы).</summary>
    public static Dictionary<string, object> Read(ServerProfile profile)
    {
        var result = new Dictionary<string, object>(Defaults, StringComparer.Ordinal);

        try
        {
            var path = PathFor(profile);
            if (!File.Exists(path))
            {
                return result;
            }

            var existing = Infrastructure.Json.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                File.ReadAllText(path));

            if (existing is null)
            {
                return result;
            }

            foreach (var (key, value) in existing)
            {
                if (PanelOwned.Contains(key) || !result.ContainsKey(key))
                {
                    continue;
                }

                result[key] = value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.Number => value.GetDouble(),
                    System.Text.Json.JsonValueKind.True => true,
                    System.Text.Json.JsonValueKind.False => false,
                    System.Text.Json.JsonValueKind.String => value.GetString() ?? "",
                    _ => result[key]
                };
            }
        }
        catch
        {
            // Повреждённый файл — показываем умолчания.
        }

        return result;
    }

    /// <summary>
    /// Сохраняет значения в config.json, не трогая панельные поля (адрес, токен,
    /// id). Возвращает текст ошибки или null.
    /// </summary>
    public static string? Save(ServerProfile profile, IReadOnlyDictionary<string, object?> values)
    {
        try
        {
            var path = PathFor(profile);

            // Основой берём существующий файл, чтобы не потерять панельные поля.
            var config = new Dictionary<string, object>();

            if (File.Exists(path))
            {
                var existing = Infrastructure.Json.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
                    File.ReadAllText(path));

                if (existing is not null)
                {
                    foreach (var (key, value) in existing)
                    {
                        config[key] = value.ValueKind switch
                        {
                            System.Text.Json.JsonValueKind.Number => value.GetDouble(),
                            System.Text.Json.JsonValueKind.True => true,
                            System.Text.Json.JsonValueKind.False => false,
                            System.Text.Json.JsonValueKind.String => value.GetString() ?? "",
                            _ => ""
                        };
                    }
                }
            }

            // Применяем только известные схеме поля (защита от мусора).
            var allowed = Schema.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            foreach (var (key, value) in values)
            {
                if (!allowed.Contains(key) || value is null)
                {
                    continue;
                }

                config[key] = Coerce(key, value);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, Infrastructure.Json.Serialize(config));
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Приводит значение к типу поля схемы.</summary>
    private static object Coerce(string key, object value)
    {
        var field = Schema.First(f => f.Key == key);
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";

        return field.Kind switch
        {
            FieldKind.Bool => text is "true" or "1" or "True" || (value is bool b && b),
            FieldKind.Int => int.TryParse(text, out var i) ? i : 0,
            FieldKind.Float => double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0d,
            _ => text
        };
    }

    /// <summary>Схема для интерфейса: поле + текущее значение + признак панельного.</summary>
    public static object Describe(ServerProfile profile)
    {
        var values = Read(profile);

        return Schema.Select(f => new
        {
            key = f.Key,
            label = f.Label,
            desc = f.Desc,
            kind = f.Kind.ToString().ToLowerInvariant(),
            group = f.Group,
            min = f.Min,
            max = f.Max,
            options = f.Options,
            value = values.TryGetValue(f.Key, out var v) ? v : null
        });
    }
}
