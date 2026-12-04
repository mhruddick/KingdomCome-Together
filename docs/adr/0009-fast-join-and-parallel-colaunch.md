# 0009. Fast Join Handshake, Pre-Warmed Menu Agents & Parallel Co-Launch (M5)

- **Status**: Accepted

## Context

Launching a two-player session from the main menu previously took ~180 seconds wall-clock even on a LAN: ~60 s for the host to load an existing save, ~28–33 s of sequential post-load idle/startup delays (`ConnectGateRule.SettleS = 10 s`, cold DLL inject + `Tables.pak` parse + `WaitForGameAsync` 3 s poll on the host, 8–12 s `JoinerGateLoopAsync` subprocess polling, cold joiner startup, `_autoNextUtc` 2 s timer, and a redundant host ManualSave), and finally ~90 s for the joiner to load the transferred world while the host sat frozen.

Two root constraints caused this:
1. A joiner could not safely connect before the host because the relay (`ClientHandler.PickAuthority`) promoted the first ready client to damage/host authority.
2. When the host selected an existing `.whs` save from the `WO-159` main menu, that verified file already sat quiescent on disk before `wh_sys_LoadGame`, yet the host loaded it alone, wrote a brand-new save, and only then streamed it to the joiner.

## Decision

### Phase A — Explicit Role Handshake & Pre-Warmed Menu Agents
1. **Explicit client role in `LinkHelloUp` (`ProtocolWo213.cs`)**:
   - Reuse the existing unused `flags` byte (`payload[3]`) of `LinkHelloUp` (`0x80`, length 4 unchanged) with `LinkFlagRoleHost = 0x01` and `LinkFlagRoleJoiner = 0x02` (default `0` for legacy peers).
   - Add `--role host|joiner` to `ClientConfig` (passed explicitly by `Home.Wo127.StartAgent`).
   - Guard `ClientHandler.PickAuthority` and `ClientHandler.HasHostConnected` to exclude `ClientSession.DeclaredJoiner` (even over loopback or if a rogue `PositionFlagHostClaim` arrives), and ignore transient pre-`LinkHello` authority grants on declared joiners in `GameBridge.ApplyCombatRoleAsync`.
2. **Pre-warmed host & joiner at the armed `WO-159` main menu**:
   - Once the `WO-159` main menu is armed (`ConnectGateRule.CanPreWarmAtMenu`: `stage == GameStage.Menu && armedLogged`), the host injects `KCDMP.dll` and starts `KcdMpClient --hosting --role host`, and the joiner injects/connects `KcdMpClient --role joiner` as soon as *Join Game* is clicked.
   - Pre-warmed host agents hold `JoinStateSession` and `WO-216` role (`0`) while `_where is Menu or Loading`, identify the selected save on `Loading saved game`, and immediately re-arm Lua + announce `JoinStateSession` on `Gameplay started`.
   - Replace LAN `JoinerGateLoopAsync`'s 8 s subprocess spawn with a 1.5 s in-process TCP connection-test probe (6 s on Steam) for manual/fallback flows; trim `ConnectGateRule.SettleS` / `JoinSettleAfterLoadS` (`10 s → 3 s`), `WaitForGameAsync` (`3000 ms → 250 ms`), `Wo124LoopAsync` (`1000 ms → 250 ms`), and `_autoNextUtc` (`2–3 s → 250 ms`).

### Phase B — Parallel Co-Launch (`CoLaunchRules`, `GameBridge.CoLaunch.cs`)
1. **Append-only wire additions (protocol version unchanged)**:
   - `Protocol.JoinRequestFlagCoLaunchReady = 0x01`: joiner waiting at main menu advertises readiness via `JoinRequest(joinId=0, flags=0x01)` every 2 s (`CoLaunchRules.ReadyPeerFreshS = 10 s`).
   - `Protocol.JoinStateCoLaunchOffer = 11`: host signals an unsolicited pre-load `WorldOffer` for `joinId` (keeping `WorldOffer`'s 64-byte wire shape unchanged).
   - `Protocol.JoinStateHostLoaded = 12`: host signals `Gameplay started` during co-launch.
   - `Protocol.JoinAbortHostLoadFailed = 21` and `JoinBusyReasons` `"co-launch"` / `"host-load-failed"`.
2. **Simultaneous pre-load distribution & save safety (Hard Rule 3)**:
   - Loopback-only `POST /co-launch?pl=<0..4>&name=<save>` and `POST /co-launch-abort` on `VersionIpcServer`, invoked by `Home.Wo159.Wo159LoadAsync` **in parallel with** the 1.5 s `wh_ui_StopMovie` settle (skipped when `watchPrologue` is true).
   - Host reads its existing `.whs` strictly read-only (`WhsSave.ReadShared`), verifies `WhsSave.Verify` + `IsHenry`, pairs M3/M4/WO-134 stores via `Wo125HostIdentify`, streams `WorldOffer` + chunks, and returns `CoLaunch=true` on `WorldDone` so both machines issue `wh_sys_LoadGame` simultaneously.
   - Joiner still splices into and deletes a transient `mpworld<joinId>.whs`; host's real save slot is never modified.
3. **Synchronized load barrier & seamless fallback**:
   - **Host finishes first**: immediately pauses host (`KCD2MP_JoinTry` + `Wo151JoinHoldAsync`) on `Gameplay started` until `JoinerReadyDown` arrives (with `Wo204Rules.JoinLoadSilent` 60 s watchdog and disconnect cleanup).
   - **Joiner finishes first**: keeps `WO-136` hold active in `PostLoadAsync` until `JoinStateHostLoaded` arrives (180 s bound), then places beside host and sends `JoinerReady`.
   - **Switch & fallbacks**: ships ON by default (`ClientConfig.CoLaunchEnabled`, twin switch `KCDMP_TEST_COLAUNCH_OFF=1` / `--no-colaunch`). Any ineligibility (late joiner, mid-session reload, missing choice, switch off, transfer failure) returns `CoLaunch=false` and falls back to the normal `WO-123` / `WO-124` join flow; host load failure sends `JoinAbortHostLoadFailed` so the joiner cleans up safely.

## Upstream Conflict Guide

- **Wire / IPC seams**: `LinkHelloUp` `flags` byte (`0x01`/`0x02`), `JoinRequestUp` `flags` bit `0x01` with `joinId == 0`, `JoinStatus` states `11`/`12`, `JoinAbort` `21`, `JoinBusyReasons` `"co-launch"`/`"host-load-failed"`, `VersionIpcServer` `/co-launch` and `/co-launch-abort`.
- **Files**: `dotnet/KcdMp.Protocol/ProtocolWo213.cs`, `dotnet/KcdMp.Protocol/ProtocolWo123.cs`, `dotnet/KcdMp.Server/Features/ClientHandling/ClientHandler.cs`, `ClientSession.cs`, `dotnet/KcdMp.Client/CoLaunchRules.cs`, `ClientConfig.cs`, `VersionIpcServer.cs`, `GameBridge.cs`, `GameBridge.CoLaunch.cs`, `GameBridge.Wo123.cs`, `GameBridge.Wo124.cs`, `GameBridge.Wo125.cs`, `GameBridge.Wo127.cs`, `GameBridge.Wo213.cs`, `GameBridge.Wo216.cs`, `KCDMP_launcher/Models/ConnectGate.cs`, `AgentStatusBanner.cs`, `NetService.cs`, `KCDMP_launcher/Pages/Home.razor.cs`, `Home.Wo127.cs`, `Home.Wo154.cs`, `Home.Wo159.cs`.
- **Invariants to preserve**:
  - A `DeclaredJoiner` must never be chosen by `ClientHandler.PickAuthority` or counted by `HasHostConnected()`.
  - A pre-warmed host at `Menu` or `Loading` must never emit `JoinStateSession` until `Gameplay started`.
  - Host `.whs` files are strictly read-only during co-launch transfer; any co-launch failure must never block the host from loading or leave the host permanently paused.
