using System.Runtime.InteropServices;
using DayZPulse.Bootstrap;
using DayZPulse.Hosting;
using DayZPulse.Infrastructure;
using DayZPulse.Models;
using DayZPulse.Platform;
using DayZPulse.Service;
#if WINDOWS
using DayZPulse.Tray;
using Microsoft.Extensions.Hosting.WindowsServices;
#endif

namespace DayZPulse;

internal static class Program
{
    private const string MutexName = "Global\\DayZPulse.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var options = CommandLineOptions.Parse(args);

        if (options.ShowHelp)
        {
            WriteConsole(HelpText);
            return 0;
        }

        if (options.ShowVersion)
        {
            WriteConsole($"DayZPulse {typeof(Program).Assembly.GetName().Version}");
            return 0;
        }

        try
        {
            AppPaths.Initialize(options.DataDirectory);
            AppPaths.MigrateLegacySettings();

            return options.Command switch
            {
                "install-service" => RunServiceCommand(() => InstallServiceAsync(options)),
                "uninstall-service" => RunServiceCommand(UninstallServiceAsync),
                "service-status" => RunServiceCommand(ServiceStatusAsync),
                "start-service" => RunServiceCommand(StartServiceAsync),
                "stop-service" => RunServiceCommand(StopServiceAsync),
                "open" => OpenPanel(options),
                "reveal-folder" => RevealFolder(options),
                _ => RunHost(options)
            };
        }
        catch (Exception ex)
        {
            WriteError(ex);
            return 1;
        }
    }

    private static int RunHost(CommandLineOptions options)
    {
        // В Windows панель может работать как служба Windows; в Linux роль
        // «службы» играет systemd, который запускает тот же процесс с --service.
        var isService = options.Service;
#if WINDOWS
        isService = isService || WindowsServiceHelpers.IsWindowsService();
#endif

        if (isService)
        {
            return RunAsService(options);
        }

        AppPaths.Initialize(options.DataDirectory);

#if WINDOWS
        // Один значок в трее на пользователя. Мьютекс берём до выбора режима:
        // и трей с собственной панелью, и трей-пульт (когда панелью владеет
        // служба) не должны запускаться по второму разу — иначе в трее
        // появлялось два одинаковых значка.
        using var mutex = new Mutex(true, MutexName, out var firstInstance);
        if (!firstInstance)
        {
            WriteError(new InvalidOperationException(
                "DayZPulse уже запущен. Закройте его через значок в трее."));
            return 2;
        }

        // Если панель уже поднята службой или другим экземпляром — работаем как пульт.
        var configuredPort = options.Port ?? ReadConfiguredPort();
        var remote = InstanceProbe.ProbeAsync(configuredPort).GetAwaiter().GetResult();
        var serviceRunning = InstanceProbe.IsServiceRunning();

        if (remote.Available || serviceRunning)
        {
            return RunAsRemoteController(options, remote);
        }

        return RunAsTrayApplication(options);
#else
        // Linux: панель — это просто веб-сервис. Работает в фоне, управляется
        // браузером; отдельного трея нет.
        return RunAsService(options);
#endif
    }

    private static int RunAsService(CommandLineOptions options)
    {
        AppPaths.Initialize(options.DataDirectory);

        // В режиме службы консоль не нужна: журнал пишется в файл (и системный
        // журнал событий в Windows).
        var overrides = new RuntimeOverrides(options.Port, null);
        var app = AppBootstrap.Build(options.ToArray(), isWindowsService: options.Service, consoleSink: null, overrides);

        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DayZPulse.Service");
        var settings = app.Services.GetRequiredService<SettingsStore>();
        FirstRunSetup.EnsureServerDirectories(settings);

        if (FirstRunSetup.IsSetupRequired(settings))
        {
            logger.LogWarning("Владелец панели ещё не создан. Откройте {Address}/setup.html и создайте владельца.",
                settings.Current.Web.Url);
        }

        var address = settings.Current.Web.Url;
        logger.LogInformation("DayZPulse запущен как служба ({Platform}). Интерфейс: {Address}",
            PlatformInfo.Name, address);

#if WINDOWS
        // Служба работала бы без значка в трее: его поднимает отдельный процесс
        // в сессии пользователя. Если запись автозапуска пропала (снесли вручную,
        // обновили панель) — заводим её снова, но только если автозапуск включён
        // в настройках: иначе выключенный вручную возвращался бы.
        try
        {
            if (settings.Current.System.TrayAutostart)
            {
                var trayArgs = new List<string>();
                if (!string.IsNullOrWhiteSpace(options.DataDirectory))
                {
                    trayArgs.Add($"--data-dir={options.DataDirectory}");
                }

                SystemIntegration.AutostartManager.EnsureWindowsTray(minimized: true, trayArgs.ToArray());
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Не удалось проверить автозапуск значка в трее.");
        }
#endif

        app.Run();
        return 0;
    }

#if WINDOWS
    private static int RunAsTrayApplication(CommandLineOptions options)
    {
        var overrides = new RuntimeOverrides(options.Port, options.NoBrowser ? false : null);
        var app = AppBootstrap.Build(options.ToArray(), isWindowsService: false,
            consoleSink: options.Console ? Console.WriteLine : null,
            overrides);

        app.Start();

        var settings = app.Services.GetRequiredService<SettingsStore>();
        FirstRunSetup.EnsureServerDirectories(settings);

        using var context = new TrayApplicationContext(app, options);
        return context.RunMessageLoop();
    }

    private static int RunAsRemoteController(CommandLineOptions options, RemoteInstance remote)
    {
        using var context = new RemoteControllerContext(options, remote);
        context.NotifyAttached();
        return context.RunMessageLoop();
    }
#endif

    private static int ReadConfiguredPort()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                var settings = Json.Deserialize<Models.AppSettings>(json);
                if (settings?.Web.Port is > 0)
                {
                    return settings.Web.Port;
                }
            }
        }
        catch
        {
            // Используем порт по умолчанию.
        }

        return 8730;
    }

    /// <summary>
    /// Открывает панель в браузере на актуальном адресе. Так делают ярлыки:
    /// порт читается из настроек при каждом запуске, поэтому смена порта не
    /// ломает ярлыки (жёсткий <c>http://127.0.0.1:8730</c> после смены вёл бы в никуда).
    /// </summary>
    private static int OpenPanel(CommandLineOptions options)
    {
        AppPaths.Initialize(options.DataDirectory);

        var port = options.Port ?? ReadConfiguredPort();
        var url = $"http://127.0.0.1:{port}/";

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { UseShellExecute = false };

            if (PlatformInfo.IsWindows)
            {
                // В Windows надёжнее через оболочку: она знает браузер по умолчанию.
                psi.FileName = url;
                psi.UseShellExecute = true;
            }
            else
            {
                // В Linux — xdg-open.
                psi.FileName = "xdg-open";
                psi.ArgumentList.Add(url);
            }

            System.Diagnostics.Process.Start(psi);
        }
        catch
        {
            // Браузер недоступен — просто выходим без ошибки.
        }

        return 0;
    }

    /// <summary>
    /// Открывает папку в файловом менеджере. В Windows запускается в сессии
    /// пользователя (служба не может показать окно в его сессии), в Linux —
    /// через xdg-open.
    /// </summary>
    private static int RevealFolder(CommandLineOptions options)
    {
        var path = options.FolderPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return 1;
        }

        return SystemIntegration.ExplorerLauncher.OpenFolder(path, inUserSession: true).Ok ? 0 : 1;
    }

    private static async Task<int> InstallServiceAsync(CommandLineOptions options)
    {
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole(o => o.SingleLine = true));
        var manager = CreateServiceManager(factory);
        var arguments = options.ServiceArguments ?? BuildServiceArguments(options);
        WriteConsole(await manager.InstallAsync(arguments, CancellationToken.None));
        return 0;
    }

    private static string BuildServiceArguments(CommandLineOptions options)
    {
        var parts = new List<string> { "--service" };
        if (!string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            parts.Add($"--data-dir=\"{options.DataDirectory}\"");
        }

        if (options.Port is > 0)
        {
            parts.Add($"--port={options.Port}");
        }

        return string.Join(' ', parts);
    }

    private static async Task<int> UninstallServiceAsync()
    {
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole(o => o.SingleLine = true));
        var manager = CreateServiceManager(factory);
        WriteConsole(await manager.UninstallAsync(CancellationToken.None));
        return 0;
    }

    private static async Task<int> ServiceStatusAsync()
    {
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole(o => o.SingleLine = true));
        var manager = CreateServiceManager(factory);
        var status = manager.GetStatus();
        WriteConsole(status.Installed
            ? $"Служба: {status.DisplayName}\nСостояние: {status.State}\nТип запуска: {status.StartMode}\nКоманда: {status.ExecutablePath}"
            : $"Служба «{manager.ServiceName}» не установлена.");
        WriteConsole(status.IsElevated ? "Права администратора/root: да" : "Права администратора/root: нет");
        await Task.CompletedTask;
        return 0;
    }

    private static async Task<int> StartServiceAsync()
    {
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole(o => o.SingleLine = true));
        var manager = CreateServiceManager(factory);
        WriteConsole(await manager.StartAsync(CancellationToken.None));
        return 0;
    }

    private static async Task<int> StopServiceAsync()
    {
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole(o => o.SingleLine = true));
        var manager = CreateServiceManager(factory);
        WriteConsole(await manager.StopAsync(CancellationToken.None));
        return 0;
    }

    /// <summary>Создаёт менеджер службы для текущей ОС.</summary>
    private static IServiceManager CreateServiceManager(ILoggerFactory factory)
    {
#if WINDOWS
        return new WindowsServiceManager(factory.CreateLogger<WindowsServiceManager>());
#else
        return new LinuxServiceManager(factory.CreateLogger<LinuxServiceManager>());
#endif
    }

    private static int RunServiceCommand(Func<Task<int>> action) =>
        action().GetAwaiter().GetResult();

    // ------------------------------------------------------------- вывод в консоль

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    private static void WriteConsole(string text)
    {
        EnsureConsole();
        Console.WriteLine(text);
    }

    private static void WriteError(Exception exception)
    {
        EnsureConsole();
        Console.Error.WriteLine("Ошибка: " + exception.Message);
    }

    private static void EnsureConsole()
    {
        if (!PlatformInfo.IsWindows)
        {
            return;
        }

        try
        {
            if (!AttachConsole(AttachParentProcess) && !AllocConsole())
            {
                // Консоли нет (запуск из проводника) — дополнительно показываем диалог.
                ShowMessage("DayZPulse запущен. Подробности смотрите в журнале приложения.");
            }
        }
        catch
        {
            // Консоль недоступна.
        }
    }

    private static void ShowMessage(string text)
    {
#if WINDOWS
        try
        {
            System.Windows.Forms.MessageBox.Show(text, "DayZPulse",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
        }
        catch
        {
            // Даже диалог недоступен.
        }
#endif
    }

    private static string HelpText => $"""
        DayZPulse — панель управления игровым сервером с веб-интерфейсом.

        Использование:
          DayZPulse                          запуск панели
          DayZPulse --console                то же, но с выводом журнала в консоль
          DayZPulse --service                работа как системная служба (используется самой службой)
          DayZPulse install-service          установить службу (нужны права администратора/root)
          DayZPulse uninstall-service        удалить службу
          DayZPulse start-service            запустить установленную службу
          DayZPulse stop-service             остановить установленную службу
          DayZPulse service-status           показать состояние службы
          DayZPulse open                     открыть панель в браузере
          DayZPulse reveal-folder --folder=<путь>   открыть папку в файловом менеджере

        Параметры:
          --port=<номер>                     переопределить порт веб-интерфейса
          --data-dir=<путь>                  каталог данных (настройки, логи, резервные копии)
          --folder=<путь>                    папка для reveal-folder
          --no-browser                       не открывать браузер при старте
          --help, -h, /?                     эта справка
          --version, -v                      версия приложения

        Текущая платформа: {PlatformInfo.Name}
        """;
}

/// <summary>Разобранные параметры командной строки.</summary>
internal sealed class CommandLineOptions
{
    public string? Command { get; private init; }
    public bool Service { get; private init; }
    public bool Console { get; private init; }
    public bool NoBrowser { get; private init; }
    public bool ShowHelp { get; private init; }
    public bool ShowVersion { get; private init; }
    public int? Port { get; private init; }
    public string? DataDirectory { get; private init; }
    public string? ServiceArguments { get; private init; }
    public string? FolderPath { get; private init; }
    public string[] Raw { get; private init; } = [];

    public string[] ToArray() => Raw;

    public static CommandLineOptions Parse(string[] args)
    {
        string? command = null;
        var service = false;
        var console = false;
        var noBrowser = false;
        var help = false;
        var version = false;
        int? port = null;
        string? dataDir = null;
        string? serviceArgs = null;
        string? folder = null;

        foreach (var raw in args)
        {
            var arg = raw.Trim();
            var lower = arg.ToLowerInvariant();

            switch (lower)
            {
                case "install-service" or "install":
                    command = "install-service";
                    continue;
                case "uninstall-service" or "uninstall" or "remove-service":
                    command = "uninstall-service";
                    continue;
                case "service-status" or "status":
                    command = "service-status";
                    continue;
                case "start-service":
                    command = "start-service";
                    continue;
                case "stop-service":
                    command = "stop-service";
                    continue;
                case "open":
                    command = "open";
                    continue;
                case "reveal-folder":
                    command = "reveal-folder";
                    continue;
                case "--service" or "-service":
                    service = true;
                    continue;
                case "--console" or "-console":
                    console = true;
                    continue;
                case "--no-browser":
                    noBrowser = true;
                    continue;
                case "--help" or "-h" or "/?" or "-?":
                    help = true;
                    continue;
                case "--version" or "-v":
                    version = true;
                    continue;
                case "--tray":
                    continue;
            }

            if (lower.StartsWith("--port=", StringComparison.Ordinal) && int.TryParse(arg[7..], out var parsedPort))
            {
                port = parsedPort;
                continue;
            }

            if (lower.StartsWith("--data-dir=", StringComparison.Ordinal))
            {
                dataDir = TrimQuotes(arg[11..]);
                continue;
            }

            if (lower.StartsWith("--folder=", StringComparison.Ordinal))
            {
                folder = TrimQuotes(arg[9..]);
                continue;
            }

            if (lower.StartsWith("--service-args=", StringComparison.Ordinal))
            {
                serviceArgs = TrimQuotes(arg[15..]);
            }
        }

        return new CommandLineOptions
        {
            Command = command,
            Service = service,
            Console = console,
            NoBrowser = noBrowser,
            ShowHelp = help,
            ShowVersion = version,
            Port = port,
            DataDirectory = dataDir,
            ServiceArguments = serviceArgs,
            FolderPath = folder,
            Raw = args
        };
    }

    private static string TrimQuotes(string value) => value.Trim().Trim('"');
}
