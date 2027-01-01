#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ManagedShell.Common.Helpers;
using ManagedShell.Interop;
using RetroBar.Utilities;

namespace RetroBar.Controls
{
    /// <summary>
    /// Interaction logic for StartButton.xaml
    /// </summary>
    public partial class StartButton : UserControl
    {
        private const string ButtonIdStart = "Start";
        private const string ButtonIdSearch = "Search";
        private const string ButtonIdTaskView = "TaskView";
        private const string ButtonIdWidgets = "Widgets";

        private const double DragStartDeadzoneDip = 5.0;
        private const double SwapInnerZoneRatio = 0.36;
        private const int SwapCooldownMs = 130;

        private sealed class CornerSlotInfo
        {
            public string Id { get; }
            public Grid Container { get; }
            public ButtonBase Button { get; }
            public Border EditOverlay { get; }
            public ScaleTransform Scale { get; }
            public TranslateTransform Translate { get; }
            public int PhaseIndex { get; }

            public CornerSlotInfo(string id, Grid container, ButtonBase button, Border editOverlay, ScaleTransform scale, TranslateTransform translate, int phaseIndex)
            {
                Id = id;
                Container = container;
                Button = button;
                EditOverlay = editOverlay;
                Scale = scale;
                Translate = translate;
                PhaseIndex = phaseIndex;
            }
        }

        private readonly Dictionary<string, CornerSlotInfo> _slotsById;
        private readonly List<CornerSlotInfo> _activeSlots = new();
        private readonly List<(int Row, int Col)> _slotCoordinates = new();

        private FloatingStartButton? floatingStartButton;
        private bool allowOpenStart;
        private bool visibilityChanged;
        private DelayedActivationHandler? dragHandler;
        private readonly DispatcherTimer pendingOpenTimer;

        // Inline edit-mode drag state
        private CornerSlotInfo? _dragSlot;
        private bool _isDragging;
        private Point _dragPointerStart;
        private Point _dragOriginOffset;
        private long _lastSwapTickMs;

        public static DependencyProperty HostProperty = DependencyProperty.Register(nameof(Host), typeof(Taskbar), typeof(StartButton));
        public static DependencyProperty StartMenuMonitorProperty = DependencyProperty.Register(nameof(StartMenuMonitor), typeof(StartMenuMonitor), typeof(StartButton));

        public Taskbar Host
        {
            get { return (Taskbar)GetValue(HostProperty); }
            set { SetValue(HostProperty, value); }
        }

        public StartMenuMonitor StartMenuMonitor
        {
            get { return (StartMenuMonitor)GetValue(StartMenuMonitorProperty); }
            set { SetValue(StartMenuMonitorProperty, value); }
        }

        public StartButton()
        {
            InitializeComponent();

            _slotsById = new Dictionary<string, CornerSlotInfo>(StringComparer.Ordinal)
            {
                [ButtonIdStart] = new CornerSlotInfo(ButtonIdStart, StartSlot, Start, StartEditOverlay, StartScale, StartTranslate, 0),
                [ButtonIdSearch] = new CornerSlotInfo(ButtonIdSearch, SearchSlot, Search, SearchEditOverlay, SearchScale, SearchTranslate, 1),
                [ButtonIdTaskView] = new CornerSlotInfo(ButtonIdTaskView, TaskViewSlot, TaskView, TaskViewEditOverlay, TaskViewScale, TaskViewTranslate, 2),
                [ButtonIdWidgets] = new CornerSlotInfo(ButtonIdWidgets, WidgetsSlot, Widgets, WidgetsEditOverlay, WidgetsScale, WidgetsTranslate, 3),
            };

            UpdateCornerButtonLayout();

            pendingOpenTimer = new DispatcherTimer(DispatcherPriority.Background);
            pendingOpenTimer.Interval = new TimeSpan(0, 0, 0, 1);
            pendingOpenTimer.Tick += (sender, args) =>
            {
                // if the start menu didn't open, flip the button back to unchecked
                SetStartMenuState(false);
            };
        }

        private void Settings_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == Settings.EffectiveThemePropertyName)
            {
                bool useFloatingStartButton = Application.Current.FindResource("UseFloatingStartButton") as bool? ?? false;

                if (!useFloatingStartButton && floatingStartButton != null)
                {
                    closeFloatingStart();
                }
            }
            else if (e.PropertyName == nameof(Settings.SearchButtonPosition))
            {
                CancelActiveDrag(snapImmediately: true);
                UpdateCornerButtonLayout(resetCustomOrder: true);
            }
            else if (e.PropertyName == nameof(Settings.CornerButtonOrder))
            {
                if (!_isDragging)
                {
                    UpdateCornerButtonLayout();
                }
            }
            else if (e.PropertyName == nameof(Settings.EditMode))
            {
                UpdateEditModeVisuals();
            }
        }

        private static string[] GetDefaultOrderForPosition(SearchButtonPositionOption position)
        {
            return position switch
            {
                SearchButtonPositionOption.AboveStart => [ButtonIdSearch, ButtonIdStart, ButtonIdTaskView, ButtonIdWidgets],
                SearchButtonPositionOption.UnderStart => [ButtonIdStart, ButtonIdSearch, ButtonIdTaskView, ButtonIdWidgets],
                SearchButtonPositionOption.LeftOfStart => [ButtonIdSearch, ButtonIdStart, ButtonIdTaskView, ButtonIdWidgets],
                SearchButtonPositionOption.RightOfStart => [ButtonIdStart, ButtonIdSearch, ButtonIdTaskView, ButtonIdWidgets],
                _ => [ButtonIdStart, ButtonIdTaskView, ButtonIdWidgets],
            };
        }

        private void UpdateCornerButtonLayout(bool resetCustomOrder = false)
        {
            SearchButtonPositionOption pos = Settings.Instance.SearchButtonPosition;
            bool isStacked = pos == SearchButtonPositionOption.AboveStart || pos == SearchButtonPositionOption.UnderStart;
            bool showSearch = pos != SearchButtonPositionOption.Disabled;

            string[] defaultOrder = GetDefaultOrderForPosition(pos);
            List<string> resolvedIds;

            if (resetCustomOrder)
            {
                resolvedIds = new List<string>(defaultOrder);
                List<string>? existingOrder = Settings.Instance.CornerButtonOrder;
                if (existingOrder == null || !existingOrder.SequenceEqual(resolvedIds))
                {
                    Settings.Instance.CornerButtonOrder = new List<string>(resolvedIds);
                }
            }
            else
            {
                resolvedIds = ResolveButtonOrder(defaultOrder, showSearch);
            }

            _activeSlots.Clear();
            _slotCoordinates.Clear();

            if (isStacked)
            {
                TopRow.Height = new GridLength(1, GridUnitType.Star);
                BottomRow.Height = new GridLength(1, GridUnitType.Star);
                Col0.Width = new GridLength(1, GridUnitType.Star);
                Col1.Width = new GridLength(1, GridUnitType.Star);
                Col2.Width = GridLength.Auto;
                Col3.Width = GridLength.Auto;

                // Column-major 2x2: (0,0)=TopLeft, (1,0)=BottomLeft, (0,1)=TopRight, (1,1)=BottomRight
                _slotCoordinates.Add((0, 0));
                _slotCoordinates.Add((1, 0));
                _slotCoordinates.Add((0, 1));
                _slotCoordinates.Add((1, 1));
            }
            else
            {
                TopRow.Height = new GridLength(1, GridUnitType.Star);
                BottomRow.Height = GridLength.Auto;
                Col0.Width = new GridLength(1, GridUnitType.Star);
                Col1.Width = resolvedIds.Count > 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                Col2.Width = resolvedIds.Count > 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                Col3.Width = resolvedIds.Count > 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;

                for (int c = 0; c < resolvedIds.Count; c++)
                {
                    _slotCoordinates.Add((0, c));
                }
            }

            SearchSlot.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
            Search.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
            StartSlot.Visibility = Visibility.Visible;
            TaskViewSlot.Visibility = Visibility.Visible;
            WidgetsSlot.Visibility = Visibility.Visible;

            for (int i = 0; i < resolvedIds.Count && i < _slotCoordinates.Count; i++)
            {
                if (_slotsById.TryGetValue(resolvedIds[i], out CornerSlotInfo? slot))
                {
                    _activeSlots.Add(slot);
                    var (row, col) = _slotCoordinates[i];
                    Grid.SetRow(slot.Container, row);
                    Grid.SetColumn(slot.Container, col);
                    slot.Button.Tag = isStacked ? "Stacked" : null;
                }
            }

            UpdateEditModeVisuals();
            Host?.ScheduleBackdropHighlightsUpdate();
        }

        private List<string> ResolveButtonOrder(string[] defaultOrder, bool showSearch)
        {
            var saved = Settings.Instance.CornerButtonOrder;
            var result = new List<string>(defaultOrder.Length);

            if (saved != null && saved.Count > 0)
            {
                foreach (string id in saved)
                {
                    if (!showSearch && id == ButtonIdSearch)
                    {
                        continue;
                    }

                    if (_slotsById.ContainsKey(id) && !result.Contains(id))
                    {
                        result.Add(id);
                    }
                }
            }

            foreach (string id in defaultOrder)
            {
                if (!showSearch && id == ButtonIdSearch)
                {
                    continue;
                }

                if (!result.Contains(id))
                {
                    result.Add(id);
                }
            }

            return result;
        }

        #region Inline Edit Mode & Smooth Drag-to-Rearrange

        private void UpdateEditModeVisuals()
        {
            bool editMode = Settings.Instance.EditMode;

            if (!editMode)
            {
                CancelActiveDrag(snapImmediately: true);
                StartButtonGrid.Cursor = null;

                foreach (var slot in _slotsById.Values)
                {
                    StopPulseAnimation(slot);
                    slot.EditOverlay.Visibility = Visibility.Collapsed;
                    slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                    slot.Translate.X = 0;
                    slot.Translate.Y = 0;
                    Panel.SetZIndex(slot.Container, 0);
                }

                return;
            }

            StartButtonGrid.Cursor = Cursors.SizeAll;

            foreach (var slot in _activeSlots)
            {
                slot.EditOverlay.Visibility = Visibility.Visible;
                if (slot != _dragSlot || !_isDragging)
                {
                    StartPulseAnimation(slot);
                }
            }
        }

        private static void StartPulseAnimation(CornerSlotInfo slot)
        {
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            TimeSpan duration = TimeSpan.FromMilliseconds(920);

            slot.EditOverlay.Opacity = 0.22;
            var overlayPulse = new DoubleAnimation(0.22, 0.76, duration)
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = ease,
            };
            slot.EditOverlay.BeginAnimation(OpacityProperty, overlayPulse);

            var scalePulse = new DoubleAnimation(1.0, 0.94, duration)
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = ease,
            };
            slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scalePulse);
            slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scalePulse);
        }

        private static void StopPulseAnimation(CornerSlotInfo slot)
        {
            slot.EditOverlay.BeginAnimation(OpacityProperty, null);
            slot.EditOverlay.Opacity = 0.22;

            slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            slot.Scale.ScaleX = 1.0;
            slot.Scale.ScaleY = 1.0;
        }

        private CornerSlotInfo? HitTestSlot(DependencyObject? source)
        {
            DependencyObject? current = source;
            while (current != null && current != StartButtonGrid)
            {
                foreach (var slot in _activeSlots)
                {
                    if (ReferenceEquals(current, slot.Container))
                    {
                        return slot;
                    }
                }
                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private void StartButtonGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!Settings.Instance.EditMode)
            {
                return;
            }

            CornerSlotInfo? slot = HitTestSlot(e.OriginalSource as DependencyObject);
            if (slot == null)
            {
                return;
            }

            _dragSlot = slot;
            _isDragging = false;
            _dragPointerStart = e.GetPosition(StartButtonGrid);
            _dragOriginOffset = new Point(slot.Translate.X, slot.Translate.Y);
            _lastSwapTickMs = 0;

            StartButtonGrid.CaptureMouse();
            e.Handled = true;
        }

        private void StartButtonGrid_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!Settings.Instance.EditMode || _dragSlot == null)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishActiveDrag();
                return;
            }

            Point pointer = e.GetPosition(StartButtonGrid);
            double dx = pointer.X - _dragPointerStart.X;
            double dy = pointer.Y - _dragPointerStart.Y;

            if (!_isDragging)
            {
                if (Math.Abs(dx) < DragStartDeadzoneDip && Math.Abs(dy) < DragStartDeadzoneDip)
                {
                    return;
                }

                BeginSlotDrag(_dragSlot);
            }

            double tx = _dragOriginOffset.X + dx;
            double ty = _dragOriginOffset.Y + dy;

            // Clamp translation softly near the corner grid so the dragged button doesn't drift off-bar
            double maxX = Math.Max(StartButtonGrid.ActualWidth, 32.0) * 0.85;
            double maxY = Math.Max(StartButtonGrid.ActualHeight, 32.0) * 0.85;
            tx = Math.Clamp(tx, -maxX, maxX);
            ty = Math.Clamp(ty, -maxY, maxY);

            _dragSlot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            _dragSlot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
            _dragSlot.Translate.X = tx;
            _dragSlot.Translate.Y = ty;

            TrySwapDraggedSlot(tx, ty);
            e.Handled = true;
        }

        private void StartButtonGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_dragSlot == null)
            {
                return;
            }

            FinishActiveDrag();
            e.Handled = true;
        }

        private void StartButtonGrid_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_dragSlot != null)
            {
                FinishActiveDrag();
            }
        }

        private void BeginSlotDrag(CornerSlotInfo slot)
        {
            _isDragging = true;

            // Pause pulse and smoothly lift the dragged button above siblings
            slot.EditOverlay.BeginAnimation(OpacityProperty, null);
            slot.EditOverlay.Opacity = 0.95;

            Panel.SetZIndex(slot.Container, 100);
            slot.Container.Opacity = 0.94;

            var liftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var liftAnim = new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(120)) { EasingFunction = liftEase };
            slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, liftAnim);
            slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, liftAnim);
        }

        private Rect GetCellRect(int slotIndex)
        {
            var (row, col) = _slotCoordinates[slotIndex];
            int rowCount = BottomRow.Height.IsAuto ? 1 : 2;
            int colCount = 0;
            for (int i = 0; i < _slotCoordinates.Count; i++)
            {
                if (_slotCoordinates[i].Col + 1 > colCount)
                {
                    colCount = _slotCoordinates[i].Col + 1;
                }
            }

            double cellW = colCount > 0 ? StartButtonGrid.ActualWidth / colCount : StartButtonGrid.ActualWidth;
            double cellH = rowCount > 0 ? StartButtonGrid.ActualHeight / rowCount : StartButtonGrid.ActualHeight;
            return new Rect(col * cellW, row * cellH, cellW, cellH);
        }

        private void TrySwapDraggedSlot(double currentTx, double currentTy)
        {
            if (_dragSlot == null)
            {
                return;
            }

            long nowMs = Environment.TickCount64;
            if (nowMs - _lastSwapTickMs < SwapCooldownMs)
            {
                return;
            }

            int dragIndex = _activeSlots.IndexOf(_dragSlot);
            if (dragIndex < 0 || dragIndex >= _slotCoordinates.Count)
            {
                return;
            }

            Rect dragCell = GetCellRect(dragIndex);
            double dragCenterX = dragCell.X + dragCell.Width * 0.5 + currentTx;
            double dragCenterY = dragCell.Y + dragCell.Height * 0.5 + currentTy;

            int targetIndex = -1;
            double bestDistSq = double.MaxValue;

            for (int i = 0; i < _activeSlots.Count && i < _slotCoordinates.Count; i++)
            {
                if (i == dragIndex)
                {
                    continue;
                }

                Rect cell = GetCellRect(i);
                double cx = cell.X + cell.Width * 0.5;
                double cy = cell.Y + cell.Height * 0.5;

                // Deadzone hysteresis: cursor center must enter the inner 36% radius of the neighbor cell
                if (Math.Abs(dragCenterX - cx) <= cell.Width * SwapInnerZoneRatio &&
                    Math.Abs(dragCenterY - cy) <= cell.Height * SwapInnerZoneRatio)
                {
                    double distSq = (dragCenterX - cx) * (dragCenterX - cx) + (dragCenterY - cy) * (dragCenterY - cy);
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        targetIndex = i;
                    }
                }
            }

            if (targetIndex < 0)
            {
                return;
            }

            CornerSlotInfo displacedSlot = _activeSlots[targetIndex];
            Rect targetCell = GetCellRect(targetIndex);

            // Preserve any in-flight offset on the displaced slot for seamless interrupted swaps
            double displacedStartX = displacedSlot.Translate.X + (targetCell.X - dragCell.X);
            double displacedStartY = displacedSlot.Translate.Y + (targetCell.Y - dragCell.Y);

            // Swap order & Grid cells
            _activeSlots[dragIndex] = displacedSlot;
            _activeSlots[targetIndex] = _dragSlot;

            var (newDragRow, newDragCol) = _slotCoordinates[targetIndex];
            var (newDisplacedRow, newDisplacedCol) = _slotCoordinates[dragIndex];

            Grid.SetRow(_dragSlot.Container, newDragRow);
            Grid.SetColumn(_dragSlot.Container, newDragCol);
            Grid.SetRow(displacedSlot.Container, newDisplacedRow);
            Grid.SetColumn(displacedSlot.Container, newDisplacedCol);

            // Compensate dragged slot's origin so it stays glued under the cursor with zero visual jump
            double shiftX = targetCell.X - dragCell.X;
            double shiftY = targetCell.Y - dragCell.Y;
            _dragOriginOffset = new Point(_dragOriginOffset.X - shiftX, _dragOriginOffset.Y - shiftY);
            _dragSlot.Translate.X = currentTx - shiftX;
            _dragSlot.Translate.Y = currentTy - shiftY;

            // FLIP animate the displaced button smoothly into the vacated slot
            var swapEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            TimeSpan swapDuration = TimeSpan.FromMilliseconds(210);

            displacedSlot.Translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(displacedStartX, 0.0, swapDuration) { EasingFunction = swapEase });
            displacedSlot.Translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(displacedStartY, 0.0, swapDuration) { EasingFunction = swapEase });

            _lastSwapTickMs = nowMs;
            PersistActiveOrder();
            Host?.ScheduleBackdropHighlightsUpdate();
        }

        private void FinishActiveDrag()
        {
            CornerSlotInfo? slot = _dragSlot;
            bool wasDragging = _isDragging;

            _dragSlot = null;
            _isDragging = false;

            if (StartButtonGrid.IsMouseCaptured)
            {
                StartButtonGrid.ReleaseMouseCapture();
            }

            if (slot == null)
            {
                return;
            }

            slot.Container.Opacity = 1.0;

            if (wasDragging)
            {
                var dropEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                TimeSpan dropDuration = TimeSpan.FromMilliseconds(180);

                var animX = new DoubleAnimation(slot.Translate.X, 0.0, dropDuration) { EasingFunction = dropEase };
                var animY = new DoubleAnimation(slot.Translate.Y, 0.0, dropDuration) { EasingFunction = dropEase };
                animX.Completed += (_, _) =>
                {
                    if (_dragSlot != slot)
                    {
                        Panel.SetZIndex(slot.Container, 0);
                        if (Settings.Instance.EditMode)
                        {
                            StartPulseAnimation(slot);
                        }
                        Host?.ScheduleBackdropHighlightsUpdate();
                    }
                };

                slot.Translate.BeginAnimation(TranslateTransform.XProperty, animX);
                slot.Translate.BeginAnimation(TranslateTransform.YProperty, animY);

                var scaleDrop = new DoubleAnimation(1.0, dropDuration) { EasingFunction = dropEase };
                slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleDrop);
                slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleDrop);

                PersistActiveOrder();
            }
            else
            {
                Panel.SetZIndex(slot.Container, 0);
                if (Settings.Instance.EditMode)
                {
                    StartPulseAnimation(slot);
                }
            }
        }

        private void CancelActiveDrag(bool snapImmediately)
        {
            CornerSlotInfo? slot = _dragSlot;
            _dragSlot = null;
            _isDragging = false;

            if (StartButtonGrid.IsMouseCaptured)
            {
                StartButtonGrid.ReleaseMouseCapture();
            }

            if (slot != null && snapImmediately)
            {
                slot.Container.Opacity = 1.0;
                Panel.SetZIndex(slot.Container, 0);
                slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                slot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                slot.Translate.X = 0;
                slot.Translate.Y = 0;
            }
        }

        private void PersistActiveOrder()
        {
            List<string> newOrder = _activeSlots.Select(s => s.Id).ToList();
            List<string>? current = Settings.Instance.CornerButtonOrder;
            if (current == null || !current.SequenceEqual(newOrder))
            {
                Settings.Instance.CornerButtonOrder = newOrder;
            }
        }

        #endregion

        #region Button Actions

        private void Search_OnClick(object sender, RoutedEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                return;
            }

            Host?.SetTrayHost();
            ShellHelper.ShowStartSearchMenu();
        }

        private void TaskView_OnClick(object sender, RoutedEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                return;
            }

            Host?.SetTrayHost();
            if (Settings.Instance.TaskViewSimulateWinTab)
            {
                if (!TryToggleMacOsMissionControl())
                {
                    SendWinKeyCombo(VK_TAB);
                }
            }
            else
            {
                ShellHelper.ShowWindowSwitcher();
            }
        }

        private void Widgets_OnClick(object sender, RoutedEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                return;
            }

            Host?.SetTrayHost();
            SendWinKeyCombo(VK_W);
        }

        public void SetStartMenuState(bool opened)
        {
            Dispatcher.Invoke(() =>
            {
                Start.IsChecked = opened;
                Host?.SetStartMenuOpen(opened);
            });
            pendingOpenTimer.Stop();
        }

        private void Start_OnClick(object sender, RoutedEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                Start.IsChecked = false;
                return;
            }

            if (allowOpenStart)
            {
                OpenStartMenu();
                return;
            }

            SetStartMenuState(false);
        }

        private void OpenStartMenu()
        {
            Host?.SetTrayHost();
            Host?.SetStartMenuOpen(true);
            pendingOpenTimer.Start();
            if (Host != null && StartMenuMonitor != null && Settings.Instance.ShowMultiMon && Settings.Instance.ShowStartButtonMultiMon)
            {
                StartMenuMonitor.ShowStartMenu(Host.Handle);
            }
            else
            {
                ShellHelper.ShowStartMenu();
            }
        }

        private void Start_DragEnter(object sender, DragEventArgs e)
        {
            if (!Settings.Instance.EditMode)
            {
                dragHandler?.OnDragEnter(e);
            }
        }

        private void Start_DragLeave(object sender, DragEventArgs e)
        {
            dragHandler?.OnDragLeave();
        }

        private void Start_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                return;
            }

            allowOpenStart = Start.IsChecked == false;
        }

        private void Start_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (Settings.Instance.EditMode)
            {
                // Allow the taskbar context menu to open so Edit mode can be toggled off easily
                return;
            }

            if (EnvironmentHelper.IsWindows10OrBetter)
            {
                ShellHelper.ShowStartContextMenu();
                e.Handled = true;
            }
        }

        #endregion

        #region Lifecycle

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            StartMenuMonitor.StartMenuVisibilityChanged += AppVisibilityHelper_StartMenuVisibilityChanged;

            Settings.Instance.PropertyChanged += Settings_PropertyChanged;

            dragHandler = new DelayedActivationHandler(() =>
            {
                if (!Settings.Instance.EditMode && Start.IsChecked == false)
                {
                    OpenStartMenu();
                }
            });

            openFloatingStart();
            UpdateEditModeVisuals();

            IsVisibleChanged += StartButton_IsVisibleChanged;
            LayoutUpdated += StartButton_LayoutUpdated;

            if (Host != null)
            {
                Host.PropertyChanged += Taskbar_PropertyChanged;
            }
        }

        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            CancelActiveDrag(snapImmediately: true);
            foreach (var slot in _slotsById.Values)
            {
                StopPulseAnimation(slot);
            }

            StartMenuMonitor.StartMenuVisibilityChanged -= AppVisibilityHelper_StartMenuVisibilityChanged;

            if (Host != null)
            {
                Host.PropertyChanged -= Taskbar_PropertyChanged;
            }

            Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
            dragHandler?.Dispose();

            hideFloatingStart();
        }

        private void AppVisibilityHelper_StartMenuVisibilityChanged(object? sender, StartMenuMonitor.StartMenuMonitorEventArgs e)
        {
            if (e.Visible && Host != null &&
                ((e.TaskbarHwndActivated != IntPtr.Zero && e.TaskbarHwndActivated != Host.Handle) ||
                (e.StartHmonitor != IntPtr.Zero && e.StartHmonitor != Host.Screen.HMonitor)))
            {
                // Only set as visible when activated from our taskbar
                return;
            }
            SetStartMenuState(e.Visible);
        }

        private void StartButton_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            visibilityChanged = true;
        }

        private void StartButton_LayoutUpdated(object? sender, EventArgs e)
        {
            if (!visibilityChanged)
            {
                UpdateFloatingStartCoordinates();
                return;
            }

            visibilityChanged = false;

            if (IsVisible)
            {
                openFloatingStart();
            }
            else
            {
                hideFloatingStart();
            }
        }

        private void Taskbar_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (Host != null && e.PropertyName == nameof(Opacity))
            {
                if (Host.Opacity == 1)
                {
                    openFloatingStart();
                }
                else
                {
                    hideFloatingStart();
                }
            }
        }

        #endregion

        #region Floating start button

        private void openFloatingStart()
        {
            bool useFloatingStartButton = Application.Current.FindResource("UseFloatingStartButton") as bool? ?? false;

            if (!useFloatingStartButton || Visibility != Visibility.Visible || PresentationSource.FromVisual(Start) == null) return;

            if (floatingStartButton == null)
            {
                floatingStartButton = new FloatingStartButton(this, getButtonRect());
                floatingStartButton.Show();
            }
            else
            {
                showFloatingStart();
            }
        }

        private void showFloatingStart()
        {
            if (floatingStartButton == null) return;

            UpdateFloatingStartCoordinates();
            floatingStartButton.Visibility = Visibility.Visible;
        }

        private void hideFloatingStart()
        {
            if (floatingStartButton == null) return;

            floatingStartButton.Visibility = Visibility.Hidden;
        }

        private void closeFloatingStart()
        {
            floatingStartButton?.Close();
            floatingStartButton = null;
        }

        private NativeMethods.Rect getButtonRect()
        {
            // Get the pixel values of the start button's bounds
            Point buttonPosPixels = Start.PointToScreen(new Point(FlowDirection == FlowDirection.LeftToRight ? 0 : Start.ActualWidth, 0));
            Point buttonSizePixels = Start.PointToScreen(new Point(FlowDirection == FlowDirection.LeftToRight ? Start.ActualWidth : 0, Start.ActualHeight));

            // If the start button is currently translated, we get the translated position
            // and need to offset by that much to be positioned correctly.
            if (Host?.AutoHideElement?.RenderTransform is TranslateTransform tt)
            {
                buttonPosPixels.X -= (tt.X * Host.DpiScale);
                buttonPosPixels.Y -= (tt.Y * Host.DpiScale);
                buttonSizePixels.X -= (tt.X * Host.DpiScale);
                buttonSizePixels.Y -= (tt.Y * Host.DpiScale);
            }

            return new NativeMethods.Rect((int)buttonPosPixels.X, (int)buttonPosPixels.Y, (int)buttonSizePixels.X, (int)buttonSizePixels.Y);
        }

        public void UpdateFloatingStartCoordinates()
        {
            // Can't get our coordinates if we aren't visible.
            if (!IsVisible || floatingStartButton == null || PresentationSource.FromVisual(Start) == null) return;

            floatingStartButton.SetPosition(getButtonRect());
        }

        public void UpdateFloatingStartTopmost(bool topmost)
        {
            if (floatingStartButton == null) return;

            floatingStartButton.Topmost = topmost;

            if (!topmost)
            {
                // Setting Topmost=false itself does not guarantee that we will go below a full-screen window.
                NativeMethods.SetWindowPos(
                floatingStartButton.Handle,
                Host.Handle,
                0, 0, 0, 0,
                (int)NativeMethods.SetWindowPosFlags.SWP_NOSIZE | (int)NativeMethods.SetWindowPosFlags.SWP_NOMOVE | (int)NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE);
            }
            else
            {
                // Ensure the floating start button is truly topmost when restoring.
                NativeMethods.SetWindowPos(
                floatingStartButton.Handle,
                (IntPtr)NativeMethods.WindowZOrder.HWND_TOPMOST,
                0, 0, 0, 0,
                (int)NativeMethods.SetWindowPosFlags.SWP_NOSIZE | (int)NativeMethods.SetWindowPosFlags.SWP_NOMOVE | (int)NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE);
            }
        }

        public void UpdateFloatingStartVisible(bool visible)
        {
            if (floatingStartButton == null || visible)
            {
                Opacity = 1;
                return;
            }

            Opacity = 0;
        }

        #endregion

        #region Win32 SendInput & Custom Task View Providers

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MAPVK_VK_TO_VSC = 0;
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_TAB = 0x09;
        private const ushort VK_W = 0x57;

        // Windhawk "macOS Gestures - Mission Control" ignores LLKHF_INJECTED Win+Tab keys,
        // but exposes WM_APP_WIN_TAB (WM_APP + 3) on its persistent overlay window.
        private const string MacOsMissionControlOverlayClass = "MacGesturesMissionControlOverlay";
        private const uint WM_APP_MISSION_CONTROL_WIN_TAB = 0x8000 + 3;

        private static bool TryToggleMacOsMissionControl()
        {
            IntPtr overlayHwnd = FindWindowW(MacOsMissionControlOverlayClass, null);
            if (overlayHwnd == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(overlayHwnd, out uint pid);
            if (pid != 0)
            {
                AllowSetForegroundWindow(pid);
            }

            return PostMessageW(overlayHwnd, WM_APP_MISSION_CONTROL_WIN_TAB, IntPtr.Zero, IntPtr.Zero);
        }

        private static void SendWinKeyCombo(ushort key)
        {
            INPUT[] inputs =
            [
                CreateKeyInput(VK_LWIN, KEYEVENTF_EXTENDEDKEY),
                CreateKeyInput(key, 0),
                CreateKeyInput(key, KEYEVENTF_KEYUP),
                CreateKeyInput(VK_LWIN, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
            ];
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }

        private static INPUT CreateKeyInput(ushort vk, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC),
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    },
                },
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        #endregion
    }
}
