using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// Reads backend settings from a <c>.env</c> file (same file the Python services use).
    ///
    /// Lookup order for every key (first hit wins):
    ///   1. process environment variable
    ///   2. &lt;Unity project&gt;/.env   (in a player build: the folder next to the executable)
    ///   3. &lt;repo root&gt;/.env       (one level above the Unity project)
    ///
    /// Format: KEY=VALUE per line, '#' comments, optional surrounding quotes, optional "export ".
    /// Missing file = nothing set; callers fall back to their Inspector values.
    /// </summary>
    public static class DotEnv
    {
        public const string FileName = ".env";

        static Dictionary<string, string> values;

        public static string LoadedFrom { get; private set; } = "";

        static IEnumerable<string> CandidatePaths()
        {
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            yield return Path.Combine(project, FileName);
            yield return Path.GetFullPath(Path.Combine(project, "..", FileName));
        }

        static void EnsureLoaded()
        {
            if (values != null) return;
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            var used = new List<string>();
            foreach (var path in CandidatePaths())
            {
                if (!File.Exists(path)) continue;
                used.Add(path);
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    if (line.StartsWith("export ", StringComparison.Ordinal)) line = line.Substring(7).TrimStart();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (val.StartsWith("#", StringComparison.Ordinal))
                        val = "";   // "KEY=   # comment" = empty value
                    else if (val.Length >= 2 && (val[0] == '"' || val[0] == '\'') && val[val.Length - 1] == val[0])
                        val = val.Substring(1, val.Length - 2);
                    else
                    {
                        int hash = val.IndexOf(" #", StringComparison.Ordinal);   // inline comment
                        if (hash >= 0) val = val.Substring(0, hash).TrimEnd();
                    }
                    if (!values.ContainsKey(key)) values[key] = val;   // earlier file wins
                }
            }
            LoadedFrom = used.Count > 0 ? string.Join(", ", used) : "";
        }

        /// <summary>Value of <paramref name="key"/>, or <paramref name="def"/> if unset / empty.</summary>
        public static string Get(string key, string def = "")
        {
            string env = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(env)) return env.Trim();
            EnsureLoaded();
            return values.TryGetValue(key, out var v) && v.Length > 0 ? v : def;
        }

        public static bool Has(string key) => Get(key).Length > 0;

        /// <summary>true/false switch: 1/true/yes/on vs 0/false/no/off. Anything else = <paramref name="def"/>.</summary>
        public static bool Bool(string key, bool def)
        {
            switch (Get(key).ToLowerInvariant())
            {
                case "1": case "true": case "yes": case "on": return true;
                case "0": case "false": case "no": case "off": return false;
                default: return def;
            }
        }

        /// <summary>Split "scheme://host:port[/path]" into host and port. False if it does not parse.</summary>
        public static bool TryHostPort(string url, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(url)) return false;
            if (!url.Contains("://")) url = "udp://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Port <= 0) return false;
            host = uri.Host;
            port = uri.Port;
            return true;
        }

        /// <summary>Forget cached file values (tests, or after editing .env while the editor is open).</summary>
        public static void Reload()
        {
            values = null;
            LoadedFrom = "";
        }
    }
}
