using FSO.Server.Servers.Lot.Domain;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class NpcAutonomyRulesTests
    {
        [Theory]
        [InlineData("Greet/Handshake", true)]
        [InlineData("Nice/Compliment", true)]
        [InlineData("Nice/Hug", true)]
        [InlineData("Play/Joke", true)]
        [InlineData("Play/Juggle", true)]
        [InlineData("Nice/Talk To", false)]
        [InlineData("Wave", false)]
        [InlineData("Fight", false)]
        [InlineData("Slap", false)]
        public void SocialWhitelist_AllowsQuickFriendlyOnly(string interactionName, bool expected)
        {
            Assert.Equal(expected, NpcAutonomyBrain.IsFriendlySocialWhitelisted(interactionName));
        }

        [Theory]
        [InlineData("view", true)]
        [InlineData("look at painting", true)]
        [InlineData("admire", true)]
        [InlineData("examine", true)]
        [InlineData("play", false)]
        [InlineData("sit", false)]
        [InlineData("read a book", false)]
        [InlineData("make lunch/group meal", false)]
        public void PassiveDecorDetection_ClassifiesViewVerbs(string normalizedName, bool expected)
        {
            Assert.Equal(expected, NpcAutonomyBrain.IsPassiveDecorInteraction(normalizedName));
        }

        [Theory]
        [InlineData("sleep", false, true)]
        [InlineData("sleep", true, false)]
        [InlineData("nap", false, true)]
        [InlineData("nap", true, false)]
        [InlineData("take shower", false, true)]
        [InlineData("take shower", true, false)]
        [InlineData("take a bath", false, true)]
        [InlineData("take a bath", true, false)]
        [InlineData("relax", false, true)]
        [InlineData("relax", true, false)]
        [InlineData("sell", false, true)]
        [InlineData("sell", true, true)]
        [InlineData("restock", true, true)]
        [InlineData("have maid", true, true)]
        [InlineData("force break", true, true)]
        [InlineData("dispose", true, true)]
        public void ResidentVsVisitorPermissions_OnResidentialLot(string normName, bool isResident, bool expectedDisallowed)
        {
            bool disallowed = NpcAutonomyBrain.IsDisallowedAutonomousInteraction(
                normName,
                avatarEnergy: 50,
                isPlayerFreeWill: false,
                isResidentialLot: true,
                isLotResident: isResident);
            Assert.Equal(expectedDisallowed, disallowed);
        }

        [Theory]
        [InlineData(21, false, false)]
        [InlineData(22, true, false)]
        [InlineData(23, true, true)]
        [InlineData(0, true, true)]
        [InlineData(6, true, true)]
        [InlineData(7, true, false)]
        [InlineData(8, false, false)]
        public void ResidentialSchedules_QuietHoursAndLateNight(int hour, bool expectedQuiet, bool expectedLateNight)
        {
            Assert.Equal(expectedQuiet, LotNpcManager.IsResidentialQuietHours(hour));
            Assert.Equal(expectedLateNight, LotNpcManager.IsResidentialLateNight(hour));
        }

        [Fact]
        public void ResidentCareMultiplier_BoostsBedsAtNightAndShowersWhenDirty()
        {
            Assert.Equal(2.1f, NpcAutonomyBrain.GetResidentCareMultiplier(20, 80, isBed: true, isShowerOrTub: false, isResidentialLot: true, currentHour: 23));
            Assert.Equal(1.45f, NpcAutonomyBrain.GetResidentCareMultiplier(60, 80, isBed: true, isShowerOrTub: false, isResidentialLot: true, currentHour: 23));
            Assert.Equal(1.8f, NpcAutonomyBrain.GetResidentCareMultiplier(10, 80, isBed: true, isShowerOrTub: false, isResidentialLot: false, currentHour: 13));
            Assert.Equal(1.8f, NpcAutonomyBrain.GetResidentCareMultiplier(80, 10, isBed: false, isShowerOrTub: true, isResidentialLot: true, currentHour: 13));
            Assert.Equal(1.0f, NpcAutonomyBrain.GetResidentCareMultiplier(80, 80, isBed: false, isShowerOrTub: false, isResidentialLot: true, currentHour: 13));
        }

        [Theory]
        [InlineData("Make Lunch/Group Meal: $40", true, true, true, 1.55f)]
        [InlineData("Quick Meal", true, true, true, 0.72f)]
        [InlineData("Snack", true, true, true, 0.72f)]
        [InlineData("Make Lunch/Group Meal: $40", true, false, true, 1.0f)]
        [InlineData("Make Lunch/Group Meal: $40", true, true, false, 1.0f)]
        [InlineData("Make Lunch/Group Meal: $40", false, true, true, 1.0f)]
        public void GroupMealMultiplier_BoostsResidentsWithCompanyOnly(
            string rawName,
            bool isFoodObj,
            bool isResident,
            bool hasOtherSims,
            float expected)
        {
            float actual = NpcAutonomyBrain.GetResidentGroupMealMultiplierForName(
                rawName, isFoodObj, isResident, hasOtherSims);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void NormalizeInteractionName_StripsCategoryAndIndex()
        {
            Assert.Equal("group meal: $40", NpcAutonomyBrain.NormalizeInteractionName("Make Lunch/Group Meal: $40;1"));
            Assert.Equal(string.Empty, NpcAutonomyBrain.NormalizeInteractionName("   "));
        }
    }
}
