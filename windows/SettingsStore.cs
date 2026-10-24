using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace PhoneTouchBridge
{
    internal sealed class StoredSettings
    {
        public MappingSettings Mapping = new MappingSettings();
        // 0 = use the ratio detected from the phone at launch.
        public double PhoneAspectOverride;
        // Keep the outline visible all the time (for adjusting); otherwise it only flashes on connect/disconnect.
        public bool ShowOverlay;
        public string TargetProcess;
        public string TargetTitle;
        public ConnectionMode Mode = ConnectionMode.Usb;
        // Last Wi-Fi ADB address (ip:port) of the phone.
        public string WirelessAddress;
        // "serial:sha256" of the phone app last installed, to skip reinstalling on every start.
        public string InstalledApk;
        // Relay emulator vibration to the phone; off by default.
        public bool HapticsEnabled;
        // Emulator adb address (ip:port); empty finds it automatically.
        public string EmulatorAdb;
    }

    // Plain key=value file in %APPDATA%\PhoneTouchBridge; unknown or broken values fall back to defaults.
    internal static class SettingsStore
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        public static string FilePath
        {
            get
            {
                string folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneTouchBridge");
                return Path.Combine(folder, "settings.ini");
            }
        }

        public static StoredSettings Load()
        {
            StoredSettings result = new StoredSettings();
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return result;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int split = line.IndexOf('=');
                    if (split > 0) values[line.Substring(0, split).Trim()] = line.Substring(split + 1).Trim();
                }
            }
            catch (IOException) { return result; }
            catch (UnauthorizedAccessException) { return result; }

            MappingSettings m = result.Mapping;
            m.AutoRenderArea = GetBool(values, "autoRenderArea", true);
            m.MarginLeft = GetDouble(values, "marginLeft", 0);
            m.MarginTop = GetDouble(values, "marginTop", 0);
            m.MarginRight = GetDouble(values, "marginRight", 0);
            m.MarginBottom = GetDouble(values, "marginBottom", 0);
            int mode = (int)GetDouble(values, "aspectMode", 0);
            m.Mode = Enum.IsDefined(typeof(AspectMode), mode) ? (AspectMode)mode : AspectMode.Stretch;
            m.BandEnabled = GetBool(values, "bandEnabled", false);
            m.BandCenter = GetDouble(values, "bandCenter", 50);
            m.BandWidth = GetDouble(values, "bandWidth", 20);
            result.PhoneAspectOverride = GetDouble(values, "phoneAspect", 0);
            result.ShowOverlay = GetBool(values, "showOverlayAlways", false);
            string value;
            if (values.TryGetValue("targetProcess", out value) && value.Length > 0) result.TargetProcess = value;
            if (values.TryGetValue("targetTitle", out value) && value.Length > 0) result.TargetTitle = value;
            result.Mode = GetDouble(values, "connection", 0) == 1 ? ConnectionMode.Wireless : ConnectionMode.Usb;
            if (values.TryGetValue("wirelessAddress", out value) && value.Length > 0) result.WirelessAddress = value;
            if (values.TryGetValue("installedApk", out value) && value.Length > 0) result.InstalledApk = value;
            result.HapticsEnabled = GetBool(values, "haptics", false);
            if (values.TryGetValue("emulatorAdb", out value) && value.Length > 0) result.EmulatorAdb = value;
            return result;
        }

        public static void Save(StoredSettings settings)
        {
            MappingSettings m = settings.Mapping;
            StringBuilder text = new StringBuilder();
            Append(text, "autoRenderArea", m.AutoRenderArea ? "1" : "0");
            Append(text, "marginLeft", m.MarginLeft.ToString("0.###", Invariant));
            Append(text, "marginTop", m.MarginTop.ToString("0.###", Invariant));
            Append(text, "marginRight", m.MarginRight.ToString("0.###", Invariant));
            Append(text, "marginBottom", m.MarginBottom.ToString("0.###", Invariant));
            Append(text, "aspectMode", ((int)m.Mode).ToString(Invariant));
            Append(text, "bandEnabled", m.BandEnabled ? "1" : "0");
            Append(text, "bandCenter", m.BandCenter.ToString("0.###", Invariant));
            Append(text, "bandWidth", m.BandWidth.ToString("0.###", Invariant));
            Append(text, "phoneAspect", settings.PhoneAspectOverride.ToString("0.####", Invariant));
            Append(text, "showOverlayAlways", settings.ShowOverlay ? "1" : "0");
            Append(text, "targetProcess", settings.TargetProcess ?? "");
            Append(text, "targetTitle", settings.TargetTitle ?? "");
            Append(text, "connection", ((int)settings.Mode).ToString(Invariant));
            Append(text, "wirelessAddress", settings.WirelessAddress ?? "");
            Append(text, "installedApk", settings.InstalledApk ?? "");
            Append(text, "haptics", settings.HapticsEnabled ? "1" : "0");
            Append(text, "emulatorAdb", settings.EmulatorAdb ?? "");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, text.ToString(), new UTF8Encoding(false));
            }
            catch (IOException ex) { Console.WriteLine("Could not save settings: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Console.WriteLine("Could not save settings: " + ex.Message); }
        }

        private static void Append(StringBuilder text, string key, string value)
        {
            // Titles cannot contain line breaks in practice; strip them so the file stays line-based.
            text.Append(key).Append('=').Append(value.Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
        }

        private static double GetDouble(Dictionary<string, string> values, string key, double fallback)
        {
            string text;
            double value;
            if (values.TryGetValue(key, out text)
                && Double.TryParse(text, NumberStyles.Float, Invariant, out value)
                && !Double.IsNaN(value) && !Double.IsInfinity(value))
                return value;
            return fallback;
        }

        private static bool GetBool(Dictionary<string, string> values, string key, bool fallback)
        {
            string text;
            if (!values.TryGetValue(key, out text)) return fallback;
            return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
