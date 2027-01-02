using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Carstick
{
    /// <summary>
    /// The tray icon. Idle, it does nothing at all: no timers, no network, no adb.
    /// Everything happens when a menu item is clicked; the timers only run while there is
    /// something to watch: auto-disconnect while the drive is mounted, the car check (WatchCar)
    /// while a car is connected.
    /// </summary>
    internal sealed class ControlContext : SynchronizationContext
    {
        private readonly Control _c;
        public ControlContext(Control c) { _c = c; }
        public override void Post(SendOrPostCallback d, object state) => _c.BeginInvoke(d, state);
        public override void Send(SendOrPostCallback d, object state) => _c.Invoke(d, state);
    }

    internal sealed class TrayApp : ApplicationContext, IPanelHost
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private readonly NotifyIcon _tray;
        private Icon _iconIdle = Icons.Tray(Icons.TrayState.Idle);
        private Icon _iconActive = Icons.Tray(Icons.TrayState.On);
        private Icon _iconMounted = Icons.Tray(Icons.TrayState.Mounted);
        private readonly SynchronizationContext _ui;
        private readonly Config _cfg = Config.Load();
        private readonly Mount _mount = new Mount();
        private readonly System.Windows.Forms.Timer _idleTimer = new System.Windows.Forms.Timer { Interval = 60000 };
        /// <summary>Brings the drive back after the link dropped by itself (see TryReconnect).</summary>
        private readonly System.Windows.Forms.Timer _reconnectTimer = new System.Windows.Forms.Timer();
        private DateTime _reconnectUntil;
        /// <summary>How long a dropped drive is brought back by itself: roaming to another access
        /// point takes seconds, a head unit waking up can take longer.</summary>
        private static readonly TimeSpan ReconnectFor = TimeSpan.FromMinutes(15);

        private volatile Process _scrcpy;
        private volatile bool _busy;
        private string _busyText = "Connecting...";
        /// <summary>Set by Disconnect while a connect is running: its error, if any, is not shown.</summary>
        private volatile bool _cancelled;

        private ToolStripMenuItem _open, _disconnect, _screen, _updateItem;

        // ------------------------------------------------------------------ the car

        private readonly object _carGate = new object();
        private volatile Phone _car;
        /// <summary>The car as last connected, or null. It may have dropped since: GetCar checks.</summary>
        internal Phone Car => _car;
        internal Config Cfg => _cfg;
        /// <summary>ADB on request: the window Carkit opened for this connection (AdbGate.cs).</summary>
        private readonly AdbGateSession _gate;
        /// <summary>The car was connected or disconnected (raised on the UI thread).</summary>
        internal event Action CarChanged;
        /// <summary>Started with --tray (or by Windows at login): closing the store window leaves the tray icon.</summary>
        private readonly bool _stayInTray;

        /// <summary>
        /// The connected car, connecting first when needed. One connect at a time, whoever asks
        /// (the store window, the drive, the screen). Throws a UserError that says what to check.
        /// </summary>
        internal Phone GetCar(Action<string> log, Func<bool> cancelled = null)
        {
            Interlocked.Increment(ref _connects);
            try { return GetCarLocked(log, cancelled); }
            finally { Interlocked.Decrement(ref _connects); }
        }

        /// <summary>Connects running or waiting (the store window's own included): the gate's window is kept open meanwhile.</summary>
        private int _connects;

        private Phone GetCarLocked(Action<string> log, Func<bool> cancelled)
        {
            lock (_carGate)
            {
                var c = _car;
                if (c != null && Unanswered(c, 1500) == null) return c;
                var address = _cfg.CarAddress;
                if (string.IsNullOrWhiteSpace(address))
                    throw new UserError("Connect to the car in the app store first: it looks for the car on this network, or type its address (in the car's Wi-Fi settings).");
                var endpoint = Phone.Normalize(address);
                // ADB on request: with a key file, Carkit on the car is asked to open ADB first.
                bool opened = _gate.BeforeConnect(endpoint, log, cancelled);
                Phone p;
                try
                {
                    log("Connecting to the car at " + endpoint + "...\n" +
                        "Taking a while? Check that the car is on and on the same Wi-Fi as this computer.");
                    p = Phone.Connect(address, 20000, cancelled);
                    if (p == null && Phone.LastProblem == "unauthorized")
                    {
                        log("Waiting for the car...\nOn the car's screen, tick \"Always allow from this computer\" and tap Allow.");
                        p = Phone.Connect(address, 90000, cancelled);
                    }
                    if (p == null)
                    {
                        if (c != null) { _car = null; _ui.Post(_ => { RefreshMenu(); CarChanged?.Invoke(); }, null); }
                        if (Phone.LastProblem == "unauthorized") throw new UserError(ConnectProblem(endpoint));
                        throw new CarNotFoundError(ConnectProblem(endpoint));
                    }
                }
                catch
                {
                    // Never leave ADB open for a connect that did not happen.
                    if (opened) _gate.Close("the connect did not succeed");
                    throw;
                }
                _car = p;
                _gate.AfterConnect(p, endpoint);
                Log.Write("connected: " + p.Model + ", " + p.Build + ", Android " + p.Release + ", user " + p.User + ", app_verify=" + (p.AppVerify == "" ? "(not set)" : p.AppVerify));
                if (p.Model != "" && p.Model != _cfg.CarModel) { _cfg.CarModel = p.Model; _cfg.Save(); }
                WatchCar();
                _ui.Post(_ => { _carLostAt = null; RefreshMenu(); CarChanged?.Invoke(); }, null);
                return p;
            }
        }

        private static string ConnectProblem(string endpoint)
        {
            var host = endpoint.Split(':')[0];
            switch (Phone.LastProblem)
            {
                case "unauthorized":
                    return "The car is asking whether to allow this computer.\n\nOn the car's screen, tick \"Always allow from this computer\" and tap Allow, then try again.";
                case "refused":
                    return "Something answers at " + host + ", but ADB is closed there.\n\n" +
                        "If that is the car, open ADB on it again with your USB unlock stick: the car closes ADB when it restarts or updates its software. " +
                        "With Carkit on the car, Carstick can open ADB itself: see \"ADB on request\" in the README.";
                default:
                    return "The car did not answer at " + endpoint + ".\n\n" +
                        "Check that the car is on, that it is on the same Wi-Fi as this computer, and that this is still its address " +
                        "(in the car's Wi-Fi settings: a router can give it a new one)." + SearchHint;
            }
        }

        /// <summary>Ends the "did not answer" message; the store window, which has just searched, leaves it out.</summary>
        internal const string SearchHint = " \"Connect to the car\" in the app store also looks for it on this network.";

        // ------------------------------------------------------------------ is the car still there?

        // While a car is connected, a light check now and then: adb's own view of it (offline or
        // gone counts as not connected), then one TCP connection to the car's ADB port. The second
        // is needed: through the LAN relay, or when the head unit drops off the Wi-Fi without a
        // goodbye (going to sleep), adb keeps showing "device" for a link that is long dead.
        // Nothing runs while no car is connected.

        private System.Threading.Timer _alive;
        private readonly object _aliveLock = new object();
        private int _aliveRunning;
        private DateTime _aliveLast;
        /// <summary>When the car last stopped answering (local time), until the next connect or disconnect. UI thread.</summary>
        private DateTime? _carLostAt;
        internal DateTime? CarLostAt => _carLostAt;

        /// <summary>Every 15 s with the store window open, every minute from the tray (CARSTICK_TEST_ALIVE_SECONDS in a test copy).</summary>
        private static TimeSpan AliveEvery
        {
            get
            {
                if (AppInfo.IsTest && int.TryParse(Environment.GetEnvironmentVariable("CARSTICK_TEST_ALIVE_SECONDS"), out var s) && s > 0)
                    return TimeSpan.FromSeconds(s);
                return StoreForm.IsOpen ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(1);
            }
        }

        /// <summary>(Re)arms the check while a car is connected; stops it when none is. Any thread.</summary>
        internal void WatchCar()
        {
            lock (_aliveLock) // not _carGate: a connect holds that one for long
            {
                if (_car == null) { _alive?.Change(Timeout.Infinite, Timeout.Infinite); return; }
                if (_alive == null) _alive = new System.Threading.Timer(_ => CheckCar(), null, Timeout.Infinite, Timeout.Infinite);
                _alive.Change(AliveEvery, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>The store window came to the front: check now rather than at the next tick (at most every 5 s).</summary>
        internal void CheckCarSoon()
        {
            if (_car == null || DateTime.UtcNow - _aliveLast < TimeSpan.FromSeconds(5)) return;
            Task.Run(() => CheckCar());
        }

        private void CheckCar()
        {
            if (Interlocked.Exchange(ref _aliveRunning, 1) == 1) return;
            try
            {
                var c = _car;
                if (c == null) return;
                // Something else is using the link right now and will see a dead car itself; the
                // drive and the screen have their own ways of noticing a dropped link.
                if (_busy || StoreForm.Working || Volatile.Read(ref _connects) > 0 || _mount.IsMounted || ScreenOpen) return;
                _aliveLast = DateTime.UtcNow;
                var why = Unanswered(c, 3000);
                if (why == null) return;
                Thread.Sleep(3000); // one blip of the Wi-Fi is not a lost car
                if (_car != c) return;
                why = Unanswered(c, 3000);
                if (why == null) return;
                CarLost(c, why);
            }
            catch (Exception ex) { Log.Write("car check: " + ex.Message); }
            finally
            {
                Volatile.Write(ref _aliveRunning, 0);
                WatchCar();
            }
        }

        /// <summary>Null when the car still answers; else why not, for the log.</summary>
        private static string Unanswered(Phone c, int timeoutMs)
        {
            if (!Phone.IsAdbServer(AppInfo.AdbPort)) return "the adb server is gone";
            var r = Phone.Adb("-s " + Tools.Q(c.Serial) + " get-state", 8000);
            var state = r.Out.Trim();
            if (state != "device")
            {
                var said = (state != "" ? state : r.Err.Trim().Split('\n')[0].Trim());
                return "adb: " + (said == "" ? "no answer" : said);
            }
            // The car's own address behind a LAN relay's 127.0.0.1:N; an emulator serial has none.
            var ep = LanPath.RealEndpoint(c.Serial) ?? c.Serial;
            int i = ep.LastIndexOf(':');
            if (i > 0 && int.TryParse(ep.Substring(i + 1), out var port))
            {
                var host = ep.Substring(0, i);
                if (!AdbGate.PortAnswers(host, port, timeoutMs)) return "nothing answers on port " + port + " at " + host;
            }
            return null;
        }

        private void CarLost(Phone c, string why)
        {
            if (!Monitor.TryEnter(_carGate)) return; // a connect is running: it decides
            var at = DateTime.Now;
            try
            {
                if (_car != c) return;
                _car = null;
                Log.Write("the car stopped answering (" + why + "): disconnected");
                // Shown before the cleaning up: adb can take many seconds over a link that went dead.
                _ui.Post(_ => { if (_car != null) return; _carLostAt = at; RefreshMenu(); CarChanged?.Invoke(); }, null);
                try { c.Disconnect(); } catch { }
                // And the private adb server goes too, as after a Disconnect: adb keeps a link that
                // went offline and connects to the car again by itself once it answers (adb 36,
                // even after "adb disconnect"). Nothing else uses it now (see CheckCar); the next
                // connect starts it again. Under _carGate, so no connect starts meanwhile.
                Phone.StopServer();
            }
            finally { Monitor.Exit(_carGate); }
            _gate.Close("the car stopped answering", quiet: true); // stops the extends; nobody answers the close
        }

        /// <summary>The user connects or disconnects: "stopped answering" is old news.</summary>
        internal void ForgetLost()
        {
            if (_carLostAt == null) return;
            _carLostAt = null;
            RefreshMenu();
        }

        internal void SetCarAddress(string address)
        {
            address = (address ?? "").Trim();
            if (address == _cfg.CarAddress) return;
            _cfg.CarAddress = address;
            _cfg.Save();
            RefreshMenu();
        }

        public TrayApp(EventWaitHandle openSignal, bool openNow, bool stayInTray)
        {
            _stayInTray = stayInTray;
            // Extended while a car is connected or a connect runs; closed otherwise.
            _gate = new AdbGateSession(_cfg, () => _car != null || _busy || Volatile.Read(ref _connects) > 0);
            CarLookAuto.Attach(this); // Car look's "re-apply automatically" (off by default)
            // Marshal back to this (UI) thread through a control whose window exists now.
            // SynchronizationContext.Current is not set yet before Application.Run, and a
            // context created lazily can end up bound to a worker thread with no message
            // loop, where timers never tick.
            var invoker = new Control();
            invoker.CreateControl();
            if (invoker.Handle == IntPtr.Zero) throw new InvalidOperationException("no window handle");
            _ui = new ControlContext(invoker);
            _tray = new NotifyIcon { Icon = _iconIdle, Visible = true, Text = AppInfo.Name };
            _tray.ContextMenuStrip = BuildMenu();
            _tray.ContextMenuStrip.Opening += (s, e) => RefreshMenu();
            _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(); };
            _mount.Ended += unexpected => _ui.Post(_ => OnMountEnded(unexpected), null);
            _reconnectTimer.Tick += (s, e) => TryReconnect();
            _mount.SdChanged += () => _ui.Post(_ => RefreshMenu(), null);
            _idleTimer.Tick += (s, e) => CheckIdle();
            _tray.BalloonTipClicked += (s, e) => { var a = _balloonClick; _balloonClick = null; a?.Invoke(); };
            _tray.BalloonTipClosed += (s, e) => _balloonClick = null;
            // Redraw the tray glyph when the taskbar theme or scaling changes (events, not polling).
            // Only for the kinds of change that can alter them (this event fires for many settings).
            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color
                    && e.Category != UserPreferenceCategory.VisualStyle && e.Category != UserPreferenceCategory.Desktop) return;
                Theme.Refresh();
                _ui.Post(_ => RedrawTrayIcons(), null);
            };
            SystemEvents.DisplaySettingsChanged += (s, e) => _ui.Post(_ => RedrawTrayIcons(), null);
            // Going to sleep: close the drive and the screen cleanly. After a resume the link to the
            // car is gone, and a dead drive would make Explorer hang on it.
            SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == PowerModes.Suspend) OnSuspend(); };
            // The adb server is only stopped when nothing uses it any more.
            Phone.InUse = () => _busy || _mount.IsMounted || ScreenOpen || StoreForm.IsOpen;

            if (!_cfg.FirstRunDone)
            {
                try
                {
                    _cfg.FirstRunDone = true;
                    _cfg.Save();
                    // Not started with Windows unless asked (Settings): a car is not there every day.
                    // adb is needed for everything: fetched right away, in the background. The
                    // drive's helpers (WinFsp, SSHFS-Win) are only fetched when the files are opened.
                    Task.Run(() => { try { if (Tools.Adb == null) Helpers.EnsureAdb(m => Log.Write(m)); } catch (Exception ex) { Log.Write("helpers: " + ex.Message); } });
                }
                catch (Exception ex) { Log.Write("first run: " + ex.Message); }
            }
            RefreshMenu();
            // First update check a minute after start, away from the login rush. One-shot.
            var first = new System.Windows.Forms.Timer { Interval = 60000 };
            first.Tick += (s, e) => { first.Stop(); first.Dispose(); MaybeCheckForUpdates(); };
            first.Start();

            // A second start of Carstick.exe signals this event: the store window comes to the
            // front. Waiting on it costs nothing.
            ThreadPool.RegisterWaitForSingleObject(openSignal,
                (st, timedOut) => _ui.Post(_ => ShowStore(), null), null, Timeout.Infinite, false);
            if (openNow) _ui.Post(_ => OpenPhone(), null);
            else if (StoreForm.Script != null || (!_stayInTray && !AppInfo.IsTest)) _ui.Post(_ => ShowStore(), null);
        }

        // ------------------------------------------------------------------ menu

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip
            {
                Renderer = new MenuRenderer(),
                Font = Theme.UiFont(9.5f),
                ShowImageMargin = false,
                ShowCheckMargin = false,
                Padding = new Padding(4),
            };
            var store = new ToolStripMenuItem("App store", null, (s, e) => ShowStore()) { Font = Theme.UiFont(9.5f, FontStyle.Bold) };
            _open = new ToolStripMenuItem("Open car files", null, (s, e) => OpenPhone());
            _screen = new ToolStripMenuItem("Show car screen", null, (s, e) => ShowScreen());
            _disconnect = new ToolStripMenuItem("Disconnect", null, (s, e) => Disconnect());
            foreach (var i in new[] { store, _open, _screen, _disconnect }) i.Padding = new Padding(6, 5, 6, 5);
            var settings = new ToolStripMenuItem("Settings", null, (s, e) => ShowPanel(true)) { Padding = new Padding(6, 5, 6, 5) };
            var quit = new ToolStripMenuItem("Quit " + AppInfo.Name, null, (s, e) => ExitApp()) { Padding = new Padding(6, 5, 6, 5) };
            _updateItem = new ToolStripMenuItem("Update", null, (s, e) => { if (_update != null) InstallUpdate(_update); })
            { Padding = new Padding(6, 5, 6, 5), Visible = false, Font = Theme.UiFont(9.5f, FontStyle.Bold) };
            var version = new ToolStripMenuItem(AppInfo.Name + " " + Updater.CurrentText) { Enabled = false, Padding = new Padding(6, 5, 6, 5) };
            m.Items.AddRange(new ToolStripItem[] { store, _open, _screen, _disconnect, new ToolStripSeparator(), _updateItem, settings, quit, new ToolStripSeparator(), version });
            return m;
        }

        private void RedrawTrayIcons()
        {
            var old = new[] { _iconIdle, _iconActive, _iconMounted };
            _iconIdle = Icons.Tray(Icons.TrayState.Idle);
            _iconActive = Icons.Tray(Icons.TrayState.On);
            _iconMounted = Icons.Tray(Icons.TrayState.Mounted);
            RefreshMenu(); // the tray now shows a new icon: the old ones can go
            foreach (var i in old) i?.Dispose();
        }

        private bool ScreenOpen
        {
            get
            {
                var s = _scrcpy; // read once: it is replaced from a worker thread
                try { return s != null && !s.HasExited; } catch { return false; }
            }
        }

        /// <summary>The running operation is a connect, which "Cancel" may stop.</summary>
        private bool Connecting => _busy && _busyText == "Connecting...";

        private void RefreshMenu()
        {
            bool setUp = !string.IsNullOrEmpty(_cfg.CarAddress);
            bool screen = ScreenOpen;
            var name = string.IsNullOrEmpty(_cfg.CarModel) ? "car" : _cfg.CarModel;
            var status = !setUp ? "not set up yet: open the app store"
                : _mount.IsMounted ? name + " on " + _mount.Drive + (_mount.SdDrive != null ? ", USB stick on " + _mount.SdDrive : "")
                : screen ? name + ", screen open"
                : _busy ? "connecting..."
                : _car == null && _carLostAt != null ? name + " stopped answering at " + _carLostAt.Value.ToString("HH:mm")
                : name;
            _open.Text = _mount.IsMounted ? "Show car files (" + _mount.Drive + ")" : "Open car files";
            _open.Enabled = setUp && (_mount.IsMounted || !_busy);
            _screen.Enabled = setUp && !_busy && !screen;
            // While busy, only a connect can be cancelled (not an update or a disconnect).
            _disconnect.Enabled = Connecting || (!_busy && (_mount.IsMounted || screen));
            _disconnect.Text = Connecting && !_mount.IsMounted && !screen ? "Cancel" : "Disconnect";
            _updateItem.Visible = _update != null;
            if (_update != null) _updateItem.Text = "Update to " + AppInfo.Name + " " + _update.VersionText;
            _updateItem.Enabled = !_busy;
            _tray.Icon = _mount.IsMounted ? _iconMounted : (screen || _busy) ? _iconActive : _iconIdle;
            _tray.Text = Trim63(AppInfo.Name + ": " + status);
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) Flyout.Current.UpdateState(BuildState());
            StoreForm.TrayChanged();
        }

        // ------------------------------------------------------------------ flyout

        /// <summary>"--demo": shows a connected car without connecting (screenshots).</summary>
        internal static bool Demo, DemoIdle;
        private FlyoutState BuildState()
        {
            bool setUp = !string.IsNullOrEmpty(_cfg.CarAddress);
            if (Demo || DemoIdle) return new FlyoutState { SetUp = true, Mounted = Demo, Drive = "K:", Phone = "EX5", IdleMinutes = 60, Autostart = false, UpdateRow = "Check for updates", UpdateText = "v" + Updater.CurrentText };
            return new FlyoutState
            {
                SetUp = setUp,
                Busy = _busy,
                BusyText = _busyText,
                Mounted = _mount.IsMounted,
                Screen = ScreenOpen,
                Drive = _mount.IsMounted ? _mount.Drive : _cfg.Drive,
                Phone = string.IsNullOrEmpty(_cfg.CarModel) ? "Your car" : _cfg.CarModel,
                Address = string.IsNullOrEmpty(_cfg.CarAddress) ? "" : Phone.Normalize(_cfg.CarAddress),
                IdleMinutes = _cfg.IdleMinutes,
                Autostart = IsAutostart(),
                CheckUpdates = _cfg.CheckUpdates,
                UpdateRow = UpdateRow(),
                UpdateText = UpdateText(),
                UpdateAvailable = _update?.VersionText,
            };
        }

        private void ToggleFlyout()
        {
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) { Flyout.Current.Close(); return; }
            // The click on the icon has just closed the panel (it lost focus): leave it closed.
            if (unchecked(Environment.TickCount - Flyout.LastClosedTick) < 400) return;
            ShowPanel(false);
        }

        private void ShowPanel(bool settings)
        {
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) Flyout.Current.Close();
            RefreshMenu();
            new Flyout(BuildState(), this, settings).ShowNearTray();
            if (!settings) PrewarmIfLikely(); // the panel, not the right-click menu (often for Quit)
            MaybeCheckForUpdates();
        }

        /// <summary>The panel is open on a car that is not connected: a connect is likely.</summary>
        private void PrewarmIfLikely()
        {
            if (Demo || DemoIdle || string.IsNullOrEmpty(_cfg.CarAddress) || _busy || _mount.IsMounted || ScreenOpen) return;
            if (Tools.Adb != null) Phone.Prewarm();
        }

        /// <summary>"Carstick.exe --panel": opens the panel at start (for a shortcut, or screenshots).</summary>
        internal void ShowPanelSoon(bool settings) => _ui.Post(_ => ShowPanel(settings), null);
        /// <summary>Internal ("--panel-shot FILE [settings]"): draws the panel to a PNG without showing it, then quits (design review).</summary>
        internal void PanelShotSoon(string file, bool settings) => _ui.Post(_ =>
        {
            try
            {
                using (var f = new Flyout(BuildState(), this, settings))
                {
                    var h = f.Handle; // created, never shown
                    using (var bmp = new Bitmap(f.Width, f.Height))
                    {
                        f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                        bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
            }
            catch (Exception ex) { Log.Write("panel shot: " + ex.Message); }
            _tray.Visible = false;
            ExitThread();
        }, null);
        /// <summary>"--update-now": checks GitHub and installs a newer release straight away (command line, tests).</summary>
        internal void UpdateNowSoon() => _ui.Post(_ => CheckForUpdates(manual: true, install: true), null);

        // IPanelHost
        void IPanelHost.Open() => OpenPhone();
        void IPanelHost.Screen() => ShowScreen();
        void IPanelHost.Disconnect() => Disconnect();
        void IPanelHost.SetIdle(int minutes)
        {
            _cfg.IdleMinutes = minutes;
            _cfg.Save();
            if (_mount.IsMounted) { if (minutes > 0) _idleTimer.Start(); else _idleTimer.Stop(); }
            RefreshMenu();
        }
        void IPanelHost.NextDrive()
        {
            if (_mount.IsMounted) return;
            var next = Mount.NextFreeDrive(_cfg.Drive);
            if (next == null) return;
            _cfg.Drive = next;
            _cfg.Save();
            RefreshMenu();
        }
        void IPanelHost.SetAutostart(bool on) { SetAutostart(on); RefreshMenu(); }
        void IPanelHost.Store() => ShowStore();
        void IPanelHost.Help() => OpenHelp();
        void IPanelHost.Quit() => ExitApp();
        void IPanelHost.SetCheckUpdates(bool on)
        {
            _cfg.CheckUpdates = on;
            _cfg.Save();
            RefreshMenu();
            if (on) MaybeCheckForUpdates();
        }
        void IPanelHost.CheckUpdatesNow()
        {
            if (_update != null) { InstallUpdate(_update); return; }
            CheckForUpdates(manual: true);
        }

        // ------------------------------------------------------------------ updates

        private Updater.Info _update;
        private bool _updateChecking;
        private string _updateNote;

        /// <summary>The installed version, always shown (and the new one when there is one).</summary>
        private string UpdateText() =>
            "v" + Updater.CurrentText + (_update != null ? " → v" + _update.VersionText : "");

        /// <summary>The update row's label: what clicking it does, or the last check's result.</summary>
        private string UpdateRow() =>
            _updateChecking ? "Checking for updates..."
            : _update != null ? "Install update"
            : _updateNote ?? "Check for updates";

        /// <summary>Checks GitHub when the last check is older than the interval. Called at start and
        /// when the panel opens, so a tray app left running for weeks still checks, with no timer.</summary>
        private void MaybeCheckForUpdates()
        {
            if (!AppInfo.UpdatesEnabled) return;
            if (!_cfg.CheckUpdates || AppInfo.IsTest || _updateChecking || Demo || DemoIdle) return;
            if (DateTime.UtcNow - _cfg.LastUpdateCheck < Updater.Interval) return;
            CheckForUpdates(manual: false);
        }

        private void CheckForUpdates(bool manual, bool install = false)
        {
            if (!AppInfo.UpdatesEnabled || _updateChecking) return;
            _updateChecking = true;
            _updateNote = null;
            RefreshMenu();
            Task.Run(() =>
            {
                Updater.Info info = null;
                string error = null;
                try { info = Updater.Check(); }
                catch (Exception ex) { error = (ex is AggregateException ae ? ae.InnerException ?? ex : ex).Message; }
                _ui.Post(_ =>
                {
                    _updateChecking = false;
                    // A failed check (offline at login, say) is retried after a day, not a week.
                    _cfg.LastUpdateCheck = error == null ? DateTime.UtcNow : DateTime.UtcNow - Updater.Interval + TimeSpan.FromDays(1);
                    _cfg.Save();
                    if (error != null)
                    {
                        Log.Write("update check failed: " + error);
                        _updateNote = manual ? "Could not check for updates" : null;
                    }
                    else if (info == null) _updateNote = manual ? "Up to date" : null;
                    else
                    {
                        Log.Write("update available: " + info.VersionText);
                        _update = info;
                    }
                    // Never a popup or a notification: a new version shows in the panel and the
                    // tray menu only, for whenever the user next opens them.
                    RefreshMenu();
                    if (install && info != null) InstallUpdate(info);
                }, null);
            });
        }

        private void InstallUpdate(Updater.Info info)
        {
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) Flyout.Current.Close();
            if (!Updater.CanInstall(out var reason))
            {
                MessageBox.Show(reason + "\n\nThe release page will open so you can download it yourself.", AppInfo.Name,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                Updater.OpenReleasePage(info.Page);
                return;
            }
            if (_busy) { MessageBox.Show("Wait for the current connection to finish, then try again.", AppInfo.Name); return; }
            bool done = false;
            Run("Updating", log =>
            {
                // Download and check first: if that fails, the drive and screen stay as they are.
                Updater.Download(info, log);
                // Never swap the exe under a mounted drive or a screen session.
                DisconnectAll();
                Updater.Swap(info, log);
                done = true;
            }, after: () =>
            {
                if (!done) return;
                try { Updater.Relaunch(); }
                catch (Exception ex)
                {
                    // The new exe would not start (blocked by antivirus or SmartScreen, say): put the
                    // previous one back and keep running, rather than leave no Carstick at all.
                    Log.Write("relaunch failed: " + ex.Message + "; rolling back");
                    Updater.Rollback();
                    MessageBox.Show("The new version could not be started (" + ex.Message + "). " + AppInfo.Name +
                        " " + Updater.CurrentText + " was kept.", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                _tray.Visible = false;
                ExitThread();
            });
        }

        internal static string IdleLabel(int min) =>
            min == 0 ? "Never" : min < 60 ? min + " minutes" : (min / 60) + (min == 60 ? " hour" : " hours");

        // ------------------------------------------------------------------ actions

        private void OpenPhone() => OpenPhone(false);

        /// <param name="auto">Bringing a dropped drive back by itself: no window, no message, no Explorer.</param>
        private bool OpenPhone(bool auto)
        {
            // After the link drops, the drive goes at once but sshfs takes a few seconds to end:
            // an open then connects again rather than showing a drive that is gone.
            bool ending = _mount.IsMounted && !Directory.Exists(_mount.Drive + "\\");
            if (_mount.IsMounted && !ending) { if (!auto) Explore(_mount.Drive); return true; }
            if (string.IsNullOrEmpty(_cfg.CarAddress)) { if (!auto) ShowStore(); return false; }
            if (!auto)
            {
                // A connect Carstick started itself is running: show the drive once it is up.
                if (_busy && _autoConnecting) { _exploreWhenUp = true; return true; }
                StopReconnecting(); // the user's own connect: its errors are shown as usual
            }
            _exploreWhenUp = false;
            _autoConnecting = auto;
            return Run("Connecting to your car", log =>
            {
                var sw = Stopwatch.StartNew();
                if (ending) { Log.Write("drive gone while sshfs was ending: connecting again"); _mount.Stop(); }
                Helpers.Ensure(log);
                StopIfCancelled();
                Phone p;
                long found;
                for (int attempt = 0; ; attempt++)
                {
                    p = GetCar(log, () => _cancelled);
                    found = sw.ElapsedMilliseconds;
                    StopIfCancelled();
                    try
                    {
                        _mount.Start(p, _cfg, log, () => _cancelled);
                        break;
                    }
                    catch (PhoneLostError) when (attempt == 0 && !_cancelled)
                    {
                        Log.Write("connection dropped while getting the car ready: trying again");
                        log("The connection dropped: connecting again...");
                    }
                }
                long mounted = sw.ElapsedMilliseconds;
                _ui.Post(_ =>
                {
                    if (!_mount.IsMounted) return; // cancelled or ended meanwhile
                    if (_cfg.IdleMinutes > 0) _idleTimer.Start();
                    Log.Write((auto ? "reconnected " : "mounted ") + _mount.Drive + " in " + mounted + " ms (car connected in " + found + " ms), idle timer "
                        + (_idleTimer.Enabled ? "on" : "off"));
                    StopReconnecting();
                    if (!auto || _exploreWhenUp) Explore(_mount.Drive);
                    if (!auto && OtherStorage) Balloon("Not the driver's own files", Mount.OtherStorageText.Replace("\n", " "));
                    _exploreWhenUp = false;
                }, null);
            }, after: () => _autoConnecting = false, quiet: auto, silent: auto);
        }

        private bool _autoConnecting, _exploreWhenUp;

        /// <summary>
        /// The drive dropped by itself (Wi-Fi roaming, the car's screen going to sleep): connect
        /// again quietly, every few seconds at first, until it is back or ReconnectFor has passed.
        /// A disconnect, the idle timer, sleep or quitting stop the drive on purpose and do not
        /// start this; a disconnect or connect by the user ends it.
        /// </summary>
        private void StartReconnecting()
        {
            if (string.IsNullOrEmpty(_cfg.CarAddress)) return;
            _reconnectUntil = DateTime.UtcNow + ReconnectFor;
            Log.Write("the drive dropped: connecting again by itself for up to " + (int)ReconnectFor.TotalMinutes + " minutes");
            _reconnectTimer.Interval = 2000;
            _reconnectTimer.Start();
        }

        private void StopReconnecting() => _reconnectTimer.Stop();

        private void TryReconnect()
        {
            if (_mount.IsMounted || DateTime.UtcNow > _reconnectUntil)
            {
                if (!_mount.IsMounted) Log.Write("the drive did not come back: open it again from the tray");
                StopReconnecting();
                return;
            }
            _reconnectTimer.Interval = 10000; // after the first try (a find takes up to half a minute itself)
            if (_busy || ScreenOpen) return; // something else is running: look again later
            OpenPhone(true);
        }

        /// <summary>Ends a connect quietly between its steps once the user clicked Cancel.</summary>
        private void StopIfCancelled()
        {
            if (_cancelled) throw new OperationCanceledException();
        }

        private void ShowScreen()
        {
            if (string.IsNullOrEmpty(_cfg.CarAddress)) { ShowStore(); return; }
            Run("Connecting to your car", log =>
            {
                Helpers.EnsureAdb(log);
                StopIfCancelled();
                var p = GetCar(log, () => _cancelled);
                StopIfCancelled();
                // No --stay-awake: it changes a setting on the car for as long as the window is open.
                var psi = new ProcessStartInfo(Tools.Scrcpy, "-s " + Tools.Q(p.Serial) + " --window-title " + Tools.Q(string.IsNullOrEmpty(p.Model) ? "Car" : p.Model))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                Tools.ApplyAdbEnv(psi);
                var err = new System.Text.StringBuilder();
                var proc = Process.Start(psi);
                ChildJob.Add(proc); // the screen window closes with Carstick, whatever ends it
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();
                // scrcpy fails fast when something is wrong: report what it said. It is up once
                // its window shows (no need to wait the full 6 s then).
                for (int i = 0; i < 60 && !proc.HasExited; i++)
                {
                    proc.Refresh();
                    if (proc.MainWindowHandle != IntPtr.Zero) break;
                    Thread.Sleep(100);
                }
                if (proc.HasExited && proc.ExitCode != 0)
                {
                    string said;
                    lock (err) said = err.ToString().Trim();
                    proc.Dispose();
                    Log.Write("scrcpy failed: " + said);
                    throw new UserError("The car's screen could not be shown.\n\n" +
                        (said.Length > 900 ? said.Substring(said.Length - 900) : said));
                }
                proc.EnableRaisingEvents = true;
                proc.Exited += (s, e) => _ui.Post(_ =>
                {
                    Task.Run(() => Phone.StopServerIfUnused());
                    RefreshMenu();
                }, null);
                var previous = _scrcpy;
                _scrcpy = proc;
                previous?.Dispose();
                if (_cancelled) { try { proc.Kill(); } catch { } throw new OperationCanceledException(); }
            });
        }

        /// <summary>Disconnects now, even while a connect is still running (it then stops quietly).</summary>
        private void Disconnect()
        {
            StopReconnecting();
            if (_busy)
            {
                // Only a connect can be cancelled: it stops at its next step, and undoes a
                // mount that comes up meanwhile.
                if (!Connecting) return;
                _cancelled = true;
                RefreshMenu();
                Task.Run(() => DisconnectAll());
                return;
            }
            Run("Disconnecting", log => DisconnectAll());
        }

        /// <param name="keepLink">Only the drive and the screen close: the store window goes on using the car.</param>
        private void DisconnectAll(bool keepLink = false)
        {
            var phone = _car ?? _mount.Phone;
            _mount.Stop();
            var s = _scrcpy;
            try { if (s != null && !s.HasExited) s.Kill(); } catch { }
            // Never under an install or uninstall the store window is running.
            if (keepLink || StoreForm.Working)
            {
                _ui.Post(_ => _idleTimer.Stop(), null);
                return;
            }
            try { phone?.Disconnect(); } catch { }
            _car = null;
            WatchCar();
            _gate.Close(_exiting ? "quit" : "disconnected");
            Phone.StopServer();
            _ui.Post(_ => { _idleTimer.Stop(); _carLostAt = null; CarChanged?.Invoke(); }, null);
        }

        private void OnSuspend()
        {
            // Runs on the UI thread, and Windows gives only a moment before sleeping: the drive and
            // the screen close at once (a copy still running fails in Explorer, which keeps the
            // original); the slower adb clean-up goes on in the background, or after the wake-up.
            if (!_mount.IsMounted && !ScreenOpen && _car == null) return;
            Log.Write("going to sleep: disconnecting");
            if (_busy && Connecting) _cancelled = true;
            var phone = _car ?? _mount.Phone;
            try
            {
                _mount.Stop(quick: true);
                var s = _scrcpy;
                if (s != null && !s.HasExited) s.Kill();
            }
            catch (Exception ex) { Log.Write("suspend: " + ex.Message); }
            _car = null;
            WatchCar();
            CarChanged?.Invoke();
            _idleTimer.Stop();
            Task.Run(() =>
            {
                try { phone?.Disconnect(); } catch { }
                _gate.Close("going to sleep");
                Phone.StopServerIfUnused();
            });
            RefreshMenu();
        }

        private bool _checking;

        private void CheckIdle()
        {
            if (!_mount.IsMounted) { _idleTimer.Stop(); return; }
            if (_cfg.IdleMinutes <= 0 || _checking || _busy) return;
            _checking = true;
            var limit = TimeSpan.FromMinutes(_cfg.IdleMinutes);
            Task.Run(() => _mount.IdleFor(limit)).ContinueWith(t =>
            {
                _checking = false;
                if (t.Status == TaskStatus.RanToCompletion && t.Result && _mount.IsMounted
                    && Run("Disconnecting", log => DisconnectAll(keepLink: StoreForm.IsOpen), quiet: true))
                    Balloon("Car files closed", "Unused for " + IdleLabel(_cfg.IdleMinutes) + ". Open them again from the tray.");
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnMountEnded(bool unexpected)
        {
            Log.Write("mount ended" + (unexpected ? " by itself" : ""));
            _idleTimer.Stop();
            if (unexpected && !_busy) StartReconnecting();
            else Task.Run(() => Phone.StopServerIfUnused());
            RefreshMenu();
        }

        /// <summary>Runs an action off the UI thread, showing errors as messages. False when busy (nothing started).</summary>
        /// <param name="silent">Errors only go to the log (a connect started by Carstick itself).</param>
        internal bool Run(string what, Action<Action<string>> action, Action after = null, bool quiet = false, bool silent = false)
        {
            if (_busy) return false;
            _cancelled = false;
            _busyText = what.StartsWith("Disconnect") ? "Disconnecting..." : what.StartsWith("Updat") ? "Updating..." : "Connecting...";
            _busy = true;
            RefreshMenu();
            _tray.Text = Trim63(AppInfo.Name + ": " + what + "...");
            if (!quiet) ShowProgressSoon(what);
            Task.Run(() =>
            {
                string error = null;
                try
                {
                    action(msg => _ui.Post(_ =>
                    {
                        _tray.Text = Trim63(AppInfo.Name + ": " + msg.Split('\n')[0]);
                        _step = msg;
                        _card?.SetStep(msg);
                    }, null));
                }
                catch (OperationCanceledException) { }
                catch (AggregateException ae) { error = ae.InnerException?.Message ?? ae.Message; }
                catch (UserError ue) { error = ue.Message; }
                catch (Exception ex) { error = ex.Message; }
                if (error != null) Log.Write(what + ": " + error + (_cancelled ? " (cancelled)" : ""));
                bool cancelled = _cancelled;
                if (cancelled) error = null;
                _ui.Post(_ =>
                {
                    _busy = false;
                    EndProgress();
                    // A cancelled connect may have restarted the adb server after Cancel stopped it.
                    if (cancelled) Task.Run(() => Phone.StopServerIfUnused());
                    try
                    {
                        RefreshMenu();
                        if (error != null && !silent && !AppInfo.IsTest) MessageBox.Show(error, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    finally { after?.Invoke(); } // always: for an update, this relaunches or rolls back
                }, null);
            });
            return true;
        }

        private ProgressCard _card;
        private System.Windows.Forms.Timer _cardDelay;
        /// <summary>The latest step of the running work, for a card that opens after it was set.</summary>
        private string _step;

        /// <summary>
        /// Shows the progress card if the work is still running a moment later (quick work, like
        /// most disconnects, never flashes one).
        /// </summary>
        private void ShowProgressSoon(string what)
        {
            EndProgress();
            var name = string.IsNullOrEmpty(_cfg.CarModel) ? "your car" : _cfg.CarModel;
            string title = what.StartsWith("Connecting") ? "Connecting to " + name
                : what.StartsWith("Updat") ? "Updating " + AppInfo.Name
                : what;
            _step = what.StartsWith("Connecting") ? "Starting..." : what.StartsWith("Disconnect") ? "Closing the connection..." : "Starting...";
            bool cancellable = Connecting;
            _cardDelay = new System.Windows.Forms.Timer { Interval = 600 };
            _cardDelay.Tick += (o, e) =>
            {
                EndDelay();
                if (!_busy || _card != null) return;
                _card = new ProgressCard(title, _step, cancellable ? (Action)Disconnect : null);
                _card.ShowCard();
            };
            _cardDelay.Start();
        }

        private void EndDelay()
        {
            if (_cardDelay == null) return;
            _cardDelay.Stop();
            _cardDelay.Dispose();
            _cardDelay = null;
        }

        private void EndProgress()
        {
            EndDelay();
            _card?.Finish();
            _card = null;
        }

        // ------------------------------------------------------------------ store window

        private void ShowStore()
        {
            // A test copy shows no window, except to run the steps it was given.
            if (AppInfo.IsTest && !StoreForm.IsOpen && StoreForm.Script == null) return;
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) Flyout.Current.Close();
            StoreForm.ShowStore(this);
            WatchCar(); // checked more often while the window is open
        }

        /// <summary>
        /// The store window closed. Carstick started by the user as an app ends with its window,
        /// unless the car's files or screen are still open (they stay, with the tray icon).
        /// </summary>
        internal void StoreClosed()
        {
            if (_exiting) return;
            WatchCar(); // from the tray: less often
            if (_mount.IsMounted || ScreenOpen || _busy)
            {
                if (!_stayInTray) Balloon(AppInfo.Name + " is still running", "The car's files or screen are open. Quit from the tray icon when done.");
                return;
            }
            if (_stayInTray)
            {
                // Nothing uses the car any more: close the link, as an idle tray app keeps none.
                Task.Run(() => { try { var c = _car; _car = null; c?.Disconnect(); } catch { } _gate.Close("disconnected"); Phone.StopServerIfUnused(); });
                return;
            }
            ExitApp();
        }

        internal void OpenFilesFromStore() => OpenPhone();
        internal void ShowScreenFromStore() => ShowScreen();
        internal void DisconnectFromStore() => Disconnect();
        internal void QuitFromStore() => ExitApp();
        internal bool Mounted => _mount.IsMounted;
        /// <summary>The open drive shows the system user's storage, not the driver's (no root in this car).</summary>
        internal bool OtherStorage => _mount.IsMounted && Mount.OtherStorage;
        internal string MountedDrive => _mount.IsMounted ? _mount.Drive : null;
        internal bool ScreenIsOpen => ScreenOpen;
        internal bool Busy => _busy;
        /// <summary>What the tray is doing ("Connecting...", "Disconnecting..."), or null.</summary>
        internal string BusyText => _busy ? _busyText : null;

        /// <summary>The README of the Carstick folder this exe sits in, else the one on GitHub.</summary>
        private static void OpenHelp()
        {
            try
            {
                var d = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                for (int i = 0; i < 7 && !string.IsNullOrEmpty(d); i++)
                {
                    var readme = Path.Combine(d, "README.md");
                    if (File.Exists(readme) && Directory.Exists(Path.Combine(d, "apps"))) { Process.Start(new ProcessStartInfo(readme) { UseShellExecute = true }); return; }
                    d = Path.GetDirectoryName(d);
                }
                Process.Start(new ProcessStartInfo(AppInfo.RepoUrl + "#readme") { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Write("help: " + ex.Message); }
        }

        // ------------------------------------------------------------------ helpers

        private static string Trim63(string s) => s.Length > 63 ? s.Substring(0, 63) : s;

        private static void Explore(string drive)
        {
            if (AppInfo.IsTest) return;
            try { Process.Start("explorer.exe", drive + "\\"); } catch { }
        }

        private Action _balloonClick;

        private void Balloon(string title, string text, Action onClick = null)
        {
            _balloonClick = onClick;
            _tray.BalloonTipTitle = title;
            _tray.BalloonTipText = text;
            _tray.ShowBalloonTip(5000);
        }

        private static bool IsAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k?.GetValue(AppInfo.Name) != null;
        }

        private static void SetAutostart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(AppInfo.Name, "\"" + Application.ExecutablePath + "\" --tray"); // no window at login
                else k.DeleteValue(AppInfo.Name, false);
            }
        }

        private bool _exiting;

        private void ExitApp()
        {
            if (Flyout.Current != null && !Flyout.Current.IsDisposed) Flyout.Current.Close();
            if (StoreForm.Working)
            {
                MessageBox.Show("An app is being installed or removed. Wait for it to finish, then quit.", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _exiting = true;
            StoreForm.CloseStore();
            // The icon stays until the drive is closed, so the app is never running unseen.
            if (Run("Disconnecting", log => DisconnectAll(), after: () => { _tray.Visible = false; ExitThread(); }))
                return;
            // Busy: an update cannot be interrupted, a connect is cancelled.
            if (_busyText == "Updating...") return;
            _tray.Visible = false;
            _cancelled = true;
            Task.Run(() => DisconnectAll()).Wait(20000);
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tray.Dispose();
                _idleTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
