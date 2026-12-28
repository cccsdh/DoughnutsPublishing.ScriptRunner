-- DuckDB: create the Countries table
-- For DuckDB the database is a file, created when it is first opened (e.g. Data Source=World.duckdb).

CREATE SEQUENCE IF NOT EXISTS country_ids;

CREATE TABLE IF NOT EXISTS Countries (
    Id INTEGER PRIMARY KEY DEFAULT nextval('country_ids'),
    Name VARCHAR NOT NULL,
    Capital VARCHAR NOT NULL,
    Languages VARCHAR NULL,
    Population BIGINT NOT NULL
);
