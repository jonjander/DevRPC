#nullable enable
using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DevRpc.Protocol
{
    internal static class Json
    {
        /// <summary>Options for protocol messages.</summary>
        public static readonly JsonSerializerOptions Options = CreateOptions(indented: false);

        /// <summary>Indented variant for human/agent-facing output.</summary>
        public static readonly JsonSerializerOptions Indented = CreateOptions(indented: true);

        private static JsonSerializerOptions CreateOptions(bool indented)
        {
            var o = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                PropertyNameCaseInsensitive = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = indented,
            };
            o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            return o;
        }

        public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

        public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

        public static string ToText(JsonNode? node, bool indented = true)
            => node == null ? "null" : node.ToJsonString(indented ? Indented : Options);

        public static string? GetString(JsonObject? obj, string name)
        {
            if (obj == null || !obj.TryGetPropertyValue(name, out var node) || node == null) return null;
            if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            return node.ToJsonString();
        }

        public static int? GetInt(JsonObject? obj, string name)
        {
            if (obj == null || !obj.TryGetPropertyValue(name, out var node) || node == null) return null;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<long>(out var l)) return (int)l;
                if (v.TryGetValue<double>(out var d)) return (int)d;
                if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
            }
            return null;
        }

        public static bool? GetBool(JsonObject? obj, string name)
        {
            if (obj == null || !obj.TryGetPropertyValue(name, out var node) || node == null) return null;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<bool>(out var b)) return b;
                if (v.TryGetValue<string>(out var s))
                {
                    if (bool.TryParse(s, out var p)) return p;
                    if (s == "1" || string.Equals(s, "on", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase)) return true;
                    if (s == "0" || string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "no", StringComparison.OrdinalIgnoreCase)) return false;
                }
                if (v.TryGetValue<int>(out var i)) return i != 0;
            }
            return null;
        }
    }
}
