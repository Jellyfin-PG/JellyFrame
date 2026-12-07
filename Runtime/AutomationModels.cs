using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    public sealed class AutomationTrigger
    {
        public string Type { get; set; } = "event"; // "event", "time", "days_time", "date_time", "interval", "cron", "webhook", "bus", "startup", "manual"
        public string EventName { get; set; } = "item.added";
        public string Time { get; set; } = "03:00"; // HH:mm
        public List<int> Days { get; set; } = new() { 1, 2, 3, 4, 5 }; // 0=Sun..6=Sat
        public string Date { get; set; } = string.Empty; // yyyy-MM-dd
        public double IntervalValue { get; set; } = 15;
        public string IntervalUnit { get; set; } = "minutes"; // "seconds", "minutes", "hours"
        public double IntervalMs { get; set; } = 60000;
        public string Cron { get; set; } = "0 * * * *";
        public string WebhookName { get; set; } = "trigger";
        public string BusEvent { get; set; } = "custom.event";
    }

    public sealed class AutomationCondition
    {
        public bool Enabled { get; set; } = true;
        public string Kind { get; set; } = "field"; // "field", "time_window", "day_of_week", "date_match", "active_sessions", "kv_equals"
        public string Field { get; set; } = "itemType";
        public string Op { get; set; } = "equals"; // "equals", "not_equals", "contains", "exists", "gt", "lt"
        public string Value { get; set; } = string.Empty;
        public string StartTime { get; set; } = "22:00";
        public string EndTime { get; set; } = "06:00";
        public List<int> Days { get; set; } = new() { 0, 1, 2, 3, 4, 5, 6 };
        public string Date { get; set; } = string.Empty;
        public int SessionCount { get; set; } = 0;
        public string Key { get; set; } = string.Empty;
    }

    public sealed class AutomationAction
    {
        public string Type { get; set; } = "log"; // "log", "webhook", "http", "refresh_item", "run_task", "notify_session", "db_insert", "kv_set", "bus_emit"
        public string Level { get; set; } = "info"; // "info", "warn", "error", "debug"
        public string Message { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Secret { get; set; } = string.Empty;
        public string Method { get; set; } = "POST";
        public string Body { get; set; } = string.Empty;
        public string ItemId { get; set; } = string.Empty;
        public string TaskName { get; set; } = "Scan Media Library";
        public string Header { get; set; } = "JellyFrame";
        public string Table { get; set; } = "events";
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string EventName { get; set; } = string.Empty;
    }

    public sealed class AutomationEntry
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string Mode { get; set; } = "visual"; // "visual" | "script"
        public string Language { get; set; } = "js"; // "js" | "ts" | "py"
        public string Code { get; set; } = string.Empty;
        public List<string> Permissions { get; set; } = new();
        public AutomationTrigger Trigger { get; set; } = new();
        public AutomationCondition Condition { get; set; } = new() { Enabled = false };
        public List<AutomationCondition> Conditions { get; set; } = new();
        public List<AutomationAction> Actions { get; set; } = new();
    }

    public static class AutomationCompiler
    {
        public static string CompileVisualToJs(AutomationEntry entry)
        {
            var sb = new StringBuilder();
            var trig = entry?.Trigger ?? new AutomationTrigger();
            var conditions = new List<AutomationCondition>();
            if (entry?.Conditions != null && entry.Conditions.Count > 0)
                conditions.AddRange(entry.Conditions);
            else if (entry?.Condition != null && entry.Condition.Enabled)
                conditions.Add(entry.Condition);

            var actions = entry?.Actions ?? new List<AutomationAction>();

            sb.AppendLine("function __runAutomation(payload) {");
            sb.AppendLine("  payload = payload || {};");
            sb.AppendLine("  try {");

            foreach (var cond in conditions)
            {
                if (cond == null || !cond.Enabled) continue;
                EmitConditionGuard(sb, cond);
            }

            foreach (var act in actions)
            {
                if (act == null) continue;
                EmitAction(sb, entry, act);
            }

            sb.AppendLine("    if (typeof jf._recordHistory === 'function') jf._recordHistory(payload.trigger || 'event', 'ok', 'Executed ' + " + actions.Count + " + ' action(s)');");
            sb.AppendLine("  } catch (__err) {");
            sb.AppendLine("    if (typeof jf._recordHistory === 'function') jf._recordHistory(payload.trigger || 'event', 'error', __err && __err.message ? __err.message : String(__err));");
            sb.AppendLine("    throw __err;");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("jf.onStart(function() {");
            EmitTrigger(sb, entry, trig);
            sb.AppendLine("  jf.bus.on('automation.run.' + " + JsStr(entry?.Id ?? "") + ", function(data) { __runAutomation(data || { trigger: 'manual' }); });");
            sb.AppendLine("});");

            return sb.ToString();
        }

        private static void EmitConditionGuard(StringBuilder sb, AutomationCondition cond)
        {
            switch ((cond.Kind ?? "field").ToLowerInvariant())
            {
                case "time_window":
                    var (sh, sm) = ParseTime(cond.StartTime);
                    var (eh, em) = ParseTime(cond.EndTime);
                    int startMin = sh * 60 + sm;
                    int endMin = eh * 60 + em;
                    sb.AppendLine("  var __now = new Date();");
                    sb.AppendLine("  var __m = __now.getHours() * 60 + __now.getMinutes();");
                    if (startMin <= endMin)
                        sb.AppendLine($"  if (__m < {startMin} || __m > {endMin}) return;");
                    else
                        sb.AppendLine($"  if (__m < {startMin} && __m > {endMin}) return;");
                    break;

                case "day_of_week":
                    var days = cond.Days != null && cond.Days.Count > 0 ? cond.Days : new List<int> { 0, 1, 2, 3, 4, 5, 6 };
                    sb.AppendLine($"  if ([{string.Join(",", days)}].indexOf(new Date().getDay()) === -1) return;");
                    break;

                case "date_match":
                    if (!string.IsNullOrWhiteSpace(cond.Date))
                    {
                        sb.AppendLine("  var __d = new Date();");
                        sb.AppendLine("  var __iso = __d.getFullYear() + '-' + String(__d.getMonth() + 1).padStart(2, '0') + '-' + String(__d.getDate()).padStart(2, '0');");
                        sb.AppendLine($"  if (__iso !== {JsStr(cond.Date)}) return;");
                    }
                    break;

                case "active_sessions":
                    sb.AppendLine("  var __sess = (jf.jellyfin.getSessions() || []).filter(function(s) { return !!s.nowPlayingItem; });");
                    switch ((cond.Op ?? "equals").ToLowerInvariant())
                    {
                        case "gt": sb.AppendLine($"  if (!(__sess.length > {cond.SessionCount})) return;"); break;
                        case "lt": sb.AppendLine($"  if (!(__sess.length < {cond.SessionCount})) return;"); break;
                        default: sb.AppendLine($"  if (__sess.length !== {cond.SessionCount}) return;"); break;
                    }
                    break;

                case "kv_equals":
                    sb.AppendLine($"  if (String(jf.kv.get({JsStr(cond.Key)}) || '') !== {JsStr(cond.Value)}) return;");
                    break;

                default: // "field"
                    if (string.IsNullOrWhiteSpace(cond.Field)) break;
                    var field = JsStr(cond.Field);
                    var val = JsStr(cond.Value ?? string.Empty);
                    sb.AppendLine($"  var __fv = payload[{field}];");
                    switch ((cond.Op ?? "equals").ToLowerInvariant())
                    {
                        case "not_equals":
                            sb.AppendLine($"  if (String(__fv === undefined || __fv === null ? '' : __fv) === {val}) return;");
                            break;
                        case "contains":
                            sb.AppendLine($"  if (String(__fv === undefined || __fv === null ? '' : __fv).toLowerCase().indexOf({val}.toLowerCase()) === -1) return;");
                            break;
                        case "exists":
                            sb.AppendLine("  if (__fv === undefined || __fv === null || __fv === '') return;");
                            break;
                        default:
                            sb.AppendLine($"  if (String(__fv === undefined || __fv === null ? '' : __fv) !== {val}) return;");
                            break;
                    }
                    break;
            }
        }

        private static void EmitAction(StringBuilder sb, AutomationEntry entry, AutomationAction act)
        {
            switch ((act.Type ?? "log").ToLowerInvariant())
            {
                case "log":
                    var lvl = (act.Level ?? "info").ToLowerInvariant();
                    if (lvl != "info" && lvl != "warn" && lvl != "error" && lvl != "debug") lvl = "info";
                    sb.AppendLine($"  jf.log.{lvl}({JsStr(act.Message ?? entry?.Name)} + ' ' + JSON.stringify(payload));");
                    break;
                case "webhook":
                    sb.AppendLine($"  jf.webhooks.send({JsStr(act.Url)}, {{ automation: {JsStr(entry?.Name)}, payload: payload, message: {JsStr(act.Message)} }}, {(!string.IsNullOrWhiteSpace(act.Secret) ? "{ secret: " + JsStr(act.Secret) + " }" : "null")});");
                    break;
                case "http":
                    if (string.Equals(act.Method, "GET", StringComparison.OrdinalIgnoreCase))
                        sb.AppendLine($"  jf.http.get({JsStr(act.Url)});");
                    else
                        sb.AppendLine($"  jf.http.post({JsStr(act.Url)}, {JsStr(act.Body)} || JSON.stringify(payload));");
                    break;
                case "refresh_item":
                    sb.AppendLine($"  var __iid = {JsStr(act.ItemId)} || payload.itemId;");
                    sb.AppendLine("  if (__iid) { jf.jellyfin.refreshMetadata(__iid); }");
                    break;
                case "run_task":
                    sb.AppendLine($"  jf.jellyfin.runScheduledTask({JsStr(act.TaskName)});");
                    break;
                case "notify_session":
                    sb.AppendLine($"  jf.jellyfin.sendMessageToAllSessions({JsStr(string.IsNullOrWhiteSpace(act.Header) ? "JellyFrame" : act.Header)}, {JsStr(act.Message)});");
                    break;
                case "db_insert":
                    sb.AppendLine($"  jf.db.table({JsStr(string.IsNullOrWhiteSpace(act.Table) ? "events" : act.Table)}).insert({{ timestamp: new Date().toISOString(), automation: {JsStr(entry?.Id)}, payload: payload }});");
                    break;
                case "kv_set":
                    sb.AppendLine($"  jf.kv.set({JsStr(act.Key)}, {JsStr(act.Value)} || JSON.stringify(payload));");
                    break;
                case "bus_emit":
                    sb.AppendLine($"  jf.bus.emit({JsStr(act.EventName)}, payload);");
                    break;
            }
        }

        private static void EmitTrigger(StringBuilder sb, AutomationEntry entry, AutomationTrigger trig)
        {
            switch ((trig.Type ?? "event").ToLowerInvariant())
            {
                case "time":
                    {
                        var (h, m) = ParseTime(trig.Time);
                        sb.AppendLine($"  jf.scheduler.cron('{m} {h} * * *', function() {{ __runAutomation({{ trigger: 'time', time: {JsStr(trig.Time)} }}); }});");
                        break;
                    }
                case "days_time":
                    {
                        var (h, m) = ParseTime(trig.Time);
                        var days = trig.Days != null && trig.Days.Count > 0 ? string.Join(",", trig.Days) : "*";
                        sb.AppendLine($"  jf.scheduler.cron('{m} {h} * * {days}', function() {{ __runAutomation({{ trigger: 'days_time', time: {JsStr(trig.Time)} }}); }});");
                        break;
                    }
                case "date_time":
                    {
                        var (h, m) = ParseTime(trig.Time);
                        if (DateTime.TryParseExact(trig.Date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        {
                            sb.AppendLine($"  jf.scheduler.cron('{m} {h} {dt.Day} {dt.Month} *', function() {{ if (new Date().getFullYear() === {dt.Year}) __runAutomation({{ trigger: 'date_time', date: {JsStr(trig.Date)} }}); }});");
                        }
                        break;
                    }
                case "interval":
                    {
                        double ms = trig.IntervalValue > 0
                            ? (trig.IntervalUnit == "hours" ? trig.IntervalValue * 3600000
                               : trig.IntervalUnit == "seconds" ? trig.IntervalValue * 1000
                               : trig.IntervalValue * 60000)
                            : trig.IntervalMs;
                        sb.AppendLine($"  jf.scheduler.interval({Math.Max(1000, (long)ms)}, function() {{ __runAutomation({{ trigger: 'interval' }}); }});");
                        break;
                    }
                case "cron":
                    sb.AppendLine($"  jf.scheduler.cron({JsStr(string.IsNullOrWhiteSpace(trig.Cron) ? "0 * * * *" : trig.Cron)}, function() {{ __runAutomation({{ trigger: 'cron' }}); }});");
                    break;
                case "webhook":
                    sb.AppendLine($"  jf.webhooks.register({JsStr(string.IsNullOrWhiteSpace(trig.WebhookName) ? "trigger" : trig.WebhookName)}, function(body, headers) {{ __runAutomation({{ trigger: 'webhook', body: body, headers: headers }}); }});");
                    break;
                case "bus":
                    sb.AppendLine($"  jf.bus.on({JsStr(string.IsNullOrWhiteSpace(trig.BusEvent) ? "custom.event" : trig.BusEvent)}, function(data) {{ __runAutomation(data); }});");
                    break;
                case "startup":
                    sb.AppendLine("  __runAutomation({ trigger: 'startup' });");
                    break;
                case "manual":
                    sb.AppendLine("  // Manual trigger only — invoke via Run Now or jf.bus.");
                    break;
                default:
                    sb.AppendLine($"  jf.jellyfin.on({JsStr(string.IsNullOrWhiteSpace(trig.EventName) ? "item.added" : trig.EventName)}, function(data) {{ __runAutomation(data); }});");
                    break;
            }
        }

        private static (int Hour, int Minute) ParseTime(string time)
        {
            if (!string.IsNullOrWhiteSpace(time))
            {
                var parts = time.Split(':');
                if (parts.Length >= 2 &&
                    int.TryParse(parts[0], out int h) &&
                    int.TryParse(parts[1], out int m))
                {
                    return (Math.Clamp(h, 0, 23), Math.Clamp(m, 0, 59));
                }
            }
            return (0, 0);
        }

        private static string JsStr(string s) => JsonSerializer.Serialize(s ?? string.Empty);
    }
}
