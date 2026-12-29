/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using DoughnutsPublishing.DnPDB;
using System;
using System.Data.Common;
using System.Linq;
using System.Text;

namespace Dnp.ScriptRunner
{
    /// <summary>
    /// DnPDB. A connection string with File= opens a database file, one with Server= connects to a DnPDB server, and one
    /// with only Database= is in the memory of this process.
    /// </summary>
    class DnpDbExecutor : DbExecutorBase
    {
        private DnpDbConnection? _conn;

        protected override DbConnection CreateConnection(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("connectionString is required", nameof(connectionString));

            // If the input looks like a raw file path (no '='), build a proper connection string
            if (!connectionString.Contains('='))
                connectionString = new DnpDbConnectionStringBuilder { File = connectionString }.ConnectionString;

            return _conn = new DnpDbConnection(connectionString);
        }

        // The ISO form: @name is an extension, which connections with Strict=true reject
        protected override string ParameterPrefix => ":";

        public override string GenerateSchemaScript()
        {
            var sb = Header("Schema create script");

            AppendSection(sb, "schemas", () =>
            {
                foreach (var row in Query("SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME NOT IN ('PUBLIC', 'INFORMATION_SCHEMA') ORDER BY 1"))
                    AppendStatement(sb, $"CREATE SCHEMA IF NOT EXISTS {Quote((string)row[0]!)}");
            });
            // Before tables, whose defaults may use them
            AppendSection(sb, "sequences", () => AppendSequences(sb));
            foreach (var (schema, table) in GetTables())
                AppendSection(sb, $"DDL for table {schema}.{table}", () => AppendTable(sb, schema, table));
            // Before foreign keys, which can refer to a unique index
            AppendSection(sb, "indexes", () => AppendIndexes(sb));
            AppendSection(sb, "foreign keys", () => AppendForeignKeys(sb));
            AppendSection(sb, "views", () => AppendViews(sb));

            return sb.ToString();
        }

        private void AppendSequences(StringBuilder sb)
        {
            foreach (var row in Query(@"SELECT SEQUENCE_SCHEMA, SEQUENCE_NAME, DATA_TYPE, START_VALUE, INCREMENT, MINIMUM_VALUE, MAXIMUM_VALUE, CYCLE_OPTION
                                        FROM INFORMATION_SCHEMA.SEQUENCES ORDER BY 1, 2"))
            {
                // DnPDB cannot read the lowest BIGINT back as a number; without MINVALUE it is the default for a range that includes negative numbers
                var minimum = (long)row[5]! == long.MinValue ? "" : $" MINVALUE {row[5]}";
                AppendStatement(sb, $"CREATE SEQUENCE {Name(row[0], row[1])} AS {row[2]} START WITH {row[3]} INCREMENT BY {row[4]}{minimum} MAXVALUE {row[6]}{((string)row[7]! == "YES" ? " CYCLE" : "")}");
            }
        }

        private void AppendTable(StringBuilder sb, string schema, string table)
        {
            var where = $"WHERE TABLE_SCHEMA = {Literal(schema)} AND TABLE_NAME = {Literal(table)}";
            var lines = new List<string>();

            foreach (var row in Query($@"SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, IDENTITY_GENERATION, IDENTITY_START, IDENTITY_INCREMENT, GENERATION_EXPRESSION
                                         FROM INFORMATION_SCHEMA.COLUMNS {where} ORDER BY ORDINAL_POSITION"))
            {
                var line = $"{Quote((string)row[0]!)} {row[1]}";
                if (row[3] != null) line += $" DEFAULT {row[3]}";
                if (row[4] != null) line += $" GENERATED {row[4]} AS IDENTITY (START WITH {row[5]} INCREMENT BY {row[6]})";
                if (row[7] != null) line += $" GENERATED ALWAYS AS ({row[7]})";
                if ((string)row[2]! == "NO") line += " NOT NULL";
                lines.Add(line);
            }

            // Constraint names are unique within a table only, so everything is looked up by table as well
            var keys = Query($"SELECT CONSTRAINT_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE {where} ORDER BY ORDINAL_POSITION")
                .ToLookup(k => (string)k[0]!, k => Quote((string)k[1]!));
            foreach (var row in Query($@"SELECT CONSTRAINT_NAME, CONSTRAINT_TYPE, NULLS_DISTINCT FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
                                         {where} AND CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE') ORDER BY 2, 1"))
            {
                var name = (string)row[0]!;
                var nulls = (string?)row[2] == "NO" ? " NULLS NOT DISTINCT" : "";
                lines.Add($"CONSTRAINT {Quote(name)} {row[1]}{nulls} ({string.Join(", ", keys[name])})");
            }
            foreach (var (name, condition) in GetChecks(schema, table))
                lines.Add($"CONSTRAINT {Quote(name)} CHECK ({condition})");

            AppendStatement(sb, $"CREATE TABLE {Name(schema, table)} (\n    {string.Join(",\n    ", lines)}\n)".ReplaceLineEndings());
        }

        /// <summary>
        /// CHECK_CONSTRAINTS does not say which table a check belongs to, and two tables of a schema can use the same
        /// name. Both views list tables, and the checks of each, in the same order, so the nth of a name belong together.
        /// </summary>
        private IEnumerable<(string Name, string Condition)> GetChecks(string schema, string table)
        {
            var owners = Query($"SELECT TABLE_NAME, CONSTRAINT_NAME FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_TYPE = 'CHECK' AND TABLE_SCHEMA = {Literal(schema)}");
            var checks = Query($"SELECT CONSTRAINT_NAME, CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = {Literal(schema)}");
            if (!owners.Select(o => o[1]).SequenceEqual(checks.Select(c => c[0])))
                throw new InvalidOperationException("The check constraints cannot be matched to their tables.");
            return owners.Zip(checks).Where(p => (string)p.First[0]! == table).Select(p => ((string)p.Second[0]!, (string)p.Second[1]!)).ToList();
        }

        private void AppendIndexes(StringBuilder sb)
        {
            var rows = Query(@"SELECT i.TABLE_SCHEMA, i.TABLE_NAME, i.INDEX_NAME, i.IS_UNIQUE, c.COLUMN_NAME
                               FROM INFORMATION_SCHEMA.INDEXES i JOIN INFORMATION_SCHEMA.INDEX_COLUMNS c
                                 ON c.TABLE_SCHEMA = i.TABLE_SCHEMA AND c.TABLE_NAME = i.TABLE_NAME AND c.INDEX_NAME = i.INDEX_NAME
                               WHERE i.IS_CONSTRAINT = 'NO' ORDER BY 1, 2, 3, c.ORDINAL_POSITION");
            foreach (var index in rows.GroupBy(r => (Schema: r[0], Table: r[1], Name: (string)r[2]!, Unique: (string)r[3]! == "YES")))
                AppendStatement(sb, $"CREATE {(index.Key.Unique ? "UNIQUE " : "")}INDEX {Quote(index.Key.Name)} ON {Name(index.Key.Schema, index.Key.Table)} ({string.Join(", ", index.Select(r => Quote((string)r[4]!)))})");
        }

        private void AppendForeignKeys(StringBuilder sb)
        {
            var rows = Query(@"SELECT TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, UPDATE_RULE, DELETE_RULE, COLUMN_NAME, REFERENCED_COLUMN_NAME
                               FROM INFORMATION_SCHEMA.FOREIGN_KEY_COLUMNS ORDER BY 1, 2, 3, ORDINAL_POSITION");
            foreach (var key in rows.GroupBy(r => (r[0], r[1], r[2])))
            {
                var first = key.First();
                var sql = $"ALTER TABLE {Name(first[0], first[1])} ADD CONSTRAINT {Quote((string)first[2]!)} FOREIGN KEY ({string.Join(", ", key.Select(r => Quote((string)r[7]!)))})"
                    + $" REFERENCES {Name(first[3], first[4])} ({string.Join(", ", key.Select(r => Quote((string)r[8]!)))})";
                if ((string)first[5]! != "NO ACTION") sql += $" ON UPDATE {first[5]}";
                if ((string)first[6]! != "NO ACTION") sql += $" ON DELETE {first[6]}";
                AppendStatement(sb, sql);
            }
        }

        private void AppendViews(StringBuilder sb)
        {
            var columns = Query("SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA <> 'INFORMATION_SCHEMA' ORDER BY ORDINAL_POSITION")
                .ToLookup(c => ((string)c[0]!, (string)c[1]!), c => Quote((string)c[2]!));
            var views = Query("SELECT TABLE_SCHEMA, TABLE_NAME, VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS ORDER BY 1, 2")
                .Select(v => (Name: (string)v[1]!, Sql: $"CREATE VIEW {Name(v[0], v[1])} ({string.Join(", ", columns[((string)v[0]!, (string)v[1]!)])}) AS {v[2]}")).ToList();
            foreach (var sql in SqlHelpers.InDependencyOrder(views)) AppendStatement(sb, sql);
        }

        public override string GenerateDataScript()
        {
            var sb = Header("Data insert script");
            // The tables' foreign keys already exist by now, so the tables that others refer to go first
            var references = Query("SELECT DISTINCT TABLE_SCHEMA, TABLE_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME FROM INFORMATION_SCHEMA.FOREIGN_KEY_COLUMNS ORDER BY 1, 2, 3, 4")
                .ToLookup(r => ((string)r[0]!, (string)r[1]!), r => ((string)r[2]!, (string)r[3]!));
            var ordered = InReferenceOrder(GetTables(), t => references[t], out var circular);
            if (circular)
                sb.AppendLine("-- Some tables refer to each other in a circle. Drop one of their foreign keys while loading the data, and add it again afterwards.").AppendLine();

            foreach (var table in ordered)
                AppendSection(sb, $"data for table {table.Schema}.{table.Name}", () => AppendInserts(sb, table.Schema, table.Name, references[table].Contains(table)));
            return sb.ToString();
        }

        /// <summary>Puts each table after the ones it refers to. A table that refers to itself is not a circle.</summary>
        internal static List<(string Schema, string Name)> InReferenceOrder(IEnumerable<(string Schema, string Name)> tables,
            Func<(string Schema, string Name), IEnumerable<(string Schema, string Name)>> referencesOf, out bool circular)
        {
            var ordered = new List<(string, string)>();
            var done = new Dictionary<(string, string), bool>(); // false while the tables it refers to are being placed
            var found = false;

            void Visit((string, string) table)
            {
                done[table] = false;
                foreach (var target in referencesOf(table))
                {
                    if (target == table) continue;
                    if (!done.TryGetValue(target, out var placed)) Visit(target);
                    else if (!placed) found = true;
                }
                done[table] = true;
                ordered.Add(table);
            }

            foreach (var table in tables)
                if (!done.ContainsKey(table)) Visit(table);
            circular = found;
            return ordered;
        }

        private void AppendInserts(StringBuilder sb, string schema, string table, bool refersToItself)
        {
            // Generated columns cannot be inserted into
            var columns = Query($@"SELECT COLUMN_NAME, COLUMN_TYPE, IDENTITY_GENERATION FROM INFORMATION_SCHEMA.COLUMNS
                                   WHERE TABLE_SCHEMA = {Literal(schema)} AND TABLE_NAME = {Literal(table)} AND IS_GENERATED = 'NEVER' ORDER BY ORDINAL_POSITION")
                .Select(c => (Name: Quote((string)c[0]!), Type: (string)c[1]!, Always: (string?)c[2] == "ALWAYS")).ToList();

            var overriding = columns.Any(c => c.Always) ? " OVERRIDING SYSTEM VALUE" : "";
            var insert = $"INSERT INTO {Name(schema, table)} ({string.Join(", ", columns.Select(c => c.Name))}){overriding} VALUES";

            using var cmd = _conn!.CreateCommand();
            cmd.CommandTimeout = 0;
            cmd.CommandText = $"SELECT {string.Join(", ", columns.Select(c => HasLiteral(c.Type) ? c.Name : $"CAST({c.Name} AS VARCHAR)"))} FROM {Name(schema, table)}";
            using var reader = cmd.ExecuteReader();
            var rowCount = 0;
            while (reader.Read())
            {
                var row = "(" + string.Join(", ", columns.Select((c, i) => Value(reader.IsDBNull(i) ? null : reader.GetValue(i), c.Type))) + ")";
                // Foreign keys are checked at the end of a statement, so in a single one the rows can refer to each other in any order
                if (!refersToItself) sb.AppendLine($"{insert} {row};");
                else if (rowCount == 0) sb.AppendLine(insert).Append(row);
                else sb.AppendLine(",").Append(row);
                rowCount++;
            }
            if (rowCount == 0) return;
            if (refersToItself) sb.AppendLine(";");
            sb.AppendLine("GO").AppendLine();
        }

        // Everything else goes through DnPDB's own text form and a cast, because it does not turn text into dates, UUIDs
        // or intervals by itself
        private static bool HasLiteral(string type) => type.Split('(')[0]
            is "BOOLEAN" or "TINYINT" or "SMALLINT" or "INTEGER" or "BIGINT" or "NUMERIC" or "CHAR" or "VARCHAR" or "CLOB" or "BINARY" or "VARBINARY" or "BLOB";

        private static string Value(object? value, string type) =>
            value == null || HasLiteral(type) ? SqlHelpers.FormatSqlLiteral(value, SqlLiteralProvider.DnpDb) : $"CAST({Literal((string)value)} AS {type})";

        private List<(string Schema, string Name)> GetTables() =>
            Query("SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY 1, 2")
                .Select(t => ((string)t[0]!, (string)t[1]!)).ToList();

        private static StringBuilder Header(string title) => new StringBuilder()
            .AppendLine($"-- {title} generated by ScriptRunner")
            .AppendLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}")
            .AppendLine();

        // Writes a comment in place of a section that could not be generated, and carries on
        private static void AppendSection(StringBuilder sb, string what, Action append)
        {
            var start = sb.Length;
            try
            {
                append();
            }
            catch (Exception ex)
            {
                sb.Length = start;
                sb.AppendLine($"-- Failed to generate {what}: {ex.Message.ReplaceLineEndings(" ")}");
                sb.AppendLine();
            }
        }

        // One statement per batch, so an error names the statement
        private static void AppendStatement(StringBuilder sb, string sql) => sb.AppendLine(sql + ";").AppendLine("GO").AppendLine();

        private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

        private static string Name(object? schema, object? name) => $"{Quote((string)schema!)}.{Quote((string)name!)}";

        private static string Literal(string value) => SqlHelpers.FormatSqlLiteral(value, SqlLiteralProvider.DnpDb);

        private List<object?[]> Query(string sql)
        {
            using var cmd = _conn!.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<object?[]>();
            while (reader.Read())
                rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i)).ToArray());
            return rows;
        }
    }
}
