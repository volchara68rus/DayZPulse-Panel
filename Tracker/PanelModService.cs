using System.IO.Compression;
using System.Text.Json;
using DayZPulse.Core;
using DayZPulse.Infrastructure;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>Сведения о раздаче мода на сайте.</summary>
public sealed record PanelModManifest(
    string Version,
    string Updated,
    long Size,
    string Sha256,
    bool UpToDate,
    string? InstalledVersion);

/// <summary>Результат установки/обновления мода.</summary>
public sealed record PanelModInstallResult(bool Success, string? Version, string? Error);

/// <summary>
/// Скачивание и обновление собственного мода DayZPulse с официального сайта
/// (dayzpulse.ru): манифест <c>/download/mod-version.json</c>, архив
/// <c>/download/dayzpulse-mod.zip</c>. Панель сравнивает версии и раскладывает
/// папку <c>@DayZPulse</c> рядом с сервером, копирует ключи и пишет маркер версии.
/// </summary>
public sealed class PanelModService
{
    private const string DefaultBaseUrl = "https://dayzpulse.ru";
    private const string ManifestName = "mod-version.json";
    private const string ZipName = "dayzpulse-mod.zip";

    private static readonly string[] ModFolders = ["@DayZPulse"];

    // Папки прежних сборок: удаляем, чтобы не было дублей и конфликта классов.
    // Включая прежние раздельные аддоны (@DayZPulseCore/@DayZPulseAntiCheat):
    // они собирались в два PBO, теперь мод — один аддон DayZPulse.
    private static readonly string[] LegacyFolders =
        ["@PlayerTracker", "@AntiCheat", "@DayZPulseCore", "@DayZPulseAntiCheat"];

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private readonly ILogger<PanelModService> _logger;
    private readonly SettingsStore _settings;

    public PanelModService(ILogger<PanelModService> logger, SettingsStore settings)
    {
        _logger = logger;
        _settings = settings;
    }

    /// <summary>Базовый адрес сайта (можно переопределить в настройках).</summary>
    public string BaseUrl =>
        string.IsNullOrWhiteSpace(_settings.Current.Steam.PanelModBaseUrl)
            ? DefaultBaseUrl
            : _settings.Current.Steam.PanelModBaseUrl.TrimEnd('/');

    /// <summary>Идёт ли установка прямо сейчас.</summary>
    public bool Busy => Volatile.Read(ref _busy) != 0;

    private int _busy;

    /// <summary>Текущая фаза (для интерфейса).</summary>
    public string Phase { get; private set; } = "";

    /// <summary>Прогресс в процентах.</summary>
    public int Percent { get; private set; }

    // --------------------------------------------------------------- версии

    /// <summary>Тянет манифест с сайта и сравнивает с установленной версией.</summary>
    public async Task<PanelModManifest?> FetchManifestAsync(CancellationToken ct)
    {
        try
        {
            var url = $"{BaseUrl}/download/{ManifestName}?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var json = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var updated = root.TryGetProperty("updated", out var u) ? u.GetString() ?? "" : "";
            var size = root.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
            var sha = root.TryGetProperty("sha256", out var h) ? h.GetString() ?? "" : "";
            var installed = _settings.Current.Steam.PanelModVersion;

            return new PanelModManifest(
                version,
                updated,
                size,
                sha,
                InstalledVersion: installed,
                UpToDate: !string.IsNullOrEmpty(installed) &&
                          string.Equals(installed, version, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Не удалось получить манифест мода панели.");
            return null;
        }
    }

    /// <summary>Версия мода, установленного в конкретном сервере (из маркера).</summary>
    public static string? InstalledVersion(ServerProfile profile)
    {
        try
        {
            var path = MarkerPath(profile);
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Установлен ли мод в сервере (папка @DayZPulse с аддонами).</summary>
    public static bool IsInstalled(ServerProfile profile)
    {
        try
        {
            var root = Path.Combine(ServerPaths.WorkingDirectory(profile.Server), "@DayZPulse");
            return Directory.Exists(root) &&
                   Directory.EnumerateFiles(root, "*.pbo", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    }

    // ----------------------------------------------------------- установка

    /// <summary>Скачивает и раскладывает мод в конкретный сервер.</summary>
    public async Task<PanelModInstallResult> InstallAsync(ServerProfile profile, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return new PanelModInstallResult(false, null, "Установка уже идёт.");
        }

        Percent = 0;
        Phase = "Подготовка";

        var tmp = Path.Combine(Path.GetTempPath(), "dayzpulse-mod-" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tmp);
            var zipPath = Path.Combine(tmp, ZipName);

            Phase = "Скачивание мода";
            using (var response = await Http.GetAsync($"{BaseUrl}/download/{ZipName}?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}", ct))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(zipPath);
                await response.Content.CopyToAsync(file, ct);
            }

            Percent = 60;
            Phase = "Распаковка";

            var extract = Path.Combine(tmp, "extract");
            ExtractZipNormalized(zipPath, extract, ct);

            Percent = 80;
            Phase = "Раскладка по серверу";

            var deployed = Deploy(profile, extract);
            if (deployed == 0)
            {
                return new PanelModInstallResult(false, null, "В архиве не найдена папка @DayZPulse.");
            }

            var manifest = await FetchManifestAsync(ct);
            var version = manifest?.Version ?? "";

            WriteMarker(profile, version);

            // Глобальную версию обновляем, если мод установили как минимум один раз.
            _settings.Update(s =>
            {
                s.Steam.PanelModVersion = version;
                s.Steam.PanelModUpdatedAt = DateTimeOffset.Now;
            });

            Percent = 100;
            Phase = "Готово";
            _logger.LogInformation("[{Server}] Мод DayZPulse установлен (версия {Version}).", profile.Name, version);

            return new PanelModInstallResult(true, version, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось установить мод DayZPulse.");
            Phase = "Ошибка";
            return new PanelModInstallResult(false, null, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { /* занят */ }
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>Раскладывает содержимое архива в папку сервера.</summary>
    private int Deploy(ServerProfile profile, string extractRoot)
    {
        var target = ServerPaths.WorkingDirectory(profile.Server);

        // Сначала убеждаемся, что в архиве есть нужные папки мода: удалять
        // рабочие папки до проверки нельзя — при плохом архиве сервер остался
        // бы без мода, а старые уже были бы стёрты.
        var sources = new List<(string Folder, string Source)>();

        foreach (var folder in ModFolders)
        {
            var source = Path.Combine(extractRoot, folder);
            if (!Directory.Exists(source))
            {
                source = Directory.EnumerateDirectories(extractRoot, folder, SearchOption.AllDirectories)
                    .FirstOrDefault() ?? "";
            }

            if (!string.IsNullOrEmpty(source) && Directory.Exists(source))
            {
                sources.Add((folder, source));
            }
        }

        if (sources.Count == 0)
        {
            // Нечего раскладывать — прежние папки не трогаем.
            return 0;
        }

        // Убираем устаревшие папки прежних сборок (архив проверен выше).
        foreach (var legacy in LegacyFolders)
        {
            var path = Path.Combine(target, legacy);
            if (Directory.Exists(path))
            {
                try { Directory.Delete(path, recursive: true); } catch { /* занят */ }
            }
        }

        var deployed = 0;
        var keys = Path.Combine(target, "keys");
        Directory.CreateDirectory(keys);

        foreach (var (folder, source) in sources)
        {
            var folderTarget = Path.Combine(target, folder);

            // Полностью очищаем прежние аддоны: в Addons могли остаться PBO
            // прошлых сборок (DayZPulseCore.pbo, DayZPulseAntiCheat.pbo рядом с
            // новым единым DayZPulse.pbo). Движок грузит все PBO из Addons —
            // лишние привели бы к двойной компиляции модуля и дублям строк.
            var addons = Path.Combine(folderTarget, "Addons");
            if (Directory.Exists(addons))
            {
                try { Directory.Delete(addons, recursive: true); } catch { /* занят */ }
            }

            SyncDirectory(source, folderTarget);

            // Ключи подписи (.bikey) — в keys сервера.
            foreach (var key in Directory.GetFiles(source, "*.bikey", SearchOption.AllDirectories))
            {
                try { File.Copy(key, Path.Combine(keys, Path.GetFileName(key)), overwrite: true); } catch { /* занят */ }
            }

            deployed++;
        }

        return deployed;
    }

    private static void SyncDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var dest = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    /// <summary>
    /// Распаковывает zip, приводя разделители путей к текущей ОС. Архивы,
    /// собранные на Windows, могут хранить имена с обратными слэшами
    /// (<c>@DayZPulse\Addons\file.pbo</c>). Windows понимает такой разделитель
    /// прямо в имени, а Linux — нет: получился бы один файл с «мусорным» именем
    /// и без папки мода. Поэтому имена нормализуем вручную.
    /// </summary>
    private static void ExtractZipNormalized(string zipPath, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target);

        using var archive = ZipFile.OpenRead(zipPath);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // Каталог (имя заканчивается разделителем).
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = entry.FullName.Replace('\\', '/').TrimStart('/');

            // Защита от выхода за пределы каталога («zip slip»).
            var destination = Path.GetFullPath(Path.Combine(root, relative));
            if (!destination.StartsWith(root, StringComparison.Ordinal))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            using var source = entry.Open();
            using var output = File.Create(destination);
            source.CopyTo(output);
        }
    }

    private static string MarkerPath(ServerProfile profile) =>
        Path.Combine(ServerPaths.WorkingDirectory(profile.Server), "dayzpulse-mod.json");

    /// <summary>
    /// Удаляет мод из сервера: папку <c>@DayZPulse</c>, маркер версии и ключи
    /// подписи, которые положил наш мод. Файлы самого сервера и чужие моды не
    /// трогаем. Возвращает список того, что было удалено.
    /// </summary>
    public IReadOnlyList<string> Uninstall(ServerProfile profile)
    {
        var removed = new List<string>();
        var target = ServerPaths.WorkingDirectory(profile.Server);

        // Папка мода.
        foreach (var folder in ModFolders)
        {
            var path = Path.Combine(target, folder);
            if (Directory.Exists(path))
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                    removed.Add(folder);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[{Server}] Не удалось удалить папку мода {Folder}.", profile.Name, folder);
                }
            }
        }

        // Прежние сборки — на случай, если остались.
        foreach (var legacy in LegacyFolders)
        {
            var path = Path.Combine(target, legacy);
            if (Directory.Exists(path))
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                    removed.Add(legacy);
                }
                catch { /* занят */ }
            }
        }

        // Маркер версии.
        try
        {
            var marker = MarkerPath(profile);
            if (File.Exists(marker))
            {
                File.Delete(marker);
                removed.Add("dayzpulse-mod.json");
            }
        }
        catch { /* не критично */ }

        // Ключи подписи нашего мода (bikey кладёт наш же установщик).
        var keys = Path.Combine(target, "keys");
        if (Directory.Exists(keys))
        {
            foreach (var name in new[] { "dayzpulse.bikey", "DayZPulse.bikey" })
            {
                var key = Path.Combine(keys, name);
                try
                {
                    if (File.Exists(key))
                    {
                        File.Delete(key);
                        removed.Add("keys/" + name);
                    }
                }
                catch { /* занят */ }
            }
        }

        _logger.LogInformation("[{Server}] Мод DayZPulse удалён ({Count} элементов).", profile.Name, removed.Count);
        return removed;
    }

    private static void WriteMarker(ServerProfile profile, string version)
    {
        try
        {
            var json = JsonSerializer.Serialize(
                new { version, updatedAt = DateTimeOffset.Now },
                new JsonSerializerOptions { WriteIndented = true });

            File.WriteAllText(MarkerPath(profile), json, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // Маркер не критичен.
        }
    }
}
