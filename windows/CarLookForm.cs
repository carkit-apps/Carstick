using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Carstick
{
    /// <summary>
    /// The "Car look" window: pick a model (the car or Santa's sleigh), a colour and a style, see
    /// a preview, and put it on the car's parking view (or take it off). Opened from the store window.
    /// </summary>
    internal sealed class CarLookForm : Form
    {
        private static CarLookForm _current;
        /// <summary>Something is being sent to the car from this window.</summary>
        public static bool Busy => _current != null && _current._busy;

        public static void ShowFor(TrayApp tray, IWin32Window owner)
        {
            if (_current != null && !_current.IsDisposed)
            {
                if (_current.WindowState == FormWindowState.Minimized) _current.WindowState = FormWindowState.Normal;
                _current.Activate();
                return;
            }
            _current = new CarLookForm(tray);
            _current.Show(owner);
        }

        /// <summary>Tests: a picture of the window for the car connected now.</summary>
        internal static void ShotOpen(TrayApp tray, IWin32Window owner, string png)
        {
            ShowFor(tray, owner);
            var until = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(50); }
            using (var bmp = new Bitmap(_current.Width, _current.Height))
            {
                _current.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            }
            Log.Write("script: lookshot apply=" + _current._apply.Enabled + " original=" + _current._original.Enabled + " readcar=" + _current._readCar.Enabled + " why=" + _current._noRoot.Visible);
            _current.Close();
        }

        /// <summary>Tests: a picture of the window with a look chosen (no tray, nothing sent anywhere).</summary>
        internal static void Shot(string lookKey, string png)
        {
            using (var f = new CarLookForm(null))
            {
                f._look = Look.Parse(lookKey);
                f.StartPosition = FormStartPosition.Manual;
                f.Location = new Point(40, 40);
                f.Show(); // at the size a user gets (scaled for the display)
                f.Changed(save: false);
                var until = DateTime.UtcNow.AddSeconds(CarLookOriginals.Problem(CarLookOriginals.CacheDir) != null ? 1 : 60);
                while ((f._preview.Image == null || f._status.Text.StartsWith("Drawing")) && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(50); }
                Application.DoEvents();
                using (var bmp = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                    bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                }
                f.Close();
            }
        }

        private readonly TrayApp _tray;
        private readonly CarLook.Settings _settings = CarLook.Settings.Load();
        private Look _look;
        private volatile bool _busy;
        private int _previewSeq;

        private readonly PictureBox _preview = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill };
        private readonly Label _status = new Label { AutoSize = false, Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(10, 6, 10, 6) };
        private readonly Label _originals = new Label { AutoSize = false, Height = 34 };
        private readonly List<Button> _modelButtons = new List<Button>(), _colourButtons = new List<Button>(), _styleButtons = new List<Button>();
        private readonly Button _apply = new Button { Text = "Apply to the car", Height = 38 };
        private readonly Button _original = new Button { Text = "Back to original", Height = 34 };
        private readonly CheckBox _auto = new CheckBox { Text = "Put this look back by itself after the car restarts (only when the car is in P)", AutoSize = false, Height = 46 };
        private readonly Button _readCar = new Button { Text = "Read from the car", Height = 28 };
        private readonly Button _readFolder = new Button { Text = "Choose a folder...", Height = 28 };
        /// <summary>In the preview's place while the car's own files are not there yet: what to do, with the two ways.</summary>
        private readonly TableLayoutPanel _empty = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Visible = false };
        private readonly Button _emptyRead = new Button { Text = "Read from the car", Height = 38 };
        private readonly Button _emptyFolder = new Button { Text = "Choose a folder...", Height = 38 };
        /// <summary>Above the buttons that need the car, when it gives no root: why they are grey (a disabled button shows no hint of its own).</summary>
        private readonly Label _noRoot = new Label { AutoSize = false, Visible = false, Text = "\u24D8  " + CarRoot.Short + " Click to read why.", Cursor = Cursors.Hand };
        private Color? _custom;
        private float _k = 1;
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);
        private int S(int v) => (int)Math.Round(v * _k);

        private CarLookForm(TrayApp tray)
        {
            _tray = tray;
            _k = Flyout.DpiScaleAt(Cursor.Position);
            AutoScaleMode = AutoScaleMode.None;
            foreach (Control c in new Control[] { _status, _originals, _apply, _original, _auto, _readCar, _readFolder }) c.Height = S(c.Height);
            _status.Padding = new Padding(S(10), S(6), S(10), S(6));
            _look = Look.Parse(_settings.Look);
            if (_look.Base != null && !CarLook.Colours.Any(c => c.C.HasValue && c.C.Value.ToArgb() == _look.Base.Value.ToArgb())) _custom = _look.Base;
            Text = AppInfo.Name + " - Car look";
            Icon = Icons.App;
            StartPosition = FormStartPosition.CenterScreen;
            Font = Theme.UiFont(9.5f);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(S(1280), wa.Width - 40), Math.Min(S(820), wa.Height - 40));
            MinimumSize = new Size(Math.Min(S(900), wa.Width - 40), Math.Min(S(600), wa.Height - 40));

            var left = new Panel { Dock = DockStyle.Left, Width = S(372), Padding = new Padding(S(14), S(10), S(0), S(10)) };
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill, AutoScroll = true };
            left.Controls.Add(flow);
            flow.HandleCreated += (o, e) => { try { SetWindowTheme(flow.Handle, "DarkMode_Explorer", null); } catch { } }; // dark scroll bar
            int fw = S(330);

            flow.Controls.Add(Heading("Model"));
            var models = new FlowLayoutPanel { Width = fw, Height = S(40), Margin = new Padding(S(0)) };
            foreach (var (id, name) in new[] { ("car", "The car"), ("sleigh", "Santa's sleigh") })
            {
                var b = new Button { Text = name, Width = S(150), Height = S(32), Tag = id, Margin = new Padding(S(0), S(0), S(8), S(0)) };
                b.Click += (o, e) => { _look.Model = (string)((Button)o).Tag; Changed(); };
                _modelButtons.Add(b); models.Controls.Add(b);
            }
            flow.Controls.Add(models);

            flow.Controls.Add(Heading("Colour"));
            var colours = new FlowLayoutPanel { Width = fw, Height = S(150), Margin = new Padding(S(0)) };
            foreach (var c in CarLook.Colours)
            {
                var b = new Button { Width = S(70), Height = S(40), Tag = c, Margin = new Padding(S(0), S(0), S(8), S(8)), Text = "" };
                new ToolTip().SetToolTip(b, c.Name);
                b.Paint += PaintSwatch;
                b.Click += (o, e) => { _look.Base = ((CarLook.Swatch)((Button)o).Tag).C; Changed(); };
                _colourButtons.Add(b); colours.Controls.Add(b);
            }
            var custom = new Button { Width = S(70), Height = S(40), Tag = null, Margin = new Padding(S(0), S(0), S(8), S(8)), Text = "Custom..." };
            custom.Click += (o, e) =>
            {
                using (var d = new ColorDialog { FullOpen = true, Color = _look.Base ?? Color.FromArgb(200, 20, 28) })
                    if (d.ShowDialog(this) == DialogResult.OK) { _custom = Color.FromArgb(255, d.Color); _look.Base = _custom; Changed(); }
            };
            custom.Paint += PaintSwatch;
            _colourButtons.Add(custom); colours.Controls.Add(custom);
            flow.Controls.Add(colours);

            flow.Controls.Add(Heading("Style"));
            var styles = new FlowLayoutPanel { Width = fw, Height = S(112), Margin = new Padding(S(0)) };
            foreach (var s in CarLook.Styles)
            {
                var b = new Button { Text = s.Name, Width = S(102), Height = S(30), Tag = s.Id, Margin = new Padding(S(0), S(0), S(6), S(6)) };
                b.Click += (o, e) => { _look.Style = (string)((Button)o).Tag; Changed(); };
                _styleButtons.Add(b); styles.Controls.Add(b);
            }
            flow.Controls.Add(styles);

            flow.Controls.Add(Note("The look stays until the car restarts; the car then shows its own look again. " +
                "Applying restarts the parking camera view for a few seconds, so " + AppInfo.Name + " only does it with the car in P. " +
                "It reads the gear from Carkit on the car; without Carkit, you are asked to confirm.", fw, S(104)));
            _apply.Width = fw; _original.Width = fw;
            foreach (var b in new[] { _apply, _original, _readCar, _emptyRead }) b.Paint += PaintDisabled;
            _apply.Click += (o, e) => Apply();
            _original.Click += (o, e) => BackToOriginal();
            _noRoot.Width = fw; _noRoot.Height = S(52);
            _noRoot.Padding = new Padding(S(10), S(8), S(10), S(6));
            _noRoot.Margin = new Padding(0, 0, 0, S(8));
            _noRoot.Click += (o, e) => MessageBox.Show(this, CarRoot.Why, "Car look is not possible in this car", MessageBoxButtons.OK, MessageBoxIcon.Information);
            new ToolTip().SetToolTip(_noRoot, CarRoot.Short);
            flow.Controls.Add(_noRoot);
            flow.Controls.Add(_apply);
            flow.Controls.Add(_original);
            _auto.Width = fw;
            _auto.Checked = _settings.Auto;
            _auto.CheckedChanged += (o, e) => { _settings.Auto = _auto.Checked; _settings.Save(); };
            flow.Controls.Add(_auto);

            flow.Controls.Add(Heading("The car's own files"));
            _originals.Width = fw;
            flow.Controls.Add(_originals);
            var orow = new FlowLayoutPanel { Width = fw, Height = S(34), Margin = new Padding(S(0)) };
            _readCar.Width = S(150); _readFolder.Width = S(150);
            _readCar.Click += (o, e) => ReadFromCar();
            _readFolder.Click += (o, e) => ReadFromFolder();
            orow.Controls.Add(_readCar); orow.Controls.Add(_readFolder);
            flow.Controls.Add(orow);

            var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(0), S(10), S(10), S(0)) };
            right.Controls.Add(_preview);
            // The first time: no preview without the car's files, so the window says how to get them.
            _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _empty.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _empty.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            _empty.Controls.Add(new Label
            {
                Text = "One more step before the first look", AutoSize = true, Anchor = AnchorStyles.None,
                Font = Theme.UiFont(12f, FontStyle.Bold), Margin = new Padding(0, 0, 0, S(8)),
            }, 0, 1);
            _empty.Controls.Add(new Label
            {
                Text = AppInfo.Name + " makes each look from the car's own parking-view files. " +
                    "Read them once from the car, or choose a copy of them on this computer.",
                AutoSize = false, Width = S(460), Height = S(64), TextAlign = ContentAlignment.TopCenter, Anchor = AnchorStyles.None,
                Font = Theme.UiFont(10.5f),
            }, 0, 2);
            var emptyRow = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.None, WrapContents = false, Margin = new Padding(0, S(8), 0, 0) };
            _emptyRead.Width = _emptyFolder.Width = S(180);
            _emptyRead.Height = _emptyFolder.Height = S(38);
            _emptyRead.Margin = new Padding(0, 0, S(10), 0);
            _emptyRead.Click += (o, e) => ReadFromCar();
            _emptyFolder.Click += (o, e) => ReadFromFolder();
            emptyRow.Controls.Add(_emptyRead); emptyRow.Controls.Add(_emptyFolder);
            _empty.Controls.Add(emptyRow, 0, 3);
            right.Controls.Add(_empty);
            _empty.BringToFront();
            Controls.Add(right);
            Controls.Add(left);
            Controls.Add(_status);

            Theme.Style(this);
            Theme.Primary(_apply);
            Theme.Primary(_emptyRead);
            _preview.BackColor = Color.FromArgb(24, 26, 31);
            _status.BackColor = Theme.Card;
            _noRoot.BackColor = Theme.WarnBg;
            _noRoot.ForeColor = Theme.WarnFg;
            CarLookAuto.Applied += OnAutoApplied;
            CarRoot.Changed += OnRootChanged;
            var car = _tray?.Car;
            if (car != null) Task.Run(() => CarRoot.Ask(car));
            Changed(save: false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyChrome(this);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy)
            {
                e.Cancel = true;
                MessageBox.Show(this, "The car is being changed: wait for it to finish, then close.", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            CarLookAuto.Applied -= OnAutoApplied;
            CarRoot.Changed -= OnRootChanged;
            if (_current == this) _current = null;
            _preview.Image?.Dispose();
            base.OnFormClosed(e);
        }

        private void OnRootChanged() => Ui(() => Changed(save: false));

        private void OnAutoApplied(string said) => Ui(() => Status("Re-applied by itself: " + said, false));

        private static Label Heading(string s) => new Label { Text = s, AutoSize = true, Font = Theme.UiFont(10.5f, FontStyle.Bold), Margin = new Padding(0, 10, 0, 6) };

        private static Label Note(string s, int w, int h) => new Label { Text = s, AutoSize = false, Width = w, Height = h, Margin = new Padding(0, 8, 0, 8), ForeColor = Theme.Muted };

        /// <summary>Windows writes a disabled button in black, which cannot be read on the dark window: written again in grey.</summary>
        private static void PaintDisabled(object sender, PaintEventArgs e)
        {
            var b = (Button)sender;
            if (b.Enabled) return;
            var r = b.ClientRectangle;
            r.Inflate(-3, -3);
            using (var br = new SolidBrush(b.BackColor)) e.Graphics.FillRectangle(br, r);
            TextRenderer.DrawText(e.Graphics, b.Text, b.Font, r, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private void PaintSwatch(object sender, PaintEventArgs e)
        {
            var b = (Button)sender;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var sw = b.Tag as CarLook.Swatch;
            Color? c = sw != null ? sw.C : _custom;
            bool selected = sw != null ? (sw.C == null ? _look.Base == null : _look.Base.HasValue && _look.Base.Value.ToArgb() == sw.C.Value.ToArgb())
                                       : _custom.HasValue && _look.Base.HasValue && _look.Base.Value.ToArgb() == _custom.Value.ToArgb() && !CarLook.Colours.Any(x => x.C.HasValue && x.C.Value.ToArgb() == _custom.Value.ToArgb());
            var r = new RectangleF(3, 3, b.Width - 7, b.Height - 7);
            using (var path = Theme.Rounded(r, 6))
            {
                if (c.HasValue) using (var br = new SolidBrush(c.Value)) g.FillPath(br, path);
                else if (sw != null)
                    using (var br = new LinearGradientBrush(r, Color.FromArgb(150, 152, 156), Color.FromArgb(70, 72, 76), 45f)) g.FillPath(br, path);
                else using (var br = new SolidBrush(Theme.Tonal)) g.FillPath(br, path);
                using (var pen = new Pen(selected ? Theme.Accent : Theme.Border, selected ? 3f : 1f)) g.DrawPath(pen, path);
            }
            string label = sw == null ? (_custom.HasValue ? "Custom" : "Custom...") : sw.C == null ? "Original" : "";
            if (label != "")
            {
                var ink = c.HasValue && 0.3 * c.Value.R + 0.59 * c.Value.G + 0.11 * c.Value.B > 140 ? Color.Black : Color.White;
                if (!c.HasValue && sw == null) ink = Theme.Text;
                TextRenderer.DrawText(g, label, Theme.UiFont(8.5f), Rectangle.Round(r), ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private void Ui(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { }
        }

        private void Status(string s, bool bad)
        {
            _status.Text = s;
            _status.ForeColor = bad ? Theme.BadFg : Theme.Text;
        }

        // ------------------------------------------------------------ the choice and its preview

        private void Changed(bool save = true)
        {
            if (save) { _settings.Look = _look.Key; _settings.Save(); }
            foreach (var b in _modelButtons) Mark(b, (string)b.Tag == _look.Model);
            foreach (var b in _styleButtons) { Mark(b, (string)b.Tag == _look.Style && !_look.Sleigh); b.Enabled = !_look.Sleigh && !_busy; }
            foreach (var b in _colourButtons) b.Invalidate();
            var problem = CarLookOriginals.Problem(CarLookOriginals.CacheDir);
            _originals.Text = problem == null ? "Ready: the car's own files are read." : "Needed once: read them from the car, or from a copy on this computer.";
            _originals.ForeColor = problem == null ? Theme.Muted : Theme.WarnFg;
            bool can = !CarRoot.Refused; // this car gives no root: the preview still works, the car's buttons do not
            _apply.Enabled = !_busy && can && problem == null && !_look.IsOriginal;
            _original.Enabled = !_busy && can;
            _auto.AutoCheck = can; // (not Enabled: Windows would write it in black on the dark window)
            _auto.ForeColor = can ? Theme.Text : Theme.Muted;
            _readCar.Enabled = !_busy && can;
            _readFolder.Enabled = !_busy;
            _noRoot.Visible = !can;
            foreach (var b in _modelButtons.Concat(_colourButtons)) b.Enabled = !_busy;
            if (problem == null) RenderPreview();
            else Status("Car look starts from the car's own parking-view files, read once (" + problem + ").", false);
            _empty.Visible = problem != null;
            _preview.Visible = problem == null;
            _emptyRead.Enabled = !_busy && can;
            _emptyFolder.Enabled = !_busy;
            // A flat button keeps its colour when disabled: the main actions show their state.
            foreach (var b in new[] { _apply, _emptyRead })
            {
                b.BackColor = b.Enabled ? Theme.Accent : Theme.Tonal;
                b.ForeColor = b.Enabled ? Color.White : Theme.Muted;
            }
        }

        private void Mark(Button b, bool on)
        {
            b.BackColor = on ? Theme.AccentTint : Theme.Tonal;
            b.ForeColor = on ? Theme.AccentText : Theme.Text;
            b.Font = Theme.UiFont(9f, on ? FontStyle.Bold : FontStyle.Regular);
        }

        private void RenderPreview()
        {
            int seq = Interlocked.Increment(ref _previewSeq);
            var look = Look.Parse(_look.Key);
            if (!_busy) Status("Drawing the preview of " + look.Describe() + "...", false);
            Task.Run(() =>
            {
                try
                {
                    Thread.Sleep(120); // a quick series of clicks draws only the last
                    if (seq != Volatile.Read(ref _previewSeq)) return;
                    var painter = CarLookPainter.Get(out var problem);
                    if (painter == null) { Ui(() => Status(problem, true)); return; }
                    var lf = painter.Make(look);
                    if (seq != Volatile.Read(ref _previewSeq)) return;
                    var bmp = CarLookRender.Preview(lf);
                    Ui(() =>
                    {
                        if (seq != _previewSeq) { bmp.Dispose(); return; }
                        var old = _preview.Image;
                        _preview.Image = bmp;
                        old?.Dispose();
                        if (!_busy) Status(look.IsOriginal ? "The car's own look. \"Back to original\" takes any look off the car."
                            : "Preview of " + look.Describe() + ". The parking view will look like this (the 3D car's lighting differs a little).", false);
                    });
                }
                catch (Exception ex)
                {
                    Log.Write("car look: preview failed: " + ex);
                    Ui(() => Status("The preview could not be drawn: " + ex.Message, true));
                }
            });
        }

        // ------------------------------------------------------------ the car

        private void Run(string what, Action<Phone, Action<string>> job)
        {
            if (_busy) return;
            _busy = true;
            Changed(save: false);
            Status(what + "...", false);
            Task.Run(() =>
            {
                string error = null;
                try
                {
                    var p = _tray.GetCar(m => Ui(() => Status(m, false)));
                    job(p, m => Ui(() => Status(m.Replace("\n", "  "), false)));
                }
                catch (OperationCanceledException) { error = "Cancelled."; }
                catch (UserError ex) { error = ex.Message; }
                catch (Exception ex) { Log.Write("car look: " + what + ": " + ex); error = ex.Message; }
                Ui(() =>
                {
                    _busy = false;
                    Changed(save: false);
                    if (error != null)
                    {
                        Status(error.Split('\n')[0], true);
                        MessageBox.Show(this, error, AppInfo.Name + " - Car look", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                });
            });
        }

        /// <summary>
        /// Asks the gear first: refused out of P; when Carkit cannot tell, the user is asked whether
        /// the car is parked in P (on the UI thread). Returns false to stop.
        /// </summary>
        private bool GearOk(Phone p, out bool assumeP)
        {
            assumeP = false;
            var g = CarLookCar.Gear(p);
            if (g.InP) return true;
            if (g.Known) throw new UserError("The car is in " + g.Gear + ". The look is only changed with the car in P: changing it restarts the parking camera view.");
            bool yes = false;
            Invoke((Action)(() =>
            {
                yes = MessageBox.Show(this, AppInfo.Name + " could not read the gear: " + g.Why + ".\n\n" +
                    "Changing the look restarts the parking camera view for a few seconds.\n\nIs the car parked in P?",
                    AppInfo.Name + " - Car look", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            }));
            if (yes) Log.Write("car look: the gear is not known; the user confirmed the car is parked in P");
            assumeP = yes;
            return yes;
        }

        private void Apply()
        {
            var look = Look.Parse(_look.Key);
            Run("Putting " + look.Describe() + " on the car", (p, log) =>
            {
                if (!GearOk(p, out var assumeP)) { Ui(() => Status("Nothing was changed.", false)); return; }
                log("Making the files...");
                var painter = CarLookPainter.Get(out var problem) ?? throw new UserError(problem);
                var dir = CarLookCar.Save(painter.Make(look));
                Log.Write("car look: applying " + look.Describe() + " (" + look.Key + ")");
                var said = CarLookCar.Apply(p, dir, assumeP, log);
                _settings.Applied = look.Key;
                _settings.Save();
                Log.Write("car look: " + said);
                Ui(() => Status(said, false));
            });
        }

        private void BackToOriginal()
        {
            Run("Putting the car's own look back", (p, log) =>
            {
                if (!GearOk(p, out var assumeP)) { Ui(() => Status("Nothing was changed.", false)); return; }
                var said = CarLookCar.Original(p, assumeP, log);
                _settings.Applied = "";
                _settings.Save();
                Log.Write("car look: " + said);
                Ui(() => Status(said, false));
            });
        }

        private void ReadFromCar()
        {
            Run("Reading the car's own files", (p, log) =>
            {
                CarLookCar.PullOriginals(p, log);
                Ui(() => Status("The car's own files are read.", false));
            });
        }

        private void ReadFromFolder()
        {
            using (var d = new FolderBrowserDialog { Description = "Choose a folder with a copy of the car's parking-view files (an avm_resource or AVM folder copied from the car). Its subfolders are searched too." })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Cursor = Cursors.WaitCursor;
                    CarLookOriginals.Import(d.SelectedPath);
                    Status("The car's own files were copied from " + d.SelectedPath + ".", false);
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, AppInfo.Name + " - Car look", MessageBoxButtons.OK, MessageBoxIcon.Information); }
                finally { Cursor = Cursors.Default; Changed(save: false); }
            }
        }
    }
}
