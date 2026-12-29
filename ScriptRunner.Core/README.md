# DoughnutsPublishing.ScriptRunner

The `Dnp.ScriptRunner.Core` library (namespace `Dnp.ScriptRunner`), published on NuGet as `DoughnutsPublishing.ScriptRunner`.

**Embeddable SQL script runner for .NET.** Run `.sql` files, `.txt` script lists and inline SQL against
**PostgreSQL, SQL Server, MySQL, Oracle, IBM DB2, Firebird, DuckDB, H2, DnPDB and SQLite** directly from your own application, and generate
schema create scripts (DDL, optionally with data) from a live database.

This is the same engine that powers the [ScriptRunner](https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/) console app's
interactive UI and command-line mode, packaged as a class library with no console or UI dependency, so you can call it
from an ASP.NET Core startup, a worker service, a deployment tool, an integration-test fixture or any other .NET program.

## Install

```bash
dotnet add package DoughnutsPublishing.ScriptRunner
```

Or reference the project from source:

```bash
dotnet add reference path/to/Dnp.ScriptRunner/ScriptRunner.Core/Dnp.ScriptRunner.Core.csproj
```

PostgreSQL, SQL Server, MySQL, Oracle, Firebird, H2, DnPDB and SQLite drivers come with the package. **DB2 only:** IBM ships a separate
driver per OS, so add the one for your platform yourself (`Net.IBM.Data.Db2` on Windows, `Net.IBM.Data.Db2-lnx` on
Linux). Applications that never use DB2 don't need it. **DuckDB only:** its native binaries are a large
download, so add `DuckDB.NET.Data.Full` 2.x yourself if you use it. **H2 files only:** opening a local
file needs Java 11 or later, either installed or shipped with your application by adding
`DoughnutsPublishing.H2DB.Server.Runtime.win-x64` or `.linux-x64`.

### Provider notes

**Firebird** (3 and later) accepts one statement per command:
- Separate statements with `GO` lines, or use `StatementSeparator.Semicolon`. Procedures, functions and triggers that declare variables need `GO`, because the semicolons before `BEGIN` would split them. `SET TERM` is an isql command and is not supported.
- With `TransactionPerFile`, a table created in a file cannot be used by later statements in the same file, because Firebird applies DDL at commit. Put DDL and data in separate files.

**DuckDB** ignores `CommandTimeout`; a long statement can still be cancelled. A database file can be opened by one process at a time for writing.

**H2** (2.0.202 and later) works with files and servers:
- `File=C:\data\app;User=sa;Create=true` opens a local database file, created if missing. This runs the H2 engine in a separate Java process for the duration of the run. Java must be installed or shipped with your application (see above).
- `Server=localhost;Port=9092;Database=~/app;User=sa` or `jdbc:h2:tcp://localhost/~/app;USER=sa` connects to a running H2 server and needs no Java.
- A file can be open in one application at a time. Files written by an older H2 release may have to be upgraded with H2's own tools first.
- Most DDL statements commit the current transaction, so they cannot be rolled back.
- Generated scripts leave out users and grants to them, and need an administrator's connection.

**DnPDB** ([DoughnutsPublishing.DnPDB](https://cccsdh.github.io/DoughnutsPublishing.DnPDB/)) is an embedded database written in .NET. Nothing else has to be installed:
- `File=./app.db`, or just the path, opens a database file, created if missing. Other processes on the same computer can use the file at the same time. All data must fit in memory.
- `Server=localhost;Database=app` connects to a running DnPDB server (the `dnpdb` tool). Server and client need the same version of DnPDB; this version of ScriptRunner has 2026.12.29.6.
- `Database=name` is a database in the memory of your process, shared by every connection that uses the name while at least one is open. Useful in tests.
- Its SQL is ISO SQL: `FETCH FIRST 10 ROWS ONLY` rather than `LIMIT 10`. It has no stored procedures, functions or triggers. DDL can be rolled back.
- Generated scripts start each sequence at its original start value, and leave out the minimum, maximum and cycle options of identity columns, because DnPDB does not report them.

## Run a folder of scripts

```csharp
using Dnp.ScriptRunner;

var result = await SqlScriptRunner.RunAsync(
    new ScriptRunOptions(DatabaseProvider.PostgreSQL, "Host=localhost;Username=app;Password=pass;Database=mydb")
    {
        ScriptDirectory = "/srv/app/sql"   // every top-level .sql and .txt file, in name order
    });

if (!result.Success)
    throw new Exception($"{result.StatementsFailed} statement(s) failed: {result.Failures[0].Error}");
```

## Run specific files, with progress and a log

```csharp
using var log = new StreamWriter("migrate.log");

var options = new ScriptRunOptions(DatabaseProvider.SqlServer, connectionString)
{
    ScriptDirectory = @"C:\deploy\sql",
    Files = { "01_schema.sql", "release_2026_10.txt" },     // relative to ScriptDirectory, or absolute
    Log = log,                                              // timestamped run log
    OnEvent = e => logger.LogInformation("{Kind}: {Message}", e.Kind, e.Message),
    OnError = failed => failed.Error!.Contains("already exists")
        ? ScriptErrorAction.Continue                        // tolerate re-runs
        : ScriptErrorAction.Stop
};

ScriptRunResult result = await SqlScriptRunner.RunAsync(options, cancellationToken);
Console.WriteLine($"{result.StatementsSucceeded} ok, {result.StatementsFailed} failed in {result.Elapsed}");
```

## Run migrations on every startup

With a journal, each `.sql` file is recorded once it succeeds and skipped on later runs, so the same folder can be
applied at every deploy or application start:

```csharp
var result = await SqlScriptRunner.RunAsync(new ScriptRunOptions(DatabaseProvider.PostgreSQL, connectionString)
{
    ScriptDirectory = Path.Combine(AppContext.BaseDirectory, "migrations"),
    JournalTable = "ScriptRunnerJournal",        // created if missing
    TransactionPerFile = true,                   // a failed file is rolled back and not journaled
    Variables = new Dictionary<string, string> { ["Schema"] = "app" }   // $(Schema) in the scripts
});
// result.SkippedFiles: already applied. A script edited after it was applied fails the run (JournalMismatch).
```

## Run inline SQL

```csharp
await SqlScriptRunner.RunSqlAsync(
    new ScriptRunOptions(DatabaseProvider.Sqlite, "Data Source=app.db"),
    """
    CREATE TABLE IF NOT EXISTS Settings (Key TEXT PRIMARY KEY, Value TEXT);
    GO
    INSERT OR IGNORE INTO Settings VALUES ('version', '1');
    """);
```

## Test your scripts in memory

A [DnPDB](https://cccsdh.github.io/DoughnutsPublishing.DnPDB/) database can live in the memory of your process, so a test can run the real scripts without a server or a file:

```csharp
using var database = new DnpDbConnection("Database=test");   // using DoughnutsPublishing.DnPDB;
database.Open();                                             // the database stays while this connection is open

var result = await SqlScriptRunner.RunAsync(
    new ScriptRunOptions(DatabaseProvider.DnPDB, "Database=test") { ScriptDirectory = "sql" });
// Look at the tables through "database"
```

The scripts must be ISO SQL that DnPDB understands.

## Generate a schema create script

```csharp
string ddl = SqlScriptRunner.GenerateSchemaScript(DatabaseProvider.MySQL, connectionString, includeData: true);
File.WriteAllText("schema.sql", ddl);
```

## API reference

| Member | Purpose |
|---|---|
| `SqlScriptRunner.RunAsync(options, ct)` | Open a connection and run `options.Files`, or every script in `options.ScriptDirectory`. |
| `SqlScriptRunner.RunSqlAsync(options, sql, ct)` | Run a block of SQL text. Embedded file tags resolve against `options.ScriptDirectory`. |
| `SqlScriptRunner.GenerateSchemaScript(provider, conn, includeData)` | Return DDL for schemas, tables, views, functions, procedures and triggers, plus optional `INSERT`s. |
| `SqlScriptRunner.GetScriptFiles(directory)` | The `.sql`/`.txt` files a folder run would use, in order. |
| `SqlScriptRunner.TryParseProvider(text, out provider)` | Case-insensitive provider name parsing, handy for config files and CLI arguments. |
| `SqlScriptRunner.IsValidJournalTableName(name)` | Whether a name is accepted for `JournalTable`. |

**`ScriptRunOptions`**

| Property | Default | Description |
|---|---|---|
| `Provider`, `ConnectionString` | (constructor) | Target database. |
| `ScriptDirectory` | `null` | Script folder; base for relative `Files` and embedded file tags. |
| `Files` | empty | Scripts to run in order. Empty means the whole `ScriptDirectory`. |
| `ErrorAction` | `Stop` | `Continue`, `SkipFile` or `Stop` after a failed statement. |
| `OnError` | `null` | Per-failure callback returning a `ScriptErrorAction`; overrides `ErrorAction`. |
| `OnEvent` | `null` | Progress callback (`ConnectionOpened`, `SqlFileStarted`, `StatementSucceeded`, `StatementFailed`, `Warning`, ...). |
| `Log` | `null` | `TextWriter` that receives a timestamped line per event. |
| `EmbeddedFileMarkers` | built-in `<DnPJson>`, `<DnPXml>`, `<DnPTxt>` | Custom embedded-file tags. |
| `EnableEmbeddedTypeDetection` | `true` | Detect JSON/XML inside `<DnPTxt>` files. |
| `CommandTimeout` | `1800` | Seconds per statement; `0` means no limit. |
| `Variables` | `null` | Values for `$(Name)` tokens, falling back to environment variables. `null` disables substitution. |
| `TransactionPerFile` | `false` | Commit each `.sql` file on success, roll it back on failure or cancellation. |
| `JournalTable` | `null` | Table that records applied `.sql` files (relative path + SHA-256); applied files are skipped. |
| `JournalMismatch` | `Fail` | When a journaled file changed: `Fail` (record a failure and stop) or `Warn` (skip it). |
| `DryRun` | `false` | Report each statement as `StatementPlanned` without executing. No connection unless `JournalTable` is set. |
| `StatementSeparator` | `GoOnly` | `GoOnly`, `Semicolon`, or `OracleSlash` (SQL*Plus `/` blocks). |
| `EnableWorkflowUpsert` | `false` | Treat `INSERT INTO Workflows` statements with an embedded file tag as an upsert on `Name`. |

**`ScriptRunResult`**: `Success`, `StatementsSucceeded`, `StatementsFailed`, `StatementsPlanned`, `Failures` (file,
statement number, SQL, error, provider `ErrorCode` and `Exception` for each), `Stopped`, `ExecutedFiles`,
`SkippedFiles`, `RolledBackFiles`, `Elapsed`.

**Behavior notes**

- Statements are separated by lines containing only `GO` (any provider), unless `StatementSeparator` says otherwise.
- `.txt` files are script lists: one path per line, `>>` for a nested list, and `#` or `--` for comments (a whole line,
  or trailing after whitespace). Each file runs at most once per run.
- Statement failures are reported in the result, not thrown. That includes a missing `$(variable)` and an embedded
  file that is missing or not valid JSON/XML. Connection failures throw the provider's exception, and cancelling the
  token throws `OperationCanceledException`. Cancellation also interrupts a statement that is already running.
- The journal keys files by their path relative to `ScriptDirectory` and ignores line-ending differences in the
  checksum. A file is journaled only when all its statements succeed.
- The library never prompts, never reads `script-runner-settings.json` and writes nothing to disk except your `Log`.

Licensed under the MIT License. Website: <https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/> (including a
[SQL migrations guide](https://cccsdh.github.io/DoughnutsPublishing.ScriptRunner/sql-migrations/)). Source, console app and full
documentation: <https://github.com/cccsdh/DoughnutsPublishing.ScriptRunner>.
