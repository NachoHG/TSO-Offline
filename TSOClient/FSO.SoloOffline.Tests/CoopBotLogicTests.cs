using FSO.Server.Servers.Lot.Domain;
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.EODs.Utils;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class CoopBotLogicTests
    {
        // --- Paper Chase / Code Cracker Mastermind Solver ---

        [Theory]
        [InlineData(1, 1, 1, 1, 1, 1, 3)]
        [InlineData(1, 2, 3, 1, 2, 3, 3)]
        [InlineData(1, 2, 3, 3, 2, 1, 1)]
        [InlineData(1, 2, 3, 2, 3, 1, 0)]
        [InlineData(2, 2, 1, 2, 3, 1, 2)]
        public void PaperChaseSolver_CountExactMatches(
            short s0, short s1, short s2,
            short g0, short g1, short g2,
            int expected)
        {
            Assert.Equal(expected, PaperChaseBotSolver.CountExactMatches((s0, s1, s2), (g0, g1, g2)));
        }

        [Fact]
        public void PaperChaseSolver_ConvergesForAll27Secrets_Within5Guesses()
        {
            for (short a = 1; a <= 3; a++)
            {
                for (short b = 1; b <= 3; b++)
                {
                    for (short c = 1; c <= 3; c++)
                    {
                        var secret = (a, b, c);
                        var solver = new PaperChaseBotSolver();
                        Assert.Equal(27, solver.CandidateCount);

                        bool solved = false;
                        for (int turn = 1; turn <= 5; turn++)
                        {
                            var guess = solver.ChooseBestTriple(null, null, null);
                            Assert.InRange(guess.a, (short)1, (short)3);
                            Assert.InRange(guess.b, (short)1, (short)3);
                            Assert.InRange(guess.c, (short)1, (short)3);

                            int matches = PaperChaseBotSolver.CountExactMatches(secret, guess);
                            if (matches == 3)
                            {
                                solved = true;
                                break;
                            }

                            solver.ApplyFeedback(guess.a, guess.b, guess.c, matches);
                            Assert.InRange(solver.CandidateCount, 1, 26);
                        }

                        Assert.True(solved, $"Solver failed to crack secret ({a},{b},{c}) within 5 guesses.");
                    }
                }
            }
        }

        [Fact]
        public void PaperChaseSolver_CoordinatesWithHumanPick_AndRecoversFromContradiction()
        {
            var solver = new PaperChaseBotSolver();
            solver.ApplyFeedback(1, 1, 1, 1);
            solver.ApplyFeedback(2, 2, 2, 1);
            solver.ApplyFeedback(3, 2, 1, 3);
            Assert.Equal(1, solver.CandidateCount);

            // Exact match when human picks compatible letter.
            Assert.Equal((short)2, solver.ChooseLetterForSlot(1, known0: 3, known1: null, known2: null));
            Assert.Equal((short)1, solver.ChooseLetterForSlot(2, known0: 3, known1: 2, known2: null));

            // Incompatible human pick must never throw or return out-of-range letters.
            short fallback = solver.ChooseLetterForSlot(1, known0: 1, known1: null, known2: null);
            Assert.InRange(fallback, (short)1, (short)3);

            // Contradictory clue resets cleanly to 27 candidates.
            solver.ApplyFeedback(3, 2, 1, 0);
            Assert.Equal(27, solver.CandidateCount);
        }

        // --- Pizza Maker Compatible Card Selector ---

        [Fact]
        public void PizzaSelector_EvaluatePizzaResult_CoversAll7Outcomes()
        {
            // Burned (1)
            Assert.Equal(1, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Pepperoni, VMEODIngredientSize.Small)));

            // Small base (2), Medium base (3), Large base (4)
            Assert.Equal(2, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Large)));

            Assert.Equal(3, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Medium),
                null));

            Assert.Equal(4, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Anchovies, VMEODIngredientSize.Small)));

            // Small bonus (5), Medium bonus (6), Large bonus (7)
            Assert.Equal(5, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Small),
                new(VMEODIngredientType.Pepperoni, VMEODIngredientSize.Small)));

            Assert.Equal(6, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Medium),
                new(VMEODIngredientType.Mushrooms, VMEODIngredientSize.Medium)));

            Assert.Equal(7, PizzaMakerBotSelector.EvaluatePizzaResult(
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Sauce, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Cheese, VMEODIngredientSize.Large),
                new(VMEODIngredientType.Anchovies, VMEODIngredientSize.Large)));
        }

        [Fact]
        public void PizzaSelector_PrefersLargeBonusWithHumanCard()
        {
            var hands = new[]
            {
                null, // human already contributed
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Sauce, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Cheese, VMEODIngredientSize.Small),
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Sauce, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Cheese, VMEODIngredientSize.Medium),
                    new(VMEODIngredientType.Cheese, VMEODIngredientSize.Large),
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Pepperoni, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Medium),
                    new(VMEODIngredientType.Sauce, VMEODIngredientSize.Small),
                },
            };
            var contributed = new VMEODIngredientCard[]
            {
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                null, null, null
            };
            var isBot = new[] { false, true, true, true };

            var picks = PizzaMakerBotSelector.ChooseBotCardIndices(hands, contributed, isBot);

            Assert.Equal(-1, picks[0]);
            Assert.Equal(1, picks[1]); // Large Sauce
            Assert.Equal(2, picks[2]); // Large Cheese
            Assert.Equal(0, picks[3]); // Large Pepperoni (bonus)
            Assert.Equal(7, PizzaMakerBotSelector.EvaluatePizzaResult(
                contributed[0], hands[1][picks[1]], hands[2][picks[2]], hands[3][picks[3]]));
        }

        [Fact]
        public void PizzaSelector_RescuesWithBotTrioWhenHumanPlaysMismatch_AndHandlesBurnedPreservation()
        {
            var hands = new[]
            {
                null,
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Medium),
                    new(VMEODIngredientType.Sauce, VMEODIngredientSize.Small),
                    null
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Cheese, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Sauce, VMEODIngredientSize.Medium),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Cheese, VMEODIngredientSize.Medium),
                    new(VMEODIngredientType.Anchovies, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Pepperoni, VMEODIngredientSize.Large),
                },
            };
            var contributed = new VMEODIngredientCard[]
            {
                new(VMEODIngredientType.Anchovies, VMEODIngredientSize.Large), // incompatible with bots' medium set
                null, null, null
            };
            var isBot = new[] { false, true, true, true };

            var picks = PizzaMakerBotSelector.ChooseBotCardIndices(hands, contributed, isBot);
            Assert.Equal(3, PizzaMakerBotSelector.EvaluatePizzaResult(
                contributed[0], hands[1][picks[1]], hands[2][picks[2]], hands[3][picks[3]]));

            // Empty/null hands must not throw.
            var emptyPicks = PizzaMakerBotSelector.ChooseBotCardIndices(
                new VMEODIngredientCard[][] { null, new VMEODIngredientCard[3], new VMEODIngredientCard[3], new VMEODIngredientCard[3] },
                new VMEODIngredientCard[4],
                new[] { false, true, true, true });
            Assert.Equal(new[] { -1, -1, -1, -1 }, emptyPicks);

            // When forced to burn, bots spend Small non-bonus cards and keep Large/Bonus cards.
            var burnHands = new[]
            {
                null,
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Pepperoni, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                    new(VMEODIngredientType.Mushrooms, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                },
                new VMEODIngredientCard[]
                {
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Anchovies, VMEODIngredientSize.Large),
                    new(VMEODIngredientType.Dough, VMEODIngredientSize.Small),
                },
            };
            var burnContrib = new VMEODIngredientCard[]
            {
                new(VMEODIngredientType.Dough, VMEODIngredientSize.Medium),
                null, null, null
            };
            var burnPicks = PizzaMakerBotSelector.ChooseBotCardIndices(burnHands, burnContrib, isBot);
            Assert.Equal(1, burnPicks[1]); // Small Dough
            Assert.Equal(0, burnPicks[2]); // Small Dough
            Assert.Equal(2, burnPicks[3]); // Small Dough
        }

        // --- Activity Mirroring & Station Cleanup Rules ---

        [Theory]
        [InlineData(0x9FB223CEu, "", "", 0, nameof(CoopStationCategory.Easel), true)]
        [InlineData(0x4DDF498Cu, "", "", 0, nameof(CoopStationCategory.GnomeWorkbench), true)]
        [InlineData(0xF77D1200u, "", "", 0, nameof(CoopStationCategory.Typewriter), true)]
        [InlineData(0x76BA6BA8u, "", "", 0, nameof(CoopStationCategory.Chalkboard), true)]
        [InlineData(0xF662FBB4u, "", "", 0, nameof(CoopStationCategory.ChemistrySet), true)]
        [InlineData(0xAD0B9DD6u, "", "", 0, nameof(CoopStationCategory.CanningStation), true)]
        [InlineData(0xB65D7564u, "", "", 0, nameof(CoopStationCategory.Telemarketing), true)]
        [InlineData(0x2355AF84u, "", "", 0, nameof(CoopStationCategory.Pinata), true)]
        [InlineData(0x11111111u, "", "chess table", 16, nameof(CoopStationCategory.SkillLogic), false)]
        [InlineData(0x22222222u, "", "treadmill", 4, nameof(CoopStationCategory.SkillBody), false)]
        [InlineData(0x33333333u, "", "decorative lamp", 0, nameof(CoopStationCategory.None), false)]
        public void ClassifyCoopStation_IdentifiesPayoutAndSkillStations(
            uint guid,
            string semiGlobal,
            string text,
            ushort skillFlags,
            string expectedCatName,
            bool expectedPayout)
        {
            var cat = NpcAutonomyBrain.ClassifyCoopStation(guid, semiGlobal, text, skillFlags);
            Assert.Equal(expectedCatName, cat.ToString());
            Assert.Equal(expectedPayout, NpcAutonomyBrain.IsPayoutWorkStation(cat));
        }

        [Fact]
        public void ActivityMirroringMultiplier_RespectsGuardsAndMatchStrength()
        {
            // Exact GUID match
            Assert.Equal(12.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, false, false, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "paint"));

            // Same category match (different GUID)
            Assert.Equal(6.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, false, false, 0x1111u, CoopStationCategory.SkillLogic, 0x2222u, CoopStationCategory.SkillLogic, "play chess"));

            // Disabled / FreeWill / UrgentNeed / Passive / Cleanup -> 1.0f
            Assert.Equal(1.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                false, false, false, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "paint"));
            Assert.Equal(1.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, true, false, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "paint"));
            Assert.Equal(1.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, false, true, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "paint"));
            Assert.Equal(1.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, false, false, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "view"));
            Assert.Equal(1.0f, NpcAutonomyBrain.GetActivityMirroringMultiplier(
                true, false, false, 0x9FB223CEu, CoopStationCategory.Easel, 0x9FB223CEu, CoopStationCategory.Easel, "sell painting"));
        }

        [Fact]
        public void StationCleanupGuards_NeverTouchHumanOwnedOrLowBudgetNonSell()
        {
            Assert.True(NpcAutonomyBrain.CanBotCleanStation(
                enableCoopBots: true, stationLeaderId: 10, botPersistId: 50, recordedOwnerBotId: 50,
                isHumanOwnedStation: false, isProtectedHumanObject: false, isOccupied: false, isBroken: false,
                botBudget: 6000, isSellAction: false));

            // Selling is allowed even if budget temporarily dipped below 5000 (it adds money!).
            Assert.True(NpcAutonomyBrain.CanBotCleanStation(
                true, 10, 50, 50, false, false, false, false, botBudget: 1000, isSellAction: true));

            // Non-sell cleanup is blocked when budget < 5000.
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(
                true, 10, 50, 50, false, false, false, false, botBudget: 1000, isSellAction: false));

            // Human-owned, protected, other bot's, occupied, broken, or disabled -> blocked!
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(true, 10, 50, 50, isHumanOwnedStation: true, false, false, false, 6000, true));
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(true, 10, 50, 50, false, isProtectedHumanObject: true, false, false, 6000, true));
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(true, 10, 50, recordedOwnerBotId: 99, false, false, false, false, 6000, true));
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(true, 10, 50, 50, false, false, isOccupied: true, false, 6000, true));
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(true, 10, 50, 50, false, false, false, isBroken: true, 6000, true));
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(false, 10, 50, 50, false, false, false, false, 6000, true));
        }

        [Theory]
        [InlineData("Sell", 100)]
        [InlineData("Sell Painting;1", 100)]
        [InlineData("Clear", 60)]
        [InlineData("Clean Up", 60)]
        [InlineData("Scrap Gnome", 60)]
        [InlineData("Dispose", 60)]
        [InlineData("Paint", 0)]
        [InlineData("Make Gnome", 0)]
        [InlineData("Delete", 0)]
        [InlineData("Restock", 0)]
        public void ScoreBotStationCleanupInteraction_PrioritizesSellOverClearAndRejectsWork(string rawName, int expected)
        {
            Assert.Equal(expected, NpcAutonomyBrain.ScoreBotStationCleanupInteraction(rawName));
        }

        // --- Phase 3C-2: 2-Person Maze Helper ---

        [Fact]
        public void MazeBotHelper_BuildGuideMessage_EncodesSegmentsAndHandlesEdgeCases()
        {
            Assert.Null(MazeBotHelper.BuildGuideMessage(null));
            Assert.Null(MazeBotHelper.BuildGuideMessage(new AbstractMazeCellCardinalDirections[0]));

            Assert.Equal(
                "Laberinto: 1 paso al Sur para salir.",
                MazeBotHelper.BuildGuideMessage(new[] { AbstractMazeCellCardinalDirections.South }));

            var path = new[]
            {
                AbstractMazeCellCardinalDirections.North,
                AbstractMazeCellCardinalDirections.North,
                AbstractMazeCellCardinalDirections.North,
                AbstractMazeCellCardinalDirections.East,
                AbstractMazeCellCardinalDirections.East,
                AbstractMazeCellCardinalDirections.South,
                AbstractMazeCellCardinalDirections.West,
            };
            Assert.Equal(
                "Laberinto: Norte 3, Este 2, Sur 1 (quedan 7 pasos)",
                MazeBotHelper.BuildGuideMessage(path, maxSegments: 3));
        }

        [Theory]
        [InlineData("n", nameof(AbstractMazeCellCardinalDirections.North), true)]
        [InlineData("Norte!", nameof(AbstractMazeCellCardinalDirections.North), true)]
        [InlineData("north", nameof(AbstractMazeCellCardinalDirections.North), true)]
        [InlineData("sur", nameof(AbstractMazeCellCardinalDirections.South), true)]
        [InlineData("south", nameof(AbstractMazeCellCardinalDirections.South), true)]
        [InlineData("este", nameof(AbstractMazeCellCardinalDirections.East), true)]
        [InlineData("east", nameof(AbstractMazeCellCardinalDirections.East), true)]
        [InlineData("oeste", nameof(AbstractMazeCellCardinalDirections.West), true)]
        [InlineData("w", nameof(AbstractMazeCellCardinalDirections.West), true)]
        [InlineData("left", nameof(AbstractMazeCellCardinalDirections.West), true)]
        [InlineData("hola amigo como estas", "", false)]
        [InlineData("", "", false)]
        public void MazeBotHelper_TryParseDirectionCommand_ParsesValidTokensAndIgnoresChat(
            string input,
            string expectedDirName,
            bool expectedOk)
        {
            bool ok = MazeBotHelper.TryParseDirectionCommand(input, out var dir);
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
                Assert.Equal(expectedDirName, dir.ToString());
        }

        [Fact]
        public void MazeBotHelper_ChooseNextCharismaStep_PrefersHumanCommandThenPath()
        {
            var path = new[] { AbstractMazeCellCardinalDirections.East, AbstractMazeCellCardinalDirections.North };
            Assert.Equal(AbstractMazeCellCardinalDirections.East, MazeBotHelper.ChooseNextCharismaStep(path, null));
            Assert.Equal(AbstractMazeCellCardinalDirections.South, MazeBotHelper.ChooseNextCharismaStep(path, AbstractMazeCellCardinalDirections.South));
            Assert.Null(MazeBotHelper.ChooseNextCharismaStep(new AbstractMazeCellCardinalDirections[0], null));
        }

        [Fact]
        public void MazeBotHelper_ShouldAutoStepAndFeedback_RespectsManualOverridePause()
        {
            // Pending manual command always blocks auto-step.
            Assert.False(MazeBotHelper.ShouldAutoStep(500, nextAutoMoveTick: 100, autoResumeTick: 100, hasPendingManualCommand: true));
            // Pause window after manual command blocks auto-step until autoResumeTick.
            Assert.False(MazeBotHelper.ShouldAutoStep(150, nextAutoMoveTick: 100, autoResumeTick: 280, hasPendingManualCommand: false));
            // Once both timers have elapsed, auto-step resumes.
            Assert.True(MazeBotHelper.ShouldAutoStep(280, nextAutoMoveTick: 280, autoResumeTick: 280, hasPendingManualCommand: false));

            Assert.Equal("Voy al Norte.", MazeBotHelper.BuildCharismaFeedbackMessage(AbstractMazeCellCardinalDirections.North, moved: true));
            Assert.Equal("Voy al Norte (quedan 9 pasos).", MazeBotHelper.BuildCharismaFeedbackMessage(AbstractMazeCellCardinalDirections.North, moved: true, remainingSteps: 9));
            Assert.Equal("Voy al Norte (queda 1 paso).", MazeBotHelper.BuildCharismaFeedbackMessage(AbstractMazeCellCardinalDirections.North, moved: true, remainingSteps: 1));
            Assert.Equal("¡Pared al Oeste!", MazeBotHelper.BuildCharismaFeedbackMessage(AbstractMazeCellCardinalDirections.West, moved: false));
        }

        [Fact]
        public void CoopBotCoordinator_RouteStallAndSlotDedup_EliminatesBandChurn()
        {
            // Bot still walking across the lot at 1200 ticks (moved at 1180) must NOT be cancelled.
            Assert.False(CoopBotCoordinator.IsRouteStalled(simTick: 1200, dispatchTick: 0, lastMovedTick: 1180));
            // Bot stationary for >= 450 ticks IS stalled.
            Assert.True(CoopBotCoordinator.IsRouteStalled(simTick: 600, dispatchTick: 100, lastMovedTick: 150));
            // Safety ceiling at 2400 ticks cancels even if oscillating.
            Assert.True(CoopBotCoordinator.IsRouteStalled(simTick: 2400, dispatchTick: 0, lastMovedTick: 2390));

            // Shared-leader tables hard-exclude already claimed interaction IDs.
            Assert.True(CoopBotCoordinator.ShouldSkipSlotCandidate(dedupByInteractionId: true, slotIdClaimed: true, slotOccupied: false));
            Assert.False(CoopBotCoordinator.ShouldSkipSlotCandidate(dedupByInteractionId: false, slotIdClaimed: true, slotOccupied: false));
            Assert.True(CoopBotCoordinator.ShouldSkipSlotCandidate(dedupByInteractionId: false, slotIdClaimed: false, slotOccupied: true));
        }

        [Theory]
        [InlineData(2, 500, 0, false, false)]  // attempts left: just try again
        [InlineData(3, 10, 0, false, true)]    // last attempt has just failed: wait a moment
        [InlineData(3, 150, 0, true, true)]    // still not there after 5 s: replace
        [InlineData(3, 150, 3, false, true)]   // too many replacements: the station is the problem, wait 30 s
        [InlineData(4, 900, 3, false, false)]  // ... and then try again
        public void CoopBotCoordinator_RouteAttemptsLimit(int attempts, long ticksSince, int replacements, bool replace, bool coolingDown)
        {
            Assert.Equal(replace, CoopBotCoordinator.ShouldReplaceUnroutableBot(attempts, ticksSince, replacements));
            Assert.Equal(coolingDown, CoopBotCoordinator.IsRouteCoolingDown(attempts, ticksSince));
        }

        // --- Phase 3C-2: Band / Jam Session Helper ---

        [Theory]
        [InlineData(0, -1)] // Buzz
        [InlineData(1, 0)]  // Trumpet Do
        [InlineData(2, 0)]  // Trumpet Re
        [InlineData(3, 1)]  // Drums Mi
        [InlineData(4, 1)]  // Drums Fa
        [InlineData(5, 2)]  // Guitar So
        [InlineData(6, 2)]  // Guitar La
        [InlineData(7, 3)]  // Keyboard Ti
        [InlineData(8, 3)]  // Keyboard Doh
        [InlineData(9, -1)] // Invalid
        public void BandBotHelper_GetInstrumentSlotForNote_MapsValidNotesAndRejectsBuzz(byte note, int expectedSlot)
        {
            Assert.Equal(expectedSlot, BandBotHelper.GetInstrumentSlotForNote(note));
        }

        [Fact]
        public void BandBotHelper_TrySelectBotNote_VoteCopy_AndSpeedLock()
        {
            Assert.True(BandBotHelper.TrySelectBotNote(1, 4, out byte played));
            Assert.Equal((byte)4, played);
            Assert.False(BandBotHelper.TrySelectBotNote(2, 4, out _));
            Assert.False(BandBotHelper.TrySelectBotNote(0, 0, out _)); // Never plays Buzz
            Assert.False(BandBotHelper.TrySelectBotNote(0, null, out _));

            // Bots must wait until the human votes, then mirror RockOn / SellOut.
            Assert.False(BandBotHelper.TryChooseBotVote(null, out _));
            Assert.True(BandBotHelper.TryChooseBotVote(true, out bool rockOn));
            Assert.True(rockOn);
            Assert.True(BandBotHelper.TryChooseBotVote(false, out bool sellOut));
            Assert.False(sellOut);

            // Speed lock applies ONLY in SoloOffline + EnableCoopBots + active Band session.
            Assert.True(BandBotHelper.ShouldLockSpeedToNormal(true, true, true));
            Assert.False(BandBotHelper.ShouldLockSpeedToNormal(false, true, true));
            Assert.False(BandBotHelper.ShouldLockSpeedToNormal(true, false, true));
            Assert.False(BandBotHelper.ShouldLockSpeedToNormal(true, true, false));
        }

        // --- Phase 3C-2: Nightclub JobLot Helper ---

        [Theory]
        [InlineData(4, 5)]
        [InlineData(5, 4)]
        [InlineData(1, 0)]
        [InlineData(0, 0)]
        public void NightclubBotHelper_GetPartnerJobId_PairsDJAndDancer(short humanJob, short expectedPartner)
        {
            Assert.Equal(expectedPartner, NightclubBotHelper.GetPartnerJobId(humanJob));
        }

        [Fact]
        public void NightclubBotHelper_DJConvergesAndVariesForFreshness()
        {
            Assert.Equal("000", NightclubBotHelper.EncodeDJTarget(0));
            Assert.Equal("333", NightclubBotHelper.EncodeDJTarget(63));
            Assert.Equal("123", NightclubBotHelper.EncodeDJTarget(1 * 16 + 2 * 4 + 3));

            string[] current = { "000", "000", "000", "000" };
            int[] winning = { 1 * 16 + 2 * 4 + 3, 0, 0, 0 }; // "123", "000", "000", "000"

            // Step-by-step convergence for category 0.
            Assert.True(NightclubBotHelper.TryChooseNextDJButton(current, winning, varyForFreshness: false, 0, out string p1));
            Assert.Equal("001", p1);
            current[0] = "100";

            Assert.True(NightclubBotHelper.TryChooseNextDJButton(current, winning, varyForFreshness: false, 0, out string p2));
            Assert.Equal("012", p2);
            current[0] = "120";

            Assert.True(NightclubBotHelper.TryChooseNextDJButton(current, winning, varyForFreshness: false, 0, out string p3));
            Assert.Equal("023", p3);
            current[0] = "123";

            // Already matched -> false when not varying, nudges last digit when varying.
            Assert.False(NightclubBotHelper.TryChooseNextDJButton(current, winning, varyForFreshness: false, 0, out _));
            Assert.True(NightclubBotHelper.TryChooseNextDJButton(current, winning, varyForFreshness: true, 0, out string vary));
            Assert.Equal("020", vary);
        }

        [Fact]
        public void NightclubBotHelper_DancerPrioritizesMissingAndEncodesOffset()
        {
            int[] winning = { 0, 12, 23 };
            int[] correct = { 1, 0, 0 };

            Assert.True(NightclubBotHelper.ChooseNextDanceButton(winning, correct, lastDancePattern: 12, out int p1, out string cmd1));
            Assert.Equal(23, p1);
            Assert.Equal("25", cmd1);

            correct = new[] { 1, 1, 1 };
            Assert.True(NightclubBotHelper.ChooseNextDanceButton(winning, correct, lastDancePattern: 0, out int p2, out string cmd2));
            Assert.Equal(12, p2);
            Assert.Equal("14", cmd2);
        }
    }
}
