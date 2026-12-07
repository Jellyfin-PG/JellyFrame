using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// Common runtime abstraction implemented by <see cref="JsRuntime"/> (JS/TS)
    /// and <see cref="CSharpModRuntime"/> (compiled C# .dll mods).
    /// </summary>
    public interface IModRuntime : IDisposable
    {
        string ModId { get; }
        bool IsLoaded { get; }
        DateTime? LoadedAt { get; }
        int CrashCount { get; set; }
        DateTime? LastCrashAt { get; set; }
        string LastError { get; set; }
        bool RestartOnCrash { get; set; }
        DateTime? NextRestartAt { get; set; }

        ModHealthSnapshot GetHealthSnapshot();
        Task<bool> HandleRequestAsync(HttpContext context);
        bool DispatchWebhook(string name, string body, IDictionary<string, string> headers);
        Task FireEventAsync(string eventName, object data);
        void ForceGc();
    }

    /// <summary>
    /// Entry-point contract for compiled C# (<c>servercs</c> / <c>serverdll</c>)
    /// JellyFrame server mods.
    /// </summary>
    public interface IJellyFrameMod
    {
        void OnStart(JellyFrameContext jf);
        void OnStop();
    }

    /// <summary>
    /// Loads a compiled C# mod assembly into an isolated, collectible
    /// <see cref="AssemblyLoadContext"/> and binds it to <see cref="JellyFrameContext"/>.
    /// </summary>
    public sealed class CSharpModRuntime : IModRuntime
    {
        private sealed class ModAssemblyLoadContext : AssemblyLoadContext
        {
            private static readonly Assembly PluginAssembly = typeof(JellyFrameContext).Assembly;
            private static readonly AssemblyLoadContext PluginAlc = GetLoadContext(PluginAssembly);

            public ModAssemblyLoadContext(string modId)
                : base($"JellyFrameMod_{modId}", isCollectible: true) { }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                if (string.Equals(assemblyName.Name, PluginAssembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                    return PluginAssembly;

                // Share Jellyfin/framework contracts from the plugin's load context.
                var existing = PluginAlc?.Assemblies.FirstOrDefault(
                    a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
                return existing;
            }
        }

        private readonly JellyFrameContext _context;
        private readonly ILogger _logger;
        private ModAssemblyLoadContext _alc;
        private IJellyFrameMod _instance;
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

        public CSharpModRuntime(JellyFrameContext context, ILogger logger)
        {
            _context = context;
            _logger = logger;
        }

        public void LoadAssembly(byte[] assemblyBytes)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CSharpModRuntime));
            if (assemblyBytes == null || assemblyBytes.Length == 0)
                throw new ArgumentException("Assembly bytes cannot be empty.", nameof(assemblyBytes));

            _alc = new ModAssemblyLoadContext(ModId ?? "unknown");
            using var ms = new MemoryStream(assemblyBytes);
            var asm = _alc.LoadFromStream(ms);

            var modType = asm.GetTypes().FirstOrDefault(t =>
                !t.IsAbstract && !t.IsInterface && typeof(IJellyFrameMod).IsAssignableFrom(t));

            if (modType == null)
                throw new InvalidOperationException(
                    $"[JellyFrame] C# mod '{ModId}' assembly does not contain a concrete {nameof(IJellyFrameMod)} implementation.");

            _instance = (IJellyFrameMod)Activator.CreateInstance(modType);
            _instance.OnStart(_context);
            _loaded = true;
            LoadedAt = DateTime.UtcNow;
            _logger.LogInformation("[JellyFrame] C# mod {ModId} loaded ({Type})", ModId, modType.FullName);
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
            try { _instance?.OnStop(); } catch (Exception ex) { _logger?.LogError(ex, "[JellyFrame] C# mod {ModId} OnStop threw", ModId); }
            _instance = null;
            try { _context?.Dispose(); } catch { }
            try { _alc?.Unload(); } catch { }
            _alc = null;
        }
    }
}
