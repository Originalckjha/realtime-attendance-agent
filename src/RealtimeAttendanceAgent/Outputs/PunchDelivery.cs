using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>What the csv or webhook output has delivered from one machine (kept in agent-state.json).</summary>
    internal sealed class DeliveryState
    {
        /// <summary>The output it belongs to (<see cref="IPunchOutput.Target"/>).</summary>
        public string Target { get; set; }

        /// <summary>The machine's serial number.</summary>
        public string Machine { get; set; }

        /// <summary>The newest punch delivered (machine clock).</summary>
        public DateTime? Through { get; set; }

        /// <summary>The punches delivered from <see cref="PunchDelivery.Window"/> before <see cref="Through"/> on, as "user|yyyy-MM-ddTHH:mm:ss".</summary>
        public List<string> Recent { get; set; } = new List<string>();
    }

    /// <summary>The punches a delivery holds.</summary>
    internal sealed class DeliveryPlan
    {
        /// <summary>The state to record the delivered punches in (a new one when the delivery starts afresh).</summary>
        public DeliveryState State { get; set; }

        /// <summary>The punches to deliver, oldest first.</summary>
        public List<PunchDto> Punches { get; set; }

        /// <summary>The earliest punch time considered.</summary>
        public DateTime From { get; set; }

        /// <summary>True when the output has nothing from this machine yet (or it is another file, address or machine).</summary>
        public bool Restarted { get; set; }

        /// <summary>Punches dated more than <see cref="PunchDelivery.FutureLimit"/> after this PC's clock: not delivered.</summary>
        public int FutureDated { get; set; }
    }

    /// <summary>What a delivery did.</summary>
    internal sealed class DeliveryReport
    {
        public int Read { get; set; }
        public int Delivered { get; set; }
        public int FutureDated { get; set; }
        public bool Restarted { get; set; }
        public DateTime From { get; set; }
    }

    /// <summary>
    /// Which punches the csv and webhook outputs deliver: each punch once. The machine keeps every punch, so the agent
    /// remembers (in agent-state.json) the newest punch it delivered and every punch of the <see cref="Window"/> before
    /// it. A punch is new when it is later than that, or inside the window and not delivered yet: a punch the machine
    /// stores late, or one made after its clock was set back, still arrives, and nothing arrives twice.
    /// <list type="bullet">
    /// <item>The first delivery (and one to another file, address or machine) starts at <see cref="AgentSettings.FirstSyncFrom"/>.</item>
    /// <item><c>sync --from</c> delivers every punch from that date again, whatever was delivered before.</item>
    /// <item>Punches dated more than <see cref="FutureLimit"/> after this PC's clock come from a machine whose clock is
    ///       wrong: they are not delivered and do not move the newest punch, so the punches made once the clock is
    ///       right still arrive.</item>
    /// </list>
    /// </summary>
    internal static class PunchDelivery
    {
        /// <summary>How far back the agent remembers single punches (late punches, a clock set back).</summary>
        public static readonly TimeSpan Window = TimeSpan.FromDays(3);

        /// <summary>Punches dated further ahead of this PC's clock are taken for a wrong machine clock.</summary>
        public static readonly TimeSpan FutureLimit = TimeSpan.FromDays(1);

        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss";

        /// <summary>Which of <paramref name="punches"/> to deliver.</summary>
        /// <param name="saved">What was delivered so far (agent-state.json), or null.</param>
        /// <param name="target">The output (<see cref="IPunchOutput.Target"/>).</param>
        /// <param name="machine">The machine's serial number.</param>
        /// <param name="from">sync --from: every punch from this date, delivered or not.</param>
        /// <param name="firstFrom">Where the first delivery starts.</param>
        /// <param name="now">This PC's clock.</param>
        public static DeliveryPlan Plan(IEnumerable<PunchDto> punches, DeliveryState saved, string target, string machine, DateTime? from, DateTime firstFrom, DateTime now)
        {
            bool restarted = saved == null || !saved.Through.HasValue ||
                             !string.Equals(saved.Target, target, StringComparison.Ordinal) ||
                             !string.Equals(saved.Machine, machine, StringComparison.OrdinalIgnoreCase);
            DeliveryState state = restarted ? new DeliveryState { Target = target, Machine = machine } : saved;
            DateTime start = from ?? (restarted ? firstFrom : state.Through.Value - Window);
            var delivered = from.HasValue || restarted
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(state.Recent ?? new List<string>(), StringComparer.Ordinal);
            DateTime limit = now + FutureLimit;

            var chosen = new List<PunchDto>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            int future = 0;
            foreach (PunchDto punch in punches.OrderBy(p => p.Time).ThenBy(p => p.MachineUserId, StringComparer.Ordinal))
            {
                if (punch.Time > limit)
                {
                    future++;
                    continue;
                }
                if (punch.Time < start) continue;
                string key = Key(punch);
                if (delivered.Contains(key) || !keys.Add(key)) continue;   // delivered before, or stored twice on the machine
                chosen.Add(punch);
            }
            return new DeliveryPlan { State = state, Punches = chosen, From = start, Restarted = restarted, FutureDated = future };
        }

        /// <summary>Records delivered punches: the newest one, and the punches of the window before it.</summary>
        public static void Record(DeliveryState state, IEnumerable<PunchDto> delivered)
        {
            var recent = new HashSet<string>(state.Recent ?? new List<string>(), StringComparer.Ordinal);
            foreach (PunchDto punch in delivered)
            {
                recent.Add(Key(punch));
                if (!state.Through.HasValue || punch.Time > state.Through.Value) state.Through = punch.Time;
            }
            if (!state.Through.HasValue)
            {
                state.Recent = new List<string>();
                return;
            }

            DateTime keepFrom = state.Through.Value - Window;
            state.Recent = recent
                .Select(key => new { Key = key, Time = TimeOf(key) })
                .Where(k => k.Time.HasValue && k.Time.Value >= keepFrom)
                .OrderBy(k => k.Time.Value)
                .ThenBy(k => k.Key, StringComparer.Ordinal)
                .Select(k => k.Key)
                .ToList();
        }

        /// <summary>
        /// Delivers the punches of <paramref name="reading"/> the output does not have yet, in batches. The state is saved
        /// after each batch, so a failure later on does not deliver the earlier batches again.
        /// </summary>
        public static async Task<DeliveryReport> RunAsync(IPunchOutput output, MachineReading reading, string stateFolder, DateTime? from, DateTime firstFrom, DateTime now)
        {
            AgentState state = AgentState.Load(stateFolder);
            DeliveryPlan plan = Plan(reading.Punches, state.Delivery, output.Target, reading.Serial, from, firstFrom, now);
            var report = new DeliveryReport { Read = reading.Punches.Count, FutureDated = plan.FutureDated, Restarted = plan.Restarted, From = plan.From };
            foreach (PunchDto[] batch in plan.Punches.Chunk(Math.Max(1, output.BatchSize)))
            {
                await output.DeliverAsync(reading.Serial, batch);
                Record(plan.State, batch);
                state.Delivery = plan.State;
                report.Delivered += batch.Length;
                if (!state.Save(stateFolder))
                {
                    throw new AgentException(report.Delivered.ToString(CultureInfo.InvariantCulture) + " punch(es) went to " + output.Name + ", but " +
                                             AgentState.FileName + " in " + stateFolder + " could not be saved, so the next run may deliver them again.");
                }
            }
            return report;
        }

        /// <summary>A punch's identity: the machine user and the time to the second.</summary>
        public static string Key(PunchDto punch)
        {
            return punch.MachineUserId + "|" + punch.Time.ToString(TimeFormat, CultureInfo.InvariantCulture);
        }

        private static DateTime? TimeOf(string key)
        {
            int bar = key == null ? -1 : key.LastIndexOf('|');
            DateTime time;
            return bar >= 0 && DateTime.TryParseExact(key.Substring(bar + 1), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)
                ? time
                : (DateTime?)null;
        }
    }
}
