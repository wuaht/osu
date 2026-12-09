// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.UI;
using osu.Game.Rulesets.Osu.UI.Cursor;
using osu.Game.Rulesets.UI;
using osu.Game.Screens.Edit;
using osu.Game.Skinning;
using osuTK;

namespace osu.Game.Rulesets.Osu.Edit
{
    public partial class DrawableOsuEditorRuleset : DrawableOsuRuleset
    {
        public DrawableOsuEditorRuleset(Ruleset ruleset, IBeatmap beatmap, IReadOnlyList<Mod> mods)
            : base(ruleset, beatmap, mods)
        {
        }

        protected override Playfield CreatePlayfield() => new OsuEditorPlayfield();

        public override PlayfieldAdjustmentContainer CreatePlayfieldAdjustmentContainer() => new OsuPlayfieldAdjustmentContainer { Size = Vector2.One };

        private partial class OsuEditorPlayfield : OsuPlayfield
        {
            [Resolved]
            private EditorBeatmap editorBeatmap { get; set; } = null!;

            private Bindable<bool> showAutoplayCursor = null!;

            /// <summary>
            /// The autoplay cursor is slightly transparent by default, so that it does not cover the objects being edited.
            /// </summary>
            private Bindable<float> autoplayCursorOpacity = null!;

            protected override GameplayCursorContainer CreateCursor() => new OsuEditorCursorContainer();

            public OsuEditorPlayfield()
            {
                HitPolicy = new AnyOrderHitPolicy();
            }

            [BackgroundDependencyLoader]
            private void load(OsuConfigManager config)
            {
                showAutoplayCursor = config.GetBindable<bool>(OsuSetting.SlopEditorShowAutoplayCursor);
                autoplayCursorOpacity = config.GetBindable<float>(OsuSetting.SlopEditorAutoplayCursorOpacity);
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                editorBeatmap.BeatmapReprocessed += onBeatmapReprocessed;

                showAutoplayCursor.BindValueChanged(_ => updateCursorAlpha());
                autoplayCursorOpacity.BindValueChanged(_ => updateCursorAlpha(), true);
            }

            private void updateCursorAlpha() => Cursor!.Alpha = showAutoplayCursor.Value ? autoplayCursorOpacity.Value : 0;

            private void onBeatmapReprocessed() => ApplyCircleSizeToPlayfieldBorder(editorBeatmap);

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);

                if (editorBeatmap.IsNotNull())
                    editorBeatmap.BeatmapReprocessed -= onBeatmapReprocessed;
            }
        }

        /// <summary>
        /// Displays the cursor of the autoplay replay.
        /// </summary>
        private partial class OsuEditorCursorContainer : OsuCursorContainer
        {
            [Resolved]
            private EditorClock editorClock { get; set; } = null!;

            [Resolved]
            private EditorBeatmap editorBeatmap { get; set; } = null!;

            private EditorCursorSkinSource? cursorSkinSource;

            private Bindable<bool> speedColour = null!;

            /// <summary>
            /// The speed in osu!px per ms of beatmap time at which the trail is fully red: the fastest jump of the beatmap.
            /// Measured against the editor clock, so that the playback rate does not change the colours.
            /// </summary>
            private double fastSpeed = default_fast_speed;

            private const double default_fast_speed = 1.5;

            /// <summary>
            /// The fraction of <see cref="fastSpeed"/> below which the trail is fully green.
            /// </summary>
            private const double slow_speed_fraction = 0.15;

            /// <summary>
            /// The shortest gap between objects which counts towards <see cref="fastSpeed"/>.
            /// </summary>
            // shortcut: overlapping objects (e.g. 2B) would otherwise make a near-zero gap the fastest jump; raise if 1/4 streams above 300 BPM should count fully.
            private const double min_jump_gap = 50;

            private Vector2? lastPosition;
            private double lastTime;
            private double smoothedSpeed;

            [BackgroundDependencyLoader]
            private void load(OsuConfigManager config)
            {
                speedColour = config.GetBindable<bool>(OsuSetting.SlopEditorAutoplayTrailSpeedColour);
            }

            protected override Colour4? TrailPartColour => speedColour.Value ? speedToColour(smoothedSpeed) : null;

            protected override void LoadComplete()
            {
                base.LoadComplete();

                editorBeatmap.BeatmapReprocessed += updateFastSpeed;
                updateFastSpeed();
            }

            private void updateFastSpeed()
            {
                double max = 0;
                OsuHitObject? previous = null;

                foreach (var hitObject in editorBeatmap.HitObjects.OfType<OsuHitObject>())
                {
                    if (hitObject is Spinner)
                    {
                        previous = null;
                        continue;
                    }

                    if (previous != null)
                    {
                        double gap = Math.Max(min_jump_gap, hitObject.StartTime - previous.GetEndTime());
                        max = Math.Max(max, Vector2.Distance(hitObject.StackedPosition, previous.StackedEndPosition) / gap);
                    }

                    previous = hitObject;
                }

                fastSpeed = max > 0 ? max : default_fast_speed;
            }

            private Colour4 speedToColour(double speed)
            {
                double slowSpeed = fastSpeed * slow_speed_fraction;
                float progress = (float)Math.Clamp((speed - slowSpeed) / (fastSpeed - slowSpeed), 0, 1);

                // hue 1/3 is green, 0 is red; yellow sits in between.
                return Colour4.FromHSV((1 - progress) / 3f, 1, 1);
            }

            protected override void Update()
            {
                // measured before the base update, which adds trail parts with the current colour.
                updateSpeed();
                base.Update();
            }

            private void updateSpeed()
            {
                Vector2 position = ActiveCursor.Position;
                double time = editorClock.CurrentTime;
                double elapsed = time - lastTime;

                if (lastPosition == null || editorClock.SeekingOrStopped.Value || elapsed <= 0)
                {
                    lastPosition = position;
                    lastTime = time;
                    return;
                }

                double speed = Vector2.Distance(position, lastPosition.Value) / elapsed;

                // smooth over roughly 30ms of beatmap time, so single frames do not flicker.
                smoothedSpeed += (speed - smoothedSpeed) * Math.Min(1, elapsed / 30);

                lastPosition = position;
                lastTime = time;
            }

            protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
            {
                var dependencies = new DependencyContainer(base.CreateChildDependencies(parent));

                dependencies.CacheAs<ISkinSource>(cursorSkinSource = new EditorCursorSkinSource(
                    parent.Get<ISkinSource>(), parent.Get<SkinManager>(), parent.Get<OsuConfigManager>(), parent.Get<IBeatmap>()));

                return dependencies;
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                cursorSkinSource?.Dispose();

                if (editorBeatmap.IsNotNull())
                    editorBeatmap.BeatmapReprocessed -= updateFastSpeed;
            }

            protected override void UpdateAfterChildren()
            {
                base.UpdateAfterChildren();

                // with speed colours, the trail stays while paused, so that the spacing can be looked at.
                bool keepWhilePaused = speedColour.Value;
                bool stopped = !editorClock.IsRunning;

                SetTrailFadeFrozen(keepWhilePaused && stopped);

                // seeking moves the cursor across the playfield instantly, which would leave long trails behind.
                if (keepWhilePaused ? editorClock.IsSeeking : editorClock.SeekingOrStopped.Value)
                    ClearTrails();
            }
        }
    }
}
