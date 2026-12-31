using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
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
        private const uint BCM_SETSHIELD = 0x160C;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private readonly bool _isAdmin;
        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosing;
        private bool _loadStarted;
        private bool _isApplying;
        private bool _isUpdatingBattery;

        public Main()
        {
            InitializeComponent();
            _isAdmin = ElevatedApplyHelper.IsRunningAsAdministrator();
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
                    WinFormsTrackpadSettings settings;
                    if (!TryBuildSettings(out settings))
                        return;

                    if (_isAdmin)
                    {
                        WinFormsApplyResult result = await ElevatedApplyHelper.ApplyInProcessAsync(settings, ct);
                        if (_isClosing || IsDisposed || ct.IsCancellationRequested)
                            return;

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
                        WinFormsApplyResult result = await Task.Run(() => ElevatedApplyHelper.ApplyElevated(settings));
                        if (_isClosing || IsDisposed || ct.IsCancellationRequested)
                            return;

                        ShowApplyFeedback(result);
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

            if (!_isAdmin)
            {
                ctlApply.FlatStyle = FlatStyle.System;
                SendMessage(ctlApply.Handle, BCM_SETSHIELD, IntPtr.Zero, (IntPtr)1);
            }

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

        private bool TryBuildSettings(out WinFormsTrackpadSettings settings)
        {
            WinFormsTrackpadSettings s = new WinFormsTrackpadSettings();
            settings = s;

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
            return ApplyInProcessAsync(settings, CancellationToken.None).GetAwaiter().GetResult();
        }

        public static Task<WinFormsApplyResult> ApplyInProcessAsync(
            WinFormsTrackpadSettings settings,
            CancellationToken cancellationToken)
        {
            return ApplyInProcessAsync(
                settings,
                (s, ct) => Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    SaveToRegistry(s);
                }, ct),
                ct => DeviceIpcClient.Default.ReloadSettingsAsync(ct),
                cancellationToken);
        }

        internal static async Task<WinFormsApplyResult> ApplyInProcessAsync(
            WinFormsTrackpadSettings settings,
            Func<WinFormsTrackpadSettings, CancellationToken, Task> saveActionAsync,
            Func<CancellationToken, Task<DeviceReloadResult>> reloadAsync,
            CancellationToken cancellationToken)
        {
            if (!IsValid(settings))
                return WinFormsApplyResult.Failed("Invalid trackpad settings.");

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await saveActionAsync(settings, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return WinFormsApplyResult.Failed(ex.Message);
            }

            DeviceReloadResult reloadResult = await reloadAsync(cancellationToken).ConfigureAwait(false);
            TransportReloadResult usbResult = TransportReloadResult.FromIpc(
                reloadResult.UsbSucceeded,
                reloadResult.UsbFailureKind);
            TransportReloadResult btResult = TransportReloadResult.FromIpc(
                reloadResult.BluetoothSucceeded,
                reloadResult.BluetoothFailureKind);
            return WinFormsApplyResult.FromReloadResults(usbResult, btResult);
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
                    WriteValues((name, value) => keyParameters.SetValue(name, value), s);
                }
            }
        }

        internal static void WriteValues(Action<string, int> setValue, WinFormsTrackpadSettings s)
        {
            // Only write the settings the legacy WinForms UI can edit, preserving
            // newer keys such as InvertMovement, AllowNonAdminAccess, ThreeFingerDrag,
            // and ThreeFingerDragReleaseDelayMs.
            setValue("ButtonDisabled", s.ButtonDisabled);
            setValue("FeedbackClick", s.FeedbackClick);
            setValue("FeedbackRelease", s.FeedbackRelease);
            setValue("StopPressure", s.StopPressure);
            setValue("StopSize", s.StopSize);
            setValue("IgnoreButtonFinger", s.IgnoreButtonFinger);
            setValue("IgnoreNearFingers", s.IgnoreNearFingers);
            setValue("PalmRejection", s.PalmRejection);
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
