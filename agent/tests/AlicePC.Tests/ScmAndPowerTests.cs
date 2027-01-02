using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Power;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

public class ScmAndPowerTests
{
    [Fact]
    public void ServiceInstaller_Constants_AreStable()
    {
        Assert.Equal("SmartPC", ServiceInstaller.ServiceName);
        Assert.Equal("Smart PC", ServiceInstaller.DisplayName);
        Assert.Equal("service", ServiceInstaller.ServiceArguments);
        Assert.Contains("Home Lab", ServiceInstaller.ServiceDescription);
        Assert.Contains("Smart PC On Dongle", ServiceInstaller.ServiceDescription);
    }

    [Fact]
    public void ServiceInstaller_QueryState_IsReadableWithoutAdmin()
    {
        var state = ServiceInstaller.QueryState();
        Assert.False(string.IsNullOrWhiteSpace(state));
        Assert.True(
            state is "running" or "stopped" or "not_installed" or "start_pending" or "stop_pending" or "paused" ||
            state.StartsWith("unknown(error ", StringComparison.Ordinal));
    }

    [Fact]
    public void ServiceInstaller_WithoutAdministratorRights_DoesNotTouchTheSystem()
    {
        if (ServiceInstaller.IsAdministrator())
        {
            // This developer machine runs the tests with medium integrity; if run elevated,
            // do NOT execute install/uninstall from a test.
            return;
        }

        var before = ServiceInstaller.QueryState();
        var install = ServiceInstaller.Install(@"C:\nonexistent\AlicePC.exe", start: true);
        var uninstall = ServiceInstaller.Uninstall();
        var start = ServiceInstaller.Start();
        var stop = ServiceInstaller.Stop();
        foreach (var result in new[] { install, uninstall, start, stop })
        {
            Assert.False(result.Ok);
            Assert.Equal(5, result.ExitCode);
            Assert.Contains("Administrator", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(before, ServiceInstaller.QueryState());
    }

    [Fact]
    public async Task WindowsPowerActions_IsTheRealImplementation_AndRejectsUnsupportedActions()
    {
        var actions = new WindowsPowerActions();
        Assert.False(actions.IsSimulated);
        Assert.Equal("windows", actions.Name);

        // These do not touch the system and prove unsupported strings cannot reach shutdown.exe/SetSuspendState.
        var bogus = await actions.ExecuteAsync("bogus", 10, CancellationToken.None);
        Assert.False(bogus.Success);
        Assert.Contains("unsupported", bogus.Detail);
        var none = await actions.ExecuteAsync("none", 10, CancellationToken.None);
        Assert.False(none.Success);

        // Review Major: shutdown must force-close applications (nobody is at the PC to confirm "save changes");
        // hibernate keeps its normal arguments (hibernate saves state, it should not force-close apps).
        // v0.1.3: the shutdown delay is the OS /t countdown (default 10 s, configurable 0..60 s); hibernate has no /t.
        Assert.Equal("/s /f /t 10", WindowsPowerActions.ShutdownArgumentsFor("shutdown", 10));
        Assert.Equal("/s /f /t 0", WindowsPowerActions.ShutdownArgumentsFor("shutdown", 0));
        Assert.Equal("/s /f /t 60", WindowsPowerActions.ShutdownArgumentsFor("shutdown", 60));
        Assert.Equal("/s /f /t 60", WindowsPowerActions.ShutdownArgumentsFor("shutdown", 999)); // clamped
        Assert.Equal("/s /f /t 0", WindowsPowerActions.ShutdownArgumentsFor("shutdown", -5)); // clamped
        Assert.Equal("/h", WindowsPowerActions.ShutdownArgumentsFor("hibernate"));
        Assert.Equal("/h", WindowsPowerActions.ShutdownArgumentsFor("hibernate", 10));
        Assert.Equal(string.Empty, WindowsPowerActions.ShutdownArgumentsFor("sleep"));
        Assert.Equal(string.Empty, WindowsPowerActions.ShutdownArgumentsFor("bogus"));
        Assert.Equal("/s /f /t 0", WindowsPowerActions.ImmediateShutdownArguments);
        Assert.Contains("/f", WindowsPowerActions.ImmediateShutdownArguments);

        // Cancel of a scheduled shutdown is shutdown.exe /a; hibernate/sleep have no OS-side timer to abort.
        Assert.Equal("/a", WindowsPowerActions.AbortArgumentsFor("shutdown"));
        Assert.Equal(string.Empty, WindowsPowerActions.AbortArgumentsFor("hibernate"));
        Assert.Equal(string.Empty, WindowsPowerActions.AbortArgumentsFor("sleep"));
        var abortHibernate = await actions.AbortAsync("hibernate", CancellationToken.None);
        Assert.True(abortHibernate.Success);
        Assert.Contains("agent-side", abortHibernate.Detail);
        var abortBogus = await actions.AbortAsync("bogus", CancellationToken.None);
        Assert.False(abortBogus.Success);
    }

    [Fact]
    public async Task SimulatedPowerActions_IsSimulated_AndNeverExecutesRealPowerActions()
    {
        var log = new RecordingLogger();
        var resumed = 0;
        var actions = new SimulatedPowerActions(log, resumeDelayMs: 60)
        {
            OnSimulatedResume = _ => Interlocked.Increment(ref resumed),
        };
        Assert.True(actions.IsSimulated);
        Assert.Equal("simulated", actions.Name);

        var sleep = await actions.ExecuteAsync("sleep", 10, CancellationToken.None);
        Assert.True(sleep.Success);
        Assert.Contains("simulated sleep", sleep.Detail);

        var hibernate = await actions.ExecuteAsync("hibernate", 0, CancellationToken.None);
        Assert.True(hibernate.Success);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref resumed) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, Volatile.Read(ref resumed));

        var shutdown = await actions.ExecuteAsync("shutdown", 0, CancellationToken.None);
        Assert.True(shutdown.Success);
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref resumed) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, Volatile.Read(ref resumed));
        Assert.True(log.Contains("FAKE_POWER action=sleep simulated=true"));
        Assert.True(log.Contains("FAKE_POWER action=hibernate simulated=true"));
        Assert.True(log.Contains("FAKE_POWER action=shutdown simulated=true"));

        var bogus = await actions.ExecuteAsync("bogus", 10, CancellationToken.None);
        Assert.False(bogus.Success);

        // Simulated abort (cancel of a scheduled simulated action): no real shutdown.exe /a is executed.
        var abort = await actions.AbortAsync("shutdown", CancellationToken.None);
        Assert.True(abort.Success);
        Assert.True(log.Contains("FAKE_POWER action=abort"));
    }

    [Fact]
    public void DefaultOptions_MatchDocumentedProtocolTimings_AndUseRealPowerActions()
    {
        var options = new AgentOptions();

        Assert.Equal(TimeSpan.FromSeconds(5), options.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(2), options.ReconnectInterval);
        Assert.Equal(TimeSpan.FromSeconds(4), options.HandshakeTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), options.WatchdogGetAfter);
        Assert.Equal(TimeSpan.FromSeconds(25), options.WatchdogDeadAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ConfigRetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(35), options.ActionWatchdogHibernate);
        Assert.Equal(TimeSpan.FromSeconds(40), options.ActionWatchdogSleep);
        Assert.Equal(TimeSpan.FromSeconds(75), options.ActionWatchdogShutdown);
        Assert.False(options.DevMode);
        // v0.1.2: ACL hardening is opt-in (the installed service sets HardenDataAcl=true); the default options
        // (and the dev console) never re-ACL an arbitrary data directory.
        Assert.False(options.HardenDataAcl);
        Assert.False(options.AllowNonCanonicalDataAcl);
        Assert.True(options.EnablePipe);
        Assert.Equal(PipeProtocol.DefaultPipeName, options.PipeName);
        Assert.IsType<WindowsPowerActions>(options.PowerActions);
        Assert.False(options.PowerActions.IsSimulated);
        Assert.Equal("auto", options.TransportName);
        Assert.Equal(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SmartPC"), options.DataDirectory);
        Assert.Equal("0.7.14", options.AgentVersion);
        // v0.1.3: power actions are delayed by config powerDelaySeconds (default 10 s, 0..60 s); the override is
        // null in production (tests/dev demos may set it).
        Assert.Null(options.ActionDelayOverride);
        Assert.Equal(10, AgentConfig.DefaultPowerDelaySeconds);
        Assert.NotNull(options.DetectMac);
        Assert.NotNull(options.DetectAdapters);
    }

    [Fact]
    public void BuildInfo_Version_IsProductVersion()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+", BuildInfo.Version);
        Assert.Equal("Smart PC", BuildInfo.ProductName);
    }

    [Fact]
    public void PipeProtocol_CommandNames_AreStableAndExtensible()
    {
        Assert.Equal("SmartPC.Agent.v1", PipeProtocol.DefaultPipeName);
        Assert.Equal("status", PipeProtocol.CmdStatus);
        Assert.Equal("getconfig", PipeProtocol.CmdGetConfig);
        Assert.Equal("setconfig", PipeProtocol.CmdSetConfig);
        Assert.Equal("testwol", PipeProtocol.CmdTestWol);
        Assert.Equal("runAction", PipeProtocol.CmdRunAction);
        Assert.Equal("unknown_cmd", PipeProtocol.ErrUnknownCmd);
        Assert.Equal("invalid_config", PipeProtocol.ErrInvalidConfig);
    }
}
