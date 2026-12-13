using System.IO;
using UnityEngine;

namespace DeltaAux.AI
{
    /// <summary>
    /// LLM endpoint used directly by Unity (target priority). OpenAI-compatible Chat Completions.
    ///
    /// Source, first hit wins:
    ///   1. .env / environment (see <see cref="DotEnv"/>):
    ///        LLM_BASE_URL=http://127.0.0.1:30000/v1   (Unity appends /chat/completions)
    ///        LLM_MODEL=your-model-name
    ///        LLM_API_KEY=...                          (optional, sent as "Authorization: Bearer ...")
    ///   2. Legacy ai_endpoints.json next to the Unity project (copy ai_endpoints.example.json):
    ///        {"llm_url": "http://127.0.0.1:30000/v1/chat/completions", "llm_model": "your-model-name"}
    /// Nothing configured = the LLM stage is skipped (NIL / rule fallback is used).
    /// </summary>
    public static class AIEndpoints
    {
        public const string FileName = "ai_endpoints.json";

        public static string LlmUrl { get; private set; } = "";
        public static string LlmModel { get; private set; } = "";
        public static string LlmApiKey { get; private set; } = "";
        public static string LoadedFrom { get; private set; } = "";

        static bool loaded;

        public static string FilePath => Path.GetFullPath(Path.Combine(Application.dataPath, "..", FileName));

        /// <summary>"http://host:port/v1" -> ".../v1/chat/completions" (a full URL is kept as is).</summary>
        public static string ChatCompletionsUrl(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return "";
            string u = baseUrl.TrimEnd('/');
            return u.EndsWith("/chat/completions") ? u : u + "/chat/completions";
        }

        /// <summary>Use this URL instead of the configured one (tests / runtime switch). null = reload config.</summary>
        public static void Override(string url, string model = "test-model")
        {
            if (url == null)
            {
                Load(force: true);
                return;
            }
            loaded = true;
            LlmUrl = url;
            LlmModel = model;
            LlmApiKey = "";
            LoadedFrom = "override";
        }

        public static void Load(bool force = false)
        {
            if (loaded && !force) return;
            loaded = true;
            LlmUrl = LlmModel = LlmApiKey = LoadedFrom = "";

            string baseUrl = DotEnv.Get("LLM_BASE_URL");
            if (baseUrl.Length > 0)
            {
                LlmUrl = ChatCompletionsUrl(baseUrl);
                LlmModel = DotEnv.Get("LLM_MODEL");
                LlmApiKey = DotEnv.Get("LLM_API_KEY");
                LoadedFrom = ".env (" + (DotEnv.LoadedFrom.Length > 0 ? DotEnv.LoadedFrom : "environment") + ")";
                return;
            }

            string path = FilePath;
            if (!File.Exists(path))
            {
                Debug.Log("[AIEndpoints] LLM_BASE_URL not set and no ai_endpoints.json — LLM stage skipped (see .env.example)");
                return;
            }
            var d = MiniJson.ParseObject(File.ReadAllText(path));
            LlmUrl = d.Str("llm_url");
            LlmModel = d.Str("llm_model");
            LlmApiKey = d.Str("llm_api_key");
            LoadedFrom = path;
        }

        /// <summary>Bearer header value to send, or null when no key is configured ("EMPTY" counts as none).</summary>
        public static string AuthorizationHeader =>
            string.IsNullOrEmpty(LlmApiKey) || LlmApiKey == "EMPTY" ? null : "Bearer " + LlmApiKey;
    }
}
