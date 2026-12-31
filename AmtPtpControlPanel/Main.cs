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
                    WinFormsApplyResult result = ElevatedApplyHelper.ApplyInProcess(settings);
                    if (result.Outcome == ApplyOutcome.Failed && !result.SettingsSaved && !string.IsNullOrEmpty(result.ErrorMessage))
                    {
                        MessageBox.Show(
                            string.Format(LocalizationManager.GetString("Message.RegistryWriteError", "Error writing to the registry: {0}"), result.ErrorMessage),
                            LocalizationManager.GetString("Message.Error", "Error"),
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                    else
                    {
                        ShowApplyFeedback(result);
                    }
                }
                else
                {
                    WinFormsApplyResult result = ElevatedApplyHelper.ApplyElevated(settings);
                    ShowApplyFeedback(result);
                }
            }
        }

        private static void ShowApplyFeedback(WinFormsApplyResult result)
        {
            WinFormsApplyFeedback feedback = ElevatedApplyHelper.BuildApplyFeedback(result);
            if (feedback.DialogKind == WinFormsApplyDialogKind.None)
                return;

            string message = feedback.FormatMessage(LocalizationManager.GetString);
            string title = feedback.DialogKind == WinFormsApplyDialogKind.Information
                ? LocalizationManager.GetString("Main", "Magic Trackpad 2 Control Panel")
                : feedback.DialogKind == WinFormsApplyDialogKind.Warning
                    ? LocalizationManager.GetString("Main", "Magic Trackpad 2 Control Panel")
                    : LocalizationManager.GetString("Message.Error", "Error");

            MessageBoxIcon icon = feedback.DialogKind == WinFormsApplyDialogKind.Information
                ? MessageBoxIcon.Information
                : feedback.DialogKind == WinFormsApplyDialogKind.Warning
                    ? MessageBoxIcon.Warning
                    : MessageBoxIcon.Error;

            MessageBox.Show(message, title, MessageBoxButtons.OK, icon);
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
    }

    internal enum TransportReloadStatus
    {
        NotAttempted = 0,
        Succeeded = 1,
        NotPresent = 2,
        Failed = 3
    }

    internal readonly struct TransportReloadResult
    {
        public TransportReloadStatus Status { get; }
        public int? ErrorCode { get; }
        public string Detail { get; }

        public TransportReloadResult(TransportReloadStatus status, int? errorCode = null, string detail = null)
        {
            Status = status;
            ErrorCode = errorCode;
            Detail = detail;
        }

        public static TransportReloadResult NotAttempted()
        {
            return new TransportReloadResult(TransportReloadStatus.NotAttempted);
        }

        public static TransportReloadResult Succeeded()
        {
            return new TransportReloadResult(TransportReloadStatus.Succeeded);
        }

        public static TransportReloadResult NotPresent(string detail = null, int? errorCode = null)
        {
            return new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail);
        }

        public static TransportReloadResult Failed(string detail = null, int? errorCode = null)
        {
            return new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail);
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

    internal enum ApplyOutcome
    {
        Succeeded,
        PartialSuccess,
        Cancelled,
        Failed
    }

    internal sealed class WinFormsApplyResult
    {
        public ApplyOutcome Outcome { get; }
        public bool SettingsSaved { get; }
        public TransportReloadResult Usb { get; }
        public TransportReloadResult Bluetooth { get; }
        public string ErrorMessage { get; }

        public WinFormsApplyResult(
            ApplyOutcome outcome,
            bool settingsSaved,
            TransportReloadResult usb,
            TransportReloadResult bluetooth,
            string errorMessage = null)
        {
            Outcome = outcome;
            SettingsSaved = settingsSaved;
            Usb = usb;
            Bluetooth = bluetooth;
            ErrorMessage = errorMessage;
        }

        public string GetFailedTransportsDisplay()
        {
            bool usbFailed = Usb.Status == TransportReloadStatus.Failed;
            bool btFailed = Bluetooth.Status == TransportReloadStatus.Failed;

            if (usbFailed && btFailed)
                return "USB, Bluetooth";
            if (usbFailed)
                return "USB";
            if (btFailed)
                return "Bluetooth";
            return "";
        }

        public static WinFormsApplyResult FromReloadResults(TransportReloadResult usb, TransportReloadResult bluetooth)
        {
            bool anyFailed = usb.Status == TransportReloadStatus.Failed
                || bluetooth.Status == TransportReloadStatus.Failed;

            return new WinFormsApplyResult(
                anyFailed ? ApplyOutcome.PartialSuccess : ApplyOutcome.Succeeded,
                true,
                usb,
                bluetooth);
        }

        public static WinFormsApplyResult Cancelled()
        {
            return new WinFormsApplyResult(
                ApplyOutcome.Cancelled,
                false,
                TransportReloadResult.NotAttempted(),
                TransportReloadResult.NotAttempted());
        }

        public static WinFormsApplyResult Failed(string errorMessage = null)
        {
            return new WinFormsApplyResult(
                ApplyOutcome.Failed,
                false,
                TransportReloadResult.NotAttempted(),
                TransportReloadResult.NotAttempted(),
                errorMessage);
        }
    }

    internal enum WinFormsApplyDialogKind
    {
        None,
        Information,
        Warning,
        Error
    }

    internal readonly struct WinFormsApplyFeedback
    {
        public WinFormsApplyDialogKind DialogKind { get; }
        public string LocalizationKey { get; }
        public string FallbackTemplate { get; }
        public string FormatArg { get; }

        public WinFormsApplyFeedback(
            WinFormsApplyDialogKind dialogKind,
            string localizationKey,
            string fallbackTemplate,
            string formatArg)
        {
            DialogKind = dialogKind;
            LocalizationKey = localizationKey;
            FallbackTemplate = fallbackTemplate;
            FormatArg = formatArg;
        }

        public string FormatMessage(Func<string, string, string> localize)
        {
            if (LocalizationKey == null || FallbackTemplate == null)
                return "";

            string template = localize(LocalizationKey, FallbackTemplate);
            return FormatArg != null ? string.Format(template, FormatArg) : template;
        }
    }

    internal static class ElevatedApplyHelper
    {
        private const string ApplySettingsFlag = "--apply-settings";
        private const int ErrorCancelled = 1223;
        private const string TempFilePrefix = "AmtPtpControlPanel-WinForms-";
        private const string TempFileExtension = ".settings";
        private const long MaxPayloadBytes = 4096;

        internal const int ExitCodeInvalidPayload = 1;
        internal const int ExitCodeNotElevated = 2;
        internal const int ExitCodeSaveFailed = 3;
        internal const int ExitCodeTimedOut = 4;
        internal const int ExitCodeSavedMask = 0x100;

        internal static readonly TimeSpan DefaultElevatedProcessTimeout = TimeSpan.FromSeconds(15);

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

            exitCode = RunElevatedApply(
                payloadPath,
                IsRunningAsAdministrator,
                ApplyInProcess);

            return true;
        }

        internal static int RunElevatedApply(
            string payloadPath,
            Func<bool> isAdministrator,
            Func<WinFormsTrackpadSettings, WinFormsApplyResult> applyFunc)
        {
            string normalizedPath;
            if (!IsAllowedTempPayloadPath(payloadPath, out normalizedPath))
                return ExitCodeInvalidPayload;

            string content = ReadAndDeletePayload(normalizedPath);
            WinFormsTrackpadSettings settings;
            if (content == null || !TryDeserialize(content, out settings))
                return ExitCodeInvalidPayload;

            if (!isAdministrator())
                return ExitCodeNotElevated;

            try
            {
                WinFormsApplyResult result = applyFunc(settings);
                return EncodeExitCode(result);
            }
            catch
            {
                return ExitCodeSaveFailed;
            }
        }

        public static WinFormsApplyResult ApplyInProcess(WinFormsTrackpadSettings settings)
        {
            return ApplyInProcess(
                settings,
                SaveToRegistry,
                UsbDevice.ReloadSettingsWithResult,
                BtDevice.ReloadSettingsWithResult);
        }

        internal static WinFormsApplyResult ApplyInProcess(
            WinFormsTrackpadSettings settings,
            Action<WinFormsTrackpadSettings> saveAction,
            Func<TransportReloadResult> reloadUsb,
            Func<TransportReloadResult> reloadBluetooth)
        {
            if (!IsValid(settings))
                return WinFormsApplyResult.Failed("Invalid trackpad settings.");

            try
            {
                saveAction(settings);
            }
            catch (Exception ex)
            {
                return WinFormsApplyResult.Failed(ex.Message);
            }

            TransportReloadResult usbResult = reloadUsb();
            TransportReloadResult btResult = reloadBluetooth();
            return WinFormsApplyResult.FromReloadResults(usbResult, btResult);
        }

        internal static int EncodeExitCode(WinFormsApplyResult result)
        {
            if (result == null || !result.SettingsSaved)
                return ExitCodeSaveFailed;

            int usbBits = ((int)result.Usb.Status) & 0x03;
            int btBits = ((int)result.Bluetooth.Status) & 0x03;
            return ExitCodeSavedMask | (usbBits << 2) | btBits;
        }

        internal static WinFormsApplyResult DecodeExitCode(int exitCode)
        {
            if (exitCode == 0)
            {
                return WinFormsApplyResult.FromReloadResults(
                    TransportReloadResult.Succeeded(),
                    TransportReloadResult.Succeeded());
            }

            if ((exitCode & ~0x0F) == ExitCodeSavedMask)
            {
                TransportReloadStatus usbStatus = (TransportReloadStatus)((exitCode >> 2) & 0x03);
                TransportReloadStatus btStatus = (TransportReloadStatus)(exitCode & 0x03);

                if (usbStatus != TransportReloadStatus.NotAttempted &&
                    btStatus != TransportReloadStatus.NotAttempted)
                {
                    return WinFormsApplyResult.FromReloadResults(
                        new TransportReloadResult(usbStatus),
                        new TransportReloadResult(btStatus));
                }
            }

            if (exitCode == ExitCodeTimedOut)
                return WinFormsApplyResult.Failed("Timed out waiting for elevated apply helper.");

            return WinFormsApplyResult.Failed("Elevated apply failed with exit code " + exitCode + ".");
        }

        internal static WinFormsApplyFeedback BuildApplyFeedback(WinFormsApplyResult result)
        {
            switch (result.Outcome)
            {
                case ApplyOutcome.Succeeded:
                    return new WinFormsApplyFeedback(
                        WinFormsApplyDialogKind.None,
                        null,
                        null,
                        null);

                case ApplyOutcome.PartialSuccess:
                    return new WinFormsApplyFeedback(
                        WinFormsApplyDialogKind.Warning,
                        "Elevation.ApplyPartialReloadFailed",
                        "Settings were saved, but live reload failed for {0}. Reconnect your trackpad or restart to apply them.",
                        result.GetFailedTransportsDisplay());

                case ApplyOutcome.Cancelled:
                    return new WinFormsApplyFeedback(
                        WinFormsApplyDialogKind.Information,
                        "Elevation.ApplyCancelled",
                        "Administrator approval was canceled. Your changes were not applied.",
                        null);

                default:
                    return new WinFormsApplyFeedback(
                        WinFormsApplyDialogKind.Error,
                        "Elevation.ApplyFailed",
                        "Failed to apply driver settings with administrator privileges.",
                        null);
            }
        }

        public static WinFormsApplyResult ApplyElevated(WinFormsTrackpadSettings settings)
        {
            return ApplyElevated(settings, tempFilePath =>
            {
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
                        return ExitCodeSaveFailed;

                    if (!process.WaitForExit((int)DefaultElevatedProcessTimeout.TotalMilliseconds))
                        return ExitCodeTimedOut;

                    return process.ExitCode;
                }
            });
        }

        internal static WinFormsApplyResult ApplyElevated(
            WinFormsTrackpadSettings settings,
            Func<string, int> runElevatedProcess)
        {
            if (!IsValid(settings))
                return WinFormsApplyResult.Failed("Invalid trackpad settings.");

            string tempFilePath = CreateTempPayloadPath();
            try
            {
                File.WriteAllText(tempFilePath, Serialize(settings));
                int exitCode = runElevatedProcess(tempFilePath);
                return DecodeExitCode(exitCode);
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == ErrorCancelled)
                    return WinFormsApplyResult.Cancelled();

                return WinFormsApplyResult.Failed(ex.Message);
            }
            catch (Exception ex)
            {
                return WinFormsApplyResult.Failed(ex.Message);
            }
            finally
            {
                TryDeleteFile(tempFilePath);
            }
        }

        internal static string CreateTempPayloadPath()
        {
            return Path.Combine(
                Path.GetTempPath(),
                TempFilePrefix + Guid.NewGuid().ToString("N") + TempFileExtension);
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
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        internal const int ErrorTimeout = 1460;
        private const int ConnectTimeoutMs = 250;

        internal static readonly TimeSpan DefaultReloadTimeout = TimeSpan.FromSeconds(3);

        public static bool ReloadSettings()
        {
            return ReloadSettingsWithResult().Status == TransportReloadStatus.Succeeded;
        }

        internal static TransportReloadResult ReloadSettingsWithResult()
        {
            return ReloadSettingsWithResult(DefaultReloadTimeout);
        }

        internal static TransportReloadResult ReloadSettingsWithResult(TimeSpan timeout)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    try
                    {
                        pipe.Connect(ConnectTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        return ClassifyConnectException(ex);
                    }

                    return ReloadSettingsFromStream(pipe, timeout);
                }
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ReloadSettingsFromStream(Stream stream, TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);

            try
            {
                byte[] response = ExchangeCommandWithTimeout(stream, CmdReloadSettings, timeout);
                return ClassifyReloadResponse(response[0]);
            }
            catch (TimeoutException)
            {
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ClassifyConnectException(Exception ex)
        {
            if (ex is TimeoutException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.");

            if (ex is FileNotFoundException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.", ErrorFileNotFound);

            if (ex is UnauthorizedAccessException)
                return TransportReloadResult.Failed("Access denied to USB driver pipe.", ErrorAccessDenied);

            IOException ioEx = ex as IOException;
            if (ioEx != null)
            {
                int win32Code = ioEx.HResult & 0xFFFF;
                if (win32Code == ErrorFileNotFound || win32Code == ErrorPathNotFound)
                    return TransportReloadResult.NotPresent("USB driver pipe not present.", win32Code);

                return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ioEx.Message}", win32Code);
            }

            return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ex.Message}");
        }

        internal static TransportReloadResult ClassifyReloadResponse(byte status)
        {
            switch (status)
            {
                case StatusOk:
                    return TransportReloadResult.Succeeded();
                case StatusFail:
                    return TransportReloadResult.Failed("Driver reported failure.");
                case StatusUnknown:
                    return TransportReloadResult.Failed("Driver reported unknown command.");
                default:
                    return TransportReloadResult.Failed($"Unexpected status 0x{status:X2}.");
            }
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
                    ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    pipe.Connect(ConnectTimeoutMs);

                    byte[] response = ExchangeCommandWithTimeout(pipe, cmd, DefaultReloadTimeout);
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

        private static byte[] ExchangeCommandWithTimeout(Stream stream, byte cmd, TimeSpan timeout)
        {
            using (var cts = new CancellationTokenSource(timeout))
            using (cts.Token.Register(() =>
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }))
            {
                Task<byte[]> ioTask = ExchangeCommandAsync(stream, cmd, cts.Token);
                try
                {
                    if (!ioTask.Wait(timeout))
                    {
                        cts.Cancel();
                        TryDisposeStream(stream);
                        ObserveFaultedTask(ioTask);
                        throw new TimeoutException("Timed out waiting for driver pipe.");
                    }

                    return ioTask.Result;
                }
                catch (AggregateException ex)
                {
                    Exception inner = ex.InnerException ?? ex;
                    if (cts.IsCancellationRequested &&
                        (inner is OperationCanceledException || inner is ObjectDisposedException || inner is IOException))
                    {
                        TryDisposeStream(stream);
                        throw new TimeoutException("Timed out waiting for driver pipe.", inner);
                    }

                    throw inner;
                }
            }
        }

        private static void TryDisposeStream(Stream stream)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
            }
        }

        private static async Task<byte[]> ExchangeCommandAsync(Stream stream, byte cmd, CancellationToken cancellationToken)
        {
            byte[] command = new[] { cmd };
            await stream.WriteAsync(command, 0, 1, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var response = new byte[2];
            int read = 0;
            while (read < response.Length)
            {
                int n = await stream.ReadAsync(response, read, response.Length - read, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                    throw new IOException("Pipe closed before full response.");
                read += n;
            }

            if (read != 2)
                throw new IOException("Invalid size of response.");

            return response;
        }

        private static void ObserveFaultedTask(Task task)
        {
            task.ContinueWith(
                t => { var _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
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
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        internal static readonly TimeSpan DefaultReloadTimeout = TimeSpan.FromSeconds(3);
        private const int CancelWaitTimeoutMs = 250;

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

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(
            SafeFileHandle hFile,
            IntPtr lpOverlapped
        );

        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int ERROR_ACCESS_DENIED = 5;
        internal const int ERROR_IO_PENDING = 997;
        internal const int ERROR_TIMEOUT = 1460;

        internal interface IBtOverlappedIoctlTransport
        {
            bool TryOpen(out IDisposable handle, out int openError);
            bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError);
            bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout);
            bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError);
            void CancelIo(IDisposable handle, IntPtr overlapped);
        }

        private sealed class Win32BtOverlappedIoctlTransport : IBtOverlappedIoctlTransport
        {
            public static readonly Win32BtOverlappedIoctlTransport Instance = new Win32BtOverlappedIoctlTransport();

            public bool TryOpen(out IDisposable handle, out int openError)
            {
                SafeFileHandle hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero
                );

                if (hDevice.IsInvalid)
                {
                    openError = Marshal.GetLastWin32Error();
                    hDevice.Dispose();
                    handle = null;
                    return false;
                }

                openError = 0;
                handle = hDevice;
                return true;
            }

            public bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError)
            {
                bool success = DeviceIoControl(
                    (SafeFileHandle)handle,
                    code,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    out _,
                    overlapped
                );

                ioctlError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout)
            {
                return waitHandle.WaitOne(timeout);
            }

            public bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError)
            {
                bool success = GetOverlappedResult(
                    (SafeFileHandle)handle,
                    overlapped,
                    out _,
                    false
                );

                resultError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public void CancelIo(IDisposable handle, IntPtr overlapped)
            {
                CancelIoEx((SafeFileHandle)handle, overlapped);
            }
        }

        public static bool SendIoctl(uint code, bool showMessageBox = false)
        {
            return ExecuteIoctl(code, out _, false, showMessageBox);
        }

        public static bool SendIoctl(uint code, out uint result, bool showMessageBox = false)
        {
            return ExecuteIoctl(code, out result, true, showMessageBox);
        }

        internal static TransportReloadResult ReloadSettingsWithResult()
        {
            return SendIoctlWithResult(IOCTL_RELOAD_SETTINGS, DefaultReloadTimeout);
        }

        internal static TransportReloadResult SendIoctlWithResult(uint code)
        {
            return SendIoctlWithResult(code, DefaultReloadTimeout);
        }

        internal static TransportReloadResult SendIoctlWithResult(uint code, TimeSpan timeout)
        {
            return SendIoctlWithResult(code, timeout, Win32BtOverlappedIoctlTransport.Instance);
        }

        internal static TransportReloadResult SendIoctlWithResult(
            uint code,
            TimeSpan timeout,
            IBtOverlappedIoctlTransport transport)
        {
            if (timeout <= TimeSpan.Zero)
                return TransportReloadResult.Failed("Timed out waiting for Bluetooth driver reload.", ERROR_TIMEOUT);

            IDisposable handle = null;
            ManualResetEvent waitEvent = null;
            bool eventRefAdded = false;
            IntPtr pOverlapped = IntPtr.Zero;
            bool canFreeOverlapped = true;

            try
            {
                int openError;
                if (!transport.TryOpen(out handle, out openError) || handle == null)
                    return ClassifyOpenError(openError);

                waitEvent = new ManualResetEvent(false);
                waitEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

                int overlappedSize = Marshal.SizeOf(typeof(NativeOverlapped));
                pOverlapped = Marshal.AllocHGlobal(overlappedSize);
                NativeOverlapped overlapped = new NativeOverlapped
                {
                    EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                };
                Marshal.StructureToPtr(overlapped, pOverlapped, false);

                int ioctlError;
                if (transport.TryStartIoctl(handle, code, pOverlapped, out ioctlError))
                    return TransportReloadResult.Succeeded();

                if (ioctlError != ERROR_IO_PENDING)
                    return ClassifyIoctlError(ioctlError);

                if (transport.WaitForCompletion(waitEvent, timeout))
                {
                    int resultError;
                    if (transport.TryGetOverlappedResult(handle, pOverlapped, out resultError))
                        return TransportReloadResult.Succeeded();

                    return ClassifyIoctlError(resultError);
                }

                transport.CancelIo(handle, pOverlapped);
                if (!transport.WaitForCompletion(waitEvent, TimeSpan.FromMilliseconds(CancelWaitTimeoutMs)))
                {
                    canFreeOverlapped = false;
                }

                return TransportReloadResult.Failed("Timed out waiting for Bluetooth driver reload.", ERROR_TIMEOUT);
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Bluetooth IOCTL failed: {ex.Message}");
            }
            finally
            {
                if (handle != null)
                    handle.Dispose();

                if (canFreeOverlapped)
                {
                    if (pOverlapped != IntPtr.Zero)
                        Marshal.FreeHGlobal(pOverlapped);

                    if (waitEvent != null)
                    {
                        if (eventRefAdded)
                            waitEvent.SafeWaitHandle.DangerousRelease();

                        waitEvent.Dispose();
                    }
                }
            }
        }

        internal static TransportReloadResult ClassifyOpenError(int win32Error)
        {
            if (win32Error == ERROR_FILE_NOT_FOUND || win32Error == ERROR_PATH_NOT_FOUND)
                return TransportReloadResult.NotPresent("Bluetooth control device not present.", win32Error);

            if (win32Error == ERROR_ACCESS_DENIED)
                return TransportReloadResult.Failed("Access denied to Bluetooth control device.", win32Error);

            return TransportReloadResult.Failed($"Failed to open Bluetooth control device (Win32 error {win32Error}).", win32Error);
        }

        internal static TransportReloadResult ClassifyIoctlError(int win32Error)
        {
            return TransportReloadResult.Failed($"Bluetooth driver rejected command (Win32 error {win32Error}).", win32Error);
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
