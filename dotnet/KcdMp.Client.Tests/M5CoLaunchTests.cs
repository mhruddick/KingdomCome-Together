// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using KcdMp.Wire;

namespace KcdMp.Client.Tests;

/// <summary>
/// M5 Phase B: Parallel Co-Launch rules, twin-switch behavior, protocol codecs,
/// save-target validation, and loopback IPC /co-launch + /co-launch-abort round trips.
/// </summary>
public class M5CoLaunchTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public void Twin_switch_gates_both_host_and_joiner_eligibility()
    {
        // Switch ON (default): both host and joiner are eligible when pre-warmed at menu.
        Assert.True(CoLaunchRules.IsEnabled(configEnabled: true, envOff: ""));
        Assert.True(CoLaunchRules.IsHostEligible(true, true, true, true, false, false, 1, out string hOn));
        Assert.Equal("ok", hOn);
        Assert.True(CoLaunchRules.IsJoinerEligible(true, false, true, false, false, true, true, out string jOn));
        Assert.Equal("ok", jOn);

        // Twin OFF (KCDMP_TEST_COLAUNCH_OFF=1 or --no-colaunch): both refuse cleanly and fall back to sequential join.
        Assert.False(CoLaunchRules.IsEnabled(configEnabled: true, envOff: "1"));
        Assert.False(CoLaunchRules.IsEnabled(configEnabled: false, envOff: ""));
        Assert.False(CoLaunchRules.IsHostEligible(false, true, true, true, false, false, 1, out string hOff));
        Assert.Equal("disabled", hOff);
        Assert.False(CoLaunchRules.IsJoinerEligible(false, false, true, false, false, true, true, out string jOff));
        Assert.Equal("disabled", jOff);
    }

    [Fact]
    public void ClientConfig_parses_colaunch_and_no_colaunch_flags()
    {
        var cfg = new ClientConfig();
        Assert.True(cfg.CoLaunchEnabled);
        cfg.ApplyCommandLine(["--no-colaunch"]);
        Assert.False(cfg.CoLaunchEnabled);
        cfg.ApplyCommandLine(["--colaunch"]);
        Assert.True(cfg.CoLaunchEnabled);
    }

    [Theory]
    [InlineData(true, true, true, false, false, 1, "ok", true)]
    [InlineData(false, true, true, false, false, 1, "not-host", false)]
    [InlineData(true, false, true, false, false, 1, "shared-world-off", false)]
    [InlineData(true, true, false, false, false, 1, "not-at-menu", false)]          // mid-session reload -> normal WO-123
    [InlineData(true, true, true, true, false, 1, "join-active", false)]
    [InlineData(true, true, true, false, true, 1, "watch-prologue", false)]         // prologue playback -> normal deferral
    [InlineData(true, true, true, false, false, 0, "no-waiting-joiner", false)]     // late joiner -> normal WO-123
    public void Host_eligibility_handles_all_fallback_conditions(
        bool isHost, bool sharedWorld, bool atMenu, bool hasActiveJoin, bool watchPrologue, int readyPeers,
        string wantReason, bool wantOk)
    {
        bool ok = CoLaunchRules.IsHostEligible(true, isHost, sharedWorld, atMenu, hasActiveJoin, watchPrologue, readyPeers, out string why);
        Assert.Equal(wantOk, ok);
        Assert.Equal(wantReason, why);
    }

    [Theory]
    [InlineData(false, true, false, false, true, true, "ok", true)]
    [InlineData(true, true, false, false, true, true, "is-host", false)]
    [InlineData(false, false, false, false, true, true, "not-at-menu", false)]
    [InlineData(false, true, true, false, true, true, "already-in-world", false)]
    [InlineData(false, true, false, true, true, true, "join-active", false)]
    [InlineData(false, true, false, false, false, true, "no-free-slot", false)]
    [InlineData(false, true, false, false, true, false, "no-choice-yet", false)]
    public void Joiner_eligibility_handles_all_fallback_conditions(
        bool isHost, bool atMenu, bool joinedWorld, bool hasActiveJoin, bool hasSlot, bool hasChoice,
        string wantReason, bool wantOk)
    {
        bool ok = CoLaunchRules.IsJoinerEligible(true, isHost, atMenu, joinedWorld, hasActiveJoin, hasSlot, hasChoice, out string why);
        Assert.Equal(wantOk, ok);
        Assert.Equal(wantReason, why);
    }

    [Fact]
    public void Beacon_freshness_and_save_target_validation_reject_stale_and_unsafe_inputs()
    {
        var now = DateTime.UtcNow;
        Assert.True(CoLaunchRules.IsBeaconFresh(now.AddSeconds(-3), now));
        Assert.True(CoLaunchRules.IsBeaconFresh(now.AddSeconds(-CoLaunchRules.ReadyPeerFreshS), now));
        Assert.False(CoLaunchRules.IsBeaconFresh(now.AddSeconds(-CoLaunchRules.ReadyPeerFreshS - 1), now));

        Assert.True(CoLaunchRules.IsValidSaveTarget(1, "save1078"));
        Assert.True(CoLaunchRules.IsValidSaveTarget(0, "autosave001"));
        Assert.False(CoLaunchRules.IsValidSaveTarget(-1, "save1078"));
        Assert.False(CoLaunchRules.IsValidSaveTarget(5, "save1078"));
        Assert.False(CoLaunchRules.IsValidSaveTarget(1, ""));
        Assert.False(CoLaunchRules.IsValidSaveTarget(1, "../save1078"));
        Assert.False(CoLaunchRules.IsValidSaveTarget(1, "playline1/save1078"));
        Assert.False(CoLaunchRules.IsValidSaveTarget(1, "save1078.whs"));
    }

    [Fact]
    public void CoLaunch_protocol_states_reasons_and_beacon_frame_encode_cleanly()
    {
        Assert.Equal("co-launch-offer", Protocol.JoinStateName(Protocol.JoinStateCoLaunchOffer));
        Assert.Equal("host-loaded", Protocol.JoinStateName(Protocol.JoinStateHostLoaded));
        Assert.Equal("host-load-failed", Protocol.JoinAbortName(Protocol.JoinAbortHostLoadFailed));
        Assert.True(Protocol.JoinReasonId("co-launch") > 0);
        Assert.True(Protocol.JoinReasonId("host-load-failed") > 0);

        var beacon = WorldReceiver.BuildRequest(0, Protocol.JoinRequestFlagCoLaunchReady);
        Assert.Equal(Protocol.JoinRequestUp, beacon[0]);
        Assert.Equal(Protocol.JoinHeaderLen + 1, beacon[1] | (beacon[2] << 8));
        Assert.Equal(Protocol.JoinTargetHost, beacon[3]);
        Assert.Equal(0u, BitConverter.ToUInt32(beacon, 4));
        Assert.Equal(Protocol.JoinRequestFlagCoLaunchReady, beacon[8]);

        var offerStatus = JoinStatusCodec.Build(2, 0x12345678u, Protocol.JoinStateCoLaunchOffer, Protocol.JoinReasonId("co-launch"), 0);
        Assert.Equal(Protocol.JoinStatusUp, offerStatus[0]);
        Assert.True(JoinStatusCodec.TryDecode(offerStatus.AsSpan(8), out byte st, out byte rs, out ushort arg));
        Assert.Equal((Protocol.JoinStateCoLaunchOffer, Protocol.JoinReasonId("co-launch"), (ushort)0), (st, rs, arg));
    }

    [Fact]
    public async Task VersionIpcServer_routes_co_launch_and_co_launch_abort_on_loopback()
    {
        int port = FreePort();
        int gotPl = -1;
        string gotName = "";
        uint abortedId = 0;
        string abortedReason = "";

        var ipc = new VersionIpcServer(
            () => [],
            port,
            onCoLaunch: (pl, name) =>
            {
                gotPl = pl;
                gotName = name;
                return Task.FromResult((true, 0x00001234u, "ok"));
            },
            onCoLaunchAbort: (jid, why) =>
            {
                abortedId = jid;
                abortedReason = why;
            });
        ipc.Start();
        try
        {
            using var http = new HttpClient();

            // Valid /co-launch request
            using var rOk = await http.PostAsync($"http://localhost:{port}/co-launch?pl=1&name=save1078", null);
            Assert.Equal(HttpStatusCode.OK, rOk.StatusCode);
            using var doc = JsonDocument.Parse(await rOk.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("CoLaunch").GetBoolean());
            Assert.Equal(0x1234u, doc.RootElement.GetProperty("JoinId").GetUInt32());
            Assert.Equal("ok", doc.RootElement.GetProperty("Reason").GetString());
            Assert.Equal((1, "save1078"), (gotPl, gotName));

            // Invalid save name (path traversal) -> 400 Bad Request
            using var rBad = await http.PostAsync($"http://localhost:{port}/co-launch?pl=1&name=../evil", null);
            Assert.Equal(HttpStatusCode.BadRequest, rBad.StatusCode);

            // Abort callback (/co-launch-abort)
            using var rAbort = await http.PostAsync($"http://localhost:{port}/co-launch-abort?id={0x1234u}&reason=host-load-failed", null);
            Assert.Equal(HttpStatusCode.OK, rAbort.StatusCode);
            Assert.Equal(0x1234u, abortedId);
            Assert.Equal("host-load-failed", abortedReason);
        }
        finally
        {
            ipc.Stop();
        }
    }
}
