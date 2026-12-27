using FSO.Server.Servers.Lot.Domain;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    /// <summary>
    /// Runs the real background thread of LotHostEntry (no VM, no database) through a lot shutdown.
    /// </summary>
    [Trait("Level", "Unit")]
    public class LotHostShutdownTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static LotHostEntry StartHost(out Thread thread)
        {
            var host = new LotHostEntry(null, null, null, null);
            typeof(LotHostEntry).GetField("Context", Private).SetValue(host, new LotContext { DbId = 1 });
            var digest = typeof(LotHostEntry).GetMethod("_DigestBackground", Private).CreateDelegate<ThreadStart>(host);
            thread = new Thread(digest) { IsBackground = true };
            thread.Start();
            return host;
        }

        // Same two steps LotHostEntry.Shutdown() takes before joining the background thread.
        private static void CloseCleanly(LotHostEntry host)
        {
            typeof(LotHostEntry).GetField("BgAlive", Private).SetValue(host, false);
            ((AutoResetEvent)typeof(LotHostEntry).GetField("BackgroundNotify", Private).GetValue(host)).Set();
        }

        [Fact]
        public void CleanShutdown_RunsSavesQueuedBehindASlowTask()
        {
            var host = StartHost(out var thread);
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var done = new List<string>();

            host.InBackground(() => { started.Set(); release.Wait(5000); done.Add("npc"); });
            Assert.True(started.Wait(5000));
            host.InBackground(() => throw new InvalidOperationException("failed NPC save"));
            host.InBackground(null); // keep-alive ping
            host.InBackground(() => { done.Add("lot"); host.InBackground(() => done.Add("follow-up")); });
            CloseCleanly(host);
            release.Set();

            Assert.True(thread.Join(5000), "The background thread did not finish.");
            Assert.Equal(new[] { "npc", "lot", "follow-up" }, done);
        }

        [Fact]
        public void ForcedShutdown_NeverRunsPendingTasks()
        {
            var host = StartHost(out var thread);
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var done = new List<string>();

            host.InBackground(() => { started.Set(); release.Wait(5000); });
            Assert.True(started.Wait(5000));
            CloseCleanly(host);
            // The clean close is already draining when the lot gets killed.
            host.InBackground(() => { done.Add("first"); host.Abort(); });
            host.InBackground(() => done.Add("must not run"));
            release.Set();

            Assert.True(thread.Join(5000), "A killed lot must not hang its background thread.");
            Assert.Equal(new[] { "first" }, done);
        }
    }
}
