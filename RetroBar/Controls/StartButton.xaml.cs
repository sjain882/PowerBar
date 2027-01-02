#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ManagedShell.AppBar;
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
        private const double ResizeGrowThreshold = 0.38;
        private const double ResizeShrinkThreshold = 0.58;
        private const int ResizeCooldownMs = 140;

        private enum EditInteractionMode
        {
            None,
            DraggingOnBar,
            ResizingEdge,
            DraggingFromShelf
        }

        private sealed class CornerSlotInfo
        {
            public string Id { get; }
            public Grid Container { get; }
            public ButtonBase Button { get; }
            public Border EditOverlay { get; }
            public ScaleTransform Scale { get; }
            public TranslateTransform Translate { get; }
            public string IconStyleKey { get; }
            public string LabelResourceKey { get; }
            public string FallbackLabel { get; }

            public CornerSlotInfo(
                string id,
                Grid container,
                ButtonBase button,
                Border editOverlay,
                ScaleTransform scale,
                TranslateTransform translate,
                string iconStyleKey,
                string labelResourceKey,
                string fallbackLabel)
            {
                Id = id;
                Container = container;
                Button = button;
                EditOverlay = editOverlay;
                Scale = scale;
                Translate = translate;
                IconStyleKey = iconStyleKey;
                LabelResourceKey = labelResourceKey;
                FallbackLabel = fallbackLabel;
            }
        }

        private readonly Dictionary<string, CornerSlotInfo> _slotsById;
        private readonly Rectangle[] _emptyGuides;
        private readonly ColumnDefinition[] _gridColumns;

        private List<CornerButtonLayoutItem> _currentLayout = new();
        private int _gridRows = 2;
        private int _gridCols = 2;
        private double _unitCellWidth = 30.0;
        private bool _isPersistingLayout;
        private bool _isLoaded;

        private FloatingStartButton? floatingStartButton;
        private CornerButtonsShelfWindow? _shelfWindow;
        private CornerDragGhostWindow? _dragGhostWindow;
        private bool allowOpenStart;
        private bool visibilityChanged;
        private DelayedActivationHandler? dragHandler;
        private readonly DispatcherTimer pendingOpenTimer;
        private readonly DispatcherTimer _dragWatchdogTimer;

        // Inline edit-mode interaction state
        private EditInteractionMode _interactionMode = EditInteractionMode.None;
        private CornerSlotInfo? _activeSlot;
        private bool _dragThresholdPassed;
        private Point _pointerDownInGrid;
        private Point _dragOriginOffset;
        private long _lastSwapTickMs;
        private long _lastResizeTickMs;

        // Edge resize state
        private CornerResizeEdge _activeResizeEdge = CornerResizeEdge.None;

        // Cross-window drag (bar <-> shelf) state
        private bool _isDraggingOverShelf;
        private string? _shelfDragId;
        private Border? _shelfDragSourceTile;
        private Point _shelfDragStartScreen;
        private List<CornerButtonLayoutItem>? _preShelfDragLayout;
        private (int Row, int Col)? _lastShelfHoverCell;
        private bool _shelfClosing;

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
                [ButtonIdStart] = new CornerSlotInfo(ButtonIdStart, StartSlot, Start, StartEditOverlay, StartScale, StartTranslate, "StartIcon", "start_text", "Start"),
                [ButtonIdSearch] = new CornerSlotInfo(ButtonIdSearch, SearchSlot, Search, SearchEditOverlay, SearchScale, SearchTranslate, "SearchIcon", "search_button_tip", "Search"),
                [ButtonIdTaskView] = new CornerSlotInfo(ButtonIdTaskView, TaskViewSlot, TaskView, TaskViewEditOverlay, TaskViewScale, TaskViewTranslate, "TaskViewIcon", "task_view_button_tip", "Task View"),
                [ButtonIdWidgets] = new CornerSlotInfo(ButtonIdWidgets, WidgetsSlot, Widgets, WidgetsEditOverlay, WidgetsScale, WidgetsTranslate, "WidgetsIcon", "widgets_button_tip", "Widgets"),
            };

            _emptyGuides = [EmptyGuide0, EmptyGuide1, EmptyGuide2, EmptyGuide3];
            _gridColumns = [Col0, Col1, Col2, Col3];

            _dragWatchdogTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _dragWatchdogTimer.Tick += DragWatchdogTimer_Tick;

            UpdateCornerButtonLayout(resetCustomLayout: false, animate: false);

            pendingOpenTimer = new DispatcherTimer(DispatcherPriority.Background);
            pendingOpenTimer.Interval = new TimeSpan(0, 0, 0, 1);
            pendingOpenTimer.Tick += (sender, args) =>
            {
                // if the start menu didn't open, flip the button back to unchecked
                SetStartMenuState(false);
            };
        }

        private void DragWatchdogTimer_Tick(object? sender, EventArgs e)
        {
            if (_interactionMode == EditInteractionMode.None)
            {
                _dragWatchdogTimer?.Stop();
                return;
            }

            if (!IsLeftMouseButtonPhysicallyDown())
            {
                _dragWatchdogTimer?.Stop();
                if (_interactionMode == EditInteractionMode.DraggingFromShelf)
                {
                    FinishShelfDrag(commit: true);
                }
                else
                {
                    FinishBarInteraction();
                }
            }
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

                ApplyShelfThemeColors();
                RebuildShelfItems();
            }
            else if (e.PropertyName == nameof(Settings.CornerIconStyle))
            {
                RebuildShelfItems();
            }
            else if (e.PropertyName == nameof(Settings.SearchButtonPosition))
            {
                CancelAllEditInteractions(snapImmediately: true);
                UpdateCornerButtonLayout(resetCustomLayout: true, animate: false);
            }
            else if (e.PropertyName == nameof(Settings.CornerButtonLayout) || e.PropertyName == nameof(Settings.CornerButtonOrder))
            {
                if (!_isPersistingLayout && _interactionMode == EditInteractionMode.None)
                {
                    UpdateCornerButtonLayout(resetCustomLayout: false, animate: true);
                }
            }
            else if (e.PropertyName == nameof(Settings.Edge) ||
                     e.PropertyName == nameof(Settings.RowCount) ||
                     e.PropertyName == nameof(Settings.TaskbarScale) ||
                     e.PropertyName == nameof(Settings.SoftEdgeCrossfade) ||
                     e.PropertyName == nameof(Settings.SoftEdgeCrossfadeSize))
            {
                RepositionShelfPopup();
            }
            else if (e.PropertyName == nameof(Settings.EditMode))
            {
                UpdateCornerButtonLayout(resetCustomLayout: false, animate: true);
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

        private bool IsStackedMode()
        {
            SearchButtonPositionOption pos = Settings.Instance.SearchButtonPosition;
            return pos == SearchButtonPositionOption.AboveStart || pos == SearchButtonPositionOption.UnderStart;
        }

        private string[] GetAllowedIds()
        {
            SearchButtonPositionOption pos = Settings.Instance.SearchButtonPosition;
            return pos == SearchButtonPositionOption.Disabled
                ? [ButtonIdStart, ButtonIdTaskView, ButtonIdWidgets]
                : [ButtonIdStart, ButtonIdSearch, ButtonIdTaskView, ButtonIdWidgets];
        }

        private void UpdateCornerButtonLayout(bool resetCustomLayout = false, bool animate = false)
        {
            SearchButtonPositionOption pos = Settings.Instance.SearchButtonPosition;
            bool isStacked = IsStackedMode();
            bool showSearch = pos != SearchButtonPositionOption.Disabled;

            string[] defaultOrder = GetDefaultOrderForPosition(pos);
            string[] allowedIds = GetAllowedIds();

            _gridRows = isStacked ? 2 : 1;
            _gridCols = isStacked ? 2 : defaultOrder.Length;

            List<CornerButtonLayoutItem> nextLayout;
            if (resetCustomLayout)
            {
                nextLayout = CornerButtonLayoutEngine.BuildDefault(defaultOrder, _gridRows, _gridCols);
            }
            else if (Settings.Instance.CornerButtonLayout != null && Settings.Instance.CornerButtonLayout.Count > 0)
            {
                nextLayout = CornerButtonLayoutEngine.Normalize(
                    Settings.Instance.CornerButtonLayout,
                    allowedIds,
                    defaultOrder,
                    _gridRows,
                    _gridCols);
            }
            else
            {
                List<string> legacyOrder = ResolveLegacyButtonOrder(defaultOrder, showSearch);
                nextLayout = CornerButtonLayoutEngine.BuildDefault(legacyOrder, _gridRows, _gridCols);
            }

            ApplyLayout(nextLayout, animate: animate && _isLoaded);

            if (resetCustomLayout)
            {
                PersistCurrentLayout();
            }

            RebuildShelfItems();
            UpdateEditModeVisuals();
        }

        private List<string> ResolveLegacyButtonOrder(string[] defaultOrder, bool showSearch)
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

        private void SampleUnitCellWidth()
        {
            // Prefer measuring an icon-only 1-column slot so spanning cells get consistent widths
            foreach (CornerButtonLayoutItem item in _currentLayout)
            {
                if (item.ColumnSpan != 1)
                {
                    continue;
                }

                if (_slotsById.TryGetValue(item.Id, out CornerSlotInfo? slot) &&
                    slot.Container.Visibility == Visibility.Visible &&
                    slot.Container.ActualWidth >= 18.0 &&
                    slot.Container.ActualWidth <= 140.0)
                {
                    if (item.Id != ButtonIdStart || IsStackedMode())
                    {
                        _unitCellWidth = slot.Container.ActualWidth;
                        return;
                    }
                }
            }
        }

        private void ApplyGridTrackDefinitions(IReadOnlyList<CornerButtonLayoutItem> layout)
        {
            bool isStacked = _gridRows == 2;
            bool editMode = Settings.Instance.EditMode;

            bool[] colUsed = new bool[4];
            bool anySpan = false;
            for (int i = 0; i < layout.Count; i++)
            {
                CornerButtonLayoutItem item = layout[i];
                if (item.ColumnSpan > 1 || item.RowSpan > 1)
                {
                    anySpan = true;
                }
                for (int c = item.Column; c < item.Column + item.ColumnSpan && c < 4; c++)
                {
                    if (c >= 0) colUsed[c] = true;
                }
            }

            if (isStacked)
            {
                TopRow.Height = new GridLength(1, GridUnitType.Star);
                BottomRow.Height = new GridLength(1, GridUnitType.Star);

                for (int c = 0; c < 4; c++)
                {
                    if (c < _gridCols && (editMode || colUsed[c]))
                    {
                        _gridColumns[c].Width = new GridLength(1, GridUnitType.Star);
                        _gridColumns[c].MinWidth = _unitCellWidth;
                    }
                    else
                    {
                        _gridColumns[c].Width = new GridLength(0);
                        _gridColumns[c].MinWidth = 0;
                    }
                }
            }
            else
            {
                TopRow.Height = new GridLength(1, GridUnitType.Star);
                BottomRow.Height = GridLength.Auto;

                for (int c = 0; c < 4; c++)
                {
                    if (c < _gridCols && (editMode || colUsed[c]))
                    {
                        if (editMode || anySpan)
                        {
                            _gridColumns[c].Width = new GridLength(1, GridUnitType.Star);
                            _gridColumns[c].MinWidth = _unitCellWidth;
                        }
                        else
                        {
                            _gridColumns[c].Width = GridLength.Auto;
                            _gridColumns[c].MinWidth = 0;
                        }
                    }
                    else
                    {
                        _gridColumns[c].Width = new GridLength(0);
                        _gridColumns[c].MinWidth = 0;
                    }
                }
            }
        }

        private Dictionary<string, Rect> CaptureCurrentSlotVisualRects()
        {
            var rects = new Dictionary<string, Rect>(StringComparer.Ordinal);
            if (StartButtonGrid.ActualWidth <= 0 || StartButtonGrid.ActualHeight <= 0)
            {
                return rects;
            }

            foreach (var kvp in _slotsById)
            {
                CornerSlotInfo slot = kvp.Value;
                if (slot.Container.Visibility != Visibility.Visible ||
                    slot.Container.ActualWidth <= 1 ||
                    slot.Container.ActualHeight <= 1)
                {
                    continue;
                }

                try
                {
                    GeneralTransform gt = slot.Container.TransformToAncestor(StartButtonGrid);
                    Rect bounds = gt.TransformBounds(new Rect(0, 0, slot.Container.ActualWidth, slot.Container.ActualHeight));
                    if (bounds.Width > 1 && bounds.Height > 1)
                    {
                        rects[kvp.Key] = bounds;
                    }
                }
                catch
                { }
            }

            return rects;
        }

        private void ApplyLayout(
            List<CornerButtonLayoutItem> nextLayout,
            bool animate,
            string? hideId = null,
            string? skipFlipId = null,
            string? popInId = null,
            bool commitToCurrent = true)
        {
            SampleUnitCellWidth();

            Dictionary<string, Rect>? beforeRects = animate ? CaptureCurrentSlotVisualRects() : null;

            if (commitToCurrent)
            {
                _currentLayout = nextLayout.Select(x => x.Clone()).ToList();
            }

            bool isStacked = _gridRows == 2;
            ApplyGridTrackDefinitions(nextLayout);

            var visibleMap = new Dictionary<string, CornerButtonLayoutItem>(StringComparer.Ordinal);
            foreach (CornerButtonLayoutItem item in nextLayout)
            {
                if (!string.Equals(item.Id, hideId, StringComparison.Ordinal))
                {
                    visibleMap[item.Id] = item;
                }
            }

            foreach (var kvp in _slotsById)
            {
                CornerSlotInfo slot = kvp.Value;
                if (visibleMap.TryGetValue(kvp.Key, out CornerButtonLayoutItem? placed))
                {
                    slot.Container.Visibility = Visibility.Visible;
                    slot.Button.Visibility = Visibility.Visible;
                    Grid.SetRow(slot.Container, placed.Row);
                    Grid.SetColumn(slot.Container, placed.Column);
                    Grid.SetRowSpan(slot.Container, placed.RowSpan);
                    Grid.SetColumnSpan(slot.Container, placed.ColumnSpan);
                    slot.Button.Tag = isStacked ? "Stacked" : null;

                    if (placed.RowSpan > 1 || placed.ColumnSpan > 1)
                    {
                        slot.Button.HorizontalAlignment = HorizontalAlignment.Stretch;
                        slot.Button.VerticalAlignment = VerticalAlignment.Stretch;
                    }
                    else
                    {
                        slot.Button.ClearValue(HorizontalAlignmentProperty);
                        slot.Button.ClearValue(VerticalAlignmentProperty);
                    }

                    if (Settings.Instance.EditMode)
                    {
                        slot.EditOverlay.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    StopPulseAnimation(slot);
                    slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                    slot.Translate.X = 0;
                    slot.Translate.Y = 0;
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    slot.Scale.ScaleX = 1.0;
                    slot.Scale.ScaleY = 1.0;
                    slot.Container.Opacity = 1.0;
                    slot.Container.Visibility = Visibility.Collapsed;
                    slot.Button.Visibility = Visibility.Collapsed;
                    slot.EditOverlay.Visibility = Visibility.Collapsed;
                    Panel.SetZIndex(slot.Container, 0);
                }
            }

            UpdateEmptyCellGuides(visibleMap.Values);

            if (animate && beforeRects != null)
            {
                // Clear transforms temporarily on slots we're about to FLIP so we measure their exact target layout rects
                foreach (string id in visibleMap.Keys)
                {
                    if (string.Equals(id, skipFlipId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    CornerSlotInfo slot = _slotsById[id];
                    slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                    slot.Translate.X = 0;
                    slot.Translate.Y = 0;
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    slot.Scale.ScaleX = 1.0;
                    slot.Scale.ScaleY = 1.0;
                }

                StartButtonGrid.UpdateLayout();

                var flipEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                TimeSpan flipDuration = TimeSpan.FromMilliseconds(210);

                foreach (string id in visibleMap.Keys)
                {
                    if (string.Equals(id, skipFlipId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    CornerSlotInfo slot = _slotsById[id];

                    if (string.Equals(id, popInId, StringComparison.Ordinal))
                    {
                        StopPulseAnimation(slot);
                        slot.Container.BeginAnimation(OpacityProperty, null);
                        slot.Container.Opacity = 0.0;
                        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = flipEase };
                        var scaleInX = new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = flipEase };
                        var scaleInY = new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = flipEase };
                        scaleInX.Completed += (_, _) =>
                        {
                            slot.Container.BeginAnimation(OpacityProperty, null);
                            slot.Container.Opacity = 1.0;
                            if (Settings.Instance.EditMode && _activeSlot != slot && slot.Container.Visibility == Visibility.Visible)
                            {
                                StartPulseAnimation(slot);
                            }
                        };
                        slot.Container.BeginAnimation(OpacityProperty, fadeIn);
                        slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleInX);
                        slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleInY);
                        continue;
                    }

                    if (!beforeRects.TryGetValue(id, out Rect oldRect))
                    {
                        continue;
                    }

                    if (slot.Container.ActualWidth <= 1 || slot.Container.ActualHeight <= 1)
                    {
                        continue;
                    }

                    Rect newRect;
                    try
                    {
                        newRect = slot.Container.TransformToAncestor(StartButtonGrid)
                            .TransformBounds(new Rect(0, 0, slot.Container.ActualWidth, slot.Container.ActualHeight));
                    }
                    catch
                    {
                        continue;
                    }

                    if (newRect.Width <= 1 || newRect.Height <= 1)
                    {
                        continue;
                    }

                    double oldCx = oldRect.X + oldRect.Width * 0.5;
                    double oldCy = oldRect.Y + oldRect.Height * 0.5;
                    double newCx = newRect.X + newRect.Width * 0.5;
                    double newCy = newRect.Y + newRect.Height * 0.5;

                    double dx = oldCx - newCx;
                    double dy = oldCy - newCy;
                    double sx = Math.Clamp(oldRect.Width / newRect.Width, 0.35, 2.8);
                    double sy = Math.Clamp(oldRect.Height / newRect.Height, 0.35, 2.8);

                    if (Math.Abs(dx) < 0.75 && Math.Abs(dy) < 0.75 && Math.Abs(sx - 1.0) < 0.02 && Math.Abs(sy - 1.0) < 0.02)
                    {
                        if (Settings.Instance.EditMode && _activeSlot != slot)
                        {
                            StartPulseAnimation(slot);
                        }
                        continue;
                    }

                    StopPulseAnimation(slot);

                    var animX = new DoubleAnimation(dx, 0.0, flipDuration) { EasingFunction = flipEase };
                    var animY = new DoubleAnimation(dy, 0.0, flipDuration) { EasingFunction = flipEase };
                    var animSx = new DoubleAnimation(sx, 1.0, flipDuration) { EasingFunction = flipEase };
                    var animSy = new DoubleAnimation(sy, 1.0, flipDuration) { EasingFunction = flipEase };

                    animSx.Completed += (_, _) =>
                    {
                        if (Settings.Instance.EditMode && _activeSlot != slot && slot.Container.Visibility == Visibility.Visible)
                        {
                            StartPulseAnimation(slot);
                        }
                    };

                    slot.Translate.BeginAnimation(TranslateTransform.XProperty, animX);
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, animY);
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, animSx);
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, animSy);
                }
            }

            Host?.ScheduleBackdropHighlightsUpdate();
        }

        private void UpdateEmptyCellGuides(IEnumerable<CornerButtonLayoutItem> visibleItems)
        {
            bool editMode = Settings.Instance.EditMode;
            if (!editMode)
            {
                for (int i = 0; i < _emptyGuides.Length; i++)
                {
                    _emptyGuides[i].Visibility = Visibility.Collapsed;
                }
                return;
            }

            var coords = CornerButtonLayoutEngine.BuildDefaultCoordinates(_gridRows, _gridCols);
            var list = visibleItems as IList<CornerButtonLayoutItem> ?? visibleItems.ToList();

            for (int i = 0; i < _emptyGuides.Length; i++)
            {
                Rectangle guide = _emptyGuides[i];
                if (i >= coords.Count)
                {
                    guide.Visibility = Visibility.Collapsed;
                    continue;
                }

                var (r, c) = coords[i];
                bool covered = false;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j].Covers(r, c))
                    {
                        covered = true;
                        break;
                    }
                }

                Grid.SetRow(guide, r);
                Grid.SetColumn(guide, c);
                guide.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void PersistCurrentLayout()
        {
            _isPersistingLayout = true;
            try
            {
                List<CornerButtonLayoutItem> snapshot = _currentLayout.Select(x => x.Clone()).ToList();
                Settings.Instance.CornerButtonLayout = snapshot;

                List<string> orderedIds = snapshot
                    .OrderBy(i => i.Column)
                    .ThenBy(i => i.Row)
                    .Select(i => i.Id)
                    .ToList();

                List<string>? currentOrder = Settings.Instance.CornerButtonOrder;
                if (currentOrder == null || !currentOrder.SequenceEqual(orderedIds))
                {
                    Settings.Instance.CornerButtonOrder = orderedIds;
                }
            }
            finally
            {
                _isPersistingLayout = false;
            }
        }

        #region Edit Mode Visuals & Shelf Popup

        private bool ShouldHostShelfPopup()
        {
            return _isLoaded && IsVisible && (Host == null || Host.Screen.Primary);
        }

        private void UpdateEditModeVisuals()
        {
            bool editMode = Settings.Instance.EditMode;

            if (!editMode)
            {
                CancelAllEditInteractions(snapImmediately: true);
                StartButtonGrid.Cursor = null;
                HideResizeAdorners();
                HideDropPreview();
                HideShelfPopup();

                foreach (var slot in _slotsById.Values)
                {
                    StopPulseAnimation(slot);
                    slot.EditOverlay.Visibility = Visibility.Collapsed;
                    slot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                    slot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                    slot.Translate.X = 0;
                    slot.Translate.Y = 0;
                    slot.Container.BeginAnimation(OpacityProperty, null);
                    slot.Container.Opacity = 1.0;
                    Panel.SetZIndex(slot.Container, 0);
                }

                UpdateEmptyCellGuides(_currentLayout);
                return;
            }

            StartButtonGrid.Cursor = Cursors.SizeAll;

            foreach (CornerButtonLayoutItem item in _currentLayout)
            {
                if (_slotsById.TryGetValue(item.Id, out CornerSlotInfo? slot) &&
                    slot.Container.Visibility == Visibility.Visible)
                {
                    slot.EditOverlay.Visibility = Visibility.Visible;
                    if (slot != _activeSlot || !_dragThresholdPassed)
                    {
                        StartPulseAnimation(slot);
                    }
                }
            }

            UpdateEmptyCellGuides(_currentLayout);

            if (ShouldHostShelfPopup())
            {
                ShowShelfPopup();
            }
            else
            {
                HideShelfPopup();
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

        private bool IsDarkThemeActive()
        {
            if (Application.Current?.TryFindResource("ButtonForeground") is SolidColorBrush fg)
            {
                Color c = fg.Color;
                double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                return lum >= 128.0;
            }

            return true;
        }

        private void ApplyShelfThemeColors()
        {
            bool dark = IsDarkThemeActive();
            _shelfWindow?.ApplyTheme(dark);
            _dragGhostWindow?.ApplyTheme(dark);
        }

        private void UpdateShelfDropWellVisual(bool highlightRemove, bool blocked)
        {
            _shelfWindow?.SetDropWellState(IsDarkThemeActive(), highlightRemove, blocked);
        }

        private CornerButtonsShelfWindow EnsureShelfWindow()
        {
            if (_shelfWindow != null)
            {
                return _shelfWindow;
            }

            var win = new CornerButtonsShelfWindow();
            if (Host != null)
            {
                try { win.Owner = Host; } catch { }
            }
            win.ResetRequested += ShelfResetButton_Click;
            win.DoneRequested += ShelfDoneButton_Click;
            win.CardSizeChanged += ShelfWindow_CardSizeChanged;
            win.SurfacePreviewMouseLeftButtonDown += ShelfRootBorder_PreviewMouseLeftButtonDown;
            win.SurfacePreviewMouseMove += ShelfRootBorder_PreviewMouseMove;
            win.SurfacePreviewMouseLeftButtonUp += ShelfRootBorder_PreviewMouseLeftButtonUp;
            win.SurfaceLostMouseCapture += ShelfRootBorder_LostMouseCapture;

            _shelfWindow = win;
            win.ApplyTheme(IsDarkThemeActive());
            return win;
        }

        private void CloseShelfAndGhostWindows()
        {
            if (_dragGhostWindow != null)
            {
                try { _dragGhostWindow.Close(); } catch { }
                _dragGhostWindow = null;
            }

            if (_shelfWindow != null)
            {
                _shelfWindow.ResetRequested -= ShelfResetButton_Click;
                _shelfWindow.DoneRequested -= ShelfDoneButton_Click;
                _shelfWindow.CardSizeChanged -= ShelfWindow_CardSizeChanged;
                _shelfWindow.SurfacePreviewMouseLeftButtonDown -= ShelfRootBorder_PreviewMouseLeftButtonDown;
                _shelfWindow.SurfacePreviewMouseMove -= ShelfRootBorder_PreviewMouseMove;
                _shelfWindow.SurfacePreviewMouseLeftButtonUp -= ShelfRootBorder_PreviewMouseLeftButtonUp;
                _shelfWindow.SurfaceLostMouseCapture -= ShelfRootBorder_LostMouseCapture;
                try { _shelfWindow.Close(); } catch { }
                _shelfWindow = null;
            }
        }

        private void RebuildShelfItems(string? animateAddedId = null)
        {
            if (_shelfWindow == null)
            {
                return;
            }

            WrapPanel itemsPanel = _shelfWindow.ItemsPanel;
            itemsPanel.Children.Clear();

            string[] allowedIds = GetAllowedIds();
            var placedIds = new HashSet<string>(_currentLayout.Select(x => x.Id), StringComparer.Ordinal);
            bool dark = IsDarkThemeActive();

            var tileBg = new SolidColorBrush(dark ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x12, 0x00, 0x00, 0x00));
            tileBg.Freeze();
            var tileHoverBg = new SolidColorBrush(dark ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00));
            tileHoverBg.Freeze();
            var tileBorder = new SolidColorBrush(dark ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
            tileBorder.Freeze();
            var labelBrush = new SolidColorBrush(dark ? Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xDC, 0x18, 0x18, 0x18));
            labelBrush.Freeze();

            foreach (string id in allowedIds)
            {
                if (placedIds.Contains(id) || !_slotsById.TryGetValue(id, out CornerSlotInfo? slot))
                {
                    continue;
                }

                var icon = new Image
                {
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                icon.SetResourceReference(StyleProperty, slot.IconStyleKey);
                icon.Margin = new Thickness(0, 1, 0, 3);

                string labelText = Application.Current?.TryFindResource(slot.LabelResourceKey) as string ?? slot.FallbackLabel;
                var label = new TextBlock
                {
                    Text = labelText,
                    FontSize = 10,
                    Foreground = labelBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                var stack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                stack.Children.Add(icon);
                stack.Children.Add(label);

                var scaleTransform = new ScaleTransform(1.0, 1.0);
                var tile = new Border
                {
                    Tag = id,
                    MinWidth = 54,
                    Height = 46,
                    Margin = new Thickness(3),
                    Padding = new Thickness(6, 4, 6, 4),
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    Background = tileBg,
                    BorderBrush = tileBorder,
                    Cursor = Cursors.SizeAll,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = scaleTransform,
                    Child = stack,
                    ToolTip = labelText,
                };

                tile.MouseEnter += (_, _) =>
                {
                    if (_interactionMode == EditInteractionMode.None)
                    {
                        tile.Background = tileHoverBg;
                    }
                };
                tile.MouseLeave += (_, _) =>
                {
                    tile.Background = tileBg;
                };

                itemsPanel.Children.Add(tile);

                if (string.Equals(id, animateAddedId, StringComparison.Ordinal))
                {
                    var popEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                    var popAnim = new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = popEase };
                    scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, popAnim);
                    scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, popAnim);
                }
            }

            UpdateShelfDropWellVisual(highlightRemove: false, blocked: false);
            RepositionShelfPopup();
        }

        private void ShowShelfPopup()
        {
            CornerButtonsShelfWindow win = EnsureShelfWindow();
            ApplyShelfThemeColors();
            RebuildShelfItems();

            _shelfClosing = false;
            bool wasVisible = win.IsVisible;
            PositionShelfWindow();

            if (!wasVisible)
            {
                win.Show();
                win.EnsureTopmost();
                double startY = Settings.Instance.Edge == AppBarEdge.Top ? -8.0 : 8.0;
                win.AnimateIn(startY);

                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_shelfWindow != null && _shelfWindow.IsVisible)
                    {
                        PositionShelfWindow();
                        _shelfWindow.EnsureTopmost();
                    }
                }));
            }
            else
            {
                win.SnapVisible();
                PositionShelfWindow();
                win.EnsureTopmost();
            }
        }

        private void HideShelfPopup(bool immediate = false)
        {
            if (_shelfWindow == null || !_shelfWindow.IsVisible)
            {
                return;
            }

            if (immediate)
            {
                _shelfClosing = false;
                _shelfWindow.Hide();
                return;
            }

            if (_shelfClosing)
            {
                return;
            }

            _shelfClosing = true;
            double endY = Settings.Instance.Edge == AppBarEdge.Top ? -6.0 : 6.0;
            CornerButtonsShelfWindow target = _shelfWindow;
            target.AnimateOut(endY, () =>
            {
                if (_shelfClosing && !Settings.Instance.EditMode)
                {
                    _shelfClosing = false;
                    if (target.IsVisible)
                    {
                        target.Hide();
                    }
                }
            });
        }

        private void ShelfWindow_CardSizeChanged()
        {
            if (_shelfWindow != null && _shelfWindow.IsVisible)
            {
                PositionShelfWindow();
            }
        }

        private void RepositionShelfPopup()
        {
            if (_shelfWindow == null || !_shelfWindow.IsVisible)
            {
                return;
            }

            PositionShelfWindow();
            _shelfWindow.EnsureTopmost();
        }

        private void PositionShelfWindow()
        {
            if (_shelfWindow == null || !_isLoaded || !IsVisible || PresentationSource.FromVisual(StartButtonGrid) == null)
            {
                return;
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            Size cardSize = _shelfWindow.MeasureCardSize();
            double cardW = cardSize.Width;
            double cardH = cardSize.Height;

            Point gridTopLeftPx;
            Point gridBottomRightPx;
            try
            {
                gridTopLeftPx = StartButtonGrid.PointToScreen(new Point(0, 0));
                gridBottomRightPx = StartButtonGrid.PointToScreen(new Point(StartButtonGrid.ActualWidth, StartButtonGrid.ActualHeight));
            }
            catch
            {
                return;
            }

            double gridLeftDip = gridTopLeftPx.X / scaleX;
            double gridTopDip = gridTopLeftPx.Y / scaleY;
            double gridRightDip = gridBottomRightPx.X / scaleX;
            double gridBottomDip = gridBottomRightPx.Y / scaleY;

            double barLeftDip = gridLeftDip;
            double barTopDip = gridTopDip;
            double barRightDip = gridRightDip;
            double barBottomDip = gridBottomDip;

            if (Host != null && PresentationSource.FromVisual(Host) != null)
            {
                try
                {
                    Point hostTlPx = Host.PointToScreen(new Point(0, 0));
                    Point hostBrPx = Host.PointToScreen(new Point(Host.ActualWidth, Host.ActualHeight));
                    barLeftDip = Math.Min(barLeftDip, hostTlPx.X / scaleX);
                    barTopDip = Math.Min(barTopDip, hostTlPx.Y / scaleY);
                    barRightDip = Math.Max(barRightDip, hostBrPx.X / scaleX);
                    barBottomDip = Math.Max(barBottomDip, hostBrPx.Y / scaleY);
                }
                catch
                { }
            }

            double crossfadeDip = Settings.Instance.SoftEdgeCrossfade ? Settings.Instance.SoftEdgeCrossfadeSize : 0.0;
            double gapDip = 6.0 + crossfadeDip;

            double cardLeftDip;
            double cardTopDip;

            switch (Settings.Instance.Edge)
            {
                case AppBarEdge.Top:
                    cardLeftDip = gridLeftDip + 2.0;
                    cardTopDip = barBottomDip + gapDip;
                    break;

                case AppBarEdge.Left:
                    cardLeftDip = barRightDip + gapDip;
                    cardTopDip = gridTopDip + 2.0;
                    break;

                case AppBarEdge.Right:
                    cardLeftDip = barLeftDip - gapDip - cardW;
                    cardTopDip = gridTopDip + 2.0;
                    break;

                default:
                    // Bottom taskbar: flush-left with the corner buttons, cleanly above taskbar & crossfade
                    cardLeftDip = gridLeftDip + 2.0;
                    cardTopDip = barTopDip - gapDip - cardH;
                    break;
            }

            if (Host != null)
            {
                double monLeftDip = Host.Screen.Bounds.Left / scaleX;
                double monTopDip = Host.Screen.Bounds.Top / scaleY;
                double monRightDip = Host.Screen.Bounds.Right / scaleX;
                double monBottomDip = Host.Screen.Bounds.Bottom / scaleY;

                cardLeftDip = Math.Clamp(cardLeftDip, monLeftDip + 2.0, Math.Max(monLeftDip + 2.0, monRightDip - cardW - 2.0));
                cardTopDip = Math.Clamp(cardTopDip, monTopDip + 2.0, Math.Max(monTopDip + 2.0, monBottomDip - cardH - 2.0));
            }

            Thickness pad = _shelfWindow.WrapperMargin;
            _shelfWindow.Left = cardLeftDip - pad.Left;
            _shelfWindow.Top = cardTopDip - pad.Top;
        }

        private void ShelfResetButton_Click()
        {
            CancelAllEditInteractions(snapImmediately: true);
            UpdateCornerButtonLayout(resetCustomLayout: true, animate: true);
        }

        private void ShelfDoneButton_Click()
        {
            Settings.Instance.EditMode = false;
        }

        #endregion

        #region Inline Drag, Edge Resize & Shelf Drag-Drop

        private CornerButtonLayoutItem? FindLayoutItem(string id)
        {
            for (int i = 0; i < _currentLayout.Count; i++)
            {
                if (string.Equals(_currentLayout[i].Id, id, StringComparison.Ordinal))
                {
                    return _currentLayout[i];
                }
            }
            return null;
        }

        private CornerSlotInfo? HitTestSlot(DependencyObject? source)
        {
            DependencyObject? current = source;
            while (current != null && current != StartButtonGrid)
            {
                foreach (var slot in _slotsById.Values)
                {
                    if (slot.Container.Visibility == Visibility.Visible && ReferenceEquals(current, slot.Container))
                    {
                        return slot;
                    }
                }
                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private (double CellW, double CellH) GetGridCellMetrics()
        {
            double gridW = StartButtonGrid.ActualWidth;
            double gridH = StartButtonGrid.ActualHeight;
            double cellW = _gridCols > 0 ? Math.Max(gridW / _gridCols, 1.0) : Math.Max(gridW, 1.0);
            double cellH = _gridRows > 0 ? Math.Max(gridH / _gridRows, 1.0) : Math.Max(gridH, 1.0);
            return (cellW, cellH);
        }

        private Rect GetItemGridRect(CornerButtonLayoutItem item)
        {
            var (cellW, cellH) = GetGridCellMetrics();
            return new Rect(item.Column * cellW, item.Row * cellH, item.ColumnSpan * cellW, item.RowSpan * cellH);
        }

        private CornerResizeEdge DetectResizeEdge(CornerSlotInfo slot, Point pointerInGrid)
        {
            CornerButtonLayoutItem? item = FindLayoutItem(slot.Id);
            if (item == null)
            {
                return CornerResizeEdge.None;
            }

            CornerResizeEdge allowed = CornerButtonLayoutEngine.GetAllowedResizeEdges(item, _gridRows, _gridCols);
            if (allowed == CornerResizeEdge.None)
            {
                return CornerResizeEdge.None;
            }

            Rect rect = GetItemGridRect(item);
            if (rect.Width <= 4 || rect.Height <= 4)
            {
                return CornerResizeEdge.None;
            }

            double localX = pointerInGrid.X - rect.X;
            double localY = pointerInGrid.Y - rect.Y;
            if (localX < -2 || localX > rect.Width + 2 || localY < -2 || localY > rect.Height + 2)
            {
                return CornerResizeEdge.None;
            }

            double zoneX = Math.Clamp(rect.Width * 0.26, 5.0, 8.0);
            double zoneY = Math.Clamp(rect.Height * 0.26, 5.0, 8.0);

            CornerResizeEdge best = CornerResizeEdge.None;
            double bestDist = double.MaxValue;

            if (allowed.HasFlag(CornerResizeEdge.Left) && localX <= zoneX && localX < bestDist)
            {
                bestDist = localX;
                best = CornerResizeEdge.Left;
            }
            if (allowed.HasFlag(CornerResizeEdge.Right) && (rect.Width - localX) <= zoneX && (rect.Width - localX) < bestDist)
            {
                bestDist = rect.Width - localX;
                best = CornerResizeEdge.Right;
            }
            if (allowed.HasFlag(CornerResizeEdge.Top) && localY <= zoneY && localY < bestDist)
            {
                bestDist = localY;
                best = CornerResizeEdge.Top;
            }
            if (allowed.HasFlag(CornerResizeEdge.Bottom) && (rect.Height - localY) <= zoneY && (rect.Height - localY) < bestDist)
            {
                best = CornerResizeEdge.Bottom;
            }

            return best;
        }

        private void UpdateHoverResizeCue(CornerSlotInfo? slot, CornerResizeEdge edge)
        {
            if (slot == null || edge == CornerResizeEdge.None)
            {
                StartButtonGrid.Cursor = Settings.Instance.EditMode ? Cursors.SizeAll : null;
                ResizeEdgeCue.Visibility = Visibility.Collapsed;
                return;
            }

            CornerButtonLayoutItem? item = FindLayoutItem(slot.Id);
            if (item == null)
            {
                StartButtonGrid.Cursor = Cursors.SizeAll;
                ResizeEdgeCue.Visibility = Visibility.Collapsed;
                return;
            }

            StartButtonGrid.Cursor = (edge == CornerResizeEdge.Left || edge == CornerResizeEdge.Right)
                ? Cursors.SizeWE
                : Cursors.SizeNS;

            Rect rect = GetItemGridRect(item);
            const double pillThickness = 3.0;
            const double inset = 5.0;

            switch (edge)
            {
                case CornerResizeEdge.Left:
                    ResizeEdgeCue.Width = pillThickness;
                    ResizeEdgeCue.Height = Math.Max(8.0, rect.Height - inset * 2);
                    Canvas.SetLeft(ResizeEdgeCue, rect.Left + 1.0);
                    Canvas.SetTop(ResizeEdgeCue, rect.Top + inset);
                    break;

                case CornerResizeEdge.Right:
                    ResizeEdgeCue.Width = pillThickness;
                    ResizeEdgeCue.Height = Math.Max(8.0, rect.Height - inset * 2);
                    Canvas.SetLeft(ResizeEdgeCue, rect.Right - pillThickness - 1.0);
                    Canvas.SetTop(ResizeEdgeCue, rect.Top + inset);
                    break;

                case CornerResizeEdge.Top:
                    ResizeEdgeCue.Width = Math.Max(8.0, rect.Width - inset * 2);
                    ResizeEdgeCue.Height = pillThickness;
                    Canvas.SetLeft(ResizeEdgeCue, rect.Left + inset);
                    Canvas.SetTop(ResizeEdgeCue, rect.Top + 1.0);
                    break;

                case CornerResizeEdge.Bottom:
                    ResizeEdgeCue.Width = Math.Max(8.0, rect.Width - inset * 2);
                    ResizeEdgeCue.Height = pillThickness;
                    Canvas.SetLeft(ResizeEdgeCue, rect.Left + inset);
                    Canvas.SetTop(ResizeEdgeCue, rect.Bottom - pillThickness - 1.0);
                    break;
            }

            ResizeEdgeCue.Visibility = Visibility.Visible;
        }

        private void UpdateLiveResizeOutline(CornerButtonLayoutItem item, CornerResizeEdge edge, Point pointerInGrid)
        {
            var (cellW, cellH) = GetGridCellMetrics();
            Rect baseRect = GetItemGridRect(item);

            double left = baseRect.Left;
            double right = baseRect.Right;
            double top = baseRect.Top;
            double bottom = baseRect.Bottom;

            double minW = cellW * 0.65;
            double minH = cellH * 0.65;

            switch (edge)
            {
                case CornerResizeEdge.Right:
                    right = Math.Clamp(pointerInGrid.X, left + minW, _gridCols * cellW);
                    break;
                case CornerResizeEdge.Left:
                    left = Math.Clamp(pointerInGrid.X, 0.0, right - minW);
                    break;
                case CornerResizeEdge.Bottom:
                    bottom = Math.Clamp(pointerInGrid.Y, top + minH, _gridRows * cellH);
                    break;
                case CornerResizeEdge.Top:
                    top = Math.Clamp(pointerInGrid.Y, 0.0, bottom - minH);
                    break;
            }

            Canvas.SetLeft(ResizeLiveOutline, left + 1.0);
            Canvas.SetTop(ResizeLiveOutline, top + 1.0);
            ResizeLiveOutline.Width = Math.Max(4.0, (right - left) - 2.0);
            ResizeLiveOutline.Height = Math.Max(4.0, (bottom - top) - 2.0);
            ResizeLiveOutline.Visibility = Visibility.Visible;
        }

        private void HideResizeAdorners()
        {
            ResizeEdgeCue.Visibility = Visibility.Collapsed;
            ResizeLiveOutline.Visibility = Visibility.Collapsed;
        }

        private void StartButtonGrid_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_interactionMode == EditInteractionMode.None)
            {
                HideResizeAdorners();
            }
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

            Point pointer = e.GetPosition(StartButtonGrid);
            CornerResizeEdge edge = DetectResizeEdge(slot, pointer);

            _activeSlot = slot;
            _pointerDownInGrid = pointer;
            _dragThresholdPassed = false;
            _lastSwapTickMs = 0;
            _lastResizeTickMs = 0;

            if (edge != CornerResizeEdge.None)
            {
                _interactionMode = EditInteractionMode.ResizingEdge;
                _activeResizeEdge = edge;
                _dragThresholdPassed = true;

                slot.EditOverlay.BeginAnimation(OpacityProperty, null);
                slot.EditOverlay.Opacity = 0.95;
                StopPulseAnimation(slot);
                Panel.SetZIndex(slot.Container, 100);

                CornerButtonLayoutItem? item = FindLayoutItem(slot.Id);
                if (item != null)
                {
                    UpdateLiveResizeOutline(item, edge, pointer);
                }

                StartButtonGrid.Cursor = (edge == CornerResizeEdge.Left || edge == CornerResizeEdge.Right)
                    ? Cursors.SizeWE
                    : Cursors.SizeNS;
            }
            else
            {
                _interactionMode = EditInteractionMode.DraggingOnBar;
                _activeResizeEdge = CornerResizeEdge.None;
                _dragOriginOffset = new Point(slot.Translate.X, slot.Translate.Y);
                _isDraggingOverShelf = false;
                HideResizeAdorners();
            }

            StartButtonGrid.CaptureMouse();
            _dragWatchdogTimer.Start();
            e.Handled = true;
        }

        private void StartButtonGrid_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!Settings.Instance.EditMode)
            {
                return;
            }

            Point pointer = e.GetPosition(StartButtonGrid);

            // Hover-only cursor & edge-handle feedback
            if (_interactionMode == EditInteractionMode.None)
            {
                CornerSlotInfo? hovered = HitTestSlot(e.OriginalSource as DependencyObject);
                CornerResizeEdge edge = hovered != null ? DetectResizeEdge(hovered, pointer) : CornerResizeEdge.None;
                UpdateHoverResizeCue(hovered, edge);
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishBarInteraction();
                return;
            }

            if (_interactionMode == EditInteractionMode.ResizingEdge)
            {
                HandleEdgeResizeMove(pointer);
                e.Handled = true;
                return;
            }

            if (_interactionMode == EditInteractionMode.DraggingOnBar && _activeSlot != null)
            {
                HandleBarDragMove(pointer);
                e.Handled = true;
            }
        }

        private void HandleEdgeResizeMove(Point pointerInGrid)
        {
            if (_activeSlot == null)
            {
                return;
            }

            CornerButtonLayoutItem? item = FindLayoutItem(_activeSlot.Id);
            if (item == null)
            {
                return;
            }

            UpdateLiveResizeOutline(item, _activeResizeEdge, pointerInGrid);

            long nowMs = Environment.TickCount64;
            if (nowMs - _lastResizeTickMs < ResizeCooldownMs)
            {
                return;
            }

            var (cellW, cellH) = GetGridCellMetrics();
            int delta = 0;

            switch (_activeResizeEdge)
            {
                case CornerResizeEdge.Right:
                    if (item.Column + item.ColumnSpan < _gridCols &&
                        pointerInGrid.X >= (item.Column + item.ColumnSpan + ResizeGrowThreshold) * cellW)
                    {
                        delta = +1;
                    }
                    else if (item.ColumnSpan > 1 &&
                             pointerInGrid.X <= (item.Column + item.ColumnSpan - ResizeShrinkThreshold) * cellW)
                    {
                        delta = -1;
                    }
                    break;

                case CornerResizeEdge.Left:
                    if (item.Column > 0 &&
                        pointerInGrid.X <= (item.Column - ResizeGrowThreshold) * cellW)
                    {
                        delta = +1;
                    }
                    else if (item.ColumnSpan > 1 &&
                             pointerInGrid.X >= (item.Column + ResizeShrinkThreshold) * cellW)
                    {
                        delta = -1;
                    }
                    break;

                case CornerResizeEdge.Bottom:
                    if (item.Row + item.RowSpan < _gridRows &&
                        pointerInGrid.Y >= (item.Row + item.RowSpan + ResizeGrowThreshold) * cellH)
                    {
                        delta = +1;
                    }
                    else if (item.RowSpan > 1 &&
                             pointerInGrid.Y <= (item.Row + item.RowSpan - ResizeShrinkThreshold) * cellH)
                    {
                        delta = -1;
                    }
                    break;

                case CornerResizeEdge.Top:
                    if (item.Row > 0 &&
                        pointerInGrid.Y <= (item.Row - ResizeGrowThreshold) * cellH)
                    {
                        delta = +1;
                    }
                    else if (item.RowSpan > 1 &&
                             pointerInGrid.Y >= (item.Row + ResizeShrinkThreshold) * cellH)
                    {
                        delta = -1;
                    }
                    break;
            }

            if (delta == 0)
            {
                return;
            }

            if (CornerButtonLayoutEngine.TryResize(_currentLayout, _activeSlot.Id, _activeResizeEdge, delta, _gridRows, _gridCols, out var nextLayout, out var removedIds))
            {
                _lastResizeTickMs = nowMs;
                ApplyLayout(nextLayout, animate: true);
                _activeSlot.EditOverlay.BeginAnimation(OpacityProperty, null);
                _activeSlot.EditOverlay.Opacity = 0.95;
                PersistCurrentLayout();
                RebuildShelfItems(removedIds.FirstOrDefault());

                CornerButtonLayoutItem? updated = FindLayoutItem(_activeSlot.Id);
                if (updated != null)
                {
                    UpdateHoverResizeCue(_activeSlot, _activeResizeEdge);
                    UpdateLiveResizeOutline(updated, _activeResizeEdge, pointerInGrid);
                }
            }
        }

        private void HandleBarDragMove(Point pointerInGrid)
        {
            if (_activeSlot == null)
            {
                return;
            }

            double dx = pointerInGrid.X - _pointerDownInGrid.X;
            double dy = pointerInGrid.Y - _pointerDownInGrid.Y;

            if (!_dragThresholdPassed)
            {
                if (Math.Abs(dx) < DragStartDeadzoneDip && Math.Abs(dy) < DragStartDeadzoneDip)
                {
                    return;
                }

                BeginBarSlotDrag(_activeSlot);
            }

            Point cursorScreenPx = GetCursorScreenPixels();
            bool shelfVisible = _shelfWindow != null && _shelfWindow.IsVisible;
            bool overShelf = shelfVisible && IsScreenPointOverShelfDropZone(cursorScreenPx, paddingDip: 14.0);
            bool pulledOffBar = overShelf || IsPointerPulledTowardShelf(pointerInGrid);

            if (pulledOffBar && shelfVisible)
            {
                _isDraggingOverShelf = overShelf || IsPointerPulledFarTowardShelf(pointerInGrid);
                _activeSlot.Container.Opacity = 0.28;
                _activeSlot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                _activeSlot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                _activeSlot.Translate.X = 0;
                _activeSlot.Translate.Y = 0;

                ShowAndMoveDragGhost(_activeSlot.Id, cursorScreenPx);
                bool canRemove = _currentLayout.Count > 1;
                UpdateShelfDropWellVisual(highlightRemove: _isDraggingOverShelf && canRemove, blocked: _isDraggingOverShelf && !canRemove);
                return;
            }

            if ((_dragGhostWindow != null && _dragGhostWindow.IsVisible) || _isDraggingOverShelf)
            {
                _isDraggingOverShelf = false;
                HideDragGhost();
                UpdateShelfDropWellVisual(highlightRemove: false, blocked: false);
                _activeSlot.Container.Opacity = 0.94;
            }

            double tx = _dragOriginOffset.X + dx;
            double ty = _dragOriginOffset.Y + dy;

            double maxX = Math.Max(StartButtonGrid.ActualWidth, 32.0) * 0.85;
            double maxY = Math.Max(StartButtonGrid.ActualHeight, 32.0) * 0.85;
            tx = Math.Clamp(tx, -maxX, maxX);
            ty = Math.Clamp(ty, -maxY, maxY);

            _activeSlot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            _activeSlot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
            _activeSlot.Translate.X = tx;
            _activeSlot.Translate.Y = ty;

            TryMoveOrSwapDraggedSlot(tx, ty);
        }

        private bool IsPointerPulledTowardShelf(Point pointerInGrid)
        {
            const double pullOutDip = 10.0;
            return Settings.Instance.Edge switch
            {
                AppBarEdge.Top => pointerInGrid.Y > StartButtonGrid.ActualHeight + pullOutDip,
                AppBarEdge.Left => pointerInGrid.X > StartButtonGrid.ActualWidth + pullOutDip,
                AppBarEdge.Right => pointerInGrid.X < -pullOutDip,
                _ => pointerInGrid.Y < -pullOutDip,
            };
        }

        private bool IsPointerPulledFarTowardShelf(Point pointerInGrid)
        {
            const double farDip = 24.0;
            return Settings.Instance.Edge switch
            {
                AppBarEdge.Top => pointerInGrid.Y > StartButtonGrid.ActualHeight + farDip,
                AppBarEdge.Left => pointerInGrid.X > StartButtonGrid.ActualWidth + farDip,
                AppBarEdge.Right => pointerInGrid.X < -farDip,
                _ => pointerInGrid.Y < -farDip,
            };
        }

        private void BeginBarSlotDrag(CornerSlotInfo slot)
        {
            _dragThresholdPassed = true;

            slot.EditOverlay.BeginAnimation(OpacityProperty, null);
            slot.EditOverlay.Opacity = 0.95;

            Panel.SetZIndex(slot.Container, 100);
            slot.Container.Opacity = 0.94;

            var liftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var liftAnim = new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(120)) { EasingFunction = liftEase };
            slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, liftAnim);
            slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, liftAnim);
        }

        private void TryMoveOrSwapDraggedSlot(double currentTx, double currentTy)
        {
            if (_activeSlot == null)
            {
                return;
            }

            long nowMs = Environment.TickCount64;
            if (nowMs - _lastSwapTickMs < SwapCooldownMs)
            {
                return;
            }

            CornerButtonLayoutItem? dragItem = FindLayoutItem(_activeSlot.Id);
            if (dragItem == null)
            {
                return;
            }

            var (cellW, cellH) = GetGridCellMetrics();
            Rect dragRect = GetItemGridRect(dragItem);
            double dragCenterX = dragRect.X + dragRect.Width * 0.5 + currentTx;
            double dragCenterY = dragRect.Y + dragRect.Height * 0.5 + currentTy;

            int targetRow = -1;
            int targetCol = -1;
            double bestDistSq = double.MaxValue;

            double tolX = dragItem.ColumnSpan > 1 ? cellW * (dragItem.ColumnSpan * 0.5 + 0.15) : cellW * SwapInnerZoneRatio;
            double tolY = dragItem.RowSpan > 1 ? cellH * (dragItem.RowSpan * 0.5 + 0.15) : cellH * SwapInnerZoneRatio;

            for (int r = 0; r < _gridRows; r++)
            {
                for (int c = 0; c < _gridCols; c++)
                {
                    if (dragItem.Covers(r, c))
                    {
                        continue;
                    }

                    double cx = (c + 0.5) * cellW;
                    double cy = (r + 0.5) * cellH;

                    // Hysteresis deadzone so swaps feel deliberate and never jitter
                    if (Math.Abs(dragCenterX - cx) <= tolX &&
                        Math.Abs(dragCenterY - cy) <= tolY)
                    {
                        double distSq = (dragCenterX - cx) * (dragCenterX - cx) + (dragCenterY - cy) * (dragCenterY - cy);
                        if (distSq < bestDistSq)
                        {
                            bestDistSq = distSq;
                            targetRow = r;
                            targetCol = c;
                        }
                    }
                }
            }

            if (targetRow < 0 || targetCol < 0)
            {
                return;
            }

            if (!CornerButtonLayoutEngine.TryMoveOrSwap(_currentLayout, _activeSlot.Id, targetRow, targetCol, _gridRows, _gridCols, out var nextLayout))
            {
                return;
            }

            CornerButtonLayoutItem? newDragItem = nextLayout.FirstOrDefault(x => string.Equals(x.Id, _activeSlot.Id, StringComparison.Ordinal));
            if (newDragItem == null)
            {
                return;
            }

            Rect newDragRect = GetItemGridRect(newDragItem);
            double shiftX = (newDragRect.X + newDragRect.Width * 0.5) - (dragRect.X + dragRect.Width * 0.5);
            double shiftY = (newDragRect.Y + newDragRect.Height * 0.5) - (dragRect.Y + dragRect.Height * 0.5);

            // Apply FLIP animation to all displaced siblings, while keeping dragged slot glued under cursor
            ApplyLayout(nextLayout, animate: true, skipFlipId: _activeSlot.Id);

            _dragOriginOffset = new Point(_dragOriginOffset.X - shiftX, _dragOriginOffset.Y - shiftY);
            _activeSlot.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            _activeSlot.Translate.BeginAnimation(TranslateTransform.YProperty, null);
            _activeSlot.Translate.X = currentTx - shiftX;
            _activeSlot.Translate.Y = currentTy - shiftY;

            _lastSwapTickMs = nowMs;
            PersistCurrentLayout();
        }

        private void StartButtonGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_interactionMode == EditInteractionMode.None)
            {
                return;
            }

            FinishBarInteraction();
            e.Handled = true;
        }

        private void StartButtonGrid_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_interactionMode == EditInteractionMode.DraggingOnBar || _interactionMode == EditInteractionMode.ResizingEdge)
            {
                FinishBarInteraction();
            }
        }

        private void FinishBarInteraction()
        {
            EditInteractionMode mode = _interactionMode;
            CornerSlotInfo? slot = _activeSlot;
            bool wasDragging = _dragThresholdPassed;
            bool dropOnShelf = _isDraggingOverShelf;

            _interactionMode = EditInteractionMode.None;
            _activeSlot = null;
            _dragThresholdPassed = false;
            _isDraggingOverShelf = false;
            _activeResizeEdge = CornerResizeEdge.None;
            _dragWatchdogTimer?.Stop();

            if (StartButtonGrid.IsMouseCaptured)
            {
                StartButtonGrid.ReleaseMouseCapture();
            }

            HideDragGhost();
            HideResizeAdorners();
            UpdateShelfDropWellVisual(highlightRemove: false, blocked: false);
            StartButtonGrid.Cursor = Settings.Instance.EditMode ? Cursors.SizeAll : null;

            if (slot == null)
            {
                return;
            }

            if (mode == EditInteractionMode.ResizingEdge)
            {
                Panel.SetZIndex(slot.Container, 0);
                if (Settings.Instance.EditMode && slot.Container.Visibility == Visibility.Visible)
                {
                    StartPulseAnimation(slot);
                }
                Host?.ScheduleBackdropHighlightsUpdate();
                return;
            }

            slot.Container.Opacity = 1.0;

            if (mode == EditInteractionMode.DraggingOnBar && wasDragging && dropOnShelf)
            {
                if (CornerButtonLayoutEngine.TryRemoveToShelf(_currentLayout, slot.Id, out var nextLayout))
                {
                    ApplyLayout(nextLayout, animate: true);
                    PersistCurrentLayout();
                    RebuildShelfItems(animateAddedId: slot.Id);
                    return;
                }
            }

            if (wasDragging)
            {
                var dropEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                TimeSpan dropDuration = TimeSpan.FromMilliseconds(180);

                var animX = new DoubleAnimation(slot.Translate.X, 0.0, dropDuration) { EasingFunction = dropEase };
                var animY = new DoubleAnimation(slot.Translate.Y, 0.0, dropDuration) { EasingFunction = dropEase };
                animX.Completed += (_, _) =>
                {
                    if (_activeSlot != slot)
                    {
                        Panel.SetZIndex(slot.Container, 0);
                        if (Settings.Instance.EditMode && slot.Container.Visibility == Visibility.Visible)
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

                PersistCurrentLayout();
            }
            else
            {
                Panel.SetZIndex(slot.Container, 0);
                if (Settings.Instance.EditMode && slot.Container.Visibility == Visibility.Visible)
                {
                    StartPulseAnimation(slot);
                }
            }
        }

        #region Drag From Shelf Window -> Taskbar

        private Border? HitTestShelfTile(DependencyObject? source)
        {
            if (_shelfWindow == null)
            {
                return null;
            }

            DependencyObject? current = source;
            while (current != null && current != _shelfWindow.DropSurface)
            {
                if (current is Border b && b.Tag is string id && _slotsById.ContainsKey(id))
                {
                    return b;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void ShelfRootBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!Settings.Instance.EditMode || _shelfWindow == null)
            {
                return;
            }

            Border? tile = HitTestShelfTile(e.OriginalSource as DependencyObject);
            if (tile == null || tile.Tag is not string id)
            {
                return;
            }

            _interactionMode = EditInteractionMode.DraggingFromShelf;
            _shelfDragId = id;
            _shelfDragSourceTile = tile;
            _dragThresholdPassed = false;
            _shelfDragStartScreen = GetCursorScreenPixels();
            _preShelfDragLayout = _currentLayout.Select(x => x.Clone()).ToList();
            _lastShelfHoverCell = null;

            _shelfWindow.DropSurface.CaptureMouse();
            _dragWatchdogTimer.Start();
            e.Handled = true;
        }

        private void ShelfRootBorder_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_interactionMode != EditInteractionMode.DraggingFromShelf || _shelfDragId == null || _preShelfDragLayout == null)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed || !IsLeftMouseButtonPhysicallyDown())
            {
                FinishShelfDrag(commit: true);
                return;
            }

            Point cursorScreenPx = GetCursorScreenPixels();
            if (!_dragThresholdPassed)
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double dx = (cursorScreenPx.X - _shelfDragStartScreen.X) / dpi.DpiScaleX;
                double dy = (cursorScreenPx.Y - _shelfDragStartScreen.Y) / dpi.DpiScaleY;
                if (Math.Abs(dx) < DragStartDeadzoneDip && Math.Abs(dy) < DragStartDeadzoneDip)
                {
                    return;
                }

                _dragThresholdPassed = true;
                if (_shelfDragSourceTile != null)
                {
                    _shelfDragSourceTile.Opacity = 0.28;
                }
            }

            ShowAndMoveDragGhost(_shelfDragId, cursorScreenPx);

            if (TryGetGridCellUnderScreenPoint(cursorScreenPx, marginDip: 12.0, out int targetRow, out int targetCol))
            {
                if (_lastShelfHoverCell == null || _lastShelfHoverCell.Value.Row != targetRow || _lastShelfHoverCell.Value.Col != targetCol)
                {
                    _lastShelfHoverCell = (targetRow, targetCol);

                    if (CornerButtonLayoutEngine.TryDropFromShelf(_preShelfDragLayout, _shelfDragId, targetRow, targetCol, _gridRows, _gridCols, out var previewLayout))
                    {
                        // Show live auto-shrink/reflow of existing buttons while reserving (targetRow, targetCol) for the glowing drop preview
                        ApplyLayout(previewLayout, animate: true, hideId: _shelfDragId, commitToCurrent: false);
                        ShowDropPreviewAt(targetRow, targetCol);
                    }
                }
            }
            else if (_lastShelfHoverCell != null)
            {
                _lastShelfHoverCell = null;
                HideDropPreview();
                ApplyLayout(_preShelfDragLayout, animate: true, commitToCurrent: false);
            }

            e.Handled = true;
        }

        private void ShelfRootBorder_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_interactionMode != EditInteractionMode.DraggingFromShelf)
            {
                return;
            }

            FinishShelfDrag(commit: true);
            e.Handled = true;
        }

        private void ShelfRootBorder_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_interactionMode == EditInteractionMode.DraggingFromShelf)
            {
                // If capture ended because the user released the mouse button over a valid cell, commit the drop
                bool shouldCommit = !IsLeftMouseButtonPhysicallyDown() && _lastShelfHoverCell.HasValue;
                FinishShelfDrag(commit: shouldCommit);
            }
        }

        private void FinishShelfDrag(bool commit)
        {
            string? dragId = _shelfDragId;
            Border? sourceTile = _shelfDragSourceTile;
            List<CornerButtonLayoutItem>? preLayout = _preShelfDragLayout;
            (int Row, int Col)? hoverCell = _lastShelfHoverCell;
            bool wasDragging = _dragThresholdPassed;

            _interactionMode = EditInteractionMode.None;
            _shelfDragId = null;
            _shelfDragSourceTile = null;
            _preShelfDragLayout = null;
            _lastShelfHoverCell = null;
            _dragThresholdPassed = false;
            _dragWatchdogTimer?.Stop();

            if (_shelfWindow != null && _shelfWindow.DropSurface.IsMouseCaptured)
            {
                _shelfWindow.DropSurface.ReleaseMouseCapture();
            }

            HideDragGhost();
            HideDropPreview();

            if (sourceTile != null)
            {
                sourceTile.Opacity = 1.0;
            }

            if (commit && wasDragging && dragId != null && preLayout != null && hoverCell.HasValue &&
                CornerButtonLayoutEngine.TryDropFromShelf(preLayout, dragId, hoverCell.Value.Row, hoverCell.Value.Col, _gridRows, _gridCols, out var finalLayout))
            {
                ApplyLayout(finalLayout, animate: true, popInId: dragId, commitToCurrent: true);
                PersistCurrentLayout();
                RebuildShelfItems();
                return;
            }

            if (preLayout != null)
            {
                ApplyLayout(preLayout, animate: true, commitToCurrent: true);
            }
        }

        #endregion

        #region Drop Preview, Drag Ghost & Hit Testing Helpers

        private void ShowDropPreviewAt(int row, int col)
        {
            bool wasVisible = DropPreviewBorder.Visibility == Visibility.Visible;
            Rect oldRect = Rect.Empty;
            if (wasVisible && DropPreviewBorder.ActualWidth > 1 && DropPreviewBorder.ActualHeight > 1)
            {
                try
                {
                    oldRect = DropPreviewBorder.TransformToAncestor(StartButtonGrid)
                        .TransformBounds(new Rect(0, 0, DropPreviewBorder.ActualWidth, DropPreviewBorder.ActualHeight));
                }
                catch
                { }
            }

            DropPreviewTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            DropPreviewTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            DropPreviewTranslate.X = 0;
            DropPreviewTranslate.Y = 0;

            Grid.SetRow(DropPreviewBorder, row);
            Grid.SetColumn(DropPreviewBorder, col);
            Grid.SetRowSpan(DropPreviewBorder, 1);
            Grid.SetColumnSpan(DropPreviewBorder, 1);
            DropPreviewBorder.Visibility = Visibility.Visible;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            if (!wasVisible)
            {
                var scaleAnim = new DoubleAnimation(0.84, 1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease };
                DropPreviewScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                DropPreviewScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
            else if (!oldRect.IsEmpty)
            {
                StartButtonGrid.UpdateLayout();
                try
                {
                    Rect newRect = DropPreviewBorder.TransformToAncestor(StartButtonGrid)
                        .TransformBounds(new Rect(0, 0, DropPreviewBorder.ActualWidth, DropPreviewBorder.ActualHeight));
                    double dx = (oldRect.X + oldRect.Width * 0.5) - (newRect.X + newRect.Width * 0.5);
                    double dy = (oldRect.Y + oldRect.Height * 0.5) - (newRect.Y + newRect.Height * 0.5);
                    if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
                    {
                        TimeSpan slideDur = TimeSpan.FromMilliseconds(150);
                        DropPreviewTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0.0, slideDur) { EasingFunction = ease });
                        DropPreviewTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0.0, slideDur) { EasingFunction = ease });
                    }
                }
                catch
                { }
            }
        }

        private void HideDropPreview()
        {
            DropPreviewTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            DropPreviewTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            DropPreviewTranslate.X = 0;
            DropPreviewTranslate.Y = 0;
            DropPreviewBorder.Visibility = Visibility.Collapsed;
        }

        private void ShowAndMoveDragGhost(string id, Point cursorScreenPx)
        {
            if (!_slotsById.TryGetValue(id, out CornerSlotInfo? slot))
            {
                return;
            }

            if (_dragGhostWindow == null)
            {
                _dragGhostWindow = new CornerDragGhostWindow();
                if (Host != null)
                {
                    try { _dragGhostWindow.Owner = Host; } catch { }
                }
                _dragGhostWindow.ApplyTheme(IsDarkThemeActive());
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double xDip = cursorScreenPx.X / (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0);
            double yDip = cursorScreenPx.Y / (dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
            _dragGhostWindow.ShowAt(id, slot.IconStyleKey, xDip, yDip);
        }

        private void HideDragGhost()
        {
            _dragGhostWindow?.HideGhost();
        }

        private bool IsScreenPointOverShelfDropZone(Point screenPx, double paddingDip)
        {
            if (_shelfWindow == null || !_shelfWindow.IsVisible)
            {
                return false;
            }

            Border surface = _shelfWindow.DropSurface;
            if (surface.ActualWidth <= 0 || surface.ActualHeight <= 0)
            {
                return false;
            }

            try
            {
                Point local = surface.PointFromScreen(screenPx);
                return local.X >= -paddingDip &&
                       local.X <= surface.ActualWidth + paddingDip &&
                       local.Y >= -paddingDip &&
                       local.Y <= surface.ActualHeight + paddingDip;
            }
            catch
            {
                return false;
            }
        }

        private bool TryGetGridCellUnderScreenPoint(Point screenPx, double marginDip, out int row, out int col)
        {
            row = -1;
            col = -1;

            if (StartButtonGrid.ActualWidth <= 0 || StartButtonGrid.ActualHeight <= 0)
            {
                return false;
            }

            Point local;
            try
            {
                local = StartButtonGrid.PointFromScreen(screenPx);
            }
            catch
            {
                return false;
            }

            if (local.X < -marginDip || local.X > StartButtonGrid.ActualWidth + marginDip ||
                local.Y < -marginDip || local.Y > StartButtonGrid.ActualHeight + marginDip)
            {
                return false;
            }

            var (cellW, cellH) = GetGridCellMetrics();
            col = Math.Clamp((int)Math.Floor(local.X / cellW), 0, _gridCols - 1);
            row = Math.Clamp((int)Math.Floor(local.Y / cellH), 0, _gridRows - 1);
            return true;
        }

        private static Point GetCursorScreenPixels()
        {
            if (GetCursorPos(out POINT pt))
            {
                return new Point(pt.X, pt.Y);
            }
            return new Point(0, 0);
        }

        private void CancelAllEditInteractions(bool snapImmediately)
        {
            CornerSlotInfo? slot = _activeSlot;
            List<CornerButtonLayoutItem>? preLayout = _preShelfDragLayout;

            _interactionMode = EditInteractionMode.None;
            _activeSlot = null;
            _dragThresholdPassed = false;
            _isDraggingOverShelf = false;
            _activeResizeEdge = CornerResizeEdge.None;
            _shelfDragId = null;
            _lastShelfHoverCell = null;
            _preShelfDragLayout = null;
            _dragWatchdogTimer?.Stop();

            if (_shelfDragSourceTile != null)
            {
                _shelfDragSourceTile.Opacity = 1.0;
                _shelfDragSourceTile = null;
            }

            if (StartButtonGrid.IsMouseCaptured)
            {
                StartButtonGrid.ReleaseMouseCapture();
            }

            if (_shelfWindow != null && _shelfWindow.DropSurface.IsMouseCaptured)
            {
                _shelfWindow.DropSurface.ReleaseMouseCapture();
            }

            HideDragGhost();
            HideDropPreview();
            HideResizeAdorners();
            UpdateShelfDropWellVisual(highlightRemove: false, blocked: false);

            if (preLayout != null)
            {
                ApplyLayout(preLayout, animate: false, commitToCurrent: true);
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

        #endregion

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
            _isLoaded = true;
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
            ApplyShelfThemeColors();
            UpdateCornerButtonLayout(resetCustomLayout: false, animate: false);
            UpdateEditModeVisuals();

            IsVisibleChanged += StartButton_IsVisibleChanged;
            LayoutUpdated += StartButton_LayoutUpdated;

            if (Host != null)
            {
                Host.PropertyChanged += Taskbar_PropertyChanged;
                Host.LocationChanged += Host_LocationOrSizeChanged;
                Host.SizeChanged += Host_LocationOrSizeChanged;
            }
        }

        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            CancelAllEditInteractions(snapImmediately: true);
            CloseShelfAndGhostWindows();

            foreach (var slot in _slotsById.Values)
            {
                StopPulseAnimation(slot);
            }

            StartMenuMonitor.StartMenuVisibilityChanged -= AppVisibilityHelper_StartMenuVisibilityChanged;

            if (Host != null)
            {
                Host.PropertyChanged -= Taskbar_PropertyChanged;
                Host.LocationChanged -= Host_LocationOrSizeChanged;
                Host.SizeChanged -= Host_LocationOrSizeChanged;
            }

            Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
            dragHandler?.Dispose();

            hideFloatingStart();
        }

        private void Host_LocationOrSizeChanged(object? sender, EventArgs e)
        {
            RepositionShelfPopup();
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
            if (!IsVisible)
            {
                HideShelfPopup(immediate: true);
            }
            else if (Settings.Instance.EditMode && ShouldHostShelfPopup())
            {
                ShowShelfPopup();
            }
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
                    if (Settings.Instance.EditMode && ShouldHostShelfPopup())
                    {
                        ShowShelfPopup();
                    }
                }
                else
                {
                    hideFloatingStart();
                    HideShelfPopup(immediate: true);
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

            return new NativeMethods.Rect
            {
                Top = Convert.ToInt32(buttonPosPixels.Y),
                Left = Convert.ToInt32(buttonPosPixels.X),
                Bottom = Convert.ToInt32(buttonSizePixels.Y),
                Right = Convert.ToInt32(buttonSizePixels.X)
            };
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

        #region Win32 SendInput, Cursor & Custom Task View Providers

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
        private struct POINT
        {
            public int X;
            public int Y;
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

        private const int VK_LBUTTON = 0x01;

        private static bool IsLeftMouseButtonPhysicallyDown()
        {
            return (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        #endregion
    }
}
