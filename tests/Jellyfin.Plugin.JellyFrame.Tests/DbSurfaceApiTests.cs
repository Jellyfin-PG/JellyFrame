using System;
using System.IO;
using Jint;
using Jellyfin.Plugin.JellyFrame.Runtime;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyFrame.Tests
{
    public sealed class DbSurfaceApiTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly IApplicationPaths _paths;

        public DbSurfaceApiTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "jf-db-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _paths = new TestApplicationPaths(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private (Engine Engine, DbSurface Db) CreateJsDb(string modId = "test-mod", bool isShared = false)
        {
            var db = new DbSurface(modId, _paths, NullLogger.Instance, isShared);
            var engine = new Engine(o => o.Strict());
            db.SetEngine(engine);
            var perms = new PermissionSurface(modId, new[] { PermissionSurface.Db, PermissionSurface.DbShared });
            object gated = isShared ? new GatedSharedDbSurface(db, perms) : new GatedDbSurface(db, perms);
            engine.SetValue("db", gated);
            engine.Execute("var jf = { db: db };");
            return (engine, db);
        }

        [Fact]
        public void Table_Crud_And_Operators_Work_Via_Jint()
        {
            var (engine, db) = CreateJsDb();
            using (db)
            {
                engine.Execute(@"
                    var t = jf.db.table('ratings');
                    var r1 = t.insert({ itemId: 'm1', rating: 8.5, tag: 'sci-fi', active: true });
                    var r2 = t.insert({ itemId: 'm2', rating: 6.0, tag: 'drama', active: false });
                    var r3 = t.insert({ itemId: 'm3', rating: 9.2, tag: 'sci-fi-action', notes: null });
                    if (r1.rowsAffected !== 1 || r1.lastInsertId <= 0) throw new Error('bad insert result');
                ");

                Assert.True(db.HasTable("ratings"));
                Assert.Contains("ratings", db.Tables());

                var countAll = engine.Evaluate("jf.db.table('ratings').count()").AsNumber();
                Assert.Equal(3, countAll);

                var gtCount = engine.Evaluate("jf.db.table('ratings').find({ rating: { gt: 7 } }).length").AsNumber();
                Assert.Equal(2, gtCount);

                var betweenCount = engine.Evaluate("jf.db.table('ratings').find({ rating: { between: [6, 9] } }).length").AsNumber();
                Assert.Equal(2, betweenCount);

                var inCount = engine.Evaluate("jf.db.table('ratings').find({ itemId: { in: ['m1', 'm3'] } }).length").AsNumber();
                Assert.Equal(2, inCount);

                var likeCount = engine.Evaluate("jf.db.table('ratings').find({ tag: { like: 'sci-fi%' } }).length").AsNumber();
                Assert.Equal(2, likeCount);

                var nullCount = engine.Evaluate("jf.db.table('ratings').find({ notes: { isnull: true } }).length").AsNumber();
                Assert.Equal(3, nullCount);

                engine.Execute(@"
                    var upd = jf.db.table('ratings').update({ itemId: 'm2' }, { rating: 7.5 });
                    if (upd.rowsAffected !== 1) throw new Error('expected 1 updated row');
                ");
                Assert.Equal(7.5, engine.Evaluate("jf.db.table('ratings').findOne({ itemId: 'm2' }).rating").AsNumber());

                engine.Execute(@"
                    var del = jf.db.table('ratings').delete({ itemId: 'm2' });
                    if (del.rowsAffected !== 1) throw new Error('expected 1 deleted row');
                ");
                Assert.Equal(2, engine.Evaluate("jf.db.table('ratings').count()").AsNumber());
            }
        }

        [Fact]
        public void Table_Upsert_With_Conflict_Columns_Updates_Existing_Row()
        {
            var (engine, db) = CreateJsDb();
            using (db)
            {
                engine.Execute(@"
                    var t = jf.db.table('prefs');
                    t.upsert({ userId: 'u1', key: 'theme', val: 'light' }, { on: ['userId', 'key'] });
                    t.upsert({ userId: 'u1', key: 'theme', val: 'dark' }, { on: ['userId', 'key'] });
                ");

                Assert.Equal(1, engine.Evaluate("jf.db.table('prefs').count()").AsNumber());
                Assert.Equal("dark", engine.Evaluate("jf.db.table('prefs').findOne({ userId: 'u1' }).val").AsString());
            }
        }

        [Fact]
        public void Query_Builder_Supports_Where_Order_Limit_Select_First_Count()
        {
            var (engine, db) = CreateJsDb();
            using (db)
            {
                engine.Execute(@"
                    var t = jf.db.table('scores');
                    t.insert({ name: 'a', score: 10, extra: 'x' });
                    t.insert({ name: 'b', score: 30, extra: 'y' });
                    t.insert({ name: 'c', score: 20, extra: 'z' });

                    var top2 = jf.db.query('scores')
                        .where({ score: { gte: 15 } })
                        .orderBy('score', 'desc')
                        .limit(2)
                        .select(['name', 'score'])
                        .run();

                    if (top2.length !== 2) throw new Error('expected 2 rows');
                    if (top2[0].name !== 'b' || top2[1].name !== 'c') throw new Error('bad order');
                    if ('extra' in top2[0]) throw new Error('select projection failed');

                    var first = jf.db.query('scores').orderBy('score', 'asc').first();
                    if (first.name !== 'a') throw new Error('first() failed');

                    var cnt = jf.db.query('scores').where({ score: { gt: 15 } }).count();
                    if (cnt !== 2) throw new Error('count() failed');
                ");
            }
        }

        [Fact]
        public void Migrate_And_Transaction_Commit_And_Rollback_Work()
        {
            var (engine, db) = CreateJsDb();
            using (db)
            {
                engine.Execute(@"
                    var v = jf.db.migrate([
                        { version: 1, up: function() { jf.db.table('items').insert({ id: 1, name: 'init' }); } },
                        { version: 2, up: function() { jf.db.table('items').insert({ id: 2, name: 'v2' }); } }
                    ]);
                    if (v !== 2) throw new Error('expected version 2, got ' + v);

                    var vAgain = jf.db.migrate([
                        { version: 1, up: function() { throw new Error('should not re-run v1'); } },
                        { version: 2, up: function() { throw new Error('should not re-run v2'); } }
                    ]);
                    if (vAgain !== 2) throw new Error('expected version 2 on re-run');

                    var txVal = jf.db.transaction(function() {
                        jf.db.table('items').insert({ id: 3, name: 'tx-ok' });
                        return 'done';
                    });
                    if (txVal !== 'done') throw new Error('transaction return value lost');

                    try {
                        jf.db.transaction(function() {
                            jf.db.table('items').insert({ id: 4, name: 'tx-fail' });
                            throw new Error('boom');
                        });
                    } catch (e) { }
                ");

                Assert.Equal(3, engine.Evaluate("jf.db.table('items').count()").AsNumber());
            }
        }

        [Fact]
        public void Raw_Sql_Backwards_Compat_Supports_NoOps_Positional_Params_And_SqliteMaster()
        {
            var (engine, db) = CreateJsDb();
            using (db)
            {
                engine.Execute(@"
                    jf.db.exec('CREATE TABLE IF NOT EXISTS legacy_tbl (id INTEGER, name TEXT)', []);
                    jf.db.exec('PRAGMA journal_mode=WAL;', []);
                    jf.db.table('legacy_tbl').insert({ id: 1, name: 'alpha' });
                    jf.db.table('legacy_tbl').insert({ id: 2, name: 'beta' });

                    var found = jf.db.queryRaw('SELECT $ FROM legacy_tbl WHERE id = ?', [2]);
                    if (found.length !== 1 || found[0].name !== 'beta')
                        throw new Error('positional ? queryRaw failed');

                    var tables = jf.db.queryRaw(""SELECT name FROM sqlite_master WHERE type='table'"");
                    if (tables.length < 1) throw new Error('sqlite_master compat failed');
                ");
            }
        }

        [Fact]
        public void Shared_Database_Allows_Concurrent_Mod_Instances_Without_File_Lock_Errors()
        {
            var (engineA, dbA) = CreateJsDb("mod-a", isShared: true);
            var (engineB, dbB) = CreateJsDb("mod-b", isShared: true);
            using (dbA)
            using (dbB)
            {
                engineA.Execute("jf.db.table('shared_events').insert({ from: 'a', val: 1 });");
                engineB.Execute("jf.db.table('shared_events').insert({ from: 'b', val: 2 });");

                Assert.Equal(2, engineA.Evaluate("jf.db.table('shared_events').count()").AsNumber());
                Assert.Equal(2, engineB.Evaluate("jf.db.table('shared_events').count()").AsNumber());
            }
        }

        [Fact]
        public void GatedDbSurface_Enforces_Permissions()
        {
            using var db = new DbSurface("unprivileged", _paths, NullLogger.Instance);
            var noPerms = new PermissionSurface("unprivileged", Array.Empty<string>());
            var gated = new GatedDbSurface(db, noPerms);

            Assert.Throws<UnauthorizedAccessException>(() => gated.Table("anything"));
            Assert.Throws<UnauthorizedAccessException>(() => gated.Tables());
            Assert.Throws<UnauthorizedAccessException>(() => gated.Query("anything"));
            Assert.Throws<UnauthorizedAccessException>(() => gated.Exec("SELECT 1"));
        }

        private sealed class TestApplicationPaths : IApplicationPaths
        {
            public TestApplicationPaths(string root)
            {
                DataPath = root;
                ProgramDataPath = root;
                WebPath = root;
                ProgramSystemPath = root;
                ImageCachePath = root;
                PluginsPath = root;
                PluginConfigurationsPath = root;
                LogDirectoryPath = root;
                ConfigurationDirectoryPath = root;
                SystemConfigurationFilePath = Path.Combine(root, "system.xml");
                CachePath = root;
                TempDirectory = root;
                VirtualDataPath = root;
                TrickplayPath = root;
                BackupPath = root;
            }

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
