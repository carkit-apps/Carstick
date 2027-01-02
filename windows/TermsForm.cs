using System;
using System.Drawing;
using System.Windows.Forms;

namespace Carstick
{
    /// <summary>The terms, shown before the first use: nothing runs until they are accepted. The same text is in DISCLAIMER.md.</summary>
    internal sealed class TermsForm : Form
    {
        /// <summary>Raise it when the text changes in substance: everyone is then asked again.</summary>
        public const int Version = 1;

        private const string Terms =
            "Carstick is a free hobby project for research and testing. The maker of your car has not made it, checked it or approved it.\r\n\r\n" +
            "It was not tested in your car. Cars and their software differ, also between versions and regions: yours may react differently.\r\n\r\n" +
            "It installs and removes apps in your car, gives them permissions, and can change the car's files and settings. This can fail at any moment, " +
            "stop functions of the car, cause damage or affect your warranty. Use it only while the car is parked, never rely on it for safety, and follow the law where you are.\r\n\r\n" +
            "The apps in the library come from different authors, with their own terms. That an app is listed is no promise that it works or is safe in your car.\r\n\r\n" +
            "You use it entirely at your own risk. It is provided \"as is\", with all its faults and without any warranty. You stay responsible for the car, " +
            "for your driving and for the safety of everyone in and around the car.\r\n\r\n" +
            "To the fullest extent the law allows, the authors are not liable for any injury, death, damage, loss, cost or fine, direct or indirect, whatever the cause, " +
            "including negligence, even if they were told it could happen. If others make a claim because of how you used Carstick, you answer for it, not the authors.";

        /// <summary>True when the terms were accepted, now or before. Test copies are not asked.</summary>
        public static bool Accepted()
        {
            if (AppInfo.IsTest) return true;
            var cfg = Config.Load();
            if (cfg.Terms >= Version) return true;
            using (var f = new TermsForm())
                if (f.ShowDialog() != DialogResult.OK) return false;
            cfg.Terms = Version;
            cfg.Save();
            return true;
        }

        private TermsForm()
        {
            Text = AppInfo.Name;
            Icon = Icons.App;
            // Sizes are for 100 % scaling, times the scaling of the screen it opens on (as the other windows do).
            float k = Flyout.DpiScaleAt(Cursor.Position);
            int S(float v) => (int)Math.Round(v * k);
            Rectangle R(int x, int y, int w, int h) => new Rectangle(S(x), S(y), S(w), S(h));
            Font = new Font("Segoe UI", 13.5f * k, GraphicsUnit.Pixel);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(640), S(600));
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            var title = new Label { Text = "Read this before you use Carstick", Font = new Font("Segoe UI Semibold", 19f * k, GraphicsUnit.Pixel), Bounds = R(22, 16, 596, 34) };
            var text = new TextBox
            {
                Text = Terms, Multiline = true, ReadOnly = true, TabStop = false, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                BackColor = Theme.Back, ForeColor = Theme.Text, Bounds = R(24, 60, 596, 466),
            };
            var tick = new CheckBox { Text = "I have read this and accept it", Bounds = R(24, 544, 340, 34) };
            var ok = new Button { Text = "Accept", DialogResult = DialogResult.OK, Enabled = false, Bounds = R(402, 544, 104, 34), BackColor = SystemColors.Control, ForeColor = SystemColors.ControlText };
            var no = new Button { Text = "Quit", DialogResult = DialogResult.Cancel, Bounds = R(516, 544, 104, 34), BackColor = SystemColors.Control, ForeColor = SystemColors.ControlText };
            tick.CheckedChanged += (o, e) => ok.Enabled = tick.Checked;
            Controls.AddRange(new Control[] { title, text, tick, ok, no });
            CancelButton = no;
            ActiveControl = tick;
            Shown += (o, e) => { text.Select(0, 0); text.ScrollToCaret(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyChrome(this);
        }
    }
}
