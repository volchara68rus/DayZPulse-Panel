using Microsoft.Data.Sqlite;

namespace DayZPulse.Core;

/// <summary>
/// Небольшое хранилище «изменяемых моментов» сервера в SQLite: последние
/// запуски задач расписания и подобные отметки, которые часто перезаписываются.
///
/// Раньше это был JSON-файл <c>schedule.json</c>: он переписывался целиком, и
/// два писателя (таймер расписания и кнопка «Выполнить») могли затереть правки
/// друг друга. В базе запись атомарная и точечная — по ключу, а чтение не
/// тянет весь файл. Файл лежит в папке данных сервера, поэтому удаление
/// сервера убирает и его состояние.
/// </summary>
public sealed class ServerStateStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public ServerStateStore(string path)
    {
        _path = path;
    }

    /// <summary>Путь к файлу базы (для журнала и интерфейса).</summary>
    public string Path => _path;

    /// <summary>Открывает соединение и создаёт схему при первом обращении.</summary>
    private SqliteConnection Open()
    {
        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());

        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS state (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL DEFAULT ''
            );
            """;
        command.ExecuteNonQuery();

        return connection;
    }

    /// <summary>Записывает значение по ключу (вставка или обновление).</summary>
    public void Set(string key, string value)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO state (key, value) VALUES ($k, $v) " +
                "ON CONFLICT(key) DO UPDATE SET value = $v;";
            command.Parameters.AddWithValue("$k", key);
            command.Parameters.AddWithValue("$v", value ?? "");
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Читает значение по ключу или null.</summary>
    public string? Get(string key)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM state WHERE key = $k;";
            command.Parameters.AddWithValue("$k", key);
            return command.ExecuteScalar() as string;
        }
    }

    /// <summary>Удаляет ключ.</summary>
    public void Remove(string key)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM state WHERE key = $k;";
            command.Parameters.AddWithValue("$k", key);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Все пары «ключ → значение», у которых ключ начинается с префикса.</summary>
    public IReadOnlyDictionary<string, string> All(string prefix)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT key, value FROM state WHERE key LIKE $p;";
            command.Parameters.AddWithValue("$p", prefix.Replace("%", "").Replace("_", "") + "%");

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
        }

        return result;
    }
}
