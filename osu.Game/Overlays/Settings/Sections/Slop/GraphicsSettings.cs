// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Graphics.Cursor;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Localisation;

namespace osu.Game.Overlays.Settings.Sections.Slop
{
    public partial class GraphicsSettings : SettingsSubsection
    {
        protected override LocalisableString Header => SlopSettingsStrings.GraphicsHeader;

        public override IEnumerable<LocalisableString> FilterTerms => base.FilterTerms.Concat(new LocalisableString[] { "frosted", "frostiness", "blur", "glass", "liquid", "slider", "cursor", "system", "skin", "trail", "argon", "border", "combo", "colour", "color", "motion", "frame blending", "resample" });

        private Bindable<GlassStyle> sliderGlassStyle = null!;

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            SettingsItemV2 frostiness, frostBlur, alwaysColoured, frostedHitCircles, glassHitCircles;

            Children = new Drawable[]
            {
                new SettingsItemV2(new FormEnumDropdown<GlassStyle>
                {
                    Caption = SlopSettingsStrings.SliderGlassStyle,
                    HintText = SlopSettingsStrings.SliderGlassStyleDescription,
                    Current = sliderGlassStyle = config.GetBindable<GlassStyle>(OsuSetting.SlopSliderGlassStyle),
                }),
                frostiness = new SettingsItemV2(new FormSliderBar<float>
                {
                    Caption = SlopSettingsStrings.Frostiness,
                    HintText = SlopSettingsStrings.FrostinessDescription,
                    Current = config.GetBindable<float>(OsuSetting.SlopFrostedSlidersFrostiness),
                    KeyboardStep = 0.01f,
                    DisplayAsPercentage = true,
                }),
                frostBlur = new SettingsItemV2(new FormSliderBar<float>
                {
                    Caption = SlopSettingsStrings.FrostBlur,
                    HintText = SlopSettingsStrings.FrostBlurDescription,
                    Current = config.GetBindable<float>(OsuSetting.SlopFrostedSlidersBlur),
                    KeyboardStep = 0.01f,
                    DisplayAsPercentage = true,
                }),
                alwaysColoured = new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.GlassSlidersAlwaysColoured,
                    HintText = SlopSettingsStrings.GlassSlidersAlwaysColouredDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopFrostedSlidersAlwaysColoured),
                }),
                // the same setting under the name of the selected glass style, as captions can't change after construction.
                frostedHitCircles = new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.FrostedHitCircles,
                    HintText = SlopSettingsStrings.GlassHitCirclesDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopFrostedHitCircles),
                }),
                glassHitCircles = new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.GlassHitCircles,
                    HintText = SlopSettingsStrings.GlassHitCirclesDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopFrostedHitCircles),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.SliderBorderComboColour,
                    HintText = SlopSettingsStrings.SliderBorderComboColourDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopSliderBorderComboColour),
                }),
                new SettingsItemV2(new FormEnumDropdown<MenuCursorStyle>
                {
                    Caption = SlopSettingsStrings.MenuCursorStyle,
                    HintText = SlopSettingsStrings.MenuCursorStyleDescription,
                    Current = config.GetBindable<MenuCursorStyle>(OsuSetting.SlopMenuCursorStyle),
                }),
                new SettingsItemV2(new FormEnumDropdown<CursorTrailStyle>
                {
                    Caption = SlopSettingsStrings.CursorTrailStyle,
                    Current = config.GetBindable<CursorTrailStyle>(OsuSetting.SlopCursorTrailStyle),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.ForceArgonCursorTrail,
                    HintText = SlopSettingsStrings.ForceArgonCursorTrailDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopForceArgonCursorTrail),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.SmootherCursorTrail,
                    HintText = SlopSettingsStrings.SmootherCursorTrailDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopSmootherCursorTrail),
                }),
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = SlopSettingsStrings.MotionBlur,
                    HintText = SlopSettingsStrings.MotionBlurDescription,
                    Current = config.GetBindable<bool>(OsuSetting.SlopMotionBlur),
                }),
                new SettingsItemV2(new FormSliderBar<int>
                {
                    Caption = SlopSettingsStrings.MotionBlurVirtualFrameRate,
                    HintText = SlopSettingsStrings.MotionBlurVirtualFrameRateDescription,
                    Current = config.GetBindable<int>(OsuSetting.SlopMotionBlurVirtualFrameRate),
                    KeyboardStep = 10,
                }),
            };

            // the settings of frosted glass only apply to it, the others to any glass style.
            sliderGlassStyle.BindValueChanged(s =>
            {
                frostiness.CanBeShown.Value = frostBlur.CanBeShown.Value = frostedHitCircles.CanBeShown.Value = s.NewValue == GlassStyle.Frosted;
                glassHitCircles.CanBeShown.Value = s.NewValue == GlassStyle.LiquidGlass;
                alwaysColoured.CanBeShown.Value = s.NewValue != GlassStyle.Standard;
            }, true);
        }
    }
}
