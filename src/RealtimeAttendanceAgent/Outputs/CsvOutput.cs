using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// The csv output: adds each new punch as a line to a CSV file (UTF-8, commas, Windows line ends, a header line):
    /// <code>
    /// Machine,User,Date,Time,VerifyMode
    /// RSS2025XXXXXXXX,101,2026-11-18,09:02:15,1
    /// </code>
    /// The agent only ever adds to the file. While another program holds it open for writing (Excel does), a delivery
    /// fails and the next run adds the punches.
    /// </summary>
    internal sealed class CsvOutput : IPunchOutput
    {
        public const string Header = "Machine,User,Date,Time,VerifyMode";

        private const string LineEnd = "\r\n";
        private static readonly char[] Special = { ',', '"', '\r', '\n' };
        private readonly string _path;

        public CsvOutput(string path)
        {
            _path = Path.GetFullPath(path);
        }

        public string Name
        {
            get { return _path; }
        }

        public string Target
        {
            get { return "csv:" + _path.ToUpperInvariant(); }
        }

        public int BatchSize
        {
            get { return 50000; }
        }

        public Task DeliverAsync(string machineSerial, IReadOnlyList<PunchDto> punches)
        {
            if (punches.Count == 0) return Task.CompletedTask;
            var lines = new StringBuilder();
            foreach (PunchDto punch in punches) lines.Append(Line(machineSerial, punch)).Append(LineEnd);

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                using (var file = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
                {
                    string start = string.Empty;
                    if (file.Length == 0)
                    {
                        start = Header + LineEnd;
                    }
                    else
                    {
                        // A last line without its line break (the file was edited by hand) is ended first.
                        file.Seek(-1, SeekOrigin.End);
                        if (file.ReadByte() != '\n') start = LineEnd;
                    }
                    byte[] bytes = new UTF8Encoding(false).GetBytes(start + lines);
                    file.Seek(0, SeekOrigin.End);
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
            }
            catch (IOException ex)
            {
                throw new AgentException("Could not add " + punches.Count.ToString(CultureInfo.InvariantCulture) + " punch(es) to " + _path + ": " + ex.Message +
                                         " If the file is open in Excel or another program, close it: the next run adds them.");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new AgentException("Could not add the punches to " + _path + ": " + ex.Message);
            }
            return Task.CompletedTask;
        }

        public Task<string> CheckAsync(string machineSerial)
        {
            try
            {
                if (File.Exists(_path))
                {
                    // Opened for writing and closed again: nothing changes.
                    using (new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                    }
                    return Task.FromResult("The punches go to " + _path + ".");
                }

                string folder = Path.GetDirectoryName(_path);
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, ".write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return Task.FromResult("The punches go to " + _path + " (a new file, created with the first punches).");
            }
            catch (IOException ex)
            {
                throw new AgentException("Cannot write to " + _path + ": " + ex.Message + " If the file is open in Excel or another program, close it.");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new AgentException("Cannot write to " + _path + ": " + ex.Message);
            }
        }

        /// <summary>One punch as a line of the file (without the line break).</summary>
        public static string Line(string machineSerial, PunchDto punch)
        {
            return Field(machineSerial) + "," + Field(punch.MachineUserId) + "," +
                   punch.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "," +
                   punch.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "," +
                   punch.VerifyMode.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>A value as a CSV field: quoted when it holds a comma, a quote or a line break.</summary>
        public static string Field(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.IndexOfAny(Special) < 0 ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        public void Dispose()
        {
        }
    }
}
