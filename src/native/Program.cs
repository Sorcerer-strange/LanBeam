using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("LanBeam")]
[assembly: AssemblyDescription("High-Speed LAN File Transfer & Communication")]
[assembly: AssemblyProduct("LanBeam")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace LanBeam
{
    internal class HostActions : IHostActions
    {
        private readonly string _settingsPath;

        public HostActions(string settingsPath)
        {
            _settingsPath = settingsPath;
        }

        public void SaveSettings(AppSettings settings)
        {
            string dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_settingsPath, JsonHelper.Serialize(settings));
        }

        public string[] PickFiles()
        {
            string[] result = null;
            RunSta(delegate()
            {
                using (var owner = CreateTopMostOwner())
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title = "Select Files to Send over LAN";
                    dlg.Multiselect = true;
                    dlg.CheckFileExists = true;
                    if (dlg.ShowDialog(owner) == DialogResult.OK)
                    {
                        result = dlg.FileNames;
                    }
                }
            });
            return result ?? new string[0];
        }

        public string PickFolder(string title, string initialPath)
        {
            string result = "";
            RunSta(delegate()
            {
                using (var owner = CreateTopMostOwner())
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = string.IsNullOrEmpty(title) ? "Select Folder" : title;
                    dlg.ShowNewFolderButton = true;
                    if (!string.IsNullOrEmpty(initialPath) && Directory.Exists(initialPath))
                    {
                        dlg.SelectedPath = initialPath;
                    }
                    if (dlg.ShowDialog(owner) == DialogResult.OK)
                    {
                        result = dlg.SelectedPath;
                    }
                }
            });
            return result;
        }

        public string GetClipboardText()
        {
            string text = "";
            RunSta(delegate()
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        text = Clipboard.GetText();
                    }
                }
                catch { }
            });
            return text;
        }

        public void OpenInExplorer(string path, bool selectFile)
        {
            try
            {
                if (selectFile && File.Exists(path))
                {
                    Process.Start("explorer.exe", "/select,\"" + path + "\"");
                }
                else
                {
                    if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                    Process.Start("explorer.exe", "\"" + path + "\"");
                }
            }
            catch { }
        }

        public bool AddFirewallRule(out string message)
        {
            string exePath = GetExePath();
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                message = "Executable path not found.";
                return false;
            }

            try
            {
                string args = string.Format(
                    "/c netsh advfirewall firewall delete rule name=\"LanBeam\" >nul 2>&1 & " +
                    "netsh advfirewall firewall add rule name=\"LanBeam\" dir=in action=allow program=\"{0}\" enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"LanBeam Ports\" dir=in action=allow protocol=TCP localport=48720,48722 enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"LanBeam Discovery\" dir=in action=allow protocol=UDP localport=48721 enable=yes profile=any",
                    exePath
                );

                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = args,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.WaitForExit(15000);
                        if (p.ExitCode == 0)
                        {
                            message = "Windows Firewall rules added for Private and Public LANs.";
                            return true;
                        }
                        message = "Firewall command exited with code " + p.ExitCode;
                        return false;
                    }
                }
                message = "Could not start firewall helper.";
                return false;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        public string GetExePath()
        {
            try { return Assembly.GetExecutingAssembly().Location; }
            catch { return ""; }
        }

        private static Form CreateTopMostOwner()
        {
            var f = new Form();
            f.TopMost = true;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-32000, -32000);
            f.Size = new Size(1, 1);
            return f;
        }

        private static void RunSta(ThreadStart action)
        {
            Exception captured = null;
            var t = new Thread(delegate()
            {
                try { action(); }
                catch (Exception ex) { captured = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (captured != null) throw captured;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool headless = false;
            string configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanBeam");
            string uiDirOverride = "";
            int? overrideCtrlPort = null;
            int? overrideDiscPort = null;
            int? overrideDataPort = null;
            string overrideName = null;
            string overrideSaveDir = null;
            bool? overrideAutoAccept = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--headless") headless = true;
                else if (a == "--config-dir" && i + 1 < args.Length) configDir = args[++i];
                else if (a == "--ui-dir" && i + 1 < args.Length) uiDirOverride = args[++i];
                else if (a == "--port" && i + 1 < args.Length) overrideCtrlPort = int.Parse(args[++i]);
                else if (a == "--discovery-port" && i + 1 < args.Length) overrideDiscPort = int.Parse(args[++i]);
                else if (a == "--data-port" && i + 1 < args.Length) overrideDataPort = int.Parse(args[++i]);
                else if (a == "--name" && i + 1 < args.Length) overrideName = args[++i];
                else if (a == "--save-dir" && i + 1 < args.Length) overrideSaveDir = args[++i];
                else if (a == "--auto-accept") overrideAutoAccept = true;
            }

            Directory.CreateDirectory(configDir);
            string settingsPath = Path.Combine(configDir, "settings.json");
            AppSettings settings = LoadOrCreateSettings(settingsPath);

            if (overrideCtrlPort.HasValue) settings.ControlPort = overrideCtrlPort.Value;
            if (overrideDiscPort.HasValue) settings.DiscoveryPort = overrideDiscPort.Value;
            if (overrideDataPort.HasValue) settings.DataPort = overrideDataPort.Value;
            if (!string.IsNullOrEmpty(overrideName)) settings.DeviceName = overrideName;
            if (!string.IsNullOrEmpty(overrideSaveDir)) settings.DownloadDir = overrideSaveDir;
            if (overrideAutoAccept.HasValue) settings.AutoAccept = overrideAutoAccept.Value;

            Directory.CreateDirectory(settings.DownloadDir);

            // Single-instance guard in normal GUI mode
            Mutex instanceMutex = null;
            EventWaitHandle wakeEvent = null;
            if (!headless)
            {
                bool createdNew;
                instanceMutex = new Mutex(true, "Local\\LanBeamSingleInstance_" + settings.ControlPort, out createdNew);
                wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\LanBeamWake_" + settings.ControlPort);
                if (!createdNew)
                {
                    wakeEvent.Set();
                    return 0;
                }
            }

            var host = new HostActions(settingsPath);
            var discovery = new NetworkDiscovery(settings, configDir);
            var engine = new TransferEngine(settings, discovery);
            var httpServer = new ControlHttpServer(settings, discovery, engine, host, uiDirOverride);

            try
            {
                httpServer.Start();
                engine.Start();
                discovery.Start();
            }
            catch (Exception ex)
            {
                if (headless)
                {
                    Console.Error.WriteLine("LanBeam startup error: " + ex.ToString());
                }
                else
                {
                    MessageBox.Show("LanBeam failed to start network services: " + ex.Message, "LanBeam", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return 1;
            }

            string localUrl = string.Format("http://127.0.0.1:{0}/", settings.ControlPort);

            if (headless)
            {
                var exitEv = new ManualResetEvent(false);
                Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    exitEv.Set();
                };
                exitEv.WaitOne();
                httpServer.Dispose();
                engine.Dispose();
                discovery.Dispose();
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string profileDir = Path.Combine(configDir, "WebProfile");
            Directory.CreateDirectory(profileDir);

            Action openUi = delegate()
            {
                OpenAppWindow(localUrl, profileDir);
            };

            // Wake listener for second launch
            var exitSignal = new ManualResetEvent(false);
            Thread wakeThread = new Thread(delegate()
            {
                WaitHandle[] handles = new WaitHandle[] { exitSignal, wakeEvent };
                while (true)
                {
                    int idx = WaitHandle.WaitAny(handles, 1000);
                    if (idx == 0) break;
                    if (idx == 1) openUi();
                }
            });
            wakeThread.IsBackground = true;
            wakeThread.Start();

            using (Icon trayIconImg = CreateAppIcon())
            using (var tray = new NotifyIcon())
            {
                tray.Icon = trayIconImg;
                tray.Text = string.Format("LanBeam — {0} (Port {1})", settings.DeviceName, settings.ControlPort);
                tray.Visible = true;

                var menu = new ContextMenu();
                menu.MenuItems.Add("Open LanBeam", delegate { openUi(); });
                menu.MenuItems.Add("Open Received Folder", delegate { host.OpenInExplorer(settings.DownloadDir, false); });
                menu.MenuItems.Add("-");
                menu.MenuItems.Add("Quit LanBeam", delegate
                {
                    exitSignal.Set();
                    tray.Visible = false;
                    Application.ExitThread();
                });

                tray.ContextMenu = menu;
                tray.DoubleClick += delegate { openUi(); };

                openUi();
                Application.Run();
            }

            exitSignal.Set();
            httpServer.Dispose();
            engine.Dispose();
            discovery.Dispose();
            if (instanceMutex != null)
            {
                try { instanceMutex.ReleaseMutex(); instanceMutex.Dispose(); } catch { }
            }
            return 0;
        }

        private static AppSettings LoadOrCreateSettings(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    AppSettings loaded = JsonHelper.Deserialize<AppSettings>(json);
                    if (loaded != null)
                    {
                        if (string.IsNullOrEmpty(loaded.DeviceId)) loaded.DeviceId = Guid.NewGuid().ToString("N");
                        if (string.IsNullOrEmpty(loaded.DeviceName)) loaded.DeviceName = Environment.MachineName;
                        if (string.IsNullOrEmpty(loaded.DownloadDir)) loaded.DownloadDir = new AppSettings().DownloadDir;
                        if (loaded.ControlPort <= 0) loaded.ControlPort = 48720;
                        if (loaded.DiscoveryPort <= 0) loaded.DiscoveryPort = 48721;
                        if (loaded.DataPort <= 0) loaded.DataPort = 48722;
                        if (loaded.ParallelStreams <= 0) loaded.ParallelStreams = 4;
                        return loaded;
                    }
                }
                catch { }
            }
            var fresh = new AppSettings();
            try { File.WriteAllText(path, JsonHelper.Serialize(fresh)); } catch { }
            return fresh;
        }

        private static void OpenAppWindow(string url, string profileDir)
        {
            string browser = FindAppBrowser();
            if (!string.IsNullOrEmpty(browser))
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = browser,
                        Arguments = string.Format("--app=\"{0}\" --user-data-dir=\"{1}\" --window-size=1200,790 --no-first-run --no-default-browser-check", url, profileDir),
                        UseShellExecute = false
                    };
                    Process.Start(psi);
                    return;
                }
                catch { }
            }
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { }
        }

        private static string FindAppBrowser()
        {
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            string[] candidates = new string[]
            {
                Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe")
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            return "";
        }

        private static Icon CreateAppIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(255, 37, 99, 235)))
                {
                    g.FillEllipse(bg, 1, 1, 30, 30);
                }
                using (var pen = new Pen(Color.White, 2.5f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 8, 13, 22, 13);
                    g.DrawLine(pen, 18, 9, 22, 13);
                    g.DrawLine(pen, 18, 17, 22, 13);
                    g.DrawLine(pen, 24, 21, 10, 21);
                    g.DrawLine(pen, 14, 17, 10, 21);
                    g.DrawLine(pen, 14, 25, 10, 21);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }
    }
}
