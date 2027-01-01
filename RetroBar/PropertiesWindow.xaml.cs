using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ManagedShell.Common.Helpers;
using RetroBar.Utilities;
using System.Windows;
using ManagedShell.Common.Logging;
using Microsoft.Win32;
using ManagedShell.AppBar;
using System.Windows.Forms;
using ManagedShell.WindowsTray;
using System.Runtime.CompilerServices;
using System.IO;

namespace RetroBar
{
    /// <summary>
    /// Interaction logic for PropertiesWindow.xaml
    /// </summary>
    public partial class PropertiesWindow : Window, INotifyPropertyChanged
    {
        private static PropertiesWindow _instance;

        private readonly double _barSize;
        private readonly DictionaryManager _dictionaryManager;
        private readonly double _dpiScale;
        private readonly NotificationArea _notificationArea;
        private readonly AppBarScreen _screen;

        private FileSystemWatcher _themesWatcher;

        public event PropertyChangedEventHandler PropertyChanged;

        // Previews should always assume bottom edge
        public AppBarEdge AppBarEdge
        {
            get => AppBarEdge.Bottom;
        }

        // Previews should always assume horizontal orientation
        public Orientation Orientation
        {
            get => Orientation.Horizontal;
        }

        // Previews should always assume normal mode
        public AppBarMode AppBarMode
        {
            get => AppBarMode.Normal;
        }

        // Previews should reflect the locked setting
        public bool IsLocked
        {
            get => Settings.Instance.LockTaskbar;
        }

        // Previews should never be scaled
        public bool IsScaled
        {
            get => false;
        }

        // Previews should always assume 1 row
        public int Rows
        {
            get => 1;
        }

        private PropertiesWindow(NotificationArea notificationArea, DictionaryManager dictionaryManager, AppBarScreen screen, double dpiScale, double barSize)
        {
            _barSize = barSize;
            _dictionaryManager = dictionaryManager;
            _dpiScale = dpiScale;
            _notificationArea = notificationArea;
            _screen = screen;

            InitializeComponent();

            LoadPreviewHeight();
            LoadAutoStart();
            LoadLanguages();
            LoadOSSupport();
            LoadRows();
            LoadThemes();
            UpdateThemeOverrideUI();
            UpdateBackdropUI();
            LoadWidth();
            LoadAppInfo();
            LoadClockActions();

            Settings.Instance.PropertyChanged += Settings_PropertyChanged;
        }

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Settings.LockTaskbar))
            {
                OnPropertyChanged(nameof(IsLocked));
                LoadPreviewHeight();
            }
            else if (e.PropertyName == Settings.EffectiveThemePropertyName)
            {
                LoadPreviewHeight();
            }
            else if (e.PropertyName == nameof(Settings.ThemeOverride))
            {
                UpdateThemeOverrideUI();
            }
            else if (e.PropertyName == nameof(Settings.BackdropMaterial) ||
                     e.PropertyName == nameof(Settings.SoftEdgeCrossfade) ||
                     e.PropertyName == nameof(Settings.SoftEdgeCrossfadeMode) ||
                     e.PropertyName == nameof(Settings.SoftEdgeHighlightBehavior))
            {
                UpdateBackdropUI();
            }
            else if (e.PropertyName == nameof(Settings.Language))
            {
                LoadAppInfo();
                LoadClockActions();
            }
        }

        public static PropertiesWindow Open(NotificationArea notificationArea, DictionaryManager dictionaryManager, AppBarScreen screen, double dpiScale, double barSize)
        {
            if (_instance == null)
            {
                _instance = new PropertiesWindow(notificationArea, dictionaryManager, screen, dpiScale, barSize);
                _instance.Show();
            }
            else
            {
                _instance.Activate();
            }

            return _instance;
        }

        private void OnPropertyChanged([CallerMemberName] string propertyName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private void LoadPreviewHeight()
        {
            double size = System.Windows.Application.Current.FindResource("TaskbarHeight") as double? ?? 0;

            if (!IsLocked)
            {
                size += System.Windows.Application.Current.FindResource("TaskbarUnlockedSize") as double? ?? 0;
            }

            TaskbarAppearancePreviewControl.Height = size;
            NotificationAreaPreviewControl.Height = size;
        }

        private void LoadAutoStart()
        {
            try
            {
                RegistryKey rKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
                List<string> rKeyValueNames = rKey?.GetValueNames().ToList();

                if (rKeyValueNames != null)
                {
                    if (rKeyValueNames.Contains("RetroBar"))
                    {
                        cbAutoStart.IsChecked = true;
                    }
                    else
                    {
                        cbAutoStart.IsChecked = false;
                    }
                }
            }
            catch (Exception e)
            {
                ShellLogger.Error($"PropertiesWindow: Unable to load autorun setting from registry: {e.Message}");
            }
        }

        private void LoadLanguages()
        {
            foreach (var language in _dictionaryManager.GetLanguages())
            {
                cboLanguageSelect.Items.Add(language);
            }
        }

        private void LoadOSSupport()
        {
            if (!EnvironmentHelper.IsWindows10OrBetter)
            {
                cbAllowBlurBehind.Visibility = Visibility.Collapsed;
                cbShowStartButtonMultiMon.Visibility = Visibility.Collapsed;
            }
        }

        private void LoadRows()
        {
            for (int i = 1; i <= Settings.Instance.RowLimit; i++)
            {
                cboRowCount.Items.Add(i.ToString());
            }
        }

        private void LoadAppInfo()
        {
            gbRetroBar.Header = System.Windows.Forms.Application.ProductName;
            txtVersion.Text = string.Format((string)FindResource("version"), System.Windows.Forms.Application.ProductVersion);
        }

        private void LoadWidth()
        {
            sldTaskbarWidth.Maximum = Settings.Instance.TaskbarWidthLimit;
        }

        private System.Windows.Controls.ComboBox[] GetThemeComboBoxes()
        {
            return new[] { cboThemeSelect, cboLightThemeSelect, cboDarkThemeSelect };
        }

        private void UpdateThemeOverrideUI()
        {
            bool isOverridden = Settings.Instance.ThemeOverride != ThemeOverrideOption.Disable;
            cboThemeSelect.Visibility = isOverridden ? Visibility.Collapsed : Visibility.Visible;
            cboThemeSelectOverridden.Visibility = isOverridden ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateBackdropUI()
        {
            bool enabled = Settings.Instance.BackdropMaterial != TaskbarBackdropMaterialOption.None;
            sldBackdropLightThemeTint.IsEnabled = enabled;
            sldBackdropDarkThemeTint.IsEnabled = enabled;
            cbUseAccurateWin11MicaColors.IsEnabled = enabled;

            bool softEdgeSupported = TaskbarBackdropWindow.SupportsCompositionSoftEdge;
            bool softEdgeEnabled = softEdgeSupported && Settings.Instance.SoftEdgeCrossfade;
            bool subPixelMode = Settings.Instance.SoftEdgeCrossfadeMode == SoftEdgeCrossfadeModeOption.SubPixel;
            bool bleedEnabled = softEdgeEnabled && Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang;

            cbSoftEdgeCrossfade.IsEnabled = softEdgeSupported;
            cboSoftEdgeCrossfadeMode.IsEnabled = softEdgeEnabled;
            sldSoftEdgeCrossfadeSize.IsEnabled = softEdgeEnabled;
            sldSoftEdgeCrossfadeSize.TickFrequency = subPixelMode ? 0.5 : 1.0;
            sldSoftEdgeCrossfadeSize.SmallChange = subPixelMode ? 0.5 : 1.0;
            sldSoftEdgeCrossfadeSize.LargeChange = subPixelMode ? 1.0 : 2.0;
            sldSoftEdgeCrossfadeSize.AutoToolTipPrecision = subPixelMode ? 1 : 0;
            cbSoftEdgeCrossfadeMaximizedOnly.IsEnabled = softEdgeEnabled;
            cboSoftEdgeHighlightBehavior.IsEnabled = softEdgeEnabled;
            sldSoftEdgeHighlightFadeSize.IsEnabled = bleedEnabled;
        }

        private void LoadThemes()
        {
            foreach (var theme in _dictionaryManager.GetThemes())
            {
                foreach (var comboBox in GetThemeComboBoxes())
                {
                    comboBox.Items.Add(theme);
                }
            }
            try
            {
                string path = _dictionaryManager.GetThemeInstallDir();
                Directory.CreateDirectory(path);

                _themesWatcher = new FileSystemWatcher(_dictionaryManager.GetThemeInstallDir());
                _themesWatcher.Created += ThemesWatcher_Created;
                _themesWatcher.Deleted += ThemesWatcher_Deleted;
                _themesWatcher.Renamed += ThemesWatcher_Renamed;
                _themesWatcher.Filter = "*.xaml";
                _themesWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e)
            {
                ShellLogger.Warning($"Unable to watch custom themes directory: {e}");
            }
        }

        private void ThemesWatcher_Created(object sender, FileSystemEventArgs e)
        {
            string newTheme = Path.GetFileNameWithoutExtension(e.FullPath);
            Dispatcher.BeginInvoke(() => 
            {
                foreach (var comboBox in GetThemeComboBoxes())
                {
                    if (!comboBox.Items.Contains(newTheme))
                    {
                        comboBox.Items.Add(newTheme);
                    }
                }
            });
        }

        private void ThemesWatcher_Deleted(object sender, FileSystemEventArgs e)
        {
            string removedTheme = Path.GetFileNameWithoutExtension(e.FullPath);
            Dispatcher.BeginInvoke(() =>
            {
                foreach (var comboBox in GetThemeComboBoxes())
                {
                    if (comboBox.Items.Contains(removedTheme))
                    {
                        if (comboBox.SelectedItem is string selected && selected == removedTheme)
                        {
                            comboBox.SelectedIndex = 0;
                        }
                        comboBox.Items.Remove(removedTheme);
                    }
                }
            });
        }

        private void ThemesWatcher_Renamed(object sender, RenamedEventArgs e)
        {
            string removedTheme = Path.GetFileNameWithoutExtension(e.OldFullPath);
            string newTheme = Path.GetFileNameWithoutExtension(e.FullPath);
            Dispatcher.BeginInvoke(() =>
            {
                foreach (var comboBox in GetThemeComboBoxes())
                {
                    if (comboBox.Items.Contains(removedTheme))
                    {
                        if (comboBox.SelectedItem is string selected && selected == removedTheme)
                        {
                            comboBox.SelectedIndex = 0;
                        }
                        comboBox.Items.Remove(removedTheme);
                    }
                    if (!comboBox.Items.Contains(newTheme))
                    {
                        comboBox.Items.Add(newTheme);
                    }
                }
            });
        }

        private void UpdateWindowPosition()
        {
            switch (Settings.Instance.Edge)
            {
                case AppBarEdge.Left:
                    Left = (_screen.Bounds.Left / _dpiScale) + _barSize + 10;
                    Top = (_screen.WorkingArea.Top / _dpiScale) + 10;
                    break;
                case AppBarEdge.Top:
                    Left = (_screen.WorkingArea.Left / _dpiScale) + 10;
                    Top = (_screen.Bounds.Top / _dpiScale) + _barSize + 10;
                    break;
                case AppBarEdge.Right:
                    Left = (_screen.Bounds.Right / _dpiScale) - _barSize - Width - 10;
                    Top = (_screen.WorkingArea.Top / _dpiScale) + 10;
                    break;
                case AppBarEdge.Bottom:
                    Left = (_screen.WorkingArea.Left / _dpiScale) + 10;
                    Top = (_screen.Bounds.Bottom / _dpiScale) - _barSize - Height - 10;
                    break;
            }
        }

        private void OK_OnClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SetQuickLaunchLocation_OnClick(object sender, RoutedEventArgs e)
        {
            FolderBrowserDialog fbd = new FolderBrowserDialog();
            fbd.Description = (string)FindResource("quick_launch_folder");
#if NETCOREAPP3_0_OR_GREATER
            fbd.UseDescriptionForTitle = true;
#endif
            fbd.ShowNewFolderButton = false;
            fbd.SelectedPath = Settings.Instance.QuickLaunchPath;

            if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                Settings.Instance.QuickLaunchPath = fbd.SelectedPath;
            }
        }

        private void PropertiesWindow_OnClosing(object sender, CancelEventArgs e)
        {
            _instance = null;
            if (_themesWatcher != null)
            {
                _themesWatcher.Created -= ThemesWatcher_Created;
                _themesWatcher.Deleted -= ThemesWatcher_Deleted;
                _themesWatcher.Renamed -= ThemesWatcher_Renamed;
            }
            Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
        }

        private void PropertiesWindow_OnLoaded(object sender, RoutedEventArgs e)
        {
            Left = 10;
            Top = (ScreenHelper.PrimaryMonitorDeviceSize.Height / DpiHelper.DpiScale) - Height - 40;
            UpdateWindowPosition();
        }

        private void PropertiesWindow_OnContentRendered(object sender, EventArgs e)
        {
            UpdateWindowPosition();
        }

        private void CbAutoStart_OnChecked(object sender, RoutedEventArgs e)
        {
            try
            {
                RegistryKey rKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                var chkBox = (System.Windows.Controls.CheckBox)sender;

                if (chkBox.IsChecked.Equals(false))
                {
                    rKey?.DeleteValue("RetroBar");
                }
                else
                {
                    // Registry Run values are command lines; quote the executable path to handle spaces in usernames/paths.
                    rKey?.SetValue("RetroBar", $"\"{ExePath.GetExecutablePath()}\"");
                }
            }
            catch (Exception exception)
            {
                ShellLogger.Error($"PropertiesWindow: Unable to update registry autorun setting: {exception.Message}");
            }
        }

        private void LoadClockActions()
        {
            if (EnvironmentHelper.IsWindows10OrBetter)
            {
                return;
            }

            // Remove options unsupported prior to Windows 10.
            var availableClockActions = (FindResource("clock_click_action_values") as Array)?.Cast<object>().ToList();
            if (availableClockActions == null)
            {
                return;
            }

            availableClockActions.RemoveAt((int)ClockClickOption.OpenNotificationCenter);
            availableClockActions.RemoveAt((int)ClockClickOption.OpenModernCalendar);
            cboClockAction.ItemsSource = availableClockActions;
        }

        private void CboThemeOverride_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboThemeOverride.SelectedItem == null)
            {
                cboThemeOverride.SelectedValue = cboThemeOverride.Items[(int)Settings.Instance.ThemeOverride];
            }
        }

        private void CboSearchButtonPosition_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboSearchButtonPosition.SelectedItem == null)
            {
                cboSearchButtonPosition.SelectedValue = cboSearchButtonPosition.Items[(int)Settings.Instance.SearchButtonPosition];
            }
        }

        private void CboBackdropMaterial_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboBackdropMaterial.SelectedItem == null)
            {
                cboBackdropMaterial.SelectedValue = cboBackdropMaterial.Items[(int)Settings.Instance.BackdropMaterial];
            }
        }

        private void CboSoftEdgeCrossfadeMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboSoftEdgeCrossfadeMode.SelectedItem == null)
            {
                cboSoftEdgeCrossfadeMode.SelectedValue = cboSoftEdgeCrossfadeMode.Items[(int)Settings.Instance.SoftEdgeCrossfadeMode];
            }
        }

        private void CboSoftEdgeHighlightBehavior_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboSoftEdgeHighlightBehavior.SelectedItem == null)
            {
                cboSoftEdgeHighlightBehavior.SelectedValue = cboSoftEdgeHighlightBehavior.Items[(int)Settings.Instance.SoftEdgeHighlightBehavior];
            }
        }

        private void CboCornerIconStyle_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboCornerIconStyle.SelectedItem == null)
            {
                cboCornerIconStyle.SelectedValue = cboCornerIconStyle.Items[(int)Settings.Instance.CornerIconStyle];
            }
        }

        private void CboEdgeSelect_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboEdgeSelect.SelectedItem == null)
            {
                cboEdgeSelect.SelectedValue = cboEdgeSelect.Items[(int)Settings.Instance.Edge];
            }
        }

        private void CboMultiMonMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboMultiMonMode.SelectedItem == null)
            {
                cboMultiMonMode.SelectedValue = cboMultiMonMode.Items[(int)Settings.Instance.MultiMonMode];
            }
        }

        private void CboInvertIconsMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboInvertIconsMode.SelectedItem == null)
            {
                cboInvertIconsMode.SelectedValue = cboInvertIconsMode.Items[(int)Settings.Instance.InvertIconsMode];
            }
        }

        private void CboMiddleMouseAction_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboMiddleMouseAction.SelectedItem == null)
            {
                cboMiddleMouseAction.SelectedValue = cboMiddleMouseAction.Items[(int)Settings.Instance.TaskMiddleClickAction];
            }
        }

        private void CboClockAction_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboClockAction.SelectedItem == null)
            {
                cboClockAction.SelectedValue = cboClockAction.Items[(int)Settings.Instance.ClockClickAction];
            }
        }

        private void CboTaskWheelAction_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboTaskWheelAction.SelectedItem == null)
            {
                cboTaskWheelAction.SelectedValue = cboTaskWheelAction.Items[(int)Settings.Instance.TaskWheelAction];
            }
        }

        private void CboRowCount_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (cboRowCount.SelectedItem == null)
            {
                cboRowCount.SelectedValue = cboRowCount.Items[Settings.Instance.RowCount - 1];
            }
        }

        private void CboWinNumHotkeysAction_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (this != _instance)
            {
                // Don't pop a message box if we're closed but haven't been GC'd yet
                return;
            }
            if (cboWinNumHotkeysAction.SelectedItem == null)
            {
                cboWinNumHotkeysAction.SelectedValue = cboWinNumHotkeysAction.Items[(int)Settings.Instance.WinNumHotkeysAction];
            }
            else if (e.RemovedItems.Count > 0 && e.RemovedItems[0] == cboWinNumHotkeysAction.Items[0])
            {
                System.Windows.MessageBox.Show((string)System.Windows.Application.Current.FindResource("hotkey_warning_text"), (string)System.Windows.Application.Current.FindResource("hotkey_warning_title"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void CustomizeNotifications_OnClick(object sender, RoutedEventArgs e)
        {
            OpenCustomizeNotifications();
        }

        public void OpenCustomizeNotifications()
        {
            NotificationPropertiesWindow.Open(_notificationArea, new Point(Left, Top));
        }

        private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            ShellHelper.ExecuteProcess(e.Uri.AbsoluteUri);
            e.Handled = true;
        }

        private void OpenCustomThemesFolder_OnClick(object sender, RoutedEventArgs e)
        {
            string path = _dictionaryManager.GetThemeInstallDir();
            Directory.CreateDirectory(path);
            ShellHelper.StartProcess(path);
        }

        private void ClockFormatHelpButton_Click(object sender, RoutedEventArgs e)
        {
            ShellHelper.ExecuteProcess("https://learn.microsoft.com/dotnet/standard/base-types/custom-date-and-time-format-strings#table");
        }

        private void SwitchToStable_OnClick(object sender, RoutedEventArgs e)
        {
            SwitchToExecutable(Settings.Instance.StableRetroBarPath);
        }

        private void SwitchToNightly_OnClick(object sender, RoutedEventArgs e)
        {
            SwitchToExecutable(Settings.Instance.NightlyRetroBarPath);
        }

        private void SwitchToExecutable(string rawPath)
        {
            string expandedPath = Environment.ExpandEnvironmentVariables(rawPath ?? string.Empty).Trim().Trim('"');

            if (string.IsNullOrWhiteSpace(expandedPath) || !File.Exists(expandedPath))
            {
                System.Windows.MessageBox.Show(
                    string.Format((string)FindResource("switch_exe_not_found_text"), expandedPath),
                    (string)FindResource("stable_nightly_heading"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            UpdateStartupShortcut(expandedPath);
            ((App)System.Windows.Application.Current).RestartApp(expandedPath);
        }

        private static bool HasRegistryAutoStart()
        {
            try
            {
                using RegistryKey rKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
                return rKey?.GetValue("RetroBar") != null;
            }
            catch
            {
                return false;
            }
        }

        private static void UpdateStartupShortcut(string targetExe)
        {
            string targetDir = Path.GetDirectoryName(targetExe) ?? string.Empty;
            bool updatedAny = false;

            try
            {
                string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (!string.IsNullOrEmpty(startupDir) && Directory.Exists(startupDir))
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (shellType != null)
                    {
                        dynamic shell = Activator.CreateInstance(shellType);
                        foreach (string lnkFile in Directory.GetFiles(startupDir, "*.lnk"))
                        {
                            string fileName = Path.GetFileNameWithoutExtension(lnkFile);
                            dynamic shortcut = shell.CreateShortcut(lnkFile);
                            string existingTarget = shortcut.TargetPath as string ?? string.Empty;

                            bool isRetroBarLink =
                                fileName.Contains("RetroBar", StringComparison.OrdinalIgnoreCase) ||
                                fileName.Contains("PowerBar", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(Path.GetFileName(existingTarget), "RetroBar.exe", StringComparison.OrdinalIgnoreCase);

                            if (isRetroBarLink)
                            {
                                shortcut.TargetPath = targetExe;
                                shortcut.WorkingDirectory = targetDir;
                                shortcut.Save();
                                updatedAny = true;
                            }
                        }

                        if (!updatedAny && !HasRegistryAutoStart())
                        {
                            string defaultLnk = Path.Combine(startupDir, "RetroBar.lnk");
                            dynamic shortcut = shell.CreateShortcut(defaultLnk);
                            shortcut.TargetPath = targetExe;
                            shortcut.WorkingDirectory = targetDir;
                            shortcut.Save();
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ShellLogger.Error($"PropertiesWindow: Unable to update Startup shortcut: {e.Message}");
            }

            try
            {
                using RegistryKey rKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (rKey?.GetValue("RetroBar") != null)
                {
                    rKey.SetValue("RetroBar", $"\"{targetExe}\"");
                }
            }
            catch (Exception e)
            {
                ShellLogger.Error($"PropertiesWindow: Unable to update registry autorun setting: {e.Message}");
            }
        }
    }
}