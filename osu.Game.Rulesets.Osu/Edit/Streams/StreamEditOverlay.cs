// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Edit.Blueprints.Sliders.Components;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Screens.Edit;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Rulesets.Osu.Edit.Streams
{
    /// <summary>
    /// Displays the path, anchors and densities of the selected <see cref="EditorStream"/> and allows editing them.
    /// </summary>
    public partial class StreamEditOverlay : CompositeDrawable
    {
        /// <summary>
        /// The maximum distance from the path at which ctrl+clicking inserts an anchor.
        /// </summary>
        private const float insertion_distance = 32;

        [Resolved]
        private EditorStreamManager streamManager { get; set; } = null!;

        [Resolved]
        private EditorBeatmap editorBeatmap { get; set; } = null!;

        [Resolved]
        private IEditorChangeHandler? changeHandler { get; set; }

        private readonly IBindable<EditorStream?> selectedStream = new Bindable<EditorStream?>();

        private EditorStream? stream;
        private IBindable<int>? pathVersion;

        private Container content = null!;
        private StreamPathLine pathLine = null!;
        private Container<DensityLabel> densityLabels = null!;
        private Container<AngleLabel> angleLabels = null!;

        private InputManager inputManager = null!;

        private int lastLineVersion = -1;
        private Vector2 lastLinePosition;

        public StreamEditOverlay()
        {
            RelativeSizeAxes = Axes.Both;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChild = content = new Container { RelativeSizeAxes = Axes.Both };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            inputManager = GetContainingInputManager()!;

            selectedStream.BindTo(streamManager.SelectedStream);
            selectedStream.BindValueChanged(s => show(s.NewValue), true);
        }

        private void show(EditorStream? newStream)
        {
            pathVersion?.UnbindAll();
            pathVersion = null;
            content.Clear();
            lastLineVersion = -1;

            stream = newStream;

            if (stream == null)
                return;

            // the control point pieces depend on the radius of the slider.
            stream.Path.ApplyDefaults(editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty);

            var currentStream = stream;

            content.AddRange(new Drawable[]
            {
                pathLine = new StreamPathLine(),
                new PathControlPointVisualiser<Slider>(stream.Path, true)
                {
                    LengthSnapping = false,
                    RemoveControlPointsRequested = removeControlPoints,
                    // the stream's own circles are selected while editing it, so they aren't snapped to like other objects.
                    AdditionalSnapPositions = () => currentStream.Circles.Select(c => c.Position),
                },
                densityLabels = new Container<DensityLabel> { RelativeSizeAxes = Axes.Both },
                angleLabels = new Container<AngleLabel> { RelativeSizeAxes = Axes.Both },
            });

            pathVersion = stream.Path.Path.Version.GetBoundCopy();
            pathVersion.BindValueChanged(_ => streamManager.Invalidate(currentStream));
        }

        protected override void Update()
        {
            base.Update();

            if (stream == null)
                return;

            // moving the whole stream only changes its position, which doesn't bump the path version.
            if (lastLineVersion != stream.Path.Path.Version.Value || lastLinePosition != stream.Path.Position)
            {
                lastLineVersion = stream.Path.Path.Version.Value;
                lastLinePosition = stream.Path.Position;
                pathLine.UpdateFrom(stream.Path);
            }

            // the last anchor's density is only shown while the segment before it accelerates towards it.
            var anchors = stream.GetDensityAnchors().Where(a => stream.UsesDensity(a.Point)).ToList();

            // existing labels are kept, so that an open popover isn't closed when another label appears or disappears.
            foreach (var label in densityLabels.Where(l => anchors.All(a => a.Point != l.ControlPoint)).ToArray())
                densityLabels.Remove(label, true);

            foreach (var anchor in anchors.Where(a => densityLabels.All(l => l.ControlPoint != a.Point)))
                densityLabels.Add(new DensityLabel(stream, anchor.Point));

            var hoveredSection = sectionAt(ToLocalSpace(inputManager.CurrentState.Mouse.Position));

            foreach (var label in densityLabels)
            {
                label.Position = stream.Path.Position + label.ControlPoint.Position + new Vector2(0, (float)stream.Path.Radius * 0.6f + 8);
                label.Highlighted = label.ControlPoint == hoveredSection;
                label.UpdateText();
            }

            updateAngleLabels();
        }

        /// <summary>
        /// Shows the angle between the neighbouring segments above each anchor that isn't at an end of the path.
        /// </summary>
        private void updateAngleLabels()
        {
            var controlPoints = stream!.Path.Path.ControlPoints;
            int count = Math.Max(0, controlPoints.Count - 2);

            while (angleLabels.Count > count)
                angleLabels.Remove(angleLabels[^1], true);
            while (angleLabels.Count < count)
                angleLabels.Add(new AngleLabel());

            for (int i = 0; i < count; i++)
            {
                Vector2 position = controlPoints[i + 1].Position;
                Vector2 toPrevious = controlPoints[i].Position - position;
                Vector2 toNext = controlPoints[i + 2].Position - position;

                var label = angleLabels[i];
                label.Position = stream.Path.Position + position - new Vector2(0, (float)stream.Path.Radius * 0.6f + 8);

                if (toPrevious.LengthSquared == 0 || toNext.LengthSquared == 0)
                {
                    label.Hide();
                    continue;
                }

                float cos = Math.Clamp(Vector2.Dot(toPrevious, toNext) / (toPrevious.Length * toNext.Length), -1, 1);
                label.Text = $"{MathHelper.RadiansToDegrees(MathF.Acos(cos)):0}°";
                label.Show();
            }
        }

        protected override bool OnMouseDown(MouseDownEvent e)
        {
            if (stream == null || e.Button != MouseButton.Left || !e.ControlPressed || e.ShiftPressed || e.AltPressed)
                return false;

            Vector2 position = e.MousePosition - stream.Path.Position;

            if (nearestOnPath(stream.Path, position).Distance > insertion_distance)
                return false;

            var controlPoints = stream.Path.Path.ControlPoints;

            changeHandler?.BeginChange();
            controlPoints.Insert(ControlPointInsertionPreview.GetInsertionIndex(controlPoints, position), new PathControlPoint { Position = position });
            changeHandler?.EndChange();

            return true;
        }

        /// <summary>
        /// Finds the point of the path closest to <paramref name="position"/>, relative to the start of the path.
        /// </summary>
        /// <returns>The distance to that point, and how far along the path it lies.</returns>
        private static (float Distance, double Progress) nearestOnPath(Slider slider, Vector2 position)
        {
            var path = slider.Path.CalculatedPath;
            float minDistance = float.MaxValue;
            double progress = 0;
            double travelled = 0;

            for (int i = 1; i < path.Count; i++)
            {
                Vector2 a = path[i - 1];
                Vector2 b = path[i];
                Vector2 ab = b - a;

                float t = ab.LengthSquared > 0 ? Math.Clamp(Vector2.Dot(position - a, ab) / ab.LengthSquared, 0, 1) : 0;
                float distance = Vector2.Distance(position, a + ab * t);

                if (distance < minDistance)
                {
                    minDistance = distance;
                    progress = travelled + ab.Length * t;
                }

                travelled += ab.Length;
            }

            return (minDistance, progress);
        }

        /// <summary>
        /// The density anchor starting the section of the path below <paramref name="position"/>, if it is close to the path.
        /// </summary>
        private PathControlPoint? sectionAt(Vector2 position)
        {
            if (stream == null)
                return null;

            var (distance, progress) = nearestOnPath(stream.Path, position - stream.Path.Position);

            if (distance > insertion_distance)
                return null;

            var anchors = stream.GetDensityAnchors();
            int index = anchors.FindLastIndex(a => a.Distance <= progress + 0.01);

            // an anchor at the end of the path only ends the section before it.
            if (index > 0 && anchors[index].Distance >= stream.Path.Path.Distance - 0.01)
                index--;

            return index >= 0 ? anchors[index].Point : null;
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (e.ControlPressed || e.AltPressed || e.ShiftPressed || e.SuperPressed || (e.Key != Key.A && e.Key != Key.D))
                return false;

            var section = sectionAt(e.MousePosition);

            if (stream == null || section == null)
                return false;

            if (e.Key == Key.A && !e.Repeat)
            {
                bool accelerates = !stream.GetAccelerates(section);
                var last = stream.Path.Path.ControlPoints[^1];

                changeHandler?.BeginChange();
                stream.SetAccelerates(section, accelerates);

                // a section reaching the end of the path needs a density there to change to.
                if (accelerates && section != last && stream.GetNextDensityAnchor(section) == null)
                    stream.SetDensity(last, stream.GetDensity(section));

                applyLayout(stream);
                changeHandler?.EndChange();
            }

            // D is held while scrolling to change the wiggle instead.
            return true;
        }

        protected override bool OnScroll(ScrollEvent e)
        {
            if (!e.CurrentState.Keyboard.Keys.IsPressed(Key.D) || e.ControlPressed || e.AltPressed || e.SuperPressed)
                return false;

            var section = sectionAt(e.MousePosition);

            if (stream == null || section == null)
                return false;

            double step = e.ShiftPressed ? 0.01 : 0.1;

            changeHandler?.BeginChange();
            stream.SetWiggle(section, Math.Round(stream.GetWiggle(section) / step) * step + scrollSteps(e) * step);
            applyLayout(stream);
            changeHandler?.EndChange();

            return true;
        }

        private void applyLayout(EditorStream editedStream)
        {
            streamManager.Invalidate(editedStream);
            streamManager.ApplyPendingLayouts();
        }

        private static int scrollSteps(ScrollEvent e)
        {
            // shift+scroll arrives as a horizontal scroll on some platforms.
            float delta = e.ScrollDelta.Y != 0 ? e.ScrollDelta.Y : e.ScrollDelta.X;
            return Math.Sign(delta) * (int)Math.Max(1, Math.Round(Math.Abs(delta)));
        }

        private void removeControlPoints(List<PathControlPoint> toRemove)
        {
            if (stream == null || toRemove.Count == 0)
                return;

            var controlPoints = stream.Path.Path.ControlPoints;

            foreach (var c in toRemove)
            {
                // the first anchor must have a type, so take it from the previous first one.
                if (c == controlPoints[0] && controlPoints.Count > 1 && controlPoints[1].Type == null)
                    controlPoints[1].Type = controlPoints[0].Type;

                controlPoints.Remove(c);
            }

            if (controlPoints.Count <= 1 || stream.Path.Path.Distance <= 0)
            {
                streamManager.Delete(stream);
                return;
            }

            // the path starts at the stream's position, so the stream is moved along if the first anchor was removed.
            Vector2 first = controlPoints[0].Position;

            foreach (var c in controlPoints)
                c.Position -= first;

            stream.Path.Position += first;
        }

        /// <summary>
        /// Displays the angle of the path at an anchor above it.
        /// </summary>
        private partial class AngleLabel : CompositeDrawable
        {
            private readonly OsuSpriteText text;

            public LocalisableString Text
            {
                set => text.Text = value;
            }

            public AngleLabel()
            {
                Origin = Anchor.BottomCentre;
                AutoSizeAxes = Axes.Both;
                Masking = true;
                CornerRadius = 4;

                InternalChildren = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.Black,
                        Alpha = 0.6f,
                    },
                    text = new OsuSpriteText
                    {
                        Margin = new MarginPadding { Horizontal = 4, Vertical = 1 },
                        Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                    },
                };
            }
        }

        /// <summary>
        /// Displays the density of an anchor below it. Scrolling changes the density, clicking opens a popover to set it precisely.
        /// </summary>
        private partial class DensityLabel : OsuClickableContainer, IHasPopover
        {
            public readonly PathControlPoint ControlPoint;

            private readonly EditorStream stream;

            [Resolved]
            private EditorStreamManager streamManager { get; set; } = null!;

            [Resolved]
            private IEditorChangeHandler? changeHandler { get; set; }

            [Resolved]
            private OsuColour colours { get; set; } = null!;

            private OsuSpriteText text = null!;
            private SpriteIcon accelerationIcon = null!;
            private Box background = null!;

            public DensityLabel(EditorStream stream, PathControlPoint controlPoint)
            {
                this.stream = stream;
                ControlPoint = controlPoint;

                Origin = Anchor.TopCentre;
                AutoSizeAxes = Axes.Both;
                Masking = true;
                CornerRadius = 4;

                Action = this.ShowPopover;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Children = new Drawable[]
                {
                    background = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.Black,
                        Alpha = 0.6f,
                    },
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(3, 0),
                        Margin = new MarginPadding { Horizontal = 4, Vertical = 1 },
                        Children = new Drawable[]
                        {
                            text = new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.Bold),
                                Colour = colours.Yellow,
                            },
                            accelerationIcon = new SpriteIcon
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Icon = FontAwesome.Solid.AngleDoubleRight,
                                Size = new Vector2(9),
                                Colour = colours.Yellow,
                            },
                        },
                    },
                };

                UpdateText();
            }

            public void UpdateText()
            {
                double wiggle = stream.GetWiggle(ControlPoint);
                text.Text = $"{formatDensity(stream.GetDensity(ControlPoint))}x" + (wiggle != 0 ? $" · w{formatDensity(wiggle)}" : string.Empty);

                bool accelerates = stream.GetNextDensityAnchor(ControlPoint) != null && stream.GetAccelerates(ControlPoint);

                accelerationIcon.Alpha = accelerates ? 1 : 0;                // the hidden icon takes no space, so that the label stays centred below the anchor.
                accelerationIcon.BypassAutoSizeAxes = accelerates ? Axes.None : Axes.Both;
            }

            public override LocalisableString TooltipText
            {
                get
                {
                    var next = stream.GetNextDensityAnchor(ControlPoint);

                    if (next == null)
                        return "Density the previous section gradually changes to. Scroll to adjust (hold shift for finer steps), click to edit.";

                    const string hotkeys = " While hovering this section of the path: A toggles gradual density, hold D and scroll to wiggle.";

                    if (stream.GetAccelerates(ControlPoint))
                        return $"Density of this section, gradually changing to {formatDensity(stream.GetDensity(next))}x at the next anchor{describeCurve(stream.GetCurve(ControlPoint))}. Scroll to adjust (hold shift for finer steps), click to edit wiggle and curve." + hotkeys;

                    return "Density of this section, kept until the next anchor. Scroll to adjust (hold shift for finer steps), click to edit wiggle." + hotkeys;
                }
            }

            protected override bool OnMouseDown(MouseDownEvent e)
            {
                base.OnMouseDown(e);

                // keeps the hit objects below the label from being selected instead of opening the popover.
                return e.Button == MouseButton.Left;
            }

            private bool highlighted;

            /// <summary>
            /// Whether the cursor is above this label's section of the path, which the A and D keys then apply to.
            /// </summary>
            public bool Highlighted
            {
                set
                {
                    if (highlighted == value)
                        return;

                    highlighted = value;
                    updateBackground();
                }
            }

            private void updateBackground() => background.FadeTo(IsHovered || highlighted ? 0.9f : 0.6f, 100);

            protected override bool OnHover(HoverEvent e)
            {
                bool handled = base.OnHover(e);
                updateBackground();
                return handled;
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                base.OnHoverLost(e);
                updateBackground();
            }

            protected override bool OnScroll(ScrollEvent e)
            {
                double step = e.ShiftPressed ? 0.01 : 0.1;
                double density = stream.GetDensity(ControlPoint);

                // snap to the step so that scrolling from e.g. 1.05 doesn't stay off-grid.
                double newDensity = Math.Round(density / step) * step + scrollSteps(e) * step;

                changeHandler?.BeginChange();
                stream.SetDensity(ControlPoint, newDensity);
                streamManager.Invalidate(stream);
                streamManager.ApplyPendingLayouts();
                changeHandler?.EndChange();

                UpdateText();
                return true;
            }

            // the popover is hosted by the editor's popover container, outside of the composer's dependencies.
            public Popover GetPopover() => new DensityPopover(stream, ControlPoint, streamManager, changeHandler);
        }

        private static string formatDensity(double density) => density.ToString("0.0#", CultureInfo.InvariantCulture);

        private static string describeCurve(double curve) => curve > 0 ? ", mostly towards its end" : curve < 0 ? ", mostly right after this anchor" : string.Empty;

        private partial class DensityPopover : OsuPopover
        {
            private readonly EditorStream stream;
            private readonly PathControlPoint controlPoint;

            private readonly BindableDouble density = new BindableDouble(1)
            {
                MinValue = EditorStream.MIN_DENSITY,
                MaxValue = EditorStream.MAX_DENSITY,
                Precision = 0.01,
            };

            private readonly BindableBool accelerates = new BindableBool();

            private readonly BindableDouble curve = new BindableDouble
            {
                MinValue = -1,
                MaxValue = 1,
                Precision = 0.01,
            };

            private readonly BindableDouble wiggle = new BindableDouble
            {
                MinValue = -1,
                MaxValue = 1,
                Precision = 0.01,
            };

            private readonly EditorStreamManager streamManager;
            private readonly IEditorChangeHandler? changeHandler;

            private OsuSpriteText valueText = null!;
            private OsuSpriteText curveText = null!;
            private OsuSpriteText wiggleText = null!;
            private Drawable curveRow = null!;
            private OsuTextFlowContainer explanationText = null!;

            private PathControlPoint? nextAnchor;

            private bool changeStarted;

            public DensityPopover(EditorStream stream, PathControlPoint controlPoint, EditorStreamManager streamManager, IEditorChangeHandler? changeHandler)
            {
                this.stream = stream;
                this.controlPoint = controlPoint;
                this.streamManager = streamManager;
                this.changeHandler = changeHandler;
            }

            [BackgroundDependencyLoader]
            private void load(OsuColour colours)
            {
                density.Value = stream.GetDensity(controlPoint);
                accelerates.Value = stream.GetAccelerates(controlPoint);
                curve.Value = stream.GetCurve(controlPoint);
                wiggle.Value = stream.GetWiggle(controlPoint);

                nextAnchor = stream.GetNextDensityAnchor(controlPoint);

                Child = new FillFlowContainer
                {
                    Width = 240,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(4),
                    Children = new Drawable[]
                    {
                        new OsuSpriteText
                        {
                            Text = "Density",
                            Font = OsuFont.Default.With(size: 14, weight: FontWeight.SemiBold),
                        },
                        createSliderRow(density, valueText = createValueText()),
                        new OsuCheckbox
                        {
                            LabelText = "Gradually change to the next anchor's values",
                            Current = accelerates,
                            // the last anchor has no next anchor to change towards.
                            Alpha = nextAnchor == null ? 0 : 1,
                        },
                        curveRow = new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(4),
                            Children = new Drawable[]
                            {
                                createHeading("Curve"),
                                createSliderRow(curve, curveText = createValueText()),
                            },
                        },
                        explanationText = new OsuTextFlowContainer(t => t.Font = OsuFont.Default.With(size: 12))
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Colour = colours.Gray9,
                        },
                        createHeading("Wiggle"),
                        createSliderRow(wiggle, wiggleText = createValueText()),
                    },
                };
            }

            private static OsuSpriteText createHeading(string text) => new OsuSpriteText
            {
                Text = text,
                Font = OsuFont.Default.With(size: 14, weight: FontWeight.SemiBold),
            };

            private static OsuSpriteText createValueText() => new OsuSpriteText
            {
                Anchor = Anchor.CentreLeft,
                Origin = Anchor.CentreLeft,
                Font = OsuFont.Default.With(size: 14),
            };

            private static GridContainer createSliderRow(BindableDouble current, OsuSpriteText valueText) => new GridContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                ColumnDimensions = new[]
                {
                    new Dimension(),
                    new Dimension(GridSizeMode.Absolute, 44),
                    new Dimension(GridSizeMode.AutoSize),
                },
                RowDimensions = new[] { new Dimension(GridSizeMode.AutoSize) },
                Content = new[]
                {
                    new Drawable[]
                    {
                        new RoundedSliderBar<double>
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            RelativeSizeAxes = Axes.X,
                            Padding = new MarginPadding { Right = 8 },
                            Current = current,
                            KeyboardStep = 0.1f,
                        },
                        valueText,
                        new RevertToDefaultButton<double>
                        {
                            Anchor = Anchor.CentreRight,
                            Origin = Anchor.CentreRight,
                            Current = current,
                        },
                    },
                },
            };

            protected override void LoadComplete()
            {
                base.LoadComplete();

                density.BindValueChanged(d =>
                {
                    valueText.Text = $"{d.NewValue.ToString("0.00", CultureInfo.InvariantCulture)}x";

                    if (d.NewValue == stream.GetDensity(controlPoint))
                        return;

                    stream.SetDensity(controlPoint, d.NewValue);
                    streamManager.Invalidate(stream);
                    updateExplanation();
                }, true);

                accelerates.BindValueChanged(a =>
                {
                    stream.SetAccelerates(controlPoint, a.NewValue);
                    streamManager.Invalidate(stream);
                    curveRow.Alpha = a.NewValue && nextAnchor != null ? 1 : 0;
                    updateExplanation();
                }, true);

                curve.BindValueChanged(c =>
                {
                    curveText.Text = c.NewValue.ToString("0.00", CultureInfo.InvariantCulture);

                    if (c.NewValue == stream.GetCurve(controlPoint))
                        return;

                    stream.SetCurve(controlPoint, c.NewValue);
                    streamManager.Invalidate(stream);
                    updateExplanation();
                }, true);

                wiggle.BindValueChanged(w =>
                {
                    wiggleText.Text = w.NewValue.ToString("0.00", CultureInfo.InvariantCulture);

                    if (w.NewValue == stream.GetWiggle(controlPoint))
                        return;

                    stream.SetWiggle(controlPoint, w.NewValue);
                    streamManager.Invalidate(stream);
                }, true);
            }

            private void updateExplanation()
            {
                string current = formatDensity(stream.GetDensity(controlPoint));

                if (nextAnchor == null)
                    explanationText.Text = "The section before this anchor only uses this density and wiggle while it gradually changes towards them.";
                else if (accelerates.Value)
                    explanationText.Text = $"The circle spacing and wiggle change smoothly from {current}x here to {formatDensity(stream.GetDensity(nextAnchor))}x at the next anchor{describeCurve(curve.Value)}.";
                else
                    explanationText.Text = $"All circles until the next anchor are evenly spaced at {current}x.";
            }

            protected override void PopIn()
            {
                base.PopIn();

                if (!changeStarted)
                {
                    changeHandler?.BeginChange();
                    changeStarted = true;
                }
            }

            protected override void PopOut()
            {
                base.PopOut();

                if (changeStarted)
                {
                    changeHandler?.EndChange();
                    changeStarted = false;
                }
            }
        }
    }
}
