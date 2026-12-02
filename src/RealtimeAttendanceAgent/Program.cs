using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// Realtime Attendance Agent: reads the punches from a Realtime biometric attendance machine on the local network
    /// and delivers the new ones to the output its settings name: a CSV file, a web address (JSON) or HRHub.
    /// <para>
    /// When nothing answers at the machine's saved address (a router may give it a new one after a power cut), the agent
    /// looks for it on this PC's network, recognises it by its serial number and saves its new address in settings.json
    /// (see <see cref="MachineReader"/>). The log is agent.log next to the settings file. Exit code 0 = done, 1 = failed,
    /// 2 = bad settings or arguments. The agent has no window (the scheduled task runs it quietly); from PowerShell pipe
    /// it so the prompt waits: <c>&amp; .\RealtimeAttendanceAgent.exe test | Out-Host</c>.
    /// </para>
    /// </summary>
    internal static class Program
    {
        internal const string Usage =
            "Usage: RealtimeAttendanceAgent.exe [command] [options]\n" +
            "  poll                  the scheduled run: csv and webhook deliver the new punches; hrhub checks in with\n" +
            "                        HRHub and sends the punches when HRHub asks\n" +
            "  sync                  read the machine and deliver the new punches now (the default command)\n" +
            "  sync --from DATE      deliver every punch from DATE (yyyy-MM-dd) on, also those delivered before\n" +
            "  test                  check the machine and the output; delivers no punches\n" +
            "  pair --url URL --code CODE\n" +
            "                        hrhub: connect this PC to HRHub with a pairing code (writes the settings)\n" +
            "  help | version\n" +
            "Options:\n" +
            "  --settings PATH       the settings file (default %LOCALAPPDATA%\\RealtimeAttendanceAgent\\settings.json)\n" +
            "  --name NAME           hrhub: this PC's name as HRHub shows it (default the computer name)\n" +
            "The log is agent.log next to the settings file.";

        private const string UsageLine = "Use: poll | sync [--from yyyy-MM-dd] | test | pair --url URL --code CODE | help [--settings PATH] [--name NAME]";

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        private static int Main(string[] args)
        {
            // A windowless program started from a terminal writes to that terminal.
            if (!Console.IsOutputRedirected) AttachConsole(-1);

            string command = (FirstCommand(args) ?? "sync").ToLowerInvariant();
            if (command == "version" || args.Contains("--version"))
            {
                Console.WriteLine(AgentInfo.Version());
                return 0;
            }
            if (command == "help" || args.Any(a => a == "--help" || a == "-h" || a == "/?"))
            {
                Console.WriteLine(AgentInfo.ProductName + " " + AgentInfo.Version() + Environment.NewLine + Usage.Replace("\n", Environment.NewLine, StringComparison.Ordinal));
                return 0;
            }

            string settingsPath;
            try
            {
                settingsPath = Path.GetFullPath(Option(args, "--settings") ?? AgentSettings.DefaultPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                Console.Error.WriteLine("--settings needs the path of the settings file: " + ex.Message);
                return 2;
            }
            string pcName = CleanName(Option(args, "--name")) ?? Environment.MachineName;
            var log = new AgentLog(Path.Combine(Path.GetDirectoryName(settingsPath), "agent.log"));

            // The scheduled task starts the agent every few minutes, and someone may run it by hand: never two at once
            // with the same settings (and so the same machine and output).
            using (var single = new Mutex(false, @"Local\RealtimeAttendanceAgent." + PathHash(settingsPath)))
            {
                bool owned;
                try
                {
                    owned = single.WaitOne(TimeSpan.Zero);
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }
                if (!owned)
                {
                    if (command != "poll") log.Info("Another copy of the agent is already running with these settings; this one stops.");
                    return 0;
                }

                try
                {
                    return Run(command, args, settingsPath, pcName, log);
                }
                catch (SettingsException ex)
                {
                    log.Error(ex.Message);
                    return 2;
                }
                catch (AgentException ex)
                {
                    log.Error(ex.Message);
                    return 1;
                }
                catch (Exception ex)
                {
                    log.Error("Unexpected error: " + ex);
                    return 1;
                }
                finally
                {
                    single.ReleaseMutex();
                }
            }
        }

        private static int Run(string command, string[] args, string settingsPath, string pcName, AgentLog log)
        {
            if (command == "pair")
            {
                return HRHubCommands.PairAsync(settingsPath, Option(args, "--url"), Option(args, "--code"), pcName, log).GetAwaiter().GetResult();
            }

            AgentSettings settings = AgentSettings.Load(settingsPath);
            bool hrhub = settings.OutputKind == OutputKind.HRHub;
            switch (command)
            {
                case "sync":
                    DateTime? from = ParseDate(Option(args, "--from"));
                    return hrhub
                        ? HRHubCommands.SyncCommandAsync(settings, from, log).GetAwaiter().GetResult()
                        : DeliverAsync(settings, from, log, false).GetAwaiter().GetResult();
                case "poll":
                    return hrhub
                        ? HRHubCommands.PollAsync(settings, pcName, log).GetAwaiter().GetResult()
                        : DeliverAsync(settings, null, log, true).GetAwaiter().GetResult();
                case "test":
                    return hrhub
                        ? HRHubCommands.TestAsync(settings, log).GetAwaiter().GetResult()
                        : TestOutputAsync(settings, log).GetAwaiter().GetResult();
                default:
                    log.Error("Unknown command '" + command + "'. " + UsageLine);
                    return 2;
            }
        }

        // ================================================================== csv and webhook

        /// <summary>
        /// Reads the machine and delivers the punches the output does not have yet (see <see cref="PunchDelivery"/>).
        /// sync logs every step; the scheduled run (poll) logs one line when it delivered punches, and a failure at most
        /// once an hour.
        /// </summary>
        private static async Task<int> DeliverAsync(AgentSettings settings, DateTime? from, AgentLog log, bool scheduled)
        {
            string marker = Path.Combine(settings.Folder, "poll-error.txt");
            DateTime now = DateTime.Now;
            try
            {
                MachineReading reading = MachineReader.Read(settings, log, !scheduled);
                using (IPunchOutput output = PunchOutputs.Create(settings, log))
                {
                    DeliveryReport report = await PunchDelivery.RunAsync(output, reading, settings.Folder, from, settings.FirstDeliveryFrom(now.Date), now);
                    string summary = string.Format(CultureInfo.InvariantCulture,
                        "{0} new punch(es) delivered to {1} (machine {2} at {3}:{4}, {5} punch(es) read in {6} ms).",
                        report.Delivered, output.Name, reading.Serial, settings.MachineIp, settings.MachinePort, report.Read, reading.ElapsedMilliseconds);
                    if (!scheduled)
                    {
                        if (from.HasValue)
                        {
                            log.Info("Delivered every punch from " + from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " on, also those delivered before.");
                        }
                        else if (report.Restarted)
                        {
                            log.Info("First delivery to " + output.Name + " from this machine: punches from " + report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " on.");
                        }
                        log.Info(summary);
                    }
                    else if (report.Delivered > 0)
                    {
                        log.Info(summary);
                    }
                    if (report.FutureDated > 0) WarnAboutClock(settings, report.FutureDated, log, scheduled);
                }
            }
            catch (AgentException ex) when (scheduled)
            {
                // Scheduled every few minutes: note a failure at most once an hour.
                if (!File.Exists(marker) || DateTime.Now - File.GetLastWriteTime(marker) > TimeSpan.FromHours(1))
                {
                    log.Error(ex.Message + " (Scheduled runs log this at most once an hour.)");
                    TryWriteMarker(marker);
                }
                return 1;
            }

            if (scheduled && File.Exists(marker))
            {
                TryDeleteMarker(marker);
                log.Info("Delivering works again.");
            }
            return 0;
        }

        /// <summary>test: reads the machine and checks the output, and says what the next sync would deliver. Delivers no punches.</summary>
        private static async Task<int> TestOutputAsync(AgentSettings settings, AgentLog log)
        {
            MachineReading reading = MachineReader.Read(settings, log, true);
            LogNewestPunch(reading, log);
            using (IPunchOutput output = PunchOutputs.Create(settings, log))
            {
                log.Info(await output.CheckAsync(reading.Serial));
                DateTime now = DateTime.Now;
                DeliveryPlan plan = PunchDelivery.Plan(reading.Punches, AgentState.Load(settings.Folder).Delivery, output.Target, reading.Serial, null,
                    settings.FirstDeliveryFrom(now.Date), now);
                log.Info(string.Format(CultureInfo.InvariantCulture, "The next sync delivers {0} punch(es){1}.", plan.Punches.Count,
                    plan.Restarted ? " (the first delivery from this machine: punches from " + plan.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " on)" : string.Empty));
                if (plan.FutureDated > 0) WarnAboutClock(settings, plan.FutureDated, log, false);
            }
            log.Info("Test passed: the agent can read the machine and deliver to the output. No punches were delivered.");
            return 0;
        }

        /// <summary>Punches dated in the future come from a machine clock set wrong; scheduled runs say so at most once an hour.</summary>
        private static void WarnAboutClock(AgentSettings settings, int count, AgentLog log, bool scheduled)
        {
            AgentState state = AgentState.Load(settings.Folder);
            if (scheduled && !state.MayWarnAboutClock(DateTime.UtcNow)) return;
            log.Error(string.Format(CultureInfo.InvariantCulture,
                "{0} punch(es) on the machine are dated more than a day after this PC's clock, so they are not delivered. Check the machine's date and time{1}.",
                count, scheduled ? " (scheduled runs repeat this at most once an hour)" : string.Empty));
            state.LastClockWarningUtc = DateTime.UtcNow;
            state.Save(settings.Folder);
        }

        // =================================================================== helpers

        internal static void LogNewestPunch(MachineReading reading, AgentLog log)
        {
            PunchDto newest = reading.Punches.OrderBy(p => p.Time).LastOrDefault();
            if (newest != null)
            {
                log.Info(string.Format(CultureInfo.InvariantCulture, "Newest punch on the machine: user {0} at {1:yyyy-MM-dd HH:mm:ss}.", newest.MachineUserId, newest.Time));
            }
        }

        /// <summary>Notes the time of a failure (scheduled runs log failures at most once an hour).</summary>
        internal static void TryWriteMarker(string path)
        {
            try
            {
                File.WriteAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        internal static void TryDeleteMarker(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string CleanName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string clean = name.Trim();
            return clean.Length > 60 ? clean.Substring(0, 60) : clean;
        }

        /// <summary>A short hash of the settings path, so that the single-copy lock is per settings file.</summary>
        private static string PathHash(string path)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
            return Convert.ToHexString(hash, 0, 8);
        }

        /// <summary>The first argument that is neither an option (--name) nor an option's value.</summary>
        internal static string FirstCommand(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    i++;   // skip the option's value
                    continue;
                }
                return args[i];
            }
            return null;
        }

        internal static string Option(string[] args, string name)
        {
            int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        internal static DateTime? ParseDate(string text)
        {
            if (text == null) return null;
            DateTime date;
            if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                throw new SettingsException("--from needs a date as yyyy-MM-dd, e.g. 2026-11-01.");
            }
            return date;
        }
    }
}
