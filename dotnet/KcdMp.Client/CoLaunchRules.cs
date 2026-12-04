// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
namespace KcdMp.Client;

/// <summary>
/// M5 Phase B: pure eligibility, timeout, and switch rules for Parallel Co-Launch.
/// Ships ON by default; KCDMP_TEST_COLAUNCH_OFF=1 (or --no-colaunch) disables it cleanly
/// so the twin falls back to the sequential WO-123 / WO-124 join path.
/// </summary>
public static class CoLaunchRules
{
    public const string EnvOff = "KCDMP_TEST_COLAUNCH_OFF";

    /// <summary>A waiting joiner's menu-ready beacon stays fresh for this long on the host.</summary>
    public const double ReadyPeerFreshS = 10.0;

    /// <summary>How often a waiting joiner at the main menu refreshes its co-launch-ready beacon.</summary>
    public const double ReadyBeaconIntervalS = 2.0;

    /// <summary>Maximum time the host waits for pre-load .whs transfer + WorldDone before falling back to normal load.</summary>
    public const double PreLoadTransferTimeoutS = 15.0;

    /// <summary>Maximum time the host barrier waits to see "Loading saved game" after returning from /co-launch.</summary>
    public const double HostLoadStartTimeoutS = 30.0;

    /// <summary>Maximum time the host barrier waits for the host's own "Gameplay started" before aborting the co-launch.</summary>
    public const double HostLoadFinishTimeoutS = 240.0;

    /// <summary>Maximum time a joiner who finished loading first waits for JoinStateHostLoaded before leaving safely.</summary>
    public const double JoinerWaitHostTimeoutS = 180.0;

    public static bool IsEnabled(bool configEnabled, string? envOff = null)
    {
        if (!configEnabled) return false;
        string? v = envOff ?? Environment.GetEnvironmentVariable(EnvOff);
        return string.IsNullOrWhiteSpace(v) || v.Equals("0", StringComparison.Ordinal) || v.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidSaveTarget(int playline, string? saveName) =>
        playline is >= 0 and <= 4
        && !string.IsNullOrWhiteSpace(saveName)
        && saveName.Length <= 40
        && saveName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static bool IsHostEligible(
        bool enabled,
        bool isHost,
        bool sharedWorld,
        bool atMenu,
        bool hasActiveJoin,
        bool watchPrologue,
        int readyPeerCount,
        out string reason)
    {
        if (!enabled) { reason = "disabled"; return false; }
        if (!isHost) { reason = "not-host"; return false; }
        if (!sharedWorld) { reason = "shared-world-off"; return false; }
        if (!atMenu) { reason = "not-at-menu"; return false; }
        if (hasActiveJoin) { reason = "join-active"; return false; }
        if (watchPrologue) { reason = "watch-prologue"; return false; }
        if (readyPeerCount <= 0) { reason = "no-waiting-joiner"; return false; }
        reason = "ok";
        return true;
    }

    public static bool IsJoinerEligible(
        bool enabled,
        bool isHost,
        bool atMenu,
        bool joinedWorld,
        bool hasActiveJoin,
        bool hasSlot,
        bool hasChoiceOrKnownWorld,
        out string reason)
    {
        if (!enabled) { reason = "disabled"; return false; }
        if (isHost) { reason = "is-host"; return false; }
        if (!atMenu) { reason = "not-at-menu"; return false; }
        if (joinedWorld) { reason = "already-in-world"; return false; }
        if (hasActiveJoin) { reason = "join-active"; return false; }
        if (!hasSlot) { reason = "no-free-slot"; return false; }
        if (!hasChoiceOrKnownWorld) { reason = "no-choice-yet"; return false; }
        reason = "ok";
        return true;
    }

    public static bool IsBeaconFresh(DateTime lastSeenUtc, DateTime nowUtc) =>
        (nowUtc - lastSeenUtc).TotalSeconds <= ReadyPeerFreshS;
}
