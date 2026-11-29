// PoE Hideout Hopper - tray app
// =============================
// Replaces hotkey_helper.py for non-technical users: a single .exe with a tray
// icon. Same protocol as the Python helper, so the userscript works with either.
//
//   * Registers global hotkeys (RegisterHotKey) - they work while the game has focus.
//   * Serves http://127.0.0.1:47321  (loopback only)
//       GET  /poll?after=N   long-poll; returns hotkey events with seq > N
//       GET  /status
//       POST /feedback       {"result":"ok|failed|empty|busy","message":"..."} -> beep
//   * Tray menu: status, change hotkeys, sounds, start with Windows, install script, exit.
//   * Settings: %APPDATA%\HideoutHopper\settings.ini
//
// Build (no Visual Studio project needed): see build.ps1

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("PoE Hideout Hopper")]
[assembly: System.Reflection.AssemblyProduct("PoE Hideout Hopper")]
[assembly: System.Reflection.AssemblyCompany("AltGuard Dev")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace HideoutHopper
{
    // ------------------------------------------------------------------
    // Settings (simple key=value file)
    // ------------------------------------------------------------------
    class Settings
    {
        public static readonly string[] Actions = { "next", "reset", "toggle" };
        public static readonly Dictionary<string, string> ActionNames = new Dictionary<string, string>
        {
            { "next", "Travel to next listing" }, { "reset", "Reset (start from top)" }, { "toggle", "Pause / resume" }
        };

        public Dictionary<string, string> Hotkeys = new Dictionary<string, string>
        {
            { "next", "F6" }, { "reset", "F7" }, { "toggle", "F8" }
        };
        public bool Sounds = true;
        public int Port = 47321;

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HideoutHopper"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }
        public bool IsFirstRun;

        public static Settings Load()
        {
            var s = new Settings();
            if (!File.Exists(FilePath)) { s.IsFirstRun = true; s.Save(); return s; }
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#") || eq < 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                if (k == "sounds") s.Sounds = v.ToLowerInvariant() != "false";
                else if (k == "port") { int p; if (int.TryParse(v, out p)) s.Port = p; }
                else if (k.StartsWith("hotkey.")) s.Hotkeys[k.Substring(7)] = v;
            }
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            var sb = new StringBuilder("# PoE Hideout Hopper settings\r\n");
            foreach (var a in Actions) sb.AppendFormat("hotkey.{0}={1}\r\n", a, Hotkeys.ContainsKey(a) ? Hotkeys[a] : "");
            sb.AppendFormat("sounds={0}\r\nport={1}\r\n", Sounds ? "true" : "false", Port);
            File.WriteAllText(FilePath, sb.ToString());
        }
    }

    // ------------------------------------------------------------------
    // Hotkey string <-> Win32 modifiers / virtual key
    // ------------------------------------------------------------------
    static class HotkeyText
    {
        public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

        // "ctrl+shift+F6" -> mods, vk. Returns false if invalid.
        public static bool TryParse(string text, out uint mods, out uint vk)
        {
            mods = MOD_NOREPEAT; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Split('+').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            for (int i = 0; i < parts.Count - 1; i++)
            {
                switch (parts[i].ToLowerInvariant())
                {
                    case "ctrl": case "control": mods |= MOD_CONTROL; break;
                    case "alt": mods |= MOD_ALT; break;
                    case "shift": mods |= MOD_SHIFT; break;
                    case "win": mods |= MOD_WIN; break;
                    default: return false;
                }
            }
            string key = parts[parts.Count - 1];
            if (key.Length == 1 && char.IsDigit(key[0])) key = "D" + key; // "5" -> Keys.D5
            Keys k;
            if (!Enum.TryParse(key, true, out k) || k == Keys.None) return false;
            vk = (uint)k;
            return true;
        }

        // Builds "ctrl+F6" from a key event. Returns null for modifier-only presses.
        public static string FromKeyEvent(KeyEventArgs e)
        {
            var k = e.KeyCode;
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return null;
            var parts = new List<string>();
            if (e.Control) parts.Add("ctrl");
            if (e.Alt) parts.Add("alt");
            if (e.Shift) parts.Add("shift");
            string name = k.ToString();
            if (name.Length == 2 && name[0] == 'D' && char.IsDigit(name[1])) name = name.Substring(1);
            parts.Add(name);
            return string.Join("+", parts);
        }
    }

    // ------------------------------------------------------------------
    // Event queue shared by hotkeys and HTTP long-poll clients
    // ------------------------------------------------------------------
    class EventQueue
    {
        class Ev { public int Seq; public string Action; public DateTime Time; }
        readonly object gate = new object();
        readonly List<Ev> events = new List<Ev>();
        int seq;
        int waiters;
        DateTime lastPoll = DateTime.MinValue;

        public int Push(string action)
        {
            lock (gate)
            {
                seq++;
                events.Add(new Ev { Seq = seq, Action = action, Time = DateTime.UtcNow });
                if (events.Count > 50) events.RemoveAt(0);
                Monitor.PulseAll(gate);
                return seq;
            }
        }

        public bool BrowserConnected
        {
            get { lock (gate) return waiters > 0 || (DateTime.UtcNow - lastPoll).TotalSeconds < 5; }
        }

        // Returns JSON {"seq":N,"events":[...]}
        public string WaitAfter(int after, int timeoutMs)
        {
            lock (gate)
            {
                lastPoll = DateTime.UtcNow;
                if (after >= 0)
                {
                    waiters++;
                    try
                    {
                        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                        while (seq <= after)
                        {
                            int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                            if (left <= 0) break;
                            Monitor.Wait(gate, left);
                        }
                    }
                    finally { waiters--; lastPoll = DateTime.UtcNow; }
                }
                var now = DateTime.UtcNow;
                // Never deliver presses older than 5 s (e.g. made while no browser was connected).
                var evs = after < 0 ? new List<Ev>() : events.Where(e => e.Seq > after && (now - e.Time).TotalSeconds < 5).ToList();
                var sb = new StringBuilder();
                sb.Append("{\"seq\":").Append(seq).Append(",\"events\":[");
                sb.Append(string.Join(",", evs.Select(e => "{\"seq\":" + e.Seq + ",\"action\":\"" + e.Action + "\"}")));
                sb.Append("]");
                return sb.ToString(); // caller appends hotkeys + closing brace
            }
        }

        public int Seq { get { lock (gate) return seq; } }
    }

    // ------------------------------------------------------------------
    // Minimal HTTP server on 127.0.0.1 (TcpListener - no admin rights needed)
    // ------------------------------------------------------------------
    class LocalServer
    {
        readonly EventQueue queue;
        readonly Func<string> hotkeysJson;
        readonly Action<string, string> onFeedback;
        TcpListener listener;

        public LocalServer(EventQueue q, Func<string> hotkeysJson, Action<string, string> onFeedback)
        {
            queue = q; this.hotkeysJson = hotkeysJson; this.onFeedback = onFeedback;
        }

        public void Start(int port)
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "http-accept" };
            t.Start();
        }

        void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch { return; }
                new Thread(() => Handle(c)) { IsBackground = true }.Start();
            }
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    stream.ReadTimeout = 5000;
                    var reader = new StreamReader(stream, Encoding.UTF8);
                    string requestLine = reader.ReadLine();
                    if (requestLine == null) return;
                    int contentLength = 0;
                    string line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(line.Substring(15).Trim(), out contentLength);
                    }
                    var parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0], target = parts[1];
                    string path = target.Split('?')[0];
                    string query = target.Contains("?") ? target.Substring(target.IndexOf('?') + 1) : "";

                    if (method == "GET" && path == "/poll")
                    {
                        int after = -1;
                        var m = Regex.Match(query, @"(?:^|&)after=(-?\d+)");
                        if (m.Success) int.TryParse(m.Groups[1].Value, out after);
                        string body = queue.WaitAfter(after, 20000) + ",\"hotkeys\":" + hotkeysJson() + "}";
                        Send(stream, 200, body);
                    }
                    else if (method == "GET" && path == "/status")
                    {
                        Send(stream, 200, "{\"ok\":true,\"seq\":" + queue.Seq + ",\"hotkeys\":" + hotkeysJson() + "}");
                    }
                    else if (method == "POST" && path == "/feedback")
                    {
                        var buf = new char[Math.Min(contentLength, 4096)];
                        int read = 0;
                        try { while (read < buf.Length) { int n = reader.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; } }
                        catch (IOException) { }
                        string json = new string(buf, 0, read);
                        onFeedback(JsonField(json, "result"), JsonField(json, "message"));
                        Send(stream, 200, "{\"ok\":true}");
                    }
                    else Send(stream, 404, "{\"error\":\"not found\"}");
                }
                catch (Exception) { /* client went away */ }
            }
        }

        static string JsonField(string json, string name)
        {
            var m = Regex.Match(json, "\"" + name + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : "";
        }

        static void Send(Stream s, int code, string body)
        {
            var b = Encoding.UTF8.GetBytes(body);
            string head = "HTTP/1.1 " + code + (code == 200 ? " OK" : " Not Found") + "\r\n" +
                          "Content-Type: application/json\r\nCache-Control: no-store\r\nConnection: close\r\n" +
                          "Content-Length: " + b.Length + "\r\n\r\n";
            var h = Encoding.ASCII.GetBytes(head);
            s.Write(h, 0, h.Length);
            s.Write(b, 0, b.Length);
            s.Flush();
        }
    }

    // ------------------------------------------------------------------
    // Hidden window that receives WM_HOTKEY
    // ------------------------------------------------------------------
    class HotkeyWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        const int WM_HOTKEY = 0x0312;

        readonly Dictionary<int, string> idToAction = new Dictionary<int, string>();
        readonly Dictionary<string, DateTime> lastFire = new Dictionary<string, DateTime>();
        public event Action<string> Pressed;

        public HotkeyWindow() { CreateHandle(new CreateParams()); }

        // Registers all hotkeys; returns list of human-readable failures.
        public List<string> RegisterAll(Dictionary<string, string> hotkeys)
        {
            UnregisterAll();
            var failures = new List<string>();
            int id = 1;
            foreach (var a in Settings.Actions)
            {
                string text;
                if (!hotkeys.TryGetValue(a, out text) || string.IsNullOrWhiteSpace(text)) continue;
                uint mods, vk;
                if (!HotkeyText.TryParse(text, out mods, out vk)) { failures.Add(text + " (invalid key)"); continue; }
                if (RegisterHotKey(Handle, id, mods, vk)) idToAction[id++] = a;
                else failures.Add(text + " (used by another program)");
            }
            return failures;
        }

        public void UnregisterAll()
        {
            foreach (var id in idToAction.Keys) UnregisterHotKey(Handle, id);
            idToAction.Clear();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                string action;
                if (idToAction.TryGetValue(m.WParam.ToInt32(), out action))
                {
                    DateTime last;
                    // Debounce: one action per 250 ms per key.
                    if (!lastFire.TryGetValue(action, out last) || (DateTime.UtcNow - last).TotalMilliseconds > 250)
                    {
                        lastFire[action] = DateTime.UtcNow;
                        if (Pressed != null) Pressed(action);
                    }
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose() { UnregisterAll(); DestroyHandle(); }
    }

    // ------------------------------------------------------------------
    // Hotkey settings dialog: click a box, press the key you want
    // ------------------------------------------------------------------
    class HotkeyDialog : Form
    {
        public Dictionary<string, string> Result = new Dictionary<string, string>();
        readonly Dictionary<string, TextBox> boxes = new Dictionary<string, TextBox>();

        public HotkeyDialog(Dictionary<string, string> current)
        {
            Text = "Hideout Hopper - Hotkeys";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(360, 190);
            Font = new Font("Segoe UI", 9f);
            TopMost = true;

            var hint = new Label { Text = "Click a box and press the key (or combination) you want.\r\nBackspace clears it.", Location = new Point(12, 10), AutoSize = true };
            Controls.Add(hint);

            int y = 52;
            foreach (var a in Settings.Actions)
            {
                Controls.Add(new Label { Text = Settings.ActionNames[a], Location = new Point(12, y + 3), AutoSize = true });
                var tb = new TextBox { Location = new Point(190, y), Width = 155, ReadOnly = true, BackColor = SystemColors.Window, ShortcutsEnabled = false };
                string cur; current.TryGetValue(a, out cur);
                tb.Text = cur ?? "";
                tb.KeyDown += (s, e) =>
                {
                    e.SuppressKeyPress = true; e.Handled = true;
                    if (e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete) { ((TextBox)s).Text = ""; return; }
                    var t = HotkeyText.FromKeyEvent(e);
                    if (t != null) ((TextBox)s).Text = t;
                };
                boxes[a] = tb;
                Controls.Add(tb);
                y += 32;
            }
            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Location = new Point(190, 152), Width = 75 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(270, 152), Width = 75 };
            ok.Click += (s, e) => { foreach (var kv in boxes) Result[kv.Key] = kv.Value.Text; };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }

        // Let F-keys, Tab etc. reach the focused textbox instead of the dialog.
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (ActiveControl is TextBox && keyData != Keys.Escape) return false;
            return base.ProcessDialogKey(keyData);
        }
    }

    // ------------------------------------------------------------------
    // Tray application
    // ------------------------------------------------------------------
    class TrayApp : ApplicationContext
    {
        const string ScriptInstallUrl = "https://raw.githubusercontent.com/PoEAltGuard/PoEHideoutHopper/main/poe-hideout-hopper.user.js";
        const string TampermonkeyUrl = "https://www.tampermonkey.net/";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "PoE Hideout Hopper";

        readonly Settings settings = Settings.Load();
        readonly EventQueue queue = new EventQueue();
        readonly HotkeyWindow hotkeys = new HotkeyWindow();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem statusItem = new ToolStripMenuItem { Enabled = false };
        readonly ToolStripMenuItem keysItem = new ToolStripMenuItem { Enabled = false };
        readonly ToolStripMenuItem soundsItem = new ToolStripMenuItem("Sounds");
        readonly ToolStripMenuItem autostartItem = new ToolStripMenuItem("Start with Windows");
        readonly System.Windows.Forms.Timer statusTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly SynchronizationContext ui;
        bool? lastConnected;

        public TrayApp()
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            tray.Icon = MakeIcon();
            tray.Text = "PoE Hideout Hopper";
            var menu = new ContextMenuStrip();
            menu.Items.Add(statusItem);
            menu.Items.Add(keysItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Change hotkeys...", null, (s, e) => ChangeHotkeys());
            soundsItem.Click += (s, e) => { settings.Sounds = !settings.Sounds; settings.Save(); RefreshMenu(); };
            menu.Items.Add(soundsItem);
            autostartItem.Click += (s, e) => ToggleAutostart();
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Install browser script (Tampermonkey)", null, (s, e) => Open(ScriptInstallUrl));
            menu.Items.Add("Get Tampermonkey", null, (s, e) => Open(TampermonkeyUrl));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitThread());
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ChangeHotkeys();
            tray.Visible = true;

            hotkeys.Pressed += OnHotkey;
            var failures = hotkeys.RegisterAll(settings.Hotkeys);

            var server = new LocalServer(queue, HotkeysJson, OnFeedback);
            try { server.Start(settings.Port); }
            catch (SocketException)
            {
                MessageBox.Show("Port " + settings.Port + " is already in use.\r\nIs Hideout Hopper (or hotkey_helper.py) already running?",
                    "PoE Hideout Hopper", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.Exit(1);
            }

            statusTimer.Tick += (s, e) => RefreshMenu();
            statusTimer.Start();
            RefreshMenu();

            if (failures.Count > 0)
                Balloon("Some hotkeys could not be set", string.Join("\r\n", failures) + "\r\nRight-click the tray icon > Change hotkeys.", ToolTipIcon.Warning);
            else if (settings.IsFirstRun)
                Balloon("Hideout Hopper is running", "It lives here in the tray. " + KeysSummary() +
                    "\r\nRight-click the icon to install the browser script.", ToolTipIcon.Info);
            else
                Balloon("Hideout Hopper is running", KeysSummary(), ToolTipIcon.None);
        }

        string KeysSummary()
        {
            Func<string, string> k = a => { string v; return settings.Hotkeys.TryGetValue(a, out v) && v != "" ? v : "-"; };
            return k("next") + " = next   " + k("reset") + " = reset   " + k("toggle") + " = pause";
        }

        string HotkeysJson()
        {
            lock (settings)
                return "{" + string.Join(",", Settings.Actions.Select(a =>
                {
                    string v; settings.Hotkeys.TryGetValue(a, out v);
                    return "\"" + a + "\":\"" + (v ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                })) + "}";
        }

        void OnHotkey(string action)
        {
            queue.Push(action);
            if (!queue.BrowserConnected)
            {
                Beep("failed");
                Balloon("Trade page not connected", "Open your Path of Exile trade search in the browser " +
                    "(with the Hideout Hopper script installed).", ToolTipIcon.Warning);
            }
        }

        void OnFeedback(string result, string message)
        {
            Beep(result);
            ui.Post(_ => { tray.Text = Trim("Hideout Hopper - " + result + ": " + message, 63); }, null);
        }

        void Beep(string kind)
        {
            if (!settings.Sounds) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    switch (kind)
                    {
                        case "ok": Console.Beep(1200, 70); break;
                        case "failed": Console.Beep(300, 220); break;
                        case "empty": Console.Beep(400, 90); Console.Beep(300, 140); break;
                        case "busy": Console.Beep(700, 40); break;
                    }
                }
                catch { /* no beeper */ }
            });
        }

        void RefreshMenu()
        {
            bool connected = queue.BrowserConnected;
            statusItem.Text = connected ? "● Trade page connected" : "○ Trade page not connected";
            statusItem.ForeColor = connected ? Color.ForestGreen : Color.Firebrick;
            keysItem.Text = KeysSummary();
            soundsItem.Checked = settings.Sounds;
            autostartItem.Checked = IsAutostart();
            if (lastConnected != connected && lastConnected.HasValue && !connected)
                tray.Text = "PoE Hideout Hopper - trade page not connected";
            else if (lastConnected != connected && connected)
                tray.Text = "PoE Hideout Hopper - connected";
            lastConnected = connected;
        }

        void ChangeHotkeys()
        {
            hotkeys.UnregisterAll(); // so the keys reach the dialog while choosing
            using (var dlg = new HotkeyDialog(settings.Hotkeys))
            {
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    lock (settings) foreach (var kv in dlg.Result) settings.Hotkeys[kv.Key] = kv.Value;
                    settings.Save();
                }
            }
            var failures = hotkeys.RegisterAll(settings.Hotkeys);
            if (failures.Count > 0)
                MessageBox.Show("These hotkeys could not be set:\r\n" + string.Join("\r\n", failures),
                    "PoE Hideout Hopper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshMenu();
        }

        bool IsAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        void ToggleAutostart()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (IsAutostart()) k.DeleteValue(RunName, false);
                else k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            }
            RefreshMenu();
        }

        void Balloon(string title, string text, ToolTipIcon icon)
        {
            tray.ShowBalloonTip(4000, title, text, icon);
        }

        static void Open(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        static string Trim(string s, int max) { return s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

        // Small gold "H" badge drawn at runtime (no .ico file needed).
        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using (var bg = new SolidBrush(Color.FromArgb(30, 24, 16))) g.FillEllipse(bg, 1, 1, 30, 30);
                using (var pen = new Pen(Color.FromArgb(226, 196, 139), 2)) g.DrawEllipse(pen, 1, 1, 29, 29);
                using (var f = new Font("Georgia", 17, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fg = new SolidBrush(Color.FromArgb(226, 196, 139)))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("H", f, fg, new RectangleF(0, 1, 32, 32), sf);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        protected override void ExitThreadCore()
        {
            statusTimer.Stop();
            hotkeys.Dispose();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
            Environment.Exit(0); // stop background HTTP threads
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\PoEHideoutHopper", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Hideout Hopper is already running (look for the H icon in the tray).",
                        "PoE Hideout Hopper", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
