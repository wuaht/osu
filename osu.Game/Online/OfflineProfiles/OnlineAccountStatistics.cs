// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Game.Beatmaps;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Rulesets;
using osu.Game.Scoring;
using osu.Game.Users;

namespace osu.Game.Online.OfflineProfiles
{
    /// <summary>
    /// The statistics of an osu! account in a ruleset, combined with its local scores which weren't submitted to osu!.
    /// </summary>
    public class OnlineAccountStatistics
    {
        /// <summary>
        /// A score from osu! (<see cref="OnlineScore"/>) or a local score which wasn't submitted (<see cref="LocalScore"/>).
        /// </summary>
        public record Score(SoloScoreInfo? OnlineScore, ScoreInfo? LocalScore)
        {
            public double PP => OnlineScore?.PP ?? LocalScore?.PP ?? 0;

            public double Accuracy => OnlineScore?.Accuracy ?? LocalScore!.Accuracy;

            public DateTimeOffset Date => OnlineScore?.EndedAt ?? LocalScore!.Date;

            public string BeatmapKey => OnlineScore != null ? OnlineScore.BeatmapID.ToString() : GetBeatmapKey(LocalScore!.BeatmapInfo!);
        }

        public readonly IReadOnlyList<Score> TopPlays;

        public readonly IReadOnlyList<Score> RecentPlays;

        public readonly IReadOnlyList<APIUserMostPlayedBeatmap> MostPlayedBeatmaps;

        public readonly APIUserHistoryCount[]? MonthlyPlayCounts;

        public readonly bool IncludesUnrankedBeatmaps;

        private OnlineAccountStatistics(IReadOnlyList<Score> topPlays, IReadOnlyList<Score> recentPlays, IReadOnlyList<APIUserMostPlayedBeatmap> mostPlayedBeatmaps,
                                        APIUserHistoryCount[]? monthlyPlayCounts, bool includesUnrankedBeatmaps)
        {
            TopPlays = topPlays;
            RecentPlays = recentPlays;
            MostPlayedBeatmaps = mostPlayedBeatmaps;
            MonthlyPlayCounts = monthlyPlayCounts;
            IncludesUnrankedBeatmaps = includesUnrankedBeatmaps;
        }

        /// <summary>
        /// Whether a local score is known to osu!, so it is already counted in the statistics from osu!.
        /// </summary>
        public static bool IsSubmitted(ScoreInfo score) => score.OnlineID > 0 || score.LegacyOnlineID > 0;

        /// <summary>
        /// Identifies the beatmap of a local score like the beatmap ID of scores from osu!, or uniquely if it isn't available online.
        /// </summary>
        public static string GetBeatmapKey(BeatmapInfo beatmap) => beatmap.OnlineID > 0 ? beatmap.OnlineID.ToString() : beatmap.ID.ToString();

        /// <summary>
        /// Adds the local scores which weren't submitted to the statistics from osu!.
        /// </summary>
        /// <param name="statistics">The statistics from osu!, which are modified.</param>
        /// <param name="monthlyPlayCounts">The monthly play counts from osu! (of all rulesets).</param>
        /// <param name="onlineTopPlays">The best scores from osu!.</param>
        /// <param name="onlineRecentPlays">The recent scores from osu!.</param>
        /// <param name="onlineMostPlayed">The most played beatmaps from osu! (of all rulesets).</param>
        /// <param name="localScores">All (detached) local scores of the account, in all rulesets.</param>
        /// <param name="ruleset">The ruleset of <paramref name="statistics"/>.</param>
        /// <param name="difficultyCache">The difficulty cache, for calculating performance.</param>
        /// <param name="performanceCache">Calculated performance by score ID, which is used and updated.</param>
        /// <param name="includeUnrankedBeatmaps">Whether scores on unranked beatmaps count like scores on ranked beatmaps.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public static async Task<OnlineAccountStatistics> CalculateAsync(UserStatistics statistics, APIUserHistoryCount[]? monthlyPlayCounts,
                                                                         IReadOnlyList<SoloScoreInfo> onlineTopPlays, IReadOnlyList<SoloScoreInfo> onlineRecentPlays,
                                                                         IReadOnlyList<APIUserMostPlayedBeatmap> onlineMostPlayed, IReadOnlyList<ScoreInfo> localScores,
                                                                         RulesetInfo ruleset, BeatmapDifficultyCache difficultyCache, ConcurrentDictionary<Guid, double> performanceCache,
                                                                         bool includeUnrankedBeatmaps, CancellationToken cancellationToken = default)
        {
            var rulesetScores = localScores.Where(s => s.Ruleset.ShortName == ruleset.ShortName).ToList();
            var unsubmitted = rulesetScores.Where(s => !IsSubmitted(s)).ToList();

            // the statistics of all local scores minus those of the submitted ones is what osu! doesn't know about (including improved grades on beatmaps with submitted scores).
            var all = await OfflineProfileStatistics.CalculateAsync(rulesetScores, ruleset, 0, difficultyCache, performanceCache, includeUnrankedBeatmaps,
                calculatePerformance: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            var submitted = await OfflineProfileStatistics.CalculateAsync(rulesetScores.Where(IsSubmitted).ToList(), ruleset, 0, difficultyCache, performanceCache,
                includeUnrankedBeatmaps, calculatePerformance: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            var local = await OfflineProfileStatistics.CalculateAsync(unsubmitted, ruleset, 0, difficultyCache, performanceCache, includeUnrankedBeatmaps,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var onlineTop = onlineTopPlays.Select(s => new Score(s, null)).ToList();

            var topPlays = onlineTop.Concat(local.TopPlays.Select(s => new Score(null, s)))
                                    .GroupBy(s => s.BeatmapKey)
                                    .Select(group => group.MaxBy(s => s.PP)!)
                                    .OrderByDescending(s => s.PP)
                                    .ToList();

            addStatistics(statistics, all.Statistics, submitted.Statistics);

            if (local.TopPlays.Count > 0)
            {
                // the weighted top plays from osu! are replaced with the merged ones, which keeps the bonus performance of osu!.
                statistics.PP = (decimal)Math.Max(0, (double)(statistics.PP ?? 0) - weighted(onlineTop) + weighted(topPlays));
                statistics.Accuracy = Math.Clamp(statistics.Accuracy + (accuracy(topPlays) - accuracy(onlineTop)) * 100, 0, 100);
                statistics.IsRanked |= statistics.PP > 0;
            }

            var recentPlays = onlineRecentPlays.Select(s => new Score(s, null))
                                               .Concat(unsubmitted.Select(s => new Score(null, s)))
                                               .OrderByDescending(s => s.Date)
                                               .Take(OfflineProfileStatistics.RECENT_PLAYS_COUNT)
                                               .ToList();

            // like on osu!, the history and the most played beatmaps contain plays in all rulesets.
            var allUnsubmitted = localScores.Where(s => !IsSubmitted(s)).ToList();

            return new OnlineAccountStatistics(topPlays, recentPlays, mergeMostPlayed(onlineMostPlayed, allUnsubmitted), mergeMonthlyPlayCounts(monthlyPlayCounts, allUnsubmitted),
                includeUnrankedBeatmaps);
        }

        private static void addStatistics(UserStatistics statistics, UserStatistics all, UserStatistics submitted)
        {
            long totalScore = all.TotalScore - submitted.TotalScore;

            statistics.RankedScore += all.RankedScore - submitted.RankedScore;
            statistics.TotalScore += totalScore;
            statistics.PlayCount += all.PlayCount - submitted.PlayCount;
            statistics.PlayTime = (statistics.PlayTime ?? 0) + (all.PlayTime ?? 0) - (submitted.PlayTime ?? 0);
            statistics.TotalHits += all.TotalHits - submitted.TotalHits;
            statistics.MaxCombo = Math.Max(statistics.MaxCombo, all.MaxCombo);

            if (totalScore != 0)
                statistics.Level = OfflineProfileStatistics.CalculateLevel(statistics.TotalScore);

            var grades = statistics.GradesCount;
            var allGrades = all.GradesCount;
            var submittedGrades = submitted.GradesCount;

            statistics.GradesCount = new UserStatistics.Grades
            {
                SSPlus = Math.Max(0, (grades.SSPlus ?? 0) + (allGrades.SSPlus ?? 0) - (submittedGrades.SSPlus ?? 0)),
                SS = Math.Max(0, grades.SS + allGrades.SS - submittedGrades.SS),
                SPlus = Math.Max(0, (grades.SPlus ?? 0) + (allGrades.SPlus ?? 0) - (submittedGrades.SPlus ?? 0)),
                S = Math.Max(0, grades.S + allGrades.S - submittedGrades.S),
                A = Math.Max(0, grades.A + allGrades.A - submittedGrades.A),
            };
        }

        private static double weighted(IReadOnlyList<Score> scores)
        {
            double total = 0;

            for (int i = 0; i < scores.Count; i++)
                total += scores[i].PP * Math.Pow(OfflineProfileStatistics.WEIGHT_FACTOR, i);

            return total;
        }

        private static double accuracy(IReadOnlyList<Score> scores) => OfflineProfileStatistics.CalculateAccuracy(scores.Select(s => s.Accuracy).ToList());

        private static List<APIUserMostPlayedBeatmap> mergeMostPlayed(IReadOnlyList<APIUserMostPlayedBeatmap> online, IReadOnlyList<ScoreInfo> unsubmitted)
        {
            var merged = online.ToDictionary(m => m.BeatmapID.ToString());

            foreach (var group in unsubmitted.Where(s => s.BeatmapInfo != null).GroupBy(s => GetBeatmapKey(s.BeatmapInfo!)))
            {
                if (merged.TryGetValue(group.Key, out var existing))
                {
                    existing.PlayCount += group.Count();
                    continue;
                }

                var beatmap = OfflineProfileStatistics.CreateAPIBeatmap(group.First().BeatmapInfo!);

                merged[group.Key] = new APIUserMostPlayedBeatmap
                {
                    BeatmapID = beatmap.OnlineID,
                    PlayCount = group.Count(),
                    BeatmapInfo = beatmap,
                    BeatmapSet = beatmap.BeatmapSet!,
                };
            }

            return merged.Values.OrderByDescending(m => m.PlayCount).ToList();
        }

        private static APIUserHistoryCount[]? mergeMonthlyPlayCounts(APIUserHistoryCount[]? online, IReadOnlyList<ScoreInfo> unsubmitted)
        {
            if (unsubmitted.Count == 0)
                return online;

            var counts = (online ?? Array.Empty<APIUserHistoryCount>()).ToDictionary(c => new DateTime(c.Date.Year, c.Date.Month, 1), c => c.Count);

            foreach (var score in unsubmitted)
            {
                var month = new DateTime(score.Date.Year, score.Date.Month, 1);
                counts[month] = counts.GetValueOrDefault(month) + 1;
            }

            return counts.OrderBy(kvp => kvp.Key).Select(kvp => new APIUserHistoryCount { Date = kvp.Key, Count = kvp.Value }).ToArray();
        }
    }
}
