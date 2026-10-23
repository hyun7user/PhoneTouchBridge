using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace PhoneTouchBridge
{
    // Collects Console output (there is no console window) for the log box and log.txt.
    internal sealed class LogWriter : TextWriter
    {
        private readonly ConcurrentQueue<string> pending = new ConcurrentQueue<string>();
        private readonly StringBuilder line = new StringBuilder();
        private readonly object sync = new object();
        private readonly StreamWriter file;

        public LogWriter()
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PhoneTouchBridge");
                Directory.CreateDirectory(folder);
                // One session per file keeps it small enough to attach to a bug report.
                file = new StreamWriter(Path.Combine(folder, "log.txt"), false, new UTF8Encoding(false));
                file.AutoFlush = true;
            }
            catch (IOException) { file = null; }
            catch (UnauthorizedAccessException) { file = null; }
        }

        public static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PhoneTouchBridge\\log.txt");
            }
        }

        public override Encoding Encoding { get { return Encoding.UTF8; } }

        public override void Write(char value)
        {
            lock (sync)
            {
                if (value == '\r') return;
                if (value != '\n')
                {
                    line.Append(value);
                    return;
                }
                string text = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
                line.Clear();
                pending.Enqueue(text);
                if (file != null)
                {
                    try { file.WriteLine(text); }
                    catch (IOException) { }
                }
            }
        }

        public bool TryTake(out string text)
        {
            return pending.TryDequeue(out text);
        }
    }
}
