using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// Where the csv and webhook outputs deliver the punches; <see cref="PunchDelivery"/> decides which punches are new.
    /// (The hrhub output has its own conversation with HRHub: see <see cref="HRHubCommands"/>.)
    /// </summary>
    internal interface IPunchOutput : IDisposable
    {
        /// <summary>The file or address for the log. Never a secret: a web address appears without its query.</summary>
        string Name { get; }

        /// <summary>Whom the delivery state belongs to: another file or address starts afresh.</summary>
        string Target { get; }

        /// <summary>The most punches per delivery.</summary>
        int BatchSize { get; }

        /// <summary>Delivers the punches; throws <see cref="AgentException"/> when they did not arrive (then none of them counts as delivered).</summary>
        Task DeliverAsync(string machineSerial, IReadOnlyList<PunchDto> punches);

        /// <summary>Checks that the output can take punches, without delivering any; returns a line for the log.</summary>
        Task<string> CheckAsync(string machineSerial);
    }

    /// <summary>Punches as they are posted to a web address and to HRHub (which never gets <see cref="Test"/>).</summary>
    internal sealed class PunchBatch
    {
        public string MachineSerial { get; set; }

        public string AgentName { get; set; }

        /// <summary>True for the agent's test request, which holds no punches; left out otherwise.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Test { get; set; }

        public List<PunchDto> Punches { get; set; }
    }

    internal static class PunchOutputs
    {
        /// <summary>The csv or webhook output the settings name.</summary>
        public static IPunchOutput Create(AgentSettings settings, AgentLog log)
        {
            switch (settings.OutputKind)
            {
                case OutputKind.Csv:
                    return new CsvOutput(settings.CsvPath);
                case OutputKind.Webhook:
                    return new WebhookOutput(new Uri(settings.WebhookUrl), settings.WebhookHeaders, log);
                default:
                    throw new InvalidOperationException("The hrhub output does not deliver through IPunchOutput.");
            }
        }
    }
}
