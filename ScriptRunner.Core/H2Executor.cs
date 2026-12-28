/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using DoughnutsPublishing.H2DB;
using DoughnutsPublishing.H2DB.Server;
using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Dnp.ScriptRunner
{
    /// <summary>
    /// H2 2.x, through its own network protocol rather than ADO.NET. A connection string with File= opens a local database
    /// file; one with Server= and Database=, or a jdbc:h2: URL, connects to a server.
    /// </summary>
    class H2Executor : ScriptExecutor
    {
        // Statements H2's SCRIPT command adds to rebuild large objects from pieces; they belong with the data
        private static readonly Regex LargeObjectHelper = new(
            @"\A(CREATE CACHED LOCAL TEMPORARY TABLE IF NOT EXISTS|ALTER TABLE|CREATE ALIAS IF NOT EXISTS|DROP TABLE IF EXISTS|DROP ALIAS IF EXISTS) SYSTEM_(LOB_STREAM|COMBINE_CLOB|COMBINE_BLOB)\b",
            RegexOptions.Compiled);

        private static readonly Regex SchemaOwner = new(@"\A(CREATE SCHEMA IF NOT EXISTS ""(?:[^""]|"""")+"") AUTHORIZATION ""(?:[^""]|"""")+""", RegexOptions.Compiled);

        private H2Connection? _conn;

        private H2Connection Connection => _conn ?? throw new InvalidOperationException("Connection is not open.");

        public override bool SupportsTransactionalDdl => false;

        public override void Open(string connectionString) => Wait(() => OpenAsync(connectionString, CancellationToken.None));

        public override async Task OpenAsync(string connectionString, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("connectionString is required", nameof(connectionString));

            // A raw file path, as for SQLite and DuckDB
            var options = connectionString.Contains('=') || connectionString.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase)
                ? H2ConnectionOptions.Parse(connectionString)
                : new H2ConnectionOptions { File = connectionString };
            _conn = await H2LocalServer.OpenConnectionAsync(options, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        public override bool InTransaction => _conn?.InTransaction == true;

        public override Task BeginTransactionAsync(CancellationToken cancellationToken) => Connection.BeginTransactionAsync(cancellationToken);

        public override Task CommitAsync(CancellationToken cancellationToken) => InTransaction ? Connection.CommitAsync(cancellationToken) : Task.CompletedTask;

        public override Task RollbackAsync() => InTransaction ? Connection.RollbackAsync() : Task.CompletedTask;

        public override async Task<ExecResult> ExecuteNonQueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            try
            {
                await Connection.ExecuteAsync(sql, null, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken).ConfigureAwait(false);
                return ExecResult.Ok;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex)
            {
                return new ExecResult(ex, (ex as H2Exception)?.SqlState);
            }
        }

        public override Task ExecuteAsync(string sqlFormat, int timeoutSeconds, CancellationToken cancellationToken, params object?[] values) =>
            Connection.ExecuteAsync(WithPlaceholders(sqlFormat, values), values, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);

        // H2's parameters are positional, and the engine always numbers its placeholders in order
        private static string WithPlaceholders(string sqlFormat, object?[] values) =>
            string.Format(CultureInfo.InvariantCulture, sqlFormat, values.Select(object (_) => "?").ToArray());

        public override async Task<List<object?[]>> QueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            var rows = new List<object?[]>();
            await using var result = await Connection.QueryAsync(sql, null, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken).ConfigureAwait(false);
            while (await result.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(result.GetValues());
            return rows;
        }

        public override async Task<ExecResult> ExecuteUpsertWorkflowAsync(WorkflowRecord w, int timeoutSeconds, CancellationToken cancellationToken)
        {
            var ownTransaction = !InTransaction;
            var timeout = TimeSpan.FromSeconds(timeoutSeconds);
            try
            {
                if (ownTransaction) await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                // FORMAT JSON would be wrong for a VARCHAR or CLOB column, and plain text would become a JSON string in a
                // JSON column, so the value follows the column's type
                const string update = "UPDATE Workflows SET JsonDefinition = ?, IsProduction = ?, IsActive = ?, IsValid = ?, UpdatedAt = ?, Version = ? WHERE Name = ?";
                await using var statement = await Connection.PrepareAsync(update, cancellationToken).ConfigureAwait(false);
                object json = statement.Parameters[0].Type == H2Type.Json ? new H2Json(w.JsonDefinition) : w.JsonDefinition;

                var updated = await statement.ExecuteAsync([json, w.IsProduction, w.IsActive, w.IsValid, w.UpdatedAt, w.Version, w.Name], timeout, cancellationToken).ConfigureAwait(false);
                if (updated == 0)
                    await Connection.ExecuteAsync(
                        "INSERT INTO Workflows (Name, JsonDefinition, IsProduction, IsActive, IsValid, CreatedAt, UpdatedAt, Version) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
                        [w.Name, json, w.IsProduction, w.IsActive, w.IsValid, w.CreatedAt, w.UpdatedAt, w.Version], timeout, cancellationToken).ConfigureAwait(false);

                if (ownTransaction) await CommitAsync(cancellationToken).ConfigureAwait(false);
                return ExecResult.Ok;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                if (ownTransaction) await RollbackAsync().ConfigureAwait(false);
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex)
            {
                if (ownTransaction) await RollbackAsync().ConfigureAwait(false);
                return new ExecResult(ex, (ex as H2Exception)?.SqlState);
            }
        }

        /// <summary>
        /// From H2's own SCRIPT command (which needs an administrator). Users, and grants to them, are left out: a script
        /// cannot carry their passwords.
        /// </summary>
        public override string GenerateSchemaScript() => Wait(async () =>
        {
            var sb = Header("Schema create script");
            var grantees = (await QueryAsync("SELECT USER_NAME FROM INFORMATION_SCHEMA.USERS", 0, CancellationToken.None).ConfigureAwait(false))
                .Select(row => $" TO \"{((string)row[0]!).Replace("\"", "\"\"")}\";").ToList();

            await foreach (var sql in ScriptAsync("SCRIPT NODATA NOPASSWORDS NOSETTINGS").ConfigureAwait(false))
            {
                if (sql.StartsWith("--", StringComparison.Ordinal) || sql.StartsWith("CREATE USER ", StringComparison.Ordinal)) continue;
                if (sql.StartsWith("GRANT ", StringComparison.Ordinal) && grantees.Any(g => sql.EndsWith(g, StringComparison.Ordinal))) continue;
                AppendStatement(sb, SchemaOwner.Replace(sql, "$1"));
            }
            return sb.ToString();
        });

        public override string GenerateDataScript() => Wait(async () =>
        {
            var sb = Header("Data insert script");
            // The tables' foreign keys already exist by now, and rows are not ordered to satisfy them
            AppendStatement(sb, "SET REFERENTIAL_INTEGRITY FALSE;");
            await foreach (var sql in ScriptAsync("SCRIPT COLUMNS NOPASSWORDS NOSETTINGS").ConfigureAwait(false))
                if (sql.StartsWith("INSERT INTO ", StringComparison.Ordinal) || LargeObjectHelper.IsMatch(sql)) AppendStatement(sb, sql);
            AppendStatement(sb, "SET REFERENTIAL_INTEGRITY TRUE;");
            return sb.ToString();
        });

        private async IAsyncEnumerable<string> ScriptAsync(string command)
        {
            await using var result = await Connection.QueryAsync(command).ConfigureAwait(false);
            while (await result.ReadAsync().ConfigureAwait(false)) yield return result.GetString(0)!;
        }

        private static StringBuilder Header(string title) => new StringBuilder()
            .AppendLine($"-- {title} generated by ScriptRunner")
            .AppendLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}")
            .AppendLine();

        // One statement per batch, so an error names the statement and later ones can use the objects it creates
        private static void AppendStatement(StringBuilder sb, string sql) => sb.AppendLine(sql).AppendLine("GO").AppendLine();

        private static void Wait(Func<Task> action) => Task.Run(action).GetAwaiter().GetResult();

        private static T Wait<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

        public override void Dispose()
        {
            try
            {
                // Waits for a local engine to stop, so the file is free again afterwards
                if (_conn != null) Wait(() => _conn.DisposeAsync().AsTask());
            }
            catch
            {
                // Closing a broken connection can throw; nothing useful to do with that during disposal
            }
        }
    }
}
