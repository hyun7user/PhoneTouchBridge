using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PhoneTouchBridge
{
    // Decides from successive `dumpsys vibrator_manager` (Android 12+) or `dumpsys vibrator`
    // (older) dumps whether the emulator is vibrating. Short vibrations can start and end between
    // two polls, so new history entries are replayed for their duration.
    internal sealed class VibrationTracker
    {
        private static readonly Regex ManagerRunning = new Regex(
            @"(?s)CurrentVibration:\s+Vibration:.*?status = running", RegexOptions.Compiled);
        private static readonly Regex ManagerHistory = new Regex(
            @"(?m)^\s+(\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\.\d{3})\s+\|[^\r\n]*duration:\s*(\d+)ms", RegexOptions.Compiled);
        private static readonly Regex LegacyRunning = new Regex(@"mCurrentVibration=(?!null)\S", RegexOptions.Compiled);
        private static readonly Regex LegacyHistory = new Regex(
            @"(?m)^\s*startTime:\s*([^,\r\n]+)([^\r\n]*)", RegexOptions.Compiled);
        private static readonly Regex LegacyDuration = new Regex(
            @"(?:mTiming|mDuration|duration)[=:]\s*(\d+)", RegexOptions.Compiled);
        private const int DefaultMs = 100;

        private HashSet<string> known;
        private DateTime replayUntilUtc = DateTime.MinValue;

        public void Reset()
        {
            known = null;
            replayUntilUtc = DateTime.MinValue;
        }

        public bool Update(string dump, DateTime nowUtc)
        {
            bool first = known == null;
            HashSet<string> seen = new HashSet<string>();
            foreach (Match match in ManagerHistory.Matches(dump))
                Note(seen, first, match.Groups[1].Value, ParseMs(match.Groups[2].Value), nowUtc);
            foreach (Match match in LegacyHistory.Matches(dump))
            {
                Match duration = LegacyDuration.Match(match.Groups[2].Value);
                Note(seen, first, match.Groups[1].Value.Trim(),
                    duration.Success ? ParseMs(duration.Groups[1].Value) : DefaultMs, nowUtc);
            }
            // Only entries still in the bounded history need remembering; the first dump is the
            // baseline so old vibrations are not replayed.
            known = seen;
            bool running = ManagerRunning.IsMatch(dump) || LegacyRunning.IsMatch(dump);
            return running || nowUtc < replayUntilUtc;
        }

        private void Note(HashSet<string> seen, bool first, string id, int ms, DateTime nowUtc)
        {
            seen.Add(id);
            if (first || known.Contains(id)) return;
            DateTime until = nowUtc.AddMilliseconds(Math.Max(20, Math.Min(500, ms)));
            if (until > replayUntilUtc) replayUntilUtc = until;
        }

        private static int ParseMs(string text)
        {
            int value;
            return Int32.TryParse(text, out value) ? value : DefaultMs;
        }
    }

    // Watches the emulator's vibrator over adb and tells the phone to vibrate along. Runs only
    // while switched on, and only polls while touches are being sent (emulator window in front).
    // One adb shell stays open for the whole session, so polling starts no new processes.
    internal sealed class HapticRelay
    {
        private const int PollMs = 15;
        private const string EndMarker = "__PTB_END__";

        private readonly Func<Adb> adb;
        private readonly Func<string> phoneSerial;
        private readonly Func<string> targetProcess;
        private readonly Func<bool> active;
        private readonly Action<bool> send;
        private readonly object sync = new object();
        private Session session;

        public HapticRelay(Func<Adb> adb, Func<string> phoneSerial, Func<string> targetProcess,
            Func<bool> active, Action<bool> send)
        {
            this.adb = adb;
            this.phoneSerial = phoneSerial;
            this.targetProcess = targetProcess;
            this.active = active;
            this.send = send;
        }

        public string Status
        {
            get
            {
                Session current;
                lock (sync) current = session;
                return current == null ? "꺼짐" : current.Status;
            }
        }

        // manualSerial: emulator adb address such as 127.0.0.1:16384, or empty to find it.
        public void Start(string manualSerial)
        {
            Stop();
            Session next = new Session(this, (manualSerial ?? "").Trim());
            lock (sync) session = next;
            next.Start();
        }

        public void Stop()
        {
            Session old;
            lock (sync)
            {
                old = session;
                session = null;
            }
            if (old != null) old.Stop();
            send(false);
        }

        private sealed class Session
        {
            private readonly HapticRelay owner;
            private readonly string manualSerial;
            private volatile bool running = true;
            private volatile string status = "준비 중";
            private volatile Process shell;

            public Session(HapticRelay owner, string manualSerial)
            {
                this.owner = owner;
                this.manualSerial = manualSerial;
            }

            public string Status { get { return status; } }

            public void Start()
            {
                Thread thread = new Thread(Run);
                thread.IsBackground = true;
                thread.Name = "HapticRelay";
                thread.Start();
            }

            public void Stop()
            {
                running = false;
                KillShell();
            }

            private void Run()
            {
                while (running)
                {
                    try
                    {
                        Adb tool = owner.adb();
                        if (tool == null)
                        {
                            status = "adb 준비를 기다리는 중";
                            Sleep(1000);
                            continue;
                        }
                        string serial = manualSerial.Length > 0 ? Connect(tool, manualSerial) : FindEmulator(tool);
                        if (serial == null)
                        {
                            status = manualSerial.Length > 0
                                ? "에뮬레이터 adb(" + manualSerial + ")에 연결할 수 없습니다. 에뮬레이터 설정에서 ADB를 켜 주세요."
                                : "에뮬레이터 adb를 찾지 못했습니다. 에뮬레이터 설정에서 ADB를 켜거나 주소를 직접 입력하세요.";
                            Sleep(5000);
                            continue;
                        }
                        Watch(tool, serial);
                    }
                    catch (Exception ex)
                    {
                        if (!running) break;
                        status = "오류: " + ex.Message + " (잠시 후 다시 시도)";
                        Console.WriteLine("Vibration relay: " + ex.Message);
                    }
                    finally
                    {
                        KillShell();
                        if (running) owner.send(false);
                    }
                    Sleep(2000);
                }
            }

            private void Watch(Adb tool, string serial)
            {
                StartShell(tool, serial);
                string probe = Query("dumpsys vibrator_manager 2>&1 | head -n 3");
                string command = probe.IndexOf("Can't find service", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "dumpsys vibrator" : "dumpsys vibrator_manager";
                VibrationTracker tracker = new VibrationTracker();
                tracker.Update(Query(command), DateTime.UtcNow);
                Console.WriteLine("Vibration relay watching " + serial + " (" + command + ")");
                bool wasActive = false;
                while (running)
                {
                    if (!owner.active())
                    {
                        // Not sending touches: stop polling so nothing runs in the emulator.
                        if (wasActive) owner.send(false);
                        wasActive = false;
                        status = "대기 중 (에뮬레이터 창이 맨 앞에 오면 감시) · " + serial;
                        Thread.Sleep(200);
                        continue;
                    }
                    if (!wasActive)
                    {
                        // Skip what happened while paused.
                        tracker.Reset();
                        tracker.Update(Query(command), DateTime.UtcNow);
                        wasActive = true;
                    }
                    status = "진동 감시 중 · " + serial;
                    bool vibrating = tracker.Update(Query(command), DateTime.UtcNow);
                    owner.send(vibrating);
                    Thread.Sleep(PollMs);
                }
            }

            private string FindEmulator(Adb tool)
            {
                status = "에뮬레이터 adb 찾는 중";
                string phone = owner.phoneSerial();
                List<string> ports = PreferredPorts(owner.targetProcess());
                List<string> ready = new List<string>();
                foreach (AdbDevice device in tool.Devices())
                    if (device.IsEmulator && device.State == "device" && device.Serial != phone) ready.Add(device.Serial);
                foreach (string address in ports)
                    if (ready.Contains(address)) return address;
                if (ready.Count > 0) return ready[0];
                foreach (string address in ports)
                {
                    if (!running) return null;
                    if (Connect(tool, address) != null) return address;
                }
                return null;
            }

            private string Connect(Adb tool, string address)
            {
                if (address.IndexOf(':') >= 0) tool.Run(4000, "connect", address);
                return tool.Run(4000, "-s", address, "get-state").Output.Trim() == "device" ? address : null;
            }

            // Default adb ports of common emulators; the target window's emulator is tried first.
            private static List<string> PreferredPorts(string process)
            {
                string[][] known =
                {
                    new[] { "mumu", "nemu", "16384", "16416", "7555" },
                    new[] { "memu", "21503", "21513" },
                    new[] { "hd-player", "bluestacks", "5555", "5565" },
                    new[] { "dnplayer", "ldplayer", "5555", "5557" },
                    new[] { "nox", "62001", "62025" }
                };
                string name = (process ?? "").ToLowerInvariant();
                List<string> first = new List<string>();
                List<string> rest = new List<string>();
                foreach (string[] entry in known)
                {
                    bool match = false;
                    List<string> entryPorts = new List<string>();
                    foreach (string part in entry)
                    {
                        if (Char.IsDigit(part[0])) entryPorts.Add("127.0.0.1:" + part);
                        else if (name.Length > 0 && name.Contains(part)) match = true;
                    }
                    (match ? first : rest).AddRange(entryPorts);
                }
                List<string> result = new List<string>();
                foreach (string address in first) if (!result.Contains(address)) result.Add(address);
                foreach (string address in rest) if (!result.Contains(address)) result.Add(address);
                return result;
            }

            private void StartShell(Adb tool, string serial)
            {
                ProcessStartInfo info = new ProcessStartInfo(tool.Path, "-s " + serial + " shell");
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardInput = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                info.StandardOutputEncoding = Encoding.UTF8;
                Process process = Process.Start(info);
                process.ErrorDataReceived += delegate { };
                process.BeginErrorReadLine();
                process.StandardInput.NewLine = "\n";
                process.StandardInput.AutoFlush = true;
                shell = process;
                if (!running) KillShell();
            }

            // Runs one command in the open shell and returns its output.
            private string Query(string command)
            {
                Process process = shell;
                if (process == null) throw new InvalidOperationException("adb shell is closed.");
                process.StandardInput.WriteLine(command + "; echo " + EndMarker);
                StringBuilder output = new StringBuilder();
                while (true)
                {
                    Task<string> line = process.StandardOutput.ReadLineAsync();
                    if (!line.Wait(5000)) throw new TimeoutException("에뮬레이터가 응답하지 않습니다.");
                    if (line.Result == null) throw new IOException("에뮬레이터 adb 연결이 끊겼습니다.");
                    if (line.Result.Trim() == EndMarker) return output.ToString();
                    output.Append(line.Result).Append('\n');
                }
            }

            private void KillShell()
            {
                Process process = shell;
                shell = null;
                if (process == null) return;
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }

            private void Sleep(int ms)
            {
                for (int waited = 0; running && waited < ms; waited += 100) Thread.Sleep(100);
            }
        }
    }
}
