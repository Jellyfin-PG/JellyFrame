using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using LiteDB;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFrame.Runtime
{
    /// <summary>
    /// Reference-counted pool of <see cref="LiteDatabase"/> instances keyed by
    /// normalized file path. Ensures multiple mods sharing <c>jellyframe_shared.litedb</c>
    /// (or overlapping hot-reloads on <c>mod.litedb</c>) share a single Direct-mode
    /// <see cref="LiteDatabase"/> handle without file-lock collisions.
    /// </summary>
    internal static class LiteDbPool
    {
        private sealed class PoolEntry
        {
            public LiteDatabase Db;
            public readonly object TxLock = new();
            public int RefCount;
        }

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static readonly Dictionary<string, PoolEntry> _entries = new(PathComparer);
        private static readonly object _poolLock = new();

        public static (LiteDatabase Db, object TxLock) Acquire(
            string liteDbPath,
            string legacySqlitePath,
            ILogger logger)
        {
            var fullPath = Path.GetFullPath(liteDbPath);

            lock (_poolLock)
            {
                if (_entries.TryGetValue(fullPath, out var existing))
                {
                    existing.RefCount++;
                    return (existing.Db, existing.TxLock);
                }

                if (!File.Exists(fullPath) && !string.IsNullOrEmpty(legacySqlitePath) && File.Exists(legacySqlitePath))
                {
                    SqliteToLiteDbMigrator.TryMigrate(legacySqlitePath, fullPath, logger);
                }

                var connStr = new ConnectionString
                {
                    Filename = fullPath,
                    Connection = ConnectionType.Direct
                };

                var db = new LiteDatabase(connStr) { UtcDate = true };
                var entry = new PoolEntry { Db = db, RefCount = 1 };
                _entries[fullPath] = entry;
                return (entry.Db, entry.TxLock);
            }
        }

        public static void Release(string liteDbPath)
        {
            var fullPath = Path.GetFullPath(liteDbPath);

            lock (_poolLock)
            {
                if (!_entries.TryGetValue(fullPath, out var entry))
                    return;

                entry.RefCount--;
                if (entry.RefCount <= 0)
                {
                    _entries.Remove(fullPath);
                    try { entry.Db.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Migrates legacy SQLite <c>mod.db</c> / <c>jellyframe_shared.db</c> files to
    /// LiteDB (<c>.litedb</c>) using Jellyfin's already-loaded
    /// <c>Microsoft.Data.Sqlite</c> assembly via <see cref="AssemblyLoadContext.Default"/>
    /// so JellyFrame ships zero SQLite dependencies.
    /// </summary>
    internal static class SqliteToLiteDbMigrator
    {
        public static bool TryMigrate(string sqlitePath, string liteDbPath, ILogger logger)
        {
            var connType = ResolveHostSqliteConnectionType();
            if (connType == null)
            {
                logger?.LogWarning(
                    "[JellyFrame] Legacy SQLite database '{SqlitePath}' found, but host Microsoft.Data.Sqlite is unavailable; skipping automatic migration.",
                    sqlitePath);
                return false;
            }

            logger?.LogInformation(
                "[JellyFrame] Migrating legacy SQLite database '{SqlitePath}' -> '{LiteDbPath}'",
                sqlitePath, liteDbPath);

            try
            {
                using var conn = (DbConnection)Activator.CreateInstance(
                    connType,
                    $"Data Source={sqlitePath};Mode=ReadOnly");

                if (conn == null)
                    return false;

                conn.Open();

                var tables = ReadTableNames(conn);
                var tempLiteDbPath = liteDbPath + ".migrating";
                DeleteIfExists(tempLiteDbPath);

                using (var liteDb = new LiteDatabase(new ConnectionString
                {
                    Filename = tempLiteDbPath,
                    Connection = ConnectionType.Direct
                }) { UtcDate = true })
                {
                    foreach (var table in tables)
                    {
                        if (string.Equals(table, "__jf_migrations", StringComparison.OrdinalIgnoreCase))
                        {
                            MigrateSchemaVersion(conn, liteDb);
                            continue;
                        }

                        var col = liteDb.GetCollection(table, BsonAutoId.Int64);
                        MigrateTableRows(conn, table, col);
                        MigrateSingleColumnUniqueIndexes(conn, table, col);
                    }
                }

                if (File.Exists(tempLiteDbPath))
                    File.Move(tempLiteDbPath, liteDbPath, overwrite: true);

                conn.Close();
                ArchiveLegacyFile(sqlitePath, logger);

                logger?.LogInformation(
                    "[JellyFrame] Successfully migrated {Count} table(s) from '{SqlitePath}' to LiteDB.",
                    tables.Count, sqlitePath);
                return true;
            }
            catch (Exception ex)
            {
                logger?.LogError(
                    ex,
                    "[JellyFrame] Failed migrating '{SqlitePath}' to LiteDB; leaving original SQLite file intact.",
                    sqlitePath);
                DeleteIfExists(liteDbPath + ".migrating");
                DeleteIfExists(liteDbPath);
                return false;
            }
        }

        private static Type ResolveHostSqliteConnectionType()
        {
            var asm = AssemblyLoadContext.Default.Assemblies
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase))
                ?? AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase));

            if (asm == null)
            {
                try
                {
                    asm = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("Microsoft.Data.Sqlite"));
                }
                catch
                {
                    return null;
                }
            }

            return asm?.GetType("Microsoft.Data.Sqlite.SqliteConnection");
        }

        private static List<string> ReadTableNames(DbConnection conn)
        {
            var result = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    result.Add(reader.GetString(0));
            }
            return result;
        }

        private static void MigrateSchemaVersion(DbConnection conn, LiteDatabase liteDb)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT version FROM __jf_migrations LIMIT 1";
            var val = cmd.ExecuteScalar();
            if (val == null || val == DBNull.Value) return;

            var version = Convert.ToInt32(val);
            var col = liteDb.GetCollection("__jf_migrations");
            col.Upsert(new BsonDocument
            {
                ["_id"] = "schema",
                ["version"] = version
            });
        }

        private static void MigrateTableRows(DbConnection conn, string table, ILiteCollection<BsonDocument> col)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"";
            using var reader = cmd.ExecuteReader();

            var batch = new List<BsonDocument>(500);
            while (reader.Read())
            {
                var doc = new BsonDocument();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    var name = reader.GetName(i);
                    var val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    doc[name] = ToBsonValue(val);
                }

                batch.Add(doc);
                if (batch.Count >= 500)
                {
                    col.InsertBulk(batch);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
                col.InsertBulk(batch);
        }

        private static void MigrateSingleColumnUniqueIndexes(DbConnection conn, string table, ILiteCollection<BsonDocument> col)
        {
            try
            {
                var uniqueIndexNames = new List<string>();
                using (var idxCmd = conn.CreateCommand())
                {
                    idxCmd.CommandText = "PRAGMA index_list(\"" + table.Replace("\"", "\"\"") + "\")";
                    using var idxReader = idxCmd.ExecuteReader();
                    while (idxReader.Read())
                    {
                        var isUnique = idxReader.FieldCount > 2 && Convert.ToInt32(idxReader.GetValue(2)) == 1;
                        var idxName = idxReader.GetString(1);
                        if (isUnique && !idxName.StartsWith("sqlite_autoindex_", StringComparison.OrdinalIgnoreCase))
                            uniqueIndexNames.Add(idxName);
                    }
                }

                foreach (var idxName in uniqueIndexNames)
                {
                    var cols = new List<string>();
                    using var infoCmd = conn.CreateCommand();
                    infoCmd.CommandText = "PRAGMA index_info(\"" + idxName.Replace("\"", "\"\"") + "\")";
                    using var infoReader = infoCmd.ExecuteReader();
                    while (infoReader.Read())
                    {
                        if (infoReader.FieldCount > 2 && !infoReader.IsDBNull(2))
                            cols.Add(infoReader.GetString(2));
                    }

                    if (cols.Count == 1)
                        col.EnsureIndex(cols[0], unique: true);
                }
            }
            catch
            {
                // Best-effort index migration; row data is already safely copied.
            }
        }

        private static BsonValue ToBsonValue(object val)
        {
            if (val == null || val == DBNull.Value) return BsonValue.Null;
            if (val is bool b) return new BsonValue(b);
            if (val is sbyte or short or int or long or byte or ushort or uint)
                return new BsonValue(Convert.ToInt64(val));
            if (val is ulong ul)
                return ul <= long.MaxValue ? new BsonValue((long)ul) : new BsonValue(Convert.ToDouble(ul));
            if (val is float or double or decimal)
                return new BsonValue(Convert.ToDouble(val));
            if (val is byte[] bytes)
                return new BsonValue(bytes);
            if (val is DateTime dt)
                return new BsonValue(dt);
            return new BsonValue(val.ToString());
        }

        private static void ArchiveLegacyFile(string sqlitePath, ILogger logger)
        {
            try
            {
                var bakPath = sqlitePath + ".bak";
                if (File.Exists(bakPath))
                    bakPath = sqlitePath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
                File.Move(sqlitePath, bakPath);

                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    var sidecar = sqlitePath + suffix;
                    if (File.Exists(sidecar))
                        File.Move(sidecar, bakPath + suffix);
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "[JellyFrame] Migrated '{SqlitePath}' but could not rename legacy file to .bak", sqlitePath);
            }
        }

        private static void DeleteIfExists(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
