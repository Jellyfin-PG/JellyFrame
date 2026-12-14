using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JellyFrame.Configuration;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    /// <summary>
    /// Builds a compact, token-efficient system prompt containing the full
    /// JellyFrame mod/theme schemas, addon structure, jf.* API surface,
    /// and (when updating) the target entry's manifest and source files.
    /// </summary>
    public static class AiContextBuilder
    {
        private const int MaxFileCharsInContext = 14000;

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static string BuildSystemPrompt(string kind, string languageHint = null)
        {
            bool isTheme = string.Equals(kind, "theme", StringComparison.OrdinalIgnoreCase);
            var sb = new StringBuilder();

            sb.AppendLine("You are an expert JellyFrame developer for Jellyfin (10.10+/11+/12+).");
            sb.AppendLine("Respond ONLY with valid JSON (no markdown fences, no prose outside JSON) matching this schema:");
            sb.AppendLine("{");
            sb.AppendLine("  \"summary\": \"short 1-line summary of changes\",");
            sb.AppendLine("  \"id\": \"kebab-case-id\",");
            sb.AppendLine("  \"name\": \"Display Name\",");
            sb.AppendLine("  \"description\": \"Short description\",");
            sb.AppendLine("  \"version\": \"1.0.0\",");
            if (!isTheme)
                sb.AppendLine("  \"permissions\": [\"jellyfin.read\"],");
            sb.AppendLine("  \"vars\": [{ \"key\": \"MY_VAR\", \"name\": \"Label\", \"description\": \"...\", \"default\": \"#00a4dc\" }],");
            if (isTheme)
                sb.AppendLine("  \"addons\": [{ \"id\": \"addon-id\", \"name\": \"Addon\", \"description\": \"...\", \"filename\": \"addon.css\", \"vars\": [] }],");
            sb.AppendLine("  \"files\": [{ \"filename\": \"main.css\", \"type\": \"css\", \"content\": \"...\" }]");
            sb.AppendLine("}");
            sb.AppendLine();

            if (isTheme)
            {
                sb.AppendLine("THEME RULES:");
                sb.AppendLine("- files[].type is \"css\". Optional addons[].filename maps to a file in files[] with type \"addon\".");
                sb.AppendLine("- Use {{VAR_KEY}} placeholders in CSS for configurable vars.");
                sb.AppendLine("- Target Jellyfin Web DOM classes (.skinHeader, .mainDrawer, .cardBox, .cardScalable, .detailPageWrapperContainer, .emby-button, .osdControls, :root CSS vars).");
            }
            else
            {
                sb.AppendLine("MOD RULES:");
                sb.AppendLine("- Frontend files[].type: \"css\" | \"js\" | \"ts\". Use {{VAR_KEY}} in frontend CSS/JS/TS.");
                sb.AppendLine("- Backend files[].type: \"serverjs\" | \"serverts\" | \"serverpy\".");
                if (!string.IsNullOrWhiteSpace(languageHint))
                    sb.AppendLine("- Requested target language/stack: " + languageHint);
                sb.AppendLine("- Client JS/TS runs inside an IIFE; use MutationObserver for Jellyfin SPA route/DOM changes.");
                sb.AppendLine("- Server JS/TS runs in Jint ES6+ (strict mode); Python runs in IronPython 3 (on_start(jf), on_stop()).");
                sb.AppendLine();
                sb.AppendLine("COMPRESSED jf.* SERVER API SURFACE (declare matching permissions[]):");
                sb.AppendLine("Lifecycle: jf.vars[k], jf.serverVersion, jf.onStart(fn), jf.onStop(fn), jf.perms.has(p)");
                sb.AppendLine("Log/Cache: jf.log.{info,debug,warn,error}(msg,data?), jf.cache.{set(k,v,ttlMs?,persist?),get(k),has(k),delete(k)}");
                sb.AppendLine("Stores: jf.store[store].{get,set,delete,keys}, jf.userStore[store].{get(u,k),set(u,k,v),delete(u,k),users()}, jf.kv[shared-store].{get,set,delete,keys}");
                sb.AppendLine("LiteDB: jf.db[db] / jf.sharedDb[db.shared]: .table(n).{insert(row),upsert(row,{on:[cols]}),find(w?),findOne(w?),update(w,patch),delete(w?),count(w?),all()}, .query(n).where(w).orderBy(c,dir).limit(n).select(cols).run()/first()/count(), .transaction(fn), .migrate([{version,up}]). Where ops: eq,ne,gt,gte,lt,lte,like,in,between,isnull,notnull.");
                sb.AppendLine("HTTP/Routes: jf.http[http].{get(u,o?),post(u,b?,o?),put,delete,patch}, jf.routes.{get,post,put,delete,patch}(path, (req,res)=>), jf.routes.use((req,res,next)=>); req:{method,path,params,query,headers,body}; res:{status(c),json(o),send(t)}");
                sb.AppendLine("Schedule/Hooks/Bus: jf.scheduler[scheduler].{interval(ms,fn),cron(expr,fn),cancel(id),cancelAll()}, jf.webhooks[webhooks].{register(n,fn),send(url,payload,opts?)}, jf.bus[bus].{emit(e,d?),on(e,fn),off(id)}, jf.rpc[rpc].{handle(m,fn),call(mod,m,p?,ms?)}");
                sb.AppendLine("FS/OS: jf.fs[filesystem].{readText,writeText,readJson,writeJson,listDir,exists}, jf.os[os].{exec(cmd,o?),env(n),platform()}");
                sb.AppendLine("Jellyfin: jf.jellyfin[jellyfin.read].{getItem(id,u?),getItems(q),getLatestItems(u,lim?),getResumeItems(u,lim?),getUsers(),getLibraries(),getScheduledTasks(),on(evt,fn)}; [jellyfin.admin].{getSessions(),getActiveSessions(),sendMessageToSession(sid,h,t),sendMessageToAllSessions(h,t),stopPlayback(sid)}; [jellyfin.refresh].refreshMetadata(id); [jellyfin.tasks].{runScheduledTask(id),scanLibrary()}. Events: item.added,item.updated,item.removed,playback.started,playback.progress,playback.stopped,session.started,session.ended,userdata.saved,task.completed.");
            }

            return CompressWhitespace(sb.ToString());
        }

        public static VirtualDocBuildResult BuildVersionedContext(
            string kind,
            string userInstruction,
            string targetId,
            string languageHint,
            int knownContextVersion,
            PluginConfiguration config,
            IApplicationPaths paths)
        {
            bool isTheme = string.Equals(kind, "theme", StringComparison.OrdinalIgnoreCase);
            var fullSystem = BuildSystemPrompt(kind, languageHint);
            var schemaHash = AiVirtualContext.ShortHash(fullSystem);

            var (manifestJson, files) = LoadTargetState(isTheme, targetId, config, paths);
            var manifestHash = AiVirtualContext.ShortHash(manifestJson);
            var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in files)
                fileHashes[kv.Key] = AiVirtualContext.ShortHash(kv.Value);

            var prev = !string.IsNullOrWhiteSpace(targetId)
                ? AiVirtualContext.Load(kind, targetId, paths)
                : null;

            bool canDelta = prev != null
                && knownContextVersion > 0
                && prev.Version == knownContextVersion
                && string.Equals(prev.SchemaHash, schemaHash, StringComparison.Ordinal)
                && string.Equals(prev.Provider ?? "", config?.AiProvider ?? "", StringComparison.OrdinalIgnoreCase)
                && string.Equals(prev.Model ?? "", config?.AiModel ?? "", StringComparison.OrdinalIgnoreCase);

            int nextVersion = prev != null ? prev.Version + 1 : 1;
            var fullUser = FormatFullUserPrompt(isTheme, targetId, manifestJson, files, userInstruction);

            string chosenSystem;
            string chosenUser;
            string mode;
            int savedChars = 0;

            if (canDelta)
            {
                mode = "delta";
                chosenSystem = CompressWhitespace(
                    $"[VDoc:{kind}:{targetId}@v{prev.Version}->v{nextVersion} schema:{schemaHash}]\n" +
                    "Use your prior JellyFrame schema & context from v" + prev.Version + ". " +
                    "Only changed/new parts are included below. Respond ONLY with valid JSON matching the JellyFrame " +
                    (isTheme ? "theme" : "mod") + " schema.");

                var dSb = new StringBuilder();
                dSb.AppendLine($"TASK: INCREMENTAL UPDATE {kind.ToUpperInvariant()} ({targetId}) [v{prev.Version}->v{nextVersion}]");
                if (string.Equals(manifestHash, prev.ManifestHash, StringComparison.Ordinal))
                    dSb.AppendLine("MANIFEST: [unchanged]");
                else if (!string.IsNullOrEmpty(manifestJson))
                {
                    dSb.AppendLine("MANIFEST (updated):");
                    dSb.AppendLine(manifestJson);
                }

                var unchanged = new List<string>();
                foreach (var kv in files)
                {
                    if (prev.FileHashes != null &&
                        prev.FileHashes.TryGetValue(kv.Key, out var oldH) &&
                        string.Equals(oldH, fileHashes[kv.Key], StringComparison.Ordinal))
                    {
                        unchanged.Add(kv.Key);
                    }
                    else
                    {
                        dSb.AppendLine($"FILE [{kv.Key}] (new/modified):");
                        dSb.AppendLine(TruncateFile(kv.Value));
                    }
                }
                if (unchanged.Count > 0)
                    dSb.AppendLine("UNCHANGED FILES (skipped): " + string.Join(", ", unchanged));

                dSb.AppendLine();
                dSb.AppendLine("USER REQUEST:");
                dSb.AppendLine(userInstruction ?? string.Empty);
                chosenUser = dSb.ToString();

                int fullTotal = fullSystem.Length + fullUser.Length;
                int deltaTotal = chosenSystem.Length + chosenUser.Length;
                savedChars = Math.Max(0, fullTotal - deltaTotal);
            }
            else
            {
                mode = "full";
                chosenSystem = $"[VDoc:{kind}:{(string.IsNullOrWhiteSpace(targetId) ? "new" : targetId)}@v{nextVersion} schema:{schemaHash}]\n" + fullSystem;
                chosenUser = fullUser;
            }

            if (!string.IsNullOrWhiteSpace(targetId))
            {
                AiVirtualContext.Save(new VirtualDocSnapshot
                {
                    DocId = targetId,
                    Version = nextVersion,
                    SchemaHash = schemaHash,
                    ManifestHash = manifestHash,
                    FileHashes = fileHashes,
                    Provider = config?.AiProvider ?? string.Empty,
                    Model = config?.AiModel ?? string.Empty,
                    UpdatedUtc = DateTime.UtcNow
                }, kind, targetId, paths);
            }

            return new VirtualDocBuildResult
            {
                SystemPrompt = chosenSystem,
                UserPrompt = chosenUser,
                ContextVersion = nextVersion,
                Mode = mode,
                SavedChars = savedChars
            };
        }

        private static (string ManifestJson, Dictionary<string, string> Files) LoadTargetState(
            bool isTheme,
            string targetId,
            PluginConfiguration config,
            IApplicationPaths paths)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(targetId) || config == null)
                return (string.Empty, files);

            var tmp = new StringBuilder();
            if (isTheme)
                AppendExistingThemeContext(tmp, targetId, config, paths);
            else
                AppendExistingModContext(tmp, targetId, config, paths);

            // Extract manifest and files cleanly for hashing
            var manifest = string.Empty;
            var lines = tmp.ToString().Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimEnd() == "CURRENT MANIFEST:" && i + 1 < lines.Length)
                {
                    manifest = lines[i + 1].Trim();
                    break;
                }
            }

            var safeId = Regex.Replace(targetId, @"[^\w\-.]", "_");
            if (paths != null && !string.IsNullOrWhiteSpace(paths.DataPath))
            {
                var dirs = isTheme
                    ? new[] { Path.Combine(paths.DataPath, "JellyFrame", "themes"), Path.Combine(paths.DataPath, "JellyFrame", "ai-themes", safeId) }
                    : new[] { Path.Combine(paths.DataPath, "JellyFrame", "mods"), Path.Combine(paths.DataPath, "JellyFrame", "ai-mods", safeId) };

                foreach (var d in dirs)
                {
                    if (!Directory.Exists(d)) continue;
                    bool isAiDir = d.Contains("ai-");
                    var pattern = isAiDir ? "*" : (safeId + "__*");
                    foreach (var f in Directory.GetFiles(d, pattern))
                    {
                        try { files[Path.GetFileName(f)] = File.ReadAllText(f, Encoding.UTF8); } catch { }
                    }
                    if (!isAiDir && isTheme)
                    {
                        foreach (var f in Directory.GetFiles(d, safeId + "--*"))
                        {
                            try { files[Path.GetFileName(f)] = File.ReadAllText(f, Encoding.UTF8); } catch { }
                        }
                    }
                }
            }

            return (manifest, files);
        }

        private static string FormatFullUserPrompt(
            bool isTheme,
            string targetId,
            string manifestJson,
            Dictionary<string, string> files,
            string userInstruction)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(targetId))
            {
                sb.AppendLine("TASK: UPDATE EXISTING " + (isTheme ? "THEME" : "MOD") + " (" + targetId + ")");
                if (!string.IsNullOrEmpty(manifestJson))
                {
                    sb.AppendLine("CURRENT MANIFEST:");
                    sb.AppendLine(manifestJson);
                }
                foreach (var kv in files)
                {
                    sb.AppendLine("FILE [" + kv.Key + "]:");
                    sb.AppendLine(TruncateFile(kv.Value));
                }
            }
            else
            {
                sb.AppendLine("TASK: CREATE NEW " + (isTheme ? "THEME" : "MOD"));
            }

            sb.AppendLine();
            sb.AppendLine("USER REQUEST:");
            sb.AppendLine(userInstruction ?? string.Empty);
            return sb.ToString();
        }

        private static string TruncateFile(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxFileCharsInContext)
                return text ?? string.Empty;
            return text.Substring(0, MaxFileCharsInContext) + "\n/* ...truncated... */";
        }

        public static string BuildUserPrompt(
            string kind,
            string userInstruction,
            string targetId,
            PluginConfiguration config,
            IApplicationPaths paths)
        {
            var sb = new StringBuilder();
            bool isTheme = string.Equals(kind, "theme", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(targetId) && config != null)
            {
                sb.AppendLine("TASK: UPDATE EXISTING " + (isTheme ? "THEME" : "MOD") + " (" + targetId + ")");
                if (isTheme)
                    AppendExistingThemeContext(sb, targetId, config, paths);
                else
                    AppendExistingModContext(sb, targetId, config, paths);
            }
            else
            {
                sb.AppendLine("TASK: CREATE NEW " + (isTheme ? "THEME" : "MOD"));
            }

            sb.AppendLine();
            sb.AppendLine("USER REQUEST:");
            sb.AppendLine(userInstruction ?? string.Empty);
            return sb.ToString();
        }

        private static void AppendExistingModContext(
            StringBuilder sb,
            string targetId,
            PluginConfiguration config,
            IApplicationPaths paths)
        {
            if (string.IsNullOrWhiteSpace(config.CachedMods)) return;
            List<ModEntry> mods;
            try { mods = JsonSerializer.Deserialize<List<ModEntry>>(config.CachedMods, JsonOpts); }
            catch { return; }

            var mod = mods?.Find(m => string.Equals(m.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (mod == null) return;

            var compactManifest = new
            {
                mod.Id,
                mod.Name,
                mod.Description,
                mod.Version,
                mod.Permissions,
                mod.Vars,
                Files = mod.Files?.ConvertAll(f => new { f.Type, f.Url, f.Version })
            };
            sb.AppendLine("CURRENT MANIFEST:");
            sb.AppendLine(JsonSerializer.Serialize(compactManifest, JsonOpts));

            var modVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in mod.Vars ?? new List<ModVar>())
                if (!string.IsNullOrEmpty(v.Key)) modVars[v.Key] = v.Default ?? string.Empty;

            var dir = Path.Combine(paths.DataPath, "JellyFrame", "mods");
            if (Directory.Exists(dir))
            {
                var safeId = Regex.Replace(mod.Id ?? "unknown", @"[^\w\-.]", "_");
                foreach (var file in Directory.GetFiles(dir, safeId + "__*"))
                {
                    AppendTruncatedFile(sb, Path.GetFileName(file), file);
                }
            }

            var aiDir = Path.Combine(paths.DataPath, "JellyFrame", "ai-mods", Regex.Replace(mod.Id ?? "unknown", @"[^\w\-.]", "_"));
            if (Directory.Exists(aiDir))
            {
                foreach (var file in Directory.GetFiles(aiDir))
                {
                    AppendTruncatedFile(sb, Path.GetFileName(file), file);
                }
            }
        }

        private static void AppendExistingThemeContext(
            StringBuilder sb,
            string targetId,
            PluginConfiguration config,
            IApplicationPaths paths)
        {
            if (string.IsNullOrWhiteSpace(config.CachedThemes)) return;
            List<ThemeEntry> themes;
            try { themes = JsonSerializer.Deserialize<List<ThemeEntry>>(config.CachedThemes, JsonOpts); }
            catch { return; }

            var theme = themes?.Find(t => string.Equals(t.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (theme == null) return;

            var compactManifest = new
            {
                theme.Id,
                theme.Name,
                theme.Description,
                theme.Version,
                theme.Vars,
                Addons = theme.Addons?.ConvertAll(a => new { a.Id, a.Name, a.Description, a.CssUrl })
            };
            sb.AppendLine("CURRENT MANIFEST:");
            sb.AppendLine(JsonSerializer.Serialize(compactManifest, JsonOpts));

            var dir = Path.Combine(paths.DataPath, "JellyFrame", "themes");
            if (Directory.Exists(dir))
            {
                var safeId = Regex.Replace(theme.Id ?? "unknown", @"[^\w\-.]", "_");
                foreach (var file in Directory.GetFiles(dir, safeId + "__*"))
                    AppendTruncatedFile(sb, Path.GetFileName(file), file);
                foreach (var file in Directory.GetFiles(dir, safeId + "--*"))
                    AppendTruncatedFile(sb, Path.GetFileName(file), file);
            }

            var aiDir = Path.Combine(paths.DataPath, "JellyFrame", "ai-themes", Regex.Replace(theme.Id ?? "unknown", @"[^\w\-.]", "_"));
            if (Directory.Exists(aiDir))
            {
                foreach (var file in Directory.GetFiles(aiDir))
                    AppendTruncatedFile(sb, Path.GetFileName(file), file);
            }
        }

        private static void AppendTruncatedFile(StringBuilder sb, string label, string path)
        {
            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                if (text.Length > MaxFileCharsInContext)
                    text = text.Substring(0, MaxFileCharsInContext) + "\n/* ...truncated... */";
                sb.AppendLine("FILE [" + label + "]:");
                sb.AppendLine(text);
            }
            catch { }
        }

        private static string CompressWhitespace(string input)
        {
            return Regex.Replace(input, @"\r?\n{3,}", "\n\n").Trim();
        }
    }
}
