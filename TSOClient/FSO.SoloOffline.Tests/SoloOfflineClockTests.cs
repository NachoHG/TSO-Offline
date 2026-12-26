using FSO.Common.Utils;
using FSO.SimAntics;
using FSO.SimAntics.NetPlay.Model.Commands;
using System;
using System.IO;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [CollectionDefinition("SoloOfflineClock", DisableParallelization = true)]
    public class SoloOfflineClockCollection { }

    [Collection("SoloOfflineClock")]
    [Trait("Level", "Unit")]
    public sealed class SoloOfflineClockTests : IDisposable
    {
        private readonly string _tempDir;

        public SoloOfflineClockTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "fso_solo_clock_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            SoloOfflineClock.SaveAndReset();
        }

        public void Dispose()
        {
            SoloOfflineClock.SaveAndReset();
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch { }
        }

        private static int AdvanceSimulatedClock(VMClock vmClock, int hostFrames, int speedMultiplier, int clientCount)
        {
            int ticksRun = 0;
            for (int frame = 0; frame < hostFrames; frame++)
            {
                if (speedMultiplier <= 0)
                    continue;

                for (int s = 0; s < speedMultiplier; s++)
                {
                    vmClock.Tick();
                    ticksRun++;
                }

                if (clientCount == 1 && speedMultiplier > 0)
                {
                    SoloOfflineClock.UpdateFromLot(
                        vmClock.Hours,
                        vmClock.Minutes,
                        vmClock.Seconds,
                        vmClock.DayOfMonth,
                        vmClock.Month,
                        vmClock.Year);
                }
            }
            return ticksRun;
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(3, 3)]
        [InlineData(VMNetSetSpeedCmd.ULTRA_SPEED, 6)]
        public void Clock_AdvancesProportionallyAt1x2x3x(int speedMultiplier, int expectedMinutesAdded)
        {
            SoloOfflineClock.Initialize(_tempDir);
            SoloOfflineClock.UpdateFromLot(12, 0, 0, 1, 6, 1997);

            var vmClock = new VMClock
            {
                Hours = 12,
                Minutes = 0,
                MinuteFractions = 0,
                TicksPerMinute = 150,
                DayOfMonth = 1,
                Month = 6,
                Year = 1997
            };

            int ticks = AdvanceSimulatedClock(vmClock, hostFrames: 150, speedMultiplier: speedMultiplier, clientCount: 1);

            Assert.Equal(150 * speedMultiplier, ticks);
            var state = SoloOfflineClock.GetFullState();
            Assert.Equal(12, state.Hours);
            Assert.Equal(expectedMinutesAdded, state.Minutes);
            Assert.Equal(0, state.Seconds);
        }

        [Fact]
        public void Clock_FreezesWhenPaused()
        {
            SoloOfflineClock.Initialize(_tempDir);
            SoloOfflineClock.UpdateFromLot(15, 22, 10, 4, 7, 1997);

            var vmClock = new VMClock
            {
                Hours = 15,
                Minutes = 22,
                MinuteFractions = 25,
                TicksPerMinute = 150,
                DayOfMonth = 4,
                Month = 7,
                Year = 1997
            };

            int ticks = AdvanceSimulatedClock(vmClock, hostFrames: 300, speedMultiplier: 0, clientCount: 1);

            Assert.Equal(0, ticks);
            var state = SoloOfflineClock.GetFullState();
            Assert.Equal(15, state.Hours);
            Assert.Equal(22, state.Minutes);
            Assert.Equal(10, state.Seconds);
        }

        [Fact]
        public void Clock_FrozenDuring20sResidualShutdownWindow()
        {
            SoloOfflineClock.Initialize(_tempDir);
            SoloOfflineClock.UpdateFromLot(9, 45, 0, 10, 6, 1997);
            SoloOfflineClock.Save(force: true);

            // Simulate AvatarLeave reaching ClientCount == 0 while the lot lingers for 20s (600 ticks).
            var vmClock = new VMClock
            {
                Hours = 9,
                Minutes = 45,
                MinuteFractions = 0,
                TicksPerMinute = 150,
                DayOfMonth = 10,
                Month = 6,
                Year = 1997
            };

            AdvanceSimulatedClock(vmClock, hostFrames: 600, speedMultiplier: 1, clientCount: 0);

            Assert.Equal(9, vmClock.Hours);
            Assert.Equal(49, vmClock.Minutes);

            var state = SoloOfflineClock.GetFullState();
            Assert.Equal(9, state.Hours);
            Assert.Equal(45, state.Minutes);
            Assert.Equal(0, state.Seconds);
            Assert.Equal(10, state.DayOfMonth);
        }

        [Fact]
        public void Clock_AtomicWriteAndPersistenceAcrossRestart()
        {
            SoloOfflineClock.Initialize(_tempDir);
            SoloOfflineClock.UpdateFromLot(14, 37, 22, 15, 8, 1998);
            SoloOfflineClock.Save(force: true);

            string clockPath = Path.Combine(_tempDir, SoloOfflineClock.CLOCK_FILENAME);
            string tmpPath = clockPath + ".tmp";
            Assert.True(File.Exists(clockPath));
            Assert.False(File.Exists(tmpPath));

            // Simulate process shutdown and restart.
            SoloOfflineClock.SaveAndReset();
            Assert.False(SoloOfflineClock.IsInitialized);

            SoloOfflineClock.Initialize(_tempDir);
            Assert.True(SoloOfflineClock.IsInitialized);

            var restored = SoloOfflineClock.GetFullState();
            Assert.Equal(14, restored.Hours);
            Assert.Equal(37, restored.Minutes);
            Assert.Equal(22, restored.Seconds);
            Assert.Equal(15, restored.DayOfMonth);
            Assert.Equal(8, restored.Month);
            Assert.Equal(1998, restored.Year);
        }

        [Fact]
        public void Clock_CorruptJsonFallsBackCleanly()
        {
            string clockPath = Path.Combine(_tempDir, SoloOfflineClock.CLOCK_FILENAME);
            File.WriteAllText(clockPath, "{ not valid json !!!");

            SoloOfflineClock.Initialize(_tempDir);
            Assert.True(SoloOfflineClock.IsInitialized);

            var state = SoloOfflineClock.GetFullState();
            Assert.InRange(state.Hours, 0, 23);
            Assert.InRange(state.Minutes, 0, 59);
            Assert.InRange(state.Seconds, 0, 59);
            Assert.True(state.Year >= 1997);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(7, 5, 12)]
        [InlineData(19, 0, 0)]
        [InlineData(20, 28, 36)]
        [InlineData(23, 59, 48)]
        public void ComputeAlignedUtcStartTicks_RoundTripsThroughTSOTime(int h, int m, int s)
        {
            var refDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
            long ticks = SoloOfflineClock.ComputeAlignedUtcStartTicks(h, m, s, refDate);
            var dt = new DateTime(ticks, DateTimeKind.Utc);

            var tso = TSOTime.FromUTC(dt);
            Assert.Equal(h, tso.Item1);
            Assert.Equal(m, tso.Item2);
            Assert.Equal(s, tso.Item3);
        }

        [Fact]
        public void ComputeAlignedUtcStartTicks_AdvancesOneTsoHourPer300SecondsAndWrapsMidnight()
        {
            var refDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
            long nightTicks = SoloOfflineClock.ComputeAlignedUtcStartTicks(23, 0, 0, refDate);
            var afterOneHour = new DateTime(nightTicks, DateTimeKind.Utc).AddSeconds(9000 / 30.0);

            var tso = TSOTime.FromUTC(afterOneHour);
            Assert.Equal(0, tso.Item1);
            Assert.Equal(0, tso.Item2);
        }
    }
}
