using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyFrame.Configuration;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    public sealed class AiGeneratedFile
    {
        public string Filename { get; set; } = string.Empty;
        public string Type { get; set; } = "js";
        public string Content { get; set; } = string.Empty;
    }

    public sealed class AiGeneratedAddon
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Filename { get; set; } = string.Empty;
        public List<ThemeVar> Vars { get; set; } = new();
    }

    public sealed class AiGeneratedPackage
    {
        public string Summary { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0.0";
        public List<string> Permissions { get; set; } = new();
        public List<ModVar> Vars { get; set; } = new();
        public List<AiGeneratedAddon> Addons { get; set; } = new();
        public List<AiGeneratedFile> Files { get; set; } = new();
    }

    public static class AiLlmService
    {
        private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
        private static readonly JsonSerializerOptions _jsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static bool IsConfigured(PluginConfiguration config, IApplicationPaths paths)
        {
            if (config == null) return false;
            var provider = (config.AiProvider ?? "none").Trim().ToLowerInvariant();
            if (provider == "none" || string.IsNullOrEmpty(provider)) return false;

            if (provider == "custom")
                return !string.IsNullOrWhiteSpace(config.AiCustomBaseUrl);

            var key = AiKeyVault.Decrypt(config.AiApiKeyEncrypted, paths);
            return !string.IsNullOrWhiteSpace(key);
        }

        public static async Task<string> CompleteAsync(
            PluginConfiguration config,
            IApplicationPaths paths,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct = default)
        {
            var provider = (config.AiProvider ?? "none").Trim().ToLowerInvariant();
            var apiKey = AiKeyVault.Decrypt(config.AiApiKeyEncrypted, paths);
            var model = string.IsNullOrWhiteSpace(config.AiModel) ? DefaultModel(provider) : config.AiModel.Trim();

            return provider switch
            {
                "openai" => await CallOpenAiCompatibleAsync("https://api.openai.com/v1", apiKey, model, systemPrompt, userPrompt, ct),
                "custom" => await CallOpenAiCompatibleAsync(config.AiCustomBaseUrl, apiKey, model, systemPrompt, userPrompt, ct),
                "anthropic" => await CallAnthropicAsync(apiKey, model, systemPrompt, userPrompt, ct),
                "gemini" => await CallGeminiAsync(apiKey, model, systemPrompt, userPrompt, ct),
                _ => throw new InvalidOperationException("AI provider is not configured.")
            };
        }

        public static AiGeneratedPackage ParseGeneratedPackage(string rawText)
        {
            var cleaned = StripCodeFences(rawText);
            int firstBrace = cleaned.IndexOf('{');
            int lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
                cleaned = cleaned.Substring(firstBrace, lastBrace - firstBrace + 1);

            var pkg = JsonSerializer.Deserialize<AiGeneratedPackage>(cleaned, _jsonOpts);
            if (pkg == null || pkg.Files == null || pkg.Files.Count == 0)
                throw new InvalidOperationException("AI response did not contain valid JellyFrame files JSON.");
            return pkg;
        }

        private static string DefaultModel(string provider) => provider switch
        {
            "openai" => "gpt-4o",
            "anthropic" => "claude-sonnet-4-20250514",
            "gemini" => "gemini-2.5-flash",
            _ => "llama3.2"
        };

        private static async Task<string> CallOpenAiCompatibleAsync(
            string baseUrl,
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException("Custom AI endpoint Base URL is required.");

            var endpoint = baseUrl.TrimEnd('/') + "/chat/completions";
            if (baseUrl.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                endpoint = baseUrl.TrimEnd('/');

            var bodyObj = new
            {
                model,
                temperature = 0.2,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"LLM HTTP {(int)resp.StatusCode}: {Truncate(respText, 400)}");

            using var doc = JsonDocument.Parse(respText);
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
        }

        private static async Task<string> CallAnthropicAsync(
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Anthropic API key is not configured.");

            var bodyObj = new
            {
                model,
                max_tokens = 4096,
                system = systemPrompt,
                messages = new[] { new { role = "user", content = userPrompt } }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
            req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");
            req.Headers.Add("x-api-key", apiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");

            using var resp = await _http.SendAsync(req, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Anthropic HTTP {(int)resp.StatusCode}: {Truncate(respText, 400)}");

            using var doc = JsonDocument.Parse(respText);
            return doc.RootElement.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
        }

        private static async Task<string> CallGeminiAsync(
            string apiKey,
            string model,
            string systemPrompt,
            string userPrompt,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Gemini API key is not configured.");

            var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
            var bodyObj = new
            {
                systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
                contents = new[] { new { parts = new[] { new { text = userPrompt } } } },
                generationConfig = new { temperature = 0.2 }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct);
            var respText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}: {Truncate(respText, 400)}");

            using var doc = JsonDocument.Parse(respText);
            return doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString() ?? string.Empty;
        }

        private static string StripCodeFences(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var t = s.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal))
            {
                int nl = t.IndexOf('\n');
                if (nl >= 0) t = t.Substring(nl + 1);
                if (t.EndsWith("```", StringComparison.Ordinal))
                    t = t.Substring(0, t.Length - 3);
            }
            return t.Trim();
        }

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max);
    }
}
