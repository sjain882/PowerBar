using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using ManagedShell.AppBar;
using ManagedShell.Common.Logging;
using ManagedShell.Interop;
using Microsoft.Win32;
#if NET10_0_OR_GREATER
using Windows.Foundation;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
#endif

namespace RetroBar.Utilities
{
    internal enum ResolvedBackdropMaterial
    {
        None,
        Acrylic,
        Mica,
        MicaAlt
    }

    internal readonly struct BackdropHighlightSlice : IEquatable<BackdropHighlightSlice>
    {
        public float StartPx { get; }
        public float LengthPx { get; }
        public Color Color { get; }

        public BackdropHighlightSlice(float startPx, float lengthPx, Color color)
        {
            StartPx = startPx;
            LengthPx = lengthPx;
            Color = color;
        }

        public bool Equals(BackdropHighlightSlice other)
        {
            return Math.Abs(StartPx - other.StartPx) < 0.25f &&
                   Math.Abs(LengthPx - other.LengthPx) < 0.25f &&
                   Color == other.Color;
        }

        public override bool Equals(object obj) => obj is BackdropHighlightSlice other && Equals(other);
        public override int GetHashCode() => HashCode.Combine((int)MathF.Round(StartPx), (int)MathF.Round(LengthPx), Color);
    }

    internal sealed class TaskbarBackdropWindow : IDisposable
    {
        private const string WindowClassName = "PowerBarBackdropWindow";

        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_HIDEWINDOW = 0x0080;

        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new(-2);

        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int MA_NOACTIVATE = 3;

        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private const int DWMWA_USE_HOSTBACKDROPBRUSH = 17;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_DONOTROUND = 1;
        private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

        private const uint SPI_GETHIGHCONTRAST = 0x0042;
        private const uint HCF_HIGHCONTRASTON = 0x00000001;

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private static readonly WndProcDelegate s_wndProc = BackdropWndProc;
        private static bool s_classRegistered;

        private readonly IntPtr _ownerTaskbarHwnd;
        private IntPtr _hwnd;
        private bool _usesComposition;
        private bool _disposed;

        private bool _hasAppliedState;
        private ResolvedBackdropMaterial _lastMaterial;
        private Color _lastThemeColor;
        private int _lastTintSetting;
        private bool _lastAccurateWin11Colors;
        private bool _lastEffectsEnabled;
        private bool _lastSoftEdgeEnabled;

        private AppBarEdge _currentEdge = AppBarEdge.Bottom;
        private double _currentDpiScale = 1.0;
        private bool _currentHasMaximizedWindow;

#if NET10_0_OR_GREATER
        private static IntPtr s_dispatcherQueueController;
        private static Compositor s_compositor;
        private static bool s_compositionFailed;

        private DesktopWindowTarget _target;
        private Windows.UI.Composition.ContainerVisual _root;
        private SpriteVisual _blurOverhang;
        private SpriteVisual _fill;
        private Windows.UI.Composition.ContainerVisual _highlightsContainer;
        private CompositionBrush _currentBrush;
        private CompositionBrush _currentBackdropBrush;
        private CompositionMaskBrush _maskBrush;
        private CompositionLinearGradientBrush _fadeGradientBrush;
        private readonly List<CompositionColorGradientStop> _fadeStops = new();
        private CompositionMaskBrush _blurMaskBrush;
        private CompositionBrush _blurEffectBrush;
        private CompositionBrush _blurHostBackdropBrush;
        private CompositionLinearGradientBrush _blurGradientBrush;
        private readonly List<CompositionColorGradientStop> _blurStops = new();
        private CompositionLinearGradientBrush _highlightFadeGradientBrush;
        private readonly List<CompositionColorGradientStop> _highlightFadeStops = new();
        private readonly List<HighlightVisualSlot> _highlightSlots = new();
        private readonly List<BackdropHighlightSlice> _cachedHighlightSlices = new();
        private bool _highlightsDirty;
        private float _lastBlurSigma = -1f;

        private const int MaxHighlightSlices = 24;

        private sealed class HighlightVisualSlot : IDisposable
        {
            public SpriteVisual Visual { get; }
            public CompositionColorBrush ColorBrush { get; }
            public CompositionMaskBrush MaskBrush { get; }

            public HighlightVisualSlot(Compositor compositor)
            {
                ColorBrush = compositor.CreateColorBrush();
                MaskBrush = compositor.CreateMaskBrush();
                MaskBrush.Source = ColorBrush;
                Visual = compositor.CreateSpriteVisual();
                Visual.Brush = MaskBrush;
                Visual.IsVisible = false;
            }

            public void Dispose()
            {
                try { Visual.IsVisible = false; } catch { }
                try { Visual.Brush = null; } catch { }
                try { MaskBrush.Source = null; } catch { }
                try { MaskBrush.Mask = null; } catch { }
                try { MaskBrush.Dispose(); } catch { }
                try { ColorBrush.Dispose(); } catch { }
                try { Visual.Dispose(); } catch { }
            }
        }

        private bool _hasAppliedFadeState;
        private int _lastAppliedWindowOverhangPx = -1;
        private int _lastAppliedOverhangPx = -1;
        private float _lastAppliedExactFadePx = -1f;
        private int _lastAppliedHighlightOverhangPx = -1;
        private float _lastAppliedExactHighlightPx = -1f;
        private SoftEdgeCrossfadeModeOption _lastAppliedFadeMode;
        private int _lastAppliedTotalExtent = -1;
        private AppBarEdge _lastAppliedEdge = AppBarEdge.Bottom;
        private bool _lastAppliedOverhangOnly;
        private Color _lastAppliedOverhangColor;
        private bool _lastAppliedEffectsEnabled;
        private bool _lastAppliedHighlightsEnabled;
#endif

        public bool IsActive => !_disposed && _hwnd != IntPtr.Zero && IsCompanionWindowNeeded();

        public static bool IsWindows11OrGreater => Environment.OSVersion.Version.Build >= 22000;
        public static bool IsWindows11_22H2OrGreater => Environment.OSVersion.Version.Build >= 22621;
        public static bool SupportsCompositionSoftEdge =>
#if NET10_0_OR_GREATER
            IsWindows11OrGreater;
#else
            false;
#endif

        public static ResolvedBackdropMaterial ResolveMaterial(TaskbarBackdropMaterialOption option)
        {
            return option switch
            {
                TaskbarBackdropMaterialOption.None => ResolvedBackdropMaterial.None,
                TaskbarBackdropMaterialOption.Auto => IsWindows11OrGreater ? ResolvedBackdropMaterial.Mica : ResolvedBackdropMaterial.Acrylic,
                TaskbarBackdropMaterialOption.Acrylic => ResolvedBackdropMaterial.Acrylic,
                TaskbarBackdropMaterialOption.Mica => IsWindows11OrGreater ? ResolvedBackdropMaterial.Mica : ResolvedBackdropMaterial.Acrylic,
                TaskbarBackdropMaterialOption.MicaAlt => IsWindows11_22H2OrGreater
                    ? ResolvedBackdropMaterial.MicaAlt
                    : (IsWindows11OrGreater ? ResolvedBackdropMaterial.Mica : ResolvedBackdropMaterial.Acrylic),
                _ => ResolvedBackdropMaterial.None,
            };
        }

        public static bool IsBackdropEnabledInSettings()
        {
            return ResolveMaterial(Settings.Instance.BackdropMaterial) != ResolvedBackdropMaterial.None;
        }

        public static bool IsCompanionWindowNeeded()
        {
            return IsBackdropEnabledInSettings() || (Settings.Instance.SoftEdgeCrossfade && SupportsCompositionSoftEdge);
        }

        public TaskbarBackdropWindow(IntPtr ownerTaskbarHwnd, bool visible = true, AppBarEdge edge = AppBarEdge.Bottom, double dpiScale = 1.0, bool hasMaximizedWindow = false)
        {
            _ownerTaskbarHwnd = ownerTaskbarHwnd;
            _currentEdge = edge;
            _currentDpiScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
            _currentHasMaximizedWindow = hasMaximizedWindow;
            RefreshMaterial(visible);
        }

        public void RefreshMaterial(bool visible = true)
        {
            if (_disposed || _ownerTaskbarHwnd == IntPtr.Zero)
            {
                return;
            }

            ResolvedBackdropMaterial material = ResolveMaterial(Settings.Instance.BackdropMaterial);
            bool softEdgeEnabled = Settings.Instance.SoftEdgeCrossfade && SupportsCompositionSoftEdge;
            if (material == ResolvedBackdropMaterial.None && !softEdgeEnabled)
            {
                DestroyBackdropWindow();
                return;
            }

            Color themeColor = GetThemeBaseColor();
            int tintSetting = IsDarkColor(themeColor)
                ? Settings.Instance.BackdropDarkThemeTint
                : Settings.Instance.BackdropLightThemeTint;
            bool useAccurateWin11Colors = Settings.Instance.UseAccurateWin11MicaColors;
            bool effectsEnabled = AreSystemTransparencyEffectsEnabled();

            bool materialStateMatches =
                _hasAppliedState &&
                _hwnd != IntPtr.Zero &&
                _lastMaterial == material &&
                _lastThemeColor == themeColor &&
                _lastTintSetting == tintSetting &&
                _lastAccurateWin11Colors == useAccurateWin11Colors &&
                _lastEffectsEnabled == effectsEnabled;

            if (materialStateMatches && _lastSoftEdgeEnabled == softEdgeEnabled)
            {
                SyncToOwner(visible);
                return;
            }

#if NET10_0_OR_GREATER
            bool canUseComposition = IsWindows11OrGreater && EnsureCompositor();
            if (canUseComposition)
            {
                if (_hwnd != IntPtr.Zero && !_usesComposition)
                {
                    DestroyBackdropWindow();
                    materialStateMatches = false;
                }

                if (EnsureCompositionWindow())
                {
                    if (!materialStateMatches)
                    {
                        if (material != ResolvedBackdropMaterial.None)
                        {
                            ApplyCompositionBrush(material, themeColor, tintSetting, useAccurateWin11Colors, effectsEnabled);
                        }
                        else
                        {
                            ClearMaterialBrushes();
                        }
                    }

                    if (!softEdgeEnabled)
                    {
                        DisposeFadeBrushes();
                    }
                    else if (!effectsEnabled)
                    {
                        ClearBlurEffectBrush();
                    }

                    _hasAppliedFadeState = false;
                    RecordAppliedState(material, themeColor, tintSetting, useAccurateWin11Colors, effectsEnabled, softEdgeEnabled);
                    SyncToOwner(visible);
                    return;
                }
            }
#endif

            if (material == ResolvedBackdropMaterial.None)
            {
                DestroyBackdropWindow();
                return;
            }

            // Windows 10 (or Composition unavailable) fallback: legacy Acrylic accent on companion HWND
            if (_hwnd != IntPtr.Zero && _usesComposition)
            {
                DestroyBackdropWindow();
            }

            if (EnsureLegacyWindow())
            {
                Color effectiveColor = ResolveEffectiveBaseColor(material, themeColor, useAccurateWin11Colors, out _);
                ApplyLegacyAcrylic(effectiveColor, tintSetting, effectsEnabled);
                RecordAppliedState(material, themeColor, tintSetting, useAccurateWin11Colors, effectsEnabled, softEdgeEnabled);
                SyncToOwner(visible);
            }
        }

        private void RecordAppliedState(ResolvedBackdropMaterial material, Color themeColor, int tintSetting, bool useAccurateWin11Colors, bool effectsEnabled, bool softEdgeEnabled)
        {
            _hasAppliedState = true;
            _lastMaterial = material;
            _lastThemeColor = themeColor;
            _lastTintSetting = tintSetting;
            _lastAccurateWin11Colors = useAccurateWin11Colors;
            _lastEffectsEnabled = effectsEnabled;
            _lastSoftEdgeEnabled = softEdgeEnabled;
        }

        public void SyncToOwner(bool visible)
        {
            SyncToOwner(visible, _currentEdge, _currentDpiScale, _currentHasMaximizedWindow);
        }

        public void SyncToOwner(bool visible, AppBarEdge edge, double dpiScale, bool hasMaximizedWindow)
        {
            _currentEdge = edge;
            if (double.IsFinite(dpiScale) && dpiScale > 0)
            {
                _currentDpiScale = dpiScale;
            }
            _currentHasMaximizedWindow = hasMaximizedWindow;

            if (_disposed || _hwnd == IntPtr.Zero || _ownerTaskbarHwnd == IntPtr.Zero)
            {
                return;
            }

            if (!visible || !IsWindow(_ownerTaskbarHwnd) || !IsWindowVisible(_ownerTaskbarHwnd) || !GetWindowRect(_ownerTaskbarHwnd, out RECT rc))
            {
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_HIDEWINDOW);
                return;
            }

            int width = rc.Right - rc.Left;
            int height = rc.Bottom - rc.Top;
            if (width <= 0 || height <= 0)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_HIDEWINDOW);
                return;
            }

            ComputeFadeMetrics(
                out int backdropOverhangPx,
                out float exactBackdropFadePx,
                out int highlightOverhangPx,
                out float exactHighlightFadePx,
                out SoftEdgeCrossfadeModeOption fadeMode);
            int windowOverhangPx = Math.Max(backdropOverhangPx, highlightOverhangPx);
            bool overhangOnly = _lastMaterial == ResolvedBackdropMaterial.None;

            if (overhangOnly && windowOverhangPx <= 0)
            {
#if NET10_0_OR_GREATER
                if (_usesComposition)
                {
                    if (_blurOverhang != null)
                    {
                        try { _blurOverhang.IsVisible = false; } catch { }
                    }
                    if (_highlightsContainer != null)
                    {
                        try { _highlightsContainer.IsVisible = false; } catch { }
                    }
                    _hasAppliedFadeState = false;
                }
#endif
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_HIDEWINDOW);
                return;
            }

            int winX = rc.Left;
            int winY = rc.Top;
            int winW = width;
            int winH = height;

            if (windowOverhangPx > 0)
            {
                if (overhangOnly)
                {
                    switch (_currentEdge)
                    {
                        case AppBarEdge.Bottom:
                            winY = rc.Top - windowOverhangPx;
                            winH = windowOverhangPx;
                            break;
                        case AppBarEdge.Top:
                            winY = rc.Bottom;
                            winH = windowOverhangPx;
                            break;
                        case AppBarEdge.Left:
                            winX = rc.Right;
                            winW = windowOverhangPx;
                            break;
                        case AppBarEdge.Right:
                            winX = rc.Left - windowOverhangPx;
                            winW = windowOverhangPx;
                            break;
                    }
                }
                else
                {
                    switch (_currentEdge)
                    {
                        case AppBarEdge.Bottom:
                            winY = rc.Top - windowOverhangPx;
                            winH = height + windowOverhangPx;
                            break;
                        case AppBarEdge.Top:
                            winH = height + windowOverhangPx;
                            break;
                        case AppBarEdge.Left:
                            winW = width + windowOverhangPx;
                            break;
                        case AppBarEdge.Right:
                            winX = rc.Left - windowOverhangPx;
                            winW = width + windowOverhangPx;
                            break;
                    }
                }
            }

#if NET10_0_OR_GREATER
            if (_usesComposition)
            {
                int totalExtent = (_currentEdge == AppBarEdge.Bottom || _currentEdge == AppBarEdge.Top) ? winH : winW;
                ApplySoftEdgeVisualState(
                    windowOverhangPx,
                    backdropOverhangPx,
                    exactBackdropFadePx,
                    highlightOverhangPx,
                    exactHighlightFadePx,
                    fadeMode,
                    totalExtent,
                    _currentEdge,
                    overhangOnly,
                    _lastThemeColor,
                    _lastEffectsEnabled);
            }
#endif

            SetWindowPos(_hwnd, _ownerTaskbarHwnd, winX, winY, winW, winH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        private void ComputeFadeMetrics(
            out int backdropOverhangPx,
            out float exactBackdropFadePx,
            out int highlightOverhangPx,
            out float exactHighlightFadePx,
            out SoftEdgeCrossfadeModeOption mode)
        {
            mode = Settings.Instance.SoftEdgeCrossfadeMode;
            backdropOverhangPx = 0;
            exactBackdropFadePx = 0f;
            highlightOverhangPx = 0;
            exactHighlightFadePx = 0f;

            if (!_usesComposition || !Settings.Instance.SoftEdgeCrossfade)
            {
                return;
            }

            if (Settings.Instance.SoftEdgeCrossfadeMaximizedOnly && !_currentHasMaximizedWindow)
            {
                return;
            }

            double rawDipSize = Settings.Instance.SoftEdgeCrossfadeSize;
            if (!double.IsFinite(rawDipSize) || rawDipSize <= 0.0)
            {
                return;
            }

            if (mode == SoftEdgeCrossfadeModeOption.SubPixel)
            {
                double dipSize = Math.Clamp(rawDipSize, 0.5, 24.0);
                exactBackdropFadePx = (float)Math.Clamp(dipSize * _currentDpiScale, 0.5, 128.0);
                backdropOverhangPx = Math.Clamp((int)Math.Ceiling(exactBackdropFadePx), 1, 128);
            }
            else
            {
                double dipSize = Math.Clamp(Math.Round(rawDipSize, MidpointRounding.AwayFromZero), 1.0, 24.0);
                backdropOverhangPx = Math.Clamp((int)Math.Round(dipSize * _currentDpiScale), 1, 128);
                exactBackdropFadePx = backdropOverhangPx;
            }

            if (Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang)
            {
                double rawHighlightDip = Settings.Instance.SoftEdgeHighlightFadeSize;
                if (double.IsFinite(rawHighlightDip) && rawHighlightDip > 0.0)
                {
                    double hlDip = Math.Clamp(rawHighlightDip, 0.5, 16.0);
                    exactHighlightFadePx = (float)Math.Clamp(hlDip * _currentDpiScale, 0.5, 128.0);
                    highlightOverhangPx = Math.Clamp((int)Math.Ceiling(exactHighlightFadePx), 1, 128);
                }
            }
        }

        public void UpdateEdgeHighlights(IReadOnlyList<BackdropHighlightSlice> slices)
        {
#if NET10_0_OR_GREATER
            if (_disposed || !_usesComposition || _hwnd == IntPtr.Zero)
            {
                return;
            }

            bool enabled = Settings.Instance.SoftEdgeCrossfade &&
                           Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang;
            int count = (enabled && slices != null) ? Math.Min(slices.Count, MaxHighlightSlices) : 0;

            bool same = count == _cachedHighlightSlices.Count;
            if (same)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!_cachedHighlightSlices[i].Equals(slices[i]))
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (same && !_highlightsDirty)
            {
                return;
            }

            _cachedHighlightSlices.Clear();
            for (int i = 0; i < count; i++)
            {
                _cachedHighlightSlices.Add(slices[i]);
            }

            _highlightsDirty = false;
            ApplyHighlightVisuals();
#endif
        }

        public void Hide()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_HIDEWINDOW);
        }

        public void SetTopmost(bool topmost)
        {
            if (_disposed || _hwnd == IntPtr.Zero || _ownerTaskbarHwnd == IntPtr.Zero)
            {
                return;
            }

            if (!topmost)
            {
                SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(_hwnd, _ownerTaskbarHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            else
            {
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(_hwnd, _ownerTaskbarHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DestroyBackdropWindow();
        }

        public static void ShutdownSharedComposition()
        {
#if NET10_0_OR_GREATER
            try
            {
                s_compositor?.Dispose();
            }
            catch
            { }
            s_compositor = null;

            if (s_dispatcherQueueController != IntPtr.Zero)
            {
                Marshal.Release(s_dispatcherQueueController);
                s_dispatcherQueueController = IntPtr.Zero;
            }
#endif
            if (s_classRegistered)
            {
                UnregisterClassW(WindowClassName, GetModuleHandleW(null));
                s_classRegistered = false;
            }
        }

        private static bool EnsureWindowClass()
        {
            if (s_classRegistered)
            {
                return true;
            }

            WNDCLASSEX wc = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
                hInstance = GetModuleHandleW(null),
                lpszClassName = WindowClassName,
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    ShellLogger.Warning($"TaskbarBackdropWindow: RegisterClassExW failed with error {err}");
                    return false;
                }
            }

            s_classRegistered = true;
            return true;
        }

        private bool EnsureLegacyWindow()
        {
            if (_hwnd != IntPtr.Zero)
            {
                return true;
            }

            if (!EnsureWindowClass())
            {
                return false;
            }

            int exStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST;
            _hwnd = CreateWindowExW(exStyle, WindowClassName, string.Empty, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to create legacy backdrop HWND ({Marshal.GetLastWin32Error()})");
                return false;
            }

            _usesComposition = false;
            ConfigureDwmAttributes(_hwnd, enableHostBackdrop: false);
            return true;
        }

        private void ApplyLegacyAcrylic(Color themeColor, int tintSetting, bool effectsEnabled)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            byte alpha = effectsEnabled
                ? (byte)Math.Clamp(80 + (tintSetting * 155 / 100), 40, 235)
                : (byte)255;

            uint bgr = ((uint)themeColor.B << 16) | ((uint)themeColor.G << 8) | themeColor.R;
            var accent = new NativeMethods.AccentPolicy
            {
                AccentState = effectsEnabled
                    ? NativeMethods.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND
                    : NativeMethods.AccentState.ACCENT_ENABLE_GRADIENT,
                AccentFlags = 2,
                GradientColor = unchecked((int)(((uint)alpha << 24) | bgr)),
            };

            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new NativeMethods.WindowCompositionAttributeData
                {
                    Attribute = NativeMethods.WindowCompositionAttribute.WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr,
                };
                NativeMethods.SetWindowCompositionAttribute(_hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static void ConfigureDwmAttributes(IntPtr hwnd, bool enableHostBackdrop)
        {
            int disableTransitions = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

            if (IsWindows11OrGreater)
            {
                int doNotRound = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref doNotRound, sizeof(int));

                uint noBorder = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));

                if (enableHostBackdrop)
                {
                    int hostBackdrop = 1;
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref hostBackdrop, sizeof(int));
                }
            }
        }

        private void DestroyBackdropWindow()
        {
#if NET10_0_OR_GREATER
            try
            {
                if (_target != null)
                {
                    _target.Root = null;
                    _target.Dispose();
                }
            }
            catch
            { }
            _target = null;

            DisposeFadeBrushes();
            ClearMaterialBrushes();

            try { _highlightsContainer?.Dispose(); } catch { }
            _highlightsContainer = null;

            try { _blurOverhang?.Dispose(); } catch { }
            _blurOverhang = null;

            try { _fill?.Dispose(); } catch { }
            _fill = null;

            try { _root?.Dispose(); } catch { }
            _root = null;
            _hasAppliedFadeState = false;
#endif

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }

            _usesComposition = false;
            _hasAppliedState = false;
        }

        private static Color GetThemeBaseColor()
        {
            if (Application.Current?.TryFindResource("ButtonFace") is SolidColorBrush brush)
            {
                return brush.Color;
            }

            return Color.FromRgb(0x20, 0x20, 0x20);
        }

        private static bool IsDarkColor(Color color)
        {
            return (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) < 128.0;
        }

        private static Color ResolveEffectiveBaseColor(ResolvedBackdropMaterial material, Color themeColor, bool useAccurateWin11Colors, out Color fallbackColor)
        {
            if (!useAccurateWin11Colors)
            {
                fallbackColor = themeColor;
                return themeColor;
            }

            bool isDark = IsDarkColor(themeColor);
            switch (material)
            {
                case ResolvedBackdropMaterial.Mica:
                    fallbackColor = isDark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);
                    return fallbackColor;
                case ResolvedBackdropMaterial.MicaAlt:
                    fallbackColor = isDark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xE8, 0xE8, 0xE8);
                    return isDark ? Color.FromRgb(0x0A, 0x0A, 0x0A) : Color.FromRgb(0xDA, 0xDA, 0xDA);
                default: // Acrylic
                    fallbackColor = isDark ? Color.FromRgb(0x54, 0x54, 0x54) : Color.FromRgb(0xD3, 0xD3, 0xD3);
                    return fallbackColor;
            }
        }

        private static float PiecewiseLerp(float t, float at0, float at50, float at100)
        {
            t = Math.Clamp(t, 0.0f, 1.0f);
            return t <= 0.5f
                ? at0 + (at50 - at0) * (t * 2.0f)
                : at50 + (at100 - at50) * ((t - 0.5f) * 2.0f);
        }

        private static bool AreSystemTransparencyEffectsEnabled()
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("EnableTransparency") is int val && val == 0)
                {
                    return false;
                }
            }
            catch
            { }

            HIGHCONTRAST hc = new() { cbSize = (uint)Marshal.SizeOf<HIGHCONTRAST>() };
            if (SystemParametersInfoW(SPI_GETHIGHCONTRAST, hc.cbSize, ref hc, 0) && (hc.dwFlags & HCF_HIGHCONTRASTON) != 0)
            {
                return false;
            }

            if (GetSystemPowerStatus(out SYSTEM_POWER_STATUS power) && power.SystemStatusFlag == 1)
            {
                return false;
            }

            return true;
        }

        private static IntPtr BackdropWndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            return msg switch
            {
                WM_NCHITTEST => (IntPtr)HTTRANSPARENT,
                WM_MOUSEACTIVATE => (IntPtr)MA_NOACTIVATE,
                WM_ERASEBKGND => (IntPtr)1,
                _ => DefWindowProcW(hWnd, msg, wParam, lParam),
            };
        }

#if NET10_0_OR_GREATER
        private static bool EnsureCompositor()
        {
            if (s_compositor != null)
            {
                return true;
            }

            if (s_compositionFailed)
            {
                return false;
            }

            try
            {
                if (Windows.System.DispatcherQueue.GetForCurrentThread() == null)
                {
                    var options = new DispatcherQueueOptions
                    {
                        dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                        threadType = 2,    // DQTYPE_THREAD_CURRENT
                        apartmentType = 2, // DQTAT_COM_STA
                    };

                    int hr = CreateDispatcherQueueController(options, out s_dispatcherQueueController);
                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }
                }

                s_compositor = new Compositor();
                return true;
            }
            catch (Exception e)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Composition unavailable: {e.Message}");
                s_compositionFailed = true;
                return false;
            }
        }

        private unsafe bool EnsureCompositionWindow()
        {
            if (_hwnd != IntPtr.Zero && _target != null && _fill != null)
            {
                return true;
            }

            if (!EnsureWindowClass())
            {
                return false;
            }

            try
            {
                int exStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST;
                _hwnd = CreateWindowExW(exStyle, WindowClassName, string.Empty, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                {
                    return false;
                }

                ConfigureDwmAttributes(_hwnd, enableHostBackdrop: true);

                IntPtr compositorPtr = MarshalInspectable<Compositor>.FromManaged(s_compositor);
                IntPtr interopPtr = IntPtr.Zero;
                IntPtr targetPtr = IntPtr.Zero;
                try
                {
                    Guid iidDesktopInterop = new(0x29E691FA, 0x4567, 0x4DCA, 0xB3, 0x19, 0xD0, 0xF2, 0x07, 0xEB, 0x68, 0x07);
                    int qiHr = Marshal.QueryInterface(compositorPtr, in iidDesktopInterop, out interopPtr);
                    if (qiHr < 0)
                    {
                        Marshal.ThrowExceptionForHR(qiHr);
                    }

                    IntPtr* vtable = *(IntPtr**)interopPtr;
                    var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, out IntPtr, int>)vtable[3];
                    int hr = createTarget(interopPtr, _hwnd, 0, out targetPtr);
                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    _target = MarshalInspectable<DesktopWindowTarget>.FromAbi(targetPtr);
                }
                finally
                {
                    if (targetPtr != IntPtr.Zero) Marshal.Release(targetPtr);
                    if (interopPtr != IntPtr.Zero) Marshal.Release(interopPtr);
                    if (compositorPtr != IntPtr.Zero) Marshal.Release(compositorPtr);
                }

                _root = s_compositor.CreateContainerVisual();
                _root.RelativeSizeAdjustment = new System.Numerics.Vector2(1.0f, 1.0f);

                _blurOverhang = s_compositor.CreateSpriteVisual();
                _blurOverhang.IsVisible = false;
                _root.Children.InsertAtBottom(_blurOverhang);

                _fill = s_compositor.CreateSpriteVisual();
                _fill.RelativeSizeAdjustment = new System.Numerics.Vector2(1.0f, 1.0f);
                _root.Children.InsertAtTop(_fill);

                _highlightsContainer = s_compositor.CreateContainerVisual();
                _highlightsContainer.IsVisible = false;
                _root.Children.InsertAtTop(_highlightsContainer);

                _target.Root = _root;
                _usesComposition = true;
                return true;
            }
            catch (Exception e)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to initialize Composition target: {e.Message}");
                DestroyBackdropWindow();
                return false;
            }
        }

        private void ApplyCompositionBrush(ResolvedBackdropMaterial material, Color themeColor, int tintSetting, bool useAccurateWin11Colors, bool effectsEnabled)
        {
            if (s_compositor == null || _fill == null)
            {
                return;
            }

            CompositionBrush newBrush = null;
            CompositionBrush newBackdropBrush = null;
            try
            {
                newBrush = CreateMaterialBrush(material, themeColor, tintSetting, useAccurateWin11Colors, effectsEnabled, out newBackdropBrush);
            }
            catch (Exception e)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to create material brush ({material}): {e.Message}");
                try { newBackdropBrush?.Dispose(); } catch { }
                newBackdropBrush = null;
                ResolveEffectiveBaseColor(material, themeColor, useAccurateWin11Colors, out Color fb);
                try
                {
                    newBrush = s_compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, fb.R, fb.G, fb.B));
                }
                catch (Exception fallbackEx)
                {
                    ShellLogger.Warning($"TaskbarBackdropWindow: Failed to create fallback color brush: {fallbackEx.Message}");
                    return;
                }
            }

            CompositionBrush oldBrush = _currentBrush;
            CompositionBrush oldBackdropBrush = _currentBackdropBrush;
            _currentBrush = newBrush;
            _currentBackdropBrush = newBackdropBrush;

            // Temporarily detach from mask brush before disposing old source brush
            if (_maskBrush != null)
            {
                try { _maskBrush.Source = newBrush; } catch { }
            }
            try { _fill.Brush = newBrush; } catch { }

            try { oldBrush?.Dispose(); } catch { }
            try { oldBackdropBrush?.Dispose(); } catch { }
        }

        private void ClearMaterialBrushes()
        {
            if (_maskBrush != null)
            {
                try { _maskBrush.Source = null; } catch { }
            }

            if (_fill != null)
            {
                try
                {
                    if (_fill.Brush == _currentBrush || _fill.Brush == _maskBrush)
                    {
                        _fill.Brush = null;
                    }
                }
                catch { }
            }

            try { _currentBrush?.Dispose(); } catch { }
            _currentBrush = null;

            try { _currentBackdropBrush?.Dispose(); } catch { }
            _currentBackdropBrush = null;
        }

        private void DisposeFadeBrushes()
        {
            DisposeHighlightVisuals();

            if (_blurOverhang != null)
            {
                try { _blurOverhang.IsVisible = false; } catch { }
                try { _blurOverhang.Brush = null; } catch { }
            }

            if (_blurMaskBrush != null)
            {
                try { _blurMaskBrush.Source = null; } catch { }
                try { _blurMaskBrush.Mask = null; } catch { }
                try { _blurMaskBrush.Dispose(); } catch { }
                _blurMaskBrush = null;
            }

            ClearBlurEffectBrush();
            ClearStops(_blurGradientBrush, _blurStops);

            try { _blurGradientBrush?.Dispose(); } catch { }
            _blurGradientBrush = null;

            if (_fill != null)
            {
                try
                {
                    if (_fill.Brush == _maskBrush || _fill.Brush == _fadeGradientBrush)
                    {
                        _fill.Brush = _currentBrush;
                    }
                }
                catch { }
            }

            if (_maskBrush != null)
            {
                try { _maskBrush.Source = null; } catch { }
                try { _maskBrush.Mask = null; } catch { }
                try { _maskBrush.Dispose(); } catch { }
                _maskBrush = null;
            }

            ClearStops(_fadeGradientBrush, _fadeStops);

            try { _fadeGradientBrush?.Dispose(); } catch { }
            _fadeGradientBrush = null;
            _hasAppliedFadeState = false;
        }

        private void DisposeHighlightVisuals()
        {
            if (_highlightsContainer != null)
            {
                try { _highlightsContainer.IsVisible = false; } catch { }
                try { _highlightsContainer.Children.RemoveAll(); } catch { }
            }

            for (int i = 0; i < _highlightSlots.Count; i++)
            {
                _highlightSlots[i].Dispose();
            }
            _highlightSlots.Clear();

            ClearStops(_highlightFadeGradientBrush, _highlightFadeStops);
            try { _highlightFadeGradientBrush?.Dispose(); } catch { }
            _highlightFadeGradientBrush = null;
            _highlightsDirty = true;
        }

        private static void PositionAdjacentOverhangVisual(Windows.UI.Composition.Visual visual, int windowOverhangPx, int stripPx, int totalExtent, AppBarEdge edge)
        {
            float stripFraction = Math.Clamp((float)stripPx / totalExtent, 0.0005f, 1.0f);
            float leadingGapFraction = Math.Clamp((float)(windowOverhangPx - stripPx) / totalExtent, 0f, Math.Max(0f, 1.0f - stripFraction));
            float windowOverhangFraction = Math.Clamp((float)windowOverhangPx / totalExtent, 0.0005f, 1.0f);

            switch (edge)
            {
                case AppBarEdge.Bottom:
                    visual.RelativeOffsetAdjustment = new Vector3(0f, leadingGapFraction, 0f);
                    visual.RelativeSizeAdjustment = new Vector2(1f, stripFraction);
                    break;
                case AppBarEdge.Top:
                    visual.RelativeOffsetAdjustment = new Vector3(0f, 1f - windowOverhangFraction, 0f);
                    visual.RelativeSizeAdjustment = new Vector2(1f, stripFraction);
                    break;
                case AppBarEdge.Left:
                    visual.RelativeOffsetAdjustment = new Vector3(1f - windowOverhangFraction, 0f, 0f);
                    visual.RelativeSizeAdjustment = new Vector2(stripFraction, 1f);
                    break;
                case AppBarEdge.Right:
                    visual.RelativeOffsetAdjustment = new Vector3(leadingGapFraction, 0f, 0f);
                    visual.RelativeSizeAdjustment = new Vector2(stripFraction, 1f);
                    break;
            }
        }

        private void UpdateHighlightFadeGeometry(int windowOverhangPx, int highlightOverhangPx, float exactHighlightPx, int totalExtent, AppBarEdge edge)
        {
            if (_highlightsContainer == null || s_compositor == null)
            {
                return;
            }

            if (highlightOverhangPx <= 0 ||
                exactHighlightPx <= 0f ||
                totalExtent <= 0 ||
                Settings.Instance.SoftEdgeHighlightBehavior != SoftEdgeHighlightBehaviorOption.BleedIntoOverhang)
            {
                try { _highlightsContainer.IsVisible = false; } catch { }
                return;
            }

            try
            {
                PositionAdjacentOverhangVisual(_highlightsContainer, windowOverhangPx, highlightOverhangPx, totalExtent, edge);

                _highlightFadeGradientBrush ??= s_compositor.CreateLinearGradientBrush();
                SetEdgeGradientDirection(_highlightFadeGradientBrush, edge);
                ClearStops(_highlightFadeGradientBrush, _highlightFadeStops);

                float localPad = Math.Clamp((highlightOverhangPx - exactHighlightPx) / highlightOverhangPx, 0f, 0.99f);
                float localSpan = 1.0f - localPad;

                if (localPad > 0.0001f)
                {
                    var padStop = s_compositor.CreateColorGradientStop(0.0f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
                    _highlightFadeStops.Add(padStop);
                    _highlightFadeGradientBrush.ColorStops.Add(padStop);
                }

                const int rampSteps = 6;
                for (int i = 0; i <= rampSteps; i++)
                {
                    float u = (float)i / rampSteps;
                    float shaped = MathF.Pow(u, 0.75f);
                    float smooth = shaped * shaped * (3f - 2f * shaped);
                    byte alpha = (byte)Math.Clamp((int)Math.Round(smooth * 255f), 0, 255);
                    float offset = Math.Clamp(localPad + u * localSpan, 0f, 1f);
                    var stop = s_compositor.CreateColorGradientStop(offset, Windows.UI.Color.FromArgb(alpha, 255, 255, 255));
                    _highlightFadeStops.Add(stop);
                    _highlightFadeGradientBrush.ColorStops.Add(stop);
                }

                _highlightsDirty = true;
                ApplyHighlightVisuals();
            }
            catch (Exception ex)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to update highlight fade geometry: {ex.Message}");
                try { _highlightsContainer.IsVisible = false; } catch { }
            }
        }

        private void ApplyHighlightVisuals()
        {
            if (_highlightsContainer == null || s_compositor == null)
            {
                return;
            }

            bool shouldShow =
                _hasAppliedFadeState &&
                _lastAppliedHighlightOverhangPx > 0 &&
                _lastAppliedExactHighlightPx > 0f &&
                Settings.Instance.SoftEdgeCrossfade &&
                Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang &&
                _highlightFadeGradientBrush != null &&
                _cachedHighlightSlices.Count > 0;

            if (!shouldShow)
            {
                try { _highlightsContainer.IsVisible = false; } catch { }
                return;
            }

            try
            {
                bool horizontal = _lastAppliedEdge == AppBarEdge.Bottom || _lastAppliedEdge == AppBarEdge.Top;
                float depth = _lastAppliedHighlightOverhangPx;

                while (_highlightSlots.Count < _cachedHighlightSlices.Count)
                {
                    var slot = new HighlightVisualSlot(s_compositor);
                    _highlightSlots.Add(slot);
                    _highlightsContainer.Children.InsertAtTop(slot.Visual);
                }

                for (int i = 0; i < _highlightSlots.Count; i++)
                {
                    var slot = _highlightSlots[i];
                    if (i < _cachedHighlightSlices.Count)
                    {
                        var slice = _cachedHighlightSlices[i];
                        slot.ColorBrush.Color = Windows.UI.Color.FromArgb(slice.Color.A, slice.Color.R, slice.Color.G, slice.Color.B);
                        slot.MaskBrush.Mask = _highlightFadeGradientBrush;
                        if (horizontal)
                        {
                            slot.Visual.Offset = new Vector3(slice.StartPx, 0f, 0f);
                            slot.Visual.Size = new Vector2(slice.LengthPx, depth);
                        }
                        else
                        {
                            slot.Visual.Offset = new Vector3(0f, slice.StartPx, 0f);
                            slot.Visual.Size = new Vector2(depth, slice.LengthPx);
                        }
                        slot.Visual.IsVisible = true;
                    }
                    else
                    {
                        slot.Visual.IsVisible = false;
                    }
                }

                _highlightsContainer.IsVisible = true;
            }
            catch (Exception ex)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to apply highlight visuals: {ex.Message}");
                try { _highlightsContainer.IsVisible = false; } catch { }
            }
        }

        private void ClearBlurEffectBrush()
        {
            if (_blurMaskBrush != null)
            {
                try { _blurMaskBrush.Source = null; } catch { }
            }

            try { _blurEffectBrush?.Dispose(); } catch { }
            _blurEffectBrush = null;

            try { _blurHostBackdropBrush?.Dispose(); } catch { }
            _blurHostBackdropBrush = null;
            _lastBlurSigma = -1f;
        }

        private static void ClearStops(CompositionLinearGradientBrush brush, List<CompositionColorGradientStop> stops)
        {
            if (brush != null)
            {
                try { brush.ColorStops.Clear(); } catch { }
            }

            for (int i = 0; i < stops.Count; i++)
            {
                try { stops[i].Dispose(); } catch { }
            }
            stops.Clear();
        }

        private static void SetEdgeGradientDirection(CompositionLinearGradientBrush brush, AppBarEdge edge)
        {
            brush.MappingMode = CompositionMappingMode.Relative;
            switch (edge)
            {
                case AppBarEdge.Bottom:
                    brush.StartPoint = new Vector2(0f, 0f);
                    brush.EndPoint = new Vector2(0f, 1f);
                    break;
                case AppBarEdge.Top:
                    brush.StartPoint = new Vector2(0f, 1f);
                    brush.EndPoint = new Vector2(0f, 0f);
                    break;
                case AppBarEdge.Left:
                    brush.StartPoint = new Vector2(1f, 0f);
                    brush.EndPoint = new Vector2(0f, 0f);
                    break;
                case AppBarEdge.Right:
                    brush.StartPoint = new Vector2(0f, 0f);
                    brush.EndPoint = new Vector2(1f, 0f);
                    break;
            }
        }

        private void EnsureOverhangBlurBrush(float sigma)
        {
            if (_blurEffectBrush != null && Math.Abs(_lastBlurSigma - sigma) < 0.05f)
            {
                return;
            }

            ClearBlurEffectBrush();

            CompositionBrush hostBackdrop = s_compositor.CreateHostBackdropBrush();
            if (hostBackdrop == null)
            {
                throw new InvalidOperationException("CreateHostBackdropBrush returned null.");
            }

            var sourceParam = new CompositionEffectSourceParameter("Backdrop");
            var blurNode = new D2DEffectNode(
                D2DEffectComWrappers.ClsidD2D1GaussianBlur,
                [
                    PropertyValue.CreateSingle(sigma), // StandardDeviation
                    PropertyValue.CreateUInt32(1),     // Optimization: Balanced
                    PropertyValue.CreateUInt32(1),     // BorderMode: Hard (clamp to visual bounds)
                ],
                [sourceParam]);

            CompositionEffectBrush fx = null;
            IntPtr effectAbi = D2DEffectComWrappers.Instance.GetOrCreateComInterfaceForObject(blurNode, CreateComInterfaceFlags.None);
            try
            {
                IGraphicsEffect graphicsEffect = MarshalInterface<IGraphicsEffect>.FromAbi(effectAbi);
                using CompositionEffectFactory factory = s_compositor.CreateEffectFactory(graphicsEffect);
                fx = factory.CreateBrush();
                fx.SetSourceParameter("Backdrop", hostBackdrop);
                _blurEffectBrush = fx;
                _blurHostBackdropBrush = hostBackdrop;
                _lastBlurSigma = sigma;
            }
            catch
            {
                try { fx?.Dispose(); } catch { }
                try { hostBackdrop.Dispose(); } catch { }
                throw;
            }
            finally
            {
                Marshal.Release(effectAbi);
            }
        }

        private void ApplyOverhangBlurVisual(int windowOverhangPx, int backdropOverhangPx, float exactBackdropFadePx, SoftEdgeCrossfadeModeOption mode, int totalExtent, AppBarEdge edge, bool effectsEnabled)
        {
            if (_blurOverhang == null)
            {
                return;
            }

            if (!effectsEnabled || backdropOverhangPx <= 0 || exactBackdropFadePx <= 0f || totalExtent <= 0)
            {
                try { _blurOverhang.IsVisible = false; } catch { }
                if (!effectsEnabled)
                {
                    ClearBlurEffectBrush();
                }
                return;
            }

            try
            {
                PositionAdjacentOverhangVisual(_blurOverhang, windowOverhangPx, backdropOverhangPx, totalExtent, edge);

                // Softly blur the maximized app's bottom border/chrome inside the overhang so 1px window frames dissolve cleanly.
                // Standard mode keeps the 2.0 sigma floor; SubPixel mode scales sigma down smoothly to 0.6 for ultra-fine sizes.
                float minSigma = mode == SoftEdgeCrossfadeModeOption.SubPixel ? 0.6f : 2.0f;
                float sigma = Math.Clamp(exactBackdropFadePx * 0.45f, minSigma, 9.0f);
                EnsureOverhangBlurBrush(sigma);

                _blurGradientBrush ??= s_compositor.CreateLinearGradientBrush();
                SetEdgeGradientDirection(_blurGradientBrush, edge);
                ClearStops(_blurGradientBrush, _blurStops);

                float localPad = Math.Clamp((backdropOverhangPx - exactBackdropFadePx) / backdropOverhangPx, 0f, 0.99f);
                float localSpan = 1.0f - localPad;

                if (localPad > 0.0001f)
                {
                    var padStop = s_compositor.CreateColorGradientStop(0.0f, Windows.UI.Color.FromArgb(0, 255, 255, 255));
                    _blurStops.Add(padStop);
                    _blurGradientBrush.ColorStops.Add(padStop);
                }

                // Ramp blur mask smoothly from 0 at outer edge to full strength by 65% of the active fade span
                const float blurRampEnd = 0.65f;
                const int blurSteps = 4;
                for (int i = 0; i <= blurSteps; i++)
                {
                    float u = (float)i / blurSteps;
                    float smooth = u * u * (3f - 2f * u);
                    byte alpha = (byte)Math.Clamp((int)Math.Round(smooth * 255f), 0, 255);
                    float offset = localPad + u * blurRampEnd * localSpan;
                    var stop = s_compositor.CreateColorGradientStop(offset, Windows.UI.Color.FromArgb(alpha, 255, 255, 255));
                    _blurStops.Add(stop);
                    _blurGradientBrush.ColorStops.Add(stop);
                }

                var blurEndStop = s_compositor.CreateColorGradientStop(1.0f, Windows.UI.Color.FromArgb(255, 255, 255, 255));
                _blurStops.Add(blurEndStop);
                _blurGradientBrush.ColorStops.Add(blurEndStop);

                _blurMaskBrush ??= s_compositor.CreateMaskBrush();
                _blurMaskBrush.Source = _blurEffectBrush;
                _blurMaskBrush.Mask = _blurGradientBrush;
                _blurOverhang.Brush = _blurMaskBrush;
                _blurOverhang.IsVisible = true;
            }
            catch (Exception ex)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to apply overhang blur: {ex.Message}");
                try { _blurOverhang.IsVisible = false; } catch { }
            }
        }

        private void ApplySoftEdgeVisualState(
            int windowOverhangPx,
            int backdropOverhangPx,
            float exactBackdropFadePx,
            int highlightOverhangPx,
            float exactHighlightPx,
            SoftEdgeCrossfadeModeOption mode,
            int totalExtent,
            AppBarEdge edge,
            bool overhangOnly,
            Color overhangColor,
            bool effectsEnabled)
        {
            if (s_compositor == null || _fill == null)
            {
                return;
            }

            bool highlightsEnabled = Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang;

            if (_hasAppliedFadeState &&
                _lastAppliedWindowOverhangPx == windowOverhangPx &&
                _lastAppliedOverhangPx == backdropOverhangPx &&
                Math.Abs(_lastAppliedExactFadePx - exactBackdropFadePx) < 0.001f &&
                _lastAppliedHighlightOverhangPx == highlightOverhangPx &&
                Math.Abs(_lastAppliedExactHighlightPx - exactHighlightPx) < 0.001f &&
                _lastAppliedFadeMode == mode &&
                _lastAppliedTotalExtent == totalExtent &&
                _lastAppliedEdge == edge &&
                _lastAppliedOverhangOnly == overhangOnly &&
                _lastAppliedEffectsEnabled == effectsEnabled &&
                _lastAppliedHighlightsEnabled == highlightsEnabled &&
                (!overhangOnly || _lastAppliedOverhangColor == overhangColor))
            {
                return;
            }

            try
            {
                if (windowOverhangPx <= 0 || backdropOverhangPx <= 0 || exactBackdropFadePx <= 0f || totalExtent <= 0)
                {
                    if (_blurOverhang != null)
                    {
                        _blurOverhang.IsVisible = false;
                    }
                    if (_highlightsContainer != null)
                    {
                        _highlightsContainer.IsVisible = false;
                    }

                    if (!overhangOnly)
                    {
                        _fill.Brush = _currentBrush;
                    }
                    else
                    {
                        _fill.Brush = null;
                    }

                    RecordFadeState(windowOverhangPx, backdropOverhangPx, exactBackdropFadePx, highlightOverhangPx, exactHighlightPx, mode, totalExtent, edge, overhangOnly, overhangColor, effectsEnabled);
                    return;
                }

                float windowOverhangFraction = overhangOnly ? 1.0f : Math.Clamp((float)windowOverhangPx / totalExtent, 0.001f, 1.0f);
                float backdropPadPx = Math.Max(0f, windowOverhangPx - exactBackdropFadePx);
                float padFraction = overhangOnly
                    ? Math.Clamp(backdropPadPx / windowOverhangPx, 0f, 0.99f)
                    : Math.Clamp(backdropPadPx / totalExtent, 0f, Math.Max(0f, windowOverhangFraction - 0.0005f));
                float fadeSpanFraction = Math.Max(0.0005f, windowOverhangFraction - padFraction);

                ApplyOverhangBlurVisual(windowOverhangPx, backdropOverhangPx, exactBackdropFadePx, mode, totalExtent, edge, effectsEnabled);

                _fadeGradientBrush ??= s_compositor.CreateLinearGradientBrush();
                SetEdgeGradientDirection(_fadeGradientBrush, edge);

                byte r = overhangOnly ? overhangColor.R : (byte)255;
                byte g = overhangOnly ? overhangColor.G : (byte)255;
                byte b = overhangOnly ? overhangColor.B : (byte)255;

                ClearStops(_fadeGradientBrush, _fadeStops);

                if (padFraction > 0.0001f)
                {
                    var padStop = s_compositor.CreateColorGradientStop(0.0f, Windows.UI.Color.FromArgb(0, r, g, b));
                    _fadeStops.Add(padStop);
                    _fadeGradientBrush.ColorStops.Add(padStop);
                }

                // Front-loaded smoothstep (u^0.75) reaches high opacity over the final 3-4px where app window borders sit
                // while keeping zero slope at both ends to prevent Mach-band creases.
                const int rampSteps = 6;
                for (int i = 0; i <= rampSteps; i++)
                {
                    float u = (float)i / rampSteps;
                    float shaped = MathF.Pow(u, 0.75f);
                    float smooth = shaped * shaped * (3f - 2f * shaped);
                    byte alpha = (byte)Math.Clamp((int)Math.Round(smooth * 255f), 0, 255);
                    float offset = Math.Clamp(padFraction + u * fadeSpanFraction, 0f, 1f);
                    var stop = s_compositor.CreateColorGradientStop(offset, Windows.UI.Color.FromArgb(alpha, r, g, b));
                    _fadeStops.Add(stop);
                    _fadeGradientBrush.ColorStops.Add(stop);
                }

                if (windowOverhangFraction < 1.0f)
                {
                    var endStop = s_compositor.CreateColorGradientStop(1.0f, Windows.UI.Color.FromArgb(255, r, g, b));
                    _fadeStops.Add(endStop);
                    _fadeGradientBrush.ColorStops.Add(endStop);
                }

                if (overhangOnly)
                {
                    _fill.Brush = _fadeGradientBrush;
                }
                else if (_currentBrush != null)
                {
                    _maskBrush ??= s_compositor.CreateMaskBrush();
                    _maskBrush.Source = _currentBrush;
                    _maskBrush.Mask = _fadeGradientBrush;
                    _fill.Brush = _maskBrush;
                }
                else
                {
                    _fill.Brush = null;
                }

                RecordFadeState(windowOverhangPx, backdropOverhangPx, exactBackdropFadePx, highlightOverhangPx, exactHighlightPx, mode, totalExtent, edge, overhangOnly, overhangColor, effectsEnabled);
                UpdateHighlightFadeGeometry(windowOverhangPx, highlightOverhangPx, exactHighlightPx, totalExtent, edge);
            }
            catch (Exception ex)
            {
                ShellLogger.Warning($"TaskbarBackdropWindow: Failed to apply soft edge mask: {ex.Message}");
                if (_blurOverhang != null)
                {
                    try { _blurOverhang.IsVisible = false; } catch { }
                }
                if (_highlightsContainer != null)
                {
                    try { _highlightsContainer.IsVisible = false; } catch { }
                }
                if (!overhangOnly)
                {
                    try { _fill.Brush = _currentBrush; } catch { }
                }
            }
        }

        private void RecordFadeState(
            int windowOverhangPx,
            int backdropOverhangPx,
            float exactBackdropFadePx,
            int highlightOverhangPx,
            float exactHighlightPx,
            SoftEdgeCrossfadeModeOption mode,
            int totalExtent,
            AppBarEdge edge,
            bool overhangOnly,
            Color overhangColor,
            bool effectsEnabled)
        {
            _hasAppliedFadeState = true;
            _lastAppliedWindowOverhangPx = windowOverhangPx;
            _lastAppliedOverhangPx = backdropOverhangPx;
            _lastAppliedExactFadePx = exactBackdropFadePx;
            _lastAppliedHighlightOverhangPx = highlightOverhangPx;
            _lastAppliedExactHighlightPx = exactHighlightPx;
            _lastAppliedFadeMode = mode;
            _lastAppliedTotalExtent = totalExtent;
            _lastAppliedEdge = edge;
            _lastAppliedOverhangOnly = overhangOnly;
            _lastAppliedOverhangColor = overhangColor;
            _lastAppliedEffectsEnabled = effectsEnabled;
            _lastAppliedHighlightsEnabled = Settings.Instance.SoftEdgeHighlightBehavior == SoftEdgeHighlightBehaviorOption.BleedIntoOverhang;
        }

        private static CompositionBrush CreateMaterialBrush(ResolvedBackdropMaterial material, Color themeColor, int tintSetting, bool useAccurateWin11Colors, bool effectsEnabled, out CompositionBrush ownedBackdropBrush)
        {
            ownedBackdropBrush = null;
            Color baseColor = ResolveEffectiveBaseColor(material, themeColor, useAccurateWin11Colors, out Color fallbackRgb);
            var fallbackColor = Windows.UI.Color.FromArgb(255, fallbackRgb.R, fallbackRgb.G, fallbackRgb.B);
            if (!effectsEnabled)
            {
                return s_compositor.CreateColorBrush(fallbackColor);
            }

            bool useWallpaper = material == ResolvedBackdropMaterial.Mica || material == ResolvedBackdropMaterial.MicaAlt;
            CompositionBrush backdrop = useWallpaper && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                ? s_compositor.TryCreateBlurredWallpaperBackdropBrush()
                : s_compositor.CreateHostBackdropBrush();

            if (backdrop == null)
            {
                return s_compositor.CreateColorBrush(fallbackColor);
            }

            bool isDark = IsDarkColor(themeColor);
            float t = Math.Clamp(tintSetting, 0, 100) / 100.0f;

            float r = baseColor.R / 255.0f;
            float g = baseColor.G / 255.0f;
            float b = baseColor.B / 255.0f;

            float luminosityOpacity;
            float tintOpacity;

            switch (material)
            {
                case ResolvedBackdropMaterial.Mica:
                    // 0% = pure wallpaper chroma; 50% = Win11 / Start Menu Styler balance; 50-100% = generous right-side tint range
                    luminosityOpacity = isDark
                        ? PiecewiseLerp(t, 0.65f, 0.90f, 1.00f)
                        : PiecewiseLerp(t, 0.85f, 1.00f, 1.00f);
                    tintOpacity = isDark
                        ? PiecewiseLerp(t, 0.00f, 0.60f, 1.00f)
                        : PiecewiseLerp(t, 0.00f, 0.50f, 1.00f);
                    break;
                case ResolvedBackdropMaterial.MicaAlt:
                    if (!useAccurateWin11Colors)
                    {
                        float scale = isDark ? 0.65f : 0.88f;
                        r *= scale;
                        g *= scale;
                        b *= scale;
                    }
                    luminosityOpacity = isDark
                        ? PiecewiseLerp(t, 0.75f, 1.00f, 1.00f)
                        : PiecewiseLerp(t, 0.90f, 1.00f, 1.00f);
                    tintOpacity = isDark
                        ? PiecewiseLerp(t, 0.00f, 0.15f, 0.95f)
                        : PiecewiseLerp(t, 0.00f, 0.40f, 0.95f);
                    break;
                default: // Acrylic
                    luminosityOpacity = PiecewiseLerp(t, 0.50f, 0.68f, 0.95f);
                    tintOpacity = PiecewiseLerp(t, 0.00f, 0.20f, 0.85f);
                    break;
            }

            // WinUI / DWM material recipe (matches WindowSwitcher++):
            // 1. D2D Blend mode 22 (Luminosity): keeps backdrop hue/sat, blends flood luminosity
            // 2. D2D Blend mode 23 (Color): keeps result luminosity, blends flood hue/sat
            var sourceParam = new CompositionEffectSourceParameter("Backdrop");

            var luminosityFlood = new D2DEffectNode(
                D2DEffectComWrappers.ClsidD2D1Flood,
                [PropertyValue.CreateSingleArray([r, g, b, luminosityOpacity])],
                []);

            var luminosityBlend = new D2DEffectNode(
                D2DEffectComWrappers.ClsidD2D1Blend,
                [PropertyValue.CreateUInt32(22)],
                [sourceParam, luminosityFlood]);

            var tintFlood = new D2DEffectNode(
                D2DEffectComWrappers.ClsidD2D1Flood,
                [PropertyValue.CreateSingleArray([r, g, b, tintOpacity])],
                []);

            var tintBlend = new D2DEffectNode(
                D2DEffectComWrappers.ClsidD2D1Blend,
                [PropertyValue.CreateUInt32(23)],
                [luminosityBlend, tintFlood]);

            CompositionEffectBrush effectBrush = null;
            IntPtr effectAbi = D2DEffectComWrappers.Instance.GetOrCreateComInterfaceForObject(tintBlend, CreateComInterfaceFlags.None);
            try
            {
                IGraphicsEffect graphicsEffect = MarshalInterface<IGraphicsEffect>.FromAbi(effectAbi);
                using CompositionEffectFactory factory = s_compositor.CreateEffectFactory(graphicsEffect);
                effectBrush = factory.CreateBrush();
                effectBrush.SetSourceParameter("Backdrop", backdrop);
                ownedBackdropBrush = backdrop;
                return effectBrush;
            }
            catch
            {
                try { effectBrush?.Dispose(); } catch { }
                try { backdrop.Dispose(); } catch { }
                throw;
            }
            finally
            {
                Marshal.Release(effectAbi);
            }
        }

        private sealed class D2DEffectNode
        {
            public Guid EffectId { get; }
            public object[] Properties { get; }
            public object[] Sources { get; }

            public D2DEffectNode(Guid effectId, object[] properties, object[] sources)
            {
                EffectId = effectId;
                Properties = properties;
                Sources = sources;
            }
        }

        private sealed unsafe class D2DEffectComWrappers : ComWrappers
        {
            public static readonly D2DEffectComWrappers Instance = new();

            public static readonly Guid ClsidD2D1Flood = new(0x61C23C20, 0xAE69, 0x4D8E, 0x94, 0xCF, 0x50, 0x07, 0x8D, 0xF6, 0x38, 0xF2);
            public static readonly Guid ClsidD2D1Blend = new(0x81C5B77B, 0x13F8, 0x4CDD, 0xAD, 0x20, 0xC8, 0x90, 0x54, 0x7A, 0xC6, 0x5D);
            public static readonly Guid ClsidD2D1GaussianBlur = new(0x1FEB6D69, 0x2FE6, 0x4AC9, 0x8C, 0x58, 0x1D, 0x7F, 0x93, 0xE7, 0xA6, 0xA5);

            private static readonly Guid IidInspectable = new(0xAF86E2E0, 0xB12D, 0x4C6A, 0x9C, 0x5A, 0xD7, 0xAA, 0x65, 0x10, 0x1E, 0x90);
            private static readonly Guid IidGraphicsEffect = new(0xCB51C0CE, 0x8FE6, 0x4636, 0xB2, 0x02, 0x86, 0x1F, 0xAA, 0x07, 0xD8, 0xF3);
            private static readonly Guid IidGraphicsEffectSource = new(0x2D8F9DDC, 0x4339, 0x4EB9, 0x92, 0x16, 0xF9, 0xDE, 0xB7, 0x56, 0x58, 0xA2);
            private static readonly Guid IidEffectD2D1Interop = new(0x2FC57384, 0xA068, 0x44D7, 0xA3, 0x31, 0x30, 0x98, 0x2F, 0xCF, 0x71, 0x77);
            private static readonly Guid IidPropertyValue = new(0x4BD682DD, 0x7554, 0x40E9, 0x9A, 0x9B, 0x82, 0x65, 0x4E, 0xDE, 0x7E, 0x62);

            private const int E_INVALIDARG = unchecked((int)0x80070057);
            private const int E_POINTER = unchecked((int)0x80004003);
            private const int E_FAIL = unchecked((int)0x80004005);

            private static readonly ComInterfaceEntry* s_entries;
            private const int EntryCount = 4;

            static D2DEffectComWrappers()
            {
                GetIUnknownImpl(out IntPtr fpQueryInterface, out IntPtr fpAddRef, out IntPtr fpRelease);

                // IGraphicsEffect (inherits IInspectable + get_Name, put_Name)
                IntPtr* effectVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(D2DEffectComWrappers), IntPtr.Size * 8);
                effectVtbl[0] = fpQueryInterface;
                effectVtbl[1] = fpAddRef;
                effectVtbl[2] = fpRelease;
                effectVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr*, int>)&GetIids;
                effectVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&GetRuntimeClassName;
                effectVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&GetTrustLevel;
                effectVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&GetName;
                effectVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&PutName;

                // IGraphicsEffectD2D1Interop (inherits IUnknown + 6 methods)
                IntPtr* interopVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(D2DEffectComWrappers), IntPtr.Size * 9);
                interopVtbl[0] = fpQueryInterface;
                interopVtbl[1] = fpAddRef;
                interopVtbl[2] = fpRelease;
                interopVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)&GetEffectId;
                interopVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int*, int>)&GetNamedPropertyMapping;
                interopVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&GetPropertyCount;
                interopVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&GetProperty;
                interopVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&GetSource;
                interopVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&GetSourceCount;

                s_entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(D2DEffectComWrappers), sizeof(ComInterfaceEntry) * EntryCount);
                s_entries[0] = new ComInterfaceEntry { IID = IidGraphicsEffect, Vtable = (IntPtr)effectVtbl };
                s_entries[1] = new ComInterfaceEntry { IID = IidGraphicsEffectSource, Vtable = (IntPtr)effectVtbl };
                s_entries[2] = new ComInterfaceEntry { IID = IidInspectable, Vtable = (IntPtr)effectVtbl };
                s_entries[3] = new ComInterfaceEntry { IID = IidEffectD2D1Interop, Vtable = (IntPtr)interopVtbl };
            }

            protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
            {
                if (obj is D2DEffectNode)
                {
                    count = EntryCount;
                    return s_entries;
                }

                count = 0;
                return null;
            }

            protected override object CreateObject(IntPtr externalComObject, CreateObjectFlags flags) => throw new NotSupportedException();

            protected override void ReleaseObjects(System.Collections.IEnumerable objects) { }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetIids(IntPtr thisPtr, uint* iidCount, IntPtr* iids)
            {
                if (iidCount == null || iids == null) return E_POINTER;
                *iidCount = 0;
                *iids = IntPtr.Zero;
                return 0;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetRuntimeClassName(IntPtr thisPtr, IntPtr* className)
            {
                if (className == null) return E_POINTER;
                *className = IntPtr.Zero;
                return 0;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetTrustLevel(IntPtr thisPtr, int* trustLevel)
            {
                if (trustLevel == null) return E_POINTER;
                *trustLevel = 0; // BaseTrust
                return 0;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetName(IntPtr thisPtr, IntPtr* name)
            {
                if (name == null) return E_POINTER;
                *name = IntPtr.Zero;
                return 0;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int PutName(IntPtr thisPtr, IntPtr name) => 0;

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetEffectId(IntPtr thisPtr, Guid* id)
            {
                if (id == null) return E_POINTER;
                try
                {
                    var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
                    *id = node.EffectId;
                    return 0;
                }
                catch
                {
                    return E_FAIL;
                }
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetNamedPropertyMapping(IntPtr thisPtr, IntPtr name, uint* index, int* mapping)
            {
                return E_INVALIDARG;
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetPropertyCount(IntPtr thisPtr, uint* count)
            {
                if (count == null) return E_POINTER;
                try
                {
                    var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
                    *count = (uint)node.Properties.Length;
                    return 0;
                }
                catch
                {
                    return E_FAIL;
                }
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetProperty(IntPtr thisPtr, uint index, IntPtr* value)
            {
                if (value == null) return E_POINTER;
                *value = IntPtr.Zero;
                try
                {
                    var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
                    if (index >= node.Properties.Length || node.Properties[index] == null)
                    {
                        return E_INVALIDARG;
                    }

                    IntPtr inspectable = MarshalInspectable<object>.FromManaged(node.Properties[index]);
                    try
                    {
                        Guid iidPropVal = IidPropertyValue;
                        return Marshal.QueryInterface(inspectable, in iidPropVal, out *value);
                    }
                    finally
                    {
                        if (inspectable != IntPtr.Zero) Marshal.Release(inspectable);
                    }
                }
                catch
                {
                    return E_FAIL;
                }
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetSource(IntPtr thisPtr, uint index, IntPtr* source)
            {
                if (source == null) return E_POINTER;
                *source = IntPtr.Zero;
                try
                {
                    var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
                    if (index >= node.Sources.Length || node.Sources[index] == null)
                    {
                        return E_INVALIDARG;
                    }

                    object src = node.Sources[index];
                    if (src is D2DEffectNode childNode)
                    {
                        IntPtr childPtr = Instance.GetOrCreateComInterfaceForObject(childNode, CreateComInterfaceFlags.None);
                        try
                        {
                            Guid iidSrc = IidGraphicsEffectSource;
                            return Marshal.QueryInterface(childPtr, in iidSrc, out *source);
                        }
                        finally
                        {
                            Marshal.Release(childPtr);
                        }
                    }

                    if (src is IGraphicsEffectSource effectSource)
                    {
                        *source = MarshalInterface<IGraphicsEffectSource>.FromManaged(effectSource);
                        return *source != IntPtr.Zero ? 0 : E_INVALIDARG;
                    }

                    return E_INVALIDARG;
                }
                catch
                {
                    return E_FAIL;
                }
            }

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
            private static int GetSourceCount(IntPtr thisPtr, uint* count)
            {
                if (count == null) return E_POINTER;
                try
                {
                    var node = ComInterfaceDispatch.GetInstance<D2DEffectNode>((ComInterfaceDispatch*)thisPtr);
                    *count = (uint)node.Sources.Length;
                    return 0;
                }
                catch
                {
                    return E_FAIL;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DispatcherQueueOptions
        {
            public int dwSize;
            public int threadType;
            public int apartmentType;
        }

        [DllImport("CoreMessaging.dll")]
        private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr dispatcherQueueController);
#endif

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct HIGHCONTRAST
        {
            public uint cbSize;
            public uint dwFlags;
            public IntPtr lpszDefaultScheme;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref HIGHCONTRAST pvParam, uint fWinIni);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);
    }
}
