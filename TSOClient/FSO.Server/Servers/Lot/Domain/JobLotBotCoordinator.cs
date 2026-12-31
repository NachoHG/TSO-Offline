using FSO.LotView.Model;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Entities;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model.Commands;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Runs the shift of the cooperative bots on JobLots without an EOD plugin. For now that is the Robot Factory: clock in
    /// during the intermission, activate stations, and diagnose, fetch tools and repair. The nightclub stays in CoopBotCoordinator.
    /// It reads object attributes and only sends ordinary commands, so it never touches the VM's random seed or registers.
    /// </summary>
    internal sealed class JobLotBotCoordinator
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        public const uint GUID_FACTORY_CONTROLLER = 0x34040B89;
        private static readonly HashSet<uint> StationGuids = [0x427CCF2D, 0x1A94CF80, 0x2C144390];
        private static readonly HashSet<uint> RobotGuids = [0x396C3CC2, 0x97BDAA20, 0xB76CE813];
        private const string BELT_IFF = "oj-conveyertiles.iff";
        private const string TOOL_IFF = "oj-toolstations.iff";

        // Controller attributes
        private const int CTRL_ROBOTS_COMPLETED = 0;
        private const int CTRL_STATE = 4;
        private const int CTRL_SECONDS_PER_ROBOT = 7;
        private const int CTRL_START_TILE = 14;
        // Station attributes
        private const int STATION_SECONDS_ACTIVE = 0;
        private const int STATION_TOOL_1 = 1;
        private const int STATION_DIAGNOSER = 2;
        private const int STATION_TOOL_2 = 4;
        private const int STATION_TOOL_3 = 5;
        private const int STATION_BROKEN = 6;
        // Robot attributes
        private const int ROBOT_TILE = 0;
        private const int ROBOT_WAITING = 6;
        // Worker attributes
        private const int AVATAR_HELD_TOOL = 8;

        // Interactions (TTA index)
        private const ushort INTERACTION_ACTIVATE = 0;
        private const ushort INTERACTION_DIAGNOSE = 1;
        private const ushort INTERACTION_REPAIR = 2;
        private const ushort INTERACTION_GET_TOOL = 0;
        private const ushort INTERACTION_RUN_HERE = 4;

        // Tool given by each "Get ..." tree of oj-toolstations.iff. Number 4 is the joke fish, which repairs nothing.
        private static readonly Dictionary<ushort, int> ToolByActionTree = new()
        {
            [4097] = 1,  // Wrench
            [4100] = 2,  // Screwdriver
            [4099] = 3,  // Steam Canister
            [4110] = 5,  // Socket Wrench
            [4111] = 6,  // Vacuum Tube
            [4109] = 7,  // Plutonium
            [4106] = 8,  // Hypospanner
            [4108] = 9,  // Phonic Screwdriver
            [4107] = 10, // Nanites
        };

        private const int DECISION_INTERVAL_TICKS = 10;
        private const int PAUSE_BETWEEN_ACTIONS_TICKS = 30;
        private const int CLOCK_IN_RETRY_TICKS = 90;
        private const int UNREACHABLE_TICKS = 300;
        private const int HUMAN_TOOL_GRACE_TICKS = 30 * 20;
        internal const int ACTION_MAX_TICKS = 1800;
        private const int CLOCK_IN_REMINDER_SECONDS = 20;
        public const string CLOCK_IN_REMINDER = "¡Entra ya, que empieza el turno!";

        private sealed class BotState
        {
            public FactoryActionKind Order;
            public short TargetId;
            public int Tool;
            public long DispatchTick;
            public LotTilePos LastPosition;
            public long LastMovedTick;
            public bool Arrived;
            public long NextOrderTick;
        }

        private readonly Dictionary<uint, BotState> _bots = new();
        private readonly Dictionary<(uint WorkerId, short TargetId), long> _unreachableUntilTick = new();
        private readonly Dictionary<short, long> _faultSinceTick = new();
        private readonly Dictionary<short, long> _robotWaitingSinceTick = new();
        private readonly Dictionary<uint, (int Tool, long SinceTick)> _humanTools = new();
        private readonly Random _rng = new();

        private VMEntity _controller;
        private List<VMEntity> _stations = [];
        private List<(VMEntity Object, int Tool)> _tools = [];
        private Dictionary<(int X, int Y), int> _belt = new();
        private List<LotTilePos> _waitTiles = [];
        private long _lastDecisionTick = long.MinValue / 2;
        private bool _remindedToClockIn;

        public int ActiveOrderCount => _bots.Values.Count(b => b.Order != FactoryActionKind.None);
        public bool IsRoundActive => State == FactoryState.Round;
        internal int RobotsCompleted => _controller?.GetAttribute(CTRL_ROBOTS_COMPLETED) ?? 0;
        internal int BeltLength => _belt.Count;
        internal IReadOnlyList<LotTilePos> WaitTiles => _waitTiles;
        internal bool TryGetOrder(uint botId, out FactoryActionKind kind, out short targetId)
        {
            bool found = _bots.TryGetValue(botId, out var bot) && bot.Order != FactoryActionKind.None;
            kind = found ? bot.Order : FactoryActionKind.None;
            targetId = found ? bot.TargetId : (short)0;
            return found;
        }

        private enum FactoryState { Closed = 0, Intermission = 1, Round = 2 }
        private FactoryState State => _controller == null || _controller.Dead
            ? FactoryState.Closed
            : (FactoryState)_controller.GetAttribute(CTRL_STATE);

        /// <summary>Finds the fixed objects of the factory. False until the lot has loaded them.</summary>
        public bool TryAttach(VM lot)
        {
            if (_controller != null && !_controller.Dead && lot.GetObjectById(_controller.ObjectID) == _controller)
                return true;

            Reset();
            _controller = lot.Entities.FirstOrDefault(e => GetGuid(e) == GUID_FACTORY_CONTROLLER && !e.Dead);
            if (_controller == null) return false;

            _stations = lot.Entities.Where(e => StationGuids.Contains(GetGuid(e)) && !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD).ToList();
            _tools = lot.Entities
                .Where(e => IsFromFile(e, TOOL_IFF) && !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD)
                .Select(e => (e, GetToolOfStation(e)))
                .Where(t => t.Item2 > 0)
                .ToList();

            var beltTiles = lot.Entities
                .Where(e => (IsFromFile(e, BELT_IFF) || StationGuids.Contains(GetGuid(e))) && e.Position != LotTilePos.OUT_OF_WORLD)
                .Select(e => ((int)e.Position.TileX, (int)e.Position.TileY))
                .ToHashSet();
            var start = lot.GetObjectById(_controller.GetAttribute(CTRL_START_TILE));
            if (start == null || start.Position == LotTilePos.OUT_OF_WORLD || _stations.Count == 0)
            {
                _controller = null; // its Main tree fills in the start tile a moment after loading
                return false;
            }
            _belt = RobotFactoryBotPlanner.TraceBelt((start.Position.TileX, start.Position.TileY), beltTiles);
            _waitTiles = FindWaitTiles(lot, beltTiles);
            return true;
        }

        /// <summary>
        /// Factory workers can only clock in during the intermission. Bots are worth sending then, or when the round is
        /// about to end.
        /// </summary>
        public bool IsArrivalWindow(VM lot)
        {
            return State == FactoryState.Intermission
                || (State == FactoryState.Round && GetSecondsRemaining(lot) <= 30);
        }

        public bool IsShiftOver(VM lot)
        {
            return State == FactoryState.Closed && lot.TSOState.JobUI?.Mode == VMTSOJobMode.AfterWork;
        }

        public static bool IsClockedIn(VMAvatar avatar)
        {
            return (avatar.GetPersonData(VMPersonDataVariable.OnlineJobStatusFlags) & JobLotPolicy.WORKER_CLOCKED_IN_FLAG) != 0;
        }

        public static bool IsKilled(VMAvatar avatar)
        {
            return avatar.Dead || avatar.GetPersonData(VMPersonDataVariable.IsGhost) > 0;
        }

        public void Tick(VM lot, IReadOnlyList<VMAvatar> humans, IReadOnlyList<VMAvatar> bots, long simTick, Action<uint, string> sendChatBubble)
        {
            if (simTick - _lastDecisionTick < DECISION_INTERVAL_TICKS) return;
            _lastDecisionTick = simTick;

            foreach (uint gone in _bots.Keys.Where(id => bots.All(b => b.PersistID != id)).ToList())
                ForgetBot(gone);
            foreach (var key in _unreachableUntilTick.Where(p => simTick >= p.Value).Select(p => p.Key).ToList())
                _unreachableUntilTick.Remove(key);

            if (State != FactoryState.Round)
            {
                foreach (var state in _bots.Values) state.Order = FactoryActionKind.None;
                _faultSinceTick.Clear();
                _robotWaitingSinceTick.Clear();
                if (State == FactoryState.Intermission)
                {
                    foreach (var bot in bots) TryClockIn(lot, bot, simTick);
                    RemindHumansToClockIn(lot, humans, bots, sendChatBubble);
                }
                return;
            }
            _remindedToClockIn = false;

            var workers = bots.Where(IsClockedIn).ToList();
            if (workers.Count == 0) return;

            foreach (var bot in workers) UpdateOrder(lot, bot, simTick);
            var snapshot = BuildSnapshot(lot, humans, workers, simTick);
            CancelObsoleteOrders(lot, snapshot, workers, simTick);

            foreach (var decision in RobotFactoryBotPlanner.Plan(snapshot))
                Dispatch(lot, workers.First(b => b.PersistID == decision.WorkerId), decision, simTick);
        }

        public void ForgetBot(uint botId)
        {
            _bots.Remove(botId);
            foreach (var key in _unreachableUntilTick.Keys.Where(k => k.WorkerId == botId).ToList())
                _unreachableUntilTick.Remove(key);
        }

        /// <summary>Stops the bots, drops every reservation and forgets the lot.</summary>
        public void EndSession(VM lot)
        {
            foreach (uint id in _bots.Keys.ToList())
            {
                var bot = lot?.GetAvatarByPersist(id);
                if (bot != null && !bot.Dead) CancelActions(lot, bot);
            }
            Reset();
        }

        public void Reset()
        {
            _bots.Clear();
            _unreachableUntilTick.Clear();
            _faultSinceTick.Clear();
            _robotWaitingSinceTick.Clear();
            _humanTools.Clear();
            _controller = null;
            _stations = [];
            _tools = [];
            _belt = new();
            _waitTiles = [];
            _lastDecisionTick = long.MinValue / 2;
            _remindedToClockIn = false;
        }

        private BotState GetState(VMAvatar bot)
        {
            if (!_bots.TryGetValue(bot.PersistID, out var state))
                _bots[bot.PersistID] = state = new BotState();
            return state;
        }

        /// <summary>Crossing the front door during the intermission is what clocks a worker in.</summary>
        private void TryClockIn(VM lot, VMAvatar bot, long simTick)
        {
            var state = GetState(bot);
            if (simTick < state.NextOrderTick || !NpcAutonomyBrain.IsAvatarIdle(bot)) return;
            if (IsClockedIn(bot)) return;

            state.NextOrderTick = simTick + CLOCK_IN_RETRY_TICKS;
            if (_waitTiles.Count > 0)
                GoTo(lot, bot, _waitTiles[_rng.Next(_waitTiles.Count)]);
        }

        private void RemindHumansToClockIn(VM lot, IReadOnlyList<VMAvatar> humans, IReadOnlyList<VMAvatar> bots, Action<uint, string> sendChatBubble)
        {
            if (_remindedToClockIn || GetSecondsRemaining(lot) is not (> 0 and <= CLOCK_IN_REMINDER_SECONDS)) return;
            var speaker = bots.FirstOrDefault(IsClockedIn);
            if (speaker == null || humans.All(IsClockedIn)) return;
            _remindedToClockIn = true;
            sendChatBubble?.Invoke(speaker.PersistID, CLOCK_IN_REMINDER);
        }

        private void UpdateOrder(VM lot, VMAvatar bot, long simTick)
        {
            var state = GetState(bot);
            if (state.Order == FactoryActionKind.None) return;

            if (bot.Position != state.LastPosition)
            {
                state.LastPosition = bot.Position;
                state.LastMovedTick = simTick;
            }
            var target = lot.GetObjectById(state.TargetId);
            if (target != null && IsNextTo(bot, target)) state.Arrived = true;

            // The command runs on the tick after it was sent, so an empty queue only means "finished" from then on.
            if (simTick > state.DispatchTick + 2 && NpcAutonomyBrain.IsAvatarIdle(bot))
            {
                if (!state.Arrived) MarkUnreachable(bot, state, simTick);
                FinishOrder(state, simTick);
                return;
            }

            bool stuck = state.Arrived
                ? simTick - state.DispatchTick >= ACTION_MAX_TICKS
                : CoopBotCoordinator.IsRouteStalled(simTick, state.DispatchTick, state.LastMovedTick);
            if (stuck)
            {
                LOG.Info("JobLotBotCoordinator: bot '{0}' got stuck on {1} (obj {2}); cancelling.", bot.Name, state.Order, state.TargetId);
                CancelActions(lot, bot);
                MarkUnreachable(bot, state, simTick);
                FinishOrder(state, simTick);
            }
        }

        private static void FinishOrder(BotState state, long simTick)
        {
            state.Order = FactoryActionKind.None;
            state.NextOrderTick = simTick + PAUSE_BETWEEN_ACTIONS_TICKS;
        }

        private void MarkUnreachable(VMAvatar bot, BotState state, long simTick)
        {
            if (state.TargetId != 0)
                _unreachableUntilTick[(bot.PersistID, state.TargetId)] = simTick + UNREACHABLE_TICKS;
        }

        private void CancelObsoleteOrders(VM lot, FactorySnapshot snapshot, List<VMAvatar> workers, long simTick)
        {
            foreach (var bot in workers)
            {
                var state = GetState(bot);
                if (state.Order == FactoryActionKind.None || state.Arrived) continue; // already using it: let it finish
                var worker = snapshot.Workers.Find(w => w.Id == bot.PersistID);
                if (!RobotFactoryBotPlanner.IsOrderObsolete(snapshot, worker)) continue;

                CancelActions(lot, bot);
                FinishOrder(state, simTick);
                worker.Order = FactoryActionKind.None;
                worker.Idle = false; // the cancellation has not run yet
            }
        }

        private FactorySnapshot BuildSnapshot(VM lot, IReadOnlyList<VMAvatar> humans, List<VMAvatar> workers, long simTick)
        {
            var humanTargets = CollectTargets(humans);
            var snapshot = new FactorySnapshot
            {
                TicksToNextRobot = GetTicksToNextRobot(lot),
                Unreachable = [.. _unreachableUntilTick.Keys],
            };

            foreach (var station in _stations)
            {
                bool broken = station.GetAttribute(STATION_BROKEN) != 0;
                bool humanClaimed = humanTargets.Contains(station.ObjectID);
                if (!broken) _faultSinceTick.Remove(station.ObjectID);
                else if (humanClaimed || !_faultSinceTick.ContainsKey(station.ObjectID)) _faultSinceTick[station.ObjectID] = simTick;

                snapshot.Stations.Add(new FactoryStation
                {
                    Id = station.ObjectID,
                    BeltIndex = GetBeltIndex(station),
                    TileX = station.Position.TileX,
                    TileY = station.Position.TileY,
                    SecondsActive = station.GetAttribute(STATION_SECONDS_ACTIVE),
                    Broken = broken,
                    Diagnosed = station.GetAttribute(STATION_DIAGNOSER) > 0,
                    PendingTools = [station.GetAttribute(STATION_TOOL_1), station.GetAttribute(STATION_TOOL_2), station.GetAttribute(STATION_TOOL_3)],
                    HumanClaimed = humanClaimed,
                    FaultAgeTicks = broken ? simTick - _faultSinceTick[station.ObjectID] : 0,
                });
            }

            foreach (var (tool, number) in _tools)
            {
                snapshot.Tools.Add(new FactoryToolStation
                {
                    Id = tool.ObjectID,
                    Tool = number,
                    TileX = tool.Position.TileX,
                    TileY = tool.Position.TileY,
                    HumanClaimed = humanTargets.Contains(tool.ObjectID),
                });
            }

            foreach (var entity in lot.Entities)
            {
                if (entity.Dead || !RobotGuids.Contains(GetGuid(entity))) continue;
                bool waiting = entity.GetAttribute(ROBOT_WAITING) != 0;
                if (!waiting) _robotWaitingSinceTick.Remove(entity.ObjectID);
                else _robotWaitingSinceTick.TryAdd(entity.ObjectID, simTick);

                var tile = lot.GetObjectById(entity.GetAttribute(ROBOT_TILE));
                if (tile != null)
                    snapshot.Robots.Add(new FactoryRobot(GetBeltIndex(tile), waiting ? (int)(simTick - _robotWaitingSinceTick[entity.ObjectID]) : -1));
            }

            foreach (var human in humans)
            {
                var worker = CreateWorker(human, isHuman: true);
                if (!_humanTools.TryGetValue(worker.Id, out var held) || held.Tool != worker.HeldTool)
                    _humanTools[worker.Id] = held = (worker.HeldTool, simTick);
                worker.DeliversTool = simTick - held.SinceTick < HUMAN_TOOL_GRACE_TICKS;
                snapshot.Workers.Add(worker);
            }
            foreach (var bot in workers)
            {
                var state = GetState(bot);
                var worker = CreateWorker(bot, isHuman: false);
                worker.Idle = state.Order == FactoryActionKind.None && simTick >= state.NextOrderTick && NpcAutonomyBrain.IsAvatarIdle(bot);
                worker.Order = state.Order;
                worker.OrderTargetId = state.TargetId;
                worker.OrderTool = state.Tool;
                snapshot.Workers.Add(worker);
            }
            return snapshot;
        }

        private FactoryWorker CreateWorker(VMAvatar avatar, bool isHuman)
        {
            return new FactoryWorker
            {
                Id = avatar.PersistID,
                IsHuman = isHuman,
                TileX = avatar.Position.TileX,
                TileY = avatar.Position.TileY,
                OnBelt = _belt.ContainsKey((avatar.Position.TileX, avatar.Position.TileY)),
                HeldTool = avatar.GetAttribute(AVATAR_HELD_TOOL),
            };
        }

        private void Dispatch(VM lot, VMAvatar bot, FactoryDecision decision, long simTick)
        {
            var state = GetState(bot);
            if (decision.Kind == FactoryActionKind.LeaveBelt)
            {
                state.NextOrderTick = simTick + CLOCK_IN_RETRY_TICKS;
                if (_waitTiles.Count > 0)
                    GoTo(lot, bot, _waitTiles.MinBy(t => LotTilePos.Distance(t, bot.Position)));
                return;
            }

            state.Order = decision.Kind;
            state.TargetId = decision.TargetId;
            state.Tool = decision.Tool;
            state.DispatchTick = simTick;
            state.LastMovedTick = simTick;
            state.LastPosition = bot.Position;
            state.Arrived = false;
            lot.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = bot.PersistID,
                CalleeID = decision.TargetId,
                Interaction = decision.Kind switch
                {
                    FactoryActionKind.Diagnose => INTERACTION_DIAGNOSE,
                    FactoryActionKind.Repair => INTERACTION_REPAIR,
                    FactoryActionKind.GetTool => INTERACTION_GET_TOOL,
                    _ => INTERACTION_ACTIVATE,
                },
            });
            LOG.Debug("JobLotBotCoordinator: bot '{0}' -> {1} on obj {2} (tool {3}).", bot.Name, decision.Kind, decision.TargetId, decision.Tool);
        }

        private static void GoTo(VM lot, VMAvatar bot, LotTilePos tile)
        {
            lot.ForwardCommand(new VMNetGotoCmd
            {
                ActorUID = bot.PersistID,
                Interaction = INTERACTION_RUN_HERE,
                x = tile.x,
                y = tile.y,
                level = tile.Level,
            });
        }

        private static void CancelActions(VM lot, VMAvatar bot)
        {
            if (bot.Thread == null) return;
            foreach (var action in bot.Thread.Queue)
            {
                if (action == null || action.Mode == VMQueueMode.Idle || action.Priority <= (short)VMQueuePriority.Idle) continue;
                lot.ForwardCommand(new VMNetInteractionCancelCmd { ActorUID = bot.PersistID, ActionUID = action.UID });
            }
        }

        private static HashSet<short> CollectTargets(IEnumerable<VMAvatar> avatars)
        {
            var targets = new HashSet<short>();
            foreach (var avatar in avatars)
            {
                if (avatar.Thread == null) continue;
                foreach (var action in avatar.Thread.Queue)
                {
                    if (action?.Callee != null && action.Callee != avatar) targets.Add(action.Callee.ObjectID);
                }
            }
            return targets;
        }

        private int GetTicksToNextRobot(VM lot)
        {
            int interval = _controller.GetAttribute(CTRL_SECONDS_PER_ROBOT);
            int remaining = GetSecondsRemaining(lot);
            if (interval <= 0 || remaining <= interval) return -1;
            return remaining % interval * 30;
        }

        private static int GetSecondsRemaining(VM lot)
        {
            var ui = lot.TSOState.JobUI;
            return ui == null ? 0 : ui.Minutes * 60 + ui.Seconds;
        }

        private int GetBeltIndex(VMEntity entity)
        {
            return _belt.TryGetValue((entity.Position.TileX, entity.Position.TileY), out int index) ? index : -1;
        }

        private static bool IsNextTo(VMAvatar avatar, VMEntity target)
        {
            return Math.Abs(avatar.Position.TileX - target.Position.TileX) <= 1
                && Math.Abs(avatar.Position.TileY - target.Position.TileY) <= 1;
        }

        /// <summary>Free floor inside the factory and at least one tile away from the belt, where nobody gets hit by a robot.</summary>
        private List<LotTilePos> FindWaitTiles(VM lot, HashSet<(int X, int Y)> beltTiles)
        {
            const int MARGIN = 3; // some factories only have room to stand between the belt and the front door
            var context = lot.Context;
            var workplaces = _stations.Concat(_tools.Select(t => t.Object)).Select(e => e.Position).ToList();

            // The factory can be split into several rooms: take those with a free spot next to a station or tool.
            var rooms = new HashSet<ushort>();
            foreach (var place in workplaces)
            {
                foreach (var (dx, dy) in new[] { (0, -1), (1, 0), (0, 1), (-1, 0) })
                {
                    var tile = LotTilePos.FromBigTile((short)(place.TileX + dx), (short)(place.TileY + dy), place.Level);
                    ushort room = context.GetRoomAt(tile);
                    if (room < context.RoomInfo.Length && !context.RoomInfo[room].Room.IsOutside) rooms.Add(room);
                }
            }

            var result = new List<LotTilePos>();
            for (int y = workplaces.Min(p => p.TileY) - MARGIN; y <= workplaces.Max(p => p.TileY) + MARGIN; y++)
            {
                for (int x = workplaces.Min(p => p.TileX) - MARGIN; x <= workplaces.Max(p => p.TileX) + MARGIN; x++)
                {
                    bool nearBelt = false;
                    for (int dy = -1; dy <= 1 && !nearBelt; dy++)
                        for (int dx = -1; dx <= 1 && !nearBelt; dx++)
                            nearBelt = beltTiles.Contains((x + dx, y + dy));
                    if (nearBelt) continue;
                    var tile = LotTilePos.FromBigTile((short)x, (short)y, 1);
                    if (!context.IsOutOfBounds(tile) && rooms.Contains(context.GetRoomAt(tile)) && !context.SolidToAvatars(tile).Solid)
                        result.Add(tile);
                }
            }
            return result;
        }

        private static int GetToolOfStation(VMEntity entity)
        {
            var interactions = entity.TreeTable?.InteractionByIndex;
            return interactions != null
                && interactions.TryGetValue(INTERACTION_GET_TOOL, out var interaction)
                && ToolByActionTree.TryGetValue(interaction.ActionFunction, out int tool) ? tool : 0;
        }

        private static uint GetGuid(VMEntity entity)
        {
            return (entity.MasterDefinition ?? entity.Object?.OBJ)?.GUID ?? 0;
        }

        private static bool IsFromFile(VMEntity entity, string file)
        {
            return string.Equals(entity.Object?.Resource?.MainIff?.Filename, file, StringComparison.OrdinalIgnoreCase);
        }
    }
}
