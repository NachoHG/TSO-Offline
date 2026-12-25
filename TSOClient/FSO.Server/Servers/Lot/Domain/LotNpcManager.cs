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
    public readonly struct ResidentOutfitSnapshot
    {
        public readonly ulong Body;
        public readonly ulong Swimwear;
        public readonly ulong Sleepwear;
        public readonly ulong BodyCurrent;

        public ResidentOutfitSnapshot(ulong body, ulong swimwear, ulong sleepwear, ulong bodyCurrent)
        {
            Body = body;
            Swimwear = swimwear;
            Sleepwear = sleepwear;
            BodyCurrent = bodyCurrent;
        }
    }

    public class LotNpcManager
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        private const long RESIDENT_FIRST_SPAWN_DELAY_TICKS = 90;    // ~3 sim seconds
        private const long RESIDENT_NEXT_SPAWN_INTERVAL_TICKS = 210; // ~7 sim seconds
        private const long FIRST_SPAWN_DELAY_TICKS = 450;            // ~15 sim seconds
        private const long NEXT_SPAWN_INTERVAL_TICKS = 1350;         // ~45 sim seconds
        private const ulong MALE_SWIMWEAR = 0x5470000000D;
        private const ulong MALE_SLEEPWEAR = 0x5440000000D;
        private const ulong FEMALE_SWIMWEAR = 0x620000000D;
        private const ulong FEMALE_SLEEPWEAR = 0x5150000000D;
        private const long REACTIVE_INTERVAL_TICKS = 15;
        private const long NPC_DECISION_COOLDOWN_TICKS = 90;
        private const long JOIN_GRACE_TICKS = 30 * 5;
        private const long HUMAN_RECENT_OBJ_PROTECT_TICKS = 30 * 45;
        private const long HUMAN_IDLE_BEFORE_SOCIAL_TICKS = 30 * 5;
        private const long PLAYER_FREE_WILL_IDLE_SIM_TICKS = 30 * 19;
        private const double PLAYER_FREE_WILL_MIN_REAL_SECONDS = 4.0;
        private const long PLAYER_FREE_WILL_COOLDOWN_TICKS = 30 * 10;
        private const long PLAYER_FREE_WILL_PENDING_TICKS = 45;
        private const long RECENTLY_DEPARTED_COOLDOWN_TICKS = 30 * 180;
        private const long PENDING_TARGET_HOLD_TICKS = 45;
        private const double BRAIN_EVAL_MIN_REAL_MS = 300.0;

        private sealed class ActiveNpcRecord
        {
            public uint AvatarId;
            public long JoinedSimTick;
            public long PlannedLeaveSimTick;
            public long LastDecisionSimTick;
            public long IdleSinceSimTick = -1;
            public long NextDecisionSimTick;
            public long GraceUntilSimTick;
            public short PendingTargetLeaderObjId;
            public long PendingTargetUntilSimTick;
            public bool LateNightCurfew;
            public bool LeaveRequested;
            public bool IsLotResident;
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
        private readonly Dictionary<uint, ResidentOutfitSnapshot> _residentOutfitSnapshots = new();
        private readonly Dictionary<short, long> _humanRecentObjectsUntilTick = new();
        private readonly Dictionary<uint, long> _recentlyDepartedUntilTick = new();
        private readonly NpcAutonomyBrain _brain = new();
        private readonly Random _rng = new();
        private readonly Random _bgRng = new();

        private long _simTicksElapsed;
        private long _nextResidentSpawnSimTick = RESIDENT_FIRST_SPAWN_DELAY_TICKS;
        private long _nextSpawnSimTick = FIRST_SPAWN_DELAY_TICKS;
        private long _lastReactiveSimTick;
        private long _lastBrainEvalTimestamp;
        private uint _humanAvatarId;
        private long _humanIdleSinceSimTick = -1;
        private long _humanIdleSinceRealTs;
        private long _lastPlayerFreeWillDecisionSimTick;
        private short _pendingFreeWillCalleeId;
        private short _pendingFreeWillLeaderId;
        private long _pendingFreeWillUntilSimTick;
        private ushort _activeFreeWillActionUid;
        private bool _wasNpcNeighborsEnabled;
        private bool _wasLotOwnerNpcsEnabled;
        private bool _residentSpawnInFlight;
        private bool _residentPoolExhausted;
        private int _roundRobinIndex;
        private uint? _cachedSystemUserId;
        private bool _loggedQuietHours;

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
            _wasNpcNeighborsEnabled = IsNpcNeighborsMasterEnabled();
            _wasLotOwnerNpcsEnabled = IsLotOwnerNpcsEnabled();
        }

        public bool IsNpc(uint persistId)
        {
            if (persistId == 0) return false;
            lock (_pendingSpawns)
            {
                return _activeNpcs.ContainsKey(persistId) || _pendingSpawns.Contains(persistId);
            }
        }

        public bool TryGetResidentOutfitSnapshot(uint persistId, out ResidentOutfitSnapshot snapshot)
        {
            lock (_residentOutfitSnapshots)
            {
                return _residentOutfitSnapshots.TryGetValue(persistId, out snapshot);
            }
        }

        private bool IsNpcNeighborsMasterEnabled()
        {
            return (_config.Archive?.IsSoloOffline ?? false)
                && (_config.Archive?.SoloOffline?.EnableNpcNeighbors ?? true)
                && _lotPersist != null;
        }

        private bool AreGenericVisitorsAllowedOnLot()
        {
            return IsNpcNeighborsMasterEnabled() && _lotPersist.admit_mode != 3;
        }

        private bool IsLotOwnerNpcsEnabled()
        {
            return IsNpcNeighborsMasterEnabled()
                && (_config.Archive?.SoloOffline?.EnableLotOwnerNpcs ?? true);
        }

        private bool IsPlayerFreeWillEnabled()
        {
            return (_config.Archive?.IsSoloOffline ?? false)
                && (_config.Archive?.SoloOffline?.EnablePlayerFreeWill ?? false);
        }

        private bool CanOperateOnLot(int humanClientCount, bool isSpectatorMode)
        {
            if (!(_config.Archive?.IsSoloOffline ?? false)) return false;
            if (humanClientCount != 1) return false;
            if (isSpectatorMode) return false;
            if (_isJobLot || _isTransientLot || _isUnownedLot || _context.Action.IsCleanup()) return false;
            if (_lotPersist == null) return false;
            return true;
        }

        private bool IsResidentialLot()
        {
            return _lotPersist.category == LotCategory.residence || _lotPersist.category == LotCategory.none;
        }

        private static bool IsResidentialQuietHours(int hour)
        {
            return hour >= 22 || hour < 8;
        }

        private static bool IsResidentialLateNight(int hour)
        {
            return hour >= 23 || hour < 7;
        }

        private int GetMaxNpcs()
        {
            var soloCfg = _config.Archive?.SoloOffline;
            if (IsResidentialLot())
                return Math.Clamp(soloCfg?.MaxNpcsOnResidentialLot ?? 2, 0, 8);
            return Math.Clamp(soloCfg?.MaxNpcsOnCommunityLot ?? 4, 0, 8);
        }

        private int GetEffectiveMaxNpcs(int currentHour)
        {
            int maxNpcs = GetMaxNpcs();
            if (!IsResidentialLot() && currentHour >= 2 && currentHour < 6)
                return Math.Min(maxNpcs, 2);
            return maxNpcs;
        }

        private static short ResolveLeaderId(VMEntity entity)
        {
            if (entity == null || entity.Dead || entity is VMAvatar)
                return 0;
            var leader = entity.MultitileGroup?.GetInteractionGroupLeader(entity) ?? entity;
            return (leader != null && !leader.Dead && !(leader is VMAvatar)) ? leader.ObjectID : (short)0;
        }

        public void Tick(VM lot, int humanClientCount, bool isSpectatorMode, int simTicksAdvanced)
        {
            if (lot == null || lot.Aborting) return;

            if (!CanOperateOnLot(humanClientCount, isSpectatorMode))
            {
                if (_activeNpcs.Count > 0)
                    RequestAllLeave(lot);
                return;
            }

            // Freeze all timers and decisions while paused.
            if (lot.SpeedMultiplier <= 0 || simTicksAdvanced <= 0)
                return;

            _simTicksElapsed += simTicksAdvanced;

            int currentHour = lot.Context.Clock?.Hours ?? 12;
            bool isResidential = IsResidentialLot();
            bool npcNeighborsMaster = IsNpcNeighborsMasterEnabled();
            bool lotOwnerNpcsEnabled = IsLotOwnerNpcsEnabled();
            bool genericVisitorsAllowed = AreGenericVisitorsAllowedOnLot();
            bool playerFreeWillEnabled = IsPlayerFreeWillEnabled();

            // Always track human idle state cleanly every tick so manual orders immediately reset the timer.
            VMAvatar humanAvatar = UpdateHumanIdleState(lot);

            // Optional Player Free Will (only when completely idle for ~10 sim seconds + real-time floor).
            if (playerFreeWillEnabled && humanAvatar != null && _humanIdleSinceSimTick >= 0)
            {
                long idleSimTicks = _simTicksElapsed - _humanIdleSinceSimTick;
                double idleRealSec = (Stopwatch.GetTimestamp() - _humanIdleSinceRealTs) / (double)Stopwatch.Frequency;
                bool fwCooldownReady = (_simTicksElapsed - _lastPlayerFreeWillDecisionSimTick) >= PLAYER_FREE_WILL_COOLDOWN_TICKS;

                if (idleSimTicks >= PLAYER_FREE_WILL_IDLE_SIM_TICKS
                    && idleRealSec >= PLAYER_FREE_WILL_MIN_REAL_SECONDS
                    && fwCooldownReady)
                {
                    _humanIdleSinceSimTick = -1;
                    _humanIdleSinceRealTs = 0;
                    _lastPlayerFreeWillDecisionSimTick = _simTicksElapsed;

                    var fwCtx = new NpcDecisionContext
                    {
                        SimTick = _simTicksElapsed,
                        IsResidentialLot = isResidential,
                        AllowSocialInit = false,
                        HumanEligibleForSocial = false,
                        IsPlayerFreeWill = true,
                        ProtectedHumanLeaderObjIds = null,
                        NpcObjectUsageCounts = CollectNpcObjectUsageCounts(lot),
                        LeavingNpcIds = null,
                        IsNpcFunc = IsNpc,
                    };

                    var fwCmd = _brain.DecidePlayerFreeWillAction(lot, humanAvatar, fwCtx, out string fwSummary);
                    if (fwCmd != null)
                    {
                        if (fwCmd is VMNetInteractionCmd fwIcmd)
                        {
                            _pendingFreeWillCalleeId = fwIcmd.CalleeID;
                            _pendingFreeWillLeaderId = ResolveLeaderId(lot.GetObjectById(fwIcmd.CalleeID));
                            _pendingFreeWillUntilSimTick = _simTicksElapsed + PLAYER_FREE_WILL_PENDING_TICKS;
                            _activeFreeWillActionUid = 0;
                        }
                        LOG.Info("Player FreeWill '{0}' (id={1}) decision: {2}", humanAvatar.Name, humanAvatar.PersistID, fwSummary);
                        lot.ForwardCommand(fwCmd);
                    }
                }
            }
            else if (!playerFreeWillEnabled)
            {
                _pendingFreeWillUntilSimTick = 0;
            }

            if (!npcNeighborsMaster)
            {
                if (_wasNpcNeighborsEnabled)
                {
                    LOG.Info("SoloOffline: EnableNpcNeighbors disabled on lot {0}; requesting active NPCs to leave.", _context.DbId);
                    _wasNpcNeighborsEnabled = false;
                }
                if (_activeNpcs.Count > 0)
                {
                    RequestAllLeave(lot);
                    ReconcileDepartedNpcs(lot);
                }
                return;
            }
            else if (!_wasNpcNeighborsEnabled)
            {
                _wasNpcNeighborsEnabled = true;
                _loggedQuietHours = false;
                _recentlyDepartedUntilTick.Clear();
                _residentPoolExhausted = false;
                _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_FIRST_SPAWN_DELAY_TICKS;
                _nextSpawnSimTick = _simTicksElapsed + FIRST_SPAWN_DELAY_TICKS;
                LOG.Info("SoloOffline: EnableNpcNeighbors enabled on lot {0}; scheduling NPC arrivals.", _context.DbId);
            }

            if (!lotOwnerNpcsEnabled && _wasLotOwnerNpcsEnabled)
            {
                _wasLotOwnerNpcsEnabled = false;
                RequestResidentsLeave(lot);
                LOG.Info("SoloOffline: EnableLotOwnerNpcs disabled on lot {0}; requesting real residents to leave.", _context.DbId);
            }
            else if (lotOwnerNpcsEnabled && !_wasLotOwnerNpcsEnabled)
            {
                _wasLotOwnerNpcsEnabled = true;
                _recentlyDepartedUntilTick.Clear();
                _residentPoolExhausted = false;
                _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_FIRST_SPAWN_DELAY_TICKS;
                LOG.Info("SoloOffline: EnableLotOwnerNpcs enabled on lot {0}; scheduling real resident arrivals.", _context.DbId);
            }

            bool residentialQuietHours = isResidential && IsResidentialQuietHours(currentHour);
            bool residentialLateNight = isResidential && IsResidentialLateNight(currentHour);

            // Reconcile active records against live VM avatars.
            if (_activeNpcs.Count > 0)
            {
                ReconcileDepartedNpcs(lot);

                foreach (var kvp in _activeNpcs)
                {
                    var rec = kvp.Value;
                    var ava = lot.GetAvatarByPersist(kvp.Key);
                    if (ava == null)
                        continue;

                    if (!rec.LeaveRequested && ava.KillTimeout == -1)
                    {
                        if (!rec.IsLotResident)
                        {
                            // Schedule polite staggered departure during late night on residential lots for visitors only.
                            if (residentialLateNight && !rec.LateNightCurfew)
                            {
                                rec.LateNightCurfew = true;
                                long curfewLeaveTick = _simTicksElapsed + _rng.Next(60, 300);
                                if (curfewLeaveTick < rec.PlannedLeaveSimTick)
                                    rec.PlannedLeaveSimTick = curfewLeaveTick;
                            }

                            bool visitExpired = _simTicksElapsed >= rec.PlannedLeaveSimTick;
                            bool exhausted = ava.GetMotiveData(VMMotive.Energy) < -60;
                            bool lowHygieneResidential = isResidential && ava.GetMotiveData(VMMotive.Hygiene) < -65;
                            if (visitExpired || exhausted || lowHygieneResidential)
                            {
                                rec.LeaveRequested = true;
                                _recentlyDepartedUntilTick[kvp.Key] = _simTicksElapsed + RECENTLY_DEPARTED_COOLDOWN_TICKS;
                                lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = kvp.Key });
                                string reason = visitExpired
                                    ? (rec.LateNightCurfew ? "late night" : "visit complete")
                                    : (exhausted ? "low energy" : "low hygiene");
                                LOG.Info("NPC {0} leaving lot {1} ({2}).", kvp.Key, _context.DbId, reason);
                                continue;
                            }
                        }

                        // Track idle dwell pauses so NPCs don't frantically chain actions back-to-back.
                        if (!NpcAutonomyBrain.IsAvatarIdle(ava))
                        {
                            rec.IdleSinceSimTick = -1;
                        }
                        else if (rec.IdleSinceSimTick < 0)
                        {
                            rec.IdleSinceSimTick = _simTicksElapsed;
                            var (minDwell, maxDwell) = NpcAutonomyBrain.GetIdleDwellRangeTicks(NpcAutonomyBrain.GetTrait(ava));
                            int dwell = _rng.Next(minDwell, maxDwell + 1);
                            rec.NextDecisionSimTick = Math.Max(rec.NextDecisionSimTick, _simTicksElapsed + dwell);
                        }
                    }
                }
            }

            // Purge expired recently-departed cooldowns.
            if (_recentlyDepartedUntilTick.Count > 0)
            {
                foreach (var key in _recentlyDepartedUntilTick.Where(kv => _simTicksElapsed >= kv.Value).Select(kv => kv.Key).ToList())
                    _recentlyDepartedUntilTick.Remove(key);
            }

            // Priority 1: Real lot residents (owner & roommates) when visiting someone else's lot.
            int pendingCount;
            lock (_pendingSpawns) pendingCount = _pendingSpawns.Count;

            if (lotOwnerNpcsEnabled && !_residentPoolExhausted && !_residentSpawnInFlight && _humanAvatarId != 0)
            {
                int activeResidentCount = _activeNpcs.Values.Count(r => r.IsLotResident && !r.LeaveRequested);
                if ((activeResidentCount + pendingCount) < GetMaxNpcs() && _simTicksElapsed >= _nextResidentSpawnSimTick)
                {
                    var activeHumanIds = CollectActiveHumanIds(lot);
                    if (activeHumanIds.Count > 0)
                    {
                        _residentSpawnInFlight = true;
                        _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_NEXT_SPAWN_INTERVAL_TICKS;
                        BeginSpawnNextResidentNpc(lot, activeHumanIds);
                    }
                }
            }
            // Priority 2: Generic Solo Offline neighbor visitors (only after real residents check completes).
            else if (genericVisitorsAllowed && (_residentPoolExhausted || !lotOwnerNpcsEnabled))
            {
                if (residentialQuietHours)
                {
                    if (!_loggedQuietHours)
                    {
                        _loggedQuietHours = true;
                        LOG.Info("Residential lot {0} quiet hours active (hour={1:00}): pausing new NPC arrivals.", _context.DbId, currentHour);
                    }
                }
                else
                {
                    _loggedQuietHours = false;
                    int effectiveMaxNpcs = GetEffectiveMaxNpcs(currentHour);
                    if ((_activeNpcs.Count + pendingCount) < effectiveMaxNpcs && _simTicksElapsed >= _nextSpawnSimTick)
                    {
                        _nextSpawnSimTick = _simTicksElapsed + NEXT_SPAWN_INTERVAL_TICKS;
                        BeginSpawnNextNpc(lot);
                    }
                }
            }

            // Reactive handling (human object tracking, incoming socials, dialogs, stuck watchdog, EOD safety).
            if (_simTicksElapsed - _lastReactiveSimTick >= REACTIVE_INTERVAL_TICKS)
            {
                _lastReactiveSimTick = _simTicksElapsed;
                UpdateHumanTracking(lot);

                if (_activeNpcs.Count > 0)
                {
                    foreach (var rec in _activeNpcs.Values)
                    {
                        var ava = lot.GetAvatarByPersist(rec.AvatarId);
                        if (ava != null && ava.KillTimeout == -1)
                        {
                            _brain.HandleReactiveState(lot, ava, _simTicksElapsed, IsNpc);
                        }
                    }
                }
            }

            if (_activeNpcs.Count == 0) return;

            // Throttled autonomy evaluation: max 1 NPC per cycle and >= 300ms real time apart.
            long nowTs = Stopwatch.GetTimestamp();
            double elapsedRealMs = (nowTs - _lastBrainEvalTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (_lastBrainEvalTimestamp != 0 && elapsedRealMs < BRAIN_EVAL_MIN_REAL_MS)
                return;

            var npcIds = _activeNpcs.Keys.ToList();
            if (npcIds.Count == 0) return;

            bool allowSocialInit = _config.Archive?.SoloOffline?.NpcAllowSocialInit ?? true;
            bool humanIdleReady = _humanIdleSinceSimTick >= 0
                && (_simTicksElapsed - _humanIdleSinceSimTick) >= HUMAN_IDLE_BEFORE_SOCIAL_TICKS;
            bool humanOnSafeFreeWill = _activeFreeWillActionUid != 0
                && humanAvatar != null
                && !NpcAutonomyBrain.IsCriticalPrivateHumanAction(humanAvatar);
            bool humanEligibleForSocial = humanIdleReady || humanOnSafeFreeWill;
            HashSet<short> protectedHumanObjIds = null;
            Dictionary<short, int> npcObjUsageCounts = null;
            HashSet<uint> leavingNpcIds = null;

            for (int i = 0; i < npcIds.Count; i++)
            {
                uint candidateId = npcIds[(_roundRobinIndex + i) % npcIds.Count];
                if (!_activeNpcs.TryGetValue(candidateId, out var rec) || rec.LeaveRequested)
                    continue;

                if (_simTicksElapsed < rec.NextDecisionSimTick)
                    continue;

                if (_simTicksElapsed - rec.LastDecisionSimTick < NPC_DECISION_COOLDOWN_TICKS)
                    continue;

                var ava = lot.GetAvatarByPersist(candidateId);
                if (ava == null || !NpcAutonomyBrain.IsAvatarIdle(ava))
                    continue;

                protectedHumanObjIds ??= CollectProtectedHumanLeaderObjIds(lot);
                npcObjUsageCounts ??= CollectNpcObjectUsageCounts(lot);
                leavingNpcIds ??= new HashSet<uint>(_activeNpcs.Values.Where(r => r.LeaveRequested).Select(r => r.AvatarId));

                rec.LastDecisionSimTick = _simTicksElapsed;
                _lastBrainEvalTimestamp = nowTs;
                _roundRobinIndex = (_roundRobinIndex + i + 1) % npcIds.Count;

                var ctx = new NpcDecisionContext
                {
                    SimTick = _simTicksElapsed,
                    IsResidentialLot = isResidential,
                    IsLotResident = rec.IsLotResident,
                    CurrentHour = currentHour,
                    AllowSocialInit = allowSocialInit,
                    HumanEligibleForSocial = humanEligibleForSocial,
                    IsPlayerFreeWill = false,
                    ProtectedHumanLeaderObjIds = protectedHumanObjIds,
                    NpcObjectUsageCounts = npcObjUsageCounts,
                    LeavingNpcIds = leavingNpcIds,
                    IsNpcFunc = IsNpc,
                };

                var cmd = _brain.DecideNextAction(lot, ava, ctx, out string decisionSummary);
                if (!string.IsNullOrEmpty(decisionSummary))
                {
                    LOG.Info("NPC '{0}' (id={1}) decision: {2}", ava.Name, candidateId, decisionSummary);
                }

                if (cmd != null)
                {
                    rec.IdleSinceSimTick = -1;
                    rec.NextDecisionSimTick = _simTicksElapsed + _rng.Next(120, 240);
                    if (cmd is VMNetInteractionCmd icmd)
                    {
                        short leaderId = ResolveLeaderId(lot.GetObjectById(icmd.CalleeID));
                        if (leaderId != 0)
                        {
                            rec.PendingTargetLeaderObjId = leaderId;
                            rec.PendingTargetUntilSimTick = _simTicksElapsed + PENDING_TARGET_HOLD_TICKS;
                        }
                    }
                    lot.ForwardCommand(cmd);
                }
                else
                {
                    rec.NextDecisionSimTick = _simTicksElapsed + _rng.Next(150, 300);
                }
                break;
            }
        }

        private VMAvatar UpdateHumanIdleState(VM lot)
        {
            VMAvatar human = null;
            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is VMAvatar ava && ava.PersistID != 0 && !IsNpc(ava.PersistID) && !ava.Dead && ava.KillTimeout == -1)
                {
                    human = ava;
                    break;
                }
            }

            if (human == null || human.Thread == null)
            {
                _humanIdleSinceSimTick = -1;
                _humanIdleSinceRealTs = 0;
                _activeFreeWillActionUid = 0;
                _pendingFreeWillUntilSimTick = 0;
                return null;
            }

            _humanAvatarId = human.PersistID;

            if (_pendingFreeWillUntilSimTick > 0 && _simTicksElapsed > _pendingFreeWillUntilSimTick)
            {
                _pendingFreeWillUntilSimTick = 0;
            }

            int nonIdleCount = 0;
            FSO.SimAntics.Engine.VMQueuedAction soleAction = null;
            var queue = human.Thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q == null) continue;
                if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                    continue;
                nonIdleCount++;
                soleAction = q;
                if (nonIdleCount > 1) break;
            }

            if (nonIdleCount == 0)
            {
                _activeFreeWillActionUid = 0;
            }
            else if (nonIdleCount > 1)
            {
                _activeFreeWillActionUid = 0;
                _pendingFreeWillUntilSimTick = 0;
            }
            else
            {
                if (_pendingFreeWillUntilSimTick > 0)
                {
                    if (soleAction.Callee != null
                        && (soleAction.Callee.ObjectID == _pendingFreeWillCalleeId
                            || (_pendingFreeWillLeaderId != 0 && ResolveLeaderId(soleAction.Callee) == _pendingFreeWillLeaderId)))
                    {
                        _activeFreeWillActionUid = soleAction.UID;
                        _pendingFreeWillUntilSimTick = 0;
                    }
                    else
                    {
                        _activeFreeWillActionUid = 0;
                        _pendingFreeWillUntilSimTick = 0;
                    }
                }
                else if (_activeFreeWillActionUid != 0 && soleAction.UID != _activeFreeWillActionUid)
                {
                    _activeFreeWillActionUid = 0;
                }
            }

            var active = human.Thread.ActiveAction;
            bool activeIsIdle = active == null
                || active.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle
                || active.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle;

            bool strictlyIdle = NpcAutonomyBrain.IsAvatarIdle(human)
                && activeIsIdle
                && human.Thread.EODConnection == null
                && human.Thread.BlockingState == null
                && !NpcAutonomyBrain.HasPendingIncomingSocial(human)
                && human.GetMotiveData(VMMotive.SleepState) <= 0;

            if (strictlyIdle)
            {
                if (_humanIdleSinceSimTick < 0)
                {
                    _humanIdleSinceSimTick = _simTicksElapsed;
                    _humanIdleSinceRealTs = Stopwatch.GetTimestamp();
                }
            }
            else
            {
                _humanIdleSinceSimTick = -1;
                _humanIdleSinceRealTs = 0;
            }

            return human;
        }

        private void UpdateHumanTracking(VM lot)
        {
            VMAvatar human = null;
            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is VMAvatar ava && ava.PersistID != 0 && !IsNpc(ava.PersistID) && !ava.Dead && ava.KillTimeout == -1)
                {
                    human = ava;
                    break;
                }
            }

            if (human != null && human.Thread != null)
            {
                long protectUntil = _simTicksElapsed + HUMAN_RECENT_OBJ_PROTECT_TICKS;
                short containerLeader = ResolveLeaderId(human.Container);
                if (containerLeader != 0)
                    _humanRecentObjectsUntilTick[containerLeader] = protectUntil;

                short activeLeader = ResolveLeaderId(human.Thread.ActiveAction?.Callee);
                if (activeLeader != 0)
                    _humanRecentObjectsUntilTick[activeLeader] = protectUntil;

                foreach (var q in human.Thread.Queue)
                {
                    if (q?.Callee == null) continue;
                    if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                        continue;
                    short qLeader = ResolveLeaderId(q.Callee);
                    if (qLeader != 0)
                        _humanRecentObjectsUntilTick[qLeader] = protectUntil;
                }
            }

            if (_humanRecentObjectsUntilTick.Count > 0)
            {
                List<short> expired = null;
                foreach (var kvp in _humanRecentObjectsUntilTick)
                {
                    if (_simTicksElapsed >= kvp.Value)
                    {
                        expired ??= new List<short>();
                        expired.Add(kvp.Key);
                    }
                }
                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++)
                        _humanRecentObjectsUntilTick.Remove(expired[i]);
                }
            }
        }

        private HashSet<short> CollectProtectedHumanLeaderObjIds(VM lot)
        {
            var targets = new HashSet<short>();
            foreach (var kvp in _humanRecentObjectsUntilTick)
            {
                if (_simTicksElapsed < kvp.Value)
                    targets.Add(kvp.Key);
            }

            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is not VMAvatar ava || ava.PersistID == 0 || IsNpc(ava.PersistID) || ava.Thread == null)
                    continue;

                short containerLeader = ResolveLeaderId(ava.Container);
                if (containerLeader != 0)
                    targets.Add(containerLeader);

                foreach (var q in ava.Thread.Queue)
                {
                    if (q?.Callee == null) continue;
                    if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                        continue;
                    short qLeader = ResolveLeaderId(q.Callee);
                    if (qLeader != 0)
                        targets.Add(qLeader);
                }
            }
            return targets;
        }

        private Dictionary<short, int> CollectNpcObjectUsageCounts(VM lot)
        {
            var counts = new Dictionary<short, int>();
            var perNpc = new HashSet<short>();

            foreach (var rec in _activeNpcs.Values)
            {
                perNpc.Clear();
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                {
                    short containerLeader = ResolveLeaderId(ava.Container);
                    if (containerLeader != 0)
                        perNpc.Add(containerLeader);

                    if (ava.Thread != null)
                    {
                        foreach (var q in ava.Thread.Queue)
                        {
                            if (q?.Callee == null) continue;
                            if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                                continue;
                            short qLeader = ResolveLeaderId(q.Callee);
                            if (qLeader != 0)
                                perNpc.Add(qLeader);
                        }
                    }
                }

                if (rec.PendingTargetLeaderObjId != 0 && _simTicksElapsed < rec.PendingTargetUntilSimTick)
                    perNpc.Add(rec.PendingTargetLeaderObjId);

                foreach (var leaderId in perNpc)
                {
                    counts[leaderId] = counts.TryGetValue(leaderId, out int c) ? c + 1 : 1;
                }
            }

            return counts;
        }

        private HashSet<uint> CollectActiveHumanIds(VM lot)
        {
            var ids = new HashSet<uint>();
            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is VMAvatar ava && ava.PersistID != 0 && !IsNpc(ava.PersistID) && !ava.Dead && ava.KillTimeout == -1)
                {
                    ids.Add(ava.PersistID);
                }
            }
            return ids;
        }

        private void BeginSpawnNextResidentNpc(VM lot, HashSet<uint> activeHumanIds)
        {
            HashSet<uint> excludedIds;
            HashSet<uint> leavingResidentIds;
            lock (_pendingSpawns)
            {
                excludedIds = new HashSet<uint>(_activeNpcs.Keys);
                excludedIds.UnionWith(_pendingSpawns);
                leavingResidentIds = new HashSet<uint>(
                    _activeNpcs.Values.Where(r => r.IsLotResident && r.LeaveRequested).Select(r => r.AvatarId));
            }

            _host.InBackground(() =>
            {
                uint chosenId = 0;
                try
                {
                    using var da = _daFactory.Get();
                    var freshLot = da.Lots.Get(_context.DbId);
                    if (freshLot == null)
                    {
                        _residentPoolExhausted = true;
                        return;
                    }

                    var roomies = da.Roommates.GetLotRoommates(freshLot.lot_id) ?? new List<DbRoommate>();

                    // Compare strictly by active human avatar_id (never user_id), because FreeSO Archive
                    // stores all archived avatars under shared user_id = 1.
                    bool humanIsLotResident = (freshLot.owner_id.HasValue && activeHumanIds.Contains(freshLot.owner_id.Value))
                        || roomies.Any(r => r.is_pending == 0 && activeHumanIds.Contains(r.avatar_id));

                    if (humanIsLotResident)
                    {
                        LOG.Info("Lot {0} ('{1}', cat={2}, owner={3}): active human avatar(s) [{4}] are owner/roommate; keeping own-lot visitor rules (skipping resident NPCs).",
                            freshLot.lot_id, freshLot.name, freshLot.category, freshLot.owner_id ?? 0, string.Join(",", activeHumanIds));
                        _residentPoolExhausted = true;
                        return;
                    }

                    var orderedCandidateIds = new List<uint>();
                    var seen = new HashSet<uint>();
                    if (freshLot.owner_id.HasValue && freshLot.owner_id.Value > 0 && seen.Add(freshLot.owner_id.Value))
                        orderedCandidateIds.Add(freshLot.owner_id.Value);

                    foreach (var r in roomies.Where(r => r.is_pending == 0).OrderByDescending(r => r.permissions_level))
                    {
                        if (r.avatar_id > 0 && seen.Add(r.avatar_id))
                            orderedCandidateIds.Add(r.avatar_id);
                    }

                    if (orderedCandidateIds.Count == 0)
                    {
                        LOG.Info("Lot {0} ('{1}', cat={2}): no real owner/roommate residents found in DB.",
                            freshLot.lot_id, freshLot.name, freshLot.category);
                        _residentPoolExhausted = true;
                        return;
                    }

                    uint? systemUserId = _cachedSystemUserId ?? SoloNpcSeeder.GetSystemUserId(da);
                    var skippedReasons = new List<string>();
                    bool anyResidentStillLeaving = false;
                    DbAvatar chosen = null;
                    User chosenUser = null;

                    foreach (var candId in orderedCandidateIds)
                    {
                        if (leavingResidentIds.Contains(candId))
                        {
                            skippedReasons.Add($"{candId}:leaving-now");
                            anyResidentStillLeaving = true;
                            continue;
                        }
                        if (excludedIds.Contains(candId))
                        {
                            skippedReasons.Add($"{candId}:already-active");
                            continue;
                        }
                        if (activeHumanIds.Contains(candId))
                        {
                            skippedReasons.Add($"{candId}:active-human");
                            continue;
                        }

                        var cand = da.Avatars.Get(candId);
                        if (cand == null)
                        {
                            skippedReasons.Add($"{candId}:not-found");
                            continue;
                        }
                        if (systemUserId.HasValue && cand.user_id == systemUserId.Value)
                        {
                            skippedReasons.Add($"{candId}:system-npc-pool");
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(cand.name) || cand.head == 0 || cand.body == 0)
                        {
                            skippedReasons.Add($"{candId}:invalid-avatar-data");
                            continue;
                        }
                        if (da.AvatarClaims.GetByAvatarID(cand.avatar_id) != null)
                        {
                            skippedReasons.Add($"{candId}:active-claim");
                            continue;
                        }

                        var user = da.Users.GetById(cand.user_id);
                        if (user == null)
                        {
                            skippedReasons.Add($"{candId}:missing-user");
                            continue;
                        }

                        chosen = cand;
                        chosenUser = user;
                        break;
                    }

                    if (chosen == null)
                    {
                        if (anyResidentStillLeaving)
                        {
                            LOG.Info("Lot {0} ('{1}', cat={2}, owner={3}): real resident(s) still leaving; will retry spawn (candidates={4}; skipped=[{5}]).",
                                freshLot.lot_id, freshLot.name, freshLot.category, freshLot.owner_id ?? 0, orderedCandidateIds.Count, string.Join(", ", skippedReasons));
                            return;
                        }

                        LOG.Info("Lot {0} ('{1}', cat={2}, owner={3}): real resident spawn complete/exhausted (candidates={4}; skipped=[{5}]).",
                            freshLot.lot_id, freshLot.name, freshLot.category, freshLot.owner_id ?? 0, orderedCandidateIds.Count, string.Join(", ", skippedReasons));
                        _residentPoolExhausted = true;
                        return;
                    }

                    LOG.Info("Lot {0} ('{1}', cat={2}, owner={3}): found {4} real resident(s); selected '{5}' (id={6}){7}.",
                        freshLot.lot_id, freshLot.name, freshLot.category, freshLot.owner_id ?? 0, orderedCandidateIds.Count, chosen.name, chosen.avatar_id,
                        skippedReasons.Count > 0 ? $"; skipped=[{string.Join(", ", skippedReasons)}]" : "");

                    chosenId = chosen.avatar_id;
                    lock (_pendingSpawns)
                    {
                        if (!_pendingSpawns.Add(chosenId))
                            return;
                    }

                    // Protect archived resident budget so SQLite's budget < 0 trigger never aborts transactions.
                    if (chosen.budget < SoloNpcSeeder.MIN_NPC_BUDGET)
                    {
                        int delta = SoloNpcSeeder.MIN_NPC_BUDGET - chosen.budget;
                        if (delta > 0)
                        {
                            var tx = da.Avatars.Transaction(uint.MaxValue, chosen.avatar_id, delta, 0);
                            if (tx != null && tx.success)
                                chosen.budget = SoloNpcSeeder.MIN_NPC_BUDGET;
                        }
                    }

                    if (chosen.motive_data == null || chosen.motive_data.Length < 32)
                    {
                        var healthy = new short[16];
                        for (int i = 0; i < 16; i++) healthy[i] = 80;
                        healthy[(int)VMMotive.SleepState] = 0;
                        var bytes = new byte[32];
                        for (int i = 0; i < 16; i++)
                        {
                            bytes[i * 2] = (byte)(healthy[i] >> 8);
                            bytes[i * 2 + 1] = (byte)healthy[i];
                        }
                        chosen.motive_data = bytes;
                    }

                    var origOutfits = new ResidentOutfitSnapshot(
                        chosen.body,
                        chosen.body_swimwear,
                        chosen.body_sleepwear,
                        chosen.body_current);

                    var rels = da.Relationships.GetOutgoing(chosenId);
                    var jobinfo = da.Avatars.GetJobLevels(chosenId);
                    var myRoomieLots = da.Roommates.GetAvatarsLots(chosenId);
                    var myIgnored = da.Bookmarks.GetAvatarIgnore(chosenId);

                    var state = _buildStateFromDb(chosen, chosenUser, rels, jobinfo, myRoomieLots, myIgnored);
                    state.Budget = (uint)Math.Max(0, chosen.budget);
                    if (state.DefaultSuits.Swimwear.ID == 0)
                        state.DefaultSuits.Swimwear.ID = chosen.gender == DbAvatarGender.female ? FEMALE_SWIMWEAR : MALE_SWIMWEAR;
                    if (state.DefaultSuits.Sleepwear.ID == 0)
                        state.DefaultSuits.Sleepwear.ID = chosen.gender == DbAvatarGender.female ? FEMALE_SLEEPWEAR : MALE_SLEEPWEAR;
                    if (state.BodyOutfit == 0)
                        state.BodyOutfit = state.DefaultSuits.Daywear.ID;

                    // Preserve natural resident permissions (never downgrade to Visitor, so furniture ownership stays intact).
                    if (freshLot.owner_id.HasValue && freshLot.owner_id.Value == chosenId)
                    {
                        state.Permissions = VMTSOAvatarPermissions.Owner;
                    }
                    else
                    {
                        var roomieEntry = roomies.FirstOrDefault(r => r.is_pending == 0 && r.avatar_id == chosenId);
                        if (roomieEntry != null)
                        {
                            state.Permissions = roomieEntry.permissions_level >= 2
                                ? VMTSOAvatarPermissions.Owner
                                : (roomieEntry.permissions_level == 1
                                    ? VMTSOAvatarPermissions.BuildBuyRoommate
                                    : VMTSOAvatarPermissions.Roommate);
                        }
                        else if (state.Permissions == VMTSOAvatarPermissions.Admin || state.Permissions == VMTSOAvatarPermissions.Visitor)
                        {
                            state.Permissions = VMTSOAvatarPermissions.Roommate;
                        }
                    }

                    state.AvatarFlags &= ~(VMTSOAvatarFlags.CanBeRoommate | VMTSOAvatarFlags.Debug | VMTSOAvatarFlags.Mayor);
                    state.AvatarFlags |= VMTSOAvatarFlags.SoloOfflineNpc;

                    _enqueueLotAction(() =>
                    {
                        bool spawned = false;
                        try
                        {
                            if (lot == null || lot.Aborting || !IsLotOwnerNpcsEnabled())
                                return;

                            if (lot.GetAvatarByPersist(chosenId) != null)
                                return;

                            int maxNpcs = GetMaxNpcs();
                            int activeResidentCount = _activeNpcs.Values.Count(r => r.IsLotResident && !r.LeaveRequested);
                            if (activeResidentCount >= maxNpcs)
                                return;

                            int activeNonLeavingTotal = _activeNpcs.Values.Count(r => !r.LeaveRequested);
                            if (activeNonLeavingTotal >= maxNpcs)
                            {
                                var visitorToDismiss = _activeNpcs.Values.FirstOrDefault(r => !r.IsLotResident && !r.LeaveRequested);
                                if (visitorToDismiss != null)
                                {
                                    visitorToDismiss.LeaveRequested = true;
                                    var visAva = lot.GetAvatarByPersist(visitorToDismiss.AvatarId);
                                    if (visAva != null && !visAva.Dead && visAva.KillTimeout == -1)
                                    {
                                        lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = visitorToDismiss.AvatarId });
                                        LOG.Info("Dismissing generic visitor NPC {0} on lot {1} to make room for real resident '{2}' (id={3}).",
                                            visitorToDismiss.AvatarId, _context.DbId, state.Name, chosenId);
                                    }
                                }
                            }

                            int currentHour = lot.Context.Clock?.Hours ?? 12;
                            ClampResidentArrivalMotives(state.MotiveData, currentHour, IsResidentialLot(), _rng);

                            lock (_residentOutfitSnapshots)
                            {
                                _residentOutfitSnapshots[chosenId] = origOutfits;
                            }

                            _activeNpcs[chosenId] = new ActiveNpcRecord
                            {
                                AvatarId = chosenId,
                                JoinedSimTick = _simTicksElapsed,
                                PlannedLeaveSimTick = long.MaxValue,
                                LastDecisionSimTick = _simTicksElapsed,
                                IdleSinceSimTick = _simTicksElapsed,
                                NextDecisionSimTick = _simTicksElapsed + _rng.Next(45, 120),
                                GraceUntilSimTick = _simTicksElapsed + JOIN_GRACE_TICKS,
                                LeaveRequested = false,
                                IsLotResident = true,
                            };

                            lot.ForwardCommand(new VMNetSimJoinCmd
                            {
                                ActorUID = chosenId,
                                AvatarState = state,
                            });
                            spawned = true;
                            LOG.Info("Real lot resident NPC '{0}' (id={1}, perm={2}) joining lot {3} (owner={4}, hour={5:00}).",
                                state.Name, chosenId, state.Permissions, _context.DbId, freshLot.owner_id ?? 0, currentHour);
                        }
                        finally
                        {
                            lock (_pendingSpawns) _pendingSpawns.Remove(chosenId);
                            if (!spawned)
                            {
                                _activeNpcs.Remove(chosenId);
                                lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Remove(chosenId);
                            }
                        }
                    });
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "LotNpcManager failed while spawning real resident NPC for lot {0}.", _context.DbId);
                    if (chosenId != 0)
                    {
                        lock (_pendingSpawns) _pendingSpawns.Remove(chosenId);
                    }
                }
                finally
                {
                    _residentSpawnInFlight = false;
                }
            });
        }

        private void BeginSpawnNextNpc(VM lot)
        {
            HashSet<uint> excludedIds;
            HashSet<uint> recentlyDeparted;
            lock (_pendingSpawns)
            {
                excludedIds = new HashSet<uint>(_activeNpcs.Keys);
                excludedIds.UnionWith(_pendingSpawns);
                recentlyDeparted = new HashSet<uint>(
                    _recentlyDepartedUntilTick.Where(kv => _simTicksElapsed < kv.Value).Select(kv => kv.Key));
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
                    {
                        _cachedSystemUserId = SoloNpcSeeder.GetSystemUserId(da);
                        if (!_cachedSystemUserId.HasValue && _config.Archive != null && _lotPersist != null)
                        {
                            _cachedSystemUserId = SoloNpcSeeder.EnsureSeeded(
                                _daFactory, FSO.Content.Content.Get(), _lotPersist.shard_id, _config.Archive);
                        }
                    }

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

                    // Prefer neighbors who haven't just left so they don't immediately bounce back in.
                    var freshCandidates = candidates.Where(a => !recentlyDeparted.Contains(a.avatar_id)).ToList();
                    if (freshCandidates.Count > 0)
                        candidates = freshCandidates;

                    DbAvatar chosen = candidates[_bgRng.Next(candidates.Count)];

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
                    ClampArrivalMotives(state.MotiveData, _bgRng);

                    _enqueueLotAction(() =>
                    {
                        bool spawned = false;
                        try
                        {
                            if (lot == null || lot.Aborting || !AreGenericVisitorsAllowedOnLot())
                                return;

                            int currentHour = lot.Context.Clock?.Hours ?? 12;
                            if (IsResidentialLot() && IsResidentialQuietHours(currentHour))
                                return;

                            if (lot.GetAvatarByPersist(chosenId) != null)
                                return;

                            if (_activeNpcs.Count >= GetEffectiveMaxNpcs(currentHour))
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
                                IdleSinceSimTick = _simTicksElapsed,
                                NextDecisionSimTick = _simTicksElapsed + _rng.Next(60, 150),
                                GraceUntilSimTick = _simTicksElapsed + JOIN_GRACE_TICKS,
                                LeaveRequested = false,
                            };

                            lot.ForwardCommand(new VMNetSimJoinCmd
                            {
                                ActorUID = chosenId,
                                AvatarState = state,
                            });
                            spawned = true;
                            LOG.Info("NPC neighbor '{0}' (id={1}) joining lot {2} (category={3}, admit={4}, hour={5:00}, flag=SoloOfflineNpc).",
                                state.Name, chosenId, _context.DbId, _lotPersist.category, _lotPersist.admit_mode, currentHour);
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

        private static void ClampResidentArrivalMotives(short[] motives, int currentHour, bool isResidential, Random rng)
        {
            if (motives == null || motives.Length < 16) return;

            bool isNight = isResidential && (currentHour >= 23 || currentHour < 7);
            motives[(int)VMMotive.SleepState] = 0;
            if (motives[(int)VMMotive.Bladder] < 55) motives[(int)VMMotive.Bladder] = 55;
            if (motives[(int)VMMotive.Hygiene] < 55) motives[(int)VMMotive.Hygiene] = 55;
            if (motives[(int)VMMotive.Mood] < 40) motives[(int)VMMotive.Mood] = 40;

            if (isNight)
            {
                if (motives[(int)VMMotive.Energy] > 20)
                    motives[(int)VMMotive.Energy] = (short)rng.Next(-10, 20);
            }
            else
            {
                if (motives[(int)VMMotive.Energy] < 55) motives[(int)VMMotive.Energy] = 55;
                if (motives[(int)VMMotive.Hygiene] < 60) motives[(int)VMMotive.Hygiene] = 60;
                motives[(int)VMMotive.Fun] = (short)rng.Next(30, 46);
                motives[(int)VMMotive.Social] = (short)rng.Next(40, 56);
                motives[(int)VMMotive.Comfort] = (short)rng.Next(45, 61);
                motives[(int)VMMotive.Hunger] = (short)rng.Next(50, 66);
            }
        }

        private static void ClampArrivalMotives(short[] motives, Random rng)
        {
            if (motives == null || motives.Length < 16) return;

            // Keep basic survival needs comfortable so NPCs don't immediately leave or steal beds/showers.
            if (motives[(int)VMMotive.Energy] < 55) motives[(int)VMMotive.Energy] = 55;
            if (motives[(int)VMMotive.Bladder] < 55) motives[(int)VMMotive.Bladder] = 55;
            if (motives[(int)VMMotive.Hygiene] < 60) motives[(int)VMMotive.Hygiene] = 60;
            if (motives[(int)VMMotive.Mood] < 40) motives[(int)VMMotive.Mood] = 40;
            motives[(int)VMMotive.SleepState] = 0;

            // Nudge recreational/social motives into natural scoring ranges so VMFindBestAction curves fire on arrival.
            motives[(int)VMMotive.Fun] = (short)rng.Next(30, 46);
            motives[(int)VMMotive.Social] = (short)rng.Next(40, 56);
            motives[(int)VMMotive.Comfort] = (short)rng.Next(45, 61);
            motives[(int)VMMotive.Hunger] = (short)rng.Next(50, 66);
        }

        private void ReconcileDepartedNpcs(VM lot)
        {
            List<uint> departed = null;
            foreach (var kvp in _activeNpcs)
            {
                var rec = kvp.Value;
                if (lot.GetAvatarByPersist(kvp.Key) == null && _simTicksElapsed >= rec.GraceUntilSimTick)
                {
                    departed ??= new List<uint>();
                    departed.Add(kvp.Key);
                }
            }

            if (departed != null)
            {
                for (int i = 0; i < departed.Count; i++)
                {
                    uint pid = departed[i];
                    bool wasResident = _activeNpcs.TryGetValue(pid, out var depRec) && depRec.IsLotResident;
                    _activeNpcs.Remove(pid);
                    lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Remove(pid);
                    if (!wasResident)
                    {
                        _recentlyDepartedUntilTick[pid] = _simTicksElapsed + RECENTLY_DEPARTED_COOLDOWN_TICKS;
                    }
                    _brain.ClearForNpc(pid);
                }
            }
        }

        public void OnHumanCountChanged(VM lot, int humanClientCount)
        {
            if (lot == null) return;
            if (humanClientCount != 1)
            {
                RequestAllLeave(lot);
            }
            else
            {
                _recentlyDepartedUntilTick.Clear();
                _residentPoolExhausted = false;
                _loggedQuietHours = false;
                _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_FIRST_SPAWN_DELAY_TICKS;
                _nextSpawnSimTick = _simTicksElapsed + FIRST_SPAWN_DELAY_TICKS;
            }
        }

        public void RequestResidentsLeave(VM lot)
        {
            if (lot == null || lot.Aborting) return;
            foreach (var rec in _activeNpcs.Values)
            {
                if (!rec.IsLotResident || rec.LeaveRequested) continue;
                rec.LeaveRequested = true;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                {
                    lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = rec.AvatarId });
                }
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
            lock (_residentOutfitSnapshots)
            {
                _residentOutfitSnapshots.Clear();
            }
            _humanRecentObjectsUntilTick.Clear();
            _recentlyDepartedUntilTick.Clear();
            _humanAvatarId = 0;
            _humanIdleSinceSimTick = -1;
            _humanIdleSinceRealTs = 0;
            _pendingFreeWillCalleeId = 0;
            _pendingFreeWillLeaderId = 0;
            _pendingFreeWillUntilSimTick = 0;
            _activeFreeWillActionUid = 0;
            _lastPlayerFreeWillDecisionSimTick = _simTicksElapsed;
            _residentSpawnInFlight = false;
            _residentPoolExhausted = false;
            _loggedQuietHours = false;
            _brain.ClearAll();
            _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_FIRST_SPAWN_DELAY_TICKS;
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
            _humanRecentObjectsUntilTick.Clear();
            _recentlyDepartedUntilTick.Clear();
            _humanIdleSinceSimTick = -1;
            _humanIdleSinceRealTs = 0;
            _pendingFreeWillCalleeId = 0;
            _pendingFreeWillLeaderId = 0;
            _pendingFreeWillUntilSimTick = 0;
            _activeFreeWillActionUid = 0;
            _loggedQuietHours = false;
            _brain.ClearAll();

            if (ids.Count == 0)
            {
                lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Clear();
                return;
            }

            var liveNpcs = new List<VMAvatar>();
            for (int i = 0; i < ids.Count; i++)
            {
                var ava = lot.GetAvatarByPersist(ids[i]);
                if (ava != null)
                    liveNpcs.Add(ava);
            }

            if (liveNpcs.Count == 0)
            {
                lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Clear();
                return;
            }

            try
            {
                _saveAvatars(liveNpcs, true);
            }
            catch (Exception ex)
            {
                LOG.Warn(ex, "Failed to save NPC avatars before shutdown on lot {0}.", _context.DbId);
            }
            finally
            {
                lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Clear();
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
