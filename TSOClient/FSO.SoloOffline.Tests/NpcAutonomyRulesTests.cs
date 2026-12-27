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

        // Names taken from the real pie menus of the game objects.
        [Theory]
        [InlineData("Services/Order Pizza ($50)", true)]
        [InlineData("Order Drink/SimCity Soda ($10)", true)]
        [InlineData("Buy Snack $5", true)]
        [InlineData("Have a Soda $5", true)]
        [InlineData("Vibrate $20", true)]
        [InlineData("Carve - $50", true)]
        [InlineData("Play: $0", false)]
        [InlineData("Make Lunch/Quick Meal: $10", false)]
        [InlineData("Make Lunch/Regular: $10", false)]
        [InlineData("Make Lunch/Single Meal: $10", false)]
        [InlineData("Make Lunch/Group Meal: $40;1", false)]
        [InlineData("Grill Burgers ($80)", false)]
        [InlineData("Sit", false)]
        public void PlayerFreeWill_NeverSpendsOnPaidExtras_ButStillCooks(string rawName, bool expectedDisallowed)
        {
            string norm = NpcAutonomyBrain.NormalizeInteractionName(rawName);
            Assert.Equal(expectedDisallowed, NpcAutonomyBrain.IsDisallowedAutonomousInteraction(
                norm, avatarEnergy: 50, isPlayerFreeWill: true, isResidentialLot: true));
            // NPC neighbors keep their previous behavior.
            Assert.False(NpcAutonomyBrain.IsDisallowedAutonomousInteraction(
                norm, avatarEnergy: 50, isPlayerFreeWill: false, isResidentialLot: true));
        }

        [Fact]
        public void NormalizeInteractionName_StripsCategoryAndIndex()
        {
            Assert.Equal("group meal: $40", NpcAutonomyBrain.NormalizeInteractionName("Make Lunch/Group Meal: $40;1"));
            Assert.Equal(string.Empty, NpcAutonomyBrain.NormalizeInteractionName("   "));
        }

        [Fact]
        public void PlayerSurvivalPriorityMultiplier_HeavilyFavorsUrgentNeedsOverLeisure()
        {
            // Critical bladder (-65): toilet gets 24x, computer/skill gets 0.06x.
            Assert.Equal(24.0f, NpcAutonomyBrain.GetPlayerSurvivalPriorityMultiplier(
                bladder: -65, hunger: 40, energy: 40, hygiene: 40,
                helpsBladder: true, helpsHunger: false, helpsEnergy: false, helpsHygiene: false, isLeisureOrSkill: false));
            Assert.Equal(0.06f, NpcAutonomyBrain.GetPlayerSurvivalPriorityMultiplier(
                bladder: -65, hunger: 40, energy: 40, hygiene: 40,
                helpsBladder: false, helpsHunger: false, helpsEnergy: false, helpsHygiene: false, isLeisureOrSkill: true));

            // Low hunger (-35): food gets 10x, leisure/skill gets 0.20x.
            Assert.Equal(10.0f, NpcAutonomyBrain.GetPlayerSurvivalPriorityMultiplier(
                bladder: 40, hunger: -35, energy: 40, hygiene: 40,
                helpsBladder: false, helpsHunger: true, helpsEnergy: false, helpsHygiene: false, isLeisureOrSkill: false));
            Assert.Equal(0.20f, NpcAutonomyBrain.GetPlayerSurvivalPriorityMultiplier(
                bladder: 40, hunger: -35, energy: 40, hygiene: 40,
                helpsBladder: false, helpsHunger: false, helpsEnergy: false, helpsHygiene: false, isLeisureOrSkill: true));

            // Healthy needs stay at 1.0x.
            Assert.Equal(1.0f, NpcAutonomyBrain.GetPlayerSurvivalPriorityMultiplier(
                bladder: 80, hunger: 80, energy: 80, hygiene: 80,
                helpsBladder: false, helpsHunger: false, helpsEnergy: false, helpsHygiene: false, isLeisureOrSkill: true));
        }

        [Fact]
        public void ShouldCancelPlayerFreeWillAction_ProtectsManualOrdersAndCancelsStaleAutoActions()
        {
            // Manual player orders are NEVER cancelled, even with critical motives.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: false, elapsedSimTicks: 5000, isLeisureOrSkillAction: true,
                bladder: -95, hunger: -95, energy: -95, hygiene: -95, fun: 100,
                currentlyAddressingUrgentNeed: false, out _));

            // Short dwell (< 180 ticks) does not thrash.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 120, isLeisureOrSkillAction: true,
                bladder: -80, hunger: 50, energy: 50, hygiene: 50, fun: 95,
                currentlyAddressingUrgentNeed: false, out _));

            // Never interrupt an auto action that is already solving the urgent need.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 400, isLeisureOrSkillAction: false,
                bladder: -80, hunger: 50, energy: 50, hygiene: 50, fun: 20,
                currentlyAddressingUrgentNeed: true, out _));

            // Urgent vital need interrupts unrelated auto action.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 240, isLeisureOrSkillAction: true,
                bladder: -35, hunger: 40, energy: 40, hygiene: 40, fun: 30,
                currentlyAddressingUrgentNeed: false, out string urgentReason));
            Assert.Equal("urgent_vital_need", urgentReason);

            // Fun full interrupts leisure/skill auto action after 300 ticks.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 320, isLeisureOrSkillAction: true,
                bladder: 20, hunger: 20, energy: 20, hygiene: 20, fun: 90,
                currentlyAddressingUrgentNeed: false, out string funReason));
            Assert.Equal("fun_full", funReason);

            // Overstayed leisure/skill auto action with mild low need (< -10) after 900 ticks.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 950, isLeisureOrSkillAction: true,
                bladder: -15, hunger: 40, energy: 40, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: false, out string overstayReason));
            Assert.Equal("overstayed_with_low_need", overstayReason);
        }

        [Fact]
        public void ShouldCancelPlayerFreeWillAction_BedWakeup_WakesAtFullEnergyOrEmergencyAndProtectsManualSleep()
        {
            // Auto sleep wakes at Energy >= 95.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 400, isLeisureOrSkillAction: false,
                bladder: 40, hunger: 40, energy: 95, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: false, out string fullEnergyReason,
                isSleepingOrBedAction: true));
            Assert.Equal("energy_full", fullEnergyReason);

            // Auto sleep wakes on severe bladder emergency when Energy >= 35.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 300, isLeisureOrSkillAction: false,
                bladder: -65, hunger: 40, energy: 35, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out string emergencyBladderReason,
                isSleepingOrBedAction: true));
            Assert.Equal("sleep_vital_emergency", emergencyBladderReason);

            // Auto sleep wakes on severe hunger emergency when Energy >= 35.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 300, isLeisureOrSkillAction: false,
                bladder: 40, hunger: -70, energy: 50, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out string emergencyHungerReason,
                isSleepingOrBedAction: true));
            Assert.Equal("sleep_vital_emergency", emergencyHungerReason);

            // Auto sleep stays asleep when Energy < 35 even with low bladder.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 300, isLeisureOrSkillAction: false,
                bladder: -65, hunger: 40, energy: 20, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out _,
                isSleepingOrBedAction: true));

            // Manual sleep is NEVER woken by PlayerFreeWill.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: false, elapsedSimTicks: 5000, isLeisureOrSkillAction: false,
                bladder: -95, hunger: -95, energy: 100, hygiene: -95, fun: 100,
                currentlyAddressingUrgentNeed: false, out _,
                isSleepingOrBedAction: true));
        }

        [Fact]
        public void ShouldCancelPlayerFreeWillAction_HotTubAndRelaxation_ExitsWhenFullOrUrgentAndProtectsManual()
        {
            // Auto hot tub / sofa exits when Fun >= 85 && Comfort >= 85 after 300 ticks.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 300, isLeisureOrSkillAction: true,
                bladder: 40, hunger: 40, energy: 40, hygiene: 40, fun: 85,
                currentlyAddressingUrgentNeed: false, out string relaxFullReason,
                isStickyRelaxationAction: true, comfort: 85));
            Assert.Equal("relax_motives_full", relaxFullReason);

            // Auto hot tub / sofa exits after 900 ticks when Hygiene >= 80.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 900, isLeisureOrSkillAction: true,
                bladder: 40, hunger: 40, energy: 40, hygiene: 80, fun: 50,
                currentlyAddressingUrgentNeed: false, out string relaxOverstayReason,
                isStickyRelaxationAction: true, comfort: 50));
            Assert.Equal("relax_overstayed", relaxOverstayReason);

            // Urgent vital need exits hot tub / sofa even if currentlyAddressingUrgentNeed were true.
            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 240, isLeisureOrSkillAction: true,
                bladder: -35, hunger: 40, energy: 40, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out string relaxUrgentReason,
                isStickyRelaxationAction: true, comfort: 40));
            Assert.Equal("urgent_vital_need", relaxUrgentReason);

            // Manual hot tub / sofa is NEVER cancelled by PlayerFreeWill.
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: false, elapsedSimTicks: 5000, isLeisureOrSkillAction: true,
                bladder: -95, hunger: -95, energy: -95, hygiene: 100, fun: 100,
                currentlyAddressingUrgentNeed: false, out _,
                isStickyRelaxationAction: true, comfort: 100));
        }
    }
}
