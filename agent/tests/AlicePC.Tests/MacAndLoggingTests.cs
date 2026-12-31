using AlicePC.Connectivity;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

public class MacDetectorTests
{
    [Fact]
    public void SortAndDeduplicate_PrefersUpPhysicalEthernet_ExcludesVirtualAndDuplicates()
    {
        var adapters = new[]
        {
            new AdapterInfo("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "00155D6B6552", true, "Ethernet"),
            new AdapterInfo("Ethernet (отладчик ядра)", "Microsoft Kernel Debug Network Adapter", "001122334455", false, "Ethernet"),
            new AdapterInfo("Сетевое подключение Bluetooth", "Bluetooth Device (Personal Area Network)", "088AF177DA50", true, "Ethernet"),
            new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet"),
            new AdapterInfo("Ethernet 2-WFP Native MAC Layer LightWeight Filter-0000", "Intel(R) I211 Gigabit Network Connection-WFP Native MAC Layer LightWeight Filter-0000", "02A1B2C3D4E5", false, "Ethernet"),
            new AdapterInfo("Ethernet", "Intel(R) PRO/1000 MT Desktop Adapter", "0800277D8E84", false, "Ethernet"), // VirtualBox OUI
            new AdapterInfo("Ethernet 3", "Realtek PCIe GbE Family Controller", "AABBCCDDEEFF", false, "Ethernet"),
            new AdapterInfo("Ethernet 2-QoS Packet Scheduler-0000", "Intel(R) I211 Gigabit Network Connection-QoS Packet Scheduler-0000", "02A1B2C3D4E5", false, "Ethernet"),
        };

        var result = MacDetector.SortAndDeduplicate(adapters);
        Assert.Equal(new[] { "02A1B2C3D4E5", "AABBCCDDEEFF" }, result.Select(a => a.Mac).ToArray());
        Assert.True(result[0].IsUp);
        Assert.Equal("Intel(R) I211 Gigabit Network Connection", result[0].Description);
        Assert.Equal("02-A1-B2-C3-D4-E5", result[0].MacDisplay);
    }

    [Theory]
    [InlineData("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter #2", true)]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", true)]
    [InlineData("Сетевое подключение Bluetooth", "Bluetooth Device (Personal Area Network)", true)]
    [InlineData("Ethernet (отладчик ядра)", "Microsoft Kernel Debug Network Adapter", true)]
    [InlineData("Ethernet 2-WFP Native MAC Layer LightWeight Filter-0000", "Intel(R) I211 Gigabit Network Connection-WFP Native MAC Layer LightWeight Filter-0000", true)]
    [InlineData("Ethernet 2-QoS Packet Scheduler-0000", "Intel(R) I211 Gigabit Network Connection-QoS Packet Scheduler-0000", true)]
    [InlineData("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", false)]
    [InlineData("Ethernet", "Realtek PCIe GbE Family Controller", false)]
    [InlineData("Ethernet 3", "Intel(R) Ethernet Connection (7) I219-V", false)]
    public void IsVirtualName_ClassifiesAdapters(string name, string description, bool expected)
    {
        Assert.Equal(expected, MacDetector.IsVirtualName(name, description));
    }

    [Theory]
    [InlineData("0800277D8E84", true)] // VirtualBox
    [InlineData("005056123456", true)] // VMware
    [InlineData("000C29123456", true)] // VMware
    [InlineData("00155D6B6552", true)] // Hyper-V
    [InlineData("525400123456", true)] // QEMU
    [InlineData("02A1B2C3D4E5", false)] // a physical NIC MAC (locally administered example)
    [InlineData("AABBCCDDEEFF", false)]
    public void IsVirtualMac_DetectsKnownVirtualOuis(string mac, bool expected)
    {
        Assert.Equal(expected, MacDetector.IsVirtualMac(mac));
    }

    [Fact]
    public void DetectAdapters_OnThisMachine_ReturnsPhysicalEthernetOnly()
    {
        var adapters = MacDetector.DetectAdapters();
        Assert.All(adapters, a =>
        {
            Assert.Equal(12, a.Mac.Length);
            Assert.DoesNotContain("virtual", a.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bluetooth", a.Description, StringComparison.OrdinalIgnoreCase);
            Assert.False(MacDetector.IsVirtualName(a.Name, a.Description));
            Assert.False(MacDetector.IsVirtualMac(a.Mac));
        });

        // The link state is external (a NIC may drop its link for a few seconds), so IsUp must not make this
        // machine-dependent test flaky; there is no hard-coded MAC here on purpose — any physical Ethernet
        // adapter is acceptable. The "Up is preferred" rule is covered deterministically by
        // SortAndDeduplicate_PrefersUpPhysicalEthernet_*.
    }

    [Theory]
    [InlineData("USB Serial Device (COM5)", "COM5")]
    [InlineData("Smart PC On Dongle (COM12)", "COM12")]
    [InlineData("USB Serial Device (com7)", "COM7")]
    [InlineData("COM3", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExtractComName_Works(string? text, string? expected)
    {
        Assert.Equal(expected, SerialPortLocator.ExtractComName(text));
    }

    [Fact]
    public void DongleVidPid_IsDocumentedOne()
    {
        Assert.Equal("VID_303A&PID_82A0", SerialPortLocator.DongleVidPid);
    }
}

public class LoggingTests
{
    [Fact]
    public void FileLogger_RotatesBySize_AndKeepsConfiguredBackups()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "logs", "agent.log");
        var logger = new FileLogger(path, maxBytes: 220, maxBackups: 3, includeDebug: true);
        for (var i = 0; i < 40; i++)
        {
            logger.Info($"message-{i:D3} " + new string('x', 30));
        }

        var files = logger.GetFiles().ToList();
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(files[1]));
        Assert.True(File.Exists(files[2]));
        Assert.True(File.Exists(files[3]));
        Assert.False(File.Exists(Path.Combine(dir.Path, "logs", "agent.4.log")));
        // No unexpected files besides current + 3 backups.
        Assert.Equal(4, Directory.GetFiles(Path.Combine(dir.Path, "logs")).Length);

        var current = File.ReadAllText(path);
        Assert.Contains("message-039", current);
        Assert.DoesNotContain("message-000", current);
        var oldest = File.ReadAllText(files[3]);
        Assert.DoesNotContain("message-039", oldest);
        Assert.True(new FileInfo(files[1]).LastWriteTimeUtc >= new FileInfo(files[3]).LastWriteTimeUtc);
    }

    [Fact]
    public void FileLogger_FormatsLines_AndFiltersDebugWhenDisabled()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "agent.log");
        var logger = new FileLogger(path, maxBytes: 1024 * 1024, maxBackups: 2, includeDebug: false);
        logger.Debug("debug-line-should-not-appear");
        logger.Info("info-line");
        logger.Warn("warn-line");
        logger.Error("error-line");

        var text = File.ReadAllText(path);
        Assert.DoesNotContain("debug-line-should-not-appear", text);
        Assert.Contains("[INFO] info-line", text);
        Assert.Contains("[WARN] warn-line", text);
        Assert.Contains("[ERROR] error-line", text);
        Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INFO\] info-line", text);
        Assert.Equal(3, text.TrimEnd().Split('\n').Length);
    }

    [Fact]
    public void FileLogger_IncludeDebug_WritesDebug()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "agent.log");
        var logger = new FileLogger(path, includeDebug: true);
        logger.Debug("tx-frame");
        Assert.Contains("[DEBUG] tx-frame", File.ReadAllText(path));
    }

    [Fact]
    public void FileLogger_NeverThrows_WhenPathIsUnwritable()
    {
        using var dir = new TempDir();
        var fileAsDir = Path.Combine(dir.Path, "not-a-directory");
        File.WriteAllText(fileAsDir, "x");
        var logger = new FileLogger(Path.Combine(fileAsDir, "agent.log"));
        var ex = Record.Exception(() =>
        {
            logger.Info("hello");
            logger.Error("oops");
        });
        Assert.Null(ex);
    }

    [Fact]
    public void FileLogger_SanitizesNewlinesAndTruncatesHugeMessages()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "agent.log");
        var logger = new FileLogger(path, maxBytes: 1024 * 1024, maxBackups: 1, includeDebug: true);
        logger.Info("line1\nline2\r\nline3");
        logger.Info(new string('y', 9000));
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("line1 line2  line3", lines[0]);
        Assert.EndsWith("...", lines[1]);
        Assert.Contains(new string('y', 4000), lines[1]);
        Assert.DoesNotContain(new string('y', 4001), lines[1]);
    }

    [Fact]
    public void CompositeLogger_ForwardsToAllLoggers()
    {
        var a = new RecordingLogger();
        var b = new RecordingLogger();
        var composite = new CompositeLogger(a, b);
        composite.Info("info");
        composite.Warn("warn");
        composite.Error("error");
        composite.Debug("debug");
        foreach (var logger in new[] { a, b })
        {
            Assert.True(logger.Contains("[INFO] info"));
            Assert.True(logger.Contains("[WARN] warn"));
            Assert.True(logger.Contains("[ERROR] error"));
            Assert.True(logger.Contains("[DEBUG] debug"));
        }

        var nullComposite = new CompositeLogger(NullLogger.Instance);
        Assert.Null(Record.Exception(() => nullComposite.Info("x")));
    }

    [Fact]
    public void FileLogger_StripsControlCharactersFromDongleLogLines()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "dongle.log");
        var logger = new FileLogger(path, maxBytes: 1024 * 1024, maxBackups: 1, includeDebug: true);
        logger.Info("before\u001b[31mred\u001b[0m\tand\ttabs");
        var text = File.ReadAllText(path);
        var codes = string.Join(",", text.Select(ch => ((int)ch).ToString()));
        Assert.True(text.IndexOf('\u001b') < 0, "ESC found at " + text.IndexOf('\u001b') + "; codes=" + codes);
        Assert.Contains("before [31mred [0m\tand\ttabs", text);
        Assert.Single(File.ReadAllLines(path));
    }
}
