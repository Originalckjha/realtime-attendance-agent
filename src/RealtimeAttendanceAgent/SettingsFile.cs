using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// Writes into the agent's settings.json what the agent itself learns: the machine's address and serial number, and
    /// (for the hrhub output) the key from pairing. Everything else in the file, keys and headers among it, stays exactly
    /// as it is.
    /// </summary>
    internal static class SettingsFile
    {
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly JsonDocumentOptions Reading = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>The settings JSON with MachineIp, MachinePort and (when given) MachineSerial set; other settings unchanged.</summary>
        public static string WithMachine(string json, string ip, int port, string serial)
        {
            JsonObject root = JsonNode.Parse(json, null, Reading) as JsonObject;
            if (root == null) throw new InvalidDataException("The settings file does not hold a JSON object.");

            Set(root, "MachineIp", JsonValue.Create(ip));
            Set(root, "MachinePort", JsonValue.Create(port));
            if (!string.IsNullOrWhiteSpace(serial)) Set(root, "MachineSerial", JsonValue.Create(serial.Trim()));
            return root.ToJsonString(Indented) + Environment.NewLine;
        }

        /// <summary>
        /// Saves the machine in the settings file. The new content goes to a file next to it that then replaces it, so the
        /// settings are never half-written and keep their permissions.
        /// </summary>
        public static void SaveMachine(string path, string ip, int port, string serial)
        {
            Replace(path, WithMachine(File.ReadAllText(path), ip, port, serial));
        }

        /// <summary>
        /// The settings JSON after pairing with HRHub: the hrhub output, HRHub's address and the key HRHub gave, always;
        /// the machine's address, port and serial number from HRHub only where the settings have none yet (a PC that
        /// already reads the machine keeps what works for it). <paramref name="json"/> may be null for a new PC.
        /// </summary>
        public static string WithPairing(string json, string url, string apiKey, string ip, int? port, string serial)
        {
            JsonObject root = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json, null, Reading) as JsonObject;
            if (root == null) throw new InvalidDataException("The settings file does not hold a JSON object.");

            Set(root, "Output", JsonValue.Create("hrhub"));
            Set(root, "HRHubUrl", JsonValue.Create(url.TrimEnd('/')));
            Set(root, "ApiKey", JsonValue.Create(apiKey));
            if (IsEmpty(root, "MachineIp")) Set(root, "MachineIp", JsonValue.Create(string.IsNullOrWhiteSpace(ip) ? string.Empty : ip.Trim()));
            if (IsEmpty(root, "MachinePort")) Set(root, "MachinePort", JsonValue.Create(port.HasValue && port.Value > 0 && port.Value <= 65535 ? port.Value : MachineNetwork.DefaultPort));
            if (IsEmpty(root, "MachineNumber")) Set(root, "MachineNumber", JsonValue.Create(1));
            if (IsEmpty(root, "MachinePassword")) Set(root, "MachinePassword", JsonValue.Create(0));
            if (IsEmpty(root, "MachineSerial") && !string.IsNullOrWhiteSpace(serial)) Set(root, "MachineSerial", JsonValue.Create(serial.Trim()));
            return root.ToJsonString(Indented) + Environment.NewLine;
        }

        /// <summary>Writes the paired settings (a new file, or the existing one replaced whole).</summary>
        public static void SavePairing(string path, string url, string apiKey, string ip, int? port, string serial)
        {
            string existing = File.Exists(path) ? File.ReadAllText(path) : null;
            string text = WithPairing(existing, url, apiKey, ip, port, serial);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            if (existing == null)
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
                return;
            }
            Replace(path, text);
        }

        private static void Replace(string path, string text)
        {
            string temporary = path + ".new";
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            try
            {
                File.Replace(temporary, path, null);
            }
            catch (IOException)
            {
                // Replacing is not possible everywhere (some network drives): overwrite in place instead.
                File.WriteAllText(path, text, new UTF8Encoding(false));
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private static bool IsEmpty(JsonObject root, string name)
        {
            string existing = root.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (existing == null) return true;
            JsonNode node = root[existing];
            if (node == null) return true;
            JsonValue value = node as JsonValue;
            string text;
            if (value != null && value.TryGetValue(out text)) return string.IsNullOrWhiteSpace(text);
            int number;
            if (value != null && value.TryGetValue(out number)) return number == 0 && !string.Equals(name, "MachinePassword", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        /// <summary>Sets a property, keeping the spelling (and position) of an existing one: settings are read case-insensitively.</summary>
        private static void Set(JsonObject root, string name, JsonNode value)
        {
            string existing = root.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            root[existing ?? name] = value;
        }
    }
}
