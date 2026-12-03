# 0008. Upstream 0.65.6 Sync, Dormant WO-221 D Switches & Impatient Fork Branding

- **Status**: Accepted

## Context

Between our fork point (`dd2a6a2`, `0.65.0`) and `b0eb46b` (`0.65.6`), upstream `DeepFriedDepp/KingdomCome-Together` landed 35 commits across `WO-221`–`WO-225`: joiner combat/death crash fixes (`combat_actions`, `WO-224 D`), shop/dialogue reliability (`WO-221 B`), native NPC walking (`WO-221 C`), corpses & carts (`WO-221 E`), full co-op combat upgrades (`WO-222` hit flinching/fleeing, `WO-223` stealth/perception & camp aggro split, `WO-224 A/B` clinches & combo chains), contributor PR #11 NPC fixes (`WO-225 Phase 1`), and real sitting/sleeping furniture orders (`WO-225 Phase 2`, `carry_out.cpp`).

Upstream also shipped three features that conflict with or do not apply directly to our fork:
1. `WO-221 D` (`mp_own_horse` / `mp_saddlebags`) — a simpler sidecar horse system that collides with our Milestone 3 `.hblk` v2 horse/tack splice and bracketed horse names (ADR 0003).
2. `WO-224 C` (`OfficialBuild`) — offline ECDSA signing marking non-maintainer builds as unofficial.
3. `PR11 Duel` (`mp_w225_duel`) — already shipped `off` by default upstream due to unkillable-knockdown issues.

## Decision

1. **Preserve real Git merge ancestry (`git merge DeepFriedDepp/main`)**:
   - Keep upstream's `WO-221 D` and `PR11 Duel` files in-tree instead of deleting them, avoiding `modify/delete` conflicts in future upstream `0.65.7+` merges.
   - Default `own_horse` and `saddlebags` to `off` across C# (`W221Switch.DefaultOff`), C++ (`wo221::kBitsDefault`), and Lua (`W221.DEFAULT_OFF`) so Milestone 3 remains the active horse path while `mp_own_horse on` remains opt-in.
   - Bump `VERSION` to `0.65.6.1` (4-part numeric dotted per `tools/Build-Installer.ps1`).
2. **Reconcile native horse gating (`wo200_rules.h` / `wo200.cpp`)**:
   - Keep both `Method::PlayerHorse` (`ReplacePlayerHorse`, `SetPlayerHorse`, `ClearPlayerHorse`) and `Method::KillSoul` (`Kill`).
   - Run upstream's `horse_pass_through` fast-path in `wo200.cpp` **only** when `wo221::on(wo221::kBitOwnHorse)` is `true`; when `false` (our M3 default), fall through to `decide(...)` where `alwaysPlayer` refuses partner `PlayerHorse` and `horseDisposeParent` `KillSoul`/`Damage` calls as `TalkerOnlyHost`/`TalkerOnlyJoiner`.
3. **Extend ADR 0005 pre-load disarm to WO-221..225**:
   - Clear `g_ordered`, `g_resumeQ`, and `g_resetQ` inside `wo216.cpp::b_stop` so save-load storm disarms cannot leave stale `WO-225` seat-order wakeups queued.
   - Push `Wo221`–`Wo225` role=0 alongside `Wo216`–`Wo218` inside `GameBridge.Wo136PrepareBeforeLoadAsync` and `Wo136OnLoadSeen`, and call `combatactions::end_all` in `npcdrive::drop_all_for_load`.
4. **Respectful "Impatient Fork" notice (GPLv3 §7(b) + upstream Rule 6)**:
   - Keep `OfficialBuild.PublicKeyPem` and cryptographic verification untouched so fork builds never report `"Official build"`.
   - Identify this fork clearly in the unofficial banner (`"Unofficial build — Impatient Fork (not made by Kingdom Come: Together)"`), launcher About dialog, and `README.md`.

## Upstream Conflict Guide

- **Files**: `VERSION`, `dotnet/KcdMp.Protocol/ProtocolWo221.cs`, `dotnet/KcdMp.Protocol/OfficialBuild.cs`, `dotnet/KcdMp.Client/GameBridge.Wo125.cs`, `dotnet/KcdMp.Client/GameBridge.Wo136.cs`, `dotnet/KcdMp.Client/GameBridge.Wo137.cs`, `dotnet/KcdMp.Client/GameBridge.Wo221.cs`, `dotnet/KcdMp.LogPack/Briefing.cs`, `KCDMP_launcher/Components/Modals/AboutModal.razor`, `native/KCDMP/wo200_rules.h`, `native/KCDMP/wo200.cpp`, `native/KCDMP/wo216.cpp`, `native/KCDMP/wo221.h`, `native/KCDMP/npc_drive.cpp`, `kdcmp/Data/Scripts/Startup/kdcmp.lua`, `README.md`.
- **Invariants to preserve**:
  - Merge PRs syncing upstream into `main` with a **merge commit** (never squash-merge) to keep the Git merge-base advancing.
  - `wo200.cpp` must never early-return `false` on `PlayerHorse`/`KillSoul` when `wo221::kBitOwnHorse` is `off`.
  - `mp_own_horse` and `mp_saddlebags` default to `off`; M3 horse ownership stays active.
  - `OfficialBuild.Check` must remain unmodified and never report an unsigned fork build as official.
