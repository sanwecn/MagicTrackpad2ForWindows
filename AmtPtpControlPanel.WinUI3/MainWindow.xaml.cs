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
using Windows.Graphics;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed partial class MainWindow : Window
    {
        private const double MinWindowWidthDip = 640;
        private const double MinWindowHeightDip = 480;
        private const double MainPaneNarrowThresholdDip = 680;
        private const double LiveViewToolbarStackThresholdDip = 920;

        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _isWindowVisible = true;
        private bool _liveViewRunning;
        private bool _windowClosed;
        private uint? _batteryLevel;
        private string? _batterySource;
        private DateTime? _batteryLastUpdated;
        private IntPtr _hwnd;
        private WndProcDelegate? _wndProcDelegate;
        private IntPtr _wndProcPtr;
        private IntPtr _previousWndProc;
        private bool? _mainPaneNarrow;
        private bool? _liveViewToolbarStacked;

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
            uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
            return (dpi > 0 ? dpi : 96) / 96.0;
        }

        internal static (int Width, int Height) CalculateClampedPixelSize(
            double widthDip,
            double heightDip,
            double dpiScale,
            int workAreaWidth,
            int workAreaHeight)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            int width = (int)Math.Round(widthDip * scale);
            int height = (int)Math.Round(heightDip * scale);

            if (workAreaWidth > 0)
                width = Math.Min(width, workAreaWidth);
            if (workAreaHeight > 0)
                height = Math.Min(height, workAreaHeight);

            return (Math.Max(1, width), Math.Max(1, height));
        }

        private void InstallMinSizeSubclass()
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (_hwnd == IntPtr.Zero)
                return;

            _wndProcDelegate = WindowProc;
            _wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
            _previousWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _wndProcPtr);
            if (_previousWndProc == IntPtr.Zero)
            {
                _wndProcPtr = IntPtr.Zero;
                _wndProcDelegate = null;
            }
        }

        private void UninstallMinSizeSubclass()
        {
            if (_hwnd == IntPtr.Zero || _previousWndProc == IntPtr.Zero)
                return;

            if (GetWindowLongPtr(_hwnd, GWLP_WNDPROC) == _wndProcPtr)
            {
                SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _previousWndProc);
                _previousWndProc = IntPtr.Zero;
                _wndProcPtr = IntPtr.Zero;
                _wndProcDelegate = null;
            }
        }

        private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            IntPtr prevWndProc = _previousWndProc;
            if (prevWndProc == IntPtr.Zero)
                return DefWindowProcW(hwnd, msg, wParam, lParam);

            if (msg == WM_GETMINMAXINFO && lParam != IntPtr.Zero)
            {
                CallWindowProcW(prevWndProc, hwnd, msg, wParam, lParam);

                MINMAXINFO mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                (int minWidth, int minHeight) = GetMinimumWindowSizePx(hwnd);
                mmi.ptMinTrackSize.X = minWidth;
                mmi.ptMinTrackSize.Y = minHeight;
                Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
                return IntPtr.Zero;
            }

            if (msg == WM_NCDESTROY)
            {
                if (GetWindowLongPtr(hwnd, GWLP_WNDPROC) == _wndProcPtr)
                    SetWindowLongPtr(hwnd, GWLP_WNDPROC, prevWndProc);

                _previousWndProc = IntPtr.Zero;
                _wndProcPtr = IntPtr.Zero;
                _wndProcDelegate = null;
                _hwnd = IntPtr.Zero;
            }

            return CallWindowProcW(prevWndProc, hwnd, msg, wParam, lParam);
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

            return CalculateClampedPixelSize(
                MinWindowWidthDip,
                MinWindowHeightDip,
                scale,
                workAreaWidth,
                workAreaHeight);
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateTitleBarButtonColors();
            UpdateMainPaneLayout(MainPane.ActualWidth);
            UpdateLiveViewLayout(LiveViewPane.ActualWidth);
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
            UninstallMinSizeSubclass();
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
                    UsbDevice.ReloadSettings();
                    BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                    UpdateLiveViewStopWarning(StopDoNothing.IsChecked != true);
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

        private const int GWLP_WNDPROC = -4;
        private const uint WM_GETMINMAXINFO = 0x0024;
        private const uint WM_NCDESTROY = 0x0082;

        private const uint IMAGE_ICON = 1;
        private const uint LR_DEFAULTSIZE = 0x00000040;
        private const uint LR_SHARED = 0x00008000;
        private static readonly IntPtr IDI_APPLICATION = new IntPtr(32512);

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
            IntPtr.Size == 8
                ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
                : SetWindowLong32(hWnd, nIndex, dwNewLong);

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8
                ? GetWindowLongPtr64(hWnd, nIndex)
                : GetWindowLong32(hWnd, nIndex);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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
