using System;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure helper for cooperative Nightclub JobLot (DJ <-> Dancer) partner pairing and actions.
    /// </summary>
    internal static class NightclubBotHelper
    {
        public const short JOB_ID_NIGHTCLUB_DJ = 4;
        public const short JOB_ID_NIGHTCLUB_DANCER = 5;

        public static short GetPartnerJobId(short humanJobId)
        {
            if (humanJobId == JOB_ID_NIGHTCLUB_DJ) return JOB_ID_NIGHTCLUB_DANCER;
            if (humanJobId == JOB_ID_NIGHTCLUB_DANCER) return JOB_ID_NIGHTCLUB_DJ;
            return 0;
        }

        public static string EncodeDJTarget(int winningValue)
        {
            int clamped = Math.Clamp(winningValue, 0, 63);
            int d0 = clamped / 16;
            int d1 = (clamped / 4) % 4;
            int d2 = clamped % 4;
            return string.Concat((char)('0' + d0), (char)('0' + d1), (char)('0' + d2));
        }

        public static bool TryChooseNextDJButton(
            string[] currentPatterns,
            int[] winningPatterns,
            bool varyForFreshness,
            int cycleStep,
            out string buttonPayload)
        {
            buttonPayload = null;
            if (currentPatterns == null || winningPatterns == null
                || currentPatterns.Length < 4 || winningPatterns.Length < 4)
            {
                return false;
            }

            for (int cat = 0; cat < 4; cat++)
            {
                string current = currentPatterns[cat];
                if (string.IsNullOrEmpty(current) || current.Length < 3)
                    continue;

                string target = EncodeDJTarget(winningPatterns[cat]);
                for (int digitPos = 0; digitPos < 3; digitPos++)
                {
                    if (current[digitPos] != target[digitPos])
                    {
                        buttonPayload = string.Concat(
                            (char)('0' + cat),
                            (char)('0' + digitPos),
                            target[digitPos]);
                        return true;
                    }
                }
            }

            if (varyForFreshness)
            {
                int cat = ((cycleStep % 4) + 4) % 4;
                string target = EncodeDJTarget(winningPatterns[cat]);
                int targetLast = target[2] - '0';
                int altLast = (targetLast + 1) % 4;
                buttonPayload = string.Concat(
                    (char)('0' + cat),
                    '2',
                    (char)('0' + altLast));
                return true;
            }

            return false;
        }

        public static bool ChooseNextDanceButton(
            int[] winningPatterns,
            int[] correctDances,
            int lastDancePattern,
            out int chosenPattern,
            out string buttonPayload)
        {
            chosenPattern = -1;
            buttonPayload = null;
            if (winningPatterns == null || winningPatterns.Length < 3)
                return false;

            // Priority 1: uncompleted winning dance pattern different from the last executed dance.
            if (correctDances != null && correctDances.Length >= 3)
            {
                for (int i = 0; i < 3; i++)
                {
                    int p = winningPatterns[i];
                    if (p >= 0 && p <= 23 && correctDances[i] == 0 && p != lastDancePattern)
                    {
                        chosenPattern = p;
                        break;
                    }
                }

                if (chosenPattern < 0)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        int p = winningPatterns[i];
                        if (p >= 0 && p <= 23 && correctDances[i] == 0)
                        {
                            chosenPattern = p;
                            break;
                        }
                    }
                }
            }

            // Priority 2: rotate among the 3 winning dances avoiding immediate repetition to keep freshness high.
            if (chosenPattern < 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    int p = winningPatterns[i];
                    if (p >= 0 && p <= 23 && p != lastDancePattern)
                    {
                        chosenPattern = p;
                        break;
                    }
                }
            }

            if (chosenPattern < 0)
            {
                int fallback = winningPatterns[0];
                if (fallback < 0 || fallback > 23)
                    return false;
                chosenPattern = fallback;
            }

            // UINCDanceFloorEOD sends (danceOneBased + 1) => 0-based pattern + 2 ("2".."25").
            buttonPayload = (chosenPattern + 2).ToString();
            return true;
        }
    }
}
