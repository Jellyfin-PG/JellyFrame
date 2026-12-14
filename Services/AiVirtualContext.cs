using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    public sealed class VirtualDocSnapshot
    {
        public string DocId { get; set; } = string.Empty;
        public int Version { get; set; }
        public string SchemaHash { get; set; } = string.Empty;
        public string ManifestHash { get; set; } = string.Empty;
        public Dictionary<string, string> FileHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Provider { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public DateTime UpdatedUtc { get; set; }
    }

    public sealed class VirtualDocBuildResult
    {
        public string SystemPrompt { get; set; } = string.Empty;
        public string UserPrompt { get; set; } = string.Empty;
        public int ContextVersion { get; set; }
        public string Mode { get; set; } = "full"; // "full" | "delta"
        public int SavedChars { get; set; }
    }

    /// <summary>
    /// Maintains versioned virtual context snapshots per mod/theme so follow-up
    /// AI generations only send changed manifest fields and modified files
    /// instead of re-sending unchanged baseline context.
    /// </summary>
    public static class AiVirtualContext
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static readonly object _lock = new();

        public static VirtualDocSnapshot Load(string kind, string targetId, IApplicationPaths paths)
        {
            var path = GetSnapshotPath(kind, targetId, paths);
            lock (_lock)
            {
                if (!File.Exists(path)) return null;
                try
                {
                    return JsonSerializer.Deserialize<VirtualDocSnapshot>(File.ReadAllText(path, Encoding.UTF8), JsonOpts);
                }
                catch { return null; }
            }
        }

        public static VirtualDocSnapshot Save(VirtualDocSnapshot snapshot, string kind, string targetId, IApplicationPaths paths)
        {
            var path = GetSnapshotPath(kind, targetId, paths);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (_lock)
            {
                File.WriteAllText(path, JsonSerializer.Serialize(snapshot, JsonOpts), Encoding.UTF8);
            }
            return snapshot;
        }

        public static void Reset(string kind, string targetId, IApplicationPaths paths)
        {
            var path = GetSnapshotPath(kind, targetId, paths);
            lock (_lock)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }

        public static string ShortHash(string content)
        {
            if (string.IsNullOrEmpty(content)) return "empty";
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
            return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
        }

        private static string GetSnapshotPath(string kind, string targetId, IApplicationPaths paths)
        {
            var root = paths != null && !string.IsNullOrWhiteSpace(paths.DataPath)
                ? Path.Combine(paths.DataPath, "JellyFrame", "ai-context")
                : Path.Combine(Path.GetTempPath(), "JellyFrame", "ai-context");
            var safeKind = string.Equals(kind, "theme", StringComparison.OrdinalIgnoreCase) ? "theme" : "mod";
            var safeId = Regex.Replace(string.IsNullOrWhiteSpace(targetId) ? "_new" : targetId, @"[^\w\-.]", "_");
            return Path.Combine(root, $"{safeKind}_{safeId}.vdoc.json");
        }
    }
}
