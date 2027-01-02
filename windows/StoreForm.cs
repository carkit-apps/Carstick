using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Carstick
{
    /// <summary>
    /// The app store window: the car and its address at the top, then the app library (what
    /// apps\catalog.json lists) and what is on the car, with Install, Update and Uninstall.
    /// One operation at a time, each on a worker thread; the car is reached through the tray
    /// app's shared connection. Painted like the tray panel, in logical 96-dpi units; every
    /// paint also lists what can be clicked, so there is no layout to keep in step.
    /// </summary>
    internal sealed class StoreForm : Form
    {
        private static StoreForm _current;
        public static bool IsOpen => _current != null;
        /// <summary>An install or uninstall is running: the link to the car must stay up.</summary>
        public static bool Working => _current != null && _current._critical;
        /// <summary>Internal ("--store-run"): steps the window runs by itself, for tests and screenshots.</summary>
        public static string Script;

        public static void ShowStore(TrayApp tray)
        {
            if (_current != null && !_current.IsDisposed)
            {
                if (_current.WindowState == FormWindowState.Minimized) _current.WindowState = FormWindowState.Normal;
                _current.Activate();
                return;
            }
            _current = new StoreForm(tray);
            _current.Show();
            _current.Activate();
        }

        public static void CloseStore()
        {
            var c = _current;
            if (c != null && !c.IsDisposed) c.Close();
        }

        /// <summary>The drive or the screen opened or closed: the header buttons follow.</summary>
        public static void TrayChanged()
        {
            var c = _current;
            if (c != null && !c.IsDisposed) c.Invalidate();
        }

        private const float RowH = 64, CarRowH = 56, FooterH = 40;

        private readonly TrayApp _tray;
        private readonly Config _cfg;
        private readonly AppLibrary _lib;
        private readonly TextBox _address;
        private readonly Timer _spin = new Timer { Interval = 40 };
        private readonly Dictionary<string, Bitmap> _icons = new Dictionary<string, Bitmap>();
        private readonly Dictionary<int, Font> _fonts = new Dictionary<int, Font>();
        private readonly List<Hit> _hits = new List<Hit>();
        private Bitmap _logo;
        private float S = 1f;

        private Phone _car;
        private Dictionary<string, InstalledApp> _installed;
        private int _tab;
        private string _expanded;
        private float _scroll, _contentH;
        private RectangleF _listRect;
        private bool _clipToList;

        private volatile bool _working, _critical, _cancel;
        private bool _cancellable;
        private string _step = "", _status, _notice;
        private bool _statusBad;
        private string _hover, _down;
        private bool _dragScroll;
        private float _dragFromY, _dragFromScroll;
        private Queue<string> _script;
        private bool _scripted;
        /// <summary>The card's main button and its state dot, as last painted (the pick menu and the spinner use them).</summary>
        private RectangleF _mainRect, _dotRect;
        private readonly ToolTip _tip = new ToolTip { InitialDelay = 300, ReshowDelay = 100 };
        /// <summary>Shown in the car card until a car address is known (first run).</summary>
        private const string FirstRunGuide =
            "1.  Open wireless ADB on the car, the way you normally do (port 5566; for another port, type address:port).\n" +
            "2.  Put the car and this computer on the same Wi-Fi: your home Wi-Fi, or a phone hotspot both join.\n" +
            "3.  Click Connect to the car. Carstick looks for the car on this network, or type its address (in the car's Wi-Fi settings).\n" +
            "If the car asks whether to allow this computer, tick \"Always allow\" and tap Allow. " +
            "To keep ADB closed between visits, install Carkit on the car: see \"ADB on request\" in the README.";
        private const string SearchTip = "Looks for the car on this computer's networks (every address with ADB's port " +
            "5566 open), then connects to it there.";

        private sealed class Hit
        {
            public string Key;
            public RectangleF R;
            public Action Click;
        }

        private enum Kind { Tonal, Primary, Icon, Tab, Danger }

        private static readonly StringFormat Typo = StringFormat.GenericTypographic;
        private static readonly StringFormat Ellip = new StringFormat(StringFormat.GenericTypographic)
        { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        private static readonly StringFormat Wrap = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.Word };

        private StoreForm(TrayApp tray)
        {
            _tray = tray;
            _cfg = tray.Cfg;
            _lib = AppLibrary.Load(_cfg);
            Text = AppInfo.Name;
            Icon = Icons.App;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Back;
            DoubleBuffered = true;
            ResizeRedraw = true;
            KeyPreview = true;
            AllowDrop = true;
            S = Flyout.DpiScaleAt(Cursor.Position);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = Math.Min(Sc(900), wa.Width - 40), h = Math.Min(Sc(740), wa.Height - 40);
            MinimumSize = new Size(Math.Min(Sc(700), w), Math.Min(Sc(480), h));
            Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);

            _address = new TextBox { BorderStyle = BorderStyle.None, Text = _cfg.CarAddress, BackColor = Theme.Tonal, ForeColor = Theme.Text, MaxLength = 64 };
            _address.KeyDown += (o, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.Handled = e.SuppressKeyPress = true;
                if (!_working && _car == null) Connect();
            };
            _address.MouseWheel += (o, e) => ScrollBy(-e.Delta / 120f * 64);
            _address.TextChanged += (o, e) => Invalidate(); // the first-run guide and the hint follow the field
            Controls.Add(_address);

            _spin.Tick += (o, e) =>
            {
                Invalidate(new Rectangle(0, ClientSize.Height - Sc(FooterH), ClientSize.Width, Sc(FooterH)));
                if (_dotRect.Width > 0) Invalidate(Rectangle.Inflate(new Rectangle(Sc(_dotRect.X), Sc(_dotRect.Y), Sc(_dotRect.Width), Sc(_dotRect.Height)), 2, 2));
            };
            _tray.CarChanged += OnCarChanged;
            CarRoot.Changed += OnRootChanged;
            if (!string.IsNullOrEmpty(Script))
            {
                _scripted = true;
                _script = new Queue<string>(Script.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
                Script = null;
            }
        }

        // ------------------------------------------------------------ window

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wp, string lp);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private int Sc(float v) => (int)Math.Round(v * S);
        private float LW => ClientSize.Width / S;
        private float LH => ClientSize.Height / S;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { var dpi = GetDpiForWindow(Handle); if (dpi >= 96) S = dpi / 96f; } catch { }
            if (AppInfo.TestScale > 0) S = AppInfo.TestScale;
            Theme.ApplyChrome(this);
            RemakeForDpi();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x02E0) // WM_DPICHANGED: moved to a monitor with another scaling
            {
                S = Math.Max(96, (int)(m.WParam.ToInt64() & 0xFFFF)) / 96f;
                var r = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                MinimumSize = new Size(Sc(700), Sc(480));
                SetBounds(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                RemakeForDpi();
                Invalidate();
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void RemakeForDpi()
        {
            _logo?.Dispose();
            _logo = Icons.Logo(Sc(28));
            var old = _address.Font;
            _address.Font = Theme.Px(14 * S);
            old?.Dispose();
            try { SendMessage(_address.Handle, 0x1501, (IntPtr)1, "e.g. 192.168.1.77"); } catch { } // EM_SETCUEBANNER
            PlaceControls();
        }

        /// <summary>The address field's place, on the card's second row: the same numbers as in PaintCar.</summary>
        private static RectangleF FieldRect => new RectangleF(20 + 72 + 86, 58 + 16 + 44 + 12, 180, 30);

        private void PlaceControls()
        {
            if (_address == null) return;
            var f = FieldRect;
            int h = _address.PreferredHeight;
            _address.SetBounds(Sc(f.X + 12), Sc(f.Y) + (Sc(f.Height) - h) / 2, Sc(f.Width - 24), h);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            PlaceControls();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // On its own, the window only tries the saved address: a search of the network is the user's call.
            if (_cfg.CarAddress != "") { ActiveControl = null; Connect(search: false); }
            else
            {
                _address.Focus();
                if (_script != null) BeginInvoke((Action)NextScript);
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            // Back in front after a while: a link that died meanwhile (the car went to sleep) is
            // noticed now, not at the next tick of the tray's check.
            if (_car != null && !_working) _tray.CheckCarSoon();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_critical)
            {
                e.Cancel = true;
                if (!_scripted) MessageBox.Show(this, "An app is being installed or removed. Wait for it to finish, then close.", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _cancel = true; // a connect or a search still running ends quietly
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            _tray.CarChanged -= OnCarChanged;
            CarRoot.Changed -= OnRootChanged;
            if (_current == this) _current = null;
            _spin.Dispose();
            _tip.Dispose();
            _logo?.Dispose();
            foreach (var b in _icons.Values) b?.Dispose();
            foreach (var f in _fonts.Values) f.Dispose();
            foreach (var f in _mono.Values) f.Dispose();
            _tray.StoreClosed();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.F5 && _car != null && !_working) { RefreshList(); e.Handled = true; }
            if (_address.Focused) return;
            if (e.KeyCode == Keys.PageDown) ScrollBy(_listRect.Height - 40);
            else if (e.KeyCode == Keys.PageUp) ScrollBy(-(_listRect.Height - 40));
            else if (e.KeyCode == Keys.Down) ScrollBy(48);
            else if (e.KeyCode == Keys.Up) ScrollBy(-48);
            else if (e.KeyCode == Keys.Home) ScrollBy(-100000);
            else if (e.KeyCode == Keys.End) ScrollBy(100000);
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            e.Effect = !_working && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            // Later, not now: Explorer waits for this to return, and a question is asked first.
            if (files != null && files.Length > 0) BeginInvoke((Action)(() => { Activate(); InstallFiles(files); }));
        }

        private void Ui(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { }
        }

        // ------------------------------------------------------------ work

        /// <summary>Runs one job off the UI thread; the footer shows its steps. Nothing starts while one runs.</summary>
        /// <param name="critical">An install or uninstall: the window and the link stay until it ends.</param>
        private void Work(string what, Action<Action<string>> job, Action<Exception> done, bool critical = false, bool cancellable = false)
        {
            if (_working) return;
            _working = true;
            _critical = critical;
            _cancellable = cancellable;
            _cancel = false;
            _step = what + "...";
            _status = null;
            _spin.Start();
            Invalidate();
            Task.Run(() =>
            {
                Exception error = null;
                try { job(msg => Ui(() => { _step = msg; Invalidate(); })); }
                catch (OperationCanceledException) { }
                catch (AggregateException ae) { error = ae.InnerException ?? ae; }
                catch (Exception ex) { error = ex; }
                if (error != null) Log.Write(what + ": " + (error is UserError ? error.Message : error.ToString()));
                Ui(() =>
                {
                    _working = _critical = false;
                    _spin.Stop();
                    try { done?.Invoke(_cancel ? null : error); }
                    finally
                    {
                        Invalidate();
                        NextScript();
                    }
                });
            });
        }

        private List<string> CatalogPackages() => _lib.Apps.Select(a => a.Package).Where(p => p != "").Distinct().ToList();

        /// <summary>On the worker thread: asks the car what it has, then shows it.</summary>
        private void Reload(Phone p, Action<string> log)
        {
            log("Reading the car's apps...");
            var map = CarApps.List(p, CatalogPackages());
            CarRoot.Ask(p);
            Ui(() =>
            {
                if (_tray.Car != p) return; // the car was lost (or replaced) while its list was read
                _car = p; _installed = map; Invalidate();
            });
        }

        /// <summary>
        /// "Connect to the car": the saved (or typed) address first. When nothing answers there and
        /// <paramref name="search"/> is on, the network is searched for the car, and the address it
        /// is found at is kept. No address at all: the search straight away.
        /// </summary>
        /// <param name="search">Off for the connect the window makes by itself when it opens.</param>
        private void Connect(bool search = true)
        {
            var address = _address.Text.Trim();
            if (address == "" && !search) return;
            if (address != "") _tray.SetCarAddress(address);
            _notice = null;
            _tray.ForgetLost();
            List<string> several = null;
            Work("Connecting to the car", log =>
            {
                Helpers.EnsureAdb(log);
                if (address == "") { several = SearchAndConnect(log, null, null, AppInfo.CarPort); return; }
                try { Reload(_tray.GetCar(log, () => _cancel), log); }
                catch (CarNotFoundError e) when (search && !_cancel && CarScan.CanSearchFor(address, out var port))
                {
                    several = SearchAndConnect(log, address, e, port);
                }
            }, err => Connected(err, several), cancellable: true);
        }

        /// <summary>"Search the network": for a car whose address changed (a port typed in the field is searched for too).</summary>
        private void Search()
        {
            _notice = null;
            _tray.ForgetLost();
            CarScan.CanSearchFor(_address.Text.Trim(), out var port);
            List<string> several = null;
            Work("Looking for the car on this network", log =>
            {
                Helpers.EnsureAdb(log);
                several = SearchAndConnect(log, null, null, port);
            }, err => Connected(err, several), cancellable: true);
        }

        private void Connected(Exception err, List<string> several)
        {
            if (err != null)
            {
                _notice = err.Message;
                if (_scripted) Log.Write("script: FAILED connect: " + err.Message);
                return;
            }
            if (several == null || _cancel) return;
            if (_scripted) { Log.Write("script: several answer: " + string.Join(",", several)); return; }
            var menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowImageMargin = false, Font = Theme.UiFont(9.5f) };
            foreach (var ip in several)
                menu.Items.Add(new ToolStripMenuItem(ip, null, (o, e) => { _address.Text = ip; Connect(); }) { Padding = new Padding(6, 5, 6, 5) });
            menu.Closed += (o, e) => BeginInvoke((Action)menu.Dispose);
            menu.Show(this, new Point(Sc(_mainRect.X), Sc(_mainRect.Bottom + 4)));
            _notice = "Several devices on this network answer on the car's ADB port: pick your car in the list.";
        }

        /// <summary>
        /// On the worker thread: looks for the car on this computer's networks and, when exactly one
        /// device answers, keeps its address and connects. Returns the addresses to pick from when
        /// several answer; throws a UserError when none does.
        /// </summary>
        /// <param name="tried">The address that did not answer, or null.</param>
        private List<string> SearchAndConnect(Action<string> log, string tried, UserError notFound, int port)
        {
            log((tried == null ? "Looking for the car on this network..." : "No answer at " + tried + ": looking for the car on this network...") +
                "\nAsking each address whether port " + port + " is open.");
            var found = CarScan.Find(port, () => _cancel);
            if (_cancel) throw new OperationCanceledException();
            var addrs = found.Select(ip => port == AppInfo.CarPort ? ip : ip + ":" + port).ToList();
            if (addrs.Count == 0)
            {
                string tail = "Guest Wi-Fi and some phone hotspots keep devices apart: then type the car's address (shown in the car's Wi-Fi settings).";
                throw new UserError(notFound != null
                    ? notFound.Message.Replace(TrayApp.SearchHint, "") + "\n\n" + AppInfo.Name + " also searched this computer's networks: nothing else answers on port " + port + ". " + tail
                    : "The car was not found on this computer's networks (nothing answers on port " + port + ").\n\n" +
                      "Check that the car is on, that it is on the same Wi-Fi as this computer, and that ADB is open on it (for example with your USB unlock stick). " + tail);
            }
            if (addrs.Count > 1)
            {
                Log.Write("several devices have port " + port + " open: " + string.Join(", ", addrs));
                return addrs;
            }
            var addr = addrs[0];
            Log.Write("found the car at " + addr + (tried != null ? " (it did not answer at " + tried + ")" : ""));
            try { Invoke((Action)(() => { _address.Text = addr; _tray.SetCarAddress(addr); })); }
            catch (Exception) { throw new OperationCanceledException(); } // the window closed meanwhile
            Reload(_tray.GetCar(log, () => _cancel), log);
            return null;
        }

        private void RefreshList()
        {
            _notice = null;
            Work("Reading the car's apps", log => Reload(_tray.GetCar(log, () => _cancel), log),
                err => { if (err != null) _notice = err.Message; }, cancellable: true);
        }

        private bool Grant(CatalogApp a) => _cfg.GrantOn.Contains(a.Id) || (a.Grant && !_cfg.GrantOff.Contains(a.Id));

        private void SetGrant(CatalogApp a, bool on)
        {
            _cfg.GrantOn.Remove(a.Id);
            _cfg.GrantOff.Remove(a.Id);
            if (on != a.Grant) (on ? _cfg.GrantOn : _cfg.GrantOff).Add(a.Id);
            _cfg.Save();
            Invalidate();
        }

        /// <param name="partsOnly">Only what comes with it: the app itself is left as it is when the car has it at the library's version.</param>
        private void Install(CatalogApp a, bool downgrade, bool partsOnly = false)
        {
            if (a.Held)
            {
                // No button leads here; this is for every other way in.
                Done(new UserError(a.Name + " was not installed: it is on hold in the library (" + a.Hold + ")."), "");
                Invalidate();
                return;
            }
            // The switches are read here, on the window's thread; each app that comes with it has its own.
            var grants = new[] { a }.Concat(a.Parts).ToDictionary(x => x.Id, Grant);
            List<InstallStep> plan = null;
            Work("Installing " + a.Name, log =>
            {
                var p = _tray.GetCar(log, () => _cancel);
                // What comes with it is looked up on the car as it is now, not as the list last showed it.
                plan = Bundle.Plan(a, a.HasParts ? CarApps.List(p, CatalogPackages()) : new Dictionary<string, InstalledApp>(), partsOnly);
                foreach (var s in plan.Where(s => !s.Main))
                    Log.Write("bundle " + a.Id + ": " + s.App.Id + (s.Install ? " to install, " : " left as it is, ") + s.Why);
                // Every file is checked before anything is sent: a part that is not the pinned file stops all of it.
                var files = plan.Where(s => s.Install).ToDictionary(s => s.App.Id, s => _lib.VerifiedFiles(s.App, log));
                try
                {
                    foreach (var s in plan.Where(s => s.Install))
                    {
                        var x = s.App;
                        if (!s.Main) log((a.Needs(x) ? "First " + x.Name + ", which " + a.Name + " needs" : "Then " + x.Name + ", which comes with " + a.Name) + "...");
                        try
                        {
                            var on = Inst(x.Package);
                            try { CarApps.Install(p, files[x.Id], x.Name, grants[x.Id], s.Main && downgrade, _cfg.VerifierOffDuringInstall, log); }
                            catch (UserError e) when (on != null && !on.ThirdParty && e.Message.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE"))
                            {
                                // "Uninstall that one first" would be the wrong advice: that one is the car's.
                                throw new UserError(x.Name + " was not installed: the car has its own app under the same name (" + x.Package +
                                    "), signed with another key, and Android does not let this one take its place.\n\n" +
                                    e.Message.Substring(e.Message.IndexOf("\n\n") + 2));
                            }
                            CarApps.SetUp(p, x, log);
                        }
                        catch (UserError e) when (!s.Main)
                        {
                            s.Install = false;
                            s.Why = "failed";
                            throw new UserError(a.Needs(x)
                                ? a.Name + " was not installed: " + x.Name + ", which it needs and which is installed first, was not.\n\n" + e.Message
                                : a.Name + " is installed, but " + x.Name + ", which comes with it, was not. Install it from its own row to try again.\n\n" + e.Message);
                        }
                    }
                }
                finally { TryReload(p, log); }
            }, err => Done(err, Installed(a, plan)), critical: true);
        }

        /// <summary>"Big App 2.0 is installed, with Its Service and Its Helper." and what was left as it was.</summary>
        private static string Installed(CatalogApp a, List<InstallStep> plan)
        {
            string s = a.Name + " " + a.Version + " is installed" + (a.AfterInstall.Count > 0 ? " and set up" : "");
            if (plan == null) return s + ".";
            var done = plan.Where(x => !x.Main && x.Install).Select(x => x.App).ToList();
            var kept = plan.Where(x => !x.Main && !x.Install && x.Why.StartsWith("on the car")).Select(x => x.App).ToList();
            var held = plan.Where(x => !x.Main && !x.Install && x.Why.StartsWith("on hold")).Select(x => x.App).ToList();
            if (plan.Any(x => x.Main && !x.Install))
                // Only what comes with it was installed.
                s = done.Count > 0 ? Bundle.Names(done) + (done.Count > 1 ? " are" : " is") + " installed for " + a.Name : a.Name + " has everything it comes with";
            else if (done.Count > 0) s += ", with " + Bundle.Names(done);
            if (kept.Count > 0) s += done.Count > 0 ? " (" + Bundle.Names(kept) + (kept.Count > 1 ? " were" : " was") + " on the car already)" : "; " + Bundle.Names(kept) + (kept.Count > 1 ? " were" : " was") + " on the car already";
            if (held.Count > 0) s += "; " + Bundle.Names(held) + " not, on hold in the library";
            return s + ".";
        }

        private void Uninstall(string package, string name, bool essential, bool confirm = true)
        {
            var on = Inst(package);
            if (on != null && !on.Added)
            {
                // Before any "beforeUninstall" step: nothing of ours is there to undo.
                Done(new UserError(name + " was not uninstalled: what the car has under this name (" + package +
                    ") is part of its own software, as it came."), "");
                Invalidate();
                return;
            }
            bool over = on != null && on.OverCarsOwn;
            // Apps that came with it stay (another app may use them too), and apps it came with are named.
            var entries = _lib.Apps.Where(a => !a.Manual && a.Package == package).ToList();
            var parts = entries.SelectMany(a => a.Parts).Where(x => Inst(x.Package) != null).Distinct().ToList();
            var users = entries.SelectMany(a => a.PartOf).Where(x => Inst(x.Package) != null).Distinct().ToList();
            var needers = users.Where(u => entries.Any(u.Needs)).ToList();
            if (confirm && !_scripted)
            {
                string q = essential
                    ? name + " opens the car's hidden settings, where ADB is switched on. Keep it on the car: " +
                      "if ADB closes one day, it is the easy way back.\n\nUninstall it anyway?"
                    : "Uninstall " + name + " from the car?\n\nIts data on the car is deleted with it." +
                      (over ? "\n\nIt was installed over an app of the car's own software (" + package + "): the car's own one comes back." : "") +
                      (needers.Count > 0 ? "\n\n" + Bundle.Names(needers) + " on the car " + (needers.Count > 1 ? "need" : "needs") + " it, and will not work without it." :
                       users.Count > 0 ? "\n\n" + Bundle.Names(users) + " on the car " + (users.Count > 1 ? "use" : "uses") + " it." : "") +
                      (parts.Count > 0 ? "\n\n" + Bundle.Names(parts) + (parts.Count > 1 ? " came with it and stay" : " came with it and stays") +
                       " on the car. Uninstall " + (parts.Count > 1 ? "them" : "it") + " from " + (parts.Count > 1 ? "their own rows" : "its own row") + " if nothing else needs " + (parts.Count > 1 ? "them." : "it.") : "");
                if (MessageBox.Show(this, q, AppInfo.Name, MessageBoxButtons.YesNo, essential || needers.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            // The catalogue's entry for it, when it has a set-up to undo (two entries can share a package: two versions of one app).
            var cat = _lib.Apps.FirstOrDefault(a => !a.Manual && a.Package == package && (a.BeforeUninstall.Count > 0 || a.AfterInstall.Count > 0));
            Work("Uninstalling " + name, log =>
            {
                var p = _tray.GetCar(log, () => _cancel);
                if (cat != null) CarApps.TearDown(p, cat, log);
                CarApps.Uninstall(p, package, name, log);
                try { if (cat != null) CarApps.Restore(p, cat, log); }
                finally { TryReload(p, log); }
            }, err =>
            {
                var now = Inst(package);
                var stay = parts.Where(x => Inst(x.Package) != null).ToList();
                Done(err, name + " was uninstalled." + (over && now != null && !now.Added ? " The car's own " + package + " is back." : "") +
                    (stay.Count > 0 ? " " + Bundle.Names(stay) + (stay.Count > 1 ? " stay" : " stays") + " on the car." : ""));
            }, critical: true);
        }

        private void PickFiles()
        {
            using (var d = new OpenFileDialog
            {
                Title = "Install APK files on the car",
                Filter = "Android apps (*.apk)|*.apk",
                Multiselect = true,
                CheckFileExists = true,
            })
            {
                if (d.ShowDialog(this) == DialogResult.OK) InstallFiles(d.FileNames);
            }
        }

        /// <summary>APK files that are not in the library: picked, or dropped on the window.</summary>
        private void InstallFiles(string[] paths, bool ask = true, bool grant = false, bool together = false)
        {
            if (_working) return;
            var apks = paths.Where(p => p.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).ToList();
            if (apks.Count == 0)
            {
                if (!_scripted) MessageBox.Show(this, "Only .apk files can be installed.\n\nAn .xapk or .apks file is a zip: unpack it, then select the APK files inside together.",
                    AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (ask && !_scripted)
            {
                together = false;
                if (apks.Count > 1)
                {
                    var r = MessageBox.Show(this, apks.Count + " APK files.\n\nAre they the parts of one app (a split app: base.apk and its split_config files)?\n\n" +
                        "Yes: install them together, as one app.\nNo: they are separate apps, install each.", AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (r == DialogResult.Cancel) return;
                    together = r == DialogResult.Yes;
                }
                var names = string.Join(", ", apks.Take(4).Select(Path.GetFileName)) + (apks.Count > 4 ? "..." : "");
                var g = MessageBox.Show(this, "Install " + names + " on the car?\n\nGrant every permission it asks for, now?\n\n" +
                    "Yes: it works at once and never asks on the car's screen.\nNo: it asks on the car's screen when it needs something.",
                    AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (g == DialogResult.Cancel) return;
                grant = g == DialogResult.Yes;
            }
            var groups = together ? new List<List<string>> { apks } : apks.Select(a => new List<string> { a }).ToList();
            string label = groups.Count == 1 ? Path.GetFileName(groups[0][0]) : groups.Count + " apps";
            Work("Installing " + label, log =>
            {
                var p = _tray.GetCar(log, () => _cancel);
                try
                {
                    foreach (var grp in groups)
                        CarApps.Install(p, grp, Path.GetFileNameWithoutExtension(grp[0]), grant, false, _cfg.VerifierOffDuringInstall, log);
                }
                finally { TryReload(p, log); }
            }, err => Done(err, label + (groups.Count == 1 ? " is installed." : " are installed.")), critical: true);
        }

        /// <summary>The Christmas sounds for Custom Profiles (Sounds.cs): copied here, chosen in that app.</summary>
        private void CopySounds()
        {
            if (_working) return;
            if (!_scripted && MessageBox.Show(this, Sounds.Question, AppInfo.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            int n = 0;
            Work("Copying the Christmas sounds", log => n = Sounds.Copy(_tray.GetCar(log, () => _cancel), log, () => _cancel), err =>
            {
                if (err == null && n == 0) return; // cancelled
                Done(err, n + " Christmas sounds are on the car: now choose them in Custom Profiles.");
                if (err == null && !_scripted)
                    MessageBox.Show(this, Sounds.NextSteps, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, 0, Sounds.PageUrl);
            }, cancellable: true);
        }

        /// <summary>After an install or uninstall: a list that cannot be read must not turn its success into a failure.</summary>
        private void TryReload(Phone p, Action<string> log)
        {
            try { Reload(p, log); }
            catch (Exception ex) { Log.Write("list after change: " + ex.Message); }
        }

        private void Done(Exception err, string ok)
        {
            if (err == null)
            {
                _status = ok;
                _statusBad = false;
                Log.Write(ok);
                if (_scripted) Log.Write("script: ok: " + ok);
                return;
            }
            _status = err.Message.Split('\n')[0];
            _statusBad = true;
            if (_scripted) { Log.Write("script: FAILED: " + err.Message); return; }
            MessageBox.Show(this, err.Message, AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnRootChanged() => Ui(Invalidate);

        private void OnCarChanged()
        {
            if (IsDisposed) return;
            var c = _tray.Car;
            if (c == null)
            {
                _car = null;
                _installed = null;
            }
            else if (_car == null || _car.Serial != c.Serial)
            {
                // Connected from the tray (the files, the screen): the list follows.
                _car = c;
                _notice = null;
                if (!_working) RefreshList();
            }
            Invalidate();
        }

        // ------------------------------------------------------------ script (tests, screenshots)

        private void NextScript()
        {
            if (_script == null || _working || IsDisposed) return;
            if (_script.Count == 0) { _script = null; return; }
            var cmd = _script.Dequeue();
            string arg = "";
            int i = cmd.IndexOf(':');
            if (i > 0) { arg = cmd.Substring(i + 1).Trim(); cmd = cmd.Substring(0, i).Trim(); }
            Log.Write("script: " + cmd + " " + arg);
            try
            {
                CatalogApp App() => _lib.Apps.First(a => a.Id == arg);
                switch (cmd)
                {
                    case "tab": _tab = arg == "car" ? 1 : 0; _scroll = 0; break;
                    case "expand": _expanded = arg == "" ? null : arg; break;
                    case "scroll": _scroll = float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "install": Install(App(), false); break;
                    case "downgrade": Install(App(), true); break;
                    case "complete": Install(App(), false, true); break; // "Add missing" (and Update when only what comes with it is older)
                    case "grant": SetGrant(App(), true); break;
                    case "nogrant": SetGrant(App(), false); break;
                    case "uninstall": Uninstall(arg, arg, false, false); break;
                    case "apk": InstallFiles(arg.Split('|'), false, false, true); break;
                    case "apkgrant": InstallFiles(arg.Split('|'), false, true, true); break;
                    case "refresh": RefreshList(); break;
                    case "sounds": CopySounds(); break;
                    case "connect": Connect(); break;
                    case "address": _address.Text = arg; break;
                    case "find":
                    case "search": Search(); break;
                    case "files": _tray.OpenFilesFromStore(); break;
                    case "screen": _tray.ShowScreenFromStore(); break;
                    case "disconnect": _tray.DisconnectFromStore(); break;
                    case "state":
                        Log.Write("script: state car=" + (_car == null ? "none" : _car.Model + "/" + _car.Release + "/user" + _car.User) +
                            " installed=" + (_installed == null ? "unknown" : string.Join(",", _installed.Values.Where(x => x.Added).Select(x => x.Package + "=" + x.VersionName + "(" + x.VersionCode + ")" + (x.OverCarsOwn ? "+over" : "")).OrderBy(x => x))) +
                            " notice=" + (_notice ?? "") + " status=" + (_status ?? "") +
                            " bar=" + StateText(out _, out _)); // last: store.ps1 reads "installed=... notice="
                        break;
                    case "root": Log.Write("script: root=" + (CarRoot.Refused ? "refused (" + CarRoot.Said + ")" : "not refused") + " otherstorage=" + _tray.OtherStorage); break;
                    case "lookshot": CarLookForm.ShotOpen(_tray, this, arg); break; // the Car look window, as it is for this car
                    case "shot": Shot(arg); break;
                    case "shotlater":
                        // "ms|file": a picture taken while the next steps (a connect, say) are running.
                        var parts = arg.Split(new[] { '|' }, 2);
                        var later = new Timer { Interval = Math.Max(1, int.Parse(parts[0])) };
                        later.Tick += (o, e) => { later.Stop(); later.Dispose(); if (!IsDisposed) Shot(parts[1]); };
                        later.Start();
                        break;
                    case "sleep":
                        var t = new Timer { Interval = Math.Max(1, int.Parse(arg)) };
                        t.Tick += (o, e) => { t.Stop(); t.Dispose(); NextScript(); };
                        t.Start();
                        return;
                    case "waitfile":
                        // Until the test says go on (it is looking at the drive meanwhile).
                        var w = new Timer { Interval = 500 };
                        w.Tick += (o, e) => { if (!File.Exists(arg)) return; w.Stop(); w.Dispose(); NextScript(); };
                        w.Start();
                        return;
                    case "quit":
                        _script = null;
                        _tray.QuitFromStore();
                        return;
                    default:
                        Log.Write("script: unknown step " + cmd);
                        break;
                }
            }
            catch (Exception ex) { Log.Write("script: FAILED " + cmd + ": " + ex.Message); }
            Invalidate();
            if (!_working) BeginInvoke((Action)NextScript); // else the job's end runs the next step
        }

        private void Shot(string file)
        {
            try
            {
                Refresh();
                using (var bmp = new Bitmap(Width, Height))
                {
                    DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                    bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                }
                Log.Write("script: shot " + file + " bar=" + StateText(out _, out _));
            }
            catch (Exception ex) { Log.Write("script: FAILED shot: " + ex.Message); }
        }

        // ------------------------------------------------------------ input

        private Hit HitAt(Point p)
        {
            var lp = new PointF(p.X / S, p.Y / S);
            for (int i = _hits.Count - 1; i >= 0; i--) if (_hits[i].R.Contains(lp)) return _hits[i];
            return null;
        }

        private void ScrollBy(float d)
        {
            float max = Math.Max(0, _contentH - _listRect.Height);
            float to = Math.Max(0, Math.Min(max, _scroll + d));
            if (to == _scroll) return;
            _scroll = to;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            ScrollBy(-e.Delta / 120f * 64);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragScroll)
            {
                float view = _listRect.Height, max = Math.Max(1, _contentH - view);
                float thumb = Math.Max(30, view * view / Math.Max(view, _contentH));
                _scroll = Math.Max(0, Math.Min(max, _dragFromScroll + (e.Y / S - _dragFromY) * max / Math.Max(1, view - thumb)));
                Invalidate();
                return;
            }
            var h = HitAt(e.Location);
            if (h?.Key == _hover) return;
            _hover = h?.Key;
            Cursor = h != null && h.Key != "scroll" ? Cursors.Hand : Cursors.Default;
            if (_hover == "search") _tip.Show(SearchTip, this, Sc(h.R.X), Sc(h.R.Bottom + 6), 8000);
            else if (_hover == "carlook-why") _tip.Show(CarRoot.Short + "\nClick to read why.", this, Sc(h.R.X), Sc(h.R.Bottom + 6), 8000);
            else if (_hover == "files" && _tray.OtherStorage) _tip.Show(Mount.OtherStorageText, this, Sc(h.R.X), Sc(h.R.Bottom + 6), 12000);
            else _tip.Hide(this);
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hover == null) return;
            _hover = null;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_address.Focused) ActiveControl = null;
            var h = HitAt(e.Location);
            _down = h?.Key;
            if (_down == "scroll") { _dragScroll = true; _dragFromY = e.Y / S; _dragFromScroll = _scroll; }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            var h = HitAt(e.Location);
            var was = _down;
            _down = null;
            bool dragged = _dragScroll;
            _dragScroll = false;
            Invalidate();
            if (!dragged && h != null && h.Key == was) h.Click?.Invoke();
        }

        // ------------------------------------------------------------ painting: pieces

        private readonly Dictionary<float, Font> _mono = new Dictionary<float, Font>();
        /// <summary>A fixed-width face, for commands shown as they are run.</summary>
        private Font Mono(float px)
        {
            if (!_mono.TryGetValue(px, out var f))
            {
                try { f = new Font("Consolas", px, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch { f = new Font(FontFamily.GenericMonospace, px, FontStyle.Regular, GraphicsUnit.Pixel); }
                _mono[px] = f;
            }
            return f;
        }

        private Font F(float px, bool bold = false, bool display = false)
        {
            int key = (int)Math.Round(px * 10) * 4 + (bold ? 1 : 0) + (display ? 2 : 0);
            if (!_fonts.TryGetValue(key, out var f)) _fonts[key] = f = Theme.Px(px, bold ? FontStyle.Bold : FontStyle.Regular, display);
            return f;
        }

        private static float TextW(Graphics g, string s, Font f) => g.MeasureString(s, f, PointF.Empty, Typo).Width;

        private static void Draw(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y, Typo);
        }

        /// <summary>One line, cut with "..." where it does not fit.</summary>
        private static void DrawIn(Graphics g, string s, Font f, Color c, RectangleF r)
        {
            if (r.Width < 8) return;
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, r, Ellip);
        }

        /// <summary>Wrapped text; returns its height (and only measures when paint is false).</summary>
        private static float Para(Graphics g, string s, Font f, Color c, float x, float y, float w, bool paint)
        {
            var size = g.MeasureString(s, f, new SizeF(w, 100000), Wrap);
            if (paint)
                using (var b = new SolidBrush(c)) g.DrawString(s, f, b, new RectangleF(x, y, w, size.Height + 4), Wrap);
            return (float)Math.Ceiling(size.Height);
        }

        private void AddHit(string key, RectangleF r, Action click)
        {
            if (_clipToList)
            {
                r = RectangleF.Intersect(r, _listRect);
                if (r.Width <= 0 || r.Height <= 0) return;
            }
            _hits.Add(new Hit { Key = key, R = r, Click = click });
        }

        private bool InView(RectangleF r) => !_clipToList || (r.Bottom >= _listRect.Y && r.Y <= _listRect.Bottom);

        private void Button(Graphics g, string key, RectangleF r, string text, string icon, Kind kind, bool enabled, Action click, bool selected = false)
        {
            if (!InView(r)) return;
            bool hover = enabled && key == _hover, down = enabled && key == _down;
            var fadedBack = Color.FromArgb(Theme.Dark ? 110 : 150, Theme.Tonal);
            var fadedFore = Color.FromArgb(120, Theme.Muted);
            Color back, fore;
            switch (kind)
            {
                case Kind.Primary:
                    back = !enabled ? fadedBack : hover || down ? Theme.AccentHover : Theme.Accent;
                    fore = enabled ? Color.White : fadedFore;
                    break;
                case Kind.Icon:
                    back = down ? Theme.TonalHover : hover ? Theme.Tonal : Color.Transparent;
                    fore = enabled ? Theme.Text2 : fadedFore;
                    break;
                case Kind.Tab:
                    back = selected ? Theme.Accent : hover || down ? Theme.TonalHover : Theme.Tonal;
                    fore = selected ? Color.White : Theme.Text;
                    break;
                case Kind.Danger:
                    back = !enabled ? fadedBack : hover || down ? Theme.BadBg : Theme.Tonal;
                    fore = !enabled ? fadedFore : hover || down ? Theme.BadFg : Theme.Text;
                    break;
                default:
                    back = !enabled ? fadedBack : hover || down ? Theme.TonalHover : Theme.Tonal;
                    fore = enabled ? Theme.Text : fadedFore;
                    break;
            }
            if (back.A > 0)
                using (var path = Theme.Rounded(r, 8))
                using (var br = new SolidBrush(back))
                    g.FillPath(br, path);
            if (kind == Kind.Icon) Glyphs.Draw(g, icon, fore, r.X + (r.Width - 18) / 2, r.Y + (r.Height - 18) / 2, 18, 1.8f);
            else
            {
                var f = F(13, kind == Kind.Primary || (kind == Kind.Tab && selected));
                var ts = g.MeasureString(text, f, PointF.Empty, Typo);
                float iw = icon != null ? 16 + 7 : 0;
                float sx = r.X + (r.Width - (iw + ts.Width)) / 2;
                if (icon != null) Glyphs.Draw(g, icon, fore, sx, r.Y + (r.Height - 16) / 2, 16, 1.9f);
                Draw(g, text, f, fore, sx + iw, r.Y + (r.Height - ts.Height) / 2);
            }
            if (enabled && click != null) AddHit(key, r, click);
        }

        /// <summary>A small state label, right-aligned at <paramref name="right"/>; returns its left edge.</summary>
        private float Chip(Graphics g, string text, string icon, Color back, Color fore, float right, float y)
        {
            var f = F(12.5f, true);
            float tw = TextW(g, text, f), iw = icon != null ? 14 + 5 : 0, w = tw + iw + 20;
            var r = new RectangleF(right - w, y, w, 24);
            if (InView(r))
            {
                using (var path = Theme.Rounded(r, 12))
                using (var br = new SolidBrush(back))
                    g.FillPath(br, path);
                if (icon != null) Glyphs.Draw(g, icon, fore, r.X + 10, r.Y + 5, 14, 2.2f);
                Draw(g, text, f, fore, r.X + 10 + iw, r.Y + 4);
            }
            return r.X;
        }

        /// <summary>A tinted note with an icon; returns its height.</summary>
        /// <summary>A tinted note with an icon (amber with a warning sign, or plain with an "i"), and an optional bold title; returns its height.</summary>
        private float Note(Graphics g, string text, bool warn, float x, float y, float w, bool paint, string title = null)
        {
            var f = F(12.5f);
            float tt = title == null ? 0 : Para(g, title, F(13, true), Color.Empty, 0, 0, w - 48, false) + 4;
            float th = tt + Para(g, text, f, Color.Empty, 0, 0, w - 48, false);
            float h = Math.Max(34, th + 18);
            if (paint)
            {
                using (var path = Theme.Rounded(new RectangleF(x, y, w, h), 10))
                using (var br = new SolidBrush(warn ? Theme.WarnBg : Theme.Tonal))
                    g.FillPath(br, path);
                Glyphs.Draw(g, warn ? Glyphs.Alert : Glyphs.Info, warn ? Theme.WarnFg : Theme.AccentText, x + 12, y + 9, 16, 2f);
                float ty = y + (h - th) / 2 - 1;
                if (title != null) Para(g, title, F(13, true), warn ? Theme.WarnFg : Theme.Text, x + 38, ty, w - 48, true);
                Para(g, text, f, warn ? Theme.WarnFg : Theme.Text2, x + 38, ty + tt, w - 48, true);
            }
            return h;
        }

        private void IconTile(Graphics g, string id, string name, Func<Bitmap> load, bool plain, float x, float y, float size)
        {
            if (!_icons.TryGetValue(id, out var bmp)) _icons[id] = bmp = load?.Invoke();
            if (bmp != null)
            {
                var old = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, new RectangleF(x, y, size, size));
                g.InterpolationMode = old;
                return;
            }
            using (var path = Theme.Rounded(new RectangleF(x, y, size, size), size * 0.24f))
            using (var br = new SolidBrush(plain ? Theme.Tonal : Theme.AccentTint))
                g.FillPath(br, path);
            if (plain) { Glyphs.Draw(g, Glyphs.Package, Theme.Text2, x + (size - 20) / 2, y + (size - 20) / 2, 20, 1.8f); return; }
            var letter = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?";
            var f = F(size * 0.44f, true, true);
            var ts = g.MeasureString(letter, f, PointF.Empty, Typo);
            Draw(g, letter, f, Theme.AccentText, x + (size - ts.Width) / 2, y + (size - ts.Height) / 2);
        }

        private static string SizeText(long bytes) =>
            bytes >= 1024 * 1024 ? (bytes / 1024.0 / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB"
            : Math.Max(1, bytes / 1024) + " KB";

        private InstalledApp Inst(string package) =>
            _installed != null && package != "" && _installed.TryGetValue(package, out var i) ? i : null;

        // ------------------------------------------------------------ painting: the window

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = Theme.TextHint;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(S, S);
            _hits.Clear();
            _clipToList = false;
            // The address field only shows on the card's second row, while no car is connected or connecting.
            StateText(out _, out var busyNow);
            bool row = _car == null && !busyNow;
            if (_address.Visible != row) _address.Visible = row;

            PaintHeader(g);
            float y = PaintCar(g);
            y = PaintTabs(g, y + 14);
            PaintFooter(g);

            _listRect = new RectangleF(0, y, LW, Math.Max(0, LH - FooterH - y));
            var state = g.Save();
            g.SetClip(_listRect);
            _clipToList = true;
            float cy = _listRect.Y - _scroll + 2;
            if (_tab == 0) PaintLibrary(g, ref cy); else PaintOnCar(g, ref cy);
            _clipToList = false;
            g.Restore(state);
            _contentH = cy + _scroll - _listRect.Y + 12;

            float view = _listRect.Height, max = Math.Max(0, _contentH - view);
            if (_scroll > max) { _scroll = max; Invalidate(); }
            if (max > 0 && view > 40)
            {
                float thumb = Math.Max(30, view * view / _contentH);
                var r = new RectangleF(LW - 11, _listRect.Y + (view - thumb) * (_scroll / max), 6, thumb);
                using (var path = Theme.Rounded(r, 3))
                using (var br = new SolidBrush(_hover == "scroll" || _dragScroll ? Theme.Muted : Color.FromArgb(110, Theme.Muted)))
                    g.FillPath(br, path);
                AddHit("scroll", new RectangleF(LW - 16, r.Y, 16, thumb), null);
            }
        }

        private void PaintHeader(Graphics g)
        {
            if (_logo != null) g.DrawImage(_logo, 20, 14, 28, 28);
            Draw(g, AppInfo.Name, Theme.Brand(18), Theme.Text, 56, 16, dispose: true);
            bool hasAddress = _cfg.CarAddress != "";
            float x = LW - 20;
            x -= 152;
            Button(g, "screen", new RectangleF(x, 12, 152, 32), "Show car screen", Glyphs.Monitor, Kind.Tonal,
                hasAddress && !_tray.Busy && !_tray.ScreenIsOpen, () => _tray.ShowScreenFromStore());
            x -= 8 + 152;
            Button(g, "files", new RectangleF(x, 12, 152, 32), _tray.Mounted ? "Show car files (" + _tray.MountedDrive + ")" : "Open car files", Glyphs.FolderOpen, Kind.Tonal,
                hasAddress && (_tray.Mounted || !_tray.Busy), () => _tray.OpenFilesFromStore());
        }

        private static void Draw(Graphics g, string s, Font f, Color c, float x, float y, bool dispose)
        {
            Draw(g, s, f, c, x, y);
            if (dispose) f.Dispose();
        }

        /// <summary>Where the connected car is, as the user knows it: "192.168.1.77" (the port only when it is not the usual one).</summary>
        private string CarWhere()
        {
            var ep = Phone.Normalize(_cfg.CarAddress);
            if (ep == "") return _car != null ? _car.Serial : "";
            return ep.EndsWith(":" + AppInfo.CarPort) ? ep.Substring(0, ep.Length - 1 - AppInfo.CarPort.ToString().Length) : ep;
        }

        /// <summary>The car's state in plain words (the card's line under the car's name, and the test log).</summary>
        /// <param name="dot">The colour of the dot in front of it.</param>
        /// <param name="busy">A connect, a search or a disconnect is running.</param>
        private string StateText(out Color dot, out bool busy)
        {
            busy = false;
            if (_car != null)
            {
                dot = Theme.OkFg;
                return "Connected to the car (" + CarWhere() + ")";
            }
            var trayBusy = _tray.BusyText;
            if (_working || trayBusy != null)
            {
                dot = Theme.Accent;
                busy = true;
                var s = (_working ? _step : trayBusy).Split('\n')[0].Trim();
                return s.EndsWith("...") ? s.Substring(0, s.Length - 3) + "…" : s;
            }
            var lost = _tray.CarLostAt;
            if (lost != null)
            {
                dot = Theme.WarnFg;
                return "The car stopped answering at " + lost.Value.ToString("HH:mm");
            }
            dot = Theme.Muted;
            return "Not connected";
        }

        /// <summary>
        /// The car card; returns its bottom. Top row: the car, its state with a coloured dot, and
        /// the one main action (Connect to the car, Disconnect, or Cancel while connecting). While
        /// no car is connected, a second row holds its address and "Search the network".
        /// </summary>
        private float PaintCar(Graphics g)
        {
            float x = 20, y = 58, w = LW - 40;
            bool on = _car != null;
            string state = StateText(out var dotColor, out var busy);
            bool lost = !on && !busy && _tray.CarLostAt != null;
            bool row = !on && !busy;
            string facts = !on ? null
                : "Android " + (_car.Release == "" ? "?" : _car.Release) +
                  "   ·   software " + (_car.Build == "" ? "?" : _car.Build) +
                  "   ·   processor " + (_car.Abi == "" ? "?" : _car.Abi) +
                  "   ·   app signature check: " + (_car.AppVerify == "" ? "not in this software" : _car.AppVerify == "true" ? "ON" : "off");
            // Warnings (amber), then the first-run guide (plain): never both a guide and an error.
            var notes = new List<(string text, bool warn, string title)>();
            if (_notice != null)
            {
                // "What happened.\n\nWhat to check.": the first part as the note's title.
                int cut = _notice.IndexOf("\n\n", StringComparison.Ordinal);
                notes.Add(cut > 0 ? (_notice.Substring(cut + 2), true, _notice.Substring(0, cut)) : (_notice, true, null));
            }
            if (on && _car.AppVerify == "true")
                notes.Add(("This car checks app signatures itself. It may refuse an app signed with a key it does not trust: see \"Signatures\" in the README.", true, null));
            if (row && _notice == null && _cfg.CarAddress == "")
                notes.Add((FirstRunGuide, false, "Getting started"));
            float h = 16 + 44 + 16;
            if (row) h += 12 + 30;
            float factsH = facts == null ? 0 : Para(g, facts, F(12.5f), Color.Empty, 0, 0, w - 88, false);
            if (facts != null) h += 2 + factsH;
            foreach (var n in notes) h += 10 + Note(g, n.text, n.warn, 0, 0, w - 32, false, n.title);
            Flyout.Card(g, new RectangleF(x, y, w, h));

            using (var path = Theme.Rounded(new RectangleF(x + 16, y + 16, 44, 44), 10))
            using (var b = new SolidBrush(on ? Theme.OkBg : lost ? Theme.WarnBg : Theme.AccentTint))
                g.FillPath(b, path);
            Glyphs.Draw(g, Glyphs.Car, on ? Theme.OkFg : lost ? Theme.WarnFg : Theme.AccentText, x + 27, y + 27, 22, 1.8f);

            // The one main action.
            var main = new RectangleF(x + w - 16 - 172, y + 22, 172, 32);
            _mainRect = main;
            if (busy && _working && _cancellable)
                Button(g, "cancel", main, "Cancel", null, Kind.Tonal, true, () => { _cancel = true; _step = "Stopping..."; Invalidate(); });
            else if (on) Button(g, "disconnect", main, "Disconnect", null, Kind.Tonal, !_working && !_tray.Busy, () => _tray.DisconnectFromStore());
            else Button(g, "connect", main, "Connect to the car", null, Kind.Primary, !busy, () => Connect());

            float tx = x + 72, tw = main.X - 16 - tx;
            string title = on && _car.Model != "" ? _car.Model : _cfg.CarModel != "" ? _cfg.CarModel : "Your car";
            DrawIn(g, title, F(16, true, true), Theme.Text, new RectangleF(tx, y + 15, tw, 22));

            // The state: a dot (pulsing while busy), then the words.
            float sy = y + 40;
            _dotRect = busy ? new RectangleF(tx, sy + 4, 10, 10) : RectangleF.Empty;
            int alpha = busy ? 110 + (int)(145 * (0.5 + 0.5 * Math.Sin(Environment.TickCount / 180.0))) : 255;
            using (var b = new SolidBrush(Color.FromArgb(alpha, dotColor))) g.FillEllipse(b, tx + 1, sy + 5, 8, 8);
            var sf = F(13, on || lost);
            var sc = on ? Theme.OkFg : lost ? Theme.WarnFg : busy ? Theme.Text : Theme.Text2;
            DrawIn(g, state, sf, sc, new RectangleF(tx + 16, sy, tw - 16, 18));
            string more = lost ? "The car is probably asleep or off this Wi-Fi."
                : row && _address.Text.Trim() == "" ? "No address yet: Connect to the car looks for it on this network."
                : null;
            if (more != null)
            {
                float used = 16 + TextW(g, state, sf) + 10;
                DrawIn(g, "·   " + more, F(12.5f), Theme.Muted, new RectangleF(tx + used, sy + 0.5f, tw - used, 18));
            }

            float ny = y + 16 + 44;
            if (row)
            {
                // The car's address (typed by hand, or found by the search), and the search itself.
                float ry = ny + 12;
                var field = FieldRect;
                Draw(g, "Car address", F(12.5f), Theme.Muted, tx, ry + 7.5f);
                using (var path = Theme.Rounded(field, 8))
                using (var b = new SolidBrush(Theme.Tonal))
                    g.FillPath(b, path);
                if (_address.Focused)
                    using (var path = Theme.Rounded(field, 8))
                    using (var p = new Pen(Theme.Accent, 1.5f))
                        g.DrawPath(p, path);
                string lt = "Search the network";
                var lf = F(13, true);
                float lx = field.Right + 18, lw = 16 + 7 + TextW(g, lt, lf);
                var lr = new RectangleF(lx - 8, ry, lw + 16, 30);
                bool hover = _hover == "search";
                if (hover)
                    using (var path = Theme.Rounded(lr, 8))
                    using (var b = new SolidBrush(_down == "search" ? Theme.TonalHover : Theme.Tonal))
                        g.FillPath(b, path);
                var lc = hover ? Theme.AccentHover : Theme.AccentText;
                Glyphs.Draw(g, Glyphs.Search, lc, lx, ry + 7, 16, 2f);
                Draw(g, lt, lf, lc, lx + 23, ry + 6.5f);
                AddHit("search", lr, Search);
                DrawIn(g, "Finds the car if its address changed.", F(12.5f), Theme.Muted,
                    new RectangleF(lr.Right + 8, ry + 7.5f, x + w - 16 - (lr.Right + 8), 18));
                ny = ry + 30;
            }
            if (facts != null)
            {
                Para(g, facts, F(12.5f), Theme.Muted, x + 72, ny + 6, w - 88, true); // under the car's name
                ny += 2 + factsH;
            }
            foreach (var n in notes)
            {
                ny += 10;
                ny += Note(g, n.text, n.warn, x + 16, ny, w - 32, true, n.title);
            }
            return y + h;
        }

        /// <summary>The two tabs and the list's own buttons; returns the list's top.</summary>
        private float PaintTabs(Graphics g, float y)
        {
            float x = 20;
            Button(g, "tab0", new RectangleF(x, y, 92, 32), "Library", null, Kind.Tab, true, () => { _tab = 0; _scroll = 0; Invalidate(); }, _tab == 0);
            x += 92 + 8;
            int n = _installed?.Values.Count(i => i.Added) ?? -1;
            string label = n >= 0 ? "On the car (" + n + ")" : "On the car";
            Button(g, "tab1", new RectangleF(x, y, 132, 32), label, null, Kind.Tab, true, () => { _tab = 1; _scroll = 0; Invalidate(); }, _tab == 1);
            x += 132 + 8;
            // Car look opens its own window (CarLookForm.cs).
            bool noRoot = _car != null && CarRoot.Refused;
            var look = new RectangleF(x, y, noRoot ? 112 : 96, 32);
            if (noRoot)
            {
                // Greyed: this car gives no root. The hint and the click say why.
                Button(g, "carlook", look, "Car look", Glyphs.Info, Kind.Tonal, false, null);
                AddHit("carlook-why", look, () => MessageBox.Show(this, CarRoot.Why, "Car look is not possible in this car", MessageBoxButtons.OK, MessageBoxIcon.Information));
            }
            else Button(g, "carlook", look, "Car look", null, Kind.Tab, true, () => CarLookForm.ShowFor(_tray, this), false);
            x += look.Width + 8;
            bool wide = LW >= 760; // the smallest window has no room for the whole name
            Button(g, "sounds", new RectangleF(x, y, wide ? 146 : 80, 32), wide ? "Christmas sounds" : "Sounds", null, Kind.Tab, !_working, CopySounds, false);

            float rx = LW - 20 - 32;
            Button(g, "refresh", new RectangleF(rx, y, 32, 32), null, Glyphs.Refresh, Kind.Icon, _car != null && !_working, RefreshList);
            rx -= 8 + 164;
            Button(g, "apk", new RectangleF(rx, y, 164, 32), "Install APK file...", Glyphs.Plus, Kind.Tonal, !_working, PickFiles);
            return y + 32 + 10;
        }

        private void PaintFooter(Graphics g)
        {
            float y = LH - FooterH;
            using (var b = new SolidBrush(Theme.Back)) g.FillRectangle(b, 0, y, LW, FooterH);
            using (var p = new Pen(Theme.Border)) g.DrawLine(p, 0, y + 0.5f, LW, y + 0.5f);
            string version = "v" + Updater.CurrentText;
            float vw = TextW(g, version, F(12));
            Draw(g, version, F(12), Theme.Muted, LW - 20 - vw, y + 12);
            float w = LW - 40 - vw - 16;
            if (_working)
            {
                float a = unchecked((uint)Environment.TickCount) % 900 / 900f * 360;
                using (var pen = new Pen(Theme.Accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, 20, y + 11, 17, 17, a, 260);
                var lines = _step.Split('\n');
                var f = F(13, true);
                float lw = Math.Min(TextW(g, lines[0], f), w - 28);
                DrawIn(g, lines[0], f, Theme.Text, new RectangleF(46, y + 11, w - 28, 18));
                if (lines.Length > 1) DrawIn(g, lines[1], F(12.5f), Theme.Muted, new RectangleF(46 + lw + 12, y + 11.5f, w - 28 - lw - 12, 18));
            }
            else if (_status != null)
            {
                var c = _statusBad ? Theme.BadFg : Theme.OkFg;
                Glyphs.Draw(g, _statusBad ? Glyphs.Alert : Glyphs.Check, c, 20, y + 11, 17, 2.1f);
                DrawIn(g, _status, F(13, true), c, new RectangleF(46, y + 11, w - 28, 18));
            }
            else
            {
                string hint = _lib.Error != null ? "No app library"
                    : _lib.Apps.Count + " apps in the library" + (_car == null ? "   ·   connect to the car to install them" : "");
                DrawIn(g, hint, F(12.5f), Theme.Muted, new RectangleF(20, y + 12, w, 18));
            }
        }

        // ------------------------------------------------------------ painting: the library

        private void PaintLibrary(Graphics g, ref float y)
        {
            float x = 20, w = LW - 40;
            if (_lib.Error != null)
            {
                y += 8 + Note(g, _lib.Error, false, x, y + 8, w, true) + 8;
                if (_lib.Apps.Count == 0) return;
            }
            foreach (var cat in _lib.Apps.Select(a => a.Category).Distinct().ToList())
            {
                var apps = UnderTheirApp(_lib.Apps.Where(a => a.Category == cat).ToList());
                Draw(g, cat == "" ? "Apps" : cat, F(12.5f, true), Theme.Muted, x + 4, y + 10);
                y += 34;
                float h = 0;
                foreach (var a in apps) h += RowH + (a.Id == _expanded ? Details(g, a, x, 0, w, false) : 0);
                var card = new RectangleF(x, y, w, h);
                if (InView(card)) Flyout.Card(g, card);
                for (int i = 0; i < apps.Count; i++)
                {
                    var a = apps[i];
                    // An app that comes with the one above it is drawn a step in, under it.
                    float indent = i > 0 && a.PartOf.Contains(apps[i - 1]) || i > 0 && apps[i - 1].PartOf.Count > 0 && a.PartOf.Intersect(apps[i - 1].PartOf).Any() ? 28 : 0;
                    if (i > 0 && InView(new RectangleF(x, y, w, 1)))
                        using (var p = new Pen(Theme.Border)) g.DrawLine(p, x + 66 + indent, y, x + w - 16, y);
                    if (InView(new RectangleF(x, y, w, RowH))) PaintApp(g, a, x, y, w, indent, i > 0 && apps[i - 1].Id == _expanded);
                    y += RowH;
                    if (a.Id == _expanded) y += Details(g, a, x, y, w, true);
                }
                y += 8;
            }
        }

        /// <summary>A category's apps in catalogue order, except that an app that comes with another one of the list follows it.</summary>
        private static List<CatalogApp> UnderTheirApp(List<CatalogApp> list)
        {
            var o = new List<CatalogApp>();
            foreach (var a in list)
            {
                if (o.Contains(a) || a.PartOf.Any(list.Contains)) continue;
                o.Add(a);
                o.AddRange(a.Parts.Where(p => list.Contains(p) && !o.Contains(p)));
            }
            o.AddRange(list.Where(a => !o.Contains(a)));
            return o;
        }

        /// <summary>What comes with an app that the car lacks, or has older than the library: (missing, older).</summary>
        private (List<CatalogApp> missing, List<CatalogApp> older) PartsToDo(CatalogApp a)
        {
            var todo = a.Parts.Where(p => !p.Held).Select(p => (p, on: Inst(p.Package))).ToList();
            return (todo.Where(t => t.on == null).Select(t => t.p).ToList(), todo.Where(t => t.on != null && t.on.VersionCode < t.p.VersionCode).Select(t => t.p).ToList());
        }

        private static void OpenLink(string url)
        {
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private void PaintApp(Graphics g, CatalogApp a, float x, float y, float w, float indent = 0, bool belowOpen = false)
        {
            string rk = "row:" + a.Id;
            bool open = a.Id == _expanded;
            AddHit(rk, new RectangleF(x, y, w, RowH), () => { _expanded = open ? null : a.Id; Invalidate(); });
            if (_hover == rk)
                using (var path = Theme.Rounded(new RectangleF(x + 6, y + 5, w - 12, RowH - 10), 10))
                using (var br = new SolidBrush(Color.FromArgb(Theme.Dark ? 70 : 130, Theme.Tonal)))
                    g.FillPath(br, path);
            if (indent > 0)
                using (var p = new Pen(Theme.Muted, 1.5f) { LineJoin = LineJoin.Round })
                    g.DrawLines(p, new[] { new PointF(x + 34, belowOpen ? y + 4 : y - 10), new PointF(x + 34, y + 32), new PointF(x + 14 + indent - 3, y + 32) }); // from the app above, or from its own row top when details are open above
            IconTile(g, a.Id, a.Name, () => _lib.LoadIcon(a), a.Manual, x + 14 + indent, y + 12, 40);

            float right = x + w - 14;
            Glyphs.Draw(g, open ? Glyphs.ChevronUp : Glyphs.ChevronDown, Theme.Muted, right - 16, y + 24, 16, 1.8f);
            right -= 16 + 10;

            var inst = Inst(a.Package);
            bool known = _car != null && _installed != null;
            bool can = known && !_working;
            bool have = _lib.HasAllFiles(a);
            var (missing, older) = PartsToDo(a);
            if (a.Manual)
            {
                if (inst != null) right = Chip(g, "On the car", Glyphs.Check, Theme.OkBg, Theme.OkFg, right, y + 20) - 8;
                if (a.OnPage)
                {
                    right -= 132;
                    Button(g, "page:" + a.Id, new RectangleF(right, y + 17, 132, 30), "Open its page", null, Kind.Tonal, true, () => OpenLink(a.Source));
                }
                else right = Chip(g, "Not installed by " + AppInfo.Name, null, Theme.Tonal, Theme.Text2, right, y + 20);
            }
            else if (a.Held)
            {
                // On hold: no Install, no Update. What is already on the car can still be taken off.
                if (known && inst != null && inst.Added)
                {
                    right -= 112;
                    Button(g, "uninstall:" + a.Id, new RectangleF(right, y + 17, 112, 30), "Uninstall", Glyphs.Trash, Kind.Danger, can,
                        () => Uninstall(a.Package, a.Name, a.Essential));
                    right -= 8;
                }
                right = Chip(g, a.Hold, Glyphs.Alert, Theme.WarnBg, Theme.WarnFg, right, y + 20);
            }
            else if (!known || inst == null || !inst.Added)
            {
                // The car's own software has an app under this name: installing puts this one over it.
                right -= 104;
                Button(g, "install:" + a.Id, new RectangleF(right, y + 17, 104, 30), "Install", Glyphs.Download, Kind.Primary, can && have, () => Install(a, false));
                if (known && inst != null) right = Chip(g, "The car has its own", null, Theme.Tonal, Theme.Text2, right - 8, y + 20);
            }
            else
            {
                right -= 112;
                Button(g, "uninstall:" + a.Id, new RectangleF(right, y + 17, 112, 30), "Uninstall", Glyphs.Trash, Kind.Danger, can,
                    () => Uninstall(a.Package, a.Name, a.Essential));
                right -= 8;
                if (inst.VersionCode < a.VersionCode || inst.VersionCode == a.VersionCode && older.Count > 0)
                {
                    // Also when only what comes with it is older: Update brings the whole of it up to the library.
                    right -= 104;
                    bool partsOnly = inst.VersionCode == a.VersionCode;
                    Button(g, "update:" + a.Id, new RectangleF(right, y + 17, 104, 30), "Update", Glyphs.Download, Kind.Primary, can && have, () => Install(a, false, partsOnly));
                }
                else if (inst.VersionCode == a.VersionCode && missing.Count > 0)
                {
                    // On the car without all of what comes with it (installed before it came with it, or a part removed since).
                    right -= 132;
                    Button(g, "complete:" + a.Id, new RectangleF(right, y + 17, 132, 30), "Add missing", Glyphs.Plus, Kind.Primary, can && have, () => Install(a, false, true));
                }
                else if (inst.VersionCode > a.VersionCode) right = Chip(g, "Newer on the car", null, Theme.Tonal, Theme.Text2, right, y + 20);
                else right = Chip(g, "Installed", Glyphs.Check, Theme.OkBg, Theme.OkFg, right, y + 20);
            }

            float tx = x + 66 + indent, tw = right - 14 - tx;
            var nf = F(14.5f, true);
            float nw = Math.Min(TextW(g, a.Name, nf), tw);
            DrawIn(g, a.Name, nf, Theme.Text, new RectangleF(tx, y + 12, tw, 20));
            float vx = tx + nw + 8;
            if (a.Version != "")
            {
                DrawIn(g, a.Version, F(12.5f), Theme.Muted, new RectangleF(vx, y + 14.5f, tw - (vx - tx), 18));
                vx += TextW(g, a.Version, F(12.5f)) + 10;
            }
            // An app with others that come with it says so after its version; one that comes with another, before its summary.
            if (a.HasParts && vx < tx + tw - 40)
                DrawIn(g, "+ " + Bundle.Names(a.Parts), F(12.5f, true), Theme.AccentText, new RectangleF(vx, y + 14.5f, tx + tw - vx, 18));
            string with = a.PartOf.Count > 0 ? "Comes with " + Bundle.Names(a.PartOf) : "";
            float sx = tx;
            if (with != "")
            {
                DrawIn(g, with, F(12.5f, true), Theme.AccentText, new RectangleF(tx, y + 35, tw, 18));
                sx += Math.Min(TextW(g, with, F(12.5f, true)), tw) + 4;
                if (sx < tx + tw - 40) DrawIn(g, "·  " + a.Summary, F(12.5f), Theme.Muted, new RectangleF(sx + 4, y + 35, tx + tw - sx - 4, 18));
            }
            else DrawIn(g, a.Summary, F(12.5f), Theme.Muted, new RectangleF(tx, y + 35, tw, 18));
        }

        /// <summary>What shows under an opened row; returns its height (and only measures when paint is false).</summary>
        private float Details(Graphics g, CatalogApp a, float x, float y, float w, bool paint)
        {
            float tx = x + 66, tw = w - 66 - 24, h = 0;
            var inst = Inst(a.Package);
            bool known = _car != null && _installed != null;
            if (a.Description != "") h += Para(g, a.Description, F(13), Theme.Text2, tx, y + h, tw, paint) + 12;
            if (a.Held)
                h += Note(g, "On hold (" + a.Hold + "): " + AppInfo.Name + " does not install this app for now. If it is already on the car, it can still be uninstalled.",
                    true, tx, y + h, tw, paint) + 12;
            if (a.PartOf.Count > 0)
            {
                // A part: why it is there, and that it is also an app of its own here.
                var needers = a.PartOf.Where(m => m.Needs(a)).ToList();
                string pn = Bundle.Names(a.PartOf);
                h += Note(g, (needers.Count > 0 ? Bundle.Names(needers) + (needers.Count > 1 ? " need" : " needs") + " it to work: installing " + pn + " installs it first."
                        : "Installing " + pn + " installs it too, right after.") +
                    " It is only installed or updated then when the car does not have this version or a newer one. You can also install, update or uninstall it here on its own; uninstalling " + pn + " leaves it on the car.",
                    false, tx, y + h, tw, paint, "Comes with " + pn) + 12;
            }
            if (a.HasParts)
            {
                // The app with what comes with it: each part, in install order, with what the car has.
                h += Para(g, "Comes with " + (a.Parts.Count() > 1 ? "these apps" : "this app"), F(13, true), Theme.Text, tx, y + h, tw, paint) + 4;
                h += Para(g, "Installing " + a.Name + " installs " + (a.Parts.Count() > 1 ? "them" : "it") + " too, in this order, each only when the car does not have that version or a newer one. " +
                    "Each is also an app of its own in the library. Uninstalling " + a.Name + " leaves " + (a.Parts.Count() > 1 ? "them" : "it") + " on the car.",
                    F(12.5f), Theme.Text2, tx, y + h, tw, paint) + 6;
                int n = 0;
                foreach (var (part, when) in a.Before.Select(p => (p, "before it: " + a.Name + " needs it to work"))
                    .Concat(new[] { (a, "") }).Concat(a.After.Select(p => (p, "after it"))))
                {
                    n++;
                    var pi = Inst(part.Package);
                    string state = part == a ? "" : !known ? "" : part.Held ? "   ·   on hold, not installed"
                        : pi == null ? "   ·   not on the car: installed with it"
                        : pi.VersionCode < part.VersionCode ? "   ·   older on the car (" + (pi.VersionName != "" ? pi.VersionName : "code " + pi.VersionCode) + "): updated with it"
                        : "   ·   on the car (" + (pi.VersionName != "" ? pi.VersionName : "code " + pi.VersionCode) + ")";
                    string line = n + ".  " + part.Name + (part.Version != "" ? " " + part.Version : "") + (part == a ? "   (this app)" : "   ·   " + when) + state;
                    h += Para(g, line, F(12.5f, part == a), part == a ? Theme.Text : Theme.Text2, tx + 12, y + h, tw - 12, paint) + 3;
                }
                h += 12;
            }
            if (a.Notes != "") h += Note(g, a.Notes, true, tx, y + h, tw, paint) + 12;
            if (!a.Manual && (a.AfterInstall.Count > 0 || a.BeforeUninstall.Count > 0))
            {
                // Everything done on the car besides the install itself is said here, command by command.
                string user = _car != null ? _car.User.ToString() : "{user}";
                h += Para(g, "Set up on the car", F(13, true), Theme.Text, tx, y + h, tw, paint) + 4;
                if (a.Setup != "") h += Para(g, a.Setup, F(12.5f), Theme.Text2, tx, y + h, tw, paint) + 8;
                foreach (var part in new[] { (title: "Right after installing, " + AppInfo.Name + " runs on the car:", steps: a.AfterInstall),
                                             (title: "Right before uninstalling:", steps: a.BeforeUninstall) })
                {
                    if (part.steps.Count == 0) continue;
                    h += Para(g, part.title, F(12.5f), Theme.Muted, tx, y + h, tw, paint) + 3;
                    foreach (var step in part.steps)
                        h += Para(g, step.Replace("{user}", user), Mono(11.5f), Theme.Text2, tx + 12, y + h, tw - 12, paint) + 2;
                    h += 6;
                }
                if (a.AfterInstall.Any(c => AppLibrary.SettingStep.IsMatch(c)))
                    h += Para(g, "The settings changed here are written down on the car first, and put back to what they were once the app is uninstalled.",
                        F(12.5f), Theme.Muted, tx, y + h, tw, paint) + 6;
                h += 6;
            }
            if (a.OnPage)
                h += Note(g, "Its publisher hands it out on its own page. Download it there (unpack it if it is a zip), then use \"Install APK file...\" here.", false, tx, y + h, tw, paint) + 12;
            if (!a.Manual && !_lib.HasFiles(a))
                h += Note(g, "This app's file is missing from the library folder (apps\\files), so it cannot be installed. See \"The app library\" in the README.", true, tx, y + h, tw, paint) + 12;
            else if (!a.Manual && !_lib.HasAllFiles(a))
                h += Note(g, "The file of " + Bundle.Names(a.Parts.Where(p => !p.Held && !_lib.HasFiles(p))) + ", which comes with it, is missing from the library folder (apps\\files), so it cannot be installed. See \"The app library\" in the README.", true, tx, y + h, tw, paint) + 12;

            var facts = new List<(string label, string value, string link)>();
            if (a.Package != "") facts.Add(("Package", a.Package, null));
            if (a.Version != "") facts.Add(("In the library", a.Version + (a.VersionCode > 0 ? "   (version code " + a.VersionCode + ")" : ""), null));
            if (a.Package != "")
                facts.Add(("On the car", !known ? "connect to see"
                    : inst == null ? "not installed"
                    : (inst.VersionName != "" ? inst.VersionName : "installed") + "   (version code " + inst.VersionCode + ")", null));
            if (a.Publisher != "") facts.Add(("From", a.Publisher, null));
            if (a.Signer != "") facts.Add(("Signed with", a.Signer, null));
            if (a.Files.Count > 0) facts.Add(("Size", SizeText(a.TotalSize) + (a.Files.Count > 1 ? "   (" + a.Files.Count + " files, installed together)" : "") +
                (a.HasParts ? "   (" + SizeText(a.TotalSize + a.Parts.Sum(p => p.TotalSize)) + " with what comes with it)" : ""), null));
            if (a.Source != "") facts.Add(("Source", a.Source, a.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? a.Source : null));
            foreach (var f in facts)
            {
                if (paint)
                {
                    Draw(g, f.label, F(12.5f), Theme.Muted, tx, y + h);
                    var vr = new RectangleF(tx + 104, y + h, tw - 104, 18);
                    if (f.link != null)
                    {
                        string lk = "link:" + a.Id;
                        DrawIn(g, f.value, F(12.5f), _hover == lk ? Theme.AccentHover : Theme.AccentText, vr);
                        float lw = Math.Min(vr.Width, TextW(g, f.value, F(12.5f)));
                        string url = f.link;
                        AddHit(lk, new RectangleF(vr.X, vr.Y, lw, 18), () => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } });
                    }
                    else DrawIn(g, f.value, F(12.5f), Theme.Text, vr);
                }
                h += 21;
            }
            h += 8;

            if (!a.Manual && !a.Held)
            {
                bool grant = Grant(a);
                if (paint)
                {
                    string gk = "grant:" + a.Id;
                    var sw = new RectangleF(tx, y + h + 3, 40, 22);
                    using (var track = Theme.Rounded(sw, 11))
                    using (var br = new SolidBrush(grant ? (_hover == gk ? Theme.AccentHover : Theme.Accent) : Theme.TonalHover))
                        g.FillPath(br, track);
                    using (var br = new SolidBrush(Color.White)) g.FillEllipse(br, grant ? sw.Right - 19 : sw.X + 3, sw.Y + 3, 16, 16);
                    Draw(g, "Grant every permission at install", F(13, true), Theme.Text, tx + 52, y + h - 2);
                    DrawIn(g, grant ? "On: the app never asks on the car's screen. Used at the next install or update."
                        : "Off: the app asks on the car's screen when it needs something. Used at the next install or update.",
                        F(12.5f), Theme.Muted, new RectangleF(tx + 52, y + h + 16, tw - 52, 18));
                    AddHit(gk, new RectangleF(tx, y + h - 2, Math.Min(tw, 420), 36), () => SetGrant(a, !grant));
                }
                h += 36 + 10;

                if (known && inst != null)
                {
                    bool can = !_working && _lib.HasAllFiles(a);
                    if (inst.VersionCode > a.VersionCode)
                    {
                        if (paint)
                        {
                            Button(g, "down:" + a.Id, new RectangleF(tx, y + h, 196, 30), "Install this older version", null, Kind.Tonal, can, () => Install(a, true));
                            DrawIn(g, "Replaces the newer one on the car and keeps its data, if the car allows a downgrade.", F(12.5f), Theme.Muted,
                                new RectangleF(tx + 208, y + h + 6, tw - 208, 18));
                        }
                        h += 30 + 6;
                    }
                    else if (inst.VersionCode == a.VersionCode)
                    {
                        if (paint)
                        {
                            Button(g, "again:" + a.Id, new RectangleF(tx, y + h, 124, 30), "Install again", null, Kind.Tonal, can, () => Install(a, false));
                            DrawIn(g, "Over the copy on the car, keeping its data.", F(12.5f), Theme.Muted, new RectangleF(tx + 136, y + h + 6, tw - 136, 18));
                        }
                        h += 30 + 6;
                    }
                }
            }
            return h + 10;
        }

        // ------------------------------------------------------------ painting: on the car

        private void PaintOnCar(Graphics g, ref float y)
        {
            float x = 20, w = LW - 40;
            if (_car == null || _installed == null)
            {
                string msg = _working ? "Connecting..." : "Connect to the car to see what is installed on it.";
                var f = F(14);
                Draw(g, msg, f, Theme.Muted, (LW - TextW(g, msg, f)) / 2, y + 60);
                y += 120;
                return;
            }
            var list = _installed.Values.Where(i => i.Added)
                .Select(i => new { App = i, Cat = _lib.Apps.FirstOrDefault(a => !a.Manual && a.Package == i.Package) })
                .OrderBy(e => e.Cat != null ? e.Cat.Name : e.App.Package, StringComparer.OrdinalIgnoreCase).ToList();
            Draw(g, list.Count == 0 ? "Nothing has been added to this car: only its own software is on it."
                : "Added to this car (" + list.Count + "). Its own software is not listed, and cannot be removed here.",
                F(12.5f, list.Count > 0), Theme.Muted, x + 4, y + 10);
            y += 34;
            if (list.Count == 0) return;
            var card = new RectangleF(x, y, w, list.Count * CarRowH);
            if (InView(card)) Flyout.Card(g, card);
            for (int i = 0; i < list.Count; i++, y += CarRowH)
            {
                var e = list[i];
                if (!InView(new RectangleF(x, y, w, CarRowH))) continue;
                if (i > 0) using (var p = new Pen(Theme.Border)) g.DrawLine(p, x + 62, y, x + w - 16, y);
                string name = e.Cat != null ? e.Cat.Name : e.App.Package;
                var cat = e.Cat;
                IconTile(g, cat != null ? cat.Id : "pkg:" + e.App.Package, cat != null ? cat.Name : e.App.Package.Split('.').Last(), cat != null ? (Func<Bitmap>)(() => _lib.LoadIcon(cat)) : null, false, x + 14, y + 10, 36);
                float right = x + w - 16 - 112;
                var app = e.App;
                bool essential = cat != null && cat.Essential;
                Button(g, "remove:" + app.Package, new RectangleF(right, y + 13, 112, 30), "Uninstall", Glyphs.Trash, Kind.Danger, !_working,
                    () => Uninstall(app.Package, name, essential));
                float tx = x + 62, tw = right - 14 - tx;
                DrawIn(g, name, F(14, true), Theme.Text, new RectangleF(tx, y + 9, tw, 20));
                string sub = (cat != null ? app.Package + "   ·   " : "") + (app.VersionName != "" ? app.VersionName : "version code " + app.VersionCode) +
                    (app.OverCarsOwn ? "   ·   installed over the car's own" : "") +
                    (cat != null && cat.PartOf.Count > 0 ? "   ·   comes with " + Bundle.Names(cat.PartOf) : "");
                DrawIn(g, sub, F(12.5f), Theme.Muted, new RectangleF(tx, y + 30, tw, 18));
            }
        }
    }
}
