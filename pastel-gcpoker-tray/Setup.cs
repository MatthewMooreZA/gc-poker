// Setup wizard + installer for Pastel GC Poker, built into pastel-gcpoker-tray.exe.
//
// Shipped as PastelGcPokerSetup.exe (the same file, renamed): a file name containing "setup", or -setup, opens the
// wizard. pastel-gcpoker.exe is embedded as a resource, so the setup is one file. It does:
//   * pastel-gcpoker.exe + pastel-gcpoker-tray.exe -> <dir> (default C:\PastelGcPoker)
//   * scheduled task "Pastel GC Poker": SYSTEM, at startup, restart every minute on failure, no time limit
//   * tray icon for every user at logon (HKLM Run), started now for the installing user
//   * an Apps & Features entry (Modify = this wizard, Uninstall = -uninstall)
// Command line (all need an administrator; the wizard asks for elevation itself):
//   PastelGcPokerSetup.exe                                  wizard
//   PastelGcPokerSetup.exe -install -quiet [-dir D] [-notray] [-interval N]   silent install, exit code 0/1
//   pastel-gcpoker-tray.exe -uninstall [-quiet]             remove (wizard, or silent)
// Every run appends to %TEMP%\pastel-gcpoker-setup.log.
using System.Diagnostics;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PastelGcPokerTray
{
    sealed class InstallOptions
    {
        public string Dir = Installer.DefaultDir;
        public bool Tray = true, StartTrayNow = true, RemoveLog;
        public int Interval = 1, Busy = 30, Linger = 15, Threshold = 64, Safety = 300;
        public string Engine = "w3dbsmgr";
    }

    static class Installer
    {
        public const string TaskName = "Pastel GC Poker", DefaultDir = @"C:\PastelGcPoker";
        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RunValue = "Pastel GC Poker tray";
        const string UninstKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PastelGcPoker";
        const string PokerResource = "pastel-gcpoker.exe";
        public static readonly string SetupLog = Path.Combine(Path.GetTempPath(), "pastel-gcpoker-setup.log");

        public static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

        public static bool IsAdmin()
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>Relaunch this exe elevated with the same arguments. Returns the exit code, or 1223 if UAC was cancelled.</summary>
        public static int RelaunchElevated(string[] args)
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)))
            { UseShellExecute = true, Verb = "runas" };
            try { using var p = Process.Start(psi)!; return 0; }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 1223; }
        }

        // ---------------------------------------------------------------- what is there now

        public static string? InstalledDir()
        {
            using var k = Registry.LocalMachine.OpenSubKey(UninstKey);
            if (k?.GetValue("InstallLocation") is string d && d.Length > 0) return d;
            return TaskExists() ? CurrentSettings()?.Dir : null;   // task present without an Apps & Features entry
        }

        public static string? InstalledVersion()
        {
            using var k = Registry.LocalMachine.OpenSubKey(UninstKey);
            return k?.GetValue("DisplayVersion") as string;
        }

        public static bool TaskExists() => Run("schtasks.exe", $"/Query /TN \"{TaskName}\"", out _) == 0;

        /// <summary>Settings of the installed task (from its command line), so an update keeps them.</summary>
        public static InstallOptions? CurrentSettings()
        {
            if (Run("schtasks.exe", $"/Query /TN \"{TaskName}\" /XML", out string xml) != 0) return null;
            try
            {
                var doc = XDocument.Parse(xml.Trim());
                string? cmd = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value;
                string args = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value ?? "";
                var o = new InstallOptions();
                if (cmd is not null && Path.GetDirectoryName(cmd.Trim('"')) is { Length: > 0 } d) o.Dir = d;
                foreach (Match m in Regex.Matches(args, @"-(interval|busy|linger|threshold|safety|engine)\s+(\S+)", RegexOptions.IgnoreCase))
                {
                    string v = m.Groups[2].Value;
                    switch (m.Groups[1].Value.ToLowerInvariant())
                    {
                        case "interval": int.TryParse(v, out o.Interval); break;
                        case "busy": int.TryParse(v, out o.Busy); break;
                        case "linger": int.TryParse(v, out o.Linger); break;
                        case "threshold": int.TryParse(v, out o.Threshold); break;
                        case "safety": int.TryParse(v, out o.Safety); break;
                        case "engine": o.Engine = v; break;
                    }
                }
                using var rk = Registry.LocalMachine.OpenSubKey(RunKey);
                o.Tray = rk?.GetValue(RunValue) is not null;
                return o;
            }
            catch (System.Xml.XmlException) { return null; }
        }

        /// <summary>The local PSQL engine process: w3dbsmgr (Workgroup), ntdbsmgr (Server), or "" (a workstation).</summary>
        public static string DetectEngine()
        {
            foreach (string name in new[] { "w3dbsmgr", "ntdbsmgr" })
            {
                var ps = Process.GetProcessesByName(name);
                foreach (var p in ps) p.Dispose();
                if (ps.Length > 0) return name;
            }
            return "";
        }

        // ---------------------------------------------------------------- install

        public static bool Install(InstallOptions o, Action<string> log)
        {
            log = Tee(log);
            log($"=== install {Version} into {o.Dir} ({DateTime.Now:yyyy-MM-dd HH:mm:ss}, user {Environment.UserName})");
            try
            {
                string self = Environment.ProcessPath!;
                string poker = Path.Combine(o.Dir, "pastel-gcpoker.exe"), tray = Path.Combine(o.Dir, "pastel-gcpoker-tray.exe");
                string logFile = Path.Combine(o.Dir, "pastel-gcpoker.log");

                StopEverything(log, uninstallTask: false);
                Directory.CreateDirectory(o.Dir);

                log("Writing pastel-gcpoker.exe");
                using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream(PokerResource)
                                ?? throw new InvalidOperationException("this build does not contain pastel-gcpoker.exe"))
                using (var fs = File.Create(poker)) rs.CopyTo(fs);

                if (!SamePath(self, tray)) { log("Writing pastel-gcpoker-tray.exe"); File.Copy(self, tray, overwrite: true); }
                else log("pastel-gcpoker-tray.exe is this program - kept");

                string engine = o.Engine.Length > 0 ? o.Engine : "w3dbsmgr";
                string args = $"-mode auto -interval {o.Interval} -busy {o.Busy} -linger {o.Linger} -threshold {o.Threshold} " +
                              $"-sample 1 -safety {o.Safety} -client Partner -engine {engine} -log \"{logFile}\"";
                log($"Registering scheduled task '{TaskName}': {poker} {args}");
                string xmlPath = Path.Combine(Path.GetTempPath(), "pastel-gcpoker-task.xml");
                File.WriteAllText(xmlPath, TaskXml(poker, args, o.Dir), Encoding.Unicode);
                int rc = Run("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F", out string outp);
                File.Delete(xmlPath);
                if (rc != 0) { log($"FAILED to create the task (schtasks {rc}): {outp.Trim()}"); return false; }
                rc = Run("schtasks.exe", $"/Run /TN \"{TaskName}\"", out outp);
                if (rc != 0) { log($"FAILED to start the task (schtasks {rc}): {outp.Trim()}"); return false; }

                using (var rk = Registry.LocalMachine.CreateSubKey(RunKey))
                {
                    if (o.Tray) { rk.SetValue(RunValue, $"\"{tray}\""); log("Tray icon: starts for every user at logon"); }
                    else if (rk.GetValue(RunValue) is not null) { rk.DeleteValue(RunValue); log("Tray icon: not started at logon"); }
                }

                long kb = new[] { poker, tray }.Where(File.Exists).Sum(f => new FileInfo(f).Length) / 1024;
                using (var uk = Registry.LocalMachine.CreateSubKey(UninstKey))
                {
                    uk.SetValue("DisplayName", "Pastel GC Poker");
                    uk.SetValue("DisplayVersion", Version);
                    uk.SetValue("Publisher", "Pastel GC Poker");
                    uk.SetValue("InstallLocation", o.Dir);
                    uk.SetValue("DisplayIcon", $"\"{tray}\",0");
                    uk.SetValue("UninstallString", $"\"{tray}\" -uninstall");
                    uk.SetValue("QuietUninstallString", $"\"{tray}\" -uninstall -quiet");
                    uk.SetValue("ModifyPath", $"\"{tray}\" -setup");
                    uk.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                    uk.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
                    uk.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
                log("Added to Apps & Features");

                log("Waiting for the poker to report in...");
                string statusFile = Path.Combine(o.Dir, "pastel-gcpoker.status");
                bool alive = false;
                for (int i = 0; i < 30 && !alive; i++)
                {
                    Thread.Sleep(500);
                    var st = PokerStatus.Read(statusFile);
                    alive = st is not null && (DateTime.Now - st.Time("updated")).TotalSeconds < 10;
                }
                if (!alive) { log($"WARNING: the task started but {statusFile} is not updating. Check {logFile}."); return false; }
                log("Poker is running and reporting status");

                if (o.Tray && o.StartTrayNow)
                {
                    // explorer.exe starts it at the desktop's (non-elevated) level, in this user's session.
                    try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{tray}\"") { UseShellExecute = false })?.Dispose(); log("Tray icon started for this user"); }
                    catch (System.ComponentModel.Win32Exception ex) { log($"Could not start the tray icon now ({ex.Message}); it starts at next logon"); }
                }
                log("=== install finished OK");
                return true;
            }
            catch (Exception ex)
            {
                log($"FAILED: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // ---------------------------------------------------------------- uninstall

        public static bool Uninstall(string dir, bool removeLog, Action<string> log)
        {
            log = Tee(log);
            log($"=== uninstall from {dir} ({DateTime.Now:yyyy-MM-dd HH:mm:ss}, user {Environment.UserName})");
            try
            {
                StopEverything(log, uninstallTask: true);
                using (var rk = Registry.LocalMachine.OpenSubKey(RunKey, writable: true))
                    if (rk?.GetValue(RunValue) is not null) { rk.DeleteValue(RunValue); log("Tray icon removed from logon"); }
                Registry.LocalMachine.DeleteSubKeyTree(UninstKey, throwOnMissingSubKey: false);
                log("Removed from Apps & Features");

                var files = new List<string> { "pastel-gcpoker.exe", "pastel-gcpoker.status", "pastel-gcpoker.status.tmp" };
                if (removeLog) files.AddRange(["pastel-gcpoker.log", "pastel-gcpoker.log.1"]);
                foreach (string f in files.Select(f => Path.Combine(dir, f)).Where(File.Exists))
                {
                    try { File.Delete(f); log($"Deleted {f}"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"Could not delete {f}: {ex.Message}"); }
                }
                if (!removeLog) log($"Kept the log in {dir}");

                string tray = Path.Combine(dir, "pastel-gcpoker-tray.exe");
                if (SamePath(Environment.ProcessPath!, tray))
                {
                    // can't delete the running exe: a hidden cmd does it once this process has exited
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & del /f /q \"{tray}\" & rd \"{dir}\"")
                    { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
                    log($"{tray} is deleted when this window closes");
                }
                else
                {
                    if (File.Exists(tray)) { File.Delete(tray); log($"Deleted {tray}"); }
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) { Directory.Delete(dir); log($"Removed {dir}"); }
                }
                log("=== uninstall finished OK");
                return true;
            }
            catch (Exception ex)
            {
                log($"FAILED: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // ---------------------------------------------------------------- helpers

        static void StopEverything(Action<string> log, bool uninstallTask)
        {
            if (TaskExists())
            {
                Run("schtasks.exe", $"/End /TN \"{TaskName}\"", out _);
                if (uninstallTask) { Run("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F", out _); log($"Scheduled task '{TaskName}' removed"); }
                else log($"Stopped scheduled task '{TaskName}'");
            }
            int me = Environment.ProcessId, killed = 0;
            foreach (string name in new[] { "pastel-gcpoker", "pastel-gcpoker-tray" })
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                    {
                        if (p.Id == me) continue;
                        try { p.Kill(); p.WaitForExit(5000); killed++; }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
            if (killed > 0) log($"Stopped {killed} running poker / tray process(es) (other users' tray icons return at their next logon)");
            Run("logman.exe", "stop PastelGcPoker -ets", out _);   // the poker's ETW session, if a kill left it behind
        }

        static string TaskXml(string exe, string args, string dir) => $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Forces a .NET GC in Pastel Partner.exe while it is busy (and when the PSQL engine grows), freeing the ODBC statements Pastel abandons. Installed by PastelGcPokerSetup {Version}.</Description>
              </RegistrationInfo>
              <Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>{SecurityElement.Escape(args)}</Arguments>
                  <WorkingDirectory>{SecurityElement.Escape(dir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        public static int Run(string exe, string args, out string output)
        {
            var psi = new ProcessStartInfo(exe, args)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            output = p.StandardOutput.ReadToEnd() + err.Result;
            p.WaitForExit();
            return p.ExitCode;
        }

        static Action<string> Tee(Action<string> log) => line =>
        {
            try { File.AppendAllText(SetupLog, line + Environment.NewLine); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            log(line);
        };

        // ---------------------------------------------------------------- entry point for setup modes

        public static int Run(string[] args, bool uninstall, bool quietInstall, bool quiet)
        {
            if (!IsAdmin()) return RelaunchElevated(args);

            string? Arg(string name) { int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            bool Has(string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

            if (quiet && (quietInstall || uninstall))
            {
                if (uninstall) return Uninstall(InstalledDir() ?? DefaultDir, Has("-removelog"), _ => { }) ? 0 : 1;
                var o = CurrentSettings() ?? new InstallOptions();
                o.Engine = DetectEngine() is { Length: > 0 } e ? e : o.Engine;
                if (Arg("-dir") is { } d) o.Dir = d;
                if (Has("-notray")) o.Tray = false;
                if (int.TryParse(Arg("-interval"), out int iv)) o.Interval = Math.Max(1, iv);
                o.StartTrayNow = o.Tray;
                return Install(o, _ => { }) ? 0 : 1;
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new SetupWizard(uninstall));
            return 0;
        }
    }

    // ==================================================================== the wizard

    sealed class SetupWizard : Form
    {
        readonly InstallOptions opt;
        readonly string? installedDir;
        readonly Label title, subtitle;
        readonly Button back, next, cancel;
        readonly Panel pWelcome, pOptions, pReady, pProgress, pFinish;
        readonly RadioButton rbInstall, rbRemove;
        readonly TextBox tbDir, tbSummary, tbLog;
        readonly CheckBox cbTray, cbTrayNow, cbRemoveLog;
        readonly NumericUpDown nInterval, nBusy, nLinger, nThreshold, nSafety;
        readonly Label lblFinish;
        Panel current;
        bool working, succeeded;

        bool Removing => rbRemove.Checked;

        public SetupWizard(bool startWithRemove)
        {
            installedDir = Installer.InstalledDir();
            opt = (installedDir is not null ? Installer.CurrentSettings() : null) ?? new InstallOptions();
            string engine = Installer.DetectEngine();
            if (engine.Length > 0) opt.Engine = engine;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Pastel GC Poker Setup";
            ClientSize = new Size(620, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = TrayContext.MakeIcon(TrayContext.Running, size: 32);
            Font = new Font("Segoe UI", 9f);

            // header band
            var header = new Panel { Dock = DockStyle.Top, Height = 66, BackColor = Color.White };
            var logo = new PictureBox { Image = TrayContext.MakeIcon(TrayContext.Running, size: 48).ToBitmap(), SizeMode = PictureBoxSizeMode.CenterImage, Bounds = new Rectangle(556, 9, 48, 48) };
            title = new Label { Font = new Font("Segoe UI", 11f, FontStyle.Bold), Bounds = new Rectangle(16, 10, 530, 22) };
            subtitle = new Label { Bounds = new Rectangle(30, 34, 516, 26), ForeColor = Color.FromArgb(70, 70, 70) };
            header.Controls.AddRange([title, subtitle, logo]);
            var rule1 = new Label { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(200, 200, 200) };

            // buttons
            var footer = new Panel { Dock = DockStyle.Bottom, Height = 50 };
            var rule2 = new Label { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(200, 200, 200) };
            back = new Button { Text = "< &Back", Bounds = new Rectangle(352, 12, 80, 26) };
            next = new Button { Text = "&Next >", Bounds = new Rectangle(434, 12, 80, 26) };
            cancel = new Button { Text = "Cancel", Bounds = new Rectangle(526, 12, 80, 26) };
            back.Click += (_, _) => GoBack();
            next.Click += (_, _) => GoNext();
            cancel.Click += (_, _) => Close();
            footer.Controls.AddRange([rule2, back, next, cancel]);
            AcceptButton = next;

            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 14, 24, 8) };

            // ---- welcome
            pWelcome = Page();
            var welcome = new Label
            {
                Bounds = new Rectangle(0, 0, 570, 170),
                Text = "Pastel GC Poker stops large recurring-invoice runs from failing with \"insufficient memory for " +
                       "statement processing\".\r\n\r\n" +
                       "Pastel never releases the database statements it uses while it creates invoices, so a big run " +
                       "fills up the database server's memory after about 700 contracts. Pastel GC Poker prompts Pastel to " +
                       "clean up once a second while it is busy. It does not change any data or any Pastel files.\r\n\r\n" +
                       "Install it on every PC that runs Pastel (a server that only holds the database doesn't need it). " +
                       "It also adds a tray icon that shows whether it is running.",
            };
            rbInstall = new RadioButton { Text = "&Update / repair (keeps the current settings)", Bounds = new Rectangle(4, 206, 520, 24), Checked = true };
            rbRemove = new RadioButton { Text = "&Remove Pastel GC Poker from this computer", Bounds = new Rectangle(4, 232, 520, 24) };
            var installedInfo = new Label { Bounds = new Rectangle(0, 178, 570, 22), Font = new Font(Font, FontStyle.Bold) };
            if (installedDir is not null)
                installedInfo.Text = $"Already installed in {installedDir}" + (Installer.InstalledVersion() is { } v ? $" (version {v})." : ".") +
                                     $"  This setup is version {Installer.Version}.";
            else { rbInstall.Visible = rbRemove.Visible = false; }
            if (startWithRemove && installedDir is not null) rbRemove.Checked = true;
            pWelcome.Controls.AddRange([welcome, installedInfo, rbInstall, rbRemove]);

            // ---- options
            pOptions = Page();
            tbDir = new TextBox { Text = installedDir ?? opt.Dir, Bounds = new Rectangle(0, 22, 470, 24) };
            var browse = new Button { Text = "B&rowse...", Bounds = new Rectangle(478, 21, 90, 26) };
            browse.Click += (_, _) =>
            {
                using var fb = new FolderBrowserDialog { SelectedPath = tbDir.Text, Description = "Install folder", UseDescriptionForTitle = true };
                if (fb.ShowDialog(this) == DialogResult.OK) tbDir.Text = fb.SelectedPath;
            };
            var engineInfo = new Label
            {
                Bounds = new Rectangle(0, 54, 570, 36),
                Text = engine.Length > 0
                    ? $"This computer runs the database engine ({engine}): Pastel is poked while it is busy, and the engine is watched as a safety net."
                    : "No database engine on this computer (a workstation): Pastel is poked while it is busy.",
            };
            cbTray = new CheckBox { Text = "Show the &tray icon for every user (starts at logon)", Bounds = new Rectangle(4, 94, 560, 22), Checked = opt.Tray };
            cbTrayNow = new CheckBox { Text = "&Start the tray icon for me now", Bounds = new Rectangle(24, 118, 540, 22), Checked = true };
            cbTray.CheckedChanged += (_, _) => cbTrayNow.Enabled = cbTray.Checked;
            var adv = new GroupBox { Text = "Advanced - the defaults are the tested settings", Bounds = new Rectangle(0, 150, 570, 122) };
            nInterval = Num(1, 60, opt.Interval); nBusy = Num(0, 2000, opt.Busy); nLinger = Num(1, 600, opt.Linger);
            nThreshold = Num(8, 2048, opt.Threshold); nSafety = Num(0, 3600, opt.Safety);
            AddRow(adv, 0, 0, "Poke every (s):", nInterval); AddRow(adv, 0, 1, "Busy = CPU in a second (ms):", nBusy);
            AddRow(adv, 0, 2, "Stay busy after (s):", nLinger);
            AddRow(adv, 1, 0, "Engine growth trigger (MB):", nThreshold); AddRow(adv, 1, 1, "Engine safety poke (s):", nSafety);
            var reset = new Button { Text = "Defaults", Bounds = new Rectangle(470, 86, 88, 26) };
            reset.Click += (_, _) => { nInterval.Value = 1; nBusy.Value = 30; nLinger.Value = 15; nThreshold.Value = 64; nSafety.Value = 300; };
            adv.Controls.Add(reset);
            pOptions.Controls.AddRange([new Label { Text = "Install &folder:", Bounds = new Rectangle(0, 2, 300, 18) }, tbDir, browse, engineInfo, cbTray, cbTrayNow, adv]);

            // ---- ready
            pReady = Page();
            tbSummary = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Bounds = new Rectangle(0, 0, 570, 226), BackColor = SystemColors.Window };
            cbRemoveLog = new CheckBox { Text = "Also delete the &log file", Bounds = new Rectangle(4, 236, 400, 22) };
            cbRemoveLog.CheckedChanged += (_, _) => FillSummary();
            pReady.Controls.AddRange([tbSummary, cbRemoveLog]);

            // ---- progress
            pProgress = Page();
            var bar = new ProgressBar { Style = ProgressBarStyle.Marquee, Bounds = new Rectangle(0, 0, 570, 18) };
            tbLog = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Bounds = new Rectangle(0, 28, 570, 240), BackColor = SystemColors.Window, Font = new Font("Consolas", 8.5f) };
            pProgress.Controls.AddRange([bar, tbLog]);

            // ---- finish
            pFinish = Page();
            lblFinish = new Label { Bounds = new Rectangle(0, 0, 570, 270) };
            pFinish.Controls.Add(lblFinish);

            body.Controls.AddRange([pWelcome, pOptions, pReady, pProgress, pFinish]);
            Controls.Add(body);
            Controls.Add(rule1);
            Controls.Add(header);
            Controls.Add(footer);
            ResumeLayout(true);

            current = pWelcome;
            Show(startWithRemove && installedDir is not null ? pReady : pWelcome);
            FormClosing += (_, e) => { if (working) e.Cancel = true; };
        }

        static Panel Page() => new() { Dock = DockStyle.Fill, Visible = false };
        static NumericUpDown Num(int min, int max, int v) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(v, min, max), Width = 70 };
        static void AddRow(GroupBox g, int col, int row, string label, NumericUpDown n)
        {
            int x = 12 + col * 280, y = 24 + row * 30;
            g.Controls.Add(new Label { Text = label, Bounds = new Rectangle(x, y + 3, 180, 20) });
            n.Location = new Point(x + 184, y);
            g.Controls.Add(n);
        }

        void Show(Panel p)
        {
            current.Visible = false; current = p; p.Visible = true;
            back.Enabled = p == pOptions || p == pReady;
            next.Enabled = true; cancel.Enabled = true;
            next.Text = "&Next >";
            if (p == pWelcome)
            {
                title.Text = installedDir is null ? "Install Pastel GC Poker" : "Pastel GC Poker is already installed";
                subtitle.Text = "Keeps large recurring-invoice runs from running out of database memory.";
            }
            else if (p == pOptions) { title.Text = "Options"; subtitle.Text = "Where to install it, and whether to show the tray icon."; }
            else if (p == pReady)
            {
                title.Text = Removing ? "Ready to remove" : "Ready to install";
                subtitle.Text = "Check what will happen, then click " + (Removing ? "Remove." : "Install.");
                next.Text = Removing ? "&Remove" : "&Install";
                cbRemoveLog.Visible = Removing;
                FillSummary();
            }
            else if (p == pProgress)
            {
                title.Text = Removing ? "Removing" : "Installing";
                subtitle.Text = "Please wait.";
                back.Enabled = next.Enabled = cancel.Enabled = false;
            }
            else if (p == pFinish)
            {
                title.Text = succeeded ? (Removing ? "Removed" : "Installed") : "Something went wrong";
                subtitle.Text = succeeded ? "" : "See the details below.";
                next.Text = "&Finish"; cancel.Enabled = false;
            }
            next.Focus();
        }

        void GoBack()
        {
            if (current == pOptions) Show(pWelcome);
            else if (current == pReady) Show(Removing ? pWelcome : pOptions);
        }

        void GoNext()
        {
            if (current == pWelcome) Show(Removing ? pReady : pOptions);
            else if (current == pOptions)
            {
                string dir = tbDir.Text.Trim();
                if (dir.Length == 0 || !Path.IsPathFullyQualified(dir))
                { MessageBox.Show(this, "Enter a full folder path, for example C:\\PastelGcPoker.", Text); return; }
                Show(pReady);
            }
            else if (current == pReady) Start();
            else if (current == pFinish) Close();
        }

        InstallOptions Gather()
        {
            opt.Dir = tbDir.Text.Trim();
            opt.Tray = cbTray.Checked; opt.StartTrayNow = cbTray.Checked && cbTrayNow.Checked;
            opt.Interval = (int)nInterval.Value; opt.Busy = (int)nBusy.Value; opt.Linger = (int)nLinger.Value;
            opt.Threshold = (int)nThreshold.Value; opt.Safety = (int)nSafety.Value;
            opt.RemoveLog = cbRemoveLog.Checked;
            return opt;
        }

        void FillSummary()
        {
            var o = Gather();
            var sb = new StringBuilder();
            if (Removing)
            {
                string dir = installedDir ?? o.Dir;
                sb.AppendLine("Setup will:");
                sb.AppendLine($"  - stop Pastel GC Poker and remove the scheduled task '{Installer.TaskName}'");
                sb.AppendLine("  - close the tray icon for all users and stop it starting at logon");
                sb.AppendLine("  - remove the Apps & Features entry");
                sb.AppendLine($"  - delete the program files in {dir}" + (o.RemoveLog ? ", including the log" : " (the log is kept)"));
                sb.AppendLine();
                sb.AppendLine("Without it, a large recurring-invoice run can fail again with 'insufficient memory for statement processing'.");
            }
            else
            {
                sb.AppendLine("Setup will:");
                sb.AppendLine($"  - install into {o.Dir}");
                sb.AppendLine($"  - run it as the scheduled task '{Installer.TaskName}' (SYSTEM, at startup, restarts if it stops), and start it now");
                sb.AppendLine($"  - poke Pastel every {o.Interval} s while it is busy (CPU >= {o.Busy} ms, stays busy {o.Linger} s)");
                sb.AppendLine(Installer.DetectEngine().Length > 0
                    ? $"  - watch the database engine ({o.Engine}): extra poke at +{o.Threshold} MB, safety poke every {o.Safety} s"
                    : "  - (no database engine here - nothing extra to watch)");
                sb.AppendLine(o.Tray ? "  - show the tray icon for every user at logon" + (o.StartTrayNow ? ", and start it for you now" : "")
                                     : "  - no tray icon");
                sb.AppendLine("  - add 'Pastel GC Poker' to Apps & Features (change or remove it from there)");
                if (installedDir is not null) { sb.AppendLine(); sb.AppendLine($"The current installation in {installedDir} is stopped and replaced."); }
                sb.AppendLine();
                sb.AppendLine("Pastel can stay open; it is not changed.");
            }
            tbSummary.Text = sb.ToString();
        }

        void Start()
        {
            var o = Gather();
            bool removing = Removing;
            string dir = installedDir ?? o.Dir;
            Show(pProgress);
            working = true;
            void Log(string line) => BeginInvoke(() => tbLog.AppendText(line + "\r\n"));
            Task.Run(() => removing ? Installer.Uninstall(dir, o.RemoveLog, Log) : Installer.Install(o, Log))
                .ContinueWith(t => BeginInvoke(() =>
                {
                    working = false;
                    succeeded = t.Status == TaskStatus.RanToCompletion && t.Result;
                    lblFinish.Text = succeeded
                        ? (removing
                            ? "Pastel GC Poker has been removed from this computer."
                            : "Pastel GC Poker is installed and running.\r\n\r\n" +
                              (o.Tray ? "Look for the bin icon next to the clock: green = running, blue with the lid popping = " +
                                        "helping a busy Pastel, amber = a problem, red = stopped. Right-click it for details.\r\n\r\n" : "") +
                              "It starts automatically with Windows. To change settings or remove it, use Apps & Features.")
                        : $"Setup did not finish.\r\n\r\n{LastLines(tbLog.Text, 6)}\r\n\r\nFull log: {Installer.SetupLog}";
                    Show(pFinish);
                }));
        }

        static string LastLines(string s, int n) => string.Join("\r\n", s.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).TakeLast(n));

        /// <summary>Render every page to PNGs (no actions taken) - for checking the layout.</summary>
        public void Screenshots(string dir)
        {
            Directory.CreateDirectory(dir);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-4000, -4000);   // shown (so every control has a handle) but off-screen
            ShowInTaskbar = false;
            base.Show();
            Application.DoEvents();
            foreach (var (p, remove, name) in new[] { (pWelcome, false, "1-welcome"), (pOptions, false, "2-options"), (pReady, false, "3-ready"),
                                                      (pReady, true, "4-ready-remove"), (pProgress, false, "5-progress"), (pFinish, false, "6-finish") })
            {
                rbRemove.Checked = remove; rbInstall.Checked = !remove;
                if (p == pProgress) tbLog.Text = $"=== install {Installer.Version} into C:\\PastelGcPoker\r\nStopped scheduled task 'Pastel GC Poker'\r\nWriting pastel-gcpoker.exe\r\n...";
                if (p == pFinish) { succeeded = true; lblFinish.Text = "Pastel GC Poker is installed and running.\r\n\r\n(example)"; }
                Show(p);
                Application.DoEvents();
                using var bmp = new Bitmap(Width, Height);
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(Path.Combine(dir, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }
}
