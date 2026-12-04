# Proposal / Plan: Fast Join Handshake & Parallel Co-Launch

- **Status**: Implemented (Phase A & Phase B complete; see [ADR 0009](../docs/adr/0009-fast-join-and-parallel-colaunch.md))

## Problem & Measured Baseline

When both players start the game from the main menu together, the joiner's screen sits on *"Waiting for your host to be ready..."* for **~18–20 seconds after the host's loading screen has already cleared** (nearly 30 seconds after `Gameplay started`), and then both machines load the same save **strictly sequentially** (~3 minutes wall-clock from clicking Load to playing together).

Measured from a real LAN launch (host loads an existing save at `T0`, `Gameplay started` arrives at `T+60 s`):

| Phase | Elapsed (after host `Gameplay started`) | Duration | Bottleneck & Code Seam |
|---|---:|---:|---|
| 1. Host settle gate | `0.0 s → 10.0 s` | **10.0 s** | `ConnectGateRule.SettleS = 10` (`KCDMP_launcher/Models/ConnectGate.cs`): host launcher refuses to inject `KCDMP.dll` or start `KcdMpClient.exe` for 10 full seconds. Relay continues answering `host=0`. |
| 2. Host cold inject + agent startup | `10.0 s → 16.2 s` | **6.2 s** | Launcher injects `KCDMP.dll`, spawns `KcdMpClient.exe`, parses `Tables.pak`, initializes Discord, and polls `WaitForGameAsync` (`GameBridge.cs`, 3 s retry interval) before connecting to relay (`host=1`). |
| 3. Joiner polling interval | `16.2 s → 20.1 s` | **0–8.2 s** *(0–12.2 s on Steam)* | `JoinerGateLoopAsync` (`KCDMP_launcher/Pages/Home.Wo154.cs`) spawns a fresh `KcdMpClient.exe --test-connection` subprocess every **8 s** on LAN (12 s on Steam). Any host connect between probes sits idle until the next tick. |
| 4. Joiner cold inject + agent startup + auto-join timer | `20.1 s → 28.8 s` | **8.7 s** | Joiner launcher injects `KCDMP.dll`, cold-starts `KcdMpClient.exe`, runs `WaitForGameAsync`, connects to relay, waits for host session mode, and waits out `_autoNextUtc` (2 s in `GameBridge.Wo124.cs`) before sending `join-request`. |
| 5. Host save + transfer + menu movie stop | `28.8 s → 32.8 s` | **4.0 s** | Host pauses world and writes a fresh ManualSave (~1.6 s) of a save it just loaded seconds earlier, streams ~1.7 MB over LAN (**0.16 s**), splices joiner Henry (0.3 s), and waits `W154StopVideoSettleMs` (1.5 s) after `wh_ui_StopMovie`. |
| 6. Joiner sequential world load | `32.8 s → ~122 s` | **~90 s** | Joiner loads the transferred save while host stays frozen on the "partner is loading" pause screen. |

Total time from host clicking Load to both players moving together: **~180 seconds** (~60 s host load + ~30 s sequential handshake overhead + ~90 s joiner load), even though the actual save transfer takes **0.16 seconds**.

---

## Option 1 — Fast Handshake & Pre-Warmed Agents (Cuts the ~20 s Dead Gap to ~2–3 s)

Low-risk incremental improvement that preserves the existing join-save protocol while removing the idle polling and cold-start stalls.

### Design

1. **Explicit Joiner Role in Relay Handshake (Unblocks Pre-Connect)**:
   - Today, `ConnectGate.cs` prevents the joiner from connecting before the host because the relay (`ClientHandler.cs` / `TcpBroadcastService.BroadcastCombatRole`) can promote the first connected client to damage authority / host.
   - Add an opt-in `--role host|joiner` client capability (or explicit role byte in `LinkHello` / handshake, backward-compatible with older clients) so the relay **never** promotes a declared joiner to host authority even if it connects first.
   - The relay pushes a lightweight `HostReady` notification (or existing `CombatRole` / peer-connect event) to any waiting joiner the instant the host connects.

2. **Pre-Warm Both Agents at the Main Menu**:
   - **Joiner**: Once the joiner's game reaches `GameStage.Menu` (main menu armed, `WHGame.dll` initialized) and the user clicks *Join Game*, inject `KCDMP.dll` and launch `KcdMpClient.exe --role joiner` immediately instead of running the 8 s / 12 s `JoinerGateLoopAsync` subprocess loop. The joiner agent parses `Tables.pak` while waiting at the menu and connects to the relay in a `waiting-for-host` state.
   - **Host**: Launch `KcdMpClient.exe --role host` (and parse `Tables.pak`) as soon as the game reaches `GameStage.Menu` (or immediately when `wh_sys_LoadGame` is issued), staying in a `host-loading` state until the save loads. Keep `KCDMP.dll` injection at the main menu (already proven safe because the joiner injects at the main menu today) or overlap it with the start of load.

3. **Replace Fixed Delays with Readiness Signals**:
   - Reduce `ConnectGateRule.SettleS` from `10 s` to `2–3 s` (or replace it with a positive readiness check from the mod/agent that the player entity & `kcd.log` emitter are ticking, with a `3 s` cap).
   - Reduce `WaitForGameAsync` retry interval from `3000 ms` to `250 ms` while waiting for a freshly loaded world.
   - Reduce `_autoNextUtc` initial join delay in `GameBridge.Wo124.cs` from `2–3 s` to `250 ms` when the joiner explicitly clicked *Join Game* via `WO-159`.
   - Keep a fast fallback (1–2 s TCP probe without spawning a child process) if the user uses legacy manual Connect without `WO-159` menu takeover.

### Expected Gain (Option 1)
- Eliminates **~15–22 seconds** of dead wait between the host's world finishing and the joiner beginning to load.
- Keeps the existing mid-session join path, save safety, and `WhsSave` splicing 100% unchanged.

---

## Option 2 — Parallel Co-Launch (Cuts Total Startup Time Roughly in Half: ~3 min → ~90 s)

Builds directly on Option 1's pre-connected host & joiner agents so both machines load the same save **at the same time** instead of sequentially.

### Core Insight

When the host picks an existing save (e.g. `playline1/save1019.whs`) from the `WO-159` *Start Game* menu, **that exact `.whs` file already exists, verified and quiescent, on disk before the host even runs `wh_sys_LoadGame`**. Writing a brand-new `save1020.whs` 90 seconds later only captures a few seconds of the host standing still — and forces the joiner to wait for the host's entire 60–90 s load before she can even begin her own 90 s load.

### Design

1. **Co-Launch Eligibility Gate**:
   - Triggers **only** when:
     1. Host starts a world from the main menu (`WO-159` load of an existing save or staged start save), **and**
     2. At least one pre-connected joiner is already connected to the relay at the main menu in `waiting-for-host` state (with their first-join choice already known or auto-restoring an existing Henry snapshot for that `worldTag`).
   - Otherwise (joiner launches later, reconnects mid-session, or host reloads from in-game without a pre-staged co-launch), falls back seamlessly to the normal `WO-123` / `WO-124` mid-session join flow.

2. **Simultaneous Save Distribution & Load Sequence**:
   - **T+0.0 s**: Host selects `playlineN/<save>.whs` at the main menu.
   - **T+0.0 s**: Host agent reads and verifies the selected `.whs` file on disk (`WhsSave.Verify`), pairs its MD5 with the existing `WO-134` / `M4` / `M3` stores (exact same path as loading that save), and sends a `WorldOffer` (`co_launch = true`) to waiting joiners **immediately**.
   - **T+0.2 s**: Joiner receives the `.whs` over LAN (~0.16 s), verifies SHA-256 + `WhsSave.Verify`, splices her personal `.hblk` v2 snapshot (M1 stash, M3 horse/tack, M4 reputation, books/recipes), writes transient `playline0/mpworld<joinId>.whs`, rescans saves, and replies `WorldReadyToLoad`.
   - **T+0.6 s**: Host agent sends `wh_sys_LoadGame` to the host game **at the same time** joiner agent sends `wh_sys_LoadGame` to the joiner game (overlapping both games' 60–90 s loads in parallel!).
   - **T+60 s (faster machine finishes first)**:
     - If **host finishes first**: Host's `WO-123` join-hold immediately pauses the host's world on `Gameplay started` (showing *"Partner is loading..."*) so **zero** simulation ticks or NPC movements drift away from the shared save while waiting the remaining ~25–30 s for the joiner.
     - If **joiner finishes first**: Joiner's `WO-136` hold stays armed (world paused / shielded) until host reaches `Gameplay started` and releases the join barrier.
   - **T+90 s (both loaded)**: Both machines release pause simultaneously — **no extra ManualSave (`save1020.whs`), no 20 s handshake gap, and zero wasted sequential load time**.

3. **Failure & Edge-Case Handling**:
   - **Joiner has no Henry snapshot yet for this world (`fresh` vs `bring` prompt)**: Wait up to a short configurable window (or let her pick `Join Game` choice at the main menu *before* host picks the save, which `WO-159` already captures in `w159JoinChoice`!).
   - **Joiner disconnects or load fails during co-launch**: Host unpauses cleanly on disconnect/cancel or timeout (`WO-123` existing timeout), never stranding the host paused.
   - **Host save fails to load**: Host sends `JoinStatus(failed)` so joiner aborts/cleans up her transient `mpworld*.whs` and returns to menu cleanly.
   - **Save safety (Hard Rule 3)**: Host's original `.whs` is read-only during co-launch transfer; joiner still loads only a transient copy (`mpworld<joinId>.whs`) deleted immediately after load, and host's real save slot is never overwritten.

### Expected Gain (Option 2)
- Wall-clock time from clicking Load to playing together drops from **~180 seconds** to **~90 seconds** (`max(hostLoad, joinerLoad)` instead of `hostLoad + 30 s + joinerLoad`).
- Saves a redundant ManualSave slot on every session launch.

---

## Key Files & Seams Touched

| Layer | Files | Purpose |
|---|---|---|
| **Protocol** | `dotnet/KcdMp.Protocol/ProtocolWo127.cs`, `ProtocolWo123.cs`, `ProtocolWo213.cs` | Optional client role hint (`--role joiner` / `host`) in handshake; optional `co_launch` flag on `WorldOffer` / `JoinStatus`. |
| **Relay** | `dotnet/KcdMp.Server/Features/ClientHandling/ClientHandler.cs`, `ClientSession.cs`, `TcpBroadcastService.cs` | Never grant host/damage authority to a declared joiner; push host-arrival state to waiting joiners. |
| **Launcher** | `KCDMP_launcher/Models/ConnectGate.cs`, `Pages/Home.Wo154.cs`, `Pages/Home.Wo159.cs`, `Pages/Home.razor.cs` | Pre-warm agents at menu; replace 8 s subprocess poll; lower `SettleS`; hand chosen host save path to host agent for co-launch. |
| **Client Agent** | `dotnet/KcdMp.Client/GameBridge.cs`, `GameBridge.Wo123.cs`, `GameBridge.Wo124.cs`, `GameBridge.Wo136.cs` | Fast `WaitForGameAsync` cadence; waiting-for-host joiner state; parallel co-launch save offer & synchronized pause-until-both-loaded barrier. |

---

## Phased Implementation Checklist (When Ready)

### Phase A — Option 1 (Fast Handshake & Pre-Warmed Agents)
- [x] **Task A1**: Add explicit `--role host|joiner` handshake hint (`LinkHelloUp` flags byte `LinkFlagRoleHost` / `LinkFlagRoleJoiner`) and guard `ClientHandler` / `ClientSession` so a pre-connected joiner is never promoted to host authority; add relay unit tests.
- [x] **Task A2**: Replace `JoinerGateLoopAsync`'s 8 s subprocess loop on LAN with lightweight 1.5 s in-process TCP probing (6 s on Steam) and pre-connect the joiner agent (`--role joiner`) at the armed main menu as soon as Join Game is clicked.
- [x] **Task A3**: Pre-warm host `KCDMP.dll` + `KcdMpClient.exe --hosting --role host` at the armed main menu (holding `JoinStateSession` until `Gameplay started` while identifying the save on `Loading saved game`), shorten `WaitForGameAsync` retry cadence (`3000 ms -> 250 ms`), trim `ConnectGateRule.SettleS` / `JoinSettleAfterLoadS` (`10 s -> 3 s`) and `_autoNextUtc` (`2–3 s -> 250 ms`), and verify zero regressions on mid-session join & rejoin.

### Phase B — Option 2 (Parallel Co-Launch)
- [x] **Task B1**: Wire `WO-159` host save selection (`Home.Wo159.Wo159LoadAsync`) to call loopback `/co-launch` on the pre-warmed host agent during the 1.5 s video-stop settle before `wh_sys_LoadGame`, verifying and streaming the existing `.whs` directly to waiting joiners (`JoinRequestFlagCoLaunchReady` + `JoinStateCoLaunchOffer`).
- [x] **Task B2**: Add synchronized load-barrier handling (`GameBridge.CoLaunch.cs`): host immediately arms `WO-123` + `WO-151` pause on `Gameplay started` if co-launch joiner is still loading; joiner holds `WO-136` until `JoinStateHostLoaded` if joiner finishes before host; both release together when ready.
- [x] **Task B3**: Add eligibility, twin-switch (`KCDMP_TEST_COLAUNCH_OFF=1` / `--no-colaunch`), IPC, and real-relay wire/rollback tests (`M5CoLaunchTests.cs`, `Wo127RelayTests.cs`) and record [ADR 0009](../docs/adr/0009-fast-join-and-parallel-colaunch.md).
