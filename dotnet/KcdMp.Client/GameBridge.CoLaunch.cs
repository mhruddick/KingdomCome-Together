// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using KcdMp.Wire;

namespace KcdMp.Client;

/// <summary>
/// M5 Phase B: Parallel Co-Launch (plans/m5-fast-join-and-parallel-colaunch.md).
///
/// When both players launch together from the WO-159 main menu (with pre-warmed
/// Phase A agents), the host verifies and streams its already-existing .whs save
/// to the waiting joiner before either machine issues wh_sys_LoadGame, so both
/// 60-90 s loads run simultaneously instead of sequentially:
///   * Host finishes first: immediately arms the WO-123 + WO-151 pause barrier on
///     Gameplay started so zero host ticks/NPCs drift while waiting for the joiner.
///   * Joiner finishes first: keeps WO-136 hold active after PostLoad checks until
///     JoinStateHostLoaded arrives from the host, then places beside host and sends Ready.
///   * Any ineligibility (late joiner, switch off, no choice yet, mid-session reload,
///     watch-prologue) falls back seamlessly to the normal WO-123 / WO-124 flow.
///   * Save safety (Hard Rule 3): host's original .whs is read-only; joiner loads only
///     a transient mpworld&lt;joinId&gt;.whs deleted right after Gameplay started.
/// </summary>
public partial class GameBridge
{
    private bool CoLaunchActive => CoLaunchRules.IsEnabled(config.CoLaunchEnabled);

    // Host: waiting joiners at the main menu that sent JoinRequest(joinId=0, flag=CoLaunchReady).
    private readonly ConcurrentDictionary<byte, DateTime> _coLaunchReadyPeers = new();
    // Joiner: beacon throttle + incoming co-launch offer tracking.
    private DateTime _coLaunchBeaconSentUtc = DateTime.MinValue;
    private volatile uint _coLaunchIncomingId;
    private volatile uint _coLaunchHostLoadedId;

    private void CoLaunchOnConnect()
    {
        _coLaunchReadyPeers.Clear();
        _coLaunchBeaconSentUtc = DateTime.MinValue;
        _coLaunchIncomingId = 0;
        _coLaunchHostLoadedId = 0;
    }

    private void CoLaunchOnDisconnect()
    {
        _coLaunchReadyPeers.Clear();
        _coLaunchIncomingId = 0;
        _coLaunchHostLoadedId = 0;
        if (_jj is { CoLaunch: true } j) j.HostAbortedTcs.TrySetResult("relay-lost");
    }

    private void CoLaunchOnPeerGone(byte ghostId)
    {
        _coLaunchReadyPeers.TryRemove(ghostId, out _);
        if (_jj is { CoLaunch: true } j && j.Host == ghostId) j.HostAbortedTcs.TrySetResult("host-left");
    }

    // ---------------------------------------------------------------- joiner: ready beacon & offer acceptance

    private async Task CoLaunchJoinerTickAsync()
    {
        if (!CoLaunchActive || _isDamageAuthority || _where != GameWhere.Menu || _joinedWorld) return;
        if (_jj is not null || _joinRx is not null || _joinOutId != 0 || _gameQuitting || _leaveInProgress) return;
        if (!_wo122Connected || !_combatRoleApplied || LivePartners().Count == 0) return;
        if ((DateTime.UtcNow - _coLaunchBeaconSentUtc).TotalSeconds < CoLaunchRules.ReadyBeaconIntervalS) return;
        _coLaunchBeaconSentUtc = DateTime.UtcNow;
        try
        {
            await WriteJoinAsync(WorldReceiver.BuildRequest(0, Protocol.JoinRequestFlagCoLaunchReady));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"MP-COLAUNCH joiner: ready beacon not sent: {ex.Message}");
        }
    }

    private void CoLaunchNudgeBeacon() => _coLaunchBeaconSentUtc = DateTime.MinValue;

    /// <summary>Joiner: JoinStateCoLaunchOffer from host before unsolicited WorldOffer.</summary>
    private void CoLaunchOnOfferStatus(byte host, uint joinId)
    {
        if (joinId == 0) return;
        bool hasSlot = Wo180SlotAvailableOrTell();
        bool hasChoiceOrWorld = (_peerTag is not null && _henry.HasWorld(_peerTag)) || CurrentChoice() is not null;
        bool hasActive = _jj is not null || _joinRx is not null || _joinOutId != 0;
        if (!CoLaunchRules.IsJoinerEligible(CoLaunchActive, _isDamageAuthority, _where == GameWhere.Menu,
                _joinedWorld, hasActive, hasSlot, hasChoiceOrWorld, out string why))
        {
            Console.WriteLine($"MP-COLAUNCH joiner: refusing co-launch offer 0x{joinId:x8} from host {host} ({why}) -- falling back to normal join");
            _ = Task.Run(async () =>
            {
                try { await WriteJoinAsync(WorldReceiver.BuildAbort(host, joinId, Protocol.JoinAbortJoinerCancel)); } catch { }
            });
            return;
        }
        _joinOutId = joinId;
        _coLaunchIncomingId = joinId;
        Wo206NoteOwnAttempt(joinId);
        WorldReceiver.SweepStaging(WorldReceiver.DefaultStagingDir());
        SetJoinUi("receiving", "Co-launching with host...");
        Console.WriteLine($"MP-COLAUNCH joiner: accepted co-launch offer 0x{joinId:x8} from host {host} -- awaiting world stream");
    }

    /// <summary>Joiner: JoinStateHostLoaded from host once host reaches Gameplay started.</summary>
    private void CoLaunchOnHostLoadedStatus(byte host, uint joinId)
    {
        if (joinId == 0) return;
        _coLaunchHostLoadedId = joinId;
        if (_jj is { CoLaunch: true } j && j.JoinId == joinId && j.Host == host)
        {
            Console.WriteLine($"MP-COLAUNCH joiner: host {host} reached Gameplay started for join 0x{joinId:x8}");
            j.HostLoadedTcs.TrySetResult(true);
        }
    }

    /// <summary>
    /// Joiner PostLoad barrier (only for j.CoLaunch): if the joiner finished loading before the host,
    /// keep the WO-136 hold active and wait until JoinStateHostLoaded arrives (or host aborts/times out).
    /// Returns false if the join was aborted and LeaveAfterFailedJoinAsync was already triggered.
    /// </summary>
    private async Task<bool> CoLaunchJoinerWaitForHostAsync(JoinerJoin j)
    {
        if (!j.CoLaunch) return true;
        if (_coLaunchHostLoadedId == j.JoinId) j.HostLoadedTcs.TrySetResult(true);

        if (!j.HostLoadedTcs.Task.IsCompleted)
        {
            Console.WriteLine($"MP-COLAUNCH joiner: join 0x{j.JoinId:x8} finished loading before host -- holding world until host reaches Gameplay started");
            SetJoinUi("loading", "Waiting for your host to finish loading...");
            var deadline = DateTime.UtcNow.AddSeconds(CoLaunchRules.JoinerWaitHostTimeoutS);
            while (!j.HostLoadedTcs.Task.IsCompleted && !j.HostAbortedTcs.Task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    Console.WriteLine($"MP-COLAUNCH joiner: join 0x{j.JoinId:x8} timed out waiting for host load ({CoLaunchRules.JoinerWaitHostTimeoutS:F0} s) -- leaving safely");
                    await LeaveAfterFailedJoinAsync(j, Protocol.JoinAbortTimeout, "timeout", "Your host took too long to finish loading.");
                    return false;
                }
                // Keep WO-136 hold armed while waiting so NPCs/avatars are not touched before host enters world.
                _w136SettleUntilUtc = DateTime.UtcNow.AddSeconds(5);
                _ = ExecLuaAsync("if KCD2MP_W136Hold then KCD2MP_W136Hold(true, 15, \"co-launch-wait\") end");
                var waited = await Task.WhenAny(j.HostLoadedTcs.Task, j.HostAbortedTcs.Task, Task.Delay(1000));
                if (waited == j.HostLoadedTcs.Task || waited == j.HostAbortedTcs.Task) break;
            }
        }

        if (j.HostAbortedTcs.Task.IsCompleted)
        {
            string why = j.HostAbortedTcs.Task.Result;
            Console.WriteLine($"MP-COLAUNCH joiner: join 0x{j.JoinId:x8} aborted while waiting for host ({why}) -- leaving safely");
            await LeaveAfterFailedJoinAsync(j, 0, why,
                why == "host-load-failed" ? "Your host's save failed to load." : $"Your host stopped the co-launch ({why}).");
            return false;
        }

        // Wait briefly (up to 2 s) for the host's first world position so Step 4 places us right beside them.
        var posDeadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < posDeadline && !j.HostAbortedTcs.Task.IsCompleted)
        {
            if (_ghostLastPos.TryGetValue(j.Host, out var hp) && (DateTime.UtcNow - hp.AtUtc).TotalSeconds < 5) break;
            await Task.Delay(100);
        }
        return true;
    }

    // ---------------------------------------------------------------- host: beacon intake, pre-load stream, barrier

    private void CoLaunchHostOnReadyBeacon(byte src)
    {
        if (!(_combatRoleApplied && _isDamageAuthority && _sharedWorld && CoLaunchActive)) return;
        bool added = !_coLaunchReadyPeers.ContainsKey(src);
        _coLaunchReadyPeers[src] = DateTime.UtcNow;
        if (added)
        {
            string who = _ghostNames.TryGetValue(src, out var n) ? n : $"player {src}";
            Console.WriteLine($"MP-COLAUNCH host: {who} (ghost {src}) is waiting at the main menu and ready for parallel co-launch");
        }
    }

    private List<byte> CoLaunchEligiblePeers()
    {
        var now = DateTime.UtcNow;
        var live = new HashSet<byte>(LivePartners());
        var ready = new List<byte>();
        foreach (var kv in _coLaunchReadyPeers)
        {
            if (!live.Contains(kv.Key) || !CoLaunchRules.IsBeaconFresh(kv.Value, now))
            {
                _coLaunchReadyPeers.TryRemove(kv.Key, out _);
                continue;
            }
            ready.Add(kv.Key);
        }
        ready.Sort();
        return ready;
    }

    /// <summary>
    /// Host IPC (/co-launch?pl=&lt;n&gt;&amp;name=&lt;save&gt;): called by Home.Wo159 right before wh_sys_LoadGame.
    /// Verifies the existing .whs on disk (read-only), pairs host stores, streams to the waiting joiner,
    /// waits for WorldDone, arms the parallel load barrier, and returns immediately so both games load together.
    /// Never blocks the host from loading: any ineligibility or transfer failure returns CoLaunch=false.
    /// </summary>
    internal async Task<(bool CoLaunch, uint JoinId, string Reason)> CoLaunchHostPrepareAsync(int playline, string saveName)
    {
        if (!CoLaunchRules.IsValidSaveTarget(playline, saveName)) return (false, 0, "invalid-save");
        var readyPeers = CoLaunchEligiblePeers();
        if (!CoLaunchRules.IsHostEligible(CoLaunchActive, _combatRoleApplied && _isDamageAuthority, _sharedWorld,
                _where == GameWhere.Menu, _hostJoin is not null, watchPrologue: false, readyPeers.Count, out string why))
        {
            Console.WriteLine($"MP-COLAUNCH host: skipping co-launch for playline{playline}/{saveName} ({why}) -- normal load");
            return (false, 0, why);
        }

        string? savesDir = ResolveSavesDirForJoin();
        if (savesDir is null) return (false, 0, "no-saves-dir");
        string fullPath = Path.Combine(savesDir, $"playline{playline}", saveName + ".whs");
        if (!File.Exists(fullPath)) return (false, 0, "save-not-found");

        byte[] bytes;
        WhsSave.VerifyResult v;
        try
        {
            bytes = WhsSave.ReadShared(fullPath);   // Hard Rule 3: strictly read-only on the host's save
            v = WhsSave.Verify(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"MP-COLAUNCH host: could not read {SaveDisplay(fullPath)}: {ex.Message} -- normal load");
            return (false, 0, "read-failed");
        }
        if (!v.Ok || bytes.Length > Protocol.WorldMaxBytes)
        {
            Console.WriteLine($"MP-COLAUNCH host: {SaveDisplay(fullPath)} rejected ({(v.Ok ? "too-big" : v.Reason)}) -- normal load");
            return (false, 0, v.Ok ? "too-big" : "verify-failed");
        }

        try
        {
            var raw = WhsSave.Inflate(bytes).Raw;
            var who = WhsSave.PlayerOf(raw);
            if (!who.IsHenry)
            {
                Console.WriteLine($"MP-COLAUNCH host: {SaveDisplay(fullPath)} player={who.Player} is not Henry -- normal load");
                return (false, 0, "not-henry");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Console.WriteLine($"MP-COLAUNCH host: inflate failed for {SaveDisplay(fullPath)}: {ex.Message} -- normal load");
            return (false, 0, "inflate-failed");
        }

        // Pair world seed, branch head, and M3/M4/WO-134 stores with this save before offering it.
        Wo125HostIdentify(fullPath, loaded: true, "co-launch");
        if (_hostWorldHenry != true || _hostWorldSeed is not uint seed)
            return (false, 0, "identify-failed");

        byte joiner = readyPeers[0];
        string partner = _ghostNames.TryGetValue(joiner, out var n) ? n : $"player {joiner}";
        uint joinId = (uint)Random.Shared.Next(1, int.MaxValue);
        var j = new HostJoin
        {
            JoinId = joinId,
            Joiner = joiner,
            Partner = partner,
            CoLaunch = true,
            HostLoading = true,
            Phase = "co-launch-sending",
        };
        lock (_joinGate)
        {
            if (_hostJoin is not null) return (false, 0, "join-active");
            _hostJoin = j;
        }
        Wo206HostJoinStarted(joinId);
        _coLaunchReadyPeers.TryRemove(joiner, out _);

        string failReason = "failed";
        byte abortCode = Protocol.JoinAbortIo;
        try
        {
            byte[] md5 = Convert.FromHexString(v.Md5);
            var sender = new WorldSender(bytes, joinId, joiner, worldSavedSeq: 0, md5);
            j.Sender = sender;

            var (_, flags) = Wo125SessionIdentity();
            _modeEverShared = true;
            _modeTold[joiner] = true;
            await WriteJoinAsync(JoinStatusCodec.Build(joiner, Wo157InstallKey(), Protocol.JoinStateHostKey, Protocol.JoinReasonId("host-key"), 0));
            await WriteJoinAsync(JoinStatusCodec.Build(joiner, seed, Protocol.JoinStateSession, Protocol.JoinReasonId("shared-world"), flags));
            await Wo125SendBranchReplayAsync(joinId);
            await TrySendStatusAsync(j, Protocol.JoinStateCoLaunchOffer, "co-launch");
            await WriteJoinAsync(sender.BuildOfferPacket());

            var sendT0 = DateTime.UtcNow;
            using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(j.Cts.Token);
            transferCts.CancelAfter(TimeSpan.FromSeconds(CoLaunchRules.PreLoadTransferTimeoutS));
            var tct = transferCts.Token;

            Console.WriteLine(FormattableString.Invariant(
                $"MP-COLAUNCH host: join 0x{joinId:x8} streaming {SaveDisplay(fullPath)} ({bytes.Length} B, {sender.ChunkCount} chunks, md5={v.Md5[..8].ToLowerInvariant()}) to {partner} (ghost {joiner}) before load"));

            bool done = false;
            while (!done)
            {
                foreach (var pkt in sender.TakeSendable()) await WriteJoinAsync(pkt);
                var msg = await j.Inbox.Reader.ReadAsync(tct);
                switch (msg.Type)
                {
                    case Protocol.WorldAckDown:
                        uint next = msg.Body.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(msg.Body) : uint.MaxValue;
                        if (!sender.OnAck(next, out string ackWhy))
                        {
                            failReason = "bad-ack"; abortCode = Protocol.JoinAbortProtocol;
                            Console.WriteLine($"MP-COLAUNCH host: join 0x{joinId:x8} bad ack ({ackWhy}) -- falling back to normal load");
                            await FinishHostJoinAsync(j, failReason, abortCode);
                            return (false, 0, failReason);
                        }
                        break;
                    case Protocol.WorldDoneDown:
                        bool shaOk = sender.AllAcked && msg.Body.Length == 8
                                     && msg.Body.AsSpan().SequenceEqual(sender.Offer.Sha256.AsSpan(0, 8));
                        if (!shaOk)
                        {
                            failReason = "hash-mismatch"; abortCode = Protocol.JoinAbortHashMismatch;
                            Console.WriteLine($"MP-COLAUNCH host: join 0x{joinId:x8} Done hash mismatch -- falling back to normal load");
                            await FinishHostJoinAsync(j, failReason, abortCode);
                            return (false, 0, failReason);
                        }
                        double secs = (DateTime.UtcNow - sendT0).TotalSeconds;
                        Console.WriteLine(FormattableString.Invariant(
                            $"MP-COLAUNCH host: join 0x{joinId:x8} pre-load transfer complete ({bytes.Length} B in {secs:F2} s) -- launching both games in parallel"));
                        done = true;
                        break;
                    case Protocol.JoinAbortDown:
                        byte r = msg.Body.Length > 0 ? msg.Body[0] : (byte)0;
                        failReason = r == Protocol.JoinAbortJoinerCancel ? "joiner-declined" : Protocol.JoinAbortName(r);
                        Console.WriteLine($"MP-COLAUNCH host: join 0x{joinId:x8} declined/aborted by {partner} ({failReason}) -- falling back to normal load");
                        await FinishHostJoinAsync(j, failReason, abortReason: 0);
                        return (false, 0, failReason);
                }
            }

            j.Phase = "co-launch-loading";
            j.LastJoinerMsgMs = Environment.TickCount64;
            _ = RunHostCoLaunchBarrierAsync(j);
            return (true, joinId, "ok");
        }
        catch (OperationCanceledException)
        {
            failReason = j.CancelReason ?? "transfer-timeout";
            abortCode = failReason is "joiner-gone" or "relay-lost" ? (byte)0 : Protocol.JoinAbortTimeout;
            Console.WriteLine($"MP-COLAUNCH host: join 0x{joinId:x8} pre-load transfer cancelled ({failReason}) -- falling back to normal load");
            await FinishHostJoinAsync(j, failReason, abortCode);
            return (false, 0, failReason);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"MP-COLAUNCH host: join 0x{joinId:x8} pre-load transfer failed: {ex.Message} -- falling back to normal load");
            await FinishHostJoinAsync(j, failReason, abortCode);
            return (false, 0, failReason);
        }
    }

    internal void CoLaunchHostAbortFromLauncher(uint joinId, string reason)
    {
        if (_hostJoin is { CoLaunch: true } j && (joinId == 0 || j.JoinId == joinId))
        {
            Console.WriteLine($"MP-COLAUNCH host: launcher aborted co-launch 0x{j.JoinId:x8} ({reason})");
            j.HostLoadFailed.TrySetResult(true);
            j.Cancel(reason);
        }
    }

    private void CoLaunchHostOnLoadAccepted()
    {
        if (_hostJoin is { CoLaunch: true, HostLoading: true } j)
            j.HostLoadStarted.TrySetResult(true);
    }

    private void CoLaunchHostOnGameplayStarted()
    {
        if (_hostJoin is { CoLaunch: true, HostLoading: true } j)
        {
            j.HostLoading = false;
            j.HostGameplayStarted.TrySetResult(true);
        }
    }

    private void CoLaunchHostOnLoadFailedToMenu()
    {
        if (_hostJoin is { CoLaunch: true, HostLoading: true } j)
        {
            j.HostLoading = false;
            j.HostLoadFailed.TrySetResult(true);
        }
    }

    /// <summary>
    /// Host synchronized barrier after pre-load transfer completes:
    ///   1. Waits while host loads in parallel (collecting any early JoinerReady or JoinAbort).
    ///   2. On host Gameplay started, sends JoinStateHostLoaded to joiner.
    ///      - If joiner is already ready: finishes with zero host pause.
    ///      - If joiner is still loading: immediately pauses host (WO-123 + WO-151 hold) so zero
    ///        simulation ticks drift until JoinerReady arrives, with full silence/disconnect safety.
    ///   3. If host save fails to load (or never starts): sends JoinAbortHostLoadFailed so joiner cleans up.
    /// </summary>
    private async Task RunHostCoLaunchBarrierAsync(HostJoin j)
    {
        string resumeReason = "failed";
        byte abortReason = 0;
        var ct = j.Cts.Token;
        bool joinerReadyEarly = false;
        uint joinerReadySeq = 0;
        var loadStartDeadline = DateTime.UtcNow.AddSeconds(CoLaunchRules.HostLoadStartTimeoutS);
        var loadFinishDeadline = DateTime.UtcNow.AddSeconds(CoLaunchRules.HostLoadFinishTimeoutS);

        try
        {
            // ---- Phase 1: wait for host's own load to reach Gameplay started while watching joiner messages
            while (!j.HostGameplayStarted.Task.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                if (j.HostLoadFailed.Task.IsCompleted)
                {
                    abortReason = Protocol.JoinAbortHostLoadFailed;
                    resumeReason = "host-load-failed";
                    Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} host save failed to load -- aborting co-launch");
                    return;
                }
                if (!j.HostLoadStarted.Task.IsCompleted && DateTime.UtcNow >= loadStartDeadline)
                {
                    abortReason = Protocol.JoinAbortHostLoadFailed;
                    resumeReason = "host-load-failed";
                    Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} host load never started within {CoLaunchRules.HostLoadStartTimeoutS:F0} s -- aborting co-launch");
                    return;
                }
                if (DateTime.UtcNow >= loadFinishDeadline)
                {
                    abortReason = Protocol.JoinAbortHostLoadFailed;
                    resumeReason = "host-load-failed";
                    Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} host load timed out ({CoLaunchRules.HostLoadFinishTimeoutS:F0} s) -- aborting co-launch");
                    return;
                }

                // Drain any messages from the joiner while host is loading
                while (j.Inbox.Reader.TryRead(out var early))
                {
                    j.LastJoinerMsgMs = Environment.TickCount64;
                    if (early.Type == Protocol.JoinerReadyDown)
                    {
                        joinerReadyEarly = true;
                        joinerReadySeq = early.Body.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(early.Body) : 0;
                        Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} {j.Partner} reported ready while host was still loading");
                    }
                    else if (early.Type == Protocol.JoinAbortDown)
                    {
                        byte r = early.Body.Length > 0 ? early.Body[0] : (byte)0;
                        resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                        Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} {j.Partner} aborted during parallel load ({Protocol.JoinAbortName(r)})");
                        return;
                    }
                }

                await Task.WhenAny(j.HostGameplayStarted.Task, j.HostLoadFailed.Task, Task.Delay(250, ct));
            }

            // ---- Phase 2: host is in the world -- notify joiner immediately
            Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} host reached Gameplay started -- sending host-loaded barrier signal to {j.Partner}");
            await TrySendStatusAsync(j, Protocol.JoinStateHostLoaded, "co-launch");

            // Check one last time if JoinerReady already arrived
            while (j.Inbox.Reader.TryRead(out var msg0))
            {
                j.LastJoinerMsgMs = Environment.TickCount64;
                if (msg0.Type == Protocol.JoinerReadyDown)
                {
                    joinerReadyEarly = true;
                    joinerReadySeq = msg0.Body.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(msg0.Body) : 0;
                }
                else if (msg0.Type == Protocol.JoinAbortDown)
                {
                    byte r = msg0.Body.Length > 0 ? msg0.Body[0] : (byte)0;
                    resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                    return;
                }
            }

            if (joinerReadyEarly)
            {
                Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} both players loaded together (worldsaved_seq={joinerReadySeq}) -- zero pause needed");
                _ = Wo134OnJoinerReadyAsync(j.Joiner);
                _ = Wo139OnJoinerReadyAsync(j.Joiner);
                resumeReason = "ready";
                return;
            }

            // Host finished first: immediately pause host world so zero simulation ticks drift while joiner finishes loading.
            j.Phase = "waiting-ready";
            j.LastJoinerMsgMs = Environment.TickCount64;
            j.SentPct = 100;
            for (int attempt = 0; attempt < 10 && !ct.IsCancellationRequested; attempt++)
            {
                if (j.Inbox.Reader.TryRead(out var mid))
                {
                    j.LastJoinerMsgMs = Environment.TickCount64;
                    if (mid.Type == Protocol.JoinerReadyDown)
                    {
                        Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} {j.Partner} reported ready right as host entered world -- skipping pause");
                        _ = Wo134OnJoinerReadyAsync(j.Joiner);
                        _ = Wo139OnJoinerReadyAsync(j.Joiner);
                        resumeReason = "ready";
                        return;
                    }
                    if (mid.Type == Protocol.JoinAbortDown)
                    {
                        byte r = mid.Body.Length > 0 ? mid.Body[0] : (byte)0;
                        resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                        return;
                    }
                }
                var reply = await AskModJoinTryAsync(j);
                if (reply is { Kind: "paused" }) break;
                await Task.Delay(500, ct);
            }
            j.PausedUtc = DateTime.UtcNow;
            j.Deadline = j.PausedUtc.Value.AddSeconds(_joinTimeoutS);
            await Wo151JoinHoldAsync(j, true);
            Wo154HostJoinPanel(j);
            await TrySendStatusAsync(j, Protocol.JoinStateWaitingReady, "co-launch");
            _ = ExecLuaAsync($"if KCD2MP_JoinProgress then KCD2MP_JoinProgress(\"{j.JoinId:x8}\", 100, \"loading\") end");
            Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} host finished first -- paused world while waiting for {j.Partner} to finish parallel load");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(Wo204Rules.JoinLoadSilenceS + 5));
            j.DeadlineCts = deadline;
            var dct = deadline.Token;

            while (true)
            {
                (byte Type, byte[] Body) msg;
                using (var tick = CancellationTokenSource.CreateLinkedTokenSource(dct))
                {
                    tick.CancelAfter(1000);
                    try { msg = await j.Inbox.Reader.ReadAsync(tick.Token); }
                    catch (OperationCanceledException) when (!dct.IsCancellationRequested)
                    {
                        long quietMs = Environment.TickCount64 - Interlocked.Read(ref j.LastJoinerMsgMs);
                        if (Wo204Rules.JoinLoadSilent(quietMs))
                        {
                            abortReason = Protocol.JoinAbortTimeout;
                            resumeReason = "timeout";
                            Interlocked.Increment(ref _w204JoinSilenceAborts);
                            Console.WriteLine(FormattableString.Invariant(
                                $"MP-COLAUNCH host: join 0x{j.JoinId:x8} nothing from {j.Partner} for {quietMs / 1000.0:F0} s while they load -- aborting, host world resumes"));
                            return;
                        }
                        continue;
                    }
                }
                j.LastJoinerMsgMs = Environment.TickCount64;
                if (msg.Type == Protocol.JoinerReadyDown)
                {
                    uint seq = msg.Body.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(msg.Body) : 0;
                    Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} {j.Partner} is ready (parallel load complete, seq={seq}) -- resuming both worlds together");
                    _ = Wo134OnJoinerReadyAsync(j.Joiner);
                    _ = Wo139OnJoinerReadyAsync(j.Joiner);
                    resumeReason = "ready";
                    return;
                }
                if (msg.Type == Protocol.JoinAbortDown)
                {
                    byte r = msg.Body.Length > 0 ? msg.Body[0] : (byte)0;
                    resumeReason = r == Protocol.JoinAbortJoinerCancel ? "cancel" : "failed";
                    Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} {j.Partner} aborted while loading ({Protocol.JoinAbortName(r)}) -- resuming host");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (j.CancelReason is { } why)
            {
                resumeReason = why;
                abortReason = why switch
                {
                    "host-load-failed" => Protocol.JoinAbortHostLoadFailed,
                    "cancel" => Protocol.JoinAbortHostCancel,
                    "joiner-gone" or "relay-lost" => 0,
                    _ => Protocol.JoinAbortHostCancel,
                };
            }
            else
            {
                resumeReason = "timeout";
                abortReason = Protocol.JoinAbortTimeout;
            }
        }
        catch (Exception ex)
        {
            resumeReason = "failed";
            abortReason = Protocol.JoinAbortIo;
            Console.WriteLine($"MP-COLAUNCH host: join 0x{j.JoinId:x8} barrier failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            await FinishHostJoinAsync(j, resumeReason, abortReason);
        }
    }
}
