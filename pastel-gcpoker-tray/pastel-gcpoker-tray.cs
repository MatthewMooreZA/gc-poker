// pastel-gcpoker-tray (.NET 10 WinForms) - system tray icon for Pastel GC Poker (pastel-gcpoker.exe).
//
// pastel-gcpoker.exe runs as SYSTEM in session 0 (scheduled task "Pastel GC Poker") and cannot show UI, so this is a
// separate per-user program. It reads <dir>\pastel-gcpoker.status (rewritten by the poker every 1-5 s) and shows:
//   icon          cartoon rubbish bin (GC = garbage collection); the bin colour shows the state: green = running,
//                 blue with the lid popping open + motion lines = poking a busy Pastel, amber = a recent poke failed or
//                 no status update for 20 s, red = stopped.  pastel-gcpoker-tray.exe -preview out.png renders every state
//   tooltip       one-line summary;  right-click menu: live stats, Show details, Open log, Stop, Start/Restart
//   balloons      when the poker stops, when Pastel is open while it is stopped, and when a poke fails
// Stop / Start / Restart run schtasks.exe through a UAC prompt: the task belongs to SYSTEM, so ordinary users need an
// administrator to switch it off (deliberately - stopping it brings the HY001 failure back). Stop DISABLES the task
// as well as ending it: /End alone is undone by the task's restart-on-failure within a minute (tested 2026-12-05).
//
// Separate exe from the poker because the poker is trimmed and WinForms cannot be. Self-contained, no runtime needed.
//   pastel-gcpoker-tray.exe [-dir C:\PastelGcPoker]     (default: the folder this exe is in)
// One instance per logon session. Started for every user at logon by HKLM\...\Run.
// The same exe is also the setup wizard (Setup.cs): renamed PastelGcPokerSetup.exe, or run with -setup / -install /
// -uninstall. Tooling: -preview out.png (icons), -makeico out.ico (exe icon), -setup-shots dir (wizard page images).
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
namespace PastelGcPokerTray
{
    static class Program
    {
        [STAThread]   // WinForms needs STA; top-level statements would give MTA
        static int Main(string[] args)
        {
            bool Has(string a) => args.Any(x => x.Equals(a, StringComparison.OrdinalIgnoreCase));
            string? Arg(string a) { int i = Array.FindIndex(args, x => x.Equals(a, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

            // tooling: icon preview, the exe's .ico, wizard screenshots (no actions taken)
            if (Arg("-preview") is { } png) { Preview(png); return 0; }
            if (Arg("-makeico") is { } ico) { MakeIco(ico); return 0; }
            if (Arg("-setup-shots") is { } shots)
            {
                ApplicationConfiguration.Initialize();
                using var w = new SetupWizard(false);
                w.Screenshots(shots);
                return 0;
            }

            // setup modes: a file name containing "setup" (PastelGcPokerSetup.exe), -setup, -install, -uninstall
            string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
            bool uninstall = Has("-uninstall"), quietInstall = Has("-install");
            if (uninstall || quietInstall || Has("-setup") || exeName.Contains("setup", StringComparison.OrdinalIgnoreCase))
                return Installer.Run(args, uninstall, quietInstall, Has("-quiet"));

            string dir = Arg("-dir") ?? AppContext.BaseDirectory;

            using var mutex = new Mutex(true, @"Local\PastelGcPokerTray", out bool created);
            if (!created) return 0;   // already running in this session
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayContext(dir));
            GC.KeepAlive(mutex);
            return 0;
        }

        // -preview out.png: every state's icon at 16/24/32/64 px on a light and a dark strip, to check the artwork.
        static void Preview(string path)
        {
            (Color c, bool hit)[] states = [(TrayContext.Running, false), (TrayContext.Poking, true), (TrayContext.Warn, false), (TrayContext.Stopped, false)];
            int[] sizes = [16, 24, 32, 64, 128];
            int cell = 140, w = cell * states.Length, h = cell * sizes.Length * 2;
            using var bmp = new Bitmap(w, h);
            using var g = Graphics.FromImage(bmp);
            for (int band = 0; band < 2; band++)
            {
                using var bg = new SolidBrush(band == 0 ? Color.FromArgb(240, 240, 240) : Color.FromArgb(32, 32, 32));
                g.FillRectangle(bg, 0, band * h / 2, w, h / 2);
                for (int r = 0; r < sizes.Length; r++)
                    for (int s = 0; s < states.Length; s++)
                    {
                        using var ic = TrayContext.MakeIcon(states[s].c, states[s].hit, sizes[r]);
                        g.DrawIcon(ic, s * cell + (cell - sizes[r]) / 2, band * h / 2 + r * cell + (cell - sizes[r]) / 2);
                    }
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }

        // -makeico out.ico: the green bin as a multi-size .ico (PNG frames, Vista+), used as the exe's own icon.
        static void MakeIco(string path)
        {
            int[] sizes = [16, 24, 32, 48, 64, 256];
            var frames = sizes.Select(s =>
            {
                using var ic = TrayContext.MakeIcon(TrayContext.Running, size: s);
                using var bmp = ic.ToBitmap();
                using var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                return ms.ToArray();
            }).ToArray();
            using var w = new BinaryWriter(File.Create(path));
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);   // ICONDIR
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)                                // ICONDIRENTRY
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(frames[i].Length); w.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var f in frames) w.Write(f);
        }
    }

    sealed class PokerStatus
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string[]> Sessions { get; } = [];   // pid;active;pokes;privateMB;busySince

        public string Get(string k) => Values.TryGetValue(k, out var v) ? v : "";
        public long Num(string k) => long.TryParse(Get(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : -1;
        public DateTime Time(string k) => ParseTime(Get(k));

        public static DateTime ParseTime(string s) =>
            DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.MinValue;

        public static PokerStatus? Read(string path)
        {
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }   // missing, or being swapped
            var s = new PokerStatus();
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line[..eq], v = line[(eq + 1)..];
                if (k == "session") s.Sessions.Add(v.Split(';'));
                else s.Values[k] = v;
            }
            return s.Values.Count == 0 ? null : s;
        }
    }

    enum State { Unknown, Stopped, Stale, Warning, Running, Poking }

    sealed partial class TrayContext : ApplicationContext
    {
        const string TaskName = "Pastel GC Poker";
        const int StaleSeconds = 20, ErrorRecentMinutes = 5;

        readonly string statusPath, logPath;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem miState, miPokes, miEngine, miError, miStop, miStart;
        readonly System.Windows.Forms.Timer timer;
        readonly Dictionary<State, Icon> icons = [];

        State state = State.Unknown;
        PokerStatus? cur;
        int pokerPid;
        bool expectStop;                         // we stopped it ourselves: no "it stopped" balloon
        bool warnedUnprotected;                  // "Pastel is open and the poker is stopped" shown this episode
        DateTime lastErrorShown = DateTime.MinValue;
        DetailsForm? details;

        public TrayContext(string dir)
        {
            statusPath = Path.Combine(dir, "pastel-gcpoker.status");
            logPath = Path.Combine(dir, "pastel-gcpoker.log");

            // The sleeve cuff carries the state colour; poking adds impact marks at the fingertip.
            icons[State.Unknown] = MakeIcon(Color.Gray);
            icons[State.Running] = MakeIcon(Running);
            icons[State.Poking] = MakeIcon(Poking, impact: true);
            icons[State.Stale] = icons[State.Warning] = MakeIcon(Warn);
            icons[State.Stopped] = MakeIcon(Stopped);

            var title = new ToolStripMenuItem("Pastel GC Poker");
            title.Font = new Font(title.Font, FontStyle.Bold);
            miState = new("..."); miPokes = new("..."); miEngine = new("..."); miError = new("...");
            foreach (var mi in new[] { title, miState, miPokes, miEngine, miError }) mi.Click += (_, _) => ShowDetails();
            miStop = new("Stop poker...", null, (_, _) => StopPoker());
            miStart = new("Restart poker", null, (_, _) => StartPoker());
            menu = new ContextMenuStrip();
            menu.Items.AddRange([
                title, miState, miPokes, miEngine, miError,
                new ToolStripSeparator(),
                new ToolStripMenuItem("Show details...", null, (_, _) => ShowDetails()),
                new ToolStripMenuItem("Open log", null, (_, _) => OpenLog()),
                new ToolStripSeparator(),
                miStop, miStart,
                new ToolStripMenuItem("Change settings or remove...", null, (_, _) => OpenSetup()),
                new ToolStripSeparator(),
                new ToolStripMenuItem("Close this tray icon", null, (_, _) => ExitTray()),
            ]);
            menu.Opening += (_, _) => RefreshState();

            tray = new NotifyIcon { Icon = icons[State.Unknown], Text = "Pastel GC Poker", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (_, _) => ShowDetails();

            timer = new System.Windows.Forms.Timer { Interval = 2000 };
            timer.Tick += (_, _) => RefreshState();
            timer.Start();
            RefreshState();
        }

        // ------------------------------------------------------------------ state

        static int CountProcesses(string name, out int firstPid)
        {
            Process[] ps = Process.GetProcessesByName(name);
            firstPid = ps.Length > 0 ? ps[0].Id : 0;
            foreach (var p in ps) p.Dispose();
            return ps.Length;
        }

        void RefreshState()
        {
            bool running = CountProcesses("pastel-gcpoker", out pokerPid) > 0;
            cur = PokerStatus.Read(statusPath);
            bool fresh = cur is not null && (DateTime.Now - cur.Time("updated")).TotalSeconds < StaleSeconds;
            string client = cur?.Get("client") is { Length: > 0 } c ? c : "Partner";
            int pastelOpen = CountProcesses(client, out _);
            DateTime errAt = cur?.Time("lastErrorAt") ?? DateTime.MinValue;
            bool errRecent = errAt > DateTime.Now.AddMinutes(-ErrorRecentMinutes);

            State s = !running ? State.Stopped
                    : !fresh ? State.Stale
                    : errRecent ? State.Warning
                    : cur!.Num("active") > 0 ? State.Poking
                    : State.Running;

            // ---- notifications ----
            if (s == State.Stopped && state != State.Stopped)
            {
                if (!expectStop)
                    Balloon(ToolTipIcon.Warning, "Pastel GC Poker is not running",
                        pastelOpen > 0 ? "Pastel is open without it: a large recurring-invoice run can fail with 'insufficient memory'. Right-click the icon to start it."
                                       : "Recurring-invoice runs need it. Right-click the icon to start it.");
                warnedUnprotected = pastelOpen > 0 || !expectStop;
            }
            if (s == State.Stopped && pastelOpen > 0 && !warnedUnprotected)
            {
                Balloon(ToolTipIcon.Warning, "Pastel is open, GC Poker is stopped",
                    "A large recurring-invoice run can fail with 'insufficient memory'. Right-click the icon to start the poker.");
                warnedUnprotected = true;
            }
            if (s != State.Stopped) { warnedUnprotected = false; expectStop = false; }
            if (fresh && errRecent && errAt > lastErrorShown)
            {
                Balloon(ToolTipIcon.Error, "Pastel GC Poker: a poke failed", cur!.Get("lastError"));
                lastErrorShown = errAt;
            }
            state = s;

            // ---- icon, tooltip, menu ----
            tray.Icon = icons[s];
            tray.Text = Clip(Tooltip(s, pastelOpen), 127);   // NotifyIcon.Text limit
            miState.Text = StateLine(s, pastelOpen);
            miPokes.Visible = miEngine.Visible = fresh;
            if (fresh)
            {
                miPokes.Text = $"Pokes: {cur!.Num("pokes"):N0} since start, {cur.Num("pokesLastMinute")} in the last minute{LastPokeText(" - last {0}")}";
                long eng = cur.Num("engineMB");
                miEngine.Text = eng >= 0 ? $"Database engine: {eng:N0} MB (peak {cur.Num("enginePeakMB"):N0} MB since start)"
                                         : "Database engine: not on this PC";
                miEngine.Visible = cur.Get("mode") != "client";
            }
            miError.Visible = fresh && errRecent;
            if (miError.Visible) miError.Text = Clip($"Last error ({errAt:HH:mm:ss}): {cur!.Get("lastError")}", 90);
            miStop.Enabled = running;
            miStart.Text = running ? "Restart poker" : "Start poker";

            if (details is { IsDisposed: false }) details.UpdateText(DetailsText(running, fresh, pastelOpen), Tail(logPath, 40));
        }

        string LastPokeText(string fmt)
        {
            DateTime lp = cur?.Time("lastPoke") ?? DateTime.MinValue;
            if (lp == DateTime.MinValue) return "";
            return string.Format(fmt, lp.Date == DateTime.Today ? lp.ToString("HH:mm:ss") : lp.ToString("yyyy-MM-dd HH:mm"));
        }

        string Tooltip(State s, int pastelOpen) => s switch
        {
            State.Stopped => "GC Poker: STOPPED" + (pastelOpen > 0 ? " - Pastel unprotected" : ""),
            State.Stale => "GC Poker: running, status not updating",
            State.Warning => "GC Poker: running - a poke failed",
            State.Poking => $"GC Poker: poking {cur!.Num("active")} busy Pastel ({cur.Num("pokes"):N0} pokes)",
            State.Running => pastelOpen > 0 ? $"GC Poker: on - {pastelOpen} Pastel open, idle" : "GC Poker: on - Pastel not open",
            _ => "Pastel GC Poker",
        };

        string StateLine(State s, int pastelOpen) => s switch
        {
            State.Stopped => "Status: STOPPED" + (pastelOpen > 0 ? $" ({pastelOpen} Pastel open, unprotected)" : ""),
            State.Stale => $"Status: running (pid {pokerPid}), but no status for {StaleSeconds}+ s",
            _ => $"Status: running for {Ago(cur!.Time("started"))} - Pastel: {cur.Num("clients")} open, {cur.Num("active")} busy",
        };

        static string Ago(DateTime t)
        {
            if (t == DateTime.MinValue) return "?";
            TimeSpan d = DateTime.Now - t;
            return d.TotalDays >= 1 ? $"{(int)d.TotalDays}d {d.Hours}h"
                 : d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m"
                 : $"{Math.Max(0, (int)d.TotalMinutes)}m";
        }

        static string Clip(string s, int n) => s.Length <= n ? s : s[..(n - 3)] + "...";

        void Balloon(ToolTipIcon icon, string title, string text) =>
            tray.ShowBalloonTip(10000, title, string.IsNullOrEmpty(text) ? " " : text, icon);

        // ------------------------------------------------------------------ details window

        string DetailsText(bool running, bool fresh, int pastelOpen)
        {
            var sb = new StringBuilder();
            sb.Append($"Pastel GC Poker - {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n\r\n");
            if (!running)
            {
                sb.Append("Process      NOT RUNNING\r\n");
                sb.Append($"Pastel       {pastelOpen} open on this PC{(pastelOpen > 0 ? "  <- unprotected" : "")}\r\n");
                sb.Append("\r\nStart it from the tray menu (needs an administrator). If it was stopped from this icon the\r\n" +
                          "scheduled task is disabled and will NOT come back on its own after a restart.\r\n");
                return sb.ToString();
            }
            if (!fresh)
            {
                sb.Append($"Process      running (pid {pokerPid}), but {statusPath} has not been updated for {StaleSeconds}+ s\r\n");
                sb.Append("             (an old pastel-gcpoker.exe that writes no status, or it is hung)\r\n");
                return sb.ToString();
            }
            var c = cur!;
            DateTime started = c.Time("started");
            sb.Append($"Process      running (pid {c.Get("pid")}) since {started:yyyy-MM-dd HH:mm:ss} ({Ago(started)})\r\n");
            sb.Append($"Mode         {c.Get("mode")}; pokes Pastel every {c.Get("interval")} s while it is busy\r\n");
            sb.Append($"Pastel       {c.Num("clients")} open, {c.Num("active")} busy (being poked)\r\n");
            sb.Append($"Pokes        {c.Num("pokes"):N0} since start (while Pastel busy {c.Num("clientPokes"):N0}, engine safety net {c.Num("enginePokes"):N0}); " +
                      $"{c.Num("pokesLastMinute")} in the last minute{LastPokeText("; last {0}")}\r\n");
            long eng = c.Num("engineMB");
            if (eng >= 0)
            {
                sb.Append($"Engine       {c.Get("engine")} {eng:N0} MB now; peak {c.Num("enginePeakMB"):N0} MB since start; the 32-bit engine fails near 4,096 MB of address space\r\n");
                sb.Append($"             safety-net pokes freed {c.Num("freedMB"):N0} MB" +
                          (c.Get("enginePausedUntil") is { Length: > 0 } until ? $"; safety net paused until {until}" : "") + "\r\n");
            }
            else if (c.Get("mode") != "client") sb.Append("Engine       not on this PC (client trigger only)\r\n");
            DateTime errAt = c.Time("lastErrorAt");
            sb.Append($"Last error   {(errAt == DateTime.MinValue ? "none" : $"{errAt:yyyy-MM-dd HH:mm:ss}  {c.Get("lastError")}")}\r\n");

            if (c.Sessions.Count > 0)
            {
                sb.Append("\r\nPastel sessions\r\n  PID      State   Pokes      Private MB   Busy since\r\n");
                foreach (string[] f in c.Sessions.Where(f => f.Length >= 5))
                {
                    long.TryParse(f[2], out long pk); long.TryParse(f[3], out long mb);
                    sb.Append($"  {f[0],-8} {(f[1] == "1" ? "busy" : "idle"),-7} {pk,-10:N0} {mb,-12:N0} {f[4]}\r\n");
                }
                sb.Append("  (Partner.exe is 32-bit and not large-address-aware: it fails near 2,048 MB private)\r\n");
            }
            return sb.ToString();
        }

        static string Tail(string path, int lines)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long start = Math.Max(0, fs.Length - 16384);
                fs.Seek(start, SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                var all = sr.ReadToEnd().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).ToList();
                if (start > 0 && all.Count > 0) all.RemoveAt(0);   // partial first line
                return string.Join("\r\n", all.TakeLast(lines));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"(log not readable: {ex.Message})"; }
        }

        void ShowDetails()
        {
            if (details is null || details.IsDisposed) details = new DetailsForm(logPath) { Icon = icons[State.Running] };
            RefreshState();
            details.Show();
            if (details.WindowState == FormWindowState.Minimized) details.WindowState = FormWindowState.Normal;
            details.Activate();
        }

        void OpenLog()
        {
            if (!File.Exists(logPath)) { MessageBox.Show($"No log yet at {logPath}", "Pastel GC Poker"); return; }
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{logPath}\"") { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception ex) { MessageBox.Show(ex.Message, "Pastel GC Poker"); }
        }

        // ------------------------------------------------------------------ control (UAC)

        void StopPoker()
        {
            var r = MessageBox.Show(
                "Stop Pastel GC Poker?\r\n\r\nWithout it, a large recurring-invoice run can fail with " +
                "'insufficient memory for statement processing' after about 700 contracts.\r\n\r\n" +
                "It stays stopped, including after a restart, until you start it again from this icon. Needs an administrator.",
                "Pastel GC Poker", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            expectStop = true;
            // /End alone does not stick: restart-on-failure brings it back within a minute. Disable first; Start re-enables.
            if (RunElevated($"schtasks /Change /TN \"{TaskName}\" /DISABLE >nul & schtasks /End /TN \"{TaskName}\"", "stop"))
                Balloon(ToolTipIcon.Info, "Pastel GC Poker stopped", "Start it again from this icon before running recurring invoices.");
            else expectStop = false;
            RefreshState();
        }

        void StartPoker()
        {
            bool wasRunning = state is not (State.Stopped or State.Unknown);
            string q = $"\"{TaskName}\"";
            // /End then /Run: the task ignores a second instance, so wait for the first one to go.
            string cmd = (wasRunning ? $"schtasks /End /TN {q} >nul & ping -n 3 127.0.0.1 >nul & " : "")
                       + $"schtasks /Change /TN {q} /ENABLE >nul & schtasks /Run /TN {q}";
            expectStop = true;   // a restart passes through "stopped"
            if (RunElevated(cmd, wasRunning ? "restart" : "start"))
                Balloon(ToolTipIcon.Info, $"Pastel GC Poker {(wasRunning ? "restarted" : "started")}", "The icon turns green within a few seconds.");
            RefreshState();
        }

        static bool RunElevated(string command, string what)
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c \"{command}\"")
            {
                Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
            };
            try
            {
                using var p = Process.Start(psi)!;
                if (!p.WaitForExit(30000)) { MessageBox.Show($"Timed out trying to {what} the poker.", "Pastel GC Poker"); return false; }
                if (p.ExitCode == 0) return true;
                MessageBox.Show($"Could not {what} the poker (schtasks exit code {p.ExitCode}).\r\n\r\n" +
                                $"Is the scheduled task '{TaskName}' installed? Run PastelGcPokerSetup.exe to install or repair it.",
                                "Pastel GC Poker", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223)   // 1223 = the user cancelled the UAC prompt
                    MessageBox.Show($"Could not {what} the poker: {ex.Message}", "Pastel GC Poker", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        static void OpenSetup()
        {
            // the setup wizard is this same exe with -setup (it asks for elevation itself)
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "-setup") { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception ex) { MessageBox.Show(ex.Message, "Pastel GC Poker"); }
        }

        void ExitTray()
        {
            timer.Stop();
            tray.Visible = false;
            if (details is { IsDisposed: false }) details.Close();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose(); tray.Dispose(); menu.Dispose();
                foreach (var ic in icons.Values.Distinct()) ic.Dispose();
            }
            base.Dispose(disposing);
        }

        // ------------------------------------------------------------------ icon

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyIcon(nint h);

        // The logo is a cartoon hand poking with its index finger: white glove pointing right, the CUFF in the status
        // colour, dark outline so it reads on light and dark taskbars. impact = strike lines at the fingertip (poking).
        // Drawn in a 0..16 design grid, scaled to the system small-icon size. Outline-then-fill: every shape is stroked
        // with a thick dark pen first, then filled, so the fills cover the inner outlines and only the silhouette shows.
        static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(2 * r, Math.Min(w, h));
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
        public static readonly Color Running = Color.FromArgb(40, 160, 70), Poking = Color.FromArgb(30, 110, 220),
                                     Warn = Color.FromArgb(235, 150, 0), Stopped = Color.FromArgb(210, 40, 40);

        // A cartoon rubbish bin - "GC" is garbage collection. The bin body carries the state colour; while poking,
        // the lid pops open (tilted, lifted) with motion lines. Dark outline-then-fill so it reads on any taskbar.
        // Drawn in a 0..16 grid, scaled to the icon size.
        public static Icon MakeIcon(Color body, bool impact = false, int size = 0)
        {
            int px = size > 0 ? size : SystemInformation.SmallIconSize.Width;
            using var bmp = new Bitmap(px, px);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.ScaleTransform(px / 16f, px / 16f);
                var ink = Color.FromArgb(235, 30, 30, 30);
                var lidColour = ControlPaint.Dark(body, 0.15f);
                using var outline = new Pen(ink, px <= 20 ? 2.0f : 1.4f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };

                // body: slightly tapered can
                using var can = new GraphicsPath();
                can.AddPolygon(new PointF[] { new(3.4f, 6.2f), new(12.6f, 6.2f), new(11.6f, 14.8f), new(4.4f, 14.8f) });
                g.DrawPath(outline, can);
                using (var bb = new SolidBrush(body)) g.FillPath(bb, can);
                using (var rib = new Pen(Color.FromArgb(150, 255, 255, 255), 0.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(rib, 6.3f, 8.0f, 6.6f, 13.2f);
                    g.DrawLine(rib, 8.0f, 8.0f, 8.0f, 13.2f);
                    g.DrawLine(rib, 9.7f, 8.0f, 9.4f, 13.2f);
                }

                // lid + handle; when poking, hinge it open about its left end and lift it
                var saved = g.Save();
                if (impact) { g.TranslateTransform(0f, 0.5f); g.TranslateTransform(2.2f, 6.2f); g.RotateTransform(-14f); g.TranslateTransform(-2.2f, -6.2f); }   // hinged at the lid's bottom-left; stays inside the canvas
                using var lid = RoundRect(2.2f, 4.0f, 11.6f, 2.2f, 0.9f);
                using var handle = RoundRect(6.1f, 1.9f, 3.8f, 2.4f, 0.9f);
                g.DrawPath(outline, handle);
                using (var hb = new SolidBrush(lidColour)) g.FillPath(hb, handle);
                g.DrawPath(outline, lid);
                using (var lb = new SolidBrush(lidColour)) g.FillPath(lb, lid);
                g.Restore(saved);

                if (impact)   // motion lines beside the bin
                    using (var whoosh = new Pen(Color.FromArgb(255, 200, 0), 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    using (var whooshInk = new Pen(ink, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        (float, float, float, float)[] marks = [(13.9f, 6.6f, 15.3f, 5.8f), (14.2f, 8.6f, 15.6f, 8.6f), (13.9f, 10.6f, 15.3f, 11.4f)];
                        foreach (var (x1, y1, x2, y2) in marks) g.DrawLine(whooshInk, x1, y1, x2, y2);
                        foreach (var (x1, y1, x2, y2) in marks) g.DrawLine(whoosh, x1, y1, x2, y2);
                    }
            }
            nint h = bmp.GetHicon();
            try { using var tmp = Icon.FromHandle(h); return (Icon)tmp.Clone(); }
            finally { DestroyIcon(h); }   // Icon.FromHandle does not own the handle
        }
    }

    sealed class DetailsForm : Form
    {
        readonly TextBox statusBox, logBox;

        public DetailsForm(string logPath)
        {
            Text = "Pastel GC Poker";
            Size = new Size(900, 640);
            StartPosition = FormStartPosition.CenterScreen;
            var mono = new Font("Consolas", 9f);
            statusBox = new TextBox { Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both, Font = mono, Dock = DockStyle.Top, Height = 260, BackColor = SystemColors.Window };
            var label = new Label { Text = $"Recent log - {logPath}", Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0) };
            logBox = new TextBox { Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both, Font = mono, Dock = DockStyle.Fill, BackColor = SystemColors.Window };
            Controls.Add(logBox);    // Fill first, then the Top controls stack above it
            Controls.Add(label);
            Controls.Add(statusBox);
        }

        public void UpdateText(string status, string log)
        {
            if (statusBox.Text != status) statusBox.Text = status;
            if (logBox.Text != log)
            {
                logBox.Text = log;
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
        }
    }
}
