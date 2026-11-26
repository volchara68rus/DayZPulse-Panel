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
public static class LauncherBuildService
{
    /// <summary>Маркер вшитого конфига. Должен совпадать с лаунчером.</summary>
    private const string Marker = "\n<<<DZP_LAUNCHER_CONFIG_V1>>>\n";

    /// <summary>Эталонный exe лаунчера (может отсутствовать).</summary>
    public static string TemplatePath(string exeName)
    {
        var name = string.IsNullOrWhiteSpace(exeName) ? "DayZPulseLauncher.exe" : exeName.Trim();
        return Path.Combine(AppPaths.LauncherTemplateDirectory, name);
    }

    /// <summary>Есть ли эталонный exe — иначе кнопка сборки недоступна.</summary>
    public static bool TemplateExists(AppSettings settings) => File.Exists(TemplatePath(settings.Launcher.ExeName));

    /// <summary>Куда кладётся собранный exe.</summary>
    public static string OutputPath(AppSettings settings)
    {
        var name = string.IsNullOrWhiteSpace(settings.Launcher.ExeName)
            ? "DayZPulseLauncher.exe"
            : settings.Launcher.ExeName.Trim();

        var dir = string.IsNullOrWhiteSpace(settings.Launcher.BuildDirectory)
            ? AppPaths.LauncherBuildDirectory
            : settings.Launcher.BuildDirectory.Trim();

        return Path.Combine(dir, name);
    }

    /// <summary>
    /// Собирает exe с вшитым конфигом. Возвращает путь к готовому файлу.
    /// </summary>
    public static LauncherBuildResult Build(AppSettings settings, string baseUrl)
    {
        try
        {
            var template = TemplatePath(settings.Launcher.ExeName);
            if (!File.Exists(template))
            {
                return new LauncherBuildResult(false, null, 0,
                    "Нет эталонного лаунчера. Соберите его в репозитории лаунчера " +
                    "(build-launcher.ps1) — он публикуется рядом с панелью.");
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
