using FSO.SimAntics.Model;

namespace FSO.SimAntics.Model.TSOPlatform
{
    /// <summary>
    /// SoloOffline: keeps the native carpool of jobcontroller.iff available for the player.
    ///
    /// The controller polls each trade during the hour before the shift, from a random minute that it rolls when the lot
    /// loads. On the first poll it marks the car as sent even if no resident has that job, so a player who takes the job
    /// or arrives home later in that hour never gets a car until the lot is loaded again.
    ///
    /// Only call this from code that runs on the same tick on the client and the server (commands and primitives).
    /// </summary>
    public static class VMSoloCarpool
    {
        public const uint JOB_CONTROLLER_GUID = 0x3161BB5B;

        // jobcontroller.iff attributes.
        public const int ATTR_ROBOT_SENT_CAR = 6;
        public const int ATTR_RESTAURANT_SENT_CAR = 7;
        public const int ATTR_NIGHTCLUB_SENT_CAR = 8;
        public const int ATTR_CARPOOL_MINUTE = 10;

        /// <summary>
        /// Attribute that marks the car of a job as sent, or -1 if the job has no carpool.
        /// </summary>
        public static int GetSentCarAttribute(short jobID)
        {
            return jobID switch
            {
                1 => ATTR_ROBOT_SENT_CAR,
                2 => ATTR_RESTAURANT_SENT_CAR,
                4 or 5 => ATTR_NIGHTCLUB_SENT_CAR,
                _ => -1
            };
        }

        /// <summary>
        /// Lets the controller send the car for this player's job again, from the start of the hour before the shift.
        /// The controller still checks the time, that the Sim lives here and that no car is already waiting.
        /// </summary>
        public static void Rearm(VM vm, VMAvatar avatar)
        {
            if (avatar == null || vm.TSOState?.Flags.HasFlag(VMTSOLotStateFlags.SoloOffline) != true) return;
            if (avatar.AvatarState?.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc) != false) return;
            if (avatar.GetPersonData(VMPersonDataVariable.IsHousemate) == 0) return;

            var sentCar = GetSentCarAttribute(avatar.GetPersonData(VMPersonDataVariable.OnlineJobID));
            if (sentCar == -1) return;

            var controllers = vm.Context.ObjectQueries.GetObjectsByGUID(JOB_CONTROLLER_GUID);
            if (controllers == null) return;
            foreach (var controller in controllers)
            {
                controller.SetAttribute(sentCar, 0);
                controller.SetAttribute(ATTR_CARPOOL_MINUTE, 0);
            }
        }
    }
}
