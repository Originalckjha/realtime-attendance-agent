using System;
using System.IO;
using System.Text.Json;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// What the agent remembers between runs, in agent-state.json next to its settings (nothing secret): what the csv or
    /// webhook output has delivered, when it last looked for the machine on the network without finding it, and (hrhub)
    /// when it last sent the punches.
    /// </summary>
    internal sealed class AgentState
    {
        public const string FileName = "agent-state.json";

        /// <summary>After a search that found nothing, the agent does not search again for this long (it only tries the saved address).</summary>
        public static readonly TimeSpan SearchPause = TimeSpan.FromMinutes(30);

        /// <summary>With an HRHub that does not schedule the syncs itself, the agent sends the punches at least this often.</summary>
        public static readonly TimeSpan OwnSyncEvery = TimeSpan.FromHours(12);

        /// <summary>Scheduled runs repeat a warning about the machine's clock at most this often.</summary>
        public static readonly TimeSpan ClockWarningEvery = TimeSpan.FromHours(1);

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

        /// <summary>What the csv or webhook output has delivered (see <see cref="PunchDelivery"/>).</summary>
        public DeliveryState Delivery { get; set; }

        /// <summary>hrhub: when the agent last sent the punches successfully (UTC).</summary>
        public DateTime? LastSyncUtc { get; set; }

        /// <summary>When a search for the machine on this PC's network last found nothing (UTC).</summary>
        public DateTime? LastSearchFailedUtc { get; set; }

        /// <summary>When the agent last warned about punches dated in the future (UTC).</summary>
        public DateTime? LastClockWarningUtc { get; set; }

        /// <summary>Whether the agent may search the network for the machine now (not within <see cref="SearchPause"/> of a failed search).</summary>
        public bool MaySearch(DateTime utcNow)
        {
            return !LastSearchFailedUtc.HasValue || utcNow - LastSearchFailedUtc.Value >= SearchPause || LastSearchFailedUtc.Value > utcNow;
        }

        /// <summary>Whether the agent should send the punches on its own (an HRHub that does not schedule syncs).</summary>
        public bool NeedsOwnSync(DateTime utcNow)
        {
            return !LastSyncUtc.HasValue || utcNow - LastSyncUtc.Value >= OwnSyncEvery || LastSyncUtc.Value > utcNow;
        }

        /// <summary>Whether a scheduled run should repeat the warning about the machine's clock now.</summary>
        public bool MayWarnAboutClock(DateTime utcNow)
        {
            return !LastClockWarningUtc.HasValue || utcNow - LastClockWarningUtc.Value >= ClockWarningEvery || LastClockWarningUtc.Value > utcNow;
        }

        /// <summary>The state in <paramref name="folder"/>; a missing or unreadable file gives an empty state.</summary>
        public static AgentState Load(string folder)
        {
            try
            {
                string path = Path.Combine(folder, FileName);
                if (!File.Exists(path)) return new AgentState();
                return JsonSerializer.Deserialize<AgentState>(File.ReadAllText(path), Json) ?? new AgentState();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is NotSupportedException)
            {
                return new AgentState();
            }
        }

        /// <summary>Saves the state (whole file, replaced at once). Returns false when it could not be written.</summary>
        public bool Save(string folder)
        {
            try
            {
                string path = Path.Combine(folder, FileName);
                string temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
                File.Move(temp, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
