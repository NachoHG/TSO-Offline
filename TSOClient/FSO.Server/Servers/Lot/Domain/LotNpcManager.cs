using FSO.Common;
using FSO.Common.Enum;
using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.Server.Database.DA;
using FSO.Server.Database.DA.Avatars;
using FSO.Server.Database.DA.Lots;
using FSO.Server.Database.DA.Relationships;
using FSO.Server.Database.DA.Roommates;
using FSO.Server.Database.DA.Users;
using FSO.Server.Protocol.Gluon.Model;
using FSO.Server.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.EODs.Handlers;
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

        // Phase 3B: Ask resident for Group Meal & automatic resident lot maintenance
        private const long ASK_FOOD_COOLDOWN_TICKS = 30 * 8;
        private const long ASK_FOOD_ANNOUNCE_TIMEOUT_TICKS = 30 * 180;
        private const long MAINTENANCE_FIRST_SCAN_DELAY_TICKS = 300;   // ~2 TSO sim min (~10 s real at 1x)
        private const long MAINTENANCE_SCAN_INTERVAL_TICKS = 600;      // 4 TSO sim minutes
        private const double MAINTENANCE_SCAN_MIN_REAL_SECONDS = 4.0;
        private const long SERVICE_CALL_COOLDOWN_TICKS = 150 * 60;     // 60 TSO sim minutes
        private const long DIRECT_MAINT_COOLDOWN_TICKS = 150 * 15;     // 15 TSO sim minutes
        private const int MAX_MAINTENANCE_SCAN_OBJECTS = 120;

        private const uint GUID_NPC_CONTROLLER = 0x70F69082;
        private const uint GUID_NPC_MAID = 0xC61931DC;
        private const uint GUID_NPC_REPAIRMAN = 0x565AA54B;
        private const uint GUID_NPC_GARDENER = 0xD62B91B4;
        private const uint GUID_PHONE_TABLE = 0x86E0BBB5;
        private const uint GUID_PHONE_WALL = 0x6B264238;
        private const uint GUID_ASH = 0x63416BA1;
        private const uint GUID_ROACHES = 0x4415A98E;
        private const uint GUID_TRASH_PILE = 0x7F907075;
        private const uint GUID_CRAFTED_GNOME = 0xC14849AC;
        private const long STATION_CLEANUP_RETRY_COOLDOWN_TICKS = 30 * 15;
        private const int MAX_STATION_CLEANUP_ATTEMPTS = 2;

        private static readonly HashSet<uint> KnownFoodGuids =
        [
            0x15866694, // Food - Regular Group Meal
            0xA9FE9873, // Food - BBQ Group
            0x626DCAF8, // Food - Unleashed Group Dinner
            0xBF62F653, // Food - Regular Meal
            0x500DC12B, // Food - Light Meal
            0x543BE3FE, // Food - Pizza Box
            0xD4EAB5F6, // Food - Pizza Slice
            0x96ECF350, // Food - Fruit Cake
            0xD6905815, // Food - Fruitcake Slice
            0xF301E375, // Food - Bag of Chips
            0xAD005D05, // Food - Chocolates
            0x8816C7C2, // Food - BBQ Single
            0x624F9A65, // Food - Unleashed Regular Meal
            0x62F8EF2A, // Food - Unleashed Light Meal
            0x6290FE90, // Food - Unleashed BBQ Single
            0x621EB5C2, // Food - Unleashed Cajun Shrimp
            0x62C098A7, // Food - Unleashed Pastry
            0x8E3520BD, // Buffet Table
        ];

        private static readonly HashSet<string> KnownFoodFilenames = new(StringComparer.OrdinalIgnoreCase)
        {
            "food.iff",
            "foodunleashed.iff",
            "turkey.iff",
            "birthdaycake.iff",
            "weddingcake.iff",
            "icecream.iff",
            "buffettable.iff",
            "buffettablevacation.iff",
            "oj-rest-food.iff",
        };

        private sealed class ActiveNpcRecord
        {
            public uint AvatarId;
            public long JoinedSimTick;
            public long PlannedLeaveSimTick;
            public long LastDecisionSimTick;
            public long IdleSinceSimTick = -1;
            public long NextDecisionSimTick;
            public long NextReactiveSimTick;
            public long GraceUntilSimTick;
            public short PendingTargetLeaderObjId;
            public long PendingTargetUntilSimTick;
            public bool LateNightCurfew;
            public bool LeaveRequested;
            public bool IsLotResident;
            public bool IsTemporaryCoopBot;
            public short LastWorkedStationLeaderId;
            public long LastWorkedStationSimTick;
            public long NextStationCleanupSimTick;
            public int StationCleanupAttempts;
            public bool PendingFoodReadyAnnouncement;
            public long PendingFoodRequestedSimTick;
            public long PendingFoodExpiresSimTick;
            public bool SawResidentCooking;
            public HashSet<short> FoodObjIdsBeforeCook;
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
        private readonly Dictionary<uint, long> _askFoodCooldownUntilTick = new();
        private readonly Dictionary<short, uint> _botOwnedStationLeaders = new();
        private readonly HashSet<short> _humanOwnedStationLeaders = new();
        private readonly CoopBotCoordinator _coopCoordinator = new();
        private readonly JobLotBotCoordinator _jobBots = new();
        private readonly SocialSupportPlanner _socialSupport = new();
        private readonly NpcAutonomyBrain _brain = new();
        private readonly Random _rng = new();
        private readonly Random _bgRng = new();

        private const int MAX_JOB_BOT_REPLACEMENTS = 2;
        private const long CLOCK_IN_RETRY_TICKS = 90;
        private const long USABLE_OBJECT_COUNT_REFRESH_TICKS = 1800;
        private const long WAVE_CHANGE_MIN_TICKS = 150 * 45; // 45 TSO sim min
        private const long WAVE_CHANGE_MAX_TICKS = 150 * 90; // 90 TSO sim min

        internal double MinRealSecondsBetweenSpawns { get; set; } = NpcPopulationPolicy.MIN_REAL_SECONDS_BETWEEN_SPAWNS;
        internal double BrainEvalMinRealMs { get; set; } = BRAIN_EVAL_MIN_REAL_MS;
        internal SocialSupportPlanner SocialSupport => _socialSupport;
        internal double SocialSupportMinRealSeconds
        {
            get => _socialSupport.MinRealSecondsBetweenSupport;
            set => _socialSupport.MinRealSecondsBetweenSupport = value;
        }

        internal static double GetAdaptiveBrainEvalIntervalMs(int waitingNpcCount, double baseMs)
        {
            if (baseMs <= 0.0) return 0.0;
            if (waitingNpcCount >= 10) return baseMs / 3.0;
            if (waitingNpcCount >= 5) return baseMs * 0.5;
            return baseMs;
        }

        private long _simTicksElapsed;
        private long _nextResidentSpawnSimTick = RESIDENT_FIRST_SPAWN_DELAY_TICKS;
        private long _nextSpawnSimTick = FIRST_SPAWN_DELAY_TICKS;
        private long _lastSpawnRealTs;
        private long _lastStaggeredLeaveSimTick = -NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS;
        private int _cachedUsableObjectCount = -1;
        private long _lastUsableObjectCountSimTick;
        private int _waveOffset;
        private long _nextWaveChangeSimTick = WAVE_CHANGE_MIN_TICKS;
        private NpcDensity _lastObservedDensity;
        private long _lastReactiveSimTick;
        private long _lastBrainEvalTimestamp;
        private uint _humanAvatarId;
        private long _humanIdleSinceSimTick = -1;
        private long _humanIdleSinceRealTs;
        private long _lastPlayerFreeWillDecisionSimTick;
        private short _pendingFreeWillCalleeId;
        private short _pendingFreeWillLeaderId;
        private int _pendingFreeWillInteraction;
        private short _pendingFreeWillParam0;
        private long _pendingFreeWillUntilSimTick;
        private ushort _activeFreeWillActionUid;
        private short _activeFreeWillLeaderId;
        private long _activeFreeWillStartedSimTick;
        private long _lastFreeWillCancelCheckSimTick;
        private bool _wasNpcNeighborsEnabled;
        private bool _wasLotOwnerNpcsEnabled;
        private bool _wasCoopBotsEnabled;
        private uint _humanActiveStationGuid;
        private CoopStationCategory _humanActiveStationCategory;
        private long _lastTempCoopSpawnTick;
        private int _jobLotBotQuota;
        private int _jobLotReplacements;
        private long _lastClockInOrderTick;
        private bool _residentSpawnInFlight;
        private bool _residentPoolExhausted;
        private int _roundRobinIndex;
        private uint? _cachedSystemUserId;
        private bool _loggedQuietHours;
        private long _nextMaintenanceScanSimTick = MAINTENANCE_FIRST_SCAN_DELAY_TICKS;
        private long _lastMaintenanceScanRealTs;
        private long _repairServiceCooldownUntilTick;
        private long _maidServiceCooldownUntilTick;
        private long _gardenerServiceCooldownUntilTick;
        private long _directRepairCooldownUntilTick;
        private long _directCleanCooldownUntilTick;
        private long _directGardenCooldownUntilTick;
        private bool _ownerBudgetGuardChecked;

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
            _wasCoopBotsEnabled = IsCoopBotsEnabled();
            _lastObservedDensity = SoloOfflineConfig.ClampNpcDensity(_config.Archive?.SoloOffline?.NpcDensity ?? NpcDensity.Animado);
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

        private bool IsSocialSupportEnabled()
        {
            return IsNpcNeighborsMasterEnabled()
                && (_config.Archive?.SoloOffline?.EnableSocialSupport ?? true);
        }

        private bool IsResidentLotMaintenanceEnabled()
        {
            return IsLotOwnerNpcsEnabled()
                && (_config.Archive?.SoloOffline?.EnableResidentLotMaintenance ?? true);
        }

        private bool IsCoopBotsEnabled()
        {
            return IsNpcNeighborsMasterEnabled()
                && (_config.Archive?.SoloOffline?.EnableCoopBots ?? true);
        }

        private bool IsPlayerFreeWillEnabled()
        {
            return (_config.Archive?.IsSoloOffline ?? false)
                && (_config.Archive?.SoloOffline?.EnablePlayerFreeWill ?? false);
        }

        private bool CanOperateOnLot(VM lot, int humanClientCount, bool isSpectatorMode)
        {
            if (!(_config.Archive?.IsSoloOffline ?? false)) return false;
            if (!IsHumanCountAllowed(humanClientCount)) return false;
            if (isSpectatorMode) return false;
            if (_isUnownedLot || _context.Action.IsCleanup()) return false;
            if (_lotPersist == null) return false;
            // JobLots are always transient, so the transient check has to know the kind of lot first.
            if (!JobLotPolicy.IsLotTypeAllowed(_isTransientLot, _isJobLot, GetJobLotKind(lot))) return false;
            return !_isJobLot || IsCoopBotsEnabled();
        }

        private bool IsHumanCountAllowed(int humanClientCount)
        {
            return _isJobLot ? JobLotPolicy.AreJobBotsAllowed(humanClientCount) : humanClientCount == 1;
        }

        private JobLotKind GetJobLotKind(VM lot)
        {
            if (!_isJobLot) return JobLotKind.None;
            var kind = JobLotPolicy.ParseKind(_lotPersist?.name);
            if (kind == JobLotKind.None && lot?.EODHost?.GetFirstHandler<VMEODNightclubControllerPlugin>() != null)
                return JobLotKind.Nightclub;
            return kind;
        }

        private bool IsResidentialLot()
        {
            return NpcPopulationPolicy.IsResidentialCategory(_lotPersist.category);
        }

        internal static bool IsResidentialQuietHours(int hour)
        {
            return hour >= 22 || hour < 8;
        }

        internal static bool IsResidentialLateNight(int hour)
        {
            return hour >= 23 || hour < 7;
        }

        private NpcDensity GetCurrentDensity()
        {
            return SoloOfflineConfig.ClampNpcDensity(_config.Archive?.SoloOffline?.NpcDensity ?? NpcDensity.Animado);
        }

        private int GetUsableObjectCount(VM lot)
        {
            if (lot?.Entities == null)
                return -1;

            if (_cachedUsableObjectCount >= 0 && (_simTicksElapsed - _lastUsableObjectCountSimTick) < USABLE_OBJECT_COUNT_REFRESH_TICKS)
                return _cachedUsableObjectCount;

            int count = 0;
            var seenLeaders = new HashSet<short>();
            foreach (var ent in lot.Entities)
            {
                if (ent is not VMGameObject go || go.Dead || go.Disabled > 0 || go.Position == LotTilePos.OUT_OF_WORLD)
                    continue;
                var leader = go.MultitileGroup?.GetInteractionGroupLeader(go) ?? go;
                if (leader == null || leader.Dead || !seenLeaders.Add(leader.ObjectID))
                    continue;
                var def = leader.MasterDefinition ?? leader.Object?.OBJ;
                if (def == null) continue;
                bool hasRatings = def.RatingComfort > 0 || def.RatingFun > 0 || def.RatingHunger > 0
                    || def.RatingBladder > 0 || def.RatingHygiene > 0 || def.RatingEnergy > 0
                    || def.RatingSkillFlags != 0;
                if (hasRatings || (def.FunctionFlags & (1 | 8 | 16 | 32)) != 0)
                    count++;
            }

            _cachedUsableObjectCount = count;
            _lastUsableObjectCountSimTick = _simTicksElapsed;
            return count;
        }

        private int GetEffectiveMaxNpcs(VM lot, int humanCount, int currentHour)
        {
            var soloCfg = _config.Archive?.SoloOffline;
            var density = GetCurrentDensity();
            int usableObjects = GetUsableObjectCount(lot);
            return NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                _lotPersist.category,
                density,
                humanCount,
                currentHour,
                usableObjectCount: usableObjects,
                waveOffset: IsResidentialLot() ? 0 : _waveOffset,
                configuredResidentialCap: soloCfg?.MaxNpcsOnResidentialLot,
                configuredCommunityCap: soloCfg?.MaxNpcsOnCommunityLot);
        }

        private int GetMaxResidentSlots(VM lot, int humanCount, int currentHour)
        {
            int effectiveMax = GetEffectiveMaxNpcs(lot, humanCount, currentHour);
            return NpcPopulationPolicy.GetMaxResidentSlots(effectiveMax, GetCurrentDensity());
        }

        private List<VMAvatar> CollectActiveHumans(VM lot)
        {
            var list = new List<VMAvatar>();
            if (lot?.Context?.ObjectQueries?.Avatars == null)
                return list;

            foreach (var ent in lot.Context.ObjectQueries.Avatars)
            {
                if (ent is VMAvatar ava && ava.PersistID != 0 && !IsNpc(ava.PersistID) && !ava.Dead && ava.KillTimeout == -1)
                    list.Add(ava);
            }
            return list;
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

            if (!CanOperateOnLot(lot, humanClientCount, isSpectatorMode))
            {
                if (_activeNpcs.Count > 0 || _coopCoordinator.HasActiveSession)
                    RequestAllLeave(lot);
                return;
            }

            // Freeze all timers and decisions while paused.
            if (lot.SpeedMultiplier <= 0 || simTicksAdvanced <= 0)
                return;

            _simTicksElapsed += simTicksAdvanced;

            // Dedicated minimal path for JobLots: only the bots that cover the empty positions of the shift.
            if (_isJobLot)
            {
                TickJobLot(lot);
                return;
            }

            int currentHour = lot.Context.Clock?.Hours ?? 12;
            bool isResidential = IsResidentialLot();
            bool npcNeighborsMaster = IsNpcNeighborsMasterEnabled();
            bool lotOwnerNpcsEnabled = IsLotOwnerNpcsEnabled();
            bool genericVisitorsAllowed = AreGenericVisitorsAllowedOnLot();
            bool playerFreeWillEnabled = IsPlayerFreeWillEnabled();

            // Always track human idle state cleanly every tick so manual orders immediately reset the timer.
            VMAvatar humanAvatar = UpdateHumanIdleState(lot);

            // Smartly cancel stale/long auto-initiated PlayerFreeWill actions (NEVER manual player orders!).
            if (playerFreeWillEnabled
                && humanAvatar != null
                && _activeFreeWillActionUid != 0
                && (_simTicksElapsed - _lastFreeWillCancelCheckSimTick) >= 30)
            {
                _lastFreeWillCancelCheckSimTick = _simTicksElapsed;
                TryInterruptStalePlayerFreeWillAction(lot, humanAvatar);
            }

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
                            _pendingFreeWillInteraction = fwIcmd.Interaction;
                            _pendingFreeWillParam0 = fwIcmd.Param0;
                            _pendingFreeWillUntilSimTick = _simTicksElapsed + PLAYER_FREE_WILL_PENDING_TICKS;
                            _activeFreeWillActionUid = 0;
                            _activeFreeWillLeaderId = 0;
                            _activeFreeWillStartedSimTick = 0;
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

            bool coopBotsEnabled = IsCoopBotsEnabled();
            if (!coopBotsEnabled && _wasCoopBotsEnabled)
            {
                _wasCoopBotsEnabled = false;
                if (_coopCoordinator.HasActiveSession)
                    _coopCoordinator.EndSession(lot, id => OnCoopBotReleased(lot, id));
                DismissOrphanedTemporaryCoopBots(lot);
                LOG.Info("SoloOffline: EnableCoopBots disabled on lot {0}; ended any active coop session.", _context.DbId);
            }
            else if (coopBotsEnabled && !_wasCoopBotsEnabled)
            {
                _wasCoopBotsEnabled = true;
                LOG.Info("SoloOffline: EnableCoopBots enabled on lot {0}.", _context.DbId);
            }

            bool residentialQuietHours = isResidential && IsResidentialQuietHours(currentHour);
            bool residentialLateNight = isResidential && IsResidentialLateNight(currentHour);

            var activeHumans = CollectActiveHumans(lot);
            int effectiveHumanCount = Math.Max(humanClientCount, activeHumans.Count);
            NpcDensity currentDensity = GetCurrentDensity();

            if (!isResidential && currentDensity != NpcDensity.Normal && _simTicksElapsed >= _nextWaveChangeSimTick)
            {
                _waveOffset = _rng.Next(-1, 2);
                _nextWaveChangeSimTick = _simTicksElapsed + _rng.Next((int)WAVE_CHANGE_MIN_TICKS, (int)WAVE_CHANGE_MAX_TICKS + 1);
            }
            else if (isResidential || currentDensity == NpcDensity.Normal)
            {
                _waveOffset = 0;
            }

            if (currentDensity != _lastObservedDensity)
            {
                if (currentDensity > _lastObservedDensity)
                {
                    _residentPoolExhausted = false;
                    _nextSpawnSimTick = Math.Min(_nextSpawnSimTick, _simTicksElapsed + NpcPopulationPolicy.STAGGER_FIRST_HALF_MIN_TICKS);
                }
                LOG.Info("SoloOffline: NpcDensity changed {0} -> {1} on lot {2}.", _lastObservedDensity, currentDensity, _context.DbId);
                _lastObservedDensity = currentDensity;
            }

            int effectiveMaxNpcs = GetEffectiveMaxNpcs(lot, effectiveHumanCount, currentHour);
            int maxResidentSlots = NpcPopulationPolicy.GetMaxResidentSlots(effectiveMaxNpcs, currentDensity);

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
                        bool inCoopSession = _coopCoordinator.IsCoopBot(kvp.Key);
                        if (!rec.IsLotResident && !inCoopSession)
                        {
                            if (rec.IsTemporaryCoopBot && !_coopCoordinator.HasActiveSession)
                            {
                                rec.LeaveRequested = true;
                                lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = kvp.Key });
                                LOG.Info("Temporary coop bot {0} leaving lot {1} (session ended).", kvp.Key, _context.DbId);
                                continue;
                            }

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
                            bool urgentDeparture = rec.LateNightCurfew || exhausted || lowHygieneResidential;
                            if (visitExpired || exhausted || lowHygieneResidential)
                            {
                                // Stagger voluntary visit-complete departures (at most 1 every 600 ticks).
                                if (!urgentDeparture
                                    && (_simTicksElapsed - _lastStaggeredLeaveSimTick) < NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS)
                                {
                                    continue;
                                }

                                // Give visitors one chance to sell/clear their own finished station work before departing.
                                if (coopBotsEnabled
                                    && visitExpired
                                    && !exhausted
                                    && rec.LastWorkedStationLeaderId != 0
                                    && rec.StationCleanupAttempts == 0
                                    && NpcAutonomyBrain.IsAvatarIdle(ava))
                                {
                                    var protectedBeforeLeave = CollectProtectedHumanLeaderObjIds(lot);
                                    if (TryDispatchBotStationCleanup(lot, ava, rec, protectedBeforeLeave))
                                    {
                                        rec.PlannedLeaveSimTick = _simTicksElapsed + 300;
                                        continue;
                                    }
                                }

                                rec.LeaveRequested = true;
                                _lastStaggeredLeaveSimTick = _simTicksElapsed;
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

                // Gradual excess trimming when density is lowered (visitors only; NEVER evict real lot residents or active coop bots).
                int activeRegularCount = _activeNpcs.Values.Count(r => !r.LeaveRequested && !r.IsTemporaryCoopBot);
                if (activeRegularCount > effectiveMaxNpcs
                    && (_simTicksElapsed - _lastStaggeredLeaveSimTick) >= NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS)
                {
                    var surplusVisitor = _activeNpcs.Values
                        .Where(r => !r.IsLotResident && !r.IsTemporaryCoopBot && !r.LeaveRequested && !_coopCoordinator.IsCoopBot(r.AvatarId))
                        .OrderBy(r => r.PlannedLeaveSimTick)
                        .FirstOrDefault();
                    if (surplusVisitor != null)
                    {
                        surplusVisitor.LeaveRequested = true;
                        _lastStaggeredLeaveSimTick = _simTicksElapsed;
                        _recentlyDepartedUntilTick[surplusVisitor.AvatarId] = _simTicksElapsed + RECENTLY_DEPARTED_COOLDOWN_TICKS;
                        var visAva = lot.GetAvatarByPersist(surplusVisitor.AvatarId);
                        if (visAva != null && !visAva.Dead && visAva.KillTimeout == -1)
                            lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = surplusVisitor.AvatarId });
                        LOG.Info("NPC visitor {0} leaving lot {1} gradually (density cap {2}, active {3}).",
                            surplusVisitor.AvatarId, _context.DbId, effectiveMaxNpcs, activeRegularCount);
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
            bool spawnTriggeredThisTick = false;

            if (lotOwnerNpcsEnabled && !_residentPoolExhausted && !_residentSpawnInFlight && _humanAvatarId != 0)
            {
                int activeResidentCount = _activeNpcs.Values.Count(r => r.IsLotResident && !r.LeaveRequested);
                if (activeResidentCount >= maxResidentSlots)
                {
                    // Resident cap reached: unblock generic visitor arrivals immediately (with 1+ reserved slot in Animado/Lleno).
                    _residentPoolExhausted = true;
                }
                else if ((activeResidentCount + pendingCount) < maxResidentSlots && _simTicksElapsed >= _nextResidentSpawnSimTick)
                {
                    var activeHumanIds = new HashSet<uint>(activeHumans.Select(h => h.PersistID));
                    if (activeHumanIds.Count > 0)
                    {
                        spawnTriggeredThisTick = true;
                        _residentSpawnInFlight = true;
                        _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_NEXT_SPAWN_INTERVAL_TICKS;
                        BeginSpawnNextResidentNpc(lot, activeHumanIds, effectiveHumanCount);
                    }
                }
            }

            // Priority 2: Generic Solo Offline neighbor visitors (never spawn 2 NPCs on the same tick).
            if (!spawnTriggeredThisTick && genericVisitorsAllowed && (_residentPoolExhausted || !lotOwnerNpcsEnabled))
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
                    int regularActiveOrPending = _activeNpcs.Values.Count(r => !r.LeaveRequested && !r.IsTemporaryCoopBot) + pendingCount;
                    long spawnNowTs = Stopwatch.GetTimestamp();
                    double sinceLastSpawnRealSec = _lastSpawnRealTs == 0
                        ? MinRealSecondsBetweenSpawns
                        : (spawnNowTs - _lastSpawnRealTs) / (double)Stopwatch.Frequency;

                    if (regularActiveOrPending < effectiveMaxNpcs
                        && _simTicksElapsed >= _nextSpawnSimTick
                        && sinceLastSpawnRealSec >= MinRealSecondsBetweenSpawns)
                    {
                        var (minInt, maxInt) = NpcPopulationPolicy.GetNextVisitorSpawnIntervalTicks(regularActiveOrPending, effectiveMaxNpcs);
                        _nextSpawnSimTick = _simTicksElapsed + _rng.Next(minInt, maxInt + 1);
                        _lastSpawnRealTs = spawnNowTs;
                        BeginSpawnNextNpc(lot, effectiveHumanCount, activeHumans.Select(h => h.PersistID).ToList());
                    }
                }
            }

            // Reactive handling: global human tracking + social support watchdog every 15 ticks,
            // and per-NPC reactive checks staggered by avatarId % REACTIVE_INTERVAL_TICKS.
            if (_simTicksElapsed - _lastReactiveSimTick >= REACTIVE_INTERVAL_TICKS)
            {
                _lastReactiveSimTick = _simTicksElapsed;
                UpdateHumanTracking(lot);

                if (_activeNpcs.Count > 0)
                {
                    var expiredSupports = _socialSupport.CheckActiveSupportWatchdog(lot, _simTicksElapsed, Stopwatch.GetTimestamp(), _rng.NextDouble());
                    for (int s = 0; s < expiredSupports.Count; s++)
                    {
                        var (sNpcId, sActionUid) = expiredSupports[s];
                        lot.ForwardCommand(new VMNetInteractionCancelCmd
                        {
                            ActorUID = sNpcId,
                            ActionUID = sActionUid,
                        });
                        LOG.Info("SocialSupport: cancelled timed-out support action (npc={0}, uid={1}).", sNpcId, sActionUid);
                    }

                    UpdatePendingFoodAnnouncements(lot, humanAvatar);
                }
            }

            if (_activeNpcs.Count > 0)
            {
                foreach (var rec in _activeNpcs.Values)
                {
                    if (_simTicksElapsed < rec.NextReactiveSimTick)
                        continue;
                    rec.NextReactiveSimTick = _simTicksElapsed + REACTIVE_INTERVAL_TICKS;

                    var ava = lot.GetAvatarByPersist(rec.AvatarId);
                    if (ava != null && ava.KillTimeout == -1)
                    {
                        bool isCoopBot = _coopCoordinator.IsCoopBot(rec.AvatarId);
                        _brain.HandleReactiveState(
                            lot,
                            ava,
                            _simTicksElapsed,
                            IsNpc,
                            isCoopBot,
                            isMaintenanceOrAskFood: rec.PendingFoodReadyAnnouncement,
                            humanActiveStationGuid: _humanActiveStationGuid,
                            humanActiveStationCategory: _humanActiveStationCategory);
                    }
                }
            }

            // Cooperative EOD bots (Code Cracker / Pizza Maker).
            _coopCoordinator.Tick(
                lot,
                humanAvatar,
                _simTicksElapsed,
                coopBotsEnabled,
                () => SelectCoopBotCandidates(lot),
                botId => _activeNpcs.TryGetValue(botId, out var r) && !r.LeaveRequested,
                botId => CancelCasualActionForCoopBot(lot, botId),
                shortage => RequestTemporaryCoopBotSpawns(lot, shortage),
                botId => OnCoopBotReleased(lot, botId));

            if (_activeNpcs.Count == 0) return;

            // Periodic resident lot maintenance (Hire Repairman / Maid / Gardener, or direct fallback).
            if (IsResidentLotMaintenanceEnabled()
                && _simTicksElapsed >= _nextMaintenanceScanSimTick
                && !(isResidential && residentialLateNight))
            {
                long maintNowTs = Stopwatch.GetTimestamp();
                double maintElapsedSec = _lastMaintenanceScanRealTs == 0
                    ? MAINTENANCE_SCAN_MIN_REAL_SECONDS
                    : (maintNowTs - _lastMaintenanceScanRealTs) / (double)Stopwatch.Frequency;
                if (maintElapsedSec >= MAINTENANCE_SCAN_MIN_REAL_SECONDS)
                {
                    _nextMaintenanceScanSimTick = _simTicksElapsed + MAINTENANCE_SCAN_INTERVAL_TICKS;
                    _lastMaintenanceScanRealTs = maintNowTs;
                    if (TryRunResidentLotMaintenance(lot, currentHour))
                        return;
                }
            }

            var npcIds = _activeNpcs.Keys.ToList();
            if (npcIds.Count == 0) return;

            // Count ready NPCs waiting for autonomy so thinking interval adapts to lot crowd size.
            int waitingReadyCount = 0;
            int bestIdx = -1;
            bool bestIsUrgent = false;
            long bestIdleSince = long.MaxValue;
            VMAvatar bestAva = null;
            ActiveNpcRecord bestRec = null;

            for (int i = 0; i < npcIds.Count; i++)
            {
                int rotatedIdx = (_roundRobinIndex + i) % npcIds.Count;
                uint candidateId = npcIds[rotatedIdx];
                if (!_activeNpcs.TryGetValue(candidateId, out var rec) || rec.LeaveRequested)
                    continue;
                if (_coopCoordinator.IsCoopBot(candidateId))
                    continue;
                if (_socialSupport.IsNpcInActiveSession(candidateId))
                    continue;
                if (_simTicksElapsed < rec.NextDecisionSimTick)
                    continue;
                if (_simTicksElapsed - rec.LastDecisionSimTick < NPC_DECISION_COOLDOWN_TICKS)
                    continue;

                var ava = lot.GetAvatarByPersist(candidateId);
                if (ava == null || !NpcAutonomyBrain.IsAvatarIdle(ava))
                    continue;

                waitingReadyCount++;
                bool isUrgent = NpcAutonomyBrain.HasUrgentNeed(ava);
                long idleSince = rec.IdleSinceSimTick >= 0 ? rec.IdleSinceSimTick : _simTicksElapsed;
                bool isBetter = bestIdx < 0
                    || (isUrgent && !bestIsUrgent)
                    || (isUrgent == bestIsUrgent && idleSince < bestIdleSince);
                if (isBetter)
                {
                    bestIdx = rotatedIdx;
                    bestIsUrgent = isUrgent;
                    bestIdleSince = idleSince;
                    bestAva = ava;
                    bestRec = rec;
                }
            }

            // Adaptive throttled autonomy evaluation: max 1 NPC decision per tick.
            long nowTs = Stopwatch.GetTimestamp();
            double elapsedRealMs = (nowTs - _lastBrainEvalTimestamp) * 1000.0 / Stopwatch.Frequency;
            double minEvalMs = GetAdaptiveBrainEvalIntervalMs(Math.Max(waitingReadyCount, _activeNpcs.Count > 0 ? 1 : 0), BrainEvalMinRealMs);
            if (_lastBrainEvalTimestamp != 0 && minEvalMs > 0.0 && elapsedRealMs < minEvalMs)
                return;

            // Non-intrusive social support (continuous "greening" session: Applaud / Serenade / Laugh / solo Talk To).
            if (!IsSocialSupportEnabled() || _coopCoordinator.HasActiveSession)
            {
                _socialSupport.AbortAllSessions(_simTicksElapsed, nowTs);
            }
            else if (activeHumans.Count > 0 && TryDispatchSocialSupport(lot, activeHumans, nowTs))
            {
                return;
            }

            if (bestIdx < 0 || bestAva == null || bestRec == null)
                return;

            bool allowSocialInit = _config.Archive?.SoloOffline?.NpcAllowSocialInit ?? true;
            bool humanIdleReady = _humanIdleSinceSimTick >= 0
                && (_simTicksElapsed - _humanIdleSinceSimTick) >= HUMAN_IDLE_BEFORE_SOCIAL_TICKS;
            bool humanOnSafeFreeWill = _activeFreeWillActionUid != 0
                && humanAvatar != null
                && !NpcAutonomyBrain.IsCriticalPrivateHumanAction(humanAvatar);
            bool humanEligibleForSocial = humanIdleReady || humanOnSafeFreeWill;
            var protectedHumanObjIds = CollectProtectedHumanLeaderObjIds(lot);

            // Clean up/sell bot's own finished station work before wandering away or leaving stations blocked.
            if (coopBotsEnabled
                && bestRec.LastWorkedStationLeaderId != 0
                && _simTicksElapsed >= bestRec.NextStationCleanupSimTick
                && TryDispatchBotStationCleanup(lot, bestAva, bestRec, protectedHumanObjIds))
            {
                bestRec.LastDecisionSimTick = _simTicksElapsed;
                _lastBrainEvalTimestamp = nowTs;
                _roundRobinIndex = (bestIdx + 1) % npcIds.Count;
                return;
            }

            var npcObjUsageCounts = CollectNpcObjectUsageCounts(lot);
            var leavingNpcIds = new HashSet<uint>(_activeNpcs.Values.Where(r => r.LeaveRequested).Select(r => r.AvatarId));
            var (activeNpcPositions, roomNpcOccupancy, activeActivityCounts) = CollectNpcSpatialAndActivityContext(lot, bestAva.PersistID);
            var (freeToiletCount, freeFridgeCount) = CountFreeToiletsAndFridges(lot, npcObjUsageCounts, protectedHumanObjIds);

            bestRec.LastDecisionSimTick = _simTicksElapsed;
            _lastBrainEvalTimestamp = nowTs;
            _roundRobinIndex = (bestIdx + 1) % npcIds.Count;

            uint bestId = bestAva.PersistID;
            var ctx = new NpcDecisionContext
            {
                SimTick = _simTicksElapsed,
                IsResidentialLot = isResidential,
                IsLotResident = bestRec.IsLotResident,
                CurrentHour = currentHour,
                AllowSocialInit = allowSocialInit,
                HumanEligibleForSocial = humanEligibleForSocial,
                IsPlayerFreeWill = false,
                EnableCoopBots = coopBotsEnabled,
                HumanActiveStationGuid = _humanActiveStationGuid,
                HumanActiveStationCategory = _humanActiveStationCategory,
                HumanOwnedStationLeaderIds = _humanOwnedStationLeaders,
                SuppressCoopMirroring = bestRec.PendingFoodReadyAnnouncement,
                ProtectedHumanLeaderObjIds = protectedHumanObjIds,
                NpcObjectUsageCounts = npcObjUsageCounts,
                ActiveNpcPositions = activeNpcPositions,
                RoomNpcOccupancy = roomNpcOccupancy,
                ActiveNpcActivityCounts = activeActivityCounts,
                FreeToiletCount = freeToiletCount,
                FreeFridgeCount = freeFridgeCount,
                HasHumanOnLot = activeHumans.Count > 0,
                LeavingNpcIds = leavingNpcIds,
                IsNpcFunc = IsNpc,
            };

            var cmd = _brain.DecideNextAction(lot, bestAva, ctx, out string decisionSummary);
            if (!string.IsNullOrEmpty(decisionSummary))
            {
                LOG.Info("NPC '{0}' (id={1}) decision: {2}", bestAva.Name, bestId, decisionSummary);
            }

            if (cmd != null)
            {
                bestRec.IdleSinceSimTick = -1;
                bestRec.NextDecisionSimTick = _simTicksElapsed + _rng.Next(120, 240);
                if (cmd is VMNetInteractionCmd icmd)
                {
                    var targetEnt = lot.GetObjectById(icmd.CalleeID);
                    short leaderId = ResolveLeaderId(targetEnt);
                    if (leaderId != 0)
                    {
                        bestRec.PendingTargetLeaderObjId = leaderId;
                        bestRec.PendingTargetUntilSimTick = _simTicksElapsed + PENDING_TARGET_HOLD_TICKS;

                        var leaderEnt = lot.GetObjectById(leaderId);
                        var stationCat = _brain.ClassifyCoopStation(leaderEnt);
                        if (NpcAutonomyBrain.IsPayoutWorkStation(stationCat)
                            && !_humanOwnedStationLeaders.Contains(leaderId))
                        {
                            _botOwnedStationLeaders[leaderId] = bestId;
                            bestRec.LastWorkedStationLeaderId = leaderId;
                            bestRec.LastWorkedStationSimTick = _simTicksElapsed;
                            bestRec.NextStationCleanupSimTick = _simTicksElapsed + 180;
                            bestRec.StationCleanupAttempts = 0;
                        }
                    }
                }
                lot.ForwardCommand(cmd);
            }
            else
            {
                bestRec.NextDecisionSimTick = _simTicksElapsed + _rng.Next(150, 300);
            }
        }

        private static bool IsInternalAutoContinuation(VMQueuedAction q)
        {
            return q != null && (q.Mode == VMQueueMode.ParentIdle || q.Flags.HasFlag(TTABFlags.FSOSkipPermissions));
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
                _activeFreeWillLeaderId = 0;
                _activeFreeWillStartedSimTick = 0;
                _pendingFreeWillUntilSimTick = 0;
                return null;
            }

            _humanAvatarId = human.PersistID;

            if (_pendingFreeWillUntilSimTick > 0 && _simTicksElapsed > _pendingFreeWillUntilSimTick)
            {
                _pendingFreeWillUntilSimTick = 0;
            }

            // Separate real user-dispatched actions from BHAV-pushed internal continuations (ParentIdle / FSOSkipPermissions)
            // and ignore VMQueueMode.ParentExit (automatic exit step of beds/chairs, never a competing player order).
            var userActions = new List<VMQueuedAction>();
            var internalActions = new List<VMQueuedAction>();
            var queue = human.Thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q == null) continue;
                if (q.Mode == VMQueueMode.Idle || q.Priority <= (short)VMQueuePriority.Idle)
                    continue;
                if (q.Mode == VMQueueMode.ParentExit)
                    continue;

                if (IsInternalAutoContinuation(q))
                    internalActions.Add(q);
                else
                    userActions.Add(q);
            }

            if (userActions.Count == 0 && internalActions.Count == 0)
            {
                _activeFreeWillActionUid = 0;
                _activeFreeWillLeaderId = 0;
                _activeFreeWillStartedSimTick = 0;
            }
            else if (_pendingFreeWillUntilSimTick > 0)
            {
                // Strict invariant #5: only adopt when there is exactly one user-dispatched action matching
                // callee/leader + InteractionNumber + Param0 identically to what FreeWill sent.
                if (userActions.Count == 1)
                {
                    var soleAction = userActions[0];
                    if (soleAction.Callee != null
                        && (soleAction.InteractionNumber & int.MaxValue) == _pendingFreeWillInteraction
                        && (soleAction.Args == null || soleAction.Args.Length == 0 || soleAction.Args[0] == _pendingFreeWillParam0)
                        && (soleAction.Callee.ObjectID == _pendingFreeWillCalleeId
                            || (_pendingFreeWillLeaderId != 0 && ResolveLeaderId(soleAction.Callee) == _pendingFreeWillLeaderId)))
                    {
                        _activeFreeWillActionUid = soleAction.UID;
                        _activeFreeWillLeaderId = ResolveLeaderId(soleAction.Callee);
                        _activeFreeWillStartedSimTick = _simTicksElapsed;
                        _pendingFreeWillUntilSimTick = 0;
                    }
                    else
                    {
                        _activeFreeWillActionUid = 0;
                        _activeFreeWillLeaderId = 0;
                        _activeFreeWillStartedSimTick = 0;
                        _pendingFreeWillUntilSimTick = 0;
                    }
                }
                else if (userActions.Count > 1)
                {
                    _activeFreeWillActionUid = 0;
                    _activeFreeWillLeaderId = 0;
                    _activeFreeWillStartedSimTick = 0;
                    _pendingFreeWillUntilSimTick = 0;
                }
            }
            else if (_activeFreeWillActionUid != 0)
            {
                // Any new user-dispatched order immediately cancels automatic ownership.
                bool hasCompetingUserOrder = false;
                bool trackedStillInQueue = false;
                for (int i = 0; i < userActions.Count; i++)
                {
                    if (userActions[i].UID == _activeFreeWillActionUid)
                        trackedStillInQueue = true;
                    else
                        hasCompetingUserOrder = true;
                }

                if (hasCompetingUserOrder)
                {
                    _activeFreeWillActionUid = 0;
                    _activeFreeWillLeaderId = 0;
                    _activeFreeWillStartedSimTick = 0;
                }
                else if (!trackedStillInQueue)
                {
                    for (int i = 0; i < internalActions.Count; i++)
                    {
                        if (internalActions[i].UID == _activeFreeWillActionUid)
                        {
                            trackedStillInQueue = true;
                            break;
                        }
                    }

                    // Follow BHAV internal Sleep/ParentIdle continuation ONLY on the exact same multitile object
                    // when no user action exists in queue.
                    if (!trackedStillInQueue && userActions.Count == 0 && _activeFreeWillLeaderId != 0)
                    {
                        short containerLeader = ResolveLeaderId(human.Container);
                        VMQueuedAction continuation = null;
                        for (int i = 0; i < internalActions.Count; i++)
                        {
                            var ia = internalActions[i];
                            short iaLeader = ResolveLeaderId(ia.Callee);
                            if (iaLeader == _activeFreeWillLeaderId || containerLeader == _activeFreeWillLeaderId)
                            {
                                continuation = ia;
                                break;
                            }
                        }

                        if (continuation != null)
                        {
                            _activeFreeWillActionUid = continuation.UID;
                            trackedStillInQueue = true;
                        }
                    }

                    if (!trackedStillInQueue)
                    {
                        _activeFreeWillActionUid = 0;
                        _activeFreeWillLeaderId = 0;
                        _activeFreeWillStartedSimTick = 0;
                    }
                }
            }

            var active = human.Thread.ActiveAction;
            bool activeIsIdle = active == null
                || active.Mode == VMQueueMode.Idle
                || active.Priority <= (short)VMQueuePriority.Idle;

            bool strictlyIdle = NpcAutonomyBrain.IsAvatarIdle(human)
                && activeIsIdle
                && human.Thread.EODConnection == null
                && human.Thread.BlockingState == null
                && !NpcAutonomyBrain.HasPendingIncomingSocial(human)
                && human.GetMotiveData(VMMotive.SleepState) == 0;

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

        internal bool TryInterruptStalePlayerFreeWillAction(VM lot, VMAvatar human)
        {
            if (lot == null || human?.Thread == null || _activeFreeWillActionUid == 0)
                return false;
            if (human.Thread.EODConnection != null || _coopCoordinator.HasActiveSession)
                return false;

            VMQueuedAction soleAction = null;
            var queue = human.Thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q == null) continue;
                if (q.Mode == VMQueueMode.Idle || q.Priority <= (short)VMQueuePriority.Idle)
                    continue;
                if (q.Mode == VMQueueMode.ParentExit)
                    continue;

                if (q.UID == _activeFreeWillActionUid)
                {
                    soleAction = q;
                }
                else if (!IsInternalAutoContinuation(q))
                {
                    // Competing manual user action in queue -> drop automatic tracking immediately.
                    _activeFreeWillActionUid = 0;
                    _activeFreeWillLeaderId = 0;
                    _activeFreeWillStartedSimTick = 0;
                    return false;
                }
            }

            if (soleAction == null || soleAction.UID != _activeFreeWillActionUid)
            {
                _activeFreeWillActionUid = 0;
                _activeFreeWillLeaderId = 0;
                _activeFreeWillStartedSimTick = 0;
                return false;
            }

            var callee = soleAction.Callee;
            string normName = NpcAutonomyBrain.NormalizeInteractionName(soleAction.Name);
            bool isBed = callee != null && NpcAutonomyBrain.IsBedObject(callee);
            bool isShowerOrTub = callee != null && NpcAutonomyBrain.IsShowerOrBathtub(callee);
            bool isHotTub = NpcAutonomyBrain.IsHotTubObject(callee);
            bool isSleepingOrBed = human.GetMotiveData(VMMotive.SleepState) != 0
                || isBed
                || normName.Contains("sleep")
                || normName.Contains("nap");
            bool isStickyRelax = isHotTub || (!isSleepingOrBed && NpcAutonomyBrain.IsStickyRelaxationObject(callee, normName));
            bool isLeisureOrSkill = _brain.IsLeisureOrSkillObject(callee, null, normName);

            short bladder = human.GetMotiveData(VMMotive.Bladder);
            short hunger = human.GetMotiveData(VMMotive.Hunger);
            short energy = human.GetMotiveData(VMMotive.Energy);
            short hygiene = human.GetMotiveData(VMMotive.Hygiene);
            short fun = human.GetMotiveData(VMMotive.Fun);
            short comfort = human.GetMotiveData(VMMotive.Comfort);

            bool helpsBladder = NpcAutonomyBrain.DoesTargetHelpMotive(callee, null, normName, VMMotive.Bladder, isBed, isShowerOrTub);
            bool helpsHunger = NpcAutonomyBrain.DoesTargetHelpMotive(callee, null, normName, VMMotive.Hunger, isBed, isShowerOrTub);
            bool helpsEnergy = NpcAutonomyBrain.DoesTargetHelpMotive(callee, null, normName, VMMotive.Energy, isBed, isShowerOrTub);
            bool helpsHygiene = NpcAutonomyBrain.DoesTargetHelpMotive(callee, null, normName, VMMotive.Hygiene, isBed, isShowerOrTub);

            bool addressingUrgentNeed = !isHotTub && ((bladder < 50 && helpsBladder)
                || (hunger < 50 && helpsHunger)
                || (energy < 60 && helpsEnergy)
                || (hygiene < 60 && helpsHygiene));

            long elapsedTicks = _simTicksElapsed - _activeFreeWillStartedSimTick;
            if (!NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true,
                elapsedSimTicks: elapsedTicks,
                isLeisureOrSkillAction: isLeisureOrSkill,
                bladder: bladder,
                hunger: hunger,
                energy: energy,
                hygiene: hygiene,
                fun: fun,
                currentlyAddressingUrgentNeed: addressingUrgentNeed,
                out string cancelReason,
                isSleepingOrBedAction: isSleepingOrBed,
                isStickyRelaxationAction: isStickyRelax,
                comfort: comfort))
            {
                return false;
            }

            ushort actionUid = _activeFreeWillActionUid;
            _activeFreeWillActionUid = 0;
            _activeFreeWillLeaderId = 0;
            _activeFreeWillStartedSimTick = 0;
            _lastPlayerFreeWillDecisionSimTick = _simTicksElapsed - PLAYER_FREE_WILL_COOLDOWN_TICKS + 60;

            lot.ForwardCommand(new VMNetInteractionCancelCmd
            {
                ActorUID = human.PersistID,
                ActionUID = actionUid,
            });
            LOG.Info("Player FreeWill '{0}' (id={1}) cancelled auto action '{2}' (uid={3}, reason={4}, elapsed={5}, B={6} H={7} E={8} Hy={9} F={10}).",
                human.Name, human.PersistID, soleAction.Name ?? "?", actionUid, cancelReason, elapsedTicks, bladder, hunger, energy, hygiene, fun);
            return true;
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

            _humanActiveStationGuid = 0;
            _humanActiveStationCategory = CoopStationCategory.None;

            if (human != null && human.Thread != null)
            {
                long protectUntil = _simTicksElapsed + HUMAN_RECENT_OBJ_PROTECT_TICKS;
                short containerLeader = ResolveLeaderId(human.Container);
                if (containerLeader != 0)
                    _humanRecentObjectsUntilTick[containerLeader] = protectUntil;

                short activeLeader = ResolveLeaderId(human.Thread.ActiveAction?.Callee);
                if (activeLeader != 0)
                {
                    _humanRecentObjectsUntilTick[activeLeader] = protectUntil;
                    string activeNorm = NpcAutonomyBrain.NormalizeInteractionName(human.Thread.ActiveAction?.Name);
                    bool ignoreForMirror = NpcAutonomyBrain.IsLeisureReadingInteraction(activeNorm)
                        || NpcAutonomyBrain.IsPassiveDecorInteraction(activeNorm)
                        || NpcAutonomyBrain.ScoreBotStationCleanupInteraction(human.Thread.ActiveAction?.Name) > 0;
                    var activeEnt = lot.GetObjectById(activeLeader);
                    var activeCat = _brain.ClassifyCoopStation(activeEnt);
                    if (activeCat != CoopStationCategory.None)
                    {
                        _humanOwnedStationLeaders.Add(activeLeader);
                        _botOwnedStationLeaders.Remove(activeLeader);
                        if (!ignoreForMirror)
                        {
                            _humanActiveStationGuid = (activeEnt.MasterDefinition ?? activeEnt.Object?.OBJ)?.GUID ?? 0;
                            _humanActiveStationCategory = activeCat;
                        }
                    }
                }

                foreach (var q in human.Thread.Queue)
                {
                    if (q?.Callee == null) continue;
                    if (q.Mode == FSO.SimAntics.Engine.VMQueueMode.Idle || q.Priority <= (short)FSO.SimAntics.Engine.VMQueuePriority.Idle)
                        continue;
                    short qLeader = ResolveLeaderId(q.Callee);
                    if (qLeader != 0)
                    {
                        _humanRecentObjectsUntilTick[qLeader] = protectUntil;
                        string qNorm = NpcAutonomyBrain.NormalizeInteractionName(q.Name);
                        bool ignoreQForMirror = NpcAutonomyBrain.IsLeisureReadingInteraction(qNorm)
                            || NpcAutonomyBrain.IsPassiveDecorInteraction(qNorm)
                            || NpcAutonomyBrain.ScoreBotStationCleanupInteraction(q.Name) > 0;
                        var qEnt = lot.GetObjectById(qLeader);
                        var qCat = _brain.ClassifyCoopStation(qEnt);
                        if (qCat != CoopStationCategory.None)
                        {
                            _humanOwnedStationLeaders.Add(qLeader);
                            _botOwnedStationLeaders.Remove(qLeader);
                            if (!ignoreQForMirror && _humanActiveStationCategory == CoopStationCategory.None)
                            {
                                _humanActiveStationGuid = (qEnt.MasterDefinition ?? qEnt.Object?.OBJ)?.GUID ?? 0;
                                _humanActiveStationCategory = qCat;
                            }
                        }
                    }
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

        private (List<(short tileX, short tileY, sbyte level, ushort roomId)> positions, Dictionary<ushort, int> roomOcc, Dictionary<string, int> activityCounts) CollectNpcSpatialAndActivityContext(VM lot, uint excludeNpcId)
        {
            var positions = new List<(short tileX, short tileY, sbyte level, ushort roomId)>(_activeNpcs.Count);
            var roomOcc = new Dictionary<ushort, int>();
            var activityCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var rec in _activeNpcs.Values)
            {
                if (rec.AvatarId == excludeNpcId || rec.LeaveRequested)
                    continue;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava == null || ava.Dead || ava.KillTimeout != -1 || ava.Position == LotTilePos.OUT_OF_WORLD)
                    continue;

                ushort roomId = lot.Context.GetObjectRoom(ava);
                positions.Add((ava.Position.TileX, ava.Position.TileY, ava.Position.Level, roomId));
                roomOcc[roomId] = roomOcc.TryGetValue(roomId, out int rc) ? rc + 1 : 1;

                var active = ava.Thread?.ActiveAction;
                if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle && active.Callee != null)
                {
                    string norm = NpcAutonomyBrain.NormalizeInteractionName(active.Name);
                    string key = NpcAutonomyBrain.ClassifyActivityKey(active.Callee, norm);
                    if (!string.IsNullOrEmpty(key) && !NpcAutonomyBrain.IsVitalActivityKey(key))
                        activityCounts[key] = activityCounts.TryGetValue(key, out int ac) ? ac + 1 : 1;
                }
                else if (rec.PendingTargetLeaderObjId != 0 && _simTicksElapsed < rec.PendingTargetUntilSimTick)
                {
                    var pendingObj = lot.GetObjectById(rec.PendingTargetLeaderObjId);
                    if (pendingObj != null && !pendingObj.Dead)
                    {
                        string key = NpcAutonomyBrain.ClassifyActivityKey(pendingObj, string.Empty);
                        if (!string.IsNullOrEmpty(key) && !NpcAutonomyBrain.IsVitalActivityKey(key))
                            activityCounts[key] = activityCounts.TryGetValue(key, out int ac) ? ac + 1 : 1;
                    }
                }
            }

            return (positions, roomOcc, activityCounts);
        }

        private static (int freeToilets, int freeFridges) CountFreeToiletsAndFridges(
            VM lot,
            Dictionary<short, int> npcObjUsageCounts,
            HashSet<short> protectedHumanObjIds)
        {
            int freeToilets = 0;
            int freeFridges = 0;
            if (lot?.Entities == null) return (0, 0);

            var seenLeaders = new HashSet<short>();
            foreach (var ent in lot.Entities)
            {
                if (ent is not VMGameObject || ent.Dead || ent.Position == LotTilePos.OUT_OF_WORLD)
                    continue;
                var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                if (leader == null || leader.Dead || leader is VMAvatar || !seenLeaders.Add(leader.ObjectID))
                    continue;
                if (leader is VMGameObject go && go.Disabled > 0)
                    continue;
                if (IsObjectBroken(leader))
                    continue;
                if (leader.GetFlag(VMEntityFlags.Occupied))
                    continue;
                if (protectedHumanObjIds != null && protectedHumanObjIds.Contains(leader.ObjectID))
                    continue;
                if (npcObjUsageCounts != null && npcObjUsageCounts.TryGetValue(leader.ObjectID, out int cnt) && cnt > 0)
                    continue;

                if (NpcAutonomyBrain.IsToiletObject(leader))
                    freeToilets++;
                else if (NpcAutonomyBrain.IsFridgeObject(leader))
                    freeFridges++;
            }

            return (freeToilets, freeFridges);
        }

        private bool TryDispatchSocialSupport(VM lot, List<VMAvatar> activeHumans, long nowTs)
        {
            if (activeHumans == null || activeHumans.Count == 0 || _activeNpcs.Count == 0)
                return false;

            for (int h = 0; h < activeHumans.Count; h++)
            {
                var human = activeHumans[h];
                bool humanCanReceive = NpcAutonomyBrain.CanReceiveSocialSupport(human, _isJobLot);
                short social = human?.GetMotiveData(VMMotive.Social) ?? 100;

                // Branch A: Continue or cleanly end an active greening session with the SAME NPC.
                if (human != null && _socialSupport.TryGetActiveSession(
                    human.PersistID,
                    out uint sessionNpcId,
                    out bool actionInFlight,
                    out long nextRoundTick,
                    out int roundsDispatched,
                    out long sessionStartTick))
                {
                    if (!humanCanReceive
                        || social >= SocialSupportPlanner.STOP_SOCIAL_THRESHOLD
                        || roundsDispatched >= SocialSupportPlanner.SESSION_MAX_ROUNDS
                        || (_simTicksElapsed - sessionStartTick) >= SocialSupportPlanner.SESSION_MAX_DURATION_TICKS)
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    if (!_activeNpcs.TryGetValue(sessionNpcId, out var sRec)
                        || sRec.LeaveRequested
                        || sRec.PendingFoodReadyAnnouncement
                        || _coopCoordinator.IsCoopBot(sessionNpcId))
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    var sAva = lot.GetAvatarByPersist(sessionNpcId);
                    if (sAva == null || sAva.Dead || sAva.KillTimeout != -1 || sAva.Thread == null
                        || sAva.Position == LotTilePos.OUT_OF_WORLD
                        || sAva.Position.Level != human.Position.Level)
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    int sdx = sAva.Position.TileX - human.Position.TileX;
                    int sdy = sAva.Position.TileY - human.Position.TileY;
                    float sDistSq = sdx * sdx + sdy * sdy;
                    if (sDistSq > SocialSupportPlanner.SESSION_MAX_DISTANCE_SQ
                        || SocialSupportPlanner.HasCriticalNpcNeed(sAva))
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    // Current round is still running or waiting through the short inter-round pause.
                    if (actionInFlight || _simTicksElapsed < nextRoundTick)
                        continue;

                    if (!NpcAutonomyBrain.IsAvatarIdle(sAva)
                        || sAva.GetPersonData(VMPersonDataVariable.Posture) != 0
                        || sAva.Container != null)
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    short sStrNpcToHuman = NpcAutonomyBrain.GetShortTermRelationship(sAva, human);
                    short sStrHumanToNpc = NpcAutonomyBrain.GetShortTermRelationship(human, sAva);
                    if (sStrNpcToHuman < 0 || sStrHumanToNpc < 0)
                    {
                        _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                        continue;
                    }

                    var contEmitter = new SocialSupportPlanner.EmitterCandidate(
                        sessionNpcId,
                        sRec.IsLotResident,
                        sStrNpcToHuman,
                        sAva.GetPersonData(VMPersonDataVariable.CreativitySkill),
                        sDistSq);

                    if (TrySendSocialSupportRound(
                        lot,
                        human,
                        social,
                        contEmitter,
                        sAva,
                        sRec,
                        roundsDispatched + 1,
                        nowTs))
                    {
                        return true;
                    }

                    _socialSupport.EndSession(human.PersistID, _simTicksElapsed, nowTs);
                    continue;
                }

                // Branch B: Start a new greening session when Social <= 10 (hysteresis up to 90).
                if (!humanCanReceive)
                    continue;
                if (!_socialSupport.UpdateAndCheckNeedsSupport(human.PersistID, social))
                    continue;
                if (!_socialSupport.IsHumanCooldownReady(human.PersistID, social, _simTicksElapsed, nowTs))
                    continue;

                var hPos = human.Position;
                var candidates = new List<SocialSupportPlanner.EmitterCandidate>();
                foreach (var rec in _activeNpcs.Values)
                {
                    if (rec.LeaveRequested || rec.PendingFoodReadyAnnouncement)
                        continue;
                    if (_coopCoordinator.IsCoopBot(rec.AvatarId))
                        continue;
                    if (_socialSupport.IsNpcInActiveSession(rec.AvatarId))
                        continue;
                    if (!_socialSupport.IsNpcEligibleByCooldown(rec.AvatarId, _simTicksElapsed))
                        continue;

                    var ava = lot.GetAvatarByPersist(rec.AvatarId);
                    if (ava == null || ava.Dead || ava.KillTimeout != -1 || ava.Thread == null)
                        continue;
                    if (!NpcAutonomyBrain.IsAvatarIdle(ava))
                        continue;
                    if (ava.GetPersonData(VMPersonDataVariable.Posture) != 0 || ava.Container != null)
                        continue;
                    if (ava.Position == LotTilePos.OUT_OF_WORLD || ava.Position.Level != hPos.Level)
                        continue;
                    if (NpcAutonomyBrain.HasUrgentNeed(ava))
                        continue;

                    int dx = ava.Position.TileX - hPos.TileX;
                    int dy = ava.Position.TileY - hPos.TileY;
                    float distSq = dx * dx + dy * dy;
                    if (distSq > SocialSupportPlanner.MAX_DISTANCE_SQ)
                        continue;

                    short strNpcToHuman = NpcAutonomyBrain.GetShortTermRelationship(ava, human);
                    short strHumanToNpc = NpcAutonomyBrain.GetShortTermRelationship(human, ava);
                    if (strNpcToHuman < 0 || strHumanToNpc < 0)
                        continue;

                    short creativity = ava.GetPersonData(VMPersonDataVariable.CreativitySkill);
                    candidates.Add(new SocialSupportPlanner.EmitterCandidate(rec.AvatarId, rec.IsLotResident, strNpcToHuman, creativity, distSq));
                }

                var ranked = SocialSupportPlanner.RankEmitters(candidates);
                if (ranked.Count == 0)
                    continue;

                for (int r = 0; r < ranked.Count; r++)
                {
                    var emitter = ranked[r];
                    var emitterAva = lot.GetAvatarByPersist(emitter.NpcId);
                    if (emitterAva?.Thread == null || !_activeNpcs.TryGetValue(emitter.NpcId, out var emitterRec))
                        continue;

                    if (TrySendSocialSupportRound(
                        lot,
                        human,
                        social,
                        emitter,
                        emitterAva,
                        emitterRec,
                        roundNumber: 1,
                        nowTs))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool TrySendSocialSupportRound(
            VM lot,
            VMAvatar human,
            short social,
            SocialSupportPlanner.EmitterCandidate emitter,
            VMAvatar emitterAva,
            ActiveNpcRecord emitterRec,
            int roundNumber,
            long nowTs)
        {
            bool humanTrainingSkill = false;
            var hActive = human.Thread?.ActiveAction;
            if (hActive?.Callee != null)
            {
                string hNorm = NpcAutonomyBrain.NormalizeInteractionName(hActive.Name);
                var hDef = hActive.Callee.MasterDefinition ?? hActive.Callee.Object?.OBJ;
                humanTrainingSkill = !NpcAutonomyBrain.IsLeisureReadingInteraction(hNorm)
                    && ((hDef != null && hDef.RatingSkillFlags != 0)
                        || _brain.ClassifyCoopStation(hActive.Callee) != CoopStationCategory.None);
            }

            var availableByTta = new Dictionary<ushort, VMPieMenuInteraction>();
            ulong savedSeed = lot.Context.RandomSeed;
            var savedTemp = emitterAva.Thread.TempRegisters;
            var savedTempXL = emitterAva.Thread.TempXL;
            short savedHide = emitterAva.ObjectData[(int)VMStackObjectVariable.HideInteraction];
            try
            {
                emitterAva.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                var menu = human.GetPieMenu(lot, emitterAva, false, false);
                if (menu != null)
                {
                    for (int m = 0; m < menu.Count; m++)
                    {
                        var item = menu[m];
                        if (item == null || item.IsTooltip || item.Entry == null) continue;
                        if ((item.Entry.Flags & TTABFlags.Debug) != 0) continue;
                        ushort ttaId = (ushort)item.Entry.TTAIndex;
                        if (!SocialSupportPlanner.IsWhitelistedSocialSupportTta(ttaId))
                            continue;
                        if (!availableByTta.ContainsKey(ttaId))
                            availableByTta[ttaId] = item;
                    }
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                lot.Context.RandomSeed = savedSeed;
                emitterAva.Thread.TempRegisters = savedTemp;
                emitterAva.Thread.TempXL = savedTempXL;
                emitterAva.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            if (availableByTta.Count == 0)
                return false;

            ushort chosenTta = _socialSupport.ChooseSupportTta(
                emitter, humanTrainingSkill, availableByTta.Keys.ToList(), human.PersistID, _rng.NextDouble());
            if (chosenTta == 0 || !availableByTta.TryGetValue(chosenTta, out var chosenItem))
                return false;

            _socialSupport.RecordDispatch(human.PersistID, emitter.NpcId, chosenTta, _simTicksElapsed, nowTs);
            emitterRec.IdleSinceSimTick = -1;
            emitterRec.LastDecisionSimTick = _simTicksElapsed;
            emitterRec.NextDecisionSimTick = _simTicksElapsed + 180;
            _lastBrainEvalTimestamp = nowTs;

            lot.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = emitter.NpcId,
                CalleeID = human.ObjectID,
                Interaction = chosenItem.ID,
                Param0 = chosenItem.Param0,
                Global = chosenItem.Global,
            });
            LOG.Info("SocialSupport: NPC '{0}' (id={1}, res={2}, crea={3}, str={4}) -> '{5}' (id={6}, social={7}) round={8}/{9} TTA={10} ('{11}').",
                emitterAva.Name, emitter.NpcId, emitter.IsLotResident, emitter.Creativity, emitter.Str,
                human.Name, human.PersistID, social, roundNumber, SocialSupportPlanner.SESSION_MAX_ROUNDS,
                chosenTta, chosenItem.Name ?? "?");
            return true;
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

        private void BeginSpawnNextResidentNpc(VM lot, HashSet<uint> activeHumanIds, int humanCount)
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

                    // Ensure the lot owner's DB budget is topped up once per visited lot so service NPC
                    // billing (FromLotOwnerToMaxis) never triggers Repo or SQLite's budget < 0 trigger.
                    if (!_ownerBudgetGuardChecked && freshLot.owner_id.HasValue && freshLot.owner_id.Value > 0)
                    {
                        _ownerBudgetGuardChecked = true;
                        uint ownerId = freshLot.owner_id.Value;
                        if (da.AvatarClaims.GetByAvatarID(ownerId) == null)
                        {
                            var ownerAva = da.Avatars.Get(ownerId);
                            if (ownerAva != null && ownerAva.budget < SoloNpcSeeder.MIN_NPC_BUDGET)
                            {
                                int ownerDelta = SoloNpcSeeder.MIN_NPC_BUDGET - ownerAva.budget;
                                if (ownerDelta > 0)
                                    da.Avatars.Transaction(uint.MaxValue, ownerId, ownerDelta, 0);
                            }
                        }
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

                            int currentHour = lot.Context.Clock?.Hours ?? 12;
                            int maxNpcs = GetEffectiveMaxNpcs(lot, humanCount, currentHour);
                            int maxResidents = NpcPopulationPolicy.GetMaxResidentSlots(maxNpcs, GetCurrentDensity());
                            int activeResidentCount = _activeNpcs.Values.Count(r => r.IsLotResident && !r.LeaveRequested);
                            if (activeResidentCount >= maxResidents)
                            {
                                _residentPoolExhausted = true;
                                return;
                            }

                            int activeNonLeavingTotal = _activeNpcs.Values.Count(r => !r.LeaveRequested && !r.IsTemporaryCoopBot);
                            if (activeNonLeavingTotal >= maxNpcs)
                            {
                                var visitorToDismiss = _activeNpcs.Values.FirstOrDefault(r => !r.IsLotResident && !r.IsTemporaryCoopBot && !r.LeaveRequested);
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
                                NextReactiveSimTick = _simTicksElapsed + (chosenId % REACTIVE_INTERVAL_TICKS),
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

        private void BeginSpawnNextNpc(VM lot, int humanCount, List<uint> activeHumanIds)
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

                    // Weighted visitor selection: favor friends of the player and downweight recently departed Sims.
                    var maxRelByTarget = new Dictionary<uint, int>();
                    if (activeHumanIds != null)
                    {
                        for (int h = 0; h < activeHumanIds.Count; h++)
                        {
                            try
                            {
                                var humanRels = da.Relationships.GetOutgoing(activeHumanIds[h]);
                                if (humanRels == null) continue;
                                for (int r = 0; r < humanRels.Count; r++)
                                {
                                    var rel = humanRels[r];
                                    if (!maxRelByTarget.TryGetValue(rel.to_id, out int prev) || rel.value > prev)
                                        maxRelByTarget[rel.to_id] = rel.value;
                                }
                            }
                            catch { }
                        }
                    }

                    var weights = new double[candidates.Count];
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        var cand = candidates[c];
                        maxRelByTarget.TryGetValue(cand.avatar_id, out int maxRel);
                        weights[c] = NpcPopulationPolicy.ComputeVisitorWeight(maxRel, recentlyDeparted.Contains(cand.avatar_id));
                    }

                    int chosenIdx = NpcPopulationPolicy.SelectWeightedIndex(weights, _bgRng.NextDouble());
                    DbAvatar chosen = candidates[chosenIdx >= 0 ? chosenIdx : 0];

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

                            int activeRegularCount = _activeNpcs.Values.Count(r => !r.LeaveRequested && !r.IsTemporaryCoopBot);
                            if (activeRegularCount >= GetEffectiveMaxNpcs(lot, humanCount, currentHour))
                                return;

                            int ticksPerMin = Math.Max(30, lot.Context.Clock?.TicksPerMinute ?? 150);
                            int durationMins = Math.Clamp(_config.Archive?.SoloOffline?.NpcVisitDurationMinutes ?? 240, 10, 1440);
                            long visitTicks = NpcPopulationPolicy.ComputeVisitDurationTicks(durationMins, ticksPerMin, _rng.NextDouble());

                            _activeNpcs[chosenId] = new ActiveNpcRecord
                            {
                                AvatarId = chosenId,
                                JoinedSimTick = _simTicksElapsed,
                                PlannedLeaveSimTick = _simTicksElapsed + visitTicks,
                                LastDecisionSimTick = _simTicksElapsed,
                                IdleSinceSimTick = _simTicksElapsed,
                                NextDecisionSimTick = _simTicksElapsed + _rng.Next(60, 150),
                                NextReactiveSimTick = _simTicksElapsed + (chosenId % REACTIVE_INTERVAL_TICKS),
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
                    ForgetNpc(pid);
                    if (!wasResident)
                    {
                        _recentlyDepartedUntilTick[pid] = _simTicksElapsed + RECENTLY_DEPARTED_COOLDOWN_TICKS;
                    }
                }
            }
        }

        private void ForgetNpc(uint pid)
        {
            _activeNpcs.Remove(pid);
            lock (_residentOutfitSnapshots) _residentOutfitSnapshots.Remove(pid);
            _socialSupport.ClearForNpc(pid);
            _brain.ClearForNpc(pid);
            _jobBots.ForgetBot(pid);
        }

        /// <param name="joinedHumanId">Avatar the player has just entered the lot with, or 0 when somebody left.</param>
        public void OnHumanCountChanged(VM lot, int humanClientCount, uint joinedHumanId = 0)
        {
            if (lot == null) return;

            // Tick() does not reconcile departures while the lot is empty, so an NPC that already went home can still
            // be on record. The player may be coming back as that same Sim, which must not be treated as an NPC.
            foreach (var kvp in _activeNpcs.ToList())
            {
                if (kvp.Key == joinedHumanId || (kvp.Value.LeaveRequested && lot.GetAvatarByPersist(kvp.Key) == null))
                    ForgetNpc(kvp.Key);
            }

            if (!IsHumanCountAllowed(humanClientCount))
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
                    try { lot.EODHost?.ForceDisconnect(ava); } catch { }
                    lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = rec.AvatarId });
                }
            }
        }

        public void RequestAllLeave(VM lot)
        {
            if (lot == null || lot.Aborting) return;
            if (_coopCoordinator.HasActiveSession)
                _coopCoordinator.EndSession(lot, id => OnCoopBotReleased(lot, id));
            _jobBots.EndSession(lot);

            foreach (var rec in _activeNpcs.Values)
            {
                if (rec.LeaveRequested) continue;
                rec.LeaveRequested = true;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                {
                    try { lot.EODHost?.ForceDisconnect(ava); } catch { }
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
            _askFoodCooldownUntilTick.Clear();
            _botOwnedStationLeaders.Clear();
            _humanOwnedStationLeaders.Clear();
            _coopCoordinator.Reset();
            _jobBots.Reset();
            _jobLotBotQuota = 0;
            _jobLotReplacements = 0;
            _lastClockInOrderTick = 0;
            _humanActiveStationGuid = 0;
            _humanActiveStationCategory = CoopStationCategory.None;
            _lastTempCoopSpawnTick = 0;
            _humanAvatarId = 0;
            _humanIdleSinceSimTick = -1;
            _humanIdleSinceRealTs = 0;
            _pendingFreeWillCalleeId = 0;
            _pendingFreeWillLeaderId = 0;
            _pendingFreeWillUntilSimTick = 0;
            _activeFreeWillActionUid = 0;
            _activeFreeWillLeaderId = 0;
            _activeFreeWillStartedSimTick = 0;
            _lastFreeWillCancelCheckSimTick = 0;
            _lastPlayerFreeWillDecisionSimTick = _simTicksElapsed;
            _residentSpawnInFlight = false;
            _residentPoolExhausted = false;
            _loggedQuietHours = false;
            _nextMaintenanceScanSimTick = _simTicksElapsed + MAINTENANCE_FIRST_SCAN_DELAY_TICKS;
            _lastMaintenanceScanRealTs = 0;
            _repairServiceCooldownUntilTick = 0;
            _maidServiceCooldownUntilTick = 0;
            _gardenerServiceCooldownUntilTick = 0;
            _directRepairCooldownUntilTick = 0;
            _directCleanCooldownUntilTick = 0;
            _directGardenCooldownUntilTick = 0;
            _ownerBudgetGuardChecked = false;
            _lastSpawnRealTs = 0;
            _lastStaggeredLeaveSimTick = _simTicksElapsed - NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS;
            _cachedUsableObjectCount = -1;
            _lastUsableObjectCountSimTick = 0;
            _waveOffset = 0;
            _nextWaveChangeSimTick = _simTicksElapsed + WAVE_CHANGE_MIN_TICKS;
            _lastObservedDensity = GetCurrentDensity();
            _socialSupport.ClearAll();
            _brain.ClearAll();
            _nextResidentSpawnSimTick = _simTicksElapsed + RESIDENT_FIRST_SPAWN_DELAY_TICKS;
            _nextSpawnSimTick = _simTicksElapsed + FIRST_SPAWN_DELAY_TICKS;
            _lastSpawnRealTs = 0;
            _lastStaggeredLeaveSimTick = _simTicksElapsed - NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS;
            _cachedUsableObjectCount = -1;
            _lastUsableObjectCountSimTick = 0;
            _waveOffset = 0;
            _nextWaveChangeSimTick = _simTicksElapsed + WAVE_CHANGE_MIN_TICKS;
            _lastObservedDensity = GetCurrentDensity();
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
            _askFoodCooldownUntilTick.Clear();
            _botOwnedStationLeaders.Clear();
            _humanOwnedStationLeaders.Clear();
            if (_coopCoordinator.HasActiveSession)
                _coopCoordinator.EndSession(lot, null);
            else
                _coopCoordinator.Reset();
            _jobBots.EndSession(lot);
            _jobLotBotQuota = 0;
            _jobLotReplacements = 0;
            _lastClockInOrderTick = 0;
            _humanActiveStationGuid = 0;
            _humanActiveStationCategory = CoopStationCategory.None;
            _lastTempCoopSpawnTick = 0;
            _humanIdleSinceSimTick = -1;
            _humanIdleSinceRealTs = 0;
            _pendingFreeWillCalleeId = 0;
            _pendingFreeWillLeaderId = 0;
            _pendingFreeWillUntilSimTick = 0;
            _activeFreeWillActionUid = 0;
            _activeFreeWillLeaderId = 0;
            _activeFreeWillStartedSimTick = 0;
            _lastFreeWillCancelCheckSimTick = 0;
            _loggedQuietHours = false;
            _nextMaintenanceScanSimTick = _simTicksElapsed + MAINTENANCE_FIRST_SCAN_DELAY_TICKS;
            _lastMaintenanceScanRealTs = 0;
            _repairServiceCooldownUntilTick = 0;
            _maidServiceCooldownUntilTick = 0;
            _gardenerServiceCooldownUntilTick = 0;
            _directRepairCooldownUntilTick = 0;
            _directCleanCooldownUntilTick = 0;
            _directGardenCooldownUntilTick = 0;
            _ownerBudgetGuardChecked = false;
            _lastSpawnRealTs = 0;
            _lastStaggeredLeaveSimTick = _simTicksElapsed - NpcPopulationPolicy.STAGGERED_LEAVE_MIN_INTERVAL_TICKS;
            _cachedUsableObjectCount = -1;
            _lastUsableObjectCountSimTick = 0;
            _waveOffset = 0;
            _nextWaveChangeSimTick = _simTicksElapsed + WAVE_CHANGE_MIN_TICKS;
            _lastObservedDensity = GetCurrentDensity();
            _socialSupport.ClearAll();
            _brain.ClearAll();

            // Clean up any active native TSO service NPCs (PersistID == 0) before SaveRing().
            CleanupServiceNpcsForShutdown(lot);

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

            if (!_isJobLot)
            {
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
            }
            else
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

        internal void CleanupServiceNpcsForShutdown(VM lot)
        {
            if (lot?.Entities == null) return;
            var serviceNpcs = lot.Entities
                .OfType<VMAvatar>()
                .Where(a => a.PersistID == 0 && !a.Dead && IsNativeServiceNpcGuid(a.Object?.OBJ?.GUID ?? 0))
                .ToList();
            for (int i = 0; i < serviceNpcs.Count; i++)
            {
                try
                {
                    serviceNpcs[i].Delete(true, lot.Context);
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "Failed to remove service NPC during shutdown on lot {0}.", _context.DbId);
                }
            }
        }

        internal static bool IsNativeServiceNpcGuid(uint guid)
        {
            return guid == GUID_NPC_MAID || guid == GUID_NPC_REPAIRMAN || guid == GUID_NPC_GARDENER;
        }

        private static bool IsPhoneObject(VMEntity entity)
        {
            uint guid = (entity?.MasterDefinition ?? entity?.Object?.OBJ)?.GUID ?? 0;
            return guid == GUID_PHONE_TABLE || guid == GUID_PHONE_WALL;
        }

        private static void SendNpcChatBubble(VM lot, uint actorUid, string message)
        {
            lot.ForwardCommand(new VMNetChatCmd
            {
                ActorUID = actorUid,
                ChannelID = 0,
                Message = message,
                Verified = true,
            });
        }

        private static bool IsKnownFoodOrBuffetObject(VMEntity entity)
        {
            if (entity == null) return false;
            uint guid = (entity.MasterDefinition ?? entity.Object?.OBJ)?.GUID ?? 0;
            if (guid != 0 && KnownFoodGuids.Contains(guid))
                return true;

            string file = entity.Object?.Resource?.MainIff?.Filename;
            return !string.IsNullOrEmpty(file) && KnownFoodFilenames.Contains(file);
        }

        private static bool IsCookingOrNonFoodAppliance(VMEntity entity, string text)
        {
            if (IsKnownFoodOrBuffetObject(entity))
                return false;

            string file = (entity.Object?.Resource?.MainIff?.Filename ?? string.Empty).ToLowerInvariant();
            if (file.StartsWith("bar.") || file.StartsWith("bars") || file.StartsWith("barbeach"))
                return true;

            return text.Contains("fridge")
                || text.Contains("refrigerator")
                || text.Contains("stove")
                || text.Contains("oven")
                || text.Contains("microwave")
                || text.Contains("grill")
                || text.Contains("sink")
                || text.Contains("trash")
                || text.Contains("dishwasher")
                || text.Contains("coffee")
                || text.Contains("vending")
                || text.Contains("soda")
                || text.Contains("snack")
                || text.Contains("tiki bar")
                || text.Contains("juice bar");
        }

        internal static bool IsObjectBroken(VMEntity leader)
        {
            if (leader == null) return false;
            if ((leader.MultitileGroup?.BaseObject?.TSOState as VMTSOObjectState)?.Broken == true)
                return true;
            if (leader.MultitileGroup?.Objects != null)
            {
                for (int i = 0; i < leader.MultitileGroup.Objects.Count; i++)
                {
                    if ((leader.MultitileGroup.Objects[i]?.TSOState as VMTSOObjectState)?.Broken == true)
                        return true;
                }
            }
            return (leader.TSOState as VMTSOObjectState)?.Broken == true;
        }

        private static HashSet<short> FindReadyFoodOnLot(VM lot, VMAvatar caller, out short firstObjId, out string firstActName)
        {
            var found = new HashSet<short>();
            firstObjId = 0;
            firstActName = null;
            if (lot?.Entities == null || caller?.Thread == null)
                return found;

            var seenLeaders = new HashSet<short>();
            ulong savedSeed = lot.Context.RandomSeed;
            var savedTemp = caller.Thread.TempRegisters;
            var savedTempXL = caller.Thread.TempXL;
            short savedHide = caller.ObjectData[(int)VMStackObjectVariable.HideInteraction];

            try
            {
                foreach (var ent in lot.Entities)
                {
                    if (ent is not VMGameObject || ent.Dead || ent.Position == LotTilePos.OUT_OF_WORLD)
                        continue;
                    if (ent.Container is VMAvatar)
                        continue;

                    var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                    if (leader == null || leader.Dead || leader.Container is VMAvatar || !seenLeaders.Add(leader.ObjectID))
                        continue;
                    if (leader is VMGameObject go && go.Disabled > 0)
                        continue;
                    if (IsObjectBroken(leader))
                        continue;

                    bool knownFood = IsKnownFoodOrBuffetObject(leader);
                    string text = NpcAutonomyBrain.GetObjectSearchText(leader);
                    if (!knownFood)
                    {
                        if (IsCookingOrNonFoodAppliance(leader, text))
                            continue;

                        var objDef = leader.MasterDefinition ?? leader.Object?.OBJ;
                        bool looksLikeFood = (objDef != null && objDef.RatingHunger > 0)
                            || text.Contains("food") || text.Contains("plate") || text.Contains("meal")
                            || text.Contains("dish") || text.Contains("cake") || text.Contains("turkey")
                            || text.Contains("pizza") || text.Contains("buffet") || text.Contains("salad")
                            || text.Contains("soup") || text.Contains("chips") || text.Contains("shrimp")
                            || text.Contains("pastry");
                        if (!looksLikeFood)
                            continue;
                    }

                    var menu = leader.GetPieMenu(lot, caller, false, false);
                    if (menu == null) continue;
                    for (int i = 0; i < menu.Count; i++)
                    {
                        var item = menu[i];
                        if (item == null || item.IsTooltip) continue;
                        string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                        if (string.IsNullOrEmpty(norm)) continue;
                        if (norm.Contains("clean") || norm.Contains("throw") || norm.Contains("dispose")
                            || norm.Contains("wash") || norm.Contains("feed") || norm.Contains("restock")
                            || norm.Contains("sell") || norm.Contains("spoiled") || norm.Contains("cook")
                            || norm.Contains("serve meal") || norm.Contains("group meal"))
                            continue;

                        if (norm == "eat" || norm.StartsWith("eat ")
                            || norm.Contains("grab a plate") || norm.Contains("take a plate") || norm.Contains("have a plate")
                            || norm.Contains("get a plate") || norm.Contains("serve yourself") || norm.Contains("grab plate")
                            || norm.Contains("take slice") || norm.Contains("have a slice") || norm.Contains("get food"))
                        {
                            found.Add(leader.ObjectID);
                            if (firstObjId == 0)
                            {
                                firstObjId = leader.ObjectID;
                                firstActName = item.Name;
                            }
                            break;
                        }
                    }
                }
            }
            finally
            {
                lot.Context.RandomSeed = savedSeed;
                caller.Thread.TempRegisters = savedTemp;
                caller.Thread.TempXL = savedTempXL;
                caller.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            return found;
        }

        private void UpdatePendingFoodAnnouncements(VM lot, VMAvatar humanAvatar)
        {
            foreach (var rec in _activeNpcs.Values)
            {
                if (!rec.PendingFoodReadyAnnouncement)
                    continue;

                if (rec.LeaveRequested || _simTicksElapsed >= rec.PendingFoodExpiresSimTick)
                {
                    rec.PendingFoodReadyAnnouncement = false;
                    rec.FoodObjIdsBeforeCook = null;
                    continue;
                }

                var resident = lot.GetAvatarByPersist(rec.AvatarId);
                if (resident == null || resident.Dead || resident.KillTimeout != -1 || resident.Thread == null)
                {
                    rec.PendingFoodReadyAnnouncement = false;
                    rec.FoodObjIdsBeforeCook = null;
                    continue;
                }

                if (humanAvatar == null || humanAvatar.Thread == null)
                    continue;

                var active = resident.Thread.ActiveAction;
                bool carryingFood = IsKnownFoodOrBuffetObject(resident.GetSlot(0));
                bool isCookingNow = carryingFood;
                if (!isCookingNow && active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
                {
                    string actNorm = NpcAutonomyBrain.NormalizeInteractionName(active.Name);
                    if (NpcAutonomyBrain.IsCookingOrFoodObject(active.Callee)
                        || actNorm.Contains("meal") || actNorm.Contains("serve") || actNorm.Contains("cook")
                        || actNorm.Contains("grill") || actNorm.Contains("dinner") || actNorm.Contains("lunch")
                        || actNorm.Contains("breakfast"))
                    {
                        isCookingNow = true;
                    }
                }

                if (isCookingNow)
                    rec.SawResidentCooking = true;

                bool readyToCheck = !carryingFood
                    && ((rec.SawResidentCooking && !isCookingNow)
                        || (_simTicksElapsed - rec.PendingFoodRequestedSimTick) >= 90);
                if (!readyToCheck)
                    continue;

                var readyNow = FindReadyFoodOnLot(lot, humanAvatar, out short firstObjId, out string firstActName);
                bool foundNewFood = false;
                short announcedObjId = firstObjId;
                foreach (var id in readyNow)
                {
                    if (rec.FoodObjIdsBeforeCook == null || !rec.FoodObjIdsBeforeCook.Contains(id))
                    {
                        foundNewFood = true;
                        announcedObjId = id;
                        break;
                    }
                }

                if (foundNewFood || (rec.SawResidentCooking && !isCookingNow && readyNow.Count > 0))
                {
                    rec.PendingFoodReadyAnnouncement = false;
                    rec.FoodObjIdsBeforeCook = null;
                    SendNpcChatBubble(lot, rec.AvatarId, "¡La comida está lista! Sírvete cuando quieras.");
                    LOG.Info("Resident NPC '{0}' (id={1}) announced food ready on lot {2} (foodObj={3}, act='{4}').",
                        resident.Name, rec.AvatarId, _context.DbId, announcedObjId, firstActName ?? "?");
                }
            }
        }

        private static bool IsResidentInterruptibleForMaintenance(
            VMAvatar ava,
            ActiveNpcRecord rec,
            out bool isStrictlyIdle,
            out VMQueuedAction actionToCancel)
        {
            isStrictlyIdle = false;
            actionToCancel = null;
            if (ava == null || ava.Dead || ava.KillTimeout != -1 || ava.Thread == null)
                return false;
            if (ava.GetMotiveData(VMMotive.SleepState) != 0)
                return false;
            if (ava.Thread.EODConnection != null || ava.Thread.BlockingState != null)
                return false;
            if (NpcAutonomyBrain.HasPendingIncomingSocial(ava))
                return false;
            if (rec != null && rec.PendingFoodReadyAnnouncement)
                return false;

            if (NpcAutonomyBrain.IsAvatarIdle(ava))
            {
                isStrictlyIdle = true;
                return true;
            }

            var active = ava.Thread.ActiveAction;
            if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
            {
                if (active.Callee is VMAvatar
                    || IsPhoneObject(active.Callee)
                    || NpcAutonomyBrain.IsCookingOrFoodObject(active.Callee)
                    || (active.Callee != null && (NpcAutonomyBrain.IsBedObject(active.Callee)
                        || NpcAutonomyBrain.IsShowerOrBathtub(active.Callee)
                        || NpcAutonomyBrain.IsToiletObject(active.Callee))))
                    return false;

                string norm = NpcAutonomyBrain.NormalizeInteractionName(active.Name);
                if (norm.Contains("repair") || norm.Contains("clean") || norm.Contains("mop")
                    || norm.Contains("sweep") || norm.Contains("water") || norm.Contains("cook")
                    || norm.Contains("serve") || norm.Contains("eat") || norm.Contains("sleep")
                    || norm.Contains("nap") || norm.Contains("shower") || norm.Contains("bath")
                    || norm.Contains("toilet") || norm.Contains("hire"))
                    return false;

                actionToCancel = active;
            }

            foreach (var q in ava.Thread.Queue)
            {
                if (q == null || q == active) continue;
                if (q.Mode == VMQueueMode.Idle || q.Priority <= (short)VMQueuePriority.Idle) continue;
                if (q.Callee is VMAvatar || IsPhoneObject(q.Callee) || NpcAutonomyBrain.IsCookingOrFoodObject(q.Callee))
                    return false;
            }

            return actionToCancel != null;
        }

        public void HandleAskForFood(VM lot, uint callerUid, uint targetResidentUid)
        {
            if (lot == null || lot.Aborting || !IsLotOwnerNpcsEnabled())
                return;

            if (!_activeNpcs.TryGetValue(targetResidentUid, out var rec) || !rec.IsLotResident || rec.LeaveRequested)
                return;

            var resident = lot.GetAvatarByPersist(targetResidentUid);
            var caller = lot.GetAvatarByPersist(callerUid);
            if (resident == null || caller == null
                || resident.Dead || caller.Dead
                || resident.KillTimeout != -1 || caller.KillTimeout != -1
                || resident.Thread == null || caller.Thread == null)
                return;

            if (_askFoodCooldownUntilTick.TryGetValue(targetResidentUid, out long cdUntil) && _simTicksElapsed < cdUntil)
                return;
            _askFoodCooldownUntilTick[targetResidentUid] = _simTicksElapsed + ASK_FOOD_COOLDOWN_TICKS;

            if (_socialSupport.IsNpcInActiveSession(targetResidentUid))
                _socialSupport.AbortSessionForNpc(targetResidentUid, _simTicksElapsed, Stopwatch.GetTimestamp());

            // Case 1: Sleeping, already cooking, or busy with a non-interruptible activity.
            if (resident.GetMotiveData(VMMotive.SleepState) != 0)
            {
                SendNpcChatBubble(lot, targetResidentUid, "Ahora estoy durmiendo, luego te preparo algo.");
                LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: sleeping.", resident.Name, targetResidentUid);
                return;
            }

            VMQueuedAction activeActionToCancel = null;
            var active = resident.Thread.ActiveAction;
            if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
            {
                if (NpcAutonomyBrain.IsCookingOrFoodObject(active.Callee))
                {
                    SendNpcChatBubble(lot, targetResidentUid, "Ya estoy preparando comida ahora mismo.");
                    LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: already cooking '{2}'.", resident.Name, targetResidentUid, active.Name);
                    return;
                }
                if (active.Callee is VMAvatar
                    || IsPhoneObject(active.Callee)
                    || (active.Callee != null && (NpcAutonomyBrain.IsBedObject(active.Callee)
                        || NpcAutonomyBrain.IsShowerOrBathtub(active.Callee)
                        || NpcAutonomyBrain.IsToiletObject(active.Callee))))
                {
                    SendNpcChatBubble(lot, targetResidentUid, "Dame un momento, estoy ocupado ahora mismo.");
                    LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: busy on '{2}'.", resident.Name, targetResidentUid, active.Name);
                    return;
                }
                string actNorm = NpcAutonomyBrain.NormalizeInteractionName(active.Name);
                if (actNorm.Contains("repair") || actNorm.Contains("clean") || actNorm.Contains("mop") || actNorm.Contains("sweep") || actNorm.Contains("cook") || actNorm.Contains("serve"))
                {
                    SendNpcChatBubble(lot, targetResidentUid, "Dame un momento, estoy ocupado ahora mismo.");
                    LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: busy doing '{2}'.", resident.Name, targetResidentUid, active.Name);
                    return;
                }
                activeActionToCancel = active;
            }

            foreach (var q in resident.Thread.Queue)
            {
                if (q == null || q == active) continue;
                if (q.Mode == VMQueueMode.Idle || q.Priority <= (short)VMQueuePriority.Idle) continue;
                if (NpcAutonomyBrain.IsCookingOrFoodObject(q.Callee))
                {
                    SendNpcChatBubble(lot, targetResidentUid, "Ya estoy preparando comida ahora mismo.");
                    LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: cooking already queued ('{2}').", resident.Name, targetResidentUid, q.Name);
                    return;
                }
            }

            // Case 2: Check if ready-to-eat food is already available on the lot.
            var readyFoodIds = FindReadyFoodOnLot(lot, caller, out short readyObjId, out string readyActName);
            if (readyFoodIds.Count > 0)
            {
                SendNpcChatBubble(lot, targetResidentUid, "¡Ya hay comida servida por ahí, sírvete!");
                LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: ready food already available (obj={2}, act='{3}').",
                    resident.Name, targetResidentUid, readyObjId, readyActName);
                return;
            }

            // Case 3: Search for a fridge (preferred) or grill/buffet offering a Group Meal / Serve interaction.
            bool hasAnyFridge = false;
            VMEntity bestLeader = null;
            VMPieMenuInteraction bestInteraction = null;
            int bestScore = int.MinValue;
            int bestDistSq = int.MaxValue;
            var seenLeaders = new HashSet<short>();

            ulong savedResSeed = lot.Context.RandomSeed;
            var savedResTemp = resident.Thread.TempRegisters;
            var savedResTempXL = resident.Thread.TempXL;
            short savedResHide = resident.ObjectData[(int)VMStackObjectVariable.HideInteraction];
            try
            {
                foreach (var ent in lot.Entities)
                {
                    if (ent is not VMGameObject || ent.Dead || ent.Position == LotTilePos.OUT_OF_WORLD)
                        continue;

                    var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                    if (leader == null || leader.Dead || !seenLeaders.Add(leader.ObjectID))
                        continue;
                    if (leader is VMGameObject go && go.Disabled > 0)
                        continue;

                    string text = NpcAutonomyBrain.GetObjectSearchText(leader);
                    bool isFridge = text.Contains("fridge") || text.Contains("refrigerator");
                    bool isFallbackCook = !isFridge && (text.Contains("grill") || text.Contains("barbecue") || text.Contains("bbq") || text.Contains("buffet"));
                    if (isFridge) hasAnyFridge = true;
                    if (!isFridge && !isFallbackCook)
                        continue;

                    if (IsObjectBroken(leader))
                        continue;

                    var menu = leader.GetPieMenu(lot, resident, false, false);
                    if (menu == null) continue;

                    int dx = leader.Position.TileX - resident.Position.TileX;
                    int dy = leader.Position.TileY - resident.Position.TileY;
                    int distSq = dx * dx + dy * dy;

                    for (int i = 0; i < menu.Count; i++)
                    {
                        var item = menu[i];
                        if (item == null || item.IsTooltip) continue;
                        string full = (item.Name ?? string.Empty).ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(full)) continue;
                        if (full.Contains("single") || full.Contains("quick") || full.Contains("snack")
                            || full.Contains("clean") || full.Contains("restock") || full.Contains("throw")
                            || full.Contains("repair") || full.Contains("sell") || full.Contains("have maid")
                            || full.Contains("have repairman") || full.Contains("have gardener") || full.Contains("serve yourself"))
                            continue;

                        int score = 0;
                        if (full.Contains("group meal") || full.Contains("serve meal") || full.Contains("serve breakfast")
                            || full.Contains("serve lunch") || full.Contains("serve dinner") || full.Contains("serve food")
                            || full.Contains("family meal") || full.Contains("serve"))
                        {
                            score = 100;
                        }
                        else if (full.Contains("cook") || full.Contains("grill") || full.Contains("prepare")
                            || full.Contains("make dinner") || full.Contains("make lunch") || full.Contains("make breakfast")
                            || full.Contains("make meal"))
                        {
                            score = 50;
                        }

                        if (score == 0) continue;
                        if (isFridge) score += 20;

                        if (score > bestScore || (score == bestScore && distSq < bestDistSq))
                        {
                            bestScore = score;
                            bestDistSq = distSq;
                            bestLeader = leader;
                            bestInteraction = item;
                        }
                    }
                }
            }
            finally
            {
                lot.Context.RandomSeed = savedResSeed;
                resident.Thread.TempRegisters = savedResTemp;
                resident.Thread.TempXL = savedResTempXL;
                resident.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedResHide;
            }

            if (bestLeader == null || bestInteraction == null)
            {
                SendNpcChatBubble(lot, targetResidentUid, hasAnyFridge
                    ? "Ahora mismo no puedo cocinar aquí (falta cocina, encimera libre o está averiada)."
                    : "No hay ninguna nevera ni cocina disponible en este solar.");
                LOG.Info("Resident NPC '{0}' (id={1}) AskForFood: no valid Group Meal option (hasFridge={2}).",
                    resident.Name, targetResidentUid, hasAnyFridge);
                return;
            }

            // Case 4: Accept and prepare Group Meal.
            if (activeActionToCancel != null)
            {
                lot.ForwardCommand(new VMNetInteractionCancelCmd
                {
                    ActorUID = targetResidentUid,
                    ActionUID = activeActionToCancel.UID,
                });
            }

            rec.IdleSinceSimTick = -1;
            rec.NextDecisionSimTick = _simTicksElapsed + 300;
            rec.PendingTargetLeaderObjId = bestLeader.ObjectID;
            rec.PendingTargetUntilSimTick = _simTicksElapsed + 180;
            rec.PendingFoodReadyAnnouncement = true;
            rec.PendingFoodRequestedSimTick = _simTicksElapsed;
            rec.PendingFoodExpiresSimTick = _simTicksElapsed + ASK_FOOD_ANNOUNCE_TIMEOUT_TICKS;
            rec.SawResidentCooking = false;
            rec.FoodObjIdsBeforeCook = readyFoodIds;

            SendNpcChatBubble(lot, targetResidentUid, "¡Claro! Ahora mismo preparo un Group Meal.");
            lot.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = targetResidentUid,
                CalleeID = bestLeader.ObjectID,
                Interaction = bestInteraction.ID,
                Param0 = bestInteraction.Param0,
                Global = bestInteraction.Global,
            });
            LOG.Info("Resident NPC '{0}' (id={1}) accepted AskForFood from {2}: '{3}' on obj {4}.",
                resident.Name, targetResidentUid, callerUid, bestInteraction.Name, bestLeader.ObjectID);
        }

        internal bool TryRunResidentLotMaintenance(VM lot, int currentHour)
        {
            // Two-pass resident selection: prefer idle resident (owner first), otherwise an
            // interruptible resident doing casual leisure/skill work (never sleeping, cooking,
            // bathroom, phone, social, or ongoing maintenance).
            ActiveNpcRecord chosenRec = null;
            VMAvatar resident = null;
            VMQueuedAction actionToCancel = null;
            bool chosenWasIdle = false;

            ActiveNpcRecord busyRec = null;
            VMAvatar busyResident = null;
            VMQueuedAction busyActionToCancel = null;

            VMAvatar ownerOnLot = lot.TSOState.OwnerID != 0 ? lot.GetAvatarByPersist(lot.TSOState.OwnerID) : null;

            foreach (var rec in _activeNpcs.Values)
            {
                if (!rec.IsLotResident || rec.LeaveRequested) continue;
                if (_coopCoordinator.IsCoopBot(rec.AvatarId)) continue;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (!IsResidentInterruptibleForMaintenance(ava, rec, out bool isIdle, out var cancelAct))
                    continue;

                bool isOwner = ava.PersistID == lot.TSOState.OwnerID;
                if (isIdle)
                {
                    if (isOwner || chosenRec == null)
                    {
                        chosenRec = rec;
                        resident = ava;
                        actionToCancel = null;
                        chosenWasIdle = true;
                        if (isOwner) break;
                    }
                }
                else if (isOwner || busyRec == null)
                {
                    busyRec = rec;
                    busyResident = ava;
                    busyActionToCancel = cancelAct;
                }
            }

            if (chosenRec == null && busyRec != null)
            {
                chosenRec = busyRec;
                resident = busyResident;
                actionToCancel = busyActionToCancel;
                chosenWasIdle = false;
            }

            if (chosenRec == null || resident == null || resident.Thread == null)
                return false;

            uint residentBudget = (resident.TSOState as VMTSOEntityState)?.Budget?.Value ?? 0;
            uint ownerBudget = ownerOnLot != null ? ((ownerOnLot.TSOState as VMTSOEntityState)?.Budget?.Value ?? 0) : uint.MaxValue;
            bool budgetSafeForService = residentBudget >= SoloNpcSeeder.MIN_NPC_BUDGET
                && ownerBudget >= SoloNpcSeeder.MIN_NPC_BUDGET;

            // Check NPC Controller state (IMPORTANT: controller may be OUT_OF_WORLD!) and live service NPCs.
            VMEntity npcController = null;
            bool maidOnLot = false;
            bool repairmanOnLot = false;
            bool gardenerOnLot = false;
            var phones = new List<VMEntity>();
            var brokenObjects = new List<VMEntity>();
            var seenLeaders = new HashSet<short>();

            foreach (var ent in lot.Entities)
            {
                if (ent == null || ent.Dead) continue;

                if (ent is VMAvatar ava)
                {
                    if (ava.PersistID == 0)
                    {
                        uint g = ava.Object?.OBJ?.GUID ?? 0;
                        if (g == GUID_NPC_MAID) maidOnLot = true;
                        else if (g == GUID_NPC_REPAIRMAN) repairmanOnLot = true;
                        else if (g == GUID_NPC_GARDENER) gardenerOnLot = true;
                    }
                    continue;
                }

                uint objGuid = (ent.MasterDefinition ?? ent.Object?.OBJ)?.GUID ?? 0;
                if (objGuid == GUID_NPC_CONTROLLER)
                {
                    npcController = ent;
                    continue;
                }

                if (ent.Position == LotTilePos.OUT_OF_WORLD) continue;

                var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                if (leader == null || leader.Dead || !seenLeaders.Add(leader.ObjectID))
                    continue;
                if (leader is VMGameObject go && go.Disabled > 0)
                    continue;

                if (IsObjectBroken(leader))
                {
                    brokenObjects.Add(leader);
                }
                else if (IsPhoneObject(leader))
                {
                    phones.Add(leader);
                }
            }

            // Attributes verified in npccontroller.iff STR#256:
            // [0] aGardenerHired, [2] aMaidHired, [4] aRepairmanHired.
            bool gardenerHired = npcController != null && npcController.GetAttribute(0) != 0;
            bool maidHired = npcController != null && npcController.GetAttribute(2) != 0;
            bool repairmanHired = npcController != null && npcController.GetAttribute(4) != 0;
            // Verified in npccontroller.iff BHAV #4097: Repairman spawns same-day only during 10:00..16:59.
            bool repairmanSameDayWindow = currentHour >= 10 && currentHour < 17;

            int messScore = 0;
            int plantNeedScore = 0;

            void CancelIfNeeded()
            {
                if (actionToCancel != null)
                {
                    lot.ForwardCommand(new VMNetInteractionCancelCmd
                    {
                        ActorUID = resident.PersistID,
                        ActionUID = actionToCancel.UID,
                    });
                }
            }

            ulong savedSeed = lot.Context.RandomSeed;
            var savedTemp = resident.Thread.TempRegisters;
            var savedTempXL = resident.Thread.TempXL;
            short savedHide = resident.ObjectData[(int)VMStackObjectVariable.HideInteraction];

            try
            {
                // Priority 1: Broken objects -> Hire Repairman (in 10:00..16:59), or direct Repair fallback.
                if (brokenObjects.Count > 0 && !repairmanOnLot && !repairmanHired)
                {
                    if (repairmanSameDayWindow
                        && budgetSafeForService
                        && _simTicksElapsed >= _repairServiceCooldownUntilTick
                        && resident.GetPersonData(VMPersonDataVariable.RepairmanRehireTicker) <= 0
                        && TryFindPhoneServiceCall(lot, resident, phones, "hire repairman", out var repPhone, out var repItem))
                    {
                        CancelIfNeeded();
                        DispatchResidentMaintenanceCmd(lot, resident, chosenRec, repPhone, repItem);
                        _repairServiceCooldownUntilTick = _simTicksElapsed + SERVICE_CALL_COOLDOWN_TICKS;
                        LOG.Info("Resident NPC '{0}' (id={1}, {2}) called Repairman via phone on lot {3} (broken={4}, hour={5:00}, ctrl={6}, phones={7}).",
                            resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                            _context.DbId, brokenObjects.Count, currentHour, npcController != null, phones.Count);
                        return true;
                    }

                    if (_simTicksElapsed >= _directRepairCooldownUntilTick)
                    {
                        for (int i = 0; i < brokenObjects.Count; i++)
                        {
                            var bObj = brokenObjects[i];
                            var menu = bObj.GetPieMenu(lot, resident, false, false);
                            if (menu == null) continue;
                            for (int j = 0; j < menu.Count; j++)
                            {
                                var item = menu[j];
                                if (item == null || item.IsTooltip) continue;
                                bool isRepair = ((item.Entry?.Flags ?? 0) & TTABFlags.TSOIsRepair) > 0
                                    || NpcAutonomyBrain.NormalizeInteractionName(item.Name) == "repair";
                                if (!isRepair) continue;

                                CancelIfNeeded();
                                DispatchResidentMaintenanceCmd(lot, resident, chosenRec, bObj, item);
                                _directRepairCooldownUntilTick = _simTicksElapsed + DIRECT_MAINT_COOLDOWN_TICKS;
                                LOG.Info("Resident NPC '{0}' (id={1}, {2}) directly repairing broken obj {3} on lot {4} (fallback; hour={5:00}, sameDayWindow={6}, phones={7}, broken={8}).",
                                    resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                                    bObj.ObjectID, _context.DbId, currentHour, repairmanSameDayWindow, phones.Count, brokenObjects.Count);
                                return true;
                            }
                        }
                    }
                }

                // Priority 2: Dirt / trash / puddles / roaches / dirty items -> Hire Maid, or direct clean fallback.
                bool maidMissingNow = !maidOnLot && (!maidHired || currentHour < 10 || currentHour >= 12);
                if (maidMissingNow)
                {
                    VMEntity fallbackCleanObj = null;
                    VMPieMenuInteraction fallbackCleanItem = null;
                    bool fallbackIsPriorityMess = false;
                    int scanned = 0;
                    seenLeaders.Clear();

                    foreach (var ent in lot.Entities)
                    {
                        if (scanned >= MAX_MAINTENANCE_SCAN_OBJECTS) break;
                        if (ent is not VMGameObject || ent.Dead || ent.Position == LotTilePos.OUT_OF_WORLD)
                            continue;

                        var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                        if (leader == null || leader.Dead || !seenLeaders.Add(leader.ObjectID))
                            continue;
                        if (leader is VMGameObject go && go.Disabled > 0)
                            continue;
                        if (IsObjectBroken(leader))
                            continue;

                        uint g = (leader.MasterDefinition ?? leader.Object?.OBJ)?.GUID ?? 0;
                        string text = NpcAutonomyBrain.GetObjectSearchText(leader);
                        bool isAlwaysMess = g == GUID_ASH || g == GUID_ROACHES || g == GUID_TRASH_PILE
                            || text.Contains("flood") || text.Contains("puddle") || text.Contains("poop")
                            || text.Contains("deadmouse") || text.Contains("trashpile");

                        bool maybeCleanable = isAlwaysMess
                            || text.Contains("food") || text.Contains("plate") || text.Contains("dish")
                            || text.Contains("trash") || text.Contains("toilet") || text.Contains("shower")
                            || text.Contains("tub") || text.Contains("sink") || text.Contains("counter")
                            || text.Contains("bed") || text.Contains("litter") || text.Contains("cage")
                            || text.Contains("newspaper") || text.Contains("magazine") || text.Contains("fishbowl")
                            || text.Contains("petfoodbowl") || text.Contains("aquarium");
                        if (!maybeCleanable)
                            continue;

                        scanned++;
                        if (isAlwaysMess)
                            messScore += 2;

                        var menu = leader.GetPieMenu(lot, resident, false, false);
                        if (menu == null) continue;
                        for (int i = 0; i < menu.Count; i++)
                        {
                            var item = menu[i];
                            if (item == null || item.IsTooltip) continue;
                            string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                            if (string.IsNullOrEmpty(norm)) continue;
                            if (norm.Contains("have maid") || norm.Contains("clean & restock") || norm.Contains("sell")
                                || norm.Contains("dispose") || norm.Contains("delete"))
                                continue;

                            bool isCleanAct = norm == "clean" || norm == "clean up" || norm.Contains("mop")
                                || norm.Contains("sweep") || norm.Contains("spray") || norm.Contains("wash dishes")
                                || norm.Contains("throw away") || norm.Contains("empty") || norm.Contains("unclog")
                                || norm.Contains("scoop") || norm == "make bed";
                            if (!isCleanAct) continue;

                            if (!isAlwaysMess) messScore += 1;
                            if (fallbackCleanObj == null || (isAlwaysMess && !fallbackIsPriorityMess))
                            {
                                fallbackCleanObj = leader;
                                fallbackCleanItem = item;
                                fallbackIsPriorityMess = isAlwaysMess;
                            }
                            break;
                        }
                    }

                    if (messScore >= 2)
                    {
                        if (!maidHired
                            && budgetSafeForService
                            && _simTicksElapsed >= _maidServiceCooldownUntilTick
                            && resident.GetPersonData(VMPersonDataVariable.MaidRehireTicker) <= 0
                            && TryFindPhoneServiceCall(lot, resident, phones, "hire maid", out var maidPhone, out var maidItem))
                        {
                            CancelIfNeeded();
                            DispatchResidentMaintenanceCmd(lot, resident, chosenRec, maidPhone, maidItem);
                            _maidServiceCooldownUntilTick = _simTicksElapsed + SERVICE_CALL_COOLDOWN_TICKS;
                            LOG.Info("Resident NPC '{0}' (id={1}, {2}) called Maid via phone on lot {3} (messScore={4}, hour={5:00}, ctrl={6}).",
                                resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                                _context.DbId, messScore, currentHour, npcController != null);
                            return true;
                        }

                        if (_simTicksElapsed >= _directCleanCooldownUntilTick && fallbackCleanObj != null && fallbackCleanItem != null)
                        {
                            CancelIfNeeded();
                            DispatchResidentMaintenanceCmd(lot, resident, chosenRec, fallbackCleanObj, fallbackCleanItem);
                            _directCleanCooldownUntilTick = _simTicksElapsed + DIRECT_MAINT_COOLDOWN_TICKS;
                            LOG.Info("Resident NPC '{0}' (id={1}, {2}) directly cleaning '{3}' on obj {4} on lot {5} (fallback; messScore={6}, maidHired={7}).",
                                resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                                fallbackCleanItem.Name, fallbackCleanObj.ObjectID, _context.DbId, messScore, maidHired);
                            return true;
                        }
                    }
                }

                // Priority 3: Wilted/dry plants -> Hire Gardener, or direct Water fallback.
                if (!gardenerOnLot && !gardenerHired)
                {
                    VMEntity fallbackWaterObj = null;
                    VMPieMenuInteraction fallbackWaterItem = null;
                    int scanned = 0;
                    seenLeaders.Clear();

                    foreach (var ent in lot.Entities)
                    {
                        if (scanned >= MAX_MAINTENANCE_SCAN_OBJECTS) break;
                        if (ent is not VMGameObject || ent.Dead || ent.Position == LotTilePos.OUT_OF_WORLD)
                            continue;

                        var leader = ent.MultitileGroup?.GetInteractionGroupLeader(ent) ?? ent;
                        if (leader == null || leader.Dead || !seenLeaders.Add(leader.ObjectID))
                            continue;
                        if (leader is VMGameObject go && go.Disabled > 0)
                            continue;

                        string text = NpcAutonomyBrain.GetObjectSearchText(leader);
                        if (text.Contains("trashflower") || text.Contains("giftflowers") || text.Contains("lamp"))
                            continue;

                        bool isPlant = text.Contains("plant") || text.Contains("flower")
                            || text.Contains("gardenplot") || text.Contains("mystictree");
                        if (!isPlant)
                            continue;

                        scanned++;
                        var menu = leader.GetPieMenu(lot, resident, false, false);
                        if (menu == null) continue;
                        for (int i = 0; i < menu.Count; i++)
                        {
                            var item = menu[i];
                            if (item == null || item.IsTooltip) continue;
                            string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                            if (string.IsNullOrEmpty(norm)) continue;
                            if (norm.Contains("have gardener") || norm.Contains("force ") || norm.Contains("stomp")
                                || norm.Contains("pick") || norm.Contains("throw away"))
                                continue;

                            if (norm == "replant")
                            {
                                plantNeedScore += 2;
                            }
                            else if (norm == "water")
                            {
                                plantNeedScore += 1;
                                if (fallbackWaterObj == null)
                                {
                                    fallbackWaterObj = leader;
                                    fallbackWaterItem = item;
                                }
                            }
                        }
                    }

                    if (plantNeedScore >= 2)
                    {
                        if (budgetSafeForService
                            && _simTicksElapsed >= _gardenerServiceCooldownUntilTick
                            && resident.GetPersonData(VMPersonDataVariable.GardenerRehireTicker) <= 0
                            && TryFindPhoneServiceCall(lot, resident, phones, "hire gardener", out var gardPhone, out var gardItem))
                        {
                            CancelIfNeeded();
                            DispatchResidentMaintenanceCmd(lot, resident, chosenRec, gardPhone, gardItem);
                            _gardenerServiceCooldownUntilTick = _simTicksElapsed + SERVICE_CALL_COOLDOWN_TICKS;
                            LOG.Info("Resident NPC '{0}' (id={1}, {2}) called Gardener via phone on lot {3} (plantNeedScore={4}, hour={5:00}, ctrl={6}).",
                                resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                                _context.DbId, plantNeedScore, currentHour, npcController != null);
                            return true;
                        }

                        if (_simTicksElapsed >= _directGardenCooldownUntilTick && fallbackWaterObj != null && fallbackWaterItem != null)
                        {
                            CancelIfNeeded();
                            DispatchResidentMaintenanceCmd(lot, resident, chosenRec, fallbackWaterObj, fallbackWaterItem);
                            _directGardenCooldownUntilTick = _simTicksElapsed + DIRECT_MAINT_COOLDOWN_TICKS;
                            LOG.Info("Resident NPC '{0}' (id={1}, {2}) directly watering obj {3} on lot {4} (fallback; plantNeedScore={5}).",
                                resident.Name, resident.PersistID, chosenWasIdle ? "idle" : $"interrupted '{actionToCancel?.Name}'",
                                fallbackWaterObj.ObjectID, _context.DbId, plantNeedScore);
                            return true;
                        }
                    }
                }

                if (brokenObjects.Count > 0 || messScore >= 2 || plantNeedScore >= 2)
                {
                    LOG.Info("Maintenance scan lot {0} (hour={1:00}, resident='{2}' [{3}], phones={4}, ctrl={5}): broken={6}, mess={7}, plants={8}, hired=(R:{9}/M:{10}/G:{11}), onLot=(R:{12}/M:{13}/G:{14}), budgetSafe={15} -> no action dispatched (cooldown/already hired/no valid interaction).",
                        _context.DbId, currentHour, resident.Name, chosenWasIdle ? "idle" : "busy", phones.Count, npcController != null,
                        brokenObjects.Count, messScore, plantNeedScore,
                        repairmanHired, maidHired, gardenerHired,
                        repairmanOnLot, maidOnLot, gardenerOnLot, budgetSafeForService);
                }
            }
            finally
            {
                lot.Context.RandomSeed = savedSeed;
                resident.Thread.TempRegisters = savedTemp;
                resident.Thread.TempXL = savedTempXL;
                resident.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            return false;
        }

        private static bool TryFindPhoneServiceCall(
            VM lot,
            VMAvatar resident,
            List<VMEntity> phones,
            string targetInteractionLower,
            out VMEntity chosenPhone,
            out VMPieMenuInteraction chosenItem)
        {
            chosenPhone = null;
            chosenItem = null;
            if (phones == null || phones.Count == 0)
                return false;

            for (int i = 0; i < phones.Count; i++)
            {
                var phone = phones[i];
                var menu = phone.GetPieMenu(lot, resident, false, false);
                if (menu == null) continue;
                for (int j = 0; j < menu.Count; j++)
                {
                    var item = menu[j];
                    if (item == null || item.IsTooltip) continue;
                    string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                    if (norm == targetInteractionLower)
                    {
                        chosenPhone = phone;
                        chosenItem = item;
                        return true;
                    }
                }
            }
            return false;
        }

        internal uint HumanActiveStationGuid => _humanActiveStationGuid;
        internal CoopStationCategory HumanActiveStationCategory => _humanActiveStationCategory;
        internal bool IsStationHumanOwned(short leaderId) => _humanOwnedStationLeaders.Contains(leaderId);
        internal bool HasActiveCoopSession => _coopCoordinator.HasActiveSession;
        internal int ActiveCoopAssignedBotCount => _coopCoordinator.AssignedBotCount;
        internal JobLotBotCoordinator JobBots => _jobBots;
        public bool RequiresNormalSpeedLock => _coopCoordinator.RequiresNormalSpeedLock;

        public void OnHumanChat(uint senderUid, string message)
        {
            _coopCoordinator.OnHumanChat(senderUid, message);
        }

        private void TickJobLot(VM lot)
        {
            VMAvatar humanAvatar = UpdateHumanIdleState(lot);

            if (_activeNpcs.Count > 0)
            {
                ReconcileDepartedNpcs(lot);
                if (_simTicksElapsed - _lastReactiveSimTick >= REACTIVE_INTERVAL_TICKS)
                {
                    _lastReactiveSimTick = _simTicksElapsed;
                    foreach (var rec in _activeNpcs.Values)
                    {
                        var ava = lot.GetAvatarByPersist(rec.AvatarId);
                        if (ava != null && ava.KillTimeout == -1)
                            _brain.HandleReactiveState(lot, ava, _simTicksElapsed, IsNpc, true);
                    }
                }
            }

            switch (GetJobLotKind(lot))
            {
                case JobLotKind.Nightclub:
                    TickNightclubJobLot(lot, humanAvatar);
                    break;
                case JobLotKind.RobotFactory:
                    TickRobotFactoryJobLot(lot);
                    break;
            }
        }

        private void TickNightclubJobLot(VM lot, VMAvatar humanAvatar)
        {
            var humanJobs = CollectActiveHumans(lot).Select(h => h.GetPersonData(VMPersonDataVariable.OnlineJobID)).ToList();
            var (djBots, dancerBots) = JobLotPolicy.GetNightclubBots(
                humanJobs.Count(j => j == NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ),
                humanJobs.Count(j => j == NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER));
            _jobLotBotQuota = djBots + dancerBots;

            if (humanAvatar != null)
            {
                TrySpawnJobLotBot(
                    lot,
                    djBots > 0 ? NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ : NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER,
                    humanAvatar.GetPersonData(VMPersonDataVariable.OnlineJobGrade));
            }

            // Ready in the staff room before the round starts, even if the player has not picked a station yet.
            if (humanAvatar != null && _simTicksElapsed - _lastClockInOrderTick >= CLOCK_IN_RETRY_TICKS)
            {
                _lastClockInOrderTick = _simTicksElapsed;
                foreach (var rec in _activeNpcs.Values.Where(r => !r.LeaveRequested))
                {
                    var bot = lot.GetAvatarByPersist(rec.AvatarId);
                    if (bot != null)
                        _coopCoordinator.SendNightclubPartnerAhead(lot, humanAvatar, bot, _rng, _simTicksElapsed);
                    if (NpcAutonomyBrain.IsAvatarIdle(bot)
                        && NightclubStaffRoute.NeedsClockIn(lot, bot)
                        && NightclubStaffRoute.TryGetClockInStep(lot, bot, _rng, out var clockIn))
                    {
                        lot.ForwardCommand(clockIn);
                    }
                }
            }

            _coopCoordinator.Tick(
                lot,
                humanAvatar,
                _simTicksElapsed,
                true,
                () => SelectCoopBotCandidates(lot),
                botId => _activeNpcs.TryGetValue(botId, out var r) && !r.LeaveRequested,
                botId => CancelCasualActionForCoopBot(lot, botId),
                _ => { }, // the quota above already brings the partner
                botId => OnCoopBotReleased(lot, botId));
        }

        private void TickRobotFactoryJobLot(VM lot)
        {
            if (!_jobBots.TryAttach(lot)) return;

            int lotGrade = JobLotPolicy.ParseGrade(_lotPersist.name);
            var humans = CollectActiveHumans(lot);
            _jobLotBotQuota = JobLotPolicy.GetRequiredBots(JobLotKind.RobotFactory, lotGrade, humans.Count(h =>
                h.GetPersonData(VMPersonDataVariable.OnlineJobID) == JobLotPolicy.JOB_ID_ROBOT_FACTORY
                && h.GetPersonData(VMPersonDataVariable.OnlineJobGrade) >= lotGrade));

            if (_jobBots.IsShiftOver(lot))
            {
                if (_activeNpcs.Values.Any(r => !r.LeaveRequested)) RequestAllLeave(lot);
                return;
            }

            if (_jobBots.IsArrivalWindow(lot))
            {
                if (!_jobBots.IsRoundActive) DismissUnneededJobBots(lot);
                TrySpawnJobLotBot(lot, JobLotPolicy.JOB_ID_ROBOT_FACTORY, lotGrade);
            }

            var bots = _activeNpcs.Values
                .Where(r => !r.LeaveRequested)
                .Select(r => lot.GetAvatarByPersist(r.AvatarId))
                .Where(a => a != null && a.KillTimeout == -1 && !JobLotBotCoordinator.IsKilled(a))
                .ToList();
            _jobBots.Tick(lot, humans, bots, _simTicksElapsed, (uid, text) => SendNpcChatBubble(lot, uid, text));
        }

        /// <summary>During the intermission: bots killed on the belt go home to be replaced, and so do those over the quota.</summary>
        private void DismissUnneededJobBots(VM lot)
        {
            var working = _activeNpcs.Values.Where(r => !r.LeaveRequested).ToList();
            foreach (var rec in working.ToList())
            {
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava == null || !JobLotBotCoordinator.IsKilled(ava) || _jobLotReplacements >= MAX_JOB_BOT_REPLACEMENTS) continue;
                _jobLotReplacements++;
                working.Remove(rec);
                DismissJobBot(lot, rec);
            }
            foreach (var rec in working.Skip(_jobLotBotQuota))
                DismissJobBot(lot, rec);
        }

        private static void DismissJobBot(VM lot, ActiveNpcRecord rec)
        {
            rec.LeaveRequested = true;
            lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = rec.AvatarId });
        }

        private void TrySpawnJobLotBot(VM lot, short jobId, int grade)
        {
            if (_simTicksElapsed < 30 || _simTicksElapsed - _lastTempCoopSpawnTick < 30) return;
            int pending;
            lock (_pendingSpawns) pending = _pendingSpawns.Count;
            if (CountWorkingJobBots() + pending >= _jobLotBotQuota) return;

            _lastTempCoopSpawnTick = _simTicksElapsed;
            BeginSpawnTemporaryCoopBot(lot, jobId, grade);
        }

        private int CountWorkingJobBots()
        {
            return _activeNpcs.Values.Count(r => !r.LeaveRequested);
        }

        private void OnCoopBotReleased(VM lot, uint botId)
        {
            if (!_activeNpcs.TryGetValue(botId, out var rec))
                return;

            rec.NextDecisionSimTick = _simTicksElapsed + 90;
            // On JobLots the bots stay ready across rounds until the shift ends or the player leaves.
            if (_isJobLot)
                return;

            if (rec.IsTemporaryCoopBot && !rec.LeaveRequested)
            {
                rec.LeaveRequested = true;
                var ava = lot?.GetAvatarByPersist(botId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                {
                    lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = botId });
                    LOG.Info("Temporary coop bot '{0}' (id={1}) dismissed after coop session ended.", ava.Name, botId);
                }
            }
        }

        private void DismissOrphanedTemporaryCoopBots(VM lot)
        {
            if (lot == null || lot.Aborting) return;
            foreach (var rec in _activeNpcs.Values)
            {
                if (!rec.IsTemporaryCoopBot || rec.LeaveRequested || _coopCoordinator.IsCoopBot(rec.AvatarId))
                    continue;
                rec.LeaveRequested = true;
                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (ava != null && !ava.Dead && ava.KillTimeout == -1)
                    lot.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = rec.AvatarId });
            }
        }

        private List<uint> SelectCoopBotCandidates(VM lot)
        {
            // Order: idle visitors -> idle residents -> casual-leisure visitors -> casual-leisure residents.
            var idleVisitors = new List<uint>();
            var idleResidents = new List<uint>();
            var casualVisitors = new List<uint>();
            var casualResidents = new List<uint>();

            foreach (var rec in _activeNpcs.Values)
            {
                if (rec.LeaveRequested || _coopCoordinator.IsCoopBot(rec.AvatarId))
                    continue;
                if (rec.PendingFoodReadyAnnouncement)
                    continue;

                var ava = lot.GetAvatarByPersist(rec.AvatarId);
                if (!IsResidentInterruptibleForMaintenance(ava, rec, out bool isIdle, out _))
                    continue;

                if (isIdle)
                {
                    if (rec.IsLotResident) idleResidents.Add(rec.AvatarId);
                    else idleVisitors.Add(rec.AvatarId);
                }
                else
                {
                    if (rec.IsLotResident) casualResidents.Add(rec.AvatarId);
                    else casualVisitors.Add(rec.AvatarId);
                }
            }

            var ordered = new List<uint>(idleVisitors.Count + idleResidents.Count + casualVisitors.Count + casualResidents.Count);
            ordered.AddRange(idleVisitors);
            ordered.AddRange(idleResidents);
            ordered.AddRange(casualVisitors);
            ordered.AddRange(casualResidents);
            return ordered;
        }

        private void CancelCasualActionForCoopBot(VM lot, uint botId)
        {
            if (_socialSupport.IsNpcInActiveSession(botId))
                _socialSupport.AbortSessionForNpc(botId, _simTicksElapsed, Stopwatch.GetTimestamp());

            var ava = lot?.GetAvatarByPersist(botId);
            if (ava?.Thread == null) return;
            var active = ava.Thread.ActiveAction;
            if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
            {
                lot.ForwardCommand(new VMNetInteractionCancelCmd
                {
                    ActorUID = botId,
                    ActionUID = active.UID,
                });
            }
        }

        private void RequestTemporaryCoopBotSpawns(VM lot, int shortage)
        {
            if (shortage <= 0 || !IsCoopBotsEnabled() || !_coopCoordinator.HasActiveSession)
                return;

            if ((_simTicksElapsed - _lastTempCoopSpawnTick) < 30)
                return;
            _lastTempCoopSpawnTick = _simTicksElapsed;

            int activeOrPendingTemp;
            lock (_pendingSpawns)
            {
                activeOrPendingTemp = _activeNpcs.Values.Count(r => r.IsTemporaryCoopBot && !r.LeaveRequested);
                if (_pendingSpawns.Count >= shortage)
                    return;
            }

            if (activeOrPendingTemp >= 3)
                return;

            BeginSpawnTemporaryCoopBot(lot);
        }

        /// <param name="shiftJobId">On JobLots, the job the bot covers. 0 for the cooperative tables of ordinary lots.</param>
        private void BeginSpawnTemporaryCoopBot(VM lot, short shiftJobId = 0, int shiftGrade = 0)
        {
            var humanIds = CollectActiveHumans(lot).Select(h => h.PersistID).ToHashSet();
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
                    if (!_cachedSystemUserId.HasValue)
                    {
                        _cachedSystemUserId = SoloNpcSeeder.GetSystemUserId(da);
                        if (!_cachedSystemUserId.HasValue && _config.Archive != null && _lotPersist != null)
                        {
                            int seedShardId = _lotPersist.shard_id > 0 ? _lotPersist.shard_id : 1;
                            _cachedSystemUserId = SoloNpcSeeder.EnsureSeeded(
                                _daFactory, FSO.Content.Content.Get(), seedShardId, _config.Archive);
                        }
                    }

                    if (!_cachedSystemUserId.HasValue)
                        return;

                    var pool = da.Avatars.GetByUserId(_cachedSystemUserId.Value);
                    if (pool == null || pool.Count == 0)
                        return;

                    var candidates = pool.Where(a =>
                        !excludedIds.Contains(a.avatar_id)
                        && da.AvatarClaims.GetByAvatarID(a.avatar_id) == null).ToList();
                    if (candidates.Count == 0)
                        return;

                    var chosen = candidates[_bgRng.Next(candidates.Count)];
                    chosenId = chosen.avatar_id;
                    lock (_pendingSpawns)
                    {
                        if (!_pendingSpawns.Add(chosenId))
                            return;
                    }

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
                    if (shiftJobId > 0)
                        JobLotPolicy.ApplyShiftProfile(state, shiftJobId, shiftGrade, humanIds, pool.Select(a => a.avatar_id));

                    _enqueueLotAction(() =>
                    {
                        bool spawned = false;
                        try
                        {
                            if (lot == null || lot.Aborting || !IsCoopBotsEnabled())
                                return;
                            if (lot.GetAvatarByPersist(chosenId) != null)
                                return;
                            if (shiftJobId > 0)
                            {
                                if (CountWorkingJobBots() >= _jobLotBotQuota) return;
                            }
                            else if (!_coopCoordinator.HasActiveSession
                                || _coopCoordinator.AssignedBotCount >= _coopCoordinator.RequiredBots)
                            {
                                return;
                            }

                            _activeNpcs[chosenId] = new ActiveNpcRecord
                            {
                                AvatarId = chosenId,
                                JoinedSimTick = _simTicksElapsed,
                                PlannedLeaveSimTick = _simTicksElapsed + 30 * 600,
                                LastDecisionSimTick = _simTicksElapsed,
                                IdleSinceSimTick = _simTicksElapsed,
                                NextDecisionSimTick = _simTicksElapsed + 60,
                                NextReactiveSimTick = _simTicksElapsed + (chosenId % REACTIVE_INTERVAL_TICKS),
                                GraceUntilSimTick = _simTicksElapsed + JOIN_GRACE_TICKS,
                                LeaveRequested = false,
                                IsTemporaryCoopBot = true,
                            };

                            lot.ForwardCommand(new VMNetSimJoinCmd
                            {
                                ActorUID = chosenId,
                                AvatarState = state,
                            });
                            spawned = true;
                            LOG.Info("Temporary coop bot '{0}' (id={1}) spawned for plugin 0x{2:X8} on lot {3}.",
                                state.Name, chosenId, _coopCoordinator.ActivePluginId, _context.DbId);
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
                    LOG.Warn(ex, "LotNpcManager failed while spawning temporary coop bot for lot {0}.", _context.DbId);
                    if (chosenId != 0)
                    {
                        lock (_pendingSpawns) _pendingSpawns.Remove(chosenId);
                    }
                }
            });
        }

        private bool TryDispatchBotStationCleanup(
            VM lot,
            VMAvatar ava,
            ActiveNpcRecord rec,
            HashSet<short> protectedHumanObjIds)
        {
            short stationLeaderId = rec.LastWorkedStationLeaderId;
            if (stationLeaderId == 0)
                return false;

            if (rec.StationCleanupAttempts >= MAX_STATION_CLEANUP_ATTEMPTS)
            {
                rec.LastWorkedStationLeaderId = 0;
                _botOwnedStationLeaders.Remove(stationLeaderId);
                return false;
            }

            var station = lot.GetObjectById(stationLeaderId);
            if (station == null || station.Dead || station.Position == LotTilePos.OUT_OF_WORLD)
            {
                rec.LastWorkedStationLeaderId = 0;
                _botOwnedStationLeaders.Remove(stationLeaderId);
                return false;
            }

            uint? recordedOwner = _botOwnedStationLeaders.TryGetValue(stationLeaderId, out uint ownerId) ? ownerId : (uint?)null;
            bool isHumanOwned = _humanOwnedStationLeaders.Contains(stationLeaderId);
            bool isProtected = protectedHumanObjIds != null && protectedHumanObjIds.Contains(stationLeaderId);
            bool isOccupied = station.GetFlag(VMEntityFlags.Occupied);
            bool isBroken = IsObjectBroken(station);
            uint botBudget = (ava.TSOState as VMTSOEntityState)?.Budget?.Value ?? 0;

            if (!NpcAutonomyBrain.CanBotCleanStation(
                IsCoopBotsEnabled(),
                stationLeaderId,
                ava.PersistID,
                recordedOwner,
                isHumanOwned,
                isProtected,
                isOccupied,
                isBroken,
                botBudget,
                isSellAction: true))
            {
                if (isHumanOwned || !recordedOwner.HasValue || recordedOwner.Value != ava.PersistID)
                {
                    rec.LastWorkedStationLeaderId = 0;
                }
                return false;
            }

            // Collect the station itself, any slotted child items, and any nearby bot-owned crafted gnomes.
            var candidates = new List<VMEntity> { station };
            int slotCount = station.TotalSlots();
            for (int s = 0; s < slotCount; s++)
            {
                var slotted = station.GetSlot(s);
                if (slotted != null && !slotted.Dead && slotted is VMGameObject)
                    candidates.Add(slotted);
            }

            foreach (var ent in lot.Entities)
            {
                if (ent is not VMGameObject go || go.Dead || go.Position == LotTilePos.OUT_OF_WORLD)
                    continue;
                uint g = (go.MasterDefinition ?? go.Object?.OBJ)?.GUID ?? 0;
                if (g != GUID_CRAFTED_GNOME)
                    continue;
                if (go.TSOState is VMTSOObjectState tso && tso.OwnerID == ava.PersistID)
                {
                    int dx = go.Position.TileX - station.Position.TileX;
                    int dy = go.Position.TileY - station.Position.TileY;
                    if (dx * dx + dy * dy <= 16)
                        candidates.Add(go);
                }
            }

            VMEntity bestTarget = null;
            VMPieMenuInteraction bestItem = null;
            int bestScore = 0;

            ulong savedSeed = lot.Context.RandomSeed;
            var savedTemp = ava.Thread.TempRegisters;
            var savedTempXL = ava.Thread.TempXL;
            short savedHide = ava.ObjectData[(int)VMStackObjectVariable.HideInteraction];
            try
            {
                for (int c = 0; c < candidates.Count; c++)
                {
                    var cand = candidates[c];
                    if (cand == null || cand.Dead) continue;
                    if (protectedHumanObjIds != null && protectedHumanObjIds.Contains(cand.ObjectID))
                        continue;

                    var menu = cand.GetPieMenu(lot, ava, false, false);
                    if (menu == null) continue;
                    for (int i = 0; i < menu.Count; i++)
                    {
                        var item = menu[i];
                        if (item == null || item.IsTooltip) continue;
                        int score = NpcAutonomyBrain.ScoreBotStationCleanupInteraction(item.Name);
                        if (score <= 0) continue;

                        bool isSell = score >= 100;
                        if (!isSell && botBudget < SoloNpcSeeder.MIN_NPC_BUDGET)
                            continue;

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestTarget = cand;
                            bestItem = item;
                        }
                    }
                }
            }
            finally
            {
                lot.Context.RandomSeed = savedSeed;
                ava.Thread.TempRegisters = savedTemp;
                ava.Thread.TempXL = savedTempXL;
                ava.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            if (bestTarget == null || bestItem == null)
            {
                rec.LastWorkedStationLeaderId = 0;
                _botOwnedStationLeaders.Remove(stationLeaderId);
                return false;
            }

            rec.StationCleanupAttempts++;
            rec.NextStationCleanupSimTick = _simTicksElapsed + STATION_CLEANUP_RETRY_COOLDOWN_TICKS;
            rec.IdleSinceSimTick = -1;
            rec.NextDecisionSimTick = _simTicksElapsed + 180;
            rec.PendingTargetLeaderObjId = bestTarget.ObjectID;
            rec.PendingTargetUntilSimTick = _simTicksElapsed + 120;

            lot.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = ava.PersistID,
                CalleeID = bestTarget.ObjectID,
                Interaction = bestItem.ID,
                Param0 = bestItem.Param0,
                Global = bestItem.Global,
            });
            LOG.Info("Bot '{0}' (id={1}) cleaning own station work: '{2}' on obj {3} (station={4}, attempt={5}).",
                ava.Name, ava.PersistID, bestItem.Name, bestTarget.ObjectID, stationLeaderId, rec.StationCleanupAttempts);
            return true;
        }

        private void DispatchResidentMaintenanceCmd(
            VM lot,
            VMAvatar resident,
            ActiveNpcRecord rec,
            VMEntity targetObj,
            VMPieMenuInteraction item)
        {
            if (_socialSupport.IsNpcInActiveSession(resident.PersistID))
                _socialSupport.AbortSessionForNpc(resident.PersistID, _simTicksElapsed, Stopwatch.GetTimestamp());

            rec.IdleSinceSimTick = -1;
            rec.NextDecisionSimTick = _simTicksElapsed + 300;
            rec.PendingTargetLeaderObjId = targetObj.ObjectID;
            rec.PendingTargetUntilSimTick = _simTicksElapsed + 180;
            lot.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = resident.PersistID,
                CalleeID = targetObj.ObjectID,
                Interaction = item.ID,
                Param0 = item.Param0,
                Global = item.Global,
            });
        }
    }
}
