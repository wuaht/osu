// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Caching;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Utils;
using osu.Game.Audio;
using osu.Game.Configuration;
using osu.Game.Graphics.UserInterface;
using osu.Game.Input.Bindings;
using osu.Game.Rulesets.Edit;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Osu.Edit.Blueprints.Sliders.Components;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.Objects.Drawables;
using osu.Game.Screens.Edit;
using osu.Game.Screens.Edit.Compose;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Game.Rulesets.Osu.Edit.Blueprints.Sliders
{
    public partial class SliderSelectionBlueprint : OsuSelectionBlueprint<Slider>, IKeyBindingHandler<GlobalAction>
    {
        protected new DrawableSlider DrawableObject => (DrawableSlider)base.DrawableObject;

        protected SliderBodyPiece BodyPiece { get; private set; } = null!;

        private ControlPointInsertionPreview insertionPreview = null!;
        private Container splitPreview = null!;
        private readonly Bindable<bool> showInsertionPreview = new Bindable<bool>();
        private readonly Bindable<bool> partOnFirstClick = new Bindable<bool>();
        protected SliderCircleOverlay HeadOverlay { get; private set; } = null!;
        protected SliderCircleOverlay TailOverlay { get; private set; } = null!;

        protected PathControlPointVisualiser<Slider>? ControlPointVisualiser { get; private set; }

        /// <summary>
        /// The index of the first selected control point, or <c>null</c> if no control point is selected.
        /// </summary>
        internal int? SelectedControlPointIndex
        {
            get
            {
                var selected = ControlPointVisualiser?.Pieces.Where(p => p.IsSelected.Value).Select(p => HitObject.Path.ControlPoints.IndexOf(p.ControlPoint)).Where(i => i >= 0).ToList();
                return selected?.Count > 0 ? selected.Min() : null;
            }
        }

        [Resolved]
        private IDistanceSnapProvider? distanceSnapProvider { get; set; }

        [Resolved]
        private IPlacementHandler? placementHandler { get; set; }

        [Resolved]
        private EditorBeatmap? editorBeatmap { get; set; }

        [Resolved]
        private IEditorChangeHandler? changeHandler { get; set; }

        [Resolved]
        private BindableBeatDivisor? beatDivisor { get; set; }

        [Resolved]
        private HitObjectComposer? composer { get; set; }

        private PathControlPoint? placementControlPoint;

        public override Quad SelectionQuad
        {
            get
            {
                var result = BodyPiece.ScreenSpaceDrawQuad.AABBFloat;

                result = RectangleF.Union(result, HeadOverlay.VisibleQuad);
                result = RectangleF.Union(result, TailOverlay.VisibleQuad);

                if (ControlPointVisualiser != null)
                {
                    foreach (var piece in ControlPointVisualiser.Pieces)
                        result = RectangleF.Union(result, piece.ScreenSpaceDrawQuad.AABBFloat);
                }

                return result;
            }
        }

        private readonly BindableList<PathControlPoint> controlPoints = new BindableList<PathControlPoint>();
        private readonly IBindable<int> pathVersion = new Bindable<int>();
        private readonly BindableList<HitObject> selectedObjects = new BindableList<HitObject>();
        private readonly Bindable<bool> showHitMarkers = new Bindable<bool>();

        // Cached slider path which ignored the expected distance value.
        private readonly Cached<SliderPath> fullPathCache = new Cached<SliderPath>();

        private Vector2 lastRightClickPosition;

        public SliderSelectionBlueprint(Slider slider)
            : base(slider)
        {
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            InternalChildren = new Drawable[]
            {
                BodyPiece = new SliderBodyPiece(),
                insertionPreview = new ControlPointInsertionPreview(HitObject),
                splitPreview = new Container
                {
                    Origin = Anchor.Centre,
                    Width = 2,
                    Alpha = 0,
                    // a subtle transparent grey line across the path.
                    Child = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(0.6f, 0.6f, 0.6f, 0.6f),
                    },
                },
                mirrorAxisPreview = new Container
                {
                    Origin = Anchor.Centre,
                    Width = 2,
                    Height = 2000,
                    Alpha = 0,
                    Child = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(0.6f, 0.6f, 0.6f, 0.6f),
                    },
                },
                HeadOverlay = CreateCircleOverlay(HitObject, SliderPosition.Start),
                TailOverlay = CreateCircleOverlay(HitObject, SliderPosition.End),
            };

            // tail will always have a non-null end drag marker.
            Debug.Assert(TailOverlay.EndDragMarker != null);

            TailOverlay.EndDragMarker.StartDrag += startAdjustingLength;
            TailOverlay.EndDragMarker.Drag += adjustLength;
            TailOverlay.EndDragMarker.EndDrag += endAdjustLength;

            config.BindWith(OsuSetting.EditorShowHitMarkers, showHitMarkers);
            config.BindWith(OsuSetting.SlopEditorPointInsertPreview, showInsertionPreview);
            config.BindWith(OsuSetting.SlopEditorSliderPartOnFirstClick, partOnFirstClick);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            controlPoints.BindTo(HitObject.Path.ControlPoints);
            controlPoints.CollectionChanged += (_, _) => fullPathCache.Invalidate();

            pathVersion.BindTo(HitObject.Path.Version);
            pathVersion.BindValueChanged(_ => editorBeatmap?.Update(HitObject));

            BodyPiece.UpdateFrom(HitObject);

            if (editorBeatmap != null)
                selectedObjects.BindTo(editorBeatmap.SelectedHitObjects);
            selectedObjects.BindCollectionChanged((_, _) => updateVisualDefinition(), true);
            showHitMarkers.BindValueChanged(_ =>
            {
                if (!showHitMarkers.Value)
                    DrawableObject.RestoreHitAnimations();
            });
        }

        public override bool HandleQuickDeletion()
        {
            var hoveredControlPoint = ControlPointVisualiser?.Pieces.FirstOrDefault(p => p.IsHovered);

            if (hoveredControlPoint == null)
                return false;

            if (hoveredControlPoint.IsSelected.Value)
                ControlPointVisualiser?.DeleteSelected();
            else
                ControlPointVisualiser?.Delete([hoveredControlPoint.ControlPoint]);

            return true;
        }

        protected override void Update()
        {
            base.Update();

            if (IsSelected)
                BodyPiece.UpdateFrom(HitObject);

            if (showHitMarkers.Value)
                DrawableObject.SuppressHitAnimations();

            updatePartHighlight();
            updateInsertionPreview();
            updateSplitPreview();
            updateCurveDrag();
            updateMirror();
        }

        private void updateInsertionPreview()
        {
            var inputState = GetContainingInputManager()?.CurrentState;

            // matches the conditions under which ctrl+click inserts a control point (at the closer end with shift held).
            bool show = showInsertionPreview.Value && IsSelected && selectedObjects.Count < 2 && placementControlPoint == null
                        && inputState?.Keyboard.ControlPressed == true && !inputState.Keyboard.AltPressed;

            if (show)
                insertionPreview.UpdatePreview(ToLocalSpace(inputState!.Mouse.Position), inputState.Keyboard.ShiftPressed);
            else
                insertionPreview.Alpha = 0;
        }

        #region Part selection (for hitsounding)

        /// <summary>
        /// Whether this slider was the only selected object when the current click began.
        /// Parts can only be selected on an already selected slider, so that the click selecting the slider itself doesn't also select a part.
        /// </summary>
        private bool wasSoleSelectionOnMouseDown;

        private SelectedHitObjectPart? selectedPart => editorBeatmap?.SelectedHitObjectPart.Value is SelectedHitObjectPart part && part.HitObject == HitObject && part.IsValid ? part : null;

        private void updatePartHighlight()
        {
            var part = selectedPart;

            // nodes with an even index are located at the slider's head, nodes with an odd index at the end of its path.
            HeadOverlay.PartHighlighted = part?.NodeIndex % 2 == 0;
            TailOverlay.PartHighlighted = part?.NodeIndex % 2 == 1;
            BodyPiece.PartHighlighted = part != null && part.NodeIndex == null;
        }

        private bool isControlPointHovered => ControlPointVisualiser?.Pieces.Any(p => p.IsHovered) == true;

        private bool isExtendingAtEnd
        {
            get
            {
                var keyboard = GetContainingInputManager()?.CurrentState.Keyboard;

                return IsSelected && selectedObjects.Count < 2 && placementControlPoint == null
                       && keyboard?.ControlPressed == true && keyboard.ShiftPressed && !keyboard.AltPressed;
            }
        }

        protected override bool OnClick(ClickEvent e)
        {
            handlePartClick(e, false);

            // allow the blueprint container to handle the click as usual.
            return false;
        }

        private void handlePartClick(ClickEvent e, bool controlPointClicked)
        {
            if (e.Button != MouseButton.Left || e.ControlPressed || e.ShiftPressed || e.AltPressed)
                return;

            if (!IsSelected || selectedObjects.Count != 1 || editorBeatmap == null)
                return;

            // control points handle mouse down themselves (so OnMouseDown isn't invoked for clicks on them),
            // but they are only displayed while this slider is the sole selection, so the slider was already selected before such a click.
            if (!controlPointClicked && !wasSoleSelectionOnMouseDown)
            {
                if (!partOnFirstClick.Value)
                    return;

                // the click has just selected this slider. only its head and tail are selected directly, a click on the body keeps the whole slider selected.
                var firstPart = getNextPart(e.ScreenSpaceMousePosition, out bool firstClickOnBody);

                if (!firstClickOnBody)
                    editorBeatmap.SelectedHitObjectPart.Value = firstPart;

                return;
            }

            var part = getNextPart(e.ScreenSpaceMousePosition, out bool bodyClicked);

            // control points along the body are clicked for editing the path, which shouldn't toggle the body selection.
            if (controlPointClicked && bodyClicked)
                return;

            editorBeatmap.SelectedHitObjectPart.Value = part;
        }

        /// <summary>
        /// Determines the part to select when clicking at the given position.
        /// Repeated clicks on the same position cycle through all nodes located there, followed by the whole slider (no part).
        /// </summary>
        private SelectedHitObjectPart? getNextPart(Vector2 screenSpacePos, out bool bodyClicked)
        {
            var current = selectedPart;

            float headDistance = HeadOverlay.GetRelativeDistanceToCircle(screenSpacePos);
            float tailDistance = TailOverlay.GetRelativeDistanceToCircle(screenSpacePos);

            bodyClicked = Math.Min(headDistance, tailDistance) > 1;

            if (bodyClicked)
                return current != null && current.NodeIndex == null ? null : new SelectedHitObjectPart(HitObject, null);

            // nodes with an even index are located at the slider's head, nodes with an odd index at the end of its path.
            int firstNodeAtPosition = headDistance <= tailDistance ? 0 : 1;
            int[] nodesAtPosition = Enumerable.Range(0, HitObject.NodeSamples.Count).Where(i => i % 2 == firstNodeAtPosition).ToArray();

            if (nodesAtPosition.Length == 0)
                return null;

            int currentIndex = current?.NodeIndex == null ? -1 : Array.IndexOf(nodesAtPosition, current.NodeIndex.Value);

            if (currentIndex < 0)
                return new SelectedHitObjectPart(HitObject, nodesAtPosition[0]);

            if (currentIndex + 1 < nodesAtPosition.Length)
                return new SelectedHitObjectPart(HitObject, nodesAtPosition[currentIndex + 1]);

            return null;
        }

        #endregion

        protected override bool OnHover(HoverEvent e)
        {
            updateVisualDefinition();
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            updateVisualDefinition();
            base.OnHoverLost(e);
        }

        protected override void OnSelected()
        {
            updateVisualDefinition();
            base.OnSelected();
        }

        protected override void OnDeselected()
        {
            base.OnDeselected();

            if (placementControlPoint != null)
                endControlPointPlacement();

            if (mirrorOriginal != null)
                endMirror(false);

            updateVisualDefinition();
            BodyPiece.RecyclePath();
        }

        private void updateVisualDefinition()
        {
            // To reduce overhead of drawing these blueprints, only add extra detail when only this slider is selected.
            if (IsSelected && selectedObjects.Count < 2)
            {
                if (ControlPointVisualiser == null)
                {
                    AddInternal(ControlPointVisualiser = new PathControlPointVisualiser<Slider>(HitObject, true)
                    {
                        RemoveControlPointsRequested = removeControlPoints,
                        SplitControlPointsRequested = splitControlPoints,
                        ControlPointClicked = e => handlePartClick(e, true),
                    });
                }
            }
            else
            {
                ControlPointVisualiser?.Expire();
                ControlPointVisualiser = null;
            }
        }

        protected override bool OnMouseDown(MouseDownEvent e)
        {
            if (mirrorOriginal != null)
            {
                endMirror(e.Button == MouseButton.Left);
                return true;
            }

            // this runs before the blueprint container handles the selection, so reflects the state before this click.
            wasSoleSelectionOnMouseDown = e.Button == MouseButton.Left && IsSelected && selectedObjects.Count == 1
                                          && !e.ControlPressed && !e.ShiftPressed && !e.AltPressed && !isControlPointHovered;

            // while extending the path at its closer end, input is received anywhere (see ReceivePositionalInputAt), but only a left click should be handled away from the slider.
            if (e.Button != MouseButton.Left && !isControlPointHovered && !BodyPiece.ReceivePositionalInputAt(e.ScreenSpaceMouseDownPosition))
                return false;

            switch (e.Button)
            {
                case MouseButton.Middle:
                    // unselected sliders keep the quick deletion of a middle click.
                    return IsSelected && !isControlPointHovered && startCurveDrag(e.MousePosition, e.ControlPressed);

                case MouseButton.Right:
                    if (e.ControlPressed && !isControlPointHovered && splitAtPosition(e.MousePosition, !e.ShiftPressed))
                        return true;

                    lastRightClickPosition = e.MouseDownPosition;
                    return false; // Allow right click to be handled by context menu

                case MouseButton.Left:

                    // If there's more than two objects selected, ctrl+click should deselect
                    if (e.ControlPressed && IsSelected && selectedObjects.Count < 2)
                    {
                        changeHandler?.BeginChange();
                        placementControlPoint = addControlPoint(e.MousePosition, e.ShiftPressed);
                        ControlPointVisualiser?.SetSelectionTo(placementControlPoint);
                        return true; // Stop input from being handled and modifying the selection
                    }

                    break;
            }

            return false;
        }

        #region Length Adjustment (independent of path nodes)

        private Vector2 lengthAdjustMouseOffset;
        private double oldDuration;
        private double oldVelocityMultiplier;
        private double desiredDistance;
        private bool isAdjustingLength;
        private bool adjustVelocityMomentary;
        private bool ignoreBeatSnapMomentary;

        private void startAdjustingLength(DragStartEvent e)
        {
            isAdjustingLength = true;
            adjustVelocityMomentary = e.ShiftPressed;
            ignoreBeatSnapMomentary = e.AltPressed;
            lengthAdjustMouseOffset = ToLocalSpace(e.ScreenSpaceMouseDownPosition) - HitObject.Position - HitObject.Path.PositionAt(1);
            oldDuration = HitObject.Path.Distance / HitObject.SliderVelocityMultiplier;
            oldVelocityMultiplier = HitObject.SliderVelocityMultiplier;
            changeHandler?.BeginChange();
        }

        private void endAdjustLength()
        {
            trimExcessControlPoints(HitObject.Path);
            changeHandler?.EndChange();
            isAdjustingLength = false;
        }

        private void adjustLength(MouseEvent e) => adjustLength(findClosestPathDistance(e), e.ShiftPressed, e.AltPressed);

        /// <param name="proposedDistance">The proposed length of the slider.</param>
        /// <param name="adjustVelocity">Whether to adjust the velocity of the slider, rather than its duration.</param>
        /// <param name="ignoreBeatSnap">Whether the duration of the slider should not be snapped to the beat divisor.</param>
        private void adjustLength(double proposedDistance, bool adjustVelocity, bool ignoreBeatSnap)
        {
            desiredDistance = proposedDistance;
            double proposedVelocity = oldVelocityMultiplier;

            if (adjustVelocity)
            {
                proposedVelocity = proposedDistance / oldDuration;
                proposedDistance = Math.Clamp(proposedDistance, 0.1 * oldDuration, 10 * oldDuration);
            }
            else
            {
                double minDistance = distanceSnapProvider?.GetBeatSnapDistance() * oldVelocityMultiplier ?? 1;
                // do not allow the slider to extend beyond the path's calculated distance.
                // this can happen in two specific circumstances:
                // - floating point issues (`minDistance` is just ever so slightly larger than the calculated distance)
                // - the slider was placed with a higher beat snap active than the current one,
                //   therefore snapping it to the current beat snap distance would mean extrapolating it beyond its actual shape as defined by its control points
                minDistance = Math.Min(minDistance, HitObject.Path.CalculatedDistance);

                // Add a small amount to the proposed distance to make it easier to snap to the full length of the slider.
                if (!ignoreBeatSnap)
                    proposedDistance = distanceSnapProvider?.FindSnappedSliderDistance((float)proposedDistance + 1, HitObject.StartTime, HitObject) ?? proposedDistance;

                // the slider may be extended beyond the path's calculated distance, which extends its last segment in a straight line.
                proposedDistance = Math.Max(proposedDistance, ignoreBeatSnap ? 1 : minDistance);
            }

            if (Precision.AlmostEquals(proposedDistance, HitObject.Path.Distance) && Precision.AlmostEquals(proposedVelocity, HitObject.SliderVelocityMultiplier))
                return;

            HitObject.SliderVelocityMultiplier = proposedVelocity;
            HitObject.Path.ExpectedDistance.Value = proposedDistance;
            editorBeatmap?.Update(HitObject);
        }

        /// <summary>
        /// Trims control points from the end of the slider path which are not required to reach the expected end of the slider.
        /// </summary>
        /// <param name="sliderPath">The slider path to trim control points of.</param>
        private void trimExcessControlPoints(SliderPath sliderPath)
        {
            if (!sliderPath.ExpectedDistance.Value.HasValue)
                return;

            double[] segmentEnds = sliderPath.GetSegmentEnds().ToArray();
            int segmentIndex = 0;

            for (int i = 1; i < sliderPath.ControlPoints.Count - 1; i++)
            {
                if (!sliderPath.ControlPoints[i].Type.HasValue) continue;

                if (Precision.AlmostBigger(segmentEnds[segmentIndex], 1, 1E-3))
                {
                    sliderPath.ControlPoints.RemoveRange(i + 1, sliderPath.ControlPoints.Count - i - 1);
                    sliderPath.ControlPoints[^1].Type = null;
                    break;
                }

                segmentIndex++;
            }
        }

        /// <summary>
        /// Finds the expected distance value for which the slider end is closest to the mouse position.
        /// </summary>
        private double findClosestPathDistance(MouseEvent e)
        {
            const double step1 = 10;
            const double step2 = 0.1;
            const double longer_distance_bias = 0.01;

            var desiredPosition = ToLocalSpace(e.ScreenSpaceMousePosition) - HitObject.Position - lengthAdjustMouseOffset;

            if (!fullPathCache.IsValid)
                fullPathCache.Value = new SliderPath(HitObject.Path.ControlPoints.ToArray());

            // Do a linear search to find the closest point on the path to the mouse position.
            double bestValue = 0;
            double minDistance = double.MaxValue;

            for (double d = 0; d <= fullPathCache.Value.CalculatedDistance; d += step1)
            {
                double t = d / fullPathCache.Value.CalculatedDistance;
                double dist = Vector2.Distance(fullPathCache.Value.PositionAt(t), desiredPosition) - d * longer_distance_bias;

                if (dist >= minDistance) continue;

                minDistance = dist;
                bestValue = d;
            }

            // Do another linear search to fine-tune the result.
            double maxValue = Math.Min(bestValue + step1, fullPathCache.Value.CalculatedDistance);

            for (double d = bestValue - step1; d <= maxValue; d += step2)
            {
                double t = d / fullPathCache.Value.CalculatedDistance;
                double dist = Vector2.Distance(fullPathCache.Value.PositionAt(t), desiredPosition) - d * longer_distance_bias;

                if (dist >= minDistance) continue;

                minDistance = dist;
                bestValue = d;
            }

            // beyond the end of the path, the slider is extended in a straight line along the direction of its end.
            if (Precision.AlmostEquals(bestValue, fullPathCache.Value.CalculatedDistance, step1))
            {
                var calculatedPath = fullPathCache.Value.CalculatedPath;

                if (calculatedPath.Count >= 2 && calculatedPath[^1] != calculatedPath[^2])
                {
                    Vector2 end = calculatedPath[^1];
                    Vector2 direction = (end - calculatedPath[^2]).Normalized();
                    float extension = Vector2.Dot(desiredPosition - end, direction);

                    if (extension > 0)
                        return fullPathCache.Value.CalculatedDistance + extension;
                }
            }

            return bestValue;
        }

        #endregion

        protected override bool OnDragStart(DragStartEvent e)
        {
            if (placementControlPoint == null)
                return base.OnDragStart(e);

            ControlPointVisualiser?.DragStarted(placementControlPoint);
            return true;
        }

        protected override void OnDrag(DragEvent e)
        {
            base.OnDrag(e);

            if (placementControlPoint != null)
                ControlPointVisualiser?.DragInProgress(e);
        }

        protected override void OnMouseUp(MouseUpEvent e)
        {
            if (e.Button == MouseButton.Middle)
            {
                bool wasClick = curveDrag?.Moved == false;

                endCurveDrag();

                // a middle click without dragging still quick-deletes the selection, as it would without curve dragging.
                if (wasClick && editorBeatmap != null)
                {
                    changeHandler?.BeginChange();
                    editorBeatmap.RemoveRange(editorBeatmap.SelectedHitObjects.ToArray());
                    changeHandler?.EndChange();
                }

                return;
            }

            if (placementControlPoint != null)
                endControlPointPlacement();
        }

        #region Curve dragging

        /// <summary>
        /// The state of a middle-click drag on a bezier segment, which bends the segment so that the clicked point follows the cursor.
        /// With control held, any segment is instead replaced by a circular arc (stored as bezier) through the clicked point.
        /// </summary>
        private CurveDrag? curveDrag;

        private record CurveDrag(Vector2 StartPosition, PathControlPoint[] ControlPoints, Vector2[] OriginalPositions, double[] Influences, double TotalSquaredInfluence)
        {
            /// <summary>
            /// Whether the cursor has moved far enough for this to be a drag rather than a click.
            /// </summary>
            public bool Moved { get; set; }

            /// <summary>
            /// For a perfect curve drag, the clicked point on the path, relative to the start of the path.
            /// </summary>
            public Vector2? PerfectCurvePosition { get; init; }

            /// <summary>
            /// For a perfect curve drag, the type of the segment before dragging, restored while the segment is straight.
            /// </summary>
            public PathType? OriginalType { get; init; }
        }

        private const float curve_drag_threshold = 4;

        /// <summary>
        /// Arcs longer than this become a straight segment instead, as in stable.
        /// </summary>
        private const double max_perfect_curve_drag_arc_length = 5000;

        /// <param name="position">The position of the cursor, in playfield space.</param>
        /// <param name="perfectCurve">Whether the segment should become a circular arc rather than be bent.</param>
        /// <returns>Whether a drag was started.</returns>
        private bool startCurveDrag(Vector2 position, bool perfectCurve)
        {
            if (editorBeatmap == null || curveDrag != null)
                return false;

            double pathDistance = HitObject.Path.Distance;

            if (pathDistance <= 0)
                return false;

            double distance = findClosestDistance(position - HitObject.Position, pathDistance);

            // find the segment containing the clicked point.
            double segmentStart = 0;

            for (int start = 0; start < controlPoints.Count - 1;)
            {
                int end = start + 1;

                while (end < controlPoints.Count - 1 && controlPoints[end].Type == null)
                    end++;

                var segment = controlPoints.Skip(start).Take(end - start + 1).ToArray();
                double segmentLength = new SliderPath(segment.Select((c, i) => new PathControlPoint(c.Position, i == 0 ? c.Type : null)).ToArray()).CalculatedDistance;

                if (distance <= segmentStart + segmentLength || end == controlPoints.Count - 1)
                {
                    if (perfectCurve)
                    {
                        changeHandler?.BeginChange();
                        curveDrag = new CurveDrag(position, segment, segment.Select(c => c.Position).ToArray(), Array.Empty<double>(), 0)
                        {
                            PerfectCurvePosition = HitObject.Path.PositionAt(distance / pathDistance),
                            OriginalType = segment[0].Type,
                        };
                        return true;
                    }

                    // only bezier segments with at least one point in between their ends can be bent.
                    if (segment[0].Type != PathType.BEZIER || segment.Length < 3 || segmentLength <= 0)
                        return false;

                    double t = Math.Clamp((distance - segmentStart) / segmentLength, 0, 1);
                    int degree = segment.Length - 1;

                    double[] influences = new double[segment.Length];
                    double totalSquaredInfluence = 0;

                    for (int i = 0; i < segment.Length; i++)
                    {
                        influences[i] = bernstein(degree, i, t);

                        // the ends of the segment are never moved.
                        if (i > 0 && i < degree)
                            totalSquaredInfluence += influences[i] * influences[i];
                    }

                    totalSquaredInfluence = Math.Max(totalSquaredInfluence, 1.0 / (degree * degree));

                    changeHandler?.BeginChange();
                    curveDrag = new CurveDrag(position, segment, segment.Select(c => c.Position).ToArray(), influences, totalSquaredInfluence);
                    return true;
                }

                segmentStart += segmentLength;
                start = end;
            }

            return false;
        }

        private void updateCurveDrag()
        {
            if (curveDrag == null)
                return;

            var mouse = GetContainingInputManager()?.CurrentState.Mouse;

            if (mouse?.IsPressed(MouseButton.Middle) != true)
            {
                endCurveDrag();
                return;
            }

            Vector2 delta = ToLocalSpace(mouse.Position) - curveDrag.StartPosition;

            if (!curveDrag.Moved && delta.Length < curve_drag_threshold)
                return;

            curveDrag.Moved = true;

            if (!(curveDrag.PerfectCurvePosition is Vector2 curvePosition ? updatePerfectCurveDrag(curveDrag, curvePosition + delta) : updateBezierCurveDrag(curveDrag, delta)))
                return;

            var keyboard = GetContainingInputManager()!.CurrentState.Keyboard;

            // as with dragging control points, holding alt doesn't snap the length and the slider follows its whole path.
            if (keyboard.AltPressed)
                HitObject.Path.ExpectedDistance.Value = null;
            else
                HitObject.SnapTo(distanceSnapProvider);
        }

        /// <returns>Whether the path changed.</returns>
        private static bool updateBezierCurveDrag(CurveDrag curveDrag, Vector2 delta)
        {
            bool changed = false;

            // moving each point proportionally to its influence moves the clicked point of the curve exactly with the cursor.
            for (int i = 1; i < curveDrag.ControlPoints.Length - 1; i++)
            {
                double weight = curveDrag.Influences[i] / curveDrag.TotalSquaredInfluence;
                Vector2 original = curveDrag.OriginalPositions[i];
                var newPosition = new Vector2((float)Math.Round(original.X + delta.X * weight), (float)Math.Round(original.Y + delta.Y * weight));

                if (curveDrag.ControlPoints[i].Position == newPosition)
                    continue;

                curveDrag.ControlPoints[i].Position = newPosition;
                changed = true;
            }

            return changed;
        }

        /// <param name="curveDrag">The drag.</param>
        /// <param name="through">The position the arc should pass through, relative to the start of the path.</param>
        /// <returns>Whether the path changed.</returns>
        private bool updatePerfectCurveDrag(CurveDrag curveDrag, Vector2 through)
        {
            PathControlPoint start = curveDrag.ControlPoints[0];
            PathControlPoint end = curveDrag.ControlPoints[^1];

            Vector2 a = start.Position;
            Vector2 c = end.Position;

            Vector2[] anchors = Array.Empty<Vector2>();

            // like stable, an arc through coinciding points is not attempted and the segment becomes straight instead.
            if (!Precision.AlmostEquals((through - a).LengthSquared, 0) && !Precision.AlmostEquals((c - through).LengthSquared, 0) && !Precision.AlmostEquals((c - a).LengthSquared, 0))
            {
                var arc = new CircularArcProperties(new[] { a, through, c });

                if (arc.IsValid && arc.ThetaRange * arc.Radius < max_perfect_curve_drag_arc_length)
                {
                    Vector2[] bezier = BezierConverter.ConvertCircleToBezierAnchors(new[] { a, through, c });
                    anchors = bezier[1..^1].Select(v => new Vector2(MathF.Round(v.X), MathF.Round(v.Y))).ToArray();
                }
            }

            PathType? type = anchors.Length > 0 ? PathType.BEZIER : curveDrag.OriginalType;

            int startIndex = controlPoints.IndexOf(start);
            int endIndex = controlPoints.IndexOf(end);

            if (start.Type == type && controlPoints.Skip(startIndex + 1).Take(endIndex - startIndex - 1).Select(p => p.Position).SequenceEqual(anchors))
                return false;

            controlPoints.RemoveRange(startIndex + 1, endIndex - startIndex - 1);

            for (int i = 0; i < anchors.Length; i++)
                controlPoints.Insert(startIndex + 1 + i, new PathControlPoint(anchors[i]));

            start.Type = type;
            return true;
        }

        private void endCurveDrag()
        {
            if (curveDrag == null)
                return;

            curveDrag = null;
            changeHandler?.EndChange();
        }

        private static double bernstein(int degree, int index, double t)
        {
            double binomial = 1;

            for (int i = 1; i <= index; i++)
                binomial = binomial * (degree - index + i) / i;

            return binomial * Math.Pow(t, index) * Math.Pow(1 - t, degree - index);
        }

        #endregion

        private void endControlPointPlacement()
        {
            if (IsDragged)
                ControlPointVisualiser?.DragEnded();

            placementControlPoint = null;
            changeHandler?.EndChange();
        }

        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e)
        {
            // handled before the blueprint container deselects on back, so that cancelling a mirror keeps the slider selected.
            if (e.Action != GlobalAction.Back || e.Repeat || !IsSelected || mirrorOriginal == null)
                return false;

            endMirror(false);
            return true;
        }

        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e)
        {
        }

        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (!IsSelected)
                return false;

            if (e.Key == Key.F && e.ControlPressed && e.ShiftPressed)
            {
                showStreamConversion();
                return true;
            }

            if (isAdjustingLength && (e.ShiftPressed != adjustVelocityMomentary || e.AltPressed != ignoreBeatSnapMomentary))
            {
                adjustVelocityMomentary = e.ShiftPressed;
                ignoreBeatSnapMomentary = e.AltPressed;
                adjustLength(desiredDistance, adjustVelocityMomentary, ignoreBeatSnapMomentary);
                return true;
            }

            return false;
        }

        protected override void OnKeyUp(KeyUpEvent e)
        {
            if (!IsSelected || !isAdjustingLength || (e.ShiftPressed == adjustVelocityMomentary && e.AltPressed == ignoreBeatSnapMomentary)) return;

            adjustVelocityMomentary = e.ShiftPressed;
            ignoreBeatSnapMomentary = e.AltPressed;
            adjustLength(desiredDistance, adjustVelocityMomentary, ignoreBeatSnapMomentary);
        }

        /// <param name="position">The position of the new control point.</param>
        /// <param name="atEnd">Whether to insert at the start or end of the path (whichever is closer) rather than into the closest segment.</param>
        private PathControlPoint addControlPoint(Vector2 position, bool atEnd = false)
        {
            position -= HitObject.Position;

            int insertionIndex = ControlPointInsertionPreview.GetInsertionIndex(controlPoints, position, atEnd);

            var pathControlPoint = new PathControlPoint { Position = position };

            // Move the control points from the insertion index onwards to make room for the insertion
            ControlPointInsertionPreview.Insert(controlPoints, insertionIndex, pathControlPoint);

            // a new head becomes the slider's position, with the path re-positioned to start at (0, 0).
            if (insertionIndex == 0)
            {
                HitObject.Position += position;

                foreach (var c in controlPoints)
                    c.Position -= position;
            }

            ControlPointVisualiser?.EnsureValidPathTypes();

            HitObject.SnapTo(distanceSnapProvider);

            return pathControlPoint;
        }

        private void removeControlPoints(List<PathControlPoint> toRemove)
        {
            // Ensure that there are any points to be deleted
            if (toRemove.Count == 0)
                return;

            foreach (var c in toRemove)
            {
                // The first control point in the slider must have a type, so take it from the previous "first" one
                // Todo: Should be handled within SliderPath itself
                if (c == controlPoints[0] && controlPoints.Count > 1 && controlPoints[1].Type == null)
                    controlPoints[1].Type = controlPoints[0].Type;

                controlPoints.Remove(c);
            }

            ControlPointVisualiser?.EnsureValidPathTypes();

            // Snap the slider to the current beat divisor before checking length validity.
            HitObject.SnapTo(distanceSnapProvider);

            // If there are 0 or 1 remaining control points, or the slider has an invalid length, it is in a degenerate form and should be deleted
            if (controlPoints.Count <= 1 || !HitObject.Path.HasValidLengthForPlacement)
            {
                placementHandler?.Delete(HitObject);
                return;
            }

            // The path will have a non-zero offset if the head is removed, but sliders don't support this behaviour since the head is positioned at the slider's position
            // So the slider needs to be offset by this amount instead, and all control points offset backwards such that the path is re-positioned at (0, 0)
            Vector2 first = controlPoints[0].Position;
            foreach (var c in controlPoints)
                c.Position -= first;
            HitObject.Position += first;
        }

        private void splitControlPoints(List<PathControlPoint> controlPointsToSplitAt)
        {
            if (editorBeatmap == null)
                return;

            // Arbitrary gap in milliseconds to put between split slider pieces
            const double split_gap = 100;

            // Ensure that there are any points to be split
            if (controlPointsToSplitAt.Count == 0)
                return;

            editorBeatmap.SelectedHitObjects.Clear();

            foreach (var splitPoint in controlPointsToSplitAt)
            {
                if (splitPoint == controlPoints[0] || splitPoint == controlPoints[^1] || splitPoint.Type == null)
                    continue;

                // Split off the section of slider before this control point so the remaining control points to split are in the latter part of the slider.
                int index = controlPoints.IndexOf(splitPoint);

                if (index <= 0)
                    continue;

                // Extract the split portion and remove from the original slider.
                var splitControlPoints = controlPoints.Take(index + 1).ToList();
                controlPoints.RemoveRange(0, index);

                var newSlider = new Slider
                {
                    StartTime = HitObject.StartTime,
                    Position = HitObject.Position + splitControlPoints[0].Position,
                    NewCombo = HitObject.NewCombo,
                    Samples = HitObject.Samples.Select(s => s.With()).ToList(),
                    RepeatCount = HitObject.RepeatCount,
                    NodeSamples = HitObject.NodeSamples.Select(n => (IList<HitSampleInfo>)n.Select(s => s.With()).ToList()).ToList(),
                    Path = new SliderPath(splitControlPoints.Select(o => new PathControlPoint(o.Position - splitControlPoints[0].Position, o == splitControlPoints[^1] ? null : o.Type)).ToArray())
                };

                // Increase the start time of the slider before adding the new slider so the new slider is immediately inserted at the correct index and internal state remains valid.
                HitObject.StartTime += split_gap;

                editorBeatmap.Add(newSlider);

                HitObject.NewCombo = false;
                HitObject.Path.ExpectedDistance.Value -= newSlider.Path.CalculatedDistance;
                HitObject.StartTime += newSlider.SpanDuration;

                // In case the remainder of the slider has no length left over, give it length anyways so we don't get a 0 length slider.
                if (HitObject.Path.ExpectedDistance.Value <= Precision.DOUBLE_EPSILON)
                {
                    HitObject.Path.ExpectedDistance.Value = null;
                }
            }

            // Once all required pieces have been split off, the original slider has the final split.
            // As a final step, we must reset its control points to have an origin of (0,0).
            Vector2 first = controlPoints[0].Position;
            foreach (var c in controlPoints)
                c.Position -= first;
            HitObject.Position += first;
        }

        /// <summary>
        /// Splits the slider into two back-to-back sliders at the point on its path closest to <paramref name="position"/>.
        /// </summary>
        /// <param name="position">The position to split at, in playfield space.</param>
        /// <param name="snap">Whether to snap the time of the split to the beat.</param>
        /// <returns>Whether the slider was split.</returns>
        private bool splitAtPosition(Vector2 position, bool snap)
        {
            if (editorBeatmap == null || !tryFindSplit(position, snap, out double splitTime, out double distance))
                return false;

            double pathDistance = HitObject.Path.Distance;

            var (headPoints, tailPoints) = SliderPathSplitter.Split(HitObject.Path, distance);

            changeHandler?.BeginChange();

            editorBeatmap.SelectedHitObjects.Clear();

            var head = new Slider
            {
                StartTime = HitObject.StartTime,
                Position = HitObject.Position,
                NewCombo = HitObject.NewCombo,
                Samples = HitObject.Samples.Select(s => s.With()).ToList(),
                SliderVelocityMultiplier = HitObject.SliderVelocityMultiplier,
                TickDistanceMultiplier = HitObject.TickDistanceMultiplier,
                GenerateTicks = HitObject.GenerateTicks,
                NodeSamples = new List<IList<HitSampleInfo>>
                {
                    copySamples(HitObject.NodeSamples.Count > 0 ? HitObject.NodeSamples[0] : HitObject.Samples),
                    copySamples(HitObject.Samples),
                },
                Path = new SliderPath(headPoints, distance)
            };

            Vector2 tailStart = tailPoints[0].Position;

            // the original slider becomes the tail, so update its start time before adding the head to keep the beatmap ordered.
            HitObject.StartTime = splitTime;
            HitObject.Position += tailStart;
            HitObject.NewCombo = false;
            HitObject.NodeSamples = new List<IList<HitSampleInfo>>
            {
                copySamples(HitObject.Samples),
                HitObject.NodeSamples.Count > 0 ? HitObject.NodeSamples[^1] : copySamples(HitObject.Samples),
            };

            controlPoints.Clear();
            controlPoints.AddRange(tailPoints.Select(p => new PathControlPoint(p.Position - tailStart, p.Type)));
            HitObject.Path.ExpectedDistance.Value = pathDistance - distance;

            editorBeatmap.Add(head);

            changeHandler?.EndChange();

            return true;

            static IList<HitSampleInfo> copySamples(IList<HitSampleInfo> samples) => samples.Select(s => s.With()).ToList();
        }

        /// <summary>
        /// Finds where the slider would be split by <see cref="splitAtPosition"/>.
        /// </summary>
        /// <param name="position">The position to split at, in playfield space.</param>
        /// <param name="snap">Whether to snap the time of the split to the beat.</param>
        /// <param name="splitTime">The time of the split.</param>
        /// <param name="distance">The distance along the path of the split.</param>
        /// <returns>Whether the slider can be split there.</returns>
        private bool tryFindSplit(Vector2 position, bool snap, out double splitTime, out double distance)
        {
            const double min_split_distance_ms = 2;

            splitTime = distance = 0;

            double pathDistance = HitObject.Path.Distance;

            if (editorBeatmap == null || HitObject.RepeatCount > 0 || pathDistance <= 0)
                return false;

            distance = findClosestDistance(position - HitObject.Position, pathDistance);
            splitTime = HitObject.StartTime + distance / pathDistance * HitObject.SpanDuration;

            if (snap)
                splitTime = editorBeatmap.SnapTime(splitTime, HitObject.StartTime);

            if (splitTime - HitObject.StartTime < min_split_distance_ms || HitObject.EndTime - splitTime < min_split_distance_ms)
                return false;

            distance = (splitTime - HitObject.StartTime) / HitObject.SpanDuration * pathDistance;
            return true;
        }

        private void updateSplitPreview()
        {
            var inputState = GetContainingInputManager()?.CurrentState;

            // matches the conditions under which ctrl+right click splits the slider (snapped unless shift is held).
            if (inputState?.Keyboard.ControlPressed != true || inputState.Keyboard.AltPressed || placementControlPoint != null || isControlPointHovered
                || !BodyPiece.ReceivePositionalInputAt(inputState.Mouse.Position)
                || !tryFindSplit(ToLocalSpace(inputState.Mouse.Position), !inputState.Keyboard.ShiftPressed, out _, out double distance))
            {
                splitPreview.Alpha = 0;
                return;
            }

            double progress = distance / HitObject.Path.Distance;

            Vector2 position = HitObject.StackedPosition + HitObject.Path.PositionAt(progress);

            // the direction of the path at the split, from a short section around it.
            const double direction_progress_range = 0.01;
            Vector2 direction = HitObject.Path.PositionAt(Math.Min(1, progress + direction_progress_range)) - HitObject.Path.PositionAt(Math.Max(0, progress - direction_progress_range));

            splitPreview.Position = position;
            splitPreview.Rotation = direction.LengthSquared > 0 ? MathHelper.RadiansToDegrees(MathF.Atan2(direction.Y, direction.X)) : 0;
            splitPreview.Height = (float)HitObject.Radius * 2.4f;
            splitPreview.Alpha = 1;
        }

        /// <summary>
        /// Finds the distance along the path at which it is closest to <paramref name="position"/>.
        /// </summary>
        /// <param name="position">The position, relative to the start of the path.</param>
        /// <param name="pathDistance">The length of the path.</param>
        private double findClosestDistance(Vector2 position, double pathDistance)
        {
            double closest = 0;
            float closestDistanceSq = float.MaxValue;

            void search(double from, double to, double step)
            {
                for (double d = Math.Max(0, from); d <= Math.Min(pathDistance, to); d += step)
                {
                    float distanceSq = Vector2.DistanceSquared(HitObject.Path.PositionAt(d / pathDistance), position);

                    if (distanceSq >= closestDistanceSq)
                        continue;

                    closestDistanceSq = distanceSq;
                    closest = d;
                }
            }

            const double coarse_step = 5;

            search(0, pathDistance, coarse_step);
            search(closest - coarse_step, closest + coarse_step, 0.1);

            return closest;
        }

        #region Mirroring

        private Container mirrorAxisPreview = null!;

        /// <summary>
        /// The path before mirroring, while the mirror axis is being chosen with the mouse.
        /// </summary>
        private SliderPath? mirrorOriginal;

        private Vector2 mirrorEnd;
        private Vector2 lastMirrorAxis;

        private void mirrorPointSymmetric()
        {
            changeHandler?.BeginChange();
            HitObject.Path.Mirror(null);
            changeHandler?.EndChange();
        }

        private void startMirror()
        {
            changeHandler?.BeginChange();
            mirrorOriginal = new SliderPath(cloneControlPoints(HitObject.Path), HitObject.Path.ExpectedDistance.Value);
            mirrorEnd = HitObject.StackedPosition + HitObject.Path.PositionAt(1);
            lastMirrorAxis = Vector2.Zero;
        }

        private void updateMirror()
        {
            var inputState = GetContainingInputManager()?.CurrentState;

            if (mirrorOriginal == null || inputState == null)
            {
                mirrorAxisPreview.Alpha = 0;
                return;
            }

            // the axis passes through the slider end and points towards the mouse.
            Vector2 axis = ToLocalSpace(inputState.Mouse.Position) - mirrorEnd;

            if (axis.LengthSquared < 1)
                return;

            // shift snaps the axis to 15° steps, e.g. for an exactly vertical axis.
            if (inputState.Keyboard.ShiftPressed)
            {
                float angle = MathF.Round(MathF.Atan2(axis.Y, axis.X) / (MathF.PI / 12)) * (MathF.PI / 12);
                axis = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            }

            axis.Normalize();

            mirrorAxisPreview.Position = mirrorEnd;
            mirrorAxisPreview.Rotation = MathHelper.RadiansToDegrees(MathF.Atan2(axis.Y, axis.X)) - 90;
            mirrorAxisPreview.Alpha = 1;

            if (axis == lastMirrorAxis)
                return;

            lastMirrorAxis = axis;
            restoreMirrorOriginal();
            HitObject.Path.Mirror(axis);
        }

        private void endMirror(bool confirm)
        {
            if (!confirm)
                restoreMirrorOriginal();

            mirrorOriginal = null;
            changeHandler?.EndChange();
        }

        private void restoreMirrorOriginal()
        {
            Debug.Assert(mirrorOriginal != null);

            HitObject.Path.ControlPoints.Clear();
            HitObject.Path.ControlPoints.AddRange(cloneControlPoints(mirrorOriginal));
            HitObject.Path.ExpectedDistance.Value = mirrorOriginal.ExpectedDistance.Value;
        }

        private static PathControlPoint[] cloneControlPoints(SliderPath path) => path.ControlPoints.Select(p => new PathControlPoint(p.Position, p.Type)).ToArray();

        #endregion

        private void showStreamConversion()
        {
            // the popover handles a single slider at a time, so fall back to a plain conversion for multiple.
            if (composer is OsuHitObjectComposer osuComposer && editorBeatmap?.SelectedHitObjects.Count == 1)
                osuComposer.ShowStreamConversion(HitObject);
            else
                convertToStream();
        }

        // duplicated in `JuiceStreamSelectionBlueprint.convertToStream()`
        // consider extracting common helper when applying changes here
        private void convertToStream()
        {
            if (editorBeatmap == null || beatDivisor == null)
                return;

            var timingPoint = editorBeatmap.ControlPointInfo.TimingPointAt(HitObject.StartTime);
            double streamSpacing = timingPoint.BeatLength / beatDivisor.Value;

            changeHandler?.BeginChange();

            int i = 0;
            double time = HitObject.StartTime;

            while (!Precision.DefinitelyBigger(time, HitObject.GetEndTime(), 1))
            {
                // positionWithRepeats is a fractional number in the range of [0, HitObject.SpanCount()]
                // and indicates how many fractional spans of a slider have passed up to time.
                double positionWithRepeats = (time - HitObject.StartTime) / HitObject.Duration * HitObject.SpanCount();
                double pathPosition = positionWithRepeats - (int)positionWithRepeats;
                // every second span is in the reverse direction - need to reverse the path position.
                if (positionWithRepeats % 2 >= 1)
                    pathPosition = 1 - pathPosition;

                Vector2 position = HitObject.Position + HitObject.Path.PositionAt(pathPosition);

                editorBeatmap.Add(new HitCircle
                {
                    StartTime = time,
                    Position = position,
                    NewCombo = i == 0 && HitObject.NewCombo,
                    Samples = HitObject.HeadCircle.Samples.Select(s => s.With()).ToList()
                });

                i += 1;
                time = HitObject.StartTime + i * streamSpacing;
            }

            editorBeatmap.Remove(HitObject);

            changeHandler?.EndChange();
        }

        public override MenuItem[] ContextMenuItems => new MenuItem[]
        {
            new OsuMenuItem("Add control point", MenuItemType.Standard, () =>
            {
                changeHandler?.BeginChange();
                addControlPoint(lastRightClickPosition);
                changeHandler?.EndChange();
            })
            {
                Hotkey = new Hotkey(new KeyCombination(InputKey.Control, InputKey.MouseLeft))
            },
            new OsuMenuItem("Mirror (click to set axis)", MenuItemType.Standard, startMirror),
            new OsuMenuItem("Mirror (point symmetric)", MenuItemType.Standard, mirrorPointSymmetric),
            new OsuMenuItem("Convert to stream", MenuItemType.Destructive, showStreamConversion)
            {
                Hotkey = new Hotkey(new KeyCombination(InputKey.Control, InputKey.Shift, InputKey.F))
            },
        };

        // Always refer to the drawable object's slider body so subsequent movement deltas are calculated with updated positions.
        public override Vector2 ScreenSpaceSelectionPoint => DrawableObject.SliderBody?.ToScreenSpace(DrawableObject.SliderBody.PathOffset)
                                                             ?? BodyPiece.ToScreenSpace(BodyPiece.PathStartLocation);

        protected override Vector2[] ScreenSpaceAdditionalNodes => getScreenSpaceControlPointNodes().Prepend(
            DrawableObject.SliderBody?.ToScreenSpace(DrawableObject.SliderBody.PathEndOffset) ?? BodyPiece.ToScreenSpace(BodyPiece.PathEndLocation)
        ).ToArray();

        private IEnumerable<Vector2> getScreenSpaceControlPointNodes()
        {
            // Returns the positions of control points that produce visible kinks on the slider's path
            // This excludes inherited control points from Bezier, B-Spline, Perfect, and Catmull curves
            if (DrawableObject.SliderBody == null)
                yield break;

            PathType? currentPathType = null;

            // Skip the last control point because its always either not on the slider path or exactly on the slider end
            for (int i = 0; i < DrawableObject.HitObject.Path.ControlPoints.Count - 1; i++)
            {
                var controlPoint = DrawableObject.HitObject.Path.ControlPoints[i];

                if (controlPoint.Type is not null)
                    currentPathType = controlPoint.Type;

                // Skip the first control point because it is already covered by the slider head
                if (i == 0)
                    continue;

                if (controlPoint.Type is null && currentPathType != PathType.LINEAR)
                    continue;

                var screenSpacePosition = DrawableObject.SliderBody.ToScreenSpace(DrawableObject.SliderBody.PathOffset + controlPoint.Position);
                yield return screenSpacePosition;
            }
        }

        public override bool ReceivePositionalInputAt(Vector2 screenSpacePos)
        {
            if (BodyPiece.ReceivePositionalInputAt(screenSpacePos) && (IsSelected || DrawableObject.Body.Alpha > 0 || DrawableObject.HeadCircle.Alpha > 0))
                return true;

            // ctrl+shift+click extends the path at its closer end, which is possible anywhere rather than only on the slider itself.
            // the same applies to the click confirming the mirror axis.
            if (isExtendingAtEnd || mirrorOriginal != null)
                return true;

            if (ControlPointVisualiser == null)
                return false;

            foreach (var p in ControlPointVisualiser.Pieces)
            {
                if (p.ReceivePositionalInputAt(screenSpacePos))
                    return true;
            }

            return false;
        }

        protected virtual SliderCircleOverlay CreateCircleOverlay(Slider slider, SliderPosition position) => new SliderCircleOverlay(slider, position);
    }
}
