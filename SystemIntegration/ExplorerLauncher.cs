using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DayZPulse.SystemIntegration;

/// <summary>
/// Открывает папку (или выделяет файл) в проводнике Windows.
///
/// Тонкость: панель обычно работает службой Windows (сессия 0). Окно, открытое
/// из сессии службы, пользователь не видит, а <c>SetForegroundWindow</c> из
/// чужой сессии не сработает. Поэтому:
///   1. служба запускает НАШ exe в сессии активного пользователя командой
///      <c>reveal-folder --folder=&lt;путь&gt;</c> (CreateProcessAsUser/WithToken);
///   2. уже этот процесс (он в пользовательской сессии, на его рабочем столе)
///      открывает проводник и выводит окно на передний план.
/// В режиме трея (интерактивный процесс) шаг 1 не нужен — открываем сразу.
/// </summary>
public static class ExplorerLauncher
{
    /// <summary>Результат попытки открыть папку.</summary>
    public sealed record Result(bool Ok, string? Error);

    /// <summary>
    /// Открывает путь в проводнике. Если вызов пришёл из службы (не
    /// интерактивный процесс) — перезапускает наш exe в сессии пользователя.
    /// </summary>
    public static Result OpenFolder(string path, bool inUserSession = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new Result(false, "Не указан путь.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex)
        {
            return new Result(false, "Некорректный путь: " + ex.Message);
        }

        // Выделяем файл в его папке; для каталога открываем сам каталог.
        var isFile = File.Exists(full);

        if (!isFile && !Directory.Exists(full))
        {
            // Папки может ещё не быть (логи создаются позже) — открываем
            // ближайший существующий родитель.
            var parent = NearestExisting(full);
            if (parent is null)
            {
                return new Result(false, "Папка не найдена.");
            }

            full = parent;
            isFile = false;
        }

        // В Linux нет сессий и окон, как в Windows: файловый менеджер
        // открывается обычным запуском xdg-open, если у пользователя есть
        // графическая сессия.
        if (!OperatingSystem.IsWindows())
        {
            return OpenViaXdg(full, isFile);
        }

        // Из службы (сессия 0) окно пользователю не показать: перезапускаем
        // наш exe в сессии пользователя, и уже он открывает проводник.
        if (!inUserSession && !Environment.UserInteractive)
        {
            return RelaunchInUserSession(full);
        }

        // Здесь мы уже на рабочем столе пользователя — открываем и выводим окно.
        return ShowExplorer(full, isFile);
    }

    /// <summary>
    /// Открывает путь в файловом менеджере Linux через <c>xdg-open</c>. Работает,
    /// только если у процесса есть графическая сессия (обычная раскладка —
    /// панель поверх SSH, тогда команда недоступна и путь просто копируется).
    /// </summary>
    private static Result OpenViaXdg(string full, bool isFile)
    {
        try
        {
            var target = isFile ? Path.GetDirectoryName(full) ?? full : full;

            var psi = new ProcessStartInfo
            {
                FileName = "xdg-open",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add(target);

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new Result(false, ResultHint);
            }

            // Не ждём завершения: xdg-open может держать родительский процесс.
            return new Result(true, null);
        }
        catch (Exception ex)
        {
            return new Result(false, $"{ResultHint} ({ex.Message})");
        }
    }

    private const string ResultHint =
        "Открытие папки через xdg-open недоступно (нет графической сессии или утилиты). " +
        "Путь скопируйте вручную.";

    private static string? NearestExisting(string path)
    {
        var current = File.Exists(path) ? Path.GetDirectoryName(path) : path;

        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    // -------------------------------------------------- интерактивное открытие

    private static Result ShowExplorer(string full, bool isFile)
    {
        var arguments = isFile ? $"/select,\"{full}\"" : $"\"{full}\"";

        // Разрешаем любому процессу вывести окно на передний план: иначе
        // Windows (foreground lock) оставила бы проводник за браузером.
        try { AllowSetForegroundWindow(ASFW_ANY); } catch { /* не критично */ }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = false
            };

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            return new Result(false, "Не удалось открыть проводник: " + ex.Message);
        }

        // Проводник открывается за браузером — поднимаем его окно и разворачиваем.
        var target = isFile ? Path.GetDirectoryName(full) : full;
        BringExplorerToFront(target);

        return new Result(true, null);
    }

    /// <summary>
    /// Ищет окно проводника для этого пути и выводит его на передний план.
    /// Окна explorer.exe переиспользуются, поэтому ищем по заголовку сегмента
    /// пути, а если не нашли — берём последнее созданное окно проводника.
    /// </summary>
    private static void BringExplorerToFront(string? path)
    {
        var target = (path ?? "").TrimEnd('\\', '/');
        var leaf = Path.GetFileName(target);

        // Даём проводнику время создать/переиспользовать окно.
        for (var attempt = 0; attempt < 12; attempt++)
        {
            IntPtr match = IntPtr.Zero;
            IntPtr lastCabinet = IntPtr.Zero;

            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd))
                {
                    return true;
                }

                var cls = ClassName(hwnd);
                if (!string.Equals(cls, "CabinetWClass", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                lastCabinet = hwnd;

                if (leaf.Length > 0 &&
                    Title(hwnd).Contains(leaf, StringComparison.OrdinalIgnoreCase))
                {
                    match = hwnd;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            var hwndTarget = match != IntPtr.Zero ? match : lastCabinet;

            if (hwndTarget != IntPtr.Zero)
            {
                // Разворачиваем и выводим вперёд; SwitchToThisWindow — надёжный
                // обход foreground-lock, если SetForegroundWindow не сработал.
                ShowWindow(hwndTarget, SW_RESTORE);
                try { SetForegroundWindow(hwndTarget); } catch { /* не критично */ }
                try { SwitchToThisWindow(hwndTarget, true); } catch { /* не критично */ }
                return;
            }

            Thread.Sleep(120);
        }
    }

    private static string ClassName(IntPtr hwnd)
    {
        var buffer = new System.Text.StringBuilder(256);
        GetClassName(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static string Title(IntPtr hwnd)
    {
        var buffer = new System.Text.StringBuilder(512);
        GetWindowText(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    // -------------------------------------------- перезапуск в сессии пользователя

    private static Result RelaunchInUserSession(string full)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            return new Result(false, "Не удалось определить путь к панели.");
        }

        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            return new Result(false, "Нет активной пользовательской сессии.");
        }

        IntPtr token = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;

        try
        {
            // Токен интерактивного пользователя в сессии. У LocalSystem есть
            // нужная привилегия SeTcbPrivilege, поэтому вызов проходит.
            if (!WTSQueryUserToken(sessionId, out token))
            {
                return new Result(false, "Не удалось получить токен пользователя: " +
                    new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            if (!CreateEnvironmentBlock(out environment, token, false))
            {
                environment = IntPtr.Zero;
            }

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\default"
            };

            // CREATE_UNICODE_ENVIRONMENT обязателен, раз передаём блок окружения.
            const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
            var commandLine = $"\"{exe}\" reveal-folder --folder=\"{full}\"";

            // Служба LocalSystem: привилегии назначения primary-токена и квот
            // у неё есть, но выключены по умолчанию.
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            var created = CreateProcessAsUser(
                token, null, commandLine,
                IntPtr.Zero, IntPtr.Zero, false,
                CREATE_UNICODE_ENVIRONMENT, environment, null,
                ref si, out var pi);

            if (!created)
            {
                // Резервный путь: CreateProcessWithTokenW обходится только
                // привилегией SeImpersonate (у службы включена).
                created = CreateProcessWithTokenW(
                    token, 0, null, commandLine,
                    CREATE_UNICODE_ENVIRONMENT, environment, null,
                    ref si, out pi);
            }

            if (!created)
            {
                return new Result(false, "Не удалось открыть папку в сессии пользователя: " +
                    new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            try { CloseHandle(pi.hProcess); } catch { /* не критично */ }
            try { CloseHandle(pi.hThread); } catch { /* не критично */ }

            return new Result(true, null);
        }
        catch (Exception ex)
        {
            return new Result(false, ex.Message);
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                try { DestroyEnvironmentBlock(environment); } catch { /* не критично */ }
            }

            if (token != IntPtr.Zero)
            {
                try { CloseHandle(token); } catch { /* не критично */ }
            }
        }
    }

    // ---------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const int SW_RESTORE = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr hToken,
        uint dwLogonFlags,
        string? lpApplicationName,
        string lpCommandLine,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    /// <summary>
    /// Включает привилегию текущего процесса. Нужно службе LocalSystem: её
    /// токен-привилегии есть, но выключены по умолчанию.
    /// </summary>
    private static void EnablePrivilege(string name)
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
            {
                return;
            }

            if (!LookupPrivilegeValue(null, name, out var luid))
            {
                return;
            }

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES
                {
                    Luid = new LUID { LowPart = (uint)luid, HighPart = (int)(luid >> 32) },
                    Attributes = SE_PRIVILEGE_ENABLED
                }
            };

            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Привилегия могла быть недоступна — не критично.
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                try { CloseHandle(token); } catch { /* не критично */ }
            }
        }
    }
}
