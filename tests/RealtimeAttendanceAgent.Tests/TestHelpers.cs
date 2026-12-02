using System;
using System.Globalization;
using System.IO;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>A folder of its own under %TEMP% for one test, deleted afterwards.</summary>
    internal sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "raa-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string File(string name)
        {
            return System.IO.Path.Combine(Path, name);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static class Punches
    {
        /// <summary>A punch of machine user <paramref name="user"/> at "yyyy-MM-dd HH:mm:ss".</summary>
        public static PunchDto At(string user, string time, int verifyMode = 1)
        {
            return new PunchDto
            {
                MachineUserId = user,
                Time = DateTime.ParseExact(time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                VerifyMode = verifyMode
            };
        }
    }
}
