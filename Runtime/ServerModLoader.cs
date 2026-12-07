using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyFrame.Services;
using Jellyfin.Plugin.JellyFrame.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    public sealed class ServerModLoader : IDisposable
    {
        private readonly ConcurrentDictionary<string, IModRuntime> _runtimes
            = new(StringComparer.OrdinalIgnoreCase);

        // Per-mod crash tracking for optional auto-restart with backoff.
        private sealed class CrashState
        {
            public int Count;
            public DateTime? LastCrashAt;
            public string LastError;
            public Timer RestartTimer;
            public DateTime? NextRestartAt;
            // Backoff sequence: 30s, 60s, 120s, then cap at 120s.
            public TimeSpan NextDelay => Count switch { 1 => TimeSpan.FromSeconds(30), 2 => TimeSpan.FromSeconds(60), _ => TimeSpan.FromSeconds(120) };
        }
        private readonly ConcurrentDictionary<string, CrashState> _crashStates
            = new(StringComparer.OrdinalIgnoreCase);
        // Snapshot of the most recent mod manifest entries, needed to restart mods.
        private readonly ConcurrentDictionary<string, (Services.ModEntry Mod, Dictionary<string, Dictionary<string, string>> Vars)> _modRegistry
            = new(StringComparer.OrdinalIgnoreCase);

        private readonly ILibraryManager _library;
        private readonly IUserDataManager _userData;
        private readonly IUserManager _users;
        private readonly ISessionManager _sessions;
        private readonly ISubtitleManager _subtitles;
        private readonly IMediaEncoder _encoder;
        private readonly IPlaylistManager _playlists;
        private readonly IDtoService _dto;
        private readonly ICollectionManager _collections;
        private readonly IProviderManager _providers;
        private readonly IActivityManager _activity;
        private readonly ITaskManager _tasks;
        private readonly IDeviceManager _devices;
        private readonly ITVSeriesManager _tvSeries;
        private readonly ILiveTvManager _liveTv;
        private readonly IMediaSourceManager _mediaSources;
        private readonly MediaBrowser.Model.IO.IFileSystem _fileSystem;
        private readonly IApplicationPaths _paths;
        private readonly ILogger<ServerModLoader> _logger;

        private readonly SemaphoreSlim _loadLock = new(1, 1);
        private readonly Timer _gcTimer;
        private ModFileWatcher _watcher;

        private static readonly JsonSerializerOptions _jsonOpts = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private bool _disposed;

        private static readonly TimeSpan GcInterval = TimeSpan.FromMinutes(10);

        public ServerModLoader(
            ILibraryManager library,
            IUserDataManager userData,
            IUserManager users,
            ISessionManager sessions,
            ISubtitleManager subtitles,
            IMediaEncoder encoder,
            IPlaylistManager playlists,
            IDtoService dto,
            ICollectionManager collections,
            IProviderManager providers,
            IActivityManager activity,
            ITaskManager tasks,
            IDeviceManager devices,
            ITVSeriesManager tvSeries,
            ILiveTvManager liveTv,
            IMediaSourceManager mediaSources,
            MediaBrowser.Model.IO.IFileSystem fileSystem,
            IApplicationPaths paths,
            ILogger<ServerModLoader> logger)
        {
            _library = library;
            _userData = userData;
            _users = users;
            _sessions = sessions;
            _subtitles = subtitles;
            _encoder = encoder;
            _playlists = playlists;
            _dto = dto;
            _collections = collections;
            _providers = providers;
            _activity = activity;
            _tasks = tasks;
            _devices = devices;
            _tvSeries = tvSeries;
            _liveTv = liveTv;
            _mediaSources = mediaSources;
            _fileSystem = fileSystem;
            _paths = paths;
            _logger = logger;

            _gcTimer = new Timer(_ => RunPeriodicGc(), null, GcInterval, GcInterval);
        }

        public async Task LoadModsAsync(
            IEnumerable<ModEntry> mods,
            IEnumerable<string> enabledIds,
            Dictionary<string, Dictionary<string, string>> modVars,
            bool forceReload = false,
            CancellationToken cancellationToken = default)
        {
            await _loadLock.WaitAsync(cancellationToken);
            try
            {
                var enabledSet = new HashSet<string>(enabledIds, StringComparer.OrdinalIgnoreCase);

                foreach (var key in _runtimes.Keys)
                    if (!key.StartsWith("auto:", StringComparison.OrdinalIgnoreCase) && !enabledSet.Contains(key))
                        await DisableModCoreAsync(key);

                var serverMods = new List<ModEntry>();
                foreach (var m in mods)
                    if (enabledSet.Contains(m.Id) && m.GetMatchingFiles("server", Plugin.ServerVersion).Count > 0)
                        serverMods.Add(m);

                var modIndex = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in serverMods) modIndex[m.Id] = m;

                var loadOrder = TopologicalSort(serverMods, modIndex, enabledSet);

                foreach (var mod in loadOrder)
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    bool alreadyLoaded = _runtimes.TryGetValue(mod.Id, out var existing) && existing.IsLoaded;
                    if (alreadyLoaded && !forceReload) continue;

                    try { await LoadModCoreAsync(mod, modVars, cancellationToken); }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[JellyFrame] Failed to load server mod: {Id}", mod.Id);
                    }
                }
            }
            finally { _loadLock.Release(); }
        }

        private async Task LoadModCoreAsync(
            ModEntry mod,
            Dictionary<string, Dictionary<string, string>> modVars,
            CancellationToken ct)
        {
            if (_runtimes.TryRemove(mod.Id, out var old))
                old.Dispose();

            var serverFiles = mod.GetMatchingFiles("server", Plugin.ServerVersion);
            if (serverFiles.Count == 0)
            {
                _logger.LogInformation("[JellyFrame] No compatible server scripts for mod '{Id}' on Jellyfin '{ServerVer}' — skipping server runtime",
                    mod.Id, Plugin.ServerVersion);
                return;
            }

            var csharpFiles = new List<ModFileEntry>();
            var pythonFiles = new List<ModFileEntry>();
            var wasmFiles = new List<ModFileEntry>();
            var scriptFiles = new List<ModFileEntry>();
            foreach (var f in serverFiles)
            {
                var ft = f.Type?.Trim().ToLowerInvariant() ?? string.Empty;
                var urlNoQuery = (f.Url ?? string.Empty).Split('?')[0];
                if (ft == "servercs" || ft == "serverdll" || urlNoQuery.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    csharpFiles.Add(f);
                else if (ft == "serverpy" || ft == "python" || urlNoQuery.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                    pythonFiles.Add(f);
                else if (ft == "serverrust" || ft == "servergo" || ft == "serverwasm" || ft == "wasm" || urlNoQuery.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
                    wasmFiles.Add(f);
                else
                    scriptFiles.Add(f);
            }

            if (csharpFiles.Count > 0)
            {
                await LoadCSharpModAsync(mod, csharpFiles, modVars, ct);
                return;
            }

            if (pythonFiles.Count > 0)
            {
                await LoadPythonModAsync(mod, pythonFiles, modVars, ct);
                return;
            }

            if (wasmFiles.Count > 0)
            {
                await LoadWasmModAsync(mod, wasmFiles, modVars, ct);
                return;
            }

            var scripts = new List<string>();
            foreach (var sFile in scriptFiles)
            {
                _logger.LogInformation("[JellyFrame] Fetching server script for {Id} from {Url}", mod.Id, sFile.Url);
                try
                {
                    string script = await ModResourceCache.GetFileAsync(mod, sFile, vars: null, _paths);
                    if (string.IsNullOrWhiteSpace(script))
                    {
                        _logger.LogError("[JellyFrame] Server script empty or fetch failed for {Id} from {Url}", mod.Id, sFile.Url);
                        continue;
                    }
                    if (ModInjector.IsTypeScriptEntry(sFile))
                    {
                        _logger.LogInformation("[JellyFrame] Transpiling TypeScript server mod for {Id}", mod.Id);
                        script = TypeScriptTranspiler.Transpile(script);
                    }
                    scripts.Add(script);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[JellyFrame] Failed to fetch server script for {Id} from {Url}", mod.Id, sFile.Url);
                }
            }

            if (scripts.Count == 0)
            {
                _logger.LogError("[JellyFrame] No server scripts could be loaded for {Id}", mod.Id);
                return;
            }

            var vars = BuildVarMap(mod, modVars);
            var log = new LogSurface(_logger, mod.Id);
            var cache = new CacheSurface();
            var store = new StoreSurface(mod.Id, _paths);
            var userStore = new UserStoreSurface(mod.Id, _paths);
            var kv = new KvSurface(mod.Id, _paths);
            var http = new HttpSurface();
            var routes = new RoutesSurface(mod.Id);
            var scheduler = new SchedulerSurface(mod.Id, _logger);
            var bus = new EventBusSurface(mod.Id, _logger);
            var webhooks = new WebhookSurface(mod.Id, _logger);
            var rpc = new RpcSurface(mod.Id, _logger);
            var filesystem = new FileSystemSurface(mod.Id, _logger);
            var os = new OsSurface(mod.Id, _logger);
            var db = new DbSurface(mod.Id, _paths, _logger);
            var sharedDb = new DbSurface(mod.Id, _paths, _logger, isShared: true);
            var perms = new PermissionSurface(mod.Id, mod.Permissions);
            var jellyfin = new JellyfinSurface(
                _library, _userData, _users, _sessions,
                _subtitles, _encoder, _playlists, _dto,
                _collections, _providers, _activity, _tasks, _devices,
                _tvSeries, _liveTv, _mediaSources, _fileSystem, _logger);

            foreach (var u in PermissionSurface.UnknownPermissions(mod.Permissions))
                _logger.LogWarning("[JellyFrame] Mod '{Id}' declared unknown permission '{P}'", mod.Id, u);

            // Keep a copy of the manifest+vars so crash-restart can reload without
            // needing the caller to pass them again.
            _modRegistry[mod.Id] = (mod, modVars);

            var context = new JellyFrameContext(
                mod.Id, vars, jellyfin, routes, store, userStore,
                kv, cache, http, log, scheduler, bus, webhooks, rpc,
                filesystem, os, db, sharedDb, perms);
            var runtime = new JsRuntime(context, _logger);

            // Propagate manifest settings to the runtime so health snapshots are complete.
            runtime.RestartOnCrash = mod.RestartOnCrash;
            if (_crashStates.TryGetValue(mod.Id, out var cs))
            {
                runtime.CrashCount = cs.Count;
                runtime.LastCrashAt = cs.LastCrashAt;
                runtime.LastError = cs.LastError;
                runtime.NextRestartAt = cs.NextRestartAt;
            }

            try
            {
                foreach (var script in scripts)
                {
                    runtime.LoadScript(script);
                }
            }
            catch (Exception ex)
            {
                RecordCrash(mod.Id, ex.Message, mod.RestartOnCrash, modVars);
                runtime.Dispose();
                throw;
            }

            _runtimes[mod.Id] = runtime;

            _logger.LogInformation("[JellyFrame] Server mod loaded: {Id} — {Routes} route(s)",
                mod.Id, routes.Routes.Count);
        }

        private async Task LoadCSharpModAsync(
            ModEntry mod,
            List<ModFileEntry> csharpFiles,
            Dictionary<string, Dictionary<string, string>> modVars,
            CancellationToken ct)
        {
            var vars = BuildVarMap(mod, modVars);
            var store = new StoreSurface(mod.Id, _paths);
            var userStore = new UserStoreSurface(mod.Id, _paths);
            var cache = new CacheSurface();
            var log = new LogSurface(_logger, mod.Id);
            var kv = new KvSurface(mod.Id, _paths);
            var http = new HttpSurface();
            var routes = new RoutesSurface(mod.Id);
            var scheduler = new SchedulerSurface(mod.Id, _logger);
            var bus = new EventBusSurface(mod.Id, _logger);
            var webhooks = new WebhookSurface(mod.Id, _logger);
            var rpc = new RpcSurface(mod.Id, _logger);
            var filesystem = new FileSystemSurface(mod.Id, _logger);
            var os = new OsSurface(mod.Id, _logger);
            var db = new DbSurface(mod.Id, _paths, _logger);
            var sharedDb = new DbSurface(mod.Id, _paths, _logger, isShared: true);
            var perms = new PermissionSurface(mod.Id, mod.Permissions);
            var jellyfin = new JellyfinSurface(
                _library, _userData, _users, _sessions,
                _subtitles, _encoder, _playlists, _dto,
                _collections, _providers, _activity, _tasks, _devices,
                _tvSeries, _liveTv, _mediaSources, _fileSystem, _logger);

            _modRegistry[mod.Id] = (mod, modVars);

            var context = new JellyFrameContext(
                mod.Id, vars, jellyfin, routes, store, userStore,
                kv, cache, http, log, scheduler, bus, webhooks, rpc,
                filesystem, os, db, sharedDb, perms);
            var runtime = new CSharpModRuntime(context, _logger);
            runtime.RestartOnCrash = mod.RestartOnCrash;

            try
            {
                using var httpClient = new System.Net.Http.HttpClient();
                foreach (var csFile in csharpFiles)
                {
                    byte[] bytes;
                    if (System.IO.File.Exists(csFile.Url))
                        bytes = await System.IO.File.ReadAllBytesAsync(csFile.Url, ct);
                    else
                        bytes = await httpClient.GetByteArrayAsync(csFile.Url, ct);

                    runtime.LoadAssembly(bytes);
                }
            }
            catch (Exception ex)
            {
                RecordCrash(mod.Id, ex.Message, mod.RestartOnCrash, modVars);
                runtime.Dispose();
                throw;
            }

            _runtimes[mod.Id] = runtime;
        }

        private async Task LoadPythonModAsync(
            ModEntry mod,
            List<ModFileEntry> pythonFiles,
            Dictionary<string, Dictionary<string, string>> modVars,
            CancellationToken ct)
        {
            var context = CreateContextForMod(mod, modVars);
            var runtime = new PythonModRuntime(context, _logger) { RestartOnCrash = mod.RestartOnCrash };

            try
            {
                foreach (var pyFile in pythonFiles)
                {
                    var script = await ModResourceCache.GetFileAsync(mod, pyFile, vars: null, _paths);
                    if (!string.IsNullOrWhiteSpace(script))
                        runtime.LoadScript(script);
                }
            }
            catch (Exception ex)
            {
                RecordCrash(mod.Id, ex.Message, mod.RestartOnCrash, modVars);
                runtime.Dispose();
                throw;
            }

            _runtimes[mod.Id] = runtime;
        }

        private async Task LoadWasmModAsync(
            ModEntry mod,
            List<ModFileEntry> wasmFiles,
            Dictionary<string, Dictionary<string, string>> modVars,
            CancellationToken ct)
        {
            var context = CreateContextForMod(mod, modVars);
            var runtime = new WasmModRuntime(context, _logger) { RestartOnCrash = mod.RestartOnCrash };

            try
            {
                using var httpClient = new System.Net.Http.HttpClient();
                foreach (var wFile in wasmFiles)
                {
                    byte[] bytes = System.IO.File.Exists(wFile.Url)
                        ? await System.IO.File.ReadAllBytesAsync(wFile.Url, ct)
                        : await httpClient.GetByteArrayAsync(wFile.Url, ct);

                    runtime.LoadWasm(bytes);
                }
            }
            catch (Exception ex)
            {
                RecordCrash(mod.Id, ex.Message, mod.RestartOnCrash, modVars);
                runtime.Dispose();
                throw;
            }

            _runtimes[mod.Id] = runtime;
        }

        public async Task LoadAutomationsAsync(IEnumerable<AutomationEntry> automations, CancellationToken ct = default)
        {
            await _loadLock.WaitAsync(ct);
            try
            {
                var enabledMap = new Dictionary<string, AutomationEntry>(StringComparer.OrdinalIgnoreCase);
                if (automations != null)
                {
                    foreach (var a in automations)
                    {
                        if (a != null && a.Enabled && !string.IsNullOrWhiteSpace(a.Id))
                            enabledMap["auto:" + a.Id.Trim()] = a;
                    }
                }

                foreach (var key in _runtimes.Keys)
                {
                    if (key.StartsWith("auto:", StringComparison.OrdinalIgnoreCase) && !enabledMap.ContainsKey(key))
                        await DisableModCoreAsync(key);
                }

                foreach (var kv in enabledMap)
                {
                    if (ct.IsCancellationRequested) break;
                    var runtimeId = kv.Key;
                    var entry = kv.Value;

                    if (_runtimes.TryRemove(runtimeId, out var old))
                        old.Dispose();

                    var perms = entry.Permissions != null && entry.Permissions.Count > 0
                        ? entry.Permissions
                        : new List<string>(PermissionSurface.All);

                    var syntheticMod = new ModEntry
                    {
                        Id = runtimeId,
                        Name = entry.Name,
                        Permissions = perms,
                        RestartOnCrash = false
                    };

                    var context = CreateContextForMod(syntheticMod, new Dictionary<string, Dictionary<string, string>>());
                    var lang = (entry.Language ?? "js").Trim().ToLowerInvariant();
                    var isVisual = !string.Equals(entry.Mode, "script", StringComparison.OrdinalIgnoreCase);

                    try
                    {
                        if (!isVisual && (lang == "py" || lang == "python"))
                        {
                            var py = new PythonModRuntime(context, _logger);
                            py.LoadScript(entry.Code ?? string.Empty);
                            _runtimes[runtimeId] = py;
                        }
                        else
                        {
                            var jsCode = isVisual
                                ? AutomationCompiler.CompileVisualToJs(entry)
                                : (lang == "ts" ? TypeScriptTranspiler.Transpile(entry.Code ?? string.Empty) : (entry.Code ?? string.Empty));
                            var js = new JsRuntime(context, _logger);
                            js.LoadScript(jsCode);
                            _runtimes[runtimeId] = js;
                        }

                        _logger.LogInformation("[JellyFrame] Loaded automation '{Name}' ({Id})", entry.Name, entry.Id);
                        AutomationHistory.Record(entry.Id, entry.Name, "load", "ok", "Automation loaded (" + (isVisual ? "visual" : lang) + ")");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[JellyFrame] Failed to load automation '{Name}' ({Id})", entry.Name, entry.Id);
                        AutomationHistory.Record(entry.Id, entry.Name, "load", "error", ex.Message);
                    }
                }
            }
            finally
            {
                _loadLock.Release();
            }
        }

        public async Task<(bool Ok, string Message)> RunAutomationNowAsync(string id, string trigger = "manual")
        {
            if (string.IsNullOrWhiteSpace(id))
                return (false, "Automation ID is required.");

            var cleanId = id.StartsWith("auto:", StringComparison.OrdinalIgnoreCase) ? id.Substring(5) : id.Trim();
            var runtimeId = "auto:" + cleanId;
            if (!_runtimes.TryGetValue(runtimeId, out var runtime) || !runtime.IsLoaded)
            {
                AutomationHistory.Record(cleanId, cleanId, trigger, "error", "Not enabled or not loaded.");
                return (false, "Automation is not enabled or not loaded. Save & Apply first.");
            }

            try
            {
                if (runtime is JsRuntime)
                {
                    new EventBusSurface("automation-runner", _logger).Emit("automation.run." + cleanId, new { trigger });
                    AutomationHistory.Record(cleanId, cleanId, trigger, "ok", "Triggered via " + trigger);
                    return (true, "Triggered automation '" + cleanId + "'.");
                }

                await runtime.FireEventAsync("automation.manual", new { trigger });
                AutomationHistory.Record(cleanId, cleanId, trigger, "ok", "Triggered via " + trigger);
                return (true, "Triggered automation '" + cleanId + "'.");
            }
            catch (Exception ex)
            {
                AutomationHistory.Record(cleanId, cleanId, trigger, "error", ex.Message);
                return (false, ex.Message);
            }
        }

        public List<ModHealthSnapshot> GetAutomationHealthSnapshots()
        {
            var list = new List<ModHealthSnapshot>();
            foreach (var kv in _runtimes)
            {
                if (kv.Key.StartsWith("auto:", StringComparison.OrdinalIgnoreCase))
                    list.Add(kv.Value.GetHealthSnapshot());
            }
            return list;
        }

        private JellyFrameContext CreateContextForMod(ModEntry mod, Dictionary<string, Dictionary<string, string>> modVars)
        {
            var vars = BuildVarMap(mod, modVars);
            var store = new StoreSurface(mod.Id, _paths);
            var userStore = new UserStoreSurface(mod.Id, _paths);
            var cache = new CacheSurface();
            var log = new LogSurface(_logger, mod.Id);
            var kv = new KvSurface(mod.Id, _paths);
            var http = new HttpSurface();
            var routes = new RoutesSurface(mod.Id);
            var scheduler = new SchedulerSurface(mod.Id, _logger);
            var bus = new EventBusSurface(mod.Id, _logger);
            var webhooks = new WebhookSurface(mod.Id, _logger);
            var rpc = new RpcSurface(mod.Id, _logger);
            var filesystem = new FileSystemSurface(mod.Id, _logger);
            var os = new OsSurface(mod.Id, _logger);
            var db = new DbSurface(mod.Id, _paths, _logger);
            var sharedDb = new DbSurface(mod.Id, _paths, _logger, isShared: true);
            var perms = new PermissionSurface(mod.Id, mod.Permissions);
            var jellyfin = new JellyfinSurface(
                _library, _userData, _users, _sessions,
                _subtitles, _encoder, _playlists, _dto,
                _collections, _providers, _activity, _tasks, _devices,
                _tvSeries, _liveTv, _mediaSources, _fileSystem, _logger);

            _modRegistry[mod.Id] = (mod, modVars);

            return new JellyFrameContext(
                mod.Id, vars, jellyfin, routes, store, userStore,
                kv, cache, http, log, scheduler, bus, webhooks, rpc,
                filesystem, os, db, sharedDb, perms);
        }

        public async Task EnableModAsync(ModEntry mod, Dictionary<string, Dictionary<string, string>> modVars)
        {
            if (mod.GetMatchingFiles("server", Plugin.ServerVersion).Count == 0) return;
            await _loadLock.WaitAsync();
            try { await LoadModCoreAsync(mod, modVars, CancellationToken.None); }
            finally { _loadLock.Release(); }
        }

        public async Task DisableModAsync(string modId)
        {
            await _loadLock.WaitAsync();
            try { await DisableModCoreAsync(modId); }
            finally { _loadLock.Release(); }
        }

        private async Task DisableModCoreAsync(string modId)
        {
            if (!_runtimes.TryRemove(modId, out var runtime)) return;
            runtime.Dispose();
            _logger.LogInformation("[JellyFrame] Disabled server mod: {Id}", modId);
            // Non-blocking: nudge the GC to collect the freed Jint engine but don't stall the process.
            await Task.Run(() => GC.Collect(1, GCCollectionMode.Optimized, blocking: false));
        }

        public async Task ReloadModAsync(ModEntry mod, Dictionary<string, Dictionary<string, string>> modVars)
        {
            await _loadLock.WaitAsync();
            try { await LoadModCoreAsync(mod, modVars, CancellationToken.None); }
            finally { _loadLock.Release(); }
        }

        public bool DispatchWebhook(string modId, string name, string body,
            System.Collections.Generic.IDictionary<string, string> headers)
        {
            if (!_runtimes.TryGetValue(modId, out var runtime) || !runtime.IsLoaded)
                return false;
            return runtime.DispatchWebhook(name, body, headers);
        }

        public async Task<bool> TryHandleRequestAsync(HttpContext context)
        {
            var requestPath = context.Request.Path.Value ?? string.Empty;
            const string prefix = "/JellyFrame/mods/";
            if (!requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            // Direct O(1) lookup: extract modId from /JellyFrame/mods/{modId}/api...
            var afterPrefix = requestPath.Substring(prefix.Length);
            var slashIdx = afterPrefix.IndexOf('/');
            if (slashIdx <= 0)
                return false;

            var modId = afterPrefix.Substring(0, slashIdx);
            var remainder = afterPrefix.Substring(slashIdx);

            if (!remainder.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
                return false;

            if (_runtimes.TryGetValue(modId, out var runtime) && runtime.IsLoaded)
            {
                try
                {
                    if (await runtime.HandleRequestAsync(context))
                        return true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[JellyFrame] Route handler error in mod {Id}", runtime.ModId);
                }
            }

            return false;
        }

        public async Task FireEventAsync(string eventName, object data)
        {
            foreach (var runtime in _runtimes.Values)
            {
                if (!runtime.IsLoaded) continue;
                try { await runtime.FireEventAsync(eventName, data); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[JellyFrame] Event error in mod {Id}", runtime.ModId);
                }
            }
        }

        private void RunPeriodicGc()
        {
            if (_disposed) return;
            _logger.LogDebug("[JellyFrame] Periodic GC — {Count} mod(s) loaded", _runtimes.Count);
            foreach (var runtime in _runtimes.Values)
                try { runtime.ForceGc(); } catch { }
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        }

        public void StartWatcher(string cacheDir,
            Func<string, Task> getModEntryAndVars)
        {
            _watcher?.Dispose();

            _watcher = new ModFileWatcher(cacheDir, getModEntryAndVars, _logger, onCssChanged: null);
            _logger.LogInformation("[JellyFrame] Hot-reload watcher started on '{Dir}' (server JS only)", cacheDir);
        }

        public void StopWatcher()
        {
            _watcher?.Dispose();
            _watcher = null;
        }

        public IEnumerable<string> LoadedModIds => _runtimes.Keys;
        public bool IsModLoaded(string modId) => _runtimes.TryGetValue(modId, out var r) && r.IsLoaded;
        public int LoadedCount => _runtimes.Count;
        public bool WatcherActive => _watcher != null;

        public IEnumerable<ModHealthSnapshot> GetHealthSnapshots()
        {
            var list = new List<ModHealthSnapshot>();
            foreach (var kv in _runtimes)
                list.Add(kv.Value.GetHealthSnapshot());
            return list;
        }

        /// <summary>
        /// Records a crash for the given mod, and schedules a restart if
        /// <paramref name="restartOnCrash"/> is true.
        /// </summary>
        private void RecordCrash(string modId, string errorMessage, bool restartOnCrash,
            Dictionary<string, Dictionary<string, string>> modVars)
        {
            var cs = _crashStates.GetOrAdd(modId, _ => new CrashState());
            cs.Count++;
            cs.LastCrashAt = DateTime.UtcNow;
            cs.LastError = errorMessage;

            _logger.LogError("[JellyFrame] Mod '{Id}' crashed (crash #{N}): {Err}", modId, cs.Count, errorMessage);

            if (!restartOnCrash) return;

            var delay = cs.NextDelay;
            cs.NextRestartAt = DateTime.UtcNow + delay;

            _logger.LogInformation("[JellyFrame] Mod '{Id}' will be restarted in {Sec}s (crash #{N})",
                modId, (int)delay.TotalSeconds, cs.Count);

            cs.RestartTimer?.Dispose();
            cs.RestartTimer = new Timer(async _ =>
            {
                if (_disposed) return;
                cs.NextRestartAt = null;
                if (!_modRegistry.TryGetValue(modId, out var entry)) return;
                _logger.LogInformation("[JellyFrame] Auto-restarting mod '{Id}' after crash backoff", modId);
                await _loadLock.WaitAsync();
                try { await LoadModCoreAsync(entry.Mod, entry.Vars, CancellationToken.None); }
                catch (Exception ex) { _logger.LogError(ex, "[JellyFrame] Auto-restart of '{Id}' failed", modId); }
                finally { _loadLock.Release(); }
            }, null, delay, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _logger.LogInformation("[JellyFrame] ServerModLoader shutting down — {Count} mod(s)", _runtimes.Count);
            _gcTimer?.Dispose();
            _watcher?.Dispose();
            foreach (var cs in _crashStates.Values)
                try { cs.RestartTimer?.Dispose(); } catch { }
            foreach (var kv in _runtimes)
                try { kv.Value.Dispose(); }
                catch (Exception ex) { _logger.LogError(ex, "[JellyFrame] Error disposing {Id}", kv.Key); }
            _runtimes.Clear();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            _loadLock.Dispose();
            _logger.LogInformation("[JellyFrame] ServerModLoader shutdown complete");
        }

        private static Dictionary<string, string> BuildVarMap(
            ModEntry mod,
            Dictionary<string, Dictionary<string, string>> modVars)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in mod.Vars ?? new List<ModVar>())
                if (!string.IsNullOrEmpty(v.Key))
                    result[v.Key] = v.Default ?? string.Empty;
            if (modVars.TryGetValue(mod.Id ?? string.Empty, out var saved))
                foreach (var kv in saved)
                    result[kv.Key] = kv.Value;
            return result;
        }

        private List<ModEntry> TopologicalSort(
            List<ModEntry> mods,
            Dictionary<string, ModEntry> index,
            HashSet<string> enabledSet)
        {
            var sorted = new List<ModEntry>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Visit(ModEntry mod)
            {
                if (skip.Contains(mod.Id) || visited.Contains(mod.Id)) return;

                if (inStack.Contains(mod.Id))
                {
                    _logger.LogError(
                        "[JellyFrame] Circular dependency detected at '{Id}' — skipping", mod.Id);
                    skip.Add(mod.Id);
                    return;
                }

                inStack.Add(mod.Id);

                foreach (var dep in mod.Requires ?? new List<string>())
                {
                    if (!enabledSet.Contains(dep))
                    {
                        _logger.LogError(
                            "[JellyFrame] Mod '{Id}' requires '{Dep}' which is not enabled — skipping '{Id}'",
                            mod.Id, dep, mod.Id);
                        skip.Add(mod.Id);
                        inStack.Remove(mod.Id);
                        return;
                    }
                    if (index.TryGetValue(dep, out var depMod))
                        Visit(depMod);

                    if (skip.Contains(dep))
                    {
                        _logger.LogError(
                            "[JellyFrame] Mod '{Id}' dependency '{Dep}' failed to load — skipping '{Id}'",
                            mod.Id, dep, mod.Id);
                        skip.Add(mod.Id);
                        inStack.Remove(mod.Id);
                        return;
                    }
                }

                inStack.Remove(mod.Id);
                visited.Add(mod.Id);
                sorted.Add(mod);
            }

            foreach (var mod in mods) Visit(mod);
            return sorted;
        }
    }

    public class ModHealthSnapshot
    {
        public string ModId { get; set; }
        public bool IsLoaded { get; set; }
        public int RouteCount { get; set; }
        public int SchedulerTasks { get; set; }
        public int CacheEntries { get; set; }
        public int StoreKeys { get; set; }
        public int UserStoreUsers { get; set; }
        public string[] RegisteredWebhooks { get; set; }
        public string[] RpcMethods { get; set; }
        public DateTime? LoadedAt { get; set; }

        // DB
        public string[] DbTables { get; set; }
        public string[] SharedDbTables { get; set; }

        // Crash / restart tracking
        public int CrashCount { get; set; }
        public DateTime? LastCrashAt { get; set; }
        public string LastError { get; set; }
        public bool RestartOnCrash { get; set; }
        public DateTime? NextRestartAt { get; set; }

        // Bus / KV
        public int BusSubscriptions { get; set; }
        public int KvKeys { get; set; }
    }
}