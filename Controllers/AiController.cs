using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyFrame.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyFrame.Controllers
{
    [ApiController]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Route("JellyFrame/api/ai")]
    public class AiController : ControllerBase
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        [HttpGet("status")]
        public IActionResult GetStatus()
        {
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            var config = Plugin.Instance?.Configuration;
            var paths = Plugin.Instance?.AppPaths;
            if (config == null || paths == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable);

            var plainKey = AiKeyVault.Decrypt(config.AiApiKeyEncrypted, paths);
            return Ok(new
            {
                configured = AiLlmService.IsConfigured(config, paths),
                provider = config.AiProvider ?? "none",
                model = config.AiModel ?? string.Empty,
                baseUrl = config.AiCustomBaseUrl ?? string.Empty,
                hasKey = !string.IsNullOrEmpty(plainKey),
                keyHint = AiKeyVault.MaskHint(plainKey)
            });
        }

        [HttpPost("config")]
        public IActionResult SaveConfig([FromBody] AiConfigRequest body)
        {
            var plugin = Plugin.Instance;
            if (plugin == null || body == null)
                return BadRequest(new { error = "Invalid request" });

            var provider = (body.Provider ?? "none").Trim().ToLowerInvariant();
            var baseUrl = (body.BaseUrl ?? string.Empty).Trim();
            if (provider == "custom" && !string.IsNullOrEmpty(baseUrl))
            {
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedUri) ||
                    (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
                {
                    return BadRequest(new { error = "BaseUrl must be an http:// or https:// URL." });
                }
            }

            var config = plugin.Configuration;
            config.AiProvider = provider;
            config.AiModel = (body.Model ?? string.Empty).Trim();
            config.AiCustomBaseUrl = baseUrl;

            if (body.ClearKey)
            {
                config.AiApiKeyEncrypted = string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(body.ApiKey))
            {
                config.AiApiKeyEncrypted = AiKeyVault.Encrypt(body.ApiKey.Trim(), plugin.AppPaths);
            }

            plugin.SaveConfiguration();
            return Ok(new
            {
                ok = true,
                configured = AiLlmService.IsConfigured(config, plugin.AppPaths)
            });
        }

        [HttpPost("test")]
        public async Task<IActionResult> TestConnection(CancellationToken ct)
        {
            var plugin = Plugin.Instance;
            if (plugin == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!AiLlmService.IsConfigured(plugin.Configuration, plugin.AppPaths))
                return BadRequest(new { ok = false, message = "AI provider is not configured." });

            try
            {
                var reply = await AiLlmService.CompleteAsync(
                    plugin.Configuration,
                    plugin.AppPaths,
                    "Reply with a single word: OK",
                    "ping",
                    ct);
                return Ok(new { ok = true, message = "Connected: " + (reply ?? "OK").Trim() });
            }
            catch (Exception ex)
            {
                return BadRequest(new { ok = false, message = ex.Message });
            }
        }

        [HttpPost("generate")]
        public async Task<IActionResult> Generate([FromBody] AiGenerateRequest body, CancellationToken ct)
        {
            var plugin = Plugin.Instance;
            if (plugin == null || body == null || string.IsNullOrWhiteSpace(body.Prompt))
                return BadRequest(new { error = "Prompt is required" });

            if (!AiLlmService.IsConfigured(plugin.Configuration, plugin.AppPaths))
                return BadRequest(new { error = "AI provider is not configured in JellyFrame Settings." });

            var kind = string.Equals(body.Kind, "theme", StringComparison.OrdinalIgnoreCase) ? "theme" : "mod";
            var vdoc = AiContextBuilder.BuildVersionedContext(
                kind,
                body.Prompt,
                body.TargetId,
                body.Language,
                body.KnownContextVersion,
                plugin.Configuration,
                plugin.AppPaths);

            try
            {
                var raw = await AiLlmService.CompleteAsync(plugin.Configuration, plugin.AppPaths, vdoc.SystemPrompt, vdoc.UserPrompt, ct);
                var pkg = AiLlmService.ParseGeneratedPackage(raw);
                return Ok(new
                {
                    ok = true,
                    package = pkg,
                    contextVersion = vdoc.ContextVersion,
                    contextMode = vdoc.Mode,
                    savedChars = vdoc.SavedChars
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { ok = false, error = ex.Message });
            }
        }

        [HttpPost("apply")]
        public IActionResult ApplyGenerated([FromBody] AiApplyRequest body)
        {
            var plugin = Plugin.Instance;
            if (plugin == null || body?.Package == null)
                return BadRequest(new { error = "Package is required" });

            var config = plugin.Configuration;
            var paths = plugin.AppPaths;
            var pkg = body.Package;
            bool isTheme = string.Equals(body.Kind, "theme", StringComparison.OrdinalIgnoreCase);

            var rawId = !string.IsNullOrWhiteSpace(body.TargetId) ? body.TargetId : pkg.Id;
            var safeId = Regex.Replace(string.IsNullOrWhiteSpace(rawId) ? ("ai-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()) : rawId, @"[^\w\-]", "-").ToLowerInvariant();

            var baseDir = Path.GetFullPath(Path.Combine(paths.DataPath, "JellyFrame", isTheme ? "ai-themes" : "ai-mods", safeId));
            Directory.CreateDirectory(baseDir);

            var savedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in pkg.Files ?? new List<AiGeneratedFile>())
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Filename)) continue;
                var safeFile = Regex.Replace(Path.GetFileName(f.Filename), @"[^\w\-.]", "_");
                if (string.IsNullOrWhiteSpace(safeFile) || safeFile == "." || safeFile == "..")
                    continue;
                var fullPath = Path.GetFullPath(Path.Combine(baseDir, safeFile));
                if (!fullPath.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;

                System.IO.File.WriteAllText(fullPath, f.Content ?? string.Empty, Encoding.UTF8);
                savedFiles[f.Filename] = fullPath;
            }

            if (isTheme)
            {
                ApplyThemePackage(config, paths, safeId, pkg, savedFiles, body.Activate);
            }
            else
            {
                ApplyModPackage(config, paths, safeId, pkg, savedFiles, body.Activate);
            }

            plugin.SaveConfiguration();
            FileTransformationRegistrar.UpdateLoomInjection();
            return Ok(new { ok = true, id = safeId });
        }

        internal static void ApplyModPackage(
            Configuration.PluginConfiguration config,
            MediaBrowser.Common.Configuration.IApplicationPaths paths,
            string id,
            AiGeneratedPackage pkg,
            Dictionary<string, string> savedFiles,
            bool enable)
        {
            var mods = new List<ModEntry>();
            if (!string.IsNullOrWhiteSpace(config.CachedMods))
            {
                try { mods = JsonSerializer.Deserialize<List<ModEntry>>(config.CachedMods, JsonOpts) ?? mods; }
                catch { }
            }

            var existing = mods.Find(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new ModEntry { Id = id };
                mods.Add(existing);
            }

            existing.Name = string.IsNullOrWhiteSpace(pkg.Name) ? id : pkg.Name;
            existing.Author = string.IsNullOrWhiteSpace(existing.Author) ? "AI Generated" : existing.Author;
            existing.Description = pkg.Description ?? pkg.Summary ?? string.Empty;
            existing.Version = string.IsNullOrWhiteSpace(pkg.Version) ? "1.0.0" : pkg.Version;
            existing.Permissions = pkg.Permissions ?? new List<string>();
            existing.Vars = pkg.Vars ?? new List<ModVar>();
            existing.Files = new List<ModFileEntry>();

            foreach (var f in pkg.Files ?? new List<AiGeneratedFile>())
            {
                if (f == null || !savedFiles.TryGetValue(f.Filename, out var localPath)) continue;
                existing.Files.Add(new ModFileEntry
                {
                    Type = (f.Type ?? "js").ToLowerInvariant(),
                    Url = localPath,
                    Version = existing.Version
                });
            }

            config.CachedMods = JsonSerializer.Serialize(mods, JsonOpts);
            if (enable)
            {
                config.EnabledMods ??= new List<string>();
                if (!config.EnabledMods.Exists(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
                    config.EnabledMods.Add(id);
            }

            ModResourceCache.InvalidateMod(id, paths);
            ModInjector.InvalidateCache();
        }

        internal static void ApplyThemePackage(
            Configuration.PluginConfiguration config,
            MediaBrowser.Common.Configuration.IApplicationPaths paths,
            string id,
            AiGeneratedPackage pkg,
            Dictionary<string, string> savedFiles,
            bool activate)
        {
            var themes = new List<ThemeEntry>();
            if (!string.IsNullOrWhiteSpace(config.CachedThemes))
            {
                try { themes = JsonSerializer.Deserialize<List<ThemeEntry>>(config.CachedThemes, JsonOpts) ?? themes; }
                catch { }
            }

            var existing = themes.Find(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new ThemeEntry { Id = id };
                themes.Add(existing);
            }

            existing.Name = string.IsNullOrWhiteSpace(pkg.Name) ? id : pkg.Name;
            existing.Author = string.IsNullOrWhiteSpace(existing.Author) ? "AI Generated" : existing.Author;
            existing.Description = pkg.Description ?? pkg.Summary ?? string.Empty;
            existing.Version = string.IsNullOrWhiteSpace(pkg.Version) ? "1.0.0" : pkg.Version;
            existing.Vars = new List<ThemeVar>();
            foreach (var v in pkg.Vars ?? new List<ModVar>())
            {
                existing.Vars.Add(new ThemeVar
                {
                    Key = v.Key,
                    Name = v.Name,
                    Description = v.Description,
                    Default = v.Default,
                    AllowGradient = v.AllowGradient
                });
            }

            existing.Files = new List<ThemeFileEntry>();
            foreach (var f in pkg.Files ?? new List<AiGeneratedFile>())
            {
                if (f == null || string.Equals(f.Type, "addon", StringComparison.OrdinalIgnoreCase)) continue;
                if (!savedFiles.TryGetValue(f.Filename, out var localPath)) continue;
                existing.Files.Add(new ThemeFileEntry
                {
                    Type = "css",
                    Url = localPath,
                    Version = existing.Version
                });
            }

            existing.Addons = new List<ThemeAddon>();
            foreach (var a in pkg.Addons ?? new List<AiGeneratedAddon>())
            {
                if (a == null || !savedFiles.TryGetValue(a.Filename ?? "", out var addonPath)) continue;
                existing.Addons.Add(new ThemeAddon
                {
                    Id = a.Id,
                    Name = a.Name,
                    Description = a.Description,
                    CssUrl = addonPath
                });
            }

            config.CachedThemes = JsonSerializer.Serialize(themes, JsonOpts);
            if (activate)
                config.ActiveTheme = id;

            ThemeResourceCache.InvalidateTheme(id, paths);
            ThemeInjector.InvalidateCache();
        }
    }

    public sealed class AiConfigRequest
    {
        public string Provider { get; set; }
        public string Model { get; set; }
        public string BaseUrl { get; set; }
        public string ApiKey { get; set; }
        public bool ClearKey { get; set; }
    }

    public sealed class AiGenerateRequest
    {
        public string Kind { get; set; } = "mod";
        public string Prompt { get; set; } = string.Empty;
        public string TargetId { get; set; }
        public string Language { get; set; }
        public int KnownContextVersion { get; set; }
    }

    public sealed class AiApplyRequest
    {
        public string Kind { get; set; } = "mod";
        public string TargetId { get; set; }
        public bool Activate { get; set; } = true;
        public AiGeneratedPackage Package { get; set; }
    }
}
