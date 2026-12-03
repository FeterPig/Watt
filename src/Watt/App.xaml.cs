using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Watt.Battery;
using Watt.Diagnostics;
using Watt.Models;
using Watt.Plugins;
using Watt.Services;
using Watt.Settings;
using Watt.Tray;
using Watt.UI;

namespace Watt
{
    public partial class App : Application
    {
        private const string RunValueName = "Watt";

        private SingleInstance _singleInstance;
        private ThemeWatcher _themeWatcher;
        private StartupService _startupService;
        private TrayController _tray;
        private FloatingWindow _window;
        private PanelView _panel;
        private BatteryService _battery;
        private PanelComponentService _components;
        private DevicePreferences _devicePreferences;
        private PluginHost _pluginHost;
        private DispatcherTimer _refreshTimer;
        private DispatcherTimer _autoCloseTimer;
        private DispatcherTimer _promoteTimer;
        private int _promoteAttempts;
        private bool _promotionConfirmed;
        private bool _explorerRestartAttempted;
        private HwndSource _taskbarMessageWindow;
        private int _taskbarCreatedMessage;
        private bool _refreshing;
        private bool _demoMode;
        private bool _detailedMode;
        private DateTime _lastRefreshUtc = DateTime.MinValue;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            Trace("OnStartup args=" + string.Join(" ", e.Args));

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

            try
            {
                if (RunDiagnosticMode(e.Args))
                {
                    return;
                }

                StartTrayApplication(e.Args);
            }
            catch (Exception ex)
            {
                Trace("FATAL " + ex);
                Shutdown(1);
            }
        }

        // ---------------------------------------------------------------- diagnostics

        private bool RunDiagnosticMode(string[] args)
        {
            if (HasMissingValue(args, "--plugin-dir"))
            {
                RejectMissingValue("--plugin-dir", "a directory");
                return true;
            }

            if (HasMissingValue(args, "--snapshot"))
            {
                RejectMissingValue("--snapshot", "an output directory");
                return true;
            }
            var snapshotDir = GetOption(args, "--snapshot");
            if (snapshotDir != null)
            {
                Trace("rendering snapshots to " + snapshotDir);
                try
                {
                    Snapshot.Render(snapshotDir);
                    Trace("snapshots done");
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    Trace("snapshots failed: " + ex);
                    Shutdown(1);
                }
                return true;
            }

            if (HasMissingValue(args, "--selftest"))
            {
                RejectMissingValue("--selftest", "an output file");
                return true;
            }
            var selfTestPath = GetOption(args, "--selftest");
            if (selfTestPath != null)
            {
                Trace("selftest -> " + selfTestPath);
                var ok = BatterySelfTest.Run(selfTestPath, GetPluginDirectories(args));
                Trace(ok ? "selftest done" : "selftest failed");
                Shutdown(ok ? 0 : 1);
                return true;
            }

            if (HasMissingValue(args, "--diagnose"))
            {
                RejectMissingValue("--diagnose", "an output file");
                return true;
            }
            var diagnosePath = GetOption(args, "--diagnose");
            if (diagnosePath != null)
            {
                Trace("diagnose -> " + diagnosePath);
                var ok = HardwareDiagnostics.Run(diagnosePath, GetPluginDirectories(args));
                Trace(ok ? "diagnose done" : "diagnose failed");
                Shutdown(ok ? 0 : 1);
                return true;
            }

            if (HasMissingValue(args, "--plugins"))
            {
                RejectMissingValue("--plugins", "an output file");
                return true;
            }
            var pluginsPath = GetOption(args, "--plugins");
            if (pluginsPath != null)
            {
                Trace("plugins -> " + pluginsPath);
                var ok = BatterySelfTest.WritePluginList(pluginsPath, GetPluginDirectories(args));
                Trace(ok ? "plugins done" : "plugins failed");
                Shutdown(ok ? 0 : 1);
                return true;
            }

            if (HasFlag(args, "--panel"))
            {
                ShowPanelPreview(args);
                return true;
            }

            return false;
        }

        private void RejectMissingValue(string option, string expected)
        {
            Trace("ERROR: " + option + " requires " + expected + "; run Watt.exe without arguments for the tray app.");
            Shutdown(2);
        }

        private void ShowPanelPreview(string[] args)
        {
            var dark = HasFlag(args, "--dark");
            var preview = new PanelView();
            preview.ApplyTheme(dark ? Theme.Dark : Theme.Light);
            preview.SetDevices(HasFlag(args, "--empty") ? DemoData.Empty() : DemoData.Three(), false);
            var window = new FloatingWindow(preview);
            window.ShowPanel();
            Trace("panel preview shown");

            var autoClose = GetOption(args, "--panel-seconds");
            double seconds;
            if (autoClose != null && double.TryParse(autoClose, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out seconds) && seconds > 0)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                timer.Tick += delegate
                {
                    timer.Stop();
                    window.Close();
                    Shutdown();
                };
                timer.Start();
            }
        }

        // ---------------------------------------------------------------- tray app

        private void StartTrayApplication(string[] args)
        {
            _demoMode = HasFlag(args, "--demo");

            _singleInstance = new SingleInstance();
            if (!_singleInstance.TryAcquire())
            {
                Trace("another instance is running, activating it");
                _singleInstance.NotifyExisting();
                _singleInstance.Dispose();
                Shutdown();
                return;
            }
            _singleInstance.ActivationRequested += OnActivationRequested;

            _themeWatcher = new ThemeWatcher();
            _themeWatcher.Changed += delegate { ApplyTheme(); };
            _themeWatcher.Start();

            _devicePreferences = _demoMode ? null : new DevicePreferences(Trace);

            // Simple mode (default) is the plain battery list; detailed mode also shows the
            // controls plugins registered. Switched from the tray menu, remembered across restarts.
            _detailedMode = _devicePreferences != null && _devicePreferences.DetailedMode;

            _panel = new PanelView();
            _panel.SetDevices(new PeripheralDevice[0], true);
            _panel.RefreshRequested += OnManualRefreshRequested;
            _panel.DeviceRenameRequested += OnDeviceRenameRequested;
            _panel.DeviceDeleteRequested += OnDeviceDeleteRequested;
            _panel.ComponentCommandRequested += OnComponentCommandRequested;
            _panel.EditModeChanged += delegate
            {
                if (_panel != null && !_panel.IsEditing) UpdateBatterySnapshot();
            };
            _window = new FloatingWindow(_panel);
            ApplyTheme();

            _startupService = new StartupService(RunKeyPath, RunValueName);
            if (!_demoMode) EnsureAutostartForInstalledCopy();

            _tray = new TrayController();
            _tray.Clicked += delegate { TogglePanel(); };
            _tray.ExitRequested += delegate { Shutdown(); };
            _tray.AutostartToggleRequested += delegate { ToggleAutostart(); };
            _tray.DetailModeToggleRequested += delegate { ToggleDetailMode(); };
            _tray.OpenPluginFolderRequested += delegate { OpenPluginFolder(); };
            _tray.RestoreHiddenRequested += delegate { RestoreHiddenDevices(); };
            _tray.Show(TrayAssets.LoadTrayIcon(!_themeWatcher.TaskbarIsLight), _startupService.IsEnabled);
            _tray.SetRestoreHiddenEnabled(_devicePreferences != null && _devicePreferences.HiddenCount > 0);
            _tray.SetDetailMode(_detailedMode);
            ApplyTheme();
            StartTaskbarMessageHook();
            if (!_demoMode) ScheduleTrayPromotion();

            ScheduleAutoClose(args);

            if (_demoMode)
            {
                _window.UpdateDevices(DemoData.Three(), false);
                Trace("demo mode, using sample devices");
                return;
            }

            _pluginHost = PluginHost.Load(GetPluginDirectories(args), Trace);
            Trace("battery plugins loaded: " + _pluginHost.Plugins.Count +
                  ", issues: " + _pluginHost.Issues.Count);

            // Plugin panel components: plugins register them in AttachPanel, the battery service
            // re-reads them at the end of every scan, and a command is followed by one delayed
            // host refresh (a full scan that starts after the command, never a shared older one).
            // In simple mode the service is disabled: plugins still register (so the mode can be
            // switched without a restart), but no component is read, written or shown.
            _components = new PanelComponentService(_pluginHost.Plugins, Trace);
            _components.Enabled = _detailedMode;
            _components.Changed += delegate { Dispatcher.BeginInvoke(new Action(UpdateComponentSnapshot)); };

            _battery = new BatteryService(_pluginHost.Plugins, Trace, _components);
            _battery.Changed += delegate { Dispatcher.BeginInvoke(new Action(UpdateBatterySnapshot)); };
            _components.RefreshHandler = delegate
            {
                var battery = _battery;
                return battery == null ? Task.FromResult(0) : battery.RefreshAfterCurrentAsync();
            };
            _components.Attach();
            _battery.Start();

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
            _refreshTimer.Tick += delegate { RefreshBattery(false); };
            _refreshTimer.Start();

            RefreshBattery(true);
        }

        /// <summary>
        /// Windows 11 adds new notification-area icons to the overflow ("^") by default. Promote
        /// our own entry to the primary taskbar. Explorer writes the NotifyIconSettings entry
        /// only after the icon is added (and may do so a little later), so retry for a while; the
        /// registry change itself is applied live by Explorer.
        /// </summary>
        private void ScheduleTrayPromotion()
        {
            if (_promotionConfirmed) return;

            if (_promoteTimer == null && TrayPromotion.EnsurePromoted())
            {
                _promotionConfirmed = true;
                Trace("tray icon promoted to the primary taskbar");
                return;
            }

            if (_promoteTimer != null) return;
            _promoteAttempts = 0;
            _promoteTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _promoteTimer.Tick += delegate
            {
                _promoteAttempts++;

                // An in-place upgrade can leave Explorer without a settings entry for the
                // new executable. Re-registering the icon makes Explorer create one, so the
                // normal promotion path below can set IsPromoted on the next tick.
                if (_promoteAttempts == 3 || _promoteAttempts == 12)
                {
                    if (_tray != null)
                    {
                        _tray.ReRegister();
                        Trace("tray icon re-registered to let Explorer create its settings entry");
                    }
                }

                // If Explorer never created a settings entry for this executable (observed after
                // some in-place upgrades), no amount of registry retries can promote the icon.
                // Restart Explorer once; its TaskbarCreated broadcast and fresh tray registration
                // make it create the entry, then the normal retry below promotes it.
                if (_promoteAttempts == 15 && !_explorerRestartAttempted &&
                    !TrayPromotion.HasCurrentEntry())
                {
                    _explorerRestartAttempted = true;
                    RestartExplorerForTray();
                }

                if (TrayPromotion.EnsurePromoted())
                {
                    _promotionConfirmed = true;
                    Trace("tray icon promoted to the primary taskbar (retry " + _promoteAttempts + ")");
                    _promoteTimer.Stop();
                    _promoteTimer = null;
                    return;
                }

                if (_promoteAttempts < 60) return;

                _promoteTimer.Stop();
                _promoteTimer = null;
                Trace("tray promotion not confirmed yet (will retry after Explorer restarts)");
            };
            _promoteTimer.Start();
        }

        private void RestartExplorerForTray()
        {
            Trace("tray settings entry is missing; restarting Explorer once to recreate it");
            try
            {
                foreach (var process in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        if (!process.HasExited) process.Kill();
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                Thread.Sleep(800);
                if (Process.GetProcessesByName("explorer").Length == 0)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                Trace("Explorer restart for tray promotion failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Listen for Explorer's "TaskbarCreated" broadcast: after an Explorer restart the
        /// notification-area state is rebuilt, so promote the icon again when it comes back.
        /// </summary>
        private void StartTaskbarMessageHook()
        {
            try
            {
                var parameters = new HwndSourceParameters("Watt.TaskbarHook")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = 0
                };
                _taskbarMessageWindow = new HwndSource(parameters);
                _taskbarMessageWindow.AddHook(TaskbarWindowProc);
                _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
            }
            catch (Exception ex)
            {
                Trace("taskbar hook failed " + ex.Message);
            }
        }

        private IntPtr TaskbarWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                Trace("TaskbarCreated received, re-promoting tray icon");
                _promotionConfirmed = false;
                ScheduleTrayPromotion();
            }
            return IntPtr.Zero;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string message);

        private void ScheduleAutoClose(string[] args)
        {
            var closeAfter = GetOption(args, "--close-after");
            double seconds;
            if (closeAfter == null || !double.TryParse(closeAfter, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out seconds) || seconds <= 0) return;
            _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            _autoCloseTimer.Tick += delegate
            {
                _autoCloseTimer.Stop();
                Shutdown();
            };
            _autoCloseTimer.Start();
        }

        private void OnActivationRequested(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                Trace("activation requested, showing panel");
                if (_window == null) return;
                RefreshBattery(false);
                if (!_window.IsPanelVisible) _window.ShowPanel();
            }));
        }

        private void TogglePanel()
        {
            if (_window == null) return;

            if (!_window.IsPanelVisible)
            {
                if ((DateTime.UtcNow - _lastRefreshUtc).TotalSeconds > 10)
                {
                    RefreshBattery(false);
                }
            }
            _window.ToggleFromTray();
        }

        private void RefreshBattery(bool force)
        {
            if (_battery == null || _refreshing) return;
            _refreshing = true;
            _lastRefreshUtc = DateTime.UtcNow;
            try
            {
                var task = _battery.RefreshAsync(force);
                if (task == null)
                {
                    _refreshing = false;
                    return;
                }

                task.ContinueWith(
                    delegate { _refreshing = false; },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                _refreshing = false;
                Trace("refresh failed " + ex);
            }
        }

        /// <summary>
        /// Manual refresh from the panel button. It always waits for the scan to finish before
        /// showing "已刷新" so the feedback reflects the new device snapshot, not just the click.
        /// </summary>
        private async void OnManualRefreshRequested(object sender, EventArgs e)
        {
            if (_panel == null || _battery == null) return;

            _panel.SetRefreshing(true);
            try
            {
                var task = _battery.RefreshAsync(true, true);
                if (task != null) await task.ConfigureAwait(true);

                _lastRefreshUtc = DateTime.UtcNow;
                UpdateBatterySnapshot();
                _panel.ShowRefreshResult(true);
                Trace("manual refresh completed: " + _battery.Devices.Count + " device(s)");
            }
            catch (Exception ex)
            {
                _panel.ShowRefreshResult(false);
                Trace("manual refresh failed " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void UpdateBatterySnapshot()
        {
            if (_window == null || _battery == null) return;
            var connected = _battery.Devices;
            var devices = _devicePreferences == null
                ? connected
                : _devicePreferences.Apply(connected);
            _window.UpdateDevices(devices, _battery.IsScanning);

            // The tray icon reflects what is actually connected, not what the panel shows: a
            // device the user hid from the panel is still a connected device.
            if (_tray != null) _tray.UpdateDeviceState(connected.Count, _battery.IsScanning, devices.Min(d => d.BatteryPercent));
        }

        private void UpdateComponentSnapshot()
        {
            if (_window == null || _components == null) return;

            // Simple mode: the panel gets no components and looks exactly as it did before
            // plugins could register any.
            _window.UpdateComponents(_detailedMode
                ? _components.Components
                : new PanelComponentSnapshot[0]);
        }

        /// <summary>
        /// Tray menu "详细模式": switches between simple mode (battery list only) and detailed
        /// mode (battery list + plugin components). The choice is saved with the device
        /// preferences. Entering detailed mode reads the components at once instead of waiting
        /// for the next scan.
        /// </summary>
        private void ToggleDetailMode()
        {
            _detailedMode = !_detailedMode;
            if (_devicePreferences != null) _devicePreferences.DetailedMode = _detailedMode;
            if (_tray != null) _tray.SetDetailMode(_detailedMode);
            Trace("panel mode: " + (_detailedMode ? "detailed" : "simple"));

            var components = _components;
            if (components == null) return;

            components.Enabled = _detailedMode;
            UpdateComponentSnapshot();
            if (_detailedMode)
            {
                Watt.Plugins.Support.ProviderUtil.Observe(components.RefreshAsync(CancellationToken.None));
            }
        }

        /// <summary>
        /// The user operated a plugin component. The command runs on a background thread; the
        /// component service shows the new value at once, rolls it back if the plugin reports a
        /// failure, and schedules the delayed refresh that confirms what the device applied.
        /// </summary>
        private async void OnComponentCommandRequested(object sender, ComponentCommandEventArgs e)
        {
            var components = _components;
            if (components == null || e == null) return;

            try
            {
                var result = await components.SendAsync(e.Key, e.Data).ConfigureAwait(true);

                // Re-apply the host's view even when nothing changed there, so a control the
                // user flipped goes back when the command was rejected before it was sent.
                UpdateComponentSnapshot();

                if (result != null && !result.Success)
                {
                    if (_panel != null)
                        _panel.ShowNotice(string.IsNullOrWhiteSpace(result.Message) ? "操作失败" : result.Message);
                    Trace("component command failed: " + e.Key + " -> " + (result.Message ?? "(no message)"));
                }
            }
            catch (Exception ex)
            {
                Trace("component command failed " + e.Key + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void OnDeviceRenameRequested(object sender, DeviceActionEventArgs e)
        {
            if (_devicePreferences == null) return;
            _devicePreferences.Rename(e.DeviceId, e.Name);
            Trace("device renamed: " + e.DeviceId + " -> " + e.Name);
        }

        private void OnDeviceDeleteRequested(object sender, DeviceActionEventArgs e)
        {
            if (_devicePreferences == null) return;
            _devicePreferences.Hide(e.DeviceId);
            Trace("device hidden from panel: " + e.DeviceId);
            if (_tray != null) _tray.SetRestoreHiddenEnabled(_devicePreferences.HiddenCount > 0);
            UpdateBatterySnapshot();
        }

        private void RestoreHiddenDevices()
        {
            if (_devicePreferences == null) return;
            if (!_devicePreferences.RestoreHidden()) return;
            Trace("hidden devices restored from the tray menu");
            if (_tray != null) _tray.SetRestoreHiddenEnabled(false);
            UpdateBatterySnapshot();
        }

        private void OpenPluginFolder()
        {
            try
            {
                var folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins");
                if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });
                Trace("opened plugin folder: " + folder);
            }
            catch (Exception ex)
            {
                Trace("open plugin folder failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void ApplyTheme()
        {
            if (_themeWatcher == null) return;
            var theme = _themeWatcher.AppsAreLight ? Theme.Light : Theme.Dark;
            if (_window != null) _window.ApplyTheme(theme);
            if (_tray != null) _tray.SetTheme(_themeWatcher.TaskbarIsLight);
        }

        private void ToggleAutostart()
        {
            if (_startupService == null || _tray == null) return;
            try
            {
                if (_startupService.IsEnabled) _startupService.Disable();
                else _startupService.Enable();
            }
            catch (Exception ex)
            {
                Trace("autostart toggle failed " + ex.Message);
            }
            _tray.SetAutostart(_startupService.IsEnabled);
        }

        private void EnsureAutostartForInstalledCopy()
        {
            try
            {
                // Only repair a registration that already exists (e.g. the install folder moved).
                // Never recreate it when the user unchecked "开机自启" from the tray menu.
                var exePath = ExecutablePath;
                if (!IsInstalledCopy(exePath)) return;
                if (!_startupService.IsEnabled) return;

                var expected = (_startupService.ExpectedCommand ?? string.Empty).Trim();
                var registered = (_startupService.RegisteredCommand ?? string.Empty).Trim();
                if (string.Equals(registered, expected, StringComparison.OrdinalIgnoreCase)) return;

                Trace("repairing autostart registration");
                _startupService.Enable(exePath);
            }
            catch (Exception ex)
            {
                Trace("EnsureAutostart failed " + ex.Message);
            }
        }

        private static bool IsInstalledCopy(string exePath)
        {
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var expectedDir = Path.Combine(local, "Programs", "Watt");
                return exePath.StartsWith(expectedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string RunKeyPath
        {
            get { return @"Software\Microsoft\Windows\CurrentVersion\Run"; }
        }

        private static string ExecutablePath
        {
            get
            {
                try
                {
                    var module = Assembly.GetEntryAssembly();
                    if (module != null && !string.IsNullOrEmpty(module.Location)) return module.Location;
                }
                catch
                {
                }
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Watt.exe");
            }
        }

        // ---------------------------------------------------------------- lifetime

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_autoCloseTimer != null)
                {
                    _autoCloseTimer.Stop();
                    _autoCloseTimer = null;
                }
                if (_promoteTimer != null)
                {
                    _promoteTimer.Stop();
                    _promoteTimer = null;
                }
                if (_taskbarMessageWindow != null)
                {
                    try
                    {
                        _taskbarMessageWindow.RemoveHook(TaskbarWindowProc);
                        _taskbarMessageWindow.Dispose();
                    }
                    catch
                    {
                        // ignore
                    }
                    _taskbarMessageWindow = null;
                }
                if (_refreshTimer != null)
                {
                    _refreshTimer.Stop();
                    _refreshTimer = null;
                }
                if (_battery != null)
                {
                    _battery.Dispose();
                    _battery = null;
                }
                if (_components != null)
                {
                    _components.Dispose();
                    _components = null;
                }
                if (_tray != null)
                {
                    _tray.Dispose();
                    _tray = null;
                }
                if (_themeWatcher != null)
                {
                    _themeWatcher.Dispose();
                    _themeWatcher = null;
                }
                if (_singleInstance != null)
                {
                    _singleInstance.Dispose();
                    _singleInstance = null;
                }
            }
            catch (Exception ex)
            {
                Trace("exit cleanup failed " + ex);
            }
            base.OnExit(e);
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Trace("dispatcher exception " + e.Exception);
            e.Handled = true;
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Trace("domain exception " + e.ExceptionObject);
        }

        // ---------------------------------------------------------------- helpers

        internal static void Trace(string message)
        {
            LogFile.Write(DateTime.Now.ToString("HH:mm:ss.fff") + " " + message);
        }

        private static string GetOption(string[] args, string name)
        {
            if (args == null) return null;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return null;
        }

        /// <summary>Extra plugin folders for development/testing: --plugin-dir a;b (repeatable).</summary>
        private static List<string> GetPluginDirectories(string[] args)
        {
            var result = new List<string>();
            if (args == null) return result;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], "--plugin-dir", StringComparison.OrdinalIgnoreCase)) continue;
                var value = args[i + 1];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal)) continue;
                foreach (var part in value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim();
                    if (trimmed.Length > 0 && !result.Contains(trimmed)) result.Add(trimmed);
                }
            }
            return result;
        }

        private static bool HasFlag(string[] args, string name)
        {
            if (args == null) return false;
            foreach (var arg in args)
            {
                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>True when an option appears without a usable value (last argument, empty,
        /// or followed by another option). Used to fail fast instead of silently starting the
        /// tray app with a broken diagnostic command line.</summary>
        private static bool HasMissingValue(string[] args, string name)
        {
            if (args == null) return false;
            for (var i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
                if (i + 1 >= args.Length) return true;
                var value = args[i + 1];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
