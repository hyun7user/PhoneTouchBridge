using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading;

namespace PhoneTouchBridge
{
    internal sealed class AdbResult
    {
        public int ExitCode;
        public string Output;
        public bool Ok { get { return ExitCode == 0; } }
    }

    internal sealed class AdbDevice
    {
        public string Serial;
        public string State;
        public bool IsNetwork { get { return Serial.IndexOf(':') >= 0 || Serial.IndexOf("_adb-tls-", StringComparison.Ordinal) >= 0; } }
        public bool IsEmulator { get { return Serial.StartsWith("emulator-", StringComparison.Ordinal) || Serial.StartsWith("127.0.0.1:", StringComparison.Ordinal); } }
    }

    // Runs adb.exe without a console window.
    internal sealed class Adb
    {
        public const string PlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
        private readonly string path;

        public Adb(string path) { this.path = path; }

        public string Path { get { return path; } }

        public AdbResult Run(int timeoutMs, params string[] args)
        {
            StringBuilder arguments = new StringBuilder();
            foreach (string arg in args)
            {
                if (arguments.Length > 0) arguments.Append(' ');
                arguments.Append(Quote(arg));
            }
            ProcessStartInfo info = new ProcessStartInfo(path, arguments.ToString());
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            using (Process process = new Process())
            {
                process.StartInfo = info;
                StringBuilder output = new StringBuilder();
                object sync = new object();
                DataReceivedEventHandler append = delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (sync) output.AppendLine(e.Data);
                };
                process.OutputDataReceived += append;
                process.ErrorDataReceived += append;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    lock (sync) return new AdbResult { ExitCode = -1, Output = output + "(adb timed out)" };
                }
                process.WaitForExit();
                lock (sync) return new AdbResult { ExitCode = process.ExitCode, Output = output.ToString().Trim() };
            }
        }

        public List<AdbDevice> Devices()
        {
            List<AdbDevice> result = new List<AdbDevice>();
            AdbResult list = Run(10000, "devices");
            if (!list.Ok) return result;
            foreach (string raw in list.Output.Split('\n'))
            {
                string line = raw.Trim();
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                result.Add(new AdbDevice { Serial = line.Substring(0, tab), State = line.Substring(tab + 1).Trim() });
            }
            return result;
        }

        private static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        }

        public static string DownloadFolder
        {
            get
            {
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PhoneTouchBridge");
            }
        }

        // Existing adb first: next to the exe, previously downloaded, PATH, then the usual manual install.
        public static string Find()
        {
            List<string> candidates = new List<string>();
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            candidates.Add(System.IO.Path.Combine(exeDir, "platform-tools\\adb.exe"));
            candidates.Add(System.IO.Path.Combine(DownloadFolder, "platform-tools\\adb.exe"));
            string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathVariable.Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                try { candidates.Add(System.IO.Path.Combine(dir.Trim().Trim('"'), "adb.exe")); }
                catch (ArgumentException) { }
            }
            candidates.Add("C:\\platform-tools\\adb.exe");
            string sdk = Environment.GetEnvironmentVariable("ANDROID_HOME");
            if (!String.IsNullOrEmpty(sdk)) candidates.Add(System.IO.Path.Combine(sdk, "platform-tools\\adb.exe"));
            candidates.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Android\\Sdk\\platform-tools\\adb.exe"));
            foreach (string candidate in candidates)
                if (File.Exists(candidate)) return candidate;
            return null;
        }

        // Downloads Google's platform-tools into %LOCALAPPDATA%\PhoneTouchBridge.
        public static string Download()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Directory.CreateDirectory(DownloadFolder);
            string zip = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "platform-tools-" + Process.GetCurrentProcess().Id + ".zip");
            string extract = System.IO.Path.Combine(DownloadFolder, "platform-tools-new");
            try
            {
                using (WebClient client = new WebClient()) client.DownloadFile(PlatformToolsUrl, zip);
                if (Directory.Exists(extract)) Directory.Delete(extract, true);
                ZipFile.ExtractToDirectory(zip, extract);
                string source = System.IO.Path.Combine(extract, "platform-tools");
                if (!File.Exists(System.IO.Path.Combine(source, "adb.exe")))
                    throw new InvalidDataException("The download did not contain adb.exe.");
                string target = System.IO.Path.Combine(DownloadFolder, "platform-tools");
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(source, target);
                return System.IO.Path.Combine(target, "adb.exe");
            }
            finally
            {
                try { File.Delete(zip); } catch (IOException) { }
                try { if (Directory.Exists(extract)) Directory.Delete(extract, true); } catch (IOException) { }
            }
        }
    }
}
