using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    internal enum FactoryActionKind
    {
        None,
        Repair,
        Activate,
        GetTool,
        Diagnose,
        LeaveBelt,
    }

    internal sealed class FactoryStation
    {
        public short Id;
        public int BeltIndex;
        public int TileX;
        public int TileY;
        /// <summary>Seconds of activation left. It is used up by a single robot and cannot be renewed before it reaches 0.</summary>
        public int SecondsActive;
        public bool Broken;
        public bool Diagnosed;
        /// <summary>Tools the diagnosed station still needs (0 = already applied).</summary>
        public int[] PendingTools = [];
        /// <summary>A human is using it, walking to it or has it in the queue.</summary>
        public bool HumanClaimed;
        /// <summary>Ticks since the fault appeared or was last worked on by a human.</summary>
        public long FaultAgeTicks = long.MaxValue;
    }

    internal sealed class FactoryToolStation
    {
        public short Id;
        public int Tool;
        public int TileX;
        public int TileY;
        public bool HumanClaimed;
    }

    /// <param name="WaitTicks">How long it has been stuck in a station, or -1 while it moves or is being processed.</param>
    internal readonly record struct FactoryRobot(int BeltIndex, int WaitTicks);

    internal sealed class FactoryWorker
    {
        public uint Id;
        public bool IsHuman;
        public bool Idle;
        public bool OnBelt;
        public int TileX;
        public int TileY;
        /// <summary>Tool in hand, 0 if none.</summary>
        public int HeldTool;
        /// <summary>False when a human keeps a tool without using it, so that a bot can fetch another one.</summary>
        public bool DeliversTool = true;
        /// <summary>Order in progress. Its target is reserved for everybody else.</summary>
        public FactoryActionKind Order;
        public short OrderTargetId;
        public int OrderTool;
    }

    internal sealed class FactorySnapshot
    {
        public List<FactoryStation> Stations = [];
        public List<FactoryToolStation> Tools = [];
        public List<FactoryRobot> Robots = [];
        public List<FactoryWorker> Workers = [];
        /// <summary>Ticks until the next robot enters the belt, or -1 when the round ends first.</summary>
        public int TicksToNextRobot = -1;
        /// <summary>Targets a worker could not reach a moment ago.</summary>
        public HashSet<(uint WorkerId, short TargetId)> Unreachable = [];
    }

    internal readonly record struct FactoryDecision(uint WorkerId, FactoryActionKind Kind, short TargetId, int Tool);

    /// <summary>
    /// Pure decisions for the Robot Factory bots: it reads a snapshot of stations, robots and workers and hands out the
    /// next order to every idle bot. It never touches the VM.
    /// </summary>
    internal static class RobotFactoryBotPlanner
    {
        /// <summary>Faults belong to the player first. Bots step in after 8 seconds, or at once if a robot is stuck there.</summary>
        public const long HUMAN_FAULT_PRIORITY_TICKS = 30 * 8;

        internal const int ROBOT_TICKS_PER_TILE = 16;
        internal const int ROBOT_PROCESS_TICKS = 150;
        internal const int WALK_TICKS_PER_TILE = 9;
        internal const int PREVENTIVE_WINDOW_TICKS = 30 * 20;

        private const int RANK_REPAIR = 0;
        private const int RANK_BLOCKED = 1;
        private const int RANK_GET_TOOL = 2;
        private const int RANK_PREVENTIVE = 3;
        private const int RANK_DIAGNOSE = 4;
        private const int DROPS_NEEDED_TOOL_COST = 2000;
        private const int WAIT_TICKS_PER_WALK_TICK = 4; // the longer a robot is stuck, the farther a bot will go for it

        /// <summary>Assigns the best (bot, action) pair, reserves it and repeats until no idle bot has anything to do.</summary>
        public static List<FactoryDecision> Plan(FactorySnapshot snapshot)
        {
            var decisions = new List<FactoryDecision>();
            var idle = snapshot.Workers.Where(w => !w.IsHuman && w.Idle && w.Order == FactoryActionKind.None).ToList();
            var orders = snapshot.Workers
                .Where(w => w.Order != FactoryActionKind.None)
                .Select(w => new FactoryDecision(w.Id, w.Order, w.OrderTargetId, w.OrderTool))
                .ToList();

            while (idle.Count > 0)
            {
                FactoryDecision best = default;
                (int Rank, int Cost) bestScore = (int.MaxValue, int.MaxValue);
                foreach (var bot in idle)
                {
                    foreach (var (decision, rank, cost) in GetOptions(snapshot, bot, orders))
                    {
                        if (rank > bestScore.Rank || (rank == bestScore.Rank && cost >= bestScore.Cost)) continue;
                        best = decision;
                        bestScore = (rank, cost);
                    }
                }
                if (best.Kind == FactoryActionKind.None) break;

                decisions.Add(best);
                orders.Add(best);
                idle.RemoveAll(b => b.Id == best.WorkerId);
            }

            foreach (var bot in idle)
            {
                if (bot.OnBelt)
                    decisions.Add(new FactoryDecision(bot.Id, FactoryActionKind.LeaveBelt, 0, 0));
            }
            return decisions;
        }

        /// <summary>An order that lost its purpose before the bot got to use the object, usually because the player was faster.</summary>
        public static bool IsOrderObsolete(FactorySnapshot snapshot, FactoryWorker bot)
        {
            switch (bot.Order)
            {
                case FactoryActionKind.Activate:
                case FactoryActionKind.Diagnose:
                case FactoryActionKind.Repair:
                    var station = snapshot.Stations.Find(s => s.Id == bot.OrderTargetId);
                    if (station == null || station.HumanClaimed) return true;
                    if (bot.Order == FactoryActionKind.Activate) return station.Broken || station.SecondsActive > 0;
                    if (bot.Order == FactoryActionKind.Diagnose) return !station.Broken || station.Diagnosed;
                    return !Needs(station, bot.HeldTool);
                case FactoryActionKind.GetTool:
                    var tool = snapshot.Tools.Find(t => t.Id == bot.OrderTargetId);
                    return tool == null || tool.HumanClaimed || !snapshot.Stations.Any(s => Needs(s, bot.OrderTool));
                default:
                    return false;
            }
        }

        private static IEnumerable<(FactoryDecision Decision, int Rank, int Cost)> GetOptions(
            FactorySnapshot snapshot, FactoryWorker bot, List<FactoryDecision> orders)
        {
            bool holdsNeededTool = snapshot.Stations.Any(s => Needs(s, bot.HeldTool));

            foreach (var station in snapshot.Stations)
            {
                if (station.HumanClaimed
                    || snapshot.Unreachable.Contains((bot.Id, station.Id))
                    || orders.Any(o => o.TargetId == station.Id && o.Kind != FactoryActionKind.GetTool))
                    continue;

                int walk = GetWalkTicks(bot.TileX, bot.TileY, station.TileX, station.TileY);
                int eta = GetRobotEtaTicks(snapshot, station);
                bool blocked = eta == 0;
                int urgency = GetWaitTicks(snapshot, station) / WAIT_TICKS_PER_WALK_TICK;

                if (Needs(station, bot.HeldTool))
                {
                    yield return (new FactoryDecision(bot.Id, FactoryActionKind.Repair, station.Id, bot.HeldTool), RANK_REPAIR, walk);
                }
                else if (station.Broken && !station.Diagnosed)
                {
                    // Diagnosing also empties the hands.
                    if (blocked || (station.FaultAgeTicks >= HUMAN_FAULT_PRIORITY_TICKS && !holdsNeededTool))
                    {
                        yield return (new FactoryDecision(bot.Id, FactoryActionKind.Diagnose, station.Id, 0),
                            blocked ? RANK_BLOCKED : RANK_DIAGNOSE,
                            walk - urgency + (holdsNeededTool ? DROPS_NEEDED_TOOL_COST : 0));
                    }
                }
                else if (!station.Broken && station.SecondsActive <= 0 && eta >= 0)
                {
                    if (blocked)
                    {
                        yield return (new FactoryDecision(bot.Id, FactoryActionKind.Activate, station.Id, 0),
                            RANK_BLOCKED, walk - urgency + (holdsNeededTool ? DROPS_NEEDED_TOOL_COST : 0));
                    }
                    else if (!holdsNeededTool && eta - walk < PREVENTIVE_WINDOW_TICKS)
                    {
                        yield return (new FactoryDecision(bot.Id, FactoryActionKind.Activate, station.Id, 0), RANK_PREVENTIVE, eta + walk);
                    }
                }
            }

            if (holdsNeededTool) yield break;

            foreach (var station in snapshot.Stations)
            {
                if (!station.Broken || !station.Diagnosed || station.HumanClaimed) continue;
                bool blocked = GetRobotEtaTicks(snapshot, station) == 0;
                int urgency = GetWaitTicks(snapshot, station) / WAIT_TICKS_PER_WALK_TICK;
                if (!blocked && station.FaultAgeTicks < HUMAN_FAULT_PRIORITY_TICKS) continue;

                foreach (int tool in station.PendingTools.Where(t => t > 0).Distinct())
                {
                    if (CountCarriers(snapshot, orders, tool) >= CountNeeded(snapshot, tool)) continue;
                    foreach (var source in snapshot.Tools)
                    {
                        if (source.Tool != tool || source.HumanClaimed
                            || snapshot.Unreachable.Contains((bot.Id, source.Id))
                            || orders.Any(o => o.TargetId == source.Id && o.Kind == FactoryActionKind.GetTool))
                            continue;
                        int walk = GetWalkTicks(bot.TileX, bot.TileY, source.TileX, source.TileY)
                            + GetWalkTicks(source.TileX, source.TileY, station.TileX, station.TileY);
                        yield return (new FactoryDecision(bot.Id, FactoryActionKind.GetTool, source.Id, tool),
                            blocked ? RANK_BLOCKED : RANK_GET_TOOL, walk - urgency);
                    }
                }
            }
        }

        private static bool Needs(FactoryStation station, int tool)
        {
            return tool > 0 && station.Broken && station.Diagnosed && station.PendingTools.Contains(tool);
        }

        private static int CountNeeded(FactorySnapshot snapshot, int tool)
        {
            return snapshot.Stations.Where(s => s.Broken && s.Diagnosed).Sum(s => s.PendingTools.Count(t => t == tool));
        }

        private static int CountCarriers(FactorySnapshot snapshot, List<FactoryDecision> orders, int tool)
        {
            return snapshot.Workers.Count(w => w.HeldTool == tool && w.DeliversTool)
                + orders.Count(o => o.Kind == FactoryActionKind.GetTool && o.Tool == tool);
        }

        /// <summary>Ticks until a robot needs the station: 0 when one is already stuck in it, -1 when none is coming.</summary>
        internal static int GetRobotEtaTicks(FactorySnapshot snapshot, FactoryStation station)
        {
            int best = int.MaxValue;
            foreach (var robot in snapshot.Robots)
            {
                if (robot.BeltIndex == station.BeltIndex && robot.WaitTicks >= 0) return 0;
                if (robot.BeltIndex >= 0 && robot.BeltIndex < station.BeltIndex)
                    best = Math.Min(best, GetTravelTicks(snapshot, robot.BeltIndex, station.BeltIndex));
            }
            if (best == int.MaxValue && snapshot.TicksToNextRobot >= 0)
                best = snapshot.TicksToNextRobot + GetTravelTicks(snapshot, 0, station.BeltIndex);
            return best == int.MaxValue ? -1 : Math.Max(1, best);
        }

        private static int GetWaitTicks(FactorySnapshot snapshot, FactoryStation station)
        {
            return Math.Max(0, snapshot.Robots.Where(r => r.BeltIndex == station.BeltIndex).Select(r => r.WaitTicks).DefaultIfEmpty(0).Max());
        }

        private static int GetTravelTicks(FactorySnapshot snapshot, int from, int to)
        {
            int stationsBetween = snapshot.Stations.Count(s => s.BeltIndex >= from && s.BeltIndex < to);
            return (to - from) * ROBOT_TICKS_PER_TILE + stationsBetween * ROBOT_PROCESS_TICKS;
        }

        private static int GetWalkTicks(int fromX, int fromY, int toX, int toY)
        {
            return (Math.Abs(fromX - toX) + Math.Abs(fromY - toY)) * WALK_TICKS_PER_TILE;
        }

        /// <summary>
        /// Follows the belt from its first tile. Same rule as the robots: the next tile is the belt neighbour that is not
        /// the previous one. Returns the position of every tile along the way.
        /// </summary>
        public static Dictionary<(int X, int Y), int> TraceBelt((int X, int Y) start, ISet<(int X, int Y)> beltTiles)
        {
            var order = new Dictionary<(int X, int Y), int>();
            var current = start;
            while (beltTiles.Contains(current) && order.TryAdd(current, order.Count))
            {
                var next = new[] { (current.X, current.Y - 1), (current.X + 1, current.Y), (current.X, current.Y + 1), (current.X - 1, current.Y) }
                    .Where(t => beltTiles.Contains(t) && !order.ContainsKey(t))
                    .ToList();
                if (next.Count == 0) break;
                current = next[0];
            }
            return order;
        }
    }
}
