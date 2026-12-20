using System.Runtime.InteropServices;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Logging;

namespace AnexarPdf.Service.Interop;

public sealed class SessionLauncher
{
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint NormalPriorityClass = 0x00000020;

    private readonly RotatingFileLogger _logger;

    public SessionLauncher(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public uint? ResolveTargetSessionId(string? preferredUserName)
    {
        string? normalizedTargetUser = StripDomain(preferredUserName);

        IntPtr sessionInfoPtr = IntPtr.Zero;
        try
        {
            if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, out sessionInfoPtr, out int count))
            {
                int dataSize = Marshal.SizeOf<WTS_SESSION_INFO>();
                uint? firstActiveSession = null;

                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(IntPtr.Add(sessionInfoPtr, i * dataSize));
                    if (info.State != WTS_CONNECTSTATE_CLASS.WTSActive || info.SessionID == 0)
                    {
                        continue;
                    }

                    firstActiveSession ??= info.SessionID;

                    if (!string.IsNullOrWhiteSpace(normalizedTargetUser))
                    {
                        string? sessionUser = GetSessionUserName(info.SessionID);
                        if (string.Equals(sessionUser, normalizedTargetUser, StringComparison.OrdinalIgnoreCase))
                        {
                            return info.SessionID;
                        }
                    }
                }

                uint consoleSession = WTSGetActiveConsoleSessionId();
                if (consoleSession != 0xFFFFFFFF && consoleSession != 0)
                {
                    return consoleSession;
                }

                return firstActiveSession;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Error al enumerar sesiones WTS: {ex.Message}");
        }
        finally
        {
            if (sessionInfoPtr != IntPtr.Zero)
            {
                WTSFreeMemory(sessionInfoPtr);
            }
        }

        uint fallbackConsole = WTSGetActiveConsoleSessionId();
        return fallbackConsole == 0xFFFFFFFF || fallbackConsole == 0 ? null : fallbackConsole;
    }

    public bool TryLaunchAgentInSession(string? preferredUserName)
    {
        uint? sessionId = ResolveTargetSessionId(preferredUserName);
        if (sessionId is null)
        {
            _logger.Warn("No se encontro una sesion interactiva activa para iniciar el agente.");
            return false;
        }

        string agentPath = Path.Combine(AppContext.BaseDirectory, AppConstants.AgentExecutableName);
        if (!File.Exists(agentPath))
        {
            _logger.Error($"No se encontro el ejecutable del agente en '{agentPath}'.");
            return false;
        }

        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr environmentBlock = IntPtr.Zero;
        PROCESS_INFORMATION procInfo = default;

        try
        {
            if (!WTSQueryUserToken(sessionId.Value, out userToken))
            {
                _logger.Warn($"WTSQueryUserToken fallo para sesion {sessionId.Value}. Win32={Marshal.GetLastWin32Error()}");
                return false;
            }

            if (!DuplicateTokenEx(
                userToken,
                TokenAssignPrimary | TokenDuplicate | TokenQuery,
                IntPtr.Zero,
                SECURITY_IMPERSONATION_LEVEL.SecurityIdentification,
                TOKEN_TYPE.TokenPrimary,
                out primaryToken))
            {
                _logger.Warn($"DuplicateTokenEx fallo. Win32={Marshal.GetLastWin32Error()}");
                return false;
            }

            if (!CreateEnvironmentBlock(out environmentBlock, primaryToken, false))
            {
                _logger.Warn($"CreateEnvironmentBlock fallo. Win32={Marshal.GetLastWin32Error()}");
                return false;
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default"
            };

            string commandLine = $"\"{agentPath}\"";
            bool created = CreateProcessAsUser(
                primaryToken,
                agentPath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                NormalPriorityClass | CreateUnicodeEnvironment,
                environmentBlock,
                AppContext.BaseDirectory,
                ref startupInfo,
                out procInfo);

            if (!created)
            {
                _logger.Error($"CreateProcessAsUser fallo en sesion {sessionId.Value}. Win32={Marshal.GetLastWin32Error()}");
                return false;
            }

            _logger.Info($"Agente iniciado desde Sesion 0 en la sesion interactiva {sessionId.Value} (PID {procInfo.dwProcessId}).");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Excepcion al lanzar el agente en sesion interactiva.", ex);
            return false;
        }
        finally
        {
            if (procInfo.hThread != IntPtr.Zero) CloseHandle(procInfo.hThread);
            if (procInfo.hProcess != IntPtr.Zero) CloseHandle(procInfo.hProcess);
            if (environmentBlock != IntPtr.Zero) DestroyEnvironmentBlock(environmentBlock);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    public static string? StripDomain(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        int slashIndex = userName.LastIndexOf('\\');
        return slashIndex >= 0 && slashIndex < userName.Length - 1
            ? userName[(slashIndex + 1)..]
            : userName.Trim();
    }

    private static string? GetSessionUserName(uint sessionId)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSUserName, out IntPtr buffer, out uint bytes))
        {
            return null;
        }

        try
        {
            return bytes > 0 ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr hServer,
        int reserved,
        int version,
        out IntPtr ppSessionInfo,
        out int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer,
        uint sessionId,
        WTS_INFO_CLASS wtsInfoClass,
        out IntPtr ppBuffer,
        out uint pBytesReturned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        SECURITY_IMPERSONATION_LEVEL impersonationLevel,
        TOKEN_TYPE tokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(
        out IntPtr lpEnvironment,
        IntPtr hToken,
        bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        string? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive = 0
    }

    private enum WTS_INFO_CLASS
    {
        WTSUserName = 5
    }

    private enum SECURITY_IMPERSONATION_LEVEL
    {
        SecurityIdentification = 1
    }

    private enum TOKEN_TYPE
    {
        TokenPrimary = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionID;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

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
}
