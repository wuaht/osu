// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Logging;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Cursor;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Online;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.OfflineProfiles;
using osu.Game.Overlays.Profile;
using osu.Game.Overlays.Profile.Sections;
using osu.Game.Overlays.Profile.Sections.Offline;
using osu.Game.Rulesets;
using osu.Game.Users;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays
{
    public partial class UserProfileOverlay : FullscreenOverlay<ProfileHeader>
    {
        protected override Container<Drawable> Content => onlineViewContainer;

        private readonly OnlineViewContainer onlineViewContainer;
        private readonly LoadingLayer loadingLayer;

        private ProfileSection? lastSection;
        private ProfileSection[]? sections;
        private GetUserRequest? userReq;
        private ProfileSectionsContainer? sectionsContainer;
        private ProfileSectionTabControl? tabs;

        private IUser? user;
        private IRulesetInfo? ruleset;

        private readonly IBindable<APIState> apiState = new Bindable<APIState>();

        [Resolved]
        private RulesetStore rulesets { get; set; } = null!;

        [Resolved]
        private OfflineProfileManager? offlineProfiles { get; set; }

        [Resolved]
        private IBindable<RulesetInfo> gameRuleset { get; set; } = null!;

        private CancellationTokenSource? offlineStatisticsCancellation;

        public UserProfileOverlay()
            : base(OverlayColourScheme.Pink)
        {
            base.Content.Add(new PopoverContainer
            {
                RelativeSizeAxes = Axes.Both,
                Children = new Drawable[]
                {
                    onlineViewContainer = new OnlineViewContainer($"Sign in to view the {Header.Title.Title}")
                    {
                        RelativeSizeAxes = Axes.Both
                    },
                    loadingLayer = new LoadingLayer(true)
                }
            });
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            apiState.BindTo(API.State);
            apiState.BindValueChanged(state => Schedule(() =>
            {
                if (state.NewValue == APIState.Online && user != null)
                    Scheduler.AddOnce(fetchAndSetContent);
            }));
        }

        protected override ProfileHeader CreateHeader() => new ProfileHeader();

        protected override Color4 BackgroundColour => ColourProvider.Background5;

        public void ShowUser(IUser userToShow, IRulesetInfo? userRuleset = null)
        {
            if (userToShow.OnlineID == APIUser.SYSTEM_USER_ID)
                return;

            user = userToShow;
            ruleset = userRuleset;

            Show();
            Scheduler.AddOnce(fetchAndSetContent);
        }

        private void fetchAndSetContent()
        {
            Debug.Assert(user != null);

            offlineStatisticsCancellation?.Cancel();

            // offline profiles are always refreshed, as their statistics are calculated locally and may have changed.
            if (OfflineProfileUser.IsOfflineProfileID(user.OnlineID))
            {
                showOfflineProfile(user.OnlineID);
                return;
            }

            onlineViewContainer.ShowContentWhileOffline = false;

            bool sameUser = user.OnlineID == Header.User.Value?.User.Id;
            if (sameUser && ruleset?.MatchesOnlineID(Header.User.Value?.Ruleset) == true)
                return;

            sectionsContainer?.ExpandableHeader = null;

            userReq?.Cancel();
            lastSection = null;

            sections = !user.IsBot
                ? new ProfileSection[]
                {
                    new AboutSection(),
                    new RecentSection(),
                    new RanksSection(),
                    //new MedalsSection(),
                    new HistoricalSection(),
                    new BeatmapsSection(),
                    new KudosuSection()
                }
                : Array.Empty<ProfileSection>();

            if (!sameUser)
                changeOverlayColours(OverlayColourScheme.Pink.GetHue());

            recreateBaseContent();

            // osu! has no statistics in rulesets which aren't available online, so those of the local user are calculated from their local scores like offline profiles.
            var localStatisticsRuleset = ruleset != null && !ruleset.IsLegacyRuleset() && offlineProfiles != null && user.OnlineID == API.LocalUser.Value.OnlineID
                ? rulesets.GetRuleset(ruleset.ShortName)
                : null;

            if (API.State.Value != APIState.Offline)
            {
                var requestRuleset = localStatisticsRuleset == null ? ruleset : null;
                userReq = user.OnlineID > 1 ? new GetUserRequest(user.OnlineID, requestRuleset) : new GetUserRequest(user.Username, requestRuleset);
                userReq.Success += u =>
                {
                    if (localStatisticsRuleset == null)
                    {
                        if (offlineProfiles?.IncludeLocalScoresOfOnlineAccounts.Value == true && u.OnlineID == API.LocalUser.Value.OnlineID)
                            loadOnlineAccountStatistics(u, ruleset);
                        else
                            userLoadComplete(u, ruleset);
                        return;
                    }

                    var cancellation = offlineStatisticsCancellation = new CancellationTokenSource();

                    offlineProfiles!.CalculateStatisticsAsync(u.OnlineID, localStatisticsRuleset, cancellation.Token).ContinueWith(task => Schedule(() =>
                    {
                        if (cancellation.IsCancellationRequested)
                            return;

                        if (!task.IsCompletedSuccessfully)
                        {
                            Logger.Error(task.Exception, $"Failed to calculate the local statistics of {u.Username}");
                            loadingLayer.Hide();
                            return;
                        }

                        userLoadComplete(u, ruleset, task.GetResultSafely());
                    }), CancellationToken.None);
                };

                API.Queue(userReq);
                loadingLayer.Show();
            }
        }

        /// <summary>
        /// Shows the profile of the local user with their local scores which weren't submitted to osu!.
        /// </summary>
        private void loadOnlineAccountStatistics(APIUser user, IRulesetInfo? userRuleset)
        {
            var cancellation = offlineStatisticsCancellation = new CancellationTokenSource();
            var ruleset = rulesets.GetRuleset(userRuleset?.ShortName ?? user.PlayMode).AsNonNull();

            offlineProfiles!.CalculateOnlineAccountStatisticsAsync(user, ruleset, true, cancellation.Token).ContinueWith(task => Schedule(() =>
            {
                if (cancellation.IsCancellationRequested)
                    return;

                if (!task.IsCompletedSuccessfully)
                {
                    Logger.Error(task.Exception, $"Failed to add the local scores to the profile of {user.Username}");
                    userLoadComplete(user, userRuleset);
                    return;
                }

                userLoadComplete(user, userRuleset, accountStatistics: task.GetResultSafely());
            }), CancellationToken.None);
        }

        private void userLoadComplete(APIUser loadedUser, IRulesetInfo? userRuleset, OfflineProfileStatistics? localStatistics = null, OnlineAccountStatistics? accountStatistics = null)
        {
            Debug.Assert(sections != null && sectionsContainer != null && tabs != null);

            if (accountStatistics != null)
            {
                loadedUser.MonthlyPlayCounts = accountStatistics.MonthlyPlayCounts ?? loadedUser.MonthlyPlayCounts;
                sections = sections.Select(s => s switch
                {
                    RanksSection => new OnlineAccountRanksSection(accountStatistics),
                    HistoricalSection => new OnlineAccountHistoricalSection(accountStatistics),
                    _ => s
                }).ToArray();
            }

            if (localStatistics != null)
            {
                loadedUser.Statistics = localStatistics.Statistics;
                sections = sections.Select(s => s switch
                {
                    RanksSection => new OfflineRanksSection(localStatistics),
                    HistoricalSection => new OfflineHistoricalSection(localStatistics),
                    _ => s
                }).ToArray();
            }

            // reuse header and content if same colour scheme, otherwise recreate both.
            int profileHue = loadedUser.ProfileHue ?? OverlayColourScheme.Pink.GetHue();

            if (changeOverlayColours(profileHue))
                recreateBaseContent();

            var actualRuleset = rulesets.GetRuleset(userRuleset?.ShortName ?? loadedUser.PlayMode).AsNonNull();

            var userProfile = new UserProfileData(loadedUser, actualRuleset);
            Header.User.Value = userProfile;

            if (loadedUser.ProfileOrder != null)
            {
                foreach (string id in loadedUser.ProfileOrder)
                {
                    var sec = sections.FirstOrDefault(s => s.Identifier == id);

                    // the "me!" section is only shown if the user has written something.
                    if (sec is AboutSection && string.IsNullOrWhiteSpace(loadedUser.Page?.Html))
                        continue;

                    if (sec != null)
                    {
                        sec.User.Value = userProfile;

                        sectionsContainer.Add(sec);
                        tabs.AddItem(sec);
                    }
                }
            }

            loadingLayer.Hide();
        }

        /// <summary>
        /// Shows an offline profile, whose statistics are calculated from its local scores.
        /// </summary>
        private void showOfflineProfile(int userId)
        {
            userReq?.Cancel();
            lastSection = null;
            sectionsContainer?.ExpandableHeader = null;

            var profile = offlineProfiles?.GetProfileByUserID(userId);

            onlineViewContainer.ShowContentWhileOffline = true;

            changeOverlayColours(OverlayColourScheme.Pink.GetHue());
            recreateBaseContent();

            if (profile == null)
            {
                loadingLayer.Hide();
                return;
            }

            // unlike osu! accounts, offline profiles have statistics in all rulesets. without a requested ruleset, the one currently played is shown.
            var actualRuleset = rulesets.GetRuleset(ruleset?.ShortName ?? gameRuleset.Value.ShortName) ?? rulesets.GetRuleset(@"osu").AsNonNull();

            loadingLayer.Show();

            var cancellation = offlineStatisticsCancellation = new CancellationTokenSource();

            offlineProfiles!.CalculateRankingAsync(actualRuleset, cancellation.Token).ContinueWith(task => Schedule(() =>
            {
                if (cancellation.IsCancellationRequested)
                    return;

                var entry = task.IsCompletedSuccessfully ? task.GetResultSafely().GetEntry(profile) : null;

                if (entry == null)
                {
                    if (task.Exception != null)
                        Logger.Error(task.Exception, $"Failed to calculate the statistics of offline profile {profile.Username}");

                    loadingLayer.Hide();
                    return;
                }

                offlineProfileLoadComplete(profile, actualRuleset, entry.Statistics, task.GetResultSafely());
            }), CancellationToken.None);
        }

        private void offlineProfileLoadComplete(OfflineProfile profile, RulesetInfo profileRuleset, OfflineProfileStatistics statistics, OfflineProfileRanking ranking)
        {
            Debug.Assert(sectionsContainer != null && tabs != null);

            var profileUser = profile.CreateUser();
            profileUser.Statistics = statistics.Statistics;
            // the default ruleset is the most played one.
            profileUser.PlayMode = profile.PlayCounts.Where(kvp => kvp.Value > 0 && rulesets.GetRuleset(kvp.Key) != null)
                                          .OrderByDescending(kvp => kvp.Value)
                                          .Select(kvp => kvp.Key)
                                          .FirstOrDefault() ?? @"osu";

            var userProfile = new UserProfileData(profileUser, profileRuleset);
            Header.User.Value = userProfile;

            sections = new ProfileSection[]
            {
                new OfflineRanksSection(statistics),
                new OfflineHistoricalSection(statistics),
                new OfflineRankingSection(ranking, profileRuleset),
            };

            foreach (var section in sections)
            {
                section.User.Value = userProfile;

                sectionsContainer.Add(section);
                tabs.AddItem(section);
            }

            loadingLayer.Hide();
        }

        private void recreateBaseContent()
        {
            Child = new OsuContextMenuContainer
            {
                RelativeSizeAxes = Axes.Both,
                Child = sectionsContainer = new ProfileSectionsContainer
                {
                    ExpandableHeader = Header,
                    FixedHeader = tabs = new ProfileSectionTabControl
                    {
                        RelativeSizeAxes = Axes.X,
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                    },
                    HeaderBackground = new Box
                    {
                        // this is only visible as the ProfileTabControl background
                        Colour = ColourProvider.Background5,
                        RelativeSizeAxes = Axes.Both
                    },
                }
            };

            sectionsContainer.SelectedSection.ValueChanged += section =>
            {
                if (lastSection != section.NewValue)
                {
                    lastSection = section.NewValue;
                    tabs.Current.Value = lastSection!;
                }
            };

            tabs.Current.ValueChanged += section =>
            {
                if (lastSection == null)
                {
                    lastSection = sectionsContainer.Children.FirstOrDefault();
                    if (lastSection != null)
                        tabs.Current.Value = lastSection;
                    return;
                }

                if (lastSection != section.NewValue)
                {
                    lastSection = section.NewValue;
                    sectionsContainer.ScrollTo(lastSection);
                }
            };
        }

        private bool changeOverlayColours(int hue)
        {
            if (hue == ColourProvider.Hue)
                return false;

            ColourProvider.ChangeColourScheme(hue);

            RecreateHeader();
            UpdateColours();
            return true;
        }

        private partial class ProfileSectionTabControl : OsuTabControl<ProfileSection>
        {
            public ProfileSectionTabControl()
            {
                Height = 40;
                Padding = new MarginPadding { Horizontal = HORIZONTAL_PADDING };
                TabContainer.Spacing = new Vector2(20);
            }

            protected override TabItem<ProfileSection> CreateTabItem(ProfileSection value) => new ProfileSectionTabItem(value);

            protected override bool OnClick(ClickEvent e) => true;

            protected override bool OnHover(HoverEvent e) => true;

            private partial class ProfileSectionTabItem : TabItem<ProfileSection>
            {
                private OsuSpriteText text = null!;

                [Resolved]
                private OverlayColourProvider colourProvider { get; set; } = null!;

                public ProfileSectionTabItem(ProfileSection value)
                    : base(value)
                {
                }

                [BackgroundDependencyLoader]
                private void load()
                {
                    AutoSizeAxes = Axes.Both;
                    Anchor = Anchor.CentreLeft;
                    Origin = Anchor.CentreLeft;

                    InternalChild = text = new OsuSpriteText
                    {
                        Text = Value.Title
                    };

                    updateState();
                }

                protected override void OnActivated() => updateState();

                protected override void OnDeactivated() => updateState();

                protected override bool OnHover(HoverEvent e)
                {
                    updateState();
                    return true;
                }

                protected override void OnHoverLost(HoverLostEvent e) => updateState();

                private void updateState()
                {
                    text.Font = OsuFont.Default.With(size: 14, weight: Active.Value ? FontWeight.SemiBold : FontWeight.Regular);

                    Colour4 textColour;

                    if (IsHovered)
                        textColour = colourProvider.Light1;
                    else
                        textColour = Active.Value ? colourProvider.Content1 : colourProvider.Light2;

                    text.FadeColour(textColour, 300, Easing.OutQuint);
                }
            }
        }

        private partial class ProfileSectionsContainer : SectionsContainer<ProfileSection>
        {
            private OverlayScrollContainer scroll = null!;

            public ProfileSectionsContainer()
            {
                RelativeSizeAxes = Axes.Both;
            }

            protected override UserTrackingScrollContainer CreateScrollContainer() => scroll = new OverlayScrollContainer();

            // Reverse child ID is required so expanding beatmap panels can appear above sections below them.
            // This can also be done by setting Depth when adding new sections above if using ReverseChildID turns out to have any issues.
            protected override FlowContainer<ProfileSection> CreateScrollContentContainer() => new ReverseChildIDFillFlowContainer<ProfileSection>
            {
                Direction = FillDirection.Vertical,
                AutoSizeAxes = Axes.Y,
                RelativeSizeAxes = Axes.X,
                Spacing = new Vector2(0, 10),
                Padding = new MarginPadding { Horizontal = 10 },
                Margin = new MarginPadding { Bottom = 10 },
            };

            protected override void LoadComplete()
            {
                base.LoadComplete();

                // Ensure the scroll-to-top button is displayed above the fixed header.
                AddInternal(scroll.Button.CreateProxy());
            }
        }
    }
}
