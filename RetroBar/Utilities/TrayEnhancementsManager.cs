using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ManagedShell;
using ManagedShell.Common.Logging;
using ManagedShell.WindowsTasks;
using ManagedShell.WindowsTray;
using Microsoft.Win32.SafeHandles;
using TrayNotifyIcon = ManagedShell.WindowsTray.NotifyIcon;

namespace RetroBar.Utilities
{
    /// <summary>
    /// Native PowerBar tray & taskbar icon enhancements:
    /// 1. Restore missing tray icons after explorer.exe restarts.
    /// 2. Automatically clean ghost tray icons when their owning process exits.
    /// 3. Refresh blurry taskbar & tray icons after RDP scale or display mode changes.
    /// 4. Silently send WM_MOUSEMOVE to tray icons on startup and Explorer restart.
    /// </summary>
    internal sealed class TrayEnhancementsManager : IDisposable
    {
        private readonly ShellManager _shellManager;
        private readonly WindowManager _windowManager;
        private readonly Dispatcher _dispatcher;
        private bool _disposed;

        // Tracked NotifyIcon event subscriptions
        private readonly HashSet<TrayNotifyIcon> _subscribedIcons = new();

        // --- Feature 1: Restore tray icons on Explorer restart ---
        private readonly Dictionary<IconIdentity, CachedTrayIcon> _iconSnapshots = new();
        private List<CachedTrayIcon> _pendingRestoreSnapshot;
        private DispatcherTimer _restoreReplayTimer;
        private DispatcherTimer _restoreVerifyTimer;
        private int _restoreRetriesRemaining;
        private int _restoreVerifyRemaining;
        private const int RestoreInitialDelayMs = 1000;
        private const int RestoreRetryDelayMs = 1500;
        private const int RestoreVerifyDelayMs = 3000;
        private const int MaxRestoreRetries = 4;
        private const int MaxRestoreVerifyAttempts = 2;

        // --- Feature 2: Tray ghost icon cleaner ---
        private readonly Dictionary<uint, ProcessOwnerWatch> _processWatches = new();
        private readonly Dictionary<uint, DispatcherTimer> _graceTimers = new();
        private DispatcherTimer _ghostPeriodicTimer;
        private const int GhostGraceDelayMs = 1500;
        private const int GhostPeriodicCheckMs = 30000;

        // --- Feature 3: Sharp icons after RDP / display change ---
        private SessionDisplayMonitorWindow _sessionWindow;
        private DispatcherTimer _remoteDpiSampleTimer;
        private DispatcherTimer _rdpSettleTimer;
        private DispatcherTimer _displayRefreshTimer;
        private uint _localDpi;
        private uint _remoteDpiMin;
        private uint _remoteDpiMax;
        private bool _awayFromConsole;
        private bool _settlingFromRdp;
        private bool _displayPendingDuringSettle;
        private bool _displayDeferredLogged;
        private uint _settleDpi;
        private int _settleTicks;
        private uint _lastRefreshedDpi;
        private long _settleStartTickMs;
        private const int RefreshDelaySeconds = 3;
        private const int RemoteDpiSampleMs = 5000;
        private const int SettleTickMs = 1000;
        private const long SettleWatchDurationMs = 60000;
        private const int FullScreenRetryMs = 5000;

        // --- Feature 4: Silent hover sweep on startup & Explorer restart ---
        private DispatcherTimer _silentHoverTimer;
        private Queue<int> _silentHoverDelaysMs;
        private string _silentHoverReason;
        private static readonly int[] StartupSilentHoverDelaysMs = [1500, 3000];
        private static readonly int[] ExplorerRestartSilentHoverDelaysMs = [2000, 3500];

        // Cached reflection handles for non-destructive icon refresh in ManagedShell
        private static readonly FieldInfo s_appWindowHIconField =
            typeof(ApplicationWindow).GetField("_hIcon", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo s_appWindowSetIconMethod =
            typeof(ApplicationWindow).GetMethod("setIcon", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo s_notifyIconOnPropertyChangedMethod =
            typeof(TrayNotifyIcon).GetMethod("OnPropertyChanged", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(string)], null);
        private static readonly FieldInfo s_explorerTrayServiceField =
            typeof(NotificationArea).GetField("_explorerTrayService", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo s_explorerTrayRunMethod =
            typeof(ExplorerTrayService).GetMethod("Run", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private readonly struct IconIdentity : IEquatable<IconIdentity>
        {
            public bool ByGuid { get; }
            public Guid Guid { get; }
            public IntPtr Hwnd { get; }
            public uint Uid { get; }

            public IconIdentity(TrayNotifyIcon icon)
            {
                if (icon.GUID != Guid.Empty)
                {
                    ByGuid = true;
                    Guid = icon.GUID;
                    Hwnd = IntPtr.Zero;
                    Uid = 0;
                }
                else
                {
                    ByGuid = false;
                    Guid = Guid.Empty;
                    Hwnd = icon.HWnd;
                    Uid = icon.UID;
                }
            }

            public bool Equals(IconIdentity other)
            {
                if (ByGuid != other.ByGuid) return false;
                return ByGuid ? Guid == other.Guid : (Hwnd == other.Hwnd && Uid == other.Uid);
            }

            public override bool Equals(object obj) => obj is IconIdentity other && Equals(other);
            public override int GetHashCode() => ByGuid ? HashCode.Combine(true, Guid) : HashCode.Combine(false, Hwnd, Uid);
        }

        private sealed class CachedTrayIcon
        {
            public IconIdentity Identity;
            public IntPtr Hwnd;
            public uint Uid;
            public Guid Guid;
            public uint CallbackMessage;
            public uint Version;
            public string Title;
            public string Path;
            public bool IsHidden;
            public bool IsPinned;
            public ImageSource Icon;
        }

        private sealed class ProcessOwnerWatch : IDisposable
        {
            public uint Pid { get; }
            public long SeenFileTime { get; }
            public string ExePath { get; set; }
            private ProcessWaitObject _waitObject;
            private RegisteredWaitHandle _registeredWait;
            private bool _disposed;

            public ProcessOwnerWatch(uint pid, long seenFileTime, ProcessWaitObject waitObject, RegisteredWaitHandle registeredWait, string exePath)
            {
                Pid = pid;
                SeenFileTime = seenFileTime;
                _waitObject = waitObject;
                _registeredWait = registeredWait;
                ExePath = exePath;
            }

            public bool HasWaitHandle => _registeredWait != null;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _registeredWait?.Unregister(null); } catch { }
                _registeredWait = null;
                try { _waitObject?.Dispose(); } catch { }
                _waitObject = null;
            }
        }

        public TrayEnhancementsManager(ShellManager shellManager, WindowManager windowManager, Dispatcher dispatcher)
        {
            _shellManager = shellManager ?? throw new ArgumentNullException(nameof(shellManager));
            _windowManager = windowManager ?? throw new ArgumentNullException(nameof(windowManager));
            _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;

            _shellManager.NotificationArea.TrayIcons.CollectionChanged += TrayIcons_CollectionChanged;
            Settings.Instance.PropertyChanged += Settings_PropertyChanged;

            // Subscribe and capture all currently existing tray icons
            SyncExistingTrayIcons();
            UpdateGhostCleanerState();
            UpdateSessionDisplayMonitorState();

            if (Settings.Instance.SilentHoverTrayIconsOnStartup)
            {
                ScheduleSilentHoverSweep("startup", StartupSilentHoverDelaysMs);
            }
        }

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_disposed) return;

            if (e.PropertyName == nameof(Settings.CleanGhostTrayIcons))
            {
                UpdateGhostCleanerState();
            }
            else if (e.PropertyName == nameof(Settings.RefreshIconsAfterRdpOrDisplayChange))
            {
                UpdateSessionDisplayMonitorState();
            }
            else if (e.PropertyName == nameof(Settings.RestoreTrayIconsOnExplorerRestart))
            {
                if (Settings.Instance.RestoreTrayIconsOnExplorerRestart)
                {
                    SyncExistingTrayIcons();
                }
                else
                {
                    StopRestoreTimers();
                    _pendingRestoreSnapshot = null;
                }
            }
            else if (e.PropertyName == nameof(Settings.SilentHoverTrayIconsOnStartup))
            {
                if (Settings.Instance.SilentHoverTrayIconsOnStartup)
                {
                    ScheduleSilentHoverSweep("setting enabled", [250]);
                }
                else
                {
                    StopSilentHoverTimer();
                }
            }
        }

        #region Tray Icon Tracking (Shared by Restore & Ghost Cleaner)

        private void SyncExistingTrayIcons()
        {
            var icons = _shellManager.NotificationArea.TrayIcons;
            for (int i = 0; i < icons.Count; i++)
            {
                TrackNotifyIcon(icons[i]);
            }
        }

        private void TrayIcons_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (_disposed) return;

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                UnsubscribeAllIcons();
                SyncExistingTrayIcons();
                return;
            }

            if (e.OldItems != null)
            {
                foreach (object item in e.OldItems)
                {
                    if (item is TrayNotifyIcon oldIcon)
                    {
                        UntrackNotifyIcon(oldIcon);
                    }
                }
            }

            if (e.NewItems != null)
            {
                foreach (object item in e.NewItems)
                {
                    if (item is TrayNotifyIcon newIcon)
                    {
                        TrackNotifyIcon(newIcon);
                    }
                }
            }
        }

        private void TrackNotifyIcon(TrayNotifyIcon icon)
        {
            if (icon == null) return;

            if (_subscribedIcons.Add(icon))
            {
                icon.PropertyChanged += NotifyIcon_PropertyChanged;
            }

            if (Settings.Instance.RestoreTrayIconsOnExplorerRestart)
            {
                UpdateIconSnapshot(icon);
            }

            if (Settings.Instance.CleanGhostTrayIcons)
            {
                EnsureProcessWatchForIcon(icon);
            }
        }

        private void UntrackNotifyIcon(TrayNotifyIcon icon)
        {
            if (icon == null) return;

            if (_subscribedIcons.Remove(icon))
            {
                icon.PropertyChanged -= NotifyIcon_PropertyChanged;
            }

            // If the owning window is gone, drop its restore snapshot so dead apps aren't restored later.
            // If the window is still alive and we're NOT mid-Explorer-restart, it was an intentional NIM_DELETE.
            if (icon.HWnd == IntPtr.Zero || !IsWindow(icon.HWnd) || _pendingRestoreSnapshot == null)
            {
                _iconSnapshots.Remove(new IconIdentity(icon));
            }
        }

        private void UnsubscribeAllIcons()
        {
            foreach (TrayNotifyIcon icon in _subscribedIcons)
            {
                icon.PropertyChanged -= NotifyIcon_PropertyChanged;
            }
            _subscribedIcons.Clear();
        }

        private void NotifyIcon_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_disposed || sender is not TrayNotifyIcon icon) return;

            if (Settings.Instance.RestoreTrayIconsOnExplorerRestart)
            {
                UpdateIconSnapshot(icon);
            }

            if (Settings.Instance.CleanGhostTrayIcons && e.PropertyName == nameof(TrayNotifyIcon.HWnd))
            {
                EnsureProcessWatchForIcon(icon);
            }
        }

        #endregion

        #region Feature 1: Restore Tray Icons on Explorer Restart

        private void UpdateIconSnapshot(TrayNotifyIcon icon)
        {
            if (icon.HWnd == IntPtr.Zero || !IsWindow(icon.HWnd))
            {
                return;
            }

            var key = new IconIdentity(icon);
            ImageSource frozenIcon = CloneFrozenImage(icon.Icon);

            _iconSnapshots[key] = new CachedTrayIcon
            {
                Identity = key,
                Hwnd = icon.HWnd,
                Uid = icon.UID,
                Guid = icon.GUID,
                CallbackMessage = icon.CallbackMessage,
                Version = icon.Version,
                Title = icon.Title ?? string.Empty,
                Path = icon.Path ?? string.Empty,
                IsHidden = icon.IsHidden,
                IsPinned = icon.IsPinned,
                Icon = frozenIcon ?? (_iconSnapshots.TryGetValue(key, out var prev) ? prev.Icon : null),
            };
        }

        public void OnExplorerRestarted()
        {
            if (_disposed)
            {
                return;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (Settings.Instance.SilentHoverTrayIconsOnStartup)
                {
                    ScheduleSilentHoverSweep("Explorer restart", ExplorerRestartSilentHoverDelaysMs);
                }

                if (!Settings.Instance.RestoreTrayIconsOnExplorerRestart)
                {
                    return;
                }

                // Refresh snapshot with any live icons currently visible before Explorer finishes resetting
                SyncExistingTrayIcons();

                var liveSnapshot = new List<CachedTrayIcon>();
                var deadKeys = new List<IconIdentity>();
                foreach (var kvp in _iconSnapshots)
                {
                    if (kvp.Value.Hwnd != IntPtr.Zero && IsWindow(kvp.Value.Hwnd))
                    {
                        liveSnapshot.Add(kvp.Value);
                    }
                    else
                    {
                        deadKeys.Add(kvp.Key);
                    }
                }

                for (int i = 0; i < deadKeys.Count; i++)
                {
                    _iconSnapshots.Remove(deadKeys[i]);
                }

                if (liveSnapshot.Count == 0)
                {
                    return;
                }

                StopRestoreTimers();
                _pendingRestoreSnapshot = liveSnapshot;
                _restoreRetriesRemaining = MaxRestoreRetries;
                _restoreVerifyRemaining = MaxRestoreVerifyAttempts;

                _restoreReplayTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(RestoreInitialDelayMs)
                };
                _restoreReplayTimer.Tick += RestoreReplayTimer_Tick;
                _restoreReplayTimer.Start();

                ShellLogger.Info($"TrayEnhancementsManager: Explorer restarted; watching {liveSnapshot.Count} live tray icon(s) for restoration");
            });
        }

        private void RestoreReplayTimer_Tick(object sender, EventArgs e)
        {
            if (_restoreReplayTimer != null)
            {
                _restoreReplayTimer.Stop();
            }

            if (_disposed || !Settings.Instance.RestoreTrayIconsOnExplorerRestart || _pendingRestoreSnapshot == null)
            {
                StopRestoreTimers();
                return;
            }

            int restored = RestoreMissingIconsFromSnapshot(_pendingRestoreSnapshot, out bool anyStillMissing);

            if (anyStillMissing && _restoreRetriesRemaining > 0)
            {
                _restoreRetriesRemaining--;
                _restoreReplayTimer.Interval = TimeSpan.FromMilliseconds(RestoreRetryDelayMs);
                _restoreReplayTimer.Start();
                return;
            }

            if (restored > 0 && _restoreVerifyRemaining > 0)
            {
                ScheduleRestoreVerify();
            }
            else
            {
                StopRestoreTimers();
                _pendingRestoreSnapshot = null;
            }
        }

        private void ScheduleRestoreVerify()
        {
            if (_restoreVerifyTimer != null)
            {
                _restoreVerifyTimer.Stop();
                _restoreVerifyTimer.Tick -= RestoreVerifyTimer_Tick;
            }

            _restoreVerifyTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(RestoreVerifyDelayMs)
            };
            _restoreVerifyTimer.Tick += RestoreVerifyTimer_Tick;
            _restoreVerifyTimer.Start();
        }

        private void RestoreVerifyTimer_Tick(object sender, EventArgs e)
        {
            _restoreVerifyTimer?.Stop();

            if (_disposed || !Settings.Instance.RestoreTrayIconsOnExplorerRestart || _pendingRestoreSnapshot == null)
            {
                StopRestoreTimers();
                return;
            }

            int readded = RestoreMissingIconsFromSnapshot(_pendingRestoreSnapshot, out bool anyStillMissing);
            _restoreVerifyRemaining--;

            if ((readded > 0 || anyStillMissing) && _restoreVerifyRemaining > 0)
            {
                _restoreVerifyTimer?.Start();
            }
            else
            {
                StopRestoreTimers();
                _pendingRestoreSnapshot = null;
            }
        }

        private int RestoreMissingIconsFromSnapshot(List<CachedTrayIcon> snapshot, out bool anyStillMissing)
        {
            anyStillMissing = false;
            int restoredCount = 0;
            var currentIcons = _shellManager.NotificationArea.TrayIcons;

            var presentKeys = new HashSet<IconIdentity>();
            for (int i = 0; i < currentIcons.Count; i++)
            {
                presentKeys.Add(new IconIdentity(currentIcons[i]));
            }

            foreach (CachedTrayIcon cached in snapshot)
            {
                if (cached.Hwnd == IntPtr.Zero || !IsWindow(cached.Hwnd))
                {
                    continue;
                }

                if (presentKeys.Contains(cached.Identity))
                {
                    continue;
                }

                // Attempt 1: Replay Shell_NotifyIconW(NIM_ADD) for non-GUID icons so both ManagedShell and Explorer receive it
                bool replayedViaShell = false;
                if (!cached.Identity.ByGuid)
                {
                    replayedViaShell = TryReplayNotifyIconAdd(cached);
                }

                // Re-check if ManagedShell's TrayService picked up the replayed icon
                bool nowPresent = false;
                for (int i = 0; i < currentIcons.Count; i++)
                {
                    if (new IconIdentity(currentIcons[i]).Equals(cached.Identity))
                    {
                        nowPresent = true;
                        break;
                    }
                }

                // Attempt 2: Direct restore into ManagedShell's NotificationArea.TrayIcons (covers GUID icons & elevated apps)
                if (!nowPresent)
                {
                    try
                    {
                        var restoredIcon = new TrayNotifyIcon(_shellManager.NotificationArea, cached.Hwnd)
                        {
                            UID = cached.Uid,
                            GUID = cached.Guid,
                            CallbackMessage = cached.CallbackMessage,
                            Version = cached.Version,
                            Title = cached.Title,
                            Path = cached.Path,
                            IsHidden = cached.IsHidden,
                            IsPinned = cached.IsPinned,
                            Icon = cached.Icon,
                        };
                        currentIcons.Add(restoredIcon);
                        nowPresent = true;
                    }
                    catch (Exception ex)
                    {
                        ShellLogger.Warning($"TrayEnhancementsManager: Failed direct restore of '{cached.Title}': {ex.Message}");
                    }
                }

                if (nowPresent)
                {
                    restoredCount++;
                    presentKeys.Add(cached.Identity);
                    ShellLogger.Info($"TrayEnhancementsManager: Restored tray icon '{cached.Title}' ({cached.Path}) via {(replayedViaShell ? "Shell_NotifyIcon" : "NotificationArea")}");
                }
                else
                {
                    anyStillMissing = true;
                }
            }

            return restoredCount;
        }

        private static bool TryReplayNotifyIconAdd(CachedTrayIcon cached)
        {
            IntPtr hIcon = IntPtr.Zero;
            try
            {
                hIcon = CreateHIconFromImageSource(cached.Icon);

                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = cached.Hwnd,
                    uID = cached.Uid,
                    uFlags = NIF_MESSAGE | NIF_TIP | (hIcon != IntPtr.Zero ? NIF_ICON : 0u),
                    uCallbackMessage = cached.CallbackMessage,
                    hIcon = hIcon,
                    szTip = Truncate(cached.Title, 127),
                    dwState = cached.IsHidden ? NIS_HIDDEN : 0u,
                    dwStateMask = NIS_HIDDEN,
                    uTimeoutOrVersion = cached.Version,
                };

                if (cached.IsHidden)
                {
                    nid.uFlags |= NIF_STATE;
                }

                bool ok = Shell_NotifyIconW(NIM_ADD, ref nid);
                if (ok && cached.Version > 0)
                {
                    var verNid = new NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                        hWnd = cached.Hwnd,
                        uID = cached.Uid,
                        uTimeoutOrVersion = cached.Version,
                    };
                    Shell_NotifyIconW(NIM_SETVERSION, ref verNid);
                }

                return ok;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hIcon != IntPtr.Zero)
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void StopRestoreTimers()
        {
            if (_restoreReplayTimer != null)
            {
                _restoreReplayTimer.Stop();
                _restoreReplayTimer.Tick -= RestoreReplayTimer_Tick;
                _restoreReplayTimer = null;
            }

            if (_restoreVerifyTimer != null)
            {
                _restoreVerifyTimer.Stop();
                _restoreVerifyTimer.Tick -= RestoreVerifyTimer_Tick;
                _restoreVerifyTimer = null;
            }
        }

        #endregion

        #region Feature 2: Tray Ghost Icon Cleaner

        private void UpdateGhostCleanerState()
        {
            if (!Settings.Instance.CleanGhostTrayIcons)
            {
                StopGhostCleaner();
                return;
            }

            // Register OS process-exit waits for all currently active tray icons
            SyncExistingTrayIcons();

            if (_ghostPeriodicTimer == null)
            {
                _ghostPeriodicTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(GhostPeriodicCheckMs)
                };
                _ghostPeriodicTimer.Tick += GhostPeriodicTimer_Tick;
                _ghostPeriodicTimer.Start();
            }
        }

        private void StopGhostCleaner()
        {
            if (_ghostPeriodicTimer != null)
            {
                _ghostPeriodicTimer.Stop();
                _ghostPeriodicTimer.Tick -= GhostPeriodicTimer_Tick;
                _ghostPeriodicTimer = null;
            }

            foreach (var timer in _graceTimers.Values)
            {
                timer.Stop();
            }
            _graceTimers.Clear();

            foreach (var watch in _processWatches.Values)
            {
                watch.Dispose();
            }
            _processWatches.Clear();
        }

        private void EnsureProcessWatchForIcon(TrayNotifyIcon icon)
        {
            if (_disposed || !Settings.Instance.CleanGhostTrayIcons || icon.HWnd == IntPtr.Zero)
            {
                return;
            }

            if (!IsWindow(icon.HWnd))
            {
                // Already dead on arrival — schedule quick cleanup
                ScheduleGhostSweepForDeadIcons("owner already gone");
                return;
            }

            GetWindowThreadProcessId(icon.HWnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return;
            }

            if (_processWatches.TryGetValue(pid, out ProcessOwnerWatch existing))
            {
                // Guard against PID reuse if existing watch had no active wait or exited
                if (existing.HasWaitHandle)
                {
                    return;
                }
                existing.Dispose();
                _processWatches.Remove(pid);
            }

            long seenFt = DateTime.UtcNow.ToFileTimeUtc();
            IntPtr rawHandle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (rawHandle == IntPtr.Zero)
            {
                // Elevated or protected process — periodic IsWindow check covers it
                return;
            }

            var safeHandle = new SafeWaitHandle(rawHandle, ownsHandle: true);
            string exePath = icon.Path ?? "?";

            if (GetProcessTimes(safeHandle, out long createdFt, out _, out _, out _) && createdFt > seenFt)
            {
                // PID was already reused by a newer process
                safeHandle.Dispose();
                return;
            }

            uint pathLen = 260;
            char[] pathBuf = new char[pathLen];
            if (QueryFullProcessImageNameW(safeHandle, 0, pathBuf, ref pathLen) && pathLen > 0)
            {
                exePath = new string(pathBuf, 0, (int)pathLen);
            }

            ProcessWaitObject waitObj = null;
            try
            {
                waitObj = new ProcessWaitObject(safeHandle);
                RegisteredWaitHandle regWait = ThreadPool.RegisterWaitForSingleObject(
                    waitObj,
                    OnTrackedProcessExited,
                    pid,
                    Timeout.Infinite,
                    executeOnlyOnce: true);

                _processWatches[pid] = new ProcessOwnerWatch(pid, seenFt, waitObj, regWait, exePath);
            }
            catch
            {
                if (waitObj != null)
                {
                    waitObj.Dispose();
                }
                else
                {
                    safeHandle.Dispose();
                }
            }
        }

        private sealed class ProcessWaitObject : WaitHandle
        {
            public ProcessWaitObject(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }

        private void OnTrackedProcessExited(object state, bool timedOut)
        {
            if (_disposed || state is not uint pid)
            {
                return;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || !Settings.Instance.CleanGhostTrayIcons)
                {
                    return;
                }

                if (_graceTimers.ContainsKey(pid))
                {
                    return;
                }

                // Short grace period (1.5s) in case the app restarts and reclaims its icon
                var graceTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(GhostGraceDelayMs)
                };
                graceTimer.Tick += (_, _) =>
                {
                    graceTimer.Stop();
                    _graceTimers.Remove(pid);

                    if (_disposed || !Settings.Instance.CleanGhostTrayIcons)
                    {
                        return;
                    }

                    string exePath = "?";
                    if (_processWatches.TryGetValue(pid, out ProcessOwnerWatch watch))
                    {
                        exePath = watch.ExePath;
                        watch.Dispose();
                        _processWatches.Remove(pid);
                    }

                    CleanGhostIcons($"owner exited (pid {pid}, {exePath})");
                };
                _graceTimers[pid] = graceTimer;
                graceTimer.Start();
            });
        }

        private void GhostPeriodicTimer_Tick(object sender, EventArgs e)
        {
            if (_disposed || !Settings.Instance.CleanGhostTrayIcons)
            {
                return;
            }

            CleanGhostIcons("periodic check");
        }

        private void ScheduleGhostSweepForDeadIcons(string reason)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_disposed && Settings.Instance.CleanGhostTrayIcons)
                {
                    CleanGhostIcons(reason);
                }
            }));
        }

        private void CleanGhostIcons(string reason)
        {
            var icons = _shellManager.NotificationArea.TrayIcons;
            var ghosts = new List<TrayNotifyIcon>();

            for (int i = 0; i < icons.Count; i++)
            {
                TrayNotifyIcon icon = icons[i];
                if (icon.HWnd != IntPtr.Zero && !IsWindow(icon.HWnd))
                {
                    ghosts.Add(icon);
                }
            }

            foreach (TrayNotifyIcon ghost in ghosts)
            {
                try
                {
                    // Remove from ManagedShell's NotificationArea immediately
                    icons.Remove(ghost);

                    _iconSnapshots.Remove(new IconIdentity(ghost));

                    // Also send NIM_DELETE so Explorer's hidden tray cleans up the ghost too
                    var nid = new NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                        hWnd = ghost.HWnd,
                        uID = ghost.UID,
                    };
                    if (ghost.GUID != Guid.Empty)
                    {
                        nid.uFlags = NIF_GUID;
                        nid.guidItem = ghost.GUID;
                    }
                    Shell_NotifyIconW(NIM_DELETE, ref nid);

                    ShellLogger.Info($"TrayEnhancementsManager: Removed ghost tray icon '{ghost.Title}' ({ghost.Path}) [{reason}]");
                }
                catch (Exception ex)
                {
                    ShellLogger.Warning($"TrayEnhancementsManager: Failed to remove ghost icon '{ghost.Title}': {ex.Message}");
                }
            }

            // Prune process watches that no longer have any live icons in the tray
            if (_processWatches.Count > 0)
            {
                var livePids = new HashSet<uint>();
                for (int i = 0; i < icons.Count; i++)
                {
                    IntPtr hwnd = icons[i].HWnd;
                    if (hwnd != IntPtr.Zero && IsWindow(hwnd))
                    {
                        GetWindowThreadProcessId(hwnd, out uint livePid);
                        if (livePid != 0)
                        {
                            livePids.Add(livePid);
                        }
                    }
                }

                var stalePids = new List<uint>();
                foreach (uint watchedPid in _processWatches.Keys)
                {
                    if (!livePids.Contains(watchedPid))
                    {
                        stalePids.Add(watchedPid);
                    }
                }

                for (int i = 0; i < stalePids.Count; i++)
                {
                    uint stalePid = stalePids[i];
                    _processWatches[stalePid].Dispose();
                    _processWatches.Remove(stalePid);
                }
            }
        }

        #endregion

        #region Feature 3: Sharp Taskbar & Tray Icons After RDP / Display Change

        private void UpdateSessionDisplayMonitorState()
        {
            if (!Settings.Instance.RefreshIconsAfterRdpOrDisplayChange)
            {
                StopSessionDisplayMonitor();
                return;
            }

            if (_sessionWindow == null)
            {
                _sessionWindow = new SessionDisplayMonitorWindow(this);
                _localDpi = GetCurrentTaskbarDpi();

                // If PowerBar launched inside an already-active remote session, begin sampling its DPI
                if (GetSystemMetrics(SM_REMOTESESSION) != 0)
                {
                    _awayFromConsole = true;
                    _remoteDpiMin = _remoteDpiMax = _localDpi;
                    StartRemoteDpiSampler();
                }
            }
        }

        private void StopSessionDisplayMonitor()
        {
            StopRemoteDpiSampler();
            StopRdpSettleTimer();
            StopDisplayRefreshTimer();

            _settlingFromRdp = false;
            _displayPendingDuringSettle = false;
            _awayFromConsole = false;

            _sessionWindow?.Dispose();
            _sessionWindow = null;
        }

        private void OnWtsSessionChange(int eventType)
        {
            if (_disposed || !Settings.Instance.RefreshIconsAfterRdpOrDisplayChange)
            {
                return;
            }

            if (eventType == WTS_CONSOLE_CONNECT || eventType == WTS_REMOTE_DISCONNECT)
            {
                StopRemoteDpiSampler();
            }

            if (eventType == WTS_REMOTE_CONNECT)
            {
                if (_remoteDpiMax == 0)
                {
                    _localDpi = GetCurrentTaskbarDpi();
                }

                _awayFromConsole = true;
                _remoteDpiMin = _remoteDpiMax = 0;
                _settlingFromRdp = false;
                _displayPendingDuringSettle = false;
                StopRdpSettleTimer();
                StopDisplayRefreshTimer();
                StartRemoteDpiSampler();
            }
            else if (eventType == WTS_CONSOLE_CONNECT && _awayFromConsole)
            {
                _awayFromConsole = false;
                StartRdpSettleWatch();
            }
        }

        private void OnDisplayChanged()
        {
            if (_disposed || !Settings.Instance.RefreshIconsAfterRdpOrDisplayChange)
            {
                return;
            }

            if (GetSystemMetrics(SM_REMOTESESSION) != 0)
            {
                return;
            }

            if (_settlingFromRdp)
            {
                _displayPendingDuringSettle = true;
                return;
            }

            _displayDeferredLogged = false;
            StartDisplayRefreshTimer(TimeSpan.FromSeconds(RefreshDelaySeconds));
        }

        private void StartRemoteDpiSampler()
        {
            StopRemoteDpiSampler();
            _remoteDpiSampleTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(RemoteDpiSampleMs)
            };
            _remoteDpiSampleTimer.Tick += (_, _) =>
            {
                if (_disposed) return;
                uint dpi = GetCurrentTaskbarDpi();
                if (_remoteDpiMax == 0 || dpi < _remoteDpiMin) _remoteDpiMin = dpi;
                if (dpi > _remoteDpiMax) _remoteDpiMax = dpi;
            };
            _remoteDpiSampleTimer.Start();
        }

        private void StopRemoteDpiSampler()
        {
            if (_remoteDpiSampleTimer != null)
            {
                _remoteDpiSampleTimer.Stop();
                _remoteDpiSampleTimer = null;
            }
        }

        private void StartRdpSettleWatch()
        {
            StopRdpSettleTimer();
            StopDisplayRefreshTimer();

            _settleDpi = 0;
            _settleTicks = 0;
            _lastRefreshedDpi = 0;
            _settleStartTickMs = Environment.TickCount64;
            _settlingFromRdp = true;

            _rdpSettleTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(SettleTickMs)
            };
            _rdpSettleTimer.Tick += RdpSettleTimer_Tick;
            _rdpSettleTimer.Start();
        }

        private void StopRdpSettleTimer()
        {
            if (_rdpSettleTimer != null)
            {
                _rdpSettleTimer.Stop();
                _rdpSettleTimer.Tick -= RdpSettleTimer_Tick;
                _rdpSettleTimer = null;
            }
        }

        private void RdpSettleTimer_Tick(object sender, EventArgs e)
        {
            if (_disposed || !Settings.Instance.RefreshIconsAfterRdpOrDisplayChange)
            {
                StopRdpSettleTimer();
                _settlingFromRdp = false;
                return;
            }

            uint dpi = GetCurrentTaskbarDpi();
            if (dpi != _settleDpi)
            {
                _settleDpi = dpi;
                _settleTicks = 0;
            }
            else
            {
                _settleTicks++;
            }

            long elapsedMs = Environment.TickCount64 - _settleStartTickMs;
            bool watchOver = elapsedMs >= SettleWatchDurationMs;
            bool remoteScale = _remoteDpiMax > 0 && dpi >= _remoteDpiMin && dpi <= _remoteDpiMax;
            bool lingering = !watchOver && remoteScale && dpi != _localDpi;

            if (dpi != _lastRefreshedDpi && !lingering && _settleTicks >= RefreshDelaySeconds)
            {
                if (_lastRefreshedDpi == 0 && _remoteDpiMin == dpi && _remoteDpiMax == dpi)
                {
                    ShellLogger.Info($"TrayEnhancementsManager: Returned from RDP with unchanged DPI ({dpi}); skipping icon refresh");
                    _lastRefreshedDpi = dpi;
                    _displayPendingDuringSettle = false;
                }
                else
                {
                    RefreshTaskbarAndTrayIcons("returned from remote session", dpi);
                    _lastRefreshedDpi = dpi;
                    _displayPendingDuringSettle = false;
                }
            }

            if (watchOver && (_lastRefreshedDpi == dpi || elapsedMs >= 2 * SettleWatchDurationMs))
            {
                StopRdpSettleTimer();
                _settlingFromRdp = false;
                _remoteDpiMin = _remoteDpiMax = 0;

                if (_displayPendingDuringSettle)
                {
                    _displayPendingDuringSettle = false;
                    _displayDeferredLogged = false;
                    StartDisplayRefreshTimer(TimeSpan.FromSeconds(RefreshDelaySeconds));
                }
            }
        }

        private void StartDisplayRefreshTimer(TimeSpan delay)
        {
            StopDisplayRefreshTimer();
            _displayRefreshTimer = new DispatcherTimer { Interval = delay };
            _displayRefreshTimer.Tick += DisplayRefreshTimer_Tick;
            _displayRefreshTimer.Start();
        }

        private void StopDisplayRefreshTimer()
        {
            if (_displayRefreshTimer != null)
            {
                _displayRefreshTimer.Stop();
                _displayRefreshTimer.Tick -= DisplayRefreshTimer_Tick;
                _displayRefreshTimer = null;
            }
        }

        private void DisplayRefreshTimer_Tick(object sender, EventArgs e)
        {
            StopDisplayRefreshTimer();

            if (_disposed || !Settings.Instance.RefreshIconsAfterRdpOrDisplayChange || _settlingFromRdp || GetSystemMetrics(SM_REMOTESESSION) != 0)
            {
                return;
            }

            // Defer while a full-screen game or presentation is active
            if (IsFullScreenAppRunning())
            {
                if (!_displayDeferredLogged)
                {
                    _displayDeferredLogged = true;
                    ShellLogger.Info("TrayEnhancementsManager: Display mode changed; waiting for full-screen application to finish before refreshing icons");
                }
                StartDisplayRefreshTimer(TimeSpan.FromMilliseconds(FullScreenRetryMs));
                return;
            }

            RefreshTaskbarAndTrayIcons("display mode changed", GetCurrentTaskbarDpi());
        }

        private void RefreshTaskbarAndTrayIcons(string reason, uint dpi)
        {
            int refreshedWindows = 0;
            int refreshedTrayIcons = 0;

            try
            {
                // 1. Force all live taskbar ApplicationWindow buttons to re-extract crisp icons at the current DPI
                foreach (ApplicationWindow win in _shellManager.Tasks.GroupedWindows)
                {
                    if (win == null || win.Handle == IntPtr.Zero || !IsWindow(win.Handle))
                    {
                        continue;
                    }

                    try
                    {
                        s_appWindowHIconField?.SetValue(win, IntPtr.Zero);
                        s_appWindowSetIconMethod?.Invoke(win, null);
                        refreshedWindows++;
                    }
                    catch
                    { }
                }

                // 2. Refresh tray icons from Explorer's toolbar if available, and force WPF re-rasterization
                try
                {
                    object explorerTray = s_explorerTrayServiceField?.GetValue(_shellManager.NotificationArea);
                    if (explorerTray != null)
                    {
                        s_explorerTrayRunMethod?.Invoke(explorerTray, null);
                    }
                }
                catch
                { }

                var trayIcons = _shellManager.NotificationArea.TrayIcons;
                for (int i = 0; i < trayIcons.Count; i++)
                {
                    TrayNotifyIcon icon = trayIcons[i];
                    if (icon == null) continue;
                    if (icon.HWnd != IntPtr.Zero && !IsWindow(icon.HWnd)) continue;

                    try
                    {
                        s_notifyIconOnPropertyChangedMethod?.Invoke(icon, [nameof(TrayNotifyIcon.Icon)]);
                        refreshedTrayIcons++;
                    }
                    catch
                    { }
                }

                // Update primary taskbar tray host geometry at the new DPI
                _windowManager.GetPrimaryTaskbar()?.SetTrayHost();

                ShellLogger.Info($"TrayEnhancementsManager: Refreshed icons ({reason}): DPI {dpi}, remote DPI {_remoteDpiMin}-{_remoteDpiMax}, task windows {refreshedWindows}, tray icons {refreshedTrayIcons}");
            }
            catch (Exception ex)
            {
                ShellLogger.Warning($"TrayEnhancementsManager: Error refreshing icons ({reason}): {ex.Message}");
            }
        }

        private uint GetCurrentTaskbarDpi()
        {
            try
            {
                Taskbar primary = _windowManager.GetPrimaryTaskbar();
                if (primary != null && primary.Handle != IntPtr.Zero)
                {
                    uint winDpi = GetDpiForWindow(primary.Handle);
                    if (winDpi > 0) return winDpi;
                }
            }
            catch
            { }

            uint sysDpi = GetDpiForSystem();
            return sysDpi > 0 ? sysDpi : 96u;
        }

        private static bool IsFullScreenAppRunning()
        {
            try
            {
                if (SHQueryUserNotificationState(out int state) == 0)
                {
                    return state == QUNS_BUSY || state == QUNS_RUNNING_D3D_FULL_SCREEN || state == QUNS_PRESENTATION_MODE;
                }
            }
            catch
            { }

            return false;
        }

        private sealed class SessionDisplayMonitorWindow : NativeWindow, IDisposable
        {
            private readonly TrayEnhancementsManager _owner;
            private bool _wtsRegistered;
            private bool _disposed;

            public SessionDisplayMonitorWindow(TrayEnhancementsManager owner)
            {
                _owner = owner;
                CreateHandle(new CreateParams());
                if (Handle != IntPtr.Zero)
                {
                    _wtsRegistered = WTSRegisterSessionNotification(Handle, NOTIFY_FOR_THIS_SESSION);
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (!_disposed)
                {
                    if (m.Msg == WM_WTSSESSION_CHANGE)
                    {
                        int eventType = m.WParam.ToInt32();
                        _owner._dispatcher.BeginInvoke(() => _owner.OnWtsSessionChange(eventType));
                    }
                    else if (m.Msg == WM_DISPLAYCHANGE)
                    {
                        _owner._dispatcher.BeginInvoke(() => _owner.OnDisplayChanged());
                    }
                }

                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                if (_wtsRegistered && Handle != IntPtr.Zero)
                {
                    try { WTSUnRegisterSessionNotification(Handle); } catch { }
                    _wtsRegistered = false;
                }

                if (Handle != IntPtr.Zero)
                {
                    DestroyHandle();
                }
            }
        }

        #endregion

        #region Feature 4: Silent Hover Sweep on Startup & Explorer Restart

        private void ScheduleSilentHoverSweep(string reason, int[] stepDelaysMs)
        {
            if (_disposed || !Settings.Instance.SilentHoverTrayIconsOnStartup || stepDelaysMs == null || stepDelaysMs.Length == 0)
            {
                return;
            }

            StopSilentHoverTimer();
            _silentHoverReason = reason;
            _silentHoverDelaysMs = new Queue<int>(stepDelaysMs);
            StartNextSilentHoverStep();
        }

        private void StartNextSilentHoverStep()
        {
            if (_disposed || !Settings.Instance.SilentHoverTrayIconsOnStartup || _silentHoverDelaysMs == null || _silentHoverDelaysMs.Count == 0)
            {
                StopSilentHoverTimer();
                return;
            }

            int delayMs = _silentHoverDelaysMs.Dequeue();
            _silentHoverTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            _silentHoverTimer.Tick += SilentHoverTimer_Tick;
            _silentHoverTimer.Start();
        }

        private void SilentHoverTimer_Tick(object sender, EventArgs e)
        {
            if (_silentHoverTimer != null)
            {
                _silentHoverTimer.Stop();
                _silentHoverTimer.Tick -= SilentHoverTimer_Tick;
                _silentHoverTimer = null;
            }

            if (_disposed || !Settings.Instance.SilentHoverTrayIconsOnStartup)
            {
                StopSilentHoverTimer();
                return;
            }

            RunSilentHoverSweep(_silentHoverReason);
            StartNextSilentHoverStep();
        }

        private void RunSilentHoverSweep(string reason)
        {
            var trayIcons = _shellManager.NotificationArea.TrayIcons;
            if (trayIcons.Count == 0)
            {
                return;
            }

            // Snapshot because a hovered icon (e.g. an AHK tray consolidator) may NIM_DELETE other icons
            var snapshot = new TrayNotifyIcon[trayIcons.Count];
            trayIcons.CopyTo(snapshot, 0);

            int hoveredCount = 0;
            for (int i = 0; i < snapshot.Length; i++)
            {
                TrayNotifyIcon icon = snapshot[i];
                if (icon == null || icon.HWnd == IntPtr.Zero || icon.CallbackMessage == 0)
                {
                    continue;
                }

                if (!IsWindow(icon.HWnd))
                {
                    continue;
                }

                try
                {
                    uint dwPos = 0;
                    if (icon.Placement.Right > 0 && icon.Placement.Bottom > 0)
                    {
                        int x = icon.Placement.Left + (icon.Placement.Right / 2);
                        int y = icon.Placement.Top + (icon.Placement.Bottom / 2);
                        dwPos = ((uint)(ushort)(short)y << 16) | (ushort)(short)x;
                    }

                    // Send only WM_MOUSEMOVE via ManagedShell's IconMouseMove (no NIN_POPUPOPEN / WM_MOUSEHOVER)
                    icon.IconMouseMove(dwPos);
                    hoveredCount++;
                }
                catch
                { }
            }

            ShellLogger.Info($"TrayEnhancementsManager: Silently hovered {hoveredCount} tray icon(s) ({reason})");
        }

        private void StopSilentHoverTimer()
        {
            if (_silentHoverTimer != null)
            {
                _silentHoverTimer.Stop();
                _silentHoverTimer.Tick -= SilentHoverTimer_Tick;
                _silentHoverTimer = null;
            }

            _silentHoverDelaysMs = null;
            _silentHoverReason = null;
        }

        #endregion

        #region Icon Conversion Helpers

        private static ImageSource CloneFrozenImage(ImageSource source)
        {
            if (source == null) return null;
            if (source.IsFrozen) return source;
            try
            {
                if (source.CanFreeze)
                {
                    ImageSource clone = source.Clone();
                    clone.Freeze();
                    return clone;
                }
            }
            catch
            { }
            return source;
        }

        private static IntPtr CreateHIconFromImageSource(ImageSource source)
        {
            if (source is not BitmapSource bitmapSource || bitmapSource.PixelWidth <= 0 || bitmapSource.PixelHeight <= 0)
            {
                return IntPtr.Zero;
            }

            BitmapSource bgra = bitmapSource.Format == PixelFormats.Bgra32
                ? bitmapSource
                : new FormatConvertedBitmap(bitmapSource, PixelFormats.Bgra32, null, 0);

            int width = Math.Clamp(bgra.PixelWidth, 1, 256);
            int height = Math.Clamp(bgra.PixelHeight, 1, 256);
            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            bgra.CopyPixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                }
            };

            IntPtr hbmColor = IntPtr.Zero;
            IntPtr hbmMask = IntPtr.Zero;
            IntPtr hdc = GetDC(IntPtr.Zero);
            try
            {
                if (hdc == IntPtr.Zero) return IntPtr.Zero;
                hbmColor = CreateDIBSection(hdc, ref bmi, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
                if (hbmColor == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;

                Marshal.Copy(pixels, 0, bits, pixels.Length);
                int maskStride = ((width + 15) / 16) * 2;
                byte[] zeroMask = new byte[maskStride * height];
                hbmMask = CreateBitmap(width, height, 1, 1, zeroMask);
                if (hbmMask == IntPtr.Zero) return IntPtr.Zero;

                var ii = new ICONINFO
                {
                    fIcon = true,
                    xHotspot = 0,
                    yHotspot = 0,
                    hbmMask = hbmMask,
                    hbmColor = hbmColor,
                };
                return CreateIconIndirect(ref ii);
            }
            finally
            {
                if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
                if (hbmColor != IntPtr.Zero) DeleteObject(hbmColor);
                if (hbmMask != IntPtr.Zero) DeleteObject(hbmMask);
            }
        }

        private static string Truncate(string value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value.Substring(0, maxLen);
        }

        #endregion

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Settings.Instance.PropertyChanged -= Settings_PropertyChanged;
            _shellManager.NotificationArea.TrayIcons.CollectionChanged -= TrayIcons_CollectionChanged;

            UnsubscribeAllIcons();
            StopRestoreTimers();
            StopGhostCleaner();
            StopSessionDisplayMonitor();
            StopSilentHoverTimer();
            _iconSnapshots.Clear();
            _pendingRestoreSnapshot = null;
        }

        #region Win32 Interop

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_DELETE = 0x00000002;
        private const uint NIM_SETVERSION = 0x00000004;
        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;
        private const uint NIF_STATE = 0x00000008;
        private const uint NIF_GUID = 0x00000020;
        private const uint NIS_HIDDEN = 0x00000001;

        private const uint SYNCHRONIZE = 0x00100000;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_WTSSESSION_CHANGE = 0x02B1;
        private const int NOTIFY_FOR_THIS_SESSION = 0;
        private const int WTS_CONSOLE_CONNECT = 0x1;
        private const int WTS_REMOTE_CONNECT = 0x3;
        private const int WTS_REMOTE_DISCONNECT = 0x4;
        private const int SM_REMOTESESSION = 0x1000;

        private const int QUNS_BUSY = 2;
        private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
        private const int QUNS_PRESENTATION_MODE = 4;

        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool fIcon;
            public uint xHotspot;
            public uint yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeWaitHandle hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(SafeWaitHandle hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int pquns);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

        #endregion
    }
}
