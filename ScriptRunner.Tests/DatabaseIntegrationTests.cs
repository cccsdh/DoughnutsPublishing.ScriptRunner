using DoughnutsPublishing.DnPDB;
using DoughnutsPublishing.H2DB;
using DoughnutsPublishing.H2DB.Server;
using DuckDB.NET.Data;
using FirebirdSql.Data.FirebirdClient;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySql.Data.MySqlClient;
using Npgsql;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Dnp.ScriptRunner.Tests
{
    /// <summary>
    /// Runs the engine against real PostgreSQL, SQL Server, MySQL and Firebird servers. Each provider's tests run only
    /// when its connection string is in the environment (SCRIPTRUNNER_TEST_POSTGRES, SCRIPTRUNNER_TEST_SQLSERVER,
    /// SCRIPTRUNNER_TEST_MYSQL, SCRIPTRUNNER_TEST_FIREBIRD), as in the database-tests workflow; otherwise they are
    /// reported as skipped. DuckDB, H2 and DnPDB need no server, so their tests always run, against temporary files.
    /// The H2 file starts as a copy of the default H2 test database when this machine has one: the file named by
    /// H2DB_TEST_DATABASE, or the one that build/testdb/convert.sh in the DoughnutsPublishing.H2DB repository creates.
    /// Every test uses its own uniquely named tables, so runs never see each other's data.
    /// </summary>
    [TestClass]
    [TestCategory("Database")]
    public sealed class DatabaseIntegrationTests
    {
        private static readonly ConcurrentDictionary<DatabaseProvider, Task> Reachable = new();

        private string _dir = string.Empty;
        private string _id = string.Empty;
        private readonly List<(DatabaseProvider Provider, string Table)> _tables = new();

        [TestInitialize]
        public void Setup()
        {
            _id = Guid.NewGuid().ToString("N")[..10];
            _dir = Path.Combine(Path.GetTempPath(), "sr-dbtests-" + _id);
            Directory.CreateDirectory(_dir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var (provider, table) in _tables)
            {
                try { Exec(provider, provider == DatabaseProvider.Firebird ? $"DROP TABLE {table}" : $"DROP TABLE IF EXISTS {table}"); } catch (DbException) { }
            }
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        // ---- tests ----

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        [DataRow(DatabaseProvider.Firebird)]
        [DataRow(DatabaseProvider.DuckDB)]
        [DataRow(DatabaseProvider.H2)]
        [DataRow(DatabaseProvider.DnPDB)]
        public async Task Journal_AppliesEachScriptOnce(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL)");
            Write("002_seed.sql", $"INSERT INTO {items} (id, name) VALUES (1, 'one')");

            var first = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));
            AssertSucceeded(first);
            Assert.HasCount(2, first.ExecutedFiles);

            Write("003_more.sql", $"INSERT INTO {items} (id, name) VALUES (2, 'two')");
            var second = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));
            AssertSucceeded(second);
            Assert.HasCount(1, second.ExecutedFiles);
            Assert.HasCount(2, second.SkippedFiles);

            Assert.AreEqual(2L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"));
            CollectionAssert.AreEqual(
                new[] { "001_create.sql", "002_seed.sql", "003_more.sql" },
                Rows(provider, $"SELECT ScriptName FROM {journal} ORDER BY ScriptName"));
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        [DataRow(DatabaseProvider.Firebird)]
        [DataRow(DatabaseProvider.DuckDB)]
        [DataRow(DatabaseProvider.H2)]
        [DataRow(DatabaseProvider.DnPDB)]
        public async Task Journal_ChangedScriptStopsTheRun(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)");
            AssertSucceeded(await SqlScriptRunner.RunAsync(Options(provider, cs, journal)));

            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY, extra INT NULL)");
            Write("002_seed.sql", $"INSERT INTO {items} (id) VALUES (1)");
            var result = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));

            Assert.IsFalse(result.Success);
            Assert.IsEmpty(result.ExecutedFiles, "nothing may run after a checksum mismatch");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"));
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        [DataRow(DatabaseProvider.Firebird)]
        [DataRow(DatabaseProvider.DuckDB)]
        [DataRow(DatabaseProvider.H2)]
        [DataRow(DatabaseProvider.DnPDB)]
        public async Task TransactionPerFile_RollsBackFailedFile(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            // The table exists before the run, so only data changes are tested here: those roll back on every provider
            Exec(provider, $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)");
            Write("001_bad.sql", $"INSERT INTO {items} (id) VALUES (1)\nGO\nINSERT INTO {items} (id) VALUES (1)");

            var options = Options(provider, cs, journal);
            options.TransactionPerFile = true;
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            CollectionAssert.Contains(result.RolledBackFiles.Select(Path.GetFileName).ToList(), "001_bad.sql");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"), "the first insert must be rolled back");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {journal}"), "a failed file must not be journaled");
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.Firebird)]
        [DataRow(DatabaseProvider.DuckDB)]
        [DataRow(DatabaseProvider.DnPDB)]
        public async Task TransactionPerFile_RollsBackDdl_WhereSupported(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            Write("001_bad.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)\nGO\nSELECT * FROM {Table(provider, "missing")}");

            var options = Options(provider, cs, journal: null);
            options.TransactionPerFile = true;
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            Assert.Throws<DbException>(() => Scalar(provider, $"SELECT COUNT(*) FROM {items}"),
                "the CREATE TABLE must be rolled back");
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL, "42P01")]
        [DataRow(DatabaseProvider.SqlServer, "208")]
        [DataRow(DatabaseProvider.MySQL, "1146")]
        [DataRow(DatabaseProvider.Firebird, "42000")]
        [DataRow(DatabaseProvider.DuckDB, "Catalog")]
        [DataRow(DatabaseProvider.H2, "42S02")]
        [DataRow(DatabaseProvider.DnPDB, "42P01")]
        public async Task Failure_ReportsProviderErrorCode(DatabaseProvider provider, string expectedCode)
        {
            var cs = await ConnectionFor(provider);
            // H2 has a different code for a missing table when the database has no tables at all
            if (provider == DatabaseProvider.H2) Exec(provider, $"CREATE TABLE {Table(provider, "items")} (id INT)");
            Write("001_bad.sql", $"SELECT * FROM {Table(provider, "missing")}");

            var result = await SqlScriptRunner.RunAsync(Options(provider, cs, journal: null));

            Assert.HasCount(1, result.Failures);
            Assert.AreEqual(expectedCode, result.Failures[0].ErrorCode);
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.SqlServer, StatementSeparator.GoOnly)]
        [DataRow(DatabaseProvider.MySQL, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.Firebird, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.Firebird, StatementSeparator.GoOnly)]
        [DataRow(DatabaseProvider.DuckDB, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.DuckDB, StatementSeparator.GoOnly)]
        [DataRow(DatabaseProvider.H2, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.H2, StatementSeparator.GoOnly)]
        [DataRow(DatabaseProvider.DnPDB, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.DnPDB, StatementSeparator.GoOnly)]
        public async Task SeparatorsAndVariables_Work(DatabaseProvider provider, StatementSeparator separator)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var sep = separator == StatementSeparator.GoOnly ? "\nGO\n" : ";\n";
            Write("001.sql",
                $"CREATE TABLE $(Table) (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL){sep}" +
                $"-- a comment; with a semicolon\n" +
                $"INSERT INTO $(Table) (id, name) VALUES (1, 'a;b'){sep}" +
                $"INSERT INTO $(Table) (id, name) VALUES (2, '$(Name)'){sep}");

            var options = Options(provider, cs, journal: null);
            options.StatementSeparator = separator;
            options.Variables = new Dictionary<string, string> { ["Table"] = items, ["Name"] = "from-var" };
            var result = await SqlScriptRunner.RunAsync(options);

            AssertSucceeded(result);
            Assert.AreEqual(3, result.StatementsSucceeded);
            CollectionAssert.AreEqual(new[] { "a;b", "from-var" }, Rows(provider, $"SELECT name FROM {items} ORDER BY id"));
        }

        [TestMethod]
        public async Task DuckDb_GeneratedScriptRecreatesTheDatabase()
        {
            var source = Path.Combine(_dir, "source.duckdb");
            var target = Path.Combine(_dir, "target.duckdb");
            const string setup = """
                CREATE SCHEMA app;
                CREATE TYPE mood AS ENUM ('ok', 'it''s');
                CREATE TYPE app.point AS STRUCT(x INTEGER, m mood);
                CREATE SEQUENCE ids START 5 INCREMENT 2;
                CREATE TABLE zparent (id INTEGER PRIMARY KEY DEFAULT nextval('ids'), m mood, name VARCHAR UNIQUE CHECK (length(name) > 1));
                CREATE TABLE app.achild (
                    id INTEGER, pid INTEGER, twice INTEGER GENERATED ALWAYS AS (id * 2), "we""ird" DECIMAL(9,2),
                    tags VARCHAR[], s STRUCT(a INTEGER, b VARCHAR), mp MAP(VARCHAR, VARCHAR), p app.point,
                    ts TIMESTAMP, tns TIMESTAMP_NS, d DATE, t TIME, f DOUBLE, big HUGEINT, b BLOB, ok BOOLEAN, u UUID);
                CREATE TABLE achild2 (id INTEGER, pid INTEGER REFERENCES zparent(id));
                CREATE TABLE a_grandchild (id INTEGER, zid INTEGER REFERENCES zparent(id));
                CREATE MACRO add_up(a, b) AS a + b;
                CREATE MACRO a_inc(x) AS add_up(x, 1);
                CREATE MACRO pick(a) AS a, (a, b) AS b;
                CREATE MACRO app.firsts(n) AS TABLE SELECT * FROM range(n) r(i);
                CREATE VIEW v2 AS SELECT add_up(id, 1) AS next, name FROM zparent;
                CREATE VIEW a_v AS SELECT * FROM v2;
                CREATE INDEX ix_mood ON zparent (m);
                INSERT INTO zparent (m, name) VALUES ('it''s', 'O''Hara; x'), (NULL, 'two');
                INSERT INTO app.achild VALUES (1, 5, 12.50, ['a,b', 'x''y', NULL, ''], {'a': 1, 'b': 'it''s "q", }'}, MAP {'k=1': 'v, w'}, {'x': 1, 'm': 'ok'},
                    '2024-02-29 13:14:15.123456', '2024-02-29 13:14:15.123456789', '2024-02-29', '13:14:15.123456', 'nan', 170141183460469231731687303715884105727,
                    from_hex('00FF10'), true, '6f9619ff-8b86-d011-b42d-00c04fc964ff');
                INSERT INTO app.achild (id) VALUES (2);
                INSERT INTO achild2 VALUES (1, 5);
                """;
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.DuckDB, source), setup));

            var script = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.DuckDB, source, includeData: true);
            Assert.DoesNotContain("-- Failed", script);
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.DuckDB, target), script));

            Assert.AreEqual(WithoutTimestamps(script),
                WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.DuckDB, target, includeData: true)));

            // A database file named like one of its schemas makes "app.achild" ambiguous
            var sameName = Path.Combine(_dir, "app.duckdb");
            File.Copy(source, sameName);
            Assert.AreEqual(WithoutTimestamps(script),
                WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.DuckDB, sameName, includeData: true)));

            using var conn = Open(DatabaseProvider.DuckDB, $"Data Source={target}");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                ATTACH '{source}' AS src (READ_ONLY);
                SELECT (SELECT count(*) FROM (SELECT * FROM src.app.achild EXCEPT SELECT * FROM app.achild))
                     + (SELECT count(*) FROM (SELECT * FROM src.zparent EXCEPT SELECT * FROM zparent))
                     + (SELECT 100 * abs(count(*) - 2) FROM app.achild)
                     + (SELECT 1000 * abs(max(next) - 8) FROM a_v)
                     + (SELECT 10000 * abs(pick(1) + pick(1, 2) + count(*) - 6) FROM app.firsts(3))
                """;
            Assert.AreEqual(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        [TestMethod]
        public async Task Firebird_GeneratedScriptRecreatesTheDatabase()
        {
            var cs = await ConnectionFor(DatabaseProvider.Firebird);
            var source = NewFirebirdDatabase(cs, "source");
            var target = NewFirebirdDatabase(cs, "target");
            try
            {
                var setup = """
                    CREATE DOMAIN d_code AS VARCHAR(10) CHARACTER SET UTF8 DEFAULT 'x' NOT NULL CHECK (VALUE <> '')
                    GO
                    CREATE SEQUENCE sq START WITH 10 INCREMENT BY 5
                    GO
                    CREATE EXCEPTION ex_bad 'It''s bad'
                    GO
                    CREATE TABLE zparent (
                        id INTEGER GENERATED ALWAYS AS IDENTITY (START WITH 3) PRIMARY KEY, code d_code, "Mixed Case" NUMERIC(9,2) DEFAULT 1.5 NOT NULL,
                        twice COMPUTED BY ("Mixed Case" * 2), CONSTRAINT uq_code UNIQUE (code), CONSTRAINT ck_pos CHECK ("Mixed Case" > 0))
                    GO
                    CREATE TABLE achild (
                        id INTEGER GENERATED BY DEFAULT AS IDENTITY, pid INTEGER, d DATE, t TIME, ts TIMESTAMP, tz TIMESTAMP WITH TIME ZONE, ok BOOLEAN,
                        big INT128, df DECFLOAT(34), dbl DOUBLE PRECISION, u CHAR(16) CHARACTER SET OCTETS, bin BLOB SUB_TYPE BINARY, txt BLOB SUB_TYPE TEXT,
                        ci VARCHAR(20) CHARACTER SET UTF8 COLLATE UNICODE_CI,
                        CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES zparent (id) ON DELETE CASCADE)
                    GO
                    CREATE TABLE log (msg VARCHAR(100))
                    GO
                    CREATE GLOBAL TEMPORARY TABLE scratch (id INTEGER) ON COMMIT PRESERVE ROWS
                    GO
                    CREATE DESCENDING INDEX ix_ts ON achild (ts)
                    GO
                    CREATE INDEX ix_upper ON zparent COMPUTED BY (UPPER(code))
                    GO
                    CREATE INDEX ix_part ON achild (pid) WHERE pid IS NOT NULL
                    GO
                    CREATE FUNCTION twice_of (n INTEGER = 1) RETURNS INTEGER DETERMINISTIC AS BEGIN RETURN n * 2; END
                    GO
                    CREATE VIEW v_parent (id, dbl) AS SELECT id, twice_of(id) FROM zparent
                    GO
                    CREATE PROCEDURE p_list (minimum INTEGER NOT NULL) RETURNS (id INTEGER, dbl INTEGER) AS
                    DECLARE VARIABLE extra INTEGER;
                    BEGIN
                      extra = 0;
                      FOR SELECT id, dbl FROM v_parent WHERE id >= :minimum INTO :id, :dbl DO SUSPEND;
                    END
                    GO
                    CREATE VIEW v_proc AS SELECT id FROM p_list(0)
                    GO
                    INSERT INTO zparent (code, "Mixed Case") VALUES ('O''Hara', 12.25)
                    GO
                    INSERT INTO achild (pid, d, t, ts, tz, ok, big, df, dbl, u, bin, txt, ci) VALUES (3, '2024-02-29', '13:14:15.1234', '2024-02-29 13:14:15.1234',
                        '2024-02-29 13:14:15.1234 Europe/Paris', TRUE, 170141183460469231731687303715884105727, 1.234567890123456789012345678901234, 0.1,
                        CHAR_TO_UUID('6F9619FF-8B86-D011-B42D-00C04FC964FF'), x'00FF10', 'a;b', 'Abc')
                    GO
                    INSERT INTO achild (pid) VALUES (NULL)
                    GO
                    CREATE TRIGGER tr_child FOR achild AFTER INSERT OR DELETE POSITION 5 AS BEGIN INSERT INTO log VALUES ('changed'); END
                    GO
                    CREATE TRIGGER tr_connect INACTIVE ON CONNECT AS BEGIN END
                    """;
                AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.Firebird, source), setup));

                // Longer than Firebird allows for one string literal
                var longText = string.Concat(Enumerable.Repeat("é'0123456789", 7000));
                var longBytes = Enumerable.Range(0, 70000).Select(i => (byte)(i % 251)).ToArray();
                using (var conn = new FbConnection(source))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE achild SET txt = @t, bin = @b WHERE pid IS NULL";
                    cmd.Parameters.AddWithValue("@t", longText);
                    cmd.Parameters.AddWithValue("@b", longBytes);
                    Assert.AreEqual(1, cmd.ExecuteNonQuery());
                }

                var script = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.Firebird, source, includeData: true);
                Assert.DoesNotContain("-- Failed", script);
                Assert.DoesNotContain("not scripted", script);
                AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.Firebird, target), script));

                // The trigger fires while the target is loaded, so its log table is compared empty
                using var check = new FbConnection(target);
                check.Open();
                object? Value(string sql) { using var cmd = new FbCommand(sql, check); return cmd.ExecuteScalar(); }
                Assert.AreEqual(2L, Convert.ToInt64(Value("SELECT COUNT(*) FROM log")), "the recreated trigger must fire");
                Assert.AreEqual(longText, Value("SELECT txt FROM achild WHERE pid IS NULL"));
                CollectionAssert.AreEqual(longBytes, (byte[])Value("SELECT bin FROM achild WHERE pid IS NULL")!);
                Assert.AreEqual("6F9619FF-8B86-D011-B42D-00C04FC964FF", Value("SELECT UUID_TO_CHAR(u) FROM achild WHERE pid = 3"));
                Assert.AreEqual(6, Value("SELECT dbl FROM p_list(1)"));
                Assert.AreEqual(3, Value("SELECT id FROM v_proc"));
                Value("DELETE FROM log");

                Assert.AreEqual(WithoutTimestamps(script),
                    WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.Firebird, target, includeData: true)));
            }
            finally
            {
                FbConnection.ClearAllPools();
                FbConnection.DropDatabase(source);
                FbConnection.DropDatabase(target);
            }
        }

        [TestMethod]
        public async Task H2_GeneratedScriptRecreatesTheDatabase()
        {
            var source = $"File={Path.Combine(_dir, "source")};User=sa;Password=one;Create=true";
            var target = $"File={Path.Combine(_dir, "target")};User=other;Password=two;Create=true";
            const string setup = """
                CREATE SCHEMA app;
                CREATE DOMAIN app.code AS VARCHAR(10) DEFAULT 'x' CHECK (VALUE <> '');
                CREATE SEQUENCE sq START WITH 10 INCREMENT BY 5;
                CREATE TABLE zparent (id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY, code app.code UNIQUE, "Mixed ""Case" NUMERIC(9,2) DEFAULT 1.5, twice INT GENERATED ALWAYS AS (id * 2), favourite INT);
                CREATE TABLE app.achild (id INT DEFAULT NEXT VALUE FOR public.sq, pid INT REFERENCES public.zparent(id), e ENUM('a', 'it''s'), b BLOB, c CLOB,
                    arr INT ARRAY, ts TIMESTAMP(9) WITH TIME ZONE, iv INTERVAL DAY TO SECOND, u UUID, j JSON, big NUMERIC(40, 1));
                ALTER TABLE zparent ADD UNIQUE (favourite);
                ALTER TABLE app.achild ADD UNIQUE (id);
                ALTER TABLE zparent ADD FOREIGN KEY (favourite) REFERENCES app.achild(id);
                CREATE INDEX ix_code ON zparent (code, favourite DESC);
                CREATE VIEW v_parent AS SELECT id, code FROM zparent;
                CREATE VIEW app.a_v AS SELECT * FROM public.v_parent;
                CREATE ALIAS twice_of AS 'int twiceOf(int x) { return x * 2; }';
                CREATE USER bob PASSWORD 'secret';
                CREATE ROLE reader;
                GRANT SELECT ON zparent TO bob;
                GRANT SELECT ON zparent TO reader;
                INSERT INTO zparent (code) VALUES ('O''H' || CHAR(10) || 'GO' || CHAR(10)), (NULL);
                INSERT INTO app.achild VALUES (1, 1, 'it''s', x'00ff', 'tiny; é€', ARRAY[1, NULL], TIMESTAMP WITH TIME ZONE '2024-02-29 13:14:15.123456789+05:45',
                    INTERVAL '-1 02:03:04.5' DAY TO SECOND, '6f9619ff-8b86-d011-b42d-00c04fc964ff', JSON '{"a":"it''s"}', 123456789012345678901234567890123456789.5);
                INSERT INTO app.achild (pid, b, c) VALUES (2, CAST(REPEAT('q', 20000) AS VARBINARY), REPEAT('é€', 10000));
                UPDATE zparent SET favourite = 1 WHERE id = 1;
                """;
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.H2, source) { StatementSeparator = StatementSeparator.Semicolon }, setup));

            var script = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.H2, source, includeData: true);
            Assert.DoesNotContain("CREATE USER", script);
            Assert.DoesNotContain("BOB", script);
            Assert.Contains("TO \"READER\"", script);
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.H2, target), script));

            Assert.AreEqual(WithoutTimestamps(script),
                WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.H2, target, includeData: true)));

            await using var db = await H2LocalServer.OpenConnectionAsync(target);
            Assert.AreEqual("O'H\nGO\n", await db.QueryScalarAsync("SELECT code FROM app.a_v WHERE id = 1"));
            Assert.AreEqual(string.Concat(Enumerable.Repeat("é€", 10000)), await db.QueryScalarAsync("SELECT c FROM app.achild WHERE pid = 2"));
            Assert.AreEqual(42, await db.QueryScalarAsync("SELECT twice_of(21)"));
            await Assert.ThrowsAsync<H2Exception>(() => db.ExecuteAsync("INSERT INTO app.achild (pid) VALUES (99)"), "foreign keys must be enforced again");
        }

        [TestMethod]
        public async Task H2_RealDatabaseIsRebuiltFromItsScript()
        {
            if (H2DefaultDatabase == null) Assert.Inconclusive("This machine has no default H2 test database.");
            File.Copy(H2DefaultDatabase!, Path.Combine(_dir, "source.mv.db"));
            var source = $"File={Path.Combine(_dir, "source")};User=sa";
            var target = $"File={Path.Combine(_dir, "target")};User=sa;Create=true";
            var script = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.H2, source, includeData: true);
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.H2, target), script));

            // Not AreEqual: a failure would print the whole database
            Assert.IsTrue(WithoutTimestamps(script) == WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.H2, target, includeData: true)),
                "the rebuilt database has a different script");
            await using var original = await H2LocalServer.OpenConnectionAsync(source);
            await using var rebuilt = await H2LocalServer.OpenConnectionAsync(target);
            foreach (var sql in new[] { "SELECT COUNT(*) FROM readerware", "SELECT SUM(CAST(OCTET_LENGTH(image_data) AS BIGINT)) FROM full_images", "SELECT SUM(list_price) FROM readerware" })
                Assert.AreEqual(await original.QueryScalarAsync(sql), await rebuilt.QueryScalarAsync(sql), sql);
        }

        [TestMethod]
        [DataRow("CLOB")]
        [DataRow("JSON")]
        public async Task H2_WorkflowUpsertInsertsThenUpdates(string jsonType)
        {
            var cs = await ConnectionFor(DatabaseProvider.H2);
            Exec(DatabaseProvider.H2, "DROP TABLE IF EXISTS Workflows");
            Exec(DatabaseProvider.H2, $"CREATE TABLE Workflows (Name VARCHAR(50), JsonDefinition {jsonType}, IsProduction INT, IsActive INT, IsValid INT, CreatedAt TIMESTAMP, UpdatedAt TIMESTAMP, Version INT)");
            foreach (var version in new[] { 1, 2 })
            {
                Write("wf.json", $"{{ \"v\": {version} }}");
                Write("001.sql", $"INSERT INTO Workflows (Name, JsonDefinition, IsProduction, IsActive, IsValid, CreatedAt, UpdatedAt, Version) VALUES ('w', <DnPJson>wf.json</DnPJson>, 0, 1, 1, NOW(), NOW(), {version})");
                var options = Options(DatabaseProvider.H2, cs, journal: null);
                options.EnableWorkflowUpsert = true;
                AssertSucceeded(await SqlScriptRunner.RunAsync(options));
                CollectionAssert.AreEqual(new[] { $"{{\"v\":{version}}}" }, Rows(DatabaseProvider.H2, $"SELECT JsonDefinition FROM Workflows WHERE Version = {version}"));
            }
            Assert.AreEqual(1L, Scalar(DatabaseProvider.H2, "SELECT COUNT(*) FROM Workflows"));
        }

        [TestMethod]
        public async Task H2_StopsStatementsOnTimeoutAndCancellation()
        {
            const string endless = "SELECT COUNT(*) FROM SYSTEM_RANGE(1, 100000000) a, SYSTEM_RANGE(1, 100000) b WHERE a.x + b.x = 7";
            var options = Options(DatabaseProvider.H2, await ConnectionFor(DatabaseProvider.H2), journal: null);
            options.CommandTimeout = 1;
            var result = await SqlScriptRunner.RunSqlAsync(options, endless);
            Assert.HasCount(1, result.Failures);
            Assert.IsInstanceOfType<TimeoutException>(result.Failures[0].Exception);

            options.CommandTimeout = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<OperationCanceledException>(() => SqlScriptRunner.RunSqlAsync(options, endless, cts.Token));
        }

        [TestMethod]
        public async Task Firebird_IgnoresBatchesWithOnlyComments()
        {
            var cs = await ConnectionFor(DatabaseProvider.Firebird);
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.Firebird, cs), "SELECT 1 FROM RDB$DATABASE;\nGO\n-- the end\n"));
        }

        [TestMethod]
        public async Task DnpDb_GeneratedScriptRecreatesTheDatabase()
        {
            var source = $"File={Path.Combine(_dir, "source.db")};Close Delay=0";
            var target = $"File={Path.Combine(_dir, "target.db")};Close Delay=0";
            const string setup = """
                CREATE SCHEMA "Sales";
                CREATE SEQUENCE order_no START WITH 1000 INCREMENT BY 5;
                CREATE SEQUENCE "Sales".countdown AS INTEGER START WITH -1 INCREMENT BY -1 MINVALUE -10 CYCLE;
                CREATE SEQUENCE down INCREMENT BY -1;

                CREATE TABLE zone (code CHAR(3) PRIMARY KEY, title VARCHAR(40) DEFAULT 'it''s new' NOT NULL, CONSTRAINT ok CHECK (title <> ''));
                -- The same check name in two tables, and a table that sorts before the one it refers to
                CREATE TABLE "Sales"."Order" (
                    id INTEGER GENERATED ALWAYS AS IDENTITY (START WITH 10 INCREMENT BY 2) PRIMARY KEY,
                    number BIGINT DEFAULT NEXT VALUE FOR order_no,
                    zone CHAR(3) REFERENCES PUBLIC.zone ON DELETE CASCADE ON UPDATE SET NULL,
                    amount NUMERIC(10,2) NOT NULL,
                    doubled NUMERIC(12,2) GENERATED ALWAYS AS (amount * 2),
                    ref VARCHAR(10),
                    CONSTRAINT ok CHECK (amount > 0 AND ref <> 'x)y'),
                    CONSTRAINT one_ref UNIQUE NULLS NOT DISTINCT (ref));
                CREATE UNIQUE INDEX by_number ON "Sales"."Order" (number, id);
                CREATE TABLE a_note (number BIGINT, id INTEGER, FOREIGN KEY (number, id) REFERENCES "Sales"."Order" (number, id));
                -- Rows that refer to later ones
                CREATE TABLE staff (id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, boss INTEGER REFERENCES staff);
                CREATE TABLE types (
                    b BOOLEAN, t TINYINT, s SMALLINT, i BIGINT, n NUMERIC(20,4), f DECFLOAT, r REAL, d DOUBLE PRECISION, c CLOB, bi BINARY(2), vb VARBINARY(9), bl BLOB,
                    da DATE, ti TIME(3), ts TIMESTAMP(7), tz TIMESTAMP(3) WITH TIME ZONE, ym INTERVAL YEAR TO MONTH, ds INTERVAL DAY(3) TO SECOND(6), se INTERVAL SECOND(4,2), u UUID, j JSON);

                CREATE VIEW z_base AS SELECT id, amount FROM "Sales"."Order";
                CREATE VIEW a_total (total) AS SELECT SUM(amount) FROM z_base;

                INSERT INTO zone (code) VALUES ('N'), ('S');
                INSERT INTO "Sales"."Order" (zone, amount, ref) VALUES ('N', 1.50, 'a;b'), ('S', 2, NULL);
                INSERT INTO a_note SELECT number, id FROM "Sales"."Order";
                INSERT INTO staff VALUES (1, 3), (2, 1), (3, NULL);
                INSERT INTO types VALUES (TRUE, -5, 7, -9223372036854775807, 12.3400, 1.5E-10, 0.1, 1E300, 'line 1
                line ''2'' é', X'00FF', X'', X'0A', DATE '2026-12-29', TIME '23:59:59.123', TIMESTAMP '2026-01-02 03:04:05.1234567',
                    TIMESTAMP '2026-01-02 03:04:05.5+02:00', INTERVAL '-1-02' YEAR TO MONTH, INTERVAL '3 04:05:06.789' DAY TO SECOND, INTERVAL '12.25' SECOND,
                    UUID '00112233-4455-6677-8899-aabbccddeeff', '{"a": "it''s"}');
                INSERT INTO types (b) VALUES (FALSE);
                """;
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.DnPDB, source), setup));

            var script = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.DnPDB, source, includeData: true);
            Assert.DoesNotContain("-- Failed", script);
            AssertSucceeded(await SqlScriptRunner.RunSqlAsync(new ScriptRunOptions(DatabaseProvider.DnPDB, target), script));
            Assert.AreEqual(WithoutTimestamps(script), WithoutTimestamps(SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.DnPDB, target, includeData: true)));

            using var original = (DnpDbConnection)Open(DatabaseProvider.DnPDB, source);
            using var rebuilt = (DnpDbConnection)Open(DatabaseProvider.DnPDB, target);
            foreach (var table in new[] { "zone", "\"Sales\".\"Order\"", "a_note", "staff", "types", "a_total" })
                Assert.AreEqual(AllValues(original, table), AllValues(rebuilt, table), table);

            // Identity columns carry on after the rows that were loaded
            rebuilt.Execute("INSERT INTO \"Sales\".\"Order\" (amount, ref) VALUES (9, 'new')");
            using var cmd = rebuilt.CreateCommand();
            cmd.CommandText = "SELECT MAX(id) FROM \"Sales\".\"Order\"";
            Assert.AreEqual(14, cmd.ExecuteScalar());
        }

        private static string AllValues(DnpDbConnection connection, string table)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {table}";
            using var reader = cmd.ExecuteReader();
            var values = new List<string>();
            while (reader.Read())
                for (var i = 0; i < reader.FieldCount; i++)
                    values.Add(reader.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes) : System.Text.Json.JsonSerializer.Serialize(reader.GetValue(i)));
            return string.Join("|", values);
        }

        [TestMethod]
        public void DnpDb_ReferenceOrder_FindsCircles()
        {
            (string, string) a = ("S", "a"), b = ("S", "b"), c = ("S", "c");
            CollectionAssert.AreEqual(new[] { c, b, a }, DnpDbExecutor.InReferenceOrder([a, b, c], t => t == a ? [a, b, c] : t == b ? [c] : [], out var circular));
            Assert.IsFalse(circular);
            Assert.HasCount(2, DnpDbExecutor.InReferenceOrder([a, b], t => t == a ? [b] : [a], out circular));
            Assert.IsTrue(circular);
        }

        [TestMethod]
        public async Task DnpDb_RunsTheShippedExample_InAStrictDatabaseToo()
        {
            var examples = Path.Combine(AppContext.BaseDirectory, "examples", "dnpdb");
            // A plain path, as for SQLite
            var file = Path.Combine(_dir, "World.db");
            var options = new ScriptRunOptions(DatabaseProvider.DnPDB, file) { ScriptDirectory = examples, Files = ["dnpdb_Scripts.txt"], JournalTable = "Journal" };
            AssertSucceeded(await SqlScriptRunner.RunAsync(options));
            Assert.HasCount(2, (await SqlScriptRunner.RunAsync(options)).SkippedFiles);
            using (var db = Open(DatabaseProvider.DnPDB, $"File={file};Close Delay=0"))
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM Countries WHERE Languages IS NOT NULL";
                Assert.AreEqual(20L, Convert.ToInt64(cmd.ExecuteScalar()));
            }

            // Strict databases accept ISO SQL only, which must not get in the way of the journal
            Write("001.sql", "CREATE TABLE t (id INTEGER)");
            AssertSucceeded(await SqlScriptRunner.RunAsync(Options(DatabaseProvider.DnPDB, "Database=:memory:;Strict=true", "Journal")));
        }

        [TestMethod]
        public async Task DnpDb_ReachesDatabasesInMemoryAndOnAServer()
        {
            using var server = DnpServer.Start(new DnpServerOptions { Port = 0 });
            var name = $"sr_{_id}";
            // The server shares this process's databases in memory, so both connection strings are the same database
            using var keep = Open(DatabaseProvider.DnPDB, $"Database={name}");
            Write("001.sql", "CREATE TABLE t (id INTEGER)");
            AssertSucceeded(await SqlScriptRunner.RunAsync(Options(DatabaseProvider.DnPDB, server.ConnectionString(name), "Journal")));
            Assert.HasCount(1, (await SqlScriptRunner.RunAsync(Options(DatabaseProvider.DnPDB, $"Database={name}", "Journal"))).SkippedFiles);
        }

        [TestMethod]
        [DataRow("CLOB")]
        [DataRow("JSON")]
        public async Task DnpDb_WorkflowUpsertInsertsThenUpdates(string jsonType)
        {
            var cs = await ConnectionFor(DatabaseProvider.DnPDB);
            Exec(DatabaseProvider.DnPDB, $"DROP TABLE IF EXISTS Workflows; CREATE TABLE Workflows (Name VARCHAR(50), JsonDefinition {jsonType}, IsProduction INT, IsActive INT, IsValid INT, CreatedAt TIMESTAMP, UpdatedAt TIMESTAMP, Version INT)");
            foreach (var version in new[] { 1, 2 })
            {
                Write("wf.json", $"{{ \"v\": {version} }}");
                Write("001.sql", $"INSERT INTO Workflows (Name, JsonDefinition, IsProduction, IsActive, IsValid, CreatedAt, UpdatedAt, Version) VALUES ('w', <DnPJson>wf.json</DnPJson>, 0, 1, 1, NOW(), NOW(), {version})");
                var options = Options(DatabaseProvider.DnPDB, cs, journal: null);
                options.EnableWorkflowUpsert = true;
                AssertSucceeded(await SqlScriptRunner.RunAsync(options));
                CollectionAssert.AreEqual(new[] { $"{{\"v\":{version}}}" }, Rows(DatabaseProvider.DnPDB, $"SELECT JsonDefinition FROM Workflows WHERE Version = {version}"));
            }
            Assert.AreEqual(1L, Scalar(DatabaseProvider.DnPDB, "SELECT COUNT(*) FROM Workflows"));
        }

        // ---- helpers ----

        private string NewFirebirdDatabase(string cs, string name)
        {
            var builder = new FbConnectionStringBuilder(cs) { Charset = "UTF8", Pooling = false };
            // Next to the configured database, where the server is known to be allowed to write
            var folder = builder.Database[..(builder.Database.LastIndexOfAny(['/', '\\']) + 1)];
            builder.Database = $"{folder}sr_{_id}_{name}.fdb";
            FbConnection.CreateDatabase(builder.ToString(), pageSize: 16384);
            return builder.ToString();
        }

        private static string WithoutTimestamps(string script) =>
            string.Join("\n", script.ReplaceLineEndings("\n").Split('\n').Where(l => !l.StartsWith("-- Generated:")));

        private static readonly string DuckDbFile = Path.Combine(Path.GetTempPath(), $"sr-dbtests-{Guid.NewGuid():N}.duckdb");

        private static readonly string DnpDbFile = Path.Combine(Path.GetTempPath(), $"sr-dbtests-{Guid.NewGuid():N}.db");

        private static readonly string H2File = Path.Combine(Path.GetTempPath(), $"sr-dbtests-{Guid.NewGuid():N}");

        // Keeps the engine running between the many short connections of the tests
        private static readonly Lazy<Task<H2LocalServer>> H2Engine = new(() =>
        {
            if (H2DefaultDatabase != null) File.Copy(H2DefaultDatabase, H2File + ".mv.db");
            return H2LocalServer.StartAsync(H2File);
        });

        private static readonly string? H2DefaultDatabase = FindH2DefaultDatabase();

        private static string? FindH2DefaultDatabase()
        {
            if (Environment.GetEnvironmentVariable("H2DB_TEST_DATABASE") is { Length: > 0 } configured)
                return File.Exists(configured) ? configured : throw new FileNotFoundException("H2DB_TEST_DATABASE names a missing file.", configured);
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoughnutsPublishing", "H2DB", "testdata", "readerware.mv.db");
            return File.Exists(path) ? path : null;
        }

        [ClassCleanup]
        public static async Task DeleteDatabaseFiles()
        {
            File.Delete(DuckDbFile);
            File.Delete(DnpDbFile);
            if (H2Engine.IsValueCreated) await (await H2Engine.Value).DisposeAsync();
            File.Delete(H2File + ".mv.db");
            File.Delete(H2File + ".trace.db");
        }

        private static string? EnvironmentConnection(DatabaseProvider provider) => provider == DatabaseProvider.DuckDB
            ? $"Data Source={DuckDbFile}"
            : provider == DatabaseProvider.H2
            ? $"File={H2File};User=sa;Create=true"
            : provider == DatabaseProvider.DnPDB
            ? $"File={DnpDbFile};Close Delay=0"
            : Environment.GetEnvironmentVariable(provider switch
        {
            DatabaseProvider.Firebird => "SCRIPTRUNNER_TEST_FIREBIRD",
            DatabaseProvider.PostgreSQL => "SCRIPTRUNNER_TEST_POSTGRES",
            DatabaseProvider.SqlServer => "SCRIPTRUNNER_TEST_SQLSERVER",
            DatabaseProvider.MySQL => "SCRIPTRUNNER_TEST_MYSQL",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        });

        /// <summary>The provider's connection string, after waiting for the server to accept connections; skips the test when none is configured.</summary>
        private static async Task<string> ConnectionFor(DatabaseProvider provider)
        {
            var cs = EnvironmentConnection(provider);
            if (string.IsNullOrWhiteSpace(cs))
                Assert.Inconclusive($"No {provider} test database configured.");
            await Reachable.GetOrAdd(provider, p => WaitUntilReachable(p, cs!));
            return cs!;
        }

        // Containers can report healthy before the server accepts logins (SQL Server especially), so retry for a while
        private static async Task WaitUntilReachable(DatabaseProvider provider, string cs)
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (true)
            {
                try
                {
                    if (provider == DatabaseProvider.H2) { await H2Engine.Value; return; }
                    using var conn = Open(provider, cs);
                    return;
                }
                catch (Exception) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }
        }

        private static DbConnection Open(DatabaseProvider provider, string cs)
        {
            DbConnection conn = provider switch
            {
                DatabaseProvider.PostgreSQL => new NpgsqlConnection(cs),
                DatabaseProvider.SqlServer => new SqlConnection(cs),
                DatabaseProvider.MySQL => new MySqlConnection(cs),
                DatabaseProvider.Firebird => new FbConnection(cs),
                DatabaseProvider.DuckDB => new DuckDBConnection(cs),
                DatabaseProvider.DnPDB => new DnpDbConnection(cs),
                _ => throw new ArgumentOutOfRangeException(nameof(provider))
            };
            conn.Open();
            return conn;
        }

        /// <summary>A unique lower-case table name for this test, dropped afterwards.</summary>
        private string Table(DatabaseProvider provider, string name)
        {
            var table = $"sr_{_id}_{name}";
            _tables.Add((provider, table));
            return table;
        }

        private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);

        private ScriptRunOptions Options(DatabaseProvider provider, string cs, string? journal) => new(provider, cs)
        {
            ScriptDirectory = _dir,
            JournalTable = journal,
            CommandTimeout = 60
        };

        private static void AssertSucceeded(ScriptRunResult result) =>
            Assert.IsTrue(result.Success, string.Join(Environment.NewLine, result.Failures.Select(f => $"{f.FilePath} #{f.StatementNumber}: {f.Error}")));

        private static List<object?> H2FirstColumn(string sql) => Task.Run(async () =>
        {
            await using var db = await H2LocalServer.OpenConnectionAsync(EnvironmentConnection(DatabaseProvider.H2)!);
            var values = new List<object?>();
            await using var statement = await db.PrepareAsync(sql);
            if (!statement.IsQuery) { await statement.ExecuteAsync(); return values; }
            await using var result = await statement.QueryAsync();
            while (await result.ReadAsync()) values.Add(result.GetValue(0));
            return values;
        }).GetAwaiter().GetResult();

        private static void Exec(DatabaseProvider provider, string sql)
        {
            if (provider == DatabaseProvider.H2) { H2FirstColumn(sql); return; }
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static long Scalar(DatabaseProvider provider, string sql)
        {
            if (provider == DatabaseProvider.H2) return Convert.ToInt64(H2FirstColumn(sql)[0]);
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        private static string[] Rows(DatabaseProvider provider, string sql)
        {
            if (provider == DatabaseProvider.H2) return H2FirstColumn(sql).Select(v => Convert.ToString(v)!.Trim()).ToArray();
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))!.Trim());
            return rows.ToArray();
        }
    }
}
