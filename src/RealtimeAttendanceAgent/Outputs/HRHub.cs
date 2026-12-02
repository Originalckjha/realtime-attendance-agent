using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// The hrhub output: sends the punches to HRHub's attendance machine API. Several PCs may run the agent for one
    /// HRHub: each checks in every 2 minutes (poll), and HRHub hands each sync to one of them (its automatic sync, or
    /// someone clicked "Refresh from machine"). HRHub keeps each punch once, so a punch sent twice does no harm.
    /// </summary>
    internal static class HRHubCommands
    {
        /// <summary>Punches per request (HRHub accepts up to 20,000).</summary>
        private const int BatchSize = 5000;

        /// <summary>
        /// Checks in with HRHub, which answers whether this PC should send the punches now. Nothing to do (the usual
        /// answer) means no log line and no access to the machine.
        /// </summary>
        public static async Task<int> PollAsync(AgentSettings settings, string pcName, AgentLog log)
        {
            string folder = settings.Folder;
            string marker = Path.Combine(folder, "poll-error.txt");
            CheckIn checkIn;
            using (var hrhub = new HRHubClient(settings, log))
            {
                try
                {
                    checkIn = await hrhub.CheckInAsync(pcName);
                }
                catch (AgentException ex)
                {
                    // Checked every 2 minutes: note a failure at most once an hour.
                    if (!File.Exists(marker) || DateTime.Now - File.GetLastWriteTime(marker) > TimeSpan.FromHours(1))
                    {
                        log.Error("Could not check in with HRHub (logged at most once an hour): " + ex.Message);
                        Program.TryWriteMarker(marker);
                    }
                    return 1;
                }
            }
            if (File.Exists(marker))
            {
                Program.TryDeleteMarker(marker);
                log.Info("HRHub answers again.");
            }

            RefreshRequest request = checkIn.Request;
            if (request == null)
            {
                // An older HRHub only passes on clicks: then the agent sends the punches itself, twice a day.
                AgentState state = AgentState.Load(folder);
                if (checkIn.HRHubSchedules || !state.NeedsOwnSync(DateTime.UtcNow)) return 0;
                log.Info("This HRHub does not schedule the syncs itself, so the agent sends the punches on its own (every 12 hours).");
                await SyncAsync(settings, null, log, null, true);
                RememberSync(settings);
                return 0;
            }

            if (!request.Automatic)
            {
                log.Info("HRHub asks for the latest punches (" + (request.RequestedBy ?? "someone") + " clicked Refresh from machine).");
            }
            var messages = new List<string>();
            bool ok;
            string outcome;
            try
            {
                SyncReport report = await SyncAsync(settings, null, log, messages, !request.Automatic);
                ok = true;
                outcome = messages.Count == 0 ? pcName + " sent the punches." : messages[messages.Count - 1];
                if (report.MachineNote != null) outcome = report.MachineNote + " " + outcome;
                if (request.Automatic) log.Info("Automatic sync: " + report.Summary + " HRHub: " + (messages.Count == 0 ? "-" : messages[messages.Count - 1]));
                RememberSync(settings);
            }
            catch (AgentException ex)
            {
                ok = false;
                outcome = ex.Message;
                log.Error((request.Automatic ? "Automatic sync failed: " : string.Empty) + ex.Message);
            }

            using (var hrhub = new HRHubClient(settings, log))
            {
                try
                {
                    await hrhub.CompleteRefreshAsync(request.Id, ok, outcome, pcName, ok ? settings : null);
                }
                catch (AgentException ex)
                {
                    log.Error("Could not tell HRHub how the sync went: " + ex.Message);
                }
            }
            return ok ? 0 : 1;
        }

        /// <summary>sync: reads the machine and sends HRHub the punches it may not have (or every punch from <paramref name="from"/>).</summary>
        public static async Task<int> SyncCommandAsync(AgentSettings settings, DateTime? from, AgentLog log)
        {
            await SyncAsync(settings, from, log, null, true);
            RememberSync(settings);
            return 0;
        }

        /// <summary>
        /// Reads the machine and sends HRHub the punches it may not have. <paramref name="verbose"/> logs every step (a
        /// sync someone asked for); otherwise the caller logs the one-line summary.
        /// </summary>
        private static async Task<SyncReport> SyncAsync(AgentSettings settings, DateTime? from, AgentLog log, List<string> messages, bool verbose)
        {
            MachineReading reading = MachineReader.Read(settings, log, verbose);
            var report = new SyncReport { MachineNote = reading.Note };
            using (var hrhub = new HRHubClient(settings, log))
            {
                DateTime start;
                if (from.HasValue)
                {
                    start = from.Value;
                }
                else
                {
                    DateTime? last = await hrhub.GetLastPunchAsync(reading.Serial);
                    // A little overlap: HRHub ignores punches it already has, and a punch made while the last sync ran is not missed.
                    start = last.HasValue ? last.Value.Date.AddDays(-2) : settings.FirstDeliveryFrom(DateTime.Today);
                    if (verbose)
                    {
                        log.Info(last.HasValue
                            ? "HRHub's latest punch from this machine: " + last.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "."
                            : "HRHub has no punches from this machine yet: first sync.");
                    }
                }

                List<PunchDto> punches = reading.Punches.Where(p => p.Time >= start).OrderBy(p => p.Time).ToList();
                if (verbose) log.Info(string.Format(CultureInfo.InvariantCulture, "Sending {0} punch(es) from {1:yyyy-MM-dd} on.", punches.Count, start));
                report.Summary = string.Format(CultureInfo.InvariantCulture, "machine {0} at {1}:{2}, {3} punch(es) read in {4} ms, {5} sent from {6:yyyy-MM-dd}.",
                    reading.Serial, settings.MachineIp, settings.MachinePort, reading.Punches.Count, reading.ElapsedMilliseconds, punches.Count, start);

                // An empty batch is still sent: HRHub then knows that the agent ran.
                int sent = 0;
                do
                {
                    List<PunchDto> batch = punches.Skip(sent).Take(BatchSize).ToList();
                    SyncResponse response = await hrhub.SendAsync(new PunchBatch { MachineSerial = reading.Serial, AgentName = AgentInfo.Name(), Punches = batch });
                    if (verbose) log.Info("HRHub: " + response.Message);
                    if (messages != null && response.Message != null) messages.Add(response.Message);
                    sent += batch.Count;
                }
                while (sent < punches.Count);
            }
            return report;
        }

        /// <summary>test: reads the machine and checks that HRHub accepts the key; sends nothing.</summary>
        public static async Task<int> TestAsync(AgentSettings settings, AgentLog log)
        {
            MachineReading reading = MachineReader.Read(settings, log, true);
            Program.LogNewestPunch(reading, log);

            using (var hrhub = new HRHubClient(settings, log))
            {
                DateTime? last = await hrhub.GetLastPunchAsync(reading.Serial);
                log.Info("HRHub at " + settings.HRHubUrl + " accepted the key. Its latest punch from this machine: " +
                         (last.HasValue ? last.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "none yet") + ".");
            }
            log.Info("Test passed: the agent can read the machine and reach HRHub. Nothing was sent.");
            return 0;
        }

        /// <summary>
        /// pair: connects this PC to HRHub with the SuperAdmin's one-time pairing code. HRHub answers with the agent's key
        /// (and where the other PCs found the machine), which go into settings.json. The key is never shown or logged.
        /// </summary>
        public static async Task<int> PairAsync(string settingsPath, string url, string code, string pcName, AgentLog log)
        {
            Uri address;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out address) ||
                !(address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
            {
                log.Error("pair needs --url with HRHub's https:// address, e.g. --url https://hr.example.com");
                return 2;
            }
            if (string.IsNullOrWhiteSpace(code))
            {
                log.Error("pair needs --code with the pairing code HRHub shows (Attendance machine > Add an office PC).");
                return 2;
            }

            PairResponse paired = await HRHubClient.PairAsync(address, code, pcName);
            string hrhubUrl = address.GetLeftPart(UriPartial.Path).TrimEnd('/');
            SettingsFile.SavePairing(settingsPath, hrhubUrl, paired.ApiKey, paired.MachineIp, paired.MachinePort, paired.MachineSerial);
            log.Info("Paired with HRHub at " + hrhubUrl + " as " + pcName + ". The key is saved in " + settingsPath +
                     (string.IsNullOrEmpty(paired.MachineIp)
                         ? "; no PC has reported the machine's address yet, so the agent looks for it on this PC's network."
                         : "; HRHub says the machine is at " + paired.MachineIp + ":" + paired.MachinePort + "."));
            return 0;
        }

        /// <summary>Notes the successful sync in agent-state.json (for an HRHub that does not schedule syncs).</summary>
        private static void RememberSync(AgentSettings settings)
        {
            AgentState state = AgentState.Load(settings.Folder);
            state.LastSyncUtc = DateTime.UtcNow;
            state.Save(settings.Folder);
        }
    }

    /// <summary>What an HRHub sync did, for the log and for HRHub.</summary>
    internal sealed class SyncReport
    {
        /// <summary>Set when the machine had moved (or was found for the first time).</summary>
        public string MachineNote { get; set; }

        /// <summary>One line: where the machine is, how many punches were read and sent.</summary>
        public string Summary { get; set; }
    }

    internal sealed class SyncResponse
    {
        public string Message { get; set; }
        public int Received { get; set; }
        public int New { get; set; }
        public int UpdatedDays { get; set; }
    }

    /// <summary>A sync HRHub hands to this PC: its automatic one, or someone clicked "Refresh from machine".</summary>
    internal sealed class RefreshRequest
    {
        public string Id { get; set; }
        public string RequestedBy { get; set; }
        public DateTime? RequestedAt { get; set; }

        /// <summary>HRHub's own schedule (nobody clicked).</summary>
        public bool Automatic { get; set; }
    }

    /// <summary>HRHub's answer to a check-in.</summary>
    internal sealed class CheckIn
    {
        /// <summary>The sync to do now, or null.</summary>
        public RefreshRequest Request { get; set; }

        /// <summary>True when HRHub schedules the syncs itself (it says how often); an older HRHub does not.</summary>
        public bool HRHubSchedules { get; set; }
    }

    internal sealed class PairResponse
    {
        public string ApiKey { get; set; }
        public string MachineIp { get; set; }
        public int? MachinePort { get; set; }
        public string MachineSerial { get; set; }
    }

    /// <summary>
    /// HRHub's attendance machine API. On free cloud tiers the site sleeps when idle, so the first call can take a
    /// minute; failed calls are retried.
    /// </summary>
    internal sealed class HRHubClient : IDisposable
    {
        private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90) };
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        private const string SyncEveryHeader = "X-HRHub-Sync-Every";

        private readonly HttpClient _http;
        private readonly AgentLog _log;

        public HRHubClient(AgentSettings settings, AgentLog log)
        {
            _log = log;
            _http = NewClient(new Uri(settings.HRHubUrl.TrimEnd('/') + "/"), TimeSpan.FromMinutes(5));
            _http.DefaultRequestHeaders.Add("X-HRHub-Key", settings.ApiKey);
        }

        private static HttpClient NewClient(Uri baseAddress, TimeSpan timeout)
        {
            var http = new HttpClient { BaseAddress = baseAddress, Timeout = timeout };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(AgentInfo.UserAgent());
            return http;
        }

        public async Task<DateTime?> GetLastPunchAsync(string serial)
        {
            using (HttpResponseMessage response = await SendWithRetryAsync(() =>
                new HttpRequestMessage(HttpMethod.Get, "api/attendance-machine/last-punch?serial=" + Uri.EscapeDataString(serial))))
            {
                using (JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
                {
                    JsonElement last;
                    return body.RootElement.TryGetProperty("lastPunch", out last) && last.ValueKind == JsonValueKind.String
                        ? DateTime.Parse(last.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None)
                        : (DateTime?)null;
                }
            }
        }

        public async Task<SyncResponse> SendAsync(PunchBatch batch)
        {
            using (HttpResponseMessage response = await SendWithRetryAsync(() =>
                new HttpRequestMessage(HttpMethod.Post, "api/attendance-machine/punches") { Content = JsonContent.Create(batch, options: Json) }))
            {
                return await response.Content.ReadFromJsonAsync<SyncResponse>(Json);
            }
        }

        /// <summary>
        /// Checks in: HRHub answers with the sync to do now, or nothing (the usual answer). One attempt only: the check
        /// repeats every 2 minutes anyway.
        /// </summary>
        public async Task<CheckIn> CheckInAsync(string pcName)
        {
            HttpResponseMessage response;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
                {
                    response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get,
                        "api/attendance-machine/refresh-request?agent=" + Uri.EscapeDataString(pcName ?? string.Empty) +
                        "&version=" + Uri.EscapeDataString(AgentInfo.Version())), timeout.Token);
                }
            }
            catch (HttpRequestException ex)
            {
                throw new AgentException("Could not reach HRHub at " + _http.BaseAddress + ": " + ex.Message);
            }
            catch (TaskCanceledException)
            {
                throw new AgentException("HRHub at " + _http.BaseAddress + " did not answer within 90 seconds.");
            }

            using (response)
            {
                var checkIn = new CheckIn { HRHubSchedules = response.Headers.Contains(SyncEveryHeader) };
                if (response.StatusCode == HttpStatusCode.NoContent) return checkIn;
                string text = await response.Content.ReadAsStringAsync();
                if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentException("HRHub refused the agent's key (" + ErrorText(text) + ").");
                if (response.StatusCode == HttpStatusCode.NotFound) throw new AgentException("HRHub at " + _http.BaseAddress + " has no attendance machine API (update HRHub, and check its key).");
                if (!response.IsSuccessStatusCode) throw new AgentException("HRHub answered HTTP " + (int)response.StatusCode + " " + ErrorText(text));
                RefreshRequest request = JsonSerializer.Deserialize<RefreshRequest>(text, Json);
                checkIn.Request = request == null || string.IsNullOrEmpty(request.Id) ? null : request;
                return checkIn;
            }
        }

        /// <summary>Tells HRHub how the sync went (shown to HR), and where the machine is when it worked.</summary>
        public async Task CompleteRefreshAsync(string id, bool ok, string message, string pcName, AgentSettings machine)
        {
            object body = machine == null
                ? (object)new { ok, message, agent = pcName }
                : new { ok, message, agent = pcName, machineIp = machine.MachineIp, machinePort = machine.MachinePort, machineSerial = machine.MachineSerial };
            using (await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Post,
                "api/attendance-machine/refresh-request/" + Uri.EscapeDataString(id) + "/complete")
            {
                Content = JsonContent.Create(body, options: Json)
            }))
            {
            }
        }

        /// <summary>Trades a pairing code for the agent's key (no key needed for this call).</summary>
        public static async Task<PairResponse> PairAsync(Uri hrhub, string code, string pcName)
        {
            using (HttpClient http = NewClient(new Uri(hrhub.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"), TimeSpan.FromMinutes(3)))
            {
                HttpResponseMessage response;
                try
                {
                    response = await http.PostAsync("api/attendance-machine/pair", JsonContent.Create(new { code, agent = pcName }, options: Json));
                }
                catch (HttpRequestException ex)
                {
                    throw new AgentException("Could not reach HRHub at " + http.BaseAddress + ": " + ex.Message);
                }
                catch (TaskCanceledException)
                {
                    throw new AgentException("HRHub at " + http.BaseAddress + " did not answer within 3 minutes.");
                }

                using (response)
                {
                    string text = await response.Content.ReadAsStringAsync();
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        throw new AgentException("HRHub at " + http.BaseAddress + " has no attendance machine API: the address is wrong, or the server has no agent key yet.");
                    }
                    if ((int)response.StatusCode == 429) throw new AgentException("Too many attempts from this network; wait a minute and try again.");
                    if (!response.IsSuccessStatusCode) throw new AgentException("HRHub did not pair this PC: " + ErrorText(text));
                    PairResponse paired = JsonSerializer.Deserialize<PairResponse>(text, Json);
                    if (paired == null || string.IsNullOrWhiteSpace(paired.ApiKey) || paired.ApiKey.Length < 32)
                    {
                        throw new AgentException("HRHub's answer had no usable key.");
                    }
                    return paired;
                }
            }
        }

        private async Task<HttpResponseMessage> SendWithRetryAsync(Func<HttpRequestMessage> request)
        {
            for (int attempt = 0; ; attempt++)
            {
                string problem;
                try
                {
                    HttpResponseMessage response = await _http.SendAsync(request());
                    if (response.IsSuccessStatusCode) return response;

                    string text = await response.Content.ReadAsStringAsync();
                    response.Dispose();
                    string error = ErrorText(text);
                    switch (response.StatusCode)
                    {
                        case HttpStatusCode.Unauthorized:
                            throw new AgentException("HRHub refused the agent's key (" + error + "). The ApiKey in the agent's settings must equal HRHub's HRHub:AttendanceMachine:ApiKey: pair this PC again.");
                        case HttpStatusCode.NotFound:
                            throw new AgentException("HRHub at " + _http.BaseAddress + " has no attendance machine API: its key HRHub:AttendanceMachine:ApiKey is not set, or the address is wrong.");
                        case HttpStatusCode.BadRequest:
                            throw new AgentException("HRHub did not accept the punches: " + error);
                    }
                    problem = "HTTP " + (int)response.StatusCode + " " + error;
                }
                catch (HttpRequestException ex)
                {
                    problem = ex.Message;
                }
                catch (TaskCanceledException)
                {
                    problem = "no answer within " + _http.Timeout.TotalMinutes + " minutes";
                }

                if (attempt >= RetryDelays.Length)
                {
                    throw new AgentException("Could not reach HRHub at " + _http.BaseAddress + ": " + problem + ".");
                }
                _log.Info("HRHub did not answer (" + problem + "); trying again in " + RetryDelays[attempt].TotalSeconds + " s (it may be waking up).");
                await Task.Delay(RetryDelays[attempt]);
            }
        }

        private static string ErrorText(string body)
        {
            try
            {
                using (JsonDocument json = JsonDocument.Parse(body))
                {
                    JsonElement error;
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out error)) return error.GetString();
                }
            }
            catch (JsonException)
            {
            }
            return body.Length > 200 ? body.Substring(0, 200) + "..." : body;
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }
}
