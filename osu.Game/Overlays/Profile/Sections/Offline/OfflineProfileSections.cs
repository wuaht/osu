// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Localisation;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.OfflineProfiles;
using osu.Game.Overlays.Profile.Sections.Historical;
using osu.Game.Overlays.Profile.Sections.Ranks;
using osu.Game.Resources.Localisation.Web;
using osu.Game.Scoring;
using osuTK;

namespace osu.Game.Overlays.Profile.Sections.Offline
{
    /// <summary>
    /// The best performance of an offline profile, like <see cref="RanksSection"/>.
    /// </summary>
    public partial class OfflineRanksSection : ProfileSection
    {
        public override LocalisableString Title => UsersStrings.ShowExtraTopRanksTitle;

        public override string Identifier => @"top_ranks";

        public OfflineRanksSection(OfflineProfileStatistics statistics)
        {
            Children = new[]
            {
                new OfflineScoresSubsection(User, UsersStrings.ShowExtraTopRanksBestTitle, statistics.TopPlays, statistics.IncludesUnrankedBeatmaps, true),
            };
        }
    }

    /// <summary>
    /// The recent plays of an offline profile, like <see cref="HistoricalSection"/>.
    /// </summary>
    public partial class OfflineHistoricalSection : ProfileSection
    {
        public override LocalisableString Title => UsersStrings.ShowExtraHistoricalTitle;

        public override string Identifier => @"historical";

        public OfflineHistoricalSection(OfflineProfileStatistics statistics)
        {
            Children = new[]
            {
                new OfflineScoresSubsection(User, OfflineProfileStrings.RecentPlays, statistics.RecentPlays, statistics.IncludesUnrankedBeatmaps, false),
            };
        }
    }

    /// <summary>
    /// The best performance of an osu! account combined with its local scores which weren't submitted, like <see cref="RanksSection"/>.
    /// </summary>
    public partial class OnlineAccountRanksSection : ProfileSection
    {
        public override LocalisableString Title => UsersStrings.ShowExtraTopRanksTitle;

        public override string Identifier => @"top_ranks";

        public OnlineAccountRanksSection(OnlineAccountStatistics statistics)
        {
            Children = new Drawable[]
            {
                new PaginatedScoreContainer(ScoreType.Pinned, User, UsersStrings.ShowExtraTopRanksPinnedTitle),
                new OfflineScoresSubsection(User, UsersStrings.ShowExtraTopRanksBestTitle, statistics.TopPlays, statistics.IncludesUnrankedBeatmaps, true),
                new PaginatedScoreContainer(ScoreType.Firsts, User, UsersStrings.ShowExtraTopRanksFirstTitle),
            };
        }
    }

    /// <summary>
    /// The history of an osu! account combined with its local scores which weren't submitted, like <see cref="HistoricalSection"/>.
    /// </summary>
    public partial class OnlineAccountHistoricalSection : ProfileSection
    {
        public override LocalisableString Title => UsersStrings.ShowExtraHistoricalTitle;

        public override string Identifier => @"historical";

        public OnlineAccountHistoricalSection(OnlineAccountStatistics statistics)
        {
            Children = new Drawable[]
            {
                new PlayHistorySubsection(User),
                new MostPlayedSubsection(User, statistics.MostPlayedBeatmaps),
                new OfflineScoresSubsection(User, UsersStrings.ShowExtraHistoricalRecentPlaysTitle, statistics.RecentPlays, statistics.IncludesUnrankedBeatmaps, false),
                new ReplaysSubsection(User),
            };
        }

        /// <summary>
        /// Lists most played beatmaps like <see cref="PaginatedMostPlayedBeatmapContainer"/>.
        /// </summary>
        private partial class MostPlayedSubsection : ProfileSubsection
        {
            private readonly IReadOnlyList<APIUserMostPlayedBeatmap> beatmaps;

            public MostPlayedSubsection(Bindable<UserProfileData?> user, IReadOnlyList<APIUserMostPlayedBeatmap> beatmaps)
                : base(user, UsersStrings.ShowExtraHistoricalMostPlayedTitle, CounterVisibilityState.AlwaysVisible)
            {
                this.beatmaps = beatmaps;
            }

            protected override Drawable CreateContent() => new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 2),
                Children = beatmaps.Select(b => new DrawableMostPlayedBeatmap(b)).ToArray(),
            };

            protected override void LoadComplete()
            {
                base.LoadComplete();
                SetCount(beatmaps.Count);
            }
        }
    }

    /// <summary>
    /// Lists local scores (and scores from osu!) like <see cref="PaginatedScoreContainer"/>.
    /// </summary>
    public partial class OfflineScoresSubsection : ProfileSubsection
    {
        private readonly IReadOnlyList<OnlineAccountStatistics.Score> scores;
        private readonly bool includeUnrankedBeatmaps;
        private readonly bool weighted;
        private readonly bool markLocalScores;

        /// <param name="user">The user whose scores are listed.</param>
        /// <param name="headerText">The header of the list.</param>
        /// <param name="scores">The scores to list.</param>
        /// <param name="includeUnrankedBeatmaps">Whether scores on unranked beatmaps award performance.</param>
        /// <param name="weighted">Whether the scores are weighted by their position in the list (like the best performance of osu! accounts).</param>
        public OfflineScoresSubsection(Bindable<UserProfileData?> user, LocalisableString headerText, IReadOnlyList<ScoreInfo> scores, bool includeUnrankedBeatmaps, bool weighted)
            : this(user, headerText, scores.Select(s => new OnlineAccountStatistics.Score(null, s)).ToList(), includeUnrankedBeatmaps, weighted, false)
        {
        }

        /// <param name="user">The user whose scores are listed.</param>
        /// <param name="headerText">The header of the list.</param>
        /// <param name="scores">The scores from osu! and the local scores which weren't submitted, which are marked with a badge.</param>
        /// <param name="includeUnrankedBeatmaps">Whether local scores on unranked beatmaps award performance.</param>
        /// <param name="weighted">Whether the scores are weighted by their position in the list (like the best performance of osu! accounts).</param>
        public OfflineScoresSubsection(Bindable<UserProfileData?> user, LocalisableString headerText, IReadOnlyList<OnlineAccountStatistics.Score> scores, bool includeUnrankedBeatmaps,
                                       bool weighted)
            : this(user, headerText, scores, includeUnrankedBeatmaps, weighted, true)
        {
        }

        private OfflineScoresSubsection(Bindable<UserProfileData?> user, LocalisableString headerText, IReadOnlyList<OnlineAccountStatistics.Score> scores, bool includeUnrankedBeatmaps,
                                        bool weighted, bool markLocalScores)
            : base(user, headerText, CounterVisibilityState.AlwaysVisible)
        {
            this.scores = scores;
            this.includeUnrankedBeatmaps = includeUnrankedBeatmaps;
            this.weighted = weighted;
            this.markLocalScores = markLocalScores;
        }

        protected override Drawable CreateContent()
        {
            if (scores.Count == 0)
            {
                return new OsuSpriteText
                {
                    Font = OsuFont.GetFont(size: 15),
                    Text = OfflineProfileStrings.NoScores,
                };
            }

            return new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 2),
                Children = scores.Select(createDrawableScore).ToArray(),
            };
        }

        private DrawableProfileScore createDrawableScore(OnlineAccountStatistics.Score score, int index)
        {
            var local = score.LocalScore;
            var solo = local != null ? CreateSoloScoreInfo(local, includeUnrankedBeatmaps) : score.OnlineScore!;

            return weighted
                ? new DrawableProfileWeightedScore(solo, Math.Pow(OfflineProfileStatistics.WEIGHT_FACTOR, index))
                {
                    Ruleset = local?.Ruleset,
                    ShowPerformanceOnAnyBeatmap = local != null && includeUnrankedBeatmaps,
                    IsLocal = local != null && markLocalScores,
                }
                : new DrawableProfileScore(solo)
                {
                    Ruleset = local?.Ruleset,
                    ShowPerformanceOnAnyBeatmap = local != null && includeUnrankedBeatmaps,
                    IsLocal = local != null && markLocalScores,
                };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            SetCount(scores.Count);
        }

        /// <summary>
        /// Converts a local score to the format of scores on osu! profiles.
        /// </summary>
        /// <param name="score">The score.</param>
        /// <param name="includeUnrankedBeatmaps">Whether scores on unranked beatmaps award performance.</param>
        public static SoloScoreInfo CreateSoloScoreInfo(ScoreInfo score, bool includeUnrankedBeatmaps)
        {
            var solo = SoloScoreInfo.ForSubmission(score);

            var beatmap = score.BeatmapInfo!;

            solo.EndedAt = score.Date;
            solo.BeatmapID = beatmap.OnlineID;
            solo.Ranked = OfflineProfileStatistics.AwardsPerformance(score, includeUnrankedBeatmaps);
            solo.Processed = true;
            solo.Beatmap = OfflineProfileStatistics.CreateAPIBeatmap(beatmap);

            return solo;
        }
    }
}
