using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    public sealed class AutomationRunRecord
    {
        public DateTime TimestampUtc { get; set; }
        public string AutomationId { get; set; } = string.Empty;
        public string AutomationName { get; set; } = string.Empty;
        public string Trigger { get; set; } = string.Empty;
        public string Status { get; set; } = "ok"; // "ok" | "error"
        public string Message { get; set; } = string.Empty;
    }

    public static class AutomationHistory
    {
        private const int MaxEntries = 200;
        private static readonly LinkedList<AutomationRunRecord> _entries = new();
        private static readonly ConcurrentDictionary<string, AutomationRunRecord> _latestById =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly object _lock = new();

        public static void Record(string automationId, string automationName, string trigger, string status, string message)
        {
            var rec = new AutomationRunRecord
            {
                TimestampUtc = DateTime.UtcNow,
                AutomationId = automationId ?? string.Empty,
                AutomationName = automationName ?? automationId ?? string.Empty,
                Trigger = trigger ?? string.Empty,
                Status = status ?? "ok",
                Message = message ?? string.Empty
            };

            lock (_lock)
            {
                _entries.AddFirst(rec);
                while (_entries.Count > MaxEntries)
                    _entries.RemoveLast();
            }

            if (!string.IsNullOrEmpty(rec.AutomationId))
                _latestById[rec.AutomationId] = rec;
        }

        public static List<AutomationRunRecord> GetAll()
        {
            lock (_lock)
                return new List<AutomationRunRecord>(_entries);
        }

        public static Dictionary<string, AutomationRunRecord> GetLatestByAutomation()
            => new Dictionary<string, AutomationRunRecord>(_latestById, StringComparer.OrdinalIgnoreCase);

        public static void Clear()
        {
            lock (_lock)
                _entries.Clear();
            _latestById.Clear();
        }
    }
}
