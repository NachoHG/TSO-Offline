using FSO.Files.Formats.IFF.Chunks;
using FSO.LotView.Model;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Model;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using FSO.SimAntics.Primitives;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Servers.Lot.Domain
{
    public class NpcAutonomyBrain
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();

        private const ushort OPCODE_INVOKE_PLUGIN = 62;
        private const ushort LEAVE_LOT_TREE_ID = 8373;
        private const int MAX_CANDIDATE_OBJECTS = 32;
        private const int SOCIAL_ACCEPT_DELAY_TICKS = 25;
        private const int OBJECT_COOLDOWN_TICKS = 30 * 90;
        private const int STUCK_COOLDOWN_TICKS = 30 * 300;
        private const int STUCK_TIMEOUT_TICKS = 30 * 120;

        private static readonly HashSet<uint> HardBlockedGuids =
        [
            0xEF121974, // Mailbox
            0x1D95C9B0, // Mailbox (alt)
            0x313D2F9A, // Payphone
            0x303CD603, // Neighborhood payphone
            0x746ED02B, // Lot transition
            0x000007C4, // Goto target
            0x3929AADC, // Reserved tile
            0x865A6812, // Car portal 1
            0xD564C66B, // Car portal 2
        ];

        private readonly ConcurrentDictionary<uint, bool> _blockedGuidCache = new();
        private readonly Random _rng = new();
        private readonly Dictionary<(uint npcId, short objId), long> _objectCooldownUntilTick = new();
        private readonly Dictionary<(uint npcId, ushort actionUid), long> _pendingSocialSeenTick = new();
        private readonly HashSet<(uint npcId, ushort actionUid)> _respondedSocials = new();
        private readonly Dictionary<uint, (ushort uid, long startTick)> _activeActionTracker = new();

        public void ClearForNpc(uint npcId)
        {
            _activeActionTracker.Remove(npcId);

            foreach (var key in _objectCooldownUntilTick.Keys.Where(k => k.npcId == npcId).ToList())
                _objectCooldownUntilTick.Remove(key);

            foreach (var key in _pendingSocialSeenTick.Keys.Where(k => k.npcId == npcId).ToList())
                _pendingSocialSeenTick.Remove(key);

            _respondedSocials.RemoveWhere(k => k.npcId == npcId);
        }

        public void ClearAll()
        {
            _objectCooldownUntilTick.Clear();
            _pendingSocialSeenTick.Clear();
            _respondedSocials.Clear();
            _activeActionTracker.Clear();
        }

        public static bool IsAvatarIdle(VMAvatar npc)
        {
            if (npc == null || npc.Dead || npc.KillTimeout != -1 || npc.Thread == null)
                return false;

            var queue = npc.Thread.Queue;
            for (int i = 0; i < queue.Count; i++)
            {
                var item = queue[i];
                if (item == null) continue;
                if (item.Mode == VMQueueMode.Idle || item.Priority <= (short)VMQueuePriority.Idle)
                    continue;
                return false;
            }
            return true;
        }

        public void HandleReactiveState(VM vm, VMAvatar npc, long simTick)
        {
            if (vm == null || npc == null || npc.Dead || npc.KillTimeout != -1 || npc.Thread == null)
                return;

            uint npcId = npc.PersistID;

            // 1) Auto-accept incoming social interactions waiting on a response.
            var queue = npc.Thread.Queue;
            var activeSocialUids = new HashSet<ushort>();
            for (int i = 0; i < queue.Count; i++)
            {
                var q = queue[i];
                if (q == null || q.InteractionResult != 0) continue;

                activeSocialUids.Add(q.UID);
                var key = (npcId, q.UID);
                if (_respondedSocials.Contains(key)) continue;

                if (!_pendingSocialSeenTick.TryGetValue(key, out long firstSeen))
                {
                    _pendingSocialSeenTick[key] = simTick;
                    continue;
                }

                if (simTick - firstSeen >= SOCIAL_ACCEPT_DELAY_TICKS)
                {
                    _respondedSocials.Add(key);
                    _pendingSocialSeenTick.Remove(key);
                    vm.ForwardCommand(new VMNetInteractionResultCmd
                    {
                        ActorUID = npcId,
                        ActionUID = q.UID,
                        Accepted = true,
                    });
                    LOG.Info("NPC '{0}' (id={1}) accepted incoming social '{2}' (uid={3}).", npc.Name, npcId, q.Name, q.UID);
                }
            }

            if (_pendingSocialSeenTick.Count > 0)
            {
                foreach (var key in _pendingSocialSeenTick.Keys.Where(k => k.npcId == npcId && !activeSocialUids.Contains(k.actionUid)).ToList())
                    _pendingSocialSeenTick.Remove(key);
            }

            // 2) Auto-dismiss blocking dialogs so NPCs never stall for 60s.
            if (npc.Thread.BlockingState is VMDialogResult dlg && !dlg.Responded)
            {
                vm.ForwardCommand(new VMNetDialogResponseCmd
                {
                    ActorUID = npcId,
                    ResponseCode = 0,
                    ResponseText = "",
                });
                LOG.Info("NPC '{0}' (id={1}) auto-dismissed blocking dialog.", npc.Name, npcId);
            }

            var active = npc.Thread.ActiveAction;

            // 3) Disconnect and cancel if an NPC accidentally opened an EOD plugin.
            if (npc.Thread.EODConnection != null)
            {
                try
                {
                    vm.EODHost?.ForceDisconnect(npc);
                }
                catch { }

                if (active != null)
                {
                    if (active.Callee != null)
                        _objectCooldownUntilTick[(npcId, active.Callee.ObjectID)] = simTick + STUCK_COOLDOWN_TICKS;

                    vm.ForwardCommand(new VMNetInteractionCancelCmd
                    {
                        ActorUID = npcId,
                        ActionUID = active.UID,
                    });
                    LOG.Info("NPC '{0}' (id={1}) disconnected from EOD and cancelled '{2}'.", npc.Name, npcId, active.Name);
                }
                return;
            }

            // 4) Stuck action watchdog (ignore TSO's native Idle action).
            if (active == null || active.Mode == VMQueueMode.Idle || active.Priority <= (short)VMQueuePriority.Idle)
            {
                _activeActionTracker.Remove(npcId);
                return;
            }

            if (!_activeActionTracker.TryGetValue(npcId, out var tracked) || tracked.uid != active.UID)
            {
                _activeActionTracker[npcId] = (active.UID, simTick);
                return;
            }

            if (active.ActionRoutine?.ID != LEAVE_LOT_TREE_ID && (simTick - tracked.startTick) >= STUCK_TIMEOUT_TICKS)
            {
                if (active.Callee != null)
                    _objectCooldownUntilTick[(npcId, active.Callee.ObjectID)] = simTick + STUCK_COOLDOWN_TICKS;

                vm.ForwardCommand(new VMNetInteractionCancelCmd
                {
                    ActorUID = npcId,
                    ActionUID = active.UID,
                });
                LOG.Info("NPC '{0}' (id={1}) cancelled stuck action '{2}' (uid={3}).", npc.Name, npcId, active.Name, active.UID);
                _activeActionTracker.Remove(npcId);
            }
        }

        public VMNetCommandBodyAbstract DecideNextAction(
            VM vm,
            VMAvatar npc,
            long simTick,
            bool isResidentialLot,
            HashSet<short> humanTargetObjIds,
            out string decisionSummary)
        {
            decisionSummary = null;
            if (!IsAvatarIdle(npc))
                return null;

            int scannedLeaders = 0;
            int eodSkipped = 0;
            int validCount = 0;
            string evalError = null;

            ulong savedSeed = vm.Context.RandomSeed;
            var savedTemp = npc.Thread.TempRegisters;
            var savedTempXL = npc.Thread.TempXL;
            short savedHide = npc.ObjectData[(int)VMStackObjectVariable.HideInteraction];

            try
            {
                var interactionCmd = ChooseBestObjectInteraction(
                    vm, npc, simTick, isResidentialLot, humanTargetObjIds,
                    out scannedLeaders, out eodSkipped, out validCount, out string chosenLabel);
                if (interactionCmd != null)
                {
                    decisionSummary = $"Interact '{chosenLabel}' (objId={interactionCmd.CalleeID}, interaction={interactionCmd.Interaction}; scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount})";
                    return interactionCmd;
                }
            }
            catch (Exception ex)
            {
                evalError = ex.Message;
            }
            finally
            {
                vm.Context.RandomSeed = savedSeed;
                npc.Thread.TempRegisters = savedTemp;
                npc.Thread.TempXL = savedTempXL;
                npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = savedHide;
            }

            var gotoCmd = ChooseWanderGoto(vm, npc);
            string errSuffix = evalError != null ? $", evalErr='{evalError}'" : "";
            if (gotoCmd != null)
            {
                decisionSummary = $"Goto tile ({gotoCmd.x >> 4},{gotoCmd.y >> 4},L{gotoCmd.level}) (scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount}{errSuffix})";
                return gotoCmd;
            }

            decisionSummary = $"No action found (scanned={scannedLeaders}, eodSkipped={eodSkipped}, valid={validCount}{errSuffix})";
            return null;
        }

        private VMNetInteractionCmd ChooseBestObjectInteraction(
            VM vm,
            VMAvatar npc,
            long simTick,
            bool isResidentialLot,
            HashSet<short> humanTargetObjIds,
            out int scannedLeaders,
            out int eodSkipped,
            out int validCount,
            out string chosenLabel)
        {
            scannedLeaders = 0;
            eodSkipped = 0;
            validCount = 0;
            chosenLabel = null;

            var interactionCurve = FSO.Content.Content.Get().WorldObjectGlobals?.InteractionScore;
            if (interactionCurve == null || interactionCurve.Length < 9)
                return null;

            var withAutonomy = vm.Context.ObjectQueries.WithAutonomy;
            if (withAutonomy == null || withAutonomy.Count == 0)
                return null;

            var ents = new List<VMEntity>(withAutonomy);
            if (ents.Count == 0)
                return null;

            var pos1 = npc.Position;
            var attenTable = TTAB.VisitorAttenuationValues;
            float invWeights = 1f / 9f;
            float minScore = (npc.GetPersonData(VMPersonDataVariable.Posture) > 0) ? 1e-6f : 1e-7f;

            var happyParts = new float[9];
            float baseHappy = 0f;
            for (int i = 0; i < 9; i++)
            {
                float part = interactionCurve[i].GetPoint(npc.GetMotiveData(VMFindBestAction.WeightMotives[i])) * invWeights;
                happyParts[i] = part;
                baseHappy += part;
            }

            var processed = new HashSet<short>();
            var validActions = new List<VMPieMenuInteraction>();
            int startIndex = ents.Count > MAX_CANDIDATE_OBJECTS ? _rng.Next(ents.Count) : 0;
            int inspectedLeaders = 0;

            for (int idx = 0; idx < ents.Count && inspectedLeaders < MAX_CANDIDATE_OBJECTS; idx++)
            {
                var iobj = ents[(startIndex + idx) % ents.Count];
                if (iobj == null || iobj.Dead || iobj.Position == LotTilePos.OUT_OF_WORLD)
                    continue;

                var obj = iobj.MultitileGroup?.GetInteractionGroupLeader(iobj) ?? iobj;
                if (obj == null || obj.Dead || obj is VMAvatar)
                    continue;

                if (!processed.Add(obj.ObjectID))
                    continue;

                if (obj is VMGameObject go && go.Disabled > 0)
                    continue;

                if (humanTargetObjIds != null && humanTargetObjIds.Contains(obj.ObjectID))
                    continue;

                if (_objectCooldownUntilTick.TryGetValue((npc.PersistID, obj.ObjectID), out long cdUntil))
                {
                    if (simTick < cdUntil) continue;
                    _objectCooldownUntilTick.Remove((npc.PersistID, obj.ObjectID));
                }

                if (IsBlockedOrEodObject(obj))
                {
                    eodSkipped++;
                    continue;
                }

                if (obj.TreeTable == null || obj.TreeTable.AutoInteractions == null || obj.TreeTable.AutoInteractions.Length == 0)
                    continue;

                inspectedLeaders++;
                scannedLeaders++;

                var pos2 = obj.Position;
                float distance = (float)Math.Sqrt(
                    Math.Pow(pos1.x - pos2.x, 2) +
                    Math.Pow(pos1.y - pos2.y, 2) +
                    Math.Pow((pos1.Level - pos2.Level) * 320, 2.0)) / 16.0f;
                bool inUse = obj.GetFlag(VMEntityFlags.Occupied);

                foreach (var entry in obj.TreeTable.AutoInteractions)
                {
                    if (entry == null) continue;
                    uint id = entry.TTAIndex;
                    bool joinable = obj.TreeTable.Interactions.Any(x => x.JoiningIndex == id);
                    if (inUse && !joinable) continue;

                    var advertisements = entry.ActiveMotiveEntries;
                    if (advertisements == null || advertisements.Length == 0) continue;

                    // On residential lots, avoid claiming beds for visitors.
                    if (isResidentialLot && AdvertisesPositiveMotive(entry, VMMotive.Energy))
                        continue;

                    var action = obj.GetAction((int)id, npc, vm.Context, false);
                    if (action == null) continue;

                    npc.ObjectData[(int)VMStackObjectVariable.HideInteraction] = 0;
                    List<VMPieMenuInteraction> actionStrings;
                    try
                    {
                        actionStrings = npc.Thread.CheckAction(action, true);
                    }
                    catch
                    {
                        continue;
                    }

                    if (actionStrings == null)
                        continue;

                    var ttas = obj.TreeTableStrings;
                    var pie = new List<VMPieMenuInteraction>();
                    if (actionStrings.Count > 0)
                    {
                        foreach (var actionS in actionStrings)
                        {
                            if (actionS.Name == null) actionS.Name = ttas?.GetString((int)id) ?? "***MISSING***";
                            actionS.ID = (byte)id;
                            actionS.Entry = entry;
                            actionS.Global = false;
                            pie.Add(actionS);
                        }
                    }
                    else if (ttas != null)
                    {
                        pie.Add(new VMPieMenuInteraction
                        {
                            Name = ttas.GetString((int)id),
                            ID = (byte)id,
                            Entry = entry,
                            Global = false,
                        });
                    }

                    var first = pie.FirstOrDefault();
                    if (first == null) continue;

                    float score = baseHappy;
                    for (int i = 0; i < advertisements.Length; i++)
                    {
                        var motiveI = advertisements[i].MotiveIndex;
                        var motiveScore = entry.MotiveEntries[motiveI];
                        short min = motiveScore.EffectRangeMinimum;
                        short max = motiveScore.EffectRangeDelta;
                        short personality = (short)motiveScore.PersonalityModifier;

                        if (first.MotiveAdChanges != null)
                        {
                            first.MotiveAdChanges.TryGetValue((0 << 16) | motiveI, out min);
                            first.MotiveAdChanges.TryGetValue((1 << 16) | motiveI, out max);
                            first.MotiveAdChanges.TryGetValue((2 << 16) | motiveI, out personality);
                        }

                        if (max == 0 && min > 0)
                        {
                            max = min;
                            min = 0;
                        }
                        max += min;

                        short myMotive = npc.GetMotiveData((VMMotive)motiveI);
                        if (min != 0 && myMotive > min) continue;

                        int weightInd = VMFindBestAction.MotiveToWeight[motiveI];
                        if (weightInd == -1) continue;

                        score -= happyParts[weightInd];

                        float personalityMul = 1f;
                        if (personality > 0 && personality < VMFindBestAction.VaryByTypes.Length)
                        {
                            personalityMul = npc.GetPersonData(VMFindBestAction.VaryByTypes[personality]) / 1000f;
                            if (personality < 13)
                            {
                                if ((personality & 1) == 0)
                                    personalityMul = 1f - personalityMul;
                            }
                            else
                            {
                                personalityMul *= 2f;
                            }
                        }

                        score += interactionCurve[weightInd].GetPoint(myMotive + (max * personalityMul) / 1000f) * invWeights;
                    }

                    score -= baseHappy;
                    float atten = (entry.AttenuationCode == 0 || entry.AttenuationCode >= attenTable.Length)
                        ? entry.AttenuationValue
                        : attenTable[entry.AttenuationCode];
                    score /= (1f + atten * distance);

                    if (score > minScore)
                    {
                        foreach (var item in pie)
                        {
                            item.Score = score;
                            item.Callee = obj;
                            validActions.Add(item);
                        }
                    }
                }
            }

            validCount = validActions.Count;
            if (validActions.Count == 0)
                return null;

            var sorted = validActions.OrderByDescending(x => x.Score).ToList();
            var top = TakeTopActions(sorted, 4);
            var selection = top.FirstOrDefault();
            if (selection == null)
                return null;

            if (selection.Entry != null && !selection.Entry.AutoFirst && top.Count > 1)
            {
                float totalScore = top.Sum(x => x.Score);
                double roll = _rng.NextDouble() * totalScore;
                float accum = 0f;
                for (int i = 0; i < top.Count; i++)
                {
                    accum += top[i].Score;
                    if (roll <= accum)
                    {
                        selection = top[i];
                        break;
                    }
                }
            }

            _objectCooldownUntilTick[(npc.PersistID, selection.Callee.ObjectID)] = simTick + OBJECT_COOLDOWN_TICKS;
            chosenLabel = $"{selection.Callee.ToString()} / {selection.Name ?? "?"} (score={selection.Score:0.000})";

            return new VMNetInteractionCmd
            {
                ActorUID = npc.PersistID,
                CalleeID = selection.Callee.ObjectID,
                Interaction = selection.ID,
                Param0 = selection.Param0,
                Global = selection.Global,
            };
        }

        private static bool AdvertisesPositiveMotive(TTABInteraction entry, VMMotive motive)
        {
            if (entry.ActiveMotiveEntries == null) return false;
            int targetIdx = (int)motive;
            for (int i = 0; i < entry.ActiveMotiveEntries.Length; i++)
            {
                var ad = entry.ActiveMotiveEntries[i];
                if (ad.MotiveIndex == targetIdx && (ad.EffectRangeDelta > 0 || ad.EffectRangeMinimum > 0))
                    return true;
            }
            return false;
        }

        private static List<VMPieMenuInteraction> TakeTopActions(List<VMPieMenuInteraction> list, int count)
        {
            var result = new List<VMPieMenuInteraction>();
            foreach (var action in list)
            {
                short users = action.Callee.GetValue(VMStackObjectVariable.UseCount);
                if (users == 0 || action.Callee.TreeTable.Interactions.Any(x => x.JoiningIndex == action.ID))
                {
                    result.Add(action);
                    if (result.Count >= count) break;
                }
            }
            return result;
        }

        private VMNetGotoCmd ChooseWanderGoto(VM vm, VMAvatar npc)
        {
            var arch = vm.Context.Architecture;
            if (arch == null) return null;

            int minX = 2;
            int maxX = Math.Max(minX, arch.Width - 3);
            int minY = 2;
            int maxY = Math.Max(minY, arch.Height - 3);

            LotTilePos anchor = npc.Position;
            var human = vm.Context.ObjectQueries.Avatars
                .OfType<VMAvatar>()
                .FirstOrDefault(a => a != npc && a.PersistID != 0 && a.KillTimeout == -1 && a.Position != LotTilePos.OUT_OF_WORLD);

            if (human != null)
            {
                anchor = human.Position;
            }
            else
            {
                var mailbox = vm.Entities.FirstOrDefault(x => x.Object?.OBJ?.GUID == 0xEF121974 || x.Object?.OBJ?.GUID == 0x1D95C9B0);
                if (mailbox != null && mailbox.Position != LotTilePos.OUT_OF_WORLD)
                    anchor = mailbox.Position;
            }

            int anchorTileX = anchor.TileX;
            int anchorTileY = anchor.TileY;
            sbyte level = 1;

            for (int attempt = 0; attempt < 12; attempt++)
            {
                int tx = Math.Clamp(anchorTileX + _rng.Next(-8, 9), minX, maxX);
                int ty = Math.Clamp(anchorTileY + _rng.Next(-8, 9), minY, maxY);

                int dx = tx - npc.Position.TileX;
                int dy = ty - npc.Position.TileY;
                if ((dx * dx + dy * dy) < 4) continue;

                var pos = LotTilePos.FromBigTile((short)tx, (short)ty, level);
                if (!vm.Context.IsOutOfBounds(pos) && !vm.Context.SolidToAvatars(pos).Solid)
                {
                    return new VMNetGotoCmd
                    {
                        ActorUID = npc.PersistID,
                        Interaction = 4,
                        Param0 = 0,
                        x = pos.x,
                        y = pos.y,
                        level = pos.Level,
                    };
                }
            }

            return null;
        }

        private bool IsBlockedOrEodObject(VMEntity obj)
        {
            uint guid = (obj.MasterDefinition ?? obj.Object?.OBJ)?.GUID ?? 0;
            if (guid == 0 || HardBlockedGuids.Contains(guid))
                return true;

            if (_blockedGuidCache.TryGetValue(guid, out bool cached))
                return cached;

            bool isEod = ContainsInvokePluginOpcode(obj.Object?.Resource?.List<BHAV>())
                || ContainsInvokePluginOpcode(obj.SemiGlobal?.List<BHAV>());

            _blockedGuidCache[guid] = isEod;
            return isEod;
        }

        private static bool ContainsInvokePluginOpcode(List<BHAV> bhavs)
        {
            if (bhavs == null) return false;
            for (int i = 0; i < bhavs.Count; i++)
            {
                var instructions = bhavs[i]?.Instructions;
                if (instructions == null) continue;
                for (int j = 0; j < instructions.Length; j++)
                {
                    if (instructions[j].Opcode == OPCODE_INVOKE_PLUGIN)
                        return true;
                }
            }
            return false;
        }
    }
}
