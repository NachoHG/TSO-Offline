using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Plans non-intrusive 1-Sim social support ("greening": Applaud, Serenade, Laugh, solo Talk To)
    /// from nearby idle NPC neighbors toward a player whose Social motive is low.
    /// Once started, the same NPC chains rounds with short pauses until Social &gt;= 90 (or safety cap/abort),
    /// applying long cooldowns only when the session ends.
    /// Strict whitelist is keyed by numeric TTA index so 2-Sim interrupting variants are never chosen.
    /// </summary>
    internal sealed class SocialSupportPlanner
    {
        public const ushort TTA_SERENADE = 48;
        public const ushort TTA_APPLAUD = 123;
        public const ushort TTA_LAUGH = 125;
        public const ushort TTA_TALK_TO_SOLO = 178;

        public const short TRIGGER_SOCIAL_THRESHOLD = 10;
        public const short STOP_SOCIAL_THRESHOLD = 90;
        public const short URGENT_SOCIAL_THRESHOLD = -40;

        public const long HUMAN_COOLDOWN_TICKS = 1800;
        public const long HUMAN_URGENT_COOLDOWN_TICKS = 900;
        public const long NPC_COOLDOWN_TICKS = 3600;
        public const double DEFAULT_MIN_REAL_SECONDS = 20.0;
        public const long MAX_SUPPORT_ACTION_TICKS = 1200;
        public const long SUPPORT_START_GRACE_TICKS = 30;

        public const int SESSION_ROUND_PAUSE_MIN_TICKS = 45;
        public const int SESSION_ROUND_PAUSE_MAX_TICKS = 90;
        public const int SESSION_MAX_ROUNDS = 8;
        public const long SESSION_MAX_DURATION_TICKS = 4500;
        public const float SESSION_MAX_DISTANCE_SQ = 14f * 14f;
        public const short NPC_CRITICAL_NEED_THRESHOLD = -50;

        public const short SERENADE_MIN_CREATIVITY = 800;
        public const short SERENADE_MIN_STR = 40;
        public const float MAX_DISTANCE_SQ = 12f * 12f;

        private sealed class GreeningSession
        {
            public uint HumanId;
            public uint NpcId;
            public long SessionStartedSimTick;
            public int RoundsDispatched;
            public bool ActionInFlight;
            public ushort CurrentTtaId;
            public long CurrentActionDispatchedSimTick;
            public ushort CurrentActionUid;
            public long NextRoundEligibleSimTick;
        }

        public readonly struct EmitterCandidate
        {
            public readonly uint NpcId;
            public readonly bool IsLotResident;
            public readonly short Str;
            public readonly short Creativity;
            public readonly float DistSq;

            public EmitterCandidate(uint npcId, bool isLotResident, short str, short creativity, float distSq)
            {
                NpcId = npcId;
                IsLotResident = isLotResident;
                Str = str;
                Creativity = creativity;
                DistSq = distSq;
            }
        }

        private readonly Dictionary<uint, bool> _humanSupportActive = new();
        private readonly Dictionary<uint, long> _humanLastSupportSimTick = new();
        private readonly Dictionary<uint, long> _humanLastSupportRealTs = new();
        private readonly Dictionary<uint, long> _npcCooldownUntilTick = new();
        private readonly HashSet<uint> _serenadedThisVisit = new();
        private readonly Dictionary<uint, GreeningSession> _sessionsByHuman = new();
        private readonly Dictionary<uint, ushort> _lastTtaByHuman = new();

        internal double MinRealSecondsBetweenSupport { get; set; } = DEFAULT_MIN_REAL_SECONDS;

        public static bool IsWhitelistedSocialSupportTta(ushort ttaId)
        {
            return ttaId == TTA_SERENADE
                || ttaId == TTA_APPLAUD
                || ttaId == TTA_LAUGH
                || ttaId == TTA_TALK_TO_SOLO;
        }

        public static bool HasCriticalNpcNeed(short energy, short bladder, short hunger, short hygiene)
        {
            return energy < NPC_CRITICAL_NEED_THRESHOLD
                || bladder < NPC_CRITICAL_NEED_THRESHOLD
                || hunger < NPC_CRITICAL_NEED_THRESHOLD
                || hygiene < NPC_CRITICAL_NEED_THRESHOLD;
        }

        public static bool HasCriticalNpcNeed(VMAvatar npc)
        {
            if (npc == null) return true;
            return HasCriticalNpcNeed(
                npc.GetMotiveData(VMMotive.Energy),
                npc.GetMotiveData(VMMotive.Bladder),
                npc.GetMotiveData(VMMotive.Hunger),
                npc.GetMotiveData(VMMotive.Hygiene));
        }

        public static long ComputeInterRoundPauseTicks(double randomUnit01)
        {
            double clamped = Math.Clamp(randomUnit01, 0.0, 0.999999999);
            int span = SESSION_ROUND_PAUSE_MAX_TICKS - SESSION_ROUND_PAUSE_MIN_TICKS + 1;
            return SESSION_ROUND_PAUSE_MIN_TICKS + (long)(clamped * span);
        }

        public bool UpdateAndCheckNeedsSupport(uint humanId, short socialMotive)
        {
            bool active = _humanSupportActive.TryGetValue(humanId, out bool prev) && prev;
            if (!active && socialMotive <= TRIGGER_SOCIAL_THRESHOLD)
            {
                active = true;
                _humanSupportActive[humanId] = true;
            }
            else if (active && socialMotive >= STOP_SOCIAL_THRESHOLD)
            {
                active = false;
                _humanSupportActive[humanId] = false;
            }
            return active;
        }

        public bool IsHumanCooldownReady(uint humanId, short socialMotive, long simTick, long nowRealTs)
        {
            if (!_humanLastSupportSimTick.TryGetValue(humanId, out long lastSimTick))
                return true;

            long requiredSimTicks = socialMotive <= URGENT_SOCIAL_THRESHOLD
                ? HUMAN_URGENT_COOLDOWN_TICKS
                : HUMAN_COOLDOWN_TICKS;

            if (simTick - lastSimTick < requiredSimTicks)
                return false;

            if (MinRealSecondsBetweenSupport > 0.0
                && _humanLastSupportRealTs.TryGetValue(humanId, out long lastRealTs)
                && lastRealTs > 0)
            {
                double elapsedRealSec = (nowRealTs - lastRealTs) / (double)Stopwatch.Frequency;
                if (elapsedRealSec < MinRealSecondsBetweenSupport)
                    return false;
            }

            return true;
        }

        public bool IsNpcEligibleByCooldown(uint npcId, long simTick)
        {
            if (!_npcCooldownUntilTick.TryGetValue(npcId, out long until))
                return true;
            if (simTick >= until)
            {
                _npcCooldownUntilTick.Remove(npcId);
                return true;
            }
            return false;
        }

        public bool HasSerenadedThisVisit(uint npcId)
        {
            return _serenadedThisVisit.Contains(npcId);
        }

        public bool HasActiveSupportForHuman(uint humanId)
        {
            return _sessionsByHuman.ContainsKey(humanId);
        }

        public bool IsNpcInActiveSession(uint npcId)
        {
            foreach (var session in _sessionsByHuman.Values)
            {
                if (session.NpcId == npcId)
                    return true;
            }
            return false;
        }

        public bool TryGetActiveSession(
            uint humanId,
            out uint npcId,
            out bool actionInFlight,
            out long nextRoundEligibleTick,
            out int roundsDispatched,
            out long sessionStartedSimTick)
        {
            if (_sessionsByHuman.TryGetValue(humanId, out var session))
            {
                npcId = session.NpcId;
                actionInFlight = session.ActionInFlight;
                nextRoundEligibleTick = session.NextRoundEligibleSimTick;
                roundsDispatched = session.RoundsDispatched;
                sessionStartedSimTick = session.SessionStartedSimTick;
                return true;
            }

            npcId = 0;
            actionInFlight = false;
            nextRoundEligibleTick = 0;
            roundsDispatched = 0;
            sessionStartedSimTick = 0;
            return false;
        }

        public static List<EmitterCandidate> RankEmitters(IEnumerable<EmitterCandidate> candidates)
        {
            if (candidates == null)
                return new List<EmitterCandidate>();

            return candidates
                .Where(c => c.Str >= 0 && c.DistSq <= MAX_DISTANCE_SQ)
                .OrderBy(c =>
                {
                    bool isFriend = c.Str >= SERENADE_MIN_STR;
                    if (c.IsLotResident && isFriend) return 0;
                    if (!c.IsLotResident && isFriend) return 1;
                    if (c.IsLotResident) return 2;
                    return 3;
                })
                .ThenBy(c => c.DistSq)
                .ToList();
        }

        public ushort ChooseSupportTta(
            EmitterCandidate emitter,
            bool humanTrainingSkill,
            IReadOnlyCollection<ushort> availableTtas,
            uint humanId,
            double randomUnit01)
        {
            if (availableTtas == null || availableTtas.Count == 0)
                return 0;

            bool hasSerenade = false;
            bool hasApplaud = false;
            bool hasLaugh = false;
            bool hasTalkSolo = false;

            foreach (var tta in availableTtas)
            {
                if (!IsWhitelistedSocialSupportTta(tta))
                    continue;
                switch (tta)
                {
                    case TTA_SERENADE: hasSerenade = true; break;
                    case TTA_APPLAUD: hasApplaud = true; break;
                    case TTA_LAUGH: hasLaugh = true; break;
                    case TTA_TALK_TO_SOLO: hasTalkSolo = true; break;
                }
            }

            if (!hasSerenade && !hasApplaud && !hasLaugh && !hasTalkSolo)
                return 0;

            // 1) Musicians with Creativity >= 800 and STR >= 40 serenade once per visit.
            if (hasSerenade
                && emitter.Creativity >= SERENADE_MIN_CREATIVITY
                && emitter.Str >= SERENADE_MIN_STR
                && !HasSerenadedThisVisit(emitter.NpcId))
            {
                return TTA_SERENADE;
            }

            double roll = Math.Clamp(randomUnit01, 0.0, 0.999999999);
            _lastTtaByHuman.TryGetValue(humanId, out ushort lastTta);

            // 2) While player trains a skill, Applaud is strongly preferred.
            if (humanTrainingSkill)
            {
                if (hasApplaud && hasLaugh && roll >= 0.80 && lastTta != TTA_LAUGH)
                    return TTA_LAUGH;
                if (hasApplaud) return TTA_APPLAUD;
                if (hasLaugh) return TTA_LAUGH;
                if (hasTalkSolo) return TTA_TALK_TO_SOLO;
                return 0;
            }

            // 3) General case: Applaud primary (~65%), alternate Laugh and solo Talk To without repeating secondary twice.
            if (hasApplaud && (roll < 0.65 || lastTta == TTA_LAUGH || lastTta == TTA_TALK_TO_SOLO))
                return TTA_APPLAUD;

            var secondary = new List<ushort>(2);
            if (hasLaugh && lastTta != TTA_LAUGH) secondary.Add(TTA_LAUGH);
            if (hasTalkSolo && lastTta != TTA_TALK_TO_SOLO) secondary.Add(TTA_TALK_TO_SOLO);

            if (secondary.Count == 1)
                return secondary[0];
            if (secondary.Count == 2)
                return roll < 0.825 ? secondary[0] : secondary[1];

            if (hasApplaud) return TTA_APPLAUD;
            if (hasLaugh) return TTA_LAUGH;
            if (hasTalkSolo) return TTA_TALK_TO_SOLO;
            return 0;
        }

        public void RecordDispatch(uint humanId, uint npcId, ushort ttaId, long simTick, long nowRealTs)
        {
            _lastTtaByHuman[humanId] = ttaId;

            if (ttaId == TTA_SERENADE)
                _serenadedThisVisit.Add(npcId);

            if (_sessionsByHuman.TryGetValue(humanId, out var existing) && existing.NpcId == npcId)
            {
                existing.RoundsDispatched++;
                existing.ActionInFlight = true;
                existing.CurrentTtaId = ttaId;
                existing.CurrentActionDispatchedSimTick = simTick;
                existing.CurrentActionUid = 0;
            }
            else
            {
                _sessionsByHuman[humanId] = new GreeningSession
                {
                    HumanId = humanId,
                    NpcId = npcId,
                    SessionStartedSimTick = simTick,
                    RoundsDispatched = 1,
                    ActionInFlight = true,
                    CurrentTtaId = ttaId,
                    CurrentActionDispatchedSimTick = simTick,
                    CurrentActionUid = 0,
                    NextRoundEligibleSimTick = simTick,
                };
            }
        }

        public void EndSession(uint humanId, long simTick, long nowRealTs)
        {
            if (!_sessionsByHuman.TryGetValue(humanId, out var session))
                return;

            _sessionsByHuman.Remove(humanId);
            _humanLastSupportSimTick[humanId] = simTick;
            _humanLastSupportRealTs[humanId] = nowRealTs;
            _npcCooldownUntilTick[session.NpcId] = simTick + NPC_COOLDOWN_TICKS;
            _humanSupportActive[humanId] = false;
        }

        public void AbortSessionForNpc(uint npcId, long simTick, long nowRealTs)
        {
            foreach (var session in _sessionsByHuman.Values.Where(s => s.NpcId == npcId).ToList())
                EndSession(session.HumanId, simTick, nowRealTs);
        }

        public void AbortAllSessions(long simTick, long nowRealTs)
        {
            if (_sessionsByHuman.Count == 0)
                return;

            foreach (var humanId in _sessionsByHuman.Keys.ToList())
                EndSession(humanId, simTick, nowRealTs);
        }

        /// <summary>
        /// Transitions an active session after a round completes. Returns true if the session continues
        /// (after a short inter-round pause), or false if it ended and long cooldowns were applied.
        /// </summary>
        public bool OnRoundCompleted(uint humanId, short humanSocialNow, long simTick, long nowRealTs, double randomUnit01 = 0.5)
        {
            if (!_sessionsByHuman.TryGetValue(humanId, out var session))
                return false;

            session.ActionInFlight = false;
            session.CurrentActionUid = 0;

            if (humanSocialNow >= STOP_SOCIAL_THRESHOLD
                || session.RoundsDispatched >= SESSION_MAX_ROUNDS
                || (simTick - session.SessionStartedSimTick) >= SESSION_MAX_DURATION_TICKS)
            {
                EndSession(humanId, simTick, nowRealTs);
                return false;
            }

            session.NextRoundEligibleSimTick = simTick + ComputeInterRoundPauseTicks(randomUnit01);
            return true;
        }

        public List<(uint npcId, ushort actionUid)> CheckActiveSupportWatchdog(VM lot, long simTick)
        {
            return CheckActiveSupportWatchdog(lot, simTick, Stopwatch.GetTimestamp(), 0.5);
        }

        private static bool IsActionMatchingSession(VMQueuedAction q, GreeningSession session)
        {
            if (q == null || q.Mode == VMQueueMode.Idle || q.Priority <= (short)VMQueuePriority.Idle)
                return false;
            if (q.Callee is VMAvatar targetAva && targetAva.PersistID == session.HumanId)
                return true;
            if (q.IconOwner is VMAvatar iconAva && iconAva.PersistID == session.HumanId)
                return true;
            if (session.CurrentActionUid != 0 && q.UID == session.CurrentActionUid)
                return true;

            // TSO 1-Sim socials (especially Serenade) can reassign StackObject/Callee to a prop/self
            // while the interaction is still executing.
            string norm = NpcAutonomyBrain.NormalizeInteractionName(q.Name);
            return session.CurrentTtaId switch
            {
                TTA_SERENADE => norm.Contains("serenade"),
                TTA_APPLAUD => norm.Contains("applaud"),
                TTA_LAUGH => norm.Contains("laugh"),
                TTA_TALK_TO_SOLO => norm.Contains("talk"),
                _ => false,
            };
        }

        public List<(uint npcId, ushort actionUid)> CheckActiveSupportWatchdog(VM lot, long simTick, long nowRealTs, double randomUnit01 = 0.5)
        {
            var toCancel = new List<(uint npcId, ushort actionUid)>();
            if (_sessionsByHuman.Count == 0 || lot == null)
                return toCancel;

            var sessions = _sessionsByHuman.Values.ToList();
            for (int idx = 0; idx < sessions.Count; idx++)
            {
                var session = sessions[idx];
                if (!session.ActionInFlight)
                {
                    if ((simTick - session.SessionStartedSimTick) >= SESSION_MAX_DURATION_TICKS
                        || session.RoundsDispatched >= SESSION_MAX_ROUNDS)
                    {
                        EndSession(session.HumanId, simTick, nowRealTs);
                    }
                    continue;
                }

                var npc = lot.GetAvatarByPersist(session.NpcId);
                long elapsed = simTick - session.CurrentActionDispatchedSimTick;

                if (npc == null || npc.Dead || npc.KillTimeout != -1 || npc.Thread == null)
                {
                    EndSession(session.HumanId, simTick, nowRealTs);
                    continue;
                }

                var active = npc.Thread.ActiveAction;
                bool activeTargetsHuman = IsActionMatchingSession(active, session);

                bool queuedTargetsHuman = activeTargetsHuman;
                if (!queuedTargetsHuman && npc.Thread.Queue != null)
                {
                    for (int i = 0; i < npc.Thread.Queue.Count; i++)
                    {
                        var q = npc.Thread.Queue[i];
                        if (IsActionMatchingSession(q, session))
                        {
                            queuedTargetsHuman = true;
                            if (session.CurrentActionUid == 0)
                                session.CurrentActionUid = q.UID;
                            break;
                        }
                    }
                }

                if (activeTargetsHuman)
                {
                    session.CurrentActionUid = active.UID;
                    if (elapsed >= MAX_SUPPORT_ACTION_TICKS)
                    {
                        toCancel.Add((session.NpcId, active.UID));
                        EndSession(session.HumanId, simTick, nowRealTs);
                    }
                }
                else if (queuedTargetsHuman)
                {
                    if (elapsed >= MAX_SUPPORT_ACTION_TICKS && session.CurrentActionUid != 0)
                    {
                        toCancel.Add((session.NpcId, session.CurrentActionUid));
                        EndSession(session.HumanId, simTick, nowRealTs);
                    }
                }
                else if (elapsed >= SUPPORT_START_GRACE_TICKS)
                {
                    var human = lot.GetAvatarByPersist(session.HumanId);
                    if (human == null || human.Dead || human.KillTimeout != -1)
                    {
                        EndSession(session.HumanId, simTick, nowRealTs);
                    }
                    else
                    {
                        OnRoundCompleted(session.HumanId, human.GetMotiveData(VMMotive.Social), simTick, nowRealTs, randomUnit01);
                    }
                }
            }

            return toCancel;
        }

        public void ClearForNpc(uint npcId)
        {
            _npcCooldownUntilTick.Remove(npcId);
            _serenadedThisVisit.Remove(npcId);

            foreach (var session in _sessionsByHuman.Values.Where(s => s.NpcId == npcId).ToList())
                _sessionsByHuman.Remove(session.HumanId);
        }

        public void ClearAll()
        {
            _humanSupportActive.Clear();
            _humanLastSupportSimTick.Clear();
            _humanLastSupportRealTs.Clear();
            _npcCooldownUntilTick.Clear();
            _serenadedThisVisit.Clear();
            _sessionsByHuman.Clear();
            _lastTtaByHuman.Clear();
        }
    }
}
