using System.Collections.Concurrent;
using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>Отчёт клиентского лаунчера: вход, моды, система, результаты проверок.</summary>
public sealed class LauncherReport
{
    public DateTimeOffset At { get; set; }
    public string PlayerId { get; set; } = "";
    public string PlainId { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>launch | connect | disconnect | check | mods | system.</summary>
    public string Action { get; set; } = "";

    public string LauncherVersion { get; set; } = "";
    public string Ip { get; set; } = "";

    /// <summary>JSON-массив модов клиента.</summary>
    public string Mods { get; set; } = "";

    /// <summary>JSON-объект со сведениями о системе (HWID, железо).</summary>
    public string System { get; set; } = "";

    /// <summary>JSON-объект с результатами клиентских проверок.</summary>
    public string Checks { get; set; } = "";

    /// <summary>Сырой JSON отчёта (для диагностики).</summary>
    public string Raw { get; set; } = "";
}

/// <summary>
/// «Метки» входа через лаунчер: по ним серверный мод (в режиме «только через
/// лаунчер») решает, пускать ли игрока. Это фильтр, а не запрет на уровне
/// протокола DayZ: метка выдаётся лаунчеру и живёт ограниченное время.
/// </summary>
public sealed class LauncherTickets
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string Name)> _tickets =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Отмечает свежий вход через лаунчер для игрока.</summary>
    public void Set(string key, DateTimeOffset at, string name)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_gate)
        {
            _tickets[key] = (at, name ?? "");
        }
    }

    /// <summary>Есть ли свежая метка для игрока (не старше окна, секунд).</summary>
    public bool HasFresh(string key, int windowSeconds, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_tickets.TryGetValue(key, out var ticket))
            {
                return false;
            }

            return (now - ticket.At).TotalSeconds <= Math.Max(10, windowSeconds);
        }
    }

    /// <summary>Убирает старые метки (вызывается из общего цикла обслуживания).</summary>
    public void Prune(DateTimeOffset now, int windowSeconds)
    {
        lock (_gate)
        {
            var cutoff = now.AddSeconds(-Math.Max(60, windowSeconds * 4));
            foreach (var key in _tickets.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToArray())
            {
                _tickets.Remove(key);
            }
        }
    }

    /// <summary>Активные ключи (для записи файла, который читает мод).</summary>
    public IReadOnlyList<(string Key, string Name)> Active(DateTimeOffset now, int windowSeconds)
    {
        lock (_gate)
        {
            var window = TimeSpan.FromSeconds(Math.Max(10, windowSeconds));
            return _tickets
                .Where(kv => now - kv.Value.At <= window)
                .Select(kv => (kv.Key, kv.Value.Name))
                .ToArray();
        }
    }

    /// <summary>Сколько активных меток (для диагностики).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _tickets.Count;
            }
        }
    }
}
