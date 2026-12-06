using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace YgoMasterClient
{
    internal static class PveText
    {
        static Dictionary<string, object> text = new Dictionary<string, object>();

        internal static void Apply(Dictionary<string, object> configured, string file)
        {
            if (string.Equals(file.Replace('\\', '/'), "Text/ClientSettings.en.json", StringComparison.OrdinalIgnoreCase))
            {
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DuelStarter.zh-TW.json"))
                using (var reader = new StreamReader(stream))
                {
                    var translations = (Dictionary<string, object>)MiniJSON.Json.Deserialize(reader.ReadToEnd());
                    foreach (var pair in translations) configured[pair.Key] = pair.Value;
                }
            }
            text = configured;
        }

        internal static string Get(string key, string fallback)
        {
            object value;
            return text.TryGetValue(key, out value) && value is string ? (string)value : fallback;
        }

        internal static string Label<T>(string raw) where T : struct
        {
            return raw == null ? null : Get(typeof(T).Name + "." + raw, raw);
        }

        internal static string Value<T>(string label) where T : struct
        {
            foreach (string name in Enum.GetNames(typeof(T)))
            {
                if (Label<T>(name) == label) return name;
            }
            return label;
        }

        // Older duel presets store these four UI choices as English strings.
        // Music asset IDs and numeric track selections pass through unchanged.
        static readonly Dictionary<string, string> musicKeys = new Dictionary<string, string> {
            { "Random", "CustomTextRandom" }, { "Default", "CustomTextDefault" },
            { "P1's duel field", "CustomTextDuelStarterP1DuelField" },
            { "P2's duel field", "CustomTextDuelStarterP2DuelField" }
        };

        internal static string MusicLabel(string raw)
        {
            string key;
            return raw != null && musicKeys.TryGetValue(raw, out key) ? Get(key, raw) : raw;
        }

        internal static string MusicValue(string label)
        {
            foreach (var pair in musicKeys)
            {
                if (Get(pair.Value, pair.Key) == label) return pair.Key;
            }
            return label;
        }
    }
}
