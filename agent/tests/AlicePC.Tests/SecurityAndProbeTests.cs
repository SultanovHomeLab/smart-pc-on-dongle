using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

/// <summary>Hardening checks from the review: pipe ACL, pipe-squatting protection, COM probe scope, ProgramData ACL.</summary>
public class SecurityAndProbeTests
{
    private static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);

    [Fact]
    public void PipeAcl_AllowsInteractiveOnly_DeniesNetworkAndAnonymous_NoAuthenticatedUsersWrite()
    {
        var security = PipeServer.CreatePipeSecurity();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var authenticated = Sid(WellKnownSidType.AuthenticatedUserSid);
        var interactive = Sid(WellKnownSidType.InteractiveSid);
        var system = Sid(WellKnownSidType.LocalSystemSid);
        var admins = Sid(WellKnownSidType.BuiltinAdministratorsSid);
        var network = Sid(WellKnownSidType.NetworkSid);
        var anonymous = Sid(WellKnownSidType.AnonymousSid);
        var current = WindowsIdentity.GetCurrent().User;

        // No blanket grant to every authenticated user (the old, too-broad ACL).
        Assert.DoesNotContain(rules, r => r.AccessControlType == AccessControlType.Allow && authenticated.Equals(r.IdentityReference));
        // Interactive sessions (the tray) get read/write only — not FullControl.
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && interactive.Equals(r.IdentityReference) && r.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite) && !r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        // SYSTEM, Administrators and the creating account keep FullControl (needed for additional pipe instances).
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && system.Equals(r.IdentityReference) && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && admins.Equals(r.IdentityReference) && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.NotNull(current);
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && current!.Equals(r.IdentityReference) && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        // Remote and anonymous logons are explicitly denied.
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && network.Equals(r.IdentityReference));
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && anonymous.Equals(r.IdentityReference));
    }

    [Fact]
    public async Task PipeClient_DefaultServerVerification_RejectsForeignServerProcess()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        var errors = new List<string>();
        // Production default: verifyServerProcess=true. The pipe server here is the xUnit test host, not SmartPC.exe.
        var strict = new PipeClient(h.PipeName, connectTimeoutMs: 1500, ioTimeoutMs: 4000) { ErrorSink = e => errors.Add(e) };
        var rejected = await strict.PingAsync();
        Assert.Null(rejected);
        Assert.Contains(errors, e => e.Contains("unexpected pipe server process", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("expected SmartPC", StringComparison.Ordinal));

        // The harness client (verification disabled for tests) still talks to the same pipe.
        var lenient = h.CreatePipeClient();
        var ok = await lenient.PingAsync();
        Assert.NotNull(ok);
        Assert.True(ok!.Ok);
    }

    [Fact]
    public void SerialProvider_AutoMode_WithoutExtendedProbe_DoesNotTouchUsbPorts()
    {
        var usbCalls = 0;
        var dongleCalls = 0;
        var provider = new SerialLinkProvider(
            "0.1.1-test",
            probeTimeoutMs: 100,
            findDonglePorts: () =>
            {
                dongleCalls++;
                return new[] { "COM251" };
            },
            findUsbPorts: () =>
            {
                usbCalls++;
                return new[] { "COM252" };
            });

        var channel = provider.TryOpen(new AgentConfig { Port = new PortConfig { Mode = "auto", Probe = false } }, CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal(1, dongleCalls);
        Assert.Equal(0, usbCalls);
        Assert.Contains("COM251", provider.LastAttemptDetail);
        Assert.Contains("did not answer HELLO", provider.LastAttemptDetail);
    }

    [Fact]
    public void SerialProvider_AutoMode_WithExtendedProbe_QueriesOnlyDongleAndUsbCandidates()
    {
        var usbCalls = 0;
        var provider = new SerialLinkProvider(
            "0.1.1-test",
            probeTimeoutMs: 100,
            findDonglePorts: () => Array.Empty<string>(),
            findUsbPorts: () =>
            {
                usbCalls++;
                return new[] { "COM252" };
            });

        var channel = provider.TryOpen(new AgentConfig { Port = new PortConfig { Mode = "auto", Probe = true } }, CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal(1, usbCalls);
        Assert.Contains("COM252", provider.LastAttemptDetail);

        // With no candidates at all, the extended-search hint mentions the USB serial probe.
        var empty = new SerialLinkProvider(
            "0.1.1-test",
            probeTimeoutMs: 100,
            findDonglePorts: () => Array.Empty<string>(),
            findUsbPorts: () => Array.Empty<string>());
        Assert.Null(empty.TryOpen(new AgentConfig { Port = new PortConfig { Mode = "auto", Probe = true } }, CancellationToken.None));
        Assert.Contains("no VID_303A&PID_82A0 dongle or USB serial COM port found", empty.LastAttemptDetail);
    }

    [Fact]
    public void SerialProvider_AutoMode_NoCandidates_ReportsNoDonglePort_AndNeverEnumeratesAllPorts()
    {
        var usbCalls = 0;
        var provider = new SerialLinkProvider(
            "0.1.1-test",
            probeTimeoutMs: 100,
            findDonglePorts: () => Array.Empty<string>(),
            findUsbPorts: () =>
            {
                usbCalls++;
                return Array.Empty<string>();
            });

        Assert.Null(provider.TryOpen(new AgentConfig { Port = new PortConfig { Mode = "auto", Probe = false } }, CancellationToken.None));
        Assert.Equal(0, usbCalls);
        Assert.Contains("no VID_303A&PID_82A0 dongle port found", provider.LastAttemptDetail);
        Assert.Contains("manual COM", provider.LastAttemptDetail);
    }

    [Theory]
    [InlineData("USB\\VID_303A&PID_1001\\5&1234", true)]
    [InlineData("usb\\VID_1A86&PID_7523\\6&abcd", true)]
    [InlineData("PCI\\VEN_8086&DEV_1539", false)]
    [InlineData("BTHENUM\\{00001124-0000-1000-8000-00805F9B34FB}", false)]
    [InlineData("ACPI\\PNP0501", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsUsbPnpId_MatchesOnlyUsbDevices(string? pnpId, bool expected)
    {
        Assert.Equal(expected, SerialPortLocator.IsUsbPnpId(pnpId));
    }

    [Fact]
    public void PortProbe_DefaultsFalse_AndRoundTripsThroughConfig()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        Assert.False(config.Port.Probe);

        var json = System.Text.Json.JsonSerializer.Serialize(config, ConfigJson.Options);
        Assert.Contains("\"probe\": false", json);

        config.Port.Probe = true;
        var clone = config.Clone();
        Assert.True(clone.Port.Probe);

        var normalized = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(normalized.Errors);
        Assert.True(normalized.Config.Port.Probe);
        Assert.Contains("\"probe\": true", System.Text.Json.JsonSerializer.Serialize(normalized.Config, ConfigJson.Options));
    }

    [Fact]
    public void DataDirectoryAcl_HardensDirectoriesAndExistingFiles_UsersReadOnly_CreatorKeepsFullControl()
    {
        using var dir = new TempDir();
        var dataDir = Path.Combine(dir.Path, "SmartPC");
        var logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(logsDir);
        // Pre-existing permissive (inherited) config, as created before the ACL fix.
        File.WriteAllText(Path.Combine(dataDir, "config.json"), "{}");
        var log = new RecordingLogger();

        Assert.True(DataDirectoryAcl.TryHarden(dataDir, log));

        var users = Sid(WellKnownSidType.BuiltinUsersSid);
        var system = Sid(WellKnownSidType.LocalSystemSid);
        var admins = Sid(WellKnownSidType.BuiltinAdministratorsSid);
        var current = WindowsIdentity.GetCurrent().User!;

        var dirSecurity = new DirectoryInfo(dataDir).GetAccessControl();
        Assert.True(dirSecurity.AreAccessRulesProtected);
        var dirRules = dirSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        // Note: FileSystemRights.Write/Modify include the Synchronize bit, which ReadAndExecute rules legitimately
        // carry; check the individual write-type bits instead.
        const FileSystemRights WriteBits = FileSystemRights.WriteData | FileSystemRights.AppendData |
                                           FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes |
                                           FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                                           FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        Assert.Contains(dirRules, r => r.AccessControlType == AccessControlType.Allow && users.Equals(r.IdentityReference) && (r.FileSystemRights & FileSystemRights.ReadData) != 0 && (r.FileSystemRights & WriteBits) == 0);
        Assert.Contains(dirRules, r => r.AccessControlType == AccessControlType.Allow && system.Equals(r.IdentityReference) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.Contains(dirRules, r => r.AccessControlType == AccessControlType.Allow && admins.Equals(r.IdentityReference) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.Contains(dirRules, r => r.AccessControlType == AccessControlType.Allow && current.Equals(r.IdentityReference) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));

        var logsSecurity = new DirectoryInfo(logsDir).GetAccessControl();
        Assert.True(logsSecurity.AreAccessRulesProtected);

        var fileSecurity = new FileInfo(Path.Combine(dataDir, "config.json")).GetAccessControl();
        Assert.True(fileSecurity.AreAccessRulesProtected);
        var fileRules = fileSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.Contains(fileRules, r => r.AccessControlType == AccessControlType.Allow && users.Equals(r.IdentityReference) && (r.FileSystemRights & WriteBits) == 0 && (r.FileSystemRights & FileSystemRights.ReadData) != 0);
        Assert.Contains(fileRules, r => r.AccessControlType == AccessControlType.Allow && system.Equals(r.IdentityReference) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.DoesNotContain(fileRules, r => r.AccessControlType == AccessControlType.Allow && users.Equals(r.IdentityReference) && (r.FileSystemRights & WriteBits) != 0);

        // The creating account (SYSTEM for the service, the dev user in tests) can still write config/logs.
        File.WriteAllText(Path.Combine(dataDir, "config.json"), "{\"ok\":true}");
        File.WriteAllText(Path.Combine(logsDir, "agent.log"), "line");
        var created = new FileInfo(Path.Combine(logsDir, "agent.log")).GetAccessControl();
        // A newly created file inherits the protected logs-directory DACL (inheritance on the file itself is not
        // blocked; that is normal) — the important part is that Users only get read access through the inherited ACEs.
        Assert.False(created.AreAccessRulesProtected);
        Assert.Contains(created.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), r => r.AccessControlType == AccessControlType.Allow && users.Equals(r.IdentityReference) && (r.FileSystemRights & WriteBits) == 0 && (r.FileSystemRights & FileSystemRights.ReadData) != 0);

        // Idempotent.
        Assert.True(DataDirectoryAcl.TryHarden(dataDir, log));
        Assert.True(new DirectoryInfo(dataDir).GetAccessControl().AreAccessRulesProtected);

        // ConfigStore works after hardening.
        var store = new ConfigStore(dataDir);
        store.Save(AgentConfig.CreateDefault("02A1B2C3D4E5"));
        Assert.True(File.Exists(store.ConfigPath));
    }

    [Fact]
    public async Task Engine_Start_HardensDataDirectoryAcl_AndStillReadsWritesConfig()
    {
        // Explicit dev opt-in (as AliceService does for the canonical %ProgramData%\AlicePC): harden this temp dir.
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.HardenDataAcl = true;
                o.AllowNonCanonicalDataAcl = true;
            });
        await Task.Delay(200);
        var dirSecurity = new DirectoryInfo(h.DataDir).GetAccessControl();
        Assert.True(dirSecurity.AreAccessRulesProtected);
        var tempFiles = Directory.GetFiles(h.DataDir, "*.tmp-*");
        Assert.Empty(tempFiles);
        Assert.True(File.Exists(Path.Combine(h.DataDir, "config.json")));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected));
    }

    [Fact]
    public async Task Engine_Start_DoesNotReAclArbitraryDevDataDirectory_ByDefault()
    {
        // Dev console / tests: a custom --data-dir is NOT re-ACL'd unless HardenDataAcl+AllowNonCanonicalDataAcl
        // are set explicitly (v0.1.2 review Nit: `--data-dir C:\` must never re-ACL the drive root).
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await Task.Delay(200);
        var dirSecurity = new DirectoryInfo(h.DataDir).GetAccessControl();
        Assert.False(dirSecurity.AreAccessRulesProtected);
        Assert.True(File.Exists(Path.Combine(h.DataDir, "config.json")));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected));
    }

    [Fact]
    public void DataDirectoryAcl_RefusesDangerousPaths_AndRecognisesCanonicalDataDirectory()
    {
        var tempRoot = Path.GetTempPath();
        // Dangerous: drive root, Windows/Program Files trees, ProgramData/Users/Temp roots and their ancestors,
        // single-level paths like C:\foo.
        Assert.True(DataDirectoryAcl.IsDangerousPath(@"C:\"));
        Assert.True(DataDirectoryAcl.IsDangerousPath(@"C:/"));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "alicepc-data")));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AlicePC", "data")));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));
        Assert.True(DataDirectoryAcl.IsDangerousPath(tempRoot));
        Assert.True(DataDirectoryAcl.IsDangerousPath(Path.Combine(Path.GetPathRoot(tempRoot)!, "alicepc-single-level")));
        Assert.True(DataDirectoryAcl.IsDangerousPath(""));
        Assert.True(DataDirectoryAcl.IsDangerousPath(null));
        // Safe: the canonical ProgramData data directory, and a deep custom/dev directory under Temp.
        Assert.False(DataDirectoryAcl.IsDangerousPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SmartPC")));
        Assert.False(DataDirectoryAcl.IsDangerousPath(Path.Combine(tempRoot, "alicepc-tests-" + Guid.NewGuid().ToString("N"), "data")));

        Assert.True(DataDirectoryAcl.IsCanonicalDataDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SmartPC")));
        Assert.True(DataDirectoryAcl.IsCanonicalDataDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SmartPC") + "\\"));
        // v0.5.0: the legacy %ProgramData%\AlicePC is kept only as the migration backup and is NOT canonical anymore.
        Assert.False(DataDirectoryAcl.IsCanonicalDataDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AlicePC")));
        Assert.False(DataDirectoryAcl.IsCanonicalDataDirectory(Path.Combine(tempRoot, "alicepc-tests-x")));
        Assert.False(DataDirectoryAcl.IsCanonicalDataDirectory(null));

        // TryHarden must refuse without creating/modifying anything or throwing.
        var log = new RecordingLogger();
        Assert.False(DataDirectoryAcl.TryHarden(@"C:\", log));
        Assert.False(DataDirectoryAcl.TryHarden(Environment.GetFolderPath(Environment.SpecialFolder.Windows), log));
        Assert.False(DataDirectoryAcl.TryHarden(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), log));
        Assert.False(DataDirectoryAcl.TryHarden(tempRoot, log));
        Assert.True(log.Contains("ACL hardening refused"));
    }
}
