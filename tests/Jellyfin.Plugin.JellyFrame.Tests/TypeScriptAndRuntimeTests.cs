using Jint;
using Jellyfin.Plugin.JellyFrame.Runtime;
using Jellyfin.Plugin.JellyFrame.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyFrame.Tests
{
    public class TypeScriptAndRuntimeTests
    {
        [Fact]
        public void TypeScript_Transpiler_Strips_Types_And_Runs_In_Jint()
        {
            const string ts = @"
                interface Item {
                    id: string;
                    score: number;
                }

                type Tag = string | number;

                enum Mode {
                    Fast = 1,
                    Safe = 2
                }

                function pickTop<T extends Item>(items: T[], minScore?: number): T | null {
                    const threshold: number = minScore ?? 0;
                    for (let i: number = 0; i < items.length; i++) {
                        if (items[i]!.score >= threshold) {
                            return items[i] as T;
                        }
                    }
                    return null;
                }

                const list: Item[] = [
                    { id: 'a', score: 3 },
                    { id: 'b', score: 9 }
                ];
                const top = pickTop<Item>(list, 5);
                const result = (top ? top.id : 'none') + ':' + Mode.Safe;
            ";

            string js = TypeScriptTranspiler.Transpile(ts);
            var engine = new Engine(o => o.Strict());
            engine.Execute(js);

            Assert.Equal("b:2", engine.Evaluate("result").AsString());
        }

        [Fact]
        public void TypeScript_Transpiler_Preserves_Object_Literals_And_Ternaries()
        {
            const string ts = @"
                const obj = { a: 1, b: 'hello: world' };
                const flag: boolean = true;
                const val: string = flag ? 'yes' : 'no';
                const out = obj.a + ':' + obj.b + ':' + val;
            ";

            string js = TypeScriptTranspiler.Transpile(ts);
            var engine = new Engine(o => o.Strict());
            engine.Execute(js);

            Assert.Equal("1:hello: world:yes", engine.Evaluate("out").AsString());
        }

        [Fact]
        public void ModEntry_GetMatchingFiles_Recognizes_All_Languages()
        {
            var mod = new ModEntry
            {
                Id = "multi-mod",
                Files =
                {
                    new ModFileEntry { Type = "ts", Url = "https://example.com/client.ts" },
                    new ModFileEntry { Type = "serverts", Url = "https://example.com/server.ts" },
                    new ModFileEntry { Type = "servercs", Url = "https://example.com/mod.dll" },
                    new ModFileEntry { Type = "serverpy", Url = "https://example.com/mod.py" },
                    new ModFileEntry { Type = "serverrust", Url = "https://example.com/rust.wasm" },
                    new ModFileEntry { Type = "servergo", Url = "https://example.com/go.wasm" }
                }
            };

            var clientFiles = mod.GetMatchingFiles("js", new System.Version(10, 11, 0));
            var serverFiles = mod.GetMatchingFiles("server", new System.Version(10, 11, 0));

            Assert.Single(clientFiles);
            Assert.Equal("ts", clientFiles[0].Type);
            Assert.Equal(5, serverFiles.Count);
        }

        [Fact]
        public void PythonModRuntime_Executes_Python_And_Accesses_Cache()
        {
            var cache = new CacheSurface();
            var perms = new PermissionSurface("py-mod", System.Array.Empty<string>());
            var ctx = new JellyFrameContext(
                "py-mod",
                new System.Collections.Generic.Dictionary<string, string>(),
                null, null, null, null, null, cache, null,
                new LogSurface(NullLogger.Instance, "py-mod"),
                null, null, null, null, null, null, null, null, perms);

            using var py = new PythonModRuntime(ctx, NullLogger.Instance);
            py.LoadScript(@"
def on_start(ctx):
    ctx.Cache.Set('py_key', 'from_python', 60000)
");
            Assert.True(py.IsLoaded);
            Assert.Equal("from_python", cache.Get("py_key"));
        }

        [Fact]
        public void WasmModRuntime_Loads_And_Runs_Minimal_Wasm_Module()
        {
            // Minimal valid WASM module: (module (func (export "jf_on_start")))
            byte[] minimalWasm = new byte[]
            {
                0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, // magic + version
                0x01, 0x04, 0x01, 0x60, 0x00, 0x00,             // type section: () -> ()
                0x03, 0x02, 0x01, 0x00,                         // func section: func 0 -> type 0
                0x07, 0x0F, 0x01, 0x0B,                         // export section: 1 export, len 11
                0x6A, 0x66, 0x5F, 0x6F, 0x6E, 0x5F, 0x73, 0x74, 0x61, 0x72, 0x74, // "jf_on_start"
                0x00, 0x00,                                     // func kind 0, index 0
                0x0A, 0x04, 0x01, 0x02, 0x00, 0x0B              // code section: 1 body, empty + end
            };

            var perms = new PermissionSurface("wasm-mod", System.Array.Empty<string>());
            var ctx = new JellyFrameContext(
                "wasm-mod",
                new System.Collections.Generic.Dictionary<string, string>(),
                null, null, null, null, null, new CacheSurface(), null,
                new LogSurface(NullLogger.Instance, "wasm-mod"),
                null, null, null, null, null, null, null, null, perms);

            using var wasm = new WasmModRuntime(ctx, NullLogger.Instance);
            wasm.LoadWasm(minimalWasm);
            Assert.True(wasm.IsLoaded);
        }

        [Fact]
        public void AutomationCompiler_Visual_Rule_Compiles_To_Valid_Js()
        {
            var entry = new AutomationEntry
            {
                Id = "auto_test",
                Name = "Movie Logger",
                Mode = "visual",
                Trigger = new AutomationTrigger { Type = "event", EventName = "item.added" },
                Condition = new AutomationCondition { Enabled = true, Field = "itemType", Op = "equals", Value = "Movie" },
                Actions = new System.Collections.Generic.List<AutomationAction>
                {
                    new AutomationAction { Type = "kv_set", Key = "last_movie", Value = "ok" }
                }
            };

            string js = AutomationCompiler.CompileVisualToJs(entry);
            Assert.Contains("jf.jellyfin.on(\"item.added\"", js);
            Assert.Contains("jf.kv.set(\"last_movie\"", js);
            Assert.Contains("automation.run.", js);
            Assert.Contains("auto_test", js);
        }

        [Fact]
        public void AutomationCompiler_Supports_DaysTime_And_ActiveSessions_Condition()
        {
            var entry = new AutomationEntry
            {
                Id = "nightly_scan",
                Name = "Nightly Scan",
                Mode = "visual",
                Trigger = new AutomationTrigger
                {
                    Type = "days_time",
                    Time = "03:30",
                    Days = new System.Collections.Generic.List<int> { 0, 3 }
                },
                Conditions = new System.Collections.Generic.List<AutomationCondition>
                {
                    new AutomationCondition { Enabled = true, Kind = "active_sessions", Op = "equals", SessionCount = 0 },
                    new AutomationCondition { Enabled = true, Kind = "time_window", StartTime = "02:00", EndTime = "05:00" }
                },
                Actions = new System.Collections.Generic.List<AutomationAction>
                {
                    new AutomationAction { Type = "run_task", TaskName = "Scan Media Library" }
                }
            };

            string js = AutomationCompiler.CompileVisualToJs(entry);
            Assert.Contains("jf.scheduler.cron('30 3 * * 0,3'", js);
            Assert.Contains("jf.jellyfin.getSessions()", js);
            Assert.Contains("jf.jellyfin.runScheduledTask(\"Scan Media Library\")", js);
        }

        [Fact]
        public void Clr_Delegates_Work_On_Scheduler_And_Webhook_Surfaces()
        {
            using var webhooks = new WebhookSurface("clr-mod", NullLogger.Instance);
            string received = null;
            webhooks.Register("ping", (payload, headers) => { received = "ok"; });
            Assert.True(webhooks.Dispatch("ping", "{\"a\":1}", new System.Collections.Generic.Dictionary<string, string>()));
            Assert.Equal("ok", received);
        }

        [Fact]
        public void AutomationHistory_Records_And_Clears_Entries()
        {
            AutomationHistory.Clear();
            AutomationHistory.Record("a1", "Test Auto", "manual", "ok", "Ran cleanly");
            var all = AutomationHistory.GetAll();
            Assert.Single(all);
            Assert.Equal("a1", all[0].AutomationId);
            Assert.True(AutomationHistory.GetLatestByAutomation().ContainsKey("a1"));
            AutomationHistory.Clear();
            Assert.Empty(AutomationHistory.GetAll());
        }

        [Fact]
        public void ModEntry_GetMatchingFiles_Matches_Frontend_Wasm()
        {
            var mod = new ModEntry
            {
                Id = "wasm-ui",
                Files = { new ModFileEntry { Type = "wasm", Url = "https://example.com/fx.wasm" } }
            };
            var wasmFiles = mod.GetMatchingFiles("wasm", new System.Version(10, 11, 0));
            Assert.Single(wasmFiles);
            Assert.Equal("wasm", wasmFiles[0].Type);
        }

        [Fact]
        public void AutomationScheduledTask_Has_Expected_Metadata()
        {
            var task = new AutomationScheduledTask();
            Assert.Equal("JellyFrameRunAutomations", task.Key);
            Assert.Equal("JellyFrame", task.Category);
        }
    }
}
