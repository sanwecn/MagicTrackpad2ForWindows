using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AmtPtpControlPanel.Shared;
using Microsoft.Win32;

namespace AmtPtpControlPanel
{
    public partial class Main : Form
    {
        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosing;
        private bool _loadStarted;
        private bool _isApplying;
        private bool _isUpdatingBattery;

        private sealed class WinFormsTrackpadSettings
        {
            public Int32 ButtonDisabled = 0;
            public Int32 FeedbackClick = 0x060617;
            public Int32 FeedbackRelease = 0x000014;
            public Int32 StopPressure = -1;
            public Int32 StopSize = -1;
            public Int32 IgnoreButtonFinger = 0;
            public Int32 IgnoreNearFingers = 1;
            public Int32 PalmRejection = 1;
        }

        public Main()
        {
            InitializeComponent();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _isClosing = true;
            _closeCts.Cancel();
            base.OnFormClosing(e);
        }

        private void ctlTouchpadSettings_Click(object sender, EventArgs e)
        {
            try
            {
                Process.Start("ms-settings:devices-touchpad");
            }
            catch
            {
            }
        }

        private async void ctlApply_Click(object sender, EventArgs e)
        {
            if (_isApplying || _isClosing)
                return;

            _isApplying = true;
            CancellationToken ct = _closeCts.Token;

            try
            {
                using (new ButtonWait((Button)sender))
                {
                    if (await SaveSettingsAsync(ct))
                    {
                        await DeviceIpcClient.Default.ReloadSettingsAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isApplying = false;
            }
        }

        private void ctlClickOptions_CheckedChanged(object sender, EventArgs e)
        {
            if (!((RadioButton)sender).Checked)
                return;

            RadioButton[] ctls = { ctlMacOSClickOptions, ctlDisableFeedback, ctlMaximumFeedback };

            foreach (var ctl in ctls)
                if (ctl != sender)
                    ctl.Checked = false;

            Control[] macCtls = { ctlSilentClicking, ctlFeedback, ctlLightLabel, ctlMediumLabel, ctlFirmLabel };

            bool macEnabled = ctlMacOSClickOptions.Checked;
            foreach (var ctl in macCtls)
                ctl.Enabled = macEnabled;
        }

        private void ctlStop_CheckedChanged(object sender, EventArgs e)
        {
            if (!((RadioButton)sender).Checked)
                return;

            ctlStopPressureValue.Enabled = sender == ctlStopPressure;
            ctlStopSizeValue.Enabled = sender == ctlStopSize;
        }

        private void ctlStop_Click(object sender, EventArgs e)
        {
            if (sender == ctlStopPressureValue || sender == ctlStopPressureLabel)
                ctlStopPressure.Checked = true;
            else if (sender == ctlStopSizeValue || sender == ctlStopSizeLabel)
                ctlStopSize.Checked = true;
        }

        private async void ctlBatteryUpdate_Click(object sender, EventArgs e)
        {
            if (_isUpdatingBattery || _isClosing)
                return;

            _isUpdatingBattery = true;
            ctlBatteryUpdate.Enabled = false;
            CancellationToken ct = _closeCts.Token;

            try
            {
                BatteryQueryResult result = await DeviceIpcClient.Default.GetBatteryAsync(ct);
                if (_isClosing || IsDisposed || ct.IsCancellationRequested)
                    return;

                if (result.Success)
                {
                    if (result.Level <= 100)
                    {
                        ctlBatteryProgressBar.DisplayType = ProgressBarWithPercentage.TextDisplayType.Percent;
                        ctlBatteryProgressBar.Value = (int)result.Level;
                        ctlBatteryGroupBox.Text = string.Format(
                            LocalizationManager.GetString("Battery.LastUpdated", "Battery ({0}): --- LAST UPDATED: {1}"),
                            result.SourceName,
                            DateTime.Now.ToString());
                    }
                }
                else
                {
                    string message = result.TimedOut
                        ? LocalizationManager.GetString("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : LocalizationManager.GetString("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found.");
                    MessageBox.Show(
                        message,
                        LocalizationManager.GetString("Message.Error", "Error"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isUpdatingBattery = false;
                if (!_isClosing && !IsDisposed)
                    ctlBatteryUpdate.Enabled = true;
            }
        }

        private delegate void delStringRefInt32Void(string _1, ref Int32 _2);

        private async void Main_Load(object sender, EventArgs e)
        {
            if (_loadStarted || _isClosing)
                return;

            _loadStarted = true;

            LocalizationManager.Apply(this);

            ctlStopPressureValue.Location = new Point(ctlStopPressure.Right, ctlStopPressureValue.Location.Y);
            ctlStopPressureLabel.Location = new Point(ctlStopPressureValue.Right, ctlStopPressureLabel.Location.Y);

            ctlStopSizeValue.Location = new Point(ctlStopSize.Right, ctlStopSizeValue.Location.Y);
            ctlStopSizeLabel.Location = new Point(ctlStopSizeValue.Right, ctlStopSizeLabel.Location.Y);

            CancellationToken ct = _closeCts.Token;
            ctlApply.Enabled = false;
            try
            {
                WinFormsTrackpadSettings s = await Task.Run(() => LoadSettingsFromRegistry(ct), ct);
                if (_isClosing || IsDisposed || ct.IsCancellationRequested)
                    return;

                ApplySettingsToControls(s);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!_isClosing && !IsDisposed)
                    ctlApply.Enabled = true;
            }
        }

        private static WinFormsTrackpadSettings LoadSettingsFromRegistry(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            WinFormsTrackpadSettings s = new WinFormsTrackpadSettings();

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\AmtPtpDeviceUsbUm\Parameters"))
                {
                    delStringRefInt32Void get = (string name, ref Int32 output) =>
                    {
                        try
                        {
                            output = (Int32)key.GetValue(name);
                        }
                        catch
                        {
                        }
                    };

                    get("ButtonDisabled", ref s.ButtonDisabled);
                    get("FeedbackClick", ref s.FeedbackClick);
                    get("FeedbackRelease", ref s.FeedbackRelease);
                    get("StopPressure", ref s.StopPressure);
                    get("StopSize", ref s.StopSize);
                    get("IgnoreButtonFinger", ref s.IgnoreButtonFinger);
                    get("IgnoreNearFingers", ref s.IgnoreNearFingers);
                    get("PalmRejection", ref s.PalmRejection);
                }
            }
            catch
            {
            }

            return s;
        }

        private void ApplySettingsToControls(WinFormsTrackpadSettings s)
        {
            if (s.ButtonDisabled != 0)
                ctlDisableFeedback.Checked = true;
            else if (s.FeedbackClick == 0xffffff && s.FeedbackRelease == 0xffffff)
                ctlMaximumFeedback.Checked = true;
            else
            {
                ctlMacOSClickOptions.Checked = true;

                if ((s.FeedbackClick & 0xffff00) == 0 && (s.FeedbackRelease & 0xffff00) == 0)
                    ctlSilentClicking.Checked = true;

                if ((s.FeedbackClick & 0x0000ff) == 0x15 && (s.FeedbackRelease & 0x0000ff) == 0x10)
                    ctlFeedback.Value = 0;
                else if ((s.FeedbackClick & 0x0000ff) == 0x1e && (s.FeedbackRelease & 0x0000ff) == 0x18)
                    ctlFeedback.Value = 2;
            }

            if (s.StopPressure == -1 && s.StopSize == -1)
                ctlStopDoNothing.Checked = true;
            else if (s.StopPressure != -1)
            {
                ctlStopPressure.Checked = true;
                ctlStopPressureValue.Text = s.StopPressure.ToString();
            }
            else
            {
                ctlStopSize.Checked = true;
                ctlStopSizeValue.Text = s.StopSize.ToString();
            }

            if (s.IgnoreButtonFinger != 0)
                ctlIgnoreButtonFinger.Checked = true;

            if (s.IgnoreNearFingers != 0)
                ctlIgnoreNearFingers.Checked = true;

            if (s.PalmRejection != 0)
                ctlPalmRejection.Checked = true;
        }

        private async Task<bool> SaveSettingsAsync(CancellationToken cancellationToken)
        {
            WinFormsTrackpadSettings s = new WinFormsTrackpadSettings();

            if (ctlDisableFeedback.Checked)
            {
                s.ButtonDisabled = 1;
                s.FeedbackClick = 0;
                s.FeedbackRelease = 0;
            }
            else if (ctlMaximumFeedback.Checked)
            {
                s.ButtonDisabled = 0;
                s.FeedbackClick = 0xffffff;
                s.FeedbackRelease = 0xffffff;
            }
            else
            {
                s.ButtonDisabled = 0;
                s.FeedbackClick = ctlFeedback.Value == 0 ? 0x040415 : ctlFeedback.Value == 1 ? 0x060617 : 0x08081e;
                s.FeedbackRelease = ctlFeedback.Value == 0 ? 0x000010 : ctlFeedback.Value == 1 ? 0x000014 : 0x020218;

                if (ctlSilentClicking.Checked)
                {
                    s.FeedbackClick = s.FeedbackClick & 0x0000ff;
                    s.FeedbackRelease = s.FeedbackRelease & 0x0000ff;
                }
            }

            if (ctlStopDoNothing.Checked)
            {
                s.StopPressure = -1;
                s.StopSize = -1;
            }
            else if (ctlStopPressure.Checked)
            {
                s.StopSize = -1;

                if (!Int32.TryParse(ctlStopPressureValue.Text, out s.StopPressure) || s.StopPressure < 0)
                {
                    MessageBox.Show(
                        LocalizationManager.GetString("Message.PressureInvalid", "Pressure must be greater than or equal to 0."),
                        LocalizationManager.GetString("Message.Error", "Error"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return false;
                }
            }
            else
            {
                s.StopPressure = -1;

                if (!Int32.TryParse(ctlStopSizeValue.Text, out s.StopSize) || s.StopSize < 0)
                {
                    MessageBox.Show(
                        LocalizationManager.GetString("Message.SizeInvalid", "Size must be greater than or equal to 0."),
                        LocalizationManager.GetString("Message.Error", "Error"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return false;
                }
            }

            s.IgnoreButtonFinger = ctlIgnoreButtonFinger.Checked ? 1 : 0;
            s.IgnoreNearFingers = ctlIgnoreNearFingers.Checked ? 1 : 0;
            s.PalmRejection = ctlPalmRejection.Checked ? 1 : 0;

            try
            {
                await Task.Run(() => SaveSettingsToRegistry(s, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (!_isClosing && !IsDisposed && !cancellationToken.IsCancellationRequested)
                {
                    MessageBox.Show(
                        string.Format(LocalizationManager.GetString("Message.RegistryWriteError", "Error writing to the registry: {0}"), ex),
                        LocalizationManager.GetString("Message.Error", "Error"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                return false;
            }

            return true;
        }

        private static void SaveSettingsToRegistry(WinFormsTrackpadSettings s, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Action<string, string> save = (string key, string name) =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                using (RegistryKey keyServices = Registry.LocalMachine.OpenSubKey(key, true))
                using (RegistryKey keyAmtPtpDeviceUsbUm = keyServices.CreateSubKey(name, true))
                using (RegistryKey keyParameters = keyAmtPtpDeviceUsbUm.CreateSubKey("Parameters", true))
                {
                    keyParameters.SetValue("ButtonDisabled", s.ButtonDisabled);
                    keyParameters.SetValue("FeedbackClick", s.FeedbackClick);
                    keyParameters.SetValue("FeedbackRelease", s.FeedbackRelease);
                    keyParameters.SetValue("StopPressure", s.StopPressure);
                    keyParameters.SetValue("StopSize", s.StopSize);
                    keyParameters.SetValue("IgnoreButtonFinger", s.IgnoreButtonFinger);
                    keyParameters.SetValue("IgnoreNearFingers", s.IgnoreNearFingers);
                    keyParameters.SetValue("PalmRejection", s.PalmRejection);
                }
            };

            save(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services", "AmtPtpDeviceUsbUm");
            save(@"SYSTEM\CurrentControlSet\Services", "AmtPtpHidFilter");
        }
    }

    //=================
    // Custom controls
    //=================

    public class ProgressBarWithPercentage : ProgressBar // from: https://cowthulu.com/winforms-progressbar-with-text/
    {
        public const int WM_PAINT = 0xF;
        public const int WS_EX_COMPOSITED = 0x2000_000;

        private TextDisplayType _style = TextDisplayType.Percent;
        private string _manualText = "";

        public ProgressBarWithPercentage()
        {
        }

        [Category("Appearance")]
        [Description("What type of text to display on the progress bar.")]
        public TextDisplayType DisplayType
        {
            get { return _style; }
            set
            {
                _style = value;
                Invalidate();
            }
        }

        [Category("Appearance")]
        [Description("If DisplayType is Manual, the text to display.")]
        [Browsable(true), EditorBrowsable(EditorBrowsableState.Always)]
        public string ManualText
        {
            get { return _manualText; }
            set
            {
                _style = TextDisplayType.Manual;
                _manualText = value;
                Invalidate();
            }
        }

        [Category("Appearance")]
        [Description("Color of text on bar.")]
        public Color TextColor { get; set; } = Color.White;

        [Browsable(true), EditorBrowsable(EditorBrowsableState.Always)]
        public override Font Font { get => base.Font; set => base.Font = value; }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parms = base.CreateParams;
                parms.ExStyle |= WS_EX_COMPOSITED;
                return parms;
            }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_PAINT)
                AdditionalPaint(m);
        }

        private void AdditionalPaint(Message m)
        {
            if (DisplayType == TextDisplayType.None)
                return;

            string text = GetDisplayText();

            using (Graphics g = Graphics.FromHwnd(Handle))
            {
                Rectangle rect = new Rectangle(0, 0, Width, Height);
                StringFormat format = new StringFormat(StringFormatFlags.NoWrap)
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center
                };

                // Define offsets for the outline (1 pixel in each diagonal direction gives a nice result)
                Point[] offsets = {
                    new Point(-1, -1), new Point(0, -1), new Point(1, -1),
                    new Point(-1,  0),                   new Point(1,  0),
                    new Point(-1,  1), new Point(0,  1), new Point(1,  1)
                };

                // Draw black outline
                using (Brush outlineBrush = new SolidBrush(Color.Black))
                {
                    foreach (Point offset in offsets)
                    {
                        Rectangle outlineRect = new Rectangle(rect.X + offset.X, rect.Y + offset.Y, rect.Width, rect.Height);
                        g.DrawString(text, Font, outlineBrush, outlineRect, format);
                    }
                }

                // Draw main text on top
                using (Brush textBrush = new SolidBrush(TextColor))
                {
                    g.DrawString(text, Font, textBrush, rect, format);
                }
            }
        }

        private string GetDisplayText()
        {
            string result = "";

            switch (DisplayType)
            {
                case TextDisplayType.Percent:
                    if (Maximum != 0)
                        result = ((int)(((float)Value / (float)Maximum) * 100)).ToString() + " %";
                    break;

                case TextDisplayType.Count:
                    result = Value.ToString() + " / " + Maximum.ToString();
                    break;

                case TextDisplayType.Manual:
                    result = ManualText;
                    break;
            }

            return result;
        }

        public enum TextDisplayType
        {
            None,
            Percent,
            Count,
            Manual
        }
    }

    //=========
    // Helpers
    //=========

    public class ButtonWait : IDisposable
    {
        public ButtonWait(Button btn)
        {
            _btn = btn;
            Cursor.Current = Cursors.WaitCursor;
            Application.UseWaitCursor = true;
            Form form = _btn.FindForm();
            if (form != null && form.Controls["ctlFocusHack"] != null)
                form.Controls["ctlFocusHack"].Focus();
            _btn.Enabled = false;
        }

        public void Dispose()
        {
            Cursor.Current = Cursors.Default;
            Application.UseWaitCursor = false;
            if (!_btn.IsDisposed)
            {
                _btn.Enabled = true;
                if (_btn.CanFocus)
                    _btn.Focus();
            }
        }

        private Button _btn;
    }
}
