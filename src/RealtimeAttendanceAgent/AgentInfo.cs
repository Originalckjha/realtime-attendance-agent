using System;

namespace RealtimeAttendanceAgent
{
    /// <summary>The agent's name and version, as it reports them to the outputs and in the log.</summary>
    internal static class AgentInfo
    {
        public const string ProductName = "Realtime Attendance Agent";

        /// <summary>Major and minor version, e.g. "1.0".</summary>
        public static string Version()
        {
            return typeof(AgentInfo).Assembly.GetName().Version.ToString(2);
        }

        /// <summary>The agent and the PC it runs on, e.g. "Realtime Attendance Agent 1.0 on OFFICE-PC".</summary>
        public static string Name()
        {
            return ProductName + " " + Version() + " on " + Environment.MachineName;
        }

        /// <summary>The User-Agent header of the agent's web requests.</summary>
        public static string UserAgent()
        {
            return "RealtimeAttendanceAgent/" + Version();
        }
    }
}
