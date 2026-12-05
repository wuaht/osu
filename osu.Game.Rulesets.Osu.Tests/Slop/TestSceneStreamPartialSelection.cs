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
                points.Add(new PathControlPoint(Vector2.Zero, PathType.LINEAR));
                points.Add(new PathControlPoint(new Vector2(150, 0), PathType.LINEAR));
                points.Add(new PathControlPoint(new Vector2(300, 0)));

                // two sections, so that the A/D hotkeys have to pick the hovered one.
                stream.SetDensity(points[0], 1.5);
                stream.SetDensity(points[1], 1);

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

            dragBoxOverFirstCircles(4);

            AddStep("remember circles", () =>
            {
                moved = stream.Circles.Take(4).ToArray();
                rest = stream.Circles.Skip(4).ToArray();
            });

            AddStep("drag second circle down", () =>
            {
                InputManager.MoveMouseTo(toScreen(moved[1].Position));
                InputManager.PressButton(MouseButton.Left);
            });
            AddStep("move", () => InputManager.MoveMouseTo(toScreen(moved[1].Position + new Vector2(0, 80))));
            AddStep("release", () => InputManager.ReleaseButton(MouseButton.Left));

            AddUntilStep("circles moved", () => moved.All(c => c.Position.Y > stream_y + 40));
            AddAssert("rest stayed", () => rest.All(c => c.Position.Y == stream_y));
            AddAssert("two streams", () => manager.Streams.Count, () => Is.EqualTo(2));
            AddAssert("moved part is a stream", () => manager.GetStream(moved[0])?.Circles, () => Is.EqualTo(moved));
            AddAssert("rest is a stream", () => manager.GetStream(rest[0])?.Circles, () => Is.EqualTo(rest));
        }

        [Test]
        public void TestHoverHotkeys()
        {
            PathControlPoint first = null!;
            PathControlPoint second = null!;

            AddStep("select stream", () =>
            {
                first = stream.Path.Path.ControlPoints[0];
                second = stream.Path.Path.ControlPoints[1];
                EditorBeatmap.SelectedHitObjects.AddRange(stream.Circles);
            });
            AddUntilStep("stream selected", () => manager.SelectedStream.Value, () => Is.SameAs(stream));

            AddStep("hover first section", () => InputManager.MoveMouseTo(toScreen(new Vector2(110, stream_y + 10))));
            AddStep("press A", () => InputManager.Key(Key.A));
            AddAssert("first section gradual", () => stream.GetAccelerates(first));
            AddAssert("second section not gradual", () => !stream.GetAccelerates(second));

            AddStep("hover second section", () => InputManager.MoveMouseTo(toScreen(new Vector2(280, stream_y + 10))));
            AddStep("hold D and scroll", () =>
            {
                InputManager.PressKey(Key.D);
                InputManager.ScrollVerticalBy(1);
                InputManager.ReleaseKey(Key.D);
            });
            AddAssert("second section wiggles", () => stream.GetWiggle(second), () => Is.EqualTo(0.1).Within(0.001));
            AddAssert("first section does not wiggle", () => stream.GetWiggle(first), () => Is.EqualTo(0));

            AddStep("undo", () => Editor.Undo());
            AddAssert("wiggle undone", () => manager.Streams.Single().GetWiggle(manager.Streams.Single().Path.Path.ControlPoints[1]), () => Is.EqualTo(0));
        }

        private void dragBoxOverFirstCircles(int count)
        {
            AddStep("start drag above stream", () =>
            {
                InputManager.MoveMouseTo(toScreen(stream.Circles[0].Position + new Vector2(-40, -60)));
                InputManager.PressButton(MouseButton.Left);
            });
            AddStep("drag past circle " + count, () =>
            {
                var between = (stream.Circles[count - 1].Position + stream.Circles[count].Position) / 2;
                InputManager.MoveMouseTo(toScreen(new Vector2(between.X, stream_y + 60)));
            });
            AddStep("release", () => InputManager.ReleaseButton(MouseButton.Left));
        }

        private Vector2 toScreen(Vector2 playfieldPosition) => Editor.ChildrenOfType<OsuPlayfield>().First().ToScreenSpace(playfieldPosition);
    }
}
