using FSO.LotView.Model;
using FSO.SimAntics;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// How workers get into the nightclub. The front door only lets the crowd through, so an avatar sent straight to the dance
    /// floor gets stuck there. Workers clock in at the staff door, and some clubs (nightclub01_00, nightclub03_00) only connect
    /// the staff room to the floor through teleporters paired by GroupID.
    /// </summary>
    internal static class NightclubStaffRoute
    {
        private const uint GUID_TELEPORTER = 0x96A776CE;
        private const ushort INTERACTION_TELEPORT = 8;
        private const ushort INTERACTION_RUN_HERE = 4;
        private const int TELEPORT_COST = 10 * 16; // the animation takes as long as walking about ten tiles
        private const string STAFF_DOOR_IFF = "oj-doors.iff";
        private const int MAX_WALK = 8 * 16;
        private const int TILE_SEARCH_RADIUS = 6;
        private const int TILE_CHOICES = 4;
        private const int WANTED_CLEARANCE = 3 * 16;

        // Front doors for the crowd: Tiki, Glass and Warehouse.
        private static readonly HashSet<uint> CrowdDoorGuids = [0xE13D1E39, 0xBE77F24B, 0xEAB508F8];

        /// <summary>True while the worker still has to clock in. Lots without a staff door do not need it.</summary>
        public static bool NeedsClockIn(VM lot, VMAvatar avatar)
        {
            return !JobLotBotCoordinator.IsClockedIn(avatar) && FindStaffDoor(lot) != null;
        }

        /// <summary>Walk to a free spot in the staff room. The door rejects workers while a round is running.</summary>
        public static bool TryGetClockInStep(VM lot, VMAvatar avatar, Random rng, out VMNetCommandBodyAbstract command)
        {
            command = null;
            if (lot.TSOState.JobUI?.Mode is VMTSOJobMode.Round or VMTSOJobMode.AfterWork) return false;
            var door = FindStaffDoor(lot);
            if (door == null) return false;

            return TryGetWalkStep(lot, avatar, door, rng, out command);
        }

        /// <summary>Walk to a free tile near the target, never in the way of a door or of anyone using a teleporter.</summary>
        public static bool TryGetWalkStep(VM lot, VMAvatar avatar, VMEntity target, Random rng, out VMNetCommandBodyAbstract command)
        {
            command = null;
            ushort room = lot.Context.GetRoomAt(target.Position);
            var teleporters = FindTeleporters(lot).Where(t => lot.Context.GetRoomAt(t.Position) == room).ToList();
            int GetClearance(LotTilePos tile) => teleporters.Select(t => GetFlatDistance(tile, t.Position)).Append(WANTED_CLEARANCE).Min();

            var tiles = new List<LotTilePos>();
            for (int dy = -TILE_SEARCH_RADIUS; dy <= TILE_SEARCH_RADIUS; dy++)
            {
                for (int dx = -TILE_SEARCH_RADIUS; dx <= TILE_SEARCH_RADIUS; dx++)
                {
                    if (Math.Abs(dx) + Math.Abs(dy) < 2) continue; // keep the doorway clear
                    var tile = LotTilePos.FromBigTile((short)(target.Position.TileX + dx), (short)(target.Position.TileY + dy), target.Position.Level);
                    if (!lot.Context.IsOutOfBounds(tile) && lot.Context.GetRoomAt(tile) == room && !lot.Context.SolidToAvatars(tile).Solid)
                        tiles.Add(tile);
                }
            }
            if (tiles.Count == 0) return false;

            int best = tiles.Max(GetClearance);
            var choices = tiles.Where(t => GetClearance(t) == best).OrderBy(t => GetFlatDistance(t, target.Position)).Take(TILE_CHOICES).ToList();
            var chosen = choices[rng.Next(choices.Count)];
            command = new VMNetGotoCmd
            {
                ActorUID = avatar.PersistID,
                Interaction = INTERACTION_RUN_HERE,
                x = chosen.x,
                y = chosen.y,
                level = chosen.Level,
            };
            return true;
        }

        /// <summary>The teleporter to use next, or false when the target can be reached on foot.</summary>
        public static bool TryGetTeleportStep(VM lot, VMAvatar avatar, VMEntity target, out VMNetCommandBodyAbstract command)
        {
            command = null;
            var teleporters = FindTeleporters(lot);
            if (teleporters.Count == 0) return false;

            if (!FindFirstTeleporter(lot, avatar.Position, target.Position, teleporters, out var next) || next == null) return false;

            command = new VMNetInteractionCmd
            {
                ActorUID = avatar.PersistID,
                CalleeID = next.ObjectID,
                Interaction = INTERACTION_TELEPORT,
            };
            return true;
        }

        /// <summary>
        /// The station of a player who has just come out of a teleporter: the closest one. Going through takes so long that a
        /// partner who waits for the player to be in place can miss the start of the round, and then a stand-in keeps the spot.
        /// It says nothing until the player is out, because a partner queueing at the same teleporter would hold them up.
        /// </summary>
        public static VMEntity PredictStation(VM lot, VMAvatar human, Func<VMEntity, bool> isStation)
        {
            if (FindStaffDoor(lot) is not { } door || NeedsClockIn(lot, human) || FindTeleporters(lot).Count == 0) return null;
            if (human.Position == LotTilePos.OUT_OF_WORLD || lot.Context.GetRoomAt(human.Position) == lot.Context.GetRoomAt(door.Position)) return null;
            return lot.Entities
                .Where(e => !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD && isStation(e))
                .OrderBy(e => GetFlatDistance(e.Position, human.Position))
                .FirstOrDefault(e => GetFlatDistance(e.Position, human.Position) <= MAX_WALK);
        }

        /// <summary>The staff door, when the player is in the staff room choosing which teleporter to take. Otherwise null.</summary>
        public static VMEntity FindMeetingPoint(VM lot, VMAvatar human)
        {
            if (FindStaffDoor(lot) is not { } door || NeedsClockIn(lot, human) || FindTeleporters(lot).Count == 0) return null;
            bool inStaffRoom = human.Position != LotTilePos.OUT_OF_WORLD && lot.Context.GetRoomAt(human.Position) == lot.Context.GetRoomAt(door.Position);
            return inStaffRoom ? door : null;
        }

        private static List<VMEntity> FindTeleporters(VM lot)
        {
            return lot.Entities
                .Where(e => GetGuid(e) == GUID_TELEPORTER && !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD)
                .ToList();
        }

        private static VMEntity FindOtherEnd(VMEntity teleporter, List<VMEntity> teleporters)
        {
            short color = teleporter.GetValue(VMStackObjectVariable.GroupID);
            return teleporters.Find(t => t != teleporter && t.GetValue(VMStackObjectVariable.GroupID) == color);
        }

        /// <summary>
        /// Shortest way over the rooms, never through the front door. Distance matters: in nightclub01_00 every corner of the
        /// floor is the same room, but its platforms are fenced off: you can only walk to the one next to your exit, and leave
        /// through that same exit. That is why long walks are ruled out everywhere but in the staff room.
        /// Returns whether there is a way; first is null when it needs no teleporter.
        /// </summary>
        private static bool FindFirstTeleporter(VM lot, LotTilePos start, LotTilePos goal, List<VMEntity> teleporters, out VMEntity first)
        {
            first = null;
            var rooms = lot.Context.RoomInfo;
            ushort goalRoom = lot.Context.GetRoomAt(goal);
            ushort staffRoom = FindStaffDoor(lot) is { } staffDoor ? lot.Context.GetRoomAt(staffDoor.Position) : (ushort)0;
            var visited = new HashSet<(ushort Room, short Entrance)>();
            var pending = new PriorityQueue<(ushort Room, LotTilePos Position, short Entrance, VMEntity First, bool AtGoal), int>();
            pending.Enqueue((lot.Context.GetRoomAt(start), start, 0, null, false), 0);
            while (pending.TryDequeue(out var step, out int cost))
            {
                if (step.AtGoal)
                {
                    first = step.First;
                    return true;
                }
                if (step.Room >= rooms.Length || !visited.Add((step.Room, step.Entrance))) continue;
                bool CanWalkTo(LotTilePos to) => step.Room == staffRoom || GetFlatDistance(step.Position, to) <= MAX_WALK;

                if (step.Room == goalRoom && CanWalkTo(goal))
                    pending.Enqueue((step.Room, goal, 0, step.First, true), cost + GetFlatDistance(step.Position, goal));

                foreach (var portal in rooms[step.Room].Portals ?? [])
                {
                    var door = lot.GetObjectById(portal.ObjectID);
                    if (door == null || CrowdDoorGuids.Contains(GetGuid(door)) || !CanWalkTo(door.Position)) continue;
                    // Elevators and stairs come out at their other end, on another floor.
                    var exit = door.MultitileGroup.Objects.FirstOrDefault(o => lot.Context.GetRoomAt(o.Position) == portal.TargetRoom) ?? door;
                    pending.Enqueue((portal.TargetRoom, exit.Position, exit.ObjectID, step.First, false),
                        cost + GetFlatDistance(step.Position, door.Position));
                }
                foreach (var from in teleporters.Where(t => lot.Context.GetRoomAt(t.Position) == step.Room && CanWalkTo(t.Position)))
                {
                    var to = FindOtherEnd(from, teleporters);
                    if (to == null) continue;
                    pending.Enqueue((lot.Context.GetRoomAt(to.Position), to.Position, to.ObjectID, step.First ?? from, false),
                        cost + GetFlatDistance(step.Position, from.Position) + TELEPORT_COST);
                }
            }
            return false;
        }

        // In sixteenths of a tile, like LotTilePos. Floors do not count: a way up is only reached through its portal.
        private static int GetFlatDistance(LotTilePos a, LotTilePos b) => Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y);

        /// <summary>The half of the staff door that is inside the building.</summary>
        private static VMEntity FindStaffDoor(VM lot)
        {
            var rooms = lot.Context.RoomInfo;
            return lot.Entities.FirstOrDefault(e =>
            {
                if (e.Dead || e.Position == LotTilePos.OUT_OF_WORLD) return false;
                if (!string.Equals(e.Object?.Resource?.MainIff?.Filename, STAFF_DOOR_IFF, StringComparison.OrdinalIgnoreCase)) return false;
                ushort room = lot.Context.GetRoomAt(e.Position);
                return room < rooms.Length && !rooms[room].Room.IsOutside;
            });
        }

        private static uint GetGuid(VMEntity entity)
        {
            return (entity.MasterDefinition ?? entity.Object?.OBJ)?.GUID ?? 0;
        }
    }
}
