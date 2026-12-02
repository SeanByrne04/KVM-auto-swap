// KVM Bridge - PC side
// Press Pause/Break -> sends "S" to the ESP32 plugged into the KVM -> the ESP presses the KVM button.
// Finds the ESP automatically on any COM port, reconnects fast when USB devices change (e.g. after a KVM switch),
// and logs everything (with round-trip times) to a log window and KvmBridge.log.
//
// Written in C# 5 so it compiles with the csc.exe that ships with Windows (see build.bat).

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Collections.Generic;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;

namespace KvmBridge
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "KvmBridge_SingleInstance", out first))
            {
                if (!first) return;
                Application.EnableVisualStyles();
                Application.Run(new BridgeContext());
            }
        }
    }

    enum LinkState { Searching, Connected, NotFound }

    class BridgeContext : ApplicationContext
    {
        const int HOTKEY_ID = 1;
        const uint VK_PAUSE = 0x13;
        const uint MOD_NOREPEAT = 0x4000;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppName = "KvmBridge";

        readonly LogForm logForm;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem statusItem, startupItem;
        readonly WinTimer deviceDebounce;
        readonly string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KvmBridge.log");
        readonly object portLock = new object();
        readonly StringBuilder rx = new StringBuilder();
        readonly Stopwatch sinceSend = new Stopwatch();

        const int PendingSeconds = 6;      // a press made while reconnecting is still sent if we connect within this time
        const int ProbeTimeoutMs = 3500;   // long enough for the ESP to boot after a reset / power-up
        const int ResetAfterMs = 700;      // reset the ESP if it hasn't said anything by then

        SerialPort port;
        bool searching, searchAgain;
        DateTime pendingUntil = DateTime.MinValue;
        string pendingSource = "";
        int sentCount;
        IntPtr iconHandle = IntPtr.Zero;

        public BridgeContext()
        {
            logForm = new LogForm();
            IntPtr forceHandle = logForm.Handle;   // create the hidden window that receives the hotkey + USB events
            logForm.HotkeyPressed += delegate { SendSwitch("Pause key"); };
            logForm.TestClicked += delegate { SendSwitch("test button"); };
            logForm.DevicesChanged += delegate { deviceDebounce.Stop(); deviceDebounce.Start(); };

            statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
            startupItem = new ToolStripMenuItem("Run at startup", null, delegate { ToggleStartup(); });
            var menu = new ContextMenuStrip();
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Send test switch", null, delegate { SendSwitch("tray menu"); }));
            menu.Items.Add(new ToolStripMenuItem("Show log", null, delegate { ShowLog(); }));
            menu.Items.Add(new ToolStripMenuItem("Reconnect", null, delegate { Detach(); StartSearch(); }));
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Shutdown(); }));

            tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { ShowLog(); };

            deviceDebounce = new WinTimer { Interval = 300 };
            deviceDebounce.Tick += delegate { deviceDebounce.Stop(); OnDevicesChanged(); };

            if (!Native.RegisterHotKey(logForm.Handle, HOTKEY_ID, MOD_NOREPEAT, VK_PAUSE))
                Log("WARNING: couldn't register the Pause key - another program may already be using it.");
            else
                Log("Pause/Break hotkey registered.");

            startupItem.Checked = StartupEnabled();
            StartSearch();
        }

        // ================= switching =================

        void SendSwitch(string source)
        {
            lock (portLock)
            {
                if (port == null || !port.IsOpen)
                {
                    // Not connected yet (e.g. the KVM only just switched to this PC):
                    // remember the press and send it the moment the ESP is found.
                    pendingUntil = DateTime.Now.AddSeconds(PendingSeconds);
                    pendingSource = source;
                    Log(source + " pressed while reconnecting - queued, will send as soon as the ESP is found.");
                    StartSearch();
                    return;
                }
                try
                {
                    port.Write("S\n");
                    sentCount++;
                    sinceSend.Restart();
                    Log(">> sent switch #" + sentCount + " (" + source + ") on " + port.PortName);
                }
                catch (Exception ex)
                {
                    Log("Write failed: " + ex.Message);
                }
            }
        }

        void HandleLine(string line)
        {
            if (line.StartsWith("OK SWITCH") && sinceSend.IsRunning)
            {
                sinceSend.Stop();
                Log("<< ESP: " + line + "   (round trip " + sinceSend.ElapsedMilliseconds + " ms)");
            }
            else
            {
                Log("<< ESP: " + line);
            }
        }

        // ================= finding the ESP =================

        void StartSearch()
        {
            lock (portLock) { if (port != null && port.IsOpen) return; }
            if (searching) { searchAgain = true; return; }
            searching = true;
            searchAgain = false;
            SetState(LinkState.Searching, "Searching for ESP...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                var sw = Stopwatch.StartNew();
                string[] names = SerialPort.GetPortNames();
                var diags = new string[names.Length];
                SerialPort winner = null;
                string winnerDiag = null;
                object gate = new object();
                var foundEvent = new ManualResetEvent(false);
                var allDone = new CountdownEvent(Math.Max(names.Length, 1));
                if (names.Length == 0) allDone.Signal();

                // check every port at the same time; stop waiting as soon as one is the ESP
                // (Bluetooth COM ports can take many seconds to open, so we don't wait for them)
                for (int i = 0; i < names.Length; i++)
                {
                    int idx = i;
                    var t = new Thread(delegate ()
                    {
                        string dd;
                        SerialPort r = Probe(names[idx], out dd);
                        lock (gate)
                        {
                            diags[idx] = dd;
                            if (r != null)
                            {
                                if (winner == null) { winner = r; winnerDiag = dd; foundEvent.Set(); }
                                else { try { r.Close(); } catch { } }
                            }
                        }
                        allDone.Signal();
                    }) { IsBackground = true };
                    t.Start();
                }
                WaitHandle.WaitAny(new WaitHandle[] { foundEvent, allDone.WaitHandle }, ProbeTimeoutMs + 3000);

                SerialPort found;
                string foundDiag;
                var report = new List<string>();
                lock (gate)
                {
                    found = winner;
                    foundDiag = winnerDiag;
                    winner = winner ?? new SerialPort();   // any probe finishing later will close its port
                    for (int i = 0; i < names.Length; i++)
                        report.Add(names[i] + ": " + (diags[i] ?? "still opening (probably a Bluetooth port) - skipped"));
                }
                long took = sw.ElapsedMilliseconds;

                logForm.BeginInvoke((Action)delegate
                {
                    searching = false;
                    if (found != null) Attach(found, took, foundDiag);
                    else
                    {
                        SetState(LinkState.NotFound, "ESP not found");
                        Log("No KVM Bridge ESP found." + (names.Length == 0 ? " (no COM ports at all)" : ""));
                        foreach (string line in report) Log("    " + line);
                        if (searchAgain) StartSearch();   // a USB device appeared while we were searching
                    }
                });
            });
        }

        // Opens a port and asks "?" every 200 ms until the ESP identifies itself.
        // If the ESP has just been powered up by the KVM it answers as soon as it has booted (~1 s).
        // 'diag' explains what happened, for the log, when a port isn't the ESP.
        static SerialPort Probe(string name, out string diag)
        {
            SerialPort p = null;
            var got = new StringBuilder();
            try
            {
                p = new SerialPort(name, 115200) { WriteTimeout = 300, DtrEnable = false, RtsEnable = false };
                p.Open();
                var sw = Stopwatch.StartNew();
                long nextAsk = 0;
                bool didReset = false;
                while (sw.ElapsedMilliseconds < ProbeTimeoutMs)
                {
                    // Silent for 700 ms? The ESP may be stuck (e.g. after a KVM switch).
                    // Pulse RTS, which is wired to the ESP's EN/reset pin on DevKit boards
                    // (the same reset PlatformIO does after an upload), then keep asking.
                    if (!didReset && got.Length == 0 && sw.ElapsedMilliseconds > ResetAfterMs)
                    {
                        p.DtrEnable = false;
                        p.RtsEnable = true;
                        Thread.Sleep(120);
                        p.RtsEnable = false;
                        p.DiscardInBuffer();
                        didReset = true;
                    }
                    if (sw.ElapsedMilliseconds >= nextAsk)
                    {
                        try { p.Write("?\n"); } catch (TimeoutException) { }
                        nextAsk = sw.ElapsedMilliseconds + 200;
                    }
                    if (p.BytesToRead > 0) got.Append(p.ReadExisting());
                    if (got.ToString().Contains("KVMBRIDGE"))
                    {
                        diag = didReset ? "ok - ESP wasn't responding, so it was reset first" : "ok";
                        return p;
                    }
                    Thread.Sleep(20);
                }
                string text = got.ToString().Replace("\r", "\\r").Replace("\n", "\\n");
                if (text.Length > 80) text = text.Substring(0, 80) + "...";
                diag = got.Length == 0 ? "opened, but no reply (even after a reset)" : "opened, replied with something else: \"" + text + "\"";
            }
            catch (UnauthorizedAccessException)
            {
                diag = "ACCESS DENIED - port is open in another program (PlatformIO serial monitor? Arduino IDE?)";
            }
            catch (Exception ex)
            {
                diag = "error: " + ex.GetType().Name + " - " + ex.Message;
            }
            if (p != null) { try { p.Close(); } catch { } }
            return null;
        }

        void Attach(SerialPort p, long tookMs, string probeDiag)
        {
            lock (portLock)
            {
                port = p;
                rx.Length = 0;
                p.DiscardInBuffer();
                port.DataReceived += OnData;
            }
            SetState(LinkState.Connected, "Connected - " + p.PortName);
            Log("Connected to ESP on " + p.PortName + " (found in " + tookMs + " ms" + (probeDiag != null && probeDiag != "ok" ? "; " + probeDiag : "") + ").");

            if (DateTime.Now < pendingUntil)
            {
                pendingUntil = DateTime.MinValue;
                SendSwitch(pendingSource + ", queued");
            }
        }

        void Detach()
        {
            lock (portLock)
            {
                if (port == null) return;
                try { port.DataReceived -= OnData; port.Close(); } catch { }
                port = null;
            }
        }

        void OnData(object sender, SerialDataReceivedEventArgs e)
        {
            string chunk;
            try { chunk = ((SerialPort)sender).ReadExisting(); }
            catch { return; }

            var lines = new List<string>();
            lock (portLock)
            {
                rx.Append(chunk);
                string all = rx.ToString();
                int nl;
                while ((nl = all.IndexOf('\n')) >= 0)
                {
                    lines.Add(all.Substring(0, nl).TrimEnd('\r'));
                    all = all.Substring(nl + 1);
                }
                rx.Length = 0;
                rx.Append(all);
            }
            foreach (string l in lines)
            {
                string captured = l;
                try { logForm.BeginInvoke((Action)delegate { HandleLine(captured); }); } catch { }
            }
        }

        void OnDevicesChanged()
        {
            string current = null;
            lock (portLock) { if (port != null) current = port.PortName; }

            if (current != null && Array.IndexOf(SerialPort.GetPortNames(), current) < 0)
            {
                Log("ESP disconnected from " + current + " (KVM switched to the other PC?)");
                Detach();
                SetState(LinkState.NotFound, "ESP not connected");
            }
            if (current == null || port == null) StartSearch();
        }

        // ================= UI =================

        void SetState(LinkState state, string text)
        {
            statusItem.Text = text;
            tray.Text = ("KVM Bridge - " + text).Length > 63 ? "KVM Bridge" : "KVM Bridge - " + text;

            Color c = state == LinkState.Connected ? Color.FromArgb(46, 204, 113)
                    : state == LinkState.Searching ? Color.FromArgb(241, 196, 15)
                    : Color.FromArgb(149, 165, 166);
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 3, 3, 26, 26);
                    using (var p = new Pen(Color.White, 2)) g.DrawEllipse(p, 3, 3, 26, 26);
                    using (var f = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var tb = new SolidBrush(Color.White))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString("K", f, tb, new RectangleF(3, 3, 26, 26), sf);
                    }
                }
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle);
                iconHandle = h;
            }
        }

        void Log(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg;
            logForm.Append(line);
            try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine); } catch { }
        }

        void ShowLog()
        {
            logForm.Show();
            logForm.WindowState = FormWindowState.Normal;
            logForm.Activate();
        }

        bool StartupEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(AppName) != null;
        }

        void ToggleStartup()
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key.GetValue(AppName) != null) key.DeleteValue(AppName, false);
                else key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
            }
            startupItem.Checked = StartupEnabled();
        }

        void Shutdown()
        {
            Native.UnregisterHotKey(logForm.Handle, HOTKEY_ID);
            Detach();
            tray.Visible = false;
            logForm.AllowClose = true;
            logForm.Close();
            ExitThread();
        }
    }

    class LogForm : Form
    {
        const int WM_HOTKEY = 0x0312;
        const int WM_DEVICECHANGE = 0x0219;

        public event Action HotkeyPressed;
        public event Action TestClicked;
        public event Action DevicesChanged;
        public bool AllowClose;

        readonly TextBox box;

        public LogForm()
        {
            Text = "KVM Bridge - log";
            Width = 720;
            Height = 420;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;

            box = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Font = new Font("Consolas", 9.5f),
                BackColor = Color.FromArgb(20, 20, 20),
                ForeColor = Color.FromArgb(120, 230, 160),
                WordWrap = false
            };

            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(4) };
            var test = new Button { Text = "Send test switch", AutoSize = true };
            test.Click += delegate { if (TestClicked != null) TestClicked(); };
            var clear = new Button { Text = "Clear", AutoSize = true };
            clear.Click += delegate { box.Clear(); };
            bar.Controls.Add(test);
            bar.Controls.Add(clear);

            Controls.Add(box);
            Controls.Add(bar);
        }

        public void Append(string line)
        {
            if (box.TextLength > 200000) box.Clear();
            box.AppendText(line + Environment.NewLine);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == 1)
            {
                if (HotkeyPressed != null) HotkeyPressed();
            }
            else if (m.Msg == WM_DEVICECHANGE)
            {
                if (DevicesChanged != null) DevicesChanged();
            }
            base.WndProc(ref m);
        }
    }

    static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }
}
