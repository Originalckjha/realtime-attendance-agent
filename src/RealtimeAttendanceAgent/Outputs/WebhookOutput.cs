using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// The webhook output: posts the new punches as JSON to a web address (your own app, n8n, Make, a script):
    /// <code>
    /// POST https://example.com/punches
    /// {"machineSerial":"RSS2025XXXXXXXX","agentName":"Realtime Attendance Agent 1.0 on OFFICE-PC",
    ///  "punches":[{"machineUserId":"101","time":"2026-11-18T09:02:15","verifyMode":1}]}
    /// </code>
    /// Any 2xx answer means delivered. 408, 429, 5xx and network failures are tried again (after 30 s, then 90 s); then
    /// the run fails and the next run delivers the punches. Any other answer fails the run at once. The headers of
    /// WebhookHeaders (an API key, for example) go with every request and are never logged.
    /// </summary>
    internal sealed class WebhookOutput : IPunchOutput
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        private static readonly TimeSpan[] DefaultRetryDelays = { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90) };

        private readonly HttpClient _http;
        private readonly Uri _url;
        private readonly AgentLog _log;
        private readonly TimeSpan[] _retryDelays;

        public WebhookOutput(Uri url, IDictionary<string, string> headers, AgentLog log)
            : this(url, headers, log, null, DefaultRetryDelays)
        {
        }

        /// <summary>For the tests: another message handler and other retry delays.</summary>
        internal WebhookOutput(Uri url, IDictionary<string, string> headers, AgentLog log, HttpMessageHandler handler, TimeSpan[] retryDelays)
        {
            _url = url;
            _log = log;
            _retryDelays = retryDelays ?? DefaultRetryDelays;
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.Timeout = TimeSpan.FromMinutes(2);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(AgentInfo.UserAgent());
            if (headers == null) return;
            foreach (KeyValuePair<string, string> header in headers)
            {
                if (!_http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value))
                {
                    _http.Dispose();
                    throw new SettingsException("WebhookHeaders: the agent cannot send the header " + header.Key + " with a request.");
                }
            }
        }

        /// <summary>The address without its query, which may hold a token.</summary>
        public string Name
        {
            get { return _url.GetLeftPart(UriPartial.Path); }
        }

        /// <summary>A hash of the whole address, so that agent-state.json does not repeat a token the address may hold.</summary>
        public string Target
        {
            get { return "webhook:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_url.AbsoluteUri)), 0, 16); }
        }

        public int BatchSize
        {
            get { return 1000; }
        }

        public Task DeliverAsync(string machineSerial, IReadOnlyList<PunchDto> punches)
        {
            return PostAsync(new PunchBatch { MachineSerial = machineSerial, AgentName = AgentInfo.Name(), Punches = punches.ToList() }, "the punches");
        }

        public async Task<string> CheckAsync(string machineSerial)
        {
            await PostAsync(new PunchBatch { MachineSerial = machineSerial, AgentName = AgentInfo.Name(), Test = true, Punches = new List<PunchDto>() }, "the test request");
            return Name + " accepted a test request (\"test\": true, no punches).";
        }

        private async Task PostAsync(PunchBatch batch, string what)
        {
            // Serialised up front, so the request has a Content-Length: simple receivers do not all read chunked bodies.
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(batch, Json);
            for (int attempt = 0; ; attempt++)
            {
                string problem;
                try
                {
                    using (var content = new ByteArrayContent(json))
                    {
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                        problem = await SendAsync(content, what);
                        if (problem == null) return;
                    }
                }
                catch (HttpRequestException ex)
                {
                    problem = ex.Message;
                }
                catch (TaskCanceledException)
                {
                    problem = "no answer within " + _http.Timeout.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes";
                }

                if (attempt >= _retryDelays.Length)
                {
                    throw new AgentException("Could not deliver " + what + " to " + Name + ": " + problem + ".");
                }
                _log.Info(Name + " did not take " + what + " (" + problem + "); trying again in " +
                          _retryDelays[attempt].TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s.");
                await Task.Delay(_retryDelays[attempt]);
            }
        }

        /// <summary>One attempt: null when delivered, else the problem to try again for. Throws when trying again cannot help.</summary>
        private async Task<string> SendAsync(HttpContent content, string what)
        {
            using (HttpResponseMessage response = await _http.PostAsync(_url, content))
            {
                if (response.IsSuccessStatusCode) return null;
                int status = (int)response.StatusCode;
                string body = Shorten(await response.Content.ReadAsStringAsync());
                string problem = "HTTP " + status.ToString(CultureInfo.InvariantCulture) + (body.Length == 0 ? string.Empty : " " + body);
                if (status != 408 && status != 429 && status < 500)
                {
                    throw new AgentException(Name + " did not accept " + what + ": " + problem);
                }
                return problem;
            }
        }

        private static string Shorten(string body)
        {
            string text = (body ?? string.Empty).Trim().Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > 200 ? text.Substring(0, 200) + "..." : text;
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }
}
