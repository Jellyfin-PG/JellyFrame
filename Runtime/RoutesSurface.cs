using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jint;
using Jint.Native;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    public class RoutesSurface
    {
        public record RouteHandler(string Method, string Path, string[] PatternParts, JsValue Handler, Func<object, JsResponse, object> ClrHandler = null);

        private static readonly char[] SlashSeparator = new[] { '/' };

        private static string[] SplitPath(string path)
            => string.IsNullOrEmpty(path) ? Array.Empty<string>() : path.Split(SlashSeparator, StringSplitOptions.RemoveEmptyEntries);

        private readonly List<RouteHandler> _routes = new();
        private readonly List<JsValue> _middleware = new();
        private readonly List<Action<object, JsResponse, Action>> _clrMiddleware = new();
        private readonly string _modId;
        private Engine _engine;
        private object _engineLock = new();

        public RoutesSurface(string modId) => _modId = modId;

        public void SetEngine(Engine engine, object engineLock = null)
        {
            _engine = engine;
            if (engineLock != null) _engineLock = engineLock;
        }

        public string BasePath => "/JellyFrame/mods/" + _modId + "/api";

        public IReadOnlyList<RouteHandler> Routes => _routes;

        public void Get(string path, JsValue handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("GET", norm, SplitPath(norm), handler));
        }

        public void Post(string path, JsValue handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("POST", norm, SplitPath(norm), handler));
        }

        public void Put(string path, JsValue handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("PUT", norm, SplitPath(norm), handler));
        }

        public void Delete(string path, JsValue handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("DELETE", norm, SplitPath(norm), handler));
        }

        public void Patch(string path, JsValue handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("PATCH", norm, SplitPath(norm), handler));
        }

        /// <summary>
        /// Register a middleware function that runs before every route handler
        /// on this mod.  The function receives (req, res, next) — call next()
        /// to continue to the route handler, or send a response directly to
        /// short-circuit.  Multiple middleware are run in registration order.
        ///
        /// JS usage:
        ///   jf.routes.use(function(req, res, next) {
        ///     if (!req.headers['x-api-key']) { res.status(401).json({ error: 'Unauthorized' }); return; }
        ///     next();
        ///   });
        /// </summary>
        public void Get(string path, Func<object, JsResponse, object> handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("GET", norm, SplitPath(norm), null, handler));
        }

        public void Post(string path, Func<object, JsResponse, object> handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("POST", norm, SplitPath(norm), null, handler));
        }

        public void Put(string path, Func<object, JsResponse, object> handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("PUT", norm, SplitPath(norm), null, handler));
        }

        public void Delete(string path, Func<object, JsResponse, object> handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("DELETE", norm, SplitPath(norm), null, handler));
        }

        public void Patch(string path, Func<object, JsResponse, object> handler)
        {
            var norm = Normalize(path);
            _routes.Add(new RouteHandler("PATCH", norm, SplitPath(norm), null, handler));
        }

        public void Use(Action<object, JsResponse, Action> handler)
        {
            if (handler != null) _clrMiddleware.Add(handler);
        }

        public void Use(JsValue handler)
        {
            if (handler != null && !handler.IsNull() && !handler.IsUndefined())
                _middleware.Add(handler);
        }

        private string Normalize(string path)
            => "/" + path.TrimStart('/');

        public async Task<bool> TryHandleAsync(HttpContext context)
        {
            var requestPath = context.Request.Path.Value ?? string.Empty;
            var prefix = BasePath;

            if (!requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            var subPath = requestPath.Substring(prefix.Length);
            if (string.IsNullOrEmpty(subPath)) subPath = "/";

            var method = context.Request.Method.ToUpperInvariant();
            var pathParts = SplitPath(subPath);

            foreach (var route in _routes)
            {
                if (!string.Equals(route.Method, method, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!MatchPath(route.PatternParts, pathParts, out var pathParams))
                    continue;

                var req = await BuildRequest(context, pathParams);
                var res = new JsResponse(context);

                if (route.ClrHandler != null)
                {
                    bool aborted = false;
                    foreach (var mw in _clrMiddleware)
                    {
                        bool calledNext = false;
                        mw(req, res, () => { calledNext = true; });
                        if (!calledNext) { aborted = true; break; }
                    }

                    if (!aborted)
                    {
                        var result = route.ClrHandler(req, res);
                        if (result is Task t) await t;
                    }

                    await res.FlushAsync();
                    return true;
                }

                if (_engine == null) return false;

                lock (_engineLock)
                {
                    if (_engine == null) return false;

                    var jsReq = JsValue.FromObject(_engine, req);
                    var jsRes = JsValue.FromObject(_engine, res);

                    // Run middleware chain first.
                    bool aborted = false;
                    foreach (var mw in _middleware)
                    {
                        bool calledNext = false;
                        var nextFn = JsValue.FromObject(_engine,
                            new System.Action(() => { calledNext = true; }));
                        _engine.Invoke(mw, JsValue.Undefined, new[] { jsReq, jsRes, nextFn });
                        if (!calledNext) { aborted = true; break; }
                    }

                    if (!aborted)
                    {
                        var result = _engine.Invoke(route.Handler, JsValue.Undefined, new[] { jsReq, jsRes });
                        if (result.IsObject())
                        {
                            var raw = result.ToObject();
                            if (raw is Task t)
                                t.GetAwaiter().GetResult();
                        }
                    }
                }

                await res.FlushAsync();

                return true;
            }

            return false;
        }

        private static bool MatchPath(string[] patternParts, string[] pathParts, out Dictionary<string, string> pathParams)
        {
            if (patternParts.Length != pathParts.Length)
            {
                pathParams = null;
                return false;
            }

            pathParams = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < patternParts.Length; i++)
            {
                var p = patternParts[i];
                if (p.Length > 0 && p[0] == ':')
                    pathParams[p.Substring(1)] = pathParts[i];
                else if (!string.Equals(p, pathParts[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        private static async Task<JsRequest> BuildRequest(HttpContext context, Dictionary<string, string> pathParams)
        {
            var query = new Dictionary<string, string>();
            foreach (var q in context.Request.Query)
                query[q.Key] = q.Value.ToString();

            var headers = new Dictionary<string, string>();
            foreach (var h in context.Request.Headers)
                headers[h.Key] = h.Value.ToString();

            string body = null;
            if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                body = await reader.ReadToEndAsync();
            }

            object parsedBody = null;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    parsedBody = ConvertJsonElement(doc.RootElement);
                }
                catch { parsedBody = body; }
            }

            return new JsRequest
            {
                Method = context.Request.Method,
                Path = context.Request.Path.Value,
                Query = query,
                Headers = headers,
                PathParams = pathParams,
                RawBody = body,
                Body = parsedBody
            };
        }

        private static object ConvertJsonElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    var expando = new System.Dynamic.ExpandoObject()
                        as IDictionary<string, object>;
                    foreach (var prop in el.EnumerateObject())
                        expando[prop.Name] = ConvertJsonElement(prop.Value);
                    return expando;
                case JsonValueKind.Array:
                    var list = new List<object>();
                    foreach (var item in el.EnumerateArray())
                        list.Add(ConvertJsonElement(item));
                    return list;
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt64(out var l)) return l;
                    return el.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                default:
                    return null;
            }
        }
    }

    public class JsRequest
    {
        public string Method { get; set; }
        public string Path { get; set; }
        public Dictionary<string, string> Query { get; set; }
        public Dictionary<string, string> Headers { get; set; }
        public Dictionary<string, string> PathParams { get; set; }
        public string RawBody { get; set; }
        public object Body { get; set; }
    }

    public class JsResponse
    {
        private readonly HttpContext _context;
        private Task _pendingWrite;

        public bool Sent { get; private set; }

        public JsResponse(HttpContext context) => _context = context;

        public JsResponse Status(int code)
        {
            _context.Response.StatusCode = code;
            return this;
        }

        public Task Json(object data)
        {
            if (Sent) return Task.CompletedTask;
            Sent = true;
            _context.Response.ContentType = "application/json";
            _pendingWrite = _context.Response.WriteAsync(JsonSerializer.Serialize(data));
            return _pendingWrite;
        }

        public Task Html(string html)
        {
            if (Sent) return Task.CompletedTask;
            Sent = true;
            _context.Response.ContentType = "text/html; charset=utf-8";
            _pendingWrite = _context.Response.WriteAsync(html ?? string.Empty);
            return _pendingWrite;
        }

        public Task Send(string text, string contentType = "text/plain")
        {
            if (Sent) return Task.CompletedTask;
            Sent = true;
            _context.Response.ContentType = contentType;
            _pendingWrite = _context.Response.WriteAsync(text);
            return _pendingWrite;
        }

        public Task SendStatus(int code)
        {
            _context.Response.StatusCode = code;
            Sent = true;
            return Task.CompletedTask;
        }

        public void SetHeader(string key, string value)
            => _context.Response.Headers[key] = value;

        public Task FlushAsync()
            => _pendingWrite ?? Task.CompletedTask;
    }
}