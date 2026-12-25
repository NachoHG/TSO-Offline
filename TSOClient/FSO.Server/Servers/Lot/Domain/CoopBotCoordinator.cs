using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using FSO.SimAntics.NetPlay.EODs;
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.Model.Commands;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Orchestrates SoloOffline cooperative EOD sessions for Code Cracker (Paper Chase)
    /// and Pizza Maker using real VMEODHost clients and native .iff animations.
    /// </summary>
    internal sealed class CoopBotCoordinator
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        public const uint PLUGIN_PAPER_CHASE = 0xca418206;
        public const uint PLUGIN_PIZZA_MAKER = 0xea47ae39;

        private const int REQUIRED_BOTS_PAPER_CHASE = 2;
        private const int REQUIRED_BOTS_PIZZA_MAKER = 3;

        private const long ROUTE_RETRY_WAIT_TICKS = 900; // 30 s at 1x before cancelling a stalled walk
        private const int MAX_ROUTE_RETRIES = 3;
        private const long TEMP_SPAWN_THROTTLE_TICKS = 45;

        private readonly struct StationClaim
        {
            public readonly short CalleeId;
            public readonly byte Interaction;
            public readonly short Param0;
            public readonly long DispatchTick;
            public readonly int Retries;

            public StationClaim(short calleeId, byte interaction, short param0, long dispatchTick, int retries)
            {
                CalleeId = calleeId;
                Interaction = interaction;
                Param0 = param0;
                DispatchTick = dispatchTick;
                Retries = retries;
            }
        }

        private VMEODServer _activeServer;
        private short _tableObjId;
        private uint _pluginId;
        private int _requiredBots;
        private uint _humanUid;
        private long _lastTempSpawnRequestTick = -TEMP_SPAWN_THROTTLE_TICKS;

        private readonly HashSet<uint> _assignedBots = new();
        private readonly Dictionary<uint, StationClaim> _enRouteClaims = new();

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

        public bool HasActiveSession => _activeServer != null;
        public uint ActivePluginId => _pluginId;
        public int RequiredBots => _requiredBots;
        public int AssignedBotCount => _assignedBots.Count;

        public bool IsCoopBot(uint persistId)
        {
            return persistId != 0 && _assignedBots.Contains(persistId);
        }

        public static bool IsSupportedCoopPlugin(uint pluginId)
        {
            return pluginId == PLUGIN_PAPER_CHASE || pluginId == PLUGIN_PIZZA_MAKER;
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
            RouteAssignedBotsToStations(lot, server, simTick);

            // 5. Play the active EOD game.
            if (_pluginId == PLUGIN_PAPER_CHASE && server.Handler is VMEODPaperChasePlugin paperChase)
            {
                TickPaperChase(lot, paperChase, simTick);
            }
            else if (_pluginId == PLUGIN_PIZZA_MAKER && server.Handler is VMEODPizzaMakerPlugin pizzaMaker)
            {
                TickPizzaMaker(lot, pizzaMaker, simTick);
            }
        }

        private void StartSession(VMEODServer server, uint humanUid, long simTick)
        {
            _activeServer = server;
            _tableObjId = server.Object.ObjectID;
            _pluginId = server.PluginID;
            _requiredBots = server.PluginID == PLUGIN_PAPER_CHASE ? REQUIRED_BOTS_PAPER_CHASE : REQUIRED_BOTS_PIZZA_MAKER;
            _humanUid = humanUid;
            _lastTempSpawnRequestTick = simTick - TEMP_SPAWN_THROTTLE_TICKS;

            _assignedBots.Clear();
            _enRouteClaims.Clear();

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

            LOG.Info("CoopBotCoordinator: started session for plugin 0x{0:X8} on table {1} (human={2}, needBots={3}).",
                _pluginId, _tableObjId, _humanUid, _requiredBots);
        }

        private void RouteAssignedBotsToStations(VM lot, VMEODServer server, long simTick)
        {
            var tableObj = server.Object;
            if (tableObj == null || tableObj.Dead)
                return;

            var tableObjects = (tableObj.MultitileGroup?.Objects != null && tableObj.MultitileGroup.Objects.Count > 0)
                ? tableObj.MultitileGroup.Objects
                : new List<VMEntity> { tableObj };

            var tableObjIds = new HashSet<short>();
            var leaders = new List<VMEntity>();
            var seenLeaderIds = new HashSet<short>();

            for (int i = 0; i < tableObjects.Count; i++)
            {
                var tile = tableObjects[i];
                if (tile == null || tile.Dead) continue;
                tableObjIds.Add(tile.ObjectID);

                var leader = tile.MultitileGroup?.GetInteractionGroupLeader(tile) ?? tile;
                if (leader != null && !leader.Dead && seenLeaderIds.Add(leader.ObjectID))
                {
                    leaders.Add(leader);
                    tableObjIds.Add(leader.ObjectID);
                }
            }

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
                    _enRouteClaims.Remove(botId);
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
                    if (_enRouteClaims.TryGetValue(botId, out var existingClaim)
                        && (simTick - existingClaim.DispatchTick) >= ROUTE_RETRY_WAIT_TICKS)
                    {
                        var staleActions = bot.Thread.Queue
                            .Where(q => q != null
                                && q.Mode != VMQueueMode.Idle
                                && q.Priority > (short)VMQueuePriority.Idle
                                && q.Callee != null
                                && tableObjIds.Contains(q.Callee.ObjectID))
                            .Select(q => q.UID)
                            .ToList();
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
                        LOG.Info("CoopBotCoordinator: cancelled stalled table route for bot '{0}' (id={1}) after {2} ticks.",
                            bot.Name, botId, simTick - existingClaim.DispatchTick);
                    }
                    continue;
                }

                if (_enRouteClaims.TryGetValue(botId, out var claim))
                {
                    claimedKeys.Remove((claim.CalleeId, claim.Interaction, claim.Param0));
                    claimedInteractionIds.Remove((claim.Interaction, claim.Param0));
                    if (claim.Retries >= MAX_ROUTE_RETRIES && (simTick - claim.DispatchTick) < ROUTE_RETRY_WAIT_TICKS)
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
                    for (int i = 0; i < tableObjects.Count; i++)
                    {
                        var candidate = tableObjects[i];
                        if (candidate == null || candidate.Dead || candidate.Position == LotTilePos.OUT_OF_WORLD)
                            continue;

                        var leader = candidate.MultitileGroup?.GetInteractionGroupLeader(candidate) ?? candidate;
                        if (leader == null || leader.Dead)
                            continue;

                        // Check both leader and individual tile when single-tile or tile-owned TTAB exists.
                        // Both Paper Chase and Pizza Maker let all players invoke on the same leader object,
                        // distinguished by slot keyword/interaction ID.
                        bool isSharedLeaderTable = server.PluginID == PLUGIN_PAPER_CHASE || server.PluginID == PLUGIN_PIZZA_MAKER;
                        TryEvaluateTableCandidate(lot, bot, candidate, isSharedLeaderTable ? null : usedInvokers, claimedKeys, claimedInteractionIds, isSharedLeaderTable, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
                        if (leader != candidate)
                            TryEvaluateTableCandidate(lot, bot, leader, isSharedLeaderTable ? null : usedInvokers, claimedKeys, claimedInteractionIds, isSharedLeaderTable, occupiedSlotKeywords, ref chosenObj, ref chosenItem, ref chosenScore);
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
                    int nextRetries = _enRouteClaims.TryGetValue(botId, out var prev) ? prev.Retries + 1 : 1;
                    _enRouteClaims[botId] = new StationClaim(chosenObj.ObjectID, chosenItem.ID, chosenItem.Param0, simTick, nextRetries);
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

                string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                if (string.IsNullOrEmpty(norm))
                    continue;
                if (NpcAutonomyBrain.IsPassiveDecorInteraction(norm))
                    continue;
                if (norm.Contains("sell") || norm.Contains("buy") || norm.Contains("delete")
                    || norm.Contains("repair") || norm.Contains("clean") || norm.Contains("restock")
                    || norm.Contains("learn") || norm.Contains("info") || norm.Contains("help")
                    || norm.Contains("tutorial") || norm.Contains("how to")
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
                if (slotOccupied)
                    continue;

                int score = 10;
                if (norm.Contains("play") || norm.Contains("join") || norm.Contains("work")
                    || norm.Contains("bake") || norm.Contains("cook") || norm.Contains("make")
                    || norm.Contains("decode") || norm.Contains("crack") || norm.Contains("body")
                    || norm.Contains("mech") || norm.Contains("logic") || norm.Contains("charisma")
                    || norm.Contains("station") || norm.Contains("#1") || norm.Contains("#2"))
                {
                    score = 50;
                }

                if (slotIdClaimed)
                    score -= 35;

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

            Reset();

            if (lot == null || bots.Count == 0)
                return;

            var tableObj = oldTable != 0 ? lot.GetObjectById(oldTable) : null;
            var tableObjIds = new HashSet<short>();
            if (tableObj != null)
            {
                tableObjIds.Add(tableObj.ObjectID);
                if (tableObj.MultitileGroup?.Objects != null)
                {
                    for (int i = 0; i < tableObj.MultitileGroup.Objects.Count; i++)
                        tableObjIds.Add(tableObj.MultitileGroup.Objects[i].ObjectID);
                }
            }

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
                        var toCancel = bot.Thread.Queue
                            .Where(q => q != null
                                && q.Mode != VMQueueMode.Idle
                                && q.Priority > (short)VMQueuePriority.Idle
                                && (tableObjIds.Count == 0 || (q.Callee != null && tableObjIds.Contains(q.Callee.ObjectID))))
                            .Select(q => q.UID)
                            .ToList();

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
            _tableObjId = 0;
            _pluginId = 0;
            _requiredBots = 0;
            _humanUid = 0;
            _assignedBots.Clear();
            _enRouteClaims.Clear();
            _paperChaseSolver.Reset();
            _lastPaperChaseRoundId = -1;
            _lastPaperChaseGuessSeq = -1;
            _paperChaseBotSchedule.Clear();
            _paperChaseHumanPickedTick = -1;
            _lastPizzaRoundId = -1;
            _pizzaBotSchedule.Clear();
            _pizzaHumanPickedTick = -1;
        }
    }
}
