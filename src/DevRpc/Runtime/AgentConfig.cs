using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Agent settings. Sources, highest priority first: explicit DevRpcAgent.Start(...) arguments,
    /// environment variables (DEVRPC_*), devrpc.json next to the executable. Without URL and key the
    /// agent stays completely inert.
    /// </summary>
    internal sealed class AgentConfig
    {
        public string Url = "";
        public string Key = "";
        public string Name = "";
        public bool Hosted;
        public string? HostInstanceId;
        public bool? Console;
        public string? LogLevel;
        public bool? FirstChance;

        public static AgentConfig? Load(string? url = null, string? key = null, string? name = null)
        {
            if (IsTrue(Env("DEVRPC_DISABLED"))) return null;

            JsonObject? file = null;
            try
            {
                foreach (var dir in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    var path = Path.Combine(dir, "devrpc.json");
                    if (!File.Exists(path)) continue;
                    file = JsonNode.Parse(File.ReadAllText(path), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
                    break;
                }
            }
            catch (Exception ex)
            {
                SelfLog.Write("ignoring devrpc.json: " + ex.Message);
            }

            var cfg = new AgentConfig
            {
                Url = First(url, Env("DEVRPC_URL"), Json.GetString(file, "url")) ?? "",
                Key = First(key, Env("DEVRPC_KEY"), Json.GetString(file, "key")) ?? "",
                Name = Sanitize(First(name, Env("DEVRPC_NAME"), Json.GetString(file, "name")) ?? DefaultName()),
                Hosted = IsTrue(Env("DEVRPC_HOSTED")),
                HostInstanceId = Env("DEVRPC_HOST_INSTANCE"),
                Console = ParseBool(Env("DEVRPC_CONSOLE")) ?? Json.GetBool(file, "console"),
                LogLevel = First(Env("DEVRPC_LOG_LEVEL"), Json.GetString(file, "logLevel")),
                FirstChance = ParseBool(Env("DEVRPC_FIRST_CHANCE")) ?? Json.GetBool(file, "firstChance"),
            };
            if (cfg.Url.Length == 0 || cfg.Key.Length == 0) return null;
            try { CcConnection.ToWebSocketUri(cfg.Url); }
            catch (Exception ex)
            {
                SelfLog.Write("invalid DEVRPC_URL '" + cfg.Url + "': " + ex.Message);
                return null;
            }
            return cfg;
        }

        /// <summary>
        /// Removes the DEVRPC_* variables from this process once they have been read, so processes the app starts
        /// (shell commands, helpers) neither inherit the key nor connect under the same target name.
        /// </summary>
        public static void ScrubEnvironment()
        {
            foreach (var name in new[] { "DEVRPC_URL", "DEVRPC_KEY", "DEVRPC_NAME", "DEVRPC_HOSTED", "DEVRPC_HOST_INSTANCE" })
            {
                try { Environment.SetEnvironmentVariable(name, null); } catch { }
            }
        }

        public static string DefaultName()
        {
            return Agent.AppName() + "@" + Environment.MachineName;
        }

        /// <summary>Target names appear in URLs: keep them to [A-Za-z0-9._@-].</summary>
        public static string Sanitize(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (var c in name.Trim())
                sb.Append(char.IsLetterOrDigit(c) && c < 128 || c == '.' || c == '_' || c == '-' || c == '@' ? c : '-');
            var s = sb.ToString().Trim('-');
            return s.Length == 0 ? "app" : s.Length > 100 ? s.Substring(0, 100) : s;
        }

        private static string? Env(string name)
        {
            try
            {
                var v = Environment.GetEnvironmentVariable(name);
                return string.IsNullOrWhiteSpace(v) ? null : v!.Trim();
            }
            catch { return null; }
        }

        private static string? First(params string?[] values)
        {
            foreach (var v in values)
                if (!string.IsNullOrWhiteSpace(v)) return v;
            return null;
        }

        private static bool IsTrue(string? v) => ParseBool(v) == true;

        private static bool? ParseBool(string? v)
        {
            if (v == null) return null;
            if (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "on", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "no", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
    }
}
