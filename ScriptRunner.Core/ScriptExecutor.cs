/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

namespace Dnp.ScriptRunner
{
    /// <summary>Outcome of one command: null <see cref="Error"/> means success.</summary>
    internal readonly record struct ExecResult(Exception? Error, string? ErrorCode)
    {
        public static ExecResult Ok => default;
        public bool Succeeded => Error == null;
    }

    /// <summary>Values of one row of the Workflows table, parsed from an INSERT INTO Workflows statement.</summary>
    internal sealed record WorkflowRecord(string Name, string JsonDefinition, int IsProduction, int IsActive, int IsValid,
        DateTime CreatedAt, DateTime UpdatedAt, int Version);

    /// <summary>
    /// What the engine needs from a database: running statements and transactions, and scripting what is there. ADO.NET
    /// providers derive from <see cref="DbExecutorBase"/>.
    /// </summary>
    internal abstract class ScriptExecutor : IDisposable
    {
        /// <summary>False where DDL statements commit implicitly (MySQL, Oracle, H2), so a rollback cannot undo them.</summary>
        public virtual bool SupportsTransactionalDdl => true;

        public abstract void Open(string connectionString);

        public abstract Task OpenAsync(string connectionString, CancellationToken cancellationToken);

        public abstract bool InTransaction { get; }

        public abstract Task BeginTransactionAsync(CancellationToken cancellationToken);

        /// <summary>Does nothing without an active transaction, like <see cref="RollbackAsync"/>.</summary>
        public abstract Task CommitAsync(CancellationToken cancellationToken);

        public abstract Task RollbackAsync();

        /// <summary>Runs a statement. Database errors are returned, not thrown; cancellation always throws <see cref="OperationCanceledException"/>.</summary>
        public abstract Task<ExecResult> ExecuteNonQueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken);

        /// <summary>Runs a statement whose parameters are written as {0}, {1}... in order. Throws on error.</summary>
        public abstract Task ExecuteAsync(string sqlFormat, int timeoutSeconds, CancellationToken cancellationToken, params object?[] values);

        /// <summary>Runs a query and returns every row as an array of column values. Throws on error.</summary>
        public abstract Task<List<object?[]>> QueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken);

        /// <summary>Inserts or updates a row of the Workflows table by Name, in the current transaction or its own.</summary>
        public abstract Task<ExecResult> ExecuteUpsertWorkflowAsync(WorkflowRecord w, int timeoutSeconds, CancellationToken cancellationToken);

        /// <summary>Generates a schema create script (DDL) for everything reachable via the current connection.</summary>
        public abstract string GenerateSchemaScript();

        /// <summary>Generates INSERT statements for the data in all user tables reachable via the current connection.</summary>
        public abstract string GenerateDataScript();

        public abstract void Dispose();
    }
}
