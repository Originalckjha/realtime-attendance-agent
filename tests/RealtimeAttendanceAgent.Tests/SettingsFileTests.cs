using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>
    /// What the agent writes into its own settings.json: the machine's new address and serial number, and (hrhub) the key
    /// from pairing. Everything else, secrets above all, stays exactly as it was.
    /// </summary>
    [TestClass]
    public class SettingsFileTests
    {
        private const string Secret = "k3yK3yk3yK3yk3yK3yk3yK3yk3yK3yk3yK3yk3yK3yk3yK3y";

        // The settings file as Install-AttendanceAgent.ps1 writes it (Windows PowerShell's ConvertTo-Json).
        private const string InstalledSettings =
            "{\r\n    \"Output\":  \"webhook\",\r\n    \"WebhookUrl\":  \"https://example.com/punches\",\r\n" +
            "    \"WebhookHeaders\":  {\r\n                           \"X-Api-Key\":  \"" + Secret + "\"\r\n                       },\r\n" +
            "    \"MachineIp\":  \"192.168.10.35\",\r\n    \"MachinePort\":  5010,\r\n    \"MachineNumber\":  1,\r\n" +
            "    \"MachinePassword\":  0,\r\n    \"FirstSyncFrom\":  \"2026-11-01\"\r\n}\r\n";

        // ------------------------------------------------------------------ the machine's address

        [TestMethod]
        public void Saving_the_machine_changes_only_its_address_and_serial_number()
        {
            string json = SettingsFile.WithMachine(InstalledSettings, "192.168.10.8", 5010, "RSS2025TEST0001");

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                JsonElement root = document.RootElement;
                Assert.AreEqual("webhook", root.GetProperty("Output").GetString());
                Assert.AreEqual("https://example.com/punches", root.GetProperty("WebhookUrl").GetString());
                Assert.AreEqual(Secret, root.GetProperty("WebhookHeaders").GetProperty("X-Api-Key").GetString(), "the secret is kept exactly");
                Assert.AreEqual("192.168.10.8", root.GetProperty("MachineIp").GetString());
                Assert.AreEqual(5010, root.GetProperty("MachinePort").GetInt32());
                Assert.AreEqual(1, root.GetProperty("MachineNumber").GetInt32());
                Assert.AreEqual(0, root.GetProperty("MachinePassword").GetInt32());
                Assert.AreEqual("2026-11-01", root.GetProperty("FirstSyncFrom").GetString());
                Assert.AreEqual("RSS2025TEST0001", root.GetProperty("MachineSerial").GetString());
                CollectionAssert.AreEqual(
                    new[] { "Output", "WebhookUrl", "WebhookHeaders", "MachineIp", "MachinePort", "MachineNumber", "MachinePassword", "FirstSyncFrom", "MachineSerial" },
                    root.EnumerateObject().Select(p => p.Name).ToList(), "existing settings keep their place; the serial number is added at the end");
            }
        }

        [TestMethod]
        public void Saving_keeps_the_spelling_of_existing_settings_and_adds_no_duplicates()
        {
            string json = SettingsFile.WithMachine("{ \"output\": \"csv\", \"machineIp\": \"10.0.0.5\", \"machinePort\": 5005, \"machineSerial\": \"OLD\" }",
                "10.0.0.6", 5010, null);

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                List<string> names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
                CollectionAssert.AreEqual(new[] { "output", "machineIp", "machinePort", "machineSerial" }, names);
                Assert.AreEqual("10.0.0.6", document.RootElement.GetProperty("machineIp").GetString());
                Assert.AreEqual(5010, document.RootElement.GetProperty("machinePort").GetInt32());
                Assert.AreEqual("OLD", document.RootElement.GetProperty("machineSerial").GetString(), "no serial number given: the saved one stays");
            }
        }

        [TestMethod]
        public void The_settings_file_is_replaced_whole_and_nothing_is_left_behind()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("settings.json");
                File.WriteAllText(path, InstalledSettings);

                SettingsFile.SaveMachine(path, "192.168.10.8", 5010, "RSS2025TEST0001");

                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(path)))
                {
                    Assert.AreEqual("192.168.10.8", document.RootElement.GetProperty("MachineIp").GetString());
                    Assert.AreEqual(Secret, document.RootElement.GetProperty("WebhookHeaders").GetProperty("X-Api-Key").GetString());
                }
                CollectionAssert.AreEqual(new[] { "settings.json" }, Directory.GetFiles(folder.Path).Select(Path.GetFileName).ToList());
                Assert.AreEqual("RSS2025TEST0001", Settings(path).MachineSerial, "the agent reads what it saved");
            }
        }

        [TestMethod]
        public void A_settings_file_that_is_not_an_object_is_refused()
        {
            Assert.ThrowsExactly<InvalidDataException>(() => SettingsFile.WithMachine("[1, 2]", "192.168.10.8", 5010, null));
            Assert.Throws<JsonException>(() => SettingsFile.WithMachine("{ not json", "192.168.10.8", 5010, null));
        }

        // ------------------------------------------------------------------ pairing (hrhub)

        private const string Key = "pAiRpAiRpAiRpAiRpAiRpAiRpAiRpAiRpAiRpAiRpAiRpAiR";

        [TestMethod]
        public void Pairing_a_new_PC_writes_the_hrhub_output_the_key_and_where_HRHub_says_the_machine_is()
        {
            string json = SettingsFile.WithPairing(null, "https://hr.example.com/", Key, "192.168.10.8", 5010, "RSS2025TEST0001");

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                JsonElement root = document.RootElement;
                Assert.AreEqual("hrhub", root.GetProperty("Output").GetString());
                Assert.AreEqual("https://hr.example.com", root.GetProperty("HRHubUrl").GetString());
                Assert.AreEqual(Key, root.GetProperty("ApiKey").GetString());
                Assert.AreEqual("192.168.10.8", root.GetProperty("MachineIp").GetString());
                Assert.AreEqual(5010, root.GetProperty("MachinePort").GetInt32());
                Assert.AreEqual(1, root.GetProperty("MachineNumber").GetInt32());
                Assert.AreEqual(0, root.GetProperty("MachinePassword").GetInt32());
                Assert.AreEqual("RSS2025TEST0001", root.GetProperty("MachineSerial").GetString());
            }
        }

        [TestMethod]
        public void Without_a_machine_from_HRHub_the_address_stays_empty_so_the_agent_looks_for_it()
        {
            string json = SettingsFile.WithPairing(null, "https://hr.example.com", Key, null, null, null);

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                Assert.AreEqual(string.Empty, document.RootElement.GetProperty("MachineIp").GetString());
                Assert.AreEqual(5005, document.RootElement.GetProperty("MachinePort").GetInt32(), "Realtime's default port");
                Assert.IsFalse(document.RootElement.TryGetProperty("MachineSerial", out _));
            }
        }

        [TestMethod]
        public void Pairing_again_replaces_the_key_but_keeps_the_machine_this_PC_already_reads()
        {
            string existing = "{ \"Output\": \"csv\", \"HRHubUrl\": \"https://old.example.com\", \"ApiKey\": \"old-key-old-key-old-key-old-key-old\", \"MachineIp\": \"192.168.10.35\"," +
                              " \"MachinePort\": 5005, \"MachineNumber\": 2, \"MachinePassword\": 0, \"MachineSerial\": \"RSS2025TEST0001\", \"FirstSyncFrom\": \"2026-11-01\" }";

            string json = SettingsFile.WithPairing(existing, "https://hr.example.com", Key, "192.168.10.8", 5010, "RSS2025TEST0002");

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                JsonElement root = document.RootElement;
                Assert.AreEqual("hrhub", root.GetProperty("Output").GetString(), "pairing switches the agent to HRHub");
                Assert.AreEqual("https://hr.example.com", root.GetProperty("HRHubUrl").GetString());
                Assert.AreEqual(Key, root.GetProperty("ApiKey").GetString());
                Assert.AreEqual("192.168.10.35", root.GetProperty("MachineIp").GetString(), "what works on this PC stays");
                Assert.AreEqual(5005, root.GetProperty("MachinePort").GetInt32());
                Assert.AreEqual(2, root.GetProperty("MachineNumber").GetInt32());
                Assert.AreEqual("RSS2025TEST0001", root.GetProperty("MachineSerial").GetString());
                Assert.AreEqual("2026-11-01", root.GetProperty("FirstSyncFrom").GetString());
                Assert.AreEqual(9, root.EnumerateObject().Count(), "nothing duplicated");
            }
        }

        [TestMethod]
        public void Pairing_creates_the_settings_file_and_its_folder()
        {
            using (var temp = new TempFolder())
            {
                string folder = Path.Combine(temp.Path, "RealtimeAttendanceAgent");
                string path = Path.Combine(folder, "settings.json");

                SettingsFile.SavePairing(path, "https://hr.example.com", Key, "", null, null);
                Assert.IsTrue(File.Exists(path));
                SettingsFile.SavePairing(path, "https://hr.example.com", Key + "X", "192.168.10.8", 5010, null);

                AgentSettings settings = Settings(path);
                Assert.AreEqual(OutputKind.HRHub, settings.OutputKind);
                Assert.AreEqual(Key + "X", settings.ApiKey);
                Assert.AreEqual("192.168.10.8", settings.MachineIp, "the empty address is filled in");
                Assert.AreEqual(1, Directory.GetFiles(folder).Length, "no temporary file left");
            }
        }

        private static AgentSettings Settings(string path)
        {
            return AgentSettings.Load(path);
        }
    }
}
