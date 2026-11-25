using System.Text.Json;
using DayZPulse.Core;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>
/// Приём данных от клиентского лаунчера: сведения об игроке, его модах,
/// системе и результатах клиентских проверок. Складываются в ту же базу
/// трекера, что и остальные данные сервера, и показываются в панели.
/// </summary>
public static class LauncherTelemetry
{
    /// <summary>Разбирает и сохраняет отчёт лаунчера. Возвращает число записей.</summary>
    public static int Accept(ServerRuntime runtime, JsonElement body, DateTimeOffset now)
    {
        var rows = new List<LauncherReport>();

        // Один отчёт или массив отчётов (лаунчер может буферизовать офлайн).
        if (body.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in body.EnumerateArray())
            {
                if (Parse(element, now) is { } row) rows.Add(row);
            }
        }
        else if (Parse(body, now) is { } single)
        {
            rows.Add(single);
        }

        if (rows.Count == 0)
        {
            return 0;
        }

        // Пишем в базу сервера (та же, где события/нарушения).
        var database = runtime.LauncherDatabase;
        database?.AddLauncherReports(rows, runtime.Profile.Tracker.RetentionDays);

        // Сразу отмечаем игрока в «живой» базе: панель увидит его без лагов.
        foreach (var row in rows.Where(r => r.Action == "launch" || r.Action == "connect"))
        {
            MarkLauncherSession(runtime, row, now);
        }

        return rows.Count;
    }

    private static LauncherReport? Parse(JsonElement element, DateTimeOffset now)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string Str(string name) =>
            element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        return new LauncherReport
        {
            At = now,
            PlayerId = Str("id"),
            PlainId = Str("plainId"),
            Name = Str("name"),
            Action = Str("action"),
            LauncherVersion = Str("launcherVersion"),
            Ip = Str("ip"),
            Mods = element.TryGetProperty("mods", out var mods) ? mods.GetRawText() : "",
            System = element.TryGetProperty("system", out var sys) ? sys.GetRawText() : "",
            Checks = element.TryGetProperty("checks", out var checks) ? checks.GetRawText() : "",
            Raw = element.GetRawText()
        };
    }

    /// <summary>
    /// Запоминает «метку» входа через лаунчер: по ней мод (при режиме «только
    /// через лаунчер») решает, пускать ли игрока. Метка живёт ограниченное время.
    /// </summary>
    private static void MarkLauncherSession(ServerRuntime runtime, LauncherReport row, DateTimeOffset now)
    {
        var key = !string.IsNullOrWhiteSpace(row.PlayerId) ? row.PlayerId : row.PlainId;
        if (key.Length == 0)
        {
            return;
        }

        runtime.LauncherTickets.Set(key, now, row.Name);

        // Обновляем файл меток, который читает мод при входе игрока.
        var launcher = runtime.Profile.Launcher;
        if (launcher?.RequireLauncher == true)
        {
            LauncherService.WriteTickets(runtime.Profile,
                runtime.LauncherTickets.Active(now, launcher.LauncherTicketSeconds));
        }
    }
}
