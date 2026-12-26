using FSO.SimAntics.NetPlay.EODs.Utils;
using System;
using System.Collections.Generic;
using System.Text;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure helper for cooperative 2-Person Maze (Logic guide & Charisma runner) decisions.
    /// </summary>
    internal static class MazeBotHelper
    {
        public const long MANUAL_OVERRIDE_PAUSE_TICKS = 180; // 6 sim seconds pause on auto-BFS after each manual human command
        public const long MANUAL_QUEUE_STEP_TICKS = 10;      // ~0.33 s minimum spacing between queued manual commands

        public static bool ShouldAutoStep(
            long simTick,
            long nextAutoMoveTick,
            long autoResumeTick,
            bool hasPendingManualCommand)
        {
            if (hasPendingManualCommand)
                return false;
            if (simTick < autoResumeTick)
                return false;
            if (simTick < nextAutoMoveTick)
                return false;
            return true;
        }

        public static string BuildCharismaFeedbackMessage(
            AbstractMazeCellCardinalDirections direction,
            bool moved,
            int remainingSteps = -1)
        {
            string dirName = FormatDirectionSpanish(direction);
            if (!moved)
                return $"¡Pared al {dirName}!";
            if (remainingSteps == 1)
                return $"Voy al {dirName} (queda 1 paso).";
            if (remainingSteps > 1)
                return $"Voy al {dirName} (quedan {remainingSteps} pasos).";
            return $"Voy al {dirName}.";
        }

        public static string BuildGuideMessage(
            IReadOnlyList<AbstractMazeCellCardinalDirections> remainingDirections,
            int maxSegments = 3)
        {
            if (remainingDirections == null || remainingDirections.Count == 0)
                return null;

            if (remainingDirections.Count == 1)
                return $"Laberinto: 1 paso al {FormatDirectionSpanish(remainingDirections[0])} para salir.";

            int total = remainingDirections.Count;
            int limit = Math.Max(1, maxSegments);
            var sb = new StringBuilder();
            sb.Append("Laberinto: ");

            int idx = 0;
            int segments = 0;
            while (idx < total && segments < limit)
            {
                var dir = remainingDirections[idx];
                int run = 1;
                while (idx + run < total && remainingDirections[idx + run] == dir)
                    run++;

                if (segments > 0)
                    sb.Append(", ");
                sb.Append(FormatDirectionSpanish(dir));
                sb.Append(' ');
                sb.Append(run);

                idx += run;
                segments++;
            }

            sb.Append(" (quedan ");
            sb.Append(total);
            sb.Append(total == 1 ? " paso)" : " pasos)");
            return sb.ToString();
        }

        public static string FormatDirectionSpanish(AbstractMazeCellCardinalDirections direction)
        {
            return direction switch
            {
                AbstractMazeCellCardinalDirections.North => "Norte",
                AbstractMazeCellCardinalDirections.South => "Sur",
                AbstractMazeCellCardinalDirections.East => "Este",
                AbstractMazeCellCardinalDirections.West => "Oeste",
                _ => "?",
            };
        }

        public static bool TryParseDirectionCommand(string message, out AbstractMazeCellCardinalDirections direction)
        {
            direction = AbstractMazeCellCardinalDirections.North;
            if (string.IsNullOrWhiteSpace(message))
                return false;

            string trimmed = message.Trim();
            if (trimmed.Length > 16)
                return false;

            // Extract first word token stripping simple punctuation.
            int end = 0;
            while (end < trimmed.Length && char.IsLetter(trimmed[end]))
                end++;

            if (end == 0)
                return false;

            string token = trimmed.Substring(0, end).ToLowerInvariant();
            switch (token)
            {
                case "n":
                case "norte":
                case "north":
                case "arriba":
                case "up":
                    direction = AbstractMazeCellCardinalDirections.North;
                    return true;
                case "s":
                case "sur":
                case "south":
                case "abajo":
                case "down":
                    direction = AbstractMazeCellCardinalDirections.South;
                    return true;
                case "e":
                case "este":
                case "east":
                case "derecha":
                case "right":
                    direction = AbstractMazeCellCardinalDirections.East;
                    return true;
                case "o":
                case "w":
                case "oeste":
                case "west":
                case "izquierda":
                case "left":
                    direction = AbstractMazeCellCardinalDirections.West;
                    return true;
                default:
                    return false;
            }
        }

        public static AbstractMazeCellCardinalDirections? ChooseNextCharismaStep(
            IReadOnlyList<AbstractMazeCellCardinalDirections> remainingDirections,
            AbstractMazeCellCardinalDirections? humanRequestedDirection)
        {
            if (humanRequestedDirection.HasValue)
                return humanRequestedDirection.Value;

            if (remainingDirections == null || remainingDirections.Count == 0)
                return null;

            return remainingDirections[0];
        }
    }
}
