using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Scripting.Hosting;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// Executes Python (<c>serverpy</c> / <c>.py</c>) JellyFrame server mods
    /// via IronPython 3 with full access to <see cref="JellyFrameContext"/> (<c>jf</c>).
    /// </summary>
    public sealed class PythonModRuntime : IModRuntime
    {
        private readonly JellyFrameContext _context;
        private readonly ILogger _logger;
        private readonly object _lock = new();
        private ScriptEngine _engine;
        private ScriptScope _scope;
        private bool _disposed;
        private bool _loaded;

        public string ModId => _context?.ModId;
        public bool IsLoaded => _loaded && !_disposed;
        public DateTime? LoadedAt { get; private set; }
        public int CrashCount { get; set; }
        public DateTime? LastCrashAt { get; set; }
        public string LastError { get; set; }
        public bool RestartOnCrash { get; set; }
        public DateTime? NextRestartAt { get; set; }

        public PythonModRuntime(JellyFrameContext context, ILogger logger)
        {
            _context = context;
            _logger = logger;
            _engine = IronPython.Hosting.Python.CreateEngine();
            _scope = _engine.CreateScope();
            _scope.SetVariable("jf", _context);
        }

        public void LoadScript(string script)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PythonModRuntime));
            if (string.IsNullOrWhiteSpace(script))
                throw new ArgumentException("Python script cannot be empty.", nameof(script));

            lock (_lock)
            {
                _engine.Execute(script, _scope);

                if (_scope.TryGetVariable("on_start", out dynamic onStart) && onStart != null)
                {
                    onStart(_context);
                }

                _context.InvokeStart();
                _loaded = true;
                LoadedAt = DateTime.UtcNow;
                _logger.LogInformation("[JellyFrame] Python mod {ModId} loaded", ModId);
            }
        }

        public ModHealthSnapshot GetHealthSnapshot() => new ModHealthSnapshot
        {
            ModId = ModId,
            IsLoaded = IsLoaded,
            RouteCount = _context?._rawRoutes?.Routes?.Count ?? 0,
            SchedulerTasks = _context?._rawScheduler?.Count ?? 0,
            CacheEntries = _context?.Cache?.Count ?? 0,
            StoreKeys = _context?._rawStore?.Keys()?.Length ?? 0,
            UserStoreUsers = _context?._rawUserStore?.Users()?.Length ?? 0,
            RegisteredWebhooks = _context?._rawWebhooks?.List() ?? Array.Empty<string>(),
            RpcMethods = _context?._rawRpc?.Methods() ?? Array.Empty<string>(),
            LoadedAt = LoadedAt,
            DbTables = TryGetDbTables(false),
            SharedDbTables = TryGetDbTables(true),
            BusSubscriptions = _context?._rawBus?.SubscriptionCount ?? 0,
            KvKeys = _context?._rawKv?.Keys()?.Length ?? 0,
            CrashCount = CrashCount,
            LastCrashAt = LastCrashAt,
            LastError = LastError,
            RestartOnCrash = RestartOnCrash,
            NextRestartAt = NextRestartAt,
        };

        private string[] TryGetDbTables(bool shared)
        {
            try
            {
                var db = shared ? _context?._rawSharedDb : _context?._rawDb;
                return db?.Tables() ?? Array.Empty<string>();
            }
            catch { return Array.Empty<string>(); }
        }

        public Task<bool> HandleRequestAsync(HttpContext context)
            => _disposed || !_loaded ? Task.FromResult(false) : _context._rawRoutes.TryHandleAsync(context);

        public bool DispatchWebhook(string name, string body, IDictionary<string, string> headers)
            => _disposed || !_loaded ? false : (_context._rawWebhooks?.Dispatch(name, body, headers) ?? false);

        public Task FireEventAsync(string eventName, object data)
            => _disposed || !_loaded ? Task.CompletedTask : _context._rawJellyfin.FireEvent(eventName, data);

        public void ForceGc()
        {
            if (_disposed) return;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            GC.WaitForPendingFinalizers();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _loaded = false;

            lock (_lock)
            {
                try
                {
                    if (_scope != null && _scope.TryGetVariable("on_stop", out object onStopObj) && onStopObj != null)
                    {
                        dynamic onStop = onStopObj;
                        onStop();
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "[JellyFrame] Python mod {ModId} on_stop threw", ModId);
                }

                try { _context?.Dispose(); } catch { }
                try { _engine?.Runtime?.Shutdown(); } catch { }
                _scope = null;
                _engine = null;
            }
        }
    }
}
