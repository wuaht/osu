// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Game.Audio;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Screens.Edit;
using osuTK;

namespace osu.Game.Rulesets.Osu.Edit.Streams
{
    /// <summary>
    /// Keeps track of the editor-only <see cref="EditorStream"/>s of the beatmap and keeps them in sync with their hit circles.
    /// </summary>
    /// <remarks>
    /// Moving, rotating, scaling, mirroring or time-shifting all circles of a stream together is applied to the stream.
    /// Removing some of its circles, or moving some of them together, cuts the stream into parts which stay streams.
    /// Any other change to its circles turns them into regular hit circles.
    /// </remarks>
    public partial class EditorStreamManager : Component
    {
        /// <summary>
        /// Leniency for matching circles to the stream they belong to, to account for rounding when the beatmap is encoded.
        /// </summary>
        private const double time_leniency = 2;

        private const float position_leniency = 2;

        /// <summary>
        /// The stream whose circles are exactly the current selection, if any.
        /// </summary>
        public readonly Bindable<EditorStream?> SelectedStream = new Bindable<EditorStream?>();

        /// <summary>
        /// Invoked when a stream's path or circles changed, or the set of streams changed.
        /// </summary>
        public event Action? StreamsChanged;

        public IReadOnlyList<EditorStream> Streams => streams;

        [Resolved]
        private EditorBeatmap editorBeatmap { get; set; } = null!;

        [Resolved]
        private IEditorChangeHandler? changeHandler { get; set; }

        private readonly List<EditorStream> streams = new List<EditorStream>();

        private Bindable<string[]> slopStreams = null!;

        /// <summary>
        /// The last value written to <see cref="EditorBeatmap.SlopStreams"/>, to tell own changes apart from external ones (undo, redo).
        /// </summary>
        private string[]? lastWritten;

        private bool applying;
        private bool validating;
        private bool dirty;

        private readonly HashSet<EditorStream> pendingLayouts = new HashSet<EditorStream>();

        private readonly HashSet<HitObject> pendingSelected = new HashSet<HitObject>();
        private readonly HashSet<HitObject> pendingDeselected = new HashSet<HitObject>();

        /// <summary>
        /// Streams whose circles are currently selected individually instead of as a whole.
        /// </summary>
        private readonly HashSet<EditorStream> individuallySelected = new HashSet<EditorStream>();

        protected override void LoadComplete()
        {
            base.LoadComplete();

            slopStreams = editorBeatmap.SlopStreams.GetBoundCopy();
            slopStreams.BindValueChanged(s =>
            {
                if (!ReferenceEquals(s.NewValue, lastWritten))
                    load(s.NewValue);
            }, true);

            editorBeatmap.TransactionEnding += onTransactionEnding;

            // most edits (e.g. moving the selection) are only wrapped in a change of the change handler.
            if (changeHandler is TransactionalCommitComponent changeHandlerTransactions)
            {
                changeHandlerTransactions.TransactionEnding += onTransactionEnding;
                changeHandlerTransactions.SaveStateTriggered += onTransactionEnding;
            }

            editorBeatmap.SelectedHitObjects.CollectionChanged += onSelectionChanged;
        }

        /// <summary>
        /// Returns the stream <paramref name="hitObject"/> belongs to, if any.
        /// </summary>
        public EditorStream? GetStream(HitObject hitObject) => hitObject is OsuHitObject h ? streams.FirstOrDefault(s => s.HitObjects.Contains(h)) : null;

        /// <summary>
        /// Adds a new stream to the beatmap, replacing existing objects at the times of its circles.
        /// </summary>
        public void Add(EditorStream stream, IList<HitSampleInfo> samples, bool newCombo)
        {
            var layout = generate(stream);

            editorBeatmap.BeginChange();
            applying = true;

            var replaced = editorBeatmap.HitObjects.Where(h => layout.Any(c => Math.Abs(c.Time - h.StartTime) <= time_leniency)).ToArray();
            editorBeatmap.RemoveRange(replaced);

            var circles = layout.Select((c, i) => new HitCircle
            {
                StartTime = c.Time,
                Position = c.Position,
                NewCombo = i == 0 && newCombo,
                Samples = samples.Select(s => s.With()).ToList(),
            }).ToArray();

            editorBeatmap.AddRange(circles);

            stream.Circles.AddRange(circles);
            takeSnapshot(stream);
            streams.Add(stream);
            dirty = true;

            applying = false;
            editorBeatmap.EndChange();

            StreamsChanged?.Invoke();
        }

        /// <summary>
        /// Lays out the circles of <paramref name="stream"/> again after its path, densities or divisor changed.
        /// </summary>
        /// <remarks>
        /// This is debounced, but always applied before the current change ends.
        /// </remarks>
        public void Invalidate(EditorStream stream)
        {
            pendingLayouts.Add(stream);
            Scheduler.AddOnce(flushLayouts);
        }

        /// <summary>
        /// Immediately lays out all streams which were invalidated.
        /// </summary>
        public void ApplyPendingLayouts() => flushLayouts();

        /// <summary>
        /// Removes the stream, keeping its circles as regular hit circles.
        /// </summary>
        public void ConvertToCircles(EditorStream stream)
        {
            editorBeatmap.BeginChange();
            remove(stream);
            editorBeatmap.EndChange();
        }

        /// <summary>
        /// Deletes the stream along with its circles.
        /// </summary>
        public void Delete(EditorStream stream)
        {
            editorBeatmap.BeginChange();
            editorBeatmap.RemoveRange(stream.HitObjects.ToArray());
            remove(stream);
            editorBeatmap.EndChange();
        }

        private void remove(EditorStream stream)
        {
            if (!streams.Remove(stream))
                return;

            pendingLayouts.Remove(stream);
            individuallySelected.Remove(stream);
            dirty = true;

            updateSelectedStream();
            StreamsChanged?.Invoke();
        }

        #region Loading

        private void load(string[] lines)
        {
            streams.Clear();
            pendingLayouts.Clear();
            individuallySelected.Clear();

            var claimed = new HashSet<HitObject>();
            bool dropped = false;
            bool untrimmed = false;

            foreach (string line in lines)
            {
                var stream = EditorStream.Parse(line);

                if (stream == null || !resolve(stream, claimed))
                {
                    dropped = true;
                    continue;
                }

                var part = untrim(stream);
                untrimmed |= part != stream;
                streams.Add(part);
            }

            // streams whose circles can't be found anymore are dropped for good.
            if (dropped || untrimmed)
                write();

            // undo / redo recreates circles, so a stream may now only be partially selected.
            foreach (var h in editorBeatmap.SelectedHitObjects)
                pendingSelected.Add(h);

            updateSelectedStream();
            Scheduler.AddOnce(syncSelection);
            StreamsChanged?.Invoke();
        }

        /// <summary>
        /// Finds the hit circles of <paramref name="stream"/> in the beatmap.
        /// </summary>
        private bool resolve(EditorStream stream, HashSet<HitObject> claimed)
        {
            var layout = generate(stream);
            List<HitCircle>? circles = null;

            if (stream.ExpectsEndSlider && layout.Count >= 2)
            {
                stream.EndSlider = findEndSlider(layout[^1].Time, Vector2.Clamp(layout[^1].Position, Vector2.Zero, new Vector2(512)), position_leniency, claimed);

                if (stream.EndSlider != null)
                    circles = matchLayout(layout.GetRange(0, layout.Count - 1), claimed);
            }

            if (circles == null)
            {
                stream.EndSlider = null;
                circles = matchLayout(layout, claimed) ?? matchAlongPath(stream, layout[0].Time, claimed);
            }

            if (circles == null)
                return false;

            stream.Circles.AddRange(circles);
            claimed.UnionWith(stream.HitObjects);
            takeSnapshot(stream);
            return true;
        }

        /// <summary>
        /// Replaces a stream which hides some of its circles (e.g. a part cut out by an older version) with one whose path covers only its visible circles, if that keeps them in place.
        /// Otherwise, its path and anchors would still span the whole original stream.
        /// </summary>
        private EditorStream untrim(EditorStream stream)
        {
            if (stream.TrimStart == 0 && stream.TrimEnd == 0)
                return stream;

            var layout = generate(stream);
            var part = stream.CreatePart(0, layout.Count - 1, editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty.SliderMultiplier);

            if (part == null || !layoutMatches(generate(part), layout))
                return stream;

            part.Circles.AddRange(stream.Circles);
            part.EndSlider = stream.EndSlider;
            takeSnapshot(part);
            return part;
        }

        private static bool layoutMatches(List<(double Time, Vector2 Position)> layout, List<(double Time, Vector2 Position)> expected)
            => layout.Count == expected.Count && layout.Zip(expected).All(p => Math.Abs(p.First.Time - p.Second.Time) <= 1 && Vector2.Distance(p.First.Position, p.Second.Position) <= 1);

        private List<HitCircle>? matchLayout(List<(double Time, Vector2 Position)> layout, HashSet<HitObject> claimed)
        {
            var circles = new List<HitCircle>();

            foreach (var (time, generatedPosition) in layout)
            {
                // the decoder clamps the positions of hit objects (see ConvertHitObjectParser), so circles outside of it don't match otherwise.
                Vector2 position = Vector2.Clamp(generatedPosition, Vector2.Zero, new Vector2(512));

                var match = findObject<HitCircle>(time, c => Vector2.Distance(c.Position, position) <= position_leniency, claimed);

                if (match == null)
                    return null;

                circles.Add(match);
            }

            return circles;
        }

        /// <summary>
        /// The layout depends on the timing, the slider multiplier and the layout algorithm itself, so it may no longer match the circles after any of these changed.
        /// In that case, the consecutive circles which still lie on the path at the stream's rhythm are kept as they are, until the stream is edited.
        /// </summary>
        private List<HitCircle>? matchAlongPath(EditorStream stream, double firstTime, HashSet<HitObject> claimed)
        {
            var circles = new List<HitCircle>();
            double time = firstTime;

            while (circles.Count < EditorStream.MAX_CIRCLES)
            {
                var match = findObject<HitCircle>(time, c => stream.DistanceToPath(c.Position) <= position_leniency, claimed);

                if (match == null)
                    break;

                circles.Add(match);
                time = stream.NextCircleTime(editorBeatmap.ControlPointInfo, time);
            }

            return circles.Count > 0 ? circles : null;
        }

        private T? findObject<T>(double time, Func<T, bool> matches, HashSet<HitObject> claimed)
            where T : HitObject
        {
            var hitObjects = editorBeatmap.HitObjects;

            for (int i = lowerBound(hitObjects, time - time_leniency); i < hitObjects.Count && hitObjects[i].StartTime <= time + time_leniency; i++)
            {
                if (hitObjects[i] is T h && !claimed.Contains(h) && matches(h))
                    return h;
            }

            return null;
        }

        private Slider? findEndSlider(double time, Vector2 position, float leniency, HashSet<HitObject> claimed)
            => findObject<Slider>(time, s => Vector2.Distance(s.Position, position) <= leniency && streams.All(o => o.EndSlider != s), claimed);

        private static int lowerBound(IReadOnlyList<HitObject> hitObjects, double time)
        {
            int low = 0;
            int high = hitObjects.Count;

            while (low < high)
            {
                int mid = (low + high) / 2;

                if (hitObjects[mid].StartTime < time)
                    low = mid + 1;
                else
                    high = mid;
            }

            return low;
        }

        #endregion

        #region Layout

        private void flushLayouts()
        {
            if (pendingLayouts.Count == 0)
                return;

            var layouts = pendingLayouts.ToArray();
            pendingLayouts.Clear();

            editorBeatmap.BeginChange();

            foreach (var stream in layouts)
            {
                if (streams.Contains(stream))
                    layout(stream);
            }

            editorBeatmap.EndChange();

            StreamsChanged?.Invoke();
        }

        private void layout(EditorStream stream)
        {
            var layout = generate(stream);
            var circles = stream.Circles;

            bool wasSelected = SelectedStream.Value == stream;

            applying = true;

            if (stream.EndSlider is Slider slider)
            {
                // shortcut: a stream shortened to a single position loses its slider, which then overlaps the circle laid out there.
                if (layout.Count < 2)
                    stream.EndSlider = null;
                else
                {
                    (slider.StartTime, slider.Position) = layout[^1];
                    layout.RemoveAt(layout.Count - 1);
                    editorBeatmap.Update(slider);
                }
            }

            // existing circles are updated in place, as re-adding all of them on every change makes them flicker.
            if (circles.Count > layout.Count)
            {
                var surplus = circles.GetRange(layout.Count, circles.Count - layout.Count);
                circles.RemoveRange(layout.Count, surplus.Count);
                editorBeatmap.RemoveRange(surplus);
            }

            var added = new List<HitCircle>();

            for (int i = 0; i < layout.Count; i++)
            {
                var (time, position) = layout[i];

                if (i < circles.Count)
                {
                    circles[i].StartTime = time;
                    circles[i].Position = position;
                    editorBeatmap.Update(circles[i]);
                }
                else
                {
                    var template = circles.LastOrDefault();

                    added.Add(new HitCircle
                    {
                        StartTime = time,
                        Position = position,
                        Samples = template?.Samples.Select(s => s.With()).ToList() ?? new List<HitSampleInfo> { new HitSampleInfo(HitSampleInfo.HIT_NORMAL) },
                    });
                }
            }

            circles.AddRange(added);
            editorBeatmap.AddRange(added);

            if (wasSelected && added.Count > 0)
                editorBeatmap.SelectedHitObjects.AddRange(added);

            takeSnapshot(stream);
            dirty = true;

            applying = false;
        }

        private List<(double Time, Vector2 Position)> generate(EditorStream stream) => stream.Generate(editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty.SliderMultiplier);

        private static void takeSnapshot(EditorStream stream)
        {
            stream.Snapshot = stream.Circles.Select(c => (c.StartTime, c.Position)).ToArray();

            if (stream.EndSlider != null)
                stream.EndSliderSnapshot = (stream.EndSlider.StartTime, stream.EndSlider.Position);
        }

        /// <summary>
        /// Turns the <see cref="EditorStream.EndSlider"/> back into a regular slider, hiding the position it took at the end of the stream.
        /// </summary>
        private void detachEndSlider(EditorStream stream)
        {
            stream.EndSlider = null;
            stream.TrimEnd++;
            dirty = true;
            StreamsChanged?.Invoke();
        }

        #endregion

        #region Validation

        private void onTransactionEnding()
        {
            if (applying || validating)
                return;

            validating = true;

            try
            {
                validateAll();
            }
            finally
            {
                validating = false;
            }
        }

        private void validateAll()
        {
            // pending layouts are part of the change that caused them.
            flushLayouts();

            if (streams.Count > 0)
            {
                var hitObjects = new HashSet<HitObject>(editorBeatmap.HitObjects);
                bool removed = false;

                foreach (var stream in streams.ToArray())
                {
                    if (stream.EndSlider != null && !hitObjects.Contains(stream.EndSlider))
                        detachEndSlider(stream);
                    else if (stream.EndSlider == null && tryAttachEndSlider(stream, hitObjects))
                        continue;

                    if (trySplit(stream, hitObjects))
                    {
                        dirty = true;
                        removed = true;
                        continue;
                    }

                    switch (validate(stream, hitObjects))
                    {
                        case ValidationResult.Changed:
                            dirty = true;
                            break;

                        case ValidationResult.Invalid:
                            streams.Remove(stream);
                            pendingLayouts.Remove(stream);
                            individuallySelected.Remove(stream);
                            dirty = true;
                            removed = true;
                            break;
                    }
                }

                if (removed)
                {
                    updateSelectedStream();
                    StreamsChanged?.Invoke();
                }
            }

            if (dirty)
                write();
        }

        private ValidationResult validate(EditorStream stream, HashSet<HitObject> hitObjects)
        {
            var circles = stream.Circles;
            var snapshot = stream.Snapshot;

            if (circles.Count == 0 || circles.Count != snapshot.Length || circles.Any(c => !hitObjects.Contains(c)))
                return ValidationResult.Invalid;

            bool unchanged = true;

            for (int i = 0; i < circles.Count; i++)
            {
                if (Math.Abs(circles[i].StartTime - snapshot[i].Time) > 0.01 || Vector2.Distance(circles[i].Position, snapshot[i].Position) > 0.01f)
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                if (stream.EndSlider == null || endSliderUnchanged(stream))
                    return ValidationResult.Unchanged;

                // the slider was moved on its own.
                detachEndSlider(stream);
                return ValidationResult.Changed;
            }

            // the circles may only be shifted in time all together.
            double timeOffset = circles[0].StartTime - snapshot[0].Time;

            for (int i = 1; i < circles.Count; i++)
            {
                if (Math.Abs(circles[i].StartTime - snapshot[i].Time - timeOffset) > 1)
                    return ValidationResult.Invalid;
            }

            if (stream.EndSlider != null && Math.Abs(stream.EndSlider.StartTime - stream.EndSliderSnapshot.Time - timeOffset) > 1)
                detachEndSlider(stream);

            if (!tryFindSimilarity(stream, out var transform, out float scale))
            {
                if (stream.EndSlider == null)
                    return ValidationResult.Invalid;

                // the circles were transformed without their slider.
                detachEndSlider(stream);

                if (!tryFindSimilarity(stream, out transform, out scale))
                    return ValidationResult.Invalid;
            }

            stream.Path.StartTime += timeOffset;
            stream.Transform(transform, scale);

            takeSnapshot(stream);
            StreamsChanged?.Invoke();
            return ValidationResult.Changed;
        }

        /// <summary>
        /// Cuts <paramref name="stream"/> at circles which were removed from the beatmap (e.g. deleted or replaced by a placement),
        /// and between circles which were moved (e.g. after selecting them with a drag box) and those which weren't.
        /// Every remaining run of at least two untouched circles is kept as its own stream, and so is every run of at least two circles which were moved, rotated, scaled or time-shifted together.
        /// Single leftover circles become regular hit circles.
        /// </summary>
        /// <returns>Whether the stream was replaced by its parts. If <c>false</c>, the stream is left to <see cref="validate"/>, which also applies changes of all of its circles.</returns>
        private bool trySplit(EditorStream stream, HashSet<HitObject> hitObjects)
        {
            var circles = stream.Circles;
            var snapshot = stream.Snapshot;

            if (circles.Count != snapshot.Length)
                return false;

            var states = circles.Select((c, i) => !hitObjects.Contains(c) ? CircleState.Removed
                                     : Math.Abs(c.StartTime - snapshot[i].Time) > 0.01 || Vector2.Distance(c.Position, snapshot[i].Position) > 0.01f ? CircleState.Moved
                                     : CircleState.Unchanged).ToArray();

            // moving all circles or none is left to validate.
            if (!states.Contains(CircleState.Removed) && (!states.Contains(CircleState.Moved) || !states.Contains(CircleState.Unchanged)))
                return false;

            int index = streams.IndexOf(stream);
            streams.RemoveAt(index);
            pendingLayouts.Remove(stream);
            individuallySelected.Remove(stream);

            // a slider moved at the same time is left behind as a regular slider.
            var endSlider = stream.EndSlider != null && endSliderUnchanged(stream) ? stream.EndSlider : null;

            for (int start = 0; start < circles.Count; start++)
            {
                if (states[start] == CircleState.Removed)
                    continue;

                int end = start;
                while (end + 1 < circles.Count && states[end + 1] == states[start])
                    end++;

                var run = circles.GetRange(start, end - start + 1);
                bool isLast = end == circles.Count - 1;

                if (states[start] == CircleState.Moved)
                {
                    // shortcut: the end slider isn't moved along with the last circles, it is left behind as a regular slider.
                    if (run.Count > 1 && createMovedPart(stream, start, end) is EditorStream movedPart)
                    {
                        movedPart.Circles.AddRange(run);
                        takeSnapshot(movedPart);
                        streams.Insert(index++, movedPart);
                    }

                    start = end;
                    continue;
                }

                // a slider which replaced the circle after the run (e.g. placed at its time) becomes the end of the run's part.
                var sliderTarget = isLast ? stream.EndSliderSnapshot : snapshot[end + 1];
                var runSlider = isLast ? endSlider
                    : states[end + 1] == CircleState.Removed ? findEndSlider(sliderTarget.Time, sliderTarget.Position, OsuHitObject.OBJECT_RADIUS, new HashSet<HitObject>())
                    : null;

                var expected = run.Select(c => (c.StartTime, c.Position)).ToList();
                if (runSlider != null)
                    expected.Add(sliderTarget);

                if (expected.Count > 1 && createPart(stream, start, start + expected.Count - 1, expected) is EditorStream part)
                {
                    if (runSlider != null && !isLast)
                    {
                        // align the slider with the position it took over.
                        (runSlider.StartTime, runSlider.Position) = sliderTarget;
                        editorBeatmap.Update(runSlider);
                    }

                    part.Circles.AddRange(run);
                    part.EndSlider = runSlider;
                    takeSnapshot(part);
                    streams.Insert(index++, part);
                }

                start = end;
            }

            return true;
        }

        /// <summary>
        /// Creates a stream for the circles <paramref name="first"/> to <paramref name="last"/> of <paramref name="stream"/>, which were moved away from it together.
        /// </summary>
        /// <returns>The part, or <c>null</c> if the circles weren't moved, rotated, scaled or time-shifted together.</returns>
        private EditorStream? createMovedPart(EditorStream stream, int first, int last)
        {
            var run = stream.Circles.GetRange(first, last - first + 1);
            var from = stream.Snapshot.Skip(first).Take(run.Count).ToList();

            double timeOffset = run[0].StartTime - from[0].Time;

            for (int i = 1; i < run.Count; i++)
            {
                if (Math.Abs(run[i].StartTime - from[i].Time - timeOffset) > 1)
                    return null;
            }

            if (!tryFindSimilarity(from.Select(s => s.Position).ToList(), run.Select(c => c.Position).ToList(), out var transform, out float scale))
                return null;

            var part = createPart(stream, first, last, from);

            if (part == null)
                return null;

            part.Path.StartTime += timeOffset;
            part.Transform(transform, scale);
            return part;
        }

        /// <summary>
        /// Creates a stream whose path covers only <paramref name="run"/>.
        /// If cutting the path would move its circles (e.g. a different number of circles fits after refitting), the part keeps the whole path and hides the other circles instead.
        /// </summary>
        private EditorStream? createPart(EditorStream stream, int first, int last, List<(double Time, Vector2 Position)> expected)
        {
            var part = stream.CreatePart(first, last, editorBeatmap.ControlPointInfo, editorBeatmap.Difficulty.SliderMultiplier);

            if (part != null && layoutMatches(generate(part), expected))
                return part;

            part = stream.Clone();

            if (part == null)
                return null;

            part.TrimStart = stream.TrimStart + first;
            part.TrimEnd = stream.TrimEnd + stream.HitObjects.Count() - 1 - last;
            return part;
        }

        /// <summary>
        /// Attaches a slider which replaced the last circle of <paramref name="stream"/> (e.g. placed at its time) to the stream, so that it moves along with the end of the stream.
        /// A slider replacing any other circle cuts the stream and becomes the end of the part before it (see <see cref="trySplit"/>).
        /// </summary>
        private bool tryAttachEndSlider(EditorStream stream, HashSet<HitObject> hitObjects)
        {
            var circles = stream.Circles;
            var snapshot = stream.Snapshot;

            if (circles.Count < 2 || circles.Count != snapshot.Length || hitObjects.Contains(circles[^1]))
                return false;

            for (int i = 0; i < circles.Count - 1; i++)
            {
                if (!hitObjects.Contains(circles[i]) || Math.Abs(circles[i].StartTime - snapshot[i].Time) > 0.01 || Vector2.Distance(circles[i].Position, snapshot[i].Position) > 0.01f)
                    return false;
            }

            var (time, position) = snapshot[^1];
            var slider = findEndSlider(time, position, OsuHitObject.OBJECT_RADIUS, new HashSet<HitObject>());

            if (slider == null)
                return false;

            circles.RemoveAt(circles.Count - 1);
            stream.EndSlider = slider;

            // align the slider with the position it took over.
            slider.StartTime = time;
            slider.Position = position;
            editorBeatmap.Update(slider);

            takeSnapshot(stream);
            dirty = true;
            StreamsChanged?.Invoke();
            return true;
        }

        private static bool endSliderUnchanged(EditorStream stream)
            => Math.Abs(stream.EndSlider!.StartTime - stream.EndSliderSnapshot.Time) <= 0.01 && Vector2.Distance(stream.EndSlider.Position, stream.EndSliderSnapshot.Position) <= 0.01f;

        /// <summary>
        /// Finds a transformation consisting of a translation, rotation, uniform scale and optionally a reflection which maps the snapshot of the circles to their current positions.
        /// </summary>
        private static bool tryFindSimilarity(EditorStream stream, out Func<Vector2, Vector2> transform, out float scale)
        {
            var from = stream.Snapshot.Select(s => s.Position).ToList();
            var to = stream.Circles.Select(c => c.Position).ToList();

            if (stream.EndSlider != null)
            {
                from.Add(stream.EndSliderSnapshot.Position);
                to.Add(stream.EndSlider.Position);
            }

            return tryFindSimilarity(from, to, out transform, out scale);
        }

        /// <summary>
        /// Finds a transformation consisting of a translation, rotation, uniform scale and optionally a reflection which maps <paramref name="from"/> to <paramref name="to"/>.
        /// </summary>
        private static bool tryFindSimilarity(List<Vector2> from, List<Vector2> to, out Func<Vector2, Vector2> transform, out float scale)
        {
            Vector2 from0 = from[0];
            Vector2 to0 = to[0];
            Vector2 fromSpan = from[^1] - from0;
            Vector2 toSpan = to[^1] - to0;

            if (fromSpan.LengthSquared < 0.01f)
            {
                Vector2 offset = to0 - from0;
                transform = p => p + offset;
                scale = 1;
                return matches(transform);
            }

            foreach (bool reflect in new[] { false, true })
            {
                Vector2 span = reflect ? conjugate(fromSpan) : fromSpan;

                // the complex factor which rotates and scales "span" onto "toSpan".
                Vector2 factor = new Vector2(
                    (toSpan.X * span.X + toSpan.Y * span.Y) / span.LengthSquared,
                    (toSpan.Y * span.X - toSpan.X * span.Y) / span.LengthSquared);

                if (Vector2.Distance(factor, Vector2.UnitX) < 1e-4f)
                    factor = Vector2.UnitX;

                Vector2 f = factor;
                bool r = reflect;

                Func<Vector2, Vector2> candidate = p =>
                {
                    Vector2 relative = p - from0;
                    if (r) relative = conjugate(relative);
                    return to0 + multiply(f, relative);
                };

                if (matches(candidate))
                {
                    transform = candidate;
                    scale = factor.Length;
                    return true;
                }
            }

            transform = p => p;
            scale = 1;
            return false;

            bool matches(Func<Vector2, Vector2> t)
            {
                for (int i = 0; i < from.Count; i++)
                {
                    if (Vector2.Distance(t(from[i]), to[i]) > 1)
                        return false;
                }

                return true;
            }
        }

        private static Vector2 conjugate(Vector2 v) => new Vector2(v.X, -v.Y);

        private static Vector2 multiply(Vector2 a, Vector2 b) => new Vector2(a.X * b.X - a.Y * b.Y, a.X * b.Y + a.Y * b.X);

        private enum ValidationResult
        {
            Unchanged,
            Changed,
            Invalid,
        }

        private enum CircleState
        {
            Unchanged,
            Moved,
            Removed,
        }

        #endregion

        private void write()
        {
            dirty = false;
            lastWritten = streams.Select(s => s.Serialise()).ToArray();
            slopStreams.Value = lastWritten;
        }

        #region Selection

        private void onSelectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (var h in e.NewItems.OfType<HitObject>())
                {
                    pendingSelected.Add(h);
                    pendingDeselected.Remove(h);

                    // a drag box only selects the circles inside of it.
                    if (editorBeatmap.SelectingFromDragBox && GetStream(h) is EditorStream stream)
                        individuallySelected.Add(stream);
                }
            }

            if (e.OldItems != null)
            {
                foreach (var h in e.OldItems.OfType<HitObject>())
                {
                    pendingDeselected.Add(h);
                    pendingSelected.Remove(h);
                }
            }

            Scheduler.AddOnce(syncSelection);
        }

        /// <summary>
        /// Selects only <paramref name="hitObject"/> out of its selected stream, so that it can be edited on its own (e.g. its new combo or samples).
        /// </summary>
        /// <returns>Whether <paramref name="hitObject"/> belongs to a stream and the selection was changed.</returns>
        public bool SelectSingleCircle(HitObject hitObject)
        {
            var stream = GetStream(hitObject);
            var selected = editorBeatmap.SelectedHitObjects;

            if (stream == null || selected.Count == 1)
                return false;

            individuallySelected.Add(stream);

            selected.Clear();
            selected.Add(hitObject);
            return true;
        }

        /// <summary>
        /// Streams are selected and deselected as a whole, unless their circles were selected individually via <see cref="SelectSingleCircle"/> or a drag box.
        /// </summary>
        private void syncSelection()
        {
            var selected = editorBeatmap.SelectedHitObjects;

            // a stream without any selected circle is selected as a whole again the next time.
            individuallySelected.RemoveWhere(s => !s.HitObjects.Any(selected.Contains));

            var streamsToSelect = pendingSelected.Select(GetStream).OfType<EditorStream>().Where(s => !individuallySelected.Contains(s)).ToHashSet();

            // circles which were deleted from the beatmap don't deselect the rest of their stream.
            // a stream which was both selected and deselected (e.g. by clicking another of its circles) stays selected.
            var hitObjects = new HashSet<HitObject>(editorBeatmap.HitObjects);
            var toDeselect = pendingDeselected.Where(hitObjects.Contains).Select(GetStream).OfType<EditorStream>().Distinct()
                                              .Where(s => !streamsToSelect.Contains(s) && !individuallySelected.Contains(s))
                                              .SelectMany(s => s.HitObjects).Where(h => selected.Contains(h)).ToArray();

            var toSelect = streamsToSelect.SelectMany(s => s.HitObjects).Where(h => !selected.Contains(h)).ToArray();

            pendingSelected.Clear();
            pendingDeselected.Clear();

            foreach (var c in toDeselect)
                selected.Remove(c);

            // an empty addition still raises a collection change, which would reset the composer's toggles (e.g. new combo) for the next placement.
            if (toSelect.Length > 0)
                selected.AddRange(toSelect);

            pendingSelected.Clear();
            pendingDeselected.Clear();

            updateSelectedStream();
        }

        private void updateSelectedStream()
        {
            var selected = editorBeatmap.SelectedHitObjects;

            if (selected.Count == 0)
            {
                SelectedStream.Value = null;
                return;
            }

            var stream = GetStream(selected[0]);

            SelectedStream.Value = stream != null && stream.HitObjects.Count() == selected.Count && stream.HitObjects.All(selected.Contains) ? stream : null;
        }

        #endregion

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            if (editorBeatmap.IsNotNull())
            {
                editorBeatmap.TransactionEnding -= onTransactionEnding;
                editorBeatmap.SelectedHitObjects.CollectionChanged -= onSelectionChanged;
            }

            if (changeHandler is TransactionalCommitComponent changeHandlerTransactions)
            {
                changeHandlerTransactions.TransactionEnding -= onTransactionEnding;
                changeHandlerTransactions.SaveStateTriggered -= onTransactionEnding;
            }
        }
    }
}
