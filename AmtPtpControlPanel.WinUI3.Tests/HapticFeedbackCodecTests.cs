using System;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class HapticFeedbackCodecTests
    {
        [Theory]
        [InlineData(ClickMode.Disabled, 0, false, 1, 0, 0)]
        [InlineData(ClickMode.Disabled, 2, true, 1, 0, 0)]
        [InlineData(ClickMode.MaximumFeedback, 0, false, 0, 0xffffff, 0xffffff)]
        [InlineData(ClickMode.MaximumFeedback, 1, true, 0, 0xffffff, 0xffffff)]
        [InlineData(ClickMode.StandardMacOS, 0, false, 0, 0x040415, 0x000010)]
        [InlineData(ClickMode.StandardMacOS, 1, false, 0, 0x060617, 0x000014)]
        [InlineData(ClickMode.StandardMacOS, 2, false, 0, 0x08081e, 0x020218)]
        [InlineData(ClickMode.StandardMacOS, 0, true, 0, 0x000015, 0x000010)]
        [InlineData(ClickMode.StandardMacOS, 1, true, 0, 0x000017, 0x000014)]
        [InlineData(ClickMode.StandardMacOS, 2, true, 0, 0x00001e, 0x000018)]
        public void Encode_ProducesExpectedWireValuesForAllModesAndStrengths(
            ClickMode mode,
            double sliderValue,
            bool silentClicking,
            int expectedButtonDisabled,
            int expectedClick,
            int expectedRelease)
        {
            HapticFeedbackWireValues wire = HapticFeedbackCodec.Encode(mode, sliderValue, silentClicking);

            Assert.Equal(expectedButtonDisabled, wire.ButtonDisabled);
            Assert.Equal(expectedClick, wire.FeedbackClick);
            Assert.Equal(expectedRelease, wire.FeedbackRelease);
            Assert.Equal(expectedClick, HapticFeedbackCodec.EncodeClick(mode, sliderValue, silentClicking));
        }

        [Theory]
        [InlineData(ClickMode.StandardMacOS, 0, false)]
        [InlineData(ClickMode.StandardMacOS, 1, false)]
        [InlineData(ClickMode.StandardMacOS, 2, false)]
        [InlineData(ClickMode.StandardMacOS, 0, true)]
        [InlineData(ClickMode.StandardMacOS, 1, true)]
        [InlineData(ClickMode.StandardMacOS, 2, true)]
        public void StandardMacOS_RoundTripsBitForBit(ClickMode mode, int strength, bool silentClicking)
        {
            HapticFeedbackSelection original = new HapticFeedbackSelection(mode, strength, silentClicking);
            HapticFeedbackWireValues encoded = HapticFeedbackCodec.Encode(original);
            HapticFeedbackSelection decoded = HapticFeedbackCodec.Decode(
                encoded.ButtonDisabled,
                encoded.FeedbackClick,
                encoded.FeedbackRelease);

            Assert.Equal(original, decoded);
            Assert.Equal(encoded, HapticFeedbackCodec.Encode(decoded));
        }

        [Fact]
        public void Decode_DisabledTakesPrecedenceOverMaximumFeedbackBits()
        {
            HapticFeedbackSelection decoded = HapticFeedbackCodec.Decode(
                buttonDisabled: 1,
                feedbackClick: 0xffffff,
                feedbackRelease: 0xffffff);

            Assert.Equal(ClickMode.Disabled, decoded.Mode);
            Assert.False(decoded.SilentClicking);
        }

        [Fact]
        public void Decode_MaximumFeedbackRequiresBothClickAndReleaseToMatch()
        {
            HapticFeedbackSelection maximum = HapticFeedbackCodec.Decode(0, 0xffffff, 0xffffff);
            Assert.Equal(ClickMode.MaximumFeedback, maximum.Mode);
            Assert.False(maximum.SilentClicking);

            HapticFeedbackSelection partial = HapticFeedbackCodec.Decode(0, 0xffffff, 0x020218);
            Assert.Equal(ClickMode.StandardMacOS, partial.Mode);
            Assert.Equal(HapticFeedbackCodec.MediumStrengthIndex, partial.StrengthIndex);
            Assert.False(partial.SilentClicking);
        }

        [Fact]
        public void Decode_UnknownBitfieldsDefaultToMediumStrength()
        {
            HapticFeedbackSelection unknownAudible = HapticFeedbackCodec.Decode(0, 0x050516, 0x010112);
            Assert.Equal(ClickMode.StandardMacOS, unknownAudible.Mode);
            Assert.Equal(HapticFeedbackCodec.MediumStrengthIndex, unknownAudible.StrengthIndex);
            Assert.False(unknownAudible.SilentClicking);

            HapticFeedbackSelection unknownSilent = HapticFeedbackCodec.Decode(0, 0x000016, 0x000012);
            Assert.Equal(ClickMode.StandardMacOS, unknownSilent.Mode);
            Assert.Equal(HapticFeedbackCodec.MediumStrengthIndex, unknownSilent.StrengthIndex);
            Assert.True(unknownSilent.SilentClicking);
        }

        [Fact]
        public void Encode_RoundsFractionalSliderValuesAndTreatsOutOfRangeAsFirm()
        {
            Assert.Equal(HapticFeedbackCodec.LightClickValue, HapticFeedbackCodec.EncodeClick(ClickMode.StandardMacOS, 0.4, false));
            Assert.Equal(HapticFeedbackCodec.MediumClickValue, HapticFeedbackCodec.EncodeClick(ClickMode.StandardMacOS, 0.6, false));
            Assert.Equal(HapticFeedbackCodec.FirmClickValue, HapticFeedbackCodec.EncodeClick(ClickMode.StandardMacOS, 1.6, false));
            Assert.Equal(HapticFeedbackCodec.FirmClickValue, HapticFeedbackCodec.EncodeClick(ClickMode.StandardMacOS, 5.0, false));
        }

        [Fact]
        public void ApplyToAndDecodeSettings_PreserveAllHapticFields()
        {
            TrackpadSettings settings = new TrackpadSettings();
            HapticFeedbackWireValues wire = HapticFeedbackCodec.Encode(
                new HapticFeedbackSelection(ClickMode.StandardMacOS, HapticFeedbackCodec.LightStrengthIndex, SilentClicking: true));

            HapticFeedbackCodec.ApplyTo(settings, wire);

            Assert.Equal(0, settings.ButtonDisabled);
            Assert.Equal(0x000015, settings.FeedbackClick);
            Assert.Equal(0x000010, settings.FeedbackRelease);

            HapticFeedbackSelection decoded = HapticFeedbackCodec.Decode(settings);
            Assert.Equal(ClickMode.StandardMacOS, decoded.Mode);
            Assert.Equal(HapticFeedbackCodec.LightStrengthIndex, decoded.StrengthIndex);
            Assert.True(decoded.SilentClicking);
        }

        [Fact]
        public void NullSettingsArguments_ThrowArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => HapticFeedbackCodec.Decode(null!));
            Assert.Throws<ArgumentNullException>(() => HapticFeedbackCodec.ApplyTo(null!, new HapticFeedbackWireValues(0, 0, 0)));
        }
    }
}
