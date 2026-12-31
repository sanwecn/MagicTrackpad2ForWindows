using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed partial class MainWindow : Window
    {
        private static readonly TimeSpan DriverRestartTimeout = TimeSpan.FromSeconds(15);

        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _isWindowVisible = true;
        private bool _liveViewRunning;
        private bool _windowClosed;
        private bool _isProbingBattery;
        private bool _isRefreshingDiagnostics;
        private bool _isRestartingDriver;
        private bool _isExportingDiagnostics;
        private ConnectionState _connectionState = ConnectionState.Probing;
        private BatteryProbeResult? _lastProbeResult;
        private IReadOnlyList<PnpDeviceInfo> _lastPnpDevices = Array.Empty<PnpDeviceInfo>();
        private readonly StringBuilder _recoveryLog = new StringBuilder();

        public MainWindow()
        {
            InitializeComponent();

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

            RootGrid.Loaded += MainWindow_Loaded;
            RootGrid.ActualThemeChanged += (s, e) => UpdateTitleBarButtonColors();
            VisibilityChanged += MainWindow_VisibilityChanged;
            Activated += MainWindow_Activated;
            AppWindow.Changed += AppWindow_Changed;
            Closed += MainWindow_Closed;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateTitleBarButtonColors();
            ApplyLocalization();
            PopulateLanguageCombo();
            LoadLiveViewOptions();

            // Installing or updating the driver empties the USB driver's settings, so it
            // falls back to its defaults while Bluetooth keeps the user's settings. Copy
            // anything missing across and let the drivers pick it up.
            if (SettingsService.SyncMissingValues())
            {
                await TrackpadDeviceProbe.ReloadDriversAsync();
            }

            LoadSettings();

            await UpdateBatteryAsync(showErrorOnFailure: false);
        }

        private static readonly SolidColorBrush NavIconLightBrush = new SolidColorBrush(Colors.Black);
        private static readonly SolidColorBrush NavIconDarkBrush = new SolidColorBrush(Colors.White);

        private void OutlinedPathIcon_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not PathIcon icon)
                return;

            ApplyOutlinedPathIconStyle(icon);
            icon.ActualThemeChanged += (s, e) =>
                icon.DispatcherQueue.TryEnqueue(() => ApplyOutlinedPathIconStyle(icon));
        }

        private static void ApplyOutlinedPathIconStyle(PathIcon icon)
        {
            Microsoft.UI.Xaml.Shapes.Path? path = FindDescendantPath(icon);
            if (path == null)
                return;

            // PathIcon only draws a filled shape. Clear the fill and stroke the same
            // geometry so the navigation icons match the outlined icons in the app.
            // Reapply whenever the template may have rebuilt its Path (theme changes).
            path.Fill = null;
            path.StrokeThickness = 1.0;
            path.StrokeLineJoin = PenLineJoin.Round;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.Stroke = icon.ActualTheme == ElementTheme.Dark ? NavIconDarkBrush : NavIconLightBrush;
        }

        private void RestyleNavIcons()
        {
            ApplyOutlinedPathIconStyle(LiveViewNavIcon);
            ApplyOutlinedPathIconStyle(GitHubNavIcon);
        }

        private static Microsoft.UI.Xaml.Shapes.Path? FindDescendantPath(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Shapes.Path path)
                    return path;

                Microsoft.UI.Xaml.Shapes.Path? descendant = FindDescendantPath(child);
                if (descendant != null)
                    return descendant;
            }

            return null;
        }

        private void NavView_Loaded(object sender, RoutedEventArgs e)
        {
            // NavigationView can reset IsPaneOpen when its template is first applied,
            // so close the pane once it is loaded to ensure it starts minimized.
            DispatcherQueue.TryEnqueue(() => NavView.IsPaneOpen = false);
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

            ClickFeedbackTitle.Text = T("Section.ClickFeedbackMacOS", "MacOS click options");
            MacOSClickOptions.Content = T("ctlMacOSClickOptions", "Use macOS Click Options:");
            SilentClicking.Content = T("ctlSilentClicking", "Silent clicking");
            ClickStrengthLabel.Text = T("Section.ClickStrength", "Click strength");
            LightLabel.Text = T("ctlLightLabel", "Light");
            MediumLabel.Text = T("ctlMediumLabel", "Medium");
            FirmLabel.Text = T("ctlFirmLabel", "Firm");

            ClickFeedbackOtherTitle.Text = T("Section.ClickFeedbackOther", "Click options not available in macOS");
            DisableFeedback.Content = T("ctlDisableFeedback", "Disable haptic feedback and force touch button completely");
            MaximumFeedback.Content = T("ctlMaximumFeedback", "Maximum haptic feedback (very clicky and loud!)");

            LiftFingerTitle.Text = T("groupBox3", "When you lift your finger from the trackpad");
            StopDoNothing.Content = T("ctlStopDoNothing", "Do nothing");
            StopPressureText.Text = T("ctlStopPressure", "Stop the pointer if the pressure is less than or equal to");
            StopPressureLabelText.Text = T("ctlStopPressureLabel", "units. (0 means no pressure; 0 is a good value)");
            StopSizeText.Text = T("ctlStopSize", "Stop the pointer if the size of the touch area is less than or equal to");
            StopSizeLabelText.Text = T("ctlStopSizeLabel", "units. (7 is a good value)");

            OtherOptionsTitle.Text = T("groupBox4", "Other options");
            IgnoreNearFingers.Content = T("ctlIgnoreNearFingers", "Ignore input from fingers not touching the trackpad surface");
            IgnoreButtonFingerText.Text = T("ctlIgnoreButtonFinger", "Ignore input from the finger used to click the force touch button (useful for dragging, if you use your thumb to click the button and your index finger to move the pointer, for example)");
            PalmRejection.Content = T("ctlPalmRejection", "Palm Rejection");
            InvertMovementText.Text = T("ctlInvertMovement", "Invert up/down and left/right (for upside-down use)");
            AllowNonAdminAccessText.Text = T("ctlAllowNonAdminAccess", "ADVANCED: Let non-admin apps communicate with the drivers");
            LanguageLabel.Text = T("ctlLanguage", "UI language");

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
                T("groupBox3", "When you lift your finger from the trackpad"),
                T("ctlStopDoNothing", "Do nothing"));
            LiveView.ApplyLocalization();

            TouchpadSettingsButton.Content = T("ctlTouchpadSettings", "Windows Touchpad Settings");
            ApplyButton.Content = T("ctlApply", "Apply");
        }

        private void LoadSettings()
        {
            TrackpadSettings s = SettingsService.Load();

            if (s.ButtonDisabled != 0)
            {
                DisableFeedback.IsChecked = true;
            }
            else if (s.FeedbackClick == 0xffffff && s.FeedbackRelease == 0xffffff)
            {
                MaximumFeedback.IsChecked = true;
            }
            else
            {
                MacOSClickOptions.IsChecked = true;

                if ((s.FeedbackClick & 0xffff00) == 0 && (s.FeedbackRelease & 0xffff00) == 0)
                    SilentClicking.IsChecked = true;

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
            }
            else if (s.StopPressure != -1)
            {
                StopPressure.IsChecked = true;
                StopPressureValue.Value = s.StopPressure;
            }
            else
            {
                StopSize.IsChecked = true;
                StopSizeValue.Value = s.StopSize;
            }

            IgnoreButtonFinger.IsChecked = s.IgnoreButtonFinger != 0;
            IgnoreNearFingers.IsChecked = s.IgnoreNearFingers != 0;
            PalmRejection.IsChecked = s.PalmRejection != 0;
            InvertMovement.IsChecked = s.InvertMovement != 0;
            AllowNonAdminAccess.IsChecked = s.AllowNonAdminAccess != 0;

            UpdateLiveViewStopWarning(s.StopPressure != -1 || s.StopSize != -1);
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
            if (args.WindowActivationState != WindowActivationState.Deactivated && !_liveViewRunning)
                UpdateLiveViewState();
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPresenterChange || args.DidVisibilityChange)
                UpdateLiveViewState();
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            _windowClosed = true;
            _liveViewRunning = false;
            VisibilityChanged -= MainWindow_VisibilityChanged;
            Activated -= MainWindow_Activated;
            AppWindow.Changed -= AppWindow_Changed;
            LiveView.Shutdown();
        }

        private bool ShouldRunLiveView()
        {
            if (_windowClosed || !ReferenceEquals(NavView.SelectedItem, NavLiveViewItem))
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
            if (ShouldRunLiveView())
            {
                if (!_liveViewRunning)
                    _liveViewRunning = LiveView.Start(WinRT.Interop.WindowNative.GetWindowHandle(this));
            }
            else if (_liveViewRunning)
            {
                _liveViewRunning = false;
                LiveView.Stop();
            }
        }

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (ReferenceEquals(args.SelectedItem, NavLiveViewItem))
            {
                MainPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Collapsed;
                LiveViewPane.Visibility = Visibility.Visible;
                UpdateLiveViewState();
            }
            else if (ReferenceEquals(args.SelectedItem, NavDiagnosticsItem))
            {
                UpdateLiveViewState();
                MainPane.Visibility = Visibility.Collapsed;
                LiveViewPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Visible;
                _ = RefreshDiagnosticsAsync();
            }
            else if (ReferenceEquals(args.SelectedItem, NavMainItem))
            {
                UpdateLiveViewState();
                LiveViewPane.Visibility = Visibility.Collapsed;
                DiagnosticsPane.Visibility = Visibility.Collapsed;
                MainPane.Visibility = Visibility.Visible;
            }

            // Selection visual states can reapply PathIcon's fill; restore the outline.
            DispatcherQueue.TryEnqueue(RestyleNavIcons);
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

        private void ClickOptions_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton radio || radio.IsChecked != true)
                return;

            if (ReferenceEquals(radio, MacOSClickOptions))
            {
                MaximumFeedback.IsChecked = false;
                DisableFeedback.IsChecked = false;
            }
            else if (ReferenceEquals(radio, MaximumFeedback))
            {
                MacOSClickOptions.IsChecked = false;
                DisableFeedback.IsChecked = false;
            }
            else if (ReferenceEquals(radio, DisableFeedback))
            {
                MacOSClickOptions.IsChecked = false;
                MaximumFeedback.IsChecked = false;
            }

            bool macEnabled = MacOSClickOptions.IsChecked == true;
            SilentClicking.IsEnabled = macEnabled;
            FeedbackSlider.IsEnabled = macEnabled;
        }

        private void StopOptions_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton radio || radio.IsChecked != true)
                return;

            if (ReferenceEquals(radio, StopDoNothing))
            {
                StopPressure.IsChecked = false;
                StopSize.IsChecked = false;
            }
            else if (ReferenceEquals(radio, StopPressure))
            {
                StopDoNothing.IsChecked = false;
                StopSize.IsChecked = false;
            }
            else if (ReferenceEquals(radio, StopSize))
            {
                StopDoNothing.IsChecked = false;
                StopPressure.IsChecked = false;
            }

            StopPressureValue.IsEnabled = StopPressure.IsChecked == true;
            StopSizeValue.IsEnabled = StopSize.IsChecked == true;
        }

        private async void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyButton.IsEnabled = false;
            try
            {
                if (await SaveSettingsAsync())
                {
                    DriverReloadResult reload = await TrackpadDeviceProbe.ReloadDriversAsync();
                    UpdateLiveViewStopWarning(StopDoNothing.IsChecked != true);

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
                }
            }
            finally
            {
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
            if (_isProbingBattery)
                return;

            _isProbingBattery = true;
            UpdateBatteryButton.IsEnabled = false;
            _connectionState = ConnectionState.Probing;
            RenderConnectionState();

            try
            {
                BatteryProbeResult result = await TrackpadDeviceProbe.ProbeConnectionAsync();
                _lastProbeResult = result;
                _connectionState = result.State;
                RenderConnectionState();
                UpdateDiagnosticsConnectionSummary();

                if (result.State != ConnectionState.Connected && showErrorOnFailure)
                {
                    string message = result.State == ConnectionState.Error && !string.IsNullOrEmpty(result.ErrorDetail)
                        ? string.Format(T("Message.ConnectionError", "Error communicating with Magic Trackpad 2 driver: {0}"), result.ErrorDetail)
                        : T("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found.");

                    await ShowErrorAsync(T("Message.Error", "Error"), message);
                }
            }
            finally
            {
                _isProbingBattery = false;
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
            if (_isRestartingDriver)
                return;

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
                RestartDriverStatusText.Text = T("Diagnostics.Restarting", "Restarting matched Magic Trackpad 2 PnP driver instance(s)...");
                RestartDriverStatusText.Visibility = Visibility.Visible;

                AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Starting PnP driver restart for {targets.Count} target(s)...");
                foreach (PnpDeviceInfo target in targets)
                {
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] Target: [{target.Transport}] {target.InstanceId}");
                }

                PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(targets, DriverRestartTimeout);

                if (result.MatchedCount == 0)
                {
                    string msg = T("Diagnostics.RestartNoTargets", "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                    RestartDriverStatusText.Text = msg;
                    AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
                }
                else
                {
                    foreach (PnpDeviceRestartOutcome outcome in result.Outcomes)
                    {
                        string prefix = outcome.Succeeded ? "OK" : (outcome.TimedOut ? "TIMEOUT" : "FAILED");
                        AppendRecoveryLog($"[{DateTime.Now:HH:mm:ss}] [{prefix}] [{outcome.Transport}] {outcome.InstanceId}: {outcome.Message}");
                    }

                    // Give Windows a brief moment to finish starting the re-enabled driver before probing.
                    await Task.Delay(1200);

                    await RefreshDiagnosticsAsync();

                    if (result.TimedOut)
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
                RestartDriverButton.IsEnabled = true;
                RefreshDiagnosticsButton.IsEnabled = true;
                _isRestartingDriver = false;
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

        private async Task<bool> SaveSettingsAsync()
        {
            TrackpadSettings s = new TrackpadSettings();

            if (DisableFeedback.IsChecked == true)
            {
                s.ButtonDisabled = 1;
                s.FeedbackClick = 0;
                s.FeedbackRelease = 0;
            }
            else if (MaximumFeedback.IsChecked == true)
            {
                s.ButtonDisabled = 0;
                s.FeedbackClick = 0xffffff;
                s.FeedbackRelease = 0xffffff;
            }
            else
            {
                s.ButtonDisabled = 0;

                int strength = (int)Math.Round(FeedbackSlider.Value);
                s.FeedbackClick = strength == 0 ? 0x040415 : strength == 1 ? 0x060617 : 0x08081e;
                s.FeedbackRelease = strength == 0 ? 0x000010 : strength == 1 ? 0x000014 : 0x020218;

                if (SilentClicking.IsChecked == true)
                {
                    s.FeedbackClick &= 0x0000ff;
                    s.FeedbackRelease &= 0x0000ff;
                }
            }

            if (StopDoNothing.IsChecked == true)
            {
                s.StopPressure = -1;
                s.StopSize = -1;
            }
            else if (StopPressure.IsChecked == true)
            {
                s.StopSize = -1;

                if (!TryReadInt(StopPressureValue, out s.StopPressure) || s.StopPressure < 0)
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.PressureInvalid", "Pressure must be greater than or equal to 0."));
                    return false;
                }
            }
            else
            {
                s.StopPressure = -1;

                if (!TryReadInt(StopSizeValue, out s.StopSize) || s.StopSize < 0)
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.SizeInvalid", "Size must be greater than or equal to 0."));
                    return false;
                }
            }

            s.IgnoreButtonFinger = IgnoreButtonFinger.IsChecked == true ? 1 : 0;
            s.IgnoreNearFingers = IgnoreNearFingers.IsChecked == true ? 1 : 0;
            s.PalmRejection = PalmRejection.IsChecked == true ? 1 : 0;
            s.InvertMovement = InvertMovement.IsChecked == true ? 1 : 0;
            s.AllowNonAdminAccess = AllowNonAdminAccess.IsChecked == true ? 1 : 0;

            try
            {
                SettingsService.Save(s);
                return true;
            }
            catch (Exception ex)
            {
                await ShowErrorAsync(
                    T("Message.Error", "Error"),
                    string.Format(T("Message.RegistryWriteError", "Error writing to the registry: {0}"), ex.Message));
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
