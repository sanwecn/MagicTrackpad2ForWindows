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

        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private readonly SettingsApplyCoordinator _applyCoordinator;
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
        private SettingsApplyContext? _lastApplyContext;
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
            _applyCoordinator = new SettingsApplyCoordinator(_isAdmin, msg => Debug.WriteLine(msg));
            ApplyShieldIcon.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;
            StandardUserInfoBar.IsOpen = !_isAdmin;
            RestartDriverButton.IsEnabled = _isAdmin;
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
            try
            {
                // Installing or updating the driver empties the USB driver's settings, so it
                // falls back to its defaults while Bluetooth keeps the user's settings. Copy
                // anything missing across and let the drivers pick it up off the UI thread.
                StartupLoadOutcome startup = await StartupIssueAggregator.RunStartupLoadAsync(
                    _isAdmin,
                    SettingsService.SyncMissingValuesAsync,
                    DeviceIpcClient.Default.ReloadSettingsAsync,
                    SettingsService.LoadAsync,
                    T,
                    ct);
                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _conflicts = new SettingsConflictState(startup.HasConflicts);
                ApplySettingsToControls(startup.Settings);
                _settingsLoadFailed = startup.SettingsLoadFailed;

                if (startup.Issues.HasIssues)
                    await ShowErrorAsync(startup.Issues.Title, startup.Issues.Message);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                if (startup.StartupReloadFeedbackContext != null)
                {
                    _lastApplyContext = startup.StartupReloadFeedbackContext;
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

            RestartDriverAdminInfoBar.Title = T("Diagnostics.RestartRequiresAdminTitle", "Administrator privileges required");
            RestartDriverAdminInfoBar.Message = T(
                "Diagnostics.RestartRequiresAdmin",
                "Restarting the trackpad driver requires running the Control Panel as administrator. Read-only diagnostics and log export remain available without elevation.");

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
                HapticFeedbackSelection haptic = HapticFeedbackCodec.Decode(s);
                ClickModeRadioButtons.SelectedItem = haptic.Mode switch
                {
                    ClickMode.Disabled => DisableFeedback,
                    ClickMode.MaximumFeedback => MaximumFeedback,
                    _ => MacOSClickOptions
                };
                SilentClicking.IsChecked = haptic.SilentClicking;
                if (haptic.Mode == ClickMode.StandardMacOS)
                    FeedbackSlider.Value = haptic.StrengthIndex;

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

        private int GetSelectedFeedbackClick() =>
            HapticFeedbackCodec.EncodeClick(
                GetSelectedClickMode(),
                FeedbackSlider.Value,
                SilentClicking.IsChecked == true);

        internal static int ComputeFeedbackClick(bool disableFeedback, bool maximumFeedback, double sliderValue, bool silentClicking)
        {
            ClickMode mode = disableFeedback
                ? ClickMode.Disabled
                : maximumFeedback
                    ? ClickMode.MaximumFeedback
                    : ClickMode.StandardMacOS;
            return HapticFeedbackCodec.EncodeClick(mode, sliderValue, silentClicking);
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
                await ShowErrorAsync(T("Message.Error", "Error"), SettingsApplyCoordinator.FormatValidationError(validationError, T));
                return;
            }

            bool allowNonAdminChanged = SettingsApplyCoordinator.DidAllowNonAdminAccessChange(_savedSettings, current);
            CancellationToken ct = _closeCts.Token;
            SetApplyingState(true);
            try
            {
                if (!await ConfirmApplyIfNeededAsync(ct))
                    return;

                SettingsApplyOutcome outcome = await _applyCoordinator.ApplyAsync(
                    current,
                    allowNonAdminChanged,
                    CommitSavedSettings,
                    ct);

                if (ShouldSkipFeedback(outcome, ct))
                    return;

                _lastApplyContext = outcome.FeedbackContext;
                RenderApplyFeedback(_lastApplyContext!);
            }
            catch (OperationCanceledException) when (IsWindowClosing(ct))
            {
                // Window closed while Apply was in flight.
            }
            finally
            {
                FinishApplyingState();
            }
        }

        private bool IsWindowClosing(CancellationToken ct) => _isClosed || ct.IsCancellationRequested;

        private bool ShouldSkipFeedback(SettingsApplyOutcome outcome, CancellationToken ct) =>
            outcome.Cancelled || IsWindowClosing(ct) || outcome.FeedbackContext == null;

        private async Task<bool> ConfirmApplyIfNeededAsync(CancellationToken ct)
        {
            if (!_settingsLoadFailed)
                return true;

            bool proceed = await ConfirmAsync(
                T("Message.Warning", "Warning"),
                T("Message.ApplyAfterLoadError", "Settings could not be fully read from the registry at startup. Applying now may overwrite existing settings with defaults. Continue anyway?"));
            return proceed && !IsWindowClosing(ct);
        }

        private void CommitSavedSettings(TrackpadSettings saved)
        {
            if (_isClosed)
                return;

            _settingsLoadFailed = false;
            _conflicts.MarkSaved();
            _savedSettings = saved;
            UpdateLiveViewStopWarning(saved.StopPressure != -1 || saved.StopSize != -1);
            UpdateDirtyState();
        }

        private void FinishApplyingState()
        {
            if (!_isClosed)
                SetApplyingState(false);
            else
                _isApplying = false;
        }

        private async Task ReloadDriversAndShowStatusAsync(bool allowNonAdminChanged)
        {
            if (_isApplying || _isClosed)
                return;

            CancellationToken ct = _closeCts.Token;
            SetApplyingState(true);
            try
            {
                SettingsApplyOutcome outcome = await _applyCoordinator.ReloadAsync(allowNonAdminChanged, ct);
                if (outcome.Cancelled || _isClosed || ct.IsCancellationRequested || outcome.FeedbackContext == null)
                    return;

                _lastApplyContext = outcome.FeedbackContext;
                RenderApplyFeedback(_lastApplyContext);
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while Retry reload was in flight.
            }
            finally
            {
                FinishApplyingState();
            }
        }

        private void RenderApplyFeedback(SettingsApplyContext context)
        {
            ApplyFeedbackPresentation presentation = SettingsApplyCoordinator.BuildFeedbackPresentation(context, T);
            ApplyFeedback feedback = presentation.Feedback;

            _currentRetryAction = feedback.RetryAction;
            StatusInfoBar.Severity = feedback.Severity switch
            {
                ApplyStatusSeverity.Success => InfoBarSeverity.Success,
                ApplyStatusSeverity.Warning => InfoBarSeverity.Warning,
                ApplyStatusSeverity.Error => InfoBarSeverity.Error,
                _ => InfoBarSeverity.Informational
            };
            StatusInfoBar.Message = feedback.Message;

            bool hasDetail = !string.IsNullOrWhiteSpace(feedback.Detail);
            StatusInfoBarDetailText.Text = hasDetail ? feedback.Detail! : "";
            StatusInfoBarDetailText.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;

            bool hasRetry = presentation.RetryButtonText != null;
            if (hasRetry)
                StatusInfoBarRetryButton.Content = presentation.RetryButtonText;
            StatusInfoBarRetryButton.Visibility = hasRetry ? Visibility.Visible : Visibility.Collapsed;
            StatusInfoBar.IsOpen = true;

            if (presentation.WarningBanner.IsOpen)
            {
                ApplyWarningInfoBar.Title = presentation.WarningBanner.Title;
                ApplyWarningInfoBar.Message = presentation.WarningBanner.Message;
            }

            ApplyWarningInfoBar.IsOpen = presentation.WarningBanner.IsOpen;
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

        private void UpdateDiagnosticsConnectionSummary() =>
            DiagnosticsConnectionSummary.Text = DriverRestartEvaluator.FormatDiagnosticsConnectionSummary(_deviceStatus, T);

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

                string driverInfo = DriverRestartEvaluator.FormatDeviceDriverInfo(device, unknownText);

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
            DriverRestartPrecheckResult precheck = DriverRestartEvaluator.EvaluatePrecheck(
                _isAdmin,
                _isRestartingDriver,
                PnpDeviceService.IsRestartInProgress,
                T);
            if (precheck.Status != DriverRestartPrecheckStatus.Ready)
            {
                if (precheck.DisableRestartButton)
                    RestartDriverButton.IsEnabled = false;
                if (precheck.OpenAdminInfoBar)
                    RestartDriverAdminInfoBar.IsOpen = true;
                RestartDriverStatusText.Text = precheck.StatusMessage ?? "";
                RestartDriverStatusText.Visibility = Visibility.Visible;
                return;
            }

            SetRestartDriverBusyState(isBusy: true);
            try
            {
                _lastPnpDevices = await PnpDeviceService.EnumerateTrackpadDevicesAsync();
                RenderDiagnosticsDevices(_lastPnpDevices);

                IReadOnlyList<PnpDeviceInfo> targets = PnpHardwareIdMatcher.SelectRestartTargets(_lastPnpDevices);
                if (targets.Count == 0)
                {
                    string msg = T("Diagnostics.RestartNoTargets", "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                    return;
                }

                if (!await ConfirmDriverRestartAsync(targets))
                {
                    RestartDriverStatusText.Visibility = Visibility.Collapsed;
                    return;
                }

                await ExecuteDriverRestartAsync(targets);
            }
            catch (Exception ex)
            {
                RestartDriverStatusText.Text = string.Format(T("Diagnostics.RestartError", "Driver restart failed: {0}"), ex.Message);
                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
            }
            finally
            {
                CompleteDriverRestartUiState();
            }
        }

        private void SetRestartDriverBusyState(bool isBusy)
        {
            _isRestartingDriver = isBusy;
            RestartDriverButton.IsEnabled = !isBusy && _isAdmin;
            RefreshDiagnosticsButton.IsEnabled = !isBusy;
            RestartDriverProgressRing.IsActive = isBusy;
            RestartDriverProgressRing.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
            if (isBusy)
            {
                RestartDriverStatusText.Text = T("Diagnostics.Restarting", "Restarting matched Magic Trackpad 2 PnP driver instance(s)...");
                RestartDriverStatusText.Visibility = Visibility.Visible;
            }
        }

        private async Task<bool> ConfirmDriverRestartAsync(IReadOnlyList<PnpDeviceInfo> targets)
        {
            ContentDialog confirmDialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = T("Diagnostics.RestartConfirmTitle", "Restart Trackpad Driver"),
                Content = new TextBlock
                {
                    Text = DriverRestartEvaluator.FormatRestartConfirmMessage(targets, T),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                },
                PrimaryButtonText = T("Diagnostics.RestartConfirmAction", "Restart"),
                CloseButtonText = T("Message.Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            RestartDriverProgressRing.IsActive = false;
            RestartDriverProgressRing.Visibility = Visibility.Collapsed;
            return await confirmDialog.ShowAsync() == ContentDialogResult.Primary;
        }

        private async Task ExecuteDriverRestartAsync(IReadOnlyList<PnpDeviceInfo> targets)
        {
            RestartDriverProgressRing.IsActive = true;
            RestartDriverProgressRing.Visibility = Visibility.Visible;
            RestartRecoveryInfoBar.IsOpen = false;
            RestartDriverStatusText.Text = T("Diagnostics.Restarting", "Restarting matched Magic Trackpad 2 PnP driver instance(s)...");
            RestartDriverStatusText.Visibility = Visibility.Visible;

            AppendRecoveryLogs(DriverRestartEvaluator.FormatStartLogEntries(targets, static () => DateTime.Now.ToString("HH:mm:ss")));

            PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(targets, DriverRestartTimeout);
            DriverRestartEvaluation evaluation = DriverRestartEvaluator.EvaluateResult(
                result,
                T,
                static () => DateTime.Now.ToString("HH:mm:ss"));

            AppendRecoveryLogs(evaluation.LogEntries);
            if (evaluation.OpenAdminInfoBar)
                RestartDriverAdminInfoBar.IsOpen = true;

            if (evaluation.ShouldRefreshDiagnostics)
            {
                // Give Windows a brief moment to finish starting the re-enabled driver before probing.
                await Task.Delay(1200);
                await RefreshDiagnosticsAsync();
            }

            RestartDriverStatusText.Text = evaluation.StatusMessage;
            if (evaluation.RecoveryBanner.IsOpen)
            {
                RestartRecoveryInfoBar.Severity = evaluation.RecoveryBanner.Severity == DriverRestartBannerSeverity.Error
                    ? InfoBarSeverity.Error
                    : InfoBarSeverity.Warning;
                RestartRecoveryInfoBar.Title = evaluation.RecoveryBanner.Title;
                RestartRecoveryInfoBar.Message = evaluation.RecoveryBanner.Message;
                RestartRecoveryInfoBar.IsOpen = true;
            }

            if (evaluation.ShouldRefreshDiagnostics)
            {
                AppendRecoveryLog(DriverRestartEvaluator.FormatPostRestartProbeLog(_deviceStatus, DateTime.Now.ToString("HH:mm:ss")));
            }
        }

        private void CompleteDriverRestartUiState()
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
                RestartDriverButton.IsEnabled = _isAdmin;
                _isRestartingDriver = false;
            }
        }

        private void AppendRecoveryLogs(IReadOnlyList<string> lines)
        {
            foreach (string line in lines)
                AppendRecoveryLog(line);
        }

        private async void MonitorBackgroundRestartCompletionAsync()
        {
            try
            {
                await PnpDeviceService.WaitForActiveRestartToExitAsync();
            }
            catch (Exception ex)
            {
                // Best-effort wait; log diagnostics and re-check live guard state on the UI thread.
                Debug.WriteLine($"Background PnP restart wait failed: {ex}");
            }

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (PnpDeviceService.IsRestartInProgress)
                    return;

                _isRestartingDriver = false;
                RestartDriverButton.IsEnabled = _isAdmin;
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
                    DriverRestartEvaluator.ToBatteryProbeResult(_deviceStatus),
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
                    DriverRestartEvaluator.ToBatteryProbeResult(_deviceStatus),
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
            LiftFingerMode liftMode = StopDoNothing.IsChecked == true
                ? LiftFingerMode.DoNothing
                : StopPressure.IsChecked == true
                    ? LiftFingerMode.StopPressure
                    : LiftFingerMode.StopSize;

            SettingsFormInput input = new SettingsFormInput(
                ClickMode: GetSelectedClickMode(),
                FeedbackSliderValue: FeedbackSlider.Value,
                SilentClicking: SilentClicking.IsChecked == true,
                LiftFingerMode: liftMode,
                StopPressureRawValue: StopPressureValue.Value,
                StopSizeRawValue: StopSizeValue.Value,
                IgnoreButtonFinger: IgnoreButtonFinger.IsChecked == true,
                IgnoreNearFingers: IgnoreNearFingers.IsChecked == true,
                PalmRejection: PalmRejection.IsChecked == true,
                InvertMovement: InvertMovement.IsChecked == true,
                ThreeFingerDrag: ThreeFingerDrag.IsChecked == true,
                ThreeFingerDragDelayRawValue: ThreeFingerDragDelayValue.Value,
                AllowNonAdminAccess: AllowNonAdminAccess.IsChecked == true);

            int fallbackDelayMs = _savedSettings?.ThreeFingerDragReleaseDelayMs ?? new TrackpadSettings().ThreeFingerDragReleaseDelayMs;
            return SettingsApplyCoordinator.TryBuildSettings(input, fallbackDelayMs, out s, out validationError);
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
