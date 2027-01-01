using ManagedShell;
using ManagedShell.AppBar;
using ManagedShell.Common.Helpers;
using ManagedShell.Common.Logging;
using ManagedShell.Interop;
using ManagedShell.WindowsTasks;
using ManagedShell.WindowsTray;
using RetroBar.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Application = System.Windows.Application;

namespace RetroBar
{
    /// <summary>
    /// Interaction logic for Taskbar.xaml
    /// </summary>
    public partial class Taskbar : AppBarWindow
    {
        private DispatcherTimer _maximizedWindowTimer;

        public static readonly DependencyProperty HasMaximizedWindowProperty =
            DependencyProperty.Register("HasMaximizedWindow", typeof(bool), typeof(Taskbar),
                new PropertyMetadata(false));

        public bool HasMaximizedWindow
        {
            get => (bool)GetValue(HasMaximizedWindowProperty);
            private set => SetValue(HasMaximizedWindowProperty, value);
        }
        public bool IsLocked => Settings.Instance.LockTaskbar;
        public bool IsScaled => DpiScale > 1 || Settings.Instance.TaskbarScale > 1;
        public bool HighlightNotifyIconsOnHover => Settings.Instance.HighlightNotifyIconsOnHover;
        public bool HighlightNotifyIconsOnClick => Settings.Instance.HighlightNotifyIconsOnClick;
        public bool IsBackdropActive => TaskbarBackdropWindow.IsBackdropEnabledInSettings();

        private TaskbarBackdropWindow _backdropWindow;
        private bool _isAutoHidden;
        private bool _highlightUpdatePending;
        private readonly List<BackdropHighlightSlice> _highlightSlices = new();
        private readonly Dictionary<Border, FadedBorderState> _fadedBorders = new();
        private readonly HashSet<Border> _visitedFadedBorders = new();
        private readonly List<Border> _bordersToRestore = new();
        private readonly Stack<DependencyObject> _highlightWalkStack = new();

        private struct FadedBorderState
        {
            public SolidColorBrush SourceBrush;
            public LinearGradientBrush AppliedBrush;
            public double FadeDip;
            public double ExtentDip;
            public AppBarEdge Edge;
        }

        private double _unlockedMargin;
        public double DesiredRowHeight { get; private set; }

        public int Rows
        {
            get => Settings.Instance.RowCount;
            set => Settings.Instance.RowCount = value;
        }

        private bool _startMenuOpen;
        private LowLevelMouseHook _mouseDragHook;
        private Point? _mouseDragStart = null;
        private bool _mouseDragResize = false;
        private readonly DictionaryManager _dictionaryManager;
        private readonly ShellManager _shellManager;
        private readonly StartMenuMonitor _startMenuMonitor;
        private readonly Updater _updater;
        private bool _fullScreenSuppressed;
        private int _openMenus;
        
        public WindowManager windowManager;
        public HotkeyManager hotkeyManager;

        public Taskbar(WindowManager windowManager, DictionaryManager dictionaryManager, ShellManager shellManager, StartMenuMonitor startMenuMonitor, Updater updater, HotkeyManager hotkeyManager, AppBarScreen screen, AppBarEdge edge, AppBarMode mode)
            : base(shellManager.AppBarManager, shellManager.ExplorerHelper, shellManager.FullScreenHelper, screen, edge, mode, 0)
        {
            _dictionaryManager = dictionaryManager;
            _shellManager = shellManager;
            _startMenuMonitor = startMenuMonitor;
            _updater = updater;
            this.windowManager = windowManager;
            this.hotkeyManager = hotkeyManager;

            InitializeComponent();

            _maximizedWindowTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };

            _maximizedWindowTimer.Tick += MaximizedWindowTimer_Tick;

            // Only themes/features that depend on maximized state need the polling.
            if (ShouldTrackMaximizedWindow())
            {
                HasMaximizedWindow = IsAnyWindowMaximizedOnThisScreen();
                _maximizedWindowTimer.Start();
            }

            DataContext = _shellManager;
            
            StartButton.StartMenuMonitor = startMenuMonitor;
            
            RecalculateSize(false);

            AllowsTransparency = mode == AppBarMode.AutoHide || IsBackdropActive || (Application.Current.FindResource("AllowsTransparency") as bool? ?? false);

            FlowDirection = Application.Current.FindResource("flow_direction") as FlowDirection? ?? FlowDirection.LeftToRight;

            Settings.Instance.PropertyChanged += Settings_PropertyChanged;

            if (Settings.Instance.ShowQuickLaunch)
            {
                QuickLaunchToolbar.Visibility = Visibility.Visible;
            }

            if (Settings.Instance.ShowDesktopButton)
            {
                ShowDesktopButtonTray.Visibility = Visibility.Visible;
            }

            UpdateStartButton();

            AutoHideElement = TaskbarContentControl;

            PropertyChanged += Taskbar_PropertyChanged;

            _startMenuMonitor.StartMenuVisibilityChanged += StartMenuMonitor_StartMenuVisibilityChanged;
            _shellManager.TasksService.WindowActivated += TasksService_WindowActivated;

            LayoutUpdated += Taskbar_HighlightLayoutUpdated;
            PreviewMouseMove += Taskbar_HighlightPointerEvent;
            MouseLeave += Taskbar_HighlightPointerEvent;
            PreviewMouseDown += Taskbar_HighlightPointerEvent;
            PreviewMouseUp += Taskbar_HighlightPointerEvent;
        }

        private void TasksService_WindowActivated(object sender, ManagedShell.WindowsTasks.WindowEventArgs e)
        {
            ScheduleBackdropHighlightsUpdate();

            // If full-screen is suppressed, and a full-screen window is activated, it's time to un-suppress.

            if (!_fullScreenSuppressed)
            {
                return;
            }

            _fullScreenSuppressed = false;

            if (!HasFullScreenApp())
            {
                return;
            }

            for (int i = 0; i < _fullScreenHelper.FullScreenApps.Count; i++)
            {
                if (_fullScreenHelper.FullScreenApps[i].hWnd == e.Window.Handle)
                {
                    OnFullScreenEnter(_fullScreenHelper.FullScreenApps[i]);
                    return;
                }
            }
        }

        private void StartMenuMonitor_StartMenuVisibilityChanged(object sender, StartMenuMonitor.StartMenuMonitorEventArgs e)
        {
            if (!HasFullScreenApp() || !e.Visible)
            {
                return;
            }

            _fullScreenSuppressed = true;
            OnFullScreenLeave();
        }

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == Settings.EffectiveThemePropertyName)
            {
                bool newTransparency = AppBarMode == AppBarMode.AutoHide || IsBackdropActive || (Application.Current.FindResource("AllowsTransparency") as bool? ?? false);

                if (AllowsTransparency != newTransparency)
                {
                    // Transparency cannot be changed on an open window.
                    if (Screen.Primary)
                    {
                        windowManager.ReopenTaskbars();
                    }
                    return;
                }

                SetBlur(AllowsBlur());
                UpdateMaximizedWindowTimer();
                UpdateBackdropWindow();
                PeekDuringAutoHide();
                RecalculateSize();
            }
            else if (e.PropertyName == nameof(Settings.BackdropMaterial))
            {
                OnPropertyChanged(nameof(IsBackdropActive));

                bool newTransparency = AppBarMode == AppBarMode.AutoHide || IsBackdropActive || (Application.Current.FindResource("AllowsTransparency") as bool? ?? false);

                if (AllowsTransparency != newTransparency)
                {
                    if (Screen.Primary)
                    {
                        windowManager.ReopenTaskbars();
                    }
                    return;
                }

                SetBlur(AllowsBlur());
                UpdateBackdropWindow();
            }
            else if (e.PropertyName == nameof(Settings.BackdropLightThemeTint) ||
                     e.PropertyName == nameof(Settings.BackdropDarkThemeTint) ||
                     e.PropertyName == nameof(Settings.UseAccurateWin11MicaColors))
            {
                _backdropWindow?.RefreshMaterial(!_isAutoHidden);
            }
            else if (e.PropertyName == nameof(Settings.SoftEdgeCrossfade))
            {
                UpdateMaximizedWindowTimer();
                UpdateBackdropWindow();
            }
            else if (e.PropertyName == nameof(Settings.SoftEdgeCrossfadeSize) ||
                     e.PropertyName == nameof(Settings.SoftEdgeCrossfadeMode) ||
                     e.PropertyName == nameof(Settings.SoftEdgeHighlightBehavior) ||
                     e.PropertyName == nameof(Settings.SoftEdgeHighlightFadeSize))
            {
                SyncBackdropWindow();
                ScheduleBackdropHighlightsUpdate();
            }
            else if (e.PropertyName == nameof(Settings.SoftEdgeCrossfadeMaximizedOnly))
            {
                UpdateMaximizedWindowTimer();
                SyncBackdropWindow();
            }
            else if (e.PropertyName == nameof(Settings.ShowQuickLaunch))
            {
                if (Settings.Instance.ShowQuickLaunch)
                {
                    QuickLaunchToolbar.Visibility = Visibility.Visible;
                }
                else
                {
                    QuickLaunchToolbar.Visibility = Visibility.Collapsed;
                }
            }
            else if (e.PropertyName == nameof(Settings.Edge))
            {
                PeekDuringAutoHide();
                AppBarEdge = Settings.Instance.Edge;
                UpdatePosition();
                SyncBackdropWindow();
            }
            else if (e.PropertyName == nameof(Settings.Language))
            {
                FlowDirection newFlowDirection = Application.Current.FindResource("flow_direction") as FlowDirection? ?? FlowDirection.LeftToRight;

                if (FlowDirection != newFlowDirection && Screen.Primary)
                {
                    // It is necessary to reopen the taskbars to refresh menu sizes.
                    windowManager.ReopenTaskbars();
                    return;
                }
            }
            else if (e.PropertyName == nameof(Settings.ShowDesktopButton))
            {
                if (Settings.Instance.ShowDesktopButton)
                {
                    ShowDesktopButtonTray.Visibility = Visibility.Visible;
                }
                else
                {
                    ShowDesktopButtonTray.Visibility = Visibility.Collapsed;
                }
            }
            else if (e.PropertyName == nameof(Settings.TaskbarScale))
            {
                PeekDuringAutoHide();
                RecalculateSize();
                OnPropertyChanged(nameof(IsScaled));
            }
            else if (e.PropertyName == nameof(Settings.AutoHide))
            {
                bool newTransparency = Settings.Instance.AutoHide || IsBackdropActive || (Application.Current.FindResource("AllowsTransparency") as bool? ?? false);

                if (AllowsTransparency == newTransparency)
                {
                    AppBarMode = Settings.Instance.AutoHide ? AppBarMode.AutoHide : AppBarMode.Normal;
                }
                else if (Screen.Primary)
                {
                    // Auto hide requires transparency
                    // Transparency cannot be changed on an open window.
                    windowManager.ReopenTaskbars();
                }
            }
            else if (e.PropertyName == nameof(Settings.LockTaskbar))
            {
                OnPropertyChanged(nameof(IsLocked));
                PeekDuringAutoHide();
                RecalculateSize();
            }
            else if (e.PropertyName == nameof(Settings.HighlightNotifyIconsOnHover))
            {
                OnPropertyChanged(nameof(HighlightNotifyIconsOnHover));
            }
            else if (e.PropertyName == nameof(Settings.HighlightNotifyIconsOnClick))
            {
                OnPropertyChanged(nameof(HighlightNotifyIconsOnClick));
            }
            else if (e.PropertyName == nameof(Settings.RowCount))
            {
                PeekDuringAutoHide();
                RecalculateSize();
                OnPropertyChanged(nameof(Rows));
            }
            else if (e.PropertyName == nameof(Settings.TaskbarWidth))
            {
                PeekDuringAutoHide();
                RecalculateSize();
            }
            else if (e.PropertyName == nameof(Settings.ShowStartButtonMultiMon))
            {
                UpdateStartButton();
            }
            else if (e.PropertyName == nameof(Settings.AutoHideTransparent))
            {
                PeekDuringAutoHide();
            }
            else if (e.PropertyName == nameof(Settings.AllowBlurBehind))
            {
                SetBlur(AllowsBlur());
            }
            else if (e.PropertyName == nameof(Settings.AllowAlternateMaximizedAppearance))
            {
                UpdateMaximizedWindowTimer();
            }
        }

        private void UpdateMaximizedWindowTimer()
        {
            if (ShouldTrackMaximizedWindow())
            {
                HasMaximizedWindow = IsAnyWindowMaximizedOnThisScreen();
                _maximizedWindowTimer?.Start();
            }
            else
            {
                _maximizedWindowTimer?.Stop();
                HasMaximizedWindow = false;
            }
        }

        private bool ShouldTrackMaximizedWindow()
        {
            return AlternatesAppearanceWhenMaximized() ||
                   (Settings.Instance.SoftEdgeCrossfade && Settings.Instance.SoftEdgeCrossfadeMaximizedOnly);
        }

        private bool AlternatesAppearanceWhenMaximized()
        {
            return Settings.Instance.AllowAlternateMaximizedAppearance &&
                   Application.Current.TryFindResource("AlternatesAppearanceWhenMaximized") is bool b && b;
        }

        private void UpdateBackdropWindow()
        {
            if (Handle == IntPtr.Zero)
            {
                return;
            }

            if (TaskbarBackdropWindow.IsCompanionWindowNeeded())
            {
                if (_backdropWindow == null)
                {
                    _backdropWindow = new TaskbarBackdropWindow(Handle, !_isAutoHidden, AppBarEdge, DpiScale, HasMaximizedWindow);
                }
                else
                {
                    _backdropWindow.RefreshMaterial(!_isAutoHidden);
                    SyncBackdropWindow();
                }
            }
            else
            {
                _backdropWindow?.Dispose();
                _backdropWindow = null;
            }
        }

        private void SyncBackdropWindow()
        {
            _backdropWindow?.SyncToOwner(!_isAutoHidden, AppBarEdge, DpiScale, HasMaximizedWindow);
            ScheduleBackdropHighlightsUpdate();
        }

        private void Taskbar_HighlightLayoutUpdated(object sender, EventArgs e)
        {
            ScheduleBackdropHighlightsUpdate();
        }

        private void Taskbar_HighlightPointerEvent(object sender, MouseEventArgs e)
        {
            ScheduleBackdropHighlightsUpdate();
        }

        internal void ScheduleBackdropHighlightsUpdate()
        {
            if (_highlightUpdatePending)
            {
                return;
            }

            SoftEdgeHighlightBehaviorOption behavior = Settings.Instance.SoftEdgeHighlightBehavior;
            bool softEdgeActive = !_isAutoHidden &&
                                  Settings.Instance.SoftEdgeCrossfade &&
                                  TaskbarBackdropWindow.SupportsCompositionSoftEdge;

            if (!softEdgeActive || behavior == SoftEdgeHighlightBehaviorOption.Off)
            {
                RestoreAllFadedBorders();
                _highlightSlices.Clear();
                _backdropWindow?.UpdateEdgeHighlights(_highlightSlices);
                return;
            }

            _highlightUpdatePending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(UpdateBackdropHighlightsNow));
        }

        private void RestoreAllFadedBorders()
        {
            if (_fadedBorders.Count == 0)
            {
                return;
            }

            foreach (var kvp in _fadedBorders)
            {
                Border border = kvp.Key;
                FadedBorderState state = kvp.Value;
                try
                {
                    if (ReferenceEquals(border.Background, state.AppliedBrush))
                    {
                        border.SetCurrentValue(Border.BackgroundProperty, state.SourceBrush);
                    }
                }
                catch
                { }
            }

            _fadedBorders.Clear();
        }

        private void UpdateBackdropHighlightsNow()
        {
            _highlightUpdatePending = false;

            SoftEdgeHighlightBehaviorOption behavior = Settings.Instance.SoftEdgeHighlightBehavior;
            bool active = !_isAutoHidden &&
                          Settings.Instance.SoftEdgeCrossfade &&
                          TaskbarBackdropWindow.SupportsCompositionSoftEdge &&
                          (!Settings.Instance.SoftEdgeCrossfadeMaximizedOnly || HasMaximizedWindow) &&
                          TaskbarContentControl != null &&
                          ActualWidth > 0 &&
                          ActualHeight > 0 &&
                          behavior != SoftEdgeHighlightBehaviorOption.Off;

            if (!active)
            {
                RestoreAllFadedBorders();
                _highlightSlices.Clear();
                _backdropWindow?.UpdateEdgeHighlights(_highlightSlices);
                return;
            }

            bool backdropActive = IsBackdropActive;
            Color themeFace = (Application.Current?.TryFindResource("ButtonFace") as SolidColorBrush)?.Color
                ?? Color.FromRgb(0x20, 0x20, 0x20);
            bool horizontal = AppBarEdge == AppBarEdge.Bottom || AppBarEdge == AppBarEdge.Top;

            if (behavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang)
            {
                RestoreAllFadedBorders();
                _highlightSlices.Clear();

                if (_backdropWindow == null)
                {
                    return;
                }

                double dpi = double.IsFinite(DpiScale) && DpiScale > 0 ? DpiScale : 1.0;
                double taskbarExtent = horizontal ? ActualWidth : ActualHeight;

                _highlightWalkStack.Clear();
                _highlightWalkStack.Push(TaskbarContentControl);

                while (_highlightWalkStack.Count > 0)
                {
                    DependencyObject current = _highlightWalkStack.Pop();
                    if (current is UIElement uie && uie.Visibility != Visibility.Visible)
                    {
                        continue;
                    }

                    if (current is ButtonBase button)
                    {
                        if (button.ActualWidth > 0 && button.ActualHeight > 0 &&
                            TryFindHighlightBorder(button, backdropActive, themeFace, out Border highlightBorder, out SolidColorBrush sourceBrush))
                        {
                            TryAddHighlightSlice(highlightBorder, sourceBrush.Color, dpi, horizontal, taskbarExtent);
                        }
                        continue;
                    }

                    int childCount = VisualTreeHelper.GetChildrenCount(current);
                    for (int i = 0; i < childCount; i++)
                    {
                        _highlightWalkStack.Push(VisualTreeHelper.GetChild(current, i));
                    }
                }

                _backdropWindow.UpdateEdgeHighlights(_highlightSlices);
                return;
            }

            // CrossfadeSelf: clear any overhang highlight slices and fade the button's own inner-edge background in WPF.
            if (_highlightSlices.Count > 0)
            {
                _highlightSlices.Clear();
                _backdropWindow?.UpdateEdgeHighlights(_highlightSlices);
            }
            else
            {
                _backdropWindow?.UpdateEdgeHighlights(_highlightSlices);
            }

            double scale = double.IsFinite(Settings.Instance.TaskbarScale) && Settings.Instance.TaskbarScale > 0
                ? Settings.Instance.TaskbarScale
                : 1.0;
            double rawCrossfadeSize = Settings.Instance.SoftEdgeCrossfadeSize;
            double selfFadeDip = Settings.Instance.SoftEdgeCrossfadeMode == SoftEdgeCrossfadeModeOption.SubPixel
                ? Math.Clamp(rawCrossfadeSize, 0.5, 24.0)
                : Math.Clamp(Math.Round(rawCrossfadeSize, MidpointRounding.AwayFromZero), 1.0, 24.0);
            double localFadeDip = selfFadeDip / scale;

            _visitedFadedBorders.Clear();
            _highlightWalkStack.Clear();
            _highlightWalkStack.Push(TaskbarContentControl);

            while (_highlightWalkStack.Count > 0)
            {
                DependencyObject current = _highlightWalkStack.Pop();
                if (current is UIElement uie && uie.Visibility != Visibility.Visible)
                {
                    continue;
                }

                if (current is ButtonBase button)
                {
                    if (button.ActualWidth > 0 && button.ActualHeight > 0 &&
                        TryFindHighlightBorder(button, backdropActive, themeFace, out Border highlightBorder, out SolidColorBrush sourceBrush))
                    {
                        ApplyOrKeepBorderEdgeFade(highlightBorder, sourceBrush, localFadeDip, horizontal);
                    }
                    continue;
                }

                int childCount = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < childCount; i++)
                {
                    _highlightWalkStack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            _bordersToRestore.Clear();
            foreach (var kvp in _fadedBorders)
            {
                if (!_visitedFadedBorders.Contains(kvp.Key))
                {
                    _bordersToRestore.Add(kvp.Key);
                }
            }

            for (int i = 0; i < _bordersToRestore.Count; i++)
            {
                Border border = _bordersToRestore[i];
                if (_fadedBorders.TryGetValue(border, out FadedBorderState state))
                {
                    try
                    {
                        if (ReferenceEquals(border.Background, state.AppliedBrush))
                        {
                            border.SetCurrentValue(Border.BackgroundProperty, state.SourceBrush);
                        }
                    }
                    catch
                    { }
                    _fadedBorders.Remove(border);
                }
            }
        }

        private bool TryFindHighlightBorder(ButtonBase button, bool backdropActive, Color themeFace, out Border foundBorder, out SolidColorBrush foundSource)
        {
            foundBorder = null;
            foundSource = null;

            // Breadth-limited DFS into button template, stopping at ContentPresenter so nested icon/content borders are skipped.
            var stack = new Stack<DependencyObject>();
            int rootChildren = VisualTreeHelper.GetChildrenCount(button);
            for (int i = 0; i < rootChildren; i++)
            {
                stack.Push(VisualTreeHelper.GetChild(button, i));
            }

            while (stack.Count > 0)
            {
                DependencyObject node = stack.Pop();
                if (node is ContentPresenter)
                {
                    continue;
                }

                if (node is Border border && border.Visibility == Visibility.Visible && border.ActualWidth > 0 && border.ActualHeight > 0)
                {
                    if (_fadedBorders.TryGetValue(border, out FadedBorderState existing) &&
                        ReferenceEquals(border.Background, existing.AppliedBrush))
                    {
                        bool isBaseColor = !backdropActive && existing.SourceBrush.Color == themeFace;
                        if (!isBaseColor)
                        {
                            foundBorder = border;
                            foundSource = existing.SourceBrush;
                        }
                    }
                    else if (border.Background is SolidColorBrush scb && scb.Color.A > 0)
                    {
                        bool isBaseColor = !backdropActive && scb.Color == themeFace;
                        if (!isBaseColor)
                        {
                            foundBorder = border;
                            foundSource = scb;
                        }
                    }
                }

                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    stack.Push(VisualTreeHelper.GetChild(node, i));
                }
            }

            return foundBorder != null;
        }

        private void ApplyOrKeepBorderEdgeFade(Border border, SolidColorBrush sourceBrush, double localFadeDip, bool horizontal)
        {
            try
            {
                Rect bounds = border.TransformToAncestor(this).TransformBounds(new Rect(0, 0, border.ActualWidth, border.ActualHeight));

                const double edgeToleranceDip = 2.5;
                bool touchesInnerEdge = AppBarEdge switch
                {
                    AppBarEdge.Bottom => bounds.Top <= edgeToleranceDip,
                    AppBarEdge.Top => bounds.Bottom >= ActualHeight - edgeToleranceDip,
                    AppBarEdge.Left => bounds.Right >= ActualWidth - edgeToleranceDip,
                    AppBarEdge.Right => bounds.Left <= edgeToleranceDip,
                    _ => false,
                };

                if (!touchesInnerEdge)
                {
                    return;
                }

                double extentDip = horizontal ? border.ActualHeight : border.ActualWidth;
                if (extentDip <= 1.0)
                {
                    return;
                }

                _visitedFadedBorders.Add(border);

                if (_fadedBorders.TryGetValue(border, out FadedBorderState existing) &&
                    ReferenceEquals(border.Background, existing.AppliedBrush) &&
                    existing.SourceBrush.Color == sourceBrush.Color &&
                    Math.Abs(existing.FadeDip - localFadeDip) < 0.05 &&
                    Math.Abs(existing.ExtentDip - extentDip) < 0.25 &&
                    existing.Edge == AppBarEdge)
                {
                    return;
                }

                LinearGradientBrush fadedBrush = CreateEdgeFadeBackgroundBrush(sourceBrush.Color, localFadeDip, extentDip, AppBarEdge);
                _fadedBorders[border] = new FadedBorderState
                {
                    SourceBrush = sourceBrush,
                    AppliedBrush = fadedBrush,
                    FadeDip = localFadeDip,
                    ExtentDip = extentDip,
                    Edge = AppBarEdge,
                };

                border.SetCurrentValue(Border.BackgroundProperty, fadedBrush);
            }
            catch
            { }
        }

        private static LinearGradientBrush CreateEdgeFadeBackgroundBrush(Color sourceColor, double fadeDip, double extentDip, AppBarEdge edge)
        {
            double fadeFraction = Math.Clamp(fadeDip / extentDip, 0.03, 0.85);

            Point startPoint;
            Point endPoint;
            switch (edge)
            {
                case AppBarEdge.Top:
                    startPoint = new Point(0, 1);
                    endPoint = new Point(0, 0);
                    break;
                case AppBarEdge.Left:
                    startPoint = new Point(1, 0);
                    endPoint = new Point(0, 0);
                    break;
                case AppBarEdge.Right:
                    startPoint = new Point(0, 0);
                    endPoint = new Point(1, 0);
                    break;
                default: // Bottom
                    startPoint = new Point(0, 0);
                    endPoint = new Point(0, 1);
                    break;
            }

            var brush = new LinearGradientBrush
            {
                StartPoint = startPoint,
                EndPoint = endPoint,
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
            };

            const int rampSteps = 5;
            for (int i = 0; i <= rampSteps; i++)
            {
                double u = (double)i / rampSteps;
                double shaped = Math.Pow(u, 0.75);
                double smooth = shaped * shaped * (3.0 - 2.0 * shaped);
                byte alpha = (byte)Math.Clamp((int)Math.Round(smooth * sourceColor.A), 0, 255);
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, sourceColor.R, sourceColor.G, sourceColor.B), u * fadeFraction));
            }

            if (fadeFraction < 1.0)
            {
                brush.GradientStops.Add(new GradientStop(sourceColor, 1.0));
            }

            brush.Freeze();
            return brush;
        }

        private void TryAddHighlightSlice(Border border, Color color, double dpi, bool horizontal, double taskbarExtent)
        {
            try
            {
                GeneralTransform toTaskbar = border.TransformToAncestor(this);
                Rect bounds = toTaskbar.TransformBounds(new Rect(0, 0, border.ActualWidth, border.ActualHeight));

                // Clip against any ancestor ScrollContentPresenter (e.g. TaskList overflow scroll viewer)
                DependencyObject ancestor = VisualTreeHelper.GetParent(border);
                while (ancestor != null && ancestor != this)
                {
                    if (ancestor is ScrollContentPresenter scp && scp.ActualWidth > 0 && scp.ActualHeight > 0)
                    {
                        Rect clip = scp.TransformToAncestor(this).TransformBounds(new Rect(0, 0, scp.ActualWidth, scp.ActualHeight));
                        bounds.Intersect(clip);
                        if (bounds.IsEmpty)
                        {
                            return;
                        }
                    }
                    ancestor = VisualTreeHelper.GetParent(ancestor);
                }

                const double edgeToleranceDip = 2.5;
                bool touchesInnerEdge = AppBarEdge switch
                {
                    AppBarEdge.Bottom => bounds.Top <= edgeToleranceDip,
                    AppBarEdge.Top => bounds.Bottom >= ActualHeight - edgeToleranceDip,
                    AppBarEdge.Left => bounds.Right >= ActualWidth - edgeToleranceDip,
                    AppBarEdge.Right => bounds.Left <= edgeToleranceDip,
                    _ => false,
                };

                if (!touchesInnerEdge)
                {
                    return;
                }

                double startDip = Math.Clamp(horizontal ? bounds.Left : bounds.Top, 0.0, taskbarExtent);
                double endDip = Math.Clamp(horizontal ? bounds.Right : bounds.Bottom, 0.0, taskbarExtent);
                float startPx = MathF.Round((float)(startDip * dpi));
                float endPx = MathF.Round((float)(endDip * dpi));
                float lengthPx = endPx - startPx;
                if (lengthPx < 1.0f)
                {
                    return;
                }

                _highlightSlices.Add(new BackdropHighlightSlice(startPx, lengthPx, color));
            }
            catch
            { }
        }

        public bool ShowsTask(ApplicationWindow window)
        {
            if (!window.ShowInTaskbar)
            {
                return false;
            }

            if (!Settings.Instance.ShowMultiMon || Settings.Instance.MultiMonMode == MultiMonOption.AllTaskbars)
            {
                return true;
            }

            if (Settings.Instance.MultiMonMode == MultiMonOption.SameAsWindowAndPrimary && Screen.Primary)
            {
                return true;
            }

            IntPtr hMonitor = window.HMonitor;
            if (Screen.Primary && !windowManager.IsValidHMonitor(hMonitor))
            {
                return true;
            }

            return hMonitor == Screen.HMonitor;
        }

        private bool IsWindowOnThisScreen(ApplicationWindow window)
        {
            IntPtr hMonitor = window.HMonitor;
            if (Screen.Primary && !windowManager.IsValidHMonitor(hMonitor))
            {
                return true;
            }

            return hMonitor == Screen.HMonitor;
        }

        private bool IsAnyWindowMaximizedOnThisScreen()
        {
            foreach (ApplicationWindow window in _shellManager.Tasks.GroupedWindows)
            {
                if (window.ShowStyle == NativeMethods.WindowShowStyle.ShowMaximized &&
                    window.ShowInTaskbar &&
                    IsWindowOnThisScreen(window))
                {
                    return true;
                }
            }

            return false;
        }

        private void MaximizedWindowTimer_Tick(object sender, EventArgs e)
        {
            bool isMaximized = IsAnyWindowMaximizedOnThisScreen();
            if (HasMaximizedWindow != isMaximized)
            {
                HasMaximizedWindow = isMaximized;
                SyncBackdropWindow();
            }
        }

        #region AppBarWindow overrides
        protected override void OnSourceInitialized(object sender, EventArgs e)
        {
            base.OnSourceInitialized(sender, e);

            SetLayoutRounding();
            SetBlur(AllowsBlur());
            UpdateTrayPosition();
            UpdateBackdropWindow();
        }
            
        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            base.WndProc(hwnd, msg, wParam, lParam, ref handled);

            if (msg == (int)NativeMethods.WM.WINDOWPOSCHANGED)
            {
                SyncBackdropWindow();
            }

            if ((msg == (int)NativeMethods.WM.SYSCOLORCHANGE || 
                    msg == (int)NativeMethods.WM.SETTINGCHANGE) && 
                _dictionaryManager.GetEffectiveTheme().StartsWith(DictionaryManager.THEME_DEFAULT))
            {
                handled = true;

                // If the color scheme changes, re-apply the current theme to get updated colors.
                _dictionaryManager.SetThemeFromSettings();
            }
            else if (msg == (int)NativeMethods.WM.SETTINGCHANGE && wParam == (IntPtr)NativeMethods.SPI.SETWORKAREA && Settings.Instance.ShowMultiMon)
            {
                windowManager.NotifyWorkAreaChange();
            }

            if (msg == (int)NativeMethods.WM.SETTINGCHANGE && Settings.Instance.ThemeOverride == ThemeOverrideOption.System)
            {
                _dictionaryManager.RefreshThemeIfChanged();
            }

            if (msg == (int)NativeMethods.WM.SETTINGCHANGE && TaskbarBackdropWindow.IsCompanionWindowNeeded())
            {
                _backdropWindow?.RefreshMaterial(!_isAutoHidden);
            }

            return IntPtr.Zero;
        }

        protected override void CustomClosing()
        {
            RestoreAllFadedBorders();

            _backdropWindow?.Dispose();
            _backdropWindow = null;

            if (_maximizedWindowTimer != null)
            {
                _maximizedWindowTimer.Stop();
                _maximizedWindowTimer.Tick -= MaximizedWindowTimer_Tick;
                _maximizedWindowTimer = null;
            }

            if (AllowClose)
            {
                LayoutUpdated -= Taskbar_HighlightLayoutUpdated;
                PreviewMouseMove -= Taskbar_HighlightPointerEvent;
                MouseLeave -= Taskbar_HighlightPointerEvent;
                PreviewMouseDown -= Taskbar_HighlightPointerEvent;
                PreviewMouseUp -= Taskbar_HighlightPointerEvent;

                QuickLaunchToolbar.Visibility = Visibility.Collapsed;

                Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
                _startMenuMonitor.StartMenuVisibilityChanged -= StartMenuMonitor_StartMenuVisibilityChanged;
                _shellManager.TasksService.WindowActivated -= TasksService_WindowActivated;
            }
        }

        protected override void SetScreenProperties(ScreenSetupReason reason)
        {
            if (reason == ScreenSetupReason.DpiChange)
            {
                // DPI change is per-monitor, update ourselves
                UpdatePosition();
                SetLayoutRounding();
                return;
            }

            if (Settings.Instance.ShowMultiMon)
            {
                // Re-create RetroBar windows based on new screen setup
                windowManager.NotifyDisplayChange(reason);
            }
            else
            {
                // Update window as necessary
                base.SetScreenProperties(reason);
            }
        }

        protected override bool ShouldAllowAutoHide()
        {
            return (!_startMenuOpen || !Screen.Primary) && _openMenus < 1 && base.ShouldAllowAutoHide();
        }

        protected override void OnAutoHideAnimationBegin(bool isHiding)
        {
            base.OnAutoHideAnimationBegin(isHiding);

            // Prevent focus indicators and tooltips while hidden
            ResetControlFocus();

            if (!isHiding && Opacity < 1)
            {
                Opacity = 1;
                OnPropertyChanged(nameof(Opacity));
            }
            if (!isHiding)
            {
                _isAutoHidden = false;
                StartButton?.UpdateFloatingStartVisible(true);
                SyncBackdropWindow();
            }
            else if (AllowAutoHide)
            {
                _isAutoHidden = true;
                _backdropWindow?.Hide();
            }
        }

        protected override void OnAutoHideAnimationComplete(bool isHiding)
        {
            base.OnAutoHideAnimationComplete(isHiding);

            if (isHiding && Settings.Instance.AutoHideTransparent && AllowsTransparency && AllowAutoHide)
            {
                Opacity = 0.004;
                OnPropertyChanged(nameof(Opacity));
            }
            if (isHiding && AllowAutoHide)
            {
                _isAutoHidden = true;
                StartButton?.UpdateFloatingStartVisible(false);
                _backdropWindow?.Hide();
            }
        }
        
        protected override void OnFullScreenEnter(FullScreenApp app)
        {
            base.OnFullScreenEnter(app);
            StartButton?.UpdateFloatingStartTopmost(false);
            _backdropWindow?.SetTopmost(false);
        }

        protected override void OnFullScreenLeave()
        {
            base.OnFullScreenLeave();
            StartButton?.UpdateFloatingStartTopmost(true);
            _backdropWindow?.SetTopmost(true);
        }
        #endregion

        #region Taskbar events
        private void Taskbar_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DpiScale))
            {
                OnPropertyChanged(nameof(IsScaled));
                SyncBackdropWindow();
            }
        }

        private void Taskbar_OnLocationChanged(object sender, EventArgs e)
        {
            UpdateTrayPosition();
            StartButton?.UpdateFloatingStartCoordinates();
            SyncBackdropWindow();
        }

        private void Taskbar_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTrayPosition();
            StartButton?.UpdateFloatingStartCoordinates();
            SyncBackdropWindow();
        }

        private void Taskbar_Deactivated(object sender, EventArgs e)
        {
            if (AppBarMode != AppBarMode.AutoHide)
            {
                // Prevent focus indicators and tooltips while not the active window
                // When auto-hide is enabled, this is performed by auto-hide events instead
                ResetControlFocus();
            }
        }
        #endregion

        #region Context menu
        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (_updater.IsUpdateAvailable)
            {
                UpdateAvailableMenuItem.Visibility = Visibility.Visible;
            }
        }

        private void SetTimeMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            ShellHelper.StartProcess("timedate.cpl");
        }

        private void CustomizeNotificationsMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            PropertiesWindow propWindow = PropertiesWindow.Open(_shellManager.NotificationArea, _dictionaryManager, Screen, DpiScale, Orientation == Orientation.Horizontal ? DesiredHeight : DesiredWidth);
            propWindow.OpenCustomizeNotifications();
        }

        private void TaskManagerMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            ShellHelper.StartTaskManager();
        }

        private void UpdateAvailableMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _updater.DownloadUrl,
                UseShellExecute = true
            };

            Process.Start(psi);
        }

        private void PropertiesMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            PropertiesWindow.Open(_shellManager.NotificationArea, _dictionaryManager, Screen, DpiScale, Orientation == Orientation.Horizontal ? DesiredHeight : DesiredWidth);
        }

        private void ExitMenuItem_OnClick(object sender, RoutedEventArgs e)
        {
            ((App)Application.Current).ExitGracefully();
        }

        private void RestartMenuItem_Click(object sender, RoutedEventArgs e)
        {
            ((App)Application.Current).RestartApp();
        }
        #endregion

        private void RecalculateSize(bool performResize = true)
        {
            _unlockedMargin = Settings.Instance.TaskbarScale * (Application.Current.FindResource("TaskbarUnlockedSize") as double? ?? 0);
            DesiredRowHeight = Settings.Instance.TaskbarScale * (Application.Current.FindResource("TaskbarRowHeight") as double? ?? 0);
            double newWidth = (Settings.Instance.TaskbarScale * (Application.Current.FindResource("TaskbarWidth") as double? ?? 0)) + DesiredRowHeight * (Settings.Instance.TaskbarWidth - 1);
            double newHeight = (Settings.Instance.TaskbarScale * (Application.Current.FindResource("TaskbarHeight") as double? ?? 0)) + DesiredRowHeight * (Rows - 1);

            if (AppBarMode == AppBarMode.AutoHide || !Settings.Instance.LockTaskbar)
            {
                newHeight += _unlockedMargin;
                newWidth += _unlockedMargin;
            }

            bool heightChanged = newHeight != DesiredHeight;
            bool widthChanged = newWidth != DesiredWidth;

            DesiredHeight = newHeight;
            DesiredWidth = newWidth;

            if (!performResize)
            {
                return;
            }

            if ((Orientation == Orientation.Horizontal && heightChanged) || (Orientation == Orientation.Vertical && widthChanged))
            {
                UpdatePosition();
            }
        }

        private void ResetControlFocus()
        {
            FocusDummyButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Left));
        }

        private void SetLayoutRounding()
        {
            // Layout rounding causes incorrect sizing on non-integer scales
            if (DpiScale % 1 != 0)
            {
                UseLayoutRounding = false;
            }
            else
            {
                UseLayoutRounding = true;
            }
        }

        public void SetStartMenuOpen(bool isOpen)
        {
            bool currentAutoHide = AllowAutoHide;
            _startMenuOpen = isOpen;

            if (AllowAutoHide != currentAutoHide)
            {
                OnPropertyChanged(nameof(AllowAutoHide));
            }
        }

        public void SetTrayHost()
        {
            _shellManager.NotificationArea.SetTrayHostSizeData(new TrayHostSizeData
            {
                edge = (NativeMethods.ABEdge)AppBarEdge,
                rc = WindowRect
            });
        }

        public void AddOpenMenu()
        {
            bool currentAutoHide = AllowAutoHide;
            _openMenus++;

            if (AllowAutoHide != currentAutoHide)
            {
                OnPropertyChanged(nameof(AllowAutoHide));
            }
        }

        public void RemoveOpenMenu()
        {
            bool currentAutoHide = AllowAutoHide;
            _openMenus--;

            if (AllowAutoHide != currentAutoHide)
            {
                OnPropertyChanged(nameof(AllowAutoHide));
            }
        }

        private void UpdateTrayPosition()
        {
            if (Screen.Primary)
            {
                SetTrayHost();
            }
        }

        private void UpdateStartButton()
        {
            if (!Screen.Primary && !Settings.Instance.ShowStartButtonMultiMon)
            {
                StartButton.Visibility = Visibility.Collapsed;
                return;
            }

            StartButton.Visibility = Visibility.Visible;
        }

        private bool HasFullScreenApp()
        {
            bool hasFullScreenApp = false;

            foreach (var app in _fullScreenHelper.FullScreenApps)
            {
                if (app.screen.DeviceName == Screen.DeviceName || app.screen.IsVirtualScreen)
                {
                    hasFullScreenApp = true;
                    break;
                }
            }

            return hasFullScreenApp;
        }

        private bool AllowsBlur()
        {
            return !IsBackdropActive &&
                   Settings.Instance.AllowBlurBehind &&
                   (Application.Current.FindResource("AllowsTransparency") as bool? ?? false);
        }

        #region Unlocked taskbar drag hook
        private void Taskbar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsLocked)
            {
                // Start low-level mouse hook to receive current drag position
                // The hook should be stopped upon mouse up
                StartMouseDragHook();
            }
        }

        private AppBarEdge DragCoordsToScreenEdge(int x, int y)
        {
            // The areas of the screen which determine the dragged-to edge are divided in an X.
            // To determine the edge, split the screen into quadrants, and then split the quadrants diagonally, alternating.
            double relativeX = ((double)x - Screen.Bounds.Left) / Screen.Bounds.Width;
            double relativeY = ((double)y - Screen.Bounds.Top) / Screen.Bounds.Height;

            // We will use the relative coordinates to form quadrants
            // Determine the edge based on the quadrant

            if (relativeX < 0.5 && relativeY < 0.5)
            {
                // top-left quadrant
                if (relativeX >= relativeY)
                {
                    return AppBarEdge.Top;
                }
                else
                {
                    return AppBarEdge.Left;
                }
            }
            else if (relativeX >= 0.5 && relativeY < 0.5)
            {
                // top-right quadrant
                // adjust relativeX to the same base as relativeY
                relativeX -= 0.5;

                if (relativeX + relativeY < 0.5)
                {
                    return AppBarEdge.Top;
                }
                else
                {
                    return AppBarEdge.Right;
                }
            }
            else if (relativeX < 0.5 && relativeY >= 0.5)
            {
                // bottom-left quadrant
                // adjust relativeY to the same base as relativeX
                relativeY -= 0.5;

                if (relativeX + relativeY < 0.5)
                {
                    return AppBarEdge.Left;
                }
                else
                {
                    return AppBarEdge.Bottom;
                }
            }
            else
            {
                // bottom-right quadrant
                if (relativeX >= relativeY)
                {
                    return AppBarEdge.Right;
                }
                else
                {
                    return AppBarEdge.Bottom;
                }
            }
        }

        private void MouseDragHook_LowLevelMouseEvent(object sender, LowLevelMouseHook.LowLevelMouseEventArgs e)
        {
            switch (e.Message)
            {
                case NativeMethods.WM.MOUSEMOVE:
                    if (_mouseDragStart == null)
                    {
                        return;
                    }

                    if (_mouseDragResize)
                    {
                        Dispatcher.BeginInvoke(() => {
                            int mouseX = e.HookStruct.pt.X;
                            int mouseY = e.HookStruct.pt.Y;
                            // Calculate where the resize edge should be, in case the actual resize operation is lagging behind the mouse
                            double scaledRowHeight = DesiredRowHeight * DpiScale;
                            if (Orientation == Orientation.Horizontal)
                            {
                                double taskbarEdge = AppBarEdge == AppBarEdge.Top ? Screen.Bounds.Top + (DesiredHeight * DpiScale) : Screen.Bounds.Bottom - (DesiredHeight * DpiScale);
                                if ((AppBarEdge == AppBarEdge.Top && mouseY < taskbarEdge - SystemParameters.MinimumVerticalDragDistance ||
                                     AppBarEdge == AppBarEdge.Bottom && mouseY > taskbarEdge + SystemParameters.MinimumVerticalDragDistance) &&
                                     Settings.Instance.RowCount > 1)
                                {
                                    // If mouse is inside the taskbar and more than the minimum drag distance away, decrement size
                                    Settings.Instance.RowCount -= 1;
                                }
                                else if ((AppBarEdge == AppBarEdge.Top && mouseY >= taskbarEdge + scaledRowHeight ||
                                          AppBarEdge == AppBarEdge.Bottom && mouseY <= taskbarEdge - scaledRowHeight) &&
                                          Settings.Instance.RowCount < Settings.Instance.RowLimit)
                                {
                                    // If mouse is outside the taskbar and at least one row height away, increment size
                                    Settings.Instance.RowCount += 1;
                                }
                            }
                            else
                            {
                                double taskbarEdge = AppBarEdge == AppBarEdge.Left ? Screen.Bounds.Left + (DesiredWidth * DpiScale) : Screen.Bounds.Right - (DesiredWidth * DpiScale);
                                if ((AppBarEdge == AppBarEdge.Left && mouseX > taskbarEdge + scaledRowHeight ||
                                     AppBarEdge == AppBarEdge.Right && mouseX < taskbarEdge - scaledRowHeight) &&
                                    Settings.Instance.TaskbarWidth < Settings.Instance.TaskbarWidthLimit)
                                {
                                    Settings.Instance.TaskbarWidth += 1;
                                }
                                else if ((AppBarEdge == AppBarEdge.Left && mouseX < taskbarEdge - SystemParameters.MinimumHorizontalDragDistance ||
                                          AppBarEdge == AppBarEdge.Right && mouseX > taskbarEdge + SystemParameters.MinimumHorizontalDragDistance) &&
                                    Settings.Instance.TaskbarWidth > 1)
                                {
                                    Settings.Instance.TaskbarWidth -= 1;
                                }
                            }
                        });
                        return;
                    }

                    if (Math.Abs(e.HookStruct.pt.X - (double)(_mouseDragStart?.X)) <= SystemParameters.MinimumHorizontalDragDistance ||
                        Math.Abs(e.HookStruct.pt.Y - (double)(_mouseDragStart?.Y)) <= SystemParameters.MinimumVerticalDragDistance)
                    {
                        return;
                    }

                    AppBarEdge newEdge = DragCoordsToScreenEdge(e.HookStruct.pt.X, e.HookStruct.pt.Y);
                    if (newEdge != AppBarEdge)
                    {
                        Settings.Instance.Edge = newEdge;
                    }
                    break;
                case NativeMethods.WM.LBUTTONUP:
                case NativeMethods.WM.LBUTTONDOWN:
                case NativeMethods.WM.MBUTTONUP:
                case NativeMethods.WM.MBUTTONDOWN:
                case NativeMethods.WM.RBUTTONUP:
                case NativeMethods.WM.RBUTTONDOWN:
                case NativeMethods.WM.XBUTTONUP:
                case NativeMethods.WM.XBUTTONDOWN:
                    StopMouseDragHook();
                    break;
            }
        }

        private void StartMouseDragHook()
        {
            if (_mouseDragHook != null)
            {
                return;
            }

            _mouseDragHook = new LowLevelMouseHook();
            _mouseDragHook.LowLevelMouseEvent += MouseDragHook_LowLevelMouseEvent;
            _mouseDragHook.Initialize();
            _mouseDragStart = new Point(System.Windows.Forms.Cursor.Position.X, System.Windows.Forms.Cursor.Position.Y);
            _mouseDragResize = IsMouseInResizeArea();

            ShellLogger.Debug($"Mouse drag hook started");
        }

        private void StopMouseDragHook()
        {
            _mouseDragHook.LowLevelMouseEvent -= MouseDragHook_LowLevelMouseEvent;
            _mouseDragHook.Dispose();
            _mouseDragHook = null;
            _mouseDragStart = null;
            _mouseDragResize = false;

            ShellLogger.Debug("Mouse drag hook removed");
        }

        private bool IsMouseInResizeArea()
        {
            if (IsLocked) return false;

            int resizeRegionSize = (int)((_unlockedMargin > 0 ? _unlockedMargin : SystemParameters.MinimumVerticalDragDistance * Settings.Instance.TaskbarScale) * DpiScale);
            int mouseX = System.Windows.Forms.Cursor.Position.X;
            int mouseY = System.Windows.Forms.Cursor.Position.Y;

            if (AppBarEdge == AppBarEdge.Bottom && mouseY <= (int)(Top * DpiScale) + resizeRegionSize)
            {
                return true;
            }
            else if (AppBarEdge == AppBarEdge.Top && mouseY >= (int)((Top + Height) * DpiScale) - resizeRegionSize)
            {
                return true;
            }
            else if (AppBarEdge == AppBarEdge.Left && mouseX >= (int)((Left + Width) * DpiScale) - resizeRegionSize)
            {
                return true;
            }
            else if (AppBarEdge == AppBarEdge.Right && mouseX <= (int)(Left * DpiScale) + resizeRegionSize)
            {
                return true;
            }

            return false;
        }

        private void Taskbar_MouseMove(object sender, MouseEventArgs e)
        {
            // Show resize cursor for resizable taskbars
            if (IsMouseInResizeArea() || _mouseDragResize)
            {
                Cursor = Orientation == Orientation.Horizontal ? Cursors.SizeNS : Cursors.SizeWE;
            }
            else
            {
                Cursor = Cursors.Arrow;
            }
        }
        #endregion
    }
}
