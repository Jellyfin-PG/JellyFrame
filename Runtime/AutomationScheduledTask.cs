using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// Exposes JellyFrame Automations in Jellyfin's Dashboard → Scheduled Tasks
    /// so admins can schedule or trigger all enabled automations natively.
    /// </summary>
    public sealed class AutomationScheduledTask : IScheduledTask
    {
        public string Name => "JellyFrame: Run Enabled Automations";
        public string Key => "JellyFrameRunAutomations";
        public string Description => "Triggers all enabled JellyFrame automations via the JellyFrame automation bus.";
        public string Category => "JellyFrame";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            progress?.Report(0);
            var loader = Plugin.Instance?.ModLoader;
            if (loader == null)
            {
                progress?.Report(100);
                return Task.CompletedTask;
            }

            var snapshots = loader.GetAutomationHealthSnapshots();
            int total = snapshots.Count;
            int done = 0;

            foreach (var snap in snapshots)
            {
                if (cancellationToken.IsCancellationRequested) break;
                var rawId = snap.ModId?.StartsWith("auto:", StringComparison.OrdinalIgnoreCase) == true
                    ? snap.ModId.Substring(5)
                    : snap.ModId;
                if (!string.IsNullOrEmpty(rawId))
                    _ = loader.RunAutomationNowAsync(rawId, "scheduled_task");

                done++;
                if (total > 0) progress?.Report(done * 100.0 / total);
            }

            progress?.Report(100);
            return Task.CompletedTask;
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
            => Array.Empty<TaskTriggerInfo>();
    }
}
