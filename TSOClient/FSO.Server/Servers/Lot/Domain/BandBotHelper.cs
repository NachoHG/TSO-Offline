namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure helper for cooperative Band / Jam Session bot logic and temporary 1x speed lock rules.
    /// </summary>
    internal static class BandBotHelper
    {
        public static int GetInstrumentSlotForNote(byte note)
        {
            if (note < 1 || note > 8)
                return -1;
            return (note - 1) / 2;
        }

        public static bool TrySelectBotNote(int botSlot, byte? expectedNote, out byte noteToPlay)
        {
            noteToPlay = 0;
            if (botSlot < 0 || botSlot > 3 || !expectedNote.HasValue)
                return false;

            byte candidate = expectedNote.Value;
            if (GetInstrumentSlotForNote(candidate) != botSlot)
                return false;

            noteToPlay = candidate;
            return true;
        }

        public static bool TryChooseBotVote(bool? humanRockOn, out bool botRockOn)
        {
            if (!humanRockOn.HasValue)
            {
                botRockOn = false;
                return false;
            }

            botRockOn = humanRockOn.Value;
            return true;
        }

        public static bool ShouldLockSpeedToNormal(
            bool isSoloOffline,
            bool enableCoopBots,
            bool hasActiveBandSession)
        {
            return isSoloOffline && enableCoopBots && hasActiveBandSession;
        }
    }
}
