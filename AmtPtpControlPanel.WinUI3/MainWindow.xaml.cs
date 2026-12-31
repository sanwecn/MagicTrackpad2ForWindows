using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed partial class MainWindow : Window
    {
        private static readonly TimeSpan DriverRestartTimeout = TimeSpan.FromSeconds(15);
        private const int PreviewDebounceMs = 120;
        private const double MainPaneNarrowThresholdDip = 680;
        private const double LiveViewToolbarStackThresholdDip = 920;

        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosed;
        private bool _startupStarted;
        private bool _isApplying;
        private bool _isUpdatingBattery;
        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _checkingForUpdates;
        private bool _loadingSettings = true;
        private bool _showingResetDialog;
        private int _appliedAllowNonAdminAccess;
        private bool _isWindowVisible = true;
        private bool _isRefreshingDiagnostics;
        private bool _isRestartingDriver;
        private bool _isExportingDiagnostics;
        private ConnectionState _connectionState = ConnectionState.Probing;
        private BatteryProbeResult? _lastProbeResult;
        private IReadOnlyList<PnpDeviceInfo> _lastPnpDevices = Array.Empty<PnpDeviceInfo>();
        private readonly StringBuilder _recoveryLog = new StringBuilder();
        private HapticActuationStatus _previewStatus = HapticActuationStatus.Succeeded;
        private readonly HapticPreviewController _previewController;
        private readonly DispatcherQueueTimer _previewDebounceTimer;
        private readonly UpdateService _updateService = new UpdateService();
        private string? _installedDriverVersion;
        private string? _latestUpdateTag;
        private string? _latestUpdateUrl;
        private UpdateCheckResult? _lastManualUpdateResult;
        private IntPtr _hwnd;
        private WindowMinSizeSubclass? _minSizeSubclass;
        private bool? _mainPaneNarrow;
        private bool? _liveViewToolbarStacked;

        public MainWindow()
        {
            InitializeComponent();

            _previewController = new HapticPreviewController(
                DeviceIpcClient.Default.ActuateAsync,
                OnHapticPreviewCompleted);

            _previewDebounceTimer = DispatcherQueue.CreateTimer();
            _previewDebounceTimer.Interval = TimeSpan.FromMilliseconds(PreviewDebounceMs);
            _previewDebounceTimer.IsRepeating = false;
            _previewDebounceTimer.Tick += PreviewDebounceTimer_Tick;

            NavView.SelectedItem = NavMainItem;

            SystemBackdrop = new MicaBackdrop();
            Title = LocalizationManager.GetString("Main", "Magic Trackpad 2 Control Panel");

            // Extend the Mica backdrop into the title bar and make the header
            // the draggable title area so the caption bar matches the body.
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(HeaderPanel);

            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                AppWindowTitleBar titleBar = AppWindow.TitleBar;
                titleBar.BackgroundColor = Colors.Transparent;
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            }

            // Use the Magic Trackpad icon for the window (Alt+Tab, Task View,
            // taskbar) instead of the default generated WinUI icon. Load it
            // directly from the executable's embedded Win32 icon resource so we
            // never write to %TEMP% from an elevated process.
            try
            {
                IntPtr hModule = GetModuleHandleW(null);
                if (hModule != IntPtr.Zero)
                {
                    IntPtr hIcon = LoadImageW(
                        hModule,
                        IDI_APPLICATION,
                        IMAGE_ICON,
                        0,
                        0,
                        LR_DEFAULTSIZE | LR_SHARED);
                    if (hIcon != IntPtr.Zero)
                    {
                        AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(hIcon));
                    }
                }
            }
            catch
            {
                // The icon is cosmetic; keep the default if anything fails.
            }

            InstallMinSizeSubclass();

            RootGrid.Loaded += MainWindow_Loaded;
            RootGrid.ActualThemeChanged += (s, e) => UpdateTitleBarButtonColors();
            MainPane.SizeChanged += (s, e) => UpdateMainPaneLayout(e.NewSize.Width);
            LiveViewPane.SizeChanged += (s, e) => UpdateLiveViewLayout(e.NewSize.Width);
            VisibilityChanged += MainWindow_VisibilityChanged;
            Activated += MainWindow_Activated;
            AppWindow.Changed += AppWindow_Changed;
            Closed += MainWindow_Closed;
        }

        internal double GetDpiScale()
        {
            IntPtr hwnd = _hwnd != IntPtr.Zero ? _hwnd : WinRT.Interop.WindowNative.GetWindowHandle(this);
            return GetDpiScale(hwnd);
        }

        private static double GetDpiScale(IntPtr hwnd)
        {
            uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : WindowSizing.DefaultDpi;
            return WindowSizing.DpiToScale(dpi);
        }

        internal static (int Width, int Height) CalculateClampedPixelSize(
            double widthDip,
            double heightDip,
            double dpiScale,
            int workAreaWidth,
            int workAreaHeight)
        {
            return WindowSizing.CalculateClampedPixelSize(
                widthDip,
                heightDip,
                dpiScale,
                workAreaWidth,
                workAreaHeight);
        }

        private void InstallMinSizeSubclass()
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (_hwnd == IntPtr.Zero)
                return;

            _minSizeSubclass ??= new WindowMinSizeSubclass(GetMinimumWindowSizePx);
            _minSizeSubclass.Install(_hwnd);
        }

        private void UninstallMinSizeSubclass()
        {
            _minSizeSubclass?.Dispose();
        }

        private (int Width, int Height) GetMinimumWindowSizePx(IntPtr hwnd)
        {
            double scale = GetDpiScale(hwnd);
            int workAreaWidth = 0;
            int workAreaHeight = 0;

            try
            {
                DisplayArea? displayArea = DisplayArea.GetFromWindowId(
                    AppWindow.Id,
                    DisplayAreaFallback.Nearest);
                if (displayArea != null)
                {
                    RectInt32 workArea = displayArea.WorkArea;
                    workAreaWidth = workArea.Width;
                    workAreaHeight = workArea.Height;
                }
            }
            catch
            {
                // Fall back to unclamped DPI-scaled minimum size if DisplayArea is unavailable.
            }

            return WindowSizing.CalculateClampedPixelSize(
                WindowSizing.MinWindowWidthDip,
                WindowSizing.MinWindowHeightDip,
                scale,
                workAreaWidth,
                workAreaHeight);
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (_startupStarted || _isClosed)
                return;

            _startupStarted = true;

            UpdateTitleBarButtonColors();
            LoadAboutAndUpdateInfo();
            UpdateMainPaneLayout(MainPane.ActualWidth);
            UpdateLiveViewLayout(LiveViewPane.ActualWidth);
            ApplyLocalization();
            PopulateLanguageCombo();
            LoadLiveViewOptions();

            CancellationToken ct = _closeCts.Token;

            ApplyButton.IsEnabled = false;
            try
            {
                // Installing or updating the driver empties the USB driver's settings, so it
                // falls back to its defaults while Bluetooth keeps the user's settings. Copy
                // anything missing across and let the drivers pick it up.
                if (await SettingsService.SyncMissingValuesAsync(ct))
                {
                    await TrackpadDeviceProbe.ReloadDriversAsync(ct);
                }

                TrackpadSettings settings = await SettingsService.LoadAsync(ct);
                if (_isClosed || ct.IsCancellationRequested)
                    return;

                ApplySettingsToControls(settings);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                if (!_isClosed)
                    ApplyButton.IsEnabled = true;
            }

            await UpdateBatteryAsync(showErrorOnFailure: false);

            if (_updateService.CheckUpdatesOnStartup)
            {
                await CheckForUpdatesAsync(isStartupCheck: true);
            }
        }

        private void UpdateMainPaneLayout(double availableWidth)
        {
            if (availableWidth <= 0)
                return;

            bool narrow = availableWidth < MainPaneNarrowThresholdDip;
            if (_mainPaneNarrow == narrow)
                return;

            _mainPaneNarrow = narrow;

            if (narrow)
            {
                MacOSOptionsPanel.ColumnSpacing = 0;
                Grid.SetRow(SilentClicking, 1);
                Grid.SetColumn(SilentClicking, 0);
                Grid.SetColumnSpan(SilentClicking, 2);
                SilentClicking.VerticalAlignment = VerticalAlignment.Top;

                SetThresholdRowStacked(StopPressureGrid, StopPressureText, StopPressureInputGrid, StopPressureValue, stacked: true);
                SetThresholdRowStacked(StopSizeGrid, StopSizeText, StopSizeInputGrid, StopSizeValue, stacked: true);
            }
            else
            {
                MacOSOptionsPanel.ColumnSpacing = 48;
                Grid.SetRow(SilentClicking, 0);
                Grid.SetColumn(SilentClicking, 1);
                Grid.SetColumnSpan(SilentClicking, 1);
                SilentClicking.VerticalAlignment = VerticalAlignment.Center;

                SetThresholdRowStacked(StopPressureGrid, StopPressureText, StopPressureInputGrid, StopPressureValue, stacked: false);
                SetThresholdRowStacked(StopSizeGrid, StopSizeText, StopSizeInputGrid, StopSizeValue, stacked: false);
            }
        }

        private static void SetThresholdRowStacked(
            Grid rowGrid,
            TextBlock labelText,
            Grid inputGrid,
            NumberBox valueBox,
            bool stacked)
        {
            if (stacked)
            {
                rowGrid.ColumnSpacing = 0;
                Grid.SetColumnSpan(labelText, 2);
                Grid.SetRow(inputGrid, 1);
                Grid.SetColumn(inputGrid, 0);
                Grid.SetColumnSpan(inputGrid, 2);
                valueBox.Margin = new Thickness(0);
            }
            else
            {
                rowGrid.ColumnSpacing = 12;
                Grid.SetColumnSpan(labelText, 1);
                Grid.SetRow(inputGrid, 0);
                Grid.SetColumn(inputGrid, 1);
                Grid.SetColumnSpan(inputGrid, 1);
                valueBox.Margin = new Thickness(0, -6, 0, 0);
            }
        }

        private void UpdateLiveViewLayout(double availableWidth)
        {
            if (availableWidth <= 0)
                return;

            bool stacked = availableWidth < LiveViewToolbarStackThresholdDip;
            if (_liveViewToolbarStacked == stacked)
                return;

            _liveViewToolbarStacked = stacked;

            if (stacked)
            {
                LiveViewToolbarPanel.Orientation = Orientation.Vertical;
                LiveViewToolbarPanel.Spacing = 12;
            }
            else
            {
                LiveViewToolbarPanel.Orientation = Orientation.Horizontal;
                LiveViewToolbarPanel.Spacing = 24;
            }
        }

        private void NavView_Loaded(object sender, RoutedEventArgs e)
        {
            // NavigationView can reset IsPaneOpen when its template is first applied,
            // so close the pane once it is loaded to ensure it starts minimized.
            DispatcherQueue.TryEnqueue(() =>
            {
                NavView.IsPaneOpen = false;
                LocalizeSettingsNavItem();
            });
        }

        private void LocalizeSettingsNavItem()
        {
            if (NavView.SettingsItem is NavigationViewItem settingsItem)
            {
                settingsItem.Content = T("Section.Settings", "Settings");
            }
        }

        private void PopulateLanguageCombo()
        {
            _updatingLanguageCombo = true;

            LanguageComboBox.Items.Clear();
            foreach (string code in LocalizationManager.AvailableLanguages)
            {
                LanguageComboBox.Items.Add(new ComboBoxItem
                {
                    Content = GetLanguageDisplayName(code),
                    Tag = code
                });
            }

            foreach (ComboBoxItem item in LanguageComboBox.Items)
            {
                if (string.Equals(item.Tag as string, LocalizationManager.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    LanguageComboBox.SelectedItem = item;
                    break;
                }
            }

            _updatingLanguageCombo = false;
        }

        private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingLanguageCombo)
                return;

            if (LanguageComboBox.SelectedItem is ComboBoxItem item && item.Tag is string code)
            {
                LocalizationManager.SetLanguage(code);
                ApplyLocalization();
            }
        }

        private static string GetLanguageDisplayName(string code)
        {
            return code switch
            {
                "it" => "Italiano",
                "es" => "Español",
                "fr" => "Français",
                "de" => "Deutsch",
                "pt" => "Português",
                "ru" => "Русский",
                "zh" => "中文",
                "ja" => "日本語",
                "ko" => "한국어",
                _ => "English"
            };
        }

        private void UpdateTitleBarButtonColors()
        {
            if (!AppWindowTitleBar.IsCustomizationSupported())
                return;

            AppWindowTitleBar titleBar = AppWindow.TitleBar;
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            Windows.UI.Color foreground = dark ? Colors.White : Colors.Black;

            titleBar.ButtonForegroundColor = foreground;
            titleBar.ButtonHoverForegroundColor = foreground;
            titleBar.ButtonPressedForegroundColor = foreground;
            titleBar.ButtonInactiveForegroundColor = Colors.Gray;
        }

        private static string T(string key, string fallback) =>
            LocalizationManager.GetString(key, fallback);

        private void ApplyLocalization()
        {
            Title = T("Main", "Magic Trackpad 2 Control Panel");
            TitleText.Text = Title;

            ClickFeedbackTitle.Text = T("Section.ClickFeedback", "Click feedback");
            MacOSClickOptions.Content = T("ctlMacOSClickOptions", "Standard macOS click");
            SilentClicking.Content = T("ctlSilentClicking", "Silent clicking");
            ClickStrengthLabel.Text = T("Section.ClickStrength", "Click strength");
            LightLabel.Text = T("ctlLightLabel", "Light");
            MediumLabel.Text = T("ctlMediumLabel", "Medium");
            FirmLabel.Text = T("ctlFirmLabel", "Firm");
            TestClickLabel.Text = T("ctlTestClick", "Test click");
            PreviewHintText.Text = T("Preview.LiveHint", "Changes preview on your trackpad immediately. Click Apply to save.");
            MaximumPreviewCapNote.Text = T("Preview.SafetyCapNote", "Preview strength is capped for hardware safety.");
            DisableFeedback.Content = T("ctlDisableFeedback", "Disable haptic feedback and force touch button completely");
            MaximumFeedback.Content = T("ctlMaximumFeedback", "Maximum haptic feedback (very clicky and loud)");
            UpdatePreviewStatusText();

            LiftFingerTitle.Text = T("groupBox3", "When you lift your finger");
            StopDoNothing.Content = T("ctlStopDoNothing", "Do nothing");
            StopPressureText.Text = T("ctlStopPressure", "Stop the pointer if the pressure is less than or equal to");
            StopPressureLabelText.Text = T("ctlStopPressureLabel", "on the 0-255 pressure scale (0 means no pressure; 0 is recommended)");
            StopSizeText.Text = T("ctlStopSize", "Stop the pointer if the size of the touch area is less than or equal to");
            StopSizeLabelText.Text = T("ctlStopSizeLabel", "on the 0-255 touch area scale (7 is recommended)");
            AutomationProperties.SetName(StopPressureValue, T("Accessible.StopPressureValue", "Pressure threshold (0 to 255)"));
            AutomationProperties.SetName(StopSizeValue, T("Accessible.StopSizeValue", "Touch area size threshold (0 to 255)"));
            OpenLiveViewDetailsButton.Content = T("ctlOpenLiveViewDetails", "Measure live values in Live view");

            OtherOptionsTitle.Text = T("groupBox4", "Touch and advanced options");
            IgnoreNearFingers.Content = T("ctlIgnoreNearFingers", "Ignore input from fingers not touching the trackpad surface");
            IgnoreNearFingersDescription.Text = T("ctlIgnoreNearFingersDesc", "Prevents hovering fingers from moving the pointer before they make contact.");
            IgnoreButtonFingerText.Text = T("ctlIgnoreButtonFinger", "Ignore input from the finger used to click the force touch button (useful for dragging, if you use your thumb to click the button and your index finger to move the pointer, for example)");
            PalmRejection.Content = T("ctlPalmRejection", "Palm rejection");
            PalmRejectionDescription.Text = T("ctlPalmRejectionDesc", "Ignores accidental palm touches while resting your hand on the trackpad.");
            InvertMovementText.Text = T("ctlInvertMovement", "Invert up/down and left/right (for upside-down use)");
            ThreeFingerDragText.Text = T("ctlThreeFingerDrag", "Enable three-finger dragging");
            ThreeFingerDragDelayText.Text = T("ctlThreeFingerDragDelay", "Release delay after lifting fingers");
            ThreeFingerDragDelayUnitText.Text = T("ctlThreeFingerDragDelayUnit", "ms (allows repositioning fingers for long drags)");
            AutomationProperties.SetName(ThreeFingerDragDelayValue, T("Accessible.ThreeFingerDragDelayValue", "Three-finger drag release delay in milliseconds (0 to 5000)"));
            AllowNonAdminAccessText.Text = T("ctlAllowNonAdminAccess", "ADVANCED: Let non-admin apps communicate with the drivers");
            AllowNonAdminAccessDescription.Text = T("ctlAllowNonAdminAccessDesc", "Allows standard-user utilities to read trackpad status. Reconnect the trackpad or restart the driver after applying.");
            ReconnectInfoBar.Message = T("Message.AllowNonAdminReconnect", "Changes to non-admin driver access take effect after you reconnect the trackpad or restart the driver.");

            AppSettingsTitle.Text = T("Section.AppSettings", "App settings");
            LanguageLabel.Text = T("ctlLanguage", "UI language");
            LanguageDescriptionText.Text = T("ctlLanguageDesc", "Changes take effect immediately and are saved automatically.");
            LocalizeSettingsNavItem();

            RenderConnectionState();
            UpdateBatteryButton.Content = T("ctlBatteryUpdate", "Update Battery");
            BatteryDiagnosticsLink.Content = T("Diagnostics.OpenLink", "Open Diagnostics and Recovery");

            ApplyWarningInfoBar.Title = T("Warning.ReloadFailedTitle", "Settings saved, but no active driver confirmed reload");
            ApplyWarningInfoBar.Message = T("Warning.ReloadFailedMessage", "Your settings were written to the registry, but neither the USB nor Bluetooth trackpad driver responded. Open Diagnostics and Recovery to inspect or restart the driver.");
            ApplyWarningDiagnosticsButton.Content = T("Section.Diagnostics", "Diagnostics and Recovery");

            NavMainItem.Content = T("Section.Main", "Main");
            NavLiveViewItem.Content = T("Section.LiveView", "Live view");
            NavDiagnosticsItem.Content = T("Section.Diagnostics", "Diagnostics and Recovery");
            NavGitHubItem.Content = T("Link.GitHub", "Project on GitHub");

            DiagnosticsDevicesTitle.Text = T("Diagnostics.DevicesTitle", "Detected Magic Trackpad 2 Devices");
            RefreshDiagnosticsButton.Content = T("Diagnostics.Refresh", "Refresh");
            DiagnosticsNoDevicesText.Text = T("Diagnostics.NoDevices", "No Apple Magic Trackpad 2 PnP device instances were detected.");
            DiagnosticsRecoveryTitle.Text = T("Diagnostics.RecoveryTitle", "Driver Recovery");
            DiagnosticsRecoveryDescription.Text = T("Diagnostics.RecoveryDescription", "Restart matched Apple Magic Trackpad 2 USB (MI_01) and Bluetooth (Col01) PnP driver instances (PID_0265 / PID_0324) and re-check trackpad connectivity.");
            RestartTargetsTitle.Text = T("Diagnostics.RestartTargetsTitle", "Target device(s) to restart:");
            RestartDriverButton.Content = T("Diagnostics.RestartDriver", "Restart Trackpad Driver");
            RestartRecoveryInfoBar.Title = T("Diagnostics.RestartRemainsDisabledTitle", "Trackpad driver remains disabled");
            OpenDeviceManagerButton.Content = T("Diagnostics.OpenDeviceManager", "Open Device Manager");
            DiagnosticsExportTitle.Text = T("Diagnostics.ExportTitle", "Diagnostic Logs and Support");
            DiagnosticsExportDescription.Text = T("Diagnostics.ExportDescription", "Export a redacted diagnostic ZIP (device status, driver versions, settings, System event excerpts, and setupapi.dev.log excerpts) or copy a plain-text summary for GitHub issues.");
            ExportDiagnosticsButton.Content = T("Diagnostics.ExportZip", "Export Diagnostics ZIP");
            CopySummaryButton.Content = T("Diagnostics.CopySummary", "Copy Summary");
            RenderDiagnosticsDevices(_lastPnpDevices);
            UpdateDiagnosticsConnectionSummary();

            PadColorLabel.Text = T("LiveView.PadColor", "Trackpad color");
            PadColorWhite.Content = T("LiveView.PadWhite", "White");
            PadColorBlack.Content = T("LiveView.PadBlack", "Black");
            ShowHoverCheckBox.Content = T("LiveView.ShowHover", "Show fingers hovering over the surface");
            ShowDetailsCheckBox.Content = T("LiveView.ShowDetails", "Show touch details");
            LiveViewStopWarning.Text = string.Format(
                T("LiveView.StopWarning", "Fingers may look stuck as they lift, because \"{0}\" is not set to \"{1}\"."),
                T("groupBox3", "When you lift your finger"),
                T("ctlStopDoNothing", "Do nothing"));
            LiveView.ApplyLocalization();

            ResetDefaultsButton.Content = T("ctlResetDefaults", "Reset to defaults");
            TouchpadSettingsButton.Content = T("ctlTouchpadSettings", "Windows Touchpad Settings");
            ApplyButton.Content = T("ctlApply", "Apply");

            AboutTitle.Text = T("Section.About", "About and updates");
            AppVersionLabel.Text = T("About.AppVersion", "Control Panel version");
            DriverVersionLabel.Text = T("About.DriverVersion", "Driver version");
            DriverVersionValue.Text = _installedDriverVersion ?? T("About.DriverNotInstalled", "Not installed");
            UpdateChannelLabel.Text = T("About.UpdateChannel", "Update channel");
            UpdateChannelValue.Text = _updateService.Channel.RepositorySlug;
            CheckUpdatesButton.Content = T("About.CheckUpdates", "Check for updates");
            CheckUpdatesOnStartupCheckBox.Content = T("About.CheckOnStartup", "Check for updates on startup");
            UpdateDownloadButton.Content = T("About.DownloadUpdate", "Download update");

            if (_latestUpdateTag != null)
            {
                UpdateInfoBar.Title = T("About.UpdateBannerTitle", "Update available");
                UpdateInfoBar.Message = string.Format(
                    T("About.UpdateBannerMessage", "Version {0} is available on {1}."),
                    _latestUpdateTag,
                    _updateService.Channel.RepositorySlug);
            }

            if (_checkingForUpdates)
            {
                UpdateStatusText.Text = T("About.Checking", "Checking for updates...");
            }
            else if (_lastManualUpdateResult != null)
            {
                UpdateStatusText.Text = FormatUpdateStatus(_lastManualUpdateResult);
            }

            UpdateAllSummaries();
        }

        private void ApplySettingsToControls(TrackpadSettings s)
        {
            _appliedAllowNonAdminAccess = s.AllowNonAdminAccess != 0 ? 1 : 0;
            ApplySettingsToUi(s);
            UpdateLiveViewStopWarning(s.StopPressure != -1 || s.StopSize != -1);
        }

        private void LoadAboutAndUpdateInfo()
        {
            AppVersionValue.Text = _updateService.CurrentVersion;
            _installedDriverVersion = UpdateService.GetInstalledDriverVersion();
            DriverVersionValue.Text = _installedDriverVersion ?? T("About.DriverNotInstalled", "Not installed");
            UpdateChannelValue.Text = _updateService.Channel.RepositorySlug;
            CheckUpdatesOnStartupCheckBox.IsChecked = _updateService.CheckUpdatesOnStartup;
        }

        private void CheckUpdatesOnStartupCheckBox_Click(object sender, RoutedEventArgs e)
        {
            _updateService.CheckUpdatesOnStartup = CheckUpdatesOnStartupCheckBox.IsChecked == true;
        }

        private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(isStartupCheck: false);
        }

        private void UpdateDownloadButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_updateService.IsSafeReleaseUrl(_latestUpdateUrl))
                return;

            try
            {
                Process.Start(new ProcessStartInfo(_latestUpdateUrl!)
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // Opening the browser is best-effort only.
            }
        }

        private void UpdateInfoBar_CloseButtonClick(InfoBar sender, object args)
        {
            if (!string.IsNullOrWhiteSpace(_latestUpdateTag))
            {
                _updateService.DismissUpdate(_latestUpdateTag);
            }
        }

        private async Task CheckForUpdatesAsync(bool isStartupCheck)
        {
            if (_checkingForUpdates || _isClosed)
                return;

            _checkingForUpdates = true;
            CheckUpdatesButton.IsEnabled = false;
            if (!isStartupCheck)
            {
                UpdateStatusText.Text = T("About.Checking", "Checking for updates...");
            }

            try
            {
                UpdateCheckResult result = await _updateService.CheckForUpdatesAsync(
                    isStartupCheck,
                    _closeCts.Token);

                if (_isClosed)
                    return;

                if (!isStartupCheck)
                {
                    _lastManualUpdateResult = result;
                    UpdateStatusText.Text = FormatUpdateStatus(result);
                }

                if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease != null)
                {
                    _latestUpdateTag = result.LatestRelease.TagName;
                    _latestUpdateUrl = result.LatestRelease.HtmlUrl;

                    UpdateInfoBar.Title = T("About.UpdateBannerTitle", "Update available");
                    UpdateInfoBar.Message = string.Format(
                        T("About.UpdateBannerMessage", "Version {0} is available on {1}."),
                        result.LatestRelease.TagName,
                        result.Channel.RepositorySlug);
                    UpdateInfoBar.IsOpen = true;
                }
            }
            catch (OperationCanceledException)
            {
                // Window closed while checking for updates.
            }
            finally
            {
                _checkingForUpdates = false;
                if (!_isClosed)
                {
                    CheckUpdatesButton.IsEnabled = true;
                }
            }
        }

        private string FormatUpdateStatus(UpdateCheckResult result)
        {
            return result.Status switch
            {
                UpdateCheckStatus.UpdateAvailable when result.LatestRelease != null =>
                    string.Format(
                        T("About.UpdateAvailable", "Update available: {0}"),
                        result.LatestRelease.TagName),
                UpdateCheckStatus.UpToDate =>
                    T("About.UpToDate", "You're up to date."),
                UpdateCheckStatus.UnknownCurrentVersion =>
                    T("About.UnknownCurrentVersion", "Could not determine the current version."),
                UpdateCheckStatus.NoPublishedRelease =>
                    string.Format(
                        T("About.NoPublishedRelease", "No published releases are available on {0} yet."),
                        result.Channel.RepositorySlug),
                UpdateCheckStatus.RateLimited =>
                    T("About.ErrorRateLimited", "GitHub rate limit reached. Please try again later."),
                _ =>
                    T("About.ErrorOffline", "Could not check for updates. Check your internet connection.")
            };
        }

        private void ApplySettingsToUi(TrackpadSettings s)
        {
            _loadingSettings = true;
            try
            {
                if (s.ButtonDisabled != 0)
                {
                    ClickModeRadioButtons.SelectedItem = DisableFeedback;
                    SilentClicking.IsChecked = false;
                }
                else if (s.FeedbackClick == 0xffffff && s.FeedbackRelease == 0xffffff)
                {
                    ClickModeRadioButtons.SelectedItem = MaximumFeedback;
                    SilentClicking.IsChecked = false;
                }
                else
                {
                    ClickModeRadioButtons.SelectedItem = MacOSClickOptions;

                    SilentClicking.IsChecked = (s.FeedbackClick & 0xffff00) == 0 && (s.FeedbackRelease & 0xffff00) == 0;

                    if ((s.FeedbackClick & 0x0000ff) == 0x15 && (s.FeedbackRelease & 0x0000ff) == 0x10)
                        FeedbackSlider.Value = 0;
                    else if ((s.FeedbackClick & 0x0000ff) == 0x1e && (s.FeedbackRelease & 0x0000ff) == 0x18)
                        FeedbackSlider.Value = 2;
                    else
                        FeedbackSlider.Value = 1;
                }

                if (s.StopPressure == -1 && s.StopSize == -1)
                {
                    StopDoNothing.IsChecked = true;
                    StopPressureValue.Value = 0;
                    StopSizeValue.Value = 7;
                }
                else if (s.StopPressure != -1)
                {
                    StopPressure.IsChecked = true;
                    StopPressureValue.Value = SettingsUiLogic.ClampThreshold(s.StopPressure);
                    StopSizeValue.Value = 7;
                }
                else
                {
                    StopSize.IsChecked = true;
                    StopPressureValue.Value = 0;
                    StopSizeValue.Value = SettingsUiLogic.ClampThreshold(s.StopSize);
                }

                IgnoreButtonFinger.IsChecked = s.IgnoreButtonFinger != 0;
                IgnoreNearFingers.IsChecked = s.IgnoreNearFingers != 0;
                PalmRejection.IsChecked = s.PalmRejection != 0;
                InvertMovement.IsChecked = s.InvertMovement != 0;
                ThreeFingerDrag.IsChecked = s.ThreeFingerDrag != 0;
                ThreeFingerDragDelayValue.Value = SettingsUiLogic.ClampThreeFingerDragDelay(s.ThreeFingerDragReleaseDelayMs);
                AllowNonAdminAccess.IsChecked = s.AllowNonAdminAccess != 0;
            }
            finally
            {
                _loadingSettings = false;
            }

            _previewDebounceTimer.Stop();
            _previewController.CancelPending();
            ClearPreviewStatus();
            UpdateClickControlsState();
            UpdateLiftControlsState();
            UpdateThreeFingerDragControlsState();
            UpdateAllSummaries();
        }

        private void LoadLiveViewOptions()
        {
            _updatingLiveViewOptions = true;

            PadColorComboBox.SelectedItem = LiveViewSettings.DarkPad ? PadColorBlack : PadColorWhite;
            ShowHoverCheckBox.IsChecked = LiveViewSettings.ShowHover;
            ShowDetailsCheckBox.IsChecked = LiveViewSettings.ShowDetails;

            LiveView.DarkPad = LiveViewSettings.DarkPad;
            LiveView.ShowHover = LiveViewSettings.ShowHover;
            LiveView.ShowDetails = LiveViewSettings.ShowDetails;

            _updatingLiveViewOptions = false;
        }

        // With a pointer stop selected, the driver holds a finger's reported position
        // still while it lifts, so the live view shows it stuck in place for a moment.
        private void UpdateLiveViewStopWarning(bool pointerStopEnabled)
        {
            LiveViewStopWarning.Visibility = pointerStopEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private void MainWindow_VisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
        {
            _isWindowVisible = args.Visible;
            UpdateLiveViewState();
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            LiveViewLifecycle.HandleActivated(
                LiveView,
                isActivated: args.WindowActivationState != WindowActivationState.Deactivated,
                shouldRun: ShouldRunLiveView,
                getWindowHandle: () => WinRT.Interop.WindowNative.GetWindowHandle(this));
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPresenterChange || args.DidVisibilityChange)
                UpdateLiveViewState();
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            _isClosed = true;
            _previewDebounceTimer.Stop();
            _previewController.Dispose();
            _closeCts.Cancel();
            VisibilityChanged -= MainWindow_VisibilityChanged;
            Activated -= MainWindow_Activated;
            AppWindow.Changed -= AppWindow_Changed;
            UninstallMinSizeSubclass();
            LiveView.Shutdown();
        }

        private bool ShouldRunLiveView()
        {
            if (_isClosed || !ReferenceEquals(NavView.SelectedItem, NavLiveViewItem))
                return false;

            if (!_isWindowVisible || !AppWindow.IsVisible)
                return false;

            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
                return false;

            return true;
        }

        private void UpdateLiveViewState()
        {
            LiveViewLifecycle.SyncState(
                LiveView,
                ShouldRunLiveView(),
                () => WinRT.Interop.WindowNative.GetWindowHandle(this));
        }

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.IsSettingsSelected)
            {
                UpdateLiveViewState();
                MainPane.Visibility = Visibility.Collapsed;
                LiveViewPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Collapsed;
                SettingsPane.Visibility = Visibility.Visible;
            }
            else if (ReferenceEquals(args.SelectedItem, NavLiveViewItem))
            {
                MainPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Collapsed;
                SettingsPane.Visibility = Visibility.Collapsed;
                LiveViewPane.Visibility = Visibility.Visible;
                UpdateLiveViewState();
            }
            else if (ReferenceEquals(args.SelectedItem, NavDiagnosticsItem))
            {
                UpdateLiveViewState();
                MainPane.Visibility = Visibility.Collapsed;
                LiveViewPane.Visibility = Visibility.Collapsed;
                SettingsPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Visible;
                _ = RefreshDiagnosticsAsync();
            }
            else if (ReferenceEquals(args.SelectedItem, NavMainItem))
            {
                UpdateLiveViewState();
                LiveViewPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Collapsed;
                SettingsPane.Visibility = Visibility.Collapsed;
                MainPane.Visibility = Visibility.Visible;
            }
        }

        private void OpenDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        {
            NavigateToDiagnostics();
        }

        private void NavigateToDiagnostics()
        {
            NavView.SelectedItem = NavDiagnosticsItem;
        }

        private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (ReferenceEquals(args.InvokedItemContainer, NavLiveViewItem))
            {
                UpdateLiveViewState();
                return;
            }

            if (!ReferenceEquals(args.InvokedItemContainer, NavGitHubItem) || _showingGitHubDialog)
                return;

            _showingGitHubDialog = true;
            try
            {
                ContentDialog dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = T("Message.OpenGitHubTitle", "Open project webpage"),
                    Content = T("Message.OpenGitHubMessage", "This will open the project's GitHub page in your web browser."),
                    PrimaryButtonText = T("Message.OK", "OK"),
                    CloseButtonText = T("Message.Cancel", "Cancel"),
                    DefaultButton = ContentDialogButton.Primary
                };

                ContentDialogResult result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary)
                    return;

                Process.Start(new ProcessStartInfo("https://github.com/vitoplantamura/MagicTrackpad2ForWindows")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // Opening the browser is best-effort only.
            }
            finally
            {
                _showingGitHubDialog = false;
            }
        }

        private void PadColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingLiveViewOptions)
                return;

            bool dark = ReferenceEquals(PadColorComboBox.SelectedItem, PadColorBlack);
            LiveView.DarkPad = dark;
            LiveViewSettings.DarkPad = dark;
        }

        private void LiveViewOption_Click(object sender, RoutedEventArgs e)
        {
            bool showHover = ShowHoverCheckBox.IsChecked == true;
            bool showDetails = ShowDetailsCheckBox.IsChecked == true;

            LiveView.ShowHover = showHover;
            LiveView.ShowDetails = showDetails;
            LiveViewSettings.ShowHover = showHover;
            LiveViewSettings.ShowDetails = showDetails;
        }

        private void ClickModeRadioButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings)
                return;

            _previewDebounceTimer.Stop();
            _previewController.CancelPending();
            ClearPreviewStatus();
            UpdateClickControlsState();
            UpdateClickSummary();
        }

        private void FeedbackSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateClickSummary();
            ScheduleDebouncedPreview();
        }

        private void ClickOptionsControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateClickSummary();
            ScheduleDebouncedPreview();
        }

        private void UpdateClickControlsState()
        {
            ClickMode mode = GetSelectedClickMode();
            bool macEnabled = mode == ClickMode.StandardMacOS;
            bool maxEnabled = mode == ClickMode.MaximumFeedback;

            SilentClicking.IsEnabled = macEnabled;
            FeedbackSlider.IsEnabled = macEnabled;
            MacOSOptionsPanel.Opacity = macEnabled ? 1.0 : 0.5;
            TestClickButton.IsEnabled = macEnabled || maxEnabled;
            PreviewHintText.Visibility = macEnabled ? Visibility.Visible : Visibility.Collapsed;
            MaximumPreviewCapNote.Visibility = maxEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private ClickMode GetSelectedClickMode()
        {
            if (ReferenceEquals(ClickModeRadioButtons.SelectedItem, DisableFeedback) || DisableFeedback.IsChecked == true)
                return ClickMode.Disabled;
            if (ReferenceEquals(ClickModeRadioButtons.SelectedItem, MaximumFeedback) || MaximumFeedback.IsChecked == true)
                return ClickMode.MaximumFeedback;
            return ClickMode.StandardMacOS;
        }

        private void ScheduleDebouncedPreview()
        {
            if (_isClosed || _loadingSettings || GetSelectedClickMode() != ClickMode.StandardMacOS)
                return;

            _previewDebounceTimer.Stop();
            _previewDebounceTimer.Start();
        }

        private void PreviewDebounceTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            if (_isClosed || _loadingSettings || GetSelectedClickMode() != ClickMode.StandardMacOS)
                return;

            TriggerHapticPreview(forMaximumOption: false);
        }

        private void TestClickButton_Click(object sender, RoutedEventArgs e)
        {
            ClickMode mode = GetSelectedClickMode();
            if (_isClosed || mode == ClickMode.Disabled)
                return;

            _previewDebounceTimer.Stop();
            TriggerHapticPreview(forMaximumOption: mode == ClickMode.MaximumFeedback);
        }

        private void TriggerHapticPreview(bool forMaximumOption)
        {
            if (_isClosed || GetSelectedClickMode() == ClickMode.Disabled)
                return;

            int feedbackClick = GetSelectedFeedbackClick();
            if (feedbackClick == 0)
                return;

            _previewController.Enqueue((uint)feedbackClick, forMaximumOption);
        }

        private void OnHapticPreviewCompleted(bool forMaximumOption, HapticActuationStatus status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed)
                    return;

                _previewStatus = status;
                UpdatePreviewStatusText();
            });
        }

        private void ClearPreviewStatus()
        {
            _previewStatus = HapticActuationStatus.Succeeded;
            UpdatePreviewStatusText();
        }

        private void UpdatePreviewStatusText()
        {
            string text = FormatPreviewStatus(_previewStatus);
            PreviewStatusText.Text = text;
            PreviewStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FormatPreviewStatus(HapticActuationStatus status)
        {
            return status switch
            {
                HapticActuationStatus.NoDevice => T("Preview.NoDevice", "No connected Magic Trackpad 2 found to preview click."),
                HapticActuationStatus.AccessDenied => T("Preview.AccessDenied", "Access to the trackpad driver was denied. Run as administrator or enable non-admin access."),
                HapticActuationStatus.Busy => T("Preview.Busy", "Trackpad is busy. Try again in a moment."),
                HapticActuationStatus.Failed => T("Preview.Failed", "Could not send haptic preview to the trackpad."),
                _ => ""
            };
        }

        private int GetSelectedFeedbackClick()
        {
            ClickMode mode = GetSelectedClickMode();
            return ComputeFeedbackClick(
                disableFeedback: mode == ClickMode.Disabled,
                maximumFeedback: mode == ClickMode.MaximumFeedback,
                sliderValue: FeedbackSlider.Value,
                silentClicking: SilentClicking.IsChecked == true);
        }

        internal static int ComputeFeedbackClick(bool disableFeedback, bool maximumFeedback, double sliderValue, bool silentClicking)
        {
            if (disableFeedback)
                return 0;

            if (maximumFeedback)
                return 0xffffff;

            int strength = (int)Math.Round(sliderValue);
            int feedbackClick = strength == 0 ? 0x040415 : strength == 1 ? 0x060617 : 0x08081e;

            if (silentClicking)
                feedbackClick &= 0x0000ff;

            return feedbackClick;
        }

        private void StopOptions_Checked(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            if (sender is not RadioButton radio || radio.IsChecked != true)
                return;

            UpdateLiftControlsState();
            UpdateLiftSummary();
        }

        private void UpdateLiftControlsState()
        {
            StopPressureValue.IsEnabled = StopPressure.IsChecked == true;
            StopSizeValue.IsEnabled = StopSize.IsChecked == true;
        }

        private void UpdateThreeFingerDragControlsState()
        {
            ThreeFingerDragDelayValue.IsEnabled = ThreeFingerDrag.IsChecked == true;
        }

        private void ThreeFingerDrag_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateThreeFingerDragControlsState();
            UpdateAdvancedSummary();
        }

        private void LiftThresholdValue_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_loadingSettings)
                return;

            UpdateLiftSummary();
        }

        private void OpenLiveViewDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            _updatingLiveViewOptions = true;
            ShowDetailsCheckBox.IsChecked = true;
            _updatingLiveViewOptions = false;

            LiveView.ShowDetails = true;
            LiveViewSettings.ShowDetails = true;
            NavView.SelectedItem = NavLiveViewItem;
        }

        private void AdvancedOption_Click(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateAdvancedSummary();
        }

        private void UpdateAllSummaries()
        {
            UpdateClickSummary();
            UpdateLiftSummary();
            UpdateAdvancedSummary();
        }

        private void UpdateClickSummary()
        {
            int strength = (int)Math.Round(FeedbackSlider.Value);
            ClickStrengthReadoutText.Text = SettingsUiLogic.FormatClickStrengthName(strength, T);
            ClickFeedbackSummaryText.Text = SettingsUiLogic.FormatClickFeedbackSummary(
                GetSelectedClickMode(),
                strength,
                SilentClicking.IsChecked == true,
                T);
        }

        private void UpdateLiftSummary()
        {
            LiftFingerMode mode = StopPressure.IsChecked == true
                ? LiftFingerMode.StopPressure
                : StopSize.IsChecked == true
                    ? LiftFingerMode.StopSize
                    : LiftFingerMode.DoNothing;

            int pressure = TryReadInt(StopPressureValue, out int p) ? p : 0;
            int size = TryReadInt(StopSizeValue, out int sz) ? sz : 7;

            LiftFingerSummaryText.Text = SettingsUiLogic.FormatLiftFingerSummary(mode, pressure, size, T);
        }

        private void UpdateAdvancedSummary()
        {
            OtherOptionsSummaryText.Text = SettingsUiLogic.FormatAdvancedOptionsSummary(
                IgnoreNearFingers.IsChecked == true,
                PalmRejection.IsChecked == true,
                IgnoreButtonFinger.IsChecked == true,
                InvertMovement.IsChecked == true,
                ThreeFingerDrag.IsChecked == true,
                AllowNonAdminAccess.IsChecked == true,
                T);
        }

        private async void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_showingResetDialog)
                return;

            _showingResetDialog = true;
            try
            {
                ContentDialog dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = T("Message.ResetDefaultsTitle", "Reset to defaults"),
                    Content = T("Message.ResetDefaultsMessage", "Restore all trackpad settings to their default values? Click Apply afterwards to save the changes."),
                    PrimaryButtonText = T("ctlResetDefaults", "Reset to defaults"),
                    CloseButtonText = T("Message.Cancel", "Cancel"),
                    DefaultButton = ContentDialogButton.Close
                };

                ContentDialogResult result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    ApplySettingsToUi(new TrackpadSettings());
                }
            }
            finally
            {
                _showingResetDialog = false;
            }
        }

        private async void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isApplying || _isClosed)
                return;

            _isApplying = true;
            ApplyButton.IsEnabled = false;
            CancellationToken ct = _closeCts.Token;

            try
            {
                bool pointerStopEnabled = StopDoNothing.IsChecked != true;
                int newAllowNonAdminAccess = AllowNonAdminAccess.IsChecked == true ? 1 : 0;
                if (await SaveSettingsAsync(ct))
                {
                    DriverReloadResult reload = await TrackpadDeviceProbe.ReloadDriversAsync(ct);
                    if (!_isClosed && !ct.IsCancellationRequested)
                    {
                        UpdateLiveViewStopWarning(pointerStopEnabled);

                        if (!reload.AnyReloaded)
                        {
                            ApplyWarningInfoBar.Title = T("Warning.ReloadFailedTitle", "Settings saved, but no active driver confirmed reload");
                            ApplyWarningInfoBar.Message = T("Warning.ReloadFailedMessage", "Your settings were written to the registry, but neither the USB nor Bluetooth trackpad driver responded. Open Diagnostics and Recovery to inspect or restart the driver.");
                            ApplyWarningInfoBar.IsOpen = true;
                        }
                        else
                        {
                            ApplyWarningInfoBar.IsOpen = false;
                        }

                        if (SettingsUiLogic.ShouldShowReconnectNotice(_appliedAllowNonAdminAccess, newAllowNonAdminAccess))
                        {
                            _appliedAllowNonAdminAccess = newAllowNonAdminAccess;
                            ReconnectInfoBar.IsOpen = true;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isApplying = false;
                if (!_isClosed)
                    ApplyButton.IsEnabled = true;
            }
        }

        private void TouchpadSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // Opening Windows Settings is best-effort only.
            }
        }

        private async void UpdateBatteryButton_Click(object sender, RoutedEventArgs e)
        {
            await UpdateBatteryAsync(showErrorOnFailure: true);
        }

        private async Task UpdateBatteryAsync(bool showErrorOnFailure)
        {
            if (_isUpdatingBattery || _isClosed)
                return;

            _isUpdatingBattery = true;
            UpdateBatteryButton.IsEnabled = false;
            _connectionState = ConnectionState.Probing;
            RenderConnectionState();
            CancellationToken ct = _closeCts.Token;

            try
            {
                BatteryProbeResult result = await TrackpadDeviceProbe.ProbeConnectionAsync(ct);
                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _lastProbeResult = result;
                _connectionState = result.State;
                RenderConnectionState();
                UpdateDiagnosticsConnectionSummary();

                if (result.State != ConnectionState.Connected && showErrorOnFailure)
                {
                    string message = result.TimedOut
                        ? T("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : result.State == ConnectionState.Error && !string.IsNullOrEmpty(result.ErrorDetail)
                            ? string.Format(T("Message.ConnectionError", "Error communicating with Magic Trackpad 2 driver: {0}"), result.ErrorDetail)
                            : T("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found.");

                    await ShowErrorAsync(T("Message.Error", "Error"), message);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _isUpdatingBattery = false;
                if (!_isClosed)
                    UpdateBatteryButton.IsEnabled = true;
            }
        }

        private void RenderConnectionState()
        {
            switch (_connectionState)
            {
                case ConnectionState.Probing:
                    BatteryIcon.Glyph = "\uE895";
                    BatteryProgressBar.ShowError = false;
                    BatteryProgressBar.IsIndeterminate = true;
                    BatteryProgressBar.Value = 0;
                    BatteryTitle.Text = string.Format("{0} — {1}",
                        T("Section.Battery", "Battery"),
                        T("Connection.Probing", "Probing..."));
                    BatteryStatusText.Text = T("Connection.ProbingDetail", "Checking trackpad connection over Bluetooth and USB...");
                    BatteryDiagnosticsLink.Visibility = Visibility.Collapsed;
                    break;

                case ConnectionState.Connected when _lastProbeResult?.BatteryLevel is uint level && _lastProbeResult.Transport != null:
                    BatteryProgressBar.ShowError = false;
                    BatteryProgressBar.IsIndeterminate = false;
                    BatteryProgressBar.Value = level;

                    int bucket = Math.Clamp((int)Math.Round(level / 10.0, MidpointRounding.AwayFromZero), 0, 10);
                    int glyphCode = _lastProbeResult.Transport == "USB" ? 0xF5FD + bucket : 0xF5F2 + bucket;
                    BatteryIcon.Glyph = ((char)glyphCode).ToString();

                    BatteryTitle.Text = string.Format("{0} ({1}%)", T("Section.Battery", "Battery"), level);
                    BatteryStatusText.Text = string.Format(
                        T("Battery.LastUpdated", "Battery ({0}) --- LAST UPDATED: {1}"),
                        _lastProbeResult.Transport,
                        _lastProbeResult.Timestamp.ToString(CultureInfo.CurrentCulture));
                    BatteryDiagnosticsLink.Visibility = Visibility.Collapsed;
                    break;

                case ConnectionState.Error:
                    BatteryIcon.Glyph = "\uE783";
                    BatteryProgressBar.IsIndeterminate = false;
                    BatteryProgressBar.ShowError = true;
                    BatteryProgressBar.Value = 100;
                    BatteryTitle.Text = string.Format("{0} — {1}",
                        T("Section.Battery", "Battery"),
                        T("Connection.Error", "Error"));
                    BatteryStatusText.Text = !string.IsNullOrEmpty(_lastProbeResult?.ErrorDetail)
                        ? string.Format(T("Connection.ErrorDetail", "Driver communication error: {0}"), _lastProbeResult.ErrorDetail)
                        : T("Connection.ErrorGeneric", "Unable to communicate with the Magic Trackpad 2 driver.");
                    BatteryDiagnosticsLink.Visibility = Visibility.Visible;
                    break;

                default: // Disconnected
                    BatteryIcon.Glyph = "\uE996";
                    BatteryProgressBar.IsIndeterminate = false;
                    BatteryProgressBar.ShowError = false;
                    BatteryProgressBar.Value = 0;
                    BatteryTitle.Text = string.Format("{0} — {1}",
                        T("Section.Battery", "Battery"),
                        T("Connection.Disconnected", "Disconnected"));
                    BatteryStatusText.Text = T("Connection.DisconnectedDetail", "No Magic Trackpad 2 responded over Bluetooth or USB.");
                    BatteryDiagnosticsLink.Visibility = Visibility.Visible;
                    break;
            }
        }

        private async void RefreshDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDiagnosticsAsync();
        }

        private async Task RefreshDiagnosticsAsync()
        {
            if (_isRefreshingDiagnostics)
                return;

            _isRefreshingDiagnostics = true;
            RefreshDiagnosticsButton.IsEnabled = false;
            DiagnosticsLoadingBar.Visibility = Visibility.Visible;

            try
            {
                Task<IReadOnlyList<PnpDeviceInfo>> pnpTask = PnpDeviceService.EnumerateTrackpadDevicesAsync();
                Task probeTask = UpdateBatteryAsync(showErrorOnFailure: false);
                await Task.WhenAll(pnpTask, probeTask);

                _lastPnpDevices = await pnpTask;
                RenderDiagnosticsDevices(_lastPnpDevices);
                UpdateDiagnosticsConnectionSummary();
            }
            catch (Exception ex)
            {
                DiagnosticsNoDevicesText.Text = string.Format(
                    T("Diagnostics.ScanError", "Failed to enumerate PnP devices: {0}"),
                    ex.Message);
                DiagnosticsNoDevicesText.Visibility = Visibility.Visible;
            }
            finally
            {
                DiagnosticsLoadingBar.Visibility = Visibility.Collapsed;
                RefreshDiagnosticsButton.IsEnabled = true;
                _isRefreshingDiagnostics = false;
            }
        }

        private void UpdateDiagnosticsConnectionSummary()
        {
            string summary = _connectionState switch
            {
                ConnectionState.Probing => T("Connection.ProbingDetail", "Checking trackpad connection over Bluetooth and USB..."),
                ConnectionState.Connected when _lastProbeResult?.BatteryLevel is uint level && _lastProbeResult.Transport != null =>
                    string.Format(
                        T("Diagnostics.ConnectionConnected", "Live driver probe: Connected via {0} ({1}% battery)."),
                        _lastProbeResult.Transport,
                        level),
                ConnectionState.Error =>
                    string.Format(
                        T("Diagnostics.ConnectionError", "Live driver probe: Error ({0})."),
                        _lastProbeResult?.ErrorDetail ?? T("Connection.Error", "Error")),
                _ => T("Diagnostics.ConnectionDisconnected", "Live driver probe: Disconnected (no USB or Bluetooth driver responded).")
            };

            DiagnosticsConnectionSummary.Text = summary;
        }

        private void RenderDiagnosticsDevices(IReadOnlyList<PnpDeviceInfo> devices)
        {
            DiagnosticsDeviceListPanel.Children.Clear();
            RenderRestartTargetsPreview(devices);

            if (devices.Count == 0)
            {
                DiagnosticsNoDevicesText.Text = T("Diagnostics.NoDevices", "No Apple Magic Trackpad 2 PnP device instances were detected.");
                DiagnosticsNoDevicesText.Visibility = Visibility.Visible;
                return;
            }

            DiagnosticsNoDevicesText.Visibility = Visibility.Collapsed;

            string driverLabel = T("Diagnostics.FieldDriver", "Driver");
            string statusLabel = T("Diagnostics.FieldStatus", "PnP Status");
            string problemLabel = T("Diagnostics.FieldProblem", "Problem Code");
            string instanceLabel = T("Diagnostics.FieldInstanceId", "Instance ID");
            string unknownText = T("Diagnostics.Unknown", "Unknown");

            foreach (PnpDeviceInfo device in devices)
            {
                Border card = new Border
                {
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = TryGetResource<Brush>("CardStrokeColorDefaultBrush"),
                    Background = TryGetResource<Brush>("LayerFillColorDefaultBrush")
                };

                Style? captionStyle = TryGetResource<Style>("CaptionTextBlockStyle");
                Brush? secondaryBrush = TryGetResource<Brush>("TextFillColorSecondaryBrush");

                StackPanel stack = new StackPanel { Spacing = 4 };

                stack.Children.Add(new TextBlock
                {
                    Text = $"[{device.Transport}] {device.FriendlyName}",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });

                string driverInfo = string.IsNullOrWhiteSpace(device.DriverVersion)
                    ? unknownText
                    : string.IsNullOrWhiteSpace(device.DriverProvider)
                        ? device.DriverVersion
                        : $"{device.DriverVersion} ({device.DriverProvider})";

                if (!string.IsNullOrWhiteSpace(device.Service))
                    driverInfo = $"{driverInfo} — {device.Service}";

                stack.Children.Add(new TextBlock
                {
                    Text = $"{driverLabel}: {driverInfo}",
                    Style = captionStyle,
                    TextWrapping = TextWrapping.Wrap
                });

                stack.Children.Add(new TextBlock
                {
                    Text = $"{statusLabel}: {device.StatusSummary}  |  {problemLabel}: {device.ProblemDescription}",
                    Style = captionStyle,
                    TextWrapping = TextWrapping.Wrap
                });

                stack.Children.Add(new TextBlock
                {
                    Text = $"{instanceLabel}: {device.InstanceId}",
                    Style = captionStyle,
                    Foreground = secondaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });

                card.Child = stack;
                DiagnosticsDeviceListPanel.Children.Add(card);
            }
        }

        private void RenderRestartTargetsPreview(IReadOnlyList<PnpDeviceInfo> devices)
        {
            IReadOnlyList<PnpDeviceInfo> targets = PnpHardwareIdMatcher.SelectRestartTargets(devices);
            if (targets.Count == 0)
            {
                RestartTargetsPreviewText.Text = T("Diagnostics.RestartTargetsNone", "No present supported Magic Trackpad 2 target detected.");
                return;
            }

            RestartTargetsPreviewText.Text = PnpHardwareIdMatcher.FormatRestartTargetsPreview(targets);
        }

        private static T? TryGetResource<T>(string key) where T : class
        {
            if (Application.Current?.Resources != null &&
                Application.Current.Resources.TryGetValue(key, out object? value) &&
                value is T typed)
            {
                return typed;
            }

            return null;
        }

        private async void RestartDriverButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isRestartingDriver || PnpDeviceService.IsRestartInProgress)
            {
                RestartDriverStatusText.Text = T(
                    "Diagnostics.RestartAlreadyInProgress",
                    "A previous driver restart is still finishing in the background. Please wait before trying again.");
                RestartDriverStatusText.Visibility = Visibility.Visible;
                return;
            }

            _isRestartingDriver = true;
            RestartDriverButton.IsEnabled = false;
            RefreshDiagnosticsButton.IsEnabled = false;
            RestartDriverProgressRing.IsActive = true;
            RestartDriverProgressRing.Visibility = Visibility.Visible;
            RestartDriverStatusText.Text = T("Diagnostics.Restarting", "Restarting matched Magic Trackpad 2 PnP driver instance(s)...");
            RestartDriverStatusText.Visibility = Visibility.Visible;

            try
            {
                IReadOnlyList<PnpDeviceInfo> currentDevices = await PnpDeviceService.EnumerateTrackpadDevicesAsync();
                _lastPnpDevices = currentDevices;
                RenderDiagnosticsDevices(_lastPnpDevices);

                IReadOnlyList<PnpDeviceInfo> targets = PnpHardwareIdMatcher.SelectRestartTargets(currentDevices);
                if (targets.Count == 0)
                {
                    string msg = T("Diagnostics.RestartNoTargets", "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                    return;
                }

                string targetsPreview = PnpHardwareIdMatcher.FormatRestartTargetsPreview(targets);
                ContentDialog confirmDialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = T("Diagnostics.RestartConfirmTitle", "Restart Trackpad Driver"),
                    Content = new TextBlock
                    {
                        Text = string.Format(
                            T("Diagnostics.RestartConfirmMessage", "The following matched Magic Trackpad 2 driver instance(s) will be restarted:\n\n{0}\n\nContinue?"),
                            targetsPreview),
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    PrimaryButtonText = T("Diagnostics.RestartConfirmAction", "Restart"),
                    CloseButtonText = T("Message.Cancel", "Cancel"),
                    DefaultButton = ContentDialogButton.Close
                };

                RestartDriverProgressRing.IsActive = false;
                RestartDriverProgressRing.Visibility = Visibility.Collapsed;

                ContentDialogResult confirmResult = await confirmDialog.ShowAsync();
                if (confirmResult != ContentDialogResult.Primary)
                {
                    RestartDriverStatusText.Visibility = Visibility.Collapsed;
                    return;
                }

                RestartDriverProgressRing.IsActive = true;
                RestartDriverProgressRing.Visibility = Visibility.Visible;
                RestartRecoveryInfoBar.IsOpen = false;
                RestartDriverStatusText.Text = T("Diagnostics.Restarting", "Restarting matched Magic Trackpad 2 PnP driver instance(s)...");
                RestartDriverStatusText.Visibility = Visibility.Visible;

                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Starting PnP driver restart for {targets.Count} target(s)...");
                foreach (PnpDeviceInfo target in targets)
                {
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Target: [{target.Transport}] {target.InstanceId}");
                }

                PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(targets, DriverRestartTimeout);

                if (result.AlreadyInProgress)
                {
                    string msg = T(
                        "Diagnostics.RestartAlreadyInProgress",
                        "A previous driver restart is still finishing in the background. Please wait before trying again.");
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                }
                else if (result.MatchedCount == 0)
                {
                    string msg = T("Diagnostics.RestartNoTargets", "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                }
                else
                {
                    List<PnpDeviceRestartOutcome> disabledOutcomes = new List<PnpDeviceRestartOutcome>();
                    List<PnpDeviceRestartOutcome> unknownOutcomes = new List<PnpDeviceRestartOutcome>();
                    foreach (PnpDeviceRestartOutcome outcome in result.Outcomes)
                    {
                        string prefix = outcome.Succeeded
                            ? "OK"
                            : outcome.RemainsDisabled
                                ? "DISABLED"
                                : outcome.DisabledStateUnknown
                                    ? "UNKNOWN"
                                    : outcome.TimedOut
                                        ? "TIMEOUT"
                                        : "FAILED";
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [{prefix}] [{outcome.Transport}] {outcome.InstanceId}: {outcome.Message}");
                        if (outcome.RemainsDisabled)
                        {
                            disabledOutcomes.Add(outcome);
                            if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                            {
                                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [RECOVERY] {outcome.RecoveryGuidance}");
                            }
                        }
                        else if (outcome.DisabledStateUnknown)
                        {
                            unknownOutcomes.Add(outcome);
                            if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                            {
                                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [RECOVERY] {outcome.RecoveryGuidance}");
                            }
                        }
                    }

                    // Give Windows a brief moment to finish starting the re-enabled driver before probing.
                    await Task.Delay(1200);

                    await RefreshDiagnosticsAsync();

                    if (disabledOutcomes.Count > 0)
                    {
                        RestartDriverStatusText.Text = T(
                            "Diagnostics.RestartRemainsDisabled",
                            "Trackpad driver could not be re-enabled and may remain disabled. Follow the recovery steps below.");
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Error;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartRemainsDisabledTitle",
                            "Trackpad driver remains disabled");
                        RestartRecoveryInfoBar.Message = string.Join(
                            "\n\n",
                            disabledOutcomes.Select(o =>
                                string.IsNullOrWhiteSpace(o.RecoveryGuidance)
                                    ? $"{o.InstanceId}: {o.Message}"
                                    : $"{o.Message}\n{o.RecoveryGuidance}"));
                        RestartRecoveryInfoBar.IsOpen = true;
                    }
                    else if (unknownOutcomes.Count > 0)
                    {
                        RestartDriverStatusText.Text = T(
                            "Diagnostics.RestartUnknownState",
                            "The driver restart timed out before confirming whether the device was disabled. Wait for the background operation to finish or check Device Manager.");
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Warning;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartUnknownStateTitle",
                            "Trackpad driver restart timed out");
                        RestartRecoveryInfoBar.Message = string.Join(
                            "\n\n",
                            unknownOutcomes.Select(o =>
                                string.IsNullOrWhiteSpace(o.RecoveryGuidance)
                                    ? $"{o.InstanceId}: {o.Message}"
                                    : $"{o.Message}\n{o.RecoveryGuidance}"));
                        RestartRecoveryInfoBar.IsOpen = true;
                    }
                    else if (result.TimedOut)
                    {
                        RestartDriverStatusText.Text = T("Diagnostics.RestartTimeout", "Driver restart timed out. Check the recovery log below.");
                    }
                    else if (result.AllSucceeded)
                    {
                        RestartDriverStatusText.Text = string.Format(
                            T("Diagnostics.RestartSucceeded", "Restarted {0} trackpad driver instance(s) and refreshed connection status."),
                            result.SucceededCount);
                    }
                    else
                    {
                        RestartDriverStatusText.Text = string.Format(
                            T("Diagnostics.RestartPartial", "Restarted {0} of {1} trackpad driver instance(s). See log for details."),
                            result.SucceededCount,
                            result.MatchedCount);
                    }

                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Post-restart probe: {_connectionState}" +
                        (_lastProbeResult?.BatteryLevel is uint level ? $" ({_lastProbeResult.Transport}, {level}%)" : ""));
                }
            }
            catch (Exception ex)
            {
                string err = string.Format(T("Diagnostics.RestartError", "Driver restart failed: {0}"), ex.Message);
                RestartDriverStatusText.Text = err;
                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
            }
            finally
            {
                RestartDriverProgressRing.IsActive = false;
                RestartDriverProgressRing.Visibility = Visibility.Collapsed;
                RefreshDiagnosticsButton.IsEnabled = true;

                if (PnpDeviceService.IsRestartInProgress)
                {
                    // Keep the restart button disabled until the lingering PnP worker actually exits.
                    RestartDriverButton.IsEnabled = false;
                    MonitorBackgroundRestartCompletionAsync();
                }
                else
                {
                    RestartDriverButton.IsEnabled = true;
                    _isRestartingDriver = false;
                }
            }
        }

        private async void MonitorBackgroundRestartCompletionAsync()
        {
            try
            {
                await PnpDeviceService.WaitForActiveRestartToExitAsync();
            }
            catch
            {
                // Best-effort wait; re-check live guard state on the UI thread.
            }

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (PnpDeviceService.IsRestartInProgress)
                    return;

                _isRestartingDriver = false;
                RestartDriverButton.IsEnabled = true;
                RefreshDiagnosticsButton.IsEnabled = true;
                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] " + T(
                    "Diagnostics.RestartBackgroundFinished",
                    "Background PnP restart finished. Refreshing device and connection status..."));
                await RefreshDiagnosticsAsync();
            });
        }

        private void OpenDeviceManagerButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("devmgmt.msc")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] ERROR opening Device Manager: {ex.Message}");
            }
        }

        private void AppendRecoveryLog(string line)
        {
            if (_recoveryLog.Length > 0)
                _recoveryLog.AppendLine();

            _recoveryLog.Append(line);
            DiagnosticsRecoveryLogBox.Text = _recoveryLog.ToString();
            DiagnosticsRecoveryLogBox.Visibility = Visibility.Visible;
        }

        private async void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isExportingDiagnostics)
                return;

            string defaultFileName = $"MagicTrackpad2-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? targetPath = NativeFileSaveDialog.ShowZipSaveDialog(
                hwnd,
                defaultFileName,
                T("Diagnostics.ExportZip", "Export Diagnostics ZIP"));

            if (string.IsNullOrWhiteSpace(targetPath))
                return;

            _isExportingDiagnostics = true;
            ExportDiagnosticsButton.IsEnabled = false;
            CopySummaryButton.IsEnabled = false;
            ExportProgressRing.IsActive = true;
            ExportProgressRing.Visibility = Visibility.Visible;
            DiagnosticsExportStatusText.Text = T("Diagnostics.Exporting", "Collecting and exporting diagnostic archive...");
            DiagnosticsExportStatusText.Visibility = Visibility.Visible;

            try
            {
                DiagnosticsBundle bundle = await DiagnosticsService.CollectAsync(
                    _lastProbeResult,
                    _lastPnpDevices.Count > 0 ? _lastPnpDevices : null,
                    _recoveryLog.ToString());

                await DiagnosticsService.ExportZipAsync(bundle, targetPath);

                DiagnosticsExportStatusText.Text = string.Format(
                    T("Diagnostics.ExportSuccess", "Diagnostics archive saved to: {0}"),
                    targetPath);
            }
            catch (Exception ex)
            {
                DiagnosticsExportStatusText.Text = string.Format(
                    T("Diagnostics.ExportError", "Failed to export diagnostics archive: {0}"),
                    ex.Message);
            }
            finally
            {
                ExportProgressRing.IsActive = false;
                ExportProgressRing.Visibility = Visibility.Collapsed;
                ExportDiagnosticsButton.IsEnabled = true;
                CopySummaryButton.IsEnabled = true;
                _isExportingDiagnostics = false;
            }
        }

        private async void CopySummaryButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isExportingDiagnostics)
                return;

            _isExportingDiagnostics = true;
            ExportDiagnosticsButton.IsEnabled = false;
            CopySummaryButton.IsEnabled = false;
            ExportProgressRing.IsActive = true;
            ExportProgressRing.Visibility = Visibility.Visible;
            DiagnosticsExportStatusText.Text = T("Diagnostics.Copying", "Collecting diagnostic summary...");
            DiagnosticsExportStatusText.Visibility = Visibility.Visible;

            try
            {
                DiagnosticsBundle bundle = await DiagnosticsService.CollectAsync(
                    _lastProbeResult,
                    _lastPnpDevices.Count > 0 ? _lastPnpDevices : null,
                    _recoveryLog.ToString());

                string summary = DiagnosticsService.FormatPlainTextSummary(bundle);

                DataPackage package = new DataPackage();
                package.SetText(summary);
                Clipboard.SetContent(package);
                Clipboard.Flush();

                DiagnosticsExportStatusText.Text = T("Diagnostics.CopySuccess", "Redacted diagnostic summary copied to the clipboard.");
            }
            catch (Exception ex)
            {
                DiagnosticsExportStatusText.Text = string.Format(
                    T("Diagnostics.CopyError", "Failed to copy diagnostic summary: {0}"),
                    ex.Message);
            }
            finally
            {
                ExportProgressRing.IsActive = false;
                ExportProgressRing.Visibility = Visibility.Collapsed;
                ExportDiagnosticsButton.IsEnabled = true;
                CopySummaryButton.IsEnabled = true;
                _isExportingDiagnostics = false;
            }
        }

        private async Task<bool> SaveSettingsAsync(CancellationToken cancellationToken)
        {
            TrackpadSettings s = new TrackpadSettings();

            ClickMode clickMode = GetSelectedClickMode();
            s.FeedbackClick = GetSelectedFeedbackClick();

            if (clickMode == ClickMode.Disabled)
            {
                s.ButtonDisabled = 1;
                s.FeedbackRelease = 0;
            }
            else if (clickMode == ClickMode.MaximumFeedback)
            {
                s.ButtonDisabled = 0;
                s.FeedbackRelease = 0xffffff;
            }
            else
            {
                s.ButtonDisabled = 0;

                int strength = (int)Math.Round(FeedbackSlider.Value);
                s.FeedbackRelease = strength == 0 ? 0x000010 : strength == 1 ? 0x000014 : 0x020218;

                if (SilentClicking.IsChecked == true)
                    s.FeedbackRelease &= 0x0000ff;
            }

            if (StopDoNothing.IsChecked == true)
            {
                s.StopPressure = -1;
                s.StopSize = -1;
            }
            else if (StopPressure.IsChecked == true)
            {
                s.StopSize = -1;

                if (!TryReadInt(StopPressureValue, out s.StopPressure) || !SettingsUiLogic.IsValidThreshold(s.StopPressure))
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.PressureInvalid", "Pressure must be between 0 and 255."));
                    return false;
                }
            }
            else
            {
                s.StopPressure = -1;

                if (!TryReadInt(StopSizeValue, out s.StopSize) || !SettingsUiLogic.IsValidThreshold(s.StopSize))
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.SizeInvalid", "Touch area size must be between 0 and 255."));
                    return false;
                }
            }

            s.IgnoreButtonFinger = IgnoreButtonFinger.IsChecked == true ? 1 : 0;
            s.IgnoreNearFingers = IgnoreNearFingers.IsChecked == true ? 1 : 0;
            s.PalmRejection = PalmRejection.IsChecked == true ? 1 : 0;
            s.InvertMovement = InvertMovement.IsChecked == true ? 1 : 0;
            s.ThreeFingerDrag = ThreeFingerDrag.IsChecked == true ? 1 : 0;
            if (!TryReadInt(ThreeFingerDragDelayValue, out s.ThreeFingerDragReleaseDelayMs) ||
                !SettingsUiLogic.IsValidThreeFingerDragDelay(s.ThreeFingerDragReleaseDelayMs))
            {
                await ShowErrorAsync(
                    T("Message.Error", "Error"),
                    T("Message.ThreeFingerDragDelayInvalid", "Release delay must be between 0 and 5000 ms."));
                return false;
            }
            s.AllowNonAdminAccess = AllowNonAdminAccess.IsChecked == true ? 1 : 0;

            try
            {
                await SettingsService.SaveAsync(s, cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (!_isClosed && !cancellationToken.IsCancellationRequested)
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        string.Format(T("Message.RegistryWriteError", "Error writing to the registry: {0}"), ex.Message));
                }
                return false;
            }
        }

        private static bool TryReadInt(NumberBox box, out int value)
        {
            value = 0;

            double v = box.Value;
            if (double.IsNaN(v))
                return false;

            value = (int)Math.Round(v);
            return true;
        }

        private async Task ShowErrorAsync(string title, string message)
        {
            if (_isClosed || RootGrid.XamlRoot == null)
                return;

            ContentDialog dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = title,
                Content = message,
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close
            };

            await dialog.ShowAsync();
        }

        private const uint IMAGE_ICON = 1;
        private const uint LR_DEFAULTSIZE = 0x00000040;
        private const uint LR_SHARED = 0x00008000;
        private static readonly IntPtr IDI_APPLICATION = new IntPtr(32512);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [LibraryImport("user32.dll")]
        private static partial uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadImageW(
            IntPtr hInst,
            IntPtr lpszName,
            uint uType,
            int cxDesired,
            int cyDesired,
            uint fuLoad);
    }
}
