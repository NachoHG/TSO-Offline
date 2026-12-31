using FSO.SimAntics.Marshals;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    internal enum JobLotKind
    {
        None,
        RobotFactory,
        Restaurant,
        Nightclub,
    }

    /// <summary>
    /// Pure rules shared by every JobLot with cooperative bots: which job a lot is, how many bots cover the empty
    /// positions for any number of humans, and the in-memory shift profile that lets a bot keep its grade.
    /// </summary>
    internal static class JobLotPolicy
    {
        public const short JOB_ID_ROBOT_FACTORY = 1;
        public const short JOB_ID_WAITER = 2;

        public const int MAX_GRADE = 10;
        public const int WORKER_CLOCKED_IN_FLAG = 2; // OnlineJobStatusFlags: 1 = valid worker, 2 = clocked in

        private const int NIGHTCLUB_MAX_PER_ROLE = 4;
        private const int SKILL_MARGIN = 60; // natural skill decay takes ~11 points every two rounds at high grades
        private const int EXPERIENCE_MARGIN = 10;
        private const short SHIFT_MOTIVE = 80;
        private const short FRIEND_LTR = 60; // VMAvatar counts a friend from this long term relationship
        private const short BOT_FRIEND_LTR = 75;
        private const uint FIRST_NON_AVATAR_ID = 16777216;

        // Friends the native promotion trees ask for at each grade. Same table in the factory, restaurant and nightclub.
        private static readonly int[] RequiredFriendsByGrade = [0, 1, 2, 3, 4, 5, 7, 9, 11, 13, 15];

        private static readonly VMMotive[] ShiftMotives =
        [
            VMMotive.Hunger, VMMotive.Comfort, VMMotive.Hygiene, VMMotive.Bladder,
            VMMotive.Energy, VMMotive.Fun, VMMotive.Social, VMMotive.Mood,
        ];

        /// <summary>JobLots have no database row: LotContainer names them "{job:type:grade}".</summary>
        public static JobLotKind ParseKind(string lotName)
        {
            if (string.IsNullOrEmpty(lotName)) return JobLotKind.None;
            if (lotName.StartsWith("{job:0:", StringComparison.OrdinalIgnoreCase)) return JobLotKind.RobotFactory;
            if (lotName.StartsWith("{job:1:", StringComparison.OrdinalIgnoreCase)) return JobLotKind.Restaurant;
            if (lotName.StartsWith("{job:2:", StringComparison.OrdinalIgnoreCase)) return JobLotKind.Nightclub;
            return JobLotKind.None;
        }

        /// <summary>Last number of "{job:type:grade}", 0 if missing.</summary>
        public static int ParseGrade(string lotName)
        {
            string last = lotName?.TrimEnd('}').Split(':').Last();
            return int.TryParse(last, out int grade) ? ClampGrade(grade) : 0;
        }

        /// <summary>The restaurant is recognised but has no bots until Phase 5B.</summary>
        public static bool HasBotSupport(JobLotKind kind)
        {
            return kind == JobLotKind.RobotFactory || kind == JobLotKind.Nightclub;
        }

        /// <summary>
        /// Every JobLot is also a transient lot, because it is never saved. Transient lots are off limits to NPCs only
        /// when they are something else.
        /// </summary>
        public static bool IsLotTypeAllowed(bool isTransientLot, bool isJobLot, JobLotKind kind)
        {
            return isJobLot ? HasBotSupport(kind) : !isTransientLot;
        }

        /// <summary>The only place that ties job bots to a single human. The staffing rules below already accept any number.</summary>
        public static bool AreJobBotsAllowed(int humanClientCount)
        {
            return humanClientCount == 1;
        }

        public static int GetTargetStaff(JobLotKind kind, int lotGrade)
        {
            return kind switch
            {
                JobLotKind.RobotFactory => lotGrade >= 8 ? 4 : 3,
                JobLotKind.Restaurant => 2,
                _ => 0,
            };
        }

        public static int GetMaxStaff(JobLotKind kind)
        {
            return kind switch
            {
                JobLotKind.RobotFactory => 4,
                JobLotKind.Restaurant => 3,
                _ => 0,
            };
        }

        /// <param name="humanWorkers">Living humans with the job of the lot and enough grade to work in it.</param>
        public static int GetRequiredBots(JobLotKind kind, int lotGrade, int humanWorkers)
        {
            if (humanWorkers <= 0) return 0; // nobody to help
            int missing = GetTargetStaff(kind, lotGrade) - humanWorkers;
            int free = GetMaxStaff(kind) - humanWorkers;
            return Math.Max(0, Math.Min(missing, free));
        }

        /// <summary>One bot per human without a partner, so that every DJ booth has a dancer and vice versa.</summary>
        public static (int DjBots, int DancerBots) GetNightclubBots(int humanDjs, int humanDancers)
        {
            humanDjs = Math.Max(0, humanDjs);
            humanDancers = Math.Max(0, humanDancers);
            int djs = Math.Min(humanDancers - humanDjs, NIGHTCLUB_MAX_PER_ROLE - humanDjs);
            int dancers = Math.Min(humanDjs - humanDancers, NIGHTCLUB_MAX_PER_ROLE - humanDancers);
            return (Math.Max(0, djs), Math.Max(0, dancers));
        }

        public static int ClampGrade(int grade)
        {
            return Math.Clamp(grade, 0, MAX_GRADE);
        }

        public static int GetRequiredFriends(int grade)
        {
            return RequiredFriendsByGrade[ClampGrade(grade)];
        }

        public static int GetRequiredExperience(int grade)
        {
            grade = ClampGrade(grade);
            return 10 * grade * grade;
        }

        public static int GetRequiredSkill(int grade)
        {
            return 100 * ClampGrade(grade);
        }

        /// <summary>
        /// Makes the state a bot joins with satisfy the native requirements of <paramref name="grade"/>. Without it the
        /// game demotes the bot when the first round is paid, and it cannot work any more on lots of grade 1 or higher.
        /// The number of friends is exact so that the bot is not promoted either. It only changes the replicated state:
        /// LotContainer never saves SoloOfflineNpc avatars on JobLots.
        /// </summary>
        public static void ApplyShiftProfile(
            VMNetAvatarPersistState state,
            short jobId,
            int grade,
            IReadOnlyCollection<uint> humanIds,
            IEnumerable<uint> friendPool)
        {
            grade = ClampGrade(grade);
            state.OnlineJobID = jobId;
            state.OnlineJobInfo ??= new Dictionary<short, VMTSOJobInfo>();
            state.OnlineJobInfo[jobId] = new VMTSOJobInfo
            {
                Level = (short)grade,
                Experience = (short)(GetRequiredExperience(grade) + EXPERIENCE_MARGIN),
                SickDays = 0,
                StatusFlags = 1,
            };

            short skill = (short)(GetRequiredSkill(grade) + SKILL_MARGIN);
            switch (jobId)
            {
                case JOB_ID_ROBOT_FACTORY:
                    // The best of the two counts for the grade, and the job uses both: Logic to diagnose, Mechanical to repair.
                    state.LogicSkill = Math.Max(state.LogicSkill, skill);
                    state.MechanicalSkill = Math.Max(state.MechanicalSkill, skill);
                    break;
                case JOB_ID_WAITER:
                    state.CharismaSkill = Math.Max(state.CharismaSkill, skill);
                    break;
                case NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ:
                case NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER:
                    // The trees read Charisma, Creativity or Body depending on the role.
                    state.CharismaSkill = Math.Max(state.CharismaSkill, skill);
                    state.CreativitySkill = Math.Max(state.CreativitySkill, skill);
                    state.BodySkill = Math.Max(state.BodySkill, skill);
                    break;
            }

            if (state.MotiveData != null && state.MotiveData.Length >= 16)
            {
                foreach (var motive in ShiftMotives)
                    state.MotiveData[(int)motive] = Math.Max(state.MotiveData[(int)motive], SHIFT_MOTIVE);
                state.MotiveData[(int)VMMotive.SleepState] = 0;
            }

            state.Relationships = BuildShiftFriends(state.Relationships, state.PersistID, GetRequiredFriends(grade), humanIds, friendPool);
        }

        /// <summary>Counts friends as VMAvatar does for NumOutgoingFriends.</summary>
        public static int CountFriends(IEnumerable<VMEntityPersistRelationshipMarshal> relationships)
        {
            return relationships?.Count(IsFriend) ?? 0;
        }

        private static bool IsFriend(VMEntityPersistRelationshipMarshal rel)
        {
            return rel.Target < FIRST_NON_AVATAR_ID && rel.Values != null && rel.Values.Length > 1 && rel.Values[1] >= FRIEND_LTR;
        }

        private static VMEntityPersistRelationshipMarshal[] BuildShiftFriends(
            VMEntityPersistRelationshipMarshal[] current,
            uint selfId,
            int targetFriends,
            IReadOnlyCollection<uint> humanIds,
            IEnumerable<uint> friendPool)
        {
            var result = new List<VMEntityPersistRelationshipMarshal>();
            int friends = 0;

            // Real friendships first, starting with the players of the lot. Those over the target drop just below friend.
            foreach (var rel in (current ?? []).OrderByDescending(r => humanIds != null && humanIds.Contains(r.Target)))
            {
                var copy = new VMEntityPersistRelationshipMarshal { Target = rel.Target, Values = (short[])rel.Values?.Clone() ?? [] };
                if (IsFriend(copy))
                {
                    if (friends < targetFriends) friends++;
                    else copy.Values[1] = FRIEND_LTR - 1;
                }
                result.Add(copy);
            }

            var known = result.ToDictionary(r => r.Target);
            foreach (uint id in friendPool ?? [])
            {
                if (friends >= targetFriends) break;
                if (id == 0 || id == selfId || id >= FIRST_NON_AVATAR_ID || (humanIds != null && humanIds.Contains(id))) continue;
                if (!known.TryGetValue(id, out var rel))
                {
                    rel = new VMEntityPersistRelationshipMarshal { Target = id };
                    known[id] = rel;
                    result.Add(rel);
                }
                else if (IsFriend(rel))
                {
                    continue;
                }
                rel.Values = [BOT_FRIEND_LTR, BOT_FRIEND_LTR];
                friends++;
            }

            return result.ToArray();
        }
    }
}
