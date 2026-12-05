using System.Security.Cryptography;
using System.Text.Json;
using DayZPulse.Infrastructure;
using DayZPulse.Models;

namespace DayZPulse.Web;

/// <summary>Файл в раздаче панели: путь относительно каталога установки.</summary>
public sealed record PanelFileInfo(string Path, long Size, string Sha256);

/// <summary>Манифест обновления панели (только файлы программы, без wwwroot).</summary>
public sealed record PanelArchive(long Size, string Sha256);

public sealed record PanelManifest(
    string Version,
    string Updated,
    IReadOnlyList<PanelFileInfo> Files,
    PanelArchive? Archive);

/// <summary>Состояние обновления панели для интерфейса.</summary>
public sealed record PanelUpdateState(
    string InstalledVersion,
    string? RemoteVersion,
    string? Updated,
    bool Available,
    bool UpToDate,
    bool Writable,
    int ChangedFiles,
    long DownloadSize,
    bool Busy,
    int Percent,
    string Phase);

/// <summary>Результат установки обновления панели.</summary>
public sealed record PanelInstallResult(bool Success, string? Version, string? Error, bool Restart = false);

/// <summary>
/// Обновление самой панели — и файлов программы, и веб-части (<c>wwwroot</c>) —
/// по изменённым файлам, без установщика. Это единый механизм: отдельного
/// обновления веб-части больше нет (раньше два пути правили одни файлы).
///
/// Как это работает:
///   1) читаем манифест <c>panel-files.json</c> и сравниваем хеши файлов с
///      текущими;
///   2) качаем только изменившиеся (обычно это <c>DayZPulse.dll</c> и пара
///      служебных — единицы мегабайт), сверяя контрольные суммы;
///   3) файлы веб-части раскладываем сразу в каталог данных — они не заняты
///      процессом и применяются без перезапуска; файлы программы ставит
///      помощник после остановки панели (они заняты, пока процесс жив).
///
/// Файлы раздаются по одному: <c>/download/panel/&lt;путь&gt;</c>.
/// </summary>
public sealed class PanelUpdateService
{
    private const string DefaultBaseUrl = "https://dayzpulse.ru";

    // Обновление различается по платформам: Windows-сборка и Linux-сборка —
    // это разные файлы (DayZPulse.exe/.dll против DayZPulse + рантайм). Раньше
    // манифест был один, и Linux-панель по ошибке тянула Windows-файлы.
    private static string ManifestName =>
        Platform.PlatformInfo.IsWindows ? "panel-files.json" : "panel-files-linux.json";

    private static string ZipName =>
        Platform.PlatformInfo.IsWindows ? "dayzpulse-panel.zip" : "dayzpulse-panel-linux.zip";

    /// <summary>Каталог файлов обновления на сайте (свой для платформы).</summary>
    private static string PanelDirectory =>
        Platform.PlatformInfo.IsWindows ? "panel" : "panel-linux";

    /// <summary>
    /// Порог, после которого выгоднее скачать сжатый архив, а не отдельные
    /// файлы: типовое обновление меняет несколько мегабайт, а архив (~58 МБ)
    /// нужен только при крупных переходах (например, со старой однофайловой сборки).
    /// </summary>
    private const long ArchiveThreshold = 8 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    private readonly ILogger<PanelUpdateService> _logger;
    private readonly SettingsStore _settings;
    private readonly Hosting.AppLifecycle _lifecycle;

    public PanelUpdateService(ILogger<PanelUpdateService> logger, SettingsStore settings,
        Hosting.AppLifecycle lifecycle)
    {
        _logger = logger;
        _settings = settings;
        _lifecycle = lifecycle;
    }

    /// <summary>Базовый адрес сайта: тот же, что и для веб-части и мода.</summary>
    public string BaseUrl =>
        string.IsNullOrWhiteSpace(_settings.Current.Steam.PanelModBaseUrl)
            ? DefaultBaseUrl
            : _settings.Current.Steam.PanelModBaseUrl.TrimEnd('/');

    private int _busy;

    public bool Busy => Volatile.Read(ref _busy) != 0;
    public string Phase { get; private set; } = "";
    public int Percent { get; private set; }

    // Кэш состояния обновления: сводку запрашивают при каждой загрузке
    // страницы, а полная проверка (манифест + хеши) дорогая.
    private readonly object _cacheGate = new();
    private PanelUpdateState? _cached;
    private DateTimeOffset _cachedAt;
    private static readonly TimeSpan StateTtl = TimeSpan.FromMinutes(10);

    /// <summary>Версия установленной панели (из сборки).</summary>
    public string InstalledVersion =>
        typeof(PanelUpdateService).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>Каталог установки панели (рядом с исполняемым файлом).</summary>
    public static string InstallDirectory => AppContext.BaseDirectory;

    /// <summary>Каталог-заготовка с новыми файлами панели.</summary>
    public static string StagingDirectory => Path.Combine(AppPaths.DataRoot, "update", "staging");

    /// <summary>Можно ли писать в каталог установки (иначе нужен установщик).</summary>
    public static bool CanWriteInstall()
    {
        try
        {
            var probe = Path.Combine(InstallDirectory, $".write-probe-{Guid.NewGuid():n}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------- проверка

    public async Task<PanelManifest?> FetchManifestAsync(CancellationToken ct)
    {
        try
        {
            // Сайт за Cloudflare: он кеширует загрузки на часы, поэтому к
            // адресу добавляем нестабильный параметр — иначе манифест мог бы
            // подолгу отдаваться из кеша и обновление «не находилось».
            var bust = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var json = await Http.GetStringAsync($"{BaseUrl}/download/{ManifestName}?v={bust}", ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var updated = root.TryGetProperty("updated", out var u) ? u.GetString() ?? "" : "";

            var files = new List<PanelFileInfo>();
            if (root.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    files.Add(new PanelFileInfo(
                        item.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
                        item.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : 0,
                        item.TryGetProperty("sha256", out var h) ? h.GetString() ?? "" : ""));
                }
            }

            PanelArchive? archive = null;
            if (root.TryGetProperty("archive", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                archive = new PanelArchive(
                    a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var asize) ? asize : 0,
                    a.TryGetProperty("sha256", out var ah) ? ah.GetString() ?? "" : "");
            }

            return new PanelManifest(version, updated, files, archive);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Не удалось получить манифест обновления панели.");
            return null;
        }
    }

    /// <summary>Относится ли файл манифеста к веб-части (обновляется без перезапуска).</summary>
    private static bool IsWebFile(string path) =>
        path.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Где лежит актуальная копия файла: обновлённая веб-часть (каталог данных)
    /// имеет приоритет над встроенной рядом с программой — как и при отдаче
    /// статики. Для файлов программы это просто каталог установки.
    /// </summary>
    private static string? ResolveCurrentPath(string rel)
    {
        var normalized = rel.Replace('\\', '/');

        if (IsWebFile(normalized))
        {
            // В каталоге данных wwwroot лежит БЕЗ префикса «wwwroot/».
            var inside = normalized["wwwroot/".Length..];
            var overridePath = SafePath(AppPaths.WebUiOverride, inside);
            if (overridePath is not null && File.Exists(overridePath))
            {
                return overridePath;
            }

            return SafePath(AppPaths.EmbeddedWebRoot, inside);
        }

        return SafePath(InstallDirectory, normalized);
    }

    /// <summary>Файлы манифеста, которых нет локально или у которых другой хеш.</summary>
    public static IReadOnlyList<PanelFileInfo> ChangedFiles(PanelManifest manifest)
    {
        var result = new List<PanelFileInfo>();

        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path))
            {
                continue;
            }

            var current = ResolveCurrentPath(file.Path);
            if (current is null)
            {
                continue; // путь пытается выйти за каталог
            }

            if (!File.Exists(current) || !string.Equals(Hash(current), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(file);
            }
        }

        return result;
    }

    public async Task<PanelUpdateState> GetStateAsync(CancellationToken ct)
    {
        return await GetStateAsync(ct, forceRefresh: true);
    }

    /// <summary>
    /// Состояние обновления. При <paramref name="forceRefresh"/>=false отдаёт
    /// закэшированный результат, если он не старше TTL: браузер запрашивает
    /// сводку при каждой загрузке страницы, а полная проверка (скачать манифест
    /// с сайта и сверить хеши всех файлов) — дорогая.
    /// </summary>
    public async Task<PanelUpdateState> GetStateAsync(CancellationToken ct, bool forceRefresh)
    {
        lock (_cacheGate)
        {
            if (!forceRefresh && _cached is not null &&
                DateTimeOffset.UtcNow - _cachedAt < StateTtl)
            {
                return _cached;
            }
        }

        var state = await ComputeStateAsync(ct);

        lock (_cacheGate)
        {
            _cached = state;
            _cachedAt = DateTimeOffset.UtcNow;
        }

        return state;
    }

    private async Task<PanelUpdateState> ComputeStateAsync(CancellationToken ct)
    {
        var installed = InstalledVersion;
        var manifest = await FetchManifestAsync(ct);

        if (manifest is null)
        {
            return new PanelUpdateState(installed, null, null, false, true,
                CanWriteInstall(), 0, 0, Busy, Percent, Phase);
        }

        var changed = ChangedFiles(manifest);
        var rawSize = changed.Sum(f => f.Size);

        // Если изменений много, выгоднее скачать сжатый архив целиком.
        var useArchive = manifest.Archive is not null && rawSize > ArchiveThreshold;
        var size = useArchive ? manifest.Archive!.Size : rawSize;

        return new PanelUpdateState(
            installed,
            manifest.Version,
            manifest.Updated,
            Available: !string.IsNullOrEmpty(manifest.Version),
            UpToDate: changed.Count == 0,
            Writable: CanWriteInstall(),
            ChangedFiles: changed.Count,
            DownloadSize: size,
            Busy,
            Percent,
            Phase);
    }

    /// <summary>Сбрасывает кэш состояния (после установки/проверки).</summary>
    private void InvalidateCache()
    {
        lock (_cacheGate)
        {
            _cached = null;
        }
    }

    // -------------------------------------------------------------- установка

    public async Task<PanelInstallResult> InstallAsync(CancellationToken ct)
    {
        // Атомарно захватываем флаг: две одновременные установки не должны
        // стартовать параллельно.
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return new PanelInstallResult(false, null, "Обновление уже идёт.");
        }

        Percent = 0;
        Phase = "Подготовка";
        InvalidateCache();

        try
        {
            if (!CanWriteInstall())
            {
                return new PanelInstallResult(false, null,
                    "Каталог панели недоступен для записи — обновите её установщиком.");
            }

            var manifest = await FetchManifestAsync(ct);
            if (manifest is null || manifest.Files.Count == 0)
            {
                return new PanelInstallResult(false, null, "Не удалось получить список файлов обновления.");
            }

            var changed = ChangedFiles(manifest);
            if (changed.Count == 0)
            {
                return new PanelInstallResult(false, null, "Обновление не требуется.");
            }

            // Веб-часть лежит в каталоге данных и не заблокирована процессом —
            // её применяем сразу, без перезапуска. Файлы программы заняты, пока
            // панель работает, поэтому их ставит помощник после выхода.
            var webFiles = changed.Where(f => IsWebFile(f.Path)).ToArray();
            var codeFiles = changed.Where(f => !IsWebFile(f.Path)).ToArray();

            if (webFiles.Length == 0 && codeFiles.Length == 0)
            {
                return new PanelInstallResult(false, null, "Обновление не требуется.");
            }

            var rawSize = changed.Sum(f => f.Size);
            var useArchive = manifest.Archive is not null && rawSize > ArchiveThreshold;

            var staging = StagingDirectory;
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);

            if (useArchive)
            {
                Phase = "Скачивание обновления";
                var tmpZip = Path.Combine(AppPaths.TempDirectory, "panel-" + Guid.NewGuid().ToString("n") + ".zip");
                try
                {
                    using (var response = await Http.GetAsync($"{BaseUrl}/download/{ZipName}?v={manifest.Archive!.Sha256}", ct))
                    {
                        response.EnsureSuccessStatusCode();
                        await using var output = File.Create(tmpZip);
                        await response.Content.CopyToAsync(output, ct);
                    }

                    if (!string.Equals(Hash(tmpZip), manifest.Archive!.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PanelInstallResult(false, null,
                            "Архив обновления повреждён. Загрузка отменена.");
                    }

                    Percent = 70;
                    Phase = "Распаковка";
                    System.IO.Compression.ZipFile.ExtractToDirectory(tmpZip, staging, overwriteFiles: true);
                }
                finally
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { /* занят */ }
                }

                // Проверяем, что в архиве есть все изменившиеся файлы.
                foreach (var entry in changed)
                {
                    var src = SafePath(staging, entry.Path);
                    if (src is null || !File.Exists(src) ||
                        !string.Equals(Hash(src), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PanelInstallResult(false, null,
                            $"Файл {entry.Path} в архиве отсутствует или повреждён. Обновление отменено.");
                    }
                }

                Percent = 90;
            }
            else
            {
                long total = rawSize;
                long done = 0;

                foreach (var file in changed)
                {
                    Phase = "Скачивание " + Path.GetFileName(file.Path);

                    var target = SafePath(staging, file.Path)
                        ?? throw new InvalidOperationException("Некорректный путь в манифесте: " + file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    var url = $"{BaseUrl}/download/{PanelDirectory}/{file.Path.Replace('\\', '/')}?v={file.Sha256}";
                    using (var response = await Http.GetAsync(url, ct))
                    {
                        response.EnsureSuccessStatusCode();
                        await using var output = File.Create(target);
                        await response.Content.CopyToAsync(output, ct);
                    }

                    if (!string.Equals(Hash(target), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PanelInstallResult(false, null,
                            $"Файл {file.Path} повреждён при загрузке. Обновление отменено.");
                    }

                    done += file.Size;
                    Percent = total > 0 ? (int)(done * 90 / total) : 90;
                }
            }

            // Веб-часть применяем сейчас: она не заблокирована и живёт в каталоге
            // данных. Кладём во временный каталог, затем подменяем атомарно.
            if (webFiles.Length > 0)
            {
                Phase = "Обновление веб-части";
                ApplyWebFiles(webFiles);
            }

            var version = manifest.Version;
            _settings.Update(s =>
            {
                s.PanelUpdate.LastVersion = version;
                s.PanelUpdate.UpdatedAt = DateTimeOffset.Now;
            });

            if (codeFiles.Length == 0)
            {
                // Обновилась только веб-часть — перезапуск не нужен.
                Percent = 100;
                Phase = "Готово";
                _logger.LogInformation("Обновлена веб-часть панели до версии {Version} ({Count} файлов).",
                    version, webFiles.Length);
                return new PanelInstallResult(true, version, null, Restart: false);
            }

            Percent = 95;
            Phase = "Перезапуск";

            // Помощник подменит файлы программы после остановки панели.
            ScheduleApplyAndRestart(codeFiles.Select(f => f.Path).ToArray());

            // Инициируем выход: помощник поднимет панель заново уже с новым кодом.
            _lifecycle.RequestApplyUpdate("обновление панели");

            _logger.LogInformation("Подготовлено обновление панели до версии {Version} ({Code} файлов кода, {Web} веб-части).",
                version, codeFiles.Length, webFiles.Length);

            return new PanelInstallResult(true, version, null, Restart: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось подготовить обновление панели.");
            Phase = "Ошибка";
            return new PanelInstallResult(false, null, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>
    /// Применяет файлы веб-части в каталог-переопределение (каталог данных).
    /// Он не занят процессом панели, поэтому файлы кладутся сразу, поверх
    /// существующих: статику панель читает с диска на каждый запрос.
    /// </summary>
    private void ApplyWebFiles(IReadOnlyList<PanelFileInfo> webFiles)
    {
        var target = AppPaths.WebUiOverride;
        Directory.CreateDirectory(target);

        foreach (var file in webFiles)
        {
            var rel = file.Path["wwwroot/".Length..].Replace('/', Path.DirectorySeparatorChar);
            var src = SafePath(StagingDirectory, file.Path);
            var dst = SafePath(target, rel);

            if (src is null || dst is null || !File.Exists(src))
            {
                throw new InvalidOperationException("Не найден файл веб-части: " + file.Path);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            // Пишем через временный файл и подменяем: статика отдаётся с диска
            // на каждый запрос, и «половина» css/js не должна попасть браузеру.
            var tmp = dst + ".tmp-" + Guid.NewGuid().ToString("n");
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dst, overwrite: true);
        }

        // Маркер версии overlay: по нему при старте панель понимает, что
        // overlay от другой версии (например, после установщика) и его надо
        // сбросить — иначе старая веб-часть перекрывает свежую.
        try
        {
            File.WriteAllText(MarkerPath(target), InstalledVersion, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // Маркер не критичен.
        }
    }

    /// <summary>Файл-маркер overlay с версией панели, записавшей веб-часть.</summary>
    public static string MarkerPath(string overlayDirectory) =>
        Path.Combine(overlayDirectory, ".panel-version");

    /// <summary>
    /// Сбрасывает overlay веб-части, если он старше встроенной копии рядом с
    /// программой. Нужно после установки из установщика: он обновляет только
    /// встроенную копию (свежие файлы получают новое время), а overlay в
    /// каталоге данных — он в приоритете — остаётся прежним и перекрывал бы
    /// свежие страницы и скрипты. Сравнение по времени надёжнее версии:
    /// установщик и самообновление могут иметь один номер версии.
    /// </summary>
    public static void ReconcileWebOverride(ILogger logger)
    {
        var overlay = AppPaths.WebUiOverride;
        var embedded = AppPaths.EmbeddedWebRoot;

        try
        {
            if (!Directory.Exists(overlay))
            {
                return;
            }

            // Нет встроенной копии (запуск с --data-dir в отдельный каталог) —
            // overlay и есть источник истины, не трогаем.
            if (!Directory.Exists(embedded))
            {
                return;
            }

            var marker = MarkerPath(overlay);
            if (!File.Exists(marker))
            {
                if (File.GetLastWriteTimeUtc(embedded) > File.GetLastWriteTimeUtc(overlay))
                {
                    Directory.Delete(overlay, recursive: true);
                    logger.LogInformation("Overlay веб-части без маркера сброшен (есть встроенная копия).");
                }

                return;
            }

            var markerAt = File.GetLastWriteTimeUtc(marker);
            var embeddedAt = NewestWriteTime(embedded);

            if (embeddedAt > markerAt)
            {
                Directory.Delete(overlay, recursive: true);
                logger.LogInformation(
                    "Overlay веб-части сброшен: встроенная копия новее ({Embedded:u} > {Marker:u}).",
                    embeddedAt, markerAt);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Не удалось согласовать overlay веб-части.");
        }
    }

    /// <summary>Время последнего изменения самого свежего файла в каталоге.</summary>
    private static DateTime NewestWriteTime(string directory)
    {
        var newest = Directory.GetLastWriteTimeUtc(directory);

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var at = File.GetLastWriteTimeUtc(file);
            if (at > newest)
            {
                newest = at;
            }
        }

        return newest;
    }

    // --------------------------------------------------------------- помощник

    /// <summary>
    /// Пишет помощник, который дождётся остановки панели, подменит файлы из
    /// заготовки и запустит панель заново. Файлы заняты, пока процесс жив,
    /// поэтому подмена идёт отдельным процессом после выхода.
    ///
    /// В раскладке «служба + трей» трей — это тот же exe, поэтому после выхода
    /// панели помощник закрывает оставшиеся процессы DayZPulse.exe, подменяет
    /// файлы, поднимает службу и, если трей был запущен, запускает его снова.
    /// </summary>
    private static void ScheduleApplyAndRestart(string[] files)
    {
        if (!Platform.PlatformInfo.IsWindows)
        {
            ScheduleApplyAndRestartLinux(files);
            return;
        }

        var script = BuildApplyScript(
            files,
            StagingDirectory,
            InstallDirectory,
            AppPaths.BaseDirectory,
            Environment.ProcessId,
            DayZPulse.Service.ServiceHost.IsServiceHost());

        var path = Path.Combine(Path.GetTempPath(), $"dayzpulse-apply-{Guid.NewGuid():n}.cmd");
        File.WriteAllText(path, script, new System.Text.UTF8Encoding(false));

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{path}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };

        System.Diagnostics.Process.Start(psi);
    }

    /// <summary>
    /// Помощник обновления для Linux: останавливает службу панели, копирует
    /// изменившиеся файлы из staging в каталог установки и запускает службу
    /// заново (либо поднимает панель напрямую, если она запущена не systemd).
    ///
    /// КРИТИЧНО: помощник обязан жить ВНЕ cgroup панели. Если запустить его
    /// дочерним процессом, он попадает в cgroup юнита <c>dayzpulse.service</c>,
    /// а systemd при выходе панели (KillMode по умолчанию — control-group)
    /// убивает всю cgroup вместе с помощником — тот не успевает подменить файлы,
    /// и обновление «зависает». Поэтому запускаем его отдельным юнитом через
    /// <c>systemd-run</c>. Прямое копирование поверх работающей сборки тоже
    /// недопустимо: .NET держит файл в памяти, и запись в тот же inode роняет
    /// процесс (SEGV). Скрипт сперва гасит службу, потом подменяет файлы.
    /// </summary>
    private static void ScheduleApplyAndRestartLinux(string[] files)
    {
        var script = BuildApplyScriptLinux(
            files,
            StagingDirectory,
            InstallDirectory,
            AppPaths.BaseDirectory,
            Environment.ProcessId,
            DayZPulse.Platform.PlatformInfo.ServiceUnitName);

        var path = Path.Combine(Path.GetTempPath(), $"dayzpulse-apply-{Guid.NewGuid():n}.sh");
        File.WriteAllText(path, script, new System.Text.UTF8Encoding(false));

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "chmod",
                ArgumentList = { "+x", path },
                UseShellExecute = false,
                CreateNoWindow = true
            })?.WaitForExit(3000);
        }
        catch
        {
            // chmod недоступен — запустим через sh.
        }

        // Отдельный transient-юнит: помощник не гибнет вместе с cgroup панели
        // и может спокойно погасить/поднять службу.
        var systemdRun = ResolveExecutable("systemd-run");
        if (systemdRun is not null)
        {
            var unit = "dayzpulse-update-" + Guid.NewGuid().ToString("n")[..12];
            if (TryStartDetached(systemdRun, ["--collect", "--quiet",
                    "--unit=" + unit, "/bin/sh", path]))
            {
                return;
            }
        }

        // Нет systemd-run (не systemd или нет прав) — прежний путь: запуск
        // дочерним процессом. В этом случае панель, скорее всего, запущена не
        // службой, и помощник её переживёт.
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/sh",
            ArgumentList = { path },
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    /// <summary>
    /// Абсолютный путь к исполняемому файлу по списку типовых каталогов.
    /// Нужен, чтобы не зависеть от переменной PATH процесса-службы.
    /// </summary>
    private static string? ResolveExecutable(string name)
    {
        foreach (var dir in new[] { "/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/local/bin" })
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Запускает процесс, не бросая исключение; false — команды нет. Ждёт
    /// завершения процесса-лаунчера (например, <c>systemd-run</c> регистрирует
    /// юнит и сразу выходит), чтобы помощник успел встать в очередь systemd до
    /// начала остановки панели.
    /// </summary>
    private static bool TryStartDetached(string fileName, string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            try { process.WaitForExit(5000); } catch { /* уже вышел */ }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Собирает текст помощника обновления для Linux. Вынесено отдельно и без
    /// побочных эффектов, чтобы можно было проверить сборку тестом.
    /// </summary>
    internal static string BuildApplyScriptLinux(string[] files, string staging, string installDir,
        string dataDir, int pid, string serviceName)
    {
        var target = installDir.TrimEnd('/');
        staging = staging.TrimEnd('/');
        dataDir = dataDir.TrimEnd('/');

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#!/bin/sh");
        sb.AppendLine("# Помощник самообновления: погасить службу, подменить файлы, поднять заново.");
        sb.AppendLine();
        sb.AppendLine($"UNIT=\"{serviceName}\"");
        sb.AppendLine("HAVE_SYSTEMD=0");
        sb.AppendLine("if command -v systemctl >/dev/null 2>&1 && systemctl list-unit-files 2>/dev/null | grep -q \"^${UNIT}\\.service\"; then");
        sb.AppendLine("  HAVE_SYSTEMD=1");
        sb.AppendLine("fi");
        sb.AppendLine();

        // ВАЖНО: службу гасим ДО подмены. Иначе:
        //   • Restart=always поднимет панель обратно со старым кодом;
        //   • запись в работающую сборку (DayZPulse.dll) роняет .NET (SEGV).
        // Явный stop отменяет автоперезапуск — панель не вернётся, пока мы не
        // позовём start в конце. Ждём, пока юнит реально не станет неактивным
        // (а не просто уйдёт старый PID): при Restart=always systemd мог успеть
        // поднять процесс заново с новым PID, и подмена по старому inode снова
        // уронила бы панель.
        sb.AppendLine("if [ \"$HAVE_SYSTEMD\" = \"1\" ]; then");
        sb.AppendLine("  systemctl stop \"$UNIT\" 2>/dev/null");
        sb.AppendLine("  n=0");
        sb.AppendLine("  while systemctl is-active --quiet \"$UNIT\" 2>/dev/null; do");
        sb.AppendLine("    n=$((n+1))");
        sb.AppendLine("    [ $n -ge 60 ] && break");
        sb.AppendLine("    sleep 1");
        sb.AppendLine("  done");
        sb.AppendLine("fi");
        sb.AppendLine();

        // Дополнительно ждём завершения процесса панели по PID (до ~2 минут).
        sb.AppendLine("n=0");
        sb.AppendLine($"while kill -0 {pid} 2>/dev/null; do");
        sb.AppendLine("  n=$((n+1))");
        sb.AppendLine("  [ $n -ge 120 ] && break");
        sb.AppendLine("  sleep 1");
        sb.AppendLine("done");
        sb.AppendLine();

        // Копируем только изменившиеся файлы.
        foreach (var rel in files)
        {
            var clean = rel.Replace('\\', '/');
            sb.AppendLine($"cp -f \"{staging}/{clean}\" \"{target}/{clean}\" 2>/dev/null");
        }

        // Сохраняем право на запуск у основного файла.
        sb.AppendLine($"chmod 755 \"{target}/DayZPulse\" 2>/dev/null");
        sb.AppendLine();
        sb.AppendLine($"rm -rf \"{staging}\" 2>/dev/null");
        sb.AppendLine();

        // Перезапуск: служба через systemctl, иначе — прямой запуск панели.
        sb.AppendLine("if [ \"$HAVE_SYSTEMD\" = \"1\" ]; then");
        sb.AppendLine("  systemctl reset-failed \"$UNIT\" 2>/dev/null");
        sb.AppendLine("  systemctl start \"$UNIT\"");
        sb.AppendLine("else");
        sb.AppendLine($"  nohup \"{target}/DayZPulse\" --service --no-browser --data-dir=\"{dataDir}\" >/dev/null 2>&1 &");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("# Самоудаление.");
        sb.AppendLine("rm -- \"$0\"");

        return sb.ToString();
    }

    /// <summary>
    /// Собирает текст помощника. Вынесено отдельно и без побочных эффектов,
    /// чтобы можно было проверить сборку (см. тест) и не рисковать запуском.
    /// </summary>
    internal static string BuildApplyScript(string[] files, string staging, string installDir,
        string dataDir, int pid, bool isService)
    {
        var target = installDir.TrimEnd('\\');
        staging = staging.TrimEnd('\\');
        dataDir = dataDir.TrimEnd('\\');

        // Копируем точечно (только обновлённые файлы), а не весь каталог.
        var copy = files
            .Select(rel => rel.Replace('/', '\\'))
            .Select(win => $"copy /Y \"{staging}\\{win}\" \"{target}\\{win}\" >nul 2>&1")
            .ToList();

        var restartBlock = string.Join("\r\n", new[]
        {
            "set /a n=0",
            ":startloop",
            "sc query DayZPulse | findstr /i \"RUNNING\" >nul",
            "if not errorlevel 1 goto tray",
            "sc start DayZPulse >nul 2>&1",
            "set /a n+=1",
            "if %n% GEQ 150 goto tray",
            "ping -n 2 127.0.0.1 >nul",
            "goto startloop"
        });

        var lines = new List<string>
        {
            "@echo off",
            "setlocal",
            "set TRAY=",
            // Ждём именно свой процесс (по PID), а не любой DayZPulse.exe:
            // в раскладке «служба + трей» трей живёт дольше.
            "set /a n=0",
            ":waitpid",
            $"tasklist /fi \"pid eq {pid}\" 2>nul | findstr /i \"DayZPulse.exe\" >nul",
            "if errorlevel 1 goto afterexit",
            "set /a n+=1",
            "if %n% GEQ 150 goto afterexit",
            "ping -n 2 127.0.0.1 >nul",
            "goto waitpid",
            ":afterexit"
        };

        if (isService)
        {
            // Был ли запущен трей: после выхода службы считаем оставшиеся
            // DayZPulse.exe. Если хоть один остался — это трей (служба уже
            // вышла), и его надо вернуть после обновления. Через tasklist, без
            // WMI/PowerShell — надёжнее на любых сборках Windows.
            lines.Add("set COUNT=0");
            lines.Add("for /f %%N in ('tasklist /fi \"imagename eq DayZPulse.exe\" ^| find /i /c \"DayZPulse.exe\"') do set COUNT=%%N");
            lines.Add("if %COUNT% GEQ 1 set TRAY=1");
        }

        lines.Add("taskkill /f /im DayZPulse.exe >nul 2>&1");
        lines.Add("ping -n 2 127.0.0.1 >nul");
        lines.AddRange(copy);

        if (isService)
        {
            lines.Add(restartBlock);
            lines.Add(":tray");
            lines.Add($"if defined TRAY start \"\" \"{target}\\DayZPulse.exe\" --tray --no-browser --data-dir=\"{dataDir}\"");
        }
        else
        {
            // Режим трея: поднимаем панель тем же запуском, что и был.
            lines.Add($"start \"\" \"{target}\\DayZPulse.exe\" --tray --no-browser --data-dir=\"{dataDir}\"");
        }

        lines.Add(":end");
        lines.Add($"rmdir /s /q \"{staging}\" >nul 2>&1");
        lines.Add("del \"%~f0\" >nul 2>&1");

        return string.Join("\r\n", lines);
    }

    // --------------------------------------------------------------- утилиты

    /// <summary>Безопасно склеивает базовый путь и относительный (защита от «..»).</summary>
    private static string? SafePath(string baseDir, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(baseDir, relative.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(baseDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
