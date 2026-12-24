using System;
using System.Collections.Generic;
using System.IO;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model;
using System.Diagnostics;

namespace FSO.SimAntics.NetPlay.Drivers
{
    public delegate void OnStateChangeDelegate(int state, float progress);

    public class VMClientDriver : VMNetDriver
    {
        private const int BASE_TICKS_PER_PACKET = 1;

        private Queue<VMNetTick> TickBuffer;

        private Queue<VMNetCommandBodyAbstract> OutgoingCommands;
        private Queue<VMNetMessage> ServerMessages;
        private int TicksPerPacket = BASE_TICKS_PER_PACKET;
        private const int BUFFER_STABLE_TICKS = 3 * 30; //if buffer does not drop below 2 large for this number of ticks, tighten buffer size

        private int BufferSize = BASE_TICKS_PER_PACKET * 2; 
        private int TicksSinceCloseCall = 0;
        private bool ReplenishBuffer = false; // when true, ticks run at half speed until BufferSize.
        private bool ExecutedAnything;
        private int DriverTickPhase = 0;

        private int TicksSinceLastCommand;

        private VM VMHook; //should probably always backreference the VM anyways, but just used by disconnect
        //todo: clean up everything in all of these classes.

        private bool IsSoloOffline => VMHook?.TSOState?.Flags.HasFlag(VMTSOLotStateFlags.SoloOffline) == true;
        public override bool SoloOfflineActive => IsSoloOffline;
        public override int BufferedTickCount => TickBuffer.Count;

        private void UpdateSoloBacklog(VM vm)
        {
            if (IsSoloOffline && vm != null && vm.SpeedMultiplier > 1)
                ReportSoloOfflineClientBacklog(TickBuffer.Count);
            else if (IsSoloOffline)
                ReportSoloOfflineClientBacklog(0);
        }

        public override void OnSpeedChanged(int newSpeed)
        {
            if (!IsSoloOffline) return;
            int speed = Math.Max(1, newSpeed);
            int expected = (speed > 1) ? ((speed + 1) / 2) : BASE_TICKS_PER_PACKET;
            TicksPerPacket = expected;
            BufferSize = Math.Max(BASE_TICKS_PER_PACKET * 2, expected * 2);
            ReplenishBuffer = false;
            TicksSinceCloseCall = 0;
            if (newSpeed <= 1) ReportSoloOfflineClientBacklog(0);
        }

        public override void Shutdown()
        {
            ReportSoloOfflineClientBacklog(0);
            base.Shutdown();
        }

        /// <summary>
        /// Fired when the VM client wishes to send an event to the server.
        /// </summary>
        public event VMClientCommandHandler OnClientCommand;
        public delegate void VMClientCommandHandler(byte[] data); //type is obviously command.

        public event OnStateChangeDelegate OnStateChange;

        public VMClientDriver(OnStateChangeDelegate callback)
        {
            OutgoingCommands = new Queue<VMNetCommandBodyAbstract>();
            ServerMessages = new Queue<VMNetMessage>();
            OnStateChange += callback;

            GlobalLink = null; //transactions only performed by server. transaction results
            //are passed back to the clients as commands (for the primitive, at least)

            TickBuffer = new Queue<VMNetTick>();
            ReportSoloOfflineClientBacklog(0);
        }

        public void Connected()
        {
            if (OnStateChange != null) OnStateChange(1, 0f);
        }

        public override void SendCommand(VMNetCommandBodyAbstract cmd)
        {
            OutgoingCommands.Enqueue(cmd);
        }

        private void SendToServer(VMNetCommandBodyAbstract cmd)
        {
            byte[] data;
            using (var stream = new MemoryStream())
            {
                var cmd2 = new VMNetCommand(cmd);
                using (var writer = new BinaryWriter(stream))
                {
                    cmd2.SerializeInto(writer);
                }
                data = stream.ToArray();
            }

            if (OnClientCommand != null) OnClientCommand(data);
        }

        public override void PumpNetwork(VM vm)
        {
            VMHook = vm;
            HandleNet(); //handle messages queued by external networking
            if (OnClientCommand != null)
            {
                while (OutgoingCommands.Count > 0)
                {
                    SendToServer(OutgoingCommands.Dequeue());
                }
            }
            UpdateSoloBacklog(vm);
        }

        public override bool Tick(VM vm)
        {
            VMHook = vm;
            LastTickExecuted = false;
            LastTickHitBudget = false;
            DriverTickPhase++;
            PumpNetwork(vm);

            var timer = new Stopwatch();
            timer.Start();

            int tickSpeed;

            // === BUFFER SIZE MANAGEMENT (reduces stutter) ===

            bool soloOffline = IsSoloOffline;
            int effectiveBuffer = soloOffline
                ? Math.Max(BufferSize, Math.Max(1, vm.SpeedMultiplier) * 2)
                : BufferSize;

            if (soloOffline && vm.SpeedMultiplier > 1)
            {
                // Strictly at most 1 tick per Driver.Tick call in SoloOffline fast speeds
                // so VM.Update()'s multi-tick loop never executes 6 ticks in a single frame.
                tickSpeed = (TickBuffer.Count > 0) ? 1 : 0;
            }
            else if (TickBuffer.Count > effectiveBuffer * 3)
                tickSpeed = 2000;
            else if (TickBuffer.Count > effectiveBuffer * 2)
                tickSpeed = 2;
            else tickSpeed = 1;

            TicksSinceLastCommand++;
            if (TickBuffer.Count == 0)
            {
                tickSpeed = 0;
                if (!ReplenishBuffer && ExecutedAnything && (!soloOffline || vm.SpeedMultiplier == 1))
                {
                    BufferSize++;
                    ReplenishBuffer = true;
                }
                
                if (TicksSinceLastCommand > 45 && (!soloOffline || vm.SpeedMultiplier > 0))
                {
                    SendCommand(new Model.Commands.VMNetPingCmd());
                    TicksSinceLastCommand = -30*30;
                }
            }
            else
            {
                TicksSinceLastCommand = Math.Min(TicksSinceLastCommand, 0);
                if (TickBuffer.Count <= TicksPerPacket) TicksSinceCloseCall = 0;
            }

            if (ReplenishBuffer)
            {
                if (soloOffline && vm.SpeedMultiplier != 1) ReplenishBuffer = false;
                else if (TickBuffer.Count >= BufferSize) ReplenishBuffer = false;
                else if (DriverTickPhase % 2 == 0) tickSpeed = 0; //run at half speed til buffer replenished
            }
            else if (TicksSinceCloseCall++ > BUFFER_STABLE_TICKS)
            {
                TicksSinceCloseCall = 0;
                BufferSize--;
                if (BufferSize < TicksPerPacket) BufferSize = TicksPerPacket;
            }

            // === END BUFFER SIZE MANAGEMENT ===

            int timeBudgetMs = (soloOffline && vm.Ready && vm.SpeedMultiplier > 1) ? 12 : 66;
            for (int i = 0; i < tickSpeed && TickBuffer.Count > 0; i++)
            {
                ExecutedAnything = true;
                var tick = TickBuffer.Dequeue();
                //Console.WriteLine($"CLIENT running tick [{tick.TickID}] with {string.Join(',', tick.Commands.Select(x => x.Type.ToString()))}");
                RunningCatchup = tick.RunningCatchup;
                InternalTick(vm, tick);
                LastTickExecuted = true;
                if (vm.FSOVAsyncLoading)
                {
                    //we ran the load async, but not anything else

                    //right now we assume the sync tick is by itself, and sets "runTick" to false anyways
                    //so it does not need to be requeued
                    return false;
                }
                if (timer.ElapsedMilliseconds > timeBudgetMs)
                {
                    timer.Stop();
                    if (soloOffline && vm.Ready && vm.SpeedMultiplier > 1)
                    {
                        LastTickHitBudget = true;
                        UpdateSoloBacklog(vm);
                        return true;
                    }
                    if (TickBuffer.Count > 30 || !vm.Context.Ready)
                    {
                        OnStateChange(2, tick.TickID / (float)(tick.TickID + TickBuffer.Count));
                        return false;
                    }
                    else if(!vm.Ready)
                    {
                        OnStateChange(3, 0f);
                    }
                    return true;
                }
            }

            UpdateSoloBacklog(vm);

            if (!vm.Ready)
            {
                if (ExecutedAnything && vm.Context.Ready)
                {
                    OnStateChange(3, 0f);
                    return true;
                }
                else return false;
            }
            return true;
            
        }

        public void ServerMessage(VMNetMessage message)
        {
            lock (ServerMessages)
            {
                ServerMessages.Enqueue(message);
            }
        }

        private void HandleNet()
        {
            lock (ServerMessages)
            {
                var packets = ServerMessages;
                while (packets.Count > 0)
                {
                    HandleServerMessage(packets.Dequeue());
                }
            }
        }

        private void HandleServerMessage(VMNetMessage message)
        {
            if (message.Type == VMNetMessageType.Direct)
            {
                var cmd = new VMNetCommand();
                try
                {
                    using (var reader = new BinaryReader(new MemoryStream(message.Data)))
                    {
                        cmd.Deserialize(reader);
                    }
                    cmd.Command.Execute(VMHook, VMHook.GetAvatarByPersist(cmd.Command.ActorUID));
                }
                catch (Exception e)
                {
                    CloseReason = VMCloseNetReason.NetExceptionDirect;
                    CloseString = "An exception occurred while running a direct tick from the server, so the lot connection was terminated: \n\n" + e.ToString();
                    Shutdown();
                    return;
                }
            }
            else
            {
                var runningCatchup = message.Type == VMNetMessageType.CatchupTick;
                var tick = new VMNetTickList();
                try
                {
                    using (var reader = new BinaryReader(new MemoryStream(message.Data)))
                    {
                        tick.Deserialize(reader);
                    }
                }
                catch (Exception e)
                {
                    CloseReason = VMCloseNetReason.NetException;
                    CloseString = "An exception occurred while running a broadcast tick from the server, so the lot connection was terminated: \n\n" + e.ToString();
                    Shutdown();
                    return;
                }

                if (IsSoloOffline && !runningCatchup && tick.Ticks.Count > 0)
                {
                    int speed = Math.Max(1, VMHook?.SpeedMultiplier ?? 1);
                    int expected = (speed > 1) ? ((speed + 1) / 2) : BASE_TICKS_PER_PACKET;
                    int maxBuffer = Math.Max(BASE_TICKS_PER_PACKET * 2, expected * 2);
                    if (TicksPerPacket != expected)
                    {
                        TicksPerPacket = expected;
                        TicksSinceCloseCall = 0;
                    }
                    if (BufferSize < expected) BufferSize = expected;
                    else if (BufferSize > maxBuffer) BufferSize = maxBuffer;
                }
                else if (tick.Ticks.Count > TicksPerPacket)
                {
                    TicksPerPacket = tick.Ticks.Count;

                    TicksSinceCloseCall = 0;
                    BufferSize = Math.Max(BufferSize, TicksPerPacket * 2);
                }

                for (int i = 0; i < tick.Ticks.Count; i++)
                {
                    tick.Ticks[i].ImmediateMode = tick.ImmediateMode;
                    tick.Ticks[i].RunningCatchup = runningCatchup;
                    TickBuffer.Enqueue(tick.Ticks[i]);
                }
            }
        }

        public override string GetUserIP(uint uid)
        {
            return "remote";
        }

        public override void SendDirectCommand(uint pid, VMNetCommandBodyAbstract cmd)
        {
            //should not be used by client.
            throw new NotImplementedException();
        }
    }
}
