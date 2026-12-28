using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PhoneTouchBridge
{
    internal static class Program
    {
        public const int DefaultPort = 27184;

        private const string Title = "Phone Touch Bridge";

        [STAThread]
        public static int Main(string[] args)
        {
            Native.EnablePerMonitorDpiAwareness();
            // GUI app without a console: --selftest output only shows when stdout is redirected.
            if (args.Length == 1 && args[0] == "--selftest")
            {
                try
                {
                    SelfTest.Run();
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("ERROR: " + ex.Message);
                    return 1;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            int port = DefaultPort;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--port" && i + 1 < args.Length)
                        port = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                    else
                        throw new ArgumentException("Unknown or incomplete option: " + args[i]
                            + "\n\nUsage: PhoneTouchBridge.exe [--port N] | --selftest");
                }
                if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException("port");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            // Shared with the older S20 touch bridges so two injectors never run at once.
            bool ownsMutex;
            using (Mutex mutex = new Mutex(true, "Local\\S20TouchBridge.Active", out ownsMutex))
            {
                if (!ownsMutex)
                {
                    MessageBox.Show("다른 터치 브리지가 이미 실행 중입니다. 먼저 종료해 주세요.", Title,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
                LogWriter log = new LogWriter();
                Console.SetOut(log);
                Console.SetError(log);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    ReportCrash(e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    ReportCrash(e.ExceptionObject as Exception);
                };
                Console.WriteLine(Title + " started. Log: " + LogWriter.FilePath);
                Application.Run(new MainForm(port, log));
                return 0;
            }
        }

        private static void ReportCrash(Exception ex)
        {
            string text = ex == null ? "Unknown error" : ex.ToString();
            Console.WriteLine("CRASH: " + text);
            MessageBox.Show("예기치 못한 오류가 발생했습니다.\n\n" + (ex == null ? text : ex.Message)
                + "\n\n자세한 내용: " + LogWriter.FilePath, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static class SelfTest
    {
        public static void Run()
        {
            Assert(Marshal.SizeOf(typeof(Native.POINTER_INFO)) == 96, "Unexpected x64 POINTER_INFO size.");
            Assert(Marshal.SizeOf(typeof(Native.POINTER_TOUCH_INFO)) == 144, "Unexpected x64 POINTER_TOUCH_INFO size.");

            byte[] packet = new byte[36];
            WriteUInt32(packet, 0, Protocol.Magic);
            packet[4] = 1;
            packet[5] = FrameType.Down;
            packet[6] = 7;
            packet[7] = 1;
            WriteUInt32(packet, 8, 42);
            packet[20] = 7;
            WriteSingle(packet, 24, 0.25f);
            WriteSingle(packet, 28, 0.75f);
            WriteSingle(packet, 32, 0.5f);
            Protocol reader = new Protocol();
            TouchFrame frame = reader.ReadFrame(new MemoryStream(packet));
            Assert(frame.Type == FrameType.Down && frame.ChangedId == 7 && frame.Sequence == 42, "Header decode failed.");
            Assert(frame.Contacts.Length == 1 && Math.Abs(frame.Contacts[0].X - 0.25f) < 0.0001f, "Contact decode failed.");

            WriteSingle(packet, 24, 0.5f);
            TouchFrame next = reader.ReadFrame(new MemoryStream(packet));
            Assert(next.Contacts[0].X == 0.5f && frame.Contacts[0].X == 0.25f, "Frame storage reused.");
            WriteSingle(packet, 24, Single.NaN);
            try { reader.ReadFrame(new MemoryStream(packet)); Assert(false, "Accepted NaN."); }
            catch (InvalidDataException) { }
            try { reader.ReadFrame(new MemoryStream(packet, 0, 35)); Assert(false, "Accepted truncated packet."); }
            catch (EndOfStreamException) { }

            Native.RECT window = new Native.RECT(100, 200, 1100, 700); // 1000 x 500, ratio 2.0

            MappingSettings stretch = new MappingSettings();
            MapResult m = AreaLayout.Compute(window, stretch);
            AssertPoint(m.Map(0.5f, 0.5f), 600, 450, "stretch center");
            AssertPoint(m.Map(0f, 0f), 100, 200, "stretch corner");

            TestTapTiming(m);
            const string forwards = "other tcp:9999 tcp:27183\r\nphone tcp:27184 tcp:27183\r\n";
            Assert(ConnectionManager.MatchesForward(forwards, "phone", "tcp:27184"), "Missing own forward.");
            Assert(!ConnectionManager.MatchesForward(forwards, "other", "tcp:27184"), "Wrong device.");
            Assert(!ConnectionManager.MatchesForward("phone tcp:27184 tcp:1", "phone", "tcp:27184"), "Wrong endpoint.");

            MappingSettings margins = new MappingSettings();
            margins.MarginLeft = 10; margins.MarginTop = 20; margins.MarginRight = 10; margins.MarginBottom = 0;
            m = AreaLayout.Compute(window, margins);
            AssertRect(m.Target, 200, 300, 1000, 700, "margins");

            MappingSettings fit = new MappingSettings();
            fit.Mode = AspectMode.FitTarget;
            fit.PhoneAspect = 2.5; // wider than the window: full width, 400 px tall, centered
            m = AreaLayout.Compute(window, fit);
            AssertRect(m.Target, 100, 250, 1100, 650, "fit wide phone");
            fit.PhoneAspect = 1.0; // narrower: full height, 500 px wide, centered
            m = AreaLayout.Compute(window, fit);
            AssertRect(m.Target, 350, 200, 850, 700, "fit narrow phone");

            MappingSettings crop = new MappingSettings();
            crop.Mode = AspectMode.CropPhone;
            crop.PhoneAspect = 2.5; // window/phone = 0.8 of the phone width is used
            m = AreaLayout.Compute(window, crop);
            AssertRect(m.Target, 100, 200, 1100, 700, "crop target");
            Assert(Math.Abs(m.PhoneW - 0.8) < 1e-9 && Math.Abs(m.PhoneX - 0.1) < 1e-9, "crop phone area");
            AssertPoint(m.Map(0.1f, 0f), 100, 200, "crop left edge");
            AssertPoint(m.Map(0.9f, 1f), 1099, 699, "crop right edge");

            PhoneAreaFilter filter = new PhoneAreaFilter();
            TouchFrame outside = filter.Process(TouchFrame.Create(FrameType.Down, 1,
                new Contact(1, 0.05f, 0.5f, 0.5f)), m);
            Assert(outside.Type == FrameType.Move && outside.Contacts.Length == 0, "band touch must be ignored");
            TouchFrame inside = filter.Process(TouchFrame.Create(FrameType.Down, 2,
                new Contact(1, 0.05f, 0.5f, 0.5f), new Contact(2, 0.5f, 0.5f, 0.5f)), m);
            Assert(inside.Type == FrameType.Down && inside.ChangedId == 2 && inside.Contacts.Length == 1
                && inside.Contacts[0].Id == 2, "inside touch must pass, band touch stays hidden");
            TouchFrame moved = filter.Process(TouchFrame.Create(FrameType.Move, 255,
                new Contact(1, 0.5f, 0.5f, 0.5f), new Contact(2, 0.6f, 0.5f, 0.5f)), m);
            Assert(moved.Contacts.Length == 1 && moved.Contacts[0].Id == 2, "ignored pointer stays ignored after moving in");
            TouchFrame upIgnored = filter.Process(TouchFrame.Create(FrameType.Up, 1,
                new Contact(1, 0.5f, 0.5f, 0.5f), new Contact(2, 0.6f, 0.5f, 0.5f)), m);
            Assert(upIgnored.Type == FrameType.Move && upIgnored.Contacts.Length == 1, "ignored UP becomes MOVE");
            TouchFrame again = filter.Process(TouchFrame.Create(FrameType.Down, 1,
                new Contact(1, 0.5f, 0.5f, 0.5f), new Contact(2, 0.6f, 0.5f, 0.5f)), m);
            Assert(again.Type == FrameType.Down && again.Contacts.Length == 2, "released id is decided again");

            // Band 40%..60% removed: phone 0..0.4 -> left half, 0.6..1 -> right half of the window.
            MappingSettings band = new MappingSettings();
            band.BandEnabled = true;
            band.BandCenter = 50;
            band.BandWidth = 20;
            m = AreaLayout.Compute(window, band);
            Assert(m.HasBand && Math.Abs(m.BandStart - 0.4) < 1e-9 && Math.Abs(m.BandEnd - 0.6) < 1e-9, "band bounds");
            AssertPoint(m.Map(0f, 0.5f), 100, 450, "band left edge");
            AssertPoint(m.Map(0.4f, 0.5f), 600, 450, "band left side meets the middle");
            AssertPoint(m.Map(0.6f, 0.5f), 600, 450, "band right side meets the middle");
            AssertPoint(m.Map(1f, 0.5f), 1099, 450, "band right edge");
            AssertPoint(m.Map(0.5f, 0.5f), 600, 450, "finger slid into the band stays at the seam");
            Assert(m.SeamScreenX == 600, "seam position: " + m.SeamScreenX);
            PhoneAreaFilter bandFilter = new PhoneAreaFilter();
            TouchFrame inBand = bandFilter.Process(TouchFrame.Create(FrameType.Down, 3,
                new Contact(3, 0.5f, 0.5f, 0.5f)), m);
            Assert(inBand.Type == FrameType.Move && inBand.Contacts.Length == 0, "touch starting in band is ignored");
            TouchFrame beside = bandFilter.Process(TouchFrame.Create(FrameType.Down, 4,
                new Contact(3, 0.5f, 0.5f, 0.5f), new Contact(4, 0.2f, 0.5f, 0.5f)), m);
            Assert(beside.Type == FrameType.Down && beside.Contacts.Length == 1 && beside.Contacts[0].Id == 4,
                "touch beside the band passes");
            // Drags that cross the band keep the formula of the side they started on.
            PhoneAreaFilter dragFilter = new PhoneAreaFilter();
            TouchFrame left = dragFilter.Process(TouchFrame.Create(FrameType.Down, 5,
                new Contact(5, 0.3f, 0.5f, 0.5f)), m);
            AssertPoint(m.MapJoined(left.Contacts[0].X, 0.5f), 475, 450, "left start");
            TouchFrame across = dragFilter.Process(TouchFrame.Create(FrameType.Move, 255,
                new Contact(5, 0.5f, 0.5f, 0.5f)), m);
            AssertPoint(m.MapJoined(across.Contacts[0].X, 0.5f), 724, 450, "left finger keeps moving inside the band");
            across = dragFilter.Process(TouchFrame.Create(FrameType.Move, 255,
                new Contact(5, 0.7f, 0.5f, 0.5f)), m);
            AssertPoint(m.MapJoined(across.Contacts[0].X, 0.5f), 974, 450, "left finger continues past the band");
            TouchFrame right = dragFilter.Process(TouchFrame.Create(FrameType.Down, 6,
                new Contact(5, 0.7f, 0.5f, 0.5f), new Contact(6, 0.7f, 0.5f, 0.5f)), m);
            AssertPoint(m.MapJoined(right.Contacts[1].X, 0.5f), 724, 450, "right start");
            right = dragFilter.Process(TouchFrame.Create(FrameType.Move, 255,
                new Contact(5, 0.7f, 0.5f, 0.5f), new Contact(6, 0.5f, 0.5f, 0.5f)), m);
            AssertPoint(m.MapJoined(right.Contacts[1].X, 0.5f), 475, 450, "right finger moves left inside the band");

            // Joined surface is 80% as wide: 2.5 * 0.8 = 2.0 matches the window, so nothing is cropped.
            band.Mode = AspectMode.CropPhone;
            band.PhoneAspect = 2.5;
            m = AreaLayout.Compute(window, band);
            Assert(Math.Abs(m.PhoneW - 1) < 1e-9 && Math.Abs(m.PhoneH - 1) < 1e-9, "band narrows the phone aspect");

            // Vibration detection from dumpsys output.
            DateTime t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            const string idle = "CurrentVibration: null\n  Vibrations:\n    10-24 01:00:00.000 | foo duration: 50ms\n";
            const string running = "CurrentVibration:\n    Vibration:\n      status = running\n      createTime = 10-24 01:00:05.000\n";
            const string added = idle + "    10-24 01:00:06.000 | foo duration: 200ms\n";
            VibrationTracker tracker = new VibrationTracker();
            Assert(!tracker.Update(idle, t0), "old history is not replayed");
            Assert(tracker.Update(running, t0), "running vibration detected");
            Assert(tracker.Update(added, t0), "new short vibration replayed");
            Assert(tracker.Update(added, t0.AddMilliseconds(150)), "replay lasts its duration");
            Assert(!tracker.Update(added, t0.AddMilliseconds(250)), "replay ends");
            VibrationTracker legacy = new VibrationTracker();
            Assert(!legacy.Update("  mCurrentVibration=null\n", t0), "legacy idle");
            Assert(legacy.Update("  mCurrentVibration=Vibration{mStartTime=1}\n", t0), "legacy running");
            Assert(legacy.Update("  mCurrentVibration=null\n    startTime: 1, effect: OneShot{mTiming=80}\n", t0.AddMilliseconds(10)),
                "legacy new history entry replayed");

            Console.WriteLine("Self-test passed: ABI layouts, STP1 validation, tap timing, area/ratio layout, phone band filter, ignored band, vibration.");
        }

        private static void TestTapTiming(MapResult map)
        {
            double time = 0;
            int ups = 0;
            TouchInjector injector = new TouchInjector(10, delegate { return time; },
                delegate(uint count, Native.POINTER_TOUCH_INFO[] batch)
                {
                    for (int i = 0; i < count; i++)
                        if ((batch[i].pointerInfo.pointerFlags & Native.POINTER_FLAG_UP) != 0) ups++;
                    return true;
                });
            Contact a = new Contact(1, 0.2f, 0.4f, 1);
            Contact b = new Contact(2, 0.8f, 0.4f, 1);
            injector.Apply(TouchFrame.Create(FrameType.Down, 1, a), map);
            time = 5;
            injector.Apply(TouchFrame.Create(FrameType.Up, 1, a), map);
            Assert(injector.PendingWaitMicros() == 35000 && ups == 0, "Short tap deadline.");
            time = 10;
            injector.Apply(TouchFrame.Create(FrameType.Down, 2, b), map);
            Assert(injector.ActiveCount == 2, "Second tap blocked.");
            time = 40;
            injector.FlushPendingUps(null);
            Assert(ups == 1 && injector.ActiveCount == 1, "Wrong pending release.");
            injector.Apply(TouchFrame.Create(FrameType.Up, 2, b), map);
            time = 41;
            injector.Apply(TouchFrame.Create(FrameType.Down, 2, b), map);
            Assert(ups == 2 && injector.ActiveCount == 1 && injector.PendingWaitMicros() == -1, "Pointer reuse.");
            injector.CancelAll();
            Assert(ups == 3 && injector.ActiveCount == 0, "Cancel left a contact.");
        }

        private static void AssertPoint(Native.POINT p, int x, int y, string what)
        {
            Assert(p.X == x && p.Y == y, what + ": expected " + x + "," + y + " got " + p.X + "," + p.Y);
        }

        private static void AssertRect(Native.RECT r, int l, int t, int right, int b, string what)
        {
            Assert(r.Left == l && r.Top == t && r.Right == right && r.Bottom == b,
                what + ": got " + r.Left + "," + r.Top + "," + r.Right + "," + r.Bottom);
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Self-test failed: " + message);
        }

        private static void WriteUInt32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteSingle(byte[] data, int offset, float value)
        {
            Array.Copy(BitConverter.GetBytes(value), 0, data, offset, 4);
        }
    }
}
