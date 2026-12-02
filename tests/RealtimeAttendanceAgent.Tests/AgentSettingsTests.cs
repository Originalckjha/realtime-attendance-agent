using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>settings.json: the output it names, and the checks that stop a run before it does anything wrong.</summary>
    [TestClass]
    public class AgentSettingsTests
    {
        private const string Key = "aPiKeYaPiKeYaPiKeYaPiKeYaPiKeYaPiKeY";
        private static readonly string Folder = Path.Combine(Path.GetTempPath(), "raa-settings");
        private static readonly string SettingsPath = Path.Combine(Folder, "settings.json");

        // ------------------------------------------------------------------ the output

        [TestMethod]
        public void Without_settings_the_punches_go_to_punches_csv_next_to_the_settings()
        {
            AgentSettings settings = Parse("{}");

            Assert.AreEqual(OutputKind.Csv, settings.OutputKind);
            Assert.AreEqual("csv", settings.Output);
            Assert.AreEqual(Path.Combine(Folder, "punches.csv"), settings.CsvPath);
            Assert.AreEqual(Folder, settings.Folder);
            Assert.IsNull(settings.MachineIp, "no address: the agent looks for the machine");
            Assert.AreEqual(5005, settings.MachinePort, "Realtime's default port");
            Assert.AreEqual(1, settings.MachineNumber);
        }

        [TestMethod]
        public void The_csv_path_may_be_relative_or_hold_environment_variables()
        {
            Assert.AreEqual(Path.Combine(Folder, "out", "punches.csv"), Parse("{ \"CsvPath\": \"out\\\\punches.csv\" }").CsvPath);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("TEMP"), "punches.csv")), Parse("{ \"CsvPath\": \"%TEMP%\\\\punches.csv\" }").CsvPath);
            Assert.AreEqual(@"D:\Attendance\punches.csv", Parse("{ \"CsvPath\": \"D:\\\\Attendance\\\\punches.csv\" }").CsvPath);
        }

        [TestMethod]
        public void A_folder_is_not_a_csv_file()
        {
            using (var folder = new TempFolder())
            {
                string existing = folder.Path.Replace("\\", "\\\\", StringComparison.Ordinal);
                StringAssert.Contains(Refused("{ \"CsvPath\": \"" + existing + "\" }"), "is a folder");
                StringAssert.Contains(Refused("{ \"CsvPath\": \"D:\\\\Attendance\\\\\" }"), "is a folder");
            }
        }

        [TestMethod]
        public void Without_Output_the_settings_given_decide_it()
        {
            Assert.AreEqual(OutputKind.Webhook, Parse("{ \"WebhookUrl\": \"https://example.com/punches\" }").OutputKind);
            Assert.AreEqual(OutputKind.HRHub, Parse("{ \"HRHubUrl\": \"https://hr.example.com\", \"ApiKey\": \"" + Key + "\" }").OutputKind);
            Assert.AreEqual(OutputKind.Csv, Parse("{ \"Output\": \" CSV \", \"WebhookUrl\": \"https://example.com/punches\" }").OutputKind, "a named output wins, in any case");
        }

        [TestMethod]
        public void An_unknown_output_is_refused()
        {
            StringAssert.Contains(Refused("{ \"Output\": \"ftp\" }"), "must be csv, webhook or hrhub");
        }

        // ------------------------------------------------------------------ webhook

        [TestMethod]
        public void A_webhook_needs_https_except_on_the_local_network()
        {
            foreach (string allowed in new[]
            {
                "https://example.com/punches", "http://localhost:5678/webhook/punches", "http://127.0.0.1/punches", "http://192.168.10.20:5678/webhook/x",
                "http://10.1.2.3/punches", "http://172.20.0.5/punches", "http://n8n:5678/webhook/punches", "http://server.local/punches",
                "http://nas.lan/punches", "http://[fd00::5]/punches"
            })
            {
                Assert.IsTrue(AgentSettings.IsAllowedWebhook(new Uri(allowed)), allowed);
            }

            foreach (string refused in new[]
            {
                "http://example.com/punches", "http://172.32.0.1/punches", "http://8.8.8.8/punches", "http://192.169.1.1/punches", "ftp://192.168.10.20/punches"
            })
            {
                Assert.IsFalse(AgentSettings.IsAllowedWebhook(new Uri(refused)), refused);
            }

            StringAssert.Contains(Refused("{ \"Output\": \"webhook\", \"WebhookUrl\": \"http://example.com/punches\" }"), "must start with https://");
            StringAssert.Contains(Refused("{ \"Output\": \"webhook\" }"), "WebhookUrl");
            StringAssert.Contains(Refused("{ \"Output\": \"webhook\", \"WebhookUrl\": \"example.com/punches\" }"), "WebhookUrl");
        }

        [TestMethod]
        public void Webhook_headers_are_checked_and_their_values_never_appear_in_messages()
        {
            const string Url = "\"Output\": \"webhook\", \"WebhookUrl\": \"https://example.com/punches\"";

            AgentSettings settings = Parse("{ " + Url + ", \"WebhookHeaders\": { \"X-Api-Key\": \"s3cret-value\", \"Authorization\": \"Bearer abc\" } }");
            Assert.AreEqual("s3cret-value", settings.WebhookHeaders["X-Api-Key"]);

            string badName = Refused("{ " + Url + ", \"WebhookHeaders\": { \"X-Api-Key: s3cret-value\": \"\" } }");
            StringAssert.Contains(badName, "header name");
            Assert.IsFalse(badName.Contains("s3cret", StringComparison.Ordinal), badName);

            StringAssert.Contains(Refused("{ " + Url + ", \"WebhookHeaders\": { \"Content-Type\": \"text/plain\" } }"), "sets Content-Type itself");

            string twoLines = Refused("{ " + Url + ", \"WebhookHeaders\": { \"X-Api-Key\": \"s3cret\\r\\nX-Other: 1\" } }");
            StringAssert.Contains(twoLines, "one line of text");
            Assert.IsFalse(twoLines.Contains("s3cret", StringComparison.Ordinal), twoLines);
        }

        // ------------------------------------------------------------------ hrhub

        [TestMethod]
        public void HRHub_needs_its_https_address_and_a_long_key()
        {
            AgentSettings settings = Parse("{ \"Output\": \"hrhub\", \"HRHubUrl\": \" https://hr.example.com \", \"ApiKey\": \" " + Key + " \" }");
            Assert.AreEqual("https://hr.example.com", settings.HRHubUrl);
            Assert.AreEqual(Key, settings.ApiKey);

            Assert.AreEqual(OutputKind.HRHub, Parse("{ \"Output\": \"hrhub\", \"HRHubUrl\": \"http://localhost:5000\", \"ApiKey\": \"" + Key + "\" }").OutputKind,
                "plain http only on this PC (development)");
            StringAssert.Contains(Refused("{ \"Output\": \"hrhub\", \"HRHubUrl\": \"http://hr.example.com\", \"ApiKey\": \"" + Key + "\" }"), "HRHubUrl");
            string shortKey = Refused("{ \"Output\": \"hrhub\", \"HRHubUrl\": \"https://hr.example.com\", \"ApiKey\": \"short-key\" }");
            StringAssert.Contains(shortKey, "at least 32 characters");
            Assert.IsFalse(shortKey.Contains("short-key", StringComparison.Ordinal), "the key is not repeated");
        }

        // ------------------------------------------------------------------ the machine and the file

        [TestMethod]
        public void The_machine_settings_are_checked()
        {
            Assert.AreEqual("192.168.10.201", Parse("{ \"MachineIp\": \" 192.168.10.201 \" }").MachineIp);
            Assert.IsNull(Parse("{ \"MachineIp\": \"\" }").MachineIp);
            Assert.AreEqual("RSS2025TEST0001", Parse("{ \"MachineSerial\": \" RSS2025TEST0001 \" }").MachineSerial);
            StringAssert.Contains(Refused("{ \"MachineIp\": \"not an address!\" }"), "MachineIp");
            StringAssert.Contains(Refused("{ \"MachinePort\": 0 }"), "MachinePort");
            StringAssert.Contains(Refused("{ \"MachinePort\": 70000 }"), "MachinePort");
        }

        [TestMethod]
        public void Comments_and_trailing_commas_are_allowed_and_bad_json_names_the_file()
        {
            Assert.AreEqual(5010, Parse("{\n  // the machine's port\n  \"MachinePort\": 5010,\n}").MachinePort);
            StringAssert.Contains(Refused("{ not json"), SettingsPath);
            StringAssert.Contains(Refused("null"), "holds no settings");
        }

        [TestMethod]
        public void A_missing_settings_file_says_how_to_make_one()
        {
            using (var folder = new TempFolder())
            {
                var ex = Assert.ThrowsExactly<SettingsException>(() => AgentSettings.Load(folder.File("settings.json")));
                StringAssert.Contains(ex.Message, "Install-AttendanceAgent.ps1");
            }
        }

        [TestMethod]
        public void The_first_delivery_starts_on_the_1st_of_the_previous_month_unless_set()
        {
            Assert.AreEqual(new DateTime(2025, 12, 1), Parse("{}").FirstDeliveryFrom(new DateTime(2026, 1, 15)));
            Assert.AreEqual(new DateTime(2026, 11, 1), Parse("{ \"FirstSyncFrom\": \"2026-11-01\" }").FirstDeliveryFrom(new DateTime(2026, 12, 2)));
        }

        // ------------------------------------------------------------------ helpers

        private static AgentSettings Parse(string json)
        {
            return AgentSettings.FromJson(json, SettingsPath);
        }

        private static string Refused(string json)
        {
            return Assert.ThrowsExactly<SettingsException>(() => AgentSettings.FromJson(json, SettingsPath)).Message;
        }
    }
}
