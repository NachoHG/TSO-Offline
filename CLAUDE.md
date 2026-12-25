# CLAUDE.md — TSO-Offline (`FreeSO`, branch `dev-offline`)

Technical context and architecture guide for auditing and continuing development on **TSO-Offline**. All paths and symbols reflect the actual repository state on `dev-offline`.

## 1. Project Overview & Strict Rules

- **Goal:** Adapt FreeSO's **Archive Mode** (local `EmbeddedServer` hosting `CityServer` + `LotServer` + `TaskServer` + SQLite `fsoarchive.db` on `127.0.0.1`) into a full single-player offline experience while keeping private multiplayer 100% intact and reversible.
- **Master toggle:** `ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline` (`ArchiveConfiguration.IsSoloOffline`), paired with granular toggles in `SoloOfflineConfig` (persisted in `{UserDir}/archiveConfig.json`).
  - Whenever `IsSoloOffline` is false OR a second real human joins a lot (`ClientCount > 1`), FreeSO reverts to its original multiplayer behavior (speed controls disabled, speed reset to `1x`, NPCs dismissed).
- **Strict boundaries:**
  1. Edit **ONLY** inside `C:\Proyectos\TSO-Offline\FreeSO` on branch `dev-offline` (`master` stays untouched at `2cf94cc76`).
  2. **NEVER** modify `Simitone` (read-only reference sharing `FSO.SimAntics`) or `Archivos-Juego` (read-only original TSO assets).
  3. **NEVER** modify binary `.iff` / `.otf` / BHAV files. All new mechanics are 100% C#.

## 2. Exact Windows Build Commands

Requires `.NET 9.0 SDK` only (no Visual Studio, Docker, or MySQL). Run from `C:\Proyectos\TSO-Offline\FreeSO`:

```powershell
dotnet build TSOClient/FSO.Windows/FSO.Windows.csproj -c Release --no-restore -m:1 --disable-build-servers
dotnet build TSOClient/FSO.Server.Core/FSO.Server.Core.csproj -c Release --no-restore -m:1 --disable-build-servers
```

### Testing & Headless Verification (`FSO.SoloOffline.Tests`)

**Mandatory rule:** Always pass `FSO.SoloOffline.Tests` (Level 1 + Level 2) and both `Release` builds above before closing any phase.

- **Strict isolation:** Every test works exclusively in memory or inside isolated `%TEMP%\fso_*` directories deleted on teardown. Tests must **never** write to real `fsoarchive.db`, `archiveConfig.json`, `solo_clock.json`, real `.fsov` files, or `Archivos-Juego`.
- **Commands** (run from `C:\Proyectos\TSO-Offline\FreeSO`):
```powershell
# Full suite (Level 1 Unit + Level 2 Headless real VM)
dotnet test TSOClient/FSO.SoloOffline.Tests/FSO.SoloOffline.Tests.csproj -c Release --no-restore -m:1 --disable-build-servers

# Level 1 only (fast unit & invariant tests, no TSO assets needed)
dotnet test TSOClient/FSO.SoloOffline.Tests/FSO.SoloOffline.Tests.csproj -c Release --no-restore -m:1 --disable-build-servers --filter "Level=Unit"

# Level 2 only (headless real VM simulation against read-only Archivos-Juego + %TEMP% copy of lot 503)
dotnet test TSOClient/FSO.SoloOffline.Tests/FSO.SoloOffline.Tests.csproj -c Release --no-restore -m:1 --disable-build-servers --filter "Level=Headless"
```
- **Headless tip:** `Content.Init(basePath, ContentMode.SERVER)` requires `basePath` to end with a trailing directory separator (`\` or `/`), otherwise `_ScanFiles` produces leading-separator paths and `FAR3Archive` fails to locate archives.

## 3. Key Files by Phase

### Phase 0 — Architecture & Design Docs
- `MAPA_ARQUITECTURA.md` (`15f140326`) — Full FreeSO vs Simitone architecture audit.
- `DISENO_FASE2_NPCS.md` (`569f5c559`) — Technical design for autonomous persistent NPC neighbors.
- `DISENO_FASE3_BALANCE_COOP.md` (`0edebd541`) — Technical design for unified clock, pacing balance, custom resident food interaction, and coop bots.

### Phase 1A–1D — `SoloOffline` Config, Speed Controls (`|| / 1x / 2x / 3x`), Auto-Pause, 3x Pacing
- `TSOClient/tso.common/ArchiveConfiguration.cs` — `ArchiveConfigFlags.SoloOffline` and `IsSoloOffline`.
- `TSOClient/tso.common/SoloOfflineConfig.cs` — Volatile feature toggles, JSON serialization, `Clone()`.
- `TSOClient/tso.simantics/Model/TSOPlatform/VMTSOLotState.cs` — `VMTSOLotStateFlags.SoloOffline`.
- `TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetSetSpeedCmd.cs` — Replicated speed command (`VMCommandType.SetSpeed = 52`, valid values `0 / 1 / 3 / 6` with `ULTRA_SPEED = 6`).
- `TSOClient/tso.simantics/NetPlay/Model/VMNetCommand.cs` — Command registry (`CmdMap` & `VMCommandType`).
- `TSOClient/tso.simantics/VM.cs`, `TSOClient/tso.simantics/NetPlay/VMNetDriver.cs`
- `TSOClient/tso.simantics/NetPlay/Drivers/VMServerDriver.cs`, `TSOClient/tso.simantics/NetPlay/Drivers/VMClientDriver.cs`
- `TSOClient/FSO.Server/Embedded/ArchiveConfigBuilder.cs`
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` — `UpdateSoloOfflineState()`, 60 Hz `RunSoloSubSlice` pacing, WinMM 1 ms timer, real-time save/keepalive intervals.
- `TSOClient/FSO.Server/Servers/Lot/LotServer.cs`, `TSOClient/FSO.Server/Framework/Aries/AbstractAriesServer.cs` — TCP `NoDelay`.
- `TSOClient/tso.client/GameController.cs`, `TSOClient/tso.client/UI/Screens/CoreGameScreen.cs`, `TSOClient/tso.client/UI/Panels/UIUCP.cs`, `TSOClient/tso.client/UI/Panels/UILotControl.cs`
- Sprites: `TSOClient/FSO.Content.TSO/Content/uigraphics/archive/archive_speed_pause.png`, `archive_speed_1x.png`, `archive_speed_2x.png`, `archive_speed_3x.png`.

### Phase 2B–2E — Autonomous NPC Neighbors, Real Lot Residents, Player Free Will, Solo Options UI
- `TSOClient/FSO.Server/Utils/SoloNpcSeeder.cs` — Seeds `__solo_npc_neighbors` system account and initial NPC pool in SQLite (`fsoarchive.db`).
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` — Virtual server-side lifecycle for generic NPC visitors and real lot owners/roommates (plus optional player free will timer & `ResidentOutfitSnapshot`).
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` — Two-tier autonomy evaluator (motive scoring + social/wander fallback), Group Meal priority for residents on shared lots, reactive social/dialog/EOD/stuck handling.
- `TSOClient/tso.simantics/Model/TSOPlatform/VMTSOAvatarState.cs` — `VMTSOAvatarFlags.SoloOfflineNpc = 32`.
- `TSOClient/tso.simantics/Primitives/VMGenericTSOCall.cs` — Incoming social handling support.
- `TSOClient/FSO.Server/ToolRunServer.cs` — Invokes `SoloNpcSeeder` during `CommonInit()`.
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs`, `TSOClient/tso.client/UI/Panels/UIOptions.cs`
- Sprite: `TSOClient/FSO.Content.TSO/Content/uigraphics/archive/archive_solo_options.png`.

### Phase 3A — Unified Offline Clock & Dynamic Friendship/Skill Pacing (`d4e97604e`)
- `TSOClient/tso.common/Utils/SoloOfflineClock.cs` — Thread-safe persistent clock stored per archive at `{ArchiveDataDirectory}/solo_clock.json`.
- `TSOClient/tso.common/SoloOfflineConfig.cs` — Added `EnableUnifiedOfflineClock`, `FriendshipGainMultiplier`, `SkillGainMultiplier`, `RemoveSoloSkillPenalty` + tuning constants.
- `TSOClient/tso.simantics/Primitives/VMRelationship.cs` — Applies `solo_offline` tuning multiplier strictly to positive STR/LTR avatar-to-avatar gains (`SetMode == 2`, `value > 0`, `RelVar <= 1`).
- `TSOClient/FSO.Server/Embedded/EmbeddedServer.cs`, `TSOClient/FSO.Server/ToolRunServer.cs` — Initializes and saves/resets `SoloOfflineClock`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` — `BuildEffectiveTuning()` in-memory overlay pushed via `VMNetTuningCmd`, `ResyncTime()` reading `SoloOfflineClock`, atomic save & speed reset on `AvatarLeave` when `ClientCount == 0`.
- `TSOClient/tso.client/UI/Panels/UIUCP.cs`, `TSOClient/tso.client/UI/Screens/CoreGameScreen.cs` — HUD clock, City Map lighting, and pre-sync lot clock read `SoloOfflineClock` when enabled.
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Live toggles and `1x / 2x / 3x` cycle buttons for friendship/skill pacing + `events.json` notice.

### Phase 3B — Ask Resident for Group Meal & Automatic Resident Lot Maintenance (`10e343b42`)
- `"Pedir comida (Group Meal)"`:
  - `TSOClient/tso.simantics/Entities/VMEntity.cs` — Added `Action CustomAction` on `VMPieMenuInteraction`.
  - `TSOClient/tso.client/UI/Panels/UIPieMenu.cs` — Propagated and invoked `CustomAction` before standard interaction dispatch.
  - `TSOClient/tso.simantics/VM.cs` — Added `VMEventType.SoloOfflineAskFood`.
  - `TSOClient/tso.simantics/NetPlay/Model/Commands/VMNetAskResidentFoodCmd.cs` — New command (`VMCommandType.AskResidentFood = 53`) validating `SoloOffline`, non-resident human caller, and `SoloOfflineNpc` target with `Roommate..Owner` permissions.
  - `TSOClient/tso.simantics/NetPlay/Model/VMNetCommand.cs` — Registered `AskResidentFood = 53`.
  - `TSOClient/tso.client/UI/Panels/UILotControl.cs` — Injects `"Pedir comida (Group Meal);1"` only on real resident NPCs (`SoloOfflineNpc`, `Roommate..Owner`) when visiting another Sim's lot.
  - `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` — Routes `VMEventType.SoloOfflineAskFood` via `LotThreadActions` to `LotNpcManager.HandleAskForFood(...)`.
  - `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` — Exposed `IsCookingOrFoodObject`, `NormalizeInteractionName`, `GetObjectSearchText`, `IsBedObject`, `IsShowerOrBathtub` as `internal static`.
  - `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` — `HandleAskForFood(...)` with 8 s sim cooldown, snapshot/restore of VM RNG/registers, `FindReadyFoodOnLot(...)` using real `food.iff`/`foodunleashed.iff`/`buffettable.iff` GUIDs (not blindly filtering `"bbq"`/`"bar"` substrings and skipping carried items), completion tracking (`UpdatePendingFoodAnnouncements(...)`) emitting `"¡La comida está lista! Sírvete cuando quieras."` via `VMNetChatCmd`, and 4 floating-bubble outcomes.
- Automatic Resident Lot Maintenance (`EnableResidentLotMaintenance`):
  - `TSOClient/tso.common/SoloOfflineConfig.cs` — Added `volatile bool EnableResidentLotMaintenance = true` (`enableResidentLotMaintenance`), copied in `Clone()`.
  - `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Added `"Mantenimiento automático de residentes"` checkbox row (`Y = 222` within `470x454` / `470x494`).
  - `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` — Periodic scan (first at ~10 s real at 1x, then every 4 TSO sim min and >= 4 s real time, paused during late night) using native TSO `phones.iff` (`0x86E0BBB5` / `0x6B264238`) interactions `"Hire Repairman"`, `"Hire Maid"`, and `"Hire Gardener"` with `npccontroller.iff` (`0x70F69082` attrs `0/2/4`, looked up **before** skipping `OUT_OF_WORLD`!), Repairman `10:00–16:59` same-day window check, two-pass resident selection (idle first, else interruptible casual leisure/skill), native service NPC GUID checks (`0xC61931DC` Maid, `0x565AA54B` Repairman, `0xD62B91B4` Gardener), resident & lot-owner budget guard (`>= 5000`), direct Repair/Clean/Water fallbacks, diagnostic `LOG.Info` summaries, and `CleanupServiceNpcsForShutdown(...)` before `SaveRing()`.

### Phase 3C-1 — Cooperative Bots (Activity Mirroring, Code Cracker & Pizza Maker)
- `TSOClient/tso.common/SoloOfflineConfig.cs` — Added `volatile bool EnableCoopBots = true` (`enableCoopBots`), included in `Clone()`.
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Added `"Bots cooperativos (habilidad y mesas)"` checkbox row (`Y = 252`, dimmed when `EnableNpcNeighbors` is off); shifted subsequent rows down by `+30px` and expanded dialog height to `470x488` / `470x532` (with `events.json` note).
- `TSOClient/tso.simantics/NetPlay/EODs/Handlers/VMEODPaperChasePlugin.cs` — Added read-only state accessors (`CurrentState`, `LobbyPlayers`, `GetSlotState`, `LastMatches`, `LastPreviousMatches`, `RoundId`, `GuessSequence`) without exposing `CurrentCombination` or reading `SoloOfflineConfig`.
- `TSOClient/tso.simantics/NetPlay/EODs/Handlers/VMEODPizzaMakerPlugin.cs` — Added read-only state accessors (`CurrentState`, `LobbyPlayers`, `GetPlayerState`, `RemainingTimerSeconds`, `ContributionRoundId`) plus defensive null guards in `PhoneCall`, `Bake`, `Break`, and `PlayerContributionUpdate`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/PaperChaseBotSolver.cs` — Pure Mastermind solver over `{1,2,3}^3` (27 combinations) using minimax partition scoring, human-pick coordination, and defensive reset on contradictory feedback.
- `TSOClient/FSO.Server/Servers/Lot/Domain/PizzaMakerBotSelector.cs` — Pure card selector matching `VMEODPizzaMakerPlugin.EnterState(Bake)` rules (`1..7`), prioritizing Large Bonus/base pizzas, human-hand compatibility, bot-trio self-sufficiency, and preserving Large/Bonus cards on forced burns.
- `TSOClient/FSO.Server/Servers/Lot/Domain/CoopBotCoordinator.cs` — Orchestrates Paper Chase (`0xca418206`, 2 bots) and Pizza Maker (`0xea47ae39`, 3 bots) over real `VMEODHost` clients & native `.iff` animations:
  - Both tables expose identical station interactions on every tile targeting a shared leader (`Paper Chase`: `Play Body` / `Play Mechanical` / `Play Logic`; `Pizza Maker`: `Make Pizza/Body Station` / `Cooking Station #1` / `Charisma Station` / `Cooking Station #2`), so the coordinator filters `"Learn To Use"`, deduplicates by slot keyword + `(Interaction, Param0)`, and never double-queues while a bot is walking (`ROUTE_RETRY_WAIT_TICKS = 900` prevents `pizzamaker.iff`'s `PARENT IDLE` loop from resetting `PhoneCall`).
  - Both plugins advance timers strictly in VM `Tick()` (`Ticks++` / `++TimerFrames >= 30`, no `System.Timers.Timer`), making them deterministic across Pause / `1x` / `2x` / `3x`; Pizza Maker also flushes unsubmitted bot cards when `RemainingTimerSeconds <= 15`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` & `LotNpcManager.cs`:
  - **Activity Mirroring:** Detects human active skill/money station (8 payout GUIDs + skill objects) and steers idle NPCs to free stations of the same GUID/category (never interrupting urgent needs, maintenance, or pending `AskForFood`).
  - **Own-Station Cleanup:** Tracks bot-owned payout stations and dispatches `Sell` (priority `100`, even if budget dipped below `5000`) or `Clear/Clean/Scrap` (priority `60`, budget `>= 5000`) while strictly forbidding touching human-owned or protected stations.
  - **Temporary Quota & Teardown:** Spawns extra `SoloOfflineNpc` bots from `__solo_npc_neighbors` when a table needs 2–3 partners beyond residential/quiet-hour limits, exempts active coop bots from EOD auto-disconnect / stuck watchdog / curfew, and cleanly disconnects & dismisses temporary bots on human exit, toggle off, or `DespawnAllForShutdown()`.
- `TSOClient/FSO.SoloOffline.Tests/CoopBotLogicTests.cs`, `SoloOfflineConfigTests.cs`, `HeadlessVmFixture.cs`, `HeadlessVmIntegrationTests.cs` — Added Level 1 unit tests for `EnableCoopBots`, `PaperChaseBotSolver`, `PizzaMakerBotSelector`, activity mirroring, and cleanup guards, plus Level 2 headless VM tests for Easel mirroring and full Paper Chase + Pizza Maker sessions with clean `%TEMP%` `.fsov` round-trip.

## 4. Critical Invariants & Solved Pitfalls (DO NOT BREAK)

1. **`VMTSOAvatarFlags.SoloOfflineNpc` (`32`) vs `ClientCount`:**
   - NPCs (and native TSO service NPCs with `PersistID == 0`) must **never** be added to `VMServerDriver.Clients` and must **never** increment `LotContainer.ClientCount`.
   - All NPC actions are injected via `Lot.ForwardCommand(...)` (`FromNet = false`).
   - When `ClientCount > 1`, `UpdateSoloOfflineState()` disables speed control, resets speed to `1x`, and `LotNpcManager` requests NPCs to leave.
2. **Client-Server Determinism (`DynamicTuning` + `VMNetTuningCmd`):**
   - `tso.simantics` must **never** read `SoloOfflineConfig` directly.
   - Friendship/skill multipliers are overlaid in memory inside `LotContainer.BuildEffectiveTuning()` (never modifying SQLite `fso_tuning`) and replicated deterministically on the exact same tick via `VMNetTuningCmd`:
     - `solo_offline` table `0`, key `0`: positive STR/LTR avatar-to-avatar gains in `VMRelationship.Execute`.
     - `skillobjects.iff` table `8` & `global.iff` table `29`: skill learning speed.
     - `skillobjects.iff` table `6` / `income_mul`: solo skill penalty removal (respects `events.json` to avoid double-applying).
3. **VM Snapshot/Restore Around Server-Side Autonomy (`NpcAutonomyBrain` / `LotNpcManager`):**
   - Any server-side call to `CheckAction` or `GetPieMenu` MUST save and restore `vm.Context.RandomSeed`, `avatar.Thread.TempRegisters`, `avatar.Thread.TempXL`, and `avatar.ObjectData[(int)VMStackObjectVariable.HideInteraction]` inside `try / finally`.
   - Always use a private `System.Random` instance, never `vm.Context.RandomSeed`.
4. **SQLite & Archive Data Protection:**
   - `fso_avatars_BEFORE_UPDATE` trigger in `fsoarchive.db` aborts any update with `budget < 0`. Keep NPCs and active lot residents/owners funded (`>= SoloNpcSeeder.MIN_NPC_BUDGET`, `5000`).
   - Original outfits of archived residents are snapshotted via `ResidentOutfitSnapshot` (`LotNpcManager`) and restored in `LotContainer.SaveAvatar()` so NPC outfit changes never overwrite archived `body*` columns.
   - Use `da.ArchiveUsers.Create(...)` (standard SQL), **not** `SqlUsers.Create(...)` (MySQL `INSERT ... SET`). Call `da.Avatars.UpdateAvatarLotSave(...)` immediately after `da.Avatars.Create(...)` because `Create()` writes zeroed `motive_data` and omits `skill_*`.
   - Distinguish own lot vs visited lot strictly by `avatar_id` (`PersistID`), **never** by `user_id` (Archive stores avatars under shared `user_id = 1`) and **never** by `Permissions == Visitor` (`moderation_level > 0` grants `Admin` everywhere).
5. **Clean `.fsov` Persistence & Special Modes:**
   - `LotContainer.Shutdown()` runs `NpcManager.DespawnAllForShutdown(Lot)` **before** `ReturnInvalidObjects()` and `SaveRing()`.
   - `CleanLot()` clears persistent avatars, non-pet `PersistID == 0` avatars, `AvatarsByPersist`, and orphaned helper objects (`0x000007C4`, `0x3929AADC`).
   - `LotNpcManager` never spawns during `IsSpectatorMode`, resets on `OnLotReloaded()`, and NPCs are excluded from `TickFreeRoam()`.
6. **`SoloOfflineClock` vs 20 s Residual Shutdown Window:**
   - Clock advances only while `ClientCount >= 1` and `SpeedMultiplier > 0`; it stays frozen on the City Map and while the app is closed.
   - On `AvatarLeave` reaching `ClientCount == 0`, `LotContainer` snapshots the clock, saves `solo_clock.json` atomically (`.tmp` + move), and resets `SpeedMultiplier = 1`.
   - `ResyncTime()` reads `SoloOfflineClock` instead of `DateTime.UtcNow`. Never alter global `Epoch.Now` / `DateTime.UtcNow` (used by `TaskServer`, `JobMatchmaker`, and `EventSystem`).
7. **3x Smoothness & Watchdogs:**
   - `VMClientDriver.TicksPerPacket` must be able to shrink back down when returning from `3x` to `1x`.
   - `LotContainer.Run()` uses 60 Hz sub-bursts (`RunSoloSubSlice`), WinMM 1 ms timer, server TCP `NoDelay`, and real-time timers (`ElapsedMilliseconds`) so Pause and `3x` never trigger watchdogs or inactivity kicks.

## 5. Recommended Areas for Full Audit

- **Concurrency & lock ordering:** Interactions across `LotThreadActions`, `LotNpcManager._pendingSpawns`, `_residentOutfitSnapshots`, `SoloOfflineClock._lock` / `_fileLock`, and background DB callbacks checking `Lot.Aborting`.
- **Long-session state/memory hygiene:** Bounding and purging cooldown/tracking dictionaries in `LotNpcManager` and `NpcAutonomyBrain` (`ClearForNpc`, `OnLotReloaded`, `DespawnAllForShutdown`).
- **Edge cases:**
  - Rapid exit and re-entry into the same lot within the 20 s shutdown window.
  - `TransitionToSpectatorMode()` / `TransitionFromSpectatorMode()` reloads and tuning re-application.
  - Live toggling of every option in `UISoloOfflineOptionsDialog` while inside a lot at `Pause` / `1x` / `3x`.
  - A second real human joining/leaving a lot mid-session.
  - Native service NPCs (`PersistID == 0`) lifecycle across `Shutdown()` / `CleanLot()` reload.
