using Jint;
using Jellyfin.Plugin.JellyFrame.Controllers;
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

        [Fact]
        public void AiKeyVault_Encrypts_And_Decrypts_With_Aes256Gcm_And_Detects_Tamper()
        {
            var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jf-vault-test-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempRoot);
            try
            {
                var paths = new TestAppPaths(tempRoot);
                const string secret = "sk-test-quantum-safe-1234567890";
                var enc = AiKeyVault.Encrypt(secret, paths);

                Assert.StartsWith("pqv1:", enc);
                Assert.DoesNotContain(secret, enc);
                Assert.Equal(secret, AiKeyVault.Decrypt(enc, paths));
                Assert.Equal("...7890", AiKeyVault.MaskHint(secret));

                // Tampered ciphertext must fail authentication and return empty string
                var tampered = enc.Substring(0, enc.Length - 2) + (enc.EndsWith("AA") ? "BB" : "AA");
                Assert.Equal(string.Empty, AiKeyVault.Decrypt(tampered, paths));
            }
            finally
            {
                try { System.IO.Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public void AiContextBuilder_And_Parser_Work_For_Mods_And_Themes()
        {
            var modPrompt = AiContextBuilder.BuildSystemPrompt("mod", "Server TypeScript");
            Assert.Contains("jf.db", modPrompt);
            Assert.Contains("Server TypeScript", modPrompt);

            var themePrompt = AiContextBuilder.BuildSystemPrompt("theme");
            Assert.Contains("THEME RULES", themePrompt);

            var parsed = AiLlmService.ParseGeneratedPackage("```json\n{\"summary\":\"ok\",\"id\":\"ai-test\",\"name\":\"AI Test\",\"files\":[{\"filename\":\"main.css\",\"type\":\"css\",\"content\":\"body{}\"}]}\n```");
            Assert.Equal("ai-test", parsed.Id);
            Assert.Single(parsed.Files);
        }

        [Fact]
        public void AiVirtualContext_Builds_Full_Then_Delta_And_Resets_On_Model_Change()
        {
            var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jf-vdoc-test-" + System.Guid.NewGuid().ToString("N"));
            var aiDir = System.IO.Path.Combine(tempRoot, "JellyFrame", "ai-mods", "my-mod");
            System.IO.Directory.CreateDirectory(aiDir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(aiDir, "style.css"), "body { color: red; }");

            try
            {
                var paths = new TestAppPaths(tempRoot);
                var cfg = new Jellyfin.Plugin.JellyFrame.Configuration.PluginConfiguration
                {
                    AiProvider = "openai",
                    AiModel = "gpt-4o"
                };

                var v1 = AiContextBuilder.BuildVersionedContext("mod", "first edit", "my-mod", null, 0, cfg, paths);
                Assert.Equal("full", v1.Mode);
                Assert.Equal(1, v1.ContextVersion);

                var v2 = AiContextBuilder.BuildVersionedContext("mod", "second edit", "my-mod", null, v1.ContextVersion, cfg, paths);
                Assert.Equal("delta", v2.Mode);
                Assert.Equal(2, v2.ContextVersion);
                Assert.True(v2.SavedChars > 0);
                Assert.Contains("UNCHANGED FILES (skipped): style.css", v2.UserPrompt);

                // Switching model forces a fresh full baseline
                cfg.AiModel = "gpt-4.1";
                var v3 = AiContextBuilder.BuildVersionedContext("mod", "third edit", "my-mod", null, v2.ContextVersion, cfg, paths);
                Assert.Equal("full", v3.Mode);
                Assert.Equal(3, v3.ContextVersion);
            }
            finally
            {
                try { System.IO.Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task Ai_EndToEnd_Create_And_Update_Mod_Works_With_Local_Cache()
        {
            var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jf-e2e-mod-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempRoot);
            try
            {
                var paths = new TestAppPaths(tempRoot);
                var cfg = new Jellyfin.Plugin.JellyFrame.Configuration.PluginConfiguration
                {
                    AiProvider = "openai",
                    AiModel = "gpt-4o"
                };

                // 1. Create prompt -> parse -> apply
                var createCtx = AiContextBuilder.BuildVersionedContext("mod", "create banner", null, "CSS + TypeScript", 0, cfg, paths);
                Assert.Equal("full", createCtx.Mode);

                var createdPkg = AiLlmService.ParseGeneratedPackage(@"{
                    ""summary"": ""Created banner mod"",
                    ""id"": ""ai-e2e-mod"",
                    ""name"": ""AI E2E Mod"",
                    ""version"": ""1.0.0"",
                    ""vars"": [{ ""key"": ""ACCENT"", ""name"": ""Accent"", ""default"": ""#00a4dc"" }],
                    ""files"": [
                        { ""filename"": ""banner.css"", ""type"": ""css"", ""content"": "".jf{color:{{ACCENT}};}"" },
                        { ""filename"": ""banner.ts"", ""type"": ""ts"", ""content"": ""const x: string = 'ok';"" }
                    ]
                }");

                var baseDir = System.IO.Path.Combine(tempRoot, "JellyFrame", "ai-mods", "ai-e2e-mod");
                System.IO.Directory.CreateDirectory(baseDir);
                var savedFiles = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
                foreach (var f in createdPkg.Files)
                {
                    var p = System.IO.Path.Combine(baseDir, f.Filename);
                    System.IO.File.WriteAllText(p, f.Content);
                    savedFiles[f.Filename] = p;
                }

                AiController.ApplyModPackage(cfg, paths, "ai-e2e-mod", createdPkg, savedFiles, enable: true);
                Assert.Contains("ai-e2e-mod", cfg.EnabledMods);
                Assert.Contains("ai-e2e-mod", cfg.CachedMods);

                // Verify ModResourceCache reads the local AI file and substitutes vars
                var mods = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<ModEntry>>(
                    cfg.CachedMods,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                var mod = mods.Find(m => m.Id == "ai-e2e-mod");
                Assert.NotNull(mod);

                var vars = new System.Collections.Generic.Dictionary<string, string> { ["ACCENT"] = "#ff00aa" };
                var css = await ModResourceCache.GetFileAsync(mod, mod.Files[0], vars, paths);
                Assert.Equal(".jf{color:#ff00aa;}", css);

                // 2. Update flow -> context builder must include existing manifest & files
                var updateCtx = AiContextBuilder.BuildVersionedContext("mod", "change color", "ai-e2e-mod", "CSS + TypeScript", 0, cfg, paths);
                Assert.Contains("CURRENT MANIFEST:", updateCtx.UserPrompt);
                Assert.Contains("banner.css", updateCtx.UserPrompt);
                Assert.Contains(".jf{color:{{ACCENT}};}", updateCtx.UserPrompt);

                var updatedPkg = AiLlmService.ParseGeneratedPackage(@"{
                    ""summary"": ""Updated banner mod"",
                    ""id"": ""ai-e2e-mod"",
                    ""name"": ""AI E2E Mod"",
                    ""version"": ""1.0.1"",
                    ""vars"": [{ ""key"": ""ACCENT"", ""name"": ""Accent"", ""default"": ""#00ff88"" }],
                    ""files"": [
                        { ""filename"": ""banner.css"", ""type"": ""css"", ""content"": "".jf{color:{{ACCENT}};padding:4px;}"" }
                    ]
                }");
                var updatedSaved = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
                var updatedPath = System.IO.Path.Combine(baseDir, "banner.css");
                System.IO.File.WriteAllText(updatedPath, updatedPkg.Files[0].Content);
                updatedSaved["banner.css"] = updatedPath;

                AiController.ApplyModPackage(cfg, paths, "ai-e2e-mod", updatedPkg, updatedSaved, enable: true);
                mods = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<ModEntry>>(
                    cfg.CachedMods,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                mod = mods.Find(m => m.Id == "ai-e2e-mod");
                var updatedCss = await ModResourceCache.GetFileAsync(mod, mod.Files[0], new System.Collections.Generic.Dictionary<string, string> { ["ACCENT"] = "#123456" }, paths);
                Assert.Equal(".jf{color:#123456;padding:4px;}", updatedCss);
            }
            finally
            {
                try { System.IO.Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task Ai_EndToEnd_Create_And_Update_Theme_And_Addon_Works()
        {
            var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jf-e2e-theme-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempRoot);
            try
            {
                var paths = new TestAppPaths(tempRoot);
                var cfg = new Jellyfin.Plugin.JellyFrame.Configuration.PluginConfiguration
                {
                    AiProvider = "openai",
                    AiModel = "gpt-4o"
                };

                var pkg = AiLlmService.ParseGeneratedPackage(@"{
                    ""summary"": ""Created theme + addon"",
                    ""id"": ""ai-e2e-theme"",
                    ""name"": ""AI E2E Theme"",
                    ""version"": ""1.0.0"",
                    ""vars"": [{ ""key"": ""BG"", ""name"": ""BG"", ""default"": ""#111"" }],
                    ""addons"": [{ ""id"": ""blur"", ""name"": ""Blur"", ""description"": ""Blur cards"", ""filename"": ""blur.css"" }],
                    ""files"": [
                        { ""filename"": ""theme.css"", ""type"": ""css"", ""content"": ""body{background:{{BG}};}"" },
                        { ""filename"": ""blur.css"", ""type"": ""addon"", ""content"": "".card{backdrop-filter:blur(8px);}"" }
                    ]
                }");

                var baseDir = System.IO.Path.Combine(tempRoot, "JellyFrame", "ai-themes", "ai-e2e-theme");
                System.IO.Directory.CreateDirectory(baseDir);
                var savedFiles = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
                foreach (var f in pkg.Files)
                {
                    var p = System.IO.Path.Combine(baseDir, f.Filename);
                    System.IO.File.WriteAllText(p, f.Content);
                    savedFiles[f.Filename] = p;
                }

                AiController.ApplyThemePackage(cfg, paths, "ai-e2e-theme", pkg, savedFiles, activate: true);
                Assert.Equal("ai-e2e-theme", cfg.ActiveTheme);

                var themes = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<ThemeEntry>>(
                    cfg.CachedThemes,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                var theme = themes.Find(t => t.Id == "ai-e2e-theme");
                Assert.NotNull(theme);
                Assert.Single(theme.Addons);

                var baseCss = await ThemeResourceCache.GetFileAsync(theme.Id, theme.Files[0], new System.Collections.Generic.Dictionary<string, string> { ["BG"] = "#222" }, paths, theme.Version);
                Assert.Equal("body{background:#222;}", baseCss);

                var addonCss = await ThemeResourceCache.GetAddonCssAsync(theme.Id, theme.Addons[0].Id, theme.Version, theme.Addons[0].CssUrl, null, paths);
                Assert.Equal(".card{backdrop-filter:blur(8px);}", addonCss);

                // Verify update context includes theme manifest and addon/base files
                var updateCtx = AiContextBuilder.BuildVersionedContext("theme", "tweak blur", "ai-e2e-theme", null, 0, cfg, paths);
                Assert.Contains("CURRENT MANIFEST:", updateCtx.UserPrompt);
                Assert.Contains("theme.css", updateCtx.UserPrompt);
                Assert.Contains("blur.css", updateCtx.UserPrompt);
            }
            finally
            {
                try { System.IO.Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public void AiController_Requires_Admin_Elevation_And_Never_Allows_Anonymous()
        {
            var ctrlType = typeof(AiController);
            var authAttr = (Microsoft.AspNetCore.Authorization.AuthorizeAttribute)System.Attribute.GetCustomAttribute(
                ctrlType, typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute));

            Assert.NotNull(authAttr);
            Assert.Equal(MediaBrowser.Common.Api.Policies.RequiresElevation, authAttr.Policy);
            Assert.Null(System.Attribute.GetCustomAttribute(ctrlType, typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute)));

            foreach (var method in ctrlType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
            {
                Assert.Null(System.Attribute.GetCustomAttribute(method, typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute)));
            }
        }

        private sealed class TestAppPaths : MediaBrowser.Common.Configuration.IApplicationPaths
        {
            public TestAppPaths(string root) { DataPath = root; ProgramDataPath = root; WebPath = root; ProgramSystemPath = root; ImageCachePath = root; PluginsPath = root; PluginConfigurationsPath = root; LogDirectoryPath = root; ConfigurationDirectoryPath = root; SystemConfigurationFilePath = System.IO.Path.Combine(root, "system.xml"); CachePath = root; TempDirectory = root; VirtualDataPath = root; TrickplayPath = root; BackupPath = root; }
            public string ProgramDataPath { get; }
            public string WebPath { get; }
            public string ProgramSystemPath { get; }
            public string DataPath { get; }
            public string ImageCachePath { get; }
            public string PluginsPath { get; }
            public string PluginConfigurationsPath { get; }
            public string LogDirectoryPath { get; }
            public string ConfigurationDirectoryPath { get; }
            public string SystemConfigurationFilePath { get; }
            public string CachePath { get; }
            public string TempDirectory { get; }
            public string VirtualDataPath { get; }
            public string TrickplayPath { get; }
            public string BackupPath { get; }
            public void MakeSanitizedPath(string path) { }
            public void MakeSanityCheckOrThrow() { }
            public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }
        }
    }
}
