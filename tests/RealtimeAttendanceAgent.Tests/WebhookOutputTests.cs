using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>The webhook output: the documented JSON, its headers, and what it does with each kind of answer.</summary>
    [TestClass]
    public class WebhookOutputTests
    {
        private const string Machine = "RSS2025TEST0001";
        private static readonly Uri Url = new Uri("https://example.com/hooks/punches");
        private static readonly TimeSpan[] NoWait = { TimeSpan.Zero, TimeSpan.Zero };

        [TestMethod]
        public void Punches_are_posted_as_the_documented_json()
        {
            var receiver = new Receiver();
            using (var folder = new TempFolder())
            using (WebhookOutput output = Output(receiver, folder, null))
            {
                output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15"), Punches.At("12", "2026-11-18 18:31:40", 407) }).GetAwaiter().GetResult();
            }

            Assert.AreEqual(1, receiver.Requests.Count);
            Request request = receiver.Requests[0];
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(Url, request.Uri);
            Assert.AreEqual("application/json; charset=utf-8", request.ContentType);
            Assert.AreEqual(System.Text.Encoding.UTF8.GetByteCount(request.Body), request.ContentLength, "a Content-Length, not a chunked body");
            StringAssert.StartsWith(request.Headers["User-Agent"], "RealtimeAttendanceAgent/");

            using (JsonDocument json = JsonDocument.Parse(request.Body))
            {
                JsonElement root = json.RootElement;
                CollectionAssert.AreEqual(new[] { "machineSerial", "agentName", "punches" }, root.EnumerateObject().Select(p => p.Name).ToList());
                Assert.AreEqual(Machine, root.GetProperty("machineSerial").GetString());
                StringAssert.StartsWith(root.GetProperty("agentName").GetString(), "Realtime Attendance Agent ");
                JsonElement first = root.GetProperty("punches")[0];
                CollectionAssert.AreEqual(new[] { "machineUserId", "time", "verifyMode" }, first.EnumerateObject().Select(p => p.Name).ToList());
                Assert.AreEqual("4", first.GetProperty("machineUserId").GetString());
                Assert.AreEqual("2026-11-18T09:02:15", first.GetProperty("time").GetString(), "the machine's clock, no time zone");
                Assert.AreEqual(1, first.GetProperty("verifyMode").GetInt32());
                Assert.AreEqual(407, root.GetProperty("punches")[1].GetProperty("verifyMode").GetInt32());
            }
        }

        [TestMethod]
        public void The_headers_go_with_every_request()
        {
            var receiver = new Receiver();
            var headers = new Dictionary<string, string> { { "X-Api-Key", "s3cret" }, { "Authorization", "Bearer abc" } };
            using (var folder = new TempFolder())
            using (WebhookOutput output = Output(receiver, folder, headers))
            {
                output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult();
                output.CheckAsync(Machine).GetAwaiter().GetResult();
            }

            Assert.AreEqual(2, receiver.Requests.Count);
            foreach (Request request in receiver.Requests)
            {
                Assert.AreEqual("s3cret", request.Headers["X-Api-Key"]);
                Assert.AreEqual("Bearer abc", request.Headers["Authorization"]);
            }
        }

        [TestMethod]
        public void The_test_request_says_test_and_holds_no_punches()
        {
            var receiver = new Receiver();
            string line;
            using (var folder = new TempFolder())
            using (WebhookOutput output = Output(receiver, folder, null))
            {
                line = output.CheckAsync(Machine).GetAwaiter().GetResult();
            }

            StringAssert.Contains(line, "accepted a test request");
            using (JsonDocument json = JsonDocument.Parse(receiver.Requests.Single().Body))
            {
                Assert.IsTrue(json.RootElement.GetProperty("test").GetBoolean());
                Assert.AreEqual(0, json.RootElement.GetProperty("punches").GetArrayLength());
                Assert.AreEqual(Machine, json.RootElement.GetProperty("machineSerial").GetString());
            }
        }

        [TestMethod]
        public void A_refusal_fails_at_once_without_trying_again()
        {
            var receiver = new Receiver(HttpStatusCode.BadRequest);
            using (var folder = new TempFolder())
            using (WebhookOutput output = Output(receiver, folder, null))
            {
                var ex = Assert.ThrowsExactly<AgentException>(() => output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult());
                StringAssert.Contains(ex.Message, "HTTP 400");
                StringAssert.Contains(ex.Message, "unknown machine");
                StringAssert.Contains(ex.Message, "https://example.com/hooks/punches");
            }
            Assert.AreEqual(1, receiver.Requests.Count);
        }

        [TestMethod]
        public void Server_errors_are_tried_again_then_reported()
        {
            var receiver = new Receiver(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway);
            using (var folder = new TempFolder())
            using (WebhookOutput output = Output(receiver, folder, null))
            {
                var ex = Assert.ThrowsExactly<AgentException>(() => output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult());
                StringAssert.Contains(ex.Message, "Could not deliver the punches");
                StringAssert.Contains(ex.Message, "HTTP 502");
            }
            Assert.AreEqual(3, receiver.Requests.Count, "the first try and two more");
        }

        [TestMethod]
        public void A_busy_receiver_that_recovers_gets_the_punches()
        {
            var receiver = new Receiver((HttpStatusCode)429, HttpStatusCode.OK);
            using (var folder = new TempFolder())
            {
                using (WebhookOutput output = Output(receiver, folder, null))
                {
                    output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult();
                }
                StringAssert.Contains(System.IO.File.ReadAllText(folder.File("agent.log")), "trying again");
            }
            Assert.AreEqual(2, receiver.Requests.Count);
        }

        [TestMethod]
        public void Neither_the_log_nor_the_state_shows_a_token_in_the_address()
        {
            using (var folder = new TempFolder())
            using (var output = new WebhookOutput(new Uri("https://example.com/hook/abc?token=XYZ123"), null, new AgentLog(folder.File("agent.log"))))
            using (var other = new WebhookOutput(new Uri("https://example.com/hook/abc?token=OTHER"), null, new AgentLog(folder.File("agent.log"))))
            {
                Assert.AreEqual("https://example.com/hook/abc", output.Name);
                Assert.IsFalse(output.Target.Contains("XYZ123", StringComparison.Ordinal));
                StringAssert.StartsWith(output.Target, "webhook:");
                Assert.AreNotEqual(output.Target, other.Target, "another address starts afresh");
            }
        }

        [TestMethod]
        public void A_header_that_cannot_go_with_a_request_is_refused()
        {
            using (var folder = new TempFolder())
            {
                var headers = new Dictionary<string, string> { { "Expires", "0" } };
                Assert.ThrowsExactly<SettingsException>(() => new WebhookOutput(Url, headers, new AgentLog(folder.File("agent.log")), new Receiver(), NoWait));
            }
        }

        // ------------------------------------------------------------------ helpers

        private static WebhookOutput Output(Receiver receiver, TempFolder folder, IDictionary<string, string> headers)
        {
            return new WebhookOutput(Url, headers, new AgentLog(folder.File("agent.log")), receiver, NoWait);
        }

        private sealed class Request
        {
            public HttpMethod Method { get; set; }
            public Uri Uri { get; set; }
            public string ContentType { get; set; }
            public long? ContentLength { get; set; }
            public Dictionary<string, string> Headers { get; set; }
            public string Body { get; set; }
        }

        /// <summary>Answers with the given status codes in turn (then 200), and keeps what it received.</summary>
        private sealed class Receiver : HttpMessageHandler
        {
            private readonly Queue<HttpStatusCode> _answers;

            public Receiver(params HttpStatusCode[] answers)
            {
                _answers = new Queue<HttpStatusCode>(answers);
            }

            public List<Request> Requests { get; } = new List<Request>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(new Request
                {
                    Method = request.Method,
                    Uri = request.RequestUri,
                    ContentType = request.Content == null ? null : request.Content.Headers.ContentType.ToString(),
                    ContentLength = request.Content == null ? null : request.Content.Headers.ContentLength,
                    Headers =request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase),
                    Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)
                });
                HttpStatusCode status = _answers.Count > 0 ? _answers.Dequeue() : HttpStatusCode.OK;
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(status == HttpStatusCode.OK ? string.Empty : "{\"error\":\"unknown machine\"}")
                };
            }
        }
    }
}
