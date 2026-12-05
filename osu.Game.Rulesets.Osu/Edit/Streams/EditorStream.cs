// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Osu.Objects;
using osuTK;

namespace osu.Game.Rulesets.Osu.Edit.Streams
{
    /// <summary>
    /// An editor-only stream object: a path with a density for each of its anchors, along which hit circles are laid out.
    /// The hit circles are regular objects of the beatmap, so this is only required to keep the stream editable.
    /// </summary>
    public class EditorStream
    {
        public const double MIN_DENSITY = 0.1;
        public const double MAX_DENSITY = 10;

        internal const int MAX_CIRCLES = 512;

        /// <summary>
        /// The path of the stream, with its start position and time. This is never part of the beatmap.
        /// </summary>
        public readonly Slider Path = new Slider();

        /// <summary>
        /// The beat divisor which determines the time between two consecutive circles.
        /// </summary>
        public int BeatDivisor = 4;

        /// <summary>
        /// The number of circles left out at the start and end of the path, after the stream was cut.
        /// </summary>
        public int TrimStart, TrimEnd;

        /// <summary>
        /// The circles of the stream, in order.
        /// </summary>
        public readonly List<HitCircle> Circles = new List<HitCircle>();

        /// <summary>
        /// A slider which replaced the last circle of the stream. It is moved along with the end of the stream.
        /// </summary>
        public Slider? EndSlider;

        /// <summary>
        /// Whether the parsed line had an <see cref="EndSlider"/>, which still has to be found in the beatmap.
        /// </summary>
        internal bool ExpectsEndSlider;

        /// <summary>
        /// The <see cref="Circles"/> followed by the <see cref="EndSlider"/>, if any.
        /// </summary>
        public IEnumerable<OsuHitObject> HitObjects => EndSlider == null ? Circles : Circles.Append<OsuHitObject>(EndSlider);

        /// <summary>
        /// The times and positions <see cref="Circles"/> had when the stream last laid them out or accepted their changes.
        /// </summary>
        internal (double Time, Vector2 Position)[] Snapshot = Array.Empty<(double, Vector2)>();

        /// <summary>
        /// The time and position <see cref="EndSlider"/> had when the stream last laid it out or accepted its changes.
        /// </summary>
        internal (double Time, Vector2 Position) EndSliderSnapshot;

        private readonly Dictionary<PathControlPoint, double> densities = new Dictionary<PathControlPoint, double>();

        private readonly HashSet<PathControlPoint> accelerating = new HashSet<PathControlPoint>();

        private readonly Dictionary<PathControlPoint, double> curves = new Dictionary<PathControlPoint, double>();

        private readonly Dictionary<PathControlPoint, double> wiggles = new Dictionary<PathControlPoint, double>();

        /// <summary>
        /// The part of the curve a gradual section covers, if it was cut out of a longer section (see <see cref="CreatePart"/>), so that its circles stay in place.
        /// </summary>
        private readonly Dictionary<PathControlPoint, (double From, double To)> curveRanges = new Dictionary<PathControlPoint, (double From, double To)>();

        /// <summary>
        /// Whether <paramref name="point"/> lies on the path and therefore carries a density.
        /// This is the case for the first and last anchor, and every anchor which starts a new segment.
        /// </summary>
        public bool HasDensity(PathControlPoint point)
        {
            var points = Path.Path.ControlPoints;
            return point.Type != null || (points.Count > 0 && (point == points[0] || point == points[^1]));
        }

        /// <summary>
        /// The density of the circles at <paramref name="point"/>, as a multiple of the regular distance snap spacing.
        /// Anchors without a density of their own continue the density of the previous one.
        /// </summary>
        public double GetDensity(PathControlPoint point) => getInherited(densities, point, 1);

        public void SetDensity(PathControlPoint point, double density) => setInherited(densities, point, Math.Clamp(Math.Round(density, 2), MIN_DENSITY, MAX_DENSITY), 1);

        /// <summary>
        /// How far the circles of the section starting at <paramref name="point"/> alternate sideways from the path, as a multiple of twice their spacing, in the range [-1, 1].
        /// Like densities, anchors without a wiggle of their own continue the wiggle of the previous one.
        /// </summary>
        public double GetWiggle(PathControlPoint point) => getInherited(wiggles, point, 0);

        public void SetWiggle(PathControlPoint point, double wiggle) => setInherited(wiggles, point, Math.Clamp(Math.Round(wiggle, 2), -1, 1), 0);

        /// <summary>
        /// The shape of the gradual change from <paramref name="point"/> to the next anchor, in the range [-1, 1].
        /// 0 changes linearly, positive values change mostly towards the next anchor, negative values mostly right after this one.
        /// </summary>
        public double GetCurve(PathControlPoint point) => curves.GetValueOrDefault(point);

        public void SetCurve(PathControlPoint point, double curve)
        {
            curve = Math.Clamp(Math.Round(curve, 2), -1, 1);
            curveRanges.Remove(point);

            if (curve == 0)
                curves.Remove(point);
            else
                curves[point] = curve;
        }

        private double getInherited(Dictionary<PathControlPoint, double> values, PathControlPoint point, double fallback)
        {
            if (values.TryGetValue(point, out double value))
                return value;

            double previous = fallback;

            foreach (var p in Path.Path.ControlPoints)
            {
                if (p == point)
                    break;

                if (values.TryGetValue(p, out double v))
                    previous = v;
            }

            return previous;
        }

        private void setInherited(Dictionary<PathControlPoint, double> values, PathControlPoint point, double value, double fallback)
        {
            // anchors without a value of their own would otherwise follow the new value, changing the sections after this one too.
            foreach (var p in Path.Path.ControlPoints.Where(p => p != point && HasDensity(p) && !values.ContainsKey(p)).ToArray())
                values[p] = getInherited(values, p, fallback);

            values[point] = value;
        }

        /// <summary>
        /// The next anchor after <paramref name="point"/> which carries a density, or <c>null</c> if <paramref name="point"/> is the last one.
        /// </summary>
        public PathControlPoint? GetNextDensityAnchor(PathControlPoint point)
            => Path.Path.ControlPoints.SkipWhile(p => p != point).Skip(1).FirstOrDefault(HasDensity);

        /// <summary>
        /// Whether the density changes gradually from <paramref name="point"/> to the next anchor which carries a density.
        /// Otherwise, the whole segment starting at <paramref name="point"/> uses its density.
        /// </summary>
        public bool GetAccelerates(PathControlPoint point) => accelerating.Contains(point);

        public void SetAccelerates(PathControlPoint point, bool accelerates)
        {
            if (accelerates)
                accelerating.Add(point);
            else
            {
                accelerating.Remove(point);
                curveRanges.Remove(point);
            }
        }

        /// <summary>
        /// Whether the density of <paramref name="point"/> affects the layout.
        /// The density of the last anchor is only used as the target of an accelerating segment before it.
        /// </summary>
        public bool UsesDensity(PathControlPoint point)
        {
            if (!HasDensity(point))
                return false;

            var anchors = Path.Path.ControlPoints.Where(HasDensity).ToList();

            if (anchors.Count < 2 || point != anchors[^1])
                return true;

            return GetAccelerates(anchors[^2]);
        }

        /// <summary>
        /// Moves, rotates, scales and mirrors the whole stream. The densities are scaled along, so that the circles stay at the same relative positions.
        /// </summary>
        /// <param name="transform">Maps a position to its transformed position.</param>
        /// <param name="scale">The factor by which distances are scaled.</param>
        public void Transform(Func<Vector2, Vector2> transform, float scale)
        {
            Vector2 newPosition = transform(Path.Position);

            foreach (var point in Path.Path.ControlPoints)
                point.Position = transform(Path.Position + point.Position) - newPosition;

            Path.Position = newPosition;

            // a mirrored path turns the other way, so the circles have to wiggle to the other side to stay in place.
            Vector2 origin = transform(Vector2.Zero);
            Vector2 x = transform(Vector2.UnitX) - origin;
            Vector2 y = transform(Vector2.UnitY) - origin;

            if (x.X * y.Y - x.Y * y.X < 0)
            {
                foreach (var point in wiggles.Keys.ToArray())
                    wiggles[point] = -wiggles[point];
            }

            if (scale != 1)
            {
                foreach (var point in Path.Path.ControlPoints.Where(HasDensity).ToArray())
                    SetDensity(point, GetDensity(point) * scale);
            }
        }

        /// <summary>
        /// Computes the times and positions of the stream's circles.
        /// </summary>
        public List<(double Time, Vector2 Position)> Generate(ControlPointInfo controlPointInfo, double sliderMultiplier)
        {
            var result = generateUntrimmed(controlPointInfo, sliderMultiplier, out _);
            int start = trimmedStart(result.Count);
            return result.GetRange(start, trimmedEnd(result.Count) - start);
        }

        // at least one circle is kept, so that editing the path of a cut stream never deletes it.
        private int trimmedStart(int count) => Math.Min(TrimStart, count - 1);

        private int trimmedEnd(int count) => Math.Max(trimmedStart(count) + 1, count - TrimEnd);

        /// <summary>
        /// Creates a separate stream which covers only the circles from <paramref name="first"/> to <paramref name="last"/> (indices into <see cref="Generate"/>).
        /// Its path is cut at those circles, and the densities are carried over so that the circles stay in place.
        /// </summary>
        /// <returns>The part, or <c>null</c> if its path would be empty.</returns>
        public EditorStream? CreatePart(int first, int last, ControlPointInfo controlPointInfo, double sliderMultiplier)
        {
            var full = generateUntrimmed(controlPointInfo, sliderMultiplier, out var distances);
            int offset = trimmedStart(full.Count);

            if (first < 0 || offset + last >= full.Count)
                return null;

            double length = Path.Path.Distance;
            double from = distances[offset + first];
            double to = distances[offset + last];

            if (to - from < 0.01)
                return null;

            var anchors = GetDensityAnchors();
            var points = Path.Path.ControlPoints.Select(p => new PathControlPoint(p.Position, p.Type)).ToList();

            // the end is cut first, so that "from" is still measured along the original path.
            if (to < length - 0.01)
                points = cut(points, anchors, to, true);

            points = cut(points, anchors, from, false);

            Vector2 start = points[0].Position;

            foreach (var p in points)
                p.Position -= start;

            points[0].Type ??= PathType.LINEAR;

            var part = new EditorStream { BeatDivisor = BeatDivisor };
            part.Path.Position = Path.Position + start;
            part.Path.StartTime = full[offset + first].Time;
            part.Path.Path.ControlPoints.AddRange(points);

            var stops = getDensityStops(length);

            // the part's first circle always wiggles to the same side, so the wiggle flips if that circle didn't in this stream.
            double wiggleSide = (offset + first) % 2 == 0 ? 1 : -1;

            var partAnchors = part.GetDensityAnchors();

            for (int i = 0; i < partAnchors.Count; i++)
            {
                var point = partAnchors[i].Point;
                double originalDistance = from + partAnchors[i].Distance;

                // not rounded, so that the circles stay exactly in place. same offset as in generateUntrimmed, for cuts at a circle which lies on an anchor.
                part.densities[point] = Math.Clamp(valueAt(stops, originalDistance + 0.01, s => s.Density), MIN_DENSITY, MAX_DENSITY);
                part.wiggles[point] = valueAt(stops, originalDistance + 0.01, s => s.Wiggle) * wiggleSide;

                // an anchor inside an accelerating segment keeps accelerating towards the original segment's end, along the matching part of its curve.
                int segment = stops.FindLastIndex(s => s.Distance <= originalDistance + 0.01);

                if (segment >= 0 && segment < stops.Count - 1 && stops[segment].Accelerates && i < partAnchors.Count - 1)
                {
                    var s = stops[segment];
                    var n = stops[segment + 1];
                    double end = Math.Min(from + partAnchors[i + 1].Distance, n.Distance);

                    double rangeAt(double d) => s.RangeFrom + (s.RangeTo - s.RangeFrom) * Math.Clamp(n.Distance - s.Distance > 0 ? (d - s.Distance) / (n.Distance - s.Distance) : 0, 0, 1);

                    part.accelerating.Add(point);
                    part.SetCurve(point, s.Curve);

                    var range = (rangeAt(originalDistance), rangeAt(end));

                    if (range != (0, 1))
                        part.curveRanges[point] = range;
                }
            }

            return part;
        }

        /// <summary>
        /// Cuts <paramref name="points"/> at <paramref name="distance"/>, keeping the part before (<paramref name="keepHead"/>) or after it.
        /// Cuts at an anchor of the original path slice the control points, so that no degenerate segment is left.
        /// </summary>
        private static List<PathControlPoint> cut(List<PathControlPoint> points, List<(PathControlPoint Point, double Distance)> anchors, double distance, bool keepHead)
        {
            if (distance <= 0.01)
                return points;

            int anchor = anchors.FindIndex(a => Math.Abs(a.Distance - distance) <= 0.01);

            if (anchor >= 0)
            {
                // anchors are matched by position, as the points were copied.
                Vector2 position = anchors[anchor].Point.Position;
                int index = points.FindIndex(p => p.Type != null && p.Position == position);

                if (index == -1 && anchor == anchors.Count - 1)
                    index = points.Count - 1;

                if (index >= 0)
                {
                    var sliced = keepHead ? points.Take(index + 1).ToList() : points.Skip(index).ToList();
                    var result = sliced.Select(p => new PathControlPoint(p.Position, p.Type)).ToList();

                    if (keepHead)
                        result[^1].Type = null;

                    return result;
                }
            }

            var (head, tail) = SliderPathSplitter.Split(new SliderPath(points.ToArray()), distance);
            return (keepHead ? head : tail).ToList();
        }

        private List<(double Time, Vector2 Position)> generateUntrimmed(ControlPointInfo controlPointInfo, double sliderMultiplier, out List<double> distances)
        {
            var result = new List<(double, Vector2)>();

            double length = Path.Path.Distance;
            double baseSpacing = 100 * sliderMultiplier / Math.Max(1, BeatDivisor);
            var stops = getDensityStops(length);
            double[] anchors = Path.Path.GetSegmentEnds().Select(e => e * length).ToArray();

            distances = new List<double> { 0 };

            // every circle is exactly one distance snap (times the density) away from the previous one, independent of where the anchors lie.
            // the small offset keeps a circle which lands on an anchor from using the previous segment's density due to floating point inaccuracies.
            while (distances.Count < MAX_CIRCLES)
            {
                double? next = nextDistance(distances[^1], baseSpacing * valueAt(stops, distances[^1] + 0.01, s => s.Density), length, anchors);

                if (next == null)
                    break;

                distances.Add(next.Value);
            }

            double time = Path.StartTime;

            foreach (double distance in distances)
            {
                if (result.Count > 0)
                    time = NextCircleTime(controlPointInfo, time);

                double progress = length > 0 ? Math.Min(1, distance / length) : 0;
                Vector2 position = Path.Position + Path.Path.PositionAt(progress);

                // wiggle only moves circles sideways, so the spacing along the path (and with it the speed) stays as the densities define it.
                double wiggle = valueAt(stops, distance + 0.01, s => s.Wiggle);

                if (wiggle != 0 && length > 0)
                {
                    double amplitude = baseSpacing * valueAt(stops, distance + 0.01, s => s.Density) * wiggle * 2 * (result.Count % 2 == 0 ? 1 : -1);
                    Vector2 direction = Path.Path.PositionAt(Math.Min(1, progress + 0.001)) - Path.Path.PositionAt(Math.Max(0, progress - 0.001));

                    if (direction.LengthSquared > 0)
                        position += direction.Normalized().PerpendicularLeft * (float)amplitude;
                }

                result.Add((time, position));
            }

            return result;
        }

        /// <summary>
        /// The time of the circle following the one at <paramref name="time"/>.
        /// </summary>
        internal double NextCircleTime(ControlPointInfo controlPointInfo, double time) => time + controlPointInfo.TimingPointAt(time).BeatLength / Math.Max(1, BeatDivisor);

        /// <summary>
        /// Finds the first distance along the path after <paramref name="from"/> whose straight distance to the position at <paramref name="from"/> is <paramref name="spacing"/>,
        /// as distance snapping measures straight distances rather than distances along the path.
        /// </summary>
        /// <returns>The distance, or <c>null</c> if the rest of the path is too short.</returns>
        private double? nextDistance(double from, double spacing, double length, double[] anchors)
        {
            if (spacing <= 0 || length <= 0)
                return null;

            Vector2 origin = positionAt(from);
            double step = Math.Min(spacing / 8, 2);
            double low = from;

            while (true)
            {
                double high = Math.Min(low + step, length);

                if (Vector2.Distance(positionAt(high), origin) >= spacing)
                {
                    // a circle which lies on an anchor (e.g. after snapping the anchor onto it) stays there.
                    // without this, floating point inaccuracies could put the anchor slightly too close, and behind a sharp corner the distance only grows again much further along the path.
                    foreach (double anchor in anchors)
                    {
                        // only anchors at the spacing itself, as the steps would otherwise snap circles up to a step away depending on where the path starts (e.g. after cutting).
                        if (anchor > from + 0.01 && anchor < high && Math.Abs(Vector2.Distance(positionAt(anchor), origin) - spacing) <= 0.05)
                            return anchor;
                    }

                    for (int i = 0; i < 30; i++)
                    {
                        double mid = (low + high) / 2;

                        if (Vector2.Distance(positionAt(mid), origin) >= spacing)
                            high = mid;
                        else
                            low = mid;
                    }

                    return high;
                }

                if (high >= length)
                {
                    // floating point inaccuracies would otherwise drop a circle which lies exactly on the end of the path (e.g. of a cut part).
                    return Vector2.Distance(positionAt(length), origin) >= spacing - 0.05 ? length : null;
                }

                low = high;
            }

            Vector2 positionAt(double distance) => Path.Path.PositionAt(distance / length);
        }

        /// <summary>
        /// The distance of <paramref name="position"/> to the path.
        /// </summary>
        internal float DistanceToPath(Vector2 position)
        {
            var vertices = new List<Vector2>();
            Path.Path.GetPathToProgress(vertices, 0, 1);

            Vector2 local = position - Path.Position;

            if (vertices.Count == 0)
                return Vector2.Distance(local, Vector2.Zero);

            float min = Vector2.Distance(local, vertices[0]);

            for (int i = 1; i < vertices.Count; i++)
            {
                Vector2 a = vertices[i - 1];
                Vector2 ab = vertices[i] - a;
                float t = ab.LengthSquared > 0 ? Math.Clamp(Vector2.Dot(local - a, ab) / ab.LengthSquared, 0, 1) : 0;

                min = Math.Min(min, Vector2.Distance(local, a + ab * t));
            }

            return min;
        }

        /// <summary>
        /// Returns the distance along the path of every anchor which carries a density.
        /// </summary>
        public List<(PathControlPoint Point, double Distance)> GetDensityAnchors()
        {
            var points = Path.Path.ControlPoints;
            var anchors = points.Where(HasDensity).ToList();
            double[] segmentEnds = Path.Path.GetSegmentEnds().ToArray();
            double length = Path.Path.Distance;

            var result = new List<(PathControlPoint, double)>();

            for (int i = 0; i < anchors.Count; i++)
                result.Add((anchors[i], i == 0 ? 0 : segmentEnds.ElementAtOrDefault(i - 1) * length));

            return result;
        }

        private readonly record struct DensityStop(double Distance, double Density, bool Accelerates, double Curve, double Wiggle, double RangeFrom, double RangeTo);

        private List<DensityStop> getDensityStops(double length)
            => GetDensityAnchors().Select(a =>
            {
                var (rangeFrom, rangeTo) = curveRanges.GetValueOrDefault(a.Point, (0, 1));
                return new DensityStop(Math.Min(a.Distance, length), GetDensity(a.Point), GetAccelerates(a.Point), GetCurve(a.Point), GetWiggle(a.Point), rangeFrom, rangeTo);
            }).ToList();

        /// <summary>
        /// The density or wiggle (as picked by <paramref name="value"/>) at <paramref name="distance"/> along the path.
        /// </summary>
        private static double valueAt(List<DensityStop> stops, double distance, Func<DensityStop, double> value)
        {
            if (stops.Count == 0)
                return value(new DensityStop(0, 1, false, 0, 0, 0, 1));

            if (distance <= stops[0].Distance)
                return value(stops[0]);

            for (int i = 1; i < stops.Count; i++)
            {
                if (distance >= stops[i].Distance && i < stops.Count - 1)
                    continue;

                var from = stops[i - 1];
                var to = stops[i];

                // segments keep the values of the anchor which starts them, unless they accelerate towards the next one.
                if (!from.Accelerates)
                    return value(from);

                if (to.Distance - from.Distance <= 0)
                    return value(to);

                double t = (Math.Min(distance, to.Distance) - from.Distance) / (to.Distance - from.Distance);
                double exponent = 1 + Math.Abs(from.Curve) * 2;
                double shape(double x) => from.Curve >= 0 ? Math.Pow(x, exponent) : 1 - Math.Pow(1 - x, exponent);

                // a section cut out of a longer one follows only its part of the curve, rescaled to its own start and end values.
                double shapeFrom = shape(from.RangeFrom);
                double shapeTo = shape(from.RangeTo);

                t = shapeTo - shapeFrom > 1e-9 ? (shape(from.RangeFrom + (from.RangeTo - from.RangeFrom) * t) - shapeFrom) / (shapeTo - shapeFrom) : t;

                return value(from) + (value(to) - value(from)) * t;
            }

            return value(stops[^1]);
        }

        #region Serialisation

        /// <summary>
        /// Serialises the stream to a line of the <c>[SlopStreams]</c> section.
        /// Format: <c>x,y,startTime,divisor,points,densities,version</c>, where <c>points</c> are <c>type:x:y</c> relative to the start position, separated by <c>|</c>,
        /// and <c>densities</c> are the densities of the respective points, separated by <c>|</c> and empty for points without a density.
        /// A density followed by <c>~</c> accelerates towards the next one, optionally followed by its curve and by <c>r</c> and the covered range of the curve (<c>from:to</c>), and then optionally by <c>w</c> and the wiggle.
        /// Optionally followed by <c>,trimStart,trimEnd</c> and <c>,S</c> if the last position is taken by an <see cref="EndSlider"/>.
        /// Lines without a version (written before segments had constant densities) accelerate between all anchors.
        /// </summary>
        public string Serialise()
        {
            var points = Path.Path.ControlPoints;

            string pointsString = string.Join('|', points.Select(p => $"{serialiseType(p.Type)}:{format(p.Position.X)}:{format(p.Position.Y)}"));
            string densitiesString = string.Join('|', points.Select(p => HasDensity(p) ? serialiseDensity(p) : string.Empty));

            string line = string.Join(',', format(Path.Position.X), format(Path.Position.Y), format(Path.StartTime), BeatDivisor.ToString(CultureInfo.InvariantCulture), pointsString, densitiesString, format_version);

            if (TrimStart != 0 || TrimEnd != 0 || EndSlider != null)
                line += FormattableString.Invariant($",{TrimStart},{TrimEnd}");

            if (EndSlider != null)
                line += ",S";

            return line;
        }

        private string serialiseDensity(PathControlPoint point)
        {
            string result = format(GetDensity(point));

            if (GetAccelerates(point))
            {
                result += "~" + (GetCurve(point) != 0 ? format(GetCurve(point)) : string.Empty);

                if (curveRanges.TryGetValue(point, out var range))
                    result += "r" + format(range.From) + ":" + format(range.To);
            }

            if (wiggles.TryGetValue(point, out double wiggle))
                result += "w" + format(wiggle);

            return result;
        }

        /// <summary>
        /// Creates an independent copy of the stream, without its circles.
        /// </summary>
        public EditorStream? Clone() => Parse(Serialise());

        /// <summary>
        /// Parses a line of the <c>[SlopStreams]</c> section. Returns <c>null</c> if the line is invalid.
        /// </summary>
        public static EditorStream? Parse(string line)
        {
            try
            {
                string[] parts = line.Split(',');

                if (parts.Length < 6)
                    return null;

                var stream = new EditorStream { BeatDivisor = Math.Max(1, int.Parse(parts[3], CultureInfo.InvariantCulture)) };

                stream.Path.Position = new Vector2(parseFloat(parts[0]), parseFloat(parts[1]));
                stream.Path.StartTime = double.Parse(parts[2], CultureInfo.InvariantCulture);

                string[] points = parts[4].Split('|');
                string[] pointDensities = parts[5].Split('|');
                bool legacy = parts.Length < 7;

                if (parts.Length >= 9)
                {
                    stream.TrimStart = Math.Max(0, int.Parse(parts[7], CultureInfo.InvariantCulture));
                    stream.TrimEnd = Math.Max(0, int.Parse(parts[8], CultureInfo.InvariantCulture));
                }

                stream.ExpectsEndSlider = parts.Length >= 10 && parts[9] == "S";

                for (int i = 0; i < points.Length; i++)
                {
                    string[] pointParts = points[i].Split(':');

                    if (pointParts.Length < 3)
                        return null;

                    var point = new PathControlPoint(new Vector2(parseFloat(pointParts[1]), parseFloat(pointParts[2])), parseType(pointParts[0]));
                    stream.Path.Path.ControlPoints.Add(point);

                    if (i < pointDensities.Length && pointDensities[i].Length > 0)
                    {
                        string[] wiggleParts = pointDensities[i].Split('w');
                        string[] curveParts = wiggleParts[0].Split('~');

                        // stored directly, as the densities of cut parts are not rounded.
                        stream.densities[point] = Math.Clamp(double.Parse(curveParts[0], CultureInfo.InvariantCulture), MIN_DENSITY, MAX_DENSITY);
                        stream.SetAccelerates(point, legacy || curveParts.Length > 1);

                        if (curveParts.Length > 1)
                        {
                            string[] rangeParts = curveParts[1].Split('r');

                            if (rangeParts[0].Length > 0)
                                stream.SetCurve(point, double.Parse(rangeParts[0], CultureInfo.InvariantCulture));

                            if (rangeParts.Length > 1)
                            {
                                string[] range = rangeParts[1].Split(':');

                                if (range.Length == 2)
                                    stream.curveRanges[point] = (Math.Clamp(double.Parse(range[0], CultureInfo.InvariantCulture), 0, 1),
                                        Math.Clamp(double.Parse(range[1], CultureInfo.InvariantCulture), 0, 1));
                            }
                        }

                        // stored directly, as the anchors before this one still inherit their wiggles from their own predecessors.
                        if (wiggleParts.Length > 1)
                            stream.wiggles[point] = Math.Clamp(double.Parse(wiggleParts[1], CultureInfo.InvariantCulture), -1, 1);
                    }
                }

                if (stream.Path.Path.ControlPoints.Count < 2)
                    return null;

                // the first anchor always needs a type.
                stream.Path.Path.ControlPoints[0].Type ??= PathType.LINEAR;

                return stream;
            }
            catch (FormatException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        private const string format_version = "2";

        private static string format(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

        private static float parseFloat(string value) => float.Parse(value, CultureInfo.InvariantCulture);

        private static string serialiseType(PathType? type)
        {
            if (type == null)
                return string.Empty;

            switch (type.Value.Type)
            {
                case SplineType.Linear:
                    return "L";

                case SplineType.PerfectCurve:
                    return "P";

                case SplineType.Catmull:
                    return "C";

                case SplineType.BSpline:
                    return type.Value.Degree == null ? "B" : $"B{type.Value.Degree.Value.ToString(CultureInfo.InvariantCulture)}";

                default:
                    return "B";
            }
        }

        private static PathType? parseType(string value)
        {
            switch (value)
            {
                case "":
                    return null;

                case "L":
                    return PathType.LINEAR;

                case "P":
                    return PathType.PERFECT_CURVE;

                case "C":
                    return PathType.CATMULL;

                case "B":
                    return PathType.BEZIER;

                default:
                    if (value.StartsWith('B') && int.TryParse(value.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int degree))
                        return PathType.BSpline(degree);

                    return PathType.BEZIER;
            }
        }

        #endregion
    }
}
