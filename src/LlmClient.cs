using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace RevitAgent
{
    /// <summary>A model that takes Gemini-shaped contents and tool declarations and returns one model turn.</summary>
    public interface ILlm
    {
        JsonObject Generate(JsonArray contents, JsonArray tools, string system);
        string Name { get; }
    }

    /// <summary>Gemini REST API with function calling (same protocol as the Python service).</summary>
    public sealed class GeminiClient : ILlm
    {
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        readonly string _key;
        readonly string _model;
        public string Name => _model;

        public GeminiClient(string key, string model = "gemini-3.5-flash-lite")
        {
            _key = key;
            _model = model;
        }

        public static string FindKey()
        {
            var env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "gemini_key.txt");
            if (File.Exists(path)) return File.ReadAllText(path).Trim();
            throw new InvalidOperationException("No Gemini key: set GEMINI_API_KEY or create Downloads\\gemini_key.txt");
        }

        public JsonObject Generate(JsonArray contents, JsonArray tools, string system)
        {
            var body = new JsonObject
            {
                ["contents"] = contents.DeepClone(),
                ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = tools.DeepClone() }),
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
                ["generationConfig"] = new JsonObject { ["temperature"] = 0.0 }
            };
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{_model}:generateContent";
            for (int attempt = 0; ; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("x-goog-api-key", _key);
                using var resp = Http.Send(req);
                var text = new StreamReader(resp.Content.ReadAsStream()).ReadToEnd();
                if (resp.IsSuccessStatusCode)
                {
                    var root = JsonNode.Parse(text)!.AsObject();
                    var content = root["candidates"]?[0]?["content"]?.AsObject();
                    return content != null ? (JsonObject)content.DeepClone()
                        : new JsonObject { ["role"] = "model", ["parts"] = new JsonArray() };
                }
                int code = (int)resp.StatusCode;
                if ((code == 429 || code >= 500) && attempt < 4)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(Math.Min(60, 8 * Math.Pow(2, attempt))));
                    continue;
                }
                throw new InvalidOperationException($"Gemini HTTP {code}: {text.Substring(0, Math.Min(300, text.Length))}");
            }
        }
    }

    /// <summary>Small JSON helper for the local Python guidance service.</summary>
    public static class Service
    {
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        public static string BaseUrl = Environment.GetEnvironmentVariable("DGA_URL") ?? "http://127.0.0.1:8000";

        public static JsonNode Post(string path, JsonNode body)
        {
            try
            {
                using var resp = Http.PostAsync(BaseUrl + path,
                    new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonNode.Parse(text) ?? new JsonObject();
            }
            catch (Exception e)
            {
                return new JsonObject { ["error"] = $"guidance service not reachable at {BaseUrl}: {e.Message}" };
            }
        }

        public static bool IsUp()
        {
            try
            {
                using var resp = Http.GetAsync(BaseUrl + "/health").GetAwaiter().GetResult();
                return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }
    }

    static class JsonExt
    {
        public static string Str(this JsonNode? n, string key, string dflt = "")
            => n?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : dflt;

        public static double? Num(this JsonNode? n, string key)
        {
            if (n?[key] is not JsonValue v) return null;
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, out var p)) return p;
            return null;
        }

        public static long[] Ids(this JsonNode? n, string key)
            => n?[key] is JsonArray a
                ? a.Select(x => x is JsonValue v && v.TryGetValue<long>(out var l) ? l
                              : x is JsonValue w && w.TryGetValue<double>(out var d) ? (long)d
                              : x is JsonValue s && s.TryGetValue<string>(out var t) && long.TryParse(t, out var p) ? p : -1)
                   .Where(x => x >= 0).ToArray()
                : Array.Empty<long>();
    }
}
