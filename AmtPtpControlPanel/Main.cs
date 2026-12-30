using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel
{
    public partial class Main : Form
    {
        private const uint BCM_SETSHIELD = 0x160C;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private readonly bool _isAdmin;

        public Main()
        {
            InitializeComponent();
            _isAdmin = ElevatedApplyHelper.IsRunningAsAdministrator();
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

        private void ctlApply_Click(object sender, EventArgs e)
        {
            using (new ButtonWait((Button)sender))
            {
                WinFormsTrackpadSettings settings;
                if (!TryBuildSettings(out settings))
                    return;

                if (_isAdmin)
                {
                    if (SaveSettingsInProcess(settings))
                    {
                        UsbDevice.ReloadSettings();
                        BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                    }
                }
                else
                {
                    ElevatedApplyStatus status = ElevatedApplyHelper.ApplyElevated(settings);
                    if (status == ElevatedApplyStatus.Cancelled)
                    {
                        MessageBox.Show(
                            LocalizationManager.GetString("Elevation.ApplyCancelled", "Administrator approval was canceled. Your changes were not applied."),
                            LocalizationManager.GetString("Main", "Magic Trackpad 2 Control Panel"),
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                    else if (status == ElevatedApplyStatus.Failed)
                    {
                        MessageBox.Show(
                            LocalizationManager.GetString("Elevation.ApplyFailed", "Failed to apply driver settings with administrator privileges."),
                            LocalizationManager.GetString("Message.Error", "Error"),
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                }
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

        private void ctlBatteryUpdate_Click(object sender, EventArgs e)
        {
            uint level = 101;

            Action<string> show = (string source) =>
            {
                if (level <= 100)
                {
                    ctlBatteryProgressBar.DisplayType = ProgressBarWithPercentage.TextDisplayType.Percent;
                    ctlBatteryProgressBar.Value = (int)level;
                    ctlBatteryGroupBox.Text = string.Format(
                        LocalizationManager.GetString("Battery.LastUpdated", "Battery ({0}): --- LAST UPDATED: {1}"),
                        source,
                        DateTime.Now.ToString());
                }
            };

            if (BtDevice.SendIoctl(BtDevice.IOCTL_GET_BATTERY, out level))
                show("Bluetooth");
            else if (UsbDevice.GetBattery(out level))
                show("USB");
            else
                MessageBox.Show(
                    LocalizationManager.GetString("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found."),
                    LocalizationManager.GetString("Message.Error", "Error"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
        }

        private delegate void delStringRefInt32Void(string _1, ref Int32 _2);

        private void Main_Load(object sender, EventArgs e)
        {
            LocalizationManager.Apply(this);

            if (!_isAdmin)
            {
                ctlApply.FlatStyle = FlatStyle.System;
                SendMessage(ctlApply.Handle, BCM_SETSHIELD, IntPtr.Zero, (IntPtr)1);
            }

            ctlStopPressureValue.Location = new Point(ctlStopPressure.Right, ctlStopPressureValue.Location.Y);
            ctlStopPressureLabel.Location = new Point(ctlStopPressureValue.Right, ctlStopPressureLabel.Location.Y);

            ctlStopSizeValue.Location = new Point(ctlStopSize.Right, ctlStopSizeValue.Location.Y);
            ctlStopSizeLabel.Location = new Point(ctlStopSizeValue.Right, ctlStopSizeLabel.Location.Y);

            Int32 buttonDisabled = 0;
            Int32 feedbackClick = 0x060617;
            Int32 feedbackRelease = 0x000014;
            Int32 stopPressure = -1;
            Int32 stopSize = -1;
            Int32 ignoreButtonFinger = 0;
            Int32 ignoreNearFingers = 1;
            Int32 palmRejection = 1;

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

                    get("ButtonDisabled", ref buttonDisabled);
                    get("FeedbackClick", ref feedbackClick);
                    get("FeedbackRelease", ref feedbackRelease);
                    get("StopPressure", ref stopPressure);
                    get("StopSize", ref stopSize);
                    get("IgnoreButtonFinger", ref ignoreButtonFinger);
                    get("IgnoreNearFingers", ref ignoreNearFingers);
                    get("PalmRejection", ref palmRejection);
                }
            }
            catch
            {
            }

            if (buttonDisabled != 0)
                ctlDisableFeedback.Checked = true;
            else if (feedbackClick == 0xffffff && feedbackRelease == 0xffffff)
                ctlMaximumFeedback.Checked = true;
            else
            {
                ctlMacOSClickOptions.Checked = true;

                if ((feedbackClick & 0xffff00) == 0 && (feedbackRelease & 0xffff00) == 0)
                    ctlSilentClicking.Checked = true;

                if ((feedbackClick & 0x0000ff) == 0x15 && (feedbackRelease & 0x0000ff) == 0x10)
                    ctlFeedback.Value = 0;
                else if ((feedbackClick & 0x0000ff) == 0x1e && (feedbackRelease & 0x0000ff) == 0x18)
                    ctlFeedback.Value = 2;
            }

            if (stopPressure == -1 && stopSize == -1)
                ctlStopDoNothing.Checked = true;
            else if (stopPressure != -1)
            {
                ctlStopPressure.Checked = true;
                ctlStopPressureValue.Text = stopPressure.ToString();
            }
            else
            {
                ctlStopSize.Checked = true;
                ctlStopSizeValue.Text = stopSize.ToString();
            }

            if (ignoreButtonFinger != 0)
                ctlIgnoreButtonFinger.Checked = true;

            if (ignoreNearFingers != 0)
                ctlIgnoreNearFingers.Checked = true;

            if (palmRejection != 0)
                ctlPalmRejection.Checked = true;
        }

        private bool TryBuildSettings(out WinFormsTrackpadSettings settings)
        {
            settings = new WinFormsTrackpadSettings();

            Int32 buttonDisabled = 0;
            Int32 feedbackClick = 0x060617;
            Int32 feedbackRelease = 0x000014;
            Int32 stopPressure = -1;
            Int32 stopSize = -1;
            Int32 ignoreButtonFinger = 0;
            Int32 ignoreNearFingers = 1;
            Int32 palmRejection = 1;

            if (ctlDisableFeedback.Checked)
            {
                buttonDisabled = 1;
                feedbackClick = 0;
                feedbackRelease = 0;
            }
            else if (ctlMaximumFeedback.Checked)
            {
                buttonDisabled = 0;
                feedbackClick = 0xffffff;
                feedbackRelease = 0xffffff;
            }
            else
            {
                buttonDisabled = 0;
                feedbackClick = ctlFeedback.Value == 0 ? 0x040415 : ctlFeedback.Value == 1 ? 0x060617 : 0x08081e;
                feedbackRelease = ctlFeedback.Value == 0 ? 0x000010 : ctlFeedback.Value == 1 ? 0x000014 : 0x020218;

                if (ctlSilentClicking.Checked)
                {
                    feedbackClick = feedbackClick & 0x0000ff;
                    feedbackRelease = feedbackRelease & 0x0000ff;
                }
            }

            if (ctlStopDoNothing.Checked)
            {
                stopPressure = -1;
                stopSize = -1;
            }
            else if (ctlStopPressure.Checked)
            {
                stopSize = -1;

                if (!Int32.TryParse(ctlStopPressureValue.Text, out stopPressure) || stopPressure < 0)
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
                stopPressure = -1;

                if (!Int32.TryParse(ctlStopSizeValue.Text, out stopSize) || stopSize < 0)
                {
                    MessageBox.Show(
                        LocalizationManager.GetString("Message.SizeInvalid", "Size must be greater than or equal to 0."),
                        LocalizationManager.GetString("Message.Error", "Error"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return false;
                }
            }

            ignoreButtonFinger = ctlIgnoreButtonFinger.Checked ? 1 : 0;
            ignoreNearFingers = ctlIgnoreNearFingers.Checked ? 1 : 0;
            palmRejection = ctlPalmRejection.Checked ? 1 : 0;

            settings.ButtonDisabled = buttonDisabled;
            settings.FeedbackClick = feedbackClick;
            settings.FeedbackRelease = feedbackRelease;
            settings.StopPressure = stopPressure;
            settings.StopSize = stopSize;
            settings.IgnoreButtonFinger = ignoreButtonFinger;
            settings.IgnoreNearFingers = ignoreNearFingers;
            settings.PalmRejection = palmRejection;
            return true;
        }

        private bool SaveSettingsInProcess(WinFormsTrackpadSettings settings)
        {
            try
            {
                ElevatedApplyHelper.SaveToRegistry(settings);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    string.Format(LocalizationManager.GetString("Message.RegistryWriteError", "Error writing to the registry: {0}"), ex),
                    LocalizationManager.GetString("Message.Error", "Error"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }

            return true;
        }
    }

    internal sealed class WinFormsTrackpadSettings
    {
        public int ButtonDisabled;
        public int FeedbackClick = 0x060617;
        public int FeedbackRelease = 0x000014;
        public int StopPressure = -1;
        public int StopSize = -1;
        public int IgnoreButtonFinger;
        public int IgnoreNearFingers = 1;
        public int PalmRejection = 1;
    }

    internal enum ElevatedApplyStatus
    {
        Succeeded,
        Cancelled,
        Failed
    }

    internal static class ElevatedApplyHelper
    {
        private const string ApplySettingsFlag = "--apply-settings";
        private const int ErrorCancelled = 1223;
        private const string TempFilePrefix = "AmtPtpControlPanel-WinForms-";
        private const string TempFileExtension = ".settings";
        private const long MaxPayloadBytes = 4096;

        private static readonly string[] ValueNames =
        {
            "ButtonDisabled",
            "FeedbackClick",
            "FeedbackRelease",
            "StopPressure",
            "StopSize",
            "IgnoreButtonFinger",
            "IgnoreNearFingers",
            "PalmRejection"
        };

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TryRunFromArgs(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0)
                return false;

            string payloadPath = null;
            bool foundFlag = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], ApplySettingsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    foundFlag = true;
                    payloadPath = i + 1 < args.Length ? args[i + 1] : null;
                    break;
                }
            }

            if (!foundFlag)
                return false;

            string normalizedPath;
            if (!IsAllowedTempPayloadPath(payloadPath, out normalizedPath))
            {
                exitCode = 1;
                return true;
            }

            string content = ReadAndDeletePayload(normalizedPath);
            WinFormsTrackpadSettings settings;
            if (content == null || !TryDeserialize(content, out settings))
            {
                exitCode = 1;
                return true;
            }

            if (!IsRunningAsAdministrator())
            {
                exitCode = 2;
                return true;
            }

            try
            {
                SaveToRegistry(settings);
                UsbDevice.ReloadSettings();
                BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                exitCode = 0;
            }
            catch
            {
                exitCode = 3;
            }

            return true;
        }

        public static ElevatedApplyStatus ApplyElevated(WinFormsTrackpadSettings settings)
        {
            if (!IsValid(settings))
                return ElevatedApplyStatus.Failed;

            string tempFilePath = Path.Combine(
                Path.GetTempPath(),
                TempFilePrefix + Guid.NewGuid().ToString("N") + TempFileExtension);

            try
            {
                File.WriteAllText(tempFilePath, Serialize(settings));

                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = ApplySettingsFlag + " \"" + tempFilePath + "\"",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using (Process process = Process.Start(startInfo))
                {
                    if (process == null)
                        return ElevatedApplyStatus.Failed;

                    process.WaitForExit();
                    return process.ExitCode == 0
                        ? ElevatedApplyStatus.Succeeded
                        : ElevatedApplyStatus.Failed;
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == ErrorCancelled)
                    return ElevatedApplyStatus.Cancelled;

                return ElevatedApplyStatus.Failed;
            }
            catch
            {
                return ElevatedApplyStatus.Failed;
            }
            finally
            {
                TryDeleteFile(tempFilePath);
            }
        }

        public static void SaveToRegistry(WinFormsTrackpadSettings s)
        {
            if (!IsValid(s))
                throw new ArgumentException("Invalid trackpad settings.", nameof(s));

            SaveKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services", "AmtPtpDeviceUsbUm", s);
            SaveKey(@"SYSTEM\CurrentControlSet\Services", "AmtPtpHidFilter", s);
        }

        private static void SaveKey(string baseKey, string serviceName, WinFormsTrackpadSettings s)
        {
            using (RegistryKey keyServices = Registry.LocalMachine.OpenSubKey(baseKey, true))
            {
                if (keyServices == null)
                    throw new Exception("Unable to open registry key '" + baseKey + "' for writing.");

                using (RegistryKey keyService = keyServices.CreateSubKey(serviceName, true))
                using (RegistryKey keyParameters = keyService.CreateSubKey("Parameters", true))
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
            }
        }

        public static bool IsValid(WinFormsTrackpadSettings s)
        {
            if (s == null)
                return false;

            if (!IsBinaryFlag(s.ButtonDisabled))
                return false;

            if (!IsValidFeedbackPair(s.ButtonDisabled, s.FeedbackClick, s.FeedbackRelease))
                return false;

            if (s.StopPressure < -1 || s.StopSize < -1)
                return false;

            if (s.StopPressure >= 0 && s.StopSize >= 0)
                return false;

            return IsBinaryFlag(s.IgnoreButtonFinger)
                && IsBinaryFlag(s.IgnoreNearFingers)
                && IsBinaryFlag(s.PalmRejection);
        }

        public static string Serialize(WinFormsTrackpadSettings s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("ButtonDisabled=").Append(s.ButtonDisabled.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("FeedbackClick=").Append(s.FeedbackClick.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("FeedbackRelease=").Append(s.FeedbackRelease.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("StopPressure=").Append(s.StopPressure.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("StopSize=").Append(s.StopSize.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("IgnoreButtonFinger=").Append(s.IgnoreButtonFinger.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("IgnoreNearFingers=").Append(s.IgnoreNearFingers.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("PalmRejection=").Append(s.PalmRejection.ToString(CultureInfo.InvariantCulture)).Append('\n');
            return sb.ToString();
        }

        public static bool TryDeserialize(string content, out WinFormsTrackpadSettings settings)
        {
            settings = null;
            if (string.IsNullOrWhiteSpace(content))
                return false;

            Dictionary<string, int> values = new Dictionary<string, int>(StringComparer.Ordinal);
            string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                int sep = line.IndexOf('=');
                if (sep <= 0 || sep >= line.Length - 1)
                    return false;

                string key = line.Substring(0, sep).Trim();
                string rawValue = line.Substring(sep + 1).Trim();

                int parsed;
                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    return false;

                if (values.ContainsKey(key))
                    return false;

                values[key] = parsed;
            }

            if (values.Count != ValueNames.Length)
                return false;

            foreach (string expectedKey in ValueNames)
            {
                if (!values.ContainsKey(expectedKey))
                    return false;
            }

            WinFormsTrackpadSettings parsedSettings = new WinFormsTrackpadSettings
            {
                ButtonDisabled = values["ButtonDisabled"],
                FeedbackClick = values["FeedbackClick"],
                FeedbackRelease = values["FeedbackRelease"],
                StopPressure = values["StopPressure"],
                StopSize = values["StopSize"],
                IgnoreButtonFinger = values["IgnoreButtonFinger"],
                IgnoreNearFingers = values["IgnoreNearFingers"],
                PalmRejection = values["PalmRejection"]
            };

            if (!IsValid(parsedSettings))
                return false;

            settings = parsedSettings;
            return true;
        }

        private static bool IsBinaryFlag(int value)
        {
            return value == 0 || value == 1;
        }

        private static bool IsValidFeedbackPair(int buttonDisabled, int click, int release)
        {
            if (buttonDisabled == 1)
                return click == 0 && release == 0;

            if (click == 0xFFFFFF && release == 0xFFFFFF)
                return true;

            return (click == 0x040415 && release == 0x000010)
                || (click == 0x000015 && release == 0x000010)
                || (click == 0x060617 && release == 0x000014)
                || (click == 0x000017 && release == 0x000014)
                || (click == 0x08081E && release == 0x020218)
                || (click == 0x00001E && release == 0x000018);
        }

        private static bool IsAllowedTempPayloadPath(string path, out string normalizedPath)
        {
            normalizedPath = null;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(path);
                string tempDir = Path.GetFullPath(Path.GetTempPath());
                if (!tempDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    tempDir += Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase))
                    return false;

                string fileName = Path.GetFileName(fullPath);
                if (!fileName.StartsWith(TempFilePrefix, StringComparison.OrdinalIgnoreCase) ||
                    !fileName.EndsWith(TempFileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string parentDir = Path.GetDirectoryName(fullPath);
                if (parentDir == null)
                    return false;

                if (!parentDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    parentDir += Path.DirectorySeparatorChar;

                if (!string.Equals(parentDir, tempDir, StringComparison.OrdinalIgnoreCase))
                    return false;

                normalizedPath = fullPath;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadAndDeletePayload(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                    return null;

                FileInfo info = new FileInfo(filePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;

                if (info.Length <= 0 || info.Length > MaxPayloadBytes)
                    return null;

                return File.ReadAllText(filePath);
            }
            catch
            {
                return null;
            }
            finally
            {
                TryDeleteFile(filePath);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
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
            _btn.FindForm().Controls["ctlFocusHack"].Focus();
            _btn.Enabled = false;
            Application.DoEvents();
        }

        public void Dispose()
        {
            Cursor.Current = Cursors.Default;
            Application.UseWaitCursor = false;
            _btn.Enabled = true;
            _btn.Focus();
        }

        private Button _btn;
    }

    //=================
    // Low level stuff
    //=================

    public class UsbDevice
    {
        public static bool ReloadSettings()
        {
            object r = Send(CmdReloadSettings);
            return r == null;
        }

        public static bool GetBattery(out uint result)
        {
            object r = Send(CmdGetBattery);
            if (r is uint)
            {
                result = (uint)r;
                return true;
            }
            else
            {
                result = 0;
                return false;
            }
        }

        // named pipe client

        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        private static object Send(byte cmd)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(250);

                    // Send command byte.
                    pipe.WriteByte(cmd);
                    pipe.Flush();

                    // Read 2-byte response [status][payload].
                    var response = new byte[2];
                    int read = 0;
                    while (read < response.Length)
                    {
                        int n = pipe.Read(response, read, response.Length - read);
                        if (n <= 0)
                            throw new IOException("Pipe closed before full response.");
                        read += n;
                    }

                    if (read != 2)
                        throw new IOException("Invalid size of response.");

                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            return cmd == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            return "Driver reported failure.";
                        case StatusUnknown:
                            return "Driver reported unknown command.";
                        default:
                            return $"Unexpected status 0x{status:X2}.";
                    }
                }
            }
            catch (TimeoutException)
            {
                return "Timed out waiting for driver pipe.";
            }
            catch (Exception ex)
            {
                return $"Error: {ex.Message}";
            }
        }
    }

    class BtDevice
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);
        public static readonly uint IOCTL_GET_BATTERY = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped
        );

        public static bool SendIoctl(uint code, bool showMessageBox = false)
        {
            return ExecuteIoctl(code, out _, false, showMessageBox);
        }

        public static bool SendIoctl(uint code, out uint result, bool showMessageBox = false)
        {
            return ExecuteIoctl(code, out result, true, showMessageBox);
        }

        private static bool ExecuteIoctl(uint code, out uint result, bool expectData, bool showMessageBox)
        {
            result = 0;
            SafeFileHandle hDevice = null;
            IntPtr pOutBuffer = IntPtr.Zero;

            try
            {
                hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero
                );

                if (hDevice.IsInvalid)
                {
                    if (showMessageBox)
                    {
                        MessageBox.Show(string.Format(
                            LocalizationManager.GetString("Message.OpenDeviceFailed", "Failed to open device. Error: {0}"),
                            Marshal.GetLastWin32Error()));
                    }
                    return false;
                }

                uint outBufferSize = 0;
                if (expectData)
                {
                    outBufferSize = sizeof(uint);
                    pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                }

                bool success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    pOutBuffer,
                    outBufferSize,
                    out _,
                    IntPtr.Zero
                );

                if (success && expectData)
                {
                    result = (uint)Marshal.ReadInt32(pOutBuffer);
                }

                if (!success && showMessageBox)
                {
                    MessageBox.Show(string.Format(
                        LocalizationManager.GetString("Message.DeviceIoControlFailed", "DeviceIoControl failed. Error: {0}"),
                        Marshal.GetLastWin32Error()));
                }

                return success;
            }
            finally
            {
                if (pOutBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(pOutBuffer);
                }
                hDevice?.Dispose();
            }
        }
    }
}
