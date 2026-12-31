using System.Text;
using System.Text.Json;
using AlicePC.Config;
using AlicePC.Protocol;
using Xunit;

namespace AlicePC.Tests;

public class ConfigTests
{
    [Fact]
    public void CreateDefault_HasDocumentedDefaults()
    {
        var config = AgentConfig.CreateDefault("02-a1-b2-c3-d4-e5");
        Assert.Equal(3, config.Version);
        // v0.4.0 (config v3): Wi‑Fi fallback defaults.
        Assert.NotNull(config.Wifi);
        Assert.True(config.Wifi.Enabled);
        Assert.Equal(string.Empty, config.Wifi.Host);
        Assert.Equal(3232, config.Wifi.Port);
        Assert.Equal(string.Empty, config.Wifi.Token);
        Assert.Equal("auto", config.Language);
        Assert.Equal(10, config.PowerDelaySeconds);
        Assert.Equal(AgentConfig.DefaultPowerDelaySeconds, config.PowerDelaySeconds);
        Assert.Equal(new[] { "4", "5", "6" }, config.Lamps.Keys.OrderBy(k => k));
        Assert.Equal("hibernate", config.Lamps["4"].Action);
        Assert.Equal("sleep", config.Lamps["5"].Action);
        Assert.Equal("shutdown", config.Lamps["6"].Action);
        Assert.All(config.Lamps.Values, l => Assert.Equal(string.Empty, l.Name));
        Assert.True(config.Wol.Enabled);
        Assert.Equal("02A1B2C3D4E5", config.Wol.Mac);
        Assert.True(config.Hid.Enabled);
        Assert.Equal("SPACE", config.Hid.Key);
        Assert.Equal("auto", config.Port.Mode);
        Assert.Equal(string.Empty, config.Port.Name);
        Assert.False(config.Port.Probe);
    }

    [Fact]
    public void CreateDefault_WithoutDetectedMac_LeavesMacEmpty()
    {
        Assert.Equal(string.Empty, AgentConfig.CreateDefault(null).Wol.Mac);
        Assert.Equal(string.Empty, AgentConfig.CreateDefault("garbage").Wol.Mac);
    }

    [Fact]
    public void Clone_IsDeep()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.Lamps["4"].Name = "Моя гибернация";
        config.PowerDelaySeconds = 25;
        var clone = config.Clone();
        clone.Lamps["4"].Name = "changed";
        clone.Lamps["5"].Action = "none";
        clone.Wol.Mac = "AABBCCDDEEFF";
        clone.Port.Name = "COM7";
        clone.PowerDelaySeconds = 30;
        Assert.Equal("Моя гибернация", config.Lamps["4"].Name);
        Assert.Equal(25, config.PowerDelaySeconds);
        Assert.Equal("sleep", config.Lamps["5"].Action);
        Assert.Equal("02A1B2C3D4E5", config.Wol.Mac);
        Assert.Equal(string.Empty, config.Port.Name);
    }

    [Fact]
    public void Normalize_ValidConfig_NoErrorsOrWarnings()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.Lamps["4"].Name = "  Hibernate PC  ";
        config.Wol.Mac = "02-a1-b2-c3-d4-e5";
        config.Hid.Key = "esc";
        config.Language = "RU";
        config.PowerDelaySeconds = 15;
        config.Port = new PortConfig { Mode = "MANUAL", Name = "com5" };

        var result = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        Assert.Equal("Hibernate PC", result.Config.Lamps["4"].Name);
        Assert.Equal("02A1B2C3D4E5", result.Config.Wol.Mac);
        Assert.Equal("ESC", result.Config.Hid.Key);
        Assert.Equal("ru", result.Config.Language);
        Assert.Equal(15, result.Config.PowerDelaySeconds);
        Assert.Equal("manual", result.Config.Port.Mode);
        Assert.Equal("COM5", result.Config.Port.Name);
    }

    [Theory]
    [InlineData("invalid_mac", "wol-mac-garbage")]
    public void Normalize_StrictInvalidMac_ReportsError(string expectedError, string mac)
    {
        var config = AgentConfig.CreateDefault();
        config.Wol.Mac = mac;
        var result = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Contains(expectedError, result.Errors);
    }

    [Fact]
    public void Normalize_StrictReportsAllRelevantErrors()
    {
        var config = AgentConfig.CreateDefault();
        config.Lamps["4"].Action = "explode";
        config.Lamps["4"].Name = new string('x', 65);
        config.Lamps["abc"] = new LampConfig { Action = "none" };
        config.Hid.Key = "ENTER";
        config.Language = "de";
        config.Port.Mode = "weird";
        config.Port.Name = "LPT1";

        var result = ConfigNormalizer.Normalize(config, strict: true);
        // v0.2.0: endpoint→action mapping is fixed; a legacy/invalid action in config is ignored, not an error.
        Assert.DoesNotContain("invalid_action", result.Errors);
        Assert.Equal("hibernate", result.Config.Lamps["4"].Action);
        Assert.Contains("name_too_long", result.Errors);
        Assert.Contains("invalid_endpoint", result.Errors);
        Assert.Contains("invalid_hid_key", result.Errors);
        Assert.Contains("invalid_language", result.Errors);
        Assert.Contains("invalid_port_mode", result.Errors);
        Assert.Contains("invalid_port", result.Errors);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(60)]
    public void Normalize_PowerDelay_AcceptsRangeInclusive(int delay)
    {
        var config = AgentConfig.CreateDefault();
        config.PowerDelaySeconds = delay;
        var strict = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(strict.Errors);
        Assert.Equal(delay, strict.Config.PowerDelaySeconds);
        var lenient = ConfigNormalizer.Normalize(config, strict: false);
        Assert.Empty(lenient.Errors);
        Assert.Equal(delay, lenient.Config.PowerDelaySeconds);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(-100, 0)]
    [InlineData(61, 60)]
    [InlineData(999, 60)]
    public void Normalize_PowerDelay_OutOfRange_IsStrictError_AndLenientClamp(int delay, int clamped)
    {
        var config = AgentConfig.CreateDefault();
        config.PowerDelaySeconds = delay;
        var strict = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Contains("invalid_power_delay", strict.Errors);
        Assert.Equal(clamped, strict.Config.PowerDelaySeconds);

        var lenient = ConfigNormalizer.Normalize(config, strict: false);
        Assert.Empty(lenient.Errors);
        Assert.Equal(clamped, lenient.Config.PowerDelaySeconds);
        Assert.Contains(lenient.Warnings, w => w.Contains("power delay", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PowerDelay_JsonFieldIsCamelCasePowerDelaySeconds_AndOldConfigGetsDefault10()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.PowerDelaySeconds = 20;
        var json = JsonSerializer.Serialize(config, ConfigJson.Options);
        Assert.Contains("\"powerDelaySeconds\": 20", json, StringComparison.Ordinal);

        // A v0.1.2 config.json has no powerDelaySeconds: deserialization must yield the documented default 10.
        var old = "{\"version\":2,\"language\":\"auto\",\"lamps\":{},\"wol\":{\"enabled\":true,\"mac\":\"\"},\"hid\":{\"enabled\":true,\"key\":\"SPACE\"},\"port\":{\"mode\":\"auto\",\"name\":\"\",\"probe\":false}}";
        var loaded = JsonSerializer.Deserialize<AgentConfig>(old, ConfigJson.Options);
        Assert.NotNull(loaded);
        Assert.Equal(10, loaded!.PowerDelaySeconds);
    }

    [Fact]
    public void Normalize_StrictManualPortWithoutName_IsAnError()
    {
        var config = AgentConfig.CreateDefault();
        config.Port = new PortConfig { Mode = "manual", Name = "" };
        var result = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Contains("invalid_port", result.Errors);

        config.Port.Name = "COM4";
        Assert.Empty(ConfigNormalizer.Normalize(config, strict: true).Errors);
    }

    [Fact]
    public void Normalize_UnsupportedVersion_IsAnErrorOnlyInStrictMode()
    {
        var config = AgentConfig.CreateDefault();
        config.Version = 4;
        Assert.Contains("unsupported_version", ConfigNormalizer.Normalize(config, strict: true).Errors);
        var lenient = ConfigNormalizer.Normalize(config, strict: false);
        Assert.Empty(lenient.Errors);
        Assert.Equal(3, lenient.Config.Version);
        Assert.NotEmpty(lenient.Warnings);
    }

    [Fact]
    public void Normalize_LenientCoercesInvalidValuesAndWarns()
    {
        var config = AgentConfig.CreateDefault();
        config.Lamps["4"].Action = "explode";
        config.Lamps["4"].Name = new string('x', 80);
        config.Wol.Mac = "nope";
        config.Hid.Key = "ENTER";
        config.Language = "de";
        config.Port = new PortConfig { Mode = "manual", Name = "COM999" };

        var result = ConfigNormalizer.Normalize(config, strict: false);
        Assert.Empty(result.Errors);
        Assert.NotEmpty(result.Warnings);
        Assert.Equal("hibernate", result.Config.Lamps["4"].Action);
        Assert.Equal(64, result.Config.Lamps["4"].Name.Length);
        Assert.Equal(string.Empty, result.Config.Wol.Mac);
        Assert.Equal("SPACE", result.Config.Hid.Key);
        Assert.Equal("auto", result.Config.Language);
        Assert.Equal("auto", result.Config.Port.Mode);
        Assert.Equal(string.Empty, result.Config.Port.Name);
    }

    [Fact]
    public void Normalize_AddsMissingKnownLamps_AndKeepsUnknownEndpoints()
    {
        var config = new AgentConfig
        {
            Lamps = new Dictionary<string, LampConfig>
            {
                ["7"] = new() { Name = "Extra", Action = "sleep" },
            },
        };
        var result = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "4", "5", "6", "7" }, result.Config.Lamps.Keys.ToArray());
        Assert.Equal("hibernate", result.Config.Lamps["4"].Action);
        Assert.Equal("sleep", result.Config.Lamps["5"].Action);
        Assert.Equal("shutdown", result.Config.Lamps["6"].Action);
        Assert.Equal("Extra", result.Config.Lamps["7"].Name);
        Assert.Equal("none", result.Config.Lamps["7"].Action); // v0.2.0: only ep4/5/6 are modes; others are none
    }

    [Fact]
    public void Normalize_EmptyOrNullConfig_BecomesDefault()
    {
        var result = ConfigNormalizer.Normalize(new AgentConfig { Language = null!, Wol = null!, Hid = null!, Port = null!, Lamps = null! }, strict: true);
        Assert.Empty(result.Errors);
        Assert.Equal("auto", result.Config.Language);
        Assert.Equal(3, result.Config.Lamps.Count);
        Assert.True(result.Config.Wol.Enabled);
        Assert.Equal("SPACE", result.Config.Hid.Key);
    }

    [Fact]
    public void ActionMapper_IsFixedByEndpoint_AndIgnoresLegacyConfigAction()
    {
        var config = AgentConfig.CreateDefault();
        Assert.Equal("hibernate", ActionMapper.Resolve(config, 4));
        Assert.Equal("sleep", ActionMapper.Resolve(config, 5));
        Assert.Equal("shutdown", ActionMapper.Resolve(config, 6));
        Assert.Equal("none", ActionMapper.Resolve(config, 9));

        // Legacy per-endpoint overrides from older config.json are ignored: the mapping is fixed (v0.2.0).
        config.Lamps["6"].Action = "none";
        Assert.Equal("shutdown", ActionMapper.Resolve(config, 6));
        config.Lamps["4"].Action = "sleep";
        Assert.Equal("hibernate", ActionMapper.Resolve(config, 4));

        config.Lamps.Remove("4");
        Assert.Equal("hibernate", ActionMapper.Resolve(config, 4));

        config.Lamps["7"] = new LampConfig { Action = "sleep" };
        Assert.Equal("none", ActionMapper.Resolve(config, 7));

        // Normalization forces the fixed actions (and keeps the custom names).
        config.Lamps["5"].Name = "Мой режим";
        config.Lamps["5"].Action = "shutdown";
        var normalized = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Equal("hibernate", normalized.Config.Lamps["4"].Action);
        Assert.Equal("sleep", normalized.Config.Lamps["5"].Action);
        Assert.Equal("shutdown", normalized.Config.Lamps["6"].Action);
        Assert.Equal("none", normalized.Config.Lamps["7"].Action);
        Assert.Equal("Мой режим", normalized.Config.Lamps["5"].Name);
    }

    [Fact]
    public void Json_UsesCamelCaseAndReadableCyrillic()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.Lamps["4"].Name = "Гибернация";
        var json = JsonSerializer.Serialize(config, ConfigJson.Options);
        Assert.Contains("\"version\": 3", json);
        Assert.Contains("\"wifi\"", json);
        Assert.Contains("\"language\": \"auto\"", json);
        Assert.Contains("\"wol\"", json);
        Assert.Contains("Гибернация", json);
        Assert.DoesNotContain("\\u0413", json);
        Assert.Contains("\"mac\": \"02A1B2C3D4E5\"", json);

        var parsed = JsonSerializer.Deserialize<AgentConfig>(json, ConfigJson.Options);
        Assert.NotNull(parsed);
        Assert.Equal("Гибернация", parsed!.Lamps["4"].Name);
    }

    [Fact]
    public void ConfigStore_LoadOrCreate_CreatesFileWithDetectedMac_AndReloads()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var log = new RecordingLogger();
        var config = store.LoadOrCreate(() => "02-A1-B2-C3-D4-E5", log, out var created);
        Assert.True(created);
        Assert.Equal("02A1B2C3D4E5", config.Wol.Mac);
        Assert.True(File.Exists(store.ConfigPath));
        Assert.True(Directory.Exists(store.LogsDirectory));
        Assert.DoesNotContain(Directory.GetFiles(dir.Path), f => f.Contains(".tmp-"));

        config.Lamps["4"].Name = "Моя гибернация";
        config.Lamps["5"].Action = "none";
        store.Save(config);

        var reloaded = store.LoadOrCreate(() => "AABBCCDDEEFF", log, out var created2);
        Assert.False(created2);
        Assert.Equal("Моя гибернация", reloaded.Lamps["4"].Name);
        Assert.Equal("sleep", reloaded.Lamps["5"].Action); // v0.2.0: fixed mapping on load
        Assert.Equal("02A1B2C3D4E5", reloaded.Wol.Mac);
    }

    [Fact]
    public void ConfigStore_CorruptFile_IsBackedUpAndReplacedWithDefaults()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(store.ConfigPath, "{ this is not json !!!", Encoding.UTF8);
        var log = new RecordingLogger();

        var config = store.LoadOrCreate(() => "02A1B2C3D4E5", log, out var created);
        Assert.True(created);
        Assert.Equal("02A1B2C3D4E5", config.Wol.Mac);
        Assert.Equal(3, config.Lamps.Count);
        var backups = Directory.GetFiles(dir.Path, "config.json.bad-*.json");
        Assert.Single(backups);
        Assert.Contains("{ this is not json", File.ReadAllText(backups[0]));
        Assert.Contains("CONFIG load failed", log.All);

        var reloaded = store.LoadOrCreate(() => null, log, out var created2);
        Assert.False(created2);
        Assert.Equal("02A1B2C3D4E5", reloaded.Wol.Mac);
    }

    [Fact]
    public void ConfigStore_InvalidValues_AreCoercedAndPersistedOnLoad()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var raw = new AgentConfig
        {
            Version = 2,
            Language = "klingon",
            Lamps = new Dictionary<string, LampConfig>
            {
                ["4"] = new() { Action = "explode", Name = "  Ok name  " },
                ["5"] = new() { Action = "sleep", Name = "" },
                ["6"] = new() { Action = "shutdown", Name = "" },
            },
            Wol = new WolConfig { Enabled = true, Mac = "ZZ" },
            Hid = new HidConfig { Enabled = true, Key = "ENTER" },
            Port = new PortConfig { Mode = "manual", Name = "LPT9" },
        };
        File.WriteAllText(store.ConfigPath, JsonSerializer.Serialize(raw, ConfigJson.Options), Encoding.UTF8);
        var log = new RecordingLogger();

        var config = store.LoadOrCreate(() => "02A1B2C3D4E5", log, out var created);
        Assert.False(created);
        Assert.Equal("auto", config.Language);
        Assert.Equal("hibernate", config.Lamps["4"].Action);
        Assert.Equal("Ok name", config.Lamps["4"].Name);
        Assert.Equal(string.Empty, config.Wol.Mac);
        Assert.Equal("SPACE", config.Hid.Key);
        Assert.Equal("auto", config.Port.Mode);
        Assert.NotEmpty(log.All);

        // The normalized config was written back.
        var written = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(store.ConfigPath), ConfigJson.Options)!;
        Assert.Equal("auto", written.Language);
        Assert.Equal("SPACE", written.Hid.Key);
        Assert.Equal("auto", written.Port.Mode);
    }

    [Fact]
    public void ConfigStore_TryRead_DoesNotCreateOrThrow()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        Assert.False(store.TryRead(out var missing));
        Assert.Null(missing);
        Assert.False(File.Exists(store.ConfigPath));

        File.WriteAllText(store.ConfigPath, "not json");
        Assert.False(store.TryRead(out _));

        File.WriteAllText(store.ConfigPath, JsonSerializer.Serialize(AgentConfig.CreateDefault("02A1B2C3D4E5"), ConfigJson.Options));
        Assert.True(store.TryRead(out var loaded));
        Assert.Equal("02A1B2C3D4E5", loaded!.Wol.Mac);
    }

    [Fact]
    public void ConfigStore_SaveIsAtomic_NoTempLeftovers()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        for (var i = 0; i < 5; i++)
        {
            config.Lamps["4"].Name = "name " + i;
            store.Save(config);
        }

        Assert.Equal(new[] { "config.json" }, Directory.GetFiles(dir.Path).Select(Path.GetFileName).ToArray());
        var parsed = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(store.ConfigPath), ConfigJson.Options)!;
        Assert.Equal("name 4", parsed.Lamps["4"].Name);
    }

    [Fact]
    public void Config_UpdateSource_PersistsAndValidates()
    {
        // v0.3.0: update.source is an optional string (https URL or local manifest/release path).
        var defaults = AgentConfig.CreateDefault();
        Assert.Equal(string.Empty, defaults.Update.Source);
        var normalizedDefault = ConfigNormalizer.Normalize(defaults, strict: true);
        Assert.Empty(normalizedDefault.Errors);
        Assert.Equal(string.Empty, normalizedDefault.Config.Update.Source);

        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.Update.Source = "  https://example.org/releases/smartpc-manifest.json  ";
        var normalized = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(normalized.Errors);
        Assert.Equal("https://example.org/releases/smartpc-manifest.json", normalized.Config.Update.Source);

        var json = JsonSerializer.Serialize(normalized.Config, ConfigJson.Options);
        Assert.Contains("\"update\"", json);
        Assert.Contains("\"source\": \"https://example.org/releases/smartpc-manifest.json\"", json);
        var loaded = JsonSerializer.Deserialize<AgentConfig>(json, ConfigJson.Options)!;
        Assert.Equal("https://example.org/releases/smartpc-manifest.json", loaded.Update.Source);
        Assert.Equal("https://example.org/releases/smartpc-manifest.json", loaded.Clone().Update.Source);

        // Local paths are allowed too.
        config.Update.Source = @"C:\releases\alicepc\smartpc-manifest.json";
        Assert.Empty(ConfigNormalizer.Normalize(config, strict: true).Errors);

        // Too long or control characters: strict -> error, lenient -> cleared with a warning.
        foreach (var bad in new[] { new string('x', 501), "https://example.org/a\nb", "https://example.org/a\tb" })
        {
            config.Update.Source = bad;
            var strict = ConfigNormalizer.Normalize(config, strict: true);
            Assert.Contains("invalid_update_source", strict.Errors);
            var lenient = ConfigNormalizer.Normalize(config, strict: false);
            Assert.Empty(lenient.Errors);
            Assert.Equal(string.Empty, lenient.Config.Update.Source);
            Assert.Contains(lenient.Warnings, w => w.Contains("update source", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ------------------------------------------------------------------ v0.4.0: config v3 + Wi‑Fi fallback

    [Fact]
    public void Wifi_Defaults_AreEnabledAutoDiscovery_NoToken()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        Assert.True(config.Wifi.Enabled);
        Assert.Equal(string.Empty, config.Wifi.Host);
        Assert.Equal(3232, config.Wifi.Port);
        Assert.Equal(string.Empty, config.Wifi.Token);
        var normalized = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(normalized.Errors);
        Assert.True(normalized.Config.Wifi.Enabled);
        Assert.Equal(3232, normalized.Config.Wifi.Port);
        Assert.Equal(string.Empty, normalized.Config.Wifi.Token);
        Assert.Equal(3, normalized.Config.Version);
    }

    [Fact]
    public void Wifi_V2Config_MigratesToV3_PreservingSettings_AndAddsWifiDefaults()
    {
        // A real 0.3.x config (version 2, no "wifi" object at all).
        const string v2Json = """
            {
              "version": 2,
              "language": "ru",
              "powerDelaySeconds": 7,
              "wol": { "enabled": false, "mac": "02A1B2C3D4E5" },
              "wifi": null
            }
            """;
        var parsed = JsonSerializer.Deserialize<AgentConfig>(v2Json, ConfigJson.Options)!;
        var normalized = ConfigNormalizer.Normalize(parsed, strict: true);
        Assert.Empty(normalized.Errors);
        Assert.Equal(3, normalized.Config.Version);
        Assert.Contains(normalized.Warnings, w => w.Contains("migrated to 3", StringComparison.OrdinalIgnoreCase));
        // Existing settings survive the migration.
        Assert.Equal("ru", normalized.Config.Language);
        Assert.Equal(7, normalized.Config.PowerDelaySeconds);
        Assert.False(normalized.Config.Wol.Enabled);
        Assert.Equal("02A1B2C3D4E5", normalized.Config.Wol.Mac);
        // Wi‑Fi defaults are added.
        Assert.True(normalized.Config.Wifi.Enabled);
        Assert.Equal(string.Empty, normalized.Config.Wifi.Host);
        Assert.Equal(3232, normalized.Config.Wifi.Port);
        Assert.Equal(string.Empty, normalized.Config.Wifi.Token);
    }

    [Fact]
    public void Wifi_V2Config_OnDisk_IsRewrittenAsV3_WithWifiDefaults()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(store.ConfigPath, """{ "version": 2, "language": "en", "powerDelaySeconds": 5, "wol": { "enabled": true, "mac": "02A1B2C3D4E5" } }""", Encoding.UTF8);
        var log = new RecordingLogger();

        var config = store.LoadOrCreate(() => "02A1B2C3D4E5", log, out var created);

        Assert.False(created);
        Assert.Equal(3, config.Version);
        Assert.Equal("en", config.Language);
        Assert.Equal(5, config.PowerDelaySeconds);
        Assert.True(config.Wifi.Enabled);
        Assert.Equal(3232, config.Wifi.Port);
        Assert.Contains("migrated to 3", log.All, StringComparison.OrdinalIgnoreCase);
        var written = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(store.ConfigPath), ConfigJson.Options)!;
        Assert.Equal(3, written.Version);
        Assert.True(written.Wifi.Enabled);
        Assert.Equal(3232, written.Wifi.Port);
    }

    [Fact]
    public void Wifi_HostPortToken_AreNormalized_AndPersistInCamelCaseJson()
    {
        var config = AgentConfig.CreateDefault("02A1B2C3D4E5");
        config.Wifi.Enabled = false;
        config.Wifi.Host = "  192.168.1.50  ";
        config.Wifi.Port = 3233;
        config.Wifi.Token = "  00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF  ";

        var normalized = ConfigNormalizer.Normalize(config, strict: true);
        Assert.Empty(normalized.Errors);
        Assert.False(normalized.Config.Wifi.Enabled);
        Assert.Equal("192.168.1.50", normalized.Config.Wifi.Host);
        Assert.Equal(3233, normalized.Config.Wifi.Port);
        Assert.Equal("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff", normalized.Config.Wifi.Token);

        var json = JsonSerializer.Serialize(normalized.Config, ConfigJson.Options);
        Assert.Contains("\"wifi\"", json);
        Assert.Contains("\"enabled\": false", json);
        Assert.Contains("\"host\": \"192.168.1.50\"", json);
        Assert.Contains("\"port\": 3233", json);
        Assert.Contains("\"token\": \"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff\"", json);
        var loaded = JsonSerializer.Deserialize<AgentConfig>(json, ConfigJson.Options)!;
        Assert.Equal("192.168.1.50", loaded.Wifi.Host);
        Assert.Equal(3233, loaded.Wifi.Port);
        Assert.Equal(normalized.Config.Wifi.Token, loaded.Wifi.Token);
        Assert.Equal(normalized.Config.Wifi.Token, loaded.Clone().Wifi.Token);
        Assert.Equal("192.168.1.50", loaded.Clone().Wifi.Host);
    }

    [Fact]
    public void Wifi_StrictValidation_RejectsInvalidHostPortToken()
    {
        foreach (var host in new[] { "http://192.168.1.50", "192.168.1.50:3232", "bad host", "a/b", new string('x', 254) })
        {
            var config = AgentConfig.CreateDefault();
            config.Wifi.Host = host;
            var result = ConfigNormalizer.Normalize(config, strict: true);
            Assert.Contains("invalid_wifi_host", result.Errors);
            Assert.Contains(result.Errors, e => e.StartsWith("invalid_wifi_host", StringComparison.Ordinal));
        }

        var badPort = AgentConfig.CreateDefault();
        badPort.Wifi.Port = 0;
        Assert.Contains("invalid_wifi_port", ConfigNormalizer.Normalize(badPort, strict: true).Errors);
        badPort.Wifi.Port = 70000;
        Assert.Contains("invalid_wifi_port", ConfigNormalizer.Normalize(badPort, strict: true).Errors);

        foreach (var token in new[] { "abc", new string('a', 63), new string('a', 65), new string('g', 64), "00112233-4455-6677-8899-aabbccddeeff" })
        {
            var config = AgentConfig.CreateDefault();
            config.Wifi.Token = token;
            var result = ConfigNormalizer.Normalize(config, strict: true);
            Assert.Contains("invalid_wifi_token", result.Errors);
        }
    }

    [Fact]
    public void Wifi_LenientNormalization_ClearsInvalidValuesAndWarns_WithoutLeakingTheToken()
    {
        var config = AgentConfig.CreateDefault();
        config.Wifi.Host = "bad host!";
        config.Wifi.Port = 70000;
        config.Wifi.Token = "not-a-valid-token";

        var result = ConfigNormalizer.Normalize(config, strict: false);

        Assert.Empty(result.Errors);
        Assert.Equal(string.Empty, result.Config.Wifi.Host);
        Assert.Equal(3232, result.Config.Wifi.Port);
        Assert.Equal(string.Empty, result.Config.Wifi.Token);
        Assert.NotEmpty(result.Warnings);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("not-a-valid-token", StringComparison.Ordinal));
    }

    [Fact]
    public void Wifi_Clone_IsDeep_AndValidateHelpersArePublic()
    {
        var config = AgentConfig.CreateDefault();
        config.Wifi.Host = "alicepc.local";
        config.Wifi.Port = 4000;
        config.Wifi.Token = new string('a', 64);
        var clone = config.Clone();
        clone.Wifi.Host = "other";
        clone.Wifi.Token = string.Empty;
        Assert.Equal("alicepc.local", config.Wifi.Host);
        Assert.Equal(new string('a', 64), config.Wifi.Token);
        Assert.Equal(4000, clone.Wifi.Port);
        Assert.True(ConfigNormalizer.IsValidWifiHost("alicepc.local"));
        Assert.True(ConfigNormalizer.IsValidWifiHost("192.168.1.50"));
        Assert.False(ConfigNormalizer.IsValidWifiHost("http://x"));
        Assert.False(ConfigNormalizer.IsValidWifiHost(""));
        Assert.True(ConfigNormalizer.IsValidWifiToken(new string('a', 64)));
        Assert.False(ConfigNormalizer.IsValidWifiToken(new string('A', 64)));
    }
}
