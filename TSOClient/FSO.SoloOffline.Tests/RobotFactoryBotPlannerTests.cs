using FSO.Server.Servers.Lot.Domain;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class RobotFactoryBotPlannerTests
    {
        private const int WRENCH = 5;
        private const int NANITES = 10;

        private static FactoryStation Station(short id, int belt, int x, bool broken = false, params int[] tools) => new()
        {
            Id = id, BeltIndex = belt, TileX = x, TileY = 10, Broken = broken, Diagnosed = tools.Length > 0, PendingTools = tools,
        };

        private static FactoryWorker Bot(uint id, int x, int tool = 0) => new() { Id = id, Idle = true, TileX = x, TileY = 11, HeldTool = tool };

        private static FactorySnapshot Snapshot(IEnumerable<FactoryStation> stations, IEnumerable<FactoryWorker> workers, params FactoryRobot[] robots) => new()
        {
            Stations = stations.ToList(),
            Workers = workers.ToList(),
            Robots = robots.ToList(),
            Tools =
            [
                new FactoryToolStation { Id = 100, Tool = WRENCH, TileX = 0, TileY = 0 },
                new FactoryToolStation { Id = 101, Tool = NANITES, TileX = 40, TileY = 0 },
            ],
        };

        [Fact]
        public void StuckRobot_GetsItsStationActivated_ByTheClosestBot()
        {
            var plan = RobotFactoryBotPlanner.Plan(Snapshot([Station(1, 5, 10)], [Bot(7, 30), Bot(8, 12)], new FactoryRobot(5, 60)));

            Assert.Equal(new FactoryDecision(8, FactoryActionKind.Activate, 1, 0), Assert.Single(plan));
        }

        [Fact]
        public void ActivationHappensOnlyWhenARobotIsClose()
        {
            var station = Station(1, 100, 10);
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([station], [Bot(7, 10)])));
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([station], [Bot(7, 10)], new FactoryRobot(10, -1))));
            Assert.Single(RobotFactoryBotPlanner.Plan(Snapshot([station], [Bot(7, 10)], new FactoryRobot(80, -1))));

            station.SecondsActive = 30;
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([station], [Bot(7, 10)], new FactoryRobot(80, -1))));
        }

        [Fact]
        public void BrokenStation_GoesThroughDiagnoseToolAndRepair()
        {
            var bot = Bot(7, 10);
            var station = Station(1, 5, 10, broken: true);
            var robot = new FactoryRobot(5, 60);
            Assert.Equal(FactoryActionKind.Diagnose, RobotFactoryBotPlanner.Plan(Snapshot([station], [bot], robot)).Single().Kind);

            station.Diagnosed = true;
            station.PendingTools = [NANITES, 0, 0];
            Assert.Equal(new FactoryDecision(7, FactoryActionKind.GetTool, 101, NANITES), RobotFactoryBotPlanner.Plan(Snapshot([station], [bot], robot)).Single());

            bot.HeldTool = NANITES;
            Assert.Equal(new FactoryDecision(7, FactoryActionKind.Repair, 1, NANITES), RobotFactoryBotPlanner.Plan(Snapshot([station], [bot], robot)).Single());
        }

        [Fact]
        public void BotsNeverShareATarget_NorFetchTheSameToolTwice()
        {
            var stations = new[] { Station(1, 5, 10), Station(2, 9, 14), Station(3, 13, 18, true, WRENCH) };
            var plan = RobotFactoryBotPlanner.Plan(Snapshot(stations, [Bot(7, 10), Bot(8, 10), Bot(9, 10), Bot(10, 10)],
                new FactoryRobot(5, 60), new FactoryRobot(9, 60), new FactoryRobot(13, 60)));

            Assert.Equal(3, plan.Count);
            Assert.Equal(3, plan.Select(d => d.TargetId).Distinct().Count());
            Assert.Equal(3, plan.Select(d => d.WorkerId).Distinct().Count());
            Assert.Single(plan, d => d.Kind == FactoryActionKind.GetTool);
        }

        [Fact]
        public void OrdersInProgressStayReserved()
        {
            var busy = Bot(8, 40);
            busy.Idle = false;
            busy.Order = FactoryActionKind.Activate;
            busy.OrderTargetId = 1;
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([Station(1, 5, 10)], [Bot(7, 10), busy], new FactoryRobot(5, 60))));
        }

        [Fact]
        public void ThePlayerHasPriority()
        {
            var claimed = Station(1, 5, 10);
            claimed.HumanClaimed = true;
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([claimed], [Bot(7, 10)], new FactoryRobot(5, 60))));

            // A fresh fault that blocks nobody is left to the player for 8 seconds.
            var broken = Station(1, 5, 10, broken: true);
            broken.FaultAgeTicks = 10;
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([broken], [Bot(7, 10)])));
            broken.FaultAgeTicks = RobotFactoryBotPlanner.HUMAN_FAULT_PRIORITY_TICKS;
            Assert.Equal(FactoryActionKind.Diagnose, RobotFactoryBotPlanner.Plan(Snapshot([broken], [Bot(7, 10)])).Single().Kind);

            // A tool the player is already bringing is not fetched again, unless they keep it without using it.
            var human = new FactoryWorker { Id = 4, IsHuman = true, HeldTool = WRENCH };
            var diagnosed = Station(1, 5, 10, true, WRENCH);
            Assert.Empty(RobotFactoryBotPlanner.Plan(Snapshot([diagnosed], [Bot(7, 10), human])));
            human.DeliversTool = false;
            Assert.Equal(FactoryActionKind.GetTool, RobotFactoryBotPlanner.Plan(Snapshot([diagnosed], [Bot(7, 10), human])).Single().Kind);
        }

        [Fact]
        public void OrdersBecomeObsolete_WhenThePlayerGetsThereFirst()
        {
            var station = Station(1, 5, 10);
            var bot = Bot(7, 30);
            bot.Order = FactoryActionKind.Activate;
            bot.OrderTargetId = 1;
            var snapshot = Snapshot([station], [bot], new FactoryRobot(5, 60));
            Assert.False(RobotFactoryBotPlanner.IsOrderObsolete(snapshot, bot));
            station.SecondsActive = 60;
            Assert.True(RobotFactoryBotPlanner.IsOrderObsolete(snapshot, bot));

            bot.Order = FactoryActionKind.GetTool;
            bot.OrderTargetId = 100;
            bot.OrderTool = WRENCH;
            Assert.True(RobotFactoryBotPlanner.IsOrderObsolete(snapshot, bot)); // nothing needs the tool
        }

        [Fact]
        public void TheRobotThatHasWaitedLongest_BeatsACloserOne()
        {
            var plan = RobotFactoryBotPlanner.Plan(Snapshot([Station(1, 5, 12), Station(2, 9, 30)], [Bot(7, 10)],
                new FactoryRobot(5, 0), new FactoryRobot(9, 1500)));
            Assert.Equal(2, Assert.Single(plan).TargetId);
        }

        [Fact]
        public void IdleBotsStepOffTheBelt_AndUnreachableTargetsAreSkipped()
        {
            var bot = Bot(7, 10);
            bot.OnBelt = true;
            var snapshot = Snapshot([Station(1, 5, 10)], [bot], new FactoryRobot(5, 60));
            snapshot.Unreachable.Add((7, 1));
            Assert.Equal(FactoryActionKind.LeaveBelt, Assert.Single(RobotFactoryBotPlanner.Plan(snapshot)).Kind);
        }

        [Fact]
        public void TraceBelt_FollowsTheTurnsFromTheStart()
        {
            var tiles = new HashSet<(int X, int Y)> { (3, 1), (3, 2), (4, 2), (5, 2), (9, 9) };
            var belt = RobotFactoryBotPlanner.TraceBelt((3, 1), tiles);
            Assert.Equal([0, 1, 2, 3], new[] { (3, 1), (3, 2), (4, 2), (5, 2) }.Select(t => belt[t]));
            Assert.Equal(4, belt.Count);
        }
    }
}
