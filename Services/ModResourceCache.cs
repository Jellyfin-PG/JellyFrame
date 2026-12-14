using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    public static class ModResourceCache
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _urlLocks
            = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, string> _memoryCache
            = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static SemaphoreSlim GetUrlLock(string url)
            => _urlLocks.GetOrAdd(url, _ => new SemaphoreSlim(1, 1));

        public static void InvalidatePath(string absolutePath)
        {
            if (string.IsNullOrWhiteSpace(absolutePath)) return;
            _memoryCache.TryRemove(absolutePath, out _);
            ModInjector.InvalidateCache();
        }

        public static Task<string> GetFileAsync(
            ModEntry mod,
            ModFileEntry file,
            Dictionary<string, string> vars,
            IApplicationPaths paths)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.Url))
                return Task.FromResult<string>(null);

            string fType = file.Type?.Trim().ToLowerInvariant() ?? "js";
            if (fType == "server") fType = "serverjs";
            bool isServer = fType == "serverjs" || fType == "serverts" || fType == "serverpy" || fType == "python";
            string version = !string.IsNullOrWhiteSpace(file.Version) ? file.Version : mod.Version;
            return GetResourceAsync(mod, fType, file.Url, (isServer ? null : vars), paths, version);
        }

        public static Task<string> GetJsAsync(
            ModEntry mod,
            Dictionary<string, string> vars,
            IApplicationPaths paths)
            => GetResourceAsync(mod, "js", mod.JsUrl, vars, paths, mod?.Version);

        public static Task<string> GetCssAsync(
            ModEntry mod,
            Dictionary<string, string> vars,
            IApplicationPaths paths)
            => GetResourceAsync(mod, "css", mod.CssUrl, vars, paths, mod?.Version);

        public static Task<string> GetServerJsAsync(
            ModEntry mod,
            IApplicationPaths paths)
            => GetResourceAsync(mod, "serverjs", mod.ServerJs, vars: null, paths: paths, version: mod?.Version);

        public static void InvalidateMod(string modId, IApplicationPaths paths)
        {
            var cacheDir = GetCacheDir(paths);
            if (Directory.Exists(cacheDir))
            {
                foreach (var file in Directory.GetFiles(cacheDir, SafeId(modId) + "__*"))
                {
                    try { File.Delete(file); } catch { }
                }
            }

            var prefix = SafeId(modId) + "__";
            foreach (var key in _memoryCache.Keys)
            {
                if (Path.GetFileName(key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    _memoryCache.TryRemove(key, out _);
                }
            }

            ModInjector.InvalidateCache();
        }

        /// <summary>
        /// Invalidate only cache files of a specific type ("css", "js", "serverjs")
        /// for a given mod. Used by the CSS hot-reload watcher.
        /// </summary>
        public static void InvalidateType(string modId, string type, IApplicationPaths paths)
        {
            var cacheDir = GetCacheDir(paths);
            if (Directory.Exists(cacheDir))
            {
                var prefix = SafeId(modId) + "__";
                foreach (var file in Directory.GetFiles(cacheDir, prefix + "*"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var parts = name.Split(new[] { "__" }, StringSplitOptions.None);
                    if (parts.Length >= 3 &&
                        string.Equals(parts[2], type, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }

            var memPrefix = SafeId(modId) + "__";
            foreach (var key in _memoryCache.Keys)
            {
                var fn = Path.GetFileName(key);
                if (fn.StartsWith(memPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(fn);
                    var parts = name.Split(new[] { "__" }, StringSplitOptions.None);
                    if (parts.Length >= 3 &&
                        string.Equals(parts[2], type, StringComparison.OrdinalIgnoreCase))
                    {
                        _memoryCache.TryRemove(key, out _);
                    }
                }
            }

            ModInjector.InvalidateCache();
        }

        public static void ClearAll(IApplicationPaths paths)
        {
            var cacheDir = GetCacheDir(paths);
            if (Directory.Exists(cacheDir))
            {
                foreach (var file in Directory.GetFiles(cacheDir))
                {
                    try { File.Delete(file); } catch { }
                }
            }

            _memoryCache.Clear();
            ModInjector.InvalidateCache();
        }

        public static void InvalidateCompiled(string modId, IApplicationPaths paths)
        {
            var cacheDir = GetCacheDir(paths);
            if (Directory.Exists(cacheDir))
            {
                foreach (var file in Directory.GetFiles(cacheDir, SafeId(modId) + "__*"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name.Split(new[] { "__" }, StringSplitOptions.None).Length >= 4)
                        try { File.Delete(file); } catch { }
                }
            }

            var prefix = SafeId(modId) + "__";
            foreach (var key in _memoryCache.Keys)
            {
                var fn = Path.GetFileName(key);
                if (fn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(fn);
                    var parts = name.Split(new[] { "__" }, StringSplitOptions.None);
                    if (parts.Length >= 4)
                    {
                        _memoryCache.TryRemove(key, out _);
                    }
                }
            }

            ModInjector.InvalidateCache();
        }

        private static async Task<string> GetResourceAsync(
            ModEntry mod,
            string type,
            string url,
            Dictionary<string, string> vars,
            IApplicationPaths paths,
            string version = null)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            var effectiveVersion = !string.IsNullOrWhiteSpace(version) ? version : mod?.Version;
            var cacheDir = GetCacheDir(paths);

            bool isServer = type == "serverjs" || type == "serverts" || type == "serverpy" || type == "python";
            var cacheFile = (isServer || vars == null)
                ? GetCacheFilePath(cacheDir, mod.Id, effectiveVersion, type, url, varsHash: null)
                : GetCacheFilePath(cacheDir, mod.Id, effectiveVersion, type, url, varsHash: HashVars(vars));

            if (_memoryCache.TryGetValue(cacheFile, out var memResource))
                return memResource;

            if (File.Exists(cacheFile))
            {
                try
                {
                    var content = await File.ReadAllTextAsync(cacheFile, Encoding.UTF8);
                    _memoryCache[cacheFile] = content;
                    return content;
                }
                catch { }
            }

            var urlLock = GetUrlLock(url);
            await urlLock.WaitAsync();
            try
            {
                if (_memoryCache.TryGetValue(cacheFile, out var memResource2))
                    return memResource2;

                if (File.Exists(cacheFile))
                {
                    var content = await File.ReadAllTextAsync(cacheFile, Encoding.UTF8);
                    _memoryCache[cacheFile] = content;
                    return content;
                }

                EvictStale(cacheDir, mod.Id, type, url);

                string raw;
                try
                {
                    if (File.Exists(url))
                    {
                        raw = await File.ReadAllTextAsync(url, Encoding.UTF8);
                    }
                    else
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                        request.Headers.TryAddWithoutValidation("Pragma", "no-cache");
                        using var response = await Http.SendAsync(request);
                        response.EnsureSuccessStatusCode();
                        raw = await response.Content.ReadAsStringAsync();
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[JellyFrame] Failed to download {type} for '{mod.Id}' from {url}: {ex.Message}");
                    return null;
                }

                string compiled = (type == "serverjs" || vars == null)
                    ? raw
                    : SubstituteVars(raw, vars);

                Directory.CreateDirectory(cacheDir);
                await File.WriteAllTextAsync(cacheFile, compiled, Encoding.UTF8);
                _memoryCache[cacheFile] = compiled;

                return compiled;
            }
            finally
            {
                urlLock.Release();
            }
        }

        private static string SubstituteVars(string source, Dictionary<string, string> vars)
        {
            if (vars == null || vars.Count == 0) return source;

            foreach (var kv in vars)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                source = source.Replace(
                    "{{" + kv.Key + "}}",
                    kv.Value ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
            }

            return source;
        }

        public static (int fileCount, long totalBytes, string cacheDir) GetInfo(IApplicationPaths paths)
        {
            var dir = GetCacheDir(paths);
            if (!Directory.Exists(dir)) return (0, 0, dir);
            var files = Directory.GetFiles(dir);
            long total = 0;
            foreach (var f in files) try { total += new FileInfo(f).Length; } catch { }
            return (files.Length, total, dir);
        }

        private static string GetCacheDir(IApplicationPaths paths)
            => Path.Combine(paths.DataPath, "JellyFrame", "mods");

        private static string GetCacheFilePath(string cacheDir, string modId, string version, string type, string url, string varsHash)
        {
            var ext = type switch
            {
                "css" => "css",
                "ts" or "serverts" => "ts",
                "serverpy" or "python" => "py",
                _ => "js"
            };
            var uHash = HashUrl(url);
            var name = varsHash != null
                ? $"{SafeId(modId)}__{SafeId(version)}__{type}__{uHash}__{varsHash}.{ext}"
                : $"{SafeId(modId)}__{SafeId(version)}__{type}__{uHash}.{ext}";
            return Path.Combine(cacheDir, name);
        }

        private static string HashUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "nourl";
            uint h = 2166136261u;
            foreach (char c in url) h = (h ^ c) * 16777619u;
            return h.ToString("x8");
        }

        private static string HashVars(Dictionary<string, string> vars)
        {
            if (vars == null || vars.Count == 0) return "novars";

            var keys = new List<string>(vars.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);

            uint h = 2166136261u;
            foreach (var k in keys)
            {
                foreach (char c in k) h = (h ^ c) * 16777619u;
                h = (h ^ '=') * 16777619u;
                foreach (char c in vars[k] ?? string.Empty) h = (h ^ c) * 16777619u;
                h = (h ^ ';') * 16777619u;
            }

            return h.ToString("x8");
        }

        private static void EvictStale(string cacheDir, string modId, string type, string url)
        {
            if (!Directory.Exists(cacheDir)) return;

            var uHash = HashUrl(url);
            foreach (var file in Directory.GetFiles(cacheDir, SafeId(modId) + "__*"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var parts = name.Split(new[] { "__" }, StringSplitOptions.None);

                if (parts.Length >= 4 && parts[2] == type && parts[3] == uHash)
                {
                    try { File.Delete(file); } catch { }
                    _memoryCache.TryRemove(file, out _);
                }
            }
        }

        private static readonly Regex _safeIdRegex = new Regex(@"[^\w\-.]", RegexOptions.Compiled);
        private static string SafeId(string s)
            => _safeIdRegex.Replace(s ?? "unknown", "_");
    }
}