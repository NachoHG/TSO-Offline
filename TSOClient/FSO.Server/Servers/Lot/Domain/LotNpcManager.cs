using FSO.Common.Enum;
using FSO.Server.Database.DA;
using FSO.Server.Database.DA.Avatars;
using FSO.Server.Database.DA.Lots;
using FSO.Server.Database.DA.Relationships;
using FSO.Server.Database.DA.Roommates;
using FSO.Server.Database.DA.Users;
using FSO.Server.Protocol.Gluon.Model;
using FSO.Server.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using NLog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    public class LotNpcManager
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        private const long FIRST_SPAWN_DELAY_TICKS = 450;   // ~15 sim seconds
        private const long NEXT_SPAWN_INTERVAL_TICKS = 1350; // ~45 sim seconds
        private const long REACTIVE_INTERVAL_TICKS = 15;
        private const long NPC_DECISION_COOLDOWN_TICKS = 90;
        private const long JOIN_GRACE_TICKS = 30 * 5;
        private const double BRAIN_EVAL_MIN_REAL_MS = 300.0;

        private sealed class ActiveNpcRecord
        {
            public uint AvatarId;
            public long JoinedSimTick;
            public long PlannedLeaveSimTick;
            public long LastDecisionSimTick;
            public long GraceUntilSimTick;
            public bool LeaveRequested;
        }

        private readonly IDAFactory _daFactory;
        private readonly ILotHost _host;
        private readonly LotServerConfiguration _config;
        private readonly LotContext _context;
        private readonly DbLot _lotPersist;
        private readonly bool _isJobLot;
        private readonly bool _isTransientLot;
        private readonly bool _isUnownedLot;
        private readonly Func<DbAvatar, User, List<DbRelationship>, List<DbJobLevel>, List<DbRoommate>, List<uint>, VMNetAvatarPersistState> _buildStateFromDb;
        private readonly Action<IEnumerable<VMAvatar>, bool> _saveAvatars;
        private readonly Action<Action> _enqueueLotAction;

        private readonly Dictionary<uint, ActiveNpcRecord> _activeNpcs = new();
        private readonly HashSet<uint> _pendingSpawns = new();
        private readonly NpcAutonomyBrain _brain = new();
        private readonly Random _rng = new();

        private long _simTicksElapsed;
        private long _nextSpawnSimTick = FIRST_SPAWN_DELAY_TICKS;
        private long _lastReactiveSimTick;
        private long _lastBrainEvalTimestamp;
        private int _roundRobinIndex;
        private uint? _cachedSystemUserId;

        public LotNpcManager(
            IDAFactory daFactory,
            ILotHost host,
            LotServerConfiguration config,
            LotContext context,
            DbLot lotPersist,
            bool isJobLot,
            bool isTransientLot,
            bool isUnownedLot,
            Func<DbAvatar, User, List<DbRelationship>, List<DbJobLevel>, List<DbRoommate>, List<uint>, VMNetAvatarPersistState> buildStateFromDb,
            Action<IEnumerable<VMAvatar>, bool> saveAvatars,
            Action<Action> enqueueLotAction)
        {
            _daFactory = daFactory;
            _host = host;
            _config = config;
            _context = context;
            _lotPersist = lotPersist;
            _isJobLot = isJobLot;
            _isTransientLot = isTransientLot;
            _isUnownedLot = isUnownedLot;
            _buildStateFromDb = buildStateFromDb;
            _saveAvatars = saveAvatars;
            _enqueueLotAction = enqueueLotAction;
        }

        public bool IsNpc(uint persistId)
        {
            if (persistId == 0) return false;
            lock (_pendingSpawns)
            {
                return _activeNpcs.ContainsKey(persistId) || _pendingSpawns.Contains(persistId);
            }
        }

        private bool IsFeatureEnabled()
        {
            return (_config.Archive?.IsSoloOffline ?? false) &&
                (_config.Archive?.SoloOffline?.EnableNpcNeighbors ?? true);
        }

        private bool CanOperate(int humanClientCount, bool isSpectatorMode)
        {
            if (!IsFeatureEnabled()) return false;
            if (humanClientCount != 1) return false;
            if (isSpectatorMode) return false;
            if (_isJobLot || _isTransientLot || _isUnownedLot || _context.Action.IsCleanup()) return false;
            if (_lotPersist == null || _lotPersist.admit_mode == 3) return false;
            return true;
        }

        private bool IsResidentialLot()
        {
            return _lotPersist.category == LotCategory.residence || _lotPersist.category == LotCategory.none;
        }

        private int GetMaxNpcs()
        {
            var soloCfg = _config.Archive?.SoloOffline;
            if (IsResidentialLot())
                return Math.Clamp(soloCfg?.MaxNpcsOnResidentialLot ?? 2, 0, 8);
            return Math.Clamp(soloCfg?.MaxNpcsOnCommunityLot ?? 4, 0, 8);
        }

        public void Tick(VM lot, int humanClientCount, bool isSpectatorMode, int simTicksAdvanced)
        {
            if (lot == null || lot.Aborting) return;

            if (!CanOperate(humanClientCount, isSpectatorMode))
            {
                if (_activeNpcs.Count > 0)
                    RequestAllLeave(lot);
                return;
            }

            // Freeze all timers and decisions while paused.
            if (lot.SpeedMultiplier <= 0 || simTicksAdvanced <= 0)
                return;

            _simTicksElapsed += simTicksAdvanced;

            // Reconcile active records against live VM avatars.
            if (_activeNpcs.Count > 0)
            {
                List<uint> departed = null;
                foreach (var kvp in _activeNpcs)
                {
                    var ava = lot.GetAvatarByPersist(kvp.Key);
                    if (ava == null)
                    {
                        if (_simTicksElapsed >= kvp.Value.GraceUntilSimTick)
                        {
                            departed ??= new List<uint>();
                            departed.Add(kvp.Key);
                        }
                        continue;
                    }

                    if (!kvp.Value.LeaveRequested && ava.KillTimeout == -1)
                    {
                        bool visitExpired = _simTicksElapsed >= kvp.Value.PlannedLeaveSimTick;
                        bool exhausted = ava.GetMotiveData(VMMotive.Energy) < -60;
                        if (visitExpired || exhausted)
                        {
                            kvp.Value.LeaveRequested = true;
                            lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = kvp.Key });
                            LOG.Info("NPC {0} leaving lot {1} ({2}).", kvp.Key, _context.DbId, visitExpired ? "visit complete" : "low energy");
                        }
                    }
                }

                if (departed != null)
                {
                    for (int i = 0; i < departed.Count; i++)
                    {
                        _activeNpcs.Remove(departed[i]);
                        _brain.ClearForNpc(departed[i]);
                    }
                }
            }

            // Staggered spawn checks.
            int pendingCount;
            lock (_pendingSpawns) pendingCount = _pendingSpawns.Count;
            int maxNpcs = GetMaxNpcs();
            if ((_activeNpcs.Count + pendingCount) < maxNpcs && _simTicksElapsed >= _nextSpawnSimTick)
            {
                _nextSpawnSimTick = _simTicksElapsed + NEXT_SPAWN_INTERVAL_TICKS;
                BeginSpawnNextNpc(lot);
            }

            if (_activeNpcs.Count == 0) return;

            // Reactive handling (incoming socials, dialogs, stuck watchdog, EOD safety).
            if (_simTicksElapsed - _lastReactiveSimTick >= REACTIVE_INTERVAL_TICKS)
            {
                _lastReactiveSimTick = _simTicksElapsed;
                foreach (var rec in _activeNpcs.Values)
                {
                    var ava = lot.GetAvatarByPersist(rec.AvatarId);
                    if (ava != null && ava.KillTimeout == -1)
                    {
                        _brain.HandleReactiveState(lot, ava, _simTicksElapsed);
                    }
                }
            }

            // Throttled autonomy evaluation: max 1 NPC per cycle and >= 300ms real time apart.
            long nowTs = Stopwatch.GetTimestamp();
            double elapsedRealMs = (nowTs - _lastBrainEvalTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (_lastBrainEvalTimestamp != 0 && elapsedRealMs < BRAIN_EVAL_MIN_REAL_MS)
                return;

            var npcIds = _activeNpcs.Keys.ToList();
            if (npcIds.Count == 0) return;

            bool isResidential = IsResidentialLot();
            HashSet<short> humanTargetObjIds = null;

            for (int i = 0; i < npcIds.Count; i++)
            {
                uint candidateId = npcIds[(_roundRobinIndex + i) % npcIds.Count];
                if (!_activeNpcs.TryGetValue(candidateId, out var rec) || rec.LeaveRequested)
                    continue;

                if (_simTicksElapsed - rec.LastDecisionSimTick < NPC_DECISION_COOLDOWN_TICKS)
                    continue;

                var ava = lot.GetAvatarByPersist(candidateId);
                if (ava == null || !NpcAutonomyBrain.IsAvatarIdle(ava))
                    continue;

                humanTargetObjIds ??= CollectHumanTargetObjectIds(lot);

                rec.LastDecisionSimTick = _simTicksElapsed;
                _lastBrainEvalTimestamp = nowTs;
                _roundRobinIndex = (_roundRobinIndex + i + 1) % npcIds.Count;

                var cmd = _brain.DecideNextAction(lot, ava, _simTicksElapsed, isResidential, humanTargetObjIds, out string decisionSummary);
                if (!string.IsNullOrEmpty(decisionSummary))
                {
                    LOG.Info("NPC '{0}' (id={1}) decision: {2}", ava.Name, candidateId, decisionSummary);
                }
                if (cmd != null)
                {
                    lot.ForwardCommand(cmd);
                }
                break;
            }
        }

        private HashSet<short> CollectHumanTargetObjectIds(VM lot)
        {
            var targets = new HashSet<short>();
            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is not VMAvatar ava || ava.PersistID == 0 || IsNpc(ava.PersistID) || ava.Thread == null)
                    continue;

                foreach (var q in ava.Thread.Queue)
                {
                    if (q?.Callee == null) continue;
                    if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                        continue;
                    targets.Add(q.Callee.ObjectID);
                }
            }
            return targets;
        }

        private void BeginSpawnNextNpc(VM lot)
        {
            HashSet<uint> excludedIds;
            lock (_pendingSpawns)
            {
                excludedIds = new HashSet<uint>(_activeNpcs.Keys);
                excludedIds.UnionWith(_pendingSpawns);
            }

            _host.InBackground(() =>
            {
                uint chosenId = 0;
                try
                {
                    using var da = _daFactory.Get();
                    var freshLot = da.Lots.Get(_context.DbId);
                    if (freshLot == null || freshLot.admit_mode == 3)
                        return;

                    if (!_cachedSystemUserId.HasValue)
                        _cachedSystemUserId = SoloNpcSeeder.GetSystemUserId(da);

                    if (!_cachedSystemUserId.HasValue)
                        return;

                    var pool = da.Avatars.GetByUserId(_cachedSystemUserId.Value);
                    if (pool == null || pool.Count == 0)
                        return;

                    HashSet<uint> admitList = null;
                    HashSet<uint> banList = null;
                    if (freshLot.admit_mode == 1)
                        admitList = new HashSet<uint>(da.LotAdmit.GetLotAdmitDeny(freshLot.lot_id, 0));
                    else if (freshLot.admit_mode == 2)
                        banList = new HashSet<uint>(da.LotAdmit.GetLotAdmitDeny(freshLot.lot_id, 1));

                    var candidates = pool.Where(a =>
                    {
                        if (excludedIds.Contains(a.avatar_id)) return false;
                        if (da.AvatarClaims.GetByAvatarID(a.avatar_id) != null) return false;
                        if (admitList != null && !admitList.Contains(a.avatar_id)) return false;
                        if (banList != null && banList.Contains(a.avatar_id)) return false;
                        return true;
                    }).ToList();

                    if (candidates.Count == 0)
                        return;

                    DbAvatar chosen;
                    lock (_rng)
                    {
                        chosen = candidates[_rng.Next(candidates.Count)];
                    }

                    chosenId = chosen.avatar_id;
                    lock (_pendingSpawns)
                    {
                        if (!_pendingSpawns.Add(chosenId))
                            return;
                    }

                    // Keep NPC budget healthy so SQLite's budget < 0 trigger never aborts transactions.
                    if (chosen.budget < SoloNpcSeeder.MIN_NPC_BUDGET)
                    {
                        int delta = SoloNpcSeeder.TOPUP_NPC_BUDGET - chosen.budget;
                        if (delta > 0)
                        {
                            var tx = da.Avatars.Transaction(uint.MaxValue, chosen.avatar_id, delta, 0);
                            if (tx != null && tx.success)
                                chosen.budget = SoloNpcSeeder.TOPUP_NPC_BUDGET;
                        }
                    }

                    var rels = da.Relationships.GetOutgoing(chosenId);
                    var jobinfo = da.Avatars.GetJobLevels(chosenId);
                    var myRoomieLots = da.Roommates.GetAvatarsLots(chosenId);
                    var myIgnored = da.Bookmarks.GetAvatarIgnore(chosenId);
                    var user = da.Users.GetById(chosen.user_id);

                    var state = _buildStateFromDb(chosen, user, rels, jobinfo, myRoomieLots, myIgnored);
                    state.Permissions = VMTSOAvatarPermissions.Visitor;
                    state.AvatarFlags &= ~(VMTSOAvatarFlags.CanBeRoommate | VMTSOAvatarFlags.Debug | VMTSOAvatarFlags.Mayor);
                    state.AvatarFlags |= VMTSOAvatarFlags.SoloOfflineNpc;
                    ClampArrivalMotives(state.MotiveData);

                    _enqueueLotAction(() =>
                    {
                        bool spawned = false;
                        try
                        {
                            if (lot == null || lot.Aborting || !IsFeatureEnabled())
                                return;

                            if (lot.GetAvatarByPersist(chosenId) != null)
                                return;

                            if (_activeNpcs.Count >= GetMaxNpcs())
                                return;

                            int ticksPerMin = Math.Max(30, lot.Context.Clock?.TicksPerMinute ?? 150);
                            int durationMins = Math.Clamp(_config.Archive?.SoloOffline?.NpcVisitDurationMinutes ?? 240, 10, 1440);
                            double jitter = 0.85 + (_rng.NextDouble() * 0.30);
                            long visitTicks = Math.Max(30 * 60, (long)(durationMins * ticksPerMin * jitter));

                            _activeNpcs[chosenId] = new ActiveNpcRecord
                            {
                                AvatarId = chosenId,
                                JoinedSimTick = _simTicksElapsed,
                                PlannedLeaveSimTick = _simTicksElapsed + visitTicks,
                                LastDecisionSimTick = _simTicksElapsed,
                                GraceUntilSimTick = _simTicksElapsed + JOIN_GRACE_TICKS,
                                LeaveRequested = false,
                            };

                            lot.ForwardCommand(new VMNetSimJoinCmd
                            {
                                ActorUID = chosenId,
                                AvatarState = state,
                            });
                            spawned = true;
                            LOG.Info("NPC neighbor '{0}' (id={1}) joining lot {2} (category={3}, admit={4}, flag=SoloOfflineNpc).",
                                state.Name, chosenId, _context.DbId, _lotPersist.category, _lotPersist.admit_mode);
                        }
                        finally
                        {
                            lock (_pendingSpawns) _pendingSpawns.Remove(chosenId);
                            if (!spawned) _activeNpcs.Remove(chosenId);
                        }
                    });
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "LotNpcManager failed while spawning an NPC neighbor for lot {0}.", _context.DbId);
                    if (chosenId != 0)
                    {
                        lock (_pendingSpawns) _pendingSpawns.Remove(chosenId);
                    }
                }
            });
        }

        private void ClampArrivalMotives(short[] motives)
        {
            if (motives == null || motives.Length < 16) return;

            // Keep basic survival needs comfortable so NPCs don't immediately leave or steal beds/showers.
            if (motives[(int)VMMotive.Energy] < 55) motives[(int)VMMotive.Energy] = 55;
            if (motives[(int)VMMotive.Bladder] < 55) motives[(int)VMMotive.Bladder] = 55;
            if (motives[(int)VMMotive.Hygiene] < 60) motives[(int)VMMotive.Hygiene] = 60;
            if (motives[(int)VMMotive.Mood] < 40) motives[(int)VMMotive.Mood] = 40;
            motives[(int)VMMotive.SleepState] = 0;

            // Nudge recreational/social motives into natural scoring ranges so VMFindBestAction curves fire on arrival.
            lock (_rng)
            {
                motives[(int)VMMotive.Fun] = (short)_rng.Next(30, 46);
                motives[(int)VMMotive.Social] = (short)_rng.Next(40, 56);
                motives[(int)VMMotive.Comfort] = (short)_rng.Next(45, 61);
                motives[(int)VMMotive.Hunger] = (short)_rng.Next(50, 66);
            }
        }

        public void OnHumanCountChanged(VM lot, int humanClientCount)
        {
            if (lot != null && humanClientCount != 1)
            {
                RequestAllLeave(lot);
            }
        }

        public void RequestAllLeave(VM lot)
        {
            if (lot == null || lot.Aborting) return;
            foreach (var rec in _activeNpcs.Values)
            {
                if (rec.LeaveRequested) continue;
                rec.LeaveRequested = true;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                {
                    lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = rec.AvatarId });
                }
            }
        }

        public void OnLotReloaded()
        {
            lock (_pendingSpawns)
            {
                _pendingSpawns.Clear();
                _activeNpcs.Clear();
            }
            _brain.ClearAll();
            _nextSpawnSimTick = _simTicksElapsed + FIRST_SPAWN_DELAY_TICKS;
            _lastReactiveSimTick = _simTicksElapsed;
            _lastBrainEvalTimestamp = 0;
        }

        public void DespawnAllForShutdown(VM lot)
        {
            if (lot == null)
            {
                OnLotReloaded();
                return;
            }

            List<uint> ids;
            lock (_pendingSpawns)
            {
                ids = _activeNpcs.Keys.ToList();
                _pendingSpawns.Clear();
                _activeNpcs.Clear();
            }
            _brain.ClearAll();

            if (ids.Count == 0) return;

            var liveNpcs = new List<VMAvatar>();
            for (int i = 0; i < ids.Count; i++)
            {
                var ava = lot.GetAvatarByPersist(ids[i]);
                if (ava != null)
                    liveNpcs.Add(ava);
            }

            if (liveNpcs.Count == 0) return;

            try
            {
                _saveAvatars(liveNpcs, true);
            }
            catch (Exception ex)
            {
                LOG.Warn(ex, "Failed to save NPC avatars before shutdown on lot {0}.", _context.DbId);
            }

            for (int i = 0; i < liveNpcs.Count; i++)
            {
                var ava = liveNpcs[i];
                try
                {
                    lot.EODHost?.ForceDisconnect(ava);
                    uint pid = ava.PersistID;
                    ava.Delete(true, lot.Context);
                    lot.Context.ObjectQueries.RemoveAvatarPersist(pid);
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "Failed to remove NPC avatar {0} during shutdown on lot {1}.", ava.PersistID, _context.DbId);
                }
            }
        }
    }
}
