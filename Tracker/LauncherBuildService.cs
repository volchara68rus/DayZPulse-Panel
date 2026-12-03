using DayZPulse.Infrastructure;
using DayZPulse.Models;

namespace DayZPulse.Tracker;

/// <summary>Результат сборки лаунчера.</summary>
public sealed record LauncherBuildResult(bool Ok, string? Path, long Size, string? Error);

/// <summary>
/// Сборка готового exe клиентского лаунчера: панель берёт эталонный exe
/// (лежит рядом с панелью в подкаталоге <c>launcher</c>), дописывает в его
/// конец маркер с <c>launcher.json</c> — и отдаёт админу файл, который
/// игрок просто запускает: конфиг уже внутри.
///
/// Данные в конце образа загрузчик Windows и .NET-рантайм игнорируют,
/// поэтому дописанный JSON не мешает запуску exe.
/// </summary>
public sealed class LauncherBuildService
{
    /// <summary>Маркер вшитого конфига. Должен совпадать с лаунчером.</summary>
    private const string Marker = "\n<<<DZP_LAUNCHER_CONFIG_V1>>>\n";

    private const string DefaultBaseUrl = "https://dayzpulse.ru";

    // Имена файлов раздачи на сайте.
    private const string TemplateExeName = "DayZPulseLauncher.exe";
    private const string TemplateManifestName = "launcher-version.json";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        // Эталонный exe крупный (~100 МБ) — даём время.
        Timeout = TimeSpan.FromMinutes(10)
    };

    private readonly ILogger<LauncherBuildService> _logger;
    private readonly SettingsStore _settings;

    public LauncherBuildService(ILogger<LauncherBuildService> logger, SettingsStore settings)
    {
        _logger = logger;
        _settings = settings;
    }

    /// <summary>Базовый адрес сайта (переиспользуем настройку мода панели).</summary>
    public string BaseUrl =>
        string.IsNullOrWhiteSpace(_settings.Current.Steam.PanelModBaseUrl)
            ? DefaultBaseUrl
            : _settings.Current.Steam.PanelModBaseUrl.TrimEnd('/');

    /// <summary>Эталонный exe лаунчера (может отсутствовать).</summary>
    public string TemplatePath(string exeName)
    {
        var name = string.IsNullOrWhiteSpace(exeName) ? TemplateExeName : exeName.Trim();
        return Path.Combine(AppPaths.LauncherTemplateDirectory, name);
    }

    /// <summary>Есть ли эталонный exe — иначе кнопка сборки недоступна.</summary>
    public bool TemplateExists(AppSettings settings) => File.Exists(TemplatePath(settings.Launcher.ExeName));

    /// <summary>Куда кладётся собранный exe.</summary>
    public static string OutputPath(AppSettings settings)
    {
        var name = string.IsNullOrWhiteSpace(settings.Launcher.ExeName)
            ? TemplateExeName
            : settings.Launcher.ExeName.Trim();

        var dir = string.IsNullOrWhiteSpace(settings.Launcher.BuildDirectory)
            ? AppPaths.LauncherBuildDirectory
            : settings.Launcher.BuildDirectory.Trim();

        return Path.Combine(dir, name);
    }

    // ------------------------------------------------------- эталон с сайта

    /// <summary>Идёт ли загрузка эталона прямо сейчас.</summary>
    public bool Busy => Volatile.Read(ref _busy) != 0;

    private int _busy;

    /// <summary>Фаза загрузки эталона (для интерфейса).</summary>
    public string Phase { get; private set; } = "";

    /// <summary>Прогресс загрузки эталона, %.</summary>
    public int Percent { get; private set; }

    /// <summary>
    /// Запускает скачивание эталонного exe в фоне, не дожидаясь завершения.
    /// Нужна запросам из браузера: файл крупный (~100 МБ), и обрыв соединения
    /// не должен прерывать загрузку. Прогресс — через <see cref="Phase"/>.
    /// </summary>
    public bool StartTemplateDownload(string exeName)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return false;
        }

        _ = Task.Run(() => DownloadTemplateCoreAsync(exeName, CancellationToken.None));
        return true;
    }

    /// <summary>
    /// Скачивает эталонный exe лаунчера с сайта и кладёт его рядом с панелью
    /// (в подкаталог <c>launcher</c>). Так владельцу не нужно вкладывать файл
    /// вручную — после загрузки доступна кнопка «Собрать лаунчер».
    /// </summary>
    public async Task<LauncherBuildResult> DownloadTemplateAsync(string exeName, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return new LauncherBuildResult(false, null, 0, "Загрузка уже идёт.");
        }

        try
        {
            return await DownloadTemplateCoreAsync(exeName, ct);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<LauncherBuildResult> DownloadTemplateCoreAsync(string exeName, CancellationToken ct)
    {
        Percent = 0;
        Phase = "Подготовка";

        var name = string.IsNullOrWhiteSpace(exeName) ? TemplateExeName : exeName.Trim();
        var target = TemplatePath(name);
        var tmp = target + ".download";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            Percent = 5;
            Phase = "Скачивание лаунчера";

            using (var response = await Http.GetAsync(
                $"{BaseUrl}/download/{TemplateExeName}?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? 0;
                await using (var source = await response.Content.ReadAsStreamAsync(ct))
                await using (var file = File.Create(tmp))
                {
                    var buffer = new byte[1 << 20];
                    long done = 0;
                    int read;

                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                        done += read;

                        if (total > 0)
                        {
                            // 5..95% — на скачивание, остальное на «установку».
                            Percent = (int)(5 + done * 90 / total);
                        }
                    }
                }
            }

            Percent = 96;
            Phase = "Установка";

            // Заменяем атомарно: сначала рядом, потом переносим.
            File.Move(tmp, target, overwrite: true);

            Percent = 100;
            Phase = "Готово";

            _logger.LogInformation("Эталонный лаунчер скачан с сайта: {Path}", target);
            return new LauncherBuildResult(true, target, new FileInfo(target).Length, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось скачать эталонный лаунчер с сайта.");
            Phase = "Ошибка";
            return new LauncherBuildResult(false, null, 0, ex.Message);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* занят */ }
        }
    }

    /// <summary>
    /// Собирает exe с вшитым конфигом. Возвращает путь к готовому файлу.
    /// </summary>
    public LauncherBuildResult Build(AppSettings settings, string baseUrl)
    {
        try
        {
            var template = TemplatePath(settings.Launcher.ExeName);
            if (!File.Exists(template))
            {
                return new LauncherBuildResult(false, null, 0,
                    "Нет эталонного лаунчера. Скачайте его кнопкой «Скачать лаунчер» " +
                    "(или соберите в репозитории лаунчера, build-launcher.ps1).");
            }

            var json = Json.Serialize(LauncherService.Build(settings, baseUrl), indented: false);
            var payload = System.Text.Encoding.UTF8.GetBytes(Marker + json);

            var output = OutputPath(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);

            // Копия эталона + дописанный в конец конфиг.
            File.Copy(template, output, overwrite: true);

            using (var stream = new FileStream(output, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
            }

            return new LauncherBuildResult(true, output, new FileInfo(output).Length, null);
        }
        catch (Exception ex)
        {
            return new LauncherBuildResult(false, null, 0, ex.Message);
        }
    }
}
