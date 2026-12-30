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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed partial class MainWindow : Window
    {
        private sealed record LastApplyContext(
            DeviceOperationResult? UsbResult,
            DeviceOperationResult? BtResult,
            bool AllowNonAdminChanged,
            string? RegistryError);

        private readonly CancellationTokenSource _windowCts = new CancellationTokenSource();
        private bool _isClosed;
        private bool _updatingLanguageCombo;
        private bool _updatingLiveViewOptions;
        private bool _showingGitHubDialog;
        private bool _suppressDirtyTracking;
        private bool _isDirty;
        private bool _isApplying;
        private bool _isUpdatingBattery;
        private TrackpadSettings? _savedSettings;
        private LastApplyContext? _lastApplyContext;
        private ApplyRetryAction _currentRetryAction = ApplyRetryAction.None;
        private bool _isWindowVisible = true;
        private bool _liveViewRunning;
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

            CancellationToken ct = _windowCts.Token;
            try
            {
                // Installing or updating the driver empties the USB driver's settings, so it
                // falls back to its defaults while Bluetooth keeps the user's settings. Copy
                // anything missing across and let the drivers pick it up off the UI thread.
                bool synced = await Task.Run(SettingsService.SyncMissingValues, ct);
                if (synced)
                    await DeviceIpcCoordinator.Default.ReloadAllAsync(ct);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                LoadSettings();

                await UpdateBatteryAsync(showErrorOnFailure: false);
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while startup sync or driver IPC was in flight.
            }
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
            AllowNonAdminAccessHint.Text = T("ctlAllowNonAdminAccessHint", "Requires reconnecting the trackpad to take effect.");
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

            ResetDefaultsButton.Content = T("ctlResetDefaults", "Reset to defaults");
            TouchpadSettingsButton.Content = T("ctlTouchpadSettings", "Windows Touchpad Settings");
            ApplyButton.Content = T("ctlApply", "Apply");
            UpdateDirtyStateLabel();

            if (StatusInfoBar.IsOpen && _lastApplyContext != null)
                RenderApplyFeedback(_lastApplyContext);
        }

        private void LoadSettings()
        {
            TrackpadSettings s = SettingsService.Load();
            ApplySettingsToControls(s);

            _savedSettings = TryBuildSettingsFromControls(out TrackpadSettings normalized)
                ? normalized
                : s.Clone();

            UpdateLiveViewStopWarning(s.StopPressure != -1 || s.StopSize != -1);
            UpdateDirtyState();
        }

        private void ApplySettingsToControls(TrackpadSettings s)
        {
            _suppressDirtyTracking = true;
            try
            {
                if (s.ButtonDisabled != 0)
                {
                    DisableFeedback.IsChecked = true;
                    MacOSClickOptions.IsChecked = false;
                    MaximumFeedback.IsChecked = false;
                    SilentClicking.IsChecked = false;
                }
                else if (s.FeedbackClick == 0xffffff && s.FeedbackRelease == 0xffffff)
                {
                    MaximumFeedback.IsChecked = true;
                    MacOSClickOptions.IsChecked = false;
                    DisableFeedback.IsChecked = false;
                    SilentClicking.IsChecked = false;
                }
                else
                {
                    MacOSClickOptions.IsChecked = true;
                    DisableFeedback.IsChecked = false;
                    MaximumFeedback.IsChecked = false;

                    SilentClicking.IsChecked = (s.FeedbackClick & 0xffff00) == 0 && (s.FeedbackRelease & 0xffff00) == 0;

                    if ((s.FeedbackClick & 0x0000ff) == 0x15 && (s.FeedbackRelease & 0x0000ff) == 0x10)
                        FeedbackSlider.Value = 0;
                    else if ((s.FeedbackClick & 0x0000ff) == 0x1e && (s.FeedbackRelease & 0x0000ff) == 0x18)
                        FeedbackSlider.Value = 2;
                    else
                        FeedbackSlider.Value = 1;
                }

                bool macEnabled = MacOSClickOptions.IsChecked == true;
                SilentClicking.IsEnabled = macEnabled;
                FeedbackSlider.IsEnabled = macEnabled;

                if (s.StopPressure == -1 && s.StopSize == -1)
                {
                    StopDoNothing.IsChecked = true;
                    StopPressure.IsChecked = false;
                    StopSize.IsChecked = false;
                    StopPressureValue.Value = 0;
                    StopSizeValue.Value = 7;
                }
                else if (s.StopPressure != -1)
                {
                    StopPressure.IsChecked = true;
                    StopDoNothing.IsChecked = false;
                    StopSize.IsChecked = false;
                    StopPressureValue.Value = s.StopPressure;
                }
                else
                {
                    StopSize.IsChecked = true;
                    StopDoNothing.IsChecked = false;
                    StopPressure.IsChecked = false;
                    StopSizeValue.Value = s.StopSize;
                }

                StopPressureValue.IsEnabled = StopPressure.IsChecked == true;
                StopSizeValue.IsEnabled = StopSize.IsChecked == true;

                IgnoreButtonFinger.IsChecked = s.IgnoreButtonFinger != 0;
                IgnoreNearFingers.IsChecked = s.IgnoreNearFingers != 0;
                PalmRejection.IsChecked = s.PalmRejection != 0;
                InvertMovement.IsChecked = s.InvertMovement != 0;
                AllowNonAdminAccess.IsChecked = s.AllowNonAdminAccess != 0;
            }
            finally
            {
                _suppressDirtyTracking = false;
            }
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
            _isClosed = true;
            _liveViewRunning = false;
            _windowCts.Cancel();
            VisibilityChanged -= MainWindow_VisibilityChanged;
            Activated -= MainWindow_Activated;
            AppWindow.Changed -= AppWindow_Changed;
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

            if (!_suppressDirtyTracking)
                UpdateDirtyState();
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

            if (!_suppressDirtyTracking)
                UpdateDirtyState();
        }

        private void SettingControl_Changed(object sender, RoutedEventArgs e)
        {
            if (!_suppressDirtyTracking)
                UpdateDirtyState();
        }

        private void FeedbackSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_suppressDirtyTracking)
                UpdateDirtyState();
        }

        private void NumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_suppressDirtyTracking)
                UpdateDirtyState();
        }

        private void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isApplying)
                return;

            ApplySettingsToControls(new TrackpadSettings());
            UpdateDirtyState();
        }

        private void UpdateDirtyState()
        {
            if (_savedSettings == null)
            {
                _isDirty = false;
            }
            else if (TryBuildSettingsFromControls(out TrackpadSettings current))
            {
                _isDirty = !current.ValueEquals(_savedSettings);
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

            if (!TryBuildSettingsFromControls(out TrackpadSettings current))
            {
                if (StopPressure.IsChecked == true)
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.PressureInvalid", "Pressure must be greater than or equal to 0."));
                }
                else
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.SizeInvalid", "Size must be greater than or equal to 0."));
                }
                return;
            }

            bool allowNonAdminChanged = _savedSettings != null
                && current.AllowNonAdminAccess != _savedSettings.AllowNonAdminAccess;

            CancellationToken ct = _windowCts.Token;
            SetApplyingState(true);
            try
            {
                try
                {
                    await Task.Run(() => SettingsService.Save(current), ct);
                }
                catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (_isClosed)
                        return;

                    _lastApplyContext = new LastApplyContext(null, null, allowNonAdminChanged, ex.Message);
                    RenderApplyFeedback(_lastApplyContext);
                    return;
                }

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _savedSettings = current.Clone();
                UpdateLiveViewStopWarning(current.StopPressure != -1 || current.StopSize != -1);
                UpdateDirtyState();

                TransportReloadResults reloadResults = await DeviceIpcCoordinator.Default.ReloadAllAsync(ct);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _lastApplyContext = new LastApplyContext(
                    reloadResults.Usb,
                    reloadResults.Bluetooth,
                    allowNonAdminChanged,
                    null);
                RenderApplyFeedback(_lastApplyContext);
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

            CancellationToken ct = _windowCts.Token;
            SetApplyingState(true);
            try
            {
                TransportReloadResults reloadResults = await DeviceIpcCoordinator.Default.ReloadAllAsync(ct);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                _lastApplyContext = new LastApplyContext(
                    reloadResults.Usb,
                    reloadResults.Bluetooth,
                    allowNonAdminChanged,
                    null);
                RenderApplyFeedback(_lastApplyContext);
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
            ApplyFeedback feedback = context.RegistryError != null
                ? ApplyOutcomeEvaluator.EvaluateRegistrySaveError(context.RegistryError, T)
                : ApplyOutcomeEvaluator.EvaluateReloadOutcome(
                    context.UsbResult!,
                    context.BtResult!,
                    context.AllowNonAdminChanged,
                    T);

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

            CancellationToken ct = _windowCts.Token;
            _isUpdatingBattery = true;
            UpdateBatteryButton.IsEnabled = false;
            BatteryProgressRing.IsActive = true;
            BatteryProgressRing.Visibility = Visibility.Visible;

            try
            {
                DeviceOperationResult? result = await DeviceIpcCoordinator.Default.GetBatteryAsync(ct);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                if (result is { Succeeded: true, Value: uint level })
                {
                    ShowBattery(result.Transport, level);
                    return;
                }

                if (showErrorOnFailure)
                {
                    await ShowErrorAsync(
                        T("Message.Error", "Error"),
                        T("Message.NoDevice", "No Magic Trackpad 2 connected via USB or Bluetooth found."));
                }
            }
            catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
            {
                // Window closed while battery refresh was in flight.
            }
            finally
            {
                if (!_isClosed)
                {
                    BatteryProgressRing.IsActive = false;
                    BatteryProgressRing.Visibility = Visibility.Collapsed;
                    UpdateBatteryButton.IsEnabled = true;
                }
                _isUpdatingBattery = false;
            }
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

        private bool TryBuildSettingsFromControls(out TrackpadSettings s)
        {
            s = new TrackpadSettings();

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
                    return false;
            }
            else
            {
                s.StopPressure = -1;

                if (!TryReadInt(StopSizeValue, out s.StopSize) || s.StopSize < 0)
                    return false;
            }

            s.IgnoreButtonFinger = IgnoreButtonFinger.IsChecked == true ? 1 : 0;
            s.IgnoreNearFingers = IgnoreNearFingers.IsChecked == true ? 1 : 0;
            s.PalmRejection = PalmRejection.IsChecked == true ? 1 : 0;
            s.InvertMovement = InvertMovement.IsChecked == true ? 1 : 0;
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
