using FSO.SimAntics.NetPlay.EODs.Handlers;
using System;
using System.Collections.Generic;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure ingredient-card selector for Pizza Maker coop bots.
    /// Evaluates valid base/bonus combinations identically to VMEODPizzaMakerPlugin.EnterState(Bake).
    /// </summary>
    internal static class PizzaMakerBotSelector
    {
        public static int EvaluatePizzaResult(
            VMEODIngredientCard c0,
            VMEODIngredientCard c1,
            VMEODIngredientCard c2,
            VMEODIngredientCard c3)
        {
            int pizzaHas = 0;
            AddCardFlag(ref pizzaHas, c0);
            AddCardFlag(ref pizzaHas, c1);
            AddCardFlag(ref pizzaHas, c2);
            AddCardFlag(ref pizzaHas, c3);

            int pizzaResult = 1; // burned
            for (int size = 0; size < 3; size++)
            {
                int flags = (pizzaHas >> (size * 4)) & 15;
                if (flags == 15) pizzaResult = size + 5;      // base + bonus (5=small, 6=med, 7=large)
                else if (flags == 7) pizzaResult = size + 2;  // base only   (2=small, 3=med, 4=large)
            }
            return pizzaResult;
        }

        private static void AddCardFlag(ref int pizzaHas, VMEODIngredientCard card)
        {
            if (card == null) return;
            int size = (int)card.Size;
            if (size < 0 || size > 2) return;
            int type = Math.Min(3, (int)card.Type);
            if (type < 0) return;
            pizzaHas |= 1 << (type + size * 4);
        }

        private static bool BotCardsAloneFormBasePizza(
            VMEODIngredientCard c0,
            VMEODIngredientCard c1,
            VMEODIngredientCard c2,
            VMEODIngredientCard c3,
            bool[] isBotSlot)
        {
            int pizzaHas = 0;
            if (isBotSlot[0]) AddCardFlag(ref pizzaHas, c0);
            if (isBotSlot[1]) AddCardFlag(ref pizzaHas, c1);
            if (isBotSlot[2]) AddCardFlag(ref pizzaHas, c2);
            if (isBotSlot[3]) AddCardFlag(ref pizzaHas, c3);

            for (int size = 0; size < 3; size++)
            {
                int flags = (pizzaHas >> (size * 4)) & 7;
                if (flags == 7)
                    return true;
            }
            return false;
        }

        public static int[] ChooseBotCardIndices(
            VMEODIngredientCard[][] hands,
            VMEODIngredientCard[] contributed,
            bool[] isBotSlot)
        {
            var result = new[] { -1, -1, -1, -1 };
            if (hands == null || isBotSlot == null || hands.Length < 4 || isBotSlot.Length < 4)
                return result;

            var options = new List<(int idx, VMEODIngredientCard card)>[4];
            bool humanUncontributed = false;
            int humanSlot = -1;

            for (int s = 0; s < 4; s++)
            {
                options[s] = new List<(int idx, VMEODIngredientCard card)>(3);
                var fixedCard = (contributed != null && s < contributed.Length) ? contributed[s] : null;
                if (fixedCard != null)
                {
                    options[s].Add((-1, fixedCard));
                    continue;
                }

                if (!isBotSlot[s])
                {
                    humanUncontributed = true;
                    humanSlot = s;
                }

                var hand = hands[s];
                if (hand != null)
                {
                    for (int h = 0; h < hand.Length; h++)
                    {
                        if (hand[h] != null)
                            options[s].Add((h, hand[h]));
                    }
                }

                if (options[s].Count == 0)
                    options[s].Add((-1, null));
            }

            long bestScore = long.MinValue;
            int[] bestIdx = { -1, -1, -1, -1 };

            for (int i0 = 0; i0 < options[0].Count; i0++)
            {
                var o0 = options[0][i0];
                for (int i1 = 0; i1 < options[1].Count; i1++)
                {
                    var o1 = options[1][i1];
                    for (int i2 = 0; i2 < options[2].Count; i2++)
                    {
                        var o2 = options[2][i2];
                        for (int i3 = 0; i3 < options[3].Count; i3++)
                        {
                            var o3 = options[3][i3];

                            int eval = EvaluatePizzaResult(o0.card, o1.card, o2.card, o3.card);
                            int secondary = 0;

                            if (humanUncontributed && humanSlot >= 0)
                            {
                                var hOpts = options[humanSlot];
                                for (int hi = 0; hi < hOpts.Count; hi++)
                                {
                                    var hc = hOpts[hi].card;
                                    int hEval = EvaluatePizzaResult(
                                        humanSlot == 0 ? hc : o0.card,
                                        humanSlot == 1 ? hc : o1.card,
                                        humanSlot == 2 ? hc : o2.card,
                                        humanSlot == 3 ? hc : o3.card);
                                    if (hEval >= 2)
                                        secondary += 10 + hEval;
                                }

                                if (BotCardsAloneFormBasePizza(o0.card, o1.card, o2.card, o3.card, isBotSlot))
                                    secondary += 100;
                            }

                            int tertiary = ComputeTertiaryScore(o0.card, o1.card, o2.card, o3.card, isBotSlot, eval);
                            long totalScore = (long)eval * 1_000_000L + (long)secondary * 1_000L + tertiary;

                            if (totalScore > bestScore)
                            {
                                bestScore = totalScore;
                                bestIdx[0] = o0.idx;
                                bestIdx[1] = o1.idx;
                                bestIdx[2] = o2.idx;
                                bestIdx[3] = o3.idx;
                            }
                        }
                    }
                }
            }

            for (int s = 0; s < 4; s++)
            {
                bool alreadyContributed = contributed != null && s < contributed.Length && contributed[s] != null;
                if (isBotSlot[s] && !alreadyContributed)
                {
                    result[s] = bestIdx[s];
                }
            }

            return result;
        }

        private static int ComputeTertiaryScore(
            VMEODIngredientCard c0,
            VMEODIngredientCard c1,
            VMEODIngredientCard c2,
            VMEODIngredientCard c3,
            bool[] isBotSlot,
            int evalResult)
        {
            int score = 0;

            // When no valid pizza can be formed this round, prioritize spending Small non-bonus
            // bot cards so Large and Bonus cards are preserved in hand for the next round.
            if (evalResult == 1)
            {
                ScoreBurnDiscard(c0, isBotSlot[0], ref score);
                ScoreBurnDiscard(c1, isBotSlot[1], ref score);
                ScoreBurnDiscard(c2, isBotSlot[2], ref score);
                ScoreBurnDiscard(c3, isBotSlot[3], ref score);
                return score;
            }

            Span<int> distinctMaskBySize = stackalloc int[3];
            Span<int> countBySize = stackalloc int[3];

            Accumulate(c0, distinctMaskBySize, countBySize);
            Accumulate(c1, distinctMaskBySize, countBySize);
            Accumulate(c2, distinctMaskBySize, countBySize);
            Accumulate(c3, distinctMaskBySize, countBySize);

            for (int sz = 0; sz < 3; sz++)
            {
                int mask = distinctMaskBySize[sz];
                int distinctBase = (mask & 1) + ((mask >> 1) & 1) + ((mask >> 2) & 1);
                int hasBonus = (mask >> 3) & 1;
                score += distinctBase * 40 + hasBonus * 10 + countBySize[sz] * 12;
            }

            return score;
        }

        private static void ScoreBurnDiscard(VMEODIngredientCard card, bool isBot, ref int score)
        {
            if (card == null || !isBot) return;
            int sz = (int)card.Size;
            if (sz < 0 || sz > 2) return;
            bool isBonus = (int)card.Type >= 3;
            score += (2 - sz) * 20 + (isBonus ? -100 : 50);
        }

        private static void Accumulate(
            VMEODIngredientCard card,
            Span<int> distinctMaskBySize,
            Span<int> countBySize)
        {
            if (card == null) return;
            int sz = (int)card.Size;
            if (sz < 0 || sz > 2) return;
            int baseType = Math.Min(3, (int)card.Type);
            if (baseType < 0) return;

            distinctMaskBySize[sz] |= 1 << baseType;
            countBySize[sz]++;
        }
    }
}
