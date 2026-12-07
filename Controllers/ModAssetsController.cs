using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyFrame.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyFrame.Controllers
{
    /// <summary>
    /// Serves the combined CSS and JS bundles for all currently enabled mods
    /// with content-hashed ETags and <c>no-cache</c> revalidation, as well as
    /// frontend <c>.wasm</c> binaries with <c>application/wasm</c>.
    /// </summary>
    [ApiController]
    [AllowAnonymous]
    [Route("JellyFrame")]
    public class ModAssetsController : ControllerBase
    {
        private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly JsonSerializerOptions _jsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        [HttpGet("assets/mods.css")]
        [Produces("text/css")]
        public IActionResult GetModsCss()
        {
            var (content, hash) = ModInjector.GetCssBundle();
            return ServeBundle(content, hash, "text/css; charset=utf-8");
        }

        [HttpGet("assets/mods.js")]
        [Produces("application/javascript")]
        public IActionResult GetModsJs()
        {
            var (content, hash) = ModInjector.GetJsBundle();
            return ServeBundle(content, hash, "application/javascript; charset=utf-8");
        }

        [HttpGet("mods/{modId}/wasm/{fileName}")]
        [Produces("application/wasm")]
        public async Task<IActionResult> GetFrontendWasm(string modId, string fileName)
        {
            if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(fileName) ||
                modId.Contains("..", StringComparison.Ordinal) || fileName.Contains("..", StringComparison.Ordinal) ||
                modId.IndexOfAny(new[] { '/', '\\' }) >= 0 || fileName.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                return BadRequest();
            }

            var config = Plugin.Instance?.Configuration;
            var paths = Plugin.Instance?.AppPaths;
            if (config == null || paths == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (string.IsNullOrWhiteSpace(config.CachedMods))
                return NotFound();

            List<ModEntry> mods;
            try { mods = JsonSerializer.Deserialize<List<ModEntry>>(config.CachedMods, _jsonOpts); }
            catch { return StatusCode(500); }

            var mod = mods?.Find(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
            if (mod == null) return NotFound();

            var wasmFiles = mod.GetMatchingFiles("wasm", Plugin.ServerVersion);
            ModFileEntry target = null;
            foreach (var wf in wasmFiles)
            {
                var urlNoQuery = (wf.Url ?? string.Empty).Split('?')[0];
                if (string.Equals(Path.GetFileName(urlNoQuery), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    target = wf;
                    break;
                }
            }
            if (target == null && wasmFiles.Count == 1)
                target = wasmFiles[0];
            if (target == null)
                return NotFound();

            var wasmRoot = Path.GetFullPath(Path.Combine(paths.DataPath, "JellyFrame", "wasm"));
            var modHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mod.Id ?? "mod")), 0, 8).ToLowerInvariant();
            var fileHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Url ?? fileName)), 0, 12).ToLowerInvariant();
            var cacheDir = Path.GetFullPath(Path.Combine(wasmRoot, modHash));
            var cachePath = Path.GetFullPath(Path.Combine(cacheDir, fileHash + ".wasm"));

            if (!cachePath.StartsWith(wasmRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return BadRequest();

            Directory.CreateDirectory(cacheDir);

            byte[] bytes;
            if (System.IO.File.Exists(cachePath))
            {
                bytes = await System.IO.File.ReadAllBytesAsync(cachePath);
            }
            else if (System.IO.File.Exists(target.Url))
            {
                bytes = await System.IO.File.ReadAllBytesAsync(target.Url);
                await System.IO.File.WriteAllBytesAsync(cachePath, bytes);
            }
            else
            {
                bytes = await _http.GetByteArrayAsync(target.Url);
                await System.IO.File.WriteAllBytesAsync(cachePath, bytes);
            }

            Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
            return File(bytes, "application/wasm");
        }

        private IActionResult ServeBundle(string content, string hash, string contentType)
        {
            var etag = "\"" + hash + "\"";
            Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
            Response.Headers["ETag"] = etag;

            var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrEmpty(ifNoneMatch) &&
                (string.Equals(ifNoneMatch.Trim(), etag, StringComparison.Ordinal) ||
                 string.Equals(ifNoneMatch.Trim(), "W/" + etag, StringComparison.Ordinal)))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }

            return Content(content ?? string.Empty, contentType);
        }
    }
}
