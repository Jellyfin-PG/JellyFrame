using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Wasmtime;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// Executes Rust, Go, or generic WASM/WASI (<c>serverrust</c>, <c>servergo</c>,
    /// <c>serverwasm</c>, <c>.wasm</c>) JellyFrame server mods inside a sandboxed
    /// Wasmtime runtime.
    /// </summary>
    public sealed class WasmModRuntime : IModRuntime
    {
        static WasmModRuntime()
        {
            NativeLibrary.SetDllImportResolver(typeof(Engine).Assembly, ResolveWasmtimeNative);
        }

        private static IntPtr ResolveWasmtimeNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, "wasmtime", StringComparison.OrdinalIgnoreCase))
                return IntPtr.Zero;

            var baseDir = Path.GetDirectoryName(typeof(WasmModRuntime).Assembly.Location) ?? AppContext.BaseDirectory;
            var rid = RuntimeInformation.RuntimeIdentifier;
            var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            var osPrefix = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            var candidateFile = OperatingSystem.IsWindows() ? "wasmtime.bin"
                : OperatingSystem.IsMacOS() ? "libwasmtime.dylib"
                : "libwasmtime.so";

            var candidates = new[]
            {
                Path.Combine(baseDir, "native", $"{osPrefix}-{arch}", candidateFile),
                Path.Combine(baseDir, "native", rid, candidateFile),
                Path.Combine(baseDir, "runtimes", $"{osPrefix}-{arch}", "native", OperatingSystem.IsWindows() ? "wasmtime.dll" : candidateFile),
                Path.Combine(baseDir, "runtimes", rid, "native", OperatingSystem.IsWindows() ? "wasmtime.dll" : candidateFile)
            };

            foreach (var path in candidates)
            {
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                    return handle;
            }

            return IntPtr.Zero;
        }

        private readonly JellyFrameContext _context;
        private readonly ILogger _logger;
        private readonly object _lock = new();
        private Engine _engine;
        private Wasmtime.Module _module;
        private Linker _linker;
        private Store _store;
        private Instance _instance;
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

        public WasmModRuntime(JellyFrameContext context, ILogger logger)
        {
            _context = context;
            _logger = logger;
        }

        public void LoadWasm(byte[] wasmBytes)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WasmModRuntime));
            if (wasmBytes == null || wasmBytes.Length == 0)
                throw new ArgumentException("WASM bytes cannot be empty.", nameof(wasmBytes));

            lock (_lock)
            {
                _engine = new Engine();
                _module = Wasmtime.Module.FromBytes(_engine, ModId ?? "mod", wasmBytes);
                _linker = new Linker(_engine);
                _linker.DefineWasi();

                RegisterHostFunctions(_linker);

                _store = new Store(_engine);
                _store.SetWasiConfiguration(new WasiConfiguration()
                    .WithInheritedStandardOutput()
                    .WithInheritedStandardError());

                _instance = _linker.Instantiate(_store, _module);

                // Support both custom `jf_on_start` (library-style Rust/Go) and WASI `_start`.
                var onStart = _instance.GetAction("jf_on_start");
                if (onStart != null)
                {
                    onStart();
                }
                else
                {
                    var wasiStart = _instance.GetAction("_start");
                    wasiStart?.Invoke();
                }

                _loaded = true;
                LoadedAt = DateTime.UtcNow;
                _logger.LogInformation("[JellyFrame] WASM/WASI mod {ModId} loaded ({Bytes} bytes)", ModId, wasmBytes.Length);
            }
        }

        private void RegisterHostFunctions(Linker linker)
        {
            static string ReadUtf8(Caller caller, int ptr, int len)
            {
                if (len <= 0) return string.Empty;
                var mem = caller.GetMemory("memory");
                return mem == null ? string.Empty : mem.ReadString(ptr, len, Encoding.UTF8);
            }

            static int WriteUtf8(Caller caller, int outPtr, int outMax, string value)
            {
                if (outMax <= 0 || value == null) return -1;
                var mem = caller.GetMemory("memory");
                if (mem == null) return -1;
                var bytes = Encoding.UTF8.GetBytes(value);
                int toCopy = Math.Min(bytes.Length, outMax);
                mem.WriteString(outPtr, Encoding.UTF8.GetString(bytes, 0, toCopy), Encoding.UTF8);
                return toCopy;
            }

            linker.DefineFunction("jf", "log", (Caller caller, int ptr, int len) =>
            {
                var msg = ReadUtf8(caller, ptr, len);
                if (!string.IsNullOrEmpty(msg))
                    _logger?.LogInformation("[JellyFrame:{ModId}] {Msg}", ModId, msg);
            });

            linker.DefineFunction("jf", "get_var", (Caller caller, int keyPtr, int keyLen, int outPtr, int outMax) =>
            {
                var key = ReadUtf8(caller, keyPtr, keyLen);
                if (_context?.Vars == null || !_context.Vars.TryGetValue(key, out var val) || val == null)
                    return -1;
                return WriteUtf8(caller, outPtr, outMax, val);
            });

            linker.DefineFunction("jf", "kv_get", (Caller caller, int keyPtr, int keyLen, int outPtr, int outMax) =>
            {
                if (_context?.Kv == null) return -1;
                var key = ReadUtf8(caller, keyPtr, keyLen);
                var val = _context.Kv.Get(key);
                return val == null ? -1 : WriteUtf8(caller, outPtr, outMax, val.ToString());
            });

            linker.DefineFunction("jf", "kv_set", (Caller caller, int keyPtr, int keyLen, int valPtr, int valLen) =>
            {
                if (_context?.Kv == null) return -1;
                var key = ReadUtf8(caller, keyPtr, keyLen);
                var val = ReadUtf8(caller, valPtr, valLen);
                _context.Kv.Set(key, val);
                return 0;
            });

            linker.DefineFunction("jf", "db_insert", (Caller caller, int tblPtr, int tblLen, int jsonPtr, int jsonLen) =>
            {
                if (_context?.Db == null) return -1;
                var table = ReadUtf8(caller, tblPtr, tblLen);
                var json = ReadUtf8(caller, jsonPtr, jsonLen);
                var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json);
                if (dict == null) return -1;
                _context.Db.Table(table).Insert(dict);
                return 0;
            });

            linker.DefineFunction("jf", "http_request", (Caller caller, int urlPtr, int urlLen, int mPtr, int mLen, int bPtr, int bLen, int outPtr, int outMax) =>
            {
                if (_context?.Http == null) return -1;
                var url = ReadUtf8(caller, urlPtr, urlLen);
                var method = ReadUtf8(caller, mPtr, mLen);
                var body = ReadUtf8(caller, bPtr, bLen);
                var res = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                    ? _context.Http.Post(url, body)
                    : _context.Http.Get(url);
                var json = System.Text.Json.JsonSerializer.Serialize(res);
                return WriteUtf8(caller, outPtr, outMax, json);
            });

            linker.DefineFunction("jf", "jellyfin_run_task", (Caller caller, int namePtr, int nameLen) =>
            {
                if (_context?.Jellyfin == null) return -1;
                var name = ReadUtf8(caller, namePtr, nameLen);
                return _context.Jellyfin.RunScheduledTask(name) ? 0 : -1;
            });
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

        public Task<bool> HandleRequestAsync(HttpContext context) => Task.FromResult(false);

        public bool DispatchWebhook(string name, string body, IDictionary<string, string> headers) => false;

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
                try { _instance?.GetAction("jf_on_stop")?.Invoke(); }
                catch (Exception ex) { _logger?.LogError(ex, "[JellyFrame] WASM mod {ModId} jf_on_stop threw", ModId); }

                try { _context?.Dispose(); } catch { }
                try { _store?.Dispose(); } catch { }
                try { _linker?.Dispose(); } catch { }
                try { _module?.Dispose(); } catch { }
                try { _engine?.Dispose(); } catch { }
                _instance = null;
                _store = null;
                _linker = null;
                _module = null;
                _engine = null;
            }
        }
    }
}
