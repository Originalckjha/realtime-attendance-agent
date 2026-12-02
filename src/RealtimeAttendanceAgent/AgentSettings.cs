using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RealtimeAttendanceAgent
{
    /// <summary>Where the agent delivers the punches.</summary>
    internal enum OutputKind
    {
        /// <summary>A CSV file, one line per punch.</summary>
        Csv,

        /// <summary>A web address that receives the punches as JSON.</summary>
        Webhook,

        /// <summary>HRHub's attendance machine API (pairing code, check-ins).</summary>
        HRHub
    }

    /// <summary>
    /// settings.json (written by Install-AttendanceAgent.ps1, by "pair", or by hand). Keys and headers are secrets: the
    /// file lives in the Windows profile of the person who installed the agent, which other users of the PC cannot read.
    /// </summary>
    internal sealed class AgentSettings
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        /// <summary>A header name is an HTTP token.</summary>
        private static readonly Regex HeaderName = new Regex("^[A-Za-z0-9!#$%&'*+.^_`|~-]+$", RegexOptions.CultureInvariant);

        /// <summary>Headers the agent (or HTTP itself) sets.</summary>
        private static readonly string[] ReservedHeaders = { "Content-Type", "Content-Length", "Host", "Transfer-Encoding", "Connection" };

        /// <summary>Name endings of the local network, where plain http:// is allowed.</summary>
        private static readonly string[] LocalSuffixes = { ".local", ".lan", ".internal", ".home.arpa" };

        private static readonly char[] LineBreaks = { '\r', '\n' };

        public static string DefaultPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RealtimeAttendanceAgent", "settings.json"); }
        }

        /// <summary>Where the punches go: csv, webhook or hrhub. When missing: hrhub with an HRHubUrl, webhook with a WebhookUrl, else csv.</summary>
        public string Output { get; set; }

        /// <summary>csv: the CSV file (default punches.csv next to the settings; a relative path starts from the settings' folder).</summary>
        public string CsvPath { get; set; }

        /// <summary>webhook: the address the punches are posted to (https://, or http:// on the local network).</summary>
        public string WebhookUrl { get; set; }

        /// <summary>webhook: headers sent with every request, e.g. an API key. Secret: never logged.</summary>
        public Dictionary<string, string> WebhookHeaders { get; set; }

        /// <summary>hrhub: HRHub's address, e.g. https://hr.example.com.</summary>
        public string HRHubUrl { get; set; }

        /// <summary>hrhub: the agent key (the same as HRHub's setting HRHub:AttendanceMachine:ApiKey). Secret: never logged.</summary>
        public string ApiKey { get; set; }

        /// <summary>The machine's address; empty when not known yet (the agent then looks for it on this PC's network).</summary>
        public string MachineIp { get; set; }

        /// <summary>The machine's communication port (machine Menu > Comm; Realtime's default is 5005).</summary>
        public int MachinePort { get; set; } = MachineNetwork.DefaultPort;

        /// <summary>The machine number (machine Menu > Comm; usually 1).</summary>
        public int MachineNumber { get; set; } = 1;

        /// <summary>The machine's communication password (usually 0).</summary>
        public int MachinePassword { get; set; }

        /// <summary>The first delivery starts with the punches of this date (default: the 1st of the previous month).</summary>
        public DateTime? FirstSyncFrom { get; set; }

        /// <summary>
        /// The machine's serial number, saved by the agent once it has read the machine: how it recognises the
        /// machine when it has to look for it at a new address.
        /// </summary>
        public string MachineSerial { get; set; }

        /// <summary>The output, checked.</summary>
        [JsonIgnore]
        public OutputKind OutputKind { get; private set; }

        /// <summary>Where these settings were read from (the agent saves the machine's address and serial number there).</summary>
        [JsonIgnore]
        public string FilePath { get; private set; }

        /// <summary>The settings' folder: the log and agent-state.json live there too.</summary>
        [JsonIgnore]
        public string Folder
        {
            get { return Path.GetDirectoryName(FilePath); }
        }

        /// <summary>The punches of the first delivery start at this date: <see cref="FirstSyncFrom"/>, or the 1st of the previous month.</summary>
        public DateTime FirstDeliveryFrom(DateTime today)
        {
            return FirstSyncFrom.HasValue ? FirstSyncFrom.Value.Date : new DateTime(today.Year, today.Month, 1).AddMonths(-1);
        }

        public static AgentSettings Load(string path)
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                throw new SettingsException("No settings file at " + full + ". Run Install-AttendanceAgent.ps1 (see README.md), or pass --settings with the settings file.");
            }

            string json;
            try
            {
                json = File.ReadAllText(full);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new SettingsException("Could not read the settings file " + full + ": " + ex.Message);
            }
            return FromJson(json, full);
        }

        /// <summary>The settings in <paramref name="json"/>, checked; <paramref name="path"/> is where they come from.</summary>
        internal static AgentSettings FromJson(string json, string path)
        {
            string full = Path.GetFullPath(path);
            AgentSettings settings;
            try
            {
                settings = JsonSerializer.Deserialize<AgentSettings>(json, Options);
            }
            catch (JsonException ex)
            {
                throw new SettingsException("The settings file " + full + " is not valid JSON: " + ex.Message);
            }
            if (settings == null) throw new SettingsException("The settings file " + full + " holds no settings.");

            settings.FilePath = full;
            settings.Validate();
            return settings;
        }

        /// <summary>
        /// Whether the agent may post punches to <paramref name="url"/>: https:// anywhere; plain http:// only on the
        /// local network, where nothing crosses the internet unencrypted.
        /// </summary>
        internal static bool IsAllowedWebhook(Uri url)
        {
            if (url.Scheme == Uri.UriSchemeHttps) return true;
            return url.Scheme == Uri.UriSchemeHttp && IsLocalNetworkHost(url);
        }

        /// <summary>
        /// This PC, a private address (10.x, 172.16-31.x, 192.168.x, link-local, IPv6 unique-local) or a local name: one
        /// without dots (http://n8n:5678) or ending in .local, .lan, .internal or .home.arpa.
        /// </summary>
        internal static bool IsLocalNetworkHost(Uri url)
        {
            if (url.IsLoopback) return true;
            string host = url.IdnHost.TrimEnd('.');
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip))
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = ip.GetAddressBytes();
                    return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
                }
                return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
            }
            if (host.IndexOf('.') < 0) return true;
            return Array.Exists(LocalSuffixes, suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }

        private void Validate()
        {
            string file = FilePath;
            string output = (Output ?? string.Empty).Trim().ToLowerInvariant();
            if (output.Length == 0)
            {
                output = !string.IsNullOrWhiteSpace(HRHubUrl) ? "hrhub" : !string.IsNullOrWhiteSpace(WebhookUrl) ? "webhook" : "csv";
            }

            switch (output)
            {
                case "csv":
                    OutputKind = OutputKind.Csv;
                    CsvPath = ResolveCsvPath(CsvPath, file);
                    break;
                case "webhook":
                    OutputKind = OutputKind.Webhook;
                    ValidateWebhook(file);
                    break;
                case "hrhub":
                    OutputKind = OutputKind.HRHub;
                    ValidateHRHub(file);
                    break;
                default:
                    throw new SettingsException("Output in " + file + " must be csv, webhook or hrhub.");
            }
            Output = output;

            MachineIp = string.IsNullOrWhiteSpace(MachineIp) ? null : MachineIp.Trim();
            if (MachineIp != null && Uri.CheckHostName(MachineIp) == UriHostNameType.Unknown)
            {
                throw new SettingsException("MachineIp in " + file + " must be the attendance machine's IP address (or empty, to look for it).");
            }
            if (MachinePort < 1 || MachinePort > 65535)
            {
                throw new SettingsException("MachinePort in " + file + " must be between 1 and 65535.");
            }
            MachineSerial = string.IsNullOrWhiteSpace(MachineSerial) ? null : MachineSerial.Trim();
        }

        private static string ResolveCsvPath(string csvPath, string file)
        {
            string given = string.IsNullOrWhiteSpace(csvPath) ? "punches.csv" : Environment.ExpandEnvironmentVariables(csvPath.Trim());
            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file), given));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw new SettingsException("CsvPath in " + file + " is not a valid file path: " + ex.Message);
            }
            if (Directory.Exists(full) || full.EndsWith(Path.DirectorySeparatorChar) || full.EndsWith(Path.AltDirectorySeparatorChar))
            {
                throw new SettingsException("CsvPath in " + file + " is a folder; name the file, e.g. " + Path.Combine(full, "punches.csv") + ".");
            }
            return full;
        }

        private void ValidateWebhook(string file)
        {
            Uri url;
            if (string.IsNullOrWhiteSpace(WebhookUrl) || !Uri.TryCreate(WebhookUrl.Trim(), UriKind.Absolute, out url) ||
                (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
            {
                throw new SettingsException("WebhookUrl in " + file + " must be the https:// address that receives the punches.");
            }
            if (!IsAllowedWebhook(url))
            {
                throw new SettingsException("WebhookUrl in " + file + " must start with https://. Plain http:// is allowed only on the local network " +
                                            "(localhost, 10.x, 172.16-31.x, 192.168.x, or a name without dots or ending in .local, .lan, .internal or .home.arpa), " +
                                            "because the punches and headers would otherwise cross the internet unencrypted.");
            }
            WebhookUrl = url.AbsoluteUri;

            if (WebhookHeaders == null) return;
            foreach (KeyValuePair<string, string> header in WebhookHeaders)
            {
                // The values are secrets and are never written to the log; a broken name is not repeated either.
                if (string.IsNullOrEmpty(header.Key) || !HeaderName.IsMatch(header.Key))
                {
                    throw new SettingsException("WebhookHeaders in " + file + ": a header name may hold only letters, digits and - (for example X-Api-Key).");
                }
                if (Array.Exists(ReservedHeaders, h => string.Equals(h, header.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new SettingsException("WebhookHeaders in " + file + ": the agent sets " + header.Key + " itself.");
                }
                if (header.Value == null || header.Value.IndexOfAny(LineBreaks) >= 0)
                {
                    throw new SettingsException("WebhookHeaders in " + file + ": the value of " + header.Key + " must be one line of text.");
                }
            }
        }

        private void ValidateHRHub(string file)
        {
            Uri url;
            if (string.IsNullOrWhiteSpace(HRHubUrl) || !Uri.TryCreate(HRHubUrl.Trim(), UriKind.Absolute, out url) ||
                !(url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)))
            {
                throw new SettingsException("HRHubUrl in " + file + " must be HRHub's https:// address.");
            }
            if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Trim().Length < 32)
            {
                throw new SettingsException("ApiKey in " + file + " must be HRHub's attendance machine key (at least 32 characters): pair this PC with a code (see README.md).");
            }
            HRHubUrl = HRHubUrl.Trim();
            ApiKey = ApiKey.Trim();
        }
    }

    internal sealed class SettingsException : Exception
    {
        public SettingsException(string message) : base(message)
        {
        }
    }
}
