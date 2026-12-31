namespace AlicePC.Firmware;

/// <summary>
/// v0.5.2 (review 0.5.1 m2): which flash-wizard lines are persisted to the tray log (tray.log).
/// The wizard's "Details" box is not written to disk, so the important diagnostics — auto-catch, failure, written
/// ok, result, wizard start/finish — must also reach the persistent log; a field failure then leaves evidence.
/// Per-block progress (SYNC retries, "Wrote …", "MD5 ok …", per-block progress) stays in "Details" only (no spam).
/// </summary>
public static class FlashLogPolicy
{
    private static readonly string[] Persisted =
    {
        "FLASH ROM auto-reset",   // includes "download mode caught…", "port vanished during the DTR/RTS pulse", "giving up…"
        "FLASH failed",
        "FLASH written ok",
        "FLASH cancelled",
        "FLASH internal error",
        "FLASH post-reset:",
        "FLASH hello mismatch",
        "FLASH no HELLO within",
        "FLASH result",
        "FLASH wizard start",
        "FLASH wizard finished",
        "FLASH wizard error",
    };

    private static readonly string[] Warnings =
    {
        "FLASH failed",
        "FLASH cancelled",
        "FLASH internal error",
        "did not come back",
        "did not appear",
        "reset/reopen error",
        "vanished during the DTR/RTS pulse",
        "giving up",
        "no new dongle",
        "hello mismatch",
        "no HELLO within",
        "HELLO probe failed",
        "dongle wait error",
        "FLASH wizard error",
    };

    /// <summary>True for the key flash-wizard lines that are persisted to tray.log in addition to "Details".</summary>
    public static bool ShouldPersist(string line) =>
        !string.IsNullOrEmpty(line) && Persisted.Any(p => line.Contains(p, StringComparison.Ordinal));

    /// <summary>True when a persisted line should be logged with Warn (failure / retry / waiting) rather than Info.</summary>
    public static bool IsWarning(string line) =>
        !string.IsNullOrEmpty(line) && Warnings.Any(p => line.Contains(p, StringComparison.Ordinal));
}
