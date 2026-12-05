// pastel-gcpoker (.NET 10) - keep Pastel's abandoned ODBC statement handles from piling up inside the PSQL engine.
//
// Background: Pastel never Disposes its OdbcCommand objects, so every
// statement keeps engine-side memory alive until .NET's garbage collector finalises it. During
// Scheduled Invoices that is ~3 MB of engine memory per contract and the 32-bit engine dies at ~720.
//
// The fix is to induce a full GC in Partner.exe by enabling the .NET runtime ETW provider with keyword
// GCHeapCollect (0x800000) - PerfView's "Force GC". Finalizers then free the statement handles. ETW only
// reaches processes on the same machine, so this must run wherever Partner.exe runs. Two triggers:
//
//   client trigger  (the primary fix) poke each Partner.exe every -interval s (default 1) while it is active:
//                   it used CPU (>= -busy ms in one sample, default 30 - idle Pastel ticks 16 ms now and then)
//                   An idle Pastel is never poked. Needs no engine, so the same build works on workstations.
//   engine trigger  the PSQL engine runs on this machine: poke when its private bytes climb -threshold MB
//                   above their recent floor (or -safety seconds pass with some growth). Backs off 60 s after
//                   two pokes in a row free nothing. A safety net only - see below.
//
//   WHY PROACTIVE (2026-12-04 crash): during staging the abandoned statements cost the engine almost nothing,
//   so engine memory stays flat and an engine-growth trigger never fires. When staging ends, the cost of every
//   still-open statement lands at once (+2.1 GB in 53 s for ~720 contracts), and GCs forced during that burst
//   free nothing - cleanup has to wait for the same busy connection. So statements must be collected as they
//   are abandoned, during staging. Poking every 1 s while Pastel works is what kept the engine flat for 4,806
//   contracts on 2026-12-04. A reactive 30 s / engine-growth design crashed at contract ~719.
//
//   -mode auto      (default) both: client trigger always, engine trigger when the engine is local.
//   -mode engine    engine trigger only (original behaviour; idles if the engine is not on this machine).
//   -mode client    client trigger only.
//
// The ETW enable is PID-filtered to Partner.exe, 8 PIDs per enable (ETW limit), so any number of Pastel
// sessions is covered. -allprocs disables the filter. Nothing else is touched.
//
// Build: ..\build-pastel-gcpoker.ps1 -> pastel-gcpoker\publish\pastel-gcpoker.exe. Install: ..\pastel-gcpoker-setup\PastelGcPokerSetup.exe
// (built by ..\build-pastel-gcpoker-tray.ps1, which embeds this exe).
//   pastel-gcpoker.exe                         run (defaults below), log to pastel-gcpoker.log next to the exe
//   pastel-gcpoker.exe -once [-pid N]          one poke now (default: all Partner.exe), then exit
//   pastel-gcpoker.exe -mode auto|engine|client -interval 1 -busy 30 -linger 15
//   pastel-gcpoker.exe -threshold 64 -sample 1 -safety 300 -engine w3dbsmgr -client Partner -log path
//   pastel-gcpoker.exe -allprocs               poke every .NET process (no PID filter)
//   pastel-gcpoker.exe -status path | -nostatus  status file for the tray icon (default pastel-gcpoker.status next to the exe)
//
// Tray icon: pastel-gcpoker-tray\ (separate .NET Framework 4.8 WinForms exe, per user at logon). This process runs as
// SYSTEM in session 0 and cannot show UI, so it only writes the status file; the tray reads it and stops/starts the task.
using System.Diagnostics;
using System.Runtime.InteropServices;
using PastelGcPoker;

Options opt;
try { opt = Options.Parse(args); }
catch (Exception ex) when (ex is ArgumentException or FormatException) { Console.WriteLine($"{ex.Message} - see header of Program.cs"); return 2; }

var log = new Logger(opt.LogPath);

if (opt.Once)
{
    int[]? pids = opt.OnePid != 0 ? [opt.OnePid] : opt.AllProcs ? null : Probe.ClientPids(opt.Client);
    if (!opt.AllProcs && pids is { Length: 0 }) { log.Write($"once: no {opt.Client} process"); return 1; }
    long before = Probe.EngineMB(opt.Engine);
    if (Etw.Poke(pids) is { } err) { log.Write($"once: {err}"); return 1; }
    Thread.Sleep(1500);
    long after = Probe.EngineMB(opt.Engine);
    string who = pids is null ? "all .NET processes" : "pid " + string.Join(",", pids);
    log.Write(before < 0 ? $"once: poked {who} (no local engine)" : $"once: poked {who}; engine {before} -> {after} MB (freed {before - after})");
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();
var ct = cts.Token;

bool useEngine = opt.Mode != Mode.Client, useClient = opt.Mode != Mode.Engine;
log.Write($"start: mode {opt.Mode.ToString().ToLowerInvariant()}, " +
          (useClient ? $"client trigger every {opt.IntervalSec}s while active (>= {opt.BusyMs} ms CPU within {opt.LingerSec}s), " : "") +
          (useEngine ? $"engine {opt.Engine} threshold {opt.ThresholdMB} MB safety {opt.SafetySec}s, " : "") +
          $"sample {opt.SampleSec}s, client {opt.Client}, pid filter {(opt.AllProcs ? "OFF" : "ON")}, runtime {Environment.Version}");

long floor = -1, pokes = 0, enginePokes = 0, clientPokes = 0, freedTotal = 0;
var lastEnginePoke = DateTime.MinValue; var engineHoldUntil = DateTime.MinValue; int uselessInARow = 0;
var lastBeat = DateTime.Now; var lastSummary = DateTime.Now; long clientPokesAtSummary = 0;
bool clientWasUp = false; bool? engineWasUp = null;
var st = new Dictionary<int, Session>();   // per Partner.exe: CPU sample, last activity, last poke
var started = DateTime.Now; var lastPokeAt = DateTime.MinValue; string lastError = ""; var lastErrorAt = DateTime.MinValue;
long enginePeak = -1; var pokeTimes = new Queue<DateTime>();   // pokes in the last minute, for the tray
var status = new StatusFile(opt.StatusPath);

// Status for pastel-gcpoker-tray.exe: key=value lines, rewritten each loop (atomic replace). Readable by Users.
void WriteStatus(int[] pids, long eng)
{
    if (!status.Enabled) return;
    var now = DateTime.Now;
    while (pokeTimes.Count > 0 && (now - pokeTimes.Peek()).TotalSeconds > 60) pokeTimes.Dequeue();
    static string T(DateTime d) => d == DateTime.MinValue ? "" : d.ToString("yyyy-MM-dd HH:mm:ss");
    var sb = new System.Text.StringBuilder();
    void Kv(string k, object v) => sb.Append(k).Append('=').Append(v).Append("\r\n");
    Kv("version", 1); Kv("updated", T(now)); Kv("pid", Environment.ProcessId); Kv("started", T(started));
    Kv("mode", opt.Mode.ToString().ToLowerInvariant()); Kv("interval", opt.IntervalSec); Kv("client", opt.Client); Kv("engine", opt.Engine);
    Kv("clients", pids.Length); Kv("active", st.Values.Count(s => s.Active));
    Kv("pokes", pokes); Kv("clientPokes", clientPokes); Kv("enginePokes", enginePokes); Kv("pokesLastMinute", pokeTimes.Count);
    Kv("lastPoke", T(lastPokeAt)); Kv("freedMB", freedTotal);
    Kv("engineMB", eng); Kv("engineFloorMB", floor); Kv("enginePeakMB", enginePeak);
    Kv("enginePausedUntil", engineHoldUntil > now ? T(engineHoldUntil) : "");
    Kv("lastError", lastError.Replace("\r", " ").Replace("\n", " ")); Kv("lastErrorAt", T(lastErrorAt));
    foreach (int p in pids)
        if (st.TryGetValue(p, out var s))
            Kv("session", $"{p};{(s.Active ? 1 : 0)};{s.TotalPokes};{Probe.PrivateMB(p)};{(s.Active ? T(s.Since) : "")}");
    status.Write(sb.ToString());
}
void NotePoke(string? err)
{
    lastPokeAt = DateTime.Now; pokeTimes.Enqueue(lastPokeAt);
    if (err is not null) { lastError = err; lastErrorAt = lastPokeAt; }
}

try
{
    while (!ct.IsCancellationRequested)
    {
        var now = DateTime.Now;
        int[] pids = Probe.ClientPids(opt.Client);
        if (pids.Length == 0)
        {
            if (clientWasUp) { log.Write($"{opt.Client} closed; idle (session: {pokes} pokes - client {clientPokes}, engine {enginePokes}; {freedTotal} MB engine memory freed by engine pokes)"); clientWasUp = false; }
            floor = -1; st.Clear(); uselessInARow = 0;
            long idleEng = useEngine ? Probe.EngineMB(opt.Engine) : -1;
            if (idleEng > enginePeak) enginePeak = idleEng;
            WriteStatus(pids, idleEng);
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            continue;
        }
        long eng = useEngine ? Probe.EngineMB(opt.Engine) : -1;
        if (eng > enginePeak) enginePeak = eng;
        if (!clientWasUp)
        {
            log.Write($"{opt.Client} running (pid {string.Join(",", pids)}); " + (eng >= 0 ? $"engine {eng} MB" : useEngine ? $"no local {opt.Engine}" : "engine not watched"));
            clientWasUp = true; lastSummary = now; clientPokesAtSummary = clientPokes;
        }
        if (useEngine && engineWasUp != (eng >= 0))
        {
            if (engineWasUp is not null || eng < 0)
                log.Write(eng >= 0 ? $"engine {opt.Engine} found ({eng} MB) - engine trigger active"
                                   : $"no local {opt.Engine} - engine trigger idle" + (useClient ? ", client trigger covers it" : "; nothing will be poked (use -mode auto or client)"));
            engineWasUp = eng >= 0;
        }

        // ---- activity: did each Partner use CPU since the last sample? ----
        foreach (int p in st.Keys.Except(pids).ToList()) st.Remove(p);   // forget exited sessions
        foreach (int p in pids)
        {
            if (Probe.Cpu(p) is not { } cpu) continue;
            if (!st.TryGetValue(p, out var s)) { st[p] = new Session { Cpu = cpu }; continue; }
            if ((cpu - s.Cpu).TotalMilliseconds >= opt.BusyMs) s.LastActive = now;
            s.Cpu = cpu;
            bool active = (now - s.LastActive).TotalSeconds <= opt.LingerSec;
            if (useClient && active && !s.Active) { s.Active = true; s.Pokes = 0; s.Since = now; s.PrivAtStart = Probe.PrivateMB(p); log.Write($"pid {p} active - poking every {opt.IntervalSec}s; private {s.PrivAtStart} MB" + (eng >= 0 ? $", engine {eng} MB" : "")); }
            else if (s.Active && !active) { s.Active = false; log.Write($"pid {p} idle - {s.Pokes} pokes over {(now - s.Since).TotalSeconds:0}s; private {s.PrivAtStart} -> {Probe.PrivateMB(p)} MB" + (eng >= 0 ? $", engine {eng} MB" : "")); }
        }

        // ---- client trigger: proactive, every interval while active ----
        if (useClient)
        {
            int[] due = [.. pids.Where(p => st.TryGetValue(p, out var s) && s.Active && (now - s.LastPoke).TotalSeconds >= opt.IntervalSec - 0.1)];
            if (due.Length > 0)
            {
                string? err = Etw.Poke(opt.AllProcs ? null : due);
                pokes++; clientPokes++; NotePoke(err);
                if (err is not null) log.Write($"poke FAILED: {err}");
                var after = DateTime.Now;
                foreach (int p in due)
                {
                    var s = st[p]; s.LastPoke = after; s.Pokes++; s.TotalPokes++;
                    if (Probe.Cpu(p) is { } c) s.Cpu = c;   // the GC's own CPU must not count as activity
                }
            }
            if ((now - lastSummary).TotalSeconds >= 60)
            {
                if (clientPokes > clientPokesAtSummary)
                    log.Write($"client: {clientPokes - clientPokesAtSummary} pokes in the last minute; " +
                              string.Join("; ", pids.Select(p => $"pid {p} private {Probe.PrivateMB(p)} MB")) + (eng >= 0 ? $"; engine {eng} MB" : ""));
                lastSummary = now; clientPokesAtSummary = clientPokes;
            }
        }

        // ---- engine trigger: safety net, with back-off ----
        if (eng >= 0)
        {
            if (floor < 0 || eng < floor) { floor = eng; uselessInARow = 0; }
            string? reason = null;
            if (now >= engineHoldUntil)
            {
                if (eng - floor >= opt.ThresholdMB) reason = $"engine +{eng - floor} MB over floor {floor}";
                else if (opt.SafetySec > 0 && (now - lastEnginePoke).TotalSeconds >= opt.SafetySec && eng - floor >= 8)
                    reason = $"safety ({opt.SafetySec}s), +{eng - floor} MB";
            }
            if (reason is not null)
            {
                string? err = Etw.Poke(opt.AllProcs ? null : pids);
                lastEnginePoke = DateTime.Now; pokes++; enginePokes++; NotePoke(err);
                if (err is not null) log.Write($"poke FAILED: {err}");
                else
                {
                    // Finalizers free handles within a second or so while the client may still be adding
                    // statements - so take the LOWEST reading in the next 1.5 s, not the last.
                    long low = eng;
                    for (int i = 0; i < 6; i++)
                    {
                        Thread.Sleep(250);
                        long v = Probe.EngineMB(opt.Engine);
                        if (v >= 0 && v < low) low = v;
                    }
                    long freed = eng - low; freedTotal += freed;
                    uselessInARow = freed < 16 ? uselessInARow + 1 : 0;
                    bool hold = uselessInARow >= 2;
                    if (hold) engineHoldUntil = DateTime.Now.AddSeconds(60);
                    log.Write($"poke #{pokes} (engine): {reason}; engine {eng} -> low {low} MB, freed {freed} MB" +
                              (freed < 16 ? " (nothing to free - growth is not abandoned statements)" : "") +
                              (hold ? "; engine trigger paused 60s" : ""));
                    floor = low;   // new baseline: what a full GC cannot free is not ours
                }
                var after = DateTime.Now;
                foreach (int p in pids) if (st.TryGetValue(p, out var s)) { s.LastPoke = after; if (Probe.Cpu(p) is { } c) s.Cpu = c; }
            }
        }
        else floor = -1;

        if ((DateTime.Now - lastBeat).TotalMinutes >= 10)
        {
            log.Write($"heartbeat: {pids.Length} {opt.Client} ({st.Values.Count(s => s.Active)} active), " + (eng >= 0 ? $"engine {eng} MB floor {floor}, " : "") +
                      $"pokes {pokes} (client {clientPokes}, engine {enginePokes}), engine pokes freed {freedTotal} MB");
            lastBeat = DateTime.Now;
        }
        WriteStatus(pids, eng);
        ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(opt.SampleSec));
    }
}
finally
{
    status.Delete();   // a clean stop removes it; the tray also checks the process and the timestamp
    Etw.StopSession();
    log.Write($"stop: {pokes} pokes (client {clientPokes}, engine {enginePokes}), {freedTotal} MB engine memory freed by engine pokes");
}
return 0;

sealed class Session
{
    public TimeSpan Cpu;
    public DateTime LastActive = DateTime.MinValue, LastPoke = DateTime.MinValue, Since;
    public bool Active;
    public long Pokes, PrivAtStart, TotalPokes;
}

namespace PastelGcPoker
{
    enum Mode { Auto, Engine, Client }

    sealed record Options(int ThresholdMB, int SampleSec, int SafetySec, int OnePid, string Engine, string Client,
                          string? LogPath, bool Once, bool AllProcs, Mode Mode, int IntervalSec, int BusyMs, int LingerSec,
                          string? StatusPath)
    {
        public static Options Parse(string[] args)
        {
            var o = new Options(64, 1, 300, 0, "w3dbsmgr", "Partner", Path.Combine(AppContext.BaseDirectory, "pastel-gcpoker.log"),
                                false, false, Mode.Auto, 1, 30, 15, Path.Combine(AppContext.BaseDirectory, "pastel-gcpoker.status"));
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                o = args[i].ToLowerInvariant() switch
                {
                    "-threshold" => o with { ThresholdMB = int.Parse(Next()) },
                    "-sample" => o with { SampleSec = Math.Max(1, int.Parse(Next())) },
                    "-safety" => o with { SafetySec = int.Parse(Next()) },
                    "-engine" => o with { Engine = Next() },
                    "-client" => o with { Client = Next() },
                    "-log" => o with { LogPath = Next() },
                    "-nolog" => o with { LogPath = null },
                    "-status" => o with { StatusPath = Next() },
                    "-nostatus" => o with { StatusPath = null },
                    "-once" => o with { Once = true },
                    "-pid" => o with { OnePid = int.Parse(Next()) },
                    "-allprocs" => o with { AllProcs = true },
                    "-mode" => o with { Mode = Next().ToLowerInvariant() switch
                        {
                            "auto" => Mode.Auto, "engine" => Mode.Engine, "client" => Mode.Client,
                            var m => throw new ArgumentException($"-mode must be auto, engine or client (got {m})"),
                        } },
                    "-interval" => o with { IntervalSec = Math.Max(1, int.Parse(Next())) },
                    "-busy" => o with { BusyMs = Math.Max(0, int.Parse(Next())) },
                    "-linger" => o with { LingerSec = Math.Max(1, int.Parse(Next())) },
                    _ => throw new ArgumentException($"unknown argument {args[i]}"),
                };
            }
            return o;
        }
    }

    sealed class Logger(string? path)
    {
        const long MaxBytes = 10 * 1024 * 1024;   // keep one 10 MB generation
        public void Write(string msg)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}";
            Console.WriteLine(line);
            if (path is null) return;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // pastel-gcpoker.status: read by pastel-gcpoker-tray.exe. Written to a temp file and swapped in, so a reader
    // never sees half a file. Failures are ignored (a reader holding it open just delays the next update).
    sealed class StatusFile(string? path)
    {
        public bool Enabled => path is not null;
        public void Write(string text)
        {
            if (path is null) return;
            try { File.WriteAllText(path + ".tmp", text); File.Move(path + ".tmp", path, overwrite: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        public void Delete()
        {
            if (path is null) return;
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static class Probe
    {
        public static long EngineMB(string engine)
        {
            Process[] ps = Process.GetProcessesByName(engine);
            try { return ps.Length == 0 ? -1 : ps[0].PrivateMemorySize64 / (1024 * 1024); }
            catch (InvalidOperationException) { return -1; }   // exited between enumerate and read
            finally { foreach (var p in ps) p.Dispose(); }
        }

        public static int[] ClientPids(string client)
        {
            Process[] ps = Process.GetProcessesByName(client);
            try { return [.. ps.Select(p => p.Id)]; }
            finally { foreach (var p in ps) p.Dispose(); }
        }

        public static TimeSpan? Cpu(int pid)
        {
            try { using var p = Process.GetProcessById(pid); return p.TotalProcessorTime; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        }

        public static long PrivateMB(int pid)
        {
            try { using var p = Process.GetProcessById(pid); return p.PrivateMemorySize64 / (1024 * 1024); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return -1; }
        }
    }

    static unsafe partial class Etw
    {
        [StructLayout(LayoutKind.Sequential)]
        struct WNODE_HEADER
        {
            public uint BufferSize, ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext, Flags;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct EVENT_TRACE_PROPERTIES
        {
            public WNODE_HEADER Wnode;
            public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
            public nint LoggerThreadId;
            public uint LogFileNameOffset, LoggerNameOffset;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct EVENT_FILTER_DESCRIPTOR { public ulong Ptr; public uint Size; public uint Type; }
        [StructLayout(LayoutKind.Sequential)]
        struct ENABLE_TRACE_PARAMETERS
        {
            public uint Version, EnableProperty, ControlFlags;
            public Guid SourceId;
            public EVENT_FILTER_DESCRIPTOR* EnableFilterDesc;
            public uint FilterDescCount;
        }

        [LibraryImport("advapi32.dll", EntryPoint = "StartTraceW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint StartTrace(out ulong handle, string name, EVENT_TRACE_PROPERTIES* props);
        [LibraryImport("advapi32.dll", EntryPoint = "ControlTraceW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint ControlTrace(ulong handle, string? name, EVENT_TRACE_PROPERTIES* props, uint code);
        [LibraryImport("advapi32.dll")]
        private static partial uint EnableTraceEx2(ulong handle, in Guid provider, uint control, byte level,
                                                   ulong anyKw, ulong allKw, uint timeout, ENABLE_TRACE_PARAMETERS* parms);

        const string SessionName = "PastelGcPoker";
        static readonly Guid ClrProvider = new("e13c0d23-ccbc-4e12-931b-d9cc2eee27e4"); // Microsoft-Windows-DotNETRuntime
        const ulong GCHeapCollect = 0x800000;
        const uint EVENT_FILTER_TYPE_PID = 0x80000004;
        const uint CONTROL_STOP = 1, ENABLE = 1, DISABLE = 0;
        const int MaxPidsPerFilter = 8;   // ETW limit

        // EVENT_TRACE_PROPERTIES followed by room for the logger name; zeroed, caller frees.
        static EVENT_TRACE_PROPERTIES* NewProps()
        {
            int size = sizeof(EVENT_TRACE_PROPERTIES), total = size + 1024 * 2 * 2;
            var p = (EVENT_TRACE_PROPERTIES*)NativeMemory.AllocZeroed((nuint)total);
            p->Wnode.BufferSize = (uint)total;
            p->Wnode.Flags = 0x00020000;        // WNODE_FLAG_TRACED_GUID
            p->Wnode.ClientContext = 1;         // QPC clock
            p->Wnode.Guid = Guid.NewGuid();
            p->BufferSize = 64;                 // KB
            p->MinimumBuffers = 2; p->MaximumBuffers = 4;
            p->LogFileMode = 0x00000400;        // EVENT_TRACE_BUFFERING_MODE: in memory, no file
            p->LoggerNameOffset = (uint)size;
            return p;
        }

        public static void StopSession()
        {
            var p = NewProps();
            try { ControlTrace(0, SessionName, p, CONTROL_STOP); }
            finally { NativeMemory.Free(p); }
        }

        // Induce one full GC in the given processes (null = all .NET processes). Returns error text or null.
        // ETW takes at most 8 PIDs per filter, so larger sets are poked in groups of 8.
        public static string? Poke(int[]? pids)
        {
            if (pids is null || pids.Length <= MaxPidsPerFilter) return PokeGroup(pids);
            foreach (int[] group in pids.Chunk(MaxPidsPerFilter))
                if (PokeGroup(group) is { } err) return err;
            return null;
        }

        static string? PokeGroup(int[]? pids)
        {
            StopSession();
            var props = NewProps();
            try
            {
                uint rc = StartTrace(out ulong h, SessionName, props);
                if (rc != 0) return $"StartTrace failed {rc}{(rc == 5 ? " (access denied - run elevated)" : "")}";
                try
                {
                    int n = pids is null ? 0 : Math.Min(pids.Length, MaxPidsPerFilter);
                    int* pidBuf = stackalloc int[MaxPidsPerFilter];
                    for (int i = 0; i < n; i++) pidBuf[i] = pids![i];
                    var desc = new EVENT_FILTER_DESCRIPTOR { Ptr = (ulong)pidBuf, Size = (uint)(4 * n), Type = EVENT_FILTER_TYPE_PID };
                    var ep = new ENABLE_TRACE_PARAMETERS { Version = 2, EnableFilterDesc = &desc, FilterDescCount = 1 };
                    ENABLE_TRACE_PARAMETERS* parms = n > 0 ? &ep : null;

                    rc = EnableTraceEx2(h, ClrProvider, ENABLE, 4, GCHeapCollect, 0, 0, parms);
                    if (rc != 0) return $"EnableTraceEx2 failed {rc}";
                    Thread.Sleep(200);
                    EnableTraceEx2(h, ClrProvider, DISABLE, 4, GCHeapCollect, 0, 0, null);
                    return null;
                }
                finally { ControlTrace(h, null, props, CONTROL_STOP); }
            }
            finally { NativeMemory.Free(props); }
        }
    }
}
