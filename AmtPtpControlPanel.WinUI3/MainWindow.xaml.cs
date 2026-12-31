using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed partial class MainWindow : Window
    {
        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _isWindowVisible = true;
        private bool _liveViewRunning;
        private DeviceStatusSnapshot _deviceStatus = DeviceStatusSnapshot.Checking;
        private ApplyOutcomeKind? _lastApplyOutcome;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _deviceChangeDebounceTimer;
        private readonly DeviceChangeWatcher _deviceChangeWatcher = new DeviceChangeWatcher();
        private readonly DeviceStatusPoller _statusPoller;
        private readonly CancellationTokenSource _windowCloseCts = new CancellationTokenSource();
        private bool _isWindowMinimized;
        private bool _isClosed;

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
                BtDevice.GetBatteryWithStatusAsync,
                UsbDevice.GetBatteryWithStatusAsync,
                OnDeviceStatusUpdated,
                DeviceStatusPoller.DefaultQueryDeadline);
            AppWindow.Changed += AppWindow_Changed;

            RootGrid.Loaded += MainWindow_Loaded;
            RootGrid.ActualThemeChanged += (s, e) => UpdateTitleBarButtonColors();
            VisibilityChanged += MainWindow_VisibilityChanged;
            Activated += MainWindow_Activated;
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
                try
                {
                    await DeviceStatusPoller.QueryPairAsync(
                        UsbDevice.ReloadSettingsWithStatusAsync,
                        BtDevice.ReloadSettingsWithStatusAsync,
                        DeviceStatusPoller.DefaultQueryDeadline,
                        _windowCloseCts.Token);
                }
                catch (OperationCanceledException) when (_isClosed)
                {
                    return;
                }
            }

            if (_isClosed)
                return;

            LoadSettings();

            _deviceChangeWatcher.Start(WinRT.Interop.WindowNative.GetWindowHandle(this));
            UpdateMinimizedState();

            await RefreshDeviceStatusAsync();

            if (!_isClosed && !_isWindowMinimized)
                _pollTimer.Start();
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            _isClosed = true;
            _liveViewRunning = false;
            VisibilityChanged -= MainWindow_VisibilityChanged;
            Activated -= MainWindow_Activated;
            AppWindow.Changed -= AppWindow_Changed;
            _pollTimer.Stop();
            _deviceChangeDebounceTimer.Stop();
            _deviceChangeWatcher.Dispose();
            _statusPoller.Dispose();
            _windowCloseCts.Cancel();
            _windowCloseCts.Dispose();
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

            BatteryTitle.Text = T("Section.DeviceBattery", "Device & Battery");
            UpdateBatteryButton.Content = T("ctlBatteryUpdate", "Update Battery");
            RenderDeviceStatus();
            if (ApplyStatusInfoBar.IsOpen)
                RenderApplyStatusInfoBar(open: true);

            NavMainItem.Content = T("Section.Main", "Main");
            NavLiveViewItem.Content = T("Section.LiveView", "Live view");
            NavGitHubItem.Content = T("Link.GitHub", "Project on GitHub");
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
                LiveViewPane.Visibility = Visibility.Visible;
                UpdateLiveViewState();
            }
            else if (ReferenceEquals(args.SelectedItem, NavMainItem))
            {
                UpdateLiveViewState();
                LiveViewPane.Visibility = Visibility.Collapsed;
                MainPane.Visibility = Visibility.Visible;
            }

            // Selection visual states can reapply PathIcon's fill; restore the outline.
            DispatcherQueue.TryEnqueue(RestyleNavIcons);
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
                    (DeviceQueryResult usbResult, DeviceQueryResult btResult) =
                        await DeviceStatusPoller.QueryPairAsync(
                            UsbDevice.ReloadSettingsWithStatusAsync,
                            BtDevice.ReloadSettingsWithStatusAsync,
                            DeviceStatusPoller.DefaultQueryDeadline,
                            _windowCloseCts.Token);

                    if (_isClosed)
                        return;

                    UpdateLiveViewStopWarning(StopDoNothing.IsChecked != true);
                    _lastApplyOutcome = DeviceStatusResolver.ResolveApplyOutcome(usbResult, btResult);
                    RenderApplyStatusInfoBar(open: true);
                }
            }
            catch (OperationCanceledException) when (_isClosed)
            {
                // Window closed while reloading driver settings.
            }
            finally
            {
                if (!_isClosed)
                    ApplyButton.IsEnabled = true;
            }
        }

        private void ApplyStatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
        {
            ApplyStatusInfoBar.Visibility = Visibility.Collapsed;
        }

        private void RenderApplyStatusInfoBar(bool open)
        {
            if (_lastApplyOutcome is not ApplyOutcomeKind outcome)
                return;

            string btName = GetTransportDisplayName(DeviceTransport.Bluetooth);
            string usbName = GetTransportDisplayName(DeviceTransport.Usb);

            switch (outcome)
            {
                case ApplyOutcomeKind.AppliedBluetooth:
                    ApplyStatusInfoBar.Severity = InfoBarSeverity.Success;
                    ApplyStatusInfoBar.Message = string.Format(
                        T("Apply.AppliedTransport", "Settings saved and applied to {0} trackpad."),
                        btName);
                    break;
                case ApplyOutcomeKind.AppliedUsb:
                    ApplyStatusInfoBar.Severity = InfoBarSeverity.Success;
                    ApplyStatusInfoBar.Message = string.Format(
                        T("Apply.AppliedTransport", "Settings saved and applied to {0} trackpad."),
                        usbName);
                    break;
                case ApplyOutcomeKind.AppliedBoth:
                    ApplyStatusInfoBar.Severity = InfoBarSeverity.Success;
                    ApplyStatusInfoBar.Message = string.Format(
                        T("Apply.AppliedBoth", "Settings saved and applied to {0} and {1} trackpads."),
                        usbName,
                        btName);
                    break;
                case ApplyOutcomeKind.SavedReloadFailed:
                    ApplyStatusInfoBar.Severity = InfoBarSeverity.Warning;
                    ApplyStatusInfoBar.Message = T(
                        "Apply.SavedReloadFailed",
                        "Settings saved to the registry, but the driver could not reload them right now.");
                    break;
                default:
                    ApplyStatusInfoBar.Severity = InfoBarSeverity.Informational;
                    ApplyStatusInfoBar.Message = T(
                        "Apply.SavedRegistryOnly",
                        "Settings saved to the registry. Changes will apply when a trackpad reconnects.");
                    break;
            }

            if (open)
            {
                ApplyStatusInfoBar.Visibility = Visibility.Visible;
                ApplyStatusInfoBar.IsOpen = true;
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

            TimeSpan nextInterval = DeviceStatusResolver.GetPollInterval(_deviceStatus.State);
            if (_pollTimer.Interval != nextInterval)
                _pollTimer.Interval = nextInterval;
        }

        private string GetTransportDisplayName(DeviceTransport transport)
        {
            return transport switch
            {
                DeviceTransport.Bluetooth => T("Transport.Bluetooth", "Bluetooth"),
                DeviceTransport.Usb => T("Transport.USB", "USB"),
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
                        int glyphCode = _deviceStatus.Transport == DeviceTransport.Usb
                            ? 0xF5FD + bucket
                            : 0xF5F2 + bucket;
                        BatteryIcon.Glyph = ((char)glyphCode).ToString();
                        BatteryIcon.Opacity = 1.0;

                        string timestamp = (_deviceStatus.LastChecked ?? DateTime.Now)
                            .ToString("t", CultureInfo.CurrentCulture);
                        BatteryStatusText.Text = string.Format(
                            T("Battery.LastChecked", "Last checked: {0} \u00B7 Auto-refresh active"),
                            timestamp);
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
                        break;
                    }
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
