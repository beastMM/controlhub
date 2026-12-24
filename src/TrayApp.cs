using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ControlHub
{
    internal static class TrayProgram
    {
        private static string _libDir;

        [STAThread]
        private static int Main(string[] args)
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            _libDir = Path.GetFullPath(Path.Combine(exeDir, "..", "lib", "lhm"));
            if (!Directory.Exists(_libDir))
                _libDir = Path.GetFullPath(Path.Combine(exeDir, "lib", "lhm"));

            AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
            {
                string simpleName = new AssemblyName(eventArgs.Name).Name;
                string candidate = Path.Combine(_libDir, simpleName + ".dll");
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            };

            if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                string r1, r2;
                bool ok1 = CurveEngine.RunSelfTests(out r1);
                bool ok2 = AuthManager.RunSelfTests(out r2);
                string combined = "=== CURVE ENGINE ===" + Environment.NewLine + r1 +
                                  Environment.NewLine + "=== AUTH & SECURITY ===" + Environment.NewLine + r2;
                File.WriteAllText(Path.Combine(exeDir, "selftest_last.txt"), combined, Encoding.UTF8);
                return (ok1 && ok2) ? 0 : 1;
            }

            return RunTray(args, exeDir);
        }

        private static bool IsLiveServerResponding(int port)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/health");
                req.Timeout = 500;
                req.ReadWriteTimeout = 500;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return resp.StatusCode == HttpStatusCode.OK;
                }
            }
            catch
            {
                return false;
            }
        }

        private static int ParsePortOverride(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase))
                {
                    int p;
                    if (int.TryParse(args[i + 1], out p) && p > 1024 && p < 65535)
                        return p;
                }
            }
            return 0;
        }

        private static string ParseArgValue(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private static int RunTray(string[] args, string exeDir)
        {
            bool minimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));
            bool noBrowser = args.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));
            int portOverride = ParsePortOverride(args);
            string tokenOutFile = ParseArgValue(args, "--write-test-token");
            int checkPort = portOverride > 0 ? portOverride : 5099;

            if (IsLiveServerResponding(checkPort))
            {
                if (!noBrowser)
                    OpenBrowser("http://127.0.0.1:" + checkPort + "/");
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string rootDir = Path.GetFullPath(Path.Combine(exeDir, ".."));
            string webRoot = Path.Combine(rootDir, "web");
            if (!Directory.Exists(webRoot))
                webRoot = Path.Combine(exeDir, "web");

            string configDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ControlHub");
            Directory.CreateDirectory(configDir);
            string configPath = Path.Combine(configDir, "config.json");
            string logPath = Path.Combine(configDir, "error.log");

            try
            {
                using (var ctx = new ControlHubTrayContext(configPath, webRoot, minimized, portOverride, tokenOutFile))
                {
                    Application.Run(ctx);
                }
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(logPath, DateTime.Now.ToString("o") + Environment.NewLine + ex.ToString(), Encoding.UTF8);
                }
                catch { }

                if (!noBrowser)
                {
                    MessageBox.Show(
                        "Could not start ControlHub:\n\n" + ex.Message + "\n\nLog: " + logPath,
                        "ControlHub",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return 1;
            }
        }

        internal static void OpenBrowser(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }

    internal sealed class ControlHubTrayContext : ApplicationContext
    {
        private readonly AuthManager _auth;
        private readonly HardwareBridge _bridge;
        private readonly WebServer _server;
        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _planMenu;
        private readonly System.Windows.Forms.Timer _uiTimer;
        private Icon _currentIcon;
        private string _lastColorKey = "";

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public ControlHubTrayContext(string configPath, string webRoot, bool minimized, int portOverride, string tokenOutFile)
        {
            _auth = new AuthManager();
            if (!string.IsNullOrEmpty(tokenOutFile))
            {
                try { File.WriteAllText(tokenOutFile, _auth.CurrentToken, Encoding.UTF8); } catch { }
            }

            _bridge = new HardwareBridge(configPath);
            try
            {
                _bridge.Start();
                int port = portOverride > 0 ? portOverride : _bridge.Config.Port;
                _server = new WebServer(_bridge, _auth, webRoot, port);
                _server.Start();
            }
            catch
            {
                try { if (_server != null) _server.Dispose(); } catch { }
                try { _bridge.Dispose(); } catch { }
                throw;
            }

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Dashboard", null, (s, e) => TrayProgram.OpenBrowser(_server.BaseUrl));
            menu.Items.Add("Show / Copy Session Token...", null, (s, e) => ShowTokenDialog());
            menu.Items.Add("Regenerate Token (Revoke All Sessions)", null, (s, e) =>
            {
                _auth.RegenerateToken();
                ShowTokenDialog();
            });
            menu.Items.Add(new ToolStripSeparator());

            var profMenu = new ToolStripMenuItem("Cooling Profile");
            profMenu.DropDownItems.Add("BIOS Auto (Default)", null, (s, e) => _bridge.RestoreAllToBios());
            profMenu.DropDownItems.Add("Quiet / Desktop", null, (s, e) => _bridge.ApplyProfile("quiet"));
            profMenu.DropDownItems.Add("Balanced", null, (s, e) => _bridge.ApplyProfile("balanced"));
            profMenu.DropDownItems.Add("Performance / Gaming", null, (s, e) => _bridge.ApplyProfile("performance"));
            menu.Items.Add(profMenu);

            _planMenu = new ToolStripMenuItem("Windows Power Plan");
            RebuildPowerPlanMenu();
            menu.Items.Add(_planMenu);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Restore All to BIOS", null, (s, e) => _bridge.RestoreAllToBios());
            menu.Items.Add("Exit (Restores BIOS)", null, (s, e) => ExitCleanly());

            _currentIcon = BuildStatusIcon(Color.FromArgb(63, 185, 80));
            _tray = new NotifyIcon
            {
                Icon = _currentIcon,
                Text = "ControlHub — Running",
                ContextMenuStrip = menu,
                Visible = true
            };
            _tray.DoubleClick += (s, e) => TrayProgram.OpenBrowser(_server.BaseUrl);

            SystemEvents.SessionEnding += OnSessionEnding;
            AppDomain.CurrentDomain.ProcessExit += (s, e) => SafeShutdown();

            _uiTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _uiTimer.Tick += (s, e) => UpdateTrayVisuals();
            _uiTimer.Start();
            UpdateTrayVisuals();

            if (!minimized)
            {
                TrayProgram.OpenBrowser(_server.BaseUrl);
                ShowTokenDialog();
            }
        }

        private void RebuildPowerPlanMenu()
        {
            _planMenu.DropDownItems.Clear();
            var plans = PowerPlanHelper.ListPlans();
            foreach (var p in plans)
            {
                string guid = p.Guid;
                var item = new ToolStripMenuItem(p.Name) { Checked = p.Active };
                item.Click += (s, e) =>
                {
                    string active;
                    PowerPlanHelper.SetPlanByGuid(guid, out active);
                    _bridge.RefreshExternalMeta();
                    RebuildPowerPlanMenu();
                };
                _planMenu.DropDownItems.Add(item);
            }
        }

        private void ShowTokenDialog()
        {
            using (var form = new Form())
            {
                form.Text = "ControlHub — Session Token";
                form.Width = 480;
                form.Height = 205;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.MinimizeBox = false;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.TopMost = true;

                var lbl = new Label
                {
                    Left = 14, Top = 12, Width = 438, Height = 38,
                    Text = "Paste this 256-bit session token into the ControlHub web dashboard to unlock your session. Never share it."
                };

                var box = new TextBox
                {
                    Left = 14, Top = 56, Width = 436, ReadOnly = true,
                    Font = new Font("Consolas", 10f, FontStyle.Bold),
                    Text = _auth.CurrentToken
                };

                var btnCopy = new Button { Left = 14, Top = 96, Width = 145, Height = 30, Text = "Copy Token" };
                btnCopy.Click += (s, e) =>
                {
                    Clipboard.SetText(box.Text);
                    btnCopy.Text = "Copied!";
                };

                var btnRotate = new Button { Left = 168, Top = 96, Width = 165, Height = 30, Text = "Regenerate Token" };
                btnRotate.Click += (s, e) =>
                {
                    box.Text = _auth.RegenerateToken();
                    btnCopy.Text = "Copy Token";
                };

                var btnOpen = new Button { Left = 342, Top = 96, Width = 108, Height = 30, Text = "Open Web" };
                btnOpen.Click += (s, e) => TrayProgram.OpenBrowser(_server.BaseUrl);

                var hint = new Label
                {
                    Left = 14, Top = 135, Width = 438, Height = 22,
                    ForeColor = Color.DimGray,
                    Text = "URL: " + _server.BaseUrl + "  (localhost only · HttpOnly SameSite=Strict)"
                };

                form.Controls.AddRange(new Control[] { lbl, box, btnCopy, btnRotate, btnOpen, hint });
                form.ShowDialog();
            }
        }

        private void UpdateTrayVisuals()
        {
            var snap = _bridge.GetLatestSnapshot();
            if (snap == null) return;

            double cpu = snap.CpuPackageC ?? 0;
            double brd = snap.BoardHighlightTempC ?? 0;
            double gpu = snap.GpuCoreC ?? 0;

            string colorKey = "ok";
            Color col = Color.FromArgb(63, 185, 80);
            if (snap.EmergencyActive || cpu >= 82 || brd >= 85 || gpu >= 82)
            {
                colorKey = "bad";
                col = Color.FromArgb(248, 81, 73);
            }
            else if (cpu >= 70 || brd >= 72 || gpu >= 74)
            {
                colorKey = "warn";
                col = Color.FromArgb(245, 158, 11);
            }

            if (colorKey != _lastColorKey)
            {
                _lastColorKey = colorKey;
                Icon next = BuildStatusIcon(col);
                Icon prev = _currentIcon;
                _currentIcon = next;
                _tray.Icon = next;
                if (prev != null)
                {
                    IntPtr h = prev.Handle;
                    prev.Dispose();
                    DestroyIcon(h);
                }
            }

            string tip = string.Format(
                CultureInfo.InvariantCulture,
                "ControlHub | CPU {0:0}C GPU {1:0}C | {2}",
                cpu, gpu, snap.ActiveProfile ?? "");
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _tray.Text = tip;
        }

        private static Icon BuildStatusIcon(Color fill)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(22, 27, 34)))
                    g.FillEllipse(bg, 1, 1, 30, 30);
                using (var pen = new Pen(fill, 3.5f))
                    g.DrawEllipse(pen, 3, 3, 26, 26);
                using (var br = new SolidBrush(fill))
                using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("CH", f, br, new RectangleF(0, 1, 32, 31), sf);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e) => SafeShutdown();

        private void ExitCleanly()
        {
            SafeShutdown();
            ExitThread();
        }

        private void SafeShutdown()
        {
            try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
            try { _uiTimer.Stop(); _uiTimer.Dispose(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            try { _server.Dispose(); } catch { }
            try { _bridge.Dispose(); } catch { }
        }
    }
}
