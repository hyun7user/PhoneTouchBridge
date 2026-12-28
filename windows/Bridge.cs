using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace PhoneTouchBridge
{
    internal sealed class WindowInfo
    {
        public IntPtr Handle;
        public string Title;
        public string ProcessName;

        public override string ToString()
        {
            return Title + "  —  " + ProcessName;
        }

        // Visible, non-tool, non-cloaked top-level windows with a title, excluding this process.
        public static List<WindowInfo> ListCandidates()
        {
            int ownPid = Process.GetCurrentProcess().Id;
            List<WindowInfo> result = new List<WindowInfo>();
            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr state)
            {
                if (!Native.IsWindowVisible(hwnd)) return true;
                long exStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
                if ((exStyle & Native.WS_EX_TOOLWINDOW) != 0) return true;
                int cloaked;
                if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0)
                    return true;
                string title = Native.GetTitle(hwnd);
                if (title.Length == 0) return true;
                WindowInfo info = Describe(hwnd);
                if (info != null && info.ProcessId != ownPid) result.Add(info);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public int ProcessId;

        public static WindowInfo Describe(IntPtr hwnd)
        {
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            string processName = "?";
            try
            {
                using (Process process = Process.GetProcessById((int)pid))
                    processName = process.ProcessName;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            return new WindowInfo
            {
                Handle = hwnd,
                Title = Native.GetTitle(hwnd),
                ProcessName = processName,
                ProcessId = (int)pid
            };
        }
    }

    // The chosen target window, shared by the UI and worker threads. When the window
    // closes it is found again by process name (and title when possible).
    internal sealed class TargetSelection
    {
        private readonly object sync = new object();
        private IntPtr handle;
        private string processName;
        private string title;
        private DateTime nextSearchUtc;

        public string ProcessName { get { lock (sync) return processName; } }
        public string Title { get { lock (sync) return title; } }

        public void Set(WindowInfo info)
        {
            lock (sync)
            {
                handle = info == null ? IntPtr.Zero : info.Handle;
                processName = info == null ? null : info.ProcessName;
                title = info == null ? null : info.Title;
                nextSearchUtc = DateTime.MinValue;
            }
        }

        public void Restore(string savedProcess, string savedTitle)
        {
            lock (sync)
            {
                handle = IntPtr.Zero;
                processName = savedProcess;
                title = savedTitle;
                nextSearchUtc = DateTime.MinValue;
            }
        }

        public IntPtr Resolve()
        {
            lock (sync)
            {
                if (handle != IntPtr.Zero && Native.IsWindow(handle)) return handle;
                handle = IntPtr.Zero;
                if (String.IsNullOrEmpty(processName) || DateTime.UtcNow < nextSearchUtc) return IntPtr.Zero;
                nextSearchUtc = DateTime.UtcNow.AddSeconds(1);
                WindowInfo sameProcess = null;
                foreach (WindowInfo info in WindowInfo.ListCandidates())
                {
                    if (!String.Equals(info.ProcessName, processName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (String.Equals(info.Title, title, StringComparison.Ordinal))
                    {
                        sameProcess = info;
                        break;
                    }
                    if (sameProcess == null) sameProcess = info;
                }
                if (sameProcess != null)
                {
                    handle = sameProcess.Handle;
                    title = sameProcess.Title;
                }
                return handle;
            }
        }
    }

    internal struct LiveTouch
    {
        public Contact Contact;
        public bool Ignored;
    }

    internal enum BridgeState
    {
        WaitingForPhone,
        Connected,
        NoTarget,
        TargetNotInFront,
        Active
    }

    // Reads frames from the phone app and injects them on a dedicated thread.
    internal sealed class BridgeWorker
    {
        private readonly int port;
        private readonly TargetSelection selection;
        private readonly Func<MappingSettings> settings;
        private readonly Thread thread;
        private volatile bool running = true;
        private volatile BridgeState state = BridgeState.WaitingForPhone;
        private volatile string lastError = "";
        private volatile LiveTouch[] liveContacts = new LiveTouch[0];
        private double sentBandStart = -1;
        private double sentBandEnd = -1;
        private volatile TcpClient client;
        public Func<bool> ForwardReady;
        // Writes to the phone come from this thread (band) and the vibration relay.
        private readonly object writeLock = new object();
        private Stream writeStream;
        private bool sentVibration;
        private DateTime lastVibrationUtc;

        public LiveTouch[] LiveContacts { get { return liveContacts; } }

        // Called by the vibration relay; repeats "on" so the phone's one-second safety stop
        // does not cut a long vibration short.
        public void SetVibration(bool on)
        {
            lock (writeLock)
            {
                if (writeStream == null)
                {
                    sentVibration = false;
                    return;
                }
                DateTime now = DateTime.UtcNow;
                if (on == sentVibration && !(on && (now - lastVibrationUtc).TotalMilliseconds >= 400)) return;
                try { Protocol.WriteHaptic(writeStream, on); }
                catch (IOException) { return; }
                catch (ObjectDisposedException) { return; }
                sentVibration = on;
                lastVibrationUtc = now;
            }
        }

        public BridgeWorker(int port, TargetSelection selection, Func<MappingSettings> settings)
        {
            this.port = port;
            this.selection = selection;
            this.settings = settings;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "PhoneTouchBridge";
        }

        public BridgeState State { get { return state; } }
        public string LastError { get { return lastError; } }
        public int Port { get { return port; } }

        public void Start() { thread.Start(); }

        public void Stop()
        {
            running = false;
            Disconnect();
            thread.Join(2000);
        }

        public void Disconnect()
        {
            TcpClient current = client;
            if (current != null) current.Close();
        }

        private void Run()
        {
            TouchInjector injector;
            try
            {
                injector = new TouchInjector(Protocol.MaxContacts);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                lastError = "Touch injection is unavailable: " + ex.Message;
                Console.Error.WriteLine("ERROR: " + lastError);
                return;
            }
            PhoneAreaFilter filter = new PhoneAreaFilter();
            WindowMapper mapper = new WindowMapper();
            while (running)
            {
                if (ForwardReady != null && !ForwardReady())
                {
                    Thread.Sleep(100);
                    continue;
                }
                // adb accepts the local connection even before the phone app listens, so the
                // phone only counts as connected once a frame (or idle heartbeat) arrives.
                bool receivedFrame = false;
                try
                {
                    using (TcpClient tcp = new TcpClient())
                    {
                        client = tcp;
                        if (!running || (ForwardReady != null && !ForwardReady())) continue;
                        tcp.NoDelay = true;
                        tcp.Connect("127.0.0.1", port);
                        using (NetworkStream stream = tcp.GetStream())
                        {
                            stream.ReadTimeout = 2000;
                            stream.WriteTimeout = 1000;
                            Protocol reader = new Protocol();
                            while (running)
                            {
                                int wait = injector.PendingWaitMicros();
                                if (wait >= 0 && (wait == 0 || !tcp.Client.Poll(wait, SelectMode.SelectRead)))
                                {
                                    injector.FlushPendingUps(null);
                                    continue;
                                }
                                TouchFrame frame = reader.ReadFrame(stream);
                                if (!receivedFrame)
                                {
                                    receivedFrame = true;
                                    state = BridgeState.Connected;
                                    sentBandStart = sentBandEnd = -1;
                                    lock (writeLock)
                                    {
                                        writeStream = stream;
                                        sentVibration = false;
                                    }
                                    Console.WriteLine("Phone connected.");
                                }
                                SendBandIfChanged(stream);
                                Process(frame, injector, filter, mapper);
                            }
                        }
                    }
                }
                catch (IOException ex) { Disconnected(injector, filter, receivedFrame ? "Connection lost: " + ex.Message : null); }
                catch (SocketException) { Disconnected(injector, filter, null); }
                catch (ObjectDisposedException) { Disconnected(injector, filter, null); }
                catch (Exception ex)
                {
                    // Bad data or an unexpected state: drop the connection and start clean.
                    lastError = DateTime.Now.ToString("HH:mm:ss") + " " + ex.Message;
                    Disconnected(injector, filter, "Bridge error, reconnecting: " + ex.Message);
                }
                finally
                {
                    client = null;
                    lock (writeLock) writeStream = null;
                }
                if (running) Thread.Sleep(500);
            }
            injector.CancelAll();
        }

        // Frames arrive at least every 500 ms (idle heartbeat), so a band change reaches the
        // phone within about half a second; the phone then shows the band briefly.
        private void SendBandIfChanged(Stream stream)
        {
            double start, end;
            AreaLayout.GetBand(settings(), out start, out end);
            if (start == sentBandStart && end == sentBandEnd) return;
            sentBandStart = start;
            sentBandEnd = end;
            lock (writeLock) Protocol.WriteConfig(stream, start, end, end > start);
        }

        // Raw phone positions of the fingers currently down, for the preview, with the filter's
        // verdict (null filter: nothing is being sent).
        private void UpdateLiveContacts(TouchFrame frame, PhoneAreaFilter filter)
        {
            if (frame.Type == FrameType.Cancel)
            {
                liveContacts = new LiveTouch[0];
                return;
            }
            int count = frame.Contacts.Length;
            Contact ending;
            if (frame.Type == FrameType.Up && frame.TryFind(frame.ChangedId, out ending)) count--;
            LiveTouch[] down = new LiveTouch[count];
            int index = 0;
            for (int i = 0; i < frame.Contacts.Length; i++)
            {
                Contact c = frame.Contacts[i];
                if (frame.Type == FrameType.Up && c.Id == frame.ChangedId) continue;
                down[index++] = new LiveTouch { Contact = c, Ignored = filter == null || filter.IsIgnored(c.Id) };
            }
            liveContacts = down;
        }

        private void Disconnected(TouchInjector injector, PhoneAreaFilter filter, string message)
        {
            liveContacts = new LiveTouch[0];
            injector.CancelAll();
            filter.Reset();
            state = BridgeState.WaitingForPhone;
            if (message != null && running) Console.WriteLine(message);
        }

        private void Process(TouchFrame frame, TouchInjector injector, PhoneAreaFilter filter, WindowMapper mapper)
        {
            MapResult map = mapper.Compute(selection.Resolve(), settings());
            if (map == null)
            {
                UpdateLiveContacts(frame, null);
                injector.CancelAll();
                filter.Reset();
                state = BridgeState.NoTarget;
                return;
            }
            TouchFrame raw = frame;
            frame = filter.Process(raw, map);
            UpdateLiveContacts(raw, filter);
            if (Native.GetForegroundWindow() != map.TopLevel)
            {
                injector.CancelAll();
                state = BridgeState.TargetNotInFront;
                return;
            }
            state = BridgeState.Active;
            try
            {
                injector.Apply(frame, map);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Windows occasionally rejects a frame; start over with a fresh injection
                // context and put the fingers of this frame down again, so a press that came
                // in the rejected frame still reaches the emulator.
                lastError = DateTime.Now.ToString("HH:mm:ss") + " " + ex.Message + " (" + ex.NativeErrorCode + ")";
                Console.WriteLine("Touch frame rejected: " + lastError);
                try
                {
                    injector.Recover(frame, map);
                    Console.WriteLine("Touch restored after rejection.");
                }
                catch (System.ComponentModel.Win32Exception retry)
                {
                    Console.WriteLine("Touch restore failed (" + retry.NativeErrorCode + "); fingers resume on the next frame.");
                }
            }
        }
    }
}
