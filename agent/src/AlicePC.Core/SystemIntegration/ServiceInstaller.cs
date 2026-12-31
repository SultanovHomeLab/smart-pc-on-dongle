using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlicePC.SystemIntegration;

public sealed record ScmResult(bool Ok, string Message, int ExitCode = 0);

/// <summary>
/// Installs/removes the Smart PC Windows service via the Service Control Manager (no sc.exe quoting issues).
/// Must run elevated; every operation checks for administrator rights before touching the SCM.
/// </summary>
public static class ServiceInstaller
{
    // v0.5.0: brand "Home Lab", program/service "Smart PC", device "Smart PC On Dongle". The legacy
    // "AlicePC" service is stopped and removed by the installer's legacy migration before this one is installed.
    public const string ServiceName = "SmartPC";
    public const string DisplayName = "Smart PC";
    public const string ServiceDescription = "Home Lab Smart PC: communicates with the Smart PC On Dongle (USB/Wi-Fi) and controls the PC power state.";
    public const string ServiceArguments = "service";

    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAutoStart = 0x2;
    private const uint ServiceErrorNormal = 0x1;
    private const uint ServiceControlStop = 0x1;
    private const uint ServiceStopped = 0x1;
    private const uint ServiceStopPending = 0x3;
    private const uint ServiceRunning = 0x4;
    private const uint ServiceStartPending = 0x2;
    private const uint ServiceContinuePending = 0x5;
    private const uint ServicePausePending = 0x6;
    private const uint ServicePaused = 0x7;
    private const int ErrorServiceNotInstalled = 1060;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceMarkedForDelete = 1072;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;

    private const uint ServiceConfigDescription = 1;
    private const uint ServiceConfigFailureActions = 2;
    private const uint ServiceConfigFailureActionsFlag = 4;

    private const uint ScActionRestart = 1;

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Creates or updates the service (auto start, LocalSystem, recovery = restart 5s/10s/30s) and optionally starts it.</summary>
    public static ScmResult Install(string? exePath = null, bool start = false)
    {
        if (!IsAdministrator())
        {
            return new ScmResult(false, "Administrator privileges are required", 5);
        }

        exePath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            return new ScmResult(false, $"Agent executable not found: {exePath ?? "(null)"}", 1);
        }

        var binaryPath = $"\"{exePath}\" {ServiceArguments}";
        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"OpenSCManager failed: {Describe(error)}", error);
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, ServiceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                var openError = Marshal.GetLastWin32Error();
                if (openError != ErrorServiceNotInstalled)
                {
                    return new ScmResult(false, $"OpenService failed: {Describe(openError)}", openError);
                }

                service = CreateService(
                    scm,
                    ServiceName,
                    DisplayName,
                    ServiceAllAccess,
                    ServiceWin32OwnProcess,
                    ServiceAutoStart,
                    ServiceErrorNormal,
                    binaryPath,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null);
                if (service == IntPtr.Zero)
                {
                    var createError = Marshal.GetLastWin32Error();
                    return new ScmResult(false, $"CreateService failed: {Describe(createError)}", createError);
                }
            }
            else
            {
                if (!ChangeServiceConfig(
                        service,
                        ServiceWin32OwnProcess,
                        ServiceAutoStart,
                        ServiceErrorNormal,
                        binaryPath,
                        null,
                        IntPtr.Zero,
                        null,
                        null,
                        null,
                        DisplayName))
                {
                    var changeError = Marshal.GetLastWin32Error();
                    return new ScmResult(false, $"ChangeServiceConfig failed: {Describe(changeError)}", changeError);
                }
            }

            var description = SetDescription(service);
            var recovery = SetRecovery(service);
            if (!description.Ok)
            {
                return description;
            }

            if (!recovery.Ok)
            {
                return recovery;
            }

            var message = $"Service '{ServiceName}' installed/updated ({binaryPath}), start=auto, account=LocalSystem, recovery=restart 5s/10s/30s";
            if (!start)
            {
                return new ScmResult(true, message, 0);
            }

            var startResult = StartServiceHandle(service);
            return startResult.Ok
                ? new ScmResult(true, message + "; started", 0)
                : new ScmResult(false, $"{message}; start failed: {startResult.Message}", startResult.ExitCode == 0 ? 1 : startResult.ExitCode);
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }

            CloseServiceHandle(scm);
        }
    }

    /// <summary>Stops (if running) and deletes the service. Idempotent: succeeds when the service is not installed.</summary>
    public static ScmResult Uninstall()
    {
        if (!IsAdministrator())
        {
            return new ScmResult(false, "Administrator privileges are required", 5);
        }

        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"OpenSCManager failed: {Describe(error)}", error);
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, ServiceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                var openError = Marshal.GetLastWin32Error();
                if (openError == ErrorServiceNotInstalled)
                {
                    return new ScmResult(true, "Service is not installed", 0);
                }

                return new ScmResult(false, $"OpenService failed: {Describe(openError)}", openError);
            }

            var stop = StopServiceHandle(service, TimeSpan.FromSeconds(15));
            if (!stop.Ok)
            {
                return stop;
            }

            if (!DeleteService(service))
            {
                var deleteError = Marshal.GetLastWin32Error();
                if (deleteError != ErrorServiceMarkedForDelete)
                {
                    return new ScmResult(false, $"DeleteService failed: {Describe(deleteError)}", deleteError);
                }
            }

            return new ScmResult(true, $"Service '{ServiceName}' stopped and removed", 0);
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }

            CloseServiceHandle(scm);
        }
    }

    public static ScmResult Start()
    {
        if (!IsAdministrator())
        {
            return new ScmResult(false, "Administrator privileges are required", 5);
        }

        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"OpenSCManager failed: {Describe(error)}", error);
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, ServiceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                return new ScmResult(false, $"OpenService failed: {Describe(error)}", error);
            }

            return StartServiceHandle(service);
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }

            CloseServiceHandle(scm);
        }
    }

    public static ScmResult Stop()
    {
        if (!IsAdministrator())
        {
            return new ScmResult(false, "Administrator privileges are required", 5);
        }

        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"OpenSCManager failed: {Describe(error)}", error);
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, ServiceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                return error == ErrorServiceNotInstalled
                    ? new ScmResult(true, "Service is not installed", 0)
                    : new ScmResult(false, $"OpenService failed: {Describe(error)}", error);
            }

            return StopServiceHandle(service, TimeSpan.FromSeconds(15));
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }

            CloseServiceHandle(scm);
        }
    }

    /// <summary>Read-only service state query; works for non-elevated users. Returns "not_installed" or running/stopped/...</summary>
    public static string QueryState()
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return $"unknown(error {Marshal.GetLastWin32Error()})";
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenService(scm, ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                return error == ErrorServiceNotInstalled ? "not_installed" : $"unknown(error {error})";
            }

            if (!QueryServiceStatus(service, out var status))
            {
                return $"unknown(error {Marshal.GetLastWin32Error()})";
            }

            return status.dwCurrentState switch
            {
                ServiceStopped => "stopped",
                ServiceStartPending => "start_pending",
                ServiceStopPending => "stop_pending",
                ServiceRunning => "running",
                ServiceContinuePending => "continue_pending",
                ServicePausePending => "pause_pending",
                ServicePaused => "paused",
                _ => $"state_{status.dwCurrentState}",
            };
        }
        finally
        {
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
            }

            CloseServiceHandle(scm);
        }
    }

    private static ScmResult SetDescription(IntPtr service)
    {
        var info = new ServiceDescriptionInfo { lpDescription = ServiceDescription };
        if (!ChangeServiceConfig2(service, ServiceConfigDescription, ref info))
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"Setting service description failed: {Describe(error)}", error);
        }

        return new ScmResult(true, "description set", 0);
    }

    private static ScmResult SetRecovery(IntPtr service)
    {
        var actions = new[]
        {
            new ScAction { Type = ScActionRestart, Delay = 5000 },
            new ScAction { Type = ScActionRestart, Delay = 10000 },
            new ScAction { Type = ScActionRestart, Delay = 30000 },
        };

        var size = Marshal.SizeOf<ScAction>();
        var pointer = Marshal.AllocHGlobal(size * actions.Length);
        try
        {
            for (var i = 0; i < actions.Length; i++)
            {
                Marshal.StructureToPtr(actions[i], IntPtr.Add(pointer, i * size), false);
            }

            var info = new ServiceFailureActions
            {
                dwResetPeriod = 86400,
                lpRebootMsg = null,
                lpCommand = null,
                cActions = (uint)actions.Length,
                lpsaActions = pointer,
            };

            if (!ChangeServiceConfig2(service, ServiceConfigFailureActions, ref info))
            {
                var error = Marshal.GetLastWin32Error();
                return new ScmResult(false, $"Setting service recovery actions failed: {Describe(error)}", error);
            }

            var flag = new ServiceFailureActionsFlag { fFailureActionsOnNonCrashFailures = true };
            if (!ChangeServiceConfig2(service, ServiceConfigFailureActionsFlag, ref flag))
            {
                var error = Marshal.GetLastWin32Error();
                return new ScmResult(false, $"Setting failure-actions flag failed: {Describe(error)}", error);
            }

            return new ScmResult(true, "recovery set", 0);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static ScmResult StartServiceHandle(IntPtr service)
    {
        if (QueryServiceStatus(service, out var before) && before.dwCurrentState == ServiceRunning)
        {
            return new ScmResult(true, "already running", 0);
        }

        if (!StartService(service, 0, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorServiceAlreadyRunning)
            {
                return new ScmResult(false, $"StartService failed: {Describe(error)}", error);
            }
        }

        var deadline = Environment.TickCount64 + 20000;
        while (Environment.TickCount64 < deadline)
        {
            if (!QueryServiceStatus(service, out var status))
            {
                var error = Marshal.GetLastWin32Error();
                return new ScmResult(false, $"QueryServiceStatus failed: {Describe(error)}", error);
            }

            if (status.dwCurrentState == ServiceRunning)
            {
                return new ScmResult(true, "running", 0);
            }

            if (status.dwCurrentState == ServiceStopped)
            {
                var code = status.dwWin32ExitCode;
        return new ScmResult(false, $"Service stopped right after start (win32={code}); see %ProgramData%\\SmartPC\\logs\\agent.log", code == 0 ? 1 : (int)code);
            }

            Thread.Sleep(250);
        }

        return new ScmResult(false, "Service did not reach the RUNNING state within 20 s", 1);
    }

    private static ScmResult StopServiceHandle(IntPtr service, TimeSpan timeout)
    {
        if (!QueryServiceStatus(service, out var status))
        {
            var error = Marshal.GetLastWin32Error();
            return new ScmResult(false, $"QueryServiceStatus failed: {Describe(error)}", error);
        }

        if (status.dwCurrentState == ServiceStopped)
        {
            return new ScmResult(true, "already stopped", 0);
        }

        var control = ControlService(service, ServiceControlStop, out var ignored);
        if (!control)
        {
            var error = Marshal.GetLastWin32Error();
            if (error is not (ErrorServiceNotActive or ErrorServiceAlreadyRunning))
            {
                // A pending stop/start can reject the control; keep polling before giving up.
                if (error != 1061)
                {
                    return new ScmResult(false, $"ControlService(STOP) failed: {Describe(error)}", error);
                }
            }
        }

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (!QueryServiceStatus(service, out status))
            {
                var error = Marshal.GetLastWin32Error();
                return new ScmResult(false, $"QueryServiceStatus failed: {Describe(error)}", error);
            }

            if (status.dwCurrentState == ServiceStopped)
            {
                return new ScmResult(true, "stopped", 0);
            }

            Thread.Sleep(200);
        }

        return new ScmResult(false, $"Service did not stop within {timeout.TotalSeconds:0} s", 1);
    }

    private static string Describe(int error) => $"{error} ({new Win32Exception(error).Message})";

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceDescriptionInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public uint Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceFailureActions
    {
        public uint dwResetPeriod;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpRebootMsg;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpCommand;

        public uint cActions;
        public IntPtr lpsaActions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActionsFlag
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fFailureActionsOnNonCrashFailures;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateService(
        IntPtr scManager,
        string serviceName,
        string displayName,
        uint desiredAccess,
        uint serviceType,
        uint startType,
        uint errorControl,
        string binaryPathName,
        string? loadOrderGroup,
        IntPtr tagId,
        string? dependencies,
        string? serviceStartName,
        string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(
        IntPtr service,
        uint serviceType,
        uint startType,
        uint errorControl,
        string? binaryPathName,
        string? loadOrderGroup,
        IntPtr tagId,
        string? dependencies,
        string? serviceStartName,
        string? password,
        string? displayName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref ServiceDescriptionInfo info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref ServiceFailureActions info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref ServiceFailureActionsFlag info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, int argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
