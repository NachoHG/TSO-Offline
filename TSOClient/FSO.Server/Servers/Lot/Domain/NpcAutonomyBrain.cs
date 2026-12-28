using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.Server.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using FSO.SimAntics.Primitives;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    public enum NpcPersonalityTrait
    {
        Sociable,
        Curious,
        Relaxed,
        Artistic,
        Handy,
        Active
    }

    internal enum NpcActivityDurationKind
    {
        None = 0,
        Leisure = 1,
        Skill = 2,
    }

    internal enum CoopStationCategory
    {
        None = 0,
        Easel,
        GnomeWorkbench,
        Typewriter,
        Chalkboard,
        ChemistrySet,
        CanningStation,
        Telemarketing,
        Pinata,
        SkillCooking,
        SkillMechanical,
        SkillCharisma,
        SkillBody,
        SkillLogic,
        SkillCreativity,
        SkillGeneric,
    }

    public sealed class NpcDecisionContext
    {
        public long SimTick;
        public bool IsResidentialLot;
        public bool IsLotResident;
        public int CurrentHour = 12;
        public bool AllowSocialInit;
        public bool HumanEligibleForSocial;
        public bool IsPlayerFreeWill;
        public bool EnableCoopBots;
        public uint HumanActiveStationGuid;
        internal CoopStationCategory HumanActiveStationCategory;
        public HashSet<short> HumanOwnedStationLeaderIds;
        public bool SuppressCoopMirroring;
        public HashSet<short> ProtectedHumanLeaderObjIds;
        public Dictionary<short, int> NpcObjectUsageCounts;
        public List<(short tileX, short tileY, sbyte level, ushort roomId)> ActiveNpcPositions;
        public Dictionary<ushort, int> RoomNpcOccupancy;
        public Dictionary<string, int> ActiveNpcActivityCounts;
        public int FreeToiletCount = -1;
        public int FreeFridgeCount = -1;
        public bool HasHumanOnLot;
        public HashSet<uint> LeavingNpcIds;
        public Func<uint, bool> IsNpcFunc;
    }

    public class NpcAutonomyBrain
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        private const ushort OPCODE_INVOKE_PLUGIN = 62;
        private const ushort LEAVE_LOT_TREE_ID = 8373;
        private const int MAX_CANDIDATE_OBJECTS = 96;
        private const int MAX_NON_AUTO_CANDIDATES = 40;
        private const int SOCIAL_ACCEPT_DELAY_TICKS = 25;
        private const int OBJECT_COOLDOWN_TICKS = 30 * 120;
        private const int ROUTE_FAIL_COOLDOWN_TICKS = 900;
        private const int RECENT_OBJECT_HISTORY_SIZE = 5;
        private const int RECENT_ACTIVITY_HISTORY_SIZE = 5;
        private const int RECENT_LOT_ACTIVITY_HISTORY_SIZE = 8;
        private const int DOOR_DISPATCH_WINDOW_TICKS = 30;
        private const int DOOR_DISPATCH_MAX_PER_WINDOW = 2;
        private const int MAX_NPCS_PER_JOINABLE_OBJECT = 2;
        private const int STUCK_COOLDOWN_TICKS = 30 * 300;
        private const int STUCK_TIMEOUT_TICKS = 30 * 180;
        private const double STUCK_MIN_REAL_SECONDS = 45.0;
        private const long NATURAL_LEISURE_MIN_TICKS = 1200;
        private const long NATURAL_LEISURE_MAX_TICKS = 3000;
        private const long NATURAL_SKILL_MIN_TICKS = 2700;
        private const long NATURAL_SKILL_MAX_TICKS = 5400;
        private const uint GUID_PHONE_TABLE = 0x86E0BBB5;
        private const uint GUID_PHONE_WALL = 0x6B264238;

        private const int NPC_SOCIAL_INIT_MIN_COOLDOWN_TICKS = 30 * 50;
        private const int NPC_SOCIAL_INIT_MAX_COOLDOWN_TICKS = 30 * 95;
        private const int HUMAN_SOCIAL_GLOBAL_COOLDOWN_TICKS = 30 * 120;
        private const double HUMAN_SOCIAL_MIN_REAL_SECONDS = 45.0;
        private const int HUMAN_SOCIAL_WARMUP_TICKS = 600;
        private const int SOCIAL_PAIR_COOLDOWN_TICKS = 30 * 75;
        private const int SOCIAL_MAX_DISTANCE_SQ = 14 * 14;

        private static readonly float[] RecencyPenaltyMultipliers =
        [
            0.20f, // Most recent object
            0.40f,
            0.60f,
            0.75f,
            0.85f,
        ];

        // Strictly quick, varied, 2-Sim friendly interactions that reliably build relationship.
        // Excludes open-ended postures like "Nice/Talk To" and zero-impact waves/approves.
        private static readonly HashSet<string> FriendlySocialWhitelist = new(StringComparer.OrdinalIgnoreCase)
        {
            "Greet/Handshake",
            "Greet/Hi-5",
            "Greet/Secret Handshake",
            "Nice/Compliment",
            "Nice/Cheer Up",
            "Nice/Hug",
            "Play/Joke",
            "Play/Flip Coin",
            "Play/Juggle",
            "Play/Hand Puppet",
        };

        private static readonly HashSet<string> PreferredSocialInteractions = new(StringComparer.OrdinalIgnoreCase)
        {
            "Greet/Handshake",
            "Greet/Hi-5",
            "Nice/Compliment",
            "Nice/Cheer Up",
            "Nice/Hug",
            "Play/Joke",
            "Play/Juggle",
        };

        private static readonly string[] DisallowedAutonomousTerms =
        [
            "go here",
            "sell",
            "restock",
            "clean & restock",
            "throw away",
            "have maid",
            "have gardener",
            "have repairman",
            "force ",
            "break",
            "clog",
            "repair",
            "pick up",
            "put down",
            "drop",
            "salvage",
            "dispose",
            "delete",
        ];

        private static readonly string[] VisitorResidentialBlockedTerms =
        [
            "nap",
            "sleep",
            "relax",
            "take a bath",
            "take shower",
            "shower",
            "bathe",
        ];

        private static readonly string[] PassiveDecorVerbs =
        [
            "view",
            "look at",
            "admire",
            "examine",
            "mourn",
            "check out",
            "inspect",
        ];

        private static readonly HashSet<uint> HardBlockedGuids =
        [
            0xEF121974, // Mailbox
            0x1D95C9B0, // Mailbox (alt)
            0x313D2F9A, // Payphone
            0x303CD603, // Neighborhood payphone
            0x746ED02B, // Lot transition
            0x000007C4, // Goto target
            0x3929AADC, // Reserved tile
            0x865A6812, // Car portal 1
            0xD564C66B, // Car portal 2
        ];

        private static readonly Dictionary<uint, CoopStationCategory> PayoutStationGuidMap = new()
        {
            { 0x9FB223CE, CoopStationCategory.Easel },
            { 0x4DDF498C, CoopStationCategory.GnomeWorkbench },
            { 0xF77D1200, CoopStationCategory.Typewriter },
            { 0x76BA6BA8, CoopStationCategory.Chalkboard },
            { 0xF662FBB4, CoopStationCategory.ChemistrySet },
            { 0xAD0B9DD6, CoopStationCategory.CanningStation },
            { 0xB65D7564, CoopStationCategory.Telemarketing },
            { 0x2355AF84, CoopStationCategory.Pinata },
        };

        private static readonly ConcurrentDictionary<uint, string> _searchTextByGuid = new();
        private readonly ConcurrentDictionary<uint, bool> _blockedGuidCache = new();
        private readonly ConcurrentDictionary<uint, CoopStationCategory> _stationCatByGuid = new();
        private readonly Random _rng = new();
        private readonly Dictionary<(uint npcId, short objId), long> _objectCooldownUntilTick = new();
        private readonly Dictionary<uint, LinkedList<short>> _recentObjects = new();
        private readonly Dictionary<uint, LinkedList<string>> _recentActivityKeys = new();
        private readonly LinkedList<string> _recentLotActivities = new();
        private readonly Dictionary<ushort, Queue<long>> _roomDispatchTicks = new();
        private readonly Dictionary<uint, long> _socialInitCooldownUntilTick = new();
        private readonly Dictionary<(uint npcId, uint targetId), long> _socialPairCooldownUntilTick = new();
        private readonly Dictionary<(uint npcId, ushort actionUid), long> _pendingSocialSeenTick = new();
        private readonly HashSet<(uint npcId, ushort actionUid)> _respondedSocials = new();
        private readonly Dictionary<uint, (ushort uid, long startTick, long startRealTs, long naturalDurationTicks, NpcActivityDurationKind durationKind)> _activeActionTracker = new();

        private int _nonAutoFurnitureCursor;
        private bool _hasInitiatedHumanSocial;
        private long _lastHumanSocialInitTick;
        private long _lastHumanSocialInitRealTs;

        public static NpcPersonalityTrait GetTrait(VMAvatar npc)
        {
            if (npc == null) return NpcPersonalityTrait.Sociable;

            short creativity = npc.GetPersonData(VMPersonDataVariable.CreativitySkill);
            short mechanical = npc.GetPersonData(VMPersonDataVariable.MechanicalSkill);
            short body = npc.GetPersonData(VMPersonDataVariable.BodySkill);
            short logic = npc.GetPersonData(VMPersonDataVariable.LogicSkill);
            short charisma = npc.GetPersonData(VMPersonDataVariable.CharismaSkill);
            short cooking = npc.GetPersonData(VMPersonDataVariable.CookingSkill);

            short best = creativity;
            NpcPersonalityTrait bestTrait = NpcPersonalityTrait.Artistic;
            if (mechanical > best) { best = mechanical; bestTrait = NpcPersonalityTrait.Handy; }
            if (body > best) { best = body; bestTrait = NpcPersonalityTrait.Active; }
            if (logic > best) { best = logic; bestTrait = NpcPersonalityTrait.Curious; }
            if (charisma > best) { best = charisma; bestTrait = NpcPersonalityTrait.Sociable; }
            if (cooking > best) { best = cooking; bestTrait = NpcPersonalityTrait.Relaxed; }

            if (best >= 250) return bestTrait;

            return (NpcPersonalityTrait)(npc.PersistID % 6);
        }

        public static (int minTicks, int maxTicks) GetIdleDwellRangeTicks(NpcPersonalityTrait trait)
        {
            return trait switch
            {
                NpcPersonalityTrait.Relaxed => (210, 450),  // 7-15s at 1x
                NpcPersonalityTrait.Curious => (135, 300),  // 4.5-10s at 1x
                NpcPersonalityTrait.Active => (120, 270),   // 4-9s at 1x
                NpcPersonalityTrait.Artistic => (165, 360), // 5.5-12s at 1x
                NpcPersonalityTrait.Handy => (150, 330),    // 5-11s at 1x
                _ => (150, 330),                            // 5-11s at 1x (Sociable)
            };
        }

        public void ClearForNpc(uint npcId)
        {
            _activeActionTracker.Remove(npcId);
            _recentObjects.Remove(npcId);
            _recentActivityKeys.Remove(npcId);
            _socialInitCooldownUntilTick.Remove(npcId);

            foreach (var key in _objectCooldownUntilTick.Keys.Where(k => k.npcId == npcId).ToList())
                _objectCooldownUntilTick.Remove(key);

            foreach (var key in _socialPairCooldownUntilTick.Keys.Where(k => k.npcId == npcId || k.targetId == npcId).ToList())
                _socialPairCooldownUntilTick.Remove(key);

            foreach (var key in _pendingSocialSeenTick.Keys.Where(k => k.npcId == npcId).ToList())
                _pendingSocialSeenTick.Remove(key);

            _respondedSocials.RemoveWhere(k => k.npcId == npcId);
        }

        public void ClearAll()
        {
            _objectCooldownUntilTick.Clear();
            _recentObjects.Clear();
            _recentActivityKeys.Clear();
            _recentLotActivities.Clear();
            _roomDispatchTicks.Clear();
            _socialInitCooldownUntilTick.Clear();
            _socialPairCooldownUntilTick.Clear();
            _pendingSocialSeenTick.Clear();
            _respondedSocials.Clear();
            _activeActionTracker.Clear();
            _nonAutoFurnitureCursor = 0;
            _hasInitiatedHumanSocial = false;
            _lastHumanSocialInitTick = 0;
            _lastHumanSocialInitRealTs = 0;
        }

        public static bool IsAvatarIdle(VMAvatar npc)
        {
            if (npc == null || npc.Dead || npc.KillTimeout != -1 || npc.Thread == null)
                return false;

            var queue = npc.Thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var item = queue[i];
                if (item == null) continue;
                if (item.Mode == VMQueueMode.Idle || item.Priority <= (short)VMQueuePriority.Idle)
                    continue;
                return false;
            }
            return true;
        }

        internal static (long minTicks, long maxTicks) GetNaturalDurationRangeTicks(NpcActivityDurationKind kind)
        {
            return kind switch
            {
                NpcActivityDurationKind.Leisure => (NATURAL_LEISURE_MIN_TICKS, NATURAL_LEISURE_MAX_TICKS),
                NpcActivityDurationKind.Skill => (NATURAL_SKILL_MIN_TICKS, NATURAL_SKILL_MAX_TICKS),
                _ => (0, 0),
            };
        }

        internal static bool IsLeisureReadingInteraction(string normName)
        {
            return !string.IsNullOrEmpty(normName) && normName.Contains("read") && !normName.Contains("study");
        }

        internal static bool ShouldEndNaturalActivity(
            NpcActivityDurationKind kind,
            long elapsedSimTicks,
            long assignedDurationTicks,
            bool isCoopBot,
            bool isMirroringHuman,
            bool isMaintenanceOrAskFood)
        {
            if (kind == NpcActivityDurationKind.None
                || isCoopBot
                || isMirroringHuman
                || isMaintenanceOrAskFood
                || assignedDurationTicks <= 0)
            {
                return false;
            }
            return elapsedSimTicks >= assignedDurationTicks;
        }

        internal NpcActivityDurationKind ClassifyNaturalActivityDuration(
            VMAvatar npc,
            VMQueuedAction active,
            bool isMaintenanceOrAskFood,
            uint humanActiveStationGuid,
            CoopStationCategory humanActiveStationCategory)
        {
            if (npc == null || active == null || isMaintenanceOrAskFood)
                return NpcActivityDurationKind.None;
            if (active.ActionRoutine?.ID == LEAVE_LOT_TREE_ID)
                return NpcActivityDurationKind.None;
            if (active.Callee is VMAvatar || active.IconOwner is VMAvatar)
                return NpcActivityDurationKind.None;
            if (active.InteractionResult == 0)
                return NpcActivityDurationKind.None;
            if (npc.GetMotiveData(VMMotive.SleepState) != 0)
                return NpcActivityDurationKind.None;

            var callee = active.Callee;
            string norm = NormalizeInteractionName(active.Name);

            // Check leisure reading and study BEFORE food/cooking terms so "Study Cooking" is classified as Skill
            // rather than falling through to None via norm.Contains("cook").
            if (IsLeisureReadingInteraction(norm))
                return NpcActivityDurationKind.Leisure;
            if (norm.Contains("study"))
                return NpcActivityDurationKind.Skill;

            if (callee != null)
            {
                uint guid = (callee.MasterDefinition ?? callee.Object?.OBJ)?.GUID ?? 0;
                if (guid == GUID_PHONE_TABLE || guid == GUID_PHONE_WALL)
                    return NpcActivityDurationKind.None;
                if (IsBedObject(callee) || IsShowerOrBathtub(callee) || IsToiletObject(callee) || IsCookingOrFoodObject(callee))
                    return NpcActivityDurationKind.None;
            }

            if (norm.Contains("sleep") || norm.Contains("nap")
                || norm.Contains("shower") || norm.Contains("bath") || norm.Contains("bathe")
                || norm.Contains("toilet") || norm.Contains("eat") || norm.Contains("meal")
                || norm.Contains("cook") || norm.Contains("serve") || norm.Contains("snack")
                || norm.Contains("drink") || norm.Contains("repair") || norm.Contains("clean")
                || norm.Contains("mop") || norm.Contains("sweep") || norm.Contains("water")
                || norm.Contains("hire") || norm.Contains("sell") || norm.Contains("scrap")
                || norm.Contains("clear") || norm.Contains("trash") || norm.Contains("empty")
                || norm.Contains("dispose") || norm.Contains("throw away") || norm.Contains("unclog")
                || norm.Contains("make bed") || norm.Contains("wash dishes") || norm.Contains("spray"))
            {
                return NpcActivityDurationKind.None;
            }

            if (callee != null)
            {
                var stationCat = ClassifyCoopStation(callee);
                if (stationCat != CoopStationCategory.None)
                {
                    uint candGuid = (callee.MasterDefinition ?? callee.Object?.OBJ)?.GUID ?? 0;
                    bool mirroringHuman = humanActiveStationCategory != CoopStationCategory.None
                        && ((humanActiveStationGuid != 0 && candGuid == humanActiveStationGuid)
                            || stationCat == humanActiveStationCategory);
                    return mirroringHuman ? NpcActivityDurationKind.None : NpcActivityDurationKind.Skill;
                }

                var objDef = callee.MasterDefinition ?? callee.Object?.OBJ;
                if (objDef != null && objDef.RatingSkillFlags != 0)
                    return NpcActivityDurationKind.Skill;
            }

            if (norm.Contains("study") || norm.Contains("practice") || norm.Contains("work out")
                || norm.Contains("exercise") || norm.Contains("paint") || norm.Contains("write"))
            {
                return NpcActivityDurationKind.Skill;
            }

            if (IsStickyRelaxationObject(callee, norm)
                || IsLeisureOrSkillObject(callee, null, norm)
                || IsPassiveDecorInteraction(norm))
            {
                return NpcActivityDurationKind.Leisure;
            }

            return NpcActivityDurationKind.None;
        }

        public void HandleReactiveState(
            VM vm,
            VMAvatar npc,
            long simTick,
            Func<uint, bool> isNpcFunc = null,
            bool isCoopEodBot = false)
        {
            HandleReactiveState(vm, npc, simTick, isNpcFunc, isCoopEodBot, false, 0, CoopStationCategory.None);
        }

        internal void HandleReactiveState(
            VM vm,
            VMAvatar npc,
            long simTick,
            Func<uint, bool> isNpcFunc,
            bool isCoopEodBot,
            bool isMaintenanceOrAskFood,
            uint humanActiveStationGuid = 0,
            CoopStationCategory humanActiveStationCategory = CoopStationCategory.None)
        {
            if (vm == null || npc == null || npc.Dead || npc.KillTimeout != -1 || npc.Thread == null)
                return;

            uint npcId = npc.PersistID;

            // 1) Auto-accept incoming social interactions waiting on a response.
            var queue = npc.Thread.Queue;
            var activeSocialUids = new HashSet<ushort>();
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q == null || q.InteractionResult != 0) continue;

                activeSocialUids.Add(q.UID);
                var key = (npcId, q.UID);
                if (_respondedSocials.Contains(key)) continue;

                if (!_pendingSocialSeenTick.TryGetValue(key, out long firstSeen))
                {
                    _pendingSocialSeenTick[key] = simTick;
                    continue;
                }

                if (simTick - firstSeen >= SOCIAL_ACCEPT_DELAY_TICKS)
                {
                    _respondedSocials.Add(key);
                    _pendingSocialSeenTick.Remove(key);
                    vm.ForwardCommand(new VMNetInteractionResultCmd
                    {
                        ActorUID = npcId,
                        ActionUID = q.UID,
                        Accepted = true,
                    });
                    LOG.Info("NPC '{0}' (id={1}) accepted incoming social '{2}' (uid={3}).", npc.Name, npcId, q.Name, q.UID);
                }
            }

            if (_pendingSocialSeenTick.Count > 0)
            {
                foreach (var key in _pendingSocialSeenTick.Keys.Where(k => k.npcId == npcId && !activeSocialUids.Contains(k.actionUid)).ToList())
                    _pendingSocialSeenTick.Remove(key);
            }

            // 2) Auto-dismiss blocking dialogs so NPCs never stall for 60s.
            if (npc.Thread.BlockingState is VMDialogResult dlg && !dlg.Responded)
            {
                vm.ForwardCommand(new VMNetDialogResponseCmd
                {
                    ActorUID = npcId,
                    ResponseCode = 0,
                    ResponseText = "",
                });
                LOG.Info("NPC '{0}' (id={1}) auto-dismissed blocking dialog.", npc.Name, npcId);
            }

            var active = npc.Thread.ActiveAction;

            // Coop EOD bots (Code Cracker / Pizza Maker) must stay connected until the session coordinator releases them.
            if (isCoopEodBot)
            {
                _activeActionTracker.Remove(npcId);
                return;
            }

            // 3) Disconnect and cancel if an NPC accidentally opened an EOD plugin.
            if (npc.Thread.EODConnection != null)
            {
                try
                {
                    vm.EODHost?.ForceDisconnect(npc);
                }
                catch { }

                if (active != null)
                {
                    if (active.Callee != null)
                        _objectCooldownUntilTick[(npcId, active.Callee.ObjectID)] = simTick + STUCK_COOLDOWN_TICKS;

                    vm.ForwardCommand(new VMNetInteractionCancelCmd
                    {
                        ActorUID = npcId,
                        ActionUID = active.UID,
                    });
                    LOG.Info("NPC '{0}' (id={1}) disconnected from EOD and cancelled '{2}'.", npc.Name, npcId, active.Name);
                }
                return;
            }

            // Never watchdog-cancel an NPC who is peacefully sleeping (e.g. a resident in their own bed).
            if (npc.GetMotiveData(VMMotive.SleepState) != 0)
            {
                _activeActionTracker.Remove(npcId);
                return;
            }

            // 4) Stuck action watchdog (ignore TSO's native Idle action).
            if (active == null || active.Mode == VMQueueMode.Idle || active.Priority <= (short)VMQueuePriority.Idle)
            {
                _activeActionTracker.Remove(npcId);
                return;
            }

            // Never watchdog-cancel an ongoing social interaction targeting a human player
            // or while a human has a pending incoming social prompt.
            bool targetsHuman =
                (active.Callee is VMAvatar targetAva && targetAva.PersistID != 0 && (isNpcFunc == null || !isNpcFunc(targetAva.PersistID))) ||
                (active.IconOwner is VMAvatar iconAva && iconAva.PersistID != 0 && (isNpcFunc == null || !isNpcFunc(iconAva.PersistID)));
            if (targetsHuman)
                return;

            if (active.InteractionResult == 0)
                return;

            long nowRealTs = Stopwatch.GetTimestamp();
            if (!_activeActionTracker.TryGetValue(npcId, out var tracked) || tracked.uid != active.UID)
            {
                var durationKind = ClassifyNaturalActivityDuration(
                    npc, active, isMaintenanceOrAskFood, humanActiveStationGuid, humanActiveStationCategory);
                long assignedDuration = 0;
                if (durationKind != NpcActivityDurationKind.None)
                {
                    var (minTicks, maxTicks) = GetNaturalDurationRangeTicks(durationKind);
                    assignedDuration = minTicks + (long)(_rng.NextDouble() * (maxTicks - minTicks));
                }
                _activeActionTracker[npcId] = (active.UID, simTick, nowRealTs, assignedDuration, durationKind);
                return;
            }

            long elapsedTicks = simTick - tracked.startTick;

            // Natural activity rotation: gracefully finish long leisure/skill actions WITHOUT blacklisting the object.
            if (active.ActionRoutine?.ID != LEAVE_LOT_TREE_ID
                && tracked.durationKind != NpcActivityDurationKind.None
                && tracked.naturalDurationTicks > 0)
            {
                bool isMirroringHuman = false;
                if (tracked.durationKind == NpcActivityDurationKind.Skill
                    && !IsLeisureReadingInteraction(NormalizeInteractionName(active.Name))
                    && active.Callee != null
                    && humanActiveStationCategory != CoopStationCategory.None)
                {
                    var activeStationCat = ClassifyCoopStation(active.Callee);
                    uint activeGuid = (active.Callee.MasterDefinition ?? active.Callee.Object?.OBJ)?.GUID ?? 0;
                    isMirroringHuman = (humanActiveStationGuid != 0 && activeGuid == humanActiveStationGuid)
                        || (activeStationCat != CoopStationCategory.None && activeStationCat == humanActiveStationCategory);
                }

                if (ShouldEndNaturalActivity(
                    tracked.durationKind,
                    elapsedTicks,
                    tracked.naturalDurationTicks,
                    isCoopEodBot,
                    isMirroringHuman,
                    isMaintenanceOrAskFood))
                {
                    vm.ForwardCommand(new VMNetInteractionCancelCmd
                    {
                        ActorUID = npcId,
                        ActionUID = active.UID,
                    });
                    LOG.Info("NPC '{0}' (id={1}) naturally finished {2} action '{3}' (uid={4}, elapsed={5}).",
                        npc.Name, npcId, tracked.durationKind, active.Name, active.UID, elapsedTicks);
                    _activeActionTracker.Remove(npcId);
                    return;
                }
            }

            double elapsedRealSec = (nowRealTs - tracked.startRealTs) / (double)Stopwatch.Frequency;
            if (active.ActionRoutine?.ID != LEAVE_LOT_TREE_ID
                && elapsedTicks >= STUCK_TIMEOUT_TICKS
                && elapsedRealSec >= STUCK_MIN_REAL_SECONDS)
            {
                if (active.Callee != null)
                    _objectCooldownUntilTick[(npcId, active.Callee.ObjectID)] = simTick + STUCK_COOLDOWN_TICKS;

                vm.ForwardCommand(new VMNetInteractionCancelCmd
                {
                    ActorUID = npcId,
                    ActionUID = active.UID,
                });
                LOG.Info("NPC '{0}' (id={1}) cancelled stuck action '{2}' (uid={3}).", npc.Name, npcId, active.Name, active.UID);
                _activeActionTracker.Remove(npcId);
            }
        }

        public VMNetCommandBodyAbstract DecideNextAction(
            VM vm,
            VMAvatar npc,
            NpcDecisionContext ctx,
            out string decisionSummary)
        {
            decisionSummary = null;
            if (ctx == null || !IsAvatarIdle(npc))
                return null;

            NpcPersonalityTrait trait = GetTrait(npc);
            int scannedLeaders = 0;
            int eodSkipped = 0;
            int validCount = 0;
            string evalError = null;
            bool triedSocialFirst = false;

            ulong savedSeed = vm.Context.RandomSeed;
            var savedTemp = npc.Thread.TempRegisters;
            var savedTempXL = npc.Thread.TempXL;
            short savedHide = npc.ObjectData[(int)VMStackObjectVariable.HideInteraction];

            try
            {
                // Activity mirroring: join free stations matching the human player's active skill/money station.
                if (ctx.EnableCoopBots
                    && !ctx.IsPlayerFreeWill
                    && !ctx.SuppressCoopMirroring
                    && ctx.HumanActiveStationCategory != CoopStationCategory.None
                    && !HasUrgentNeed(npc))
                {
                    var mirrorCmd = TryChooseActivityMirroringInteraction(vm, npc, ctx, out string mirrorLabel);
                    if (mirrorCmd != null)
                    {
                        decisionSummary = $"Mirror '{mirrorLabel}' (objId={mirrorCmd.CalleeID}, interaction={mirrorCmd.Interaction}; cat={ctx.HumanActiveStationCategory}, trait={trait})";
                        return mirrorCmd;
                    }
                }

                // Chance to initiate friendly social interaction first when allowed.
                if (ctx.AllowSocialInit && ShouldAttemptSocialFirst(npc, ctx, trait))
                {
                    triedSocialFirst = true;
                    var socialCmd = TryChooseSocialInteraction(vm, npc, ctx, trait, out string socialSummary);
                    if (socialCmd != null)
                    {
                        decisionSummary = socialSummary;
                        return socialCmd;
                    }
                }

                var interactionCmd = ChooseBestObjectInteraction(
                    vm, npc, ctx, trait,
                    out scannedLeaders, out eodSkipped, out validCount, out string chosenLabel);
                if (interactionCmd != null)
                {
                    decisionSummary = $"Interact '{chosenLabel}' (objId={interactionCmd.CalleeID}, interaction={interactionCmd.Interaction}; trait={trait}, scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount})";
                    return interactionCmd;
                }

                // Fallback social attempt if no suitable object was found.
                if (ctx.AllowSocialInit && !triedSocialFirst)
                {
                    var socialCmd = TryChooseSocialInteraction(vm, npc, ctx, trait, out string socialSummary);
                    if (socialCmd != null)
                    {
                        decisionSummary = socialSummary;
                        return socialCmd;
                    }
                }
            }
            catch (Exception ex)
            {
                evalError = ex.Message;
            }
            finally
            {
                vm.Context.RandomSeed = savedSeed;
                npc.Thread.TempRegisters = savedTemp;
                npc.Thread.TempXL = savedTempXL;
                npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            var gotoCmd = ChooseWanderGoto(vm, npc, ctx);
            string errSuffix = evalError != null ? $", evalErr='{evalError}'" : "";
            if (gotoCmd != null)
            {
                decisionSummary = $"Goto tile ({gotoCmd.x >> 4},{gotoCmd.y >> 4},L{gotoCmd.level}) (trait={trait}, scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount}{errSuffix})";
                return gotoCmd;
            }

            decisionSummary = $"No action found (trait={trait}, scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount}{errSuffix})";
            return null;
        }

        public VMNetCommandBodyAbstract DecidePlayerFreeWillAction(
            VM vm,
            VMAvatar human,
            NpcDecisionContext ctx,
            out string decisionSummary)
        {
            decisionSummary = null;
            if (vm == null || human == null || ctx == null || !IsAvatarIdle(human))
                return null;
            if (human.Thread.EODConnection != null || human.Thread.BlockingState != null)
                return null;
            if (HasPendingIncomingSocial(human) || human.GetMotiveData(VMMotive.SleepState) != 0)
                return null;

            NpcPersonalityTrait trait = GetTrait(human);
            ulong savedSeed = vm.Context.RandomSeed;
            var savedTemp = human.Thread.TempRegisters;
            var savedTempXL = human.Thread.TempXL;
            short savedHide = human.ObjectData[(int)VMStackObjectVariable.HideInteraction];

            try
            {
                var cmd = ChooseBestObjectInteraction(
                    vm, human, ctx, trait,
                    out int scannedLeaders, out int eodSkipped, out int validCount, out string chosenLabel);
                if (cmd != null)
                {
                    decisionSummary = $"Interact '{chosenLabel}' (objId={cmd.CalleeID}, interaction={cmd.Interaction}; scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount})";
                    return cmd;
                }
            }
            catch (Exception ex)
            {
                LOG.Warn(ex, "Player FreeWill evaluation failed for '{0}' (id={1}).", human.Name, human.PersistID);
            }
            finally
            {
                vm.Context.RandomSeed = savedSeed;
                human.Thread.TempRegisters = savedTemp;
                human.Thread.TempXL = savedTempXL;
                human.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            return null;
        }

        private bool ShouldAttemptSocialFirst(VMAvatar npc, NpcDecisionContext ctx, NpcPersonalityTrait trait)
        {
            if (HasUrgentNeed(npc)) return false;
            if (_socialInitCooldownUntilTick.TryGetValue(npc.PersistID, out long cdUntil) && ctx.SimTick < cdUntil)
                return false;

            short social = npc.GetMotiveData(VMMotive.Social);
            float chance = ctx.IsResidentialLot
                ? (social < 65 ? 0.28f : 0.16f)
                : (social < 65 ? 0.36f : 0.22f);

            chance *= trait switch
            {
                NpcPersonalityTrait.Sociable => 1.45f,
                NpcPersonalityTrait.Active => 1.10f,
                NpcPersonalityTrait.Relaxed => 1.00f,
                NpcPersonalityTrait.Artistic => 0.95f,
                NpcPersonalityTrait.Handy => 0.85f,
                NpcPersonalityTrait.Curious => 0.90f,
                _ => 1.0f,
            };

            float maxChance = ctx.IsResidentialLot ? 0.48f : 0.55f;
            chance = Math.Min(chance, maxChance);
            return _rng.NextDouble() < chance;
        }

        internal static bool HasUrgentNeed(VMAvatar npc)
        {
            return npc.GetMotiveData(VMMotive.Energy) < -20
                || npc.GetMotiveData(VMMotive.Bladder) < -25
                || npc.GetMotiveData(VMMotive.Hunger) < -25
                || npc.GetMotiveData(VMMotive.Hygiene) < -25;
        }

        public static bool HasPendingIncomingSocial(VMAvatar target)
        {
            var queue = target?.Thread?.Queue;
            if (queue == null) return false;
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q != null && q.InteractionResult == 0)
                    return true;
            }
            return false;
        }

        private VMNetInteractionCmd TryChooseSocialInteraction(
            VM vm,
            VMAvatar npc,
            NpcDecisionContext ctx,
            NpcPersonalityTrait trait,
            out string socialSummary)
        {
            socialSummary = null;
            if (!ctx.AllowSocialInit || HasUrgentNeed(npc))
                return null;

            long simTick = ctx.SimTick;
            if (_socialInitCooldownUntilTick.TryGetValue(npc.PersistID, out long cdUntil))
            {
                if (simTick < cdUntil) return null;
                _socialInitCooldownUntilTick.Remove(npc.PersistID);
            }

            long nowRealTs = Stopwatch.GetTimestamp();
            bool humanRealCooldownReady = !_hasInitiatedHumanSocial
                || ((nowRealTs - _lastHumanSocialInitRealTs) / (double)Stopwatch.Frequency) >= HUMAN_SOCIAL_MIN_REAL_SECONDS;

            bool humanGlobalCooldownReady =
                simTick >= HUMAN_SOCIAL_WARMUP_TICKS &&
                (!_hasInitiatedHumanSocial || (simTick - _lastHumanSocialInitTick) >= HUMAN_SOCIAL_GLOBAL_COOLDOWN_TICKS) &&
                humanRealCooldownReady;

            var npcPos = npc.Position;
            var npcCandidates = new List<(VMAvatar ava, float distSq)>();
            (VMAvatar ava, float distSq)? humanCandidate = null;

            foreach (var ent in vm.Context.ObjectQueries.Avatars)
            {
                if (ent is not VMAvatar target) continue;
                if (target == npc || target.PersistID == 0 || target.Dead || target.KillTimeout != -1)
                    continue;
                if (target.Position == LotTilePos.OUT_OF_WORLD || target.Position.Level != npcPos.Level)
                    continue;

                int dx = target.Position.TileX - npcPos.TileX;
                int dy = target.Position.TileY - npcPos.TileY;
                float distSq = dx * dx + dy * dy;
                if (distSq > SOCIAL_MAX_DISTANCE_SQ)
                    continue;

                if (target.GetMotiveData(VMMotive.SleepState) != 0)
                    continue;
                if (target.Thread == null || target.Thread.EODConnection != null || target.Thread.BlockingState != null)
                    continue;
                if (HasPendingIncomingSocial(target))
                    continue;
                if (target.GetPersonData(VMPersonDataVariable.SocialTargetID) != 0)
                    continue;

                if (_socialPairCooldownUntilTick.TryGetValue((npc.PersistID, target.PersistID), out long pairCd))
                {
                    if (simTick < pairCd) continue;
                    _socialPairCooldownUntilTick.Remove((npc.PersistID, target.PersistID));
                }

                bool isTargetNpc = ctx.IsNpcFunc != null && ctx.IsNpcFunc(target.PersistID);
                if (!isTargetNpc)
                {
                    if (!ctx.HumanEligibleForSocial || !humanGlobalCooldownReady)
                        continue;
                    humanCandidate = (target, distSq);
                }
                else
                {
                    if (ctx.LeavingNpcIds != null && ctx.LeavingNpcIds.Contains(target.PersistID))
                        continue;
                    if (!IsAvatarIdle(target))
                        continue;
                    npcCandidates.Add((target, distSq));
                }
            }

            if (npcCandidates.Count == 0 && !humanCandidate.HasValue)
                return null;

            var orderedTargets = new List<(VMAvatar ava, bool isHuman)>();
            var sortedNpcs = npcCandidates.OrderBy(c => c.distSq).ToList();

            if (humanCandidate.HasValue && sortedNpcs.Count > 0)
            {
                // On community lots, favor NPC-to-NPC chatter slightly so the venue feels lively.
                bool pickHumanFirst = ctx.IsResidentialLot
                    ? _rng.NextDouble() < 0.55
                    : _rng.NextDouble() < 0.30;

                if (pickHumanFirst)
                {
                    orderedTargets.Add((humanCandidate.Value.ava, true));
                    foreach (var c in sortedNpcs) orderedTargets.Add((c.ava, false));
                }
                else
                {
                    foreach (var c in sortedNpcs) orderedTargets.Add((c.ava, false));
                    orderedTargets.Add((humanCandidate.Value.ava, true));
                }
            }
            else if (sortedNpcs.Count > 0)
            {
                foreach (var c in sortedNpcs) orderedTargets.Add((c.ava, false));
            }
            else
            {
                orderedTargets.Add((humanCandidate.Value.ava, true));
            }

            foreach (var (target, isHuman) in orderedTargets)
            {
                npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                List<VMPieMenuInteraction> menu;
                try
                {
                    menu = target.GetPieMenu(vm, npc, false, false);
                }
                catch
                {
                    continue;
                }

                if (menu == null || menu.Count == 0)
                    continue;

                var friendly = new List<(VMPieMenuInteraction item, string normalized, float weight)>();
                for (int i = 0; i < menu.Count; i++)
                {
                    var item = menu[i];
                    if (item?.Entry == null) continue;
                    if ((item.Entry.Flags & TTABFlags.Debug) != 0) continue;
                    if (!TryNormalizeFriendlySocial(item.Name, out string normalized))
                        continue;

                    float weight = PreferredSocialInteractions.Contains(normalized) ? 2.2f : 1.0f;
                    friendly.Add((item, normalized, weight));
                }

                if (friendly.Count == 0)
                    continue;

                float totalWeight = friendly.Sum(x => x.weight);
                double roll = _rng.NextDouble() * totalWeight;
                float accum = 0f;
                var picked = friendly[0];
                for (int i = 0; i < friendly.Count; i++)
                {
                    accum += friendly[i].weight;
                    if (roll <= accum)
                    {
                        picked = friendly[i];
                        break;
                    }
                }

                int nextCd = _rng.Next(NPC_SOCIAL_INIT_MIN_COOLDOWN_TICKS, NPC_SOCIAL_INIT_MAX_COOLDOWN_TICKS + 1);
                _socialInitCooldownUntilTick[npc.PersistID] = simTick + nextCd;
                _socialPairCooldownUntilTick[(npc.PersistID, target.PersistID)] = simTick + SOCIAL_PAIR_COOLDOWN_TICKS;
                if (isHuman)
                {
                    _hasInitiatedHumanSocial = true;
                    _lastHumanSocialInitTick = simTick;
                    _lastHumanSocialInitRealTs = Stopwatch.GetTimestamp();
                }

                socialSummary = $"Social '{picked.normalized}' -> '{target.Name}' (human={isHuman}, trait={trait})";
                return new VMNetInteractionCmd
                {
                    ActorUID = npc.PersistID,
                    CalleeID = target.ObjectID,
                    Interaction = picked.item.ID,
                    Param0 = picked.item.Param0,
                    Global = picked.item.Global,
                };
            }

            return null;
        }

        private static bool TryNormalizeFriendlySocial(string rawName, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(rawName))
                return false;

            var parts = rawName.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int semi = part.IndexOf(';');
                if (semi >= 0)
                    part = part.Substring(0, semi);
                parts[i] = part.Trim();
            }

            string candidate = string.Join("/", parts);
            if (!FriendlySocialWhitelist.Contains(candidate))
                return false;

            normalized = candidate;
            return true;
        }

        private VMNetInteractionCmd ChooseBestObjectInteraction(
            VM vm,
            VMAvatar npc,
            NpcDecisionContext ctx,
            NpcPersonalityTrait trait,
            out int scannedLeaders,
            out int eodSkipped,
            out int validCount,
            out string chosenLabel)
        {
            long simTick = ctx.SimTick;
            bool isResidentialLot = ctx.IsResidentialLot;
            bool isLotResident = ctx.IsLotResident;
            int currentHour = ctx.CurrentHour;
            bool isPlayerFreeWill = ctx.IsPlayerFreeWill;
            bool isVisitorOnResidential = !isPlayerFreeWill && !isLotResident && isResidentialLot;
            bool hasOtherSims = isLotResident && HasOtherActiveSimsOnLot(vm, npc);
            var humanTargetObjIds = ctx.ProtectedHumanLeaderObjIds;
            var npcUsageCounts = ctx.NpcObjectUsageCounts;

            scannedLeaders = 0;
            eodSkipped = 0;
            validCount = 0;
            chosenLabel = null;

            var interactionCurve = FSO.Content.Content.Get().WorldObjectGlobals?.InteractionScore;
            if (interactionCurve == null || interactionCurve.Length < 9)
                return null;

            var pos1 = npc.Position;
            var attenTable = TTAB.VisitorAttenuationValues;
            float invWeights = 1f / 9f;
            float minScore = (npc.GetPersonData(VMPersonDataVariable.Posture) > 0) ? 1e-6f : 1e-7f;

            var happyParts = new float[9];
            float baseHappy = 0f;
            for (int i = 0; i < 9; i++)
            {
                float part = interactionCurve[i].GetPoint(npc.GetMotiveData(VMFindBestAction.WeightMotives[i])) * invWeights;
                happyParts[i] = part;
                baseHappy += part;
            }

            var processed = new HashSet<short>();
            var pass1Seen = new HashSet<short>();
            var activeActions = new List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)>();
            var passiveActions = new List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)>();
            bool isUrgentVitalActor = HasUrgentNeed(npc);
            bool anyPass1HelpsWorstNeed = false;
            short pBladder = npc.GetMotiveData(VMMotive.Bladder);
            short pHunger = npc.GetMotiveData(VMMotive.Hunger);
            short pEnergy = npc.GetMotiveData(VMMotive.Energy);
            short pHygiene = npc.GetMotiveData(VMMotive.Hygiene);
            VMMotive? worstUrgentMotive = null;
            if (isPlayerFreeWill || isLotResident)
            {
                int worstVal = -20;
                if (pBladder < worstVal) { worstVal = pBladder; worstUrgentMotive = VMMotive.Bladder; }
                if (pHunger < worstVal) { worstVal = pHunger; worstUrgentMotive = VMMotive.Hunger; }
                if (pEnergy < worstVal) { worstVal = pEnergy; worstUrgentMotive = VMMotive.Energy; }
                if (pHygiene < worstVal) { worstVal = pHygiene; worstUrgentMotive = VMMotive.Hygiene; }
            }

            var withAutonomy = vm.Context.ObjectQueries.WithAutonomy;
            if (withAutonomy != null && withAutonomy.Count > 0)
            {
                var ents = new List<VMEntity>(withAutonomy);
                int startIndex = ents.Count > MAX_CANDIDATE_OBJECTS ? _rng.Next(ents.Count) : 0;
                int inspectedLeaders = 0;

                for (int idx = 0; idx < ents.Count && inspectedLeaders < MAX_CANDIDATE_OBJECTS; idx++)
                {
                    var iobj = ents[(startIndex + idx) % ents.Count];
                    if (iobj == null || iobj.Dead || iobj.Position == LotTilePos.OUT_OF_WORLD)
                        continue;

                    var obj = iobj.MultitileGroup?.GetInteractionGroupLeader(iobj) ?? iobj;
                    if (obj == null || obj.Dead || obj is VMAvatar)
                        continue;

                    if (!pass1Seen.Add(obj.ObjectID))
                        continue;

                    if (obj is VMGameObject go && go.Disabled > 0)
                        continue;

                    if (!isPlayerFreeWill && humanTargetObjIds != null && humanTargetObjIds.Contains(obj.ObjectID))
                        continue;

                    if (_objectCooldownUntilTick.TryGetValue((npc.PersistID, obj.ObjectID), out long cdUntil))
                    {
                        if (simTick < cdUntil) continue;
                        _objectCooldownUntilTick.Remove((npc.PersistID, obj.ObjectID));
                    }

                    if (IsBlockedOrEodObject(obj))
                    {
                        eodSkipped++;
                        continue;
                    }

                    if (obj.TreeTable == null || obj.TreeTable.AutoInteractions == null || obj.TreeTable.AutoInteractions.Length == 0)
                        continue;

                    bool isBed = IsBedObject(obj);
                    if (isBed)
                    {
                        if (isVisitorOnResidential)
                            continue;
                        if (isLotResident)
                        {
                            bool isNight = isResidentialLot && (currentHour >= 22 || currentHour < 7);
                            short energy = npc.GetMotiveData(VMMotive.Energy);
                            if (isNight ? energy >= 65 : energy >= 25)
                                continue;
                        }
                        else if (isPlayerFreeWill && npc.GetMotiveData(VMMotive.Energy) >= 35)
                        {
                            continue;
                        }
                    }

                    int npcUsageCount = (npcUsageCounts != null && npcUsageCounts.TryGetValue(obj.ObjectID, out int cnt)) ? cnt : 0;
                    bool isShowerOrTub = IsShowerOrBathtub(obj);
                    bool isToilet = IsToiletObject(obj);
                    bool isFridge = IsFridgeObject(obj);
                    bool isDisputed = isToilet || isShowerOrTub || isFridge;

                    if (isDisputed && npcUsageCount >= 1)
                        continue;

                    if (ShouldYieldSoleResourceToHuman(
                        isPlayerFreeWill, isToilet, isFridge,
                        ctx.FreeToiletCount, ctx.FreeFridgeCount,
                        pBladder, pHunger, ctx.HasHumanOnLot))
                    {
                        continue;
                    }

                    if (isShowerOrTub)
                    {
                        if (isVisitorOnResidential)
                            continue;
                        if (isLotResident)
                        {
                            if (npc.GetMotiveData(VMMotive.Hygiene) >= 45 || npcUsageCount > 0)
                                continue;
                        }
                        else if (!isPlayerFreeWill)
                        {
                            if (npc.GetMotiveData(VMMotive.Hygiene) >= 10 || npcUsageCount > 0)
                                continue;
                        }
                        else
                        {
                            if (npc.GetMotiveData(VMMotive.Hygiene) >= 50 || npcUsageCount > 0)
                                continue;
                        }
                    }

                    var pos2 = obj.Position;
                    float distance = (float)Math.Sqrt(
                        Math.Pow(pos1.x - pos2.x, 2) +
                        Math.Pow(pos1.y - pos2.y, 2) +
                        Math.Pow((pos1.Level - pos2.Level) * 320, 2.0)) / 16.0f;
                    bool inUse = obj.GetFlag(VMEntityFlags.Occupied);
                    if (isDisputed && inUse)
                        continue;

                    float recencyMul = GetRecencyPenaltyMultiplier(npc.PersistID, obj.ObjectID);
                    float crowdMul = isPlayerFreeWill ? 1.0f : ComputeProximityCrowdMultiplier(CountNearbyNpcs(ctx, pos2), isUrgentVitalActor);
                    ushort objRoom = vm.Context.GetObjectRoom(obj);
                    float doorMul = (!isPlayerFreeWill && !isUrgentVitalActor && IsRoomDispatchThrottled(objRoom, simTick)) ? 0.15f : 1.0f;
                    bool objectHadUsableCandidate = false;
                    int actionsBeforeObj = activeActions.Count;

                    foreach (var entry in obj.TreeTable.AutoInteractions)
                    {
                        if (entry == null) continue;
                        uint id = entry.TTAIndex;
                        bool joinable = !isDisputed && obj.TreeTable.Interactions.Any(x => x.JoiningIndex == id);
                        if (inUse && !joinable) continue;
                        if (!joinable && npcUsageCount >= 1) continue;
                        if (joinable && npcUsageCount >= MAX_NPCS_PER_JOINABLE_OBJECT) continue;

                        var advertisements = entry.ActiveMotiveEntries;
                        if (advertisements == null || advertisements.Length == 0) continue;

                        // On residential lots, avoid claiming beds/energy objects for visitors.
                        if (isVisitorOnResidential && AdvertisesPositiveMotive(entry, VMMotive.Energy))
                            continue;

                        var action = obj.GetAction((int)id, npc, vm.Context, false);
                        if (action == null) continue;

                        npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                        List<VMPieMenuInteraction> actionStrings;
                        try
                        {
                            actionStrings = npc.Thread.CheckAction(action, true);
                        }
                        catch
                        {
                            continue;
                        }

                        if (actionStrings == null)
                            continue;

                        var ttas = obj.TreeTableStrings;
                        var pie = new List<VMPieMenuInteraction>();
                        if (actionStrings.Count > 0)
                        {
                            foreach (var actionS in actionStrings)
                            {
                                if (actionS.Name == null) actionS.Name = ttas?.GetString((int)id) ?? "***MISSING***";
                                actionS.ID = (byte)id;
                                actionS.Entry = entry;
                                actionS.Global = false;
                                pie.Add(actionS);
                            }
                        }
                        else if (ttas != null)
                        {
                            pie.Add(new VMPieMenuInteraction
                            {
                                Name = ttas.GetString((int)id),
                                ID = (byte)id,
                                Entry = entry,
                                Global = false,
                            });
                        }

                        var first = pie.FirstOrDefault();
                        if (first == null) continue;

                        string firstNorm = NormalizeInteractionName(first.Name);
                        if (IsDisallowedAutonomousInteraction(firstNorm, npc, isPlayerFreeWill, isResidentialLot, isLotResident))
                            continue;

                        bool isPassive = IsPassiveDecorInteraction(firstNorm);
                        if (!isPassive)
                            objectHadUsableCandidate = true;

                        float score = baseHappy;
                        for (int i = 0; i < advertisements.Length; i++)
                        {
                            var motiveI = advertisements[i].MotiveIndex;
                            var motiveScore = entry.MotiveEntries[motiveI];
                            short origMin = motiveScore.EffectRangeMinimum;
                            short origMax = motiveScore.EffectRangeDelta;
                            short personality = (short)motiveScore.PersonalityModifier;

                            if (first.MotiveAdChanges != null)
                            {
                                first.MotiveAdChanges.TryGetValue((0 << 16) | motiveI, out origMin);
                                first.MotiveAdChanges.TryGetValue((1 << 16) | motiveI, out origMax);
                                first.MotiveAdChanges.TryGetValue((2 << 16) | motiveI, out personality);
                            }

                            short myMotive = npc.GetMotiveData((VMMotive)motiveI);
                            int weightInd = VMFindBestAction.MotiveToWeight[motiveI];
                            if (weightInd == -1) continue;

                            score -= happyParts[weightInd];

                            float personalityMul = 1f;
                            if (personality > 0 && personality < VMFindBestAction.VaryByTypes.Length)
                            {
                                personalityMul = npc.GetPersonData(VMFindBestAction.VaryByTypes[personality]) / 1000f;
                                if (personality < 13)
                                {
                                    if ((personality & 1) == 0)
                                        personalityMul = 1f - personalityMul;
                                }
                                else
                                {
                                    personalityMul *= 2f;
                                }
                            }

                            // In TSO TTABs, EffectRangeMinimum is the lower bound of the advertised delta [min, min+delta],
                            // NOT a motive threshold ceiling.
                            float effect = (origMax == 0 && origMin > 0)
                                ? (origMin * personalityMul)
                                : (origMin + (origMax * personalityMul));

                            score += interactionCurve[weightInd].GetPoint(myMotive + effect / 1000f) * invWeights;
                        }

                        score -= baseHappy;
                        float atten = (entry.AttenuationCode == 0 || entry.AttenuationCode >= attenTable.Length)
                            ? entry.AttenuationValue
                            : attenTable[entry.AttenuationCode];
                        score /= (1f + atten * distance);

                        if (isPlayerFreeWill)
                            score *= GetPlayerNeedBoostMultiplier(npc, obj, entry, isBed, isShowerOrTub);
                        else if (isLotResident)
                            score *= GetResidentNeedBoostMultiplier(npc, isBed, isShowerOrTub, isResidentialLot, currentHour);

                        // Recent-object penalty, proximity crowd and door throttling.
                        score *= recencyMul * crowdMul * doorMul;

                        // Light penalty when another NPC is already targeting a joinable object.
                        if (joinable && npcUsageCount == 1)
                            score *= 0.70f;

                        if (isPassive)
                            score *= 0.08f;

                        uint humanStationGuid = ctx.HumanActiveStationGuid;
                        var humanStationCat = ctx.HumanActiveStationCategory;
                        uint candGuid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
                        var candCat = (humanStationCat != CoopStationCategory.None) ? ClassifyCoopStation(obj) : CoopStationCategory.None;
                        bool allowMirror = ctx.EnableCoopBots && !ctx.IsPlayerFreeWill && !ctx.SuppressCoopMirroring && !isUrgentVitalActor;

                        if (score > minScore)
                        {
                            foreach (var item in pie)
                            {
                                string itemNorm = NormalizeInteractionName(item.Name);
                                if (IsDisallowedAutonomousInteraction(itemNorm, npc, isPlayerFreeWill, isResidentialLot, isLotResident))
                                    continue;

                                if (worstUrgentMotive.HasValue && DoesTargetHelpMotive(obj, entry, itemNorm, worstUrgentMotive.Value, isBed, isShowerOrTub))
                                    anyPass1HelpsWorstNeed = true;

                                bool itemPassive = IsPassiveDecorInteraction(itemNorm);
                                string actKey = ClassifyActivityKey(obj, itemNorm);
                                float traitMul = isPlayerFreeWill ? 1.0f : GetTraitScoreMultiplier(trait, obj, entry, itemNorm);
                                float groupMealMul = GetResidentGroupMealMultiplier(obj, item.Name, isLotResident, hasOtherSims);
                                float mirrorMul = GetActivityMirroringMultiplier(
                                    allowMirror,
                                    isPlayerFreeWill,
                                    false,
                                    humanStationGuid,
                                    humanStationCat,
                                    candGuid,
                                    candCat,
                                    itemNorm);
                                bool isMirrorMatch = mirrorMul > 1.01f;
                                float diversityMul = (isPlayerFreeWill || isUrgentVitalActor || isMirrorMatch)
                                    ? 1.0f
                                    : (GetRecentActivityKeyMultiplier(npc.PersistID, actKey)
                                        * ComputeGroupActivityDiversityMultiplier(
                                            actKey,
                                            CountRecentLotActivity(actKey),
                                            GetActiveConcurrentActivityCount(ctx, actKey)));

                                item.Score = (itemPassive && !isPassive ? score * 0.08f : score)
                                    * traitMul * groupMealMul * mirrorMul * diversityMul;
                                item.Callee = obj;
                                if (itemPassive)
                                    passiveActions.Add((item, isShowerOrTub, actKey));
                                else
                                    activeActions.Add((item, isShowerOrTub, actKey));
                            }
                        }
                    }

                    if (activeActions.Count > actionsBeforeObj)
                        processed.Add(obj.ObjectID);

                    if (objectHadUsableCandidate)
                    {
                        inspectedLeaders++;
                        scannedLeaders++;
                    }
                }
            }

            // Pass 2: interactive furniture without TTAB AutoInteractions (e.g. TSO sofas, chairs, stereos),
            // OR when a resident/player has a low vital need that Pass 1's random sample missed.
            bool needsVitalFallback = worstUrgentMotive.HasValue && !anyPass1HelpsWorstNeed;
            if (activeActions.Count < 4 || needsVitalFallback)
            {
                EvaluateNonAutonomyFurniture(
                    vm, npc, ctx, trait, processed, activeActions,
                    needsVitalFallback,
                    ref scannedLeaders, ref eodSkipped);
            }

            validCount = activeActions.Count + passiveActions.Count;
            List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)> pool;
            if (activeActions.Count > 0)
            {
                pool = activeActions;
            }
            else if (!isPlayerFreeWill && passiveActions.Count > 0 && _rng.NextDouble() < 0.25)
            {
                pool = passiveActions;
            }
            else
            {
                return null;
            }

            var sorted = pool.OrderByDescending(x => x.interaction.Score).ToList();
            var top = TakeTopActions(sorted, 4);
            var pickedEntry = top.FirstOrDefault();
            if (pickedEntry.interaction == null)
                return null;

            var selection = pickedEntry.interaction;
            if (selection.Entry != null && !selection.Entry.AutoFirst && top.Count > 1)
            {
                float totalScore = top.Sum(x => x.interaction.Score);
                double roll = _rng.NextDouble() * totalScore;
                float accum = 0f;
                for (int i = 0; i < top.Count; i++)
                {
                    accum += top[i].interaction.Score;
                    if (roll <= accum)
                    {
                        pickedEntry = top[i];
                        selection = pickedEntry.interaction;
                        break;
                    }
                }
            }

            long cooldown = pickedEntry.isShowerOrTub ? OBJECT_COOLDOWN_TICKS * 2L : OBJECT_COOLDOWN_TICKS;
            _objectCooldownUntilTick[(npc.PersistID, selection.Callee.ObjectID)] = simTick + cooldown;
            RecordRecentObject(npc.PersistID, selection.Callee.ObjectID);
            RecordRecentActivity(npc.PersistID, pickedEntry.activityKey);
            if (!isPlayerFreeWill)
                RecordRoomDispatch(vm.Context.GetObjectRoom(selection.Callee), simTick);
            chosenLabel = $"{selection.Callee.ToString()} / {selection.Name ?? "?"} (score={selection.Score:0.000})";

            return new VMNetInteractionCmd
            {
                ActorUID = npc.PersistID,
                CalleeID = selection.Callee.ObjectID,
                Interaction = selection.ID,
                Param0 = selection.Param0,
                Global = selection.Global,
            };
        }

        private void EvaluateNonAutonomyFurniture(
            VM vm,
            VMAvatar avatar,
            NpcDecisionContext ctx,
            NpcPersonalityTrait trait,
            HashSet<short> processed,
            List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)> activeActions,
            bool needsVitalFallback,
            ref int scannedLeaders,
            ref int eodSkipped)
        {
            var entities = vm.Entities;
            if (entities == null || entities.Count == 0)
                return;

            bool isResidentialLot = ctx.IsResidentialLot;
            bool isLotResident = ctx.IsLotResident;
            int currentHour = ctx.CurrentHour;
            bool isPlayerFreeWill = ctx.IsPlayerFreeWill;
            bool isVisitorOnResidential = !isPlayerFreeWill && !isLotResident && isResidentialLot;
            bool hasOtherSims = isLotResident && HasOtherActiveSimsOnLot(vm, avatar);
            bool isUrgentVitalActor = HasUrgentNeed(avatar);
            short pBladder = avatar.GetMotiveData(VMMotive.Bladder);
            short pHunger = avatar.GetMotiveData(VMMotive.Hunger);
            var humanTargetObjIds = ctx.ProtectedHumanLeaderObjIds;
            var npcUsageCounts = ctx.NpcObjectUsageCounts;
            var pos1 = avatar.Position;
            int inspected = 0;
            int startIndex = _nonAutoFurnitureCursor % entities.Count;
            int endOffset = 0;
            bool scanExtraVitals = needsVitalFallback && isPlayerFreeWill;

            for (int idx = 0; idx < entities.Count; idx++)
            {
                if (inspected >= MAX_NON_AUTO_CANDIDATES && !scanExtraVitals)
                    break;

                endOffset = idx + 1;
                var iobj = entities[(startIndex + idx) % entities.Count];
                if (iobj is not VMGameObject || iobj.Dead || iobj.Position == LotTilePos.OUT_OF_WORLD)
                    continue;

                var obj = iobj.MultitileGroup?.GetInteractionGroupLeader(iobj) ?? iobj;
                if (obj == null || obj.Dead || obj is VMAvatar)
                    continue;

                if (!processed.Add(obj.ObjectID))
                    continue;

                if (obj is VMGameObject go && go.Disabled > 0)
                    continue;

                if (!isPlayerFreeWill && humanTargetObjIds != null && humanTargetObjIds.Contains(obj.ObjectID))
                    continue;

                if (_objectCooldownUntilTick.TryGetValue((avatar.PersistID, obj.ObjectID), out long cdUntil))
                {
                    if (ctx.SimTick < cdUntil) continue;
                    _objectCooldownUntilTick.Remove((avatar.PersistID, obj.ObjectID));
                }

                bool isBed = IsBedObject(obj);
                bool isShowerOrTub = IsShowerOrBathtub(obj);
                bool isToilet = IsToiletObject(obj);
                bool isFridge = IsFridgeObject(obj);
                bool isVitalObj = isBed || isShowerOrTub || isToilet || isFridge;

                if (inspected >= MAX_NON_AUTO_CANDIDATES && !isVitalObj)
                    continue;

                if (IsBlockedOrEodObject(obj))
                {
                    eodSkipped++;
                    continue;
                }

                if (!IsInteractiveFurnitureCandidate(obj))
                    continue;

                if (isBed)
                {
                    if (isVisitorOnResidential)
                        continue;
                    if (isLotResident)
                    {
                        bool isNight = isResidentialLot && (currentHour >= 22 || currentHour < 7);
                        short energy = avatar.GetMotiveData(VMMotive.Energy);
                        if (isNight ? energy >= 65 : energy >= 25)
                            continue;
                    }
                    else if (isPlayerFreeWill && avatar.GetMotiveData(VMMotive.Energy) >= 35)
                    {
                        continue;
                    }
                }

                int npcUsageCount = (npcUsageCounts != null && npcUsageCounts.TryGetValue(obj.ObjectID, out int cnt)) ? cnt : 0;
                bool isDisputed = isToilet || isShowerOrTub || isFridge;
                if (isDisputed && npcUsageCount >= 1)
                    continue;

                if (ShouldYieldSoleResourceToHuman(
                    isPlayerFreeWill, isToilet, isFridge,
                    ctx.FreeToiletCount, ctx.FreeFridgeCount,
                    pBladder, pHunger, ctx.HasHumanOnLot))
                {
                    continue;
                }

                if (isShowerOrTub)
                {
                    if (isVisitorOnResidential)
                        continue;
                    if (isLotResident)
                    {
                        if (avatar.GetMotiveData(VMMotive.Hygiene) >= 45 || npcUsageCount > 0)
                            continue;
                    }
                    else if (!isPlayerFreeWill)
                    {
                        if (avatar.GetMotiveData(VMMotive.Hygiene) >= 10 || npcUsageCount > 0)
                            continue;
                    }
                    else
                    {
                        if (avatar.GetMotiveData(VMMotive.Hygiene) >= 50 || npcUsageCount > 0)
                            continue;
                    }
                }

                inspected++;
                scannedLeaders++;

                avatar.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                List<VMPieMenuInteraction> menu;
                try
                {
                    menu = obj.GetPieMenu(vm, avatar, false, false);
                }
                catch
                {
                    continue;
                }

                if (menu == null || menu.Count == 0)
                    continue;

                var pos2 = obj.Position;
                float distance = (float)Math.Sqrt(
                    Math.Pow(pos1.x - pos2.x, 2) +
                    Math.Pow(pos1.y - pos2.y, 2) +
                    Math.Pow((pos1.Level - pos2.Level) * 320, 2.0)) / 16.0f;
                bool inUse = obj.GetFlag(VMEntityFlags.Occupied);
                if (isDisputed && inUse)
                    continue;

                float recencyMul = GetRecencyPenaltyMultiplier(avatar.PersistID, obj.ObjectID);
                float crowdMul = isPlayerFreeWill ? 1.0f : ComputeProximityCrowdMultiplier(CountNearbyNpcs(ctx, pos2), isUrgentVitalActor);
                ushort objRoom = vm.Context.GetObjectRoom(obj);
                float doorMul = (!isPlayerFreeWill && !isUrgentVitalActor && IsRoomDispatchThrottled(objRoom, ctx.SimTick)) ? 0.15f : 1.0f;

                foreach (var item in menu)
                {
                    if (item?.Entry == null) continue;
                    if ((item.Entry.Flags & TTABFlags.Debug) != 0) continue;

                    uint id = item.Entry.TTAIndex;
                    bool joinable = !isDisputed && obj.TreeTable.Interactions.Any(x => x.JoiningIndex == id);
                    if (inUse && !joinable) continue;
                    if (!joinable && npcUsageCount >= 1) continue;
                    if (joinable && npcUsageCount >= MAX_NPCS_PER_JOINABLE_OBJECT) continue;

                    string norm = NormalizeInteractionName(item.Name);
                    if (string.IsNullOrEmpty(norm)) continue;
                    if (IsDisallowedAutonomousInteraction(norm, avatar, isPlayerFreeWill, isResidentialLot, isLotResident))
                        continue;
                    if (IsPassiveDecorInteraction(norm))
                        continue;

                    string actKey = ClassifyActivityKey(obj, norm);
                    float score = ScoreNonAutonomyInteraction(avatar, obj, norm, trait, isPlayerFreeWill, isLotResident, isBed, isShowerOrTub);
                    score *= GetResidentGroupMealMultiplier(obj, item.Name, isLotResident, hasOtherSims);
                    bool isMirrorMatch = false;
                    if (ctx.EnableCoopBots && !isPlayerFreeWill && !ctx.SuppressCoopMirroring && ctx.HumanActiveStationCategory != CoopStationCategory.None)
                    {
                        uint candGuid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
                        var candCat = ClassifyCoopStation(obj);
                        float mirrorMul = GetActivityMirroringMultiplier(
                            true,
                            false,
                            isUrgentVitalActor,
                            ctx.HumanActiveStationGuid,
                            ctx.HumanActiveStationCategory,
                            candGuid,
                            candCat,
                            norm);
                        isMirrorMatch = mirrorMul > 1.01f;
                        score *= mirrorMul;
                    }
                    score /= (1f + 0.02f * distance);
                    score *= recencyMul * crowdMul * doorMul;
                    if (!isPlayerFreeWill && !isUrgentVitalActor && !isMirrorMatch)
                    {
                        score *= GetRecentActivityKeyMultiplier(avatar.PersistID, actKey);
                        score *= ComputeGroupActivityDiversityMultiplier(
                            actKey,
                            CountRecentLotActivity(actKey),
                            GetActiveConcurrentActivityCount(ctx, actKey));
                    }
                    if (joinable && npcUsageCount == 1)
                        score *= 0.70f;

                    if (score > 0.0001f)
                    {
                        item.Score = score;
                        item.Callee = obj;
                        activeActions.Add((item, isShowerOrTub, actKey));
                    }
                }
            }

            if (endOffset > 0)
                _nonAutoFurnitureCursor = (startIndex + endOffset) % entities.Count;
        }

        private static bool IsInteractiveFurnitureCandidate(VMEntity obj)
        {
            if (obj?.TreeTable?.Interactions == null || obj.TreeTable.Interactions.Length == 0)
                return false;

            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            if (objDef == null)
                return false;

            string text = GetObjectSearchText(obj);
            if (text.Contains("door") || text.Contains("window") || text.Contains("mailbox"))
                return false;

            bool hasRatings = objDef.RatingComfort > 0
                || objDef.RatingFun > 0
                || objDef.RatingHunger > 0
                || objDef.RatingBladder > 0
                || objDef.RatingHygiene > 0
                || objDef.RatingEnergy > 0
                || objDef.RatingSkillFlags != 0;

            ushort ff = objDef.FunctionFlags;
            // Exclude pure lamps (128), pure decor (4) and empty end tables (2) without functional ratings.
            if (ff == 128 && !hasRatings)
                return false;
            if ((ff == 4 || ff == 2) && !hasRatings)
                return false;

            // Seating (1), Electronics (8), Appliances (16), Plumbing (32), or objects with motive/skill ratings.
            return hasRatings || (ff & (1 | 8 | 16 | 32)) != 0;
        }

        private static float ScoreNonAutonomyInteraction(
            VMAvatar avatar,
            VMEntity obj,
            string normName,
            NpcPersonalityTrait trait,
            bool isPlayerFreeWill,
            bool isLotResident,
            bool isBed,
            bool isShowerOrTub)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            float comfortNeed = Math.Clamp((65 - avatar.GetMotiveData(VMMotive.Comfort)) / 100f, 0.05f, 1.0f);
            float funNeed = Math.Clamp((70 - avatar.GetMotiveData(VMMotive.Fun)) / 100f, 0.05f, 1.0f);
            float hungerNeed = Math.Clamp((65 - avatar.GetMotiveData(VMMotive.Hunger)) / 100f, 0.05f, 1.0f);
            float bladderNeed = Math.Clamp((55 - avatar.GetMotiveData(VMMotive.Bladder)) / 100f, 0.05f, 1.0f);
            float hygieneNeed = Math.Clamp((60 - avatar.GetMotiveData(VMMotive.Hygiene)) / 100f, 0.05f, 1.0f);
            float energyNeed = Math.Clamp((50 - avatar.GetMotiveData(VMMotive.Energy)) / 100f, 0.05f, 1.0f);
            bool canUseHomeComforts = isPlayerFreeWill || isLotResident;

            float score = 0.0005f;
            if (objDef != null)
            {
                if (objDef.RatingComfort > 0) score += 0.0008f * comfortNeed;
                if (objDef.RatingFun > 0) score += 0.0010f * funNeed;
                if (objDef.RatingHunger > 0) score += 0.0015f * hungerNeed;
                if (objDef.RatingBladder > 0) score += 0.0018f * bladderNeed;
                if (objDef.RatingHygiene > 0) score += 0.0012f * hygieneNeed;
                if (objDef.RatingEnergy > 0 && canUseHomeComforts) score += 0.0016f * energyNeed;
            }

            if (normName.Contains("watch") || normName.Contains("play") || normName.Contains("dance") || normName.Contains("turn on") || normName.Contains("read"))
                score += 0.0010f * funNeed;
            else if (normName.Contains("sit") || normName.Contains("relax"))
                score += 0.0007f * comfortNeed;
            else if (normName.Contains("eat") || normName.Contains("snack") || normName.Contains("meal") || normName.Contains("drink"))
                score += 0.0015f * hungerNeed;
            else if (normName.Contains("use") && objDef != null && objDef.RatingBladder > 0)
                score += 0.0020f * bladderNeed;
            else if (isShowerOrTub && canUseHomeComforts)
                score += 0.0020f * hygieneNeed;
            else if (isBed && canUseHomeComforts)
                score += 0.0022f * energyNeed;
            else if (normName.Contains("clean") || normName.Contains("flush") || normName.Contains("water"))
                score += 0.00025f;

            if (isPlayerFreeWill)
            {
                bool helpsBladder = DoesTargetHelpMotive(obj, null, normName, VMMotive.Bladder, isBed, isShowerOrTub);
                bool helpsHunger = DoesTargetHelpMotive(obj, null, normName, VMMotive.Hunger, isBed, isShowerOrTub);
                bool helpsEnergy = DoesTargetHelpMotive(obj, null, normName, VMMotive.Energy, isBed, isShowerOrTub);
                bool helpsHygiene = DoesTargetHelpMotive(obj, null, normName, VMMotive.Hygiene, isBed, isShowerOrTub);
                bool isLeisureOrSkill = IsLeisureOrSkillObjectStatic(obj, null, normName);
                score *= GetPlayerSurvivalPriorityMultiplier(
                    avatar.GetMotiveData(VMMotive.Bladder),
                    avatar.GetMotiveData(VMMotive.Hunger),
                    avatar.GetMotiveData(VMMotive.Energy),
                    avatar.GetMotiveData(VMMotive.Hygiene),
                    helpsBladder, helpsHunger, helpsEnergy, helpsHygiene,
                    isLeisureOrSkill);
            }
            else
            {
                bool isLeisureRead = IsLeisureReadingInteraction(normName);
                score *= trait switch
                {
                    NpcPersonalityTrait.Relaxed => (normName.Contains("sit") || normName.Contains("watch") || normName.Contains("dance")) ? 1.25f : 1.0f,
                    NpcPersonalityTrait.Curious => (!isLeisureRead && objDef != null && objDef.RatingSkillFlags != 0) ? 1.25f : 1.0f,
                    NpcPersonalityTrait.Artistic => (normName.Contains("paint") || normName.Contains("play") || (objDef != null && (objDef.RatingSkillFlags & 4) != 0)) ? 1.28f : 1.0f,
                    NpcPersonalityTrait.Handy => (normName.Contains("repair") || normName.Contains("craft") || normName.Contains("gnome") || (objDef != null && (objDef.RatingSkillFlags & 16) != 0)) ? 1.25f : 1.0f,
                    NpcPersonalityTrait.Active => (normName.Contains("dance") || normName.Contains("exercise") || normName.Contains("work out") || normName.Contains("swim")) ? 1.28f : 1.0f,
                    NpcPersonalityTrait.Sociable => (normName.Contains("dance") || normName.Contains("play") || normName.Contains("turn on")) ? 1.20f : 1.0f,
                    _ => 1.0f,
                };
            }

            return score;
        }

        internal static float GetPlayerSurvivalPriorityMultiplier(
            short bladder,
            short hunger,
            short energy,
            short hygiene,
            bool helpsBladder,
            bool helpsHunger,
            bool helpsEnergy,
            bool helpsHygiene,
            bool isLeisureOrSkill)
        {
            int worstNeed = Math.Min(Math.Min(bladder, hunger), Math.Min(energy, hygiene));
            bool helpsWorst = (worstNeed == bladder && helpsBladder)
                || (worstNeed == hunger && helpsHunger)
                || (worstNeed == energy && helpsEnergy)
                || (worstNeed == hygiene && helpsHygiene);
            bool helpsCritical = (bladder < -50 && helpsBladder)
                || (hunger < -50 && helpsHunger)
                || (energy < -50 && helpsEnergy)
                || (hygiene < -50 && helpsHygiene);
            bool helpsLow = (bladder < -25 && helpsBladder)
                || (hunger < -25 && helpsHunger)
                || (energy < -25 && helpsEnergy)
                || (hygiene < -25 && helpsHygiene);
            bool helpsModerate = (bladder < 0 && helpsBladder)
                || (hunger < 0 && helpsHunger)
                || (energy < 0 && helpsEnergy)
                || (hygiene < 15 && helpsHygiene);

            if (worstNeed < -50)
            {
                if (helpsCritical) return helpsWorst ? 24.0f : 18.0f;
                if (helpsLow) return 4.0f;
                if (isLeisureOrSkill) return 0.06f;
                return 0.25f;
            }

            if (worstNeed < -25)
            {
                if (helpsLow) return helpsWorst ? 10.0f : 8.0f;
                if (helpsModerate) return 2.0f;
                if (isLeisureOrSkill) return 0.20f;
                return 0.50f;
            }

            float mul = 1.0f;
            if (helpsBladder && bladder < 20) mul *= bladder < 0 ? 3.0f : 1.8f;
            if (helpsHunger && hunger < 20) mul *= hunger < 0 ? 3.0f : 1.8f;
            if (helpsEnergy && energy < 35) mul *= energy < 0 ? 3.0f : 1.5f;
            if (helpsHygiene && hygiene < 45) mul *= hygiene < 15 ? 2.5f : 1.4f;
            return mul;
        }

        internal static bool ShouldCancelPlayerFreeWillAction(
            bool isAutoAction,
            long elapsedSimTicks,
            bool isLeisureOrSkillAction,
            short bladder,
            short hunger,
            short energy,
            short hygiene,
            short fun,
            bool currentlyAddressingUrgentNeed,
            out string reason,
            bool isSleepingOrBedAction = false,
            bool isStickyRelaxationAction = false,
            short comfort = 50)
        {
            reason = null;
            if (!isAutoAction)
                return false;
            if (elapsedSimTicks < 180)
                return false;

            if (isSleepingOrBedAction)
            {
                if (energy >= 90)
                {
                    reason = "energy_full";
                    return true;
                }
                if ((bladder < -60 || hunger < -60) && energy >= 35)
                {
                    reason = "sleep_vital_emergency";
                    return true;
                }
                if (currentlyAddressingUrgentNeed)
                    return false;
            }

            if (isStickyRelaxationAction)
            {
                if (bladder < -30 || hunger < -30 || energy < -30)
                {
                    reason = "urgent_vital_need";
                    return true;
                }
                if (fun >= 85 && comfort >= 85 && elapsedSimTicks >= 300)
                {
                    reason = "relax_motives_full";
                    return true;
                }
                if (elapsedSimTicks >= 900 && (hygiene >= 80 || comfort >= 85 || fun >= 85))
                {
                    reason = "relax_overstayed";
                    return true;
                }
            }

            if (currentlyAddressingUrgentNeed)
                return false;

            if (bladder < -30 || hunger < -30 || energy < -30 || hygiene < -30)
            {
                reason = "urgent_vital_need";
                return true;
            }

            if (isLeisureOrSkillAction)
            {
                if (fun >= 85 && elapsedSimTicks >= 300)
                {
                    reason = "fun_full";
                    return true;
                }
                if (elapsedSimTicks >= 900 && (bladder < -10 || hunger < -10 || energy < -10 || hygiene < -10))
                {
                    reason = "overstayed_with_low_need";
                    return true;
                }
            }

            return false;
        }

        internal static bool IsHotTubObject(VMEntity obj)
        {
            if (obj == null)
                return false;
            string text = GetObjectSearchText(obj);
            return text.Contains("hot tub")
                || text.Contains("hottub")
                || text.Contains("jacuzzi")
                || text.Contains("whirlpool");
        }

        internal static bool IsStickyRelaxationObject(VMEntity obj, string normActionName = null)
        {
            if (IsHotTubObject(obj))
                return true;
            if (obj != null && (IsBedObject(obj) || IsCookingOrFoodObject(obj)))
                return false;

            string norm = normActionName ?? string.Empty;
            if (norm.Contains("eat") || norm.Contains("meal") || norm.Contains("snack"))
                return false;

            if (obj != null)
            {
                string text = GetObjectSearchText(obj);
                if (text.Contains("sofa") || text.Contains("couch") || text.Contains("loveseat")
                    || text.Contains("chair") || text.Contains("recliner") || text.Contains("lounger")
                    || text.Contains("hammock"))
                {
                    return true;
                }

                var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
                if (objDef != null && (objDef.FunctionFlags & 1) != 0)
                    return true;
            }

            return norm.Contains("sit") || norm.Contains("relax") || norm.Contains("soak")
                || norm.Contains("lounge") || norm.Contains("get in");
        }

        internal bool IsLeisureOrSkillObject(VMEntity obj, TTABInteraction entry = null, string normActionName = null)
        {
            if (obj != null && ClassifyCoopStation(obj) != CoopStationCategory.None)
                return true;
            return IsLeisureOrSkillObjectStatic(obj, entry, normActionName);
        }

        internal static bool IsLeisureOrSkillObjectStatic(VMEntity obj, TTABInteraction entry = null, string normActionName = null)
        {
            var objDef = obj?.MasterDefinition ?? obj?.Object?.OBJ;
            if (objDef != null)
            {
                if (objDef.RatingFun > 0 || objDef.RatingSkillFlags != 0)
                    return true;
            }

            if (entry != null && AdvertisesPositiveMotive(entry, VMMotive.Fun))
                return true;

            if (obj != null)
            {
                uint guid = objDef?.GUID ?? 0;
                if (guid != 0 && PayoutStationGuidMap.ContainsKey(guid))
                    return true;

                string text = GetObjectSearchText(obj);
                if (text.Contains("computer") || text.Contains("pc") || text.Contains("tv")
                    || text.Contains("television") || text.Contains("pinball") || text.Contains("arcade")
                    || text.Contains("chess") || text.Contains("piano") || text.Contains("guitar")
                    || text.Contains("easel") || text.Contains("bookcase") || text.Contains("bookshelf")
                    || text.Contains("stereo") || text.Contains("telescope") || text.Contains("bench")
                    || text.Contains("mirror") || text.Contains("typewriter") || text.Contains("chalkboard")
                    || text.Contains("gnome") || text.Contains("potion") || text.Contains("aquarium"))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(normActionName))
            {
                if (normActionName.Contains("play") || normActionName.Contains("watch")
                    || normActionName.Contains("practice") || normActionName.Contains("paint")
                    || normActionName.Contains("read") || normActionName.Contains("browse")
                    || normActionName.Contains("surf") || normActionName.Contains("game")
                    || normActionName.Contains("dance") || normActionName.Contains("study")
                    || normActionName.Contains("write") || normActionName.Contains("work out")
                    || normActionName.Contains("exercise"))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool DoesTargetHelpMotive(
            VMEntity obj,
            TTABInteraction entry,
            string normActionName,
            VMMotive motive,
            bool isBed,
            bool isShowerOrTub)
        {
            if (entry != null && AdvertisesPositiveMotive(entry, motive))
                return true;

            var objDef = obj?.MasterDefinition ?? obj?.Object?.OBJ;
            string text = obj != null ? GetObjectSearchText(obj) : string.Empty;
            string norm = normActionName ?? string.Empty;

            return motive switch
            {
                VMMotive.Bladder => (objDef != null && objDef.RatingBladder > 0)
                    || text.Contains("toilet") || text.Contains("urinal")
                    || (norm.Contains("use") && text.Contains("toilet")),
                VMMotive.Hunger => IsCookingOrFoodObject(obj)
                    || norm.Contains("eat") || norm.Contains("snack") || norm.Contains("meal")
                    || norm.Contains("cook") || norm.Contains("serve") || norm.Contains("drink"),
                VMMotive.Energy => isBed
                    || (objDef != null && objDef.RatingEnergy > 0)
                    || norm.Contains("sleep") || norm.Contains("nap")
                    || norm.Contains("espresso") || norm.Contains("coffee"),
                VMMotive.Hygiene => !IsHotTubObject(obj)
                    && (isShowerOrTub
                        || (objDef != null && objDef.RatingHygiene > 0)
                        || norm.Contains("shower") || norm.Contains("bath") || norm.Contains("bathe")
                        || norm.Contains("wash") || norm.Contains("brush")),
                _ => false,
            };
        }

        private static float GetPlayerNeedBoostMultiplier(
            VMAvatar human,
            VMEntity obj,
            TTABInteraction entry,
            bool isBed,
            bool isShowerOrTub)
        {
            bool helpsBladder = DoesTargetHelpMotive(obj, entry, null, VMMotive.Bladder, isBed, isShowerOrTub);
            bool helpsHunger = DoesTargetHelpMotive(obj, entry, null, VMMotive.Hunger, isBed, isShowerOrTub);
            bool helpsEnergy = DoesTargetHelpMotive(obj, entry, null, VMMotive.Energy, isBed, isShowerOrTub);
            bool helpsHygiene = DoesTargetHelpMotive(obj, entry, null, VMMotive.Hygiene, isBed, isShowerOrTub);
            bool isLeisureOrSkill = IsLeisureOrSkillObjectStatic(obj, entry, null);

            return GetPlayerSurvivalPriorityMultiplier(
                human.GetMotiveData(VMMotive.Bladder),
                human.GetMotiveData(VMMotive.Hunger),
                human.GetMotiveData(VMMotive.Energy),
                human.GetMotiveData(VMMotive.Hygiene),
                helpsBladder, helpsHunger, helpsEnergy, helpsHygiene,
                isLeisureOrSkill);
        }

        internal static bool IsFriendlySocialWhitelisted(string interactionName)
        {
            return !string.IsNullOrEmpty(interactionName) && FriendlySocialWhitelist.Contains(interactionName);
        }

        private static float GetResidentNeedBoostMultiplier(
            VMAvatar npc,
            bool isBed,
            bool isShowerOrTub,
            bool isResidentialLot,
            int currentHour)
        {
            return GetResidentCareMultiplier(
                npc.GetMotiveData(VMMotive.Energy),
                npc.GetMotiveData(VMMotive.Hygiene),
                isBed,
                isShowerOrTub,
                isResidentialLot,
                currentHour);
        }

        internal static float GetResidentCareMultiplier(
            short energy,
            short hygiene,
            bool isBed,
            bool isShowerOrTub,
            bool isResidentialLot,
            int currentHour)
        {
            if (isBed && isResidentialLot && (currentHour >= 22 || currentHour < 7))
                return energy < 35 ? 2.1f : 1.45f;
            if (isBed && energy < 20)
                return 1.8f;
            if (isShowerOrTub && hygiene < 20)
                return 1.8f;
            return 1.0f;
        }

        private static bool HasOtherActiveSimsOnLot(VM vm, VMAvatar self)
        {
            var avatars = vm?.Context?.ObjectQueries?.Avatars;
            if (avatars == null) return false;
            foreach (var ent in avatars)
            {
                if (ent is VMAvatar a && a != self && a.PersistID != 0 && !a.Dead && a.KillTimeout == -1)
                    return true;
            }
            return false;
        }

        internal static bool IsCookingOrFoodObject(VMEntity obj)
        {
            if (obj == null) return false;
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            if (objDef != null && objDef.RatingHunger > 0)
                return true;

            string text = GetObjectSearchText(obj);
            return text.Contains("fridge")
                || text.Contains("refrigerator")
                || text.Contains("stove")
                || text.Contains("oven")
                || text.Contains("grill")
                || text.Contains("barbecue")
                || text.Contains("bbq")
                || text.Contains("microwave")
                || text.Contains("buffet")
                || text.Contains("food");
        }

        private static float GetResidentGroupMealMultiplier(
            VMEntity obj,
            string rawName,
            bool isLotResident,
            bool hasOtherSimsOnLot)
        {
            return GetResidentGroupMealMultiplierForName(
                rawName,
                IsCookingOrFoodObject(obj),
                isLotResident,
                hasOtherSimsOnLot);
        }

        internal static float GetResidentGroupMealMultiplierForName(
            string rawName,
            bool isCookingOrFoodObj,
            bool isLotResident,
            bool hasOtherSimsOnLot)
        {
            if (!isLotResident || !hasOtherSimsOnLot || !isCookingOrFoodObj)
                return 1.0f;

            string full = (rawName ?? string.Empty).ToLowerInvariant();
            if (full.Contains("group meal") || full.Contains("serve") || full.Contains("family meal"))
                return 1.55f;
            if (full.Contains("single") || full.Contains("quick meal") || full.Contains("snack") || full.Contains("have meal"))
                return 0.72f;
            return 1.0f;
        }

        internal static string NormalizeInteractionName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;

            string cleaned = rawName.Trim();
            int slash = cleaned.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < cleaned.Length)
                cleaned = cleaned.Substring(slash + 1);

            int semi = cleaned.IndexOf(';');
            if (semi >= 0)
                cleaned = cleaned.Substring(0, semi);

            return cleaned.Trim().ToLowerInvariant();
        }

        private static bool IsDisallowedAutonomousInteraction(
            string normName,
            VMAvatar avatar,
            bool isPlayerFreeWill,
            bool isResidentialLot,
            bool isLotResident = false)
        {
            return IsDisallowedAutonomousInteraction(
                normName,
                avatar.GetMotiveData(VMMotive.Energy),
                isPlayerFreeWill,
                isResidentialLot,
                isLotResident);
        }

        internal static bool IsDisallowedAutonomousInteraction(
            string normName,
            short avatarEnergy,
            bool isPlayerFreeWill,
            bool isResidentialLot,
            bool isLotResident = false)
        {
            if (string.IsNullOrEmpty(normName))
                return true;

            if (normName == "turn off" || normName.StartsWith("turn off "))
            {
                if (avatarEnergy >= -15)
                    return true;
            }

            for (int i = 0; i < DisallowedAutonomousTerms.Length; i++)
            {
                string term = DisallowedAutonomousTerms[i];
                if (normName == term || normName.Contains(term))
                    return true;
            }

            if (isPlayerFreeWill && IsPaidExtraInteraction(normName))
                return true;

            if (!isPlayerFreeWill && !isLotResident && isResidentialLot)
            {
                for (int i = 0; i < VisitorResidentialBlockedTerms.Length; i++)
                {
                    string term = VisitorResidentialBlockedTerms[i];
                    if (normName == term || normName.Contains(term))
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True for interactions that show a price ("Order Pizza ($50)", "Buy Snack $5"). Cooking at home also shows one
        /// ("Quick Meal: $10", "Regular: $10", "Group Meal: $40", "Grill Burgers ($80)") but it is how Sims eat, so it is not included.
        /// </summary>
        internal static bool IsPaidExtraInteraction(string normName)
        {
            int dollar = normName?.IndexOf('$') ?? -1;
            if (dollar < 0 || dollar + 1 >= normName.Length || normName[dollar + 1] < '1' || normName[dollar + 1] > '9')
                return false;

            return !(normName.Contains(" meal") || normName.StartsWith("regular:") || normName.StartsWith("grill "));
        }

        internal static bool IsPassiveDecorInteraction(string normName)
        {
            if (string.IsNullOrEmpty(normName))
                return false;

            for (int i = 0; i < PassiveDecorVerbs.Length; i++)
            {
                string verb = PassiveDecorVerbs[i];
                if (normName == verb || normName.StartsWith(verb + " "))
                    return true;
            }
            return false;
        }

        private void RecordRecentObject(uint npcId, short objId)
        {
            if (!_recentObjects.TryGetValue(npcId, out var list))
            {
                list = new LinkedList<short>();
                _recentObjects[npcId] = list;
            }

            list.Remove(objId);
            list.AddFirst(objId);
            while (list.Count > RECENT_OBJECT_HISTORY_SIZE)
                list.RemoveLast();
        }

        private float GetRecencyPenaltyMultiplier(uint npcId, short objId)
        {
            if (!_recentObjects.TryGetValue(npcId, out var list))
                return 1f;

            int index = 0;
            for (var node = list.First; node != null; node = node.Next, index++)
            {
                if (node.Value == objId)
                {
                    return index < RecencyPenaltyMultipliers.Length
                        ? RecencyPenaltyMultipliers[index]
                        : 0.90f;
                }
            }
            return 1f;
        }

        private static float GetTraitScoreMultiplier(NpcPersonalityTrait trait, VMEntity obj, TTABInteraction entry, string normName)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            bool isLeisureRead = IsLeisureReadingInteraction(normName);
            return trait switch
            {
                NpcPersonalityTrait.Sociable => AdvertisesPositiveMotive(entry, VMMotive.Social) ? 1.25f : 1.0f,
                NpcPersonalityTrait.Curious => (!isLeisureRead && IsSkillObject(obj, entry)) ? 1.28f : 1.0f,
                NpcPersonalityTrait.Artistic => ((objDef != null && (objDef.RatingSkillFlags & 4) != 0)
                    || (normName != null && (normName.Contains("paint") || normName.Contains("play"))))
                    ? 1.28f : 1.0f,
                NpcPersonalityTrait.Handy => ((objDef != null && (objDef.RatingSkillFlags & 16) != 0)
                    || (normName != null && (normName.Contains("gnome") || normName.Contains("craft") || normName.Contains("tinker"))))
                    ? 1.25f : 1.0f,
                NpcPersonalityTrait.Active => ((objDef != null && (objDef.RatingSkillFlags & 32) != 0)
                    || (normName != null && (normName.Contains("exercise") || normName.Contains("work out") || normName.Contains("swim") || normName.Contains("dance"))))
                    ? 1.28f : 1.0f,
                NpcPersonalityTrait.Relaxed => (AdvertisesPositiveMotive(entry, VMMotive.Fun)
                    || AdvertisesPositiveMotive(entry, VMMotive.Comfort)
                    || (objDef != null && (objDef.RatingFun > 0 || objDef.RatingComfort > 0)))
                    ? 1.25f : 1.0f,
                _ => 1.0f,
            };
        }

        internal static bool IsVitalActivityKey(string key)
        {
            return key == "food" || key == "toilet" || key == "shower" || key == "bed";
        }

        internal static string ClassifyActivityKey(VMEntity obj, string normName)
        {
            string norm = normName ?? string.Empty;
            if (IsLeisureReadingInteraction(norm)) return "read_book";
            if (norm.Contains("study")) return "study_book";

            if (obj != null)
            {
                if (IsToiletObject(obj)) return "toilet";
                if (IsShowerOrBathtub(obj)) return "shower";
                if (IsBedObject(obj)) return "bed";
                if (IsCookingOrFoodObject(obj)) return "food";
                if (IsHotTubObject(obj)) return "hottub";

                string text = GetObjectSearchText(obj);
                if (text.Contains("piano") || text.Contains("guitar") || text.Contains("synth") || text.Contains("keyboard")) return "piano";
                if (text.Contains("telescope")) return "telescope";
                if (text.Contains("tv") || text.Contains("television")) return "tv";
                if (text.Contains("computer") || text.Contains("pc")) return "computer";
                if (text.Contains("pinball") || text.Contains("arcade")) return "arcade";
                if (text.Contains("chess")) return "chess";
                if (text.Contains("easel")) return "easel";
                if (text.Contains("stereo") || text.Contains("jukebox") || text.Contains("radio")) return "stereo";
                if (text.Contains("treadmill") || text.Contains("exercise") || text.Contains("weight") || text.Contains("bench")) return "exercise";
                if (text.Contains("sofa") || text.Contains("couch") || text.Contains("loveseat") || text.Contains("chair") || text.Contains("recliner")) return "sofa_sit";

                uint guid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
                return $"guid:{guid:X}:{norm}";
            }

            return norm;
        }

        internal static float ComputeGroupActivityDiversityMultiplier(string activityKey, int recentLotCount, int activeConcurrentCount)
        {
            if (IsVitalActivityKey(activityKey))
                return 1.0f;

            float mul = 1.0f / (1.0f + 0.55f * Math.Max(0, recentLotCount) + 0.75f * Math.Max(0, activeConcurrentCount));
            if (activityKey == "read_book")
            {
                if (activeConcurrentCount >= 2) mul *= 0.12f;
                else if (activeConcurrentCount == 1) mul *= 0.45f;
            }
            return Math.Max(0.03f, mul);
        }

        internal static float ComputeProximityCrowdMultiplier(int nearbyNpcCount, bool isUrgentVitalNeed)
        {
            if (isUrgentVitalNeed || nearbyNpcCount <= 0)
                return 1.0f;
            return 1.0f / (1.0f + 0.35f * nearbyNpcCount);
        }

        internal static bool ShouldYieldSoleResourceToHuman(
            bool isPlayerFreeWill,
            bool isToilet,
            bool isFridge,
            int freeToiletCount,
            int freeFridgeCount,
            short bladder,
            short hunger,
            bool hasHumanOnLot)
        {
            if (isPlayerFreeWill || !hasHumanOnLot)
                return false;
            if (isToilet && freeToiletCount == 1 && bladder >= -25)
                return true;
            if (isFridge && freeFridgeCount == 1 && hunger >= -25)
                return true;
            return false;
        }

        private void RecordRecentActivity(uint npcId, string activityKey)
        {
            if (string.IsNullOrEmpty(activityKey) || IsVitalActivityKey(activityKey))
                return;

            if (!_recentActivityKeys.TryGetValue(npcId, out var list))
            {
                list = new LinkedList<string>();
                _recentActivityKeys[npcId] = list;
            }

            list.Remove(activityKey);
            list.AddFirst(activityKey);
            while (list.Count > RECENT_ACTIVITY_HISTORY_SIZE)
                list.RemoveLast();

            _recentLotActivities.AddFirst(activityKey);
            while (_recentLotActivities.Count > RECENT_LOT_ACTIVITY_HISTORY_SIZE)
                _recentLotActivities.RemoveLast();
        }

        private float GetRecentActivityKeyMultiplier(uint npcId, string activityKey)
        {
            if (string.IsNullOrEmpty(activityKey) || IsVitalActivityKey(activityKey))
                return 1.0f;
            if (!_recentActivityKeys.TryGetValue(npcId, out var list))
                return 1.0f;

            int index = 0;
            for (var node = list.First; node != null; node = node.Next, index++)
            {
                if (node.Value == activityKey)
                {
                    return index < RecencyPenaltyMultipliers.Length
                        ? RecencyPenaltyMultipliers[index]
                        : 0.90f;
                }
            }
            return 1.0f;
        }

        private int CountRecentLotActivity(string activityKey)
        {
            if (string.IsNullOrEmpty(activityKey) || IsVitalActivityKey(activityKey))
                return 0;

            int count = 0;
            for (var node = _recentLotActivities.First; node != null; node = node.Next)
            {
                if (node.Value == activityKey)
                    count++;
            }
            return count;
        }

        private static int GetActiveConcurrentActivityCount(NpcDecisionContext ctx, string activityKey)
        {
            if (ctx?.ActiveNpcActivityCounts == null || string.IsNullOrEmpty(activityKey) || IsVitalActivityKey(activityKey))
                return 0;
            return ctx.ActiveNpcActivityCounts.TryGetValue(activityKey, out int c) ? c : 0;
        }

        private static int CountNearbyNpcs(NpcDecisionContext ctx, LotTilePos targetPos)
        {
            var positions = ctx?.ActiveNpcPositions;
            if (positions == null || positions.Count == 0 || targetPos == LotTilePos.OUT_OF_WORLD)
                return 0;

            int count = 0;
            for (int i = 0; i < positions.Count; i++)
            {
                var p = positions[i];
                if (p.level != targetPos.Level) continue;
                int dx = p.tileX - targetPos.TileX;
                int dy = p.tileY - targetPos.TileY;
                if (dx * dx + dy * dy <= 9)
                    count++;
            }
            return count;
        }

        private void RecordRoomDispatch(ushort roomId, long simTick)
        {
            if (!_roomDispatchTicks.TryGetValue(roomId, out var queue))
            {
                queue = new Queue<long>();
                _roomDispatchTicks[roomId] = queue;
            }
            while (queue.Count > 0 && (simTick - queue.Peek()) >= DOOR_DISPATCH_WINDOW_TICKS)
                queue.Dequeue();
            queue.Enqueue(simTick);
        }

        private bool IsRoomDispatchThrottled(ushort roomId, long simTick)
        {
            if (!_roomDispatchTicks.TryGetValue(roomId, out var queue))
                return false;
            while (queue.Count > 0 && (simTick - queue.Peek()) >= DOOR_DISPATCH_WINDOW_TICKS)
                queue.Dequeue();
            return queue.Count >= DOOR_DISPATCH_MAX_PER_WINDOW;
        }

        internal static bool IsFridgeObject(VMEntity obj)
        {
            if (obj == null) return false;
            string text = GetObjectSearchText(obj);
            return text.Contains("fridge") || text.Contains("refrigerator");
        }

        internal static bool IsDisputedSingleUseObject(VMEntity obj)
        {
            return obj != null && (IsToiletObject(obj) || IsShowerOrBathtub(obj) || IsFridgeObject(obj));
        }

        internal static short GetShortTermRelationship(VMAvatar from, VMAvatar to)
        {
            if (from?.MeToPersist == null || to == null || to.PersistID == 0)
                return 0;
            if (from.MeToPersist.TryGetValue(to.PersistID, out var values) && values != null && values.Count > 0)
                return values[0];
            return 0;
        }

        public static bool CanReceiveSocialSupport(VMAvatar human, bool isJobLot)
        {
            if (isJobLot || human == null || human.Dead || human.KillTimeout != -1 || human.Thread == null)
                return false;
            if (human.Position == LotTilePos.OUT_OF_WORLD)
                return false;
            if (human.GetMotiveData(VMMotive.SleepState) != 0)
                return false;
            if (human.Thread.EODConnection != null || human.Thread.BlockingState != null)
                return false;
            if (HasPendingIncomingSocial(human))
                return false;
            if (human.GetPersonData(VMPersonDataVariable.SocialTargetID) != 0)
                return false;
            if (human.Thread.Stack != null && human.Thread.Stack.Count > 0 && human.Thread.Stack[human.Thread.Stack.Count - 1] is VMRoutingFrame)
                return false;

            if (human.Thread.Queue != null)
            {
                for (int i = 0; i < human.Thread.Queue.Count; i++)
                {
                    var q = human.Thread.Queue[i];
                    if (q?.ActionRoutine?.ID == LEAVE_LOT_TREE_ID)
                        return false;
                }
            }

            var active = human.Thread.ActiveAction;
            if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
            {
                if (active.ActionRoutine?.ID == LEAVE_LOT_TREE_ID)
                    return false;
                if (active.Callee is VMAvatar)
                    return false;
                if (active.Callee != null)
                {
                    uint calleeGuid = (active.Callee.MasterDefinition ?? active.Callee.Object?.OBJ)?.GUID ?? 0;
                    if (calleeGuid == 0x000007C4)
                        return false;
                    if (IsBedObject(active.Callee) || IsShowerOrBathtub(active.Callee) || IsToiletObject(active.Callee))
                        return false;
                }

                string norm = NormalizeInteractionName(active.Name);
                if (norm.Contains("sleep")
                    || norm.Contains("nap")
                    || norm.Contains("shower")
                    || norm.Contains("bath")
                    || norm.Contains("bathe")
                    || norm.Contains("toilet")
                    || norm.Contains("go here")
                    || norm.Contains("wash hands")
                    || norm.Contains("brush teeth")
                    || norm.Contains("freshen")
                    || (norm.Contains("wash") && !norm.Contains("dish")))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsSkillObject(VMEntity obj, TTABInteraction entry)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            if (objDef != null && objDef.RatingSkillFlags != 0)
                return true;

            if (entry?.ActiveMotiveEntries != null)
            {
                for (int i = 0; i < entry.ActiveMotiveEntries.Length; i++)
                {
                    if (entry.ActiveMotiveEntries[i].PersonalityModifier >= 14)
                        return true;
                }
            }
            return false;
        }

        internal static string GetObjectSearchText(VMEntity obj)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            uint guid = objDef?.GUID ?? 0;
            if (guid != 0 && _searchTextByGuid.TryGetValue(guid, out string cached))
                return cached;

            string name = obj.ToString() ?? "";
            string label = objDef?.ChunkLabel ?? "";
            string file = obj.Object?.Resource?.MainIff?.Filename ?? "";
            string computed = $"{name} {label} {file}".ToLowerInvariant();
            if (guid != 0)
                _searchTextByGuid[guid] = computed;
            return computed;
        }

        internal static bool IsBedObject(VMEntity obj)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            if (objDef == null || objDef.RatingEnergy <= 0)
                return false;

            string text = GetObjectSearchText(obj);
            return text.Contains("bed") || text.Contains("cot") || text.Contains("bunk");
        }

        internal static bool IsShowerOrBathtub(VMEntity obj)
        {
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            string text = GetObjectSearchText(obj);
            if (text.Contains("hot tub") || text.Contains("hottub"))
                return false;

            if (text.Contains("shower") || text.Contains("bathtub") || text.Contains("tub"))
                return true;

            return objDef != null && (objDef.FunctionFlags & 32) != 0 && objDef.RatingHygiene >= 4;
        }

        public static bool IsToiletObject(VMEntity obj)
        {
            if (obj == null) return false;
            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            if (objDef != null && objDef.RatingBladder > 0)
                return true;

            string text = GetObjectSearchText(obj);
            return text.Contains("toilet") || text.Contains("urinal") || text.Contains("commode") || text.Contains("potty");
        }

        public static bool IsCriticalPrivateHumanAction(VMAvatar human)
        {
            if (human == null || human.Dead || human.KillTimeout != -1 || human.Thread == null)
                return true;

            if (human.GetMotiveData(VMMotive.SleepState) != 0)
                return true;

            if (human.GetMotiveData(VMMotive.Bladder) < -30
                || human.GetMotiveData(VMMotive.Hygiene) < -30
                || human.GetMotiveData(VMMotive.Energy) < -45)
                return true;

            if (human.Thread.EODConnection != null || human.Thread.BlockingState != null)
                return true;

            if (HasPendingIncomingSocial(human))
                return true;

            if (human.GetPersonData(VMPersonDataVariable.SocialTargetID) != 0)
                return true;

            var active = human.Thread.ActiveAction;
            if (active != null && active.Mode != VMQueueMode.Idle && active.Priority > (short)VMQueuePriority.Idle)
            {
                if (active.Callee is VMAvatar)
                    return true;

                if (active.Callee != null
                    && (IsBedObject(active.Callee) || IsShowerOrBathtub(active.Callee) || IsToiletObject(active.Callee)))
                    return true;

                string norm = NormalizeInteractionName(active.Name);
                if (norm.Contains("sleep")
                    || norm.Contains("nap")
                    || norm.Contains("shower")
                    || norm.Contains("bath")
                    || norm.Contains("bathe")
                    || norm.Contains("toilet")
                    || norm.Contains("wash hands")
                    || norm.Contains("brush teeth")
                    || norm.Contains("freshen")
                    || (norm.Contains("wash") && !norm.Contains("dish")))
                    return true;
            }

            return false;
        }

        private static bool AdvertisesPositiveMotive(TTABInteraction entry, VMMotive motive)
        {
            if (entry.ActiveMotiveEntries == null) return false;
            int targetIdx = (int)motive;
            for (int i = 0; i < entry.ActiveMotiveEntries.Length; i++)
            {
                var ad = entry.ActiveMotiveEntries[i];
                if (ad.MotiveIndex == targetIdx && (ad.EffectRangeDelta > 0 || ad.EffectRangeMinimum > 0))
                    return true;
            }
            return false;
        }

        private static List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)> TakeTopActions(
            List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)> list,
            int count)
        {
            var result = new List<(VMPieMenuInteraction interaction, bool isShowerOrTub, string activityKey)>();
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            float topScore = list.Count > 0 ? list[0].interaction.Score : 0f;
            bool forceDominantVital = list.Count > 1
                && IsVitalActivityKey(list[0].activityKey)
                && topScore >= list[1].interaction.Score * 3.0f;

            foreach (var entry in list)
            {
                var action = entry.interaction;
                short users = action.Callee.GetValue(VMStackObjectVariable.UseCount);
                if (users != 0 && !action.Callee.TreeTable.Interactions.Any(x => x.JoiningIndex == action.ID))
                    continue;

                if (!forceDominantVital && !string.IsNullOrEmpty(entry.activityKey) && !usedKeys.Add(entry.activityKey))
                    continue;

                result.Add(entry);
                if (result.Count >= count || forceDominantVital) break;
            }

            if (result.Count == 0 && list.Count > 0)
            {
                foreach (var entry in list)
                {
                    var action = entry.interaction;
                    short users = action.Callee.GetValue(VMStackObjectVariable.UseCount);
                    if (users == 0 || action.Callee.TreeTable.Interactions.Any(x => x.JoiningIndex == action.ID))
                    {
                        result.Add(entry);
                        if (result.Count >= count) break;
                    }
                }
            }

            return result;
        }

        private VMNetGotoCmd ChooseWanderGoto(VM vm, VMAvatar npc, NpcDecisionContext ctx)
        {
            var arch = vm.Context.Architecture;
            if (arch == null) return null;

            int minX = 2;
            int maxX = Math.Max(minX, arch.Width - 3);
            int minY = 2;
            int maxY = Math.Max(minY, arch.Height - 3);
            sbyte maxStories = (sbyte)Math.Max(1, arch.Stories);

            LotTilePos anchor = npc.Position;
            sbyte level = Math.Clamp(npc.Position.Level, (sbyte)1, maxStories);
            bool anchorOnHuman = _rng.Next(4) == 0;

            if (anchorOnHuman)
            {
                var human = vm.Context.ObjectQueries.Avatars
                    .OfType<VMAvatar>()
                    .FirstOrDefault(a => a != npc && a.PersistID != 0 && (ctx?.IsNpcFunc == null || !ctx.IsNpcFunc(a.PersistID)) && a.KillTimeout == -1 && a.Position != LotTilePos.OUT_OF_WORLD);

                if (human != null)
                {
                    anchor = human.Position;
                    level = Math.Clamp(human.Position.Level, (sbyte)1, maxStories);
                }
                else
                {
                    anchorOnHuman = false;
                }
            }

            if (!anchorOnHuman && vm.Entities != null)
            {
                // Pick a room/zone weighted by lowest NPC occupancy across all accessible stories.
                var roomAnchors = new Dictionary<(ushort roomId, sbyte lvl), LotTilePos>();
                for (int i = 0; i < vm.Entities.Count; i++)
                {
                    var ent = vm.Entities[i];
                    if (ent is not VMGameObject go || go.Dead || go.Disabled > 0 || go.Position == LotTilePos.OUT_OF_WORLD)
                        continue;
                    if (go.Position.Level < 1 || go.Position.Level > maxStories)
                        continue;
                    var def = go.MasterDefinition ?? go.Object?.OBJ;
                    if (def == null) continue;
                    bool usefulZone = (def.FunctionFlags & (1 | 4 | 8 | 16 | 32)) != 0
                        || def.RatingFun > 0 || def.RatingComfort > 0 || def.RatingSkillFlags != 0;
                    if (!usefulZone) continue;

                    ushort roomId = vm.Context.GetObjectRoom(go);
                    var key = (roomId, go.Position.Level);
                    if (!roomAnchors.ContainsKey(key))
                        roomAnchors[key] = go.Position;
                }

                if (roomAnchors.Count > 0)
                {
                    var zones = roomAnchors.ToList();
                    var weights = new double[zones.Count];
                    double total = 0.0;
                    for (int i = 0; i < zones.Count; i++)
                    {
                        ushort rId = zones[i].Key.roomId;
                        int occ = (ctx?.RoomNpcOccupancy != null && ctx.RoomNpcOccupancy.TryGetValue(rId, out int c)) ? c : 0;
                        double w = 1.0 / (1.0 + occ);
                        weights[i] = w;
                        total += w;
                    }

                    double roll = _rng.NextDouble() * total;
                    double accum = 0.0;
                    int chosenIdx = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        accum += weights[i];
                        if (roll <= accum)
                        {
                            chosenIdx = i;
                            break;
                        }
                    }

                    anchor = zones[chosenIdx].Value;
                    level = Math.Clamp(zones[chosenIdx].Key.lvl, (sbyte)1, maxStories);
                }
                else
                {
                    var mailbox = vm.Entities.FirstOrDefault(x => x.Object?.OBJ?.GUID == 0xEF121974 || x.Object?.OBJ?.GUID == 0x1D95C9B0);
                    if (mailbox != null && mailbox.Position != LotTilePos.OUT_OF_WORLD)
                    {
                        anchor = mailbox.Position;
                        level = Math.Clamp(mailbox.Position.Level, (sbyte)1, maxStories);
                    }
                }
            }

            int anchorTileX = anchor.TileX;
            int anchorTileY = anchor.TileY;

            for (int attempt = 0; attempt < 16; attempt++)
            {
                int spread = anchorOnHuman ? 8 : 6;
                int tx = Math.Clamp(anchorTileX + _rng.Next(-spread, spread + 1), minX, maxX);
                int ty = Math.Clamp(anchorTileY + _rng.Next(-spread, spread + 1), minY, maxY);

                int dx = tx - npc.Position.TileX;
                int dy = ty - npc.Position.TileY;
                if (level == npc.Position.Level && (dx * dx + dy * dy) < 4) continue;

                var pos = LotTilePos.FromBigTile((short)tx, (short)ty, level);
                if (!vm.Context.IsOutOfBounds(pos) && !vm.Context.SolidToAvatars(pos).Solid)
                {
                    return new VMNetGotoCmd
                    {
                        ActorUID = npc.PersistID,
                        Interaction = 4,
                        Param0 = 0,
                        x = pos.x,
                        y = pos.y,
                        level = pos.Level,
                    };
                }
            }

            return null;
        }

        internal static bool IsPayoutWorkStation(CoopStationCategory cat)
        {
            return cat >= CoopStationCategory.Easel && cat <= CoopStationCategory.Pinata;
        }

        internal static CoopStationCategory ClassifyCoopStation(
            uint guid,
            string semiGlobalFilename,
            string searchText,
            ushort ratingSkillFlags)
        {
            if (guid != 0 && PayoutStationGuidMap.TryGetValue(guid, out var payoutCat))
                return payoutCat;

            bool isSkillSemiGlobal = !string.IsNullOrEmpty(semiGlobalFilename)
                && semiGlobalFilename.Equals("skillobjects.iff", StringComparison.OrdinalIgnoreCase);

            if (ratingSkillFlags == 0 && !isSkillSemiGlobal)
                return CoopStationCategory.None;

            string text = (searchText ?? string.Empty).ToLowerInvariant();
            if (text.Contains("easel")) return CoopStationCategory.Easel;
            if (text.Contains("gnome")) return CoopStationCategory.GnomeWorkbench;
            if (text.Contains("typewriter")) return CoopStationCategory.Typewriter;
            if (text.Contains("chalkboard")) return CoopStationCategory.Chalkboard;
            if (text.Contains("chemistry") || text.Contains("chemset")) return CoopStationCategory.ChemistrySet;
            if (text.Contains("canning")) return CoopStationCategory.CanningStation;
            if (text.Contains("telemarket")) return CoopStationCategory.Telemarketing;
            if (text.Contains("pinata")) return CoopStationCategory.Pinata;
            if (text.Contains("bookcase") || text.Contains("bookshelf")) return CoopStationCategory.SkillCooking;
            if (text.Contains("mirror") || text.Contains("podium")) return CoopStationCategory.SkillCharisma;
            if (text.Contains("treadmill") || text.Contains("exercise") || text.Contains("weight") || text.Contains("bench")) return CoopStationCategory.SkillBody;
            if (text.Contains("chess") || text.Contains("telescope")) return CoopStationCategory.SkillLogic;
            if (text.Contains("piano") || text.Contains("guitar") || text.Contains("synth") || text.Contains("keyboard")) return CoopStationCategory.SkillCreativity;
            if (text.Contains("workbench") || text.Contains("mechanic") || text.Contains("tool")) return CoopStationCategory.SkillMechanical;

            return CoopStationCategory.SkillGeneric;
        }

        internal CoopStationCategory ClassifyCoopStation(VMEntity obj)
        {
            if (obj == null || obj.Dead || obj is VMAvatar)
                return CoopStationCategory.None;

            var objDef = obj.MasterDefinition ?? obj.Object?.OBJ;
            uint guid = objDef?.GUID ?? 0;
            if (guid != 0 && _stationCatByGuid.TryGetValue(guid, out var cachedCat))
                return cachedCat;

            CoopStationCategory result;
            if (IsBlockedOrEodObject(obj)
                || IsCookingOrFoodObject(obj) || IsBedObject(obj) || IsShowerOrBathtub(obj) || IsToiletObject(obj))
            {
                result = CoopStationCategory.None;
            }
            else
            {
                ushort skillFlags = objDef?.RatingSkillFlags ?? 0;
                string sgFile = obj.SemiGlobal?.Iff?.Filename ?? string.Empty;
                string text = GetObjectSearchText(obj);
                result = ClassifyCoopStation(guid, sgFile, text, skillFlags);
            }

            if (guid != 0)
                _stationCatByGuid[guid] = result;
            return result;
        }

        internal static float GetActivityMirroringMultiplier(
            bool enableCoopBots,
            bool isPlayerFreeWill,
            bool hasUrgentNeed,
            uint humanStationGuid,
            CoopStationCategory humanStationCategory,
            uint candidateGuid,
            CoopStationCategory candidateCategory,
            string normalizedInteractionName)
        {
            if (!enableCoopBots || isPlayerFreeWill || hasUrgentNeed || humanStationCategory == CoopStationCategory.None)
                return 1.0f;
            if (candidateCategory == CoopStationCategory.None)
                return 1.0f;
            if (IsPassiveDecorInteraction(normalizedInteractionName))
                return 1.0f;

            string norm = normalizedInteractionName ?? string.Empty;
            if (norm.Contains("sell") || norm.Contains("clean") || norm.Contains("scrap")
                || norm.Contains("dispose") || norm.Contains("throw away") || norm.Contains("clear"))
                return 1.0f;

            if (humanStationGuid != 0 && candidateGuid == humanStationGuid)
                return 12.0f;
            if (candidateCategory == humanStationCategory)
                return 6.0f;

            return 1.0f;
        }

        internal static bool CanBotCleanStation(
            bool enableCoopBots,
            short stationLeaderId,
            uint botPersistId,
            uint? recordedOwnerBotId,
            bool isHumanOwnedStation,
            bool isProtectedHumanObject,
            bool isOccupied,
            bool isBroken,
            uint botBudget,
            bool isSellAction)
        {
            if (!enableCoopBots || stationLeaderId == 0 || botPersistId == 0)
                return false;
            if (!recordedOwnerBotId.HasValue || recordedOwnerBotId.Value != botPersistId)
                return false;
            if (isHumanOwnedStation || isProtectedHumanObject || isOccupied || isBroken)
                return false;
            if (!isSellAction && botBudget < SoloNpcSeeder.MIN_NPC_BUDGET)
                return false;
            return true;
        }

        internal static int ScoreBotStationCleanupInteraction(string rawName)
        {
            string norm = NormalizeInteractionName(rawName);
            if (string.IsNullOrEmpty(norm))
                return 0;

            if (norm.Contains("delete") || norm.Contains("buy") || norm.Contains("restock")
                || norm.Contains("have maid") || norm.Contains("have repairman") || norm.Contains("have gardener")
                || norm.Contains("force "))
                return 0;

            // Check explicit sell/cleanup verbs BEFORE work-verb rejection so "Sell Painting",
            // "Sell Gnome", "Clear Easel", or "Scrap Gnome" are properly recognized.
            if (norm == "sell" || norm.StartsWith("sell ") || norm.Contains("cash out") || norm.Contains("collect"))
                return 100;

            if (norm == "clear" || norm.StartsWith("clear ") || norm == "clean" || norm == "clean up"
                || norm == "scrap" || norm.StartsWith("scrap ") || norm.Contains("discard")
                || norm.Contains("dispose") || norm.Contains("throw away") || norm.Contains("empty"))
                return 60;

            return 0;
        }

        private VMNetInteractionCmd TryChooseActivityMirroringInteraction(
            VM vm,
            VMAvatar npc,
            NpcDecisionContext ctx,
            out string chosenLabel)
        {
            chosenLabel = null;
            var entities = vm?.Entities;
            if (entities == null || entities.Count == 0)
                return null;

            uint botBudget = (npc.TSOState as VMTSOEntityState)?.Budget?.Value ?? 0;
            bool needPayoutBudget = IsPayoutWorkStation(ctx.HumanActiveStationCategory);
            if (needPayoutBudget && botBudget < SoloNpcSeeder.MIN_NPC_BUDGET)
                return null;

            var seenLeaders = new HashSet<short>();
            VMEntity bestObj = null;
            VMPieMenuInteraction bestItem = null;
            int bestRank = 0;
            int bestDistSq = int.MaxValue;

            for (int i = 0; i < entities.Count; i++)
            {
                var iobj = entities[i];
                if (iobj is not VMGameObject || iobj.Dead || iobj.Position == LotTilePos.OUT_OF_WORLD)
                    continue;

                var obj = iobj.MultitileGroup?.GetInteractionGroupLeader(iobj) ?? iobj;
                if (obj == null || obj.Dead || obj is VMAvatar || !seenLeaders.Add(obj.ObjectID))
                    continue;
                if (obj is VMGameObject go && go.Disabled > 0)
                    continue;
                if (ctx.ProtectedHumanLeaderObjIds != null && ctx.ProtectedHumanLeaderObjIds.Contains(obj.ObjectID))
                    continue;
                if (ctx.HumanOwnedStationLeaderIds != null && ctx.HumanOwnedStationLeaderIds.Contains(obj.ObjectID))
                    continue;
                if (LotNpcManager.IsObjectBroken(obj))
                    continue;
                if (_objectCooldownUntilTick.TryGetValue((npc.PersistID, obj.ObjectID), out long cdUntil) && ctx.SimTick < cdUntil)
                    continue;

                uint candGuid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
                var candCat = ClassifyCoopStation(obj);
                bool exactGuid = ctx.HumanActiveStationGuid != 0 && candGuid == ctx.HumanActiveStationGuid;
                bool sameCat = candCat == ctx.HumanActiveStationCategory;
                if (!exactGuid && !sameCat)
                    continue;

                int npcUsageCount = (ctx.NpcObjectUsageCounts != null && ctx.NpcObjectUsageCounts.TryGetValue(obj.ObjectID, out int cnt)) ? cnt : 0;
                bool inUse = obj.GetFlag(VMEntityFlags.Occupied);

                npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                List<VMPieMenuInteraction> menu;
                try
                {
                    menu = obj.GetPieMenu(vm, npc, false, false);
                }
                catch
                {
                    continue;
                }
                if (menu == null || menu.Count == 0)
                    continue;

                int dx = obj.Position.TileX - npc.Position.TileX;
                int dy = obj.Position.TileY - npc.Position.TileY;
                int distSq = dx * dx + dy * dy;

                for (int j = 0; j < menu.Count; j++)
                {
                    var item = menu[j];
                    if (item == null || item.IsTooltip || item.Entry == null)
                        continue;
                    if ((item.Entry.Flags & TTABFlags.Debug) != 0)
                        continue;

                    bool joinable = obj.TreeTable?.Interactions != null && obj.TreeTable.Interactions.Any(x => x.JoiningIndex == item.ID);
                    if (inUse && !joinable) continue;
                    if (!joinable && npcUsageCount >= 1) continue;
                    if (joinable && npcUsageCount >= MAX_NPCS_PER_JOINABLE_OBJECT) continue;

                    string norm = NormalizeInteractionName(item.Name);
                    if (IsDisallowedAutonomousInteraction(norm, npc, false, ctx.IsResidentialLot, ctx.IsLotResident))
                        continue;
                    if (IsPassiveDecorInteraction(norm))
                        continue;
                    if (ScoreBotStationCleanupInteraction(item.Name) > 0)
                        continue;
                    if (norm.Contains("clear") || norm.Contains("clean") || norm.Contains("scrap") || norm.Contains("sell"))
                        continue;

                    int rank = exactGuid ? 2 : 1;
                    if (rank > bestRank || (rank == bestRank && distSq < bestDistSq))
                    {
                        bestRank = rank;
                        bestDistSq = distSq;
                        bestObj = obj;
                        bestItem = item;
                    }
                }
            }

            if (bestObj == null || bestItem == null)
                return null;

            _objectCooldownUntilTick[(npc.PersistID, bestObj.ObjectID)] = ctx.SimTick + OBJECT_COOLDOWN_TICKS;
            RecordRecentObject(npc.PersistID, bestObj.ObjectID);
            chosenLabel = $"{bestObj} / {bestItem.Name ?? "?"}";

            return new VMNetInteractionCmd
            {
                ActorUID = npc.PersistID,
                CalleeID = bestObj.ObjectID,
                Interaction = bestItem.ID,
                Param0 = bestItem.Param0,
                Global = bestItem.Global,
            };
        }

        private bool IsBlockedOrEodObject(VMEntity obj)
        {
            uint guid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
            if (guid == 0 || HardBlockedGuids.Contains(guid))
                return true;

            if (_blockedGuidCache.TryGetValue(guid, out bool cached))
                return cached;

            bool isEod = ContainsInvokePluginOpcode(obj.Object?.Resource?.List<BHAV>())
                || ContainsInvokePluginOpcode(obj.SemiGlobal?.List<BHAV>());

            _blockedGuidCache[guid] = isEod;
            return isEod;
        }

        private static bool ContainsInvokePluginOpcode(List<BHAV> bhavs)
        {
            if (bhavs == null) return false;
            for (int i = 0; i < bhavs.Count; i++)
            {
                var instructions = bhavs[i]?.Instructions;
                if (instructions == null) continue;
                for (int j = 0; j < instructions.Length; j++)
                {
                    if (instructions[j].Opcode == OPCODE_INVOKE_PLUGIN)
                        return true;
                }
            }
            return false;
        }
    }
}
