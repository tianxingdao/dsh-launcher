using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace DshLauncher
{
    internal static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr h, int cmd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr h);

        internal static string AppDir;

        [STAThread]
        private static void Main()
        {
            AppDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(AppDir)) AppDir = Directory.GetCurrentDirectory();

            var argv = Environment.GetCommandLineArgs();
            if (argv.Length > 1 && argv[1] == "--dump-interfaces")
            {
                var sb = new StringBuilder();
                foreach (var it in HostItem.Enumerate())
                    sb.AppendLine(it.Value + "\t" + it.Label);
                File.WriteAllText(Path.Combine(AppDir, "interfaces.txt"), sb.ToString(), new UTF8Encoding(false));
                return;
            }

            if (Cli.TryRun(argv)) return;

            try { SetProcessDPIAware(); } catch { }

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                LogError("UI", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                LogError("AppDomain", e.ExceptionObject as Exception);
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 单实例：已经在跑就把它的窗口叫到前面——两个实例会互相覆盖 launcher.json，把记住的选择写乱
            bool isFirst;
            var mutex = new System.Threading.Mutex(true, @"Local\DshLauncher.SingleInstance", out isFirst);
            if (!isFirst)
            {
                try
                {
                    var selfId = Process.GetCurrentProcess().Id;
                    foreach (var p in Process.GetProcessesByName("DSHLauncher"))
                    {
                        if (p.Id == selfId) continue;
                        var h = p.MainWindowHandle;
                        if (h == IntPtr.Zero) continue;
                        if (IsIconic(h)) ShowWindow(h, 9);
                        SetForegroundWindow(h);
                        break;
                    }
                }
                catch (Exception ex) { LogError("single-instance", ex); }
                return;
            }

            Application.Run(new MainForm());
            GC.KeepAlive(mutex);
        }

        internal static void LogError(string where, Exception ex)
        {
            try
            {
                var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + where + "] " +
                           (ex == null ? "(null)" : ex.ToString()) + "\r\n";
                File.AppendAllText(Path.Combine(AppDir, "launcher-error.log"), line, new UTF8Encoding(false));
            }
            catch { }
        }

        internal static void LogNote(string msg)
        {
            try
            {
                var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [note] " + msg + "\r\n";
                File.AppendAllText(Path.Combine(AppDir, "launcher-error.log"), line, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    /// <summary>无界面模式：--status / --stop，输出写到 stdout（重定向可见），退出码 0=成功。</summary>
    internal static class Cli
    {
        public static bool TryRun(string[] argv)
        {
            if (argv.Length < 2) return false;
            var cmd = argv[1].ToLowerInvariant();
            if (cmd != "--status" && cmd != "--stop") return false;

            int port = 3080;
            var state = Path.Combine(Program.AppDir, "launcher.json");
            try
            {
                if (File.Exists(state))
                {
                    var m = Regex.Match(File.ReadAllText(state, Encoding.UTF8), "\"port\"\\s*:\\s*(\\d+)");
                    if (m.Success) port = int.Parse(m.Groups[1].Value);
                }
            }
            catch { }

            string addr;
            int pid = MainForm.FindListener(port, out addr);
            if (pid == 0)
            {
                int dp = MainForm.DescriptorPort();
                if (dp > 0 && dp != port)
                {
                    int p2 = MainForm.FindListener(dp, out addr);
                    if (p2 != 0) { pid = p2; port = dp; }
                }
            }

            if (cmd == "--status")
            {
                Console.WriteLine("{\"running\":" + (pid != 0 ? "true" : "false") +
                                  ",\"pid\":" + pid + ",\"port\":" + port +
                                  ",\"listen\":\"" + addr + "\"}");
                Environment.ExitCode = pid != 0 ? 0 : 3;
                return true;
            }

            // --stop
            if (pid == 0)
            {
                Console.WriteLine("not running (port " + port + ")");
                Environment.ExitCode = 3;
                return true;
            }

            var killErrors = MainForm.KillTree(pid);
            Console.WriteLine("native kill pid=" + pid +
                              (killErrors.Count == 0 ? " ok" : " errors: " + string.Join(" | ", killErrors.ToArray())));
            var started = DateTime.Now;
            while ((DateTime.Now - started).TotalMilliseconds < 4000 && MainForm.FindListener(port, out addr) != 0)
                System.Threading.Thread.Sleep(150);
            if (MainForm.FindListener(port, out addr) != 0)
            {
                MainForm.ForceTerminate(pid);
                System.Threading.Thread.Sleep(500);
            }
            bool gone = MainForm.FindListener(port, out addr) == 0;
            Console.WriteLine(gone ? "stopped" : "still running");
            Environment.ExitCode = gone ? 0 : 1;
            return true;
        }

    }

    internal static class Native
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr handle, uint code);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>直接终止进程；成功返回 null，失败返回原因。</summary>
        public static string Kill(int pid)
        {
            const uint PROCESS_TERMINATE = 0x0001;
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
                return "OpenProcess 失败，Win32 错误码 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            try
            {
                if (!TerminateProcess(h, 1))
                    return "TerminateProcess 失败，Win32 错误码 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                return null;
            }
            finally { CloseHandle(h); }
        }
    }

    internal sealed class Snap
    {
        public bool Running;
        public int Port;
        public string Listen = "";
        public string Url;
        public int[] Pids = new int[0];
    }

    internal sealed class MainForm : Form
    {
        private const string ProcPattern =
            @"^\s*(?:""[^""]*node\.exe""|\S*node\.exe)\s+(?:""[^""]*@deepseek-ai[\\/]dsh[\\/]lib[\\/]bin\.js""|\S*@deepseek-ai[\\/]dsh[\\/]lib[\\/]bin\.js)\s+web(?:\s|$)";

        private readonly string statePath;
        private string logPath;
        private string errPath;
        private readonly string updateLogPath;

        private Label lblState, lblDetail, lblLogCaption, lblDir, lblPort, lblBind, lblChannel;
        private Button btnStart, btnRestart, btnStop, btnUpdate, btnOpen, btnCopy, btnLog, btnBrowse;
        private TextBox txtDir, txtLog;
        private NumericUpDown numPort;
        private ComboBox cmbHost, cmbChannel;
        private CheckBox chkAuto;
        private Timer timer;
        private ToolTip tips;

        private string workDir = @"D:\work\maintenance";
        private string bindHost = "";
        private int port = 3080;
        private bool autoOpen = true;
        private string channel = "latest";   // npm dist-tag：latest = 稳定，next = 预览（rc）
        private bool channelSaved;            // launcher.json 里存过通道就尊重用户选的

        private Snap lastSnap = new Snap();
        private volatile bool probing;
        private DateTime pendingSince = DateTime.MinValue;
        private bool pendingOpen;
        private string lastLogHash = "";
        private bool closing;
        private bool updating;
        private bool keepUpdateLog;
        private bool updateWasRunning;
        private bool suppressSave;
        private string updateDetail = "";

        public MainForm()
        {
            statePath = Path.Combine(Program.AppDir, "launcher.json");
            logPath = Path.Combine(Program.AppDir, "dsh-web.log");
            errPath = Path.Combine(Program.AppDir, "dsh-web.err.log");
            updateLogPath = Path.Combine(Program.AppDir, "dsh-update.log");

            LoadState();
            BuildUi();
            RefreshInterfaces();
            Apply(new Snap());
            StartProbe();
        }

        // ------------------------------------------------------------ UI

        private void BuildUi()
        {
            Text = "DSH 启动器";
            ClientSize = new Size(672, 574);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Color.FromArgb(246, 247, 250);
            Font = new Font("Microsoft YaHei UI", 9f);
            AutoScaleMode = AutoScaleMode.None;

            var panel = new Panel();
            panel.Location = new Point(16, 12);
            panel.Size = new Size(640, 100);
            panel.BackColor = Color.White;
            Controls.Add(panel);

            lblState = new Label();
            lblState.Text = "● 未运行";
            lblState.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            lblState.AutoSize = true;
            lblState.Location = new Point(18, 6);
            lblState.ForeColor = Color.FromArgb(110, 114, 122);
            panel.Controls.Add(lblState);

            lblDetail = new Label();
            lblDetail.Text = "";
            lblDetail.AutoSize = false;
            lblDetail.Size = new Size(600, 54);
            lblDetail.Location = new Point(18, 40);
            lblDetail.ForeColor = Color.FromArgb(88, 94, 104);
            panel.Controls.Add(lblDetail);

            btnStart = MakeButton("启动", 16, 122, 72, true);
            btnRestart = MakeButton("重启", 94, 122, 72, false);
            btnStop = MakeButton("关闭", 172, 122, 72, false);
            btnUpdate = MakeButton("更新 dsh", 250, 122, 96, false);
            btnOpen = MakeButton("打开界面", 352, 122, 96, false);
            btnCopy = MakeButton("复制地址", 454, 122, 96, false);
            btnLog = MakeButton("打开日志", 556, 122, 96, false);

            lblDir = new Label();
            lblDir.Text = "工作目录";
            lblDir.AutoSize = false;
            lblDir.Size = new Size(84, 20);
            lblDir.TextAlign = ContentAlignment.MiddleLeft;
            lblDir.Location = new Point(16, 175);
            Controls.Add(lblDir);

            txtDir = new TextBox();
            txtDir.Location = new Point(104, 172);
            txtDir.Size = new Size(476, 25);
            txtDir.Text = workDir;
            txtDir.TextChanged += delegate
            {
                if (Directory.Exists(txtDir.Text)) { workDir = txtDir.Text.Trim(); SaveState(); }
            };
            Controls.Add(txtDir);

            btnBrowse = new Button();
            btnBrowse.Text = "…";
            btnBrowse.Location = new Point(588, 171);
            btnBrowse.Size = new Size(66, 27);
            btnBrowse.Click += BrowseClick;
            Controls.Add(btnBrowse);

            lblPort = new Label();
            lblPort.Text = "端口";
            lblPort.AutoSize = true;
            lblPort.Location = new Point(16, 211);
            Controls.Add(lblPort);

            numPort = new NumericUpDown();
            numPort.Minimum = 1;
            numPort.Maximum = 65535;
            numPort.Value = port < 1 ? 3080 : port;
            numPort.Location = new Point(104, 207);
            numPort.Size = new Size(90, 25);
            Controls.Add(numPort);

            lblBind = new Label();
            lblBind.Text = "绑定网卡";
            lblBind.AutoSize = true;
            lblBind.TextAlign = ContentAlignment.MiddleLeft;
            lblBind.Location = new Point(206, 211);
            Controls.Add(lblBind);

            cmbHost = new ComboBox();
            cmbHost.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbHost.Location = new Point(290, 207);
            cmbHost.Size = new Size(298, 25);
            cmbHost.DropDown += delegate { try { RefreshInterfaces(); } catch (Exception ex) { Program.LogError("interfaces", ex); } };
            Controls.Add(cmbHost);

            chkAuto = new CheckBox();
            chkAuto.Text = "启动后自动打开浏览器";
            chkAuto.AutoSize = true;
            chkAuto.Checked = autoOpen;
            chkAuto.Location = new Point(104, 241);
            Controls.Add(chkAuto);

            lblChannel = new Label();
            lblChannel.Text = "更新通道";
            lblChannel.AutoSize = true;
            lblChannel.TextAlign = ContentAlignment.MiddleLeft;
            lblChannel.Location = new Point(322, 242);
            Controls.Add(lblChannel);

            cmbChannel = new ComboBox();
            cmbChannel.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbChannel.Location = new Point(400, 237);
            cmbChannel.Size = new Size(254, 25);
            cmbChannel.Items.Add("稳定（@latest）");
            cmbChannel.Items.Add("预览（@next，rc 版）");
            // 没存过通道就跟着已装版本走：装的是 rc/alpha 就默认停在预览通道，免得一点更新被降回稳定版
            if (!channelSaved) channel = IsPreview(ReadDshVersion(ResolveDshBin())) ? "next" : "latest";
            cmbChannel.SelectedIndex = channel == "next" ? 1 : 0;
            Controls.Add(cmbChannel);

            lblLogCaption = new Label();
            lblLogCaption.Text = "最近日志";
            lblLogCaption.AutoSize = true;
            lblLogCaption.Location = new Point(16, 276);
            Controls.Add(lblLogCaption);

            txtLog = new TextBox();
            txtLog.Location = new Point(16, 298);
            txtLog.Size = new Size(640, 260);
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.WordWrap = false;
            txtLog.Font = new Font("Consolas", 8.5f);
            txtLog.BackColor = Color.FromArgb(250, 250, 252);
            Controls.Add(txtLog);

            tips = new ToolTip();
            tips.AutoPopDelay = 12000;
            tips.InitialDelay = 400;
            tips.ReshowDelay = 100;
            tips.SetToolTip(lblDir, "dsh web 的启动目录：决定加载哪个项目的 .env、以及相对路径的基准。");
            tips.SetToolTip(txtDir, "dsh web 的启动目录：决定加载哪个项目的 .env、以及相对路径的基准。");
            tips.SetToolTip(cmbHost, "绑定到哪个本机地址；默认 127.0.0.1 只允许本机访问。");
            tips.SetToolTip(numPort, "监听端口，默认 3080。");
            tips.SetToolTip(btnUpdate, "按上面选的「更新通道」更新全局 dsh：pnpm add -g @deepseek-ai/dsh@<通道> --node-linker=hoisted（会先关闭正在运行的实例，完成后自检）。");
            tips.SetToolTip(cmbChannel, "@latest 只跟官方标为稳定的版本；刚发的 rc 预览版挂在 @next 上（GitHub release 看到的新版通常在那里）。选择会记进 launcher.json。");

            btnStart.Click += StartClick;
            btnRestart.Click += RestartClick;
            btnStop.Click += StopClick;
            btnUpdate.Click += UpdateClick;
            btnOpen.Click += OpenClick;
            btnCopy.Click += CopyClick;
            btnLog.Click += LogClick;

            // 选择即记忆：改完不用点任何按钮，直接关窗口也不会丢
            cmbHost.SelectedIndexChanged += delegate { SaveSelection(); };
            numPort.ValueChanged += delegate { SaveSelection(); };
            chkAuto.CheckedChanged += delegate { SaveSelection(); };
            cmbChannel.SelectedIndexChanged += delegate { SaveSelection(); };

            timer = new Timer();
            timer.Interval = 1500;
            timer.Tick += delegate { StartProbe(); };
            timer.Start();

            FormClosing += delegate
            {
                closing = true;
                try { timer.Stop(); } catch { }
                SaveSelection();
            };
        }

        /// <summary>把「选中的网卡 / 端口 / 自动打开」写回 launcher.json（工作目录在文本框里单独校验后保存）。</summary>
        private void SaveSelection()
        {
            if (suppressSave) return;
            try
            {
                var item = cmbHost.SelectedItem as HostItem;
                bindHost = item != null ? item.Value : "";
                port = (int)numPort.Value;
                autoOpen = chkAuto.Checked;
                channel = ChannelValue();
                SaveState();
            }
            catch (Exception ex) { Program.LogError("save-selection", ex); }
        }

        private Button MakeButton(string text, int x, int y, int w, bool bold)
        {
            var b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, 34);
            b.UseVisualStyleBackColor = true;
            if (bold) b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            Controls.Add(b);
            return b;
        }

        // ------------------------------------------------------------ 探测（后台线程）

        private void StartProbe()
        {
            if (probing || closing || IsDisposed) return;
            probing = true;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                Snap snap = null;
                try { snap = Probe(); }
                catch (Exception ex) { Program.LogError("probe", ex); }

                try
                {
                    if (closing || IsDisposed || !IsHandleCreated) { probing = false; return; }
                    BeginInvoke(new Action(delegate
                    {
                        probing = false;
                        if (snap != null) { lastSnap = snap; Apply(snap); }
                    }));
                }
                catch { probing = false; }
            });
        }

        private Snap Probe()
        {
            var s = new Snap();
            s.Port = port;
            string addr;
            int pid = FindListener(port, out addr);
            if (pid == 0)
            {
                int dp = DescriptorPort();
                if (dp > 0)
                {
                    pid = FindListener(dp, out addr);
                    if (pid != 0) s.Port = dp;
                }
            }
            var pids = new List<int>();
            if (pid > 0) pids.Add(pid);
            foreach (var w in WmiProcs())
                if (!pids.Contains(w.Pid)) pids.Add(w.Pid);

            s.Pids = pids.ToArray();
            s.Running = pids.Count > 0;
            s.Listen = addr ?? "";
            s.Url = ReadBannerUrl();
            return s;
        }

        private static string RunCapture(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = Process.Start(psi))
                {
                    var sb = new StringBuilder();
                    var buf = new char[8192];
                    int n;
                    var started = DateTime.Now;
                    while ((n = p.StandardOutput.Read(buf, 0, buf.Length)) > 0)
                    {
                        sb.Append(buf, 0, n);
                        if ((DateTime.Now - started).TotalMilliseconds > timeoutMs) break;
                    }
                    try { p.WaitForExit(2000); } catch { }
                    return sb.ToString();
                }
            }
            catch (Exception ex) { Program.LogError("capture:" + file, ex); return null; }
        }

        internal static int FindListener(int port, out string address)
        {
            address = "";
            if (port <= 0) return 0;
            var outp = RunCapture("netstat.exe", "-ano -p TCP", 4000);
            if (string.IsNullOrEmpty(outp)) return 0;
            foreach (var raw in outp.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var parts = Regex.Split(line, "\\s+");
                if (parts.Length < 5) continue;
                if (!parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Regex.IsMatch(parts[1], ":" + port + "$")) continue;
                int pid;
                if (int.TryParse(parts[4], out pid) && pid > 0)
                {
                    var local = parts[1];
                    var idx = local.LastIndexOf(':');
                    if (idx > 0) local = local.Substring(0, idx);
                    address = local.Trim('[', ']');
                    return pid;
                }
            }
            return 0;
        }

        private static int ListeningPid(int port)
        {
            string ignored;
            return FindListener(port, out ignored);
        }

        private static List<ProcInfo2> WmiProcs()
        {
            var list = new List<ProcInfo2>();
            try
            {
                using (var s = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='node.exe'"))
                {
                    foreach (ManagementObject mo in s.Get())
                    {
                        var cmd = mo["CommandLine"] as string;
                        if (cmd == null) continue;
                        if (!Regex.IsMatch(cmd, ProcPattern)) continue;
                        list.Add(new ProcInfo2(Convert.ToInt32(mo["ProcessId"]), cmd));
                    }
                }
            }
            catch (Exception ex) { Program.LogError("wmi", ex); }
            return list;
        }

        internal static int DescriptorPort()
        {
            try
            {
                var home = Environment.GetEnvironmentVariable("DSH_HOME");
                if (string.IsNullOrEmpty(home))
                    home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
                var p = Path.Combine(home, @"dsh-config-manager\running\web.json");
                if (!File.Exists(p)) return 0;
                var m = Regex.Match(File.ReadAllText(p, Encoding.UTF8), "\"port\"\\s*:\\s*(\\d+)");
                if (m.Success) return int.Parse(m.Groups[1].Value);
            }
            catch { }
            return 0;
        }

        private static string ReadShared(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        private string ReadBannerUrl()
        {
            foreach (var f in new[] { logPath, errPath })
            {
                var text = ReadShared(f);
                if (text == null) continue;
                var m = Regex.Match(text, @"dsh web:\s*(https?://[^\s""']+)");
                if (m.Success) return m.Groups[1].Value;
            }
            return null;
        }

        // ------------------------------------------------------------ 界面刷新

        private void Apply(Snap s)
        {
            if (closing || IsDisposed) return;
            try
            {
                if (updating)
                {
                    SetUpdateUi();
                    UpdateLogTail();
                    return;
                }

                bool pendingFresh = pendingSince != DateTime.MinValue &&
                                    (DateTime.Now - pendingSince).TotalSeconds < 45;

                if (s.Running)
                {
                    lblState.Text = "● 运行中";
                    lblState.ForeColor = Color.FromArgb(28, 140, 70);
                    var pids = new List<string>();
                    foreach (var p in s.Pids) pids.Add(p.ToString());
                    var urlText = s.Url != null ? s.Url : "（外部启动的实例拿不到 token，请从它的控制台复制）";
                    lblDetail.Text = "PID " + string.Join(", ", pids.ToArray()) +
                                     "    端口 " + s.Port +
                                     (s.Listen.Length > 0 ? "    监听 " + s.Listen : "") +
                                     "\r\n" + urlText;
                    btnStart.Enabled = false;
                    SetConfigEnabled(false);
                    btnStop.Enabled = true;
                    btnRestart.Enabled = true;
                    btnUpdate.Enabled = true;
                    btnOpen.Enabled = s.Url != null;
                    btnCopy.Enabled = s.Url != null;

                    if (pendingFresh && s.Url != null)
                    {
                        if (pendingOpen) { try { Process.Start(s.Url); } catch { } pendingOpen = false; }
                        pendingSince = DateTime.MinValue;
                    }
                }
                else
                {
                    if (pendingFresh)
                    {
                        lblState.Text = "● 启动中…";
                        lblState.ForeColor = Color.FromArgb(200, 120, 20);
                        lblDetail.Text = "正在拉起 dsh web（" + workDir + "）";
                        btnStart.Enabled = false;
                        btnStop.Enabled = true;
                        btnRestart.Enabled = false;
                        btnUpdate.Enabled = false;
                    }
                    else
                    {
                        lblState.Text = "● 未运行";
                        lblState.ForeColor = Color.FromArgb(110, 114, 122);
                        lblDetail.Text = "工作目录 " + workDir + "    端口 " + port;
                        btnStart.Enabled = true;
                        btnStop.Enabled = false;
                        btnRestart.Enabled = false;
                        btnUpdate.Enabled = true;
                    }
                    SetConfigEnabled(true);
                    btnOpen.Enabled = false;
                    btnCopy.Enabled = false;
                }

                UpdateLogTail();
            }
            catch (Exception ex) { Program.LogError("apply", ex); }
        }

        private void SetConfigEnabled(bool on)
        {
            try
            {
                txtDir.Enabled = on;
                btnBrowse.Enabled = on;
                numPort.Enabled = on;
                cmbHost.Enabled = on;
            }
            catch (Exception ex) { Program.LogError("config-enable", ex); }
        }

        /// <summary>更新进行中：锁住所有操作按钮，状态卡显示更新进度。</summary>
        private void SetUpdateUi()
        {
            try
            {
                lblState.Text = "● 更新中…";
                lblState.ForeColor = Color.FromArgb(200, 120, 20);
                lblDetail.Text = (updateDetail.Length > 0 ? updateDetail : "正在执行 pnpm 全局更新 dsh") +
                                 "\r\n更新期间 DSH 处于关闭状态，完成后请点“启动”。";
                btnStart.Enabled = false;
                btnRestart.Enabled = false;
                btnStop.Enabled = false;
                btnUpdate.Enabled = false;
                btnOpen.Enabled = false;
                btnCopy.Enabled = false;
                SetConfigEnabled(false);
            }
            catch (Exception ex) { Program.LogError("update-ui", ex); }
        }

        private void UpdateLogTail()
        {
            bool isUpdate = updating || keepUpdateLog;
            var text = ReadShared(isUpdate ? updateLogPath : logPath) ?? "";
            var lines = text.Replace("\r\n", "\n").Split('\n');
            int take = Math.Min(lines.Length, isUpdate ? 24 : 14);
            var sb = new StringBuilder();
            for (int i = lines.Length - take; i < lines.Length; i++)
            {
                if (i < 0) continue;
                sb.Append(lines[i]);
                sb.Append("\r\n");
            }
            var tail = sb.ToString();
            var hash = tail.GetHashCode().ToString();
            if (hash == lastLogHash) return;
            lastLogHash = hash;
            txtLog.Text = tail;
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
        }

        // ------------------------------------------------------------ 网卡

        private void RefreshInterfaces()
        {
            suppressSave = true;
            try
            {
                var current = cmbHost.SelectedItem as HostItem;
                string keep = current != null ? current.Value : bindHost;
                cmbHost.Items.Clear();
                cmbHost.Items.Add(new HostItem("默认（127.0.0.1，仅本机）", ""));
                int select = 0;
                foreach (var item in HostItem.Enumerate())
                {
                    cmbHost.Items.Add(item);
                    if (keep != null && keep.Length > 0 && keep == item.Value) select = cmbHost.Items.Count - 1;
                }
                cmbHost.SelectedIndex = select;
            }
            finally { suppressSave = false; }
        }

        // ------------------------------------------------------------ 动作

        private string ResolveDshBin()
        {
            var shims = new List<string>();
            var pnpmHome = Environment.GetEnvironmentVariable("PNPM_HOME");
            if (!string.IsNullOrEmpty(pnpmHome)) shims.Add(Path.Combine(pnpmHome, @"bin\dsh.CMD"));
            shims.Add(@"D:\software\pnpm-global\bin\dsh.CMD");
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrEmpty(dir)) continue;
                try
                {
                    var c = Path.Combine(dir.Trim('"').Trim(), "dsh.cmd");
                    if (File.Exists(c)) shims.Add(c);
                }
                catch { }
            }

            foreach (var shim in shims)
            {
                if (!File.Exists(shim)) continue;
                try
                {
                    var text = File.ReadAllText(shim);
                    var m = Regex.Match(text, "\"([^\"]*@deepseek-ai\\\\dsh\\\\lib\\\\bin\\.js)\"");
                    if (m.Success && File.Exists(m.Groups[1].Value)) return m.Groups[1].Value;
                }
                catch { }
            }

            string best = null;
            DateTime bestTime = DateTime.MinValue;
            try
            {
                var baseDir = @"D:\software\pnpm-global\v11";
                if (Directory.Exists(baseDir))
                {
                    foreach (var d in Directory.GetDirectories(baseDir))
                    {
                        var p = Path.Combine(d, @"node_modules\@deepseek-ai\dsh\lib\bin.js");
                        if (!File.Exists(p)) continue;
                        var t = File.GetLastWriteTime(p);
                        if (t > bestTime) { bestTime = t; best = p; }
                    }
                }
            }
            catch { }
            return best;
        }

        private string ResolveNode()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrEmpty(dir)) continue;
                try
                {
                    var p = Path.Combine(dir.Trim('"').Trim(), "node.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            try
            {
                var root = @"D:\software\mise\data\installs\node";
                if (Directory.Exists(root))
                {
                    var dirs = Directory.GetDirectories(root);
                    Array.Sort(dirs);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        var p = Path.Combine(dirs[i], "node.exe");
                        if (File.Exists(p)) return p;
                    }
                }
            }
            catch { }
            return "node.exe";
        }

        internal static string RunTaskkill(int pid, out int exitCode)
        {
            return RunCaptureArgs("taskkill.exe", "/PID " + pid + " /T /F", out exitCode);
        }

        private static string RunCaptureArgs(string file, string args, out int exitCode)
        {
            exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = Process.Start(psi))
                {
                    var o = p.StandardOutput.ReadToEnd();
                    var e = p.StandardError.ReadToEnd();
                    p.WaitForExit(8000);
                    exitCode = p.HasExited ? p.ExitCode : -1;
                    return (o + " " + e).Trim();
                }
            }
            catch (Exception ex)
            {
                Program.LogError("capture-args:" + file, ex);
                return ex.Message;
            }
        }

        private static void RunHidden(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (var p = Process.Start(psi)) { }
            }
            catch (Exception ex) { Program.LogError("run:" + file, ex); }
        }

        // ------------------------------------------------------------ 更新 dsh

        /// <summary>从 &lt;...&gt;/v11/&lt;hash&gt;/node_modules/@deepseek-ai/dsh/lib/bin.js 反推 pnpm 全局目录。</summary>
        private static string PnpmHomeForBin(string binJs)
        {
            try
            {
                if (string.IsNullOrEmpty(binJs)) return null;
                var d = new DirectoryInfo(Path.GetDirectoryName(binJs) ?? "");
                while (d != null && !d.Name.Equals("v11", StringComparison.OrdinalIgnoreCase)) d = d.Parent;
                if (d != null && d.Parent != null) return d.Parent.FullName;
            }
            catch { }
            return null;
        }

        private string ResolvePnpm(string binJs)
        {
            var candidates = new List<string>();
            var home = PnpmHomeForBin(binJs);
            if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, @"bin\pnpm.cmd"));
            var envHome = Environment.GetEnvironmentVariable("PNPM_HOME");
            if (!string.IsNullOrEmpty(envHome)) candidates.Add(Path.Combine(envHome, @"bin\pnpm.cmd"));
            candidates.Add(@"D:\software\pnpm-global\bin\pnpm.cmd");
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrEmpty(dir)) continue;
                var t = dir.Trim('"').Trim();
                if (t.Length == 0) continue;
                try
                {
                    candidates.Add(Path.Combine(t, "pnpm.cmd"));
                    candidates.Add(Path.Combine(t, "pnpm.exe"));
                }
                catch { }
            }
            foreach (var c in candidates)
            {
                try { if (File.Exists(c)) return c; }
                catch { }
            }
            return null;
        }

        private static string ReadDshVersion(string binJs)
        {
            try
            {
                if (string.IsNullOrEmpty(binJs)) return null;
                var pkg = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(binJs)) ?? "", "package.json");
                if (!File.Exists(pkg)) return null;
                var m = Regex.Match(File.ReadAllText(pkg, Encoding.UTF8), "\"version\"\\s*:\\s*\"([^\"]+)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        /// <summary>下拉框对应的 npm dist-tag。</summary>
        private string ChannelValue()
        {
            return cmbChannel != null && cmbChannel.SelectedIndex == 1 ? "next" : "latest";
        }

        /// <summary>带 -rc / -alpha 这种后缀的都算预览版。</summary>
        private static bool IsPreview(string version)
        {
            return !string.IsNullOrEmpty(version) && version.IndexOf('-') >= 0;
        }

        private void UpdateClick(object sender, EventArgs e)
        {
            if (updating) return;
            try
            {
                SyncStateFromUi();

                var snap = lastSnap;
                if (!snap.Running) { try { snap = Probe(); } catch (Exception ex) { Program.LogError("update-probe", ex); } }

                var current = ReadDshVersion(ResolveDshBin());
                var ch = channel == "next" ? "next" : "latest";
                var sb = new StringBuilder();
                sb.AppendLine("将执行全局更新：pnpm add -g @deepseek-ai/dsh@" + ch + " --node-linker=hoisted");
                sb.AppendLine("更新通道：" + (ch == "next" ? "预览（@next，官方刚发的 rc 版）" : "稳定（@latest）"));
                sb.AppendLine("当前版本：" + (current != null ? current : "未识别到"));
                if (current != null && ch == "latest" && IsPreview(current))
                    sb.AppendLine("注意：当前装的是预览版，用 @latest 更新会被退回稳定版（想留在 rc 就把通道改成预览）。");
                else if (current != null && ch == "next" && !IsPreview(current))
                    sb.AppendLine("注意：切到 @next 会装官方最新的 rc 预览版，可能没稳定版靠谱。");
                sb.AppendLine();
                if (snap.Running)
                {
                    var pids = new List<string>();
                    foreach (var p in snap.Pids) pids.Add(p.ToString());
                    sb.AppendLine("更新前会先关闭正在运行的 DSH（PID " + string.Join(", ", pids.ToArray()) + "）。");
                    sb.AppendLine();
                }
                sb.Append("继续吗？");

                if (MessageBox.Show(sb.ToString(), "更新 DSH", MessageBoxButtons.OKCancel,
                                    MessageBoxIcon.Question) != DialogResult.OK)
                    return;

                if (snap.Running)
                {
                    StopDsh();
                    updateWasRunning = true;
                    WaitStoppedThenUpdate();
                }
                else
                {
                    updateWasRunning = false;
                    BeginUpdate();
                }
            }
            catch (Exception ex)
            {
                updating = false;
                updateDetail = "";
                Program.LogError("update-click", ex);
                MessageBox.Show(ex.Message, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>等旧实例真的退出（最多 25 秒）再开始更新，否则 pnpm 会碰上文件占用。</summary>
        private void WaitStoppedThenUpdate()
        {
            updating = true;
            updateDetail = "正在关闭旧的 DSH 实例…";
            lastLogHash = "";
            SetUpdateUi();

            var started = DateTime.Now;
            var t = new Timer();
            t.Interval = 600;
            t.Tick += delegate
            {
                bool still;
                try { still = ListeningPid(port) != 0 || WmiProcs().Count > 0; }
                catch (Exception ex) { Program.LogError("update-waitstop", ex); still = false; }

                if (still && (DateTime.Now - started).TotalSeconds < 25) return;

                t.Stop();
                t.Dispose();
                BeginUpdate();
            };
            t.Start();
        }

        private void BeginUpdate()
        {
            try
            {
                var bin = ResolveDshBin();
                var pnpm = ResolvePnpm(bin);
                if (pnpm == null)
                {
                    updating = false;
                    updateDetail = "";
                    Apply(new Snap());
                    MessageBox.Show("找不到 pnpm。\r\n请确认 PATH 里有 pnpm，或 PNPM_HOME 指向 pnpm 全局目录。",
                                    "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                try { if (File.Exists(updateLogPath)) File.Delete(updateLogPath); } catch { }

                var home = PnpmHomeForBin(bin);
                var ch = channel == "next" ? "next" : "latest";
                var cmd = "\"\"" + pnpm + "\" add -g @deepseek-ai/dsh@" + ch + " --node-linker=hoisted < NUL > \"" + updateLogPath + "\" 2>&1\"";
                var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
                psi.WorkingDirectory = Program.AppDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                if (!string.IsNullOrEmpty(home)) psi.EnvironmentVariables["PNPM_HOME"] = home;
                var node = ResolveNode();
                if (!string.IsNullOrEmpty(node))
                    psi.EnvironmentVariables["PATH"] = Path.GetDirectoryName(node) + ";" +
                                                        (Environment.GetEnvironmentVariable("PATH") ?? "");

                updating = true;
                keepUpdateLog = true;
                updateDetail = "正在执行 pnpm add -g @deepseek-ai/dsh@" + ch + " --node-linker=hoisted（约 1~3 分钟）" +
                               (home != null ? "，目标：" + home : "");
                lastLogHash = "";
                SetUpdateUi();

                var p = Process.Start(psi);
                if (p == null) throw new InvalidOperationException("无法启动 pnpm 进程。");

                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    int code = -1;
                    try { p.WaitForExit(); code = p.ExitCode; }
                    catch (Exception ex) { Program.LogError("update-run", ex); }
                    try { p.Dispose(); } catch { }
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            try { FinishUpdate(code); }
                            catch (Exception ex) { updating = false; Program.LogError("update-finish", ex); }
                        }));
                    }
                    catch { updating = false; }
                });
            }
            catch (Exception ex)
            {
                updating = false;
                updateDetail = "";
                Program.LogError("update-begin", ex);
                try { Apply(new Snap()); } catch { }
                MessageBox.Show(ex.Message, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>更新后自检：跑 `dsh --version`，能打印版本号才算安装完整。</summary>
        private string VerifyDsh(string bin)
        {
            try
            {
                var node = ResolveNode();
                if (node == null || string.IsNullOrEmpty(bin) || !File.Exists(bin)) return null;
                int code;
                var outp = RunCaptureArgs(node, "\"" + bin + "\" --version", out code);
                if (outp == null) return null;
                var first = outp.Replace("\r\n", "\n").Split('\n')[0].Trim();
                if (code == 0 && first.Length > 0 && first.Length < 64 && first.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0)
                    return first;
            }
            catch (Exception ex) { Program.LogError("update-verify", ex); }
            return null;
        }

        const string CLEANUP_OK_NOTE =
            "\r\n\r\n附注：pnpm 装完后清理旧版本目录时被别的程序占用，已由启动器代为清理完毕。";

        const string CLEANUP_LEFT_NOTE =
            "\r\n\r\n附注：pnpm 装完后清理旧版本目录时被别的程序占用（EPERM/EBUSY），\r\n" +
            "新版 dsh 已经装好可用，只是旧目录还留在 pnpm 全局目录里，不影响使用。\r\n" +
            "想彻底清掉：关掉占用该目录的程序（常见是 Netcatty 的 MCP 辅助进程，\r\n" +
            "或某个 cd 进了 pnpm 全局目录的终端），下次更新时会顺带删除。";

        /// <summary>
        /// 判断 pnpm 的失败是不是只失败在“清理旧的全局安装目录”这一步（cleanOrphanedInstallDirs）。
        /// 旧目录被别的程序占用时 pnpm 也会返回退出码 1，但新版本的 dsh 其实已经装好了。
        /// </summary>
        private static bool IsStoreCleanupFailure(string log)
        {
            if (string.IsNullOrEmpty(log)) return false;
            if (log.IndexOf("cleanOrphanedInstallDirs", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return log.IndexOf("EPERM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   log.IndexOf("EBUSY", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 尽力删掉日志里点名的旧全局安装目录（v11 下的一级目录）。
        /// 当前正在用的那个目录、以及不是安装目录的路径一律跳过；删不掉就留给下次更新。
        /// </summary>
        private static int TryCleanOrphanDirs(string binJs, string log)
        {
            int cleaned = 0;
            try
            {
                if (string.IsNullOrEmpty(binJs) || string.IsNullOrEmpty(log)) return 0;

                // <binJs> = .../v11/<hash>/node_modules/@deepseek-ai/dsh/lib/bin.js → 往上 4 层是 <hash>
                var installDir = Path.GetDirectoryName(binJs);
                for (int i = 0; i < 4 && installDir != null; i++) installDir = Path.GetDirectoryName(installDir);
                if (string.IsNullOrEmpty(installDir)) return 0;

                var v11 = Path.GetDirectoryName(installDir);
                if (string.IsNullOrEmpty(v11) || !Directory.Exists(v11)) return 0;

                string keep = installDir.TrimEnd('\\').ToLowerInvariant();
                var names = new List<string>();
                foreach (Match m in Regex.Matches(log, @"v11\\([A-Za-z0-9._-]+)"))
                {
                    var n = m.Groups[1].Value;
                    if (n.Length > 0 && !names.Contains(n)) names.Add(n);
                }

                foreach (var n in names)
                {
                    var dir = Path.Combine(v11, n);
                    if (!Directory.Exists(dir)) continue;
                    if (dir.TrimEnd('\\').ToLowerInvariant() == keep) continue;
                    if (!Directory.Exists(Path.Combine(dir, "node_modules"))) continue;
                    for (int i = 0; i < 3; i++)
                    {
                        try { Directory.Delete(dir, true); cleaned++; break; }
                        catch (Exception) { System.Threading.Thread.Sleep(250); }
                    }
                }
            }
            catch (Exception ex) { Program.LogError("update-cleanup", ex); }
            return cleaned;
        }

        private void FinishUpdate(int exitCode)
        {
            updating = false;
            updateDetail = "";

            var bin = ResolveDshBin();
            var version = ReadDshVersion(bin);

            lastLogHash = "";
            Apply(new Snap());
            StartProbe();

            var tail = ReadShared(updateLogPath) ?? "";
            var lines = tail.Replace("\r\n", "\n").Split('\n');
            var sb = new StringBuilder();
            int take = Math.Min(lines.Length, 12);
            for (int i = lines.Length - take; i < lines.Length; i++)
            {
                if (i < 0) continue;
                sb.Append(lines[i]);
                sb.Append("\r\n");
            }
            txtLog.Text = sb.ToString();
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();

            // pnpm 装完新版之后会顺手删掉旧的全局安装目录，那一步被占用挡住时它也会返回退出码 1，
            // 但新版 dsh 已经装好、能正常跑了。这种情况补做一次自检，按“成功但有残留”处理。
            bool cleanupOnly = exitCode != 0 && IsStoreCleanupFailure(tail);
            var verified = (exitCode == 0 || cleanupOnly) ? VerifyDsh(bin) : null;
            bool ok = verified != null && (exitCode == 0 || cleanupOnly);
            int cleaned = 0;
            if (cleanupOnly && ok) cleaned = TryCleanOrphanDirs(bin, tail);
            Program.LogNote("update done code=" + exitCode + " pkg=" + (version ?? "?") +
                            " verify=" + (verified ?? "FAIL") +
                            (cleanupOnly ? " cleanup-only cleaned=" + cleaned : ""));

            // 原来是跑着的，更新且自检通过才自动拉起来
            bool restarted = false;
            if (ok && updateWasRunning)
            {
                updateWasRunning = false;
                try
                {
                    StartDsh(true);
                    StartProbe();
                    restarted = true;
                }
                catch (Exception ex) { Program.LogError("update-restart", ex); }
            }

            try
            {
                if (ok)
                    MessageBox.Show(this, "更新完成。\r\n当前版本：" + verified +
                                    (restarted ? "\r\n已自动重新启动 DSH。" : "") +
                                    (cleanupOnly
                                        ? (cleaned > 0 ? CLEANUP_OK_NOTE : CLEANUP_LEFT_NOTE)
                                        : "") +
                                    "\r\n\r\n日志：dsh-update.log",
                                    "更新 DSH", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else if (exitCode != 0)
                    MessageBox.Show(this, "更新失败（退出码 " + exitCode + "）。\r\n\r\n" + sb +
                                    "\r\n详细日志：" + updateLogPath,
                                    "更新 DSH", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else
                    MessageBox.Show(this, "更新命令执行完了，但自检没通过（dsh --version 没拿到版本号），安装可能不完整。\r\n\r\n" +
                                    sb + "\r\n详细日志：" + updateLogPath,
                                    "更新 DSH", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex) { Program.LogError("update-notice", ex); }
            Program.LogNote("update notice closed");
        }

        /// <summary>
        /// 清空本次启动要用的日志文件。
        /// 删不掉（被别的程序占用，比如 Netcatty 在 tail dsh-web.log）就返回 false——
        /// 这种情况下 cmd 的 `>` 重定向会直接失败，dsh 根本起不来。
        /// </summary>
        private bool TryResetLogs()
        {
            try
            {
                if (File.Exists(logPath)) File.Delete(logPath);
                if (File.Exists(errPath)) File.Delete(errPath);
                return true;
            }
            catch (Exception ex)
            {
                Program.LogNote("log reset failed, will use timestamped logs: " + ex.Message);
                return false;
            }
        }

        /// <summary>旧的时间戳日志顺手清掉（删不掉的忽略）。</summary>
        private void PruneOldLogs()
        {
            try
            {
                var keep = new List<string>();
                keep.Add(Path.GetFileName(logPath));
                keep.Add(Path.GetFileName(errPath));
                foreach (var pattern in new[] { "dsh-web-*.log", "dsh-web-*.err.log" })
                {
                    foreach (var f in Directory.GetFiles(Program.AppDir, pattern))
                    {
                        if (keep.Contains(Path.GetFileName(f))) continue;
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch (Exception ex) { Program.LogError("prune-logs", ex); }
        }

        private void StartDsh(bool force)
        {
            if (!force)
            {
                int ap = ListeningPid(port);
                if (ap == 0)
                {
                    int dp = DescriptorPort();
                    if (dp > 0) ap = ListeningPid(dp);
                }
                if (ap != 0 || WmiProcs().Count > 0)
                    throw new InvalidOperationException("DSH 已经在运行了（先点“关闭”或“重启”）。");
            }

            if (!Directory.Exists(workDir))
                throw new InvalidOperationException("工作目录不存在：" + workDir);

            var bin = ResolveDshBin();
            if (bin == null)
                throw new InvalidOperationException("找不到 @deepseek-ai/dsh 的 bin.js（检查 pnpm 全局安装）。");
            var node = ResolveNode();

            // 日志文件可能被其他程序长期占用（例：netcatty-mcp 拉起 Netcatty 一直 tail 着它），
            // 删不掉时就用带时间戳的新文件，否则 `> 日志` 重定向会失败，cmd 直接退出、dsh 起不来。
            if (!TryResetLogs())
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                logPath = Path.Combine(Program.AppDir, "dsh-web-" + stamp + ".log");
                errPath = Path.Combine(Program.AppDir, "dsh-web-" + stamp + ".err.log");
                try { if (File.Exists(logPath)) File.Delete(logPath); } catch { }
                try { if (File.Exists(errPath)) File.Delete(errPath); } catch { }
            }
            PruneOldLogs();

            var extra = "";
            if (bindHost.Length > 0)
                extra = " --host " + bindHost + " --trusted-host " + bindHost +
                        " --trusted-host " + bindHost + ":" + port;
            var cmd = "\"\"" + node + "\" \"" + bin + "\" web --port " + port + extra +
                      " --no-open > \"" + logPath + "\" 2> \"" + errPath + "\"\"";
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
            psi.WorkingDirectory = workDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (var p = Process.Start(psi)) { }

            pendingSince = DateTime.Now;
            pendingOpen = autoOpen;
            lastLogHash = "";
            keepUpdateLog = false;
        }

        /// <summary>杀掉正在运行的实例；不阻塞 UI，由定时探测确认结果。</summary>
        private void StopDsh()
        {
            var snap = lastSnap;
            if (!snap.Running) snap = Probe();

            if (!snap.Running)
            {
                lblState.Text = "● 未运行";
                lblDetail.Text = "当前没有运行中的实例。";
                return;
            }

            pendingSince = DateTime.MinValue;
            pendingOpen = false;
            lblState.Text = "● 正在关闭…";
            lblState.ForeColor = Color.FromArgb(200, 120, 20);
            lblDetail.Text = "正在结束 PID " + string.Join(", ", Array.ConvertAll(snap.Pids, delegate(int x) { return x.ToString(); }));
            btnStop.Enabled = false;

            var msgs = new System.Text.StringBuilder();
            foreach (var pid in snap.Pids)
            {
                foreach (var e in KillTree(pid)) msgs.AppendLine(e);
            }

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                bool gone = WaitGone(snap, 2500);
                if (!gone)
                {
                    foreach (var pid in snap.Pids)
                    {
                        int code;
                        var output = RunCaptureArgs("taskkill.exe", "/PID " + pid + " /T /F", out code);
                        if (code != 0 && output.Length > 0) msgs.AppendLine("taskkill " + pid + ": " + output);
                    }
                    gone = WaitGone(snap, 2000);
                }
                if (!gone)
                {
                    foreach (var pid in snap.Pids) ForceTerminate(pid);
                    gone = WaitGone(snap, 2000);
                }
                if (!gone)
                {
                    foreach (var pid in snap.Pids)
                    {
                        var t = LastTaskkillError(pid);
                        if (t.Length > 0) msgs.AppendLine(t);
                    }
                }
                try
                {
                    if (!closing && !IsDisposed && IsHandleCreated)
                        BeginInvoke(new Action(delegate
                        {
                            StartProbe();
                            if (!gone) ShowStopFailure(msgs.ToString());
                        }));
                }
                catch { }
            });
        }

        private bool WaitGone(Snap snap, int timeoutMs)
        {
            var started = DateTime.Now;
            while ((DateTime.Now - started).TotalMilliseconds < timeoutMs)
            {
                if (ListeningPid(snap.Port) == 0) return true;
                System.Threading.Thread.Sleep(150);
            }
            return ListeningPid(snap.Port) == 0;
        }

        private string LastTaskkillError(int pid)
        {
            var e = Native.Kill(pid);
            if (e == null) return "";
            return "重试 " + pid + ": " + e;
        }

        private void ShowStopFailure(string detail)
        {
            try
            {
                Program.LogError("stop-failed", new InvalidOperationException(detail));
                var text = "没能结束 dsh 进程。\r\n\r\n" +
                           (detail.Length > 0 ? detail + "\r\n\r\n" : "") +
                           "如果提示“拒绝访问”，说明 DSH 是以更高权限启动的：\r\n" +
                           "用管理员身份重新打开启动器再点关闭即可。\r\n\r\n现在用管理员身份重启启动器吗？";
                var r = MessageBox.Show(text, "关闭失败", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r == DialogResult.Yes) RelaunchElevatedStop();
            }
            catch (Exception ex) { Program.LogError("show-stop-failure", ex); }
        }

        /// <summary>用管理员权限重新跑一次 --stop（会弹 UAC），成功后界面自动刷新。</summary>
        private void RelaunchElevatedStop()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--stop");
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                using (var p = Process.Start(psi))
                {
                    if (p != null) { try { p.WaitForExit(20000); } catch { } }
                }
                StartProbe();
            }
            catch (Exception ex) { Program.LogError("elevate-stop", ex); }
        }

        /// <summary>taskkill 失败时的兜底：直接走 WMI 终止进程。</summary>
        /// <summary>按 ParentProcessId 找出所有后代，先杀子再杀父。</summary>
        private static List<int> Descendants(int root)
        {
            var edges = new Dictionary<int, List<int>>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        int ppid = Convert.ToInt32(mo["ParentProcessId"]);
                        if (!edges.ContainsKey(ppid)) edges[ppid] = new List<int>();
                        edges[ppid].Add(pid);
                    }
                }
            }
            catch (Exception ex) { Program.LogError("descendants", ex); }

            var result = new List<int>();
            var queue = new Queue<int>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                List<int> kids;
                if (!edges.TryGetValue(cur, out kids)) continue;
                foreach (var k in kids)
                {
                    if (result.Contains(k) || k == root) continue;
                    result.Add(k);
                    queue.Enqueue(k);
                }
            }
            result.Reverse();
            return result;
        }

        /// <summary>先原生杀进程树，失败再退回 taskkill / WMI。</summary>
        internal static List<string> KillTree(int root)
        {
            var errors = new List<string>();
            foreach (var child in Descendants(root))
            {
                var e = Native.Kill(child);
                if (e != null) errors.Add("kill " + child + ": " + e);
            }
            var err = Native.Kill(root);
            if (err != null) errors.Add("kill " + root + ": " + err);
            return errors;
        }

        internal static void ForceTerminate(int pid)
        {
            try
            {
                using (var mo = new ManagementObject("Win32_Process.Handle=\"" + pid + "\""))
                {
                    var args = mo.GetMethodParameters("Terminate");
                    mo.InvokeMethod("Terminate", args, null);
                }
            }
            catch (Exception ex) { Program.LogError("terminate:" + pid, ex); }
        }

        // ------------------------------------------------------------ 事件

        private void SyncStateFromUi()
        {
            workDir = txtDir.Text.Trim();
            port = (int)numPort.Value;
            autoOpen = chkAuto.Checked;
            var item = cmbHost.SelectedItem as HostItem;
            bindHost = item != null ? item.Value : "";
            channel = ChannelValue();
            SaveState();
        }

        private void StartClick(object sender, EventArgs e)
        {
            try { SyncStateFromUi(); StartDsh(false); StartProbe(); }
            catch (Exception ex)
            {
                Program.LogError("start", ex);
                MessageBox.Show(ex.Message, "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RestartClick(object sender, EventArgs e)
        {
            try
            {
                SyncStateFromUi();
                StopDsh();
                var t = new Timer();
                t.Interval = 1500;
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    try
                    {
                        if (!closing && !IsDisposed)
                        {
                            StartDsh(true);
                            StartProbe();
                        }
                    }
                    catch (Exception ex)
                    {
                        Program.LogError("restart", ex);
                        MessageBox.Show(ex.Message, "重启失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };
                t.Start();
            }
            catch (Exception ex)
            {
                Program.LogError("restart-prep", ex);
                MessageBox.Show(ex.Message, "重启失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void StopClick(object sender, EventArgs e)
        {
            try { SyncStateFromUi(); StopDsh(); }
            catch (Exception ex)
            {
                Program.LogError("stop", ex);
                MessageBox.Show(ex.Message, "关闭失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenClick(object sender, EventArgs e)
        {
            var url = lastSnap.Url ?? ReadBannerUrl();
            if (url == null)
            {
                MessageBox.Show("还没拿到带 token 的地址。\r\n如果是外部启动的实例，请从它自己的控制台窗口里复制那条 URL。",
                    "打开界面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { Process.Start(url); } catch (Exception ex) { Program.LogError("open", ex); }
        }

        private void CopyClick(object sender, EventArgs e)
        {
            var url = lastSnap.Url ?? ReadBannerUrl();
            if (url == null) return;
            try { Clipboard.SetText(url); } catch (Exception ex) { Program.LogError("clipboard", ex); }
        }

        private void LogClick(object sender, EventArgs e)
        {
            string lastError = null;

            // 1) 用 ShellExecute 打开（最自然）
            try
            {
                var psi = new ProcessStartInfo("explorer.exe");
                psi.Arguments = File.Exists(logPath) ? "/select,\"" + logPath + "\"" : "\"" + Program.AppDir + "\"";
                psi.UseShellExecute = true;
                Process.Start(psi);
                return;
            }
            catch (Exception ex) { lastError = ex.Message; Program.LogError("open-log:shell", ex); }

            // 2) 退化为直接打开目录（不选中文件）
            try
            {
                var psi2 = new ProcessStartInfo(Program.AppDir);
                psi2.UseShellExecute = true;
                Process.Start(psi2);
                return;
            }
            catch (Exception ex) { lastError = ex.Message; Program.LogError("open-log:dir", ex); }

            // 3) 都失败就明确告诉用户，别静默
            try
            {
                MessageBox.Show("打不开资源管理器。\r\n目录：" + Program.AppDir +
                                "\r\n\r\n" + lastError, "打开日志", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        }

        private void BrowseClick(object sender, EventArgs e)
        {
            try
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择 dsh web 的工作目录";
                    if (Directory.Exists(txtDir.Text)) dlg.SelectedPath = txtDir.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        txtDir.Text = dlg.SelectedPath;
                        workDir = dlg.SelectedPath;
                        SaveState();
                    }
                }
            }
            catch (Exception ex) { Program.LogError("browse", ex); }
        }

        // ------------------------------------------------------------ 配置

        private void LoadState()
        {
            try
            {
                if (!File.Exists(statePath)) return;
                var text = File.ReadAllText(statePath, Encoding.UTF8);
                var m = Regex.Match(text, "\"workdir\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                if (m.Success) workDir = m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"");
                m = Regex.Match(text, "\"port\"\\s*:\\s*(\\d+)");
                if (m.Success) port = int.Parse(m.Groups[1].Value);
                m = Regex.Match(text, "\"host\"\\s*:\\s*\"([^\"]*)\"");
                if (m.Success) bindHost = m.Groups[1].Value.Replace("\\\\", "\\");
                m = Regex.Match(text, "\"autoOpen\"\\s*:\\s*(true|false)");
                if (m.Success) autoOpen = m.Groups[1].Value == "true";
            m = Regex.Match(text, "\"channel\"\\s*:\\s*\"([^\"]*)\"");
            if (m.Success) { channel = m.Groups[1].Value == "next" ? "next" : "latest"; channelSaved = true; }
            }
            catch { }
        }

        private void SaveState()
        {
            try
            {
                var wd = workDir.Replace("\\", "\\\\").Replace("\"", "\\\"");
                var json = "{\r\n  \"workdir\": \"" + wd + "\",\r\n  \"port\": " + port +
                           ",\r\n  \"host\": \"" + bindHost.Replace("\\", "\\\\") + "\"" +
                           ",\r\n  \"autoOpen\": " + (autoOpen ? "true" : "false") +
                           ",\r\n  \"channel\": \"" + (channel == "next" ? "next" : "latest") + "\"\r\n}\r\n";
                File.WriteAllText(statePath, json, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    internal sealed class HostItem
    {
        public readonly string Label;
        public readonly string Value;
        public HostItem(string label, string value) { Label = label; Value = value; }
        public override string ToString() { return Label; }

        /// <summary>本机可绑定的单播地址。</summary>
        public static List<HostItem> Enumerate()
        {
            var list = new List<HostItem>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        var ip = ua.Address;
                        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        {
                            if (ip.ToString().StartsWith("169.254.")) continue;
                        }
                        else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                        {
                            if (ip.IsIPv6LinkLocal) continue;
                        }
                        else continue;
                        var name = nic.Name;
                        if (name.Length > 22) name = name.Substring(0, 22) + "…";
                        list.Add(new HostItem(ip + "  ·  " + name, ip.ToString()));
                    }
                }
            }
            catch { }
            return list;
        }
    }

    internal sealed class ProcInfo2
    {
        public readonly int Pid;
        public readonly string CommandLine;
        public ProcInfo2(int pid, string cmd) { Pid = pid; CommandLine = cmd; }
    }
}
