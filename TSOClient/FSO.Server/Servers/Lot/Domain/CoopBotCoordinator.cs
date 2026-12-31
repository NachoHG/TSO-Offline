using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using FSO.SimAntics.NetPlay.EODs;
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.EODs.Utils;
using FSO.SimAntics.NetPlay.Model.Commands;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Orchestrates SoloOffline cooperative EOD sessions for Code Cracker (Paper Chase),
    /// Pizza Maker, 2-Person Maze, Band / Jam Session, and Nightclub JobLot (DJ <-> Dancer)
    /// using real VMEODHost clients and native .iff animations.
    /// </summary>
    internal sealed class CoopBotCoordinator
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        public const uint PLUGIN_PAPER_CHASE = 0xca418206;
        public const uint PLUGIN_PIZZA_MAKER = 0xea47ae39;
        public const uint PLUGIN_MAZE = 0x4a245a22;
        public const uint PLUGIN_BAND = 0x8adfc7a2;
        public const uint PLUGIN_NC_DJ = 0x6c5c7555;
        public const uint PLUGIN_NC_DANCER = 0xec55d705;

        public const uint GUID_NC_DJ_STATION = 0x9e701559;
        public const uint GUID_NC_DANCE_RETRO = 0x8b5f6e0f;
        public const uint GUID_NC_DANCE_MODERN = 0x38614a82;

        private const int REQUIRED_BOTS_PAPER_CHASE = 2;
        private const int REQUIRED_BOTS_PIZZA_MAKER = 3;
        private const int REQUIRED_BOTS_MAZE = 1;
        private const int REQUIRED_BOTS_BAND = 3;
        private const int REQUIRED_BOTS_NIGHTCLUB = 1;
        private const int TELEPORT_STEP_RETRY_TICKS = 60;

        private const long ROUTE_RETRY_WAIT_TICKS = 900; // 30 s cooldown before retrying a previously stalled walk
        internal const long ROUTE_STALL_NO_MOVE_TICKS = 450; // 15 s truly stationary before cancelling a walk
        internal const long ROUTE_MAX_ABSOLUTE_TICKS = 2400; // 80 s absolute safety ceiling for any route
        private const int MAX_ROUTE_RETRIES = 3;
        internal const long ROUTE_REPLACE_GRACE_TICKS = 150; // 5 s after the last failed attempt before sending the bot away
        internal const int MAX_ROUTE_REPLACEMENTS = 3; // per session: beyond this the station is the problem, not the bot
        private const long TEMP_SPAWN_THROTTLE_TICKS = 45;

        internal static bool IsRouteStalled(long simTick, long dispatchTick, long lastMovedTick)
        {
            return (simTick - lastMovedTick) >= ROUTE_STALL_NO_MOVE_TICKS
                || (simTick - dispatchTick) >= ROUTE_MAX_ABSOLUTE_TICKS;
        }

        internal static bool IsRouteCoolingDown(int attempts, long ticksSinceLastAttempt)
        {
            return attempts >= MAX_ROUTE_RETRIES && ticksSinceLastAttempt < ROUTE_RETRY_WAIT_TICKS;
        }

        internal static bool ShouldReplaceUnroutableBot(int attempts, long ticksSinceLastAttempt, int replacementsSoFar)
        {
            return attempts >= MAX_ROUTE_RETRIES
                && ticksSinceLastAttempt >= ROUTE_REPLACE_GRACE_TICKS
                && replacementsSoFar < MAX_ROUTE_REPLACEMENTS;
        }

        internal static bool ShouldSkipSlotCandidate(bool dedupByInteractionId, bool slotIdClaimed, bool slotOccupied)
        {
            return slotOccupied || (dedupByInteractionId && slotIdClaimed);
        }

        private readonly struct StationClaim
        {
            public readonly short CalleeId;
            public readonly byte Interaction;
            public readonly short Param0;
            public readonly long DispatchTick;
            public readonly int Retries;
            public readonly short LastTileX;
            public readonly short LastTileY;
            public readonly sbyte LastLevel;
            public readonly long LastMovedTick;

            public StationClaim(
                short calleeId,
                byte interaction,
                short param0,
                long dispatchTick,
                int retries,
                short lastTileX,
                short lastTileY,
                sbyte lastLevel,
                long lastMovedTick)
            {
                CalleeId = calleeId;
                Interaction = interaction;
                Param0 = param0;
                DispatchTick = dispatchTick;
                Retries = retries;
                LastTileX = lastTileX;
                LastTileY = lastTileY;
                LastLevel = lastLevel;
                LastMovedTick = lastMovedTick;
            }
        }

        private VMEODServer _activeServer;
        private short _tableObjId;
        private short _humanInvokerObjId;
        private uint _pluginId;
        private int _requiredBots;
        private uint _humanUid;
        private long _lastTempSpawnRequestTick = -TEMP_SPAWN_THROTTLE_TICKS;

        private readonly HashSet<uint> _assignedBots = new();
        private readonly Dictionary<uint, StationClaim> _enRouteClaims = new();
        // Attempts already spent by bots whose claim was released after a stall, so the count survives the release.
        private readonly Dictionary<uint, (int Attempts, long Tick)> _stalledRoutes = new();
        // Replaced bots, not to be recruited again until this tick.
        private readonly Dictionary<uint, long> _unroutableUntilTick = new();
        private int _routeReplacements;

        // Paper Chase solver state
        private readonly PaperChaseBotSolver _paperChaseSolver = new();
        private int _lastPaperChaseRoundId = -1;
        private int _lastPaperChaseGuessSeq = -1;
        private long _paperChaseTurnEnterTick;
        private long _paperChaseHumanPickedTick = -1;
        private readonly Dictionary<int, long> _paperChaseBotSchedule = new();

        // Pizza Maker turn state
        private int _lastPizzaRoundId = -1;
        private long _pizzaTurnEnterTick;
        private long _pizzaHumanPickedTick = -1;
        private readonly Dictionary<int, long> _pizzaBotSchedule = new();

        // 2-Person Maze state
        private int _lastMazeRoundId = -1;
        private long _mazeNextMoveTick;
        private long _mazeNextGuideTick;
        private int _lastMazeGuideRow = -1;
        private int _lastMazeGuideCol = -1;
        private int _lastMazeGuideSteps = -1;
        private readonly Queue<(AbstractMazeCellCardinalDirections Dir, long ExpiresTick)> _mazeHumanDirQueue = new();
        private long _mazeAutoResumeTick;
        private long _mazeNextManualMoveTick;
        private long _currentSimTick;

        // Band / Jam Session state
        private int _lastBandSeqGen = -1;
        private int _lastBandNoteIndex = -1;
        private long _bandNextNoteTick;
        private long _bandHumanVotedTick = -1;
        private readonly Dictionary<int, long> _bandVoteSchedule = new();

        // Nightclub JobLot partner state
        private short _nightclubPartnerObjId;
        private long _lastTeleportStepTick;
        private short _aheadDestinationId;
        private long _ncNextActionTick;
        private int _ncCycleStep;
        private int _ncLastDancePattern = -1;
        private bool _ncWasRoundActive;

        public bool HasActiveSession => _activeServer != null;
        public uint ActivePluginId => _pluginId;
        public int RequiredBots => _requiredBots;
        public int AssignedBotCount => _assignedBots.Count;
        public bool RequiresNormalSpeedLock => HasActiveSession && _pluginId == PLUGIN_BAND;

        public bool IsCoopBot(uint persistId)
        {
            return persistId != 0 && _assignedBots.Contains(persistId);
        }

        public static bool IsSupportedCoopPlugin(uint pluginId)
        {
            return pluginId == PLUGIN_PAPER_CHASE
                || pluginId == PLUGIN_PIZZA_MAKER
                || pluginId == PLUGIN_MAZE
                || pluginId == PLUGIN_BAND
                || pluginId == PLUGIN_NC_DJ
                || pluginId == PLUGIN_NC_DANCER;
        }

        public static bool IsNightclubPlugin(uint pluginId)
        {
            return pluginId == PLUGIN_NC_DJ || pluginId == PLUGIN_NC_DANCER;
        }

        public void OnHumanChat(uint senderUid, string message)
        {
            if (_activeServer == null || _pluginId != PLUGIN_MAZE || senderUid == 0 || senderUid != _humanUid)
                return;

            if (MazeBotHelper.TryParseDirectionCommand(message, out var dir))
            {
                while (_mazeHumanDirQueue.Count >= 6)
                    _mazeHumanDirQueue.Dequeue();
                _mazeHumanDirQueue.Enqueue((dir, _currentSimTick + 450));
                _mazeAutoResumeTick = Math.Max(_mazeAutoResumeTick, _currentSimTick + MazeBotHelper.MANUAL_OVERRIDE_PAUSE_TICKS);
                LOG.Info("CoopBotCoordinator (Maze): queued human chat direction {0} (queue={1}).",
                    dir, _mazeHumanDirQueue.Count);
            }
        }

        public void Tick(
            VM lot,
            VMAvatar humanAvatar,
            long simTick,
            bool enabled,
            Func<List<uint>> selectExistingCandidates,
            Func<uint, bool> isValidBot,
            Action<uint> cancelCasualActionForBot,
            Action<int> requestTempBotSpawns,
            Action<uint> onBotReleased)
        {
            if (lot == null || lot.Aborting)
            {
                Reset();
                return;
            }

            _currentSimTick = simTick;

            if (!enabled || humanAvatar == null || humanAvatar.Dead || humanAvatar.KillTimeout != -1 || lot.EODHost == null)
            {
                if (_activeServer != null)
                    EndSession(lot, onBotReleased);
                return;
            }

            if (!lot.EODHost.AvatarToEOD.TryGetValue(humanAvatar.ObjectID, out var server)
                || server == null
                || !IsSupportedCoopPlugin(server.PluginID)
                || server.Object == null
                || server.Object.Dead)
            {
                if (_activeServer != null)
                    EndSession(lot, onBotReleased);
                return;
            }

            if (_activeServer != server)
            {
                if (_activeServer != null)
                    EndSession(lot, onBotReleased);

                StartSession(server, humanAvatar.PersistID, simTick);
            }

            // 1. Prune invalid/dead/departed assigned bots.
            List<uint> dropped = null;
            foreach (var botId in _assignedBots)
            {
                var ava = lot.GetAvatarByPersist(botId);
                if (ava == null || ava.Dead || ava.KillTimeout != -1 || !isValidBot(botId))
                {
                    dropped ??= new List<uint>();
                    dropped.Add(botId);
                }
            }
            if (dropped != null)
            {
                for (int i = 0; i < dropped.Count; i++)
                {
                    uint bid = dropped[i];
                    _assignedBots.Remove(bid);
                    _enRouteClaims.Remove(bid);
                    _stalledRoutes.Remove(bid);
                    onBotReleased?.Invoke(bid);
                }
            }

            // 2. Recruit existing NPCs on the lot up to _requiredBots.
            if (_assignedBots.Count < _requiredBots && selectExistingCandidates != null)
            {
                var candidates = selectExistingCandidates();
                if (candidates != null)
                {
                    for (int i = 0; i < candidates.Count && _assignedBots.Count < _requiredBots; i++)
                    {
                        uint candId = candidates[i];
                        if (_assignedBots.Contains(candId) || !isValidBot(candId))
                            continue;
                        if (_unroutableUntilTick.TryGetValue(candId, out long blockedUntil) && simTick < blockedUntil)
                            continue;

                        cancelCasualActionForBot?.Invoke(candId);
                        _assignedBots.Add(candId);
                        LOG.Info("CoopBotCoordinator: recruited NPC {0} for plugin 0x{1:X8} (assigned={2}/{3}).",
                            candId, _pluginId, _assignedBots.Count, _requiredBots);
                    }
                }
            }

            // 3. Request temporary SoloOfflineNpc spawns if still short.
            int shortage = _requiredBots - _assignedBots.Count;
            if (shortage > 0 && requestTempBotSpawns != null && (simTick - _lastTempSpawnRequestTick) >= TEMP_SPAWN_THROTTLE_TICKS)
            {
                _lastTempSpawnRequestTick = simTick;
                requestTempBotSpawns(shortage);
            }

            // 4. Route any assigned bot not yet connected to a free station on the table.
            if (IsNightclubPlugin(_pluginId))
                RouteNightclubPartnerBot(lot, server, simTick);
            else
                RouteAssignedBotsToStations(lot, server, simTick, onBotReleased);

            // 5. Play the active EOD game.
            if (_pluginId == PLUGIN_PAPER_CHASE && server.Handler is VMEODPaperChasePlugin paperChase)
            {
                TickPaperChase(lot, paperChase, simTick);
            }
            else if (_pluginId == PLUGIN_PIZZA_MAKER && server.Handler is VMEODPizzaMakerPlugin pizzaMaker)
            {
                TickPizzaMaker(lot, pizzaMaker, simTick);
            }
            else if (_pluginId == PLUGIN_MAZE && server.Handler is VMEODTwoPersonJobObjectMazePlugin maze)
            {
                TickMaze(lot, maze, simTick);
            }
            else if (_pluginId == PLUGIN_BAND && server.Handler is VMEODBandPlugin band)
            {
                TickBand(lot, band, simTick);
            }
            else if (IsNightclubPlugin(_pluginId))
            {
                TickNightclub(lot, simTick);
            }
        }

        private void StartSession(VMEODServer server, uint humanUid, long simTick)
        {
            _activeServer = server;
            _tableObjId = server.Object.ObjectID;
            _humanInvokerObjId = 0;
            if (server.Clients != null)
            {
                for (int i = 0; i < server.Clients.Count; i++)
                {
                    var cli = server.Clients[i];
                    if (cli?.Avatar != null && cli.Avatar.PersistID == humanUid && cli.Invoker != null)
                    {
                        _humanInvokerObjId = cli.Invoker.ObjectID;
                        break;
                    }
                }
            }
            _pluginId = server.PluginID;
            _requiredBots = server.PluginID switch
            {
                PLUGIN_PAPER_CHASE => REQUIRED_BOTS_PAPER_CHASE,
                PLUGIN_PIZZA_MAKER => REQUIRED_BOTS_PIZZA_MAKER,
                PLUGIN_MAZE => REQUIRED_BOTS_MAZE,
                PLUGIN_BAND => REQUIRED_BOTS_BAND,
                PLUGIN_NC_DJ => REQUIRED_BOTS_NIGHTCLUB,
                PLUGIN_NC_DANCER => REQUIRED_BOTS_NIGHTCLUB,
                _ => 0,
            };
            _humanUid = humanUid;
            _lastTempSpawnRequestTick = simTick - TEMP_SPAWN_THROTTLE_TICKS;

            _assignedBots.Clear();
            ClearAllRoutes();

            _paperChaseSolver.Reset();
            _lastPaperChaseRoundId = -1;
            _lastPaperChaseGuessSeq = -1;
            _paperChaseTurnEnterTick = simTick;
            _paperChaseHumanPickedTick = -1;
            _paperChaseBotSchedule.Clear();

            _lastPizzaRoundId = -1;
            _pizzaTurnEnterTick = simTick;
            _pizzaHumanPickedTick = -1;
            _pizzaBotSchedule.Clear();

            _lastMazeRoundId = -1;
            _mazeNextMoveTick = simTick + 30;
            _mazeNextGuideTick = simTick + 30;
            _lastMazeGuideRow = -1;
            _lastMazeGuideCol = -1;
            _lastMazeGuideSteps = -1;
            _mazeHumanDirQueue.Clear();
            _mazeAutoResumeTick = 0;
            _mazeNextManualMoveTick = 0;

            _lastBandSeqGen = -1;
            _lastBandNoteIndex = -1;
            _bandNextNoteTick = 0;
            _bandHumanVotedTick = -1;
            _bandVoteSchedule.Clear();

            _nightclubPartnerObjId = 0;
            _ncNextActionTick = simTick + 45;
            _ncCycleStep = 0;
            _ncLastDancePattern = -1;
            _ncWasRoundActive = false;

            LOG.Info("CoopBotCoordinator: started session for plugin 0x{0:X8} on table {1} (human={2}, needBots={3}).",
                _pluginId, _tableObjId, _humanUid, _requiredBots);
        }

        private void ClearAllRoutes()
        {
            _enRouteClaims.Clear();
            _stalledRoutes.Clear();
            _unroutableUntilTick.Clear();
            _routeReplacements = 0;
        }

        private bool TryGetLastRouteAttempt(uint botId, out int attempts, out long tick)
        {
            if (_enRouteClaims.TryGetValue(botId, out var claim))
            {
                attempts = claim.Retries;
                tick = claim.DispatchTick;
                return true;
            }
            bool stalled = _stalledRoutes.TryGetValue(botId, out var last);
            attempts = last.Attempts;
            tick = last.Tick;
            return stalled;
        }

        private int NextRouteAttempt(uint botId)
        {
            return TryGetLastRouteAttempt(botId, out int attempts, out _) ? attempts + 1 : 1;
        }

        private void ClearRoute(uint botId)
        {
            _enRouteClaims.Remove(botId);
            _stalledRoutes.Remove(botId);
        }

        private void RouteAssignedBotsToStations(VM lot, VMEODServer server, long simTick, Action<uint> onBotReleased)
        {
            var tableObj = server.Object;
            if (tableObj == null || tableObj.Dead)
                return;

            // Collect interactive objects from BOTH server.Object AND every connected client's Invoker.
            // On Maze (0x4A245A22), server.Object is a separate controller helper while client.Invoker
            // is the real interactive 3-tile Maze table.
            var tableObjects = new List<VMEntity>();
            var tableObjIds = new HashSet<short>();
            var leaders = new List<VMEntity>();
            var seenLeaderIds = new HashSet<short>();

            void CollectGroup(VMEntity root)
            {
                // On some tables (Pizza Maker) the invoker is the Sim itself, which is not a station: bots went to shake its hand.
                if (root == null || root.Dead || root is VMAvatar) return;
                var groupObjs = (root.MultitileGroup?.Objects != null && root.MultitileGroup.Objects.Count > 0)
                    ? root.MultitileGroup.Objects
                    : new List<VMEntity> { root };

                for (int i = 0; i < groupObjs.Count; i++)
                {
                    var tile = groupObjs[i];
                    if (tile == null || tile.Dead) continue;
                    if (tableObjIds.Add(tile.ObjectID))
                        tableObjects.Add(tile);

                    var leader = tile.MultitileGroup?.GetInteractionGroupLeader(tile) ?? tile;
                    if (leader != null && !leader.Dead && seenLeaderIds.Add(leader.ObjectID))
                    {
                        leaders.Add(leader);
                        if (tableObjIds.Add(leader.ObjectID))
                            tableObjects.Add(leader);
                    }
                }
            }

            CollectGroup(tableObj);
            if (server.Clients != null)
            {
                for (int i = 0; i < server.Clients.Count; i++)
                {
                    var cli = server.Clients[i];
                    if (cli?.Invoker != null)
                    {
                        if (_humanInvokerObjId == 0 && cli.Avatar != null && cli.Avatar.PersistID == _humanUid)
                            _humanInvokerObjId = cli.Invoker.ObjectID;
                        CollectGroup(cli.Invoker);
                    }
                }
            }
            if (_humanInvokerObjId != 0)
                CollectGroup(lot.GetObjectById(_humanInvokerObjId));

            // Also inspect server.Clients to see who is already connected.
            var connectedAvatars = new HashSet<uint>();
            var usedInvokers = new HashSet<short>();
            for (int i = 0; i < server.Clients.Count; i++)
            {
                var cli = server.Clients[i];
                if (cli?.Avatar != null && cli.Avatar.PersistID != 0)
                    connectedAvatars.Add(cli.Avatar.PersistID);
                if (cli?.Invoker != null)
                    usedInvokers.Add(cli.Invoker.ObjectID);
            }

            // Clear claims for bots that have connected.
            foreach (var botId in _assignedBots)
            {
                if (connectedAvatars.Contains(botId))
                {
                    ClearRoute(botId);
                }
            }

            // Collect currently claimed (callee, interaction, param0) keys AND interaction names/IDs
            // because multitile job objects like Paper Chase expose identical slot interactions on every tile.
            var claimedKeys = new HashSet<(short callee, byte interaction, short param0)>();
            var claimedInteractionIds = new HashSet<(byte interaction, short param0)>();
            foreach (var kvp in _enRouteClaims)
            {
                claimedKeys.Add((kvp.Value.CalleeId, kvp.Value.Interaction, kvp.Value.Param0));
                claimedInteractionIds.Add((kvp.Value.Interaction, kvp.Value.Param0));
            }

            // Detect already-occupied slot names from the active plugin handler so bots pick EMPTY slots.
            var occupiedSlotKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (server.Handler is VMEODPaperChasePlugin pcHandler)
            {
                if (pcHandler.LobbyPlayers[0] != null) occupiedSlotKeywords.Add("body");
                if (pcHandler.LobbyPlayers[1] != null) occupiedSlotKeywords.Add("mech");
                if (pcHandler.LobbyPlayers[2] != null) occupiedSlotKeywords.Add("logic");
            }
            else if (server.Handler is VMEODPizzaMakerPlugin pzHandler)
            {
                if (pzHandler.LobbyPlayers[0] != null) occupiedSlotKeywords.Add("body");
                if (pzHandler.LobbyPlayers[1] != null) occupiedSlotKeywords.Add("#1");
                if (pzHandler.LobbyPlayers[2] != null) occupiedSlotKeywords.Add("charisma");
                if (pzHandler.LobbyPlayers[3] != null) occupiedSlotKeywords.Add("#2");
            }
            else if (server.Handler is VMEODTwoPersonJobObjectMazePlugin mazeHandler)
            {
                if (mazeHandler.LogicClient != null) occupiedSlotKeywords.Add("logic");
                if (mazeHandler.CharismaClient != null) occupiedSlotKeywords.Add("charisma");
            }
            else if (server.Handler is VMEODBandPlugin bandHandler && bandHandler.LobbyPlayers != null)
            {
                // Real Maxis TTAB names on "Job Object - Band" (0xBA378B65):
                // slot 0 (Trumpet) = "Play Charisma", slot 1 (Drums) = "Play Body",
                // slot 2 (Guitar) = "Play Creativity 2", slot 3 (Keyboard) = "Play Creativity 1".
                if (bandHandler.LobbyPlayers[0] != null) occupiedSlotKeywords.Add("charisma");
                if (bandHandler.LobbyPlayers[1] != null) occupiedSlotKeywords.Add("body");
                if (bandHandler.LobbyPlayers[2] != null) occupiedSlotKeywords.Add("creativity 2");
                if (bandHandler.LobbyPlayers[3] != null) occupiedSlotKeywords.Add("creativity 1");
            }

            List<uint> unroutable = null;
            foreach (var botId in _assignedBots)
            {
                if (connectedAvatars.Contains(botId))
                    continue;

                var bot = lot.GetAvatarByPersist(botId);
                if (bot == null || bot.Dead || bot.KillTimeout != -1 || bot.Thread == null)
                    continue;

                // Never double-queue a table interaction while the bot already has one active or queued.
                // On multitile EOD tables (especially Pizza Maker), an extra queued action causes the native
                // PARENT IDLE loop to disconnect and re-enter continuously, resetting PhoneCall timers.
                bool queuedForTable = IsQueuedOrActiveForAny(bot, tableObjIds);
                if (queuedForTable)
                {
                    if (_enRouteClaims.TryGetValue(botId, out var existingClaim))
                    {
                        var pos = bot.Position;
                        if (pos.TileX != existingClaim.LastTileX
                            || pos.TileY != existingClaim.LastTileY
                            || pos.Level != existingClaim.LastLevel)
                        {
                            _enRouteClaims[botId] = new StationClaim(
                                existingClaim.CalleeId,
                                existingClaim.Interaction,
                                existingClaim.Param0,
                                existingClaim.DispatchTick,
                                existingClaim.Retries,
                                pos.TileX,
                                pos.TileY,
                                pos.Level,
                                simTick);
                        }
                        else if (IsRouteStalled(simTick, existingClaim.DispatchTick, existingClaim.LastMovedTick))
                        {
                            var staleActions = CollectTableActionUids(bot, tableObjIds);
                            for (int s = 0; s < staleActions.Count; s++)
                            {
                                lot.ForwardCommand(new VMNetInteractionCancelCmd
                                {
                                    ActorUID = botId,
                                    ActionUID = staleActions[s],
                                });
                            }
                            claimedKeys.Remove((existingClaim.CalleeId, existingClaim.Interaction, existingClaim.Param0));
                            claimedInteractionIds.Remove((existingClaim.Interaction, existingClaim.Param0));
                            _enRouteClaims.Remove(botId);
                            _stalledRoutes[botId] = (existingClaim.Retries, simTick);
                            LOG.Info("CoopBotCoordinator: cancelled stalled table route for bot '{0}' (id={1}) after {2} stationary ticks (total={3}).",
                                bot.Name, botId, simTick - existingClaim.LastMovedTick, simTick - existingClaim.DispatchTick);
                        }
                    }
                    continue;
                }

                if (_enRouteClaims.TryGetValue(botId, out var claim))
                {
                    claimedKeys.Remove((claim.CalleeId, claim.Interaction, claim.Param0));
                    claimedInteractionIds.Remove((claim.Interaction, claim.Param0));
                }

                if (TryGetLastRouteAttempt(botId, out int attempts, out long lastAttemptTick))
                {
                    if (ShouldReplaceUnroutableBot(attempts, simTick - lastAttemptTick, _routeReplacements))
                    {
                        _routeReplacements++;
                        unroutable ??= new List<uint>();
                        unroutable.Add(botId);
                        continue;
                    }
                    if (IsRouteCoolingDown(attempts, simTick - lastAttemptTick))
                        continue;
                }

                // Snapshot/restore VM RNG & temp state around GetPieMenu.
                ulong savedSeed = lot.Context.RandomSeed;
                var savedTemp = bot.Thread.TempRegisters;
                var savedTempXL = bot.Thread.TempXL;
                short savedHide = bot.ObjectData[(int)VMStackObjectVariable.HideInteraction];

                VMEntity chosenObj = null;
                VMPieMenuInteraction chosenItem = null;
                int chosenScore = int.MinValue;

                try
                {
                    // Prefer distinct sub-tiles / leaders that are not already occupied by an active client invoker.
                    // Paper Chase, Pizza Maker, Maze, and Band share one leader object with slot-specific interactions.
                    bool isSharedLeaderTable = server.PluginID == PLUGIN_PAPER_CHASE
                        || server.PluginID == PLUGIN_PIZZA_MAKER
                        || server.PluginID == PLUGIN_MAZE
                        || server.PluginID == PLUGIN_BAND;

                    if (isSharedLeaderTable)
                    {
                        for (int i = 0; i < leaders.Count; i++)
                        {
                            var leader = leaders[i];
                            if (leader == null || leader.Dead || leader.Position == LotTilePos.OUT_OF_WORLD)
                                continue;
                            TryEvaluateTableCandidate(lot, bot, leader, null, claimedKeys, claimedInteractionIds, true, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
                        }
                        if (chosenObj == null)
                        {
                            for (int i = 0; i < tableObjects.Count; i++)
                            {
                                var candidate = tableObjects[i];
                                if (candidate == null || candidate.Dead || candidate.Position == LotTilePos.OUT_OF_WORLD)
                                    continue;
                                if (seenLeaderIds.Contains(candidate.ObjectID))
                                    continue;
                                TryEvaluateTableCandidate(lot, bot, candidate, null, claimedKeys, claimedInteractionIds, true, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < tableObjects.Count; i++)
                        {
                            var candidate = tableObjects[i];
                            if (candidate == null || candidate.Dead || candidate.Position == LotTilePos.OUT_OF_WORLD)
                                continue;

                            var leader = candidate.MultitileGroup?.GetInteractionGroupLeader(candidate) ?? candidate;
                            if (leader == null || leader.Dead)
                                continue;

                            TryEvaluateTableCandidate(lot, bot, candidate, usedInvokers, claimedKeys, claimedInteractionIds, false, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
                            if (leader != candidate)
                                TryEvaluateTableCandidate(lot, bot, leader, usedInvokers, claimedKeys, claimedInteractionIds, false, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
                        }
                    }
                }
                finally
                {
                    lot.Context.RandomSeed = savedSeed;
                    bot.Thread.TempRegisters = savedTemp;
                    bot.Thread.TempXL = savedTempXL;
                    bot.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
                }

                if (chosenObj != null && chosenItem != null)
                {
                    int nextRetries = NextRouteAttempt(botId);
                    var botPos = bot.Position;
                    _enRouteClaims[botId] = new StationClaim(
                        chosenObj.ObjectID,
                        chosenItem.ID,
                        chosenItem.Param0,
                        simTick,
                        nextRetries,
                        botPos.TileX,
                        botPos.TileY,
                        botPos.Level,
                        simTick);
                    claimedKeys.Add((chosenObj.ObjectID, chosenItem.ID, chosenItem.Param0));
                    claimedInteractionIds.Add((chosenItem.ID, chosenItem.Param0));

                    lot.ForwardCommand(new VMNetInteractionCmd
                    {
                        ActorUID = botId,
                        CalleeID = chosenObj.ObjectID,
                        Interaction = chosenItem.ID,
                        Param0 = chosenItem.Param0,
                        Global = chosenItem.Global,
                    });
                    LOG.Info("CoopBotCoordinator: dispatched bot '{0}' (id={1}) -> obj {2} '{3}' (id={4}, p0={5}, attempt={6}).",
                        bot.Name, botId, chosenObj.ObjectID, chosenItem.Name ?? "?", chosenItem.ID, chosenItem.Param0, nextRetries);
                }
            }

            // Give the seat to somebody else when a bot has used up its attempts.
            if (unroutable != null)
            {
                foreach (uint botId in unroutable)
                {
                    LOG.Info("CoopBotCoordinator: bot {0} cannot reach its station; replacing it ({1}/{2}).",
                        botId, _routeReplacements, MAX_ROUTE_REPLACEMENTS);
                    _assignedBots.Remove(botId);
                    ClearRoute(botId);
                    _unroutableUntilTick[botId] = simTick + ROUTE_RETRY_WAIT_TICKS;
                    onBotReleased?.Invoke(botId);
                }
            }
        }

        private static void TryEvaluateTableCandidate(
            VM lot,
            VMAvatar bot,
            VMEntity target,
            HashSet<short> usedInvokers,
            HashSet<(short callee, byte interaction, short param0)> claimedKeys,
            HashSet<(byte interaction, short param0)> claimedInteractionIds,
            bool dedupByInteractionId,
            HashSet<string> occupiedSlotKeywords,
            ref VMEntity chosenObj,
            ref VMPieMenuInteraction chosenItem,
            ref int chosenScore)
        {
            if (target is VMGameObject go && go.Disabled > 0)
                return;
            if (usedInvokers != null && usedInvokers.Contains(target.ObjectID))
                return;
            if (target.TreeTable == null)
                return;

            bot.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
            List<VMPieMenuInteraction> menu;
            try
            {
                menu = target.GetPieMenu(lot, bot, false, false);
            }
            catch
            {
                return;
            }
            if (menu == null || menu.Count == 0)
                return;

            for (int j = 0; j < menu.Count; j++)
            {
                var item = menu[j];
                if (item == null || item.IsTooltip || item.Entry == null)
                    continue;
                if ((item.Entry.Flags & TTABFlags.Debug) != 0)
                    continue;

                var key = (target.ObjectID, item.ID, item.Param0);
                if (claimedKeys.Contains(key))
                    continue;

                string rawLower = (item.Name ?? string.Empty).ToLowerInvariant();
                string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                if (string.IsNullOrEmpty(norm))
                    continue;
                if (NpcAutonomyBrain.IsPassiveDecorInteraction(norm))
                    continue;
                if (norm.StartsWith("*") || rawLower.Contains("*")
                    || rawLower.Contains("learn") || rawLower.Contains("info") || rawLower.Contains("help")
                    || rawLower.Contains("tutorial") || rawLower.Contains("how to")
                    || norm.Contains("sell") || norm.Contains("buy") || norm.Contains("delete")
                    || norm.Contains("repair") || norm.Contains("clean") || norm.Contains("restock")
                    || norm.Contains("have maid") || norm.Contains("have repairman") || norm.Contains("have gardener")
                    || norm.Contains("force "))
                    continue;

                // Avoid picking the same logical slot interaction (e.g. "Play Body") that another bot is already en-route to.
                bool slotIdClaimed = dedupByInteractionId && claimedInteractionIds.Contains((item.ID, item.Param0));
                bool slotOccupied = false;
                foreach (var kw in occupiedSlotKeywords)
                {
                    if (norm.Contains(kw))
                    {
                        slotOccupied = true;
                        break;
                    }
                }
                if (ShouldSkipSlotCandidate(dedupByInteractionId, slotIdClaimed, slotOccupied))
                    continue;

                int score = 10;
                if (norm.Contains("play") || norm.Contains("join") || norm.Contains("work")
                    || norm.Contains("bake") || norm.Contains("cook") || norm.Contains("make")
                    || norm.Contains("decode") || norm.Contains("crack") || norm.Contains("body")
                    || norm.Contains("mech") || norm.Contains("logic") || norm.Contains("charisma")
                    || norm.Contains("creativity")
                    || norm.Contains("trumpet") || norm.Contains("drum") || norm.Contains("guitar")
                    || norm.Contains("keyboard") || norm.Contains("guide") || norm.Contains("solve")
                    || norm.Contains("navigate") || norm.Contains("maze")
                    || norm.Contains("station") || norm.Contains("#1") || norm.Contains("#2"))
                {
                    score = 50;
                }

                if (score > chosenScore)
                {
                    chosenScore = score;
                    chosenObj = target;
                    chosenItem = item;
                }
            }
        }

        private void TickPaperChase(VM lot, VMEODPaperChasePlugin plugin, long simTick)
        {
            if (plugin.RoundId != _lastPaperChaseRoundId)
            {
                _lastPaperChaseRoundId = plugin.RoundId;
                _lastPaperChaseGuessSeq = -1;
                _paperChaseSolver.Reset();
                _paperChaseBotSchedule.Clear();
                _paperChaseTurnEnterTick = simTick;
                _paperChaseHumanPickedTick = -1;
            }

            if (plugin.GuessSequence != _lastPaperChaseGuessSeq)
            {
                _lastPaperChaseGuessSeq = plugin.GuessSequence;
                if (plugin.LastMatches >= 0)
                {
                    var s0 = plugin.GetSlotState(0);
                    var s1 = plugin.GetSlotState(1);
                    var s2 = plugin.GetSlotState(2);
                    if (s0?.PreviousLetter != null && s1?.PreviousLetter != null && s2?.PreviousLetter != null)
                    {
                        _paperChaseSolver.ApplyFeedback(
                            s0.PreviousLetter.Value,
                            s1.PreviousLetter.Value,
                            s2.PreviousLetter.Value,
                            plugin.LastMatches);
                    }
                }
                _paperChaseBotSchedule.Clear();
                _paperChaseTurnEnterTick = simTick;
                _paperChaseHumanPickedTick = -1;
            }

            if (plugin.CurrentState != VMEODPaperChaseState.WaitingForThreeLetters)
                return;

            var players = plugin.LobbyPlayers;
            if (players == null || players.Length < 3)
                return;

            bool humanPicked = false;
            var botSlots = new List<int>(2);
            for (int i = 0; i < 3; i++)
            {
                var cli = players[i];
                if (cli?.Avatar == null) continue;
                var slotState = plugin.GetSlotState(i);
                if (cli.Avatar.PersistID == _humanUid)
                {
                    if (slotState?.Letter.HasValue == true)
                        humanPicked = true;
                }
                else if (_assignedBots.Contains(cli.Avatar.PersistID))
                {
                    if (slotState != null && !slotState.Letter.HasValue)
                        botSlots.Add(i);
                }
            }

            if (humanPicked && _paperChaseHumanPickedTick < 0)
            {
                _paperChaseHumanPickedTick = simTick;
                // Re-anchor bot delays to feel responsive right after the human picks.
                for (int i = 0; i < botSlots.Count; i++)
                {
                    _paperChaseBotSchedule[botSlots[i]] = simTick + 25 + (i * 30);
                }
            }

            if (botSlots.Count == 0)
                return;

            for (int i = 0; i < botSlots.Count; i++)
            {
                int slot = botSlots[i];
                if (!_paperChaseBotSchedule.TryGetValue(slot, out long targetTick))
                {
                    targetTick = humanPicked
                        ? simTick + 25 + (i * 30)
                        : _paperChaseTurnEnterTick + 150 + (i * 45);
                    _paperChaseBotSchedule[slot] = targetTick;
                }

                if (simTick < targetTick)
                    continue;

                var cli = players[slot];
                var bot = cli?.Avatar;
                if (bot == null) continue;

                short? k0 = plugin.GetSlotState(0)?.Letter;
                short? k1 = plugin.GetSlotState(1)?.Letter;
                short? k2 = plugin.GetSlotState(2)?.Letter;
                short letter = _paperChaseSolver.ChooseLetterForSlot(slot, k0, k1, k2);

                _paperChaseBotSchedule.Remove(slot);
                lot.EODHost.Deliver(new VMNetEODMessageCmd
                {
                    PluginID = PLUGIN_PAPER_CHASE,
                    ActorUID = bot.PersistID,
                    Binary = false,
                    EventName = "paperchase_chooseletter",
                    TextData = letter.ToString(),
                    Verified = true,
                }, bot);
                LOG.Info("CoopBotCoordinator (PaperChase): bot '{0}' (slot={1}) submitted letter {2} (remainingCandidates={3}).",
                    bot.Name, slot, letter, _paperChaseSolver.CandidateCount);
                // One bot choice per tick feels natural and lets subsequent bots see updated clues.
                break;
            }
        }

        private void TickPizzaMaker(VM lot, VMEODPizzaMakerPlugin plugin, long simTick)
        {
            if (plugin.ContributionRoundId != _lastPizzaRoundId)
            {
                _lastPizzaRoundId = plugin.ContributionRoundId;
                _pizzaBotSchedule.Clear();
                _pizzaTurnEnterTick = simTick;
                _pizzaHumanPickedTick = -1;
            }

            if (plugin.CurrentState != VMEODPizzaState.Contribution)
                return;

            var players = plugin.LobbyPlayers;
            if (players == null || players.Length < 4)
                return;

            bool humanPicked = false;
            var hands = new VMEODIngredientCard[4][];
            var contribs = new VMEODIngredientCard[4];
            var isBot = new bool[4];
            var pendingBotSlots = new List<int>(3);

            for (int i = 0; i < 4; i++)
            {
                var pState = plugin.GetPlayerState(i);
                hands[i] = pState?.Hand;
                contribs[i] = pState?.Contrib;

                var cli = players[i];
                if (cli?.Avatar == null) continue;
                if (cli.Avatar.PersistID == _humanUid)
                {
                    if (contribs[i] != null)
                        humanPicked = true;
                }
                else if (_assignedBots.Contains(cli.Avatar.PersistID))
                {
                    isBot[i] = true;
                    if (contribs[i] == null)
                        pendingBotSlots.Add(i);
                }
            }

            if (pendingBotSlots.Count == 0)
                return;

            if (humanPicked && _pizzaHumanPickedTick < 0)
            {
                _pizzaHumanPickedTick = simTick;
                for (int i = 0; i < pendingBotSlots.Count; i++)
                {
                    _pizzaBotSchedule[pendingBotSlots[i]] = simTick + 30 + (i * 35);
                }
            }

            bool urgentTimeoutFlush = plugin.RemainingTimerSeconds > 0 && plugin.RemainingTimerSeconds <= 15;

            for (int i = 0; i < pendingBotSlots.Count; i++)
            {
                int slot = pendingBotSlots[i];
                if (!_pizzaBotSchedule.TryGetValue(slot, out long targetTick))
                {
                    targetTick = humanPicked
                        ? simTick + 30 + (i * 35)
                        : _pizzaTurnEnterTick + 150 + (i * 45);
                    _pizzaBotSchedule[slot] = targetTick;
                }

                if (!urgentTimeoutFlush && simTick < targetTick)
                    continue;

                var choices = PizzaMakerBotSelector.ChooseBotCardIndices(hands, contribs, isBot);
                int cardIdx = choices[slot];
                if (cardIdx < 0 || cardIdx > 2)
                {
                    // Defensive fallback: pick first available card in hand.
                    var hand = hands[slot];
                    if (hand != null)
                    {
                        for (int h = 0; h < hand.Length; h++)
                        {
                            if (hand[h] != null) { cardIdx = h; break; }
                        }
                    }
                }

                if (cardIdx < 0)
                    continue;

                var bot = players[slot]?.Avatar;
                if (bot == null) continue;

                _pizzaBotSchedule.Remove(slot);
                lot.EODHost.Deliver(new VMNetEODMessageCmd
                {
                    PluginID = PLUGIN_PIZZA_MAKER,
                    ActorUID = bot.PersistID,
                    Binary = false,
                    EventName = "ingredient",
                    TextData = cardIdx.ToString(),
                    Verified = true,
                }, bot);
                LOG.Info("CoopBotCoordinator (PizzaMaker): bot '{0}' (slot={1}) submitted card index {2} (urgent={3}).",
                    bot.Name, slot, cardIdx, urgentTimeoutFlush);
                if (!urgentTimeoutFlush)
                    break;
            }
        }

        private void TickMaze(VM lot, VMEODTwoPersonJobObjectMazePlugin plugin, long simTick)
        {
            if (plugin.RoundId != _lastMazeRoundId)
            {
                _lastMazeRoundId = plugin.RoundId;
                _mazeNextMoveTick = simTick + 30;
                _mazeNextGuideTick = simTick + 30;
                _lastMazeGuideRow = -1;
                _lastMazeGuideCol = -1;
                _lastMazeGuideSteps = -1;
                _mazeHumanDirQueue.Clear();
                _mazeAutoResumeTick = 0;
                _mazeNextManualMoveTick = 0;
            }

            if (plugin.CurrentState != VMEODTwoPersonJobObjectMazePluginStates.Solving)
                return;

            var logicAva = plugin.LogicClient?.Avatar;
            var charismaAva = plugin.CharismaClient?.Avatar;
            if (logicAva == null || charismaAva == null)
                return;

            while (_mazeHumanDirQueue.Count > 0 && simTick >= _mazeHumanDirQueue.Peek().ExpiresTick)
                _mazeHumanDirQueue.Dequeue();

            bool botIsCharisma = _assignedBots.Contains(charismaAva.PersistID);
            bool botIsLogic = _assignedBots.Contains(logicAva.PersistID);

            if (botIsCharisma)
            {
                if (_mazeHumanDirQueue.Count > 0)
                {
                    if (simTick < _mazeNextManualMoveTick)
                        return;

                    var requestedDir = _mazeHumanDirQueue.Dequeue().Dir;
                    int prevRow = plugin.CurrentCharismaRow;
                    int prevCol = plugin.CurrentCharismaCol;

                    _mazeNextManualMoveTick = simTick + MazeBotHelper.MANUAL_QUEUE_STEP_TICKS;
                    _mazeAutoResumeTick = simTick + MazeBotHelper.MANUAL_OVERRIDE_PAUSE_TICKS;
                    _mazeNextMoveTick = _mazeAutoResumeTick;

                    lot.EODHost.Deliver(new VMNetEODMessageCmd
                    {
                        PluginID = PLUGIN_MAZE,
                        ActorUID = charismaAva.PersistID,
                        Binary = true,
                        EventName = "TSOMaze_Button_Click",
                        BinData = new byte[] { (byte)requestedDir },
                        Verified = true,
                    }, charismaAva);

                    bool moved = plugin.CurrentCharismaRow != prevRow
                        || plugin.CurrentCharismaCol != prevCol
                        || plugin.CurrentState != VMEODTwoPersonJobObjectMazePluginStates.Solving;

                    if (plugin.CurrentState == VMEODTwoPersonJobObjectMazePluginStates.Solving)
                    {
                        int remSteps = plugin.GetRemainingDirectionsToExit().Count;
                        lot.ForwardCommand(new VMNetChatCmd
                        {
                            ActorUID = charismaAva.PersistID,
                            ChannelID = 0,
                            Message = MazeBotHelper.BuildCharismaFeedbackMessage(requestedDir, moved, remSteps),
                            Verified = true,
                        });
                    }

                    LOG.Info("CoopBotCoordinator (Maze): bot '{0}' moved {1} (manualCmd=True, moved={2}, pauseAutoUntil={3}).",
                        charismaAva.Name, requestedDir, moved, _mazeAutoResumeTick);
                    return;
                }

                if (!MazeBotHelper.ShouldAutoStep(simTick, _mazeNextMoveTick, _mazeAutoResumeTick, false))
                    return;

                var remaining = plugin.GetRemainingDirectionsToExit();
                var nextDir = MazeBotHelper.ChooseNextCharismaStep(remaining, null);
                if (!nextDir.HasValue)
                    return;

                int delayTicks = (plugin.CurrentRoundTimeRemaining > 0 && plugin.CurrentRoundTimeRemaining <= 45) ? 25 : 45;
                _mazeNextMoveTick = simTick + delayTicks;

                lot.EODHost.Deliver(new VMNetEODMessageCmd
                {
                    PluginID = PLUGIN_MAZE,
                    ActorUID = charismaAva.PersistID,
                    Binary = true,
                    EventName = "TSOMaze_Button_Click",
                    BinData = new byte[] { (byte)nextDir.Value },
                    Verified = true,
                }, charismaAva);
                LOG.Info("CoopBotCoordinator (Maze): bot '{0}' moved {1} (remaining={2}, manualCmd=False).",
                    charismaAva.Name, nextDir.Value, remaining.Count);
            }
            else if (botIsLogic)
            {
                int row = plugin.CurrentCharismaRow;
                int col = plugin.CurrentCharismaCol;
                var remaining = plugin.GetRemainingDirectionsToExit();
                if (remaining.Count == 0)
                    return;

                bool moved = row != _lastMazeGuideRow || col != _lastMazeGuideCol;
                bool firstHint = _lastMazeGuideRow == -1;
                if (!firstHint && !moved && simTick < _mazeNextGuideTick + 240)
                    return;
                if (!firstHint && simTick < _mazeNextGuideTick && Math.Abs(remaining.Count - _lastMazeGuideSteps) < 2)
                    return;

                string msg = MazeBotHelper.BuildGuideMessage(remaining, maxSegments: 3);
                if (string.IsNullOrEmpty(msg))
                    return;

                _lastMazeGuideRow = row;
                _lastMazeGuideCol = col;
                _lastMazeGuideSteps = remaining.Count;
                _mazeNextGuideTick = simTick + 90;

                lot.ForwardCommand(new VMNetChatCmd
                {
                    ActorUID = logicAva.PersistID,
                    ChannelID = 0,
                    Message = msg,
                    Verified = true,
                });
                LOG.Info("CoopBotCoordinator (Maze): bot '{0}' guided human: {1}", logicAva.Name, msg);
            }
        }

        private void TickBand(VM lot, VMEODBandPlugin plugin, long simTick)
        {
            var players = plugin.LobbyPlayers;
            if (players == null || players.Length < 4)
                return;

            var state = plugin.CurrentState;
            if (plugin.SequenceGeneration != _lastBandSeqGen)
            {
                _lastBandSeqGen = plugin.SequenceGeneration;
                _lastBandNoteIndex = -1;
                _bandNextNoteTick = 0;
                _bandHumanVotedTick = -1;
                _bandVoteSchedule.Clear();
            }

            if (state == VMEODBandStates.Performance && plugin.CurrentNoteState == VMEODBandStates.Performance)
            {
                int noteIndex = plugin.CurrentNoteIndex;
                byte? expectedNote = plugin.CurrentExpectedNote;
                if (!expectedNote.HasValue)
                    return;

                if (noteIndex != _lastBandNoteIndex)
                {
                    _lastBandNoteIndex = noteIndex;
                    _bandNextNoteTick = simTick + 18 + ((noteIndex * 7) % 15);
                }

                bool urgent = plugin.RemainingUITimer > 0 && plugin.RemainingUITimer <= 3;
                if (!urgent && simTick < _bandNextNoteTick)
                    return;

                for (int slot = 0; slot < 4; slot++)
                {
                    var cli = players[slot];
                    var bot = cli?.Avatar;
                    if (bot == null || !_assignedBots.Contains(bot.PersistID))
                        continue;

                    if (BandBotHelper.TrySelectBotNote(slot, expectedNote, out byte noteToPlay))
                    {
                        _bandNextNoteTick = simTick + 12;
                        lot.EODHost.Deliver(new VMNetEODMessageCmd
                        {
                            PluginID = PLUGIN_BAND,
                            ActorUID = bot.PersistID,
                            Binary = true,
                            EventName = "Band_Note",
                            BinData = new byte[] { noteToPlay },
                            Verified = true,
                        }, bot);
                        LOG.Info("CoopBotCoordinator (Band): bot '{0}' (slot={1}) played note {2} (idx={3}/{4}).",
                            bot.Name, slot, noteToPlay, noteIndex + 1, plugin.CurrentSongLen);
                        break;
                    }
                }
            }
            else if (state == VMEODBandStates.Intermission)
            {
                bool? humanRockOn = null;
                var pendingBotSlots = new List<int>(3);
                for (int slot = 0; slot < 4; slot++)
                {
                    var cli = players[slot];
                    if (cli?.Avatar == null) continue;
                    var slotState = plugin.GetSlotState(slot);
                    if (cli.Avatar.PersistID == _humanUid)
                    {
                        humanRockOn = slotState?.RockOn;
                    }
                    else if (_assignedBots.Contains(cli.Avatar.PersistID) && slotState != null && !slotState.RockOn.HasValue)
                    {
                        pendingBotSlots.Add(slot);
                    }
                }

                if (!BandBotHelper.TryChooseBotVote(humanRockOn, out bool botRockOn) || pendingBotSlots.Count == 0)
                    return;

                if (_bandHumanVotedTick < 0)
                {
                    _bandHumanVotedTick = simTick;
                    for (int i = 0; i < pendingBotSlots.Count; i++)
                        _bandVoteSchedule[pendingBotSlots[i]] = simTick + 15 + (i * 10);
                }

                bool urgentVote = plugin.RemainingUITimer > 0 && plugin.RemainingUITimer <= 2;
                for (int i = 0; i < pendingBotSlots.Count; i++)
                {
                    int slot = pendingBotSlots[i];
                    if (!_bandVoteSchedule.TryGetValue(slot, out long targetTick))
                    {
                        targetTick = simTick + 15 + (i * 10);
                        _bandVoteSchedule[slot] = targetTick;
                    }

                    if (!urgentVote && simTick < targetTick)
                        continue;

                    var bot = players[slot]?.Avatar;
                    if (bot == null) continue;

                    _bandVoteSchedule.Remove(slot);
                    lot.EODHost.Deliver(new VMNetEODMessageCmd
                    {
                        PluginID = PLUGIN_BAND,
                        ActorUID = bot.PersistID,
                        Binary = true,
                        EventName = "Band_Decision",
                        BinData = new byte[] { (byte)(botRockOn ? 1 : 0) },
                        Verified = true,
                    }, bot);
                    LOG.Info("CoopBotCoordinator (Band): bot '{0}' (slot={1}) copied human vote ({2}).",
                        bot.Name, slot, botRockOn ? "RockOn" : "SellOut");
                    if (!urgentVote)
                        break;
                }
            }
        }

        /// <summary>
        /// Keeps the partner close while the player is on the way to a station: back to the staff room when the player is in it,
        /// and to the zone of the player as soon as they come out of a teleporter.
        /// </summary>
        public void SendNightclubPartnerAhead(VM lot, VMAvatar human, VMAvatar bot, Random rng, long simTick)
        {
            if (_activeServer != null || NightclubStaffRoute.NeedsClockIn(lot, bot)
                || simTick - _lastTeleportStepTick < TELEPORT_STEP_RETRY_TICKS)
                return;

            var destination = NightclubStaffRoute.FindMeetingPoint(lot, human);
            if (destination == null)
            {
                bool humanDances = human.GetPersonData(VMPersonDataVariable.OnlineJobID) == NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER;
                var station = NightclubStaffRoute.PredictStation(lot, human, e => IsNightclubStation(e, humanDances));
                if (station == null)
                    return;
                station = station.MultitileGroup?.GetInteractionGroupLeader(station) ?? station;
                destination = FindNightclubStation(lot, station.GetValue(VMStackObjectVariable.GroupID), !humanDances);
                if (destination == null)
                    return;
            }

            if (lot.EODHost.AvatarToEOD.TryGetValue(bot.ObjectID, out var botServer) && botServer?.Object?.MultitileGroup != destination.MultitileGroup)
            {
                _lastTeleportStepTick = simTick;
                lot.EODHost.ForceDisconnect(bot);
                ClearRoute(bot.PersistID);
                return;
            }
            if (!NpcAutonomyBrain.IsAvatarIdle(bot))
                return;

            // Once there, it steps out of the way of the teleporter.
            if (!NightclubStaffRoute.TryGetTeleportStep(lot, bot, destination, out var step)
                && (_aheadDestinationId == destination.ObjectID || !NightclubStaffRoute.TryGetWalkStep(lot, bot, destination, rng, out step)))
                return;

            _aheadDestinationId = step is VMNetGotoCmd ? destination.ObjectID : (short)0;
            _lastTeleportStepTick = simTick;
            lot.ForwardCommand(step);
        }

        private static bool IsNightclubStation(VMEntity entity, bool dancePlatform)
        {
            uint guid = (entity.MasterDefinition ?? entity.Object?.OBJ)?.GUID ?? 0;
            return dancePlatform ? guid is GUID_NC_DANCE_RETRO or GUID_NC_DANCE_MODERN : guid == GUID_NC_DJ_STATION;
        }

        private static VMEntity FindNightclubStation(VM lot, short groupId, bool dancePlatform)
        {
            foreach (var ent in lot.Entities)
            {
                if (ent is not VMGameObject go || go.Dead || go.Position == LotTilePos.OUT_OF_WORLD || !IsNightclubStation(go, dancePlatform))
                    continue;

                var leader = go.MultitileGroup?.GetInteractionGroupLeader(go) ?? go;
                if (!leader.Dead && leader.GetValue(VMStackObjectVariable.GroupID) == groupId)
                    return leader;
            }
            return null;
        }

        private void RouteNightclubPartnerBot(VM lot, VMEODServer humanServer, long simTick)
        {
            if (humanServer?.Object == null || humanServer.Object.Dead)
                return;

            short targetGroupId = humanServer.Object.GetValue(VMStackObjectVariable.GroupID);
            bool wantDancePlatform = _pluginId == PLUGIN_NC_DJ;

            var partnerObj = FindNightclubStation(lot, targetGroupId, wantDancePlatform);
            if (partnerObj == null)
                return;

            _nightclubPartnerObjId = partnerObj.ObjectID;
            var partnerObjects = (partnerObj.MultitileGroup?.Objects != null && partnerObj.MultitileGroup.Objects.Count > 0)
                ? partnerObj.MultitileGroup.Objects
                : new List<VMEntity> { partnerObj };

            var partnerObjIds = new HashSet<short>();
            for (int i = 0; i < partnerObjects.Count; i++)
            {
                if (partnerObjects[i] != null && !partnerObjects[i].Dead)
                    partnerObjIds.Add(partnerObjects[i].ObjectID);
            }

            foreach (var botId in _assignedBots)
            {
                var bot = lot.GetAvatarByPersist(botId);
                if (bot == null || bot.Dead || bot.KillTimeout != -1 || bot.Thread == null)
                    continue;

                if (lot.EODHost.AvatarToEOD.TryGetValue(bot.ObjectID, out var botServer) && botServer != null)
                {
                    if (botServer.Object != null && botServer.Object.MultitileGroup == partnerObj.MultitileGroup)
                    {
                        ClearRoute(botId);
                        continue;
                    }
                    // Human switched group booth; disconnect bot from old booth.
                    try { lot.EODHost.ForceDisconnect(bot); } catch { }
                    ClearRoute(botId);
                }

                if (IsQueuedOrActiveForAny(bot, partnerObjIds))
                {
                    if (_enRouteClaims.TryGetValue(botId, out var existingClaim))
                    {
                        var pos = bot.Position;
                        if (pos.TileX != existingClaim.LastTileX
                            || pos.TileY != existingClaim.LastTileY
                            || pos.Level != existingClaim.LastLevel)
                        {
                            _enRouteClaims[botId] = new StationClaim(
                                existingClaim.CalleeId,
                                existingClaim.Interaction,
                                existingClaim.Param0,
                                existingClaim.DispatchTick,
                                existingClaim.Retries,
                                pos.TileX,
                                pos.TileY,
                                pos.Level,
                                simTick);
                        }
                        else if (IsRouteStalled(simTick, existingClaim.DispatchTick, existingClaim.LastMovedTick))
                        {
                            var staleActions = CollectTableActionUids(bot, partnerObjIds);
                            for (int s = 0; s < staleActions.Count; s++)
                            {
                                lot.ForwardCommand(new VMNetInteractionCancelCmd
                                {
                                    ActorUID = botId,
                                    ActionUID = staleActions[s],
                                });
                            }
                            _enRouteClaims.Remove(botId);
                            _stalledRoutes[botId] = (existingClaim.Retries, simTick);
                        }
                    }
                    continue;
                }

                // Outside until it clocks in (LotNpcManager sends it to the staff door during the intermission).
                if (NightclubStaffRoute.NeedsClockIn(lot, bot))
                    continue;

                if (NightclubStaffRoute.TryGetTeleportStep(lot, bot, partnerObj, out var teleport))
                {
                    if (simTick - _lastTeleportStepTick >= TELEPORT_STEP_RETRY_TICKS && NpcAutonomyBrain.IsAvatarIdle(bot))
                    {
                        _lastTeleportStepTick = simTick;
                        lot.ForwardCommand(teleport);
                    }
                    continue;
                }

                // The shift has a single partner bot, so it waits and tries again instead of being replaced.
                if (TryGetLastRouteAttempt(botId, out int attempts, out long lastAttemptTick)
                    && IsRouteCoolingDown(attempts, simTick - lastAttemptTick))
                {
                    continue;
                }

                ulong savedSeed = lot.Context.RandomSeed;
                var savedTemp = bot.Thread.TempRegisters;
                var savedTempXL = bot.Thread.TempXL;
                short savedHide = bot.ObjectData[(int)VMStackObjectVariable.HideInteraction];

                VMEntity chosenObj = null;
                VMPieMenuInteraction chosenItem = null;
                int chosenScore = int.MinValue;
                var emptyKeys = new HashSet<(short, byte, short)>();
                var emptyIds = new HashSet<(byte, short)>();
                var emptyKw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    TryEvaluateTableCandidate(lot, bot, partnerObj, null, emptyKeys, emptyIds, false, emptyKw, ref chosenObj, ref chosenItem, ref chosenScore);
                    if (chosenObj == null)
                    {
                        for (int i = 0; i < partnerObjects.Count; i++)
                        {
                            var cand = partnerObjects[i];
                            if (cand == null || cand == partnerObj || cand.Dead) continue;
                            TryEvaluateTableCandidate(lot, bot, cand, null, emptyKeys, emptyIds, false, emptyKw, ref chosenObj, ref chosenItem, ref chosenScore);
                        }
                    }
                }
                finally
                {
                    lot.Context.RandomSeed = savedSeed;
                    bot.Thread.TempRegisters = savedTemp;
                    bot.Thread.TempXL = savedTempXL;
                    bot.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
                }

                if (chosenObj != null && chosenItem != null)
                {
                    int nextRetries = NextRouteAttempt(botId);
                    var botPos = bot.Position;
                    _enRouteClaims[botId] = new StationClaim(
                        chosenObj.ObjectID,
                        chosenItem.ID,
                        chosenItem.Param0,
                        simTick,
                        nextRetries,
                        botPos.TileX,
                        botPos.TileY,
                        botPos.Level,
                        simTick);
                    lot.ForwardCommand(new VMNetInteractionCmd
                    {
                        ActorUID = botId,
                        CalleeID = chosenObj.ObjectID,
                        Interaction = chosenItem.ID,
                        Param0 = chosenItem.Param0,
                        Global = chosenItem.Global,
                    });
                    LOG.Info("CoopBotCoordinator (Nightclub): dispatched partner bot '{0}' (id={1}, group={2}) -> obj {3} '{4}'.",
                        bot.Name, botId, targetGroupId, chosenObj.ObjectID, chosenItem.Name ?? "?");
                }
            }
        }

        private void TickNightclub(VM lot, long simTick)
        {
            var ctrl = lot.EODHost?.GetFirstHandler<VMEODNightclubControllerPlugin>();
            if (ctrl == null || !ctrl.RoundActive)
            {
                _ncWasRoundActive = false;
                _ncLastDancePattern = -1;
                return;
            }

            if (!_ncWasRoundActive)
            {
                _ncWasRoundActive = true;
                _ncCycleStep = 0;
                _ncLastDancePattern = -1;
                _ncNextActionTick = simTick + 45;
            }

            if (simTick < _ncNextActionTick)
                return;

            foreach (var botId in _assignedBots)
            {
                var bot = lot.GetAvatarByPersist(botId);
                if (bot == null || bot.Dead || bot.KillTimeout != -1)
                    continue;
                if (!lot.EODHost.AvatarToEOD.TryGetValue(bot.ObjectID, out var botServer) || botServer == null)
                    continue;

                if (botServer.Handler is VMEODDJStationPlugin djPlugin)
                {
                    bool allMatch = NightclubBotHelper.TryChooseNextDJButton(
                        djPlugin.Patterns,
                        ctrl.CurrentWinningDJPattern,
                        varyForFreshness: false,
                        _ncCycleStep,
                        out string payload);

                    if (allMatch)
                    {
                        _ncNextActionTick = simTick + 45;
                    }
                    else
                    {
                        NightclubBotHelper.TryChooseNextDJButton(
                            djPlugin.Patterns,
                            ctrl.CurrentWinningDJPattern,
                            varyForFreshness: true,
                            _ncCycleStep++,
                            out payload);
                        _ncNextActionTick = simTick + 165;
                    }

                    if (!string.IsNullOrEmpty(payload))
                    {
                        lot.EODHost.Deliver(new VMNetEODMessageCmd
                        {
                            PluginID = PLUGIN_NC_DJ,
                            ActorUID = bot.PersistID,
                            Binary = false,
                            EventName = "press_button",
                            TextData = payload,
                            Verified = true,
                        }, bot);
                        LOG.Info("CoopBotCoordinator (Nightclub DJ): bot '{0}' pressed '{1}'.", bot.Name, payload);
                    }
                }
                else if (botServer.Handler is VMEODDancePlatformPlugin dancePlugin)
                {
                    if (NightclubBotHelper.ChooseNextDanceButton(
                        ctrl.CurrentWinningDancePatterns,
                        dancePlugin.CorrectDances,
                        _ncLastDancePattern,
                        out int chosenPattern,
                        out string payload))
                    {
                        _ncLastDancePattern = chosenPattern;
                        _ncNextActionTick = simTick + 105;
                        lot.EODHost.Deliver(new VMNetEODMessageCmd
                        {
                            PluginID = PLUGIN_NC_DANCER,
                            ActorUID = bot.PersistID,
                            Binary = false,
                            EventName = "press_button",
                            TextData = payload,
                            Verified = true,
                        }, bot);
                        LOG.Info("CoopBotCoordinator (Nightclub Dancer): bot '{0}' picked dance pattern {1} (cmd='{2}').",
                            bot.Name, chosenPattern, payload);
                    }
                }
            }
        }

        private static List<ushort> CollectTableActionUids(VMAvatar bot, HashSet<short> tableObjIds)
        {
            var uids = new HashSet<ushort>();
            var thread = bot?.Thread;
            if (thread == null)
                return new List<ushort>();

            var active = thread.ActiveAction;
            if (active != null
                && active.Mode != VMQueueMode.Idle
                && active.Priority > (short)VMQueuePriority.Idle
                && (tableObjIds == null || tableObjIds.Count == 0 || (active.Callee != null && tableObjIds.Contains(active.Callee.ObjectID))))
            {
                uids.Add(active.UID);
            }

            var queue = thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q != null
                    && q.Mode != VMQueueMode.Idle
                    && q.Priority > (short)VMQueuePriority.Idle
                    && (tableObjIds == null || tableObjIds.Count == 0 || (q.Callee != null && tableObjIds.Contains(q.Callee.ObjectID))))
                {
                    uids.Add(q.UID);
                }
            }

            return uids.ToList();
        }

        private static bool IsQueuedOrActiveForAny(VMAvatar bot, HashSet<short> objIds)
        {
            var thread = bot?.Thread;
            if (thread == null) return false;
            if (thread.EODConnection != null) return true;

            var active = thread.ActiveAction;
            if (active?.Callee != null && objIds.Contains(active.Callee.ObjectID))
                return true;

            var queue = thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q?.Callee != null && objIds.Contains(q.Callee.ObjectID))
                    return true;
            }
            return false;
        }

        public void EndSession(VM lot, Action<uint> onBotReleased)
        {
            var bots = _assignedBots.ToList();
            uint oldPlugin = _pluginId;
            short oldTable = _tableObjId;
            short oldInvoker = _humanInvokerObjId;
            short oldPartner = _nightclubPartnerObjId;

            Reset();

            if (lot == null || bots.Count == 0)
                return;

            var tableObjIds = new HashSet<short>();
            void AddObjGroup(short objId)
            {
                var obj = objId != 0 ? lot.GetObjectById(objId) : null;
                if (obj == null) return;
                tableObjIds.Add(obj.ObjectID);
                if (obj.MultitileGroup?.Objects != null)
                {
                    for (int i = 0; i < obj.MultitileGroup.Objects.Count; i++)
                        tableObjIds.Add(obj.MultitileGroup.Objects[i].ObjectID);
                }
            }
            AddObjGroup(oldTable);
            AddObjGroup(oldInvoker);
            AddObjGroup(oldPartner);

            for (int i = 0; i < bots.Count; i++)
            {
                uint botId = bots[i];
                var bot = lot.GetAvatarByPersist(botId);
                if (bot != null)
                {
                    try
                    {
                        lot.EODHost?.ForceDisconnect(bot);
                    }
                    catch (Exception ex)
                    {
                        LOG.Warn(ex, "CoopBotCoordinator: failed to ForceDisconnect bot {0} from plugin 0x{1:X8}.", botId, oldPlugin);
                    }

                    if (bot.Thread != null)
                    {
                        var toCancel = CollectTableActionUids(bot, tableObjIds);
                        for (int j = 0; j < toCancel.Count; j++)
                        {
                            lot.ForwardCommand(new VMNetInteractionCancelCmd
                            {
                                ActorUID = botId,
                                ActionUID = toCancel[j],
                            });
                        }
                    }
                }

                onBotReleased?.Invoke(botId);
            }

            LOG.Info("CoopBotCoordinator: ended session for plugin 0x{0:X8} (released {1} bot(s)).", oldPlugin, bots.Count);
        }

        public void Reset()
        {
            _activeServer = null;
            _lastTeleportStepTick = 0;
            _aheadDestinationId = 0;
            _tableObjId = 0;
            _humanInvokerObjId = 0;
            _pluginId = 0;
            _requiredBots = 0;
            _humanUid = 0;
            _assignedBots.Clear();
            ClearAllRoutes();
            _paperChaseSolver.Reset();
            _lastPaperChaseRoundId = -1;
            _lastPaperChaseGuessSeq = -1;
            _paperChaseBotSchedule.Clear();
            _paperChaseHumanPickedTick = -1;
            _lastPizzaRoundId = -1;
            _pizzaBotSchedule.Clear();
            _pizzaHumanPickedTick = -1;
            _lastMazeRoundId = -1;
            _mazeNextMoveTick = 0;
            _mazeNextGuideTick = 0;
            _lastMazeGuideRow = -1;
            _lastMazeGuideCol = -1;
            _lastMazeGuideSteps = -1;
            _mazeHumanDirQueue.Clear();
            _mazeAutoResumeTick = 0;
            _mazeNextManualMoveTick = 0;
            _lastBandSeqGen = -1;
            _lastBandNoteIndex = -1;
            _bandNextNoteTick = 0;
            _bandHumanVotedTick = -1;
            _bandVoteSchedule.Clear();
            _nightclubPartnerObjId = 0;
            _ncNextActionTick = 0;
            _ncCycleStep = 0;
            _ncLastDancePattern = -1;
            _ncWasRoundActive = false;
        }
    }
}
