using FSO.Common;
using FSO.Common.Enum;
using System;
using System.Collections.Generic;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure population sizing, staggered spawn/leave timing, and weighted visitor selection rules.
    /// Accepts arbitrary humanCount so Phase 6 multiplayer co-existence can plug in cleanly.
    /// </summary>
    internal static class NpcPopulationPolicy
    {
        public const int MAX_NPCS_CAP = 14;
        public const int HISTORICAL_RESIDENTIAL_DEFAULT = 2;
        public const int HISTORICAL_COMMUNITY_DEFAULT = 4;

        public const int STAGGER_FIRST_HALF_MIN_TICKS = 150;
        public const int STAGGER_FIRST_HALF_MAX_TICKS = 300;
        public const int STAGGER_SECOND_HALF_MIN_TICKS = 450;
        public const int STAGGER_SECOND_HALF_MAX_TICKS = 900;
        public const double MIN_REAL_SECONDS_BETWEEN_SPAWNS = 1.0;

        public const long STAGGERED_LEAVE_MIN_INTERVAL_TICKS = 600;
        public const double VISIT_DURATION_MIN_FACTOR = 0.60;
        public const double VISIT_DURATION_MAX_FACTOR = 1.40;

        public static bool IsResidentialCategory(LotCategory category)
        {
            return category == LotCategory.residence || category == LotCategory.none;
        }

        public static int GetTargetOccupancy(LotCategory category, NpcDensity density)
        {
            var clamped = SoloOfflineConfig.ClampNpcDensity(density);
            switch (category)
            {
                case LotCategory.residence:
                case LotCategory.none:
                    return clamped switch
                    {
                        NpcDensity.Normal => 3,
                        NpcDensity.Animado => 5,
                        _ => 7,
                    };

                case LotCategory.money:
                case LotCategory.skills:
                    return clamped switch
                    {
                        NpcDensity.Normal => 5,
                        NpcDensity.Animado => 8,
                        _ => 12,
                    };

                case LotCategory.entertainment:
                case LotCategory.welcome:
                case LotCategory.games:
                case LotCategory.community:
                case LotCategory.archive_welcome:
                    return clamped switch
                    {
                        NpcDensity.Normal => 5,
                        NpcDensity.Animado => 10,
                        _ => 15,
                    };

                case LotCategory.romance:
                case LotCategory.services:
                case LotCategory.shopping:
                case LotCategory.offbeat:
                default:
                    return clamped switch
                    {
                        NpcDensity.Normal => 5,
                        NpcDensity.Animado => 8,
                        _ => 11,
                    };
            }
        }

        public static int ComputeNpcSlots(int targetOccupancy, int humanCount)
        {
            if (humanCount <= 0) return 0;
            return Math.Clamp(targetOccupancy - humanCount, 0, MAX_NPCS_CAP);
        }

        public static int ComputeEffectiveNpcSlots(
            LotCategory category,
            NpcDensity density,
            int humanCount,
            int currentHour,
            int usableObjectCount = -1,
            int waveOffset = 0,
            int? configuredResidentialCap = null,
            int? configuredCommunityCap = null)
        {
            if (humanCount <= 0) return 0;

            bool isResidential = IsResidentialCategory(category);
            var clampedDensity = SoloOfflineConfig.ClampNpcDensity(density);

            int? manualCap = null;
            if (isResidential && configuredResidentialCap.HasValue && configuredResidentialCap.Value != HISTORICAL_RESIDENTIAL_DEFAULT)
                manualCap = Math.Clamp(configuredResidentialCap.Value, 0, MAX_NPCS_CAP);
            else if (!isResidential && configuredCommunityCap.HasValue && configuredCommunityCap.Value != HISTORICAL_COMMUNITY_DEFAULT)
                manualCap = Math.Clamp(configuredCommunityCap.Value, 0, MAX_NPCS_CAP);

            if (manualCap.HasValue && manualCap.Value == 0)
                return 0;

            int slots = ComputeNpcSlots(GetTargetOccupancy(category, clampedDensity), humanCount);

            if (!isResidential && clampedDensity != NpcDensity.Normal && slots > 0 && waveOffset != 0)
                slots = Math.Clamp(slots + Math.Clamp(waveOffset, -1, 1), 1, MAX_NPCS_CAP);

            bool isCommunityLateNight = !isResidential && currentHour >= 2 && currentHour < 6;
            if (isCommunityLateNight && slots > 0)
                slots = (slots + 1) / 2;

            if (usableObjectCount >= 0)
            {
                int normalSlots = ComputeNpcSlots(GetTargetOccupancy(category, NpcDensity.Normal), humanCount);
                if (isCommunityLateNight && normalSlots > 0)
                    normalSlots = (normalSlots + 1) / 2;

                int capacityCap = Math.Max(normalSlots, usableObjectCount / 2);
                slots = Math.Min(slots, capacityCap);
            }

            if (manualCap.HasValue)
                slots = Math.Min(slots, manualCap.Value);

            return Math.Clamp(slots, 0, MAX_NPCS_CAP);
        }

        public static int GetMaxResidentSlots(int effectiveNpcSlots, NpcDensity density)
        {
            if (effectiveNpcSlots <= 0) return 0;
            if (SoloOfflineConfig.ClampNpcDensity(density) != NpcDensity.Normal && effectiveNpcSlots >= 2)
                return effectiveNpcSlots - 1;
            return effectiveNpcSlots;
        }

        public static (int minTicks, int maxTicks) GetNextVisitorSpawnIntervalTicks(int currentActiveCount, int targetSlots)
        {
            bool inFirstHalf = currentActiveCount < Math.Max(1, targetSlots / 2);
            return inFirstHalf
                ? (STAGGER_FIRST_HALF_MIN_TICKS, STAGGER_FIRST_HALF_MAX_TICKS)
                : (STAGGER_SECOND_HALF_MIN_TICKS, STAGGER_SECOND_HALF_MAX_TICKS);
        }

        public static long ComputeVisitDurationTicks(int baseMinutes, int ticksPerMinute, double randomUnit01)
        {
            int clampedMins = Math.Clamp(baseMinutes, 10, 1440);
            int clampedTpm = Math.Max(30, ticksPerMinute);
            double clampedRand = Math.Clamp(randomUnit01, 0.0, 1.0);
            double factor = VISIT_DURATION_MIN_FACTOR + (clampedRand * (VISIT_DURATION_MAX_FACTOR - VISIT_DURATION_MIN_FACTOR));
            return Math.Max(30 * 60, (long)(clampedMins * clampedTpm * factor));
        }

        public static double ComputeVisitorWeight(int maxRelationWithHuman, bool wasRecentlyOnLot)
        {
            double weight;
            if (maxRelationWithHuman >= 50)
                weight = 3.0;
            else if (maxRelationWithHuman >= 20)
                weight = 2.0;
            else if (maxRelationWithHuman < -20)
                weight = 0.5;
            else
                weight = 1.0;

            if (wasRecentlyOnLot)
                weight *= 0.25;

            return Math.Max(0.1, weight);
        }

        public static int SelectWeightedIndex(IReadOnlyList<double> weights, double randomUnit01)
        {
            if (weights == null || weights.Count == 0)
                return -1;

            double total = 0.0;
            for (int i = 0; i < weights.Count; i++)
            {
                if (weights[i] > 0.0)
                    total += weights[i];
            }

            if (total <= 0.0)
                return 0;

            double target = Math.Clamp(randomUnit01, 0.0, 0.999999999) * total;
            double cumulative = 0.0;
            for (int i = 0; i < weights.Count; i++)
            {
                double w = weights[i] > 0.0 ? weights[i] : 0.0;
                cumulative += w;
                if (target < cumulative)
                    return i;
            }

            return weights.Count - 1;
        }
    }
}
