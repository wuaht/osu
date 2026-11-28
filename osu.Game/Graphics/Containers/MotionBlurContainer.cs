// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Layout;
using osu.Game.Configuration;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Graphics.Containers
{
    /// <summary>
    /// Blends the frames of the recent past together, like resampled high frame rate recordings.
    /// The content is only drawn to framebuffers while <see cref="OsuSetting.SlopMotionBlur"/> is enabled.
    /// </summary>
    public partial class MotionBlurContainer : Container
    {
        private readonly Container content = new Container { RelativeSizeAxes = Axes.Both };

        protected override Container<Drawable> Content => content;

        private readonly Bindable<bool> enabled = new Bindable<bool>();

        private FrameBlendingContainer? blendingContainer;

        public MotionBlurContainer()
        {
            AddInternal(content);
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            config.BindWith(OsuSetting.SlopMotionBlur, enabled);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            enabled.BindValueChanged(e => setActive(e.NewValue), true);
        }

        private void setActive(bool active)
        {
            if (active == (blendingContainer != null))
                return;

            if (active)
            {
                RemoveInternal(content, false);
                AddInternal(blendingContainer = new FrameBlendingContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    Child = content,
                });
            }
            else
            {
                blendingContainer!.Remove(content, false);
                RemoveInternal(blendingContainer, true);
                blendingContainer = null;

                AddInternal(content);
            }
        }

        private partial class FrameBlendingContainer : Container, IBufferedDrawable
        {
            /// <summary>
            /// The duration of past frames which are blended together, matching a 60 fps recording.
            /// </summary>
            private const double shutter_duration = 1000.0 / 60;

            /// <summary>
            /// The maximum amount of past frames which are kept, spread evenly over <see cref="shutter_duration"/>.
            /// </summary>
            private const int max_samples = 10;

            public IShader TextureShader { get; private set; } = null!;

            public Color4 BackgroundColour => Color4.Black;

            public Vector2 FrameBufferScale => Vector2.One;

            public DrawColourInfo? FrameBufferDrawColour => base.DrawColourInfo;

            // Children should not receive the true colour to avoid colour doubling when the frame buffers are drawn.
            public override DrawColourInfo DrawColourInfo
            {
                get
                {
                    var blending = Blending;
                    blending.ApplyDefaultToInherited();

                    return new DrawColourInfo(Color4.White, blending);
                }
            }

            private readonly SharedData sharedData = new SharedData();

            private long updateVersion;

            [BackgroundDependencyLoader]
            private void load(ShaderManager shaders)
            {
                TextureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            }

            protected override void Update()
            {
                base.Update();

                // A new frame has to be captured every frame.
                Invalidate(Invalidation.DrawNode);
            }

            protected override bool OnInvalidate(Invalidation invalidation, InvalidationSource source)
            {
                bool result = base.OnInvalidate(invalidation, source);

                if ((invalidation & Invalidation.DrawNode) > 0)
                {
                    ++updateVersion;
                    result = true;
                }

                return result;
            }

            protected override RectangleF ComputeChildMaskingBounds() => ScreenSpaceDrawQuad.AABBFloat; // Make sure children never get masked away

            protected override DrawNode CreateDrawNode() => new FrameBlendingDrawNode(this, sharedData);

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                sharedData.Dispose();
            }

            private class SharedData : BufferedDrawNodeSharedData
            {
                /// <summary>
                /// Past frames, used as a ring buffer.
                /// </summary>
                public readonly IFrameBuffer?[] Samples = new IFrameBuffer?[max_samples];

                /// <summary>
                /// The time at which each of <see cref="Samples"/> was captured, or null if it holds no valid frame.
                /// </summary>
                public readonly double?[] SampleTimes = new double?[max_samples];

                public int NextSample;
                public double LastCaptureTime = double.MinValue;
                public Vector2 SampleSize;

                public SharedData()
                    : base(clipToRootNode: true)
                {
                }

                protected override void Dispose(bool isDisposing)
                {
                    base.Dispose(isDisposing);

                    foreach (var sample in Samples)
                        sample?.Dispose();
                }
            }

            private class FrameBlendingDrawNode : BufferedDrawNode, ICompositeDrawNode
            {
                protected new SharedData SharedData => (SharedData)base.SharedData;

                protected new CompositeDrawableDrawNode Child => (CompositeDrawableDrawNode)base.Child;

                private long updateVersion;
                private double time;

                public FrameBlendingDrawNode(FrameBlendingContainer source, SharedData sharedData)
                    : base(source, new CompositeDrawableDrawNode(source), sharedData)
                {
                }

                public override void ApplyState()
                {
                    base.ApplyState();

                    var source = (FrameBlendingContainer)Source;

                    updateVersion = source.updateVersion;
                    time = source.Time.Current;
                }

                protected override long GetDrawVersion() => updateVersion;

                protected override void PopulateContents(IRenderer renderer)
                {
                    base.PopulateContents(renderer);

                    var data = SharedData;
                    var size = SharedData.MainBuffer.Size;

                    // Frames of a different size can't be blended with the current one.
                    if (data.SampleSize != size)
                    {
                        data.SampleSize = size;
                        data.LastCaptureTime = double.MinValue;
                        data.SampleTimes.AsSpan().Clear();
                    }

                    // Clock rewinds (e.g. a new game clock) would otherwise keep stale frames forever.
                    if (time < data.LastCaptureTime)
                    {
                        data.LastCaptureTime = double.MinValue;
                        data.SampleTimes.AsSpan().Clear();
                    }

                    if (time - data.LastCaptureTime < shutter_duration / max_samples)
                        return;

                    int index = data.NextSample;
                    data.NextSample = (index + 1) % max_samples;

                    var sample = data.Samples[index] ??= renderer.CreateFrameBuffer();

                    renderer.PushScissorState(false);
                    renderer.SetBlend(BlendingParameters.None);
                    BindTextureShader(renderer);

                    using (BindFrameBuffer(sample))
                        renderer.DrawFrameBuffer(data.MainBuffer, new RectangleF(0, 0, data.MainBuffer.Texture.Width, data.MainBuffer.Texture.Height), Color4.White);

                    UnbindTextureShader(renderer);
                    renderer.PopScissorState();

                    data.SampleTimes[index] = time;
                    data.LastCaptureTime = time;
                }

                protected override void DrawContents(IRenderer renderer)
                {
                    var data = SharedData;

                    renderer.SetBlend(DrawColourInfo.Blending);

                    // A running average: the n-th frame is drawn with 1/n opacity over the average of the previous ones.
                    int count = 0;

                    for (int i = 0; i < max_samples; i++)
                    {
                        // oldest first.
                        int index = (data.NextSample + i) % max_samples;
                        double? sampleTime = data.SampleTimes[index];

                        // the current frame is drawn from the main buffer below.
                        if (sampleTime == null || sampleTime >= time || time - sampleTime >= shutter_duration)
                            continue;

                        drawFrame(renderer, data.Samples[index]!, ++count);
                    }

                    drawFrame(renderer, data.MainBuffer, ++count);
                }

                private void drawFrame(IRenderer renderer, IFrameBuffer frameBuffer, int n)
                    => renderer.DrawFrameBuffer(frameBuffer, DrawRectangle, DrawColourInfo.Colour.MultiplyAlpha(1f / n));

                public List<DrawNode>? Children
                {
                    get => Child.Children;
                    set => Child.Children = value;
                }

                public bool AddChildDrawNodes => RequiresRedraw;
            }
        }
    }
}
