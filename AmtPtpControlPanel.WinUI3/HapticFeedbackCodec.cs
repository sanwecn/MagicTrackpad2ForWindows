using System;

namespace AmtPtpControlPanel.WinUI3
{
    public readonly record struct HapticFeedbackSelection(
        ClickMode Mode,
        int StrengthIndex,
        bool SilentClicking);

    public readonly record struct HapticFeedbackWireValues(
        int ButtonDisabled,
        int FeedbackClick,
        int FeedbackRelease);

    /// <summary>
    /// Stateless bidirectional codec between UI haptic click selections and driver
    /// registry/IPC bitfield values (<c>ButtonDisabled</c>, <c>FeedbackClick</c>,
    /// and <c>FeedbackRelease</c>).
    /// </summary>
    public static class HapticFeedbackCodec
    {
        public const int LightStrengthIndex = 0;
        public const int MediumStrengthIndex = 1;
        public const int FirmStrengthIndex = 2;

        public const int LightClickValue = 0x040415;
        public const int MediumClickValue = 0x060617;
        public const int FirmClickValue = 0x08081e;

        public const int LightReleaseValue = 0x000010;
        public const int MediumReleaseValue = 0x000014;
        public const int FirmReleaseValue = 0x020218;

        public const int MaximumFeedbackValue = 0xffffff;
        public const int SilentMask = 0x0000ff;
        public const int AudibleMask = 0xffff00;

        private const int LightClickLowByte = 0x15;
        private const int LightReleaseLowByte = 0x10;
        private const int FirmClickLowByte = 0x1e;
        private const int FirmReleaseLowByte = 0x18;

        public static HapticFeedbackSelection Decode(TrackpadSettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            return Decode(settings.ButtonDisabled, settings.FeedbackClick, settings.FeedbackRelease);
        }

        public static HapticFeedbackSelection Decode(int buttonDisabled, int feedbackClick, int feedbackRelease)
        {
            if (buttonDisabled != 0)
            {
                return new HapticFeedbackSelection(
                    ClickMode.Disabled,
                    MediumStrengthIndex,
                    SilentClicking: false);
            }

            if (feedbackClick == MaximumFeedbackValue && feedbackRelease == MaximumFeedbackValue)
            {
                return new HapticFeedbackSelection(
                    ClickMode.MaximumFeedback,
                    MediumStrengthIndex,
                    SilentClicking: false);
            }

            bool silentClicking = (feedbackClick & AudibleMask) == 0 && (feedbackRelease & AudibleMask) == 0;

            int strengthIndex;
            if ((feedbackClick & SilentMask) == LightClickLowByte &&
                (feedbackRelease & SilentMask) == LightReleaseLowByte)
            {
                strengthIndex = LightStrengthIndex;
            }
            else if ((feedbackClick & SilentMask) == FirmClickLowByte &&
                     (feedbackRelease & SilentMask) == FirmReleaseLowByte)
            {
                strengthIndex = FirmStrengthIndex;
            }
            else
            {
                strengthIndex = MediumStrengthIndex;
            }

            return new HapticFeedbackSelection(ClickMode.StandardMacOS, strengthIndex, silentClicking);
        }

        public static int EncodeClick(HapticFeedbackSelection selection) =>
            EncodeClick(selection.Mode, selection.StrengthIndex, selection.SilentClicking);

        public static int EncodeClick(ClickMode mode, double sliderValue, bool silentClicking)
        {
            if (mode == ClickMode.Disabled)
                return 0;

            if (mode == ClickMode.MaximumFeedback)
                return MaximumFeedbackValue;

            int strength = (int)Math.Round(sliderValue);
            int feedbackClick = strength == LightStrengthIndex
                ? LightClickValue
                : strength == MediumStrengthIndex
                    ? MediumClickValue
                    : FirmClickValue;

            if (silentClicking)
                feedbackClick &= SilentMask;

            return feedbackClick;
        }

        public static HapticFeedbackWireValues Encode(HapticFeedbackSelection selection) =>
            Encode(selection.Mode, selection.StrengthIndex, selection.SilentClicking);

        public static HapticFeedbackWireValues Encode(ClickMode mode, double sliderValue, bool silentClicking)
        {
            if (mode == ClickMode.Disabled)
                return new HapticFeedbackWireValues(ButtonDisabled: 1, FeedbackClick: 0, FeedbackRelease: 0);

            if (mode == ClickMode.MaximumFeedback)
            {
                return new HapticFeedbackWireValues(
                    ButtonDisabled: 0,
                    FeedbackClick: MaximumFeedbackValue,
                    FeedbackRelease: MaximumFeedbackValue);
            }

            int strength = (int)Math.Round(sliderValue);
            int feedbackClick = EncodeClick(mode, strength, silentClicking);
            int feedbackRelease = strength == LightStrengthIndex
                ? LightReleaseValue
                : strength == MediumStrengthIndex
                    ? MediumReleaseValue
                    : FirmReleaseValue;

            if (silentClicking)
                feedbackRelease &= SilentMask;

            return new HapticFeedbackWireValues(
                ButtonDisabled: 0,
                FeedbackClick: feedbackClick,
                FeedbackRelease: feedbackRelease);
        }

        public static void ApplyTo(TrackpadSettings settings, HapticFeedbackWireValues values)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            settings.ButtonDisabled = values.ButtonDisabled;
            settings.FeedbackClick = values.FeedbackClick;
            settings.FeedbackRelease = values.FeedbackRelease;
        }
    }
}
