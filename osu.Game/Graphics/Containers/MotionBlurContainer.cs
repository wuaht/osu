// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Shaders.Types;
using osu.Framework.Graphics.Textures;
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

            /// <summary>
            /// The maximum amount of frames which are interpolated between two captured ones.
            /// </summary>
            private const int max_interpolated_frames = 32;

            /// <summary>
            /// The cost of the flow search per luma texel of motion, such that featureless areas stay still.
            /// </summary>
            private const float flow_zero_bias = 0.01f;

            /// <summary>
            /// The radius of the flow dilation in flow texels (8 pixels each), covering the largest motion which can be stored.
            /// </summary>
            private const int dilate_radius = 8;

            /// <summary>
            /// The smallest difference in motion (in pixels) at which a pixel is considered to move differently.
            /// </summary>
            private const float smear_min_tolerance = 4;

            public IShader TextureShader { get; private set; } = null!;

            private IShader lumaShader = null!;
            private IShader flowShader = null!;
            private IShader dilateShader = null!;
            private IShader smearShader = null!;

            private readonly Bindable<int> virtualFrameRate = new Bindable<int>();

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
            private void load(ShaderManager shaders, OsuConfigManager config)
            {
                TextureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                lumaShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, @"MotionBlurLuma");
                flowShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, @"MotionBlurFlow");
                dilateShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, @"MotionBlurDilate");
                smearShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, @"MotionBlurSmear");

                config.BindWith(OsuSetting.SlopMotionBlurVirtualFrameRate, virtualFrameRate);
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

                /// <summary>
                /// The last captured frame before interpolation, and the time at which it was captured.
                /// </summary>
                public IFrameBuffer? Previous;

                public double? PreviousTime;

                /// <summary>
                /// The luma of the last two captured frames at 1/4 resolution, the latest one at <see cref="CurrentLuma"/>.
                /// </summary>
                public readonly IFrameBuffer?[] Luma = new IFrameBuffer?[2];

                public int CurrentLuma;

                /// <summary>
                /// The motion between the last two captured frames at 1/16 resolution.
                /// </summary>
                public IFrameBuffer? CoarseFlow;

                /// <summary>
                /// The motion between the last two captured frames at 1/8 resolution, and its dilated form.
                /// </summary>
                public IFrameBuffer? Flow, DilatedFlowTemp, DilatedFlow;

                public SharedData()
                    : base(clipToRootNode: true)
                {
                }

                public void Reset()
                {
                    LastCaptureTime = double.MinValue;
                    PreviousTime = null;
                    SampleTimes.AsSpan().Clear();
                }

                protected override void Dispose(bool isDisposing)
                {
                    base.Dispose(isDisposing);

                    foreach (var sample in Samples)
                        sample?.Dispose();

                    foreach (var luma in Luma)
                        luma?.Dispose();

                    Previous?.Dispose();
                    CoarseFlow?.Dispose();
                    Flow?.Dispose();
                    DilatedFlowTemp?.Dispose();
                    DilatedFlow?.Dispose();
                }
            }

            private class FrameBlendingDrawNode : BufferedDrawNode, ICompositeDrawNode
            {
                protected new SharedData SharedData => (SharedData)base.SharedData;

                protected new CompositeDrawableDrawNode Child => (CompositeDrawableDrawNode)base.Child;

                private long updateVersion;
                private double time;
                private int virtualFrameRate;

                private IShader lumaShader = null!;
                private IShader flowShader = null!;
                private IShader dilateShader = null!;
                private IShader smearShader = null!;

                private IUniformBuffer<LumaParameters>? lumaParameters;
                private IUniformBuffer<FlowParameters>? coarseFlowParameters;
                private IUniformBuffer<FlowParameters>? flowParameters;
                private IUniformBuffer<DilateParameters>? dilateHorizontalParameters;
                private IUniformBuffer<DilateParameters>? dilateVerticalParameters;
                private IUniformBuffer<SmearParameters>? smearParameters;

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
                    virtualFrameRate = source.virtualFrameRate.Value;

                    lumaShader = source.lumaShader;
                    flowShader = source.flowShader;
                    dilateShader = source.dilateShader;
                    smearShader = source.smearShader;
                }

                protected override long GetDrawVersion() => updateVersion;

                protected override void PopulateContents(IRenderer renderer)
                {
                    base.PopulateContents(renderer);

                    var data = SharedData;
                    var main = data.MainBuffer;

                    // Frames of a different size can't be blended with the current one.
                    if (data.SampleSize != main.Size)
                    {
                        data.SampleSize = main.Size;
                        data.Reset();
                    }

                    // Clock rewinds (e.g. a new game clock) would otherwise keep stale frames forever.
                    if (time < data.LastCaptureTime)
                        data.Reset();

                    if (time - data.LastCaptureTime < shutter_duration / max_samples)
                        return;

                    int index = data.NextSample;
                    data.NextSample = (index + 1) % max_samples;

                    var sample = data.Samples[index] ??= renderer.CreateFrameBuffer();

                    renderer.PushScissorState(false);
                    renderer.SetBlend(BlendingParameters.None);

                    if (virtualFrameRate > 0)
                        interpolate(renderer, sample);
                    else
                    {
                        data.PreviousTime = null;
                        copy(renderer, main, sample);
                    }

                    renderer.PopScissorState();

                    data.SampleTimes[index] = time;
                    data.LastCaptureTime = time;
                }

                /// <summary>
                /// Stores the average of the frames interpolated between the last captured frame and the current one into <paramref name="target"/>,
                /// using the motion of the screen contents between both.
                /// </summary>
                private void interpolate(IRenderer renderer, IFrameBuffer target)
                {
                    var data = SharedData;
                    var main = data.MainBuffer;

                    bool hasPrevious = data.PreviousTime == data.LastCaptureTime;
                    int frames = (int)Math.Clamp(Math.Round(virtualFrameRate * (time - data.LastCaptureTime) / 1000), 1, max_interpolated_frames);

                    data.CurrentLuma = 1 - data.CurrentLuma;
                    var currentLuma = data.Luma[data.CurrentLuma] ??= renderer.CreateFrameBuffer();
                    var previousLuma = data.Luma[1 - data.CurrentLuma];

                    lumaParameters ??= renderer.CreateUniformBuffer<LumaParameters>();
                    lumaParameters.Data = new LumaParameters { TexelSize = Vector2.Divide(Vector2.One, main.Size) };
                    lumaShader.BindUniformBlock(@"m_MotionBlurLumaParameters", lumaParameters);
                    pass(renderer, lumaShader, main, currentLuma);

                    if (hasPrevious && previousLuma != null && frames > 1)
                    {
                        var coarseFlow = data.CoarseFlow ??= renderer.CreateFrameBuffer(filteringMode: TextureFilteringMode.Nearest);
                        var flow = data.Flow ??= renderer.CreateFrameBuffer(filteringMode: TextureFilteringMode.Nearest);
                        var dilatedFlowTemp = data.DilatedFlowTemp ??= renderer.CreateFrameBuffer(filteringMode: TextureFilteringMode.Nearest);
                        var dilatedFlow = data.DilatedFlow ??= renderer.CreateFrameBuffer(filteringMode: TextureFilteringMode.Nearest);

                        Vector2 lumaTexel = Vector2.Divide(Vector2.One, GetFrameBufferSize(currentLuma));

                        coarseFlowParameters ??= renderer.CreateUniformBuffer<FlowParameters>();
                        coarseFlowParameters.Data = new FlowParameters { LumaTexel = lumaTexel, Coarse = true, ZeroBias = flow_zero_bias };
                        renderer.BindTexture(previousLuma.Texture, 1);
                        // unused by the coarse search, but has to be bound to something.
                        renderer.BindTexture(previousLuma.Texture, 2);
                        flowShader.BindUniformBlock(@"m_MotionBlurFlowParameters", coarseFlowParameters);
                        pass(renderer, flowShader, currentLuma, coarseFlow);

                        flowParameters ??= renderer.CreateUniformBuffer<FlowParameters>();
                        flowParameters.Data = new FlowParameters { LumaTexel = lumaTexel, Coarse = false, ZeroBias = flow_zero_bias };
                        renderer.BindTexture(previousLuma.Texture, 1);
                        renderer.BindTexture(coarseFlow.Texture, 2);
                        flowShader.BindUniformBlock(@"m_MotionBlurFlowParameters", flowParameters);
                        pass(renderer, flowShader, currentLuma, flow);

                        Vector2 flowTexel = Vector2.Divide(Vector2.One, GetFrameBufferSize(flow));

                        dilateHorizontalParameters ??= renderer.CreateUniformBuffer<DilateParameters>();
                        dilateHorizontalParameters.Data = new DilateParameters { Direction = new Vector2(flowTexel.X, 0), Radius = dilate_radius };
                        dilateShader.BindUniformBlock(@"m_MotionBlurDilateParameters", dilateHorizontalParameters);
                        pass(renderer, dilateShader, flow, dilatedFlowTemp);

                        dilateVerticalParameters ??= renderer.CreateUniformBuffer<DilateParameters>();
                        dilateVerticalParameters.Data = new DilateParameters { Direction = new Vector2(0, flowTexel.Y), Radius = dilate_radius };
                        dilateShader.BindUniformBlock(@"m_MotionBlurDilateParameters", dilateVerticalParameters);
                        pass(renderer, dilateShader, dilatedFlowTemp, dilatedFlow);

                        smearParameters ??= renderer.CreateUniformBuffer<SmearParameters>();
                        smearParameters.Data = new SmearParameters
                        {
                            TexelSize = Vector2.Divide(Vector2.One, main.Size),
                            Samples = frames,
                            MinTolerance = smear_min_tolerance,
                        };
                        renderer.BindTexture(data.Previous!.Texture, 1);
                        renderer.BindTexture(flow.Texture, 2);
                        renderer.BindTexture(dilatedFlow.Texture, 3);
                        smearShader.BindUniformBlock(@"m_MotionBlurSmearParameters", smearParameters);
                        pass(renderer, smearShader, main, target);
                    }
                    else
                        copy(renderer, main, target);

                    copy(renderer, main, data.Previous ??= renderer.CreateFrameBuffer());
                    data.PreviousTime = time;
                }

                private void copy(IRenderer renderer, IFrameBuffer source, IFrameBuffer target)
                {
                    BindTextureShader(renderer);
                    pass(renderer, null, source, target);
                    UnbindTextureShader(renderer);
                }

                /// <summary>
                /// Draws <paramref name="source"/> over the whole of <paramref name="target"/> using <paramref name="shader"/>, or the currently bound shader if null.
                /// </summary>
                private void pass(IRenderer renderer, IShader? shader, IFrameBuffer source, IFrameBuffer target)
                {
                    using (BindFrameBuffer(target))
                    {
                        renderer.PushViewport(new RectangleI(0, 0, (int)target.Size.X, (int)target.Size.Y));

                        shader?.Bind();
                        renderer.DrawFrameBuffer(source, new RectangleF(0, 0, target.Size.X, target.Size.Y), ColourInfo.SingleColour(Color4.White));
                        shader?.Unbind();

                        renderer.PopViewport();
                    }
                }

                protected override Vector2 GetFrameBufferSize(IFrameBuffer frameBuffer)
                {
                    var data = SharedData;

                    if (frameBuffer == data.Luma[0] || frameBuffer == data.Luma[1])
                        return scaledSize(4);

                    if (frameBuffer == data.CoarseFlow)
                        return scaledSize(16);

                    if (frameBuffer == data.Flow || frameBuffer == data.DilatedFlowTemp || frameBuffer == data.DilatedFlow)
                        return scaledSize(8);

                    return base.GetFrameBufferSize(frameBuffer);

                    Vector2 scaledSize(float divisor)
                    {
                        Vector2 size = base.GetFrameBufferSize(data.MainBuffer);
                        return new Vector2(MathF.Ceiling(size.X / divisor), MathF.Ceiling(size.Y / divisor));
                    }
                }

                protected override void DrawContents(IRenderer renderer)
                {
                    var data = SharedData;

                    renderer.SetBlend(DrawColourInfo.Blending);

                    // A running average: the n-th frame is drawn with 1/n opacity over the average of the previous ones.
                    int count = 0;
                    bool capturedCurrent = false;

                    for (int i = 0; i < max_samples; i++)
                    {
                        // oldest first.
                        int index = (data.NextSample + i) % max_samples;
                        double? sampleTime = data.SampleTimes[index];

                        if (sampleTime == null || sampleTime > time || time - sampleTime >= shutter_duration)
                            continue;

                        capturedCurrent |= sampleTime == time;
                        drawFrame(renderer, data.Samples[index]!, ++count);
                    }

                    // the current frame isn't captured if it comes too soon after the last captured one.
                    if (!capturedCurrent)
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

                protected override void Dispose(bool isDisposing)
                {
                    base.Dispose(isDisposing);

                    lumaParameters?.Dispose();
                    coarseFlowParameters?.Dispose();
                    flowParameters?.Dispose();
                    dilateHorizontalParameters?.Dispose();
                    dilateVerticalParameters?.Dispose();
                    smearParameters?.Dispose();
                }

                [StructLayout(LayoutKind.Sequential, Pack = 1)]
                private record struct LumaParameters
                {
                    public UniformVector2 TexelSize;
                    private readonly UniformPadding8 pad1;
                }

                [StructLayout(LayoutKind.Sequential, Pack = 1)]
                private record struct FlowParameters
                {
                    public UniformVector2 LumaTexel;
                    public UniformBool Coarse;
                    public UniformFloat ZeroBias;
                }

                [StructLayout(LayoutKind.Sequential, Pack = 1)]
                private record struct DilateParameters
                {
                    public UniformVector2 Direction;
                    public UniformInt Radius;
                    private readonly UniformPadding4 pad1;
                }

                [StructLayout(LayoutKind.Sequential, Pack = 1)]
                private record struct SmearParameters
                {
                    public UniformVector2 TexelSize;
                    public UniformInt Samples;
                    public UniformFloat MinTolerance;
                }
            }
        }
    }
}
