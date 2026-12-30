using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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
        private bool _appliedAllowNonAdminAccess;
        private bool _testingClick;
        private bool _isWindowVisible = true;
        private bool _liveViewRunning;
        private bool _windowClosed;
        private uint? _batteryLevel;
        private string? _batterySource;
        private DateTime? _batteryLastUpdated;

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
                UsbDevice.ReloadSettings();
                BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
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
            TestClickButton.Content = T("ctlTestClick", "Test click");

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

            BatteryTitle.Text = _batteryLevel is uint level
                ? string.Format("{0} ({1}%)", T("Section.Battery", "Battery"), level)
                : T("Section.Battery", "Battery");
            BatteryStatusText.Text = FormatBatteryStatus();
            UpdateBatteryButton.Content = T("ctlBatteryUpdate", "Update Battery");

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

            RestartRequiredInfoBar.Title = T("Status.RestartRequiredTitle", "Reconnect required");
            RestartRequiredInfoBar.Message = T("Status.RestartRequired", "Reconnect the trackpad or restart the driver for the non-admin access change to take effect.");
        }

        private void LoadSettings()
        {
            TrackpadSettings s = SettingsService.Load();
            _appliedAllowNonAdminAccess = s.AllowNonAdminAccess != 0;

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

            UpdateClickControlsState();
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

            UpdateClickControlsState();
        }

        private void UpdateClickControlsState()
        {
            bool macEnabled = MacOSClickOptions.IsChecked == true;
            SilentClicking.IsEnabled = macEnabled;
            FeedbackSlider.IsEnabled = macEnabled;
            TestClickButton.IsEnabled = !_testingClick && DisableFeedback.IsChecked != true;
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
                    bool allowNonAdminChanged = (AllowNonAdminAccess.IsChecked == true) != _appliedAllowNonAdminAccess;
                    _appliedAllowNonAdminAccess = AllowNonAdminAccess.IsChecked == true;

                    (TransportResult usb, TransportResult bt) = await Task.Run(() =>
                    {
                        TransportResult usbResult = UsbDevice.ReloadSettingsWithResult();
                        TransportResult btResult = BtDevice.ReloadSettingsWithResult();
                        return (usbResult, btResult);
                    });

                    UpdateLiveViewStopWarning(StopDoNothing.IsChecked != true);
                    ShowApplyStatusInfoBar(usb, bt);

                    if (allowNonAdminChanged)
                    {
                        ShowRestartRequiredInfoBar();
                    }
                }
            }
            finally
            {
                ApplyButton.IsEnabled = true;
            }
        }

        private void ShowApplyStatusInfoBar(TransportResult usb, TransportResult bt)
        {
            if (usb.Succeeded && bt.Succeeded)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Success,
                    T("Status.ApplySuccessTitle", "Settings applied"),
                    T("Status.ApplySuccessBoth", "Settings saved and reloaded on USB and Bluetooth trackpads."));
            }
            else if (usb.Succeeded && bt.IsAbsent)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Success,
                    T("Status.ApplySuccessTitle", "Settings applied"),
                    T("Status.ApplySuccessUsb", "Settings saved and reloaded on the USB trackpad."));
            }
            else if (bt.Succeeded && usb.IsAbsent)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Success,
                    T("Status.ApplySuccessTitle", "Settings applied"),
                    T("Status.ApplySuccessBt", "Settings saved and reloaded on the Bluetooth trackpad."));
            }
            else if (usb.Succeeded && bt.IsFailure)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyPartialTitle", "Settings partially applied"),
                    string.Format(
                        T("Status.ApplyUsbOkBtFailed", "Settings saved and reloaded on USB, but the Bluetooth driver failed to reload ({0})."),
                        FormatTransportFailure(bt)));
            }
            else if (bt.Succeeded && usb.IsFailure)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyPartialTitle", "Settings partially applied"),
                    string.Format(
                        T("Status.ApplyBtOkUsbFailed", "Settings saved and reloaded on Bluetooth, but the USB driver failed to reload ({0})."),
                        FormatTransportFailure(usb)));
            }
            else if (usb.IsFailure && bt.IsFailure)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        T("Status.ApplyBothReloadFailed", "Settings were saved to the registry, but both drivers failed to reload (USB: {0}; Bluetooth: {1}). Try reconnecting the trackpad."),
                        FormatTransportFailure(usb),
                        FormatTransportFailure(bt)));
            }
            else if (usb.IsFailure)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        T("Status.ApplyUsbReloadFailed", "Settings were saved to the registry, but the USB driver failed to reload ({0}). Try reconnecting the trackpad."),
                        FormatTransportFailure(usb)));
            }
            else if (bt.IsFailure)
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        T("Status.ApplyBtReloadFailed", "Settings were saved to the registry, but the Bluetooth driver failed to reload ({0}). Try reconnecting the trackpad."),
                        FormatTransportFailure(bt)));
            }
            else
            {
                ShowStatusInfoBar(
                    InfoBarSeverity.Warning,
                    T("Status.ApplyNoDeviceTitle", "Settings saved"),
                    T("Status.ApplyNoDevice", "Settings were saved to the registry, but no active USB or Bluetooth trackpad reloaded them. They will take effect the next time a trackpad connects."));
            }
        }

        private async void TestClickButton_Click(object sender, RoutedEventArgs e)
        {
            if (_testingClick || DisableFeedback.IsChecked == true)
                return;

            GetSelectedClickFeedback(out _, out uint clickStrength, out _);

            _testingClick = true;
            UpdateClickControlsState();
            try
            {
                (TransportResult bt, TransportResult usb) = await Task.Run(() =>
                {
                    TransportResult btResult = BtDevice.ActuateWithResult(clickStrength);
                    if (btResult.Succeeded)
                        return (btResult, new TransportResult(TransportResultKind.Absent));

                    TransportResult usbResult = UsbDevice.ActuateWithResult(clickStrength);
                    return (btResult, usbResult);
                });

                if (!bt.Succeeded && !usb.Succeeded)
                {
                    ShowTestClickFailureInfoBar(usb, bt);
                }
            }
            finally
            {
                _testingClick = false;
                UpdateClickControlsState();
            }
        }

        private void ShowTestClickFailureInfoBar(TransportResult usb, TransportResult bt)
        {
            string message;
            if (usb.IsFailure && bt.IsFailure)
            {
                message = string.Format(
                    T("Status.TestClickFailedBoth", "Could not trigger a test click (USB: {0}; Bluetooth: {1})."),
                    FormatTransportFailure(usb),
                    FormatTransportFailure(bt));
            }
            else if (usb.IsFailure)
            {
                message = string.Format(
                    T("Status.TestClickFailedUsb", "Could not trigger a test click on the USB trackpad ({0})."),
                    FormatTransportFailure(usb));
            }
            else if (bt.IsFailure)
            {
                message = string.Format(
                    T("Status.TestClickFailedBt", "Could not trigger a test click on the Bluetooth trackpad ({0})."),
                    FormatTransportFailure(bt));
            }
            else
            {
                message = T("Status.TestClickFailed", "Could not trigger a test click. Make sure a Magic Trackpad 2 is connected via USB or Bluetooth.");
            }

            ShowStatusInfoBar(
                InfoBarSeverity.Warning,
                T("Status.TestClickFailedTitle", "Test click failed"),
                message);
        }

        private static string FormatTransportFailure(TransportResult result)
        {
            return result.Kind switch
            {
                TransportResultKind.Denied => T("Status.ReasonDenied", "access denied"),
                TransportResultKind.Timeout => T("Status.ReasonTimeout", "timed out"),
                TransportResultKind.Rejected => !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : T("Status.ReasonRejected", "rejected by driver"),
                _ => !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : T("Status.ReasonRejected", "rejected by driver")
            };
        }

        private void ShowStatusInfoBar(InfoBarSeverity severity, string title, string message)
        {
            StatusInfoBar.Severity = severity;
            StatusInfoBar.Title = title;
            StatusInfoBar.Message = message;
            StatusInfoBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = true;
        }

        private void ShowRestartRequiredInfoBar()
        {
            RestartRequiredInfoBar.Title = T("Status.RestartRequiredTitle", "Reconnect required");
            RestartRequiredInfoBar.Message = T("Status.RestartRequired", "Reconnect the trackpad or restart the driver for the non-admin access change to take effect.");
            RestartRequiredInfoBar.Visibility = Visibility.Visible;
            RestartRequiredInfoBar.IsOpen = true;
        }

        private void InfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
        {
            if (!sender.IsOpen)
                sender.Visibility = Visibility.Collapsed;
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
            uint level;
            if (BtDevice.SendIoctl(BtDevice.IOCTL_GET_BATTERY, out level))
                ShowBattery("Bluetooth", level);
            else if (UsbDevice.GetBattery(out level))
                ShowBattery("USB", level);
            else if (showErrorOnFailure)
                await ShowErrorAsync(
                    T("Message.Error", "Error"),
                    T("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found."));
        }

        private void ShowBattery(string source, uint level)
        {
            if (level > 100)
                return;

            _batteryLevel = level;
            BatteryProgressBar.Value = level;

            int bucket = Math.Clamp((int)Math.Round(level / 10.0, MidpointRounding.AwayFromZero), 0, 10);
            int glyphCode = source == "USB" ? 0xF5FD + bucket : 0xF5F2 + bucket;
            BatteryIcon.Glyph = ((char)glyphCode).ToString();

            _batterySource = source;
            _batteryLastUpdated = DateTime.Now;

            BatteryTitle.Text = string.Format("{0} ({1}%)", T("Section.Battery", "Battery"), level);
            BatteryStatusText.Text = FormatBatteryStatus();
        }

        private string FormatBatteryStatus()
        {
            if (_batterySource == null || _batteryLastUpdated is not DateTime updated)
                return "";

            return string.Format(
                T("Battery.LastUpdated", "Battery ({0}) --- LAST UPDATED: {1}"),
                _batterySource,
                updated.ToString(CultureInfo.CurrentCulture));
        }

        private void GetSelectedClickFeedback(out int buttonDisabled, out uint feedbackClick, out uint feedbackRelease)
        {
            if (DisableFeedback.IsChecked == true)
            {
                buttonDisabled = 1;
                feedbackClick = 0;
                feedbackRelease = 0;
            }
            else if (MaximumFeedback.IsChecked == true)
            {
                buttonDisabled = 0;
                feedbackClick = 0xffffff;
                feedbackRelease = 0xffffff;
            }
            else
            {
                buttonDisabled = 0;

                int strength = (int)Math.Round(FeedbackSlider.Value);
                feedbackClick = strength == 0 ? 0x040415u : strength == 1 ? 0x060617u : 0x08081eu;
                feedbackRelease = strength == 0 ? 0x000010u : strength == 1 ? 0x000014u : 0x020218u;

                if (SilentClicking.IsChecked == true)
                {
                    feedbackClick &= 0x0000ffu;
                    feedbackRelease &= 0x0000ffu;
                }
            }
        }

        private async Task<bool> SaveSettingsAsync()
        {
            TrackpadSettings s = new TrackpadSettings();

            GetSelectedClickFeedback(out int buttonDisabled, out uint feedbackClick, out uint feedbackRelease);
            s.ButtonDisabled = buttonDisabled;
            s.FeedbackClick = (int)feedbackClick;
            s.FeedbackRelease = (int)feedbackRelease;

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
