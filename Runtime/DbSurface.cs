using System;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;
using LiteDB;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// LiteDB-backed database surface exposed to mods.
    ///
    /// Two modes:
    ///
    ///   • Private (<c>jf.db</c>, requires <c>db</c> permission):
    ///       Backed by <c>{DataPath}/JellyFrame/mods/{modId}/mod.litedb</c>.
    ///       Completely isolated to the mod — no other mod can reach this file.
    ///
    ///   • Shared (<c>jf.sharedDb</c>, requires <c>db.shared</c> permission):
    ///       Backed by <c>{DataPath}/JellyFrame/jellyframe_shared.litedb</c>.
    ///       Every mod with the permission sees the same collections.
    ///
    /// Three levels of API (same for both modes):
    ///
    ///   1. Table/collection helpers — covers the 80% case:
    ///        jf.db.table('ratings').insert({ itemId: 'x', rating: 7.5 });
    ///        jf.db.table('ratings').find({ rating: 7.5 });
    ///
    ///   2. Query builder — structured where-clauses:
    ///        jf.db.query('ratings')
    ///             .where({ rating: { gt: 7 } })
    ///             .orderBy('rating', 'desc')
    ///             .limit(20)
    ///             .run();
    ///
    ///   3. LiteDB SQL escape hatch:
    ///        jf.db.exec("CREATE INDEX ...", []);
    ///        jf.db.queryRaw("SELECT $ FROM ratings WHERE ...", {});
    ///        jf.db.transaction(function() { ... });
    /// </summary>
    public sealed class DbSurface : IDisposable
    {
        private readonly string _modId;
        private readonly ILogger _logger;
        private readonly string _dbPath;
        private readonly LiteDatabase _db;
        private readonly object _txLock;
        private Engine _engine;
        private bool _disposed;

        public void SetEngine(Engine engine) => _engine = engine;

        private static readonly Regex IdentRegex =
            new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        /// <summary>Creates a private (per-mod isolated) db surface.</summary>
        public DbSurface(string modId, IApplicationPaths paths, ILogger logger)
            : this(modId, paths, logger, isShared: false) { }

        /// <summary>Creates either a private or shared db surface.</summary>
        public DbSurface(string modId, IApplicationPaths paths, ILogger logger, bool isShared)
        {
            _modId = modId;
            _logger = logger;

            string legacySqlitePath;
            if (isShared)
            {
                var dir = Path.Combine(paths.DataPath, "JellyFrame");
                Directory.CreateDirectory(dir);
                _dbPath = Path.Combine(dir, "jellyframe_shared.litedb");
                legacySqlitePath = Path.Combine(dir, "jellyframe_shared.db");
            }
            else
            {
                var dir = Path.Combine(paths.DataPath, "JellyFrame", "mods", SanitizeModId(modId));
                Directory.CreateDirectory(dir);
                _dbPath = Path.Combine(dir, "mod.litedb");
                legacySqlitePath = Path.Combine(dir, "mod.db");
            }

            (_db, _txLock) = LiteDbPool.Acquire(_dbPath, legacySqlitePath, _logger);
        }

        internal LiteDatabase Database => _db;
        internal object TxLock => _txLock;

        /// <summary>
        /// Schema migration helper. Tracks the current schema version in a
        /// reserved <c>__jf_migrations</c> collection and runs only the migration
        /// functions whose version number is higher than the stored version,
        /// in ascending order.
        /// </summary>
        public int Migrate(object migrations)
        {
            if (_engine == null)
                throw new InvalidOperationException("[JellyFrame] DbSurface.migrate() called before engine was bound.");

            var metaCol = _db.GetCollection("__jf_migrations");
            var metaDoc = metaCol.FindById("schema");
            int current = metaDoc != null && metaDoc.ContainsKey("version")
                ? metaDoc["version"].AsInt32
                : 0;

            if (metaDoc == null)
            {
                metaCol.Upsert(new BsonDocument
                {
                    ["_id"] = "schema",
                    ["version"] = 0
                });
            }

            var steps = new SortedDictionary<int, Action>();
            if (migrations is System.Collections.IList list)
            {
                foreach (var item in list)
                {
                    var d = DbTable.ToDictOrNull(item);
                    if (d == null) continue;
                    if (!d.TryGetValue("version", out var ver) || ver == null) continue;
                    if (!d.TryGetValue("up", out var fn) || fn == null) continue;
                    if (!int.TryParse(ver.ToString(), out var vnum)) continue;

                    if (fn is JsValue jsv && !jsv.IsNull() && !jsv.IsUndefined())
                    {
                        steps[vnum] = () => _engine.Invoke(jsv, JsValue.Undefined, Array.Empty<JsValue>());
                    }
                    else if (fn is Func<JsValue, JsValue[], JsValue> jsFn)
                    {
                        steps[vnum] = () => jsFn(JsValue.Undefined, Array.Empty<JsValue>());
                    }
                    else if (fn is Action act)
                    {
                        steps[vnum] = act;
                    }
                }
            }

            int newVersion = current;
            foreach (var step in steps)
            {
                if (step.Key <= current) continue;
                lock (_txLock)
                {
                    bool started = _db.BeginTrans();
                    try
                    {
                        step.Value();
                        metaCol.Upsert(new BsonDocument
                        {
                            ["_id"] = "schema",
                            ["version"] = step.Key
                        });
                        if (started) _db.Commit();
                        newVersion = step.Key;
                    }
                    catch
                    {
                        if (started)
                        {
                            try { _db.Rollback(); } catch { }
                        }
                        throw;
                    }
                }
            }

            return newVersion;
        }

        public DbTable Table(string name)
        {
            RequireValidIdentifier(name, "table name");
            return new DbTable(this, name);
        }

        /// <summary>Lists all collections in this surface's database file.</summary>
        public string[] Tables()
            => _db.GetCollectionNames().ToArray();

        /// <summary>Returns true if a collection exists.</summary>
        public bool HasTable(string name)
        {
            RequireValidIdentifier(name, "table name");
            return _db.CollectionExists(name);
        }

        /// <summary>Drops a collection. Returns true if it existed.</summary>
        public bool DropTable(string name)
        {
            RequireValidIdentifier(name, "table name");
            return _db.DropCollection(name);
        }

        /// <summary>Start a fluent query against a collection.</summary>
        public DbQuery Query(string tableName)
        {
            RequireValidIdentifier(tableName, "table name");
            return new DbQuery(this, tableName);
        }

        /// <summary>
        /// Execute a LiteDB SQL statement. Common SQLite-only boilerplate
        /// (<c>CREATE TABLE</c>, <c>ALTER TABLE</c>, <c>PRAGMA</c>) is
        /// treated as a safe no-op for backwards compatibility.
        /// </summary>
        public void Exec(string sql, object parameters = null)
        {
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("SQL must not be empty.");

            if (IsLegacySqliteNoOp(sql))
            {
                _logger?.LogDebug("[JellyFrame] Mod '{Id}' issued legacy SQLite statement ignored by LiteDB: {Sql}", _modId, sql);
                return;
            }

            using var reader = _db.Execute(RewritePositionalPlaceholders(sql), BindParams(parameters));
            while (reader.Read()) { }
        }

        /// <summary>Execute a write statement and return a summary.</summary>
        public object Run(string sql, object parameters = null)
        {
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("SQL must not be empty.");

            if (IsLegacySqliteNoOp(sql))
                return new { rowsAffected = 0, lastInsertId = 0L };

            using var reader = _db.Execute(RewritePositionalPlaceholders(sql), BindParams(parameters));
            int count = 0;
            while (reader.Read()) count++;
            return new { rowsAffected = count, lastInsertId = 0L };
        }

        /// <summary>Execute a query and return all rows as plain objects.</summary>
        public object[] QueryRaw(string sql, object parameters = null)
        {
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("SQL must not be empty.");

            var trimmed = sql.TrimStart();
            if (trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<object>();

            if (trimmed.IndexOf("sqlite_master", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return _db.GetCollectionNames()
                    .Select(n =>
                    {
                        var exp = new ExpandoObject();
                        ((IDictionary<string, object>)exp)["name"] = n;
                        return (object)exp;
                    })
                    .ToArray();
            }

            using var reader = _db.Execute(RewritePositionalPlaceholders(sql), BindParams(parameters));
            var rows = new List<object>();
            while (reader.Read())
            {
                var current = reader.Current;
                if (current != null && current.IsDocument)
                    rows.Add(DocToJsObject(current.AsDocument));
                else
                {
                    var exp = new ExpandoObject();
                    ((IDictionary<string, object>)exp)["value"] = BsonToClr(current);
                    rows.Add(exp);
                }
            }
            return rows.ToArray();
        }

        /// <summary>
        /// Run a JavaScript function inside a LiteDB transaction. Commits on
        /// success; rolls back if the function throws.
        /// </summary>
        public object Transaction(JsValue fn)
        {
            if (fn == null || fn.IsNull() || fn.IsUndefined())
                throw new ArgumentException("transaction() requires a function.");
            if (_engine == null)
                throw new InvalidOperationException(
                    "[JellyFrame] DbSurface has no Jint engine bound; cannot invoke transaction body.");

            lock (_txLock)
            {
                bool started = _db.BeginTrans();
                try
                {
                    var jsResult = _engine.Invoke(fn, JsValue.Undefined, Array.Empty<JsValue>());
                    if (started) _db.Commit();
                    return jsResult.IsUndefined() || jsResult.IsNull()
                        ? null
                        : jsResult.ToObject();
                }
                catch
                {
                    if (started)
                    {
                        try { _db.Rollback(); } catch { }
                    }
                    throw;
                }
            }
        }

        internal bool CollectionExists(string name) => _db.CollectionExists(name);

        internal ILiteCollection<BsonDocument> GetCollection(string name)
            => _db.GetCollection(name, BsonAutoId.Int64);

        internal static void RequireValidIdentifier(string s, string kind)
        {
            if (string.IsNullOrWhiteSpace(s))
                throw new ArgumentException(kind + " must not be empty.");
            if (!IdentRegex.IsMatch(s))
                throw new ArgumentException(
                    "Invalid " + kind + ": '" + s + "'. Only letters, digits and underscores; must not start with a digit.");
        }

        internal static BsonDocument BindParams(object parameters)
        {
            var doc = new BsonDocument();
            if (parameters == null) return doc;

            if (parameters is System.Collections.IList list && !(parameters is string))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var val = ToBsonValue(list[i]);
                    doc["p" + i] = val;
                    doc[i.ToString()] = val;
                }
                return doc;
            }

            if (parameters is IDictionary<string, object> dict)
            {
                foreach (var kv in dict)
                {
                    var key = kv.Key.TrimStart('@');
                    doc[key] = ToBsonValue(kv.Value);
                }
                return doc;
            }

            if (parameters is Jint.Native.Object.ObjectInstance jsObj)
            {
                foreach (var prop in jsObj.GetOwnProperties())
                {
                    var key = prop.Key.ToString().TrimStart('@');
                    doc[key] = ToBsonValue(prop.Value.Value?.ToObject());
                }
                return doc;
            }

            var scalar = ToBsonValue(parameters);
            doc["p0"] = scalar;
            doc["0"] = scalar;
            return doc;
        }

        internal static BsonValue ToBsonValue(object v)
        {
            if (v == null || v == DBNull.Value) return BsonValue.Null;
            if (v is BsonValue bv) return bv;
            if (v is bool b) return new BsonValue(b);
            if (v is string s) return new BsonValue(s);
            if (v is byte[] bytes) return new BsonValue(bytes);
            if (v is DateTime dt) return new BsonValue(dt);
            if (v is Guid g) return new BsonValue(g);
            if (v is sbyte or short or int or long or byte or ushort or uint)
                return new BsonValue(Convert.ToInt64(v));
            if (v is ulong ul)
                return ul <= long.MaxValue ? new BsonValue((long)ul) : new BsonValue(Convert.ToDouble(ul));
            if (v is float or double or decimal)
                return new BsonValue(Convert.ToDouble(v));

            if (v is Jint.Native.JsValue jsv)
            {
                if (jsv.IsNull() || jsv.IsUndefined()) return BsonValue.Null;
                return ToBsonValue(jsv.ToObject());
            }

            if (v is IDictionary<string, object> dict)
                return DictToBsonDocument(dict);

            if (v is Jint.Native.Object.ObjectInstance jsObj)
                return JsObjToBsonDocument(jsObj);

            if (v is System.Collections.IList list)
            {
                var arr = new BsonArray(list.Count);
                foreach (var item in list)
                    arr.Add(ToBsonValue(item));
                return arr;
            }

            return new BsonValue(v.ToString());
        }

        internal static BsonDocument DictToBsonDocument(IDictionary<string, object> dict)
        {
            var doc = new BsonDocument();
            foreach (var kv in dict)
                doc[kv.Key] = ToBsonValue(kv.Value);
            return doc;
        }

        internal static BsonDocument JsObjToBsonDocument(Jint.Native.Object.ObjectInstance jsObj)
        {
            var doc = new BsonDocument();
            foreach (var prop in jsObj.GetOwnProperties())
                doc[prop.Key.ToString()] = ToBsonValue(prop.Value.Value?.ToObject());
            return doc;
        }

        internal static object BsonToClr(BsonValue val)
        {
            if (val == null || val.IsNull) return null;
            switch (val.Type)
            {
                case BsonType.Boolean: return val.AsBoolean;
                case BsonType.Int32: return (long)val.AsInt32;
                case BsonType.Int64: return val.AsInt64;
                case BsonType.Double: return val.AsDouble;
                case BsonType.Decimal: return (double)val.AsDecimal;
                case BsonType.String: return val.AsString;
                case BsonType.Binary: return val.AsBinary;
                case BsonType.DateTime: return val.AsDateTime;
                case BsonType.ObjectId: return val.AsObjectId.ToString();
                case BsonType.Guid: return val.AsGuid.ToString();
                case BsonType.Document: return DocToJsObject(val.AsDocument);
                case BsonType.Array:
                    var arr = val.AsArray;
                    var result = new object[arr.Count];
                    for (int i = 0; i < arr.Count; i++)
                        result[i] = BsonToClr(arr[i]);
                    return result;
                default:
                    return val.RawValue;
            }
        }

        internal static ExpandoObject DocToJsObject(BsonDocument doc, IReadOnlyCollection<string> selectCols = null)
        {
            var exp = new ExpandoObject();
            var expDict = (IDictionary<string, object>)exp;
            if (doc == null) return exp;

            if (selectCols != null && selectCols.Count > 0)
            {
                foreach (var col in selectCols)
                {
                    expDict[col] = doc.TryGetValue(col, out var v) ? BsonToClr(v) : null;
                }
                return exp;
            }

            foreach (var kv in doc)
                expDict[kv.Key] = BsonToClr(kv.Value);
            return exp;
        }

        internal static object[] DocsToJsArray(IEnumerable<BsonDocument> docs, IReadOnlyCollection<string> selectCols = null)
        {
            var list = new List<object>();
            foreach (var doc in docs)
                list.Add(DocToJsObject(doc, selectCols));
            return list.ToArray();
        }

        private static bool IsLegacySqliteNoOp(string sql)
        {
            var trimmed = sql.TrimStart();
            return trimmed.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("ALTER TABLE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase);
        }

        private static string RewritePositionalPlaceholders(string sql)
        {
            if (sql.IndexOf('?') < 0) return sql;

            var sb = new StringBuilder(sql.Length + 8);
            int idx = 0;
            bool inSingleQuote = false;
            bool inDoubleQuote = false;

            for (int i = 0; i < sql.Length; i++)
            {
                char c = sql[i];
                if (c == '\'' && !inDoubleQuote)
                {
                    sb.Append(c);
                    if (inSingleQuote && i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        sb.Append(sql[++i]);
                    }
                    else
                    {
                        inSingleQuote = !inSingleQuote;
                    }
                    continue;
                }

                if (c == '"' && !inSingleQuote)
                {
                    inDoubleQuote = !inDoubleQuote;
                    sb.Append(c);
                    continue;
                }

                if (c == '?' && !inSingleQuote && !inDoubleQuote)
                {
                    sb.Append("@p").Append(idx++);
                    continue;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

        private static string SanitizeModId(string modId)
        {
            if (string.IsNullOrEmpty(modId)) return "unknown";
            var sb = new StringBuilder(modId.Length);
            foreach (var c in modId)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return sb.ToString();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LiteDbPool.Release(_dbPath);
        }
    }

    public sealed class DbTable
    {
        private readonly DbSurface _db;
        private readonly string _name;

        internal DbTable(DbSurface db, string name) { _db = db; _name = name; }

        public string Name => _name;

        /// <summary>Insert one document. Auto-creates the collection on first call.</summary>
        public object Insert(object row)
        {
            var dict = ToDict(row);
            if (dict.Count == 0)
                throw new ArgumentException("Row has no fields.");

            var doc = DbSurface.DictToBsonDocument(dict);
            var col = _db.GetCollection(_name);
            var id = col.Insert(doc);
            long lastId = id != null && id.IsNumber ? id.AsInt64 : 0L;
            return new { rowsAffected = 1, lastInsertId = lastId };
        }

        /// <summary>
        /// Insert-or-replace. <c>options.on</c> is an array of field names
        /// that identify a document; when a matching document exists,
        /// non-conflict fields are updated.
        /// </summary>
        public object Upsert(object row, object options = null)
        {
            var dict = ToDict(row);
            if (dict.Count == 0) throw new ArgumentException("Row has no fields.");

            var col = _db.GetCollection(_name);
            var conflictCols = ExtractConflictCols(options);

            if (conflictCols.Count == 0)
            {
                var doc = DbSurface.DictToBsonDocument(dict);
                bool inserted = col.Upsert(doc);
                var id = doc.TryGetValue("_id", out var idVal) && idVal.IsNumber ? idVal.AsInt64 : 0L;
                return new { rowsAffected = 1, lastInsertId = id, inserted };
            }

            lock (_db.TxLock)
            {
                if (conflictCols.Count == 1)
                    col.EnsureIndex(conflictCols[0], unique: true);

                var matchFilter = new Dictionary<string, object>(conflictCols.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var c in conflictCols)
                {
                    dict.TryGetValue(c, out var val);
                    matchFilter[c] = val;
                }

                var expr = BuildWhereExpression(matchFilter);
                var existing = expr != null ? col.FindOne(expr) : null;

                if (existing != null)
                {
                    foreach (var kv in dict)
                    {
                        if (string.Equals(kv.Key, "_id", StringComparison.OrdinalIgnoreCase)) continue;
                        existing[kv.Key] = DbSurface.ToBsonValue(kv.Value);
                    }
                    col.Update(existing);
                    long existingId = existing.TryGetValue("_id", out var idVal) && idVal.IsNumber ? idVal.AsInt64 : 0L;
                    return new { rowsAffected = 1, lastInsertId = existingId };
                }

                var newDoc = DbSurface.DictToBsonDocument(dict);
                var newId = col.Insert(newDoc);
                long insertedId = newId != null && newId.IsNumber ? newId.AsInt64 : 0L;
                return new { rowsAffected = 1, lastInsertId = insertedId };
            }
        }

        public object[] Find(object where = null)
        {
            if (!_db.CollectionExists(_name)) return Array.Empty<object>();
            var col = _db.GetCollection(_name);
            var expr = BuildWhereExpression(where);
            var docs = expr != null ? col.Find(expr) : col.FindAll();
            return DbSurface.DocsToJsArray(docs);
        }

        public object FindOne(object where = null)
        {
            if (!_db.CollectionExists(_name)) return null;
            var col = _db.GetCollection(_name);
            var expr = BuildWhereExpression(where);
            var doc = expr != null ? col.FindOne(expr) : col.FindAll().FirstOrDefault();
            return doc != null ? (object)DbSurface.DocToJsObject(doc) : null;
        }

        public object Update(object where, object patch)
        {
            if (!_db.CollectionExists(_name))
                return new { rowsAffected = 0, lastInsertId = 0L };

            var patchDict = ToDict(patch);
            if (patchDict.Count == 0) throw new ArgumentException("Patch has no fields.");

            var col = _db.GetCollection(_name);
            var expr = BuildWhereExpression(where);
            var docs = (expr != null ? col.Find(expr) : col.FindAll()).ToList();
            if (docs.Count == 0)
                return new { rowsAffected = 0, lastInsertId = 0L };

            foreach (var doc in docs)
            {
                foreach (var kv in patchDict)
                {
                    if (string.Equals(kv.Key, "_id", StringComparison.OrdinalIgnoreCase)) continue;
                    doc[kv.Key] = DbSurface.ToBsonValue(kv.Value);
                }
            }

            int updated = col.Update(docs);
            return new { rowsAffected = updated, lastInsertId = 0L };
        }

        public object Delete(object where = null)
        {
            if (!_db.CollectionExists(_name))
                return new { rowsAffected = 0, lastInsertId = 0L };

            var col = _db.GetCollection(_name);
            var expr = BuildWhereExpression(where);
            int deleted = expr != null ? col.DeleteMany(expr) : col.DeleteAll();
            return new { rowsAffected = deleted, lastInsertId = 0L };
        }

        public long Count(object where = null)
        {
            if (!_db.CollectionExists(_name)) return 0;
            var col = _db.GetCollection(_name);
            var expr = BuildWhereExpression(where);
            return expr != null ? col.LongCount(expr) : col.LongCount();
        }

        public object[] All() => Find(null);

        public bool Drop() => _db.DropTable(_name);

        public string[] Columns()
        {
            if (!_db.CollectionExists(_name)) return Array.Empty<string>();
            var col = _db.GetCollection(_name);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var doc in col.FindAll().Take(100))
            {
                foreach (var k in doc.Keys)
                    keys.Add(k);
            }
            return keys.ToArray();
        }

        internal static BsonExpression BuildWhereExpression(object where)
        {
            if (where == null) return null;
            var whereDict = ToDictOrNull(where);
            if (whereDict == null || whereDict.Count == 0) return null;

            var clauses = new List<string>();
            var paramDoc = new BsonDocument();
            int paramCounter = 0;

            foreach (var kv in whereDict)
            {
                var col = kv.Key;
                if (!Regex.IsMatch(col, "^[A-Za-z_][A-Za-z0-9_]*$"))
                    throw new ArgumentException("Invalid column name in where: '" + col + "'");

                var fieldRef = "$." + col;

                var opMap = ToDictOrNull(kv.Value);
                if (opMap != null && opMap.Count > 0 && LooksLikeOpMap(opMap))
                {
                    foreach (var op in opMap)
                    {
                        string opKey = op.Key.ToLowerInvariant();
                        switch (opKey)
                        {
                            case "eq":
                                clauses.Add($"{fieldRef} = @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "ne":
                                clauses.Add($"{fieldRef} != @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "gt":
                                clauses.Add($"{fieldRef} > @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "gte":
                                clauses.Add($"{fieldRef} >= @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "lt":
                                clauses.Add($"{fieldRef} < @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "lte":
                                clauses.Add($"{fieldRef} <= @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "like":
                                clauses.Add($"{fieldRef} LIKE @w{paramCounter}");
                                paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(op.Value);
                                paramCounter++;
                                break;
                            case "in":
                                {
                                    var list = op.Value as System.Collections.IList;
                                    if (list == null || list.Count == 0)
                                    {
                                        clauses.Add("false");
                                        break;
                                    }
                                    var arr = new BsonArray(list.Count);
                                    foreach (var v in list)
                                        arr.Add(DbSurface.ToBsonValue(v));
                                    clauses.Add($"{fieldRef} IN @w{paramCounter}");
                                    paramDoc[$"w{paramCounter}"] = arr;
                                    paramCounter++;
                                    break;
                                }
                            case "between":
                                {
                                    var list = op.Value as System.Collections.IList;
                                    if (list == null || list.Count != 2)
                                        throw new ArgumentException("'between' expects a 2-element array.");
                                    clauses.Add($"{fieldRef} BETWEEN @w{paramCounter} AND @w{paramCounter + 1}");
                                    paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(list[0]);
                                    paramDoc[$"w{paramCounter + 1}"] = DbSurface.ToBsonValue(list[1]);
                                    paramCounter += 2;
                                    break;
                                }
                            case "isnull":
                                if (op.Value is bool bv && bv)
                                    clauses.Add($"{fieldRef} = null");
                                else
                                    clauses.Add($"{fieldRef} != null");
                                break;
                            case "notnull":
                                clauses.Add($"{fieldRef} != null");
                                break;
                            default:
                                throw new ArgumentException(
                                    "Unknown operator '" + op.Key + "' in where clause for column '" + col + "'");
                        }
                    }
                    continue;
                }

                if (kv.Value == null)
                {
                    clauses.Add($"{fieldRef} = null");
                }
                else
                {
                    clauses.Add($"{fieldRef} = @w{paramCounter}");
                    paramDoc[$"w{paramCounter}"] = DbSurface.ToBsonValue(kv.Value);
                    paramCounter++;
                }
            }

            if (clauses.Count == 0) return null;
            return BsonExpression.Create(string.Join(" AND ", clauses), paramDoc);
        }

        private static bool LooksLikeOpMap(IDictionary<string, object> d)
        {
            foreach (var k in d.Keys)
            {
                var lk = k.ToLowerInvariant();
                if (lk != "eq" && lk != "ne" && lk != "gt" && lk != "gte"
                    && lk != "lt" && lk != "lte" && lk != "like"
                    && lk != "in" && lk != "between"
                    && lk != "isnull" && lk != "notnull")
                    return false;
            }
            return true;
        }

        private static List<string> ExtractConflictCols(object options)
        {
            var result = new List<string>();
            if (options == null) return result;
            var dict = ToDictOrNull(options);
            if (dict == null) return result;
            if (!dict.TryGetValue("on", out var onVal) || onVal == null) return result;
            if (onVal is System.Collections.IList list)
            {
                foreach (var item in list)
                    if (item != null) result.Add(item.ToString());
            }
            else
            {
                result.Add(onVal.ToString());
            }
            foreach (var c in result)
                if (!Regex.IsMatch(c, "^[A-Za-z_][A-Za-z0-9_]*$"))
                    throw new ArgumentException("Invalid conflict column: '" + c + "'");
            return result;
        }

        private static Dictionary<string, object> ToDict(object row)
        {
            var d = ToDictOrNull(row);
            if (d == null) throw new ArgumentException("Expected an object, got " + (row?.GetType().Name ?? "null"));
            return d;
        }

        internal static Dictionary<string, object> ToDictOrNull(object row)
        {
            if (row == null) return null;
            if (row is IDictionary<string, object> dict)
                return new Dictionary<string, object>(dict, StringComparer.OrdinalIgnoreCase);

            if (row is Jint.Native.Object.ObjectInstance jsObj)
            {
                var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in jsObj.GetOwnProperties())
                    result[prop.Key.ToString()] = prop.Value.Value?.ToObject();
                return result;
            }

            return null;
        }
    }

    public sealed class DbQuery
    {
        private readonly DbSurface _db;
        private readonly DbTable _table;
        private object _where;
        private string _orderCol;
        private string _orderDir = "asc";
        private int? _limit;
        private List<string> _selectCols;

        internal DbQuery(DbSurface db, string tableName)
        {
            _db = db;
            _table = new DbTable(db, tableName);
        }

        public DbQuery Where(object where) { _where = where; return this; }

        public DbQuery OrderBy(string column, string direction = "asc")
        {
            if (!Regex.IsMatch(column ?? "", "^[A-Za-z_][A-Za-z0-9_]*$"))
                throw new ArgumentException("Invalid orderBy column: '" + column + "'");
            _orderCol = column;
            _orderDir = direction;
            return this;
        }

        public DbQuery Limit(int n) { _limit = n; return this; }

        public DbQuery Select(object columns)
        {
            if (columns is string s)
            {
                if (s == "*") { _selectCols = null; return this; }
                if (!Regex.IsMatch(s, "^[A-Za-z_][A-Za-z0-9_]*$"))
                    throw new ArgumentException("Invalid select column: '" + s + "'");
                _selectCols = new List<string> { s };
                return this;
            }
            if (columns is System.Collections.IList list)
            {
                var parts = new List<string>();
                foreach (var c in list)
                {
                    var cs = c?.ToString();
                    if (!Regex.IsMatch(cs ?? "", "^[A-Za-z_][A-Za-z0-9_]*$"))
                        throw new ArgumentException("Invalid select column: '" + cs + "'");
                    parts.Add(cs);
                }
                _selectCols = parts;
                return this;
            }
            throw new ArgumentException("select() expects a column name string or array of names.");
        }

        public object[] Run()
        {
            if (!_db.CollectionExists(_table.Name)) return Array.Empty<object>();

            var col = _db.GetCollection(_table.Name);
            var q = col.Query();

            var expr = DbTable.BuildWhereExpression(_where);
            if (expr != null)
                q = q.Where(expr);

            if (!string.IsNullOrEmpty(_orderCol))
            {
                var orderExpr = "$." + _orderCol;
                q = string.Equals(_orderDir, "desc", StringComparison.OrdinalIgnoreCase)
                    ? q.OrderByDescending(orderExpr)
                    : q.OrderBy(orderExpr);
            }

            var docs = _limit.HasValue ? q.Limit(_limit.Value).ToList() : q.ToList();
            return DbSurface.DocsToJsArray(docs, _selectCols);
        }

        public object First()
        {
            _limit = 1;
            var rows = Run();
            return rows.Length > 0 ? rows[0] : null;
        }

        public long Count() => _table.Count(_where);
    }
}
