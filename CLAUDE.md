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
- `DISENO_FASE4_VIDA_SOCIAL.md` (`86f3c7c5c`) — Technical design for 28-neighbor catalog, adaptive density, non-intrusive social support, and AI fluidity.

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

### Phase 3C-2 — Cooperative Bots (2-Person Maze, Band / Jam Session & Nightclub `JobLot`)
- `TSOClient/tso.simantics/NetPlay/EODs/Handlers/VMEODTwoPersonJobObjectMazePlugin.cs` — Fixed upstream `Reset()` bug (called `Reset()` in constructor and before `Ready` if `!MazeGenerated`), guarded duplicate slot connections in `OnConnection`, null-guarded `Controller?.SendOBJEvent`, and added read-only accessors (`CurrentState`, `LogicClient`, `CharismaClient`, `IsMazeGenerated`, `IsMazeSolved`, `CurrentRoundTimeRemaining`, `RoundId`, `CurrentCharismaRow/Col`, `CurrentExitRow/Col`, `GetRemainingDirectionsToExit()`).
- `TSOClient/tso.simantics/NetPlay/EODs/Handlers/VMEODBandPlugin.cs` — Defensively stopped real-time `SequenceTimer` on disconnect when `!Lobby.IsFull()` and in `GotoState(Lobby)`, and added read-only accessors (`CurrentState`, `CurrentNoteState`, `LobbyPlayers`, `GetSlotState`, `CurrentNoteIndex`, `CurrentSongLen`, `CurrentExpectedNote`, `RemainingUITimer`, `SequenceGeneration`).
- Pure unit-testable AI helpers (`TSOClient/FSO.Server/Servers/Lot/Domain/`):
  - `MazeBotHelper.cs` — Spanish run-length guide generator (`BuildGuideMessage`), optional chat direction command parser (`n/s/e/w`, `norte/sur/este/oeste`, `north/south/east/west`), and Charisma step chooser.
  - `BandBotHelper.cs` — Instrument slot mapping (`1..8 -> 0..3`, rejects `Buzz = 0`), note filter, human-first vote mirroring (`RockOn`/`SellOut`), and `ShouldLockSpeedToNormal(...)`.
  - `NightclubBotHelper.cs` — Complementary `DJ (4) ↔ Dancer (5)` pairing, base-4 DJ pattern convergence + freshness variation (`press_button`), and Dancer priority selector (`pattern + 2` offset matching `UINCDanceFloorEOD` / `VMEODDancePlatformPlugin`).
- `TSOClient/FSO.Server/Servers/Lot/Domain/CoopBotCoordinator.cs` — Extended to support Maze (`0x4A245A22`, 1 bot), Band (`0x8ADFC7A2`, 3 bots), and Nightclub (`0x6C5C7555` DJ ↔ `0xEC55D705` Dancer, 1 partner bot on matching `GroupID`):
  - **Key real-`.iff` fixes verified by headless tests:**
    - Maze (`0x6A245660`) has `LotCategories = 0xD0` (`services | skills | welcome`, not `money`); its menu uses submenu prefixes (`"Learn to Use/Maze"`, `"Learn to Use/Logic"`, `"Learn to Use/Charisma"`), so `TryEvaluateTableCandidate` checks `rawLower` (pre-slash name) rather than only normalized text.
    - Also collects interactive objects from every connected `client.Invoker` (not only `server.Object`) and rejects Maxis non-debug `"*"` test entries (e.g. `"**Single Player Test"` on Band).
    - Band (`0xBA378B65`) uses real Maxis TTAB names: slot `0` (Trumpet) = `"Play Charisma"`, slot `1` (Drums) = `"Play Body"`, slot `2` (Guitar) = `"Play Creativity 2"`, slot `3` (Keyboard) = `"Play Creativity 1"`.
  - Exposes `RequiresNormalSpeedLock` (`true` strictly while Band session is active) and `OnHumanChat(...)` for optional Maze direction steering.
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` — Temporarily sets `AllowSpeedControl = false` and forces `SpeedMultiplier = 1` while `NpcManager.RequiresNormalSpeedLock` is `true` (keeping speed buttons visible in `UIUCP` and restoring speed control immediately upon leaving Band), and routes `VMChatEventType.Message` to `NpcManager.OnHumanChat(...)`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` — Safely enables `LotNpcManager` on Nightclub `JobLot`s **only** (`{job:2:` / `VMEODNightclubControllerPlugin`) when `EnableCoopBots` is on: skips visitors/residents/maintenance/mirroring, proactively spawns 1 temporary `SoloOfflineNpc` partner with complementary `OnlineJobID` + matching `OnlineJobGrade` (`StatusFlags = 1` in `OnlineJobInfo`), uses `shardId >= 1` fallback, keeps the partner across rounds, and skips `_saveAvatars` on `_isJobLot` shutdown. `LotContainer.SaveAvatars` also skips `SoloOfflineNpc` avatars on `JobLot`s (autosave and leave saves), so SQLite job stats are never polluted.
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Updated `EnableCoopBots` tooltip to mention Maze 2P, Band, and Nightclub (layout/size unchanged).
- `TSOClient/FSO.SoloOffline.Tests/CoopBotLogicTests.cs` & `HeadlessVmIntegrationTests.cs` — Total **144/144 passing** (`136` Unit + `8` Headless, including real `Maze`, `Band`, and `nightclub00_01.xml` Nightclub `JobLot` VM tests).

### Phase 3C-2-bis — Patch & Final Closure (Maze Crash & Chat, Band Stability, Nightclub Clock/Controller, Smarter PlayerFreeWill)
- `TSOClient/tso.client/UI/Panels/EODs/UITwoPersonJobObjectMazeEOD.cs` — Moved initial `ShowWaitingMessageHandler` after `EODController.ShowEODMode(...)` so `Parent` is attached; replaced `Parent.Invalidate()` with `Parent?.Invalidate()` in `ShowWaitingMessageHandler` and `UpdateTimerHandler`; added null/bounds guards in `UpdateCellHandler`, `UpdateTimerHandler`, `ShowResultAlertHandler`, `MarkCellHandler`, and `DrawSolutionHandler`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/MazeBotHelper.cs` & `CoopBotCoordinator.cs` — Queued manual Maze chat directions (cap 6, immediate dispatch, `10`-tick spacing), added `180`-tick (6 s) pause on auto-BFS after each manual command (`ShouldAutoStep`), and emitted Spanish feedback bubbles including remaining steps (`"Voy al Norte (quedan 9 pasos)."` / `"¡Pared al Oeste!"`).
- `TSOClient/FSO.Server/Servers/Lot/Domain/CoopBotCoordinator.cs` — Eliminated Band bot enter/exit churn by tracking per-bot movement progress (`ROUTE_STALL_NO_MOVE_TICKS = 450` stationary, `ROUTE_MAX_ABSOLUTE_TICKS = 2400` ceiling, never cancelling an actively walking bot), hard-excluding already-claimed `(Interaction, Param0)` slots (`ShouldSkipSlotCandidate`) on shared-leader tables, preferring canonical `leader` objects, and cancelling `bot.Thread.ActiveAction` alongside `Queue` in `EndSession` (`CollectTableActionUids`).
- `TSOClient/tso.common/Utils/SoloOfflineClock.cs` & `TSOClient/FSO.Server/Servers/Lot/Domain/LotContainer.cs` — Added `ComputeAlignedUtcStartTicks(...)` so `ResyncTime()` aligns `VMClock.UTCNow` / `VMVariableScope.TSOStandardTime` with `SoloOfflineClock`, and ensured `0x3161BB5B` (`Job Controller`) is added to `needToCreate` in `ReturnInvalidObjects()` when `IsSoloOffline && !JobLot`.
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` & `LotNpcManager.cs` — Upgraded `EnablePlayerFreeWill` with `GetPlayerSurvivalPriorityMultiplier(...)` (`24x`/`18x` on critical `< -50` needs, `10x`/`8x` on low `< -25` needs, suppressing leisure/skill objects to `0.06x`/`0.20x`) and `ShouldCancelPlayerFreeWillAction(...)` interrupting ONLY auto-latched `_activeFreeWillActionUid` actions (never manual player orders):
  - **Bed / Sleep:** wakes at `Energy >= 95` (`energy_full`) or severe `Bladder < -60` / `Hunger < -60` once `Energy >= 35` (`sleep_vital_emergency`).
  - **Hot Tub / Sofas / Seating:** never shielded as critical hygiene (`IsHotTubObject` excluded from `DoesTargetHelpMotive(..., Hygiene)` and `addressingUrgentNeed`); exits on `Hunger`/`Bladder`/`Energy < -30` (`urgent_vital_need`), `Fun >= 85 && Comfort >= 85` after `300` ticks (`relax_motives_full`), or after `900` ticks if `Hygiene >= 80` / `Comfort >= 85` / `Fun >= 85` (`relax_overstayed`).
  - **General leisure/skill:** exits on urgent vital need (`< -30`), `Fun >= 85` after `300` ticks, or overstayed leisure/skill after `900` ticks with any vital need `< -10`.
- `TSOClient/FSO.SoloOffline.Tests/` — Total **159/159 passing** (`148` Unit + `11` Headless).

### SoloOffline Audit Fixes
- `LotHost.cs` — `_DigestBackground` ends with `DrainBackgroundTasks()`, so saves queued just before a clean `Shutdown()` always run. It stops at `BgKilled`, and `AvatarJoin` is skipped once the lot is closing because it would wait on `LotActive` forever.
- `LotContainer.cs` — Every call into `LotNpcManager` from the lot thread goes through `TryRunNpcManager(...)` / `TickNpcManager(...)`; `5` failures in a row disable NPCs until the lot closes instead of closing it unsaved.
- `LotNpcManager.cs` — `OnHumanCountChanged(lot, count, joinedHumanId)` forgets departed NPCs and the Sim the player enters with. Player free will adopts an action as automatic only if callee, `InteractionNumber` and `Param0` all match the order it sent.
- `CoopBotCoordinator.cs` — Route attempts survive a stall (`_stalledRoutes`). After `3` failed attempts a table bot is replaced (max `3` replacements per session, then `900`-tick waits); the Nightclub partner is never replaced, it only waits. Sims are never table stations (in Pizza Maker `client.Invoker` is the Sim itself).
- `NpcAutonomyBrain.cs` — `IsPaidExtraInteraction(...)` keeps player free will away from priced interactions (`$`), except cooking at home (fridge meals and grill), which also show a price.
- `FSO.SoloOffline.Tests/` — Added `LotHostShutdownTests.cs` and `AuditRegressionTests.cs`; `HeadlessVmFixture` now sets `VMTSOLotStateFlags.Archived` as production does (otherwise the object limit disables ~530 objects of lot 503). Total **186/186 passing** (`168` Unit + `18` Headless).

### Phase 4A — 28-Neighbor Catalog, Adaptive Density, Staggered Population & Natural Activity Duration (`46342a686`)
- `TSOClient/tso.common/SoloOfflineConfig.cs` — Added `NpcDensity` enum (`Normal = 0`, `Animado = 1`, `Lleno = 2`), `ClampNpcDensity(...)`, volatile `NpcDensity` property (default `Animado`, serialized as `"npcDensity"` and copied in `Clone()`), and raised default `NpcCatalogSize` from `8` to `28` (keeping `MaxNpcsOnResidentialLot = 2` / `MaxNpcsOnCommunityLot = 4` as backward-compatible manual caps).
- `TSOClient/FSO.Server/Utils/SoloNpcSeeder.cs` — Expanded `BasePresets` from 8 to 28 neighbors (8 originals untouched; 20 new neighbors with fixed verified head/body IDs, including 4 musicians with `Creativity >= 800`: `Lucia Herrera`, `Renata Fuentes`, `Kofi Mensah`, `Leo Marquez`), added verified rotating sleepwear/swimwear pools (`FemaleSleepwearPool`, `MaleSleepwearPool`, `FemaleSwimwearPool`, `MaleSwimwearPool`), `ResolveCatalogTarget(...)` (`0` stays disabled, otherwise `Clamp(Max(28, cfg), 28, 40)` so legacy saved `8` migrates automatically), idempotent name-based migration, and `RepairIncompleteAvatars(...)` for interrupted seeds (never updating healthy existing neighbors).
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcPopulationPolicy.cs` — New pure population policy helper accepting arbitrary `humanCount` (`targetOccupancy - humanCount`, clamped `0..14`) for Phase 6 readiness: category/density table (`Normal / Animado / Lleno`), community late-night halving (02:00–05:59, rounded up), usable-object capacity floor, manual legacy cap overrides, resident slot reservation (`>= 1` visitor slot in `Animado`/`Lleno`), staggered spawn intervals (`150–300` first half / `450–900` second half), `±40%` visit duration jitter, and friendship/recency-weighted visitor selection.
- `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs` — Integrated `NpcPopulationPolicy` (with live density change reaction, gradual excess visitor trimming without ever evicting real residents or active coop bots, community wave offset `±1` every 45–90 sim min, staggered departures at most 1 every 600 ticks, 1 s real-time DB spacing, max 1 spawn per tick, and `_residentPoolExhausted` set when reaching resident slot cap). Kept all audit `try/catch` guards, Nightclub `JobLot` isolation, coop bot temporary quotas, `AskForFood`, maintenance, and `DespawnAllForShutdown()` intact.
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` — Added natural activity duration (`Leisure`: `1200–3000` ticks, `Skill`: `2700–5400` ticks) via `internal` `HandleReactiveState(...)` overload (keeping original `public` signature intact). Gracefully ends long leisure/skill actions without blacklisting the object; exempts active coop bots, human-station mirroring, sleeping, vital needs, maintenance, and `AskForFood`. Real stuck watchdog (`5400` ticks & `>= 45 s` real) remains untouched.
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Compacted vertical layout (`CHECKBOX_STEP_Y = 28`, `CYCLE_STEP_Y = 34`, constant-driven height ready for Phase 4B) and added `"Densidad de vecinos NPC"` cycle button (`Normal / Animado / Lleno`, `96 px` wide, dimmed when `EnableNpcNeighbors` is off).
- `TSOClient/FSO.SoloOffline.Tests/` — Added `NpcPopulationPolicyTests.cs`, expanded `SoloOfflineConfigTests.cs` & `SoloNpcSeederTests.cs` (8→28 migration preserving originals/relationships, half-created repair, 4 musicians, unique fixed outfits), and added 2 Headless tests (`Headless_Catalog28Outfits_AllExistAcrossAllThreeSkinTones`, `Headless_HighDensityLleno_StaggeredSpawn_NaturalRotation_GradualDrop_AndCleanShutdown`). Total **244/244 passing** (`224` Unit + `20` Headless).

### Phase 4B — Non-Intrusive Social Support, Anti-Congestion, AI Variety & Sleep/Reading Fixes
- `TSOClient/tso.common/SoloOfflineConfig.cs` — Added volatile `EnableSocialSupport` (default `true`, JSON `"enableSocialSupport"`, copied in `Clone()`).
- `TSOClient/tso.client/UI/Panels/UISoloOfflineOptionsDialog.cs` — Added `"Apoyo social (aplausos y serenatas)"` checkbox right below `"Iniciativa social de NPCs"` (independent of `NpcAllowSocialInit`, dimmed only when `EnableNpcNeighbors` is off; height auto-calculated from layout constants).
- `TSOClient/FSO.Server/Servers/Lot/Domain/SocialSupportPlanner.cs` — New non-intrusive social support planner keyed strictly by numeric TTA index (`48` Serenade, `123` Applaud, `125` Laugh, `178` solo Talk To; explicitly rejects interrupting 2-Sim socials like `49` Cheer Up, `50` Compliment, `60` Handshake, `61` Hug, `155` Talk To, `156` Whisper):
  - **Continuous greening session:** Triggers at `Social <= 10` (urgent `<= -40`) and keeps the **same NPC** chaining rounds after a short `45–90`-tick pause until `Social >= 90` (safety cap: `8` rounds / `4500` ticks). `IsActionMatchingSession` matches `Callee`, `IconOwner`, `CurrentActionUid`, and round interaction names so 1-Sim socials that reassign `Callee` mid-animation (e.g. `Serenade`) stay tracked accurately.
  - Long cooldowns (`1800 / 900` sim ticks + `20 s` real + `3600` ticks per NPC) are applied **only when the session ends or aborts** (max 1 concurrent session per human).
  - Clean abort if privacy/exclusion triggers (`CanReceiveSocialSupport == false`), player drifts `> 14` tiles (`SESSION_MAX_DISTANCE_SQ`), `EnableSocialSupport` / `EnableNpcNeighbors` turns off, coop session starts, or the NPC drops to critical need (`< -50`) or is reclaimed for maintenance / `AskForFood` / coop bots.
  - Emitter ranking: resident friend > visitor friend > resident > visitor (`STR >= 0`, `dist <= 12`).
  - `Serenade` gated to musicians (`Creativity >= 800 && STR >= 40`, max 1 per NPC and visit).
  - `1200`-tick watchdog cancels stuck social support rounds and ends the session.
- `TSOClient/FSO.Server/Servers/Lot/Domain/NpcAutonomyBrain.cs` & `TSOClient/FSO.Server/Servers/Lot/Domain/LotNpcManager.cs`:
  - **Bookcase reading & study fixes:** `IsLeisureReadingInteraction` classifies `"Read a Book"` as `Leisure` before station/`SkillFlags` checks and never exempts `Leisure` from natural rotation; `"study"` is checked before `"cook"` so `"Study Cooking"` is classified as `Skill` instead of `None`; `UpdateHumanTracking` ignores leisure reading/passive decor/cleanup so it no longer triggers Activity Mirroring on bookshelves.
  - **`PlayerFreeWill` bed wakeup fixes (preserving invariant `#5`):** Fixed `VMMotive.SleepState` sign checks (`!= 0` / `== 0`, verified in `VMAvatarMotiveDecay.cs:111` & `VMTS1MotiveDecay.cs:51` where asleep is negative `-40`) across all 10 call sites; Pass 1 only adds an object to `processed` when it yields active actions so beds rejecting `auto=true` still evaluate in Pass 2; `UpdateHumanIdleState` and `TryInterruptStalePlayerFreeWillAction` separate user-dispatched orders from BHAV `ParentIdle`/`FSOSkipPermissions` continuations on the same multitile object and ignore `ParentExit`, dropping automatic ownership immediately on any competing manual order; auto-wakeup threshold adjusted to `Energy >= 90`.
  - **Anti-congestion & AI fluidity:** Strict single-use reservations on toilets/showers/fridges; sole toilet/fridge yield to human when NPC is not urgent; proximity crowd penalty (`<= 3` tiles); doorway dispatch throttle (`<= 2` per 30 ticks per room); group activity memory (last 8) + concurrent `read_book` damping; top-4 activity diversification; rotating furniture scan cursor; 6 skill-derived `NpcPersonalityTrait` values (`Sociable / Curious / Relaxed / Artistic / Handy / Active`); GUID caches for search text and station categories; zone/multi-story wandering (human anchor 1/4 of the time); adaptive brain eval interval (`300 / 150 / 100 ms`); staggered `NextReactiveSimTick`.
  - Exclusions via `CanReceiveSocialSupport(human, isJobLot)`: blocks Nightclub `JobLot`, sleeping (`SleepState != 0`), beds/showers/tubs/toilets, EODs, dialogs, routing, leaving lot, and pending/active socials.
- `TSOClient/FSO.SoloOffline.Tests/` — Added `SocialSupportAndFluidityTests.cs` (including continuous greening, max-rounds cap, and critical-need/reclaim abort tests), expanded `SoloOfflineConfigTests.cs`, and added 3 Headless tests (`Headless_SocialSupport_ApplaudAndSerenade_RaiseSocialWithoutCancellingEasel_AndRespectExclusions` verifying full greening to `Social >= 90`, `Headless_BookcaseRotation_AndSingleToiletAntiCongestion`, `Headless_PlayerFreeWill_BedSleep_WakesAtFullEnergy_AndProtectsManualSleep`). Total **277/277 passing** (`254` Unit + `23` Headless).

### Phase 5A — `JobLot` Fixes, Adaptive `JobLot` Base & Robot Factory Bots (design: `DISENO_FASE5_TRABAJOS_NATIVOS.md`, `537d2cddc`)
- **Bug 1 (transient lots):** in production every `JobLot` is also a `TransientLot` (`ShardId = 0`, id with bit `0x40000000`, no DB row), and `CanOperateOnLot` rejected transient lots first, so the Nightclub partner never appeared. `JobLotPolicy.IsLotTypeAllowed(...)` now decides from the lot kind; transient non-job lots stay blocked. For the same reason `LotContainer.Shutdown()` runs `DespawnAllForShutdown` before its `!TransientLot` block.
- **Bug 2 (demotion):** bots joined with `Experience = 0` and no friends, so the first payroll demoted them on grade 1+ lots. `JobLotPolicy.ApplyShiftProfile(...)` gives them in memory what the grade requires (level, `10·g² + 10` XP, skill `100·g + 60`, motives, and the **exact** number of friends so they are not promoted either). Never saved: `SaveAvatars` skips `SoloOfflineNpc` on `JobLot`s.
- `TSOClient/FSO.Server/Servers/Lot/Domain/` (all under `SoloOffline && EnableCoopBots`):
  - `JobLotPolicy.cs` — Pure rules: lot kind and grade from `{job:type:grade}`, staffing as `target - humanCount` for any number of humans (factory `3`, or `4` from grade 8; one partner per unpaired DJ/dancer), and the shift profile. The restaurant is recognised but has no bots until Phase 5B (`HasBotSupport`). `AreJobBotsAllowed(...)` is the only place that limits job bots to one human (Phase 6).
  - `RobotFactoryBotPlanner.cs` — Pure planner over a snapshot: joint assignment of idle bots to repair, activate, get tool or diagnose, one bot per target, stuck robots first (weighted by waiting time), and an 8 s priority for the player on new faults.
  - `JobLotBotCoordinator.cs` — Runs the factory shift: clock in during the intermission, dispatch and cancel orders, step off the belt, and remind the player to clock in. It only reads object attributes and sends normal commands (no `CheckAction`, `RandomSeed` or `TempRegisters`), and never locks the speed.
  - `NightclubStaffRoute.cs` — Clubs have a crowd-only front door that traps workers: they clock in at the staff door (`oj-doors.iff`) during the intermission. `nightclub01_00` and `03_00` need teleporters paired by `GroupID`; in `01_00` the platforms are fenced off inside one room, so walks outside the staff room are limited to 8 tiles.
  - `CoopBotCoordinator.SendNightclubPartnerAhead(...)` — Moves the partner while the player is still on the way, because a stand-in NPC takes any station that is empty when the round starts. It waits for the player to come out first and never stands next to a teleporter (it blocked the player).
  - `LotNpcManager.cs` — `TickJobLot` dispatches by kind; bots killed on the belt are replaced at the next intermission (max `2`), and all leave when the shift ends.
- **Known limit:** if the player changes club zone during an intermission in `01_00`/`03_00`, the partner sometimes arrives after the round has started and joins at the next one.
- `FSO.SoloOffline.Tests/` — `JobLotTestSession.cs` sets up `JobLot`s as the server does: transient, shard 0, real `_00` blueprints copied to `%TEMP%`, and the load tree (entry point `2`) of every object, which is what pairs the teleporters. **Use it for every new `JobLot` test**; the old fixtures passed `isTransientLot: false` and hid bug 1. Added `JobLotPolicyTests.cs`, `RobotFactoryBotPlannerTests.cs` and full-shift Headless tests (4 real clubs, factory grades 0/5/10 over two rounds, late arrival, option off, second player, lot shutdown). Total **324/324 passing** (`293` Unit + `31` Headless).

### Phase 5A-bis — Getting to Work Without Reloading the Lot (Carpool & `Call Cab For Work`)
- **Native rules (`jobcontroller.iff`, read-only):** it only uses `CityTime` (`VMClock.Hours/Minutes`, the HUD clock), never `TSOStandardTime`. The carpool comes in the hour before the shift from a random minute (attr `10`, rolled when the lot loads) and only for residents (`IsHousemate`, which includes `Admin`). At that minute it marks the car as sent (attrs `6` robot / `7` restaurant / `8` nightclub) **even if nobody has that job**, so a player who took the job or arrived later got no car until the lot was loaded again.
- `TSOClient/tso.simantics/Model/TSOPlatform/VMSoloCarpool.cs` — `Rearm(vm, avatar)` clears the sent mark of the player's job and sets the carpool minute to `0` (car at the start of the hour). It runs only with the `SoloOffline` lot flag and never for `SoloOfflineNpc`. It is called from `VMNetSimJoinCmd` and `VMOnlineJobsCall` (`SignalJobTypeChange`), which run on the same tick on client and server: **never change these attributes from server-only code**.
- `Call Cab For Work` needed no fix: `phones.iff` offers it from 1 h before the shift until its end (factory 8–17, restaurant 10–19, nightclub 19–04) for the current job, on any lot with a phone. `ReturnInvalidObjects()` already creates the controller.
- `FSO.SoloOffline.Tests/JobTransportTests.cs` — Joins a server VM and a client VM through the real drivers (`ClientServerLot`), reads the phone menu on the client and checks that both sides stay equal. The car model depends on the job level: find job cars by the `carglobals.iff` semi-global, not by name. Total **339/339 passing** (`299` Unit + `40` Headless).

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
   - `JobLot` bots carry a fake grade, XP, skills and friends (`JobLotPolicy.ApplyShiftProfile`): never remove the `SoloOfflineNpc` skip for `JobLot`s in `LotContainer.SaveAvatars`.
   - Distinguish own lot vs visited lot strictly by `avatar_id` (`PersistID`), **never** by `user_id` (Archive stores avatars under shared `user_id = 1`) and **never** by `Permissions == Visitor` (`moderation_level > 0` grants `Admin` everywhere).
5. **Clean `.fsov` Persistence & Special Modes:**
   - `LotContainer.Shutdown()` runs `NpcManager.DespawnAllForShutdown(Lot)` **before** `ReturnInvalidObjects()` and `SaveRing()`.
   - The final `SaveRing()` is written by the background thread: `LotHostEntry` must drain its queue before that thread ends, and queued tasks must never wait on the lot thread.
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
