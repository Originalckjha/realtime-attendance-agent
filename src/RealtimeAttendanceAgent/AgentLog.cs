using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace RealtimeAttendanceAgent
{
    /// <summary>Writes to the console and to agent.log (kept to about 1 MB: the previous part is agent.old.log).</summary>
    internal sealed class AgentLog
    {
        private const long MaxBytes = 1024 * 1024;
        private readonly string _path;

        public AgentLog(string path)
        {
            _path = path;
        }

        public string FilePath
        {
            get { return _path; }
        }

        public void Info(string message)
        {
            Write("INFO ", message);
        }

        public void Error(string message)
        {
            Write("ERROR", message);
        }

        private void Write(string level, string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + level + " " + message;
            Console.WriteLine(line);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                var file = new FileInfo(_path);
                if (file.Exists && file.Length > MaxBytes)
                {
                    File.Copy(_path, Path.Combine(file.DirectoryName, "agent.old.log"), true);
                    File.Delete(_path);
                }
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
                // The console line is enough when the log file is busy.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
