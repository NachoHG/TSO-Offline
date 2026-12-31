using FSO.Common.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Drivers;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using FSO.SimAntics.Primitives;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class SoloCarpoolRulesTests
    {
        [Theory]
        [InlineData(0, -1)]
        [InlineData(1, VMSoloCarpool.ATTR_ROBOT_SENT_CAR)]
        [InlineData(2, VMSoloCarpool.ATTR_RESTAURANT_SENT_CAR)]
        [InlineData(3, -1)]
        [InlineData(4, VMSoloCarpool.ATTR_NIGHTCLUB_SENT_CAR)]
        [InlineData(5, VMSoloCarpool.ATTR_NIGHTCLUB_SENT_CAR)]
        public void GetSentCarAttribute_MatchesJobControllerAttributes(short job, int expected)
        {
            Assert.Equal(expected, VMSoloCarpool.GetSentCarAttribute(job));
        }
    }

    /// <summary>
    /// Getting to work without loading the lot again: the carpool at home and "Call Cab For Work" on other lots.
    /// Every test runs a server VM and a client VM joined by the real drivers, because the phone menu is built on the client.
    /// </summary>
    [Collection("HeadlessVM")]
    [Trait("Level", "Headless")]
    public class JobTransportTests
    {
        private const short ROBOT = 1;
        private const short DANCER = 5;
        private const int ULTRA = VMNetSetSpeedCmd.ULTRA_SPEED;

        private readonly HeadlessVmFixture _fixture;

        public JobTransportTests(HeadlessVmFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public void Carpool_PlayerAtHome_ComesAtTheStartOfTheHour_AfterPauseAnd3x()
        {
            using var lot = new ClientServerLot(_fixture, 7, 50);
            lot.Join(ROBOT, VMTSOAvatarPermissions.Owner);

            lot.SetSpeed(ULTRA);
            lot.RunUntil(7, 55);
            lot.SetSpeed(0);
            lot.Run(200);
            Assert.Equal((7, 55), lot.ServerTime);
            lot.SetSpeed(ULTRA);

            Assert.False(lot.WaitForCar(7, 59), "The car came before the hour.");
            Assert.True(lot.WaitForCar(8, 3), "No car at the start of the hour before the shift.");
            lot.AssertInSync();
        }

        [Theory]
        [InlineData(ROBOT, 8)]
        [InlineData(DANCER, 19)]
        public void Carpool_PlayerArrivesAfterTheCarWasMarkedAsSent_StillComes(short job, int hour)
        {
            using var lot = new ClientServerLot(_fixture, hour, 5, carpoolMinute: 5);
            lot.RunServerOnly(hour, 12);
            Assert.Equal(1, lot.SentCar(job));
            Assert.Empty(lot.Cars);

            lot.Join(job, VMTSOAvatarPermissions.Owner);
            lot.SetSpeed(ULTRA);

            Assert.True(lot.WaitForCar(hour, 20), "The player arrived within the hour and got no car.");
            lot.AssertInSync();
        }

        [Fact]
        public void Carpool_PlayerTakesTheJobWithinTheHour_StillComes()
        {
            using var lot = new ClientServerLot(_fixture, 8, 5, carpoolMinute: 5);
            lot.OfferOnly(ROBOT);
            lot.Join(DANCER, VMTSOAvatarPermissions.Owner);
            lot.SetSpeed(ULTRA);
            lot.RunUntil(8, 12);
            Assert.Equal(1, lot.SentCar(ROBOT));

            lot.LookForJob();
            for (int i = 0; i < 6000 && lot.HumanJob != ROBOT; i++) lot.RunAnsweringYes(1);
            Assert.Equal(ROBOT, lot.HumanJob);

            Assert.True(lot.WaitForCar(8, 55), "The player took the job within the hour and got no car.");
            lot.AssertInSync();
        }

        [Fact]
        public void Carpool_OnlyOneCarWaits_WhenRearmedWhileItWaits()
        {
            using var lot = new ClientServerLot(_fixture, 7, 58);
            lot.Join(ROBOT, VMTSOAvatarPermissions.Owner);
            Assert.True(lot.WaitForCar(8, 3));
            var car = Assert.Single(lot.Cars);

            VMSoloCarpool.Rearm(lot.Server, lot.Human);
            VMSoloCarpool.Rearm(lot.Client, lot.Client.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID));
            lot.RunUntil(8, 8);

            Assert.Equal(car.ObjectID, Assert.Single(lot.Cars).ObjectID);
            lot.AssertInSync();
        }

        [Fact]
        public void Carpool_WithoutSoloOffline_KeepsTheOriginalRules()
        {
            using var lot = new ClientServerLot(_fixture, 8, 5, carpoolMinute: 5, soloOffline: false);
            lot.RunServerOnly(8, 12);
            lot.Join(ROBOT, VMTSOAvatarPermissions.Owner);

            Assert.Equal(1, lot.SentCar(ROBOT));
            Assert.Equal(5, lot.Controller.GetAttribute(VMSoloCarpool.ATTR_CARPOOL_MINUTE));
            Assert.False(lot.WaitForCar(8, 18));
        }

        [Theory]
        [InlineData(ROBOT, 7)]
        [InlineData(DANCER, 18)]
        public void Cab_VisitorOnAnotherLot_AppearsOnTheClientPhoneWhenTheHourStarts(short job, int hourBefore)
        {
            using var lot = new ClientServerLot(_fixture, hourBefore, 50);
            lot.Join(job, VMTSOAvatarPermissions.Visitor);
            Assert.False(lot.ClientPhoneOffersCab);

            lot.SetSpeed(ULTRA);
            lot.RunUntil(hourBefore, 54);
            lot.SetSpeed(0);
            lot.Run(200);
            Assert.False(lot.ClientPhoneOffersCab);
            lot.SetSpeed(ULTRA);
            lot.RunUntil(hourBefore, 59);
            Assert.False(lot.ClientPhoneOffersCab);

            lot.RunUntil(hourBefore + 1, 0);
            lot.Run(10);
            Assert.True(lot.ClientPhoneOffersCab, "The cab is missing at the hour that the HUD shows.");

            // The standard time of the VM keeps the pace of the HUD clock through pause and 3x.
            var utc = TSOTime.FromUTC(lot.Client.Context.Clock.UTCNow);
            Assert.Equal((lot.Client.Context.Clock.Hours, lot.Client.Context.Clock.Minutes), (utc.Item1, utc.Item2));
            lot.AssertInSync();
        }

        [Fact]
        public void Cab_FollowsTheHoursOfTheCurrentJob()
        {
            using var lot = new ClientServerLot(_fixture, 8, 10);
            lot.Join(DANCER, VMTSOAvatarPermissions.Visitor);
            Assert.False(lot.ClientPhoneOffersCab, "At 8 there is no nightclub shift.");

            foreach (var vm in new[] { lot.Server, lot.Client })
                vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID).SetPersonData(VMPersonDataVariable.OnlineJobID, ROBOT);

            Assert.True(lot.ClientPhoneOffersCab, "The factory shift is open at 8, without loading the lot again.");
        }

        /// <summary>Lot 503 on a server, and the game client that visits it.</summary>
        private sealed class ClientServerLot : IDisposable
        {
            private const uint HUMAN = HeadlessVmFixture.HUMAN_VISITOR_ID;
            private const uint NEWSPAPER_GUID = 0xE6B26801;

            private readonly VMServerDriver _serverDriver;
            private readonly VMClientDriver _clientDriver;
            private readonly TestSqliteDbHelper _db;

            public VM Server { get; }
            public VM Client { get; }
            public VMAvatar Human => Server.GetAvatarByPersist(HUMAN);
            public VMEntity Controller => ControllerOf(Server);
            public short HumanJob => Human.GetPersonData(VMPersonDataVariable.OnlineJobID);
            public (int, int) ServerTime => (Server.Context.Clock.Hours, Server.Context.Clock.Minutes);
            public List<VMEntity> Cars => CarsOf(Server);

            public ClientServerLot(HeadlessVmFixture fixture, int hour, int minute, short? carpoolMinute = null, bool soloOffline = true)
            {
                _db = fixture.CreateSeededLotDb(out _);
                fixture.LoadFreshTempLotVm(out var server, out _serverDriver);
                Server = server;
                if (!soloOffline) Server.TSOState.Flags &= ~VMTSOLotStateFlags.SoloOffline;

                // As LotContainer.ResyncTime does.
                Server.ForwardCommand(new VMNetSetTimeCmd
                {
                    Hours = hour,
                    Minutes = minute,
                    Seconds = 0,
                    UTCStart = SoloOfflineClock.ComputeAlignedUtcStartTicks(hour, minute, 0)
                });
                Server.Tick();

                // As LotContainer.RefreshLotState does.
                foreach (var obj in Server.Entities.OfType<VMGameObject>().ToList())
                    obj.ExecuteEntryPoint(2, Server.Context, true);
                if (carpoolMinute != null) Controller.SetAttribute(VMSoloCarpool.ATTR_CARPOOL_MINUTE, carpoolMinute.Value);

                _clientDriver = new VMClientDriver((state, progress) => { });
                Client = new VM(new VMContext(null), _clientDriver, new VMNullHeadlineProvider());
                Client.Init();
                Client.MyUID = HUMAN;

                _serverDriver.OnDirectMessage += (client, msg) => _clientDriver.ServerMessage(msg);
                _serverDriver.OnTickBroadcast += (msg, clients) => { if (clients.Count > 0) _clientDriver.ServerMessage(msg); };
                _clientDriver.OnClientCommand += data =>
                    _serverDriver.SubmitMessage(HUMAN, new VMNetMessage(VMNetMessageType.Command, data));
            }

            public void Join(short job, VMTSOAvatarPermissions permissions)
            {
                using var da = _db.DaFactory.Get();
                var ava = da.Avatars.Get(HUMAN);
                var state = HeadlessVmFixture.BuildAvatarState(ava, da.Users.GetById(ava.user_id), [], [], [], []);
                state.Permissions = permissions;
                state.OnlineJobID = job;
                _serverDriver.ConnectClient(new VMNetClient { PersistID = HUMAN, RemoteIP = "test", AvatarState = state });

                for (int i = 0; i < 3000 && Client.GetAvatarByPersist(HUMAN) == null; i++)
                {
                    Run(1);
                    Thread.Sleep(2); // The driver serializes the lot on another thread.
                }
                Assert.NotNull(Client.GetAvatarByPersist(HUMAN));
                Run(10);
            }

            public void Run(int ticks)
            {
                for (int i = 0; i < ticks; i++)
                {
                    Server.Tick();
                    for (int j = 0; j < 4; j++) Client.Tick();
                }
            }

            public void RunUntil(int hour, int minute)
            {
                for (int i = 0; i < 20000 && Before(hour, minute); i++) Run(1);
                Assert.False(Before(hour, minute));
            }

            public void RunServerOnly(int hour, int minute)
            {
                for (int i = 0; i < 20000 && Before(hour, minute); i++) Server.Tick();
            }

            public void RunAnsweringYes(int ticks)
            {
                for (int i = 0; i < ticks; i++)
                {
                    if (Human.Thread.BlockingState is VMDialogResult { Responded: false })
                        Client.SendCommand(new VMNetDialogResponseCmd { ResponseCode = 0, ResponseText = "" });
                    Run(1);
                }
            }

            /// <summary>Runs until a job car exists or the clock reaches the given time.</summary>
            public bool WaitForCar(int hour, int minute)
            {
                while (Cars.Count == 0 && Before(hour, minute)) RunAnsweringYes(1);
                return Cars.Count > 0;
            }

            public void SetSpeed(int speed)
            {
                Client.SendCommand(new VMNetSetSpeedCmd { SpeedMultiplier = speed });
                for (int i = 0; i < 30 && (Server.SpeedMultiplier != speed || Client.SpeedMultiplier != speed); i++) Run(1);
                Assert.Equal((speed, speed), (Server.SpeedMultiplier, Client.SpeedMultiplier));
            }

            public short SentCar(short job) => Controller.GetAttribute((ushort)VMSoloCarpool.GetSentCarAttribute(job));

            /// <summary>Makes the controller offer a single job, so looking for a job has a known result.</summary>
            public void OfferOnly(short job)
            {
                for (int i = 0; i < 4; i++) Controller.SetAttribute(i, job);
            }

            public bool ClientPhoneOffersCab => PhoneMenu(Client).Any(x => x.Interaction.Name.StartsWith("Call Cab For Work"));

            /// <summary>Uses the newspaper that lies on lot 503.</summary>
            public void LookForJob()
            {
                var paper = Assert.Single(Client.Context.ObjectQueries.GetObjectsByGUID(NEWSPAPER_GUID));
                var interaction = paper.GetPieMenu(Client, Client.GetAvatarByPersist(HUMAN), false, true)
                    .Single(x => x.Name.StartsWith("Look for a Job"));
                Client.SendCommand(new VMNetInteractionCmd
                {
                    ActorUID = HUMAN,
                    CalleeID = paper.ObjectID,
                    Interaction = interaction.ID,
                    Param0 = interaction.Param0,
                    Global = interaction.Global
                });
            }

            /// <summary>The client must not have asked for the lot state again and must hold the same controller and cars.</summary>
            public void AssertInSync()
            {
                Assert.Equal(0u, _clientDriver.DesyncTick);
                var client = ControllerOf(Client);
                for (ushort i = 0; i <= VMSoloCarpool.ATTR_CARPOOL_MINUTE; i++)
                    Assert.Equal(Controller.GetAttribute(i), client.GetAttribute(i));
                Assert.Equal(Cars.Select(x => x.ObjectID), CarsOf(Client).Select(x => x.ObjectID));
            }

            private bool Before(int hour, int minute) => ServerTime.CompareTo((hour, minute)) < 0;

            private static VMEntity ControllerOf(VM vm) =>
                Assert.Single(vm.Context.ObjectQueries.GetObjectsByGUID(VMSoloCarpool.JOB_CONTROLLER_GUID));

            private static List<VMEntity> CarsOf(VM vm) => vm.Entities
                .Where(x => x.Object.Resource.SemiGlobal?.Iff?.Filename == "carglobals.iff") // The model depends on the job level.
                .GroupBy(x => x.MultitileGroup)
                .Select(x => x.Key.BaseObject)
                .ToList();

            private static List<(VMEntity Phone, VMPieMenuInteraction Interaction)> PhoneMenu(VM vm)
            {
                var human = vm.GetAvatarByPersist(HUMAN);
                var seed = vm.Context.RandomSeed;
                var temps = human.Thread.TempRegisters;
                var tempXL = human.Thread.TempXL;
                var hidden = human.ObjectData[(int)VMStackObjectVariable.HideInteraction];
                try
                {
                    return vm.Entities.OfType<VMGameObject>()
                        .Where(x => x.Object.Resource.MainIff.Filename == "phones.iff")
                        .SelectMany(phone => phone.GetPieMenu(vm, human, false, true).Select(x => ((VMEntity)phone, x)))
                        .ToList();
                }
                finally
                {
                    vm.Context.RandomSeed = seed;
                    human.Thread.TempRegisters = temps;
                    human.Thread.TempXL = tempXL;
                    human.ObjectData[(int)VMStackObjectVariable.HideInteraction] = hidden;
                }
            }

            public void Dispose() => _db.Dispose();
        }
    }
}
