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

        private readonly bool _isAdmin;

        private enum SettingsValidationError
        {
            None,
            PressureInvalid,
            SizeInvalid,
            ThreeFingerDragDelayInvalid
        }

        private sealed record LastApplyContext(
            DeviceReloadResult? ReloadResult,
            bool AllowNonAdminChanged,
            string? RegistryError,
            bool ElevationCancelled = false,
            string? ElevationError = null,
            ApplyRetryAction ElevationRetryAction = ApplyRetryAction.None);

        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosed;
        private bool _startupStarted;
        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _settingsLoadFailed;
        private SettingsConflictState _conflicts = new(false);
        private bool _checkingForUpdates;
        private bool _loadingSettings = true;
        private bool _showingResetDialog;
        private bool _isDirty;
        private bool _isApplying;
        private TrackpadSettings? _savedSettings;
        private LastApplyContext? _lastApplyContext;
        private ApplyRetryAction _currentRetryAction = ApplyRetryAction.None;
        private bool _isWindowVisible = true;
        private bool _isRefreshingDiagnostics;
        private bool _isRestartingDriver;
        private bool _isExportingDiagnostics;
        private IReadOnlyList<PnpDeviceInfo> _lastPnpDevices = Array.Empty<PnpDeviceInfo>();
        private readonly StringBuilder _recoveryLog = new StringBuilder();
        private DeviceStatusSnapshot _deviceStatus = DeviceStatusSnapshot.Checking;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _deviceChangeDebounceTimer;
        private readonly DeviceChangeWatcher _deviceChangeWatcher = new DeviceChangeWatcher();
        private readonly IBluetoothDeviceTransport _bluetoothTransport = new BluetoothDeviceClient();
        private readonly IUsbDeviceTransport _usbTransport = new UsbPipeClient();
        private readonly DeviceStatusPoller _statusPoller;
        private bool _isWindowMinimized;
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

            _isAdmin = ElevationHelper.IsRunningAsAdministrator();
            ApplyShieldIcon.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;
            StandardUserInfoBar.IsOpen = !_isAdmin;
            RestartDriverShieldIcon.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;
            RestartDriverAdminInfoBar.IsOpen = !_isAdmin;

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

            _pollTimer = new DispatcherTimer
            {
                Interval = DeviceStatusResolver.NormalPollInterval
            };
            _pollTimer.Tick += PollTimer_Tick;

            _deviceChangeDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(350)
            };
            _deviceChangeDebounceTimer.Tick += DeviceChangeDebounceTimer_Tick;

            _deviceChangeWatcher.DeviceChanged += DeviceChangeWatcher_DeviceChanged;
            _statusPoller = new DeviceStatusPoller(
                _bluetoothTransport,
                _usbTransport,
                OnDeviceStatusUpdated,
                DeviceStatusPoller.DefaultQueryDeadline,
                readWindowsBattery: PnpDeviceService.ReadBluetoothBattery);
            AppWindow.Changed += AppWindow_Changed;

            InstallMinSizeSubclass();

            RootGrid.Loaded += MainWindow_Loaded;
            RootGrid.ActualThemeChanged += (s, e) => UpdateTitleBarButtonColors();
            MainPane.SizeChanged += (s, e) => UpdateMainPaneLayout(e.NewSize.Width);
            LiveViewPane.SizeChanged += (s, e) => UpdateLiveViewLayout(e.NewSize.Width);
            VisibilityChanged += MainWindow_VisibilityChanged;
            Activated += MainWindow_Activated;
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
            bool syncedMissingValues = false;
            DeviceReloadResult reloadResult = default;
            try
            {
                // Installing or updating the driver empties the USB driver's settings, so it
                // falls back to its defaults while Bluetooth keeps the user's settings. Copy
                // anything missing across and let the drivers pick it up off the UI thread.
                SettingsSyncResult syncResult = _isAdmin
                    ? await SettingsService.SyncMissingValuesAsync(ct)
                    : new SettingsSyncResult(false, Array.Empty<string>(), Array.Empty<string>());
                syncedMissingValues = syncResult.Changed;
                List<string> reloadFailures = new List<string>();
                if (syncResult.Changed)
                {
                    reloadResult = await DeviceIpcClient.Default.ReloadSettingsAsync(ct);
                    CollectReloadFailures(reloadResult, reloadFailures);
                }

                SettingsLoadResult loadResult = await SettingsService.LoadAsync(ct);
                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _conflicts = new SettingsConflictState(loadResult.HasConflicts || syncResult.HasConflicts);
                ApplySettingsToControls(loadResult.Settings);
                _settingsLoadFailed = loadResult.HasErrors;

                await ShowStartupIssuesAsync(syncResult, loadResult, reloadFailures);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                if (syncedMissingValues && reloadResult.BluetoothFailed && !_isClosed && !ct.IsCancellationRequested)
                {
                    _lastApplyContext = new LastApplyContext(
                        reloadResult,
                        AllowNonAdminChanged: false,
                        RegistryError: null);
                    RenderApplyFeedback(_lastApplyContext);
                }

                _deviceChangeWatcher.Start(WinRT.Interop.WindowNative.GetWindowHandle(this));
                UpdateMinimizedState();

                await RefreshDeviceStatusAsync();

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                if (!_isWindowMinimized)
                    _pollTimer.Start();

                if (_updateService.CheckUpdatesOnStartup)
                {
                    await CheckForUpdatesAsync(isStartupCheck: true);
                }
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while startup sync or driver IPC was in flight.
            }
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            _isClosed = true;
            _previewDebounceTimer.Stop();
            _previewController.Dispose();
            VisibilityChanged -= MainWindow_VisibilityChanged;
            Activated -= MainWindow_Activated;
            AppWindow.Changed -= AppWindow_Changed;
            _pollTimer.Stop();
            _deviceChangeDebounceTimer.Stop();
            _deviceChangeWatcher.Dispose();
            _statusPoller.Dispose();
            _closeCts.Cancel();
            _closeCts.Dispose();
            UninstallMinSizeSubclass();
            LiveView.Shutdown();
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (_isClosed)
                return;

            UpdateMinimizedState();

            if (args.DidPresenterChange || args.DidVisibilityChange)
                UpdateLiveViewState();
        }

        private void UpdateMinimizedState()
        {
            bool minimized = AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized;

            if (minimized == _isWindowMinimized)
                return;

            _isWindowMinimized = minimized;
            if (minimized)
            {
                _pollTimer.Stop();
                _deviceChangeDebounceTimer.Stop();
            }
            else if (!_isClosed)
            {
                _pollTimer.Start();
                _ = RefreshDeviceStatusAsync();
            }
        }

        private void PollTimer_Tick(object? sender, object e)
        {
            if (_isClosed || _isWindowMinimized)
                return;

            _ = RefreshDeviceStatusAsync();
        }

        private void DeviceChangeWatcher_DeviceChanged()
        {
            if (_isClosed)
                return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || _isWindowMinimized)
                    return;

                _deviceChangeDebounceTimer.Stop();
                _deviceChangeDebounceTimer.Start();
            });
        }

        private void DeviceChangeDebounceTimer_Tick(object? sender, object e)
        {
            _deviceChangeDebounceTimer.Stop();
            if (_isClosed || _isWindowMinimized)
                return;

            _ = RefreshDeviceStatusAsync();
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

            AppSettingsTitle.Text = T("Section.AppSettings", "App settings");
            LanguageLabel.Text = T("ctlLanguage", "UI language");
            LanguageDescriptionText.Text = T("ctlLanguageDesc", "Changes take effect immediately and are saved automatically.");
            LocalizeSettingsNavItem();

            StandardUserInfoBar.Message = T(
                "Elevation.StandardUserBanner",
                "Running in standard user mode. Live view and UI preferences work now. Saving driver settings will ask for administrator approval.");

            BatteryTitle.Text = T("Section.DeviceBattery", "Device & Battery");
            UpdateBatteryButton.Content = T("ctlBatteryUpdate", "Update Battery");
            BatteryDiagnosticsLink.Content = T("Diagnostics.OpenLink", "Open Diagnostics and Recovery");
            RenderDeviceStatus();
            UpdateDiagnosticsConnectionSummary();

            ApplyWarningInfoBar.Title = T("Warning.ReloadFailedTitle", "Settings saved, but no active driver confirmed reload");
            ApplyWarningInfoBar.Message = T("Warning.ReloadFailedMessage", "Your settings were written to the registry, but neither the USB nor Bluetooth trackpad driver responded. Open Diagnostics and Recovery to inspect or restart the driver.");
            ApplyWarningDiagnosticsButton.Content = T("Section.Diagnostics", "Diagnostics and Recovery");

            RestartDriverAdminInfoBar.Title = T("Diagnostics.RestartElevationHintTitle", "Administrator approval required on restart");
            RestartDriverAdminInfoBar.Message = T(
                "Diagnostics.RestartElevationHint",
                "Clicking Restart Trackpad Driver will ask for administrator approval once. Read-only diagnostics and log export remain available without elevation.");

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
            RestartDriverButtonText.Text = T("Diagnostics.RestartDriver", "Restart Trackpad Driver");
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
            ApplyButtonText.Text = T("ctlApply", "Apply");
            UpdateDirtyStateLabel();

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

            if (StatusInfoBar.IsOpen && _lastApplyContext != null)
                RenderApplyFeedback(_lastApplyContext);
        }

        private void ApplySettingsToControls(TrackpadSettings s)
        {
            ApplySettingsToUi(s);

            _savedSettings = TryBuildSettingsFromControls(out TrackpadSettings normalized)
                ? normalized
                : s.CreateNormalizedSnapshot();

            UpdateLiveViewStopWarning(s.StopPressure != -1 || s.StopSize != -1);
            UpdateDirtyState();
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

            CancellationToken ct = _closeCts.Token;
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
                    ct);

                if (_isClosed || ct.IsCancellationRequested)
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
            UpdateDirtyState();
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
            UpdateDirtyState();
        }

        private void FeedbackSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateClickSummary();
            UpdateDirtyState();
            ScheduleDebouncedPreview();
        }

        private void ClickOptionsControl_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings)
                return;

            UpdateClickSummary();
            UpdateDirtyState();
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

        private void OnHapticPreviewCompleted(bool forMaximumOption, HapticActuationStatus status, int version)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || !_previewController.IsCurrentVersion(version))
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
            UpdateDirtyState();
        }

        private void UpdateLiftControlsState()
        {
            StopPressureValue.IsEnabled = StopPressure.IsChecked == true;
            StopSizeValue.IsEnabled = StopSize.IsChecked == true;
        }

        private void UpdateDirtyState()
        {
            if (_savedSettings == null)
            {
                _isDirty = false;
            }
            else if (TryBuildSettingsFromControls(out TrackpadSettings current))
            {
                _isDirty = _conflicts.RequiresApply(!current.ValueEquals(_savedSettings));
            }
            else
            {
                _isDirty = true;
            }

            ApplyButton.IsEnabled = !_isApplying && _isDirty;
            UpdateDirtyStateLabel();
        }

        private void UpdateDirtyStateLabel()
        {
            DirtyStateText.Text = _isDirty
                ? T("Status.UnsavedChanges", "Unsaved changes")
                : T("Status.AllChangesSaved", "All changes saved");
        }

        private void SetApplyingState(bool applying)
        {
            _isApplying = applying;
            ApplyProgressRing.IsActive = applying;
            ApplyProgressRing.Visibility = applying ? Visibility.Visible : Visibility.Collapsed;
            ApplyButton.IsEnabled = !applying && _isDirty;
            ResetDefaultsButton.IsEnabled = !applying;
            StatusInfoBarRetryButton.IsEnabled = !applying;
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
            UpdateDirtyState();
        }

        private void ThreeFingerDragDelayValue_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_loadingSettings)
                return;

            UpdateDirtyState();
        }

        private void LiftThresholdValue_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_loadingSettings)
                return;

            UpdateLiftSummary();
            UpdateDirtyState();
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
            UpdateDirtyState();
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
            if (_isApplying || _showingResetDialog)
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
            await ApplySettingsAsync();
        }

        private async void StatusInfoBarRetryButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isApplying)
                return;

            if (_currentRetryAction == ApplyRetryAction.RetryApply)
            {
                await ApplySettingsAsync();
            }
            else if (_currentRetryAction == ApplyRetryAction.RetryReload)
            {
                bool allowNonAdminChanged = _lastApplyContext?.AllowNonAdminChanged ?? false;
                await ReloadDriversAndShowStatusAsync(allowNonAdminChanged);
            }
        }

        private async Task ApplySettingsAsync()
        {
            if (_isApplying || _isClosed)
                return;

            if (!TryBuildSettingsFromControls(out TrackpadSettings current, out SettingsValidationError validationError))
            {
                string errorMessage = validationError switch
                {
                    SettingsValidationError.PressureInvalid =>
                        T("Message.PressureInvalid", "Pressure must be between 0 and 255."),
                    SettingsValidationError.SizeInvalid =>
                        T("Message.SizeInvalid", "Touch area size must be between 0 and 255."),
                    SettingsValidationError.ThreeFingerDragDelayInvalid =>
                        T("Message.ThreeFingerDragDelayInvalid", "Release delay must be between 0 and 5000 ms."),
                    _ => T("Message.Error", "Error")
                };

                await ShowErrorAsync(T("Message.Error", "Error"), errorMessage);
                return;
            }

            bool allowNonAdminChanged = _savedSettings != null
                && SettingsUiLogic.ShouldShowReconnectNotice(_savedSettings.AllowNonAdminAccess, current.AllowNonAdminAccess);

            CancellationToken ct = _closeCts.Token;
            SetApplyingState(true);
            try
            {
                if (_settingsLoadFailed)
                {
                    bool proceed = await ConfirmAsync(
                        T("Message.Warning", "Warning"),
                        T("Message.ApplyAfterLoadError", "Settings could not be fully read from the registry at startup. Applying now may overwrite existing settings with defaults. Continue anyway?"));
                    if (!proceed || _isClosed || ct.IsCancellationRequested)
                        return;
                }

                if (_isAdmin)
                {
                    try
                    {
                        await SettingsService.SaveAsync(current, ct);
                    }
                    catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (_isClosed)
                            return;

                        _lastApplyContext = new LastApplyContext(null, allowNonAdminChanged, ex.Message);
                        RenderApplyFeedback(_lastApplyContext);
                        return;
                    }

                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    _settingsLoadFailed = false;
                    _conflicts.MarkSaved();
                    _savedSettings = current.Clone();
                    UpdateLiveViewStopWarning(current.StopPressure != -1 || current.StopSize != -1);
                    UpdateDirtyState();

                    DeviceReloadResult reloadResult = await DeviceIpcClient.Default.ReloadSettingsAsync(ct);

                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    _lastApplyContext = new LastApplyContext(
                        reloadResult,
                        allowNonAdminChanged,
                        null);
                    RenderApplyFeedback(_lastApplyContext);
                }
                else
                {
                    ApplyResult result = await ElevationHelper.ApplySettingsElevatedAsync(current);
                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    if (result.SettingsSaved)
                    {
                        _settingsLoadFailed = false;
                        _conflicts.MarkSaved();
                        _savedSettings = current.Clone();
                        UpdateLiveViewStopWarning(current.StopPressure != -1 || current.StopSize != -1);
                        UpdateDirtyState();

                        _lastApplyContext = new LastApplyContext(
                            result.ReloadResult ?? new DeviceReloadResult(false, false),
                            allowNonAdminChanged,
                            null);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                    else if (result.Outcome == ApplyOutcome.Cancelled)
                    {
                        _lastApplyContext = new LastApplyContext(
                            null,
                            allowNonAdminChanged,
                            null,
                            ElevationCancelled: true,
                            ElevationRetryAction: ApplyRetryAction.None);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                    else
                    {
                        _lastApplyContext = new LastApplyContext(
                            null,
                            allowNonAdminChanged,
                            null,
                            ElevationError: result.ErrorMessage ?? "",
                            ElevationRetryAction: ApplyRetryAction.RetryApply);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                }
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while Apply was in flight.
            }
            finally
            {
                if (!_isClosed)
                    SetApplyingState(false);
                else
                    _isApplying = false;
            }
        }

        private async Task ReloadDriversAndShowStatusAsync(bool allowNonAdminChanged)
        {
            if (_isApplying || _isClosed)
                return;

            CancellationToken ct = _closeCts.Token;
            SetApplyingState(true);
            try
            {
                if (_isAdmin)
                {
                    DeviceReloadResult reloadResult = await DeviceIpcClient.Default.ReloadSettingsAsync(ct);

                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    _lastApplyContext = new LastApplyContext(
                        reloadResult,
                        allowNonAdminChanged,
                        null);
                    RenderApplyFeedback(_lastApplyContext);
                }
                else
                {
                    ApplyResult result = await ElevationHelper.ReloadSettingsElevatedAsync();
                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    if (result.ReloadResult is DeviceReloadResult reloadResult)
                    {
                        _lastApplyContext = new LastApplyContext(
                            reloadResult,
                            allowNonAdminChanged,
                            null);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                    else if (result.Outcome == ApplyOutcome.Cancelled)
                    {
                        _lastApplyContext = new LastApplyContext(
                            null,
                            allowNonAdminChanged,
                            null,
                            ElevationCancelled: true,
                            ElevationRetryAction: ApplyRetryAction.RetryReload);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                    else
                    {
                        _lastApplyContext = new LastApplyContext(
                            null,
                            allowNonAdminChanged,
                            null,
                            ElevationError: result.ErrorMessage ?? "",
                            ElevationRetryAction: ApplyRetryAction.RetryReload);
                        RenderApplyFeedback(_lastApplyContext);
                    }
                }
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while Retry reload was in flight.
            }
            finally
            {
                if (!_isClosed)
                    SetApplyingState(false);
                else
                    _isApplying = false;
            }
        }

        private void RenderApplyFeedback(LastApplyContext context)
        {
            ApplyFeedback feedback;
            if (context.ElevationCancelled)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateElevationCancelled(T, context.ElevationRetryAction);
            }
            else if (context.ElevationError != null)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateElevationFailed(
                    context.ElevationError,
                    T,
                    context.ElevationRetryAction);
            }
            else if (context.RegistryError != null)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateRegistrySaveError(context.RegistryError, T);
            }
            else
            {
                feedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
                    context.ReloadResult!.Value,
                    context.AllowNonAdminChanged,
                    T);
            }

            _currentRetryAction = feedback.RetryAction;

            StatusInfoBar.Severity = feedback.Severity switch
            {
                ApplyStatusSeverity.Success => InfoBarSeverity.Success,
                ApplyStatusSeverity.Warning => InfoBarSeverity.Warning,
                ApplyStatusSeverity.Error => InfoBarSeverity.Error,
                _ => InfoBarSeverity.Informational
            };

            StatusInfoBar.Message = feedback.Message;

            if (!string.IsNullOrWhiteSpace(feedback.Detail))
            {
                StatusInfoBarDetailText.Text = feedback.Detail;
                StatusInfoBarDetailText.Visibility = Visibility.Visible;
            }
            else
            {
                StatusInfoBarDetailText.Text = "";
                StatusInfoBarDetailText.Visibility = Visibility.Collapsed;
            }

            if (feedback.RetryAction == ApplyRetryAction.RetryApply)
            {
                StatusInfoBarRetryButton.Content = T("Status.Retry", "Retry");
                StatusInfoBarRetryButton.Visibility = Visibility.Visible;
            }
            else if (feedback.RetryAction == ApplyRetryAction.RetryReload)
            {
                StatusInfoBarRetryButton.Content = T("Status.RetryReload", "Retry reload");
                StatusInfoBarRetryButton.Visibility = Visibility.Visible;
            }
            else
            {
                StatusInfoBarRetryButton.Visibility = Visibility.Collapsed;
            }

            StatusInfoBar.IsOpen = true;

            if (context.RegistryError == null &&
                context.ElevationError == null &&
                !context.ElevationCancelled &&
                context.ReloadResult is DeviceReloadResult reloadResult)
            {
                bool showWarning = TrackpadDeviceProbe.ShouldShowReloadWarning(reloadResult);
                if (showWarning)
                {
                    bool anyReloaded = reloadResult.UsbSucceeded || reloadResult.BluetoothSucceeded;
                    ApplyWarningInfoBar.Title = anyReloaded
                        ? feedback.Message
                        : T("Warning.ReloadFailedTitle", "Settings saved, but no active driver confirmed reload");
                    ApplyWarningInfoBar.Message = anyReloaded && !string.IsNullOrWhiteSpace(feedback.Detail)
                        ? feedback.Detail
                        : T("Warning.ReloadFailedMessage", "Your settings were written to the registry, but neither the USB nor Bluetooth trackpad driver responded. Open Diagnostics and Recovery to inspect or restart the driver.");
                }

                ApplyWarningInfoBar.IsOpen = showWarning;
            }
            else
            {
                ApplyWarningInfoBar.IsOpen = false;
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
            UpdateBatteryButton.IsEnabled = false;
            try
            {
                await RefreshDeviceStatusAsync();
            }
            finally
            {
                if (!_isClosed)
                    UpdateBatteryButton.IsEnabled = true;
            }
        }

        private Task RefreshDeviceStatusAsync()
        {
            if (_isClosed)
                return Task.CompletedTask;

            return _statusPoller.RefreshAsync();
        }

        private void OnDeviceStatusUpdated(DeviceStatusSnapshot snapshot)
        {
            if (_isClosed)
                return;

            _deviceStatus = snapshot;
            RenderDeviceStatus();
            UpdateDiagnosticsConnectionSummary();

            TimeSpan nextInterval = DeviceStatusResolver.GetPollInterval(_deviceStatus.State);
            if (_pollTimer.Interval != nextInterval)
                _pollTimer.Interval = nextInterval;
        }

        private string GetTransportDisplayName(DeviceBatterySource transport)
        {
            return transport switch
            {
                DeviceBatterySource.Bluetooth => T("Transport.Bluetooth", "Bluetooth"),
                DeviceBatterySource.Usb => T("Transport.USB", "USB"),
                _ => ""
            };
        }

        private void RenderDeviceStatus()
        {
            BatteryTitle.Text = T("Section.DeviceBattery", "Device & Battery");

            switch (_deviceStatus.State)
            {
                case DeviceConnectionState.Connected when _deviceStatus.BatteryLevel is uint level:
                    {
                        string transportName = GetTransportDisplayName(_deviceStatus.Transport);
                        DeviceConnectionText.Text = string.Format(
                            T("Device.ConnectedVia", "Connected via {0}"),
                            transportName);

                        BatteryPercentText.Text = $"{level}%";
                        BatteryPercentBadge.Visibility = Visibility.Visible;

                        BatteryProgressBar.Visibility = Visibility.Visible;
                        BatteryProgressBar.IsIndeterminate = false;
                        BatteryProgressBar.Value = level;

                        int bucket = Math.Clamp((int)Math.Round(level / 10.0, MidpointRounding.AwayFromZero), 0, 10);
                        int glyphCode = _deviceStatus.Transport == DeviceBatterySource.Usb
                            ? 0xF5FD + bucket
                            : 0xF5F2 + bucket;
                        BatteryIcon.Glyph = ((char)glyphCode).ToString();
                        BatteryIcon.Opacity = 1.0;

                        string timestamp = (_deviceStatus.LastChecked ?? DateTime.Now)
                            .ToString("t", CultureInfo.CurrentCulture);
                        BatteryStatusText.Text = string.Format(
                            T("Battery.LastChecked", "Last checked: {0} \u00B7 Auto-refresh active"),
                            timestamp);
                        BatteryDiagnosticsLink.Visibility = Visibility.Collapsed;
                        break;
                    }

                case DeviceConnectionState.WarmingUp:
                    {
                        string transportName = GetTransportDisplayName(_deviceStatus.Transport);
                        DeviceConnectionText.Text = string.Format(
                            T("Device.WarmingUp", "Connected via {0} \u00B7 Reading battery\u2026"),
                            transportName);

                        BatteryPercentBadge.Visibility = Visibility.Collapsed;
                        BatteryPercentText.Text = "";

                        BatteryProgressBar.Visibility = Visibility.Visible;
                        BatteryProgressBar.Value = 0;
                        BatteryProgressBar.IsIndeterminate = true;

                        BatteryIcon.Glyph = "\uF608";
                        BatteryIcon.Opacity = 0.85;

                        BatteryStatusText.Text = T(
                            "Device.WarmingUpHint",
                            "Waiting for initial battery reading from trackpad\u2026");
                        BatteryDiagnosticsLink.Visibility = Visibility.Collapsed;
                        break;
                    }

                case DeviceConnectionState.Checking:
                    {
                        DeviceConnectionText.Text = T("Device.Checking", "Checking device status\u2026");

                        BatteryPercentBadge.Visibility = Visibility.Collapsed;
                        BatteryPercentText.Text = "";

                        BatteryProgressBar.Visibility = Visibility.Visible;
                        BatteryProgressBar.Value = 0;
                        BatteryProgressBar.IsIndeterminate = true;

                        BatteryIcon.Glyph = "\uF608";
                        BatteryIcon.Opacity = 0.7;

                        BatteryStatusText.Text = "";
                        BatteryDiagnosticsLink.Visibility = Visibility.Collapsed;
                        break;
                    }

                case DeviceConnectionState.Unavailable:
                    {
                        DeviceConnectionText.Text = T("Device.Unavailable", "Device status unavailable");

                        BatteryPercentBadge.Visibility = Visibility.Collapsed;
                        BatteryPercentText.Text = "";

                        BatteryProgressBar.IsIndeterminate = false;
                        BatteryProgressBar.Value = 0;
                        BatteryProgressBar.Visibility = Visibility.Collapsed;

                        BatteryIcon.Glyph = "\uF608";
                        BatteryIcon.Opacity = 0.65;

                        BatteryStatusText.Text = _deviceStatus.BluetoothAccessDenied
                            ? T("Battery.BluetoothAdminNotice", "Bluetooth battery status is available in Windows Settings or when running as administrator")
                            : T("Device.UnavailableHint", "Could not read status from the trackpad driver. Retrying automatically\u2026");
                        BatteryDiagnosticsLink.Visibility = Visibility.Visible;
                        break;
                    }

                default:
                    {
                        DeviceConnectionText.Text = T("Device.Disconnected", "Disconnected");

                        BatteryPercentBadge.Visibility = Visibility.Collapsed;
                        BatteryPercentText.Text = "";

                        BatteryProgressBar.IsIndeterminate = false;
                        BatteryProgressBar.Value = 0;
                        BatteryProgressBar.Visibility = Visibility.Collapsed;

                        BatteryIcon.Glyph = "\uF608";
                        BatteryIcon.Opacity = 0.5;

                        BatteryStatusText.Text = T(
                            "Device.DisconnectedHint",
                            "No Magic Trackpad 2 connected via USB or Bluetooth. Connect via USB or wake Bluetooth to refresh automatically.");
                        BatteryDiagnosticsLink.Visibility = Visibility.Visible;
                        break;
                    }
            }
        }

        private static BatteryProbeResult? ToBatteryProbeResult(DeviceStatusSnapshot snapshot)
        {
            return snapshot.State switch
            {
                DeviceConnectionState.Connected when snapshot.BatteryLevel is uint level => new BatteryProbeResult
                {
                    State = ConnectionState.Connected,
                    Transport = snapshot.Transport switch
                    {
                        DeviceBatterySource.Bluetooth => snapshot.UsesWindowsBattery ? "Bluetooth (Windows)" : "Bluetooth",
                        DeviceBatterySource.Usb => "USB",
                        _ => null
                    },
                    BatteryLevel = level,
                    FailureKind = DeviceIpcFailureKind.None,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                DeviceConnectionState.Unavailable => new BatteryProbeResult
                {
                    State = ConnectionState.Error,
                    ErrorDetail = snapshot.BluetoothAccessDenied
                        ? "Bluetooth status requires administrator privileges or AllowNonAdminAccess."
                        : "Device status unavailable.",
                    FailureKind = DeviceIpcFailureKind.DeviceError,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                DeviceConnectionState.Disconnected => new BatteryProbeResult
                {
                    State = ConnectionState.Disconnected,
                    FailureKind = DeviceIpcFailureKind.Disconnected,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                _ => null
            };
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
                Task probeTask = RefreshDeviceStatusAsync();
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
            string summary = _deviceStatus.State switch
            {
                DeviceConnectionState.Checking => T("Device.Checking", "Checking device status\u2026"),
                DeviceConnectionState.Connected when _deviceStatus.UsesWindowsBattery =>
                    $"Windows · {GetTransportDisplayName(_deviceStatus.Transport)} · {_deviceStatus.BatteryLevel}%",
                DeviceConnectionState.Connected when _deviceStatus.BatteryLevel is uint level =>
                    string.Format(
                        T("Diagnostics.ConnectionConnected", "Live driver probe: Connected via {0} ({1}% battery)."),
                        GetTransportDisplayName(_deviceStatus.Transport),
                        level),
                DeviceConnectionState.WarmingUp =>
                    string.Format(
                        T("Device.WarmingUp", "Connected via {0} \u00B7 Reading battery\u2026"),
                        GetTransportDisplayName(_deviceStatus.Transport)),
                DeviceConnectionState.Unavailable =>
                    string.Format(
                        T("Diagnostics.ConnectionError", "Live driver probe: Error ({0})."),
                        _deviceStatus.BluetoothAccessDenied
                            ? T("Battery.BluetoothAdminNotice", "Bluetooth battery status is available in Windows Settings or when running as administrator")
                            : T("Device.Unavailable", "Device status unavailable")),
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
                DriverBindingAssessment binding = DeviceStatusResolver.EvaluateDriverBinding(device);
                Brush? cardBorderBrush = binding.Status switch
                {
                    DriverBindingStatus.Mismatched => TryGetResource<Brush>("SystemFillColorCautionBrush") ?? TryGetResource<Brush>("CardStrokeColorDefaultBrush"),
                    DriverBindingStatus.MissingDriver => TryGetResource<Brush>("SystemFillColorCriticalBrush") ?? TryGetResource<Brush>("CardStrokeColorDefaultBrush"),
                    _ => TryGetResource<Brush>("CardStrokeColorDefaultBrush")
                };

                Border card = new Border
                {
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = cardBorderBrush,
                    Background = TryGetResource<Brush>("LayerFillColorDefaultBrush")
                };

                Style? captionStyle = TryGetResource<Style>("CaptionTextBlockStyle");
                Brush? secondaryBrush = TryGetResource<Brush>("TextFillColorSecondaryBrush");

                StackPanel stack = new StackPanel { Spacing = 4 };

                StackPanel headerRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8
                };

                headerRow.Children.Add(new TextBlock
                {
                    Text = $"[{device.Transport}] {device.FriendlyName}",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });

                if (binding.Status != DriverBindingStatus.NotApplicable)
                {
                    string badgeText = binding.Status switch
                    {
                        DriverBindingStatus.Matched => T("Diagnostics.BindingMatched", "Driver binding OK"),
                        DriverBindingStatus.Mismatched => T("Diagnostics.BindingMismatched", "Driver binding mismatch"),
                        DriverBindingStatus.MissingDriver => T("Diagnostics.BindingMissing", "Driver not installed"),
                        _ => ""
                    };

                    Brush? badgeBackground = binding.Status switch
                    {
                        DriverBindingStatus.Matched => TryGetResource<Brush>("SystemFillColorSuccessBackgroundBrush"),
                        DriverBindingStatus.Mismatched => TryGetResource<Brush>("SystemFillColorCautionBackgroundBrush"),
                        DriverBindingStatus.MissingDriver => TryGetResource<Brush>("SystemFillColorCriticalBackgroundBrush"),
                        _ => null
                    };

                    Brush? badgeForeground = binding.Status switch
                    {
                        DriverBindingStatus.Matched => TryGetResource<Brush>("SystemFillColorSuccessBrush"),
                        DriverBindingStatus.Mismatched => TryGetResource<Brush>("SystemFillColorCautionBrush"),
                        DriverBindingStatus.MissingDriver => TryGetResource<Brush>("SystemFillColorCriticalBrush"),
                        _ => null
                    };

                    Border badge = new Border
                    {
                        Padding = new Thickness(8, 2, 8, 2),
                        CornerRadius = new CornerRadius(4),
                        Background = badgeBackground,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = badgeText,
                            Style = captionStyle,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = badgeForeground
                        }
                    };
                    headerRow.Children.Add(badge);
                }

                stack.Children.Add(headerRow);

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

                if (binding.HasIssue)
                {
                    string actualServiceDisplay = string.IsNullOrWhiteSpace(binding.ActualService)
                        ? T("Diagnostics.BindingNone", "(none)")
                        : binding.ActualService;
                    string comparisonText = string.Format(
                        T("Diagnostics.BindingServiceComparison", "Current service: {0} (expected: {1})"),
                        actualServiceDisplay,
                        binding.ExpectedService);
                    string guidanceText = binding.Status == DriverBindingStatus.Mismatched
                        ? T(
                            binding.GuidanceLocalizationKey,
                            "Windows loaded a different driver instead of this project's driver. Uninstall conflicting drivers (such as old Apple drivers, imbushuo, Magic Utilities, or Trackpad++) and reinstall the matching AmtPtpDevice INF for your system architecture.")
                        : T(
                            binding.GuidanceLocalizationKey,
                            "No driver service is currently bound to this trackpad node. Open Device Manager or install the matching AmtPtpDevice INF for your system architecture.");

                    Brush? calloutBackground = binding.Status == DriverBindingStatus.MissingDriver
                        ? TryGetResource<Brush>("SystemFillColorCriticalBackgroundBrush")
                        : TryGetResource<Brush>("SystemFillColorCautionBackgroundBrush");

                    StackPanel calloutStack = new StackPanel { Spacing = 6 };
                    calloutStack.Children.Add(new TextBlock
                    {
                        Text = comparisonText,
                        Style = captionStyle,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    });
                    calloutStack.Children.Add(new TextBlock
                    {
                        Text = guidanceText,
                        Style = captionStyle,
                        TextWrapping = TextWrapping.Wrap
                    });

                    Button openDevMgmtBtn = new Button
                    {
                        Content = T("Diagnostics.OpenDeviceManager", "Open Device Manager"),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    openDevMgmtBtn.Click += OpenDeviceManagerButton_Click;
                    calloutStack.Children.Add(openDevMgmtBtn);

                    Border callout = new Border
                    {
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 8, 10, 8),
                        CornerRadius = new CornerRadius(4),
                        Background = calloutBackground,
                        Child = calloutStack
                    };
                    stack.Children.Add(callout);
                }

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

                if (!_isAdmin)
                {
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Requesting administrator approval for PnP driver restart...");
                    ElevatedRestartDriverResult elevatedResult = await ElevationHelper.RestartDriverElevatedAsync();
                    await HandleElevatedRestartResultAsync(elevatedResult, targets.Count);
                    return;
                }

                PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(targets, DriverRestartTimeout);

                if (result.RequiresElevation)
                {
                    string msg = T(
                        "Diagnostics.RestartRequiresAdmin",
                        "Restarting the trackpad driver requires running the Control Panel as administrator. Read-only diagnostics and log export remain available without elevation.");
                    RestartDriverAdminInfoBar.IsOpen = true;
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                }
                else if (result.AlreadyInProgress)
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
                    List<PnpDeviceRestartOutcome> rebootRequiredOutcomes = new List<PnpDeviceRestartOutcome>();
                    foreach (PnpDeviceRestartOutcome outcome in result.Outcomes)
                    {
                        string prefix = outcome.RequiresReboot
                            ? "REBOOT"
                            : outcome.Succeeded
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
                        else if (outcome.RequiresReboot)
                        {
                            rebootRequiredOutcomes.Add(outcome);
                            if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                            {
                                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [REBOOT] {outcome.RecoveryGuidance}");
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
                    else if (rebootRequiredOutcomes.Count > 0)
                    {
                        RestartDriverStatusText.Text = T(
                            "Diagnostics.RestartRebootRequired",
                            "Windows requires a reboot to finish restarting the trackpad driver. Save your work and restart Windows.");
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Warning;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartRebootRequiredTitle",
                            "Windows restart required");
                        RestartRecoveryInfoBar.Message = string.Join(
                            "\n\n",
                            rebootRequiredOutcomes.Select(o =>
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

                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Post-restart probe: {_deviceStatus.State}" +
                        (_deviceStatus.BatteryLevel is uint level ? $" ({_deviceStatus.Transport}, {level}%)" : ""));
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

        private async Task HandleElevatedRestartResultAsync(ElevatedRestartDriverResult elevatedResult, int targetCount)
        {
            switch (elevatedResult.Outcome)
            {
                case ElevatedRestartDriverOutcome.Cancelled:
                    {
                        string msg = T(
                            "Diagnostics.RestartCancelled",
                            "Administrator approval was canceled. The trackpad driver was not restarted.");
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [CANCELLED] {msg}");
                        return;
                    }
                case ElevatedRestartDriverOutcome.NotElevated:
                    {
                        string msg = T(
                            "Diagnostics.RestartRequiresAdmin",
                            "Restarting the trackpad driver requires running the Control Panel as administrator. Read-only diagnostics and log export remain available without elevation.");
                        RestartDriverAdminInfoBar.IsOpen = true;
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [ELEVATION] {msg}");
                        return;
                    }
                case ElevatedRestartDriverOutcome.AlreadyInProgress:
                    {
                        string msg = T(
                            "Diagnostics.RestartAlreadyInProgress",
                            "A previous driver restart is still finishing in the background. Please wait before trying again.");
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [BUSY] {msg}");
                        return;
                    }
                case ElevatedRestartDriverOutcome.NoTargets:
                    {
                        string msg = T("Diagnostics.RestartNoTargets", "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                        return;
                    }
            }

            // Give Windows a brief moment to finish starting the re-enabled driver before probing.
            await Task.Delay(1200);
            await RefreshDiagnosticsAsync();

            switch (elevatedResult.Outcome)
            {
                case ElevatedRestartDriverOutcome.Succeeded:
                    {
                        string msg = string.Format(
                            T("Diagnostics.RestartSucceeded", "Restarted {0} trackpad driver instance(s) and refreshed connection status."),
                            targetCount);
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [OK] {T("Diagnostics.RestartElevatedSucceeded", "Elevated PnP driver restart completed successfully.")}");
                        break;
                    }
                case ElevatedRestartDriverOutcome.RemainsDisabled:
                    {
                        string msg = T(
                            "Diagnostics.RestartRemainsDisabled",
                            "Trackpad driver could not be re-enabled and may remain disabled. Follow the recovery steps below.");
                        RestartDriverStatusText.Text = msg;
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Error;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartRemainsDisabledTitle",
                            "Trackpad driver remains disabled");
                        RestartRecoveryInfoBar.Message = T(
                            "Diagnostics.RestartElevatedDisabledGuidance",
                            "The elevated driver restart could not re-enable the trackpad. Open Device Manager, locate the Apple Magic Trackpad 2 device, and re-enable it, or reconnect the trackpad.");
                        RestartRecoveryInfoBar.IsOpen = true;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [DISABLED] {msg}");
                        break;
                    }
                case ElevatedRestartDriverOutcome.DisabledStateUnknown:
                    {
                        string msg = T(
                            "Diagnostics.RestartUnknownState",
                            "The driver restart timed out before confirming whether the device was disabled. Wait for the background operation to finish or check Device Manager.");
                        RestartDriverStatusText.Text = msg;
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Warning;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartUnknownStateTitle",
                            "Trackpad driver restart timed out");
                        RestartRecoveryInfoBar.Message = T(
                            "Diagnostics.RestartElevatedUnknownGuidance",
                            "The elevated driver restart timed out before confirming the device state. Open Device Manager to verify the Magic Trackpad 2 device is enabled.");
                        RestartRecoveryInfoBar.IsOpen = true;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [UNKNOWN] {msg}");
                        break;
                    }
                case ElevatedRestartDriverOutcome.RequiresReboot:
                    {
                        string msg = T(
                            "Diagnostics.RestartRebootRequired",
                            "Windows requires a reboot to finish restarting the trackpad driver. Save your work and restart Windows.");
                        RestartDriverStatusText.Text = msg;
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Warning;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartRebootRequiredTitle",
                            "Windows restart required");
                        RestartRecoveryInfoBar.Message = T(
                            "Diagnostics.RestartElevatedRebootGuidance",
                            "Windows reported that a reboot is required to complete the driver restart. Save your work and restart Windows, or inspect Device Manager.");
                        RestartRecoveryInfoBar.IsOpen = true;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [REBOOT] {msg}");
                        break;
                    }
                case ElevatedRestartDriverOutcome.TimedOut:
                    {
                        string msg = T("Diagnostics.RestartTimeout", "Driver restart timed out. Check the recovery log below.");
                        RestartDriverStatusText.Text = msg;
                        RestartRecoveryInfoBar.Severity = InfoBarSeverity.Warning;
                        RestartRecoveryInfoBar.Title = T(
                            "Diagnostics.RestartUnknownStateTitle",
                            "Trackpad driver restart timed out");
                        RestartRecoveryInfoBar.Message = T(
                            "Diagnostics.RestartElevatedTimeoutGuidance",
                            "Timed out waiting for the elevated driver restart helper. Open Device Manager to confirm the Magic Trackpad 2 device is enabled and working.");
                        RestartRecoveryInfoBar.IsOpen = true;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [TIMEOUT] {msg}");
                        break;
                    }
                default:
                    {
                        string detail = string.IsNullOrWhiteSpace(elevatedResult.ErrorMessage)
                            ? $"exit code {elevatedResult.ExitCode}"
                            : elevatedResult.ErrorMessage;
                        string msg = string.Format(T("Diagnostics.RestartError", "Driver restart failed: {0}"), detail);
                        RestartDriverStatusText.Text = msg;
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [FAILED] {msg}");
                        break;
                    }
            }

            AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Post-restart probe: {_deviceStatus.State}" +
                (_deviceStatus.BatteryLevel is uint level ? $" ({_deviceStatus.Transport}, {level}%)" : ""));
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
                    ToBatteryProbeResult(_deviceStatus),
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
                    ToBatteryProbeResult(_deviceStatus),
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

        private bool TryBuildSettingsFromControls(out TrackpadSettings s) =>
            TryBuildSettingsFromControls(out s, out _);

        private bool TryBuildSettingsFromControls(out TrackpadSettings s, out SettingsValidationError validationError)
        {
            s = new TrackpadSettings();
            validationError = SettingsValidationError.None;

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
                    validationError = SettingsValidationError.PressureInvalid;
                    return false;
                }
            }
            else
            {
                s.StopPressure = -1;

                if (!TryReadInt(StopSizeValue, out s.StopSize) || !SettingsUiLogic.IsValidThreshold(s.StopSize))
                {
                    validationError = SettingsValidationError.SizeInvalid;
                    return false;
                }
            }

            s.IgnoreButtonFinger = IgnoreButtonFinger.IsChecked == true ? 1 : 0;
            s.IgnoreNearFingers = IgnoreNearFingers.IsChecked == true ? 1 : 0;
            s.PalmRejection = PalmRejection.IsChecked == true ? 1 : 0;
            s.InvertMovement = InvertMovement.IsChecked == true ? 1 : 0;
            s.ThreeFingerDrag = ThreeFingerDrag.IsChecked == true ? 1 : 0;
            int fallbackThreeFingerDragDelayMs = _savedSettings?.ThreeFingerDragReleaseDelayMs ?? s.ThreeFingerDragReleaseDelayMs;
            if (!SettingsUiLogic.TryResolveThreeFingerDragDelay(
                s.ThreeFingerDrag != 0,
                ThreeFingerDragDelayValue.Value,
                fallbackThreeFingerDragDelayMs,
                out s.ThreeFingerDragReleaseDelayMs))
            {
                validationError = SettingsValidationError.ThreeFingerDragDelayInvalid;
                return false;
            }
            s.AllowNonAdminAccess = AllowNonAdminAccess.IsChecked == true ? 1 : 0;
            return true;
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

        private static void CollectReloadFailures(
            DeviceReloadResult reloadResult,
            List<string> failures)
        {
            if (reloadResult.UsbFailed)
            {
                string detail = !string.IsNullOrWhiteSpace(reloadResult.UsbErrorMessage)
                    ? reloadResult.UsbErrorMessage
                    : reloadResult.UsbFailureKind == DeviceIpcFailureKind.TimedOut
                        ? T("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : "Driver reported failure.";
                failures.Add($"USB: {detail}");
            }

            if (reloadResult.BluetoothFailed)
            {
                string detail = !string.IsNullOrWhiteSpace(reloadResult.BluetoothErrorMessage)
                    ? reloadResult.BluetoothErrorMessage
                    : reloadResult.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut
                        ? T("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : "Driver reported failure.";
                failures.Add($"Bluetooth: {detail}");
            }
        }

        private async Task ShowStartupIssuesAsync(
            SettingsSyncResult syncResult,
            SettingsLoadResult loadResult,
            List<string> reloadFailures)
        {
            List<string> messages = new List<string>();

            if (loadResult.HasErrors)
            {
                messages.Add(string.Format(
                    T("Message.RegistryReadError", "Error reading settings from the registry. Default values may be shown:\n{0}"),
                    string.Join("\n", loadResult.Errors)));
            }
            else if (syncResult.HasErrors)
            {
                messages.Add(string.Format(
                    T("Message.RegistrySyncError", "Error synchronizing USB and Bluetooth settings:\n{0}"),
                    string.Join("\n", syncResult.Errors)));
            }

            List<string> conflictingKeys = new List<string>();
            HashSet<string> seenConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in syncResult.ConflictingKeys)
            {
                if (seenConflicts.Add(key))
                    conflictingKeys.Add(key);
            }
            foreach (string key in loadResult.ConflictingKeys)
            {
                if (seenConflicts.Add(key))
                    conflictingKeys.Add(key);
            }

            if (conflictingKeys.Count > 0)
            {
                messages.Add(string.Format(
                    T("Message.SettingsConflict", "USB and Bluetooth settings differ for: {0}. USB values are currently shown; click Apply to write the same settings to both drivers."),
                    string.Join(", ", conflictingKeys)));
            }

            if (reloadFailures.Count > 0)
            {
                messages.Add(string.Format(
                    T("Message.ReloadError", "Failed to reload settings on the connected trackpad:\n{0}"),
                    string.Join("\n", reloadFailures)));
            }

            if (messages.Count == 0)
                return;

            string title = (loadResult.HasErrors || syncResult.HasErrors || reloadFailures.Count > 0)
                ? T("Message.Error", "Error")
                : T("Message.Warning", "Warning");

            await ShowErrorAsync(title, string.Join("\n\n", messages));
        }

        private async Task<bool> ConfirmAsync(string title, string message)
        {
            ContentDialog dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = title,
                Content = message,
                PrimaryButtonText = T("Message.OK", "OK"),
                CloseButtonText = T("Message.Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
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
                CloseButtonText = T("Message.OK", "OK"),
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
