using System;
using System.Collections.Generic;

namespace FSO.Server.Servers.Lot.Domain
{
    /// <summary>
    /// Pure Mastermind solver over {1,2,3}^3 (27 combinations) for Code Cracker / Paper Chase bots.
    /// Uses only public feedback (previous submitted letters and exact match count).
    /// </summary>
    internal sealed class PaperChaseBotSolver
    {
        private static readonly (short a, short b, short c)[] AllCombinations = BuildAllCombinations();
        private readonly List<(short a, short b, short c)> _candidates = new(27);

        public PaperChaseBotSolver()
        {
            Reset();
        }

        public int CandidateCount => _candidates.Count;

        private static (short a, short b, short c)[] BuildAllCombinations()
        {
            var result = new (short a, short b, short c)[27];
            int idx = 0;
            for (short x = 1; x <= 3; x++)
            {
                for (short y = 1; y <= 3; y++)
                {
                    for (short z = 1; z <= 3; z++)
                    {
                        result[idx++] = (x, y, z);
                    }
                }
            }
            return result;
        }

        public void Reset()
        {
            _candidates.Clear();
            _candidates.AddRange(AllCombinations);
        }

        public static int CountExactMatches((short a, short b, short c) secret, (short a, short b, short c) guess)
        {
            int matches = 0;
            if (secret.a == guess.a) matches++;
            if (secret.b == guess.b) matches++;
            if (secret.c == guess.c) matches++;
            return matches;
        }

        public void ApplyFeedback(short g0, short g1, short g2, int matches)
        {
            if (g0 < 1 || g0 > 3 || g1 < 1 || g1 > 3 || g2 < 1 || g2 > 3)
                return;
            if (matches < 0 || matches > 3)
                return;

            var guess = (g0, g1, g2);
            _candidates.RemoveAll(c => CountExactMatches(c, guess) != matches);

            // Defensive recovery against inconsistent/corrupted clues so bots never stall.
            if (_candidates.Count == 0)
            {
                Reset();
            }
        }

        public (short a, short b, short c) ChooseBestTriple(short? known0, short? known1, short? known2)
        {
            if (_candidates.Count == 0)
                Reset();

            var compatible = new List<(short a, short b, short c)>(_candidates.Count);
            for (int i = 0; i < _candidates.Count; i++)
            {
                var c = _candidates[i];
                if (known0.HasValue && c.a != known0.Value) continue;
                if (known1.HasValue && c.b != known1.Value) continue;
                if (known2.HasValue && c.c != known2.Value) continue;
                compatible.Add(c);
            }

            // If the human already picked a letter incompatible with remaining candidates, fall back cleanly.
            var pool = compatible.Count > 0 ? compatible : _candidates;
            if (pool.Count == 1)
                return pool[0];

            var best = pool[0];
            int bestWorstBucket = int.MaxValue;
            int bestSumSquares = int.MaxValue;

            Span<int> buckets = stackalloc int[4];
            for (int i = 0; i < pool.Count; i++)
            {
                var guess = pool[i];
                buckets[0] = 0;
                buckets[1] = 0;
                buckets[2] = 0;
                buckets[3] = 0;

                for (int j = 0; j < _candidates.Count; j++)
                {
                    int m = CountExactMatches(_candidates[j], guess);
                    buckets[m]++;
                }

                int worstBucket = Math.Max(Math.Max(buckets[0], buckets[1]), Math.Max(buckets[2], buckets[3]));
                int sumSquares = buckets[0] * buckets[0] + buckets[1] * buckets[1] + buckets[2] * buckets[2] + buckets[3] * buckets[3];

                if (worstBucket < bestWorstBucket || (worstBucket == bestWorstBucket && sumSquares < bestSumSquares))
                {
                    bestWorstBucket = worstBucket;
                    bestSumSquares = sumSquares;
                    best = guess;
                }
            }

            return best;
        }

        public short ChooseLetterForSlot(int botSlot, short? known0, short? known1, short? known2)
        {
            var triple = ChooseBestTriple(known0, known1, known2);
            short letter = botSlot switch
            {
                0 => triple.a,
                1 => triple.b,
                2 => triple.c,
                _ => triple.a,
            };
            return Math.Clamp(letter, (short)1, (short)3);
        }
    }
}
