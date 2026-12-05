// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Collections.Concurrent;
using System.Globalization;
using KcdMp.Wire;

namespace KcdMp.Client;

// WO-157: the first public-beta patch, agent half (docs/WO-157-findings.md). The pure rules are Wo157Rules (Wo157.cs).
public partial class GameBridge
{
    /// <summary>
    /// The launcher's LAUNCH ANYWAY (WO-157 2.2) starts a game whose mod files it could not find. When the mod really
    /// is missing (its KCD2MP global is absent in the game's Lua), the game's own HUD says so. Harmless when the mod
    /// is loaded: the statement does nothing then.
    /// </summary>
    internal const string Wo157ModMissingLua =
        "if KCD2MP == nil then pcall(function() UIAction.CallFunction('hud', -1, 'ShowInfoText', " +
        "'Kingdom Come: Together did not load in this game: its mod file (kdcmp.pak) is missing or was blocked. " +
        "Close the game and read the launcher message.', 10, 15000, true) end) end";

    // ------------------------------------------------------------ 3b.5 sleeping together

    /// <summary>A partner's "woke" that arrived while this player's own skip ran, and did not stop it.</summary>
    private long _w157WokeKept;

    // ------------------------------------------------------------ 3b.8 the joiner's character is saved with the host's save

    private long _w157SavedToldMs = -1_000_000;

    /// <summary>
    /// Testers asked whether the other player's inventory saves. It does: each host save is paired with a snapshot of the
    /// joiner's character (WO-125). One short line on his screen when that happened -- at most once in 10 minutes, so an
    /// autosave every few minutes does not repeat it.
    /// </summary>
    private void Wo157TellCharacterSaved()
    {
        long now = Environment.TickCount64;
        if (now - _w157SavedToldMs < 600_000) return;
        _w157SavedToldMs = now;
        const string msg = "Your host's game saved, and your character with it (your inventory and progress in this world).";
        Console.WriteLine("MP-W157 told the joiner: his character was saved with the host's save");
        _ = ExecLuaAsync($"if KCD2MP_ShowNativeToast then KCD2MP_ShowNativeToast(\"{EscapeLua(msg)}\") end");
    }

    // ------------------------------------------------------------ switches (w157_cfg key=on|off ...)

    /// <summary>mp_trespass_hud (joiner, default off): his own game's trespass warning is shown unconditionally (0.45.1).</summary>
    private volatile bool _w157TrespassHud;
    /// <summary>Impatient Fork (0.65.6.5) mp_trespass_host_hud (joiner, default on): host-confirmed private trespass shows the real KCD2 HUD icon.</summary>
    private volatile bool _w157HostHud = true;
    /// <summary>Impatient Fork (0.65.6.5) mp_trespass_copy_quiet (joiner, default on): sets crime_disabledDirectPlayerTrespassReactions on open shopkeepers &amp; woken talk copies.</summary>
    private volatile bool _w157CopyQuiet = true;
    /// <summary>Impatient Fork (0.65.6.8) mp_reload_keep_time (both, default on): shared-world save reloads keep the save's real clock instead of WO-40 fast-forwarding to pre-reload time.</summary>
    private volatile bool _w157ReloadKeepTime = true;
    private string _w157LastTrespassVerdict = "";

    // #region Temporary trespass desync notice (0.65.6.5 -- easy to disable via mp_trespass_desync_notice off or delete this region)
    private volatile bool _w157DesyncNotice = true;
    private readonly ConcurrentDictionary<(byte Peer, int CellX, int CellY), long> _w157DesyncNoticed = new();

    private void Wo157MaybeNoticeShopDesync(byte src, float x, float y)
    {
        if (!_w157DesyncNotice) return;
        var (cx, cy) = Wo157Rules.DesyncAreaCell(x, y);
        long now = Environment.TickCount64;
        if (!_w157DesyncNoticed.TryAdd((src, cx, cy), now)) return;
        Console.WriteLine(FormattableString.Invariant($"WO157-DESYNC host noticed shop trespass desync for partner {src} at ({x:F1},{y:F1}) cell=({cx},{cy}) -- open here, suppressed on joiner"));
        const string msg = "Shop trespass desync detected for partner (open here) -- auto-suppressed.";
        _ = ExecLuaAsync($"if KCD2MP_ShowNativeToast then KCD2MP_ShowNativeToast(\"{EscapeLua(msg)}\") end");
    }

    private void Wo157ClearDesyncNotices() => _w157DesyncNoticed.Clear();
    // #endregion

    private void Wo157OnEvent(string name, string arg)
    {
        if (name == "w157_trespass")
        {
            if (W139Host) Wo157OnHostTrespassEvent((arg ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
            return;
        }
        if (name != "w157_cfg") return;
        foreach (var kv in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0 || kv[(eq + 1)..] is not ("on" or "off")) continue;
            bool on = kv[(eq + 1)..] == "on";
            switch (kv[..eq])
            {
                case "trespass_hud":
                    if (_w157TrespassHud != on) { _w157TrespassHud = on; _w139CfgKey = -1; }   // the next 1 s tick pushes it
                    Console.WriteLine($"MP-W157 mp_trespass_hud {(on ? "on: this joiner's own game shows its trespass warning" : "off: the host's world decides a trespass; this game's own warning is host-gated in a session")}");
                    break;
                case "trespass_host_hud":
                    _w157HostHud = on;
                    if (!on) _ = _combat.Wo139HudVerdictAsync(0);
                    Console.WriteLine($"MP-W157 mp_trespass_host_hud {(on ? "on: host-confirmed private trespass shows KCD2's trespass HUD" : "off: joiner trespass HUD stays hidden while mp_trespass_hud is off")}");
                    break;
                case "trespass_copy_quiet":
                    _w157CopyQuiet = on;
                    _ = Wo139ReconcileAllNoTrespassAsync();
                    Console.WriteLine($"MP-W157 mp_trespass_copy_quiet {(on ? "on: open shopkeepers and woken talk copies ignore stale local trespass" : "off: woken copies use local trespass reactions")}");
                    break;
                case "trespass_desync_notice":
                    _w157DesyncNotice = on;
                    Console.WriteLine($"MP-W157 mp_trespass_desync_notice {(on ? "on: host shows once-per-area notice when shop trespass desync is suppressed" : "off")}");
                    break;
                case "reload_keep_time":
                    _w157ReloadKeepTime = on;
                    if (on) { _reloadConvergeTarget = null; _peerWorldTimeUtc = DateTime.MinValue; }
                    Console.WriteLine($"MP-W157 mp_reload_keep_time {(on ? "on: shared-world reloads keep the save's own clock (WO-40 forward convergence off)" : "off: WO-40 reload convergence active")}");
                    break;
            }
        }
    }

    /// <summary>Host: Lua KCD2MP_W157HostTrespass emitted &lt;src&gt; &lt;id&gt; &lt;verdict&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;.</summary>
    private void Wo157OnHostTrespassEvent(string[] f)
    {
        if (f.Length < 6 || !byte.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte src)
            || !uint.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint id)) return;
        string? verdict = Wo157Rules.ParseTrespassVerdict(f[2]);
        if (verdict is null) return;
        _ = Wo139SendAsync(Protocol.CrimeHostUp, src, Protocol.CrimeHostTrespass, id, verdict);
        if (verdict == "open"
            && float.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
        {
            Wo157MaybeNoticeShopDesync(src, x, y);
        }
    }

    /// <summary>Joiner: host answered our trespass report with its world's area verdict (private | open | public | unknown).</summary>
    private async Task Wo157OnHostTrespassVerdictAsync(uint tok, string text)
    {
        string? verdict = Wo157Rules.ParseTrespassVerdict(text);
        if (verdict is null) return;
        byte code = Wo157Rules.TrespassHudCode(verdict, _w157HostHud);
        byte? res = await _combat.Wo139HudVerdictAsync(code);
        if (_w157LastTrespassVerdict != verdict)
        {
            _w157LastTrespassVerdict = verdict;
            Console.WriteLine($"MP-W157 joiner: host verdict for trespass #{tok} is '{verdict}' -> HUD {(code == 1 ? "shown (private)" : "hidden")} (dll={(res?.ToString(CultureInfo.InvariantCulture) ?? "no-answer")})");
        }
    }

    // ------------------------------------------------------------ 2.4 a start save several groups host

    private uint? _w157InstallKey;
    private volatile bool _w157PeerHostKeyKnown;
    private uint _w157PeerHostKey;

    /// <summary>This install's key, sent by a host beside its world's identity (state 10).</summary>
    private uint Wo157InstallKey() => _w157InstallKey ??= _henry.InstallKey();

    /// <summary>A world with this seed was hosted by this install (the launcher's host flow): its saves of it are its own.</summary>
    private bool Wo157HostedSeed(uint seed) => _henry.HostedHere(WhsSave.SeedTag(seed));

    /// <summary>The joiner's tag for the host's world with this seed (Wo157Rules.WorldTag).</summary>
    private string Wo157TagFor(uint seed)
    {
        string plain = WhsSave.SeedTag(seed);
        uint? key = _w157PeerHostKeyKnown ? _w157PeerHostKey : null;
        return Wo157Rules.WorldTag(seed, key, key is null ? null : _henry.WorldHostKey(plain));
    }

    /// <summary>JoinStatus state 10 from the host: its install key. Re-tags the host's world when it changes.</summary>
    private void Wo157OnHostKey(uint key)
    {
        if (key == 0) return;
        bool changed = !_w157PeerHostKeyKnown || _w157PeerHostKey != key;
        _w157PeerHostKey = key;
        _w157PeerHostKeyKnown = true;
        if (!changed || !_peerSeedKnown) return;
        string tag = Wo157TagFor(_peerSeed);
        if (tag != _peerTag)
        {
            Console.WriteLine($"MP-HENRY joiner: this host's world is kept apart from another host's world of the same start save here: {_peerTag} -> {tag}");
            _peerTag = tag;
            _chooseAsked = false;
        }
    }

    /// <summary>After a join: the world folder belongs to this host (a pre-WO-157 folder is claimed by the first host that comes).</summary>
    private void Wo157ClaimJoinedWorld(string tag)
    {
        if (!_w157PeerHostKeyKnown || !_peerSeedKnown) return;
        try { _henry.ClaimHost(tag, WhsSave.SeedTag(_peerSeed), _w157PeerHostKey); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"MP-HENRY world {tag}: the host could not be recorded ({ex.Message})"); }
    }
}
