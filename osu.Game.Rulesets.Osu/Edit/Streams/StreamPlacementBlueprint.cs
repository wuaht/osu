// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Edit.Blueprints.HitCircles.Components;
using osu.Game.Rulesets.Osu.Edit.Blueprints.Sliders;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Screens.Edit;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Rulesets.Osu.Edit.Streams
{
    /// <summary>
    /// Places an <see cref="EditorStream"/>. The path is drawn exactly like the one of a slider.
    /// </summary>
    public partial class StreamPlacementBlueprint : SliderPlacementBlueprint
    {
        protected override bool ShowsPlacementObject => false;

        protected override bool SnapsLength => false;

        protected override bool ShowsSliderPieces => false;

        [Resolved]
        private EditorBeatmap editorBeatmap { get; set; } = null!;

        [Resolved]
        private EditorStreamManager? streamManager { get; set; }

        [Resolved]
        private OsuSliderVelocityToolboxGroup? sliderVelocityToolbox { get; set; }

        private StreamPathLine pathLine = null!;
        private Container<HitCirclePiece> circlePieces = null!;

        private Container densityLabel = null!;
        private OsuSpriteText densityText = null!;

        private float circleScale = 1;

        /// <summary>
        /// The densities chosen by scrolling while placing, keyed by the anchors of the placement slider.
        /// Anchors without an entry continue the density of the previous one.
        /// </summary>
        private readonly Dictionary<PathControlPoint, double> anchorDensities = new Dictionary<PathControlPoint, double>();

        /// <summary>
        /// The wiggles chosen by scrolling while holding D, keyed by the anchors which start their segments.
        /// </summary>
        private readonly Dictionary<PathControlPoint, double> anchorWiggles = new Dictionary<PathControlPoint, double>();

        /// <summary>
        /// The segments toggled to gradually change their density with A, keyed by their starting anchors, with the density they change to (if one was chosen).
        /// </summary>
        private readonly Dictionary<PathControlPoint, double?> gradualTargets = new Dictionary<PathControlPoint, double?>();

        [BackgroundDependencyLoader]
        private void load(OsuColour colours)
        {
            Add(pathLine = new StreamPathLine { Depth = 2 });
            Add(circlePieces = new Container<HitCirclePiece> { RelativeSizeAxes = Axes.Both, Depth = 1 });
            Add(densityLabel = new Container
            {
                Origin = Anchor.TopCentre,
                AutoSizeAxes = Axes.Both,
                Masking = true,
                CornerRadius = 4,
                Depth = 0,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.Black,
                        Alpha = 0.6f,
                    },
                    densityText = new OsuSpriteText
                    {
                        Margin = new MarginPadding { Horizontal = 4, Vertical = 1 },
                        Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                        Colour = colours.Yellow,
                    },
                },
            });

            var template = new HitCircle();
            template.ApplyDefaults(editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty);
            circleScale = template.Scale;
        }

        protected override void OnSliderUpdated()
        {
            base.OnSliderUpdated();

            if (!IsLoaded || PlacementActive == PlacementState.Finished)
            {
                pathLine.Alpha = 0;
                circlePieces.Alpha = 0;
                densityLabel.Alpha = 0;
                clearTimelinePreview();
                return;
            }

            circlePieces.Alpha = 1;

            List<Vector2> layout;

            if (PlacementActive == PlacementState.Waiting)
            {
                // like the other placement tools, show where the first circle is going to be placed.
                pathLine.Alpha = 0;
                densityLabel.Alpha = 0;
                layout = new List<Vector2> { HitObject.Position };
                clearTimelinePreview();
            }
            else
            {
                pathLine.Alpha = 1;
                densityLabel.Alpha = 1;

                pathLine.UpdateFrom(HitObject);

                var stream = createStream();
                var circles = stream.Generate(editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty.SliderMultiplier);
                layout = circles.Select(c => c.Position).ToList();
                updateTimelinePreview(circles.Select(c => c.Time).ToList());

                var points = stream.Path.Path.ControlPoints;
                densityLabel.Position = HitObject.Position + points[^1].Position + new Vector2(0, circleScale * OsuHitObject.OBJECT_RADIUS * 0.6f + 8);
                var segmentStart = points[HitObject.Path.ControlPoints.IndexOf(currentSegmentStart())];
                string text = $"{format(stream.GetDensity(segmentStart))}x";

                if (stream.GetAccelerates(segmentStart))
                    text += $" → {format(stream.GetDensity(points[^1]))}x";

                double wiggle = stream.GetWiggle(segmentStart);
                densityText.Text = text + (wiggle != 0 ? $" · w{format(wiggle)}" : string.Empty);

                static string format(double value) => value.ToString("0.0#", CultureInfo.InvariantCulture);
            }

            while (circlePieces.Count < layout.Count)
                circlePieces.Add(new HitCirclePiece());

            for (int i = 0; i < circlePieces.Count; i++)
            {
                var piece = circlePieces[i];

                if (i >= layout.Count)
                {
                    piece.Alpha = 0;
                    continue;
                }

                piece.Alpha = 1;
                piece.Position = layout[i];
                piece.Scale = new Vector2(circleScale);
            }
        }

        protected override bool OnScroll(ScrollEvent e)
        {
            // before placement starts, scrolling seeks to the time to place the stream at.
            if (PlacementActive != PlacementState.Active || e.ControlPressed || e.AltPressed || e.SuperPressed)
                return base.OnScroll(e);

            var points = HitObject.Path.ControlPoints;

            if (points.Count == 0)
                return base.OnScroll(e);

            double step = e.ShiftPressed ? 0.01 : 0.1;
            var stream = createStream();
            var streamPoints = stream.Path.Path.ControlPoints;
            var segmentStart = currentSegmentStart();

            // shift+scroll arrives as a horizontal scroll on some platforms.
            float delta = e.ScrollDelta.Y != 0 ? e.ScrollDelta.Y : e.ScrollDelta.X;
            int steps = Math.Sign(delta) * (int)Math.Max(1, Math.Round(Math.Abs(delta)));

            double adjust(double value) => Math.Round(Math.Round(value / step) * step + steps * step, 2);

            if (e.CurrentState.Keyboard.Keys.IsPressed(Key.D))
                anchorWiggles[segmentStart] = Math.Clamp(adjust(stream.GetWiggle(streamPoints[points.IndexOf(segmentStart)])), -1, 1);
            // a gradual segment keeps the density it starts with, and scrolling chooses the one it changes to at the cursor.
            else if (gradualTargets.ContainsKey(segmentStart))
                gradualTargets[segmentStart] = Math.Clamp(adjust(stream.GetDensity(streamPoints[^1])), EditorStream.MIN_DENSITY, EditorStream.MAX_DENSITY);
            else
                anchorDensities[segmentStart] = Math.Clamp(adjust(stream.GetDensity(streamPoints[points.IndexOf(segmentStart)])), EditorStream.MIN_DENSITY, EditorStream.MAX_DENSITY);

            OnSliderUpdated();
            return true;
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (PlacementActive != PlacementState.Active || HitObject.Path.ControlPoints.Count == 0 || e.ControlPressed || e.AltPressed || e.ShiftPressed || e.SuperPressed)
                return base.OnKeyDown(e);

            switch (e.Key)
            {
                case Key.A:
                    if (e.Repeat)
                        return true;

                    var segmentStart = currentSegmentStart();

                    if (!gradualTargets.Remove(segmentStart))
                        gradualTargets[segmentStart] = null;

                    OnSliderUpdated();
                    return true;

                // held while scrolling to change the wiggle instead of the density.
                case Key.D:
                    return true;
            }

            return base.OnKeyDown(e);
        }

        /// <summary>
        /// The anchor which starts the segment being drawn.
        /// </summary>
        private PathControlPoint currentSegmentStart()
        {
            var points = HitObject.Path.ControlPoints;
            int index = points.Count - 1;

            while (index > 0 && (index == points.Count - 1 || points[index].Type == null))
                index--;

            return points[index];
        }

        /// <summary>
        /// Shows the circles of the stream in the timeline, like the placement object of other tools.
        /// The circles are reused while placing, so that the timeline doesn't recreate their blueprints on every update.
        /// </summary>
        private void updateTimelinePreview(List<double> times)
        {
            var preview = editorBeatmap.PlacementPreviewObjects;

            while (preview.Count > times.Count)
                preview.RemoveAt(preview.Count - 1);

            for (int i = 0; i < times.Count; i++)
            {
                if (i < preview.Count)
                {
                    preview[i].StartTime = times[i];
                    continue;
                }

                var circle = new HitCircle { StartTime = times[i] };
                circle.ApplyDefaults(editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty);
                preview.Add(circle);
            }

            // the first circle is always previewed as a new combo, so the stream stands out in the timeline; the others continue it.
            for (int i = 0; i < preview.Count; i++)
            {
                var circle = (HitCircle)preview[i];

                if (i == 0)
                {
                    // the placement object already starts a combo when it is a new combo or the first object, otherwise the next combo is started here.
                    // this is done by hand instead of through UpdateComboInformation, which would mark the previous beatmap object as last in its combo.
                    bool startsCombo = HitObject.NewCombo || HitObject.IndexInCurrentCombo == 0;

                    circle.NewCombo = true;
                    circle.ComboIndex = HitObject.ComboIndex + (startsCombo ? 0 : 1);
                    circle.ComboIndexWithOffsets = HitObject.ComboIndexWithOffsets + (startsCombo ? 0 : 1);
                    circle.IndexInCurrentCombo = 0;
                }
                else
                {
                    circle.NewCombo = false;
                    circle.UpdateComboInformation((HitCircle)preview[i - 1]);
                }
            }
        }

        private void clearTimelinePreview()
        {
            if (editorBeatmap.PlacementPreviewObjects.Count > 0)
                editorBeatmap.PlacementPreviewObjects.Clear();
        }

        public override void EndPlacement(bool commit)
        {
            clearTimelinePreview();
            base.EndPlacement(commit);
        }

        protected override void PopOut()
        {
            base.PopOut();
            clearTimelinePreview();
        }

        protected override void CommitHitObject()
        {
            if (streamManager == null)
            {
                base.CommitHitObject();
                return;
            }

            streamManager.Add(createStream(), HitObject.Samples, HitObject.NewCombo);
        }

        private EditorStream createStream()
        {
            var stream = new EditorStream { BeatDivisor = editorBeatmap.BeatDivisor };

            stream.Path.StartTime = HitObject.StartTime;
            stream.Path.Position = HitObject.Position;
            var points = HitObject.Path.ControlPoints;

            // the density a gradual segment changes to, applied to the anchor which ends it.
            double? pendingTarget = null;

            for (int i = 0; i < points.Count; i++)
            {
                var point = points[i];
                var copy = new PathControlPoint(point.Position, point.Type);
                stream.Path.Path.ControlPoints.Add(copy);

                bool isAnchor = point.Type != null || i == 0 || i == points.Count - 1;

                // values are set as soon as their anchor is added, so that the following anchors without values of their own continue them.
                if (anchorDensities.TryGetValue(point, out double density))
                    stream.SetDensity(copy, density);
                else if (isAnchor && pendingTarget != null)
                    stream.SetDensity(copy, pendingTarget.Value);
                // the stream starts with the slider velocity of the toolbox unless a different density was chosen for its first anchor.
                else if (i == 0)
                    stream.SetDensity(copy, sliderVelocityToolbox?.SliderVelocity.Value ?? 1);

                if (!isAnchor)
                    continue;

                pendingTarget = null;

                if (anchorWiggles.TryGetValue(point, out double wiggle))
                    stream.SetWiggle(copy, wiggle);

                if (gradualTargets.TryGetValue(point, out double? target))
                {
                    stream.SetAccelerates(copy, true);
                    pendingTarget = target ?? stream.GetDensity(copy);
                }
            }

            return stream;
        }
    }
}
