using System.IO;

namespace FSO.SimAntics.NetPlay.Model.Commands
{
    public class VMNetSetSpeedCmd : VMNetCommandBodyAbstract
    {
        public const int ULTRA_SPEED = 6;

        public int SpeedMultiplier;

        public static bool IsValidSpeed(int speed)
        {
            return speed == 0 || speed == 1 || speed == 3 || speed == ULTRA_SPEED;
        }

        public override bool Execute(VM vm, VMAvatar caller)
        {
            if (!IsValidSpeed(SpeedMultiplier)) return false;
            vm.SpeedMultiplier = SpeedMultiplier;
            vm.ResetTickAlign();
            vm.Driver?.OnSpeedChanged(SpeedMultiplier);
            return true;
        }

        public override bool Verify(VM vm, VMAvatar caller)
        {
            if (!IsValidSpeed(SpeedMultiplier)) return false;
            if (!FromNet) return true; // Server-initiated reset (e.g. second player joined)
            if (!vm.AllowSpeedControl) return false;
            return caller != null;
        }

        public override void Deserialize(BinaryReader reader)
        {
            base.Deserialize(reader);
            SpeedMultiplier = reader.ReadInt32();
        }

        public override void SerializeInto(BinaryWriter writer)
        {
            base.SerializeInto(writer);
            writer.Write(SpeedMultiplier);
        }
    }
}
