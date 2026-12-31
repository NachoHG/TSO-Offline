using FSO.Server.Servers.Lot.Domain;
using FSO.SimAntics.Marshals;
using FSO.SimAntics.Model;
using FSO.SimAntics.NetPlay.Model;
using System.Linq;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class JobLotPolicyTests
    {
        [Theory]
        [InlineData("{job:0:7}", (int)JobLotKind.RobotFactory, 7)]
        [InlineData("{job:1:3}", (int)JobLotKind.Restaurant, 3)]
        [InlineData("{job:2:10}", (int)JobLotKind.Nightclub, 10)]
        [InlineData("{job:9:1}", (int)JobLotKind.None, 1)]
        [InlineData("Mi casa", (int)JobLotKind.None, 0)]
        [InlineData("", (int)JobLotKind.None, 0)]
        [InlineData(null, (int)JobLotKind.None, 0)]
        public void ParsesKindAndGradeFromTheLotName(string name, int kind, int grade)
        {
            Assert.Equal((JobLotKind)kind, JobLotPolicy.ParseKind(name));
            Assert.Equal(grade, JobLotPolicy.ParseGrade(name));
        }

        [Fact]
        public void TransientLots_OnlyAcceptBotsOnSupportedJobLots()
        {
            // The server marks every JobLot as transient.
            Assert.True(JobLotPolicy.IsLotTypeAllowed(isTransientLot: true, isJobLot: true, JobLotKind.Nightclub));
            Assert.True(JobLotPolicy.IsLotTypeAllowed(isTransientLot: true, isJobLot: true, JobLotKind.RobotFactory));
            Assert.False(JobLotPolicy.IsLotTypeAllowed(isTransientLot: true, isJobLot: true, JobLotKind.Restaurant)); // Phase 5B
            Assert.False(JobLotPolicy.IsLotTypeAllowed(isTransientLot: true, isJobLot: true, JobLotKind.None));
            Assert.False(JobLotPolicy.IsLotTypeAllowed(isTransientLot: true, isJobLot: false, JobLotKind.None));
            Assert.True(JobLotPolicy.IsLotTypeAllowed(isTransientLot: false, isJobLot: false, JobLotKind.None));
        }

        [Theory]
        [InlineData(0, 1, 2)]
        [InlineData(7, 1, 2)]
        [InlineData(8, 1, 3)]
        [InlineData(10, 1, 3)]
        [InlineData(0, 2, 1)]
        [InlineData(8, 2, 2)]
        [InlineData(7, 3, 0)]
        [InlineData(10, 3, 1)]
        [InlineData(10, 4, 0)]
        [InlineData(10, 9, 0)]
        [InlineData(5, 0, 0)]
        public void RobotFactory_BotsFillTheEmptyPositions(int grade, int humans, int bots)
        {
            Assert.Equal(bots, JobLotPolicy.GetRequiredBots(JobLotKind.RobotFactory, grade, humans));
        }

        [Theory]
        [InlineData(1, 0, 0, 1)]
        [InlineData(0, 1, 1, 0)]
        [InlineData(1, 1, 0, 0)]
        [InlineData(3, 1, 0, 2)]
        [InlineData(0, 6, 4, 0)]
        [InlineData(0, 0, 0, 0)]
        public void Nightclub_EveryHumanWithoutAPartnerGetsOne(int djs, int dancers, int djBots, int dancerBots)
        {
            Assert.Equal((djBots, dancerBots), JobLotPolicy.GetNightclubBots(djs, dancers));
        }

        [Theory]
        [InlineData(JobLotPolicy.JOB_ID_ROBOT_FACTORY)]
        [InlineData(NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ)]
        [InlineData(NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER)]
        public void ShiftProfile_MeetsTheRequirementsOfEveryGrade_WithoutEarningAPromotion(short jobId)
        {
            for (int grade = 0; grade <= JobLotPolicy.MAX_GRADE; grade++)
            {
                var state = new VMNetAvatarPersistState { PersistID = 50, MotiveData = new short[16], Relationships = [] };
                state.MotiveData[(int)VMMotive.SleepState] = -40;

                JobLotPolicy.ApplyShiftProfile(state, jobId, grade, [4], Enumerable.Range(40, 30).Select(i => (uint)i));

                var job = state.OnlineJobInfo[jobId];
                Assert.Equal(jobId, state.OnlineJobID);
                Assert.Equal(grade, job.Level);
                Assert.Equal(1, job.StatusFlags);
                Assert.True(job.Experience >= 10 * grade * grade);
                int skill = jobId == JobLotPolicy.JOB_ID_ROBOT_FACTORY ? state.MechanicalSkill : state.CharismaSkill;
                Assert.True(skill >= 100 * grade);
                Assert.Equal(JobLotPolicy.GetRequiredFriends(grade), JobLotPolicy.CountFriends(state.Relationships));
                if (grade > 0) Assert.True(JobLotPolicy.GetRequiredFriends(grade) > JobLotPolicy.GetRequiredFriends(grade - 1));
                Assert.DoesNotContain(state.Relationships, r => r.Target == state.PersistID || r.Target == 4);
                Assert.True(state.MotiveData[(int)VMMotive.Bladder] >= 80);
                Assert.Equal(0, state.MotiveData[(int)VMMotive.SleepState]);
            }
        }

        [Fact]
        public void ShiftProfile_KeepsBetterSkills_AndTheFriendshipWithThePlayerFirst()
        {
            VMEntityPersistRelationshipMarshal[] friends =
            [
                new() { Target = 60, Values = [90, 90] },
                new() { Target = 61, Values = [90, 90] },
                new() { Target = 4, Values = [70, 65] },
            ];
            var state = new VMNetAvatarPersistState { PersistID = 50, MotiveData = new short[16], MechanicalSkill = 900, Relationships = friends };

            JobLotPolicy.ApplyShiftProfile(state, JobLotPolicy.JOB_ID_ROBOT_FACTORY, 1, [4], []);

            Assert.Equal(900, state.MechanicalSkill);
            Assert.Equal(1, JobLotPolicy.CountFriends(state.Relationships));
            Assert.Equal(65, state.Relationships.Single(r => r.Target == 4).Values[1]);
            Assert.Equal(90, friends[0].Values[1]); // the originals are not touched
        }
    }
}
