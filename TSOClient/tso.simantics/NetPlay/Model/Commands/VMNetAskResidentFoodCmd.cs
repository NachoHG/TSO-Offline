using FSO.SimAntics.Model.TSOPlatform;
using System.IO;

namespace FSO.SimAntics.NetPlay.Model.Commands
{
    /// <summary>
    /// Client-to-server request in Solo Offline mode asking a real resident NPC
    /// on a visited lot to prepare a Group Meal.
    /// </summary>
    public class VMNetAskResidentFoodCmd : VMNetCommandBodyAbstract
    {
        public uint TargetResidentUID;

        public override bool Verify(VM vm, VMAvatar caller)
        {
            if (vm == null || vm.TSOState == null)
                return false;
            if (!vm.TSOState.Flags.HasFlag(VMTSOLotStateFlags.SoloOffline))
                return false;
            if (caller == null || caller.Dead || caller.KillTimeout != -1)
                return false;
            if ((caller.TSOState as VMTSOAvatarState)?.IsSpectator == true)
                return false;
            if (TargetResidentUID == 0 || TargetResidentUID == caller.PersistID)
                return false;

            bool callerIsLotResident = vm.TSOState.OwnerID == caller.PersistID
                || (vm.TSOState.Roommates?.Contains(caller.PersistID) ?? false);
            if (callerIsLotResident)
                return false;

            var target = vm.GetAvatarByPersist(TargetResidentUID);
            if (target == null || target.Dead || target.KillTimeout != -1)
                return false;

            if (target.TSOState is not VMTSOAvatarState targetState)
                return false;

            if (!targetState.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc))
                return false;

            return targetState.Permissions >= VMTSOAvatarPermissions.Roommate
                && targetState.Permissions <= VMTSOAvatarPermissions.Owner;
        }

        public override bool Execute(VM vm, VMAvatar caller)
        {
            vm.SignalGenericVMEvt(VMEventType.SoloOfflineAskFood, this);
            return true;
        }

        public override void SerializeInto(BinaryWriter writer)
        {
            base.SerializeInto(writer);
            writer.Write(TargetResidentUID);
        }

        public override void Deserialize(BinaryReader reader)
        {
            base.Deserialize(reader);
            TargetResidentUID = reader.ReadUInt32();
        }
    }
}
