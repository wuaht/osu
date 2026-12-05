// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.Audio;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Osu.Edit.Streams;
using osu.Game.Rulesets.Osu.Objects;
using osu.Game.Rulesets.Osu.Tests.Editor;
using osu.Game.Rulesets.Osu.UI;
using osu.Game.Tests.Beatmaps;
using osuTK;
using osuTK.Input;

namespace osu.Game.Rulesets.Osu.Tests.Slop
{
    [Category("slop")]
    public partial class TestSceneStreamPartialSelection : TestSceneOsuEditor
    {
        private const float stream_y = 192;

        protected override IBeatmap CreateBeatmap(RulesetInfo ruleset) => new TestBeatmap(ruleset);

        private EditorStreamManager manager => Editor.ChildrenOfType<EditorStreamManager>().Single();

        private EditorStream stream = null!;
        private int circleCount;

        public override void SetUpSteps()
        {
            base.SetUpSteps();

            AddStep("add stream", () =>
            {
                EditorBeatmap.Clear();

                stream = new EditorStream { BeatDivisor = 4 };
                stream.Path.StartTime = 1000;
                stream.Path.Position = new Vector2(50, stream_y);

                var points = stream.Path.Path.ControlPoints;
                points.Add(new PathControlPoint(Vector2.Zero, PathType.BEZIER));
                points.Add(new PathControlPoint(new Vector2(75, -60)));
                points.Add(new PathControlPoint(new Vector2(150, 0), PathType.BEZIER));
                points.Add(new PathControlPoint(new Vector2(225, 60)));
                points.Add(new PathControlPoint(new Vector2(300, 0)));

                // two sections, so that the A/D hotkeys have to pick the hovered one.
                stream.SetDensity(points[0], 1.5);
                stream.SetDensity(points[2], 1);

                // a curved gradual section, which can't be cut into parts that stay in place without following only part of its curve.
                stream.SetAccelerates(points[0], true);
                stream.SetCurve(points[0], 0.6);

                manager.Add(stream, new[] { new HitSampleInfo(HitSampleInfo.HIT_NORMAL) }, false);
                circleCount = stream.Circles.Count;
            });

            AddAssert("stream has circles", () => circleCount, () => Is.GreaterThan(6));
            AddStep("seek to stream", () => EditorClock.Seek(1000));
        }

        [Test]
        public void TestDragBoxSelectsOnlyInnerCircles()
        {
            dragBoxOverFirstCircles(4);

            AddAssert("only inner circles selected", () => EditorBeatmap.SelectedHitObjects, () => Is.EquivalentTo(stream.Circles.Take(4)));
        }

        [Test]
        public void TestMovingInnerCirclesCutsThemOut()
        {
            HitCircle[] moved = null!;
            HitCircle[] rest = null!;
            Vector2[] restPositions = null!;

            dragBoxOverFirstCircles(4);

            AddStep("remember circles", () =>
            {
                moved = stream.Circles.Take(4).ToArray();
                rest = stream.Circles.Skip(4).ToArray();
                restPositions = rest.Select(c => c.Position).ToArray();
            });

            AddStep("drag second circle down", () =>
            {
                InputManager.MoveMouseTo(toScreen(moved[1].Position));
                InputManager.PressButton(MouseButton.Left);
            });
            AddStep("move", () => InputManager.MoveMouseTo(toScreen(moved[1].Position + new Vector2(0, 80))));
            AddStep("release", () => InputManager.ReleaseButton(MouseButton.Left));

            AddUntilStep("circles moved", () => moved.All(c => c.Position.Y > stream_y + 20));
            AddAssert("rest stayed", () => rest.Select(c => c.Position), () => Is.EqualTo(restPositions));
            AddAssert("two streams", () => manager.Streams.Count, () => Is.EqualTo(2));
            AddAssert("moved part is a stream", () => manager.GetStream(moved[0])?.Circles, () => Is.EqualTo(moved));
            AddAssert("rest is a stream", () => manager.GetStream(rest[0])?.Circles, () => Is.EqualTo(rest));
            AddAssert("parts only cover their circles", () => manager.Streams.All(s => s.TrimStart == 0 && s.TrimEnd == 0
                                                                                      && Vector2.Distance(s.Path.Position, s.Circles[0].Position) < 1
                                                                                      && Vector2.Distance(s.Path.Position + s.Path.Path.ControlPoints[^1].Position, s.Circles[^1].Position) < 1));
        }

        [Test]
        public void TestHoverHotkeys()
        {
            PathControlPoint first = null!;
            PathControlPoint second = null!;

            AddStep("select stream", () =>
            {
                first = stream.Path.Path.ControlPoints[0];
                second = stream.Path.Path.ControlPoints[2];
                EditorBeatmap.SelectedHitObjects.AddRange(stream.Circles);
            });
            AddUntilStep("stream selected", () => manager.SelectedStream.Value, () => Is.SameAs(stream));

            AddStep("hover first section", () => InputManager.MoveMouseTo(toScreen(pathPosition(0.25f))));
            AddStep("press A", () => InputManager.Key(Key.A));
            AddAssert("first section not gradual", () => !stream.GetAccelerates(first));
            AddAssert("second section not changed", () => !stream.GetAccelerates(second));

            AddStep("hover second section", () => InputManager.MoveMouseTo(toScreen(pathPosition(0.9f))));
            AddStep("hold D and scroll", () =>
            {
                InputManager.PressKey(Key.D);
                InputManager.ScrollVerticalBy(1);
                InputManager.ReleaseKey(Key.D);
            });
            AddAssert("second section wiggles", () => stream.GetWiggle(second), () => Is.EqualTo(0.1).Within(0.001));
            AddAssert("first section does not wiggle", () => stream.GetWiggle(first), () => Is.EqualTo(0));

            AddStep("undo", () => Editor.Undo());
            AddAssert("wiggle undone", () => manager.Streams.Single().GetWiggle(manager.Streams.Single().Path.Path.ControlPoints[2]), () => Is.EqualTo(0));
        }

        [Test]
        public void TestTrimmedStreamBecomesPartOnLoad()
        {
            Vector2[] positions = null!;

            AddStep("add trimmed stream", () =>
            {
                var trimmed = stream.Clone()!;
                trimmed.Path.StartTime = 5000;
                trimmed.TrimStart = 2;
                trimmed.TrimEnd = 3;
                manager.Add(trimmed, new[] { new HitSampleInfo(HitSampleInfo.HIT_NORMAL) }, false);
                positions = trimmed.Circles.Select(c => c.Position).ToArray();
            });
            AddAssert("circles hidden", () => positions.Length, () => Is.EqualTo(circleCount - 5));

            AddStep("undo", () => Editor.Undo());
            AddStep("redo", () => Editor.Redo());

            AddAssert("part has no trims", () => manager.Streams.All(s => s.TrimStart == 0 && s.TrimEnd == 0));
            AddAssert("part kept its circles", () => manager.Streams.Single(s => s.Path.StartTime > 4000).Circles.Select(c => c.Position),
                () => Is.EqualTo(positions).Using<Vector2>((a, b) => Vector2.Distance(a, b) < 1));
        }

        private void dragBoxOverFirstCircles(int count)
        {
            AddStep("start drag above stream", () =>
            {
                InputManager.MoveMouseTo(toScreen(stream.Circles[0].Position + new Vector2(-40, -100)));
                InputManager.PressButton(MouseButton.Left);
            });
            AddStep("drag past circle " + count, () =>
            {
                var between = (stream.Circles[count - 1].Position + stream.Circles[count].Position) / 2;
                InputManager.MoveMouseTo(toScreen(new Vector2(between.X, stream_y + 80)));
            });
            AddStep("release", () => InputManager.ReleaseButton(MouseButton.Left));
        }

        private Vector2 pathPosition(float progress) => stream.Path.Position + stream.Path.Path.PositionAt(progress);

        private Vector2 toScreen(Vector2 playfieldPosition) => Editor.ChildrenOfType<OsuPlayfield>().First().ToScreenSpace(playfieldPosition);
    }
}
