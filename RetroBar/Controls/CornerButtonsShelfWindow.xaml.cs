#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using ManagedShell.Interop;

namespace RetroBar.Controls
{
    public partial class CornerButtonsShelfWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        public event Action? ResetRequested;
        public event Action? DoneRequested;
        public event Action? CardSizeChanged;
        public event MouseButtonEventHandler? SurfacePreviewMouseLeftButtonDown;
        public event MouseEventHandler? SurfacePreviewMouseMove;
        public event MouseButtonEventHandler? SurfacePreviewMouseLeftButtonUp;
        public event MouseEventHandler? SurfaceLostMouseCapture;

        public Border DropSurface => ShelfRootBorder;
        public WrapPanel ItemsPanel => ShelfItemsPanel;
        public Thickness WrapperMargin => ShelfWrapper.Margin;

        public CornerButtonsShelfWindow()
        {
            InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyNonActivatingToolWindowStyle(this, clickThrough: false);
        }

        public void EnsureTopmost()
        {
            if (PresentationSource.FromVisual(this) is HwndSource src && src.Handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    src.Handle,
                    (IntPtr)NativeMethods.WindowZOrder.HWND_TOPMOST,
                    0, 0, 0, 0,
                    (int)(NativeMethods.SetWindowPosFlags.SWP_NOMOVE |
                          NativeMethods.SetWindowPosFlags.SWP_NOSIZE |
                          NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE));
            }
        }

        private int _lastDropWellState = -1;
        private bool _lastDropWellDark = true;
        private int _lastDropWellItemCount = -1;

        private static readonly SolidColorBrush s_darkBg = FreezeBrush(Color.FromArgb(0xFA, 0x1E, 0x1E, 0x1E));
        private static readonly SolidColorBrush s_lightBg = FreezeBrush(Color.FromArgb(0xFA, 0xF6, 0xF6, 0xF6));
        private static readonly SolidColorBrush s_darkBorder = FreezeBrush(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush s_lightBorder = FreezeBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        private static readonly SolidColorBrush s_darkTitle = FreezeBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush s_lightTitle = FreezeBrush(Color.FromArgb(0xEB, 0x18, 0x18, 0x18));
        private static readonly SolidColorBrush s_darkHint = FreezeBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush s_lightHint = FreezeBrush(Color.FromArgb(0x98, 0x18, 0x18, 0x18));
        private static readonly SolidColorBrush s_darkWellBg = FreezeBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush s_lightWellBg = FreezeBrush(Color.FromArgb(0x0D, 0x00, 0x00, 0x00));
        private static readonly SolidColorBrush s_darkWellBorder = FreezeBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush s_lightWellBorder = FreezeBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00));
        private static readonly SolidColorBrush s_removeWellBg = FreezeBrush(Color.FromArgb(0x32, 0x60, 0xCD, 0xFF));
        private static readonly SolidColorBrush s_removeWellBorder = FreezeBrush(Color.FromArgb(0xD8, 0x60, 0xCD, 0xFF));
        private static readonly SolidColorBrush s_blockedWellBg = FreezeBrush(Color.FromArgb(0x2E, 0xFF, 0x99, 0x33));
        private static readonly SolidColorBrush s_blockedWellBorder = FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0x99, 0x33));

        private static SolidColorBrush FreezeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public void ApplyTheme(bool dark)
        {
            ShelfRootBorder.Background = dark ? s_darkBg : s_lightBg;
            ShelfRootBorder.BorderBrush = dark ? s_darkBorder : s_lightBorder;
            ShelfTitleText.Foreground = dark ? s_darkTitle : s_lightTitle;
            ShelfHintText.Foreground = dark ? s_darkHint : s_lightHint;
            _lastDropWellState = -1;
            SetDropWellState(dark, highlightRemove: false, blocked: false);
        }

        public void SetDropWellState(bool dark, bool highlightRemove, bool blocked)
        {
            int state = blocked ? 2 : (highlightRemove ? 1 : 0);
            int itemCount = ShelfItemsPanel.Children.Count;
            if (state == _lastDropWellState && dark == _lastDropWellDark && itemCount == _lastDropWellItemCount)
            {
                return;
            }

            _lastDropWellState = state;
            _lastDropWellDark = dark;
            _lastDropWellItemCount = itemCount;

            if (blocked)
            {
                ShelfDropWell.Background = s_blockedWellBg;
                ShelfDropWell.BorderBrush = s_blockedWellBorder;
                ShelfHintText.Text = Application.Current?.TryFindResource("corner_shelf_keep_one") as string ?? "Keep at least one button";
                ShelfHintText.Visibility = Visibility.Visible;
                ShelfItemsPanel.Opacity = 0.25;
                return;
            }

            if (highlightRemove)
            {
                ShelfDropWell.Background = s_removeWellBg;
                ShelfDropWell.BorderBrush = s_removeWellBorder;
                ShelfHintText.Text = Application.Current?.TryFindResource("corner_shelf_drop_remove") as string ?? "Drop to remove";
                ShelfHintText.Visibility = Visibility.Visible;
                ShelfItemsPanel.Opacity = 0.25;
                return;
            }

            ShelfDropWell.Background = dark ? s_darkWellBg : s_lightWellBg;
            ShelfDropWell.BorderBrush = dark ? s_darkWellBorder : s_lightWellBorder;
            ShelfHintText.Text = Application.Current?.TryFindResource("corner_shelf_empty_hint") as string ?? "Drag a button here to remove, or drag edges to resize";
            ShelfItemsPanel.Opacity = 1.0;
            ShelfHintText.Visibility = itemCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public void AnimateIn(double startOffsetY)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            TimeSpan dur = TimeSpan.FromMilliseconds(180);

            ShelfRootBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
            ShelfTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startOffsetY, 0.0, dur) { EasingFunction = ease });
            ShelfScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
            ShelfScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
        }

        public void AnimateOut(double endOffsetY, Action onCompleted)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            TimeSpan dur = TimeSpan.FromMilliseconds(130);

            var fadeOut = new DoubleAnimation(ShelfRootBorder.Opacity, 0.0, dur) { EasingFunction = ease };
            fadeOut.Completed += (_, _) => onCompleted();
            ShelfRootBorder.BeginAnimation(OpacityProperty, fadeOut);
            ShelfTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, endOffsetY, dur) { EasingFunction = ease });
        }

        public void SnapVisible()
        {
            ShelfRootBorder.BeginAnimation(OpacityProperty, null);
            ShelfRootBorder.Opacity = 1.0;
            ShelfTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ShelfTranslate.Y = 0.0;
            ShelfScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ShelfScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ShelfScale.ScaleX = 1.0;
            ShelfScale.ScaleY = 1.0;
        }

        public Size MeasureCardSize()
        {
            if (ShelfRootBorder.ActualWidth > 1 && ShelfRootBorder.ActualHeight > 1)
            {
                return new Size(ShelfRootBorder.ActualWidth, ShelfRootBorder.ActualHeight);
            }

            ShelfRootBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return new Size(
                Math.Max(ShelfRootBorder.DesiredSize.Width, ShelfRootBorder.MinWidth),
                Math.Max(ShelfRootBorder.DesiredSize.Height, 96.0));
        }

        private void ShelfRootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            CardSizeChanged?.Invoke();
        }

        private void ShelfResetButton_Click(object sender, RoutedEventArgs e)
        {
            ResetRequested?.Invoke();
        }

        private void ShelfDoneButton_Click(object sender, RoutedEventArgs e)
        {
            DoneRequested?.Invoke();
        }

        private void ShelfRootBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            SurfacePreviewMouseLeftButtonDown?.Invoke(sender, e);
        }

        private void ShelfRootBorder_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            SurfacePreviewMouseMove?.Invoke(sender, e);
        }

        private void ShelfRootBorder_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            SurfacePreviewMouseLeftButtonUp?.Invoke(sender, e);
        }

        private void ShelfRootBorder_LostMouseCapture(object sender, MouseEventArgs e)
        {
            SurfaceLostMouseCapture?.Invoke(sender, e);
        }

        internal static void ApplyNonActivatingToolWindowStyle(Window window, bool clickThrough)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            const int WS_EX_TRANSPARENT = 0x00000020;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (clickThrough)
            {
                exStyle |= WS_EX_TRANSPARENT;
            }
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    }

    /// <summary>
    /// Truly click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW) floating drag ghost window.
    /// Never intercepts pointer events or interferes with mouse capture across the taskbar and shelf.
    /// </summary>
    internal sealed class CornerDragGhostWindow : Window
    {
        private readonly Border _card;
        private readonly ContentControl _content;
        private readonly ScaleTransform _scale;
        private const double CardSize = 44.0;
        private const double WrapperPad = 12.0;

        public string? CurrentId { get; private set; }

        public CornerDragGhostWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            IsHitTestVisible = false;

            _scale = new ScaleTransform(1.0, 1.0);
            _content = new ContentControl
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            _card = new Border
            {
                Width = CardSize,
                Height = CardSize,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1.25),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0x60, 0xCD, 0xFF)),
                Background = new SolidColorBrush(Color.FromArgb(0xF8, 0x22, 0x22, 0x22)),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _scale,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 10,
                    ShadowDepth = 2,
                    Opacity = 0.45,
                    Color = Colors.Black,
                },
                Child = _content,
            };

            var wrapper = new Grid
            {
                Background = Brushes.Transparent,
                Margin = new Thickness(WrapperPad),
            };
            wrapper.Children.Add(_card);
            Content = wrapper;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            CornerButtonsShelfWindow.ApplyNonActivatingToolWindowStyle(this, clickThrough: true);
        }

        private static readonly SolidColorBrush s_ghostDarkBg = FreezeGhostBrush(Color.FromArgb(0xF8, 0x22, 0x22, 0x22));
        private static readonly SolidColorBrush s_ghostLightBg = FreezeGhostBrush(Color.FromArgb(0xF8, 0xF6, 0xF6, 0xF6));

        private static SolidColorBrush FreezeGhostBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public void ApplyTheme(bool dark)
        {
            _card.Background = dark ? s_ghostDarkBg : s_ghostLightBg;
        }

        public void ShowAt(string id, string iconStyleKey, double screenXDip, double screenYDip)
        {
            bool changed = !string.Equals(CurrentId, id, StringComparison.Ordinal) || !IsVisible;
            if (changed)
            {
                CurrentId = id;
                var icon = new Image
                {
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                icon.SetResourceReference(StyleProperty, iconStyleKey);
                icon.Margin = new Thickness(0);
                _content.Content = icon;
            }

            double half = CardSize * 0.5 + WrapperPad;
            Left = screenXDip - half;
            Top = screenYDip - half;

            if (!IsVisible)
            {
                Show();
                EnsureTopmost();
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var pop = new DoubleAnimation(0.85, 1.05, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease };
                _scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            }
        }

        public void HideGhost()
        {
            if (IsVisible)
            {
                Hide();
            }
            CurrentId = null;
            _content.Content = null;
        }

        private void EnsureTopmost()
        {
            if (PresentationSource.FromVisual(this) is HwndSource src && src.Handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    src.Handle,
                    (IntPtr)NativeMethods.WindowZOrder.HWND_TOPMOST,
                    0, 0, 0, 0,
                    (int)(NativeMethods.SetWindowPosFlags.SWP_NOMOVE |
                          NativeMethods.SetWindowPosFlags.SWP_NOSIZE |
                          NativeMethods.SetWindowPosFlags.SWP_NOACTIVATE));
            }
        }
    }
}
