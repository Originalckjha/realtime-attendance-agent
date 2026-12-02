using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// Reads the machine at its saved address. When nothing answers there within a few seconds, or no address is saved
    /// yet, the agent first looks for it on this PC's network (<see cref="FindMachine"/>), unless a search found nothing
    /// in the last half hour (a laptop away from the office does not keep searching someone else's network). If the
    /// search finds nothing, the saved address is still tried, and its error then also says where the agent looked.
    /// </summary>
    internal static class MachineReader
    {
        /// <summary>Time for the check that something answers at the machine's saved address (on the local network: milliseconds).</summary>
        private static readonly TimeSpan QuickCheck = TimeSpan.FromSeconds(3);

        /// <summary>Time per address while looking for the machine; <see cref="SearchParallel"/> addresses are tried at a time.</summary>
        private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(1);

        private const int SearchParallel = 128;

        public static MachineReading Read(AgentSettings settings, AgentLog log, bool verbose)
        {
            string folder = settings.Folder;
            AgentState state = AgentState.Load(folder);
            string note = null;
            string notFound = null;
            bool noAddress = string.IsNullOrEmpty(settings.MachineIp);
            if (noAddress || !MachineNetwork.PortAnswers(settings.MachineIp, settings.MachinePort, QuickCheck))
            {
                if (state.MaySearch(DateTime.UtcNow))
                {
                    note = FindMachine(settings, log, out notFound);
                    state.LastSearchFailedUtc = note == null ? DateTime.UtcNow : (DateTime?)null;
                    state.Save(folder);
                }
                else
                {
                    notFound = "A search of this PC's network " + Ago(state.LastSearchFailedUtc.Value) + " found no attendance machine (is this PC on the machine's network?); " +
                               "the agent searches again after " + AgentState.SearchPause.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes.";
                }
                if (note == null && string.IsNullOrEmpty(settings.MachineIp))
                {
                    throw new AgentException("This PC does not know where the attendance machine is. " + notFound +
                                             " Run Install-AttendanceAgent.ps1 again with -MachineIp (machine Menu > Comm shows the address), or set MachineIp in " + settings.FilePath + ".");
                }
            }

            var watch = Stopwatch.StartNew();
            MachineReading reading;
            try
            {
                reading = Sbxpc.Read(settings.MachineIp, settings.MachinePort, settings.MachineNumber, settings.MachinePassword);
            }
            catch (MachineConnectException ex) when (notFound != null)
            {
                throw new AgentException(ex.Message + " " + notFound);
            }
            reading.ElapsedMilliseconds = watch.ElapsedMilliseconds;

            string serial = CleanSerial(reading.Serial);
            reading.Serial = serial ?? AddressName(settings.MachineIp);
            reading.Note = note;
            if (verbose)
            {
                log.Info(string.Format(CultureInfo.InvariantCulture, "Attendance machine {0} at {1}:{2}: {3} punch(es) read in {4} ms{5}.",
                    reading.Serial, settings.MachineIp, settings.MachinePort, reading.Punches.Count, reading.ElapsedMilliseconds,
                    reading.InvalidDates > 0 ? ", " + reading.InvalidDates + " with an impossible date skipped" : string.Empty));
            }
            RememberSerial(settings, serial, log);
            return reading;
        }

        /// <summary>
        /// Looks for the machine on this PC's network, on its port and on Realtime's default port 5005. Every device that
        /// accepts a connection there is asked for its serial number (read-only); the one with the serial number the
        /// agent saw last time is the machine, and its new address is saved in settings.json. Returns the note for the
        /// log and HRHub, or null when the machine was not found (then <paramref name="notFound"/> says where the agent looked).
        /// </summary>
        private static string FindMachine(AgentSettings settings, AgentLog log, out string notFound)
        {
            bool known = !string.IsNullOrEmpty(settings.MachineIp);
            string oldAddress = known ? settings.MachineIp + ":" + settings.MachinePort : null;
            IPAddress saved = null;
            if (known) IPAddress.TryParse(settings.MachineIp, out saved);
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(MachineNetwork.LocalNetworks(), saved);
            int[] ports = MachineNetwork.PortsToTry(settings.MachinePort);
            string scope = MachineNetwork.Describe(hosts) + ", port " + string.Join(" or ", ports);
            if (hosts.Count == 0)
            {
                notFound = "This PC is on no network the agent can search for it.";
                log.Info((known ? "The attendance machine does not answer at " + oldAddress : "The attendance machine's address is not known yet") + ", and this PC is on no network to look for it on.");
                return null;
            }

            log.Info((known ? "The attendance machine does not answer at " + oldAddress + "." : "The attendance machine's address is not known yet.") +
                     " Looking for it on this PC's network (" + scope + ")...");
            var watch = Stopwatch.StartNew();
            List<IPEndPoint> endpoints = hosts
                .SelectMany(host => ports.Select(port => new IPEndPoint(host, port)))
                .Where(e => !(saved != null && e.Address.Equals(saved) && e.Port == settings.MachinePort))
                .ToList();
            List<IPEndPoint> open = MachineNetwork.ProbeAsync(endpoints, SearchTimeout, SearchParallel).GetAwaiter().GetResult();

            var answered = new List<MachineCandidate>();
            foreach (IPEndPoint endpoint in open.OrderBy(e => e.Port == settings.MachinePort ? 0 : 1))
            {
                string serial;
                if (Sbxpc.TryReadSerial(endpoint.Address.ToString(), endpoint.Port, settings.MachineNumber, settings.MachinePassword, out serial))
                {
                    answered.Add(new MachineCandidate(endpoint.Address.ToString(), endpoint.Port, CleanSerial(serial)));
                }
            }

            MachineCandidate machine = MachineNetwork.Choose(answered, settings.MachineSerial);
            if (machine == null)
            {
                string others = answered.Count == 0 ? string.Empty : " Other devices answered as an attendance machine: " +
                    string.Join(", ", answered.Select(c => (c.Serial ?? "no serial number") + " at " + c.Address)) +
                    (string.IsNullOrEmpty(settings.MachineSerial)
                        ? " (to use one of them, run Install-AttendanceAgent.ps1 with its -MachineIp)."
                        : "; none is " + settings.MachineSerial + ", the machine this agent reads.");
                notFound = "The agent also looked for it on this PC's network (" + scope + ") and did not find it." + others;
                log.Info(string.Format(CultureInfo.InvariantCulture, "Not found on this PC's network ({0} ms).{1}", watch.ElapsedMilliseconds, others));
                return null;
            }

            settings.MachineIp = machine.Ip;
            settings.MachinePort = machine.Port;
            settings.MachineSerial = machine.Serial;
            notFound = null;
            try
            {
                SettingsFile.SaveMachine(settings.FilePath, machine.Ip, machine.Port, machine.Serial);
                log.Info(string.Format(CultureInfo.InvariantCulture, "Found the attendance machine {0} at {1} in {2} ms{3}. Its address is saved in {4}.",
                    machine.Serial, machine.Address, watch.ElapsedMilliseconds, known ? " (it was at " + oldAddress + ")" : string.Empty, settings.FilePath));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is JsonException)
            {
                log.Error("Found the attendance machine " + machine.Serial + " at " + machine.Address + ", but could not save its address in " +
                          settings.FilePath + ": " + ex.Message + " This run uses the new address; the next one looks again.");
            }
            return known
                ? "The attendance machine had moved from " + oldAddress + " to " + machine.Address + "; this PC found it there and uses the new address from now on."
                : "This PC found the attendance machine at " + machine.Address + ".";
        }

        /// <summary>Keeps the machine's serial number in settings.json, so that the agent recognises the machine if its address changes.</summary>
        private static void RememberSerial(AgentSettings settings, string serial, AgentLog log)
        {
            if (serial == null || string.Equals(settings.MachineSerial, serial, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                SettingsFile.SaveMachine(settings.FilePath, settings.MachineIp, settings.MachinePort, serial);
                settings.MachineSerial = serial;
                log.Info("Saved the machine's serial number " + serial + " in " + settings.FilePath + " (to recognise it if its address changes).");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is JsonException)
            {
                log.Error("Could not save the machine's serial number in " + settings.FilePath + ": " + ex.Message);
            }
        }

        /// <summary>The serial number as the outputs use it (letters, digits, '.', '_' and '-', up to 40), or null when the machine reported none.</summary>
        internal static string CleanSerial(string serial)
        {
            string clean = Regex.Replace((serial ?? string.Empty).Trim(), @"[^A-Za-z0-9._\-]", string.Empty);
            if (clean.Length == 0 || !char.IsLetterOrDigit(clean[0])) return null;
            return clean.Length > 40 ? clean.Substring(0, 40) : clean;
        }

        /// <summary>The name for a machine without a serial number: its address.</summary>
        internal static string AddressName(string ip)
        {
            string name = "MACHINE-" + Regex.Replace(ip ?? string.Empty, @"[^A-Za-z0-9.\-]", "-");
            return name.Length > 40 ? name.Substring(0, 40) : name;
        }

        private static string Ago(DateTime utc)
        {
            double minutes = Math.Max(0, (DateTime.UtcNow - utc).TotalMinutes);
            return minutes < 1 ? "just now" : Math.Round(minutes).ToString(CultureInfo.InvariantCulture) + " minute(s) ago";
        }
    }
}
