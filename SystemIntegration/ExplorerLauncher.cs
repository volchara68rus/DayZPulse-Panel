using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DayZPulse.SystemIntegration;

/// <summary>
/// Открывает папку (или выделяет файл) в проводнике Windows.
///
/// Тонкость: панель обычно работает службой Windows (сессия 0), и запущенный
/// из неё <c>explorer.exe</c> пользователь не увидит — окно откроется в
/// невидимой сессии службы. Поэтому в режиме службы процесс запускается в
/// сессии активного пользователя через <c>CreateProcessAsUser</c> с его
/// токеном (<c>WTSQueryUserToken</c>). В режиме трея (интерактивный процесс)
/// достаточно обычного запуска.
/// </summary>
public static class ExplorerLauncher
{
    /// <summary>Результат попытки открыть папку.</summary>
    public sealed record Result(bool Ok, string? Error);

    public static Result OpenFolder(string path)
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

        // Выделяем файл в его папке; для каталога просто открываем его.
        var isFile = File.Exists(full);
        var isDir = Directory.Exists(full);

        if (!isFile && !isDir)
        {
            // Папки может ещё не быть (например, логи создаются позже) —
            // открываем ближайший существующий родитель.
            var parent = NearestExisting(full);
            if (parent is null)
            {
                return new Result(false, "Папка не найдена.");
            }

            full = parent;
            isDir = true;
        }

        var arguments = isFile ? $"/select,\"{full}\"" : $"\"{full}\"";

        // Сначала пробуем сессию активного пользователя: это верный путь для
        // режима службы. Если не вышло (трея нет / нет прав) — обычный запуск.
        if (TryLaunchInActiveSession(arguments, out var sessionError))
        {
            return new Result(true, null);
        }

        if (TryLaunchHere(arguments, out var hereError))
        {
            return new Result(true, null);
        }

        return new Result(false, hereError ?? sessionError ?? "Не удалось открыть проводник.");
    }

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

    // ------------------------------------------------------ интерактивный запуск

    private static bool TryLaunchHere(string arguments, out string? error)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = false
            };

            Process.Start(psi);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // -------------------------------------------------- запуск в сессии пользователя

    private static bool TryLaunchInActiveSession(string arguments, out string? error)
    {
        error = null;

        // Интерактивный процесс (трей) — обычный запуск уже сработал бы, но и
        // здесь он попадёт в нужную сессию.
        if (Environment.UserInteractive)
        {
            return false;
        }

        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            error = "Нет активной пользовательской сессии.";
            return false;
        }

        IntPtr token = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;

        try
        {
            // Токен интерактивного пользователя в сессии. LocalSystem имеет
            // нужную привилегию SeTcbPrivilege, поэтому вызов проходит.
            if (!WTSQueryUserToken(sessionId, out token))
            {
                error = "Не удалось получить токен пользователя: " +
                        new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            if (!CreateEnvironmentBlock(out environment, token, false))
            {
                // Без окружения процесс тоже стартует — просто не критично.
                environment = IntPtr.Zero;
            }

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\default"
            };

            // CREATE_UNICODE_ENVIRONMENT обязателен, раз передаём блок
            // окружения из CreateEnvironmentBlock (иначе он трактуется как ANSI).
            const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
            var commandLine = $"explorer.exe {arguments}";

            // Служба LocalSystem: нужны привилегии назначения primary-токена и
            // квот — они у неё есть, но выключены по умолчанию.
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            var created = CreateProcessAsUser(
                token,
                null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_UNICODE_ENVIRONMENT,
                environment,
                null,
                ref si,
                out var pi);

            if (!created)
            {
                // Резервный путь: CreateProcessWithTokenW обходится только
                // привилегией SeImpersonate (у службы включена), поэтому
                // работает даже если токен-привилегии недоступны.
                created = CreateProcessWithTokenW(
                    token,
                    0,
                    null,
                    commandLine,
                    CREATE_UNICODE_ENVIRONMENT,
                    environment,
                    null,
                    ref si,
                    out pi);
            }

            if (!created)
            {
                error = "Не удалось запустить проводник в сессии пользователя: " +
                        new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            // Закрываем дескрипторы созданного процесса: сам процесс продолжит
            // работу, а панель не будет держать лишние ссылки.
            try { CloseHandle(pi.hProcess); } catch { /* не критично */ }
            try { CloseHandle(pi.hThread); } catch { /* не критично */ }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
