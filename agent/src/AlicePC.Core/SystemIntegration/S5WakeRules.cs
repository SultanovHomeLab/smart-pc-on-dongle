namespace AlicePC.SystemIntegration;

/// <summary>State of one item of the "ready to wake from a full shutdown (S5)" check (v0.7.12).</summary>
public enum S5ItemState
{
    /// <summary>The item is in the right state.</summary>
    Ok,

    /// <summary>The item is in the wrong state and can be fixed (an explicit user action / the "Set up S5" button).</summary>
    NeedsFix,

    /// <summary>The value could not be read (the adapter does not expose the property, or Windows did not report it).</summary>
    Unknown,
}

/// <summary>Overall verdict of the S5 wake readiness check.</summary>
public enum S5WakeStatus
{
    /// <summary>Wake on Magic Packet = On, Enable PME = On, the adapter is allowed to wake (wake_armed) and Fast Startup is off.</summary>
    Ready,

    /// <summary>At least one item is definitely in the wrong state.</summary>
    NotReady,

    /// <summary>Nothing is definitely wrong, but at least one item could not be determined — never reported as ready.</summary>
    Unknown,
}

/// <summary>One item the "Set up wake from S5" action may change (used for the confirmation list and the summary).</summary>
public enum S5WakeItem
{
    WakeOnMagicPacket,
    EnablePme,
    WakeOnPattern,
    FastStartup,
    DeviceWake,
}

/// <summary>The per-item states and the verdict of the S5 wake readiness check.</summary>
public sealed record S5Readiness(
    S5ItemState WakeOnMagicPacket,
    S5ItemState EnablePme,
    S5ItemState WakeArmed,
    S5ItemState FastStartup,
    S5WakeStatus Status);

/// <summary>What the "Set up wake from S5" action has to change (only what is missing) and what it cannot determine.</summary>
public sealed record S5FixPlan(
    bool EnableWakeOnMagicPacket,
    bool EnablePme,
    bool DisableWakeOnPattern,
    bool DisableFastStartup,
    bool EnableDeviceWake,
    IReadOnlyList<S5WakeItem> Unavailable)
{
    /// <summary>True when at least one setting will be changed.</summary>
    public bool HasChanges => EnableWakeOnMagicPacket || EnablePme || DisableWakeOnPattern || DisableFastStartup || EnableDeviceWake;

    /// <summary>True when everything needed is already in place and nothing is unknown — the "already set up" case.</summary>
    public bool AlreadyDone => !HasChanges && Unavailable.Count == 0;
}

/// <summary>
/// v0.7.12: pure rules for "wake from a full shutdown (S5)". Live case 01.01.2027 on the user's PC: the PC
/// woke from sleep/hibernation but not from S5 — the Intel I211 had "Wake on Magic Packet" = Enabled but "Enable PME"
/// = Disabled (without PME the NIC does not wake the PC from S5), "Wake on Pattern Match" was on and Fast Startup was
/// on; after Enable PME = Enabled, Pattern = Disabled and HiberbootEnabled = 0 WOL from S5 worked (the dongle stayed
/// online in S5). Only WOL wakes the PC from S5 (the dongle's USB HID does not work in S5; from S3/S4 both WOL and the
/// dongle HID wake it).
///
/// Readiness needs: Wake on Magic Packet = true, Enable PME = true (null — "unknown/unavailable", never ready), the
/// adapter allowed to wake (wake_armed) = true, Fast Startup = false (true — "may interfere", not OK). Fast Startup is
/// not required for hibernation; it only speeds up booting after "Shut down".
/// </summary>
public static class S5WakeRules
{
    /// <summary>Maps a positive requirement ("this must be true"): true → Ok, false → NeedsFix, null → Unknown.</summary>
    public static S5ItemState State(bool? value) => value switch
    {
        true => S5ItemState.Ok,
        false => S5ItemState.NeedsFix,
        null => S5ItemState.Unknown,
    };

    /// <summary>Fast Startup is the one requirement that must be FALSE: off → Ok, on → NeedsFix, unknown → Unknown.</summary>
    public static S5ItemState FastStartupState(bool? fastStartupEnabled) => fastStartupEnabled switch
    {
        false => S5ItemState.Ok,
        true => S5ItemState.NeedsFix,
        null => S5ItemState.Unknown,
    };

    public static S5Readiness Evaluate(bool? wakeOnMagicPacket, bool? enablePme, bool? wakeArmed, bool? fastStartupEnabled)
    {
        var womp = State(wakeOnMagicPacket);
        var pme = State(enablePme);
        var armed = State(wakeArmed);
        var fastStartup = FastStartupState(fastStartupEnabled);
        var status = womp == S5ItemState.NeedsFix || pme == S5ItemState.NeedsFix || armed == S5ItemState.NeedsFix || fastStartup == S5ItemState.NeedsFix
            ? S5WakeStatus.NotReady
            : womp == S5ItemState.Unknown || pme == S5ItemState.Unknown || armed == S5ItemState.Unknown || fastStartup == S5ItemState.Unknown
                ? S5WakeStatus.Unknown
                : S5WakeStatus.Ready;
        return new S5Readiness(womp, pme, armed, fastStartup, status);
    }

    /// <summary>Evaluates the snapshot; a missing snapshot is "unknown" everywhere (never "ready").</summary>
    public static S5Readiness Evaluate(SystemSettingsSnapshot? snapshot) => snapshot == null
        ? new S5Readiness(S5ItemState.Unknown, S5ItemState.Unknown, S5ItemState.Unknown, S5ItemState.Unknown, S5WakeStatus.Unknown)
        : Evaluate(snapshot.NicWakeOnMagicPacket, snapshot.NicEnablePme, snapshot.NicWakeArmed, snapshot.FastStartupEnabled);

    /// <summary>
    /// What "Set up wake from S5" has to change: only the missing items. Wake on Pattern Match is turned off when it is
    /// on (it may cause random wake-ups; the dongle needs only the magic packet) — an unknown Pattern value is ignored,
    /// it is not required for S5. Items whose current value cannot be determined are NOT guessed: they are listed in
    /// <see cref="S5FixPlan.Unavailable"/> and the caller reports them honestly. The device wake (powercfg
    /// /deviceenablewake) is only planned when the adapter is known not to be armed and is not known to be
    /// non-programmable.
    /// </summary>
    public static S5FixPlan Plan(SystemSettingsSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            return new S5FixPlan(false, false, false, false, false, new[]
            {
                S5WakeItem.WakeOnMagicPacket, S5WakeItem.EnablePme, S5WakeItem.FastStartup, S5WakeItem.DeviceWake,
            });
        }

        var unavailable = new List<S5WakeItem>();
        if (snapshot.NicWakeOnMagicPacket == null)
        {
            unavailable.Add(S5WakeItem.WakeOnMagicPacket);
        }

        if (snapshot.NicEnablePme == null)
        {
            unavailable.Add(S5WakeItem.EnablePme);
        }

        if (snapshot.FastStartupEnabled == null)
        {
            unavailable.Add(S5WakeItem.FastStartup);
        }

        if (snapshot.NicWakeArmed == null || (snapshot.NicWakeArmed == false && snapshot.NicWakeProgrammable == false))
        {
            unavailable.Add(S5WakeItem.DeviceWake);
        }

        return new S5FixPlan(
            EnableWakeOnMagicPacket: snapshot.NicWakeOnMagicPacket == false,
            EnablePme: snapshot.NicEnablePme == false,
            DisableWakeOnPattern: snapshot.NicWakeOnPattern == true,
            DisableFastStartup: snapshot.FastStartupEnabled == true,
            EnableDeviceWake: snapshot.NicWakeArmed == false && snapshot.NicWakeProgrammable != false,
            Unavailable: unavailable);
    }
}
