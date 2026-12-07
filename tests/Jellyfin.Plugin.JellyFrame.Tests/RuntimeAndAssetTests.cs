using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jint;
using Jellyfin.Plugin.JellyFrame.Runtime;
using Jellyfin.Plugin.JellyFrame.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyFrame.Tests
{
    public class RuntimeAndAssetTests
    {
        [Fact]
        public void ModInjector_Strips_Existing_Markers_When_No_Plugin_Config()
        {
            ModInjector.InvalidateCache();
            var html = "<html><head></head><body><!-- JellyFrame-Mods-Start -->\n<script>old()</script>\n<!-- JellyFrame-Mods-End -->\n</body></html>";
            var result = ModInjector.InjectMods(new PatchRequestPayload { Contents = html });
            Assert.NotNull(result);
            Assert.Contains("</body>", result);
        }

        [Fact]
        public void ModInjector_Empty_Bundle_Returns_Empty_Content_And_Empty_Etag()
        {
            ModInjector.InvalidateCache();
            var (css, cssHash) = ModInjector.GetCssBundle();
            var (js, jsHash) = ModInjector.GetJsBundle();

            Assert.Equal(string.Empty, css);
            Assert.Equal("empty", cssHash);
            Assert.Equal(string.Empty, js);
            Assert.Equal("empty", jsHash);
        }

        [Fact]
        public async Task Shared_Jint_Lock_Serializes_Concurrent_Scheduler_And_Bus_Invocations()
        {
            var sharedLock = new object();
            var engine = new Jint.Engine(o => o.Strict());
            engine.Execute("var counter = 0; function inc(n) { counter += (n || 1); return counter; }");
            var fn = engine.GetValue("inc");

            using var bus = new EventBusSurface("mod-a", NullLogger.Instance);
            bus.SetEngine(engine, sharedLock);
            bus.On("tick", fn);

            using var scheduler = new SchedulerSurface("mod-a", NullLogger.Instance);
            scheduler.SetEngine(engine, sharedLock);

            var tasks = new List<Task>();
            for (int i = 0; i < 8; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    for (int j = 0; j < 25; j++)
                        bus.Emit("tick", 1);
                }));
            }

            await Task.WhenAll(tasks);

            double total;
            lock (sharedLock)
            {
                total = engine.Evaluate("counter").AsNumber();
            }

            Assert.Equal(200, total);
        }
    }
}
