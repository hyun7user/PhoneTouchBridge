using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace PhoneTouchBridge
{
    internal enum ConnectionMode
    {
        Usb = 0,
        Wireless = 1
    }

    // Phone-side setup that start.ps1 used to do: find adb and the phone, install and start the
    // touch app, forward the port and read the screen ratio. Runs on its own thread and keeps
    // retrying so unplugging and replugging the phone reconnects by itself.
    internal sealed class ConnectionManager
    {
        public const string PackageName = "dev.s20touch.surface";
        private const string Activity = PackageName + "/.MainActivity";
        private const int RemotePort = 27183;
        private const int WirelessPort = 5557;

        private readonly int localPort;
        private readonly Func<bool> askDownloadAdb;
        private readonly StoredSettings stored;
        private readonly object session = new object();
        private readonly object sync = new object();
        // Each Start() begins a new generation; older threads notice and exit on their own, so
        // switching modes never blocks the UI waiting for a slow adb call.
        private volatile int generation;
        [ThreadStatic] private static int threadGeneration;
        private volatile ConnectionMode mode;
        private volatile string status = "준비 중";
        private volatile string phoneSerial;
        private volatile Adb adb;
        private string forwardedSerial;

        // Raised on the connection thread when the phone's screen ratio is known.
        public event Action<double> AspectDetected;
        // Raised on the connection thread after settings worth saving changed.
        public event Action SettingsChanged;

        public ConnectionManager(int localPort, StoredSettings stored, Func<bool> askDownloadAdb)
        {
            this.localPort = localPort;
            this.stored = stored;
            this.askDownloadAdb = askDownloadAdb;
            mode = stored.Mode;
        }

        public string Status { get { return status; } }
        public string PhoneSerial { get { return phoneSerial; } }
        public ConnectionMode Mode { get { return mode; } }
        // adb once it is found or downloaded; null before that.
        public Adb AdbTool { get { return adb; } }

        private bool running
        {
            get { return threadGeneration == generation; }
        }

        public void Start(ConnectionMode newMode)
        {
            int next = generation + 1;
            generation = next;
            mode = newMode;
            phoneSerial = null;
            Thread thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "PhoneConnection";
            thread.Start(next);
        }

        // Called when the app closes: stop retrying and remove the port forward.
        public void Shutdown()
        {
            generation = generation + 1;
            RemoveForward();
        }

        private void Run(object startGeneration)
        {
            threadGeneration = (int)startGeneration;
            // Only one generation may change ADB state. Never wait for this lock on the UI.
            lock (session)
            {
                if (!running) return;
                phoneSerial = null;
                RemoveForward();
                RunSession();
            }
        }

        private void RunSession()
        {
            while (running)
            {
                try
                {
                    if (adb == null) adb = PrepareAdb();
                    if (!running || adb == null) return;
                    string serial = mode == ConnectionMode.Wireless ? ConnectWireless() : FindUsbPhone();
                    if (serial == null)
                    {
                        Sleep(2000);
                        continue;
                    }
                    if (!running) return;
                    SetUpPhone(serial);
                    if (!running) return;
                    phoneSerial = serial;
                    SetStatus("폰 연결됨: " + serial);
                    while (running && adb.Run(5000, "-s", serial, "get-state").Output.Trim() == "device")
                        Sleep(2000);
                    if (running)
                    {
                        phoneSerial = null;
                        SetStatus("폰 연결이 끊겼습니다. 다시 연결을 기다리는 중…");
                        RemoveForward();
                    }
                }
                catch (Exception ex)
                {
                    if (!running) return;
                    RemoveForward();
                    phoneSerial = null;
                    SetStatus("오류: " + ex.Message + " (잠시 후 다시 시도)");
                    Sleep(3000);
                }
            }
        }

        private Adb PrepareAdb()
        {
            SetStatus("adb 찾는 중…");
            string path = Adb.Find();
            if (path == null)
            {
                if (!askDownloadAdb())
                {
                    SetStatus("adb가 없습니다. Android platform-tools를 설치하거나 PATH에 추가한 뒤 다시 연결하세요.");
                    return null;
                }
                SetStatus("구글에서 platform-tools 내려받는 중…");
                path = Adb.Download();
            }
            Console.WriteLine("adb: " + path);
            Adb result = new Adb(path);
            result.Run(15000, "start-server");
            return result;
        }

        private string FindUsbPhone()
        {
            List<AdbDevice> phones = new List<AdbDevice>();
            foreach (AdbDevice device in adb.Devices())
                if (!device.IsNetwork && !device.IsEmulator) phones.Add(device);
            if (phones.Count == 0)
            {
                SetStatus("폰을 USB로 연결하고 USB 디버깅을 켜 주세요.");
                return null;
            }
            foreach (AdbDevice phone in phones)
            {
                if (phone.State == "device") return phone.Serial;
            }
            if (phones[0].State == "unauthorized")
                SetStatus("폰 화면에서 'USB 디버깅 허용'을 눌러 주세요.");
            else
                SetStatus("폰 상태: " + phones[0].State + " — 케이블을 다시 연결해 보세요.");
            return null;
        }

        private string ConnectWireless()
        {
            // Saved address first; it keeps working until the phone reboots or changes IP.
            if (!String.IsNullOrEmpty(stored.WirelessAddress) && TryConnect(stored.WirelessAddress))
                return stored.WirelessAddress;

            // Otherwise a USB-attached phone can (re)enable Wi-Fi ADB and report its address.
            string usb = null;
            foreach (AdbDevice device in adb.Devices())
                if (!device.IsNetwork && !device.IsEmulator && device.State == "device") { usb = device.Serial; break; }
            if (usb == null)
            {
                SetStatus(String.IsNullOrEmpty(stored.WirelessAddress)
                    ? "처음 무선 연결은 USB가 한 번 필요합니다. 폰을 USB로 연결하세요."
                    : "무선으로 폰에 연결할 수 없습니다. 같은 Wi-Fi인지 확인하거나, 폰을 재부팅했다면 USB로 한 번 연결하세요.");
                return null;
            }
            AdbResult address = adb.Run(10000, "-s", usb, "shell", "ip -f inet addr show wlan0");
            Match match = Regex.Match(address.Output, @"\binet\s+(\d+\.\d+\.\d+\.\d+)/");
            if (!match.Success)
            {
                SetStatus("폰이 Wi-Fi에 연결되어 있지 않습니다. 폰과 PC를 같은 Wi-Fi에 연결하세요.");
                return null;
            }
            string target = match.Groups[1].Value + ":" + WirelessPort.ToString(CultureInfo.InvariantCulture);
            SetStatus("무선 ADB 켜는 중 (" + target + ")…");
            if (!running) return null;
            AdbResult enable = adb.Run(15000, "-s", usb, "tcpip", WirelessPort.ToString(CultureInfo.InvariantCulture));
            if (!enable.Ok) throw new InvalidOperationException("무선 ADB 시작 실패: " + enable.Output);
            for (int attempt = 0; running && attempt < 4; attempt++)
            {
                Sleep(200 << attempt);
                if (!running) return null;
                if (!TryConnect(target, 2000)) continue;
                if (!running) return null;
                if (stored.WirelessAddress != target)
                {
                    stored.WirelessAddress = target;
                    RaiseSettingsChanged();
                }
                return target;
            }
            SetStatus("무선 연결 실패: " + target + " — 같은 Wi-Fi인지 확인하세요.");
            return null;
        }

        private bool TryConnect(string address, int timeout = 4000)
        {
            SetStatus("무선 연결 중: " + address);
            if (!adb.Run(timeout, "connect", address).Ok || !running) return false;
            AdbResult state = adb.Run(2000, "-s", address, "get-state");
            return state.Ok && state.Output.Trim() == "device";
        }

        private void SetUpPhone(string serial)
        {
            string apkHash;
            byte[] apk = ReadEmbeddedApk(out apkHash);
            bool installed = stored.InstalledApk == serial + ":" + apkHash;
            if (!installed) Install(serial, apk, apkHash);

            if (!running) return;
            AdbResult start = adb.Run(15000, "-s", serial, "shell", "am start -n " + Activity);
            if (!start.Ok || start.Output.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Saved state can be stale (app removed by hand); install and try once more.
                Install(serial, apk, apkHash);
                start = adb.Run(15000, "-s", serial, "shell", "am start -n " + Activity);
                if (!start.Ok || start.Output.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidOperationException("폰 앱을 실행하지 못했습니다: " + start.Output);
            }

            string port = "tcp:" + localPort.ToString(CultureInfo.InvariantCulture);
            if (!running) return;
            AdbResult forward = adb.Run(10000, "-s", serial, "forward", "--no-rebind", port,
                "tcp:" + RemotePort.ToString(CultureInfo.InvariantCulture));
            // After an unclean exit reuse only this exact device and endpoint.
            if (!forward.Ok && !HasForward(serial, port))
                throw new InvalidOperationException("포트 연결 실패: " + forward.Output);
            lock (sync) forwardedSerial = serial;
            if (!running) { RemoveForward(); return; }

            double aspect = ReadAspect(serial);
            if (aspect > 0)
            {
                Action<double> handler = AspectDetected;
                if (handler != null) handler(aspect);
            }
        }

        private void Install(string serial, byte[] apk, string apkHash)
        {
            if (!running) throw new OperationCanceledException();
            SetStatus("폰에 터치 앱 설치 중…");
            string file = Path.Combine(Path.GetTempPath(), "PhoneTouchSurface-" + apkHash.Substring(0, 12) + ".apk");
            File.WriteAllBytes(file, apk);
            try
            {
                AdbResult install = adb.Run(120000, "-s", serial, "install", "-r", file);
                if (!install.Ok || install.Output.IndexOf("Success", StringComparison.Ordinal) < 0)
                    throw new InvalidOperationException("폰 앱 설치 실패: " + install.Output);
            }
            finally
            {
                try { File.Delete(file); } catch (IOException) { }
            }
            stored.InstalledApk = serial + ":" + apkHash;
            RaiseSettingsChanged();
            Console.WriteLine("Phone app installed on " + serial);
        }

        private double ReadAspect(string serial)
        {
            AdbResult size = adb.Run(10000, "-s", serial, "shell", "wm size");
            Match match = Regex.Match(size.Output, @"Override size:\s*(\d+)x(\d+)");
            if (!match.Success) match = Regex.Match(size.Output, @"Physical size:\s*(\d+)x(\d+)");
            if (!match.Success) return 0;
            double a = Double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            double b = Double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (a <= 0 || b <= 0) return 0;
            return Math.Max(a, b) / Math.Min(a, b);
        }

        public static byte[] ReadEmbeddedApk(out string sha256)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PhoneTouchSurface.apk"))
            {
                if (stream == null) throw new InvalidOperationException("폰 앱(APK)이 exe에 포함되어 있지 않습니다. build.ps1로 다시 빌드하세요.");
                MemoryStream copy = new MemoryStream();
                stream.CopyTo(copy);
                byte[] data = copy.ToArray();
                using (SHA256 hash = SHA256.Create())
                    sha256 = BitConverter.ToString(hash.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                return data;
            }
        }

        internal static bool MatchesForward(string listing, string serial, string port)
        {
            foreach (string line in listing.Split('\n'))
            {
                string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 3 && fields[0] == serial && fields[1] == port &&
                    fields[2] == "tcp:" + RemotePort.ToString(CultureInfo.InvariantCulture)) return true;
            }
            return false;
        }

        private bool HasForward(string serial, string port)
        {
            AdbResult list = adb.Run(2000, "forward", "--list");
            return list.Ok && MatchesForward(list.Output, serial, port);
        }

        private void RemoveForward()
        {
            string serial;
            lock (sync)
            {
                serial = forwardedSerial;
                forwardedSerial = null;
            }
            if (serial == null || adb == null) return;
            string port = "tcp:" + localPort.ToString(CultureInfo.InvariantCulture);
            try
            {
                if (HasForward(serial, port)) adb.Run(3000, "-s", serial, "forward", "--remove", port);
            }
            catch (Exception) { }
        }

        private void SetStatus(string text)
        {
            if (!running || status == text) return;
            status = text;
            Console.WriteLine(text);
        }

        private void RaiseSettingsChanged()
        {
            Action handler = SettingsChanged;
            if (handler != null) handler();
        }

        private void Sleep(int ms)
        {
            for (int waited = 0; running && waited < ms; waited += 100) Thread.Sleep(100);
        }
    }
}
