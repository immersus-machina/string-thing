# StringThing

Interpolated SQL parameterization for .NET — injection-safe by construction, with per-provider type checking where the provider supports it.

Built on C# interpolated string handlers. The compiler binds every `{parameter}` to a typed parameter at build time, with no string concatenation.

**Requires .NET 10.** All packages target `net10.0`.

For F# users: see [`fsharp/`](fsharp/).

## The idea

```csharp
var userId = 42;
var threshold = TimeSpan.FromHours(36);

// Postgres — TimeSpan maps to interval, any duration works
PostgresSql statement = $"SELECT * FROM jobs WHERE user_id = {userId} AND elapsed > {threshold}";

// SQL Server — named parameters automatically
SqlServerSql statement = $"SELECT * FROM jobs WHERE user_id = {userId} AND elapsed > {threshold}";
// produces: ... WHERE user_id = @userId AND elapsed > @threshold
```

One package per provider. No string overload — the only path is `$"..."`.

## What this gives you

- **Injection safety by construction.** There is no way to pass a raw string as SQL. `Sql.Unsafe()` is the explicit, auditable escape hatch.
- **Parameter deduplication.** `$"WHERE a = {x} OR b = {x}"` produces one parameter. Matched by expression text, not value; holes containing a call, an assignment, or `++`/`--` are never merged.
- **Composable fragments.** Build `WHERE` clauses as typed fragments. Splice them in. Parameters renumber automatically.
- **Multi-row inserts.** `InsertRows` for VALUES composition, TVPs for SQL Server.
- **AOT-compatible result mapping.** Mark POCOs with `[StringThingRow] partial` and a source generator emits the row materializer at compile time. No reflection, no IL emit — runs under `PublishAot`. Scalar columns (`int`, `string`, `Guid`, …) map directly through the same `QueryString<T>` calls — no row type needed.

## Provider depth

Not all providers deliver the same depth of type checking. The depth depends on how much the underlying driver distinguishes between parameter types.

| Provider | Type safety | What it checks |
|----------|-------------|----------------|
| **Postgres** | Deep | 87 typed variants — geometric types, ranges, tsvector, arrays. Each maps to a specific `NpgsqlDbType`. Unsupported types are a compile error. |
| **SQL Server** | Moderate | 17 types mapped to specific `SqlDbType`. Named parameters via `CallerArgumentExpression`. TVP support. |
| **MySQL** | Moderate | 22 types mapped to specific `MySqlDbType`. Unsigned integer support. |
| **SQLite** | Light | SQLite is dynamically typed — all values are stored as TEXT, INTEGER, REAL, BLOB, or NULL. The type contract is thin. The value is injection safety and parameterization ergonomics, not type checking. |

All providers share: injection safety, parameter deduplication, composable fragments, multi-row inserts, and AOT-compatible result mapping.

## Packages

| Package | Built on | Installation |
|---------|----------|--------------|
| `StringThing.Npgsql` | Npgsql | [README](src/StringThing.Npgsql/README.md) |
| `StringThing.SqlClient` | Microsoft.Data.SqlClient | [README](src/StringThing.SqlClient/README.md) |
| `StringThing.MySql` | MySqlConnector | [README](src/StringThing.MySql/README.md) |
| `StringThing.Sqlite` | Microsoft.Data.Sqlite | [README](src/StringThing.Sqlite/README.md) |

Each provider includes AOT-compatible result mapping. Annotate row POCOs with `[StringThingRow] partial` and call `connection.QueryString<T>($"...")` — a source generator emits the materializer. See each provider's README for details.

## Performance

Benchmarked against raw ADO.NET and Dapper on SQLite in-memory. Queries return one row (`LIMIT 1`) to keep materialization cost a small, constant baseline across implementations. Raw ADO.NET subtracted to show pure library overhead.

### Query and insert overhead

| Scenario | Dapper | StringThing | ST vs Dapper |
|----------|--------|-------------|--------------|
| QuerySingle 1 param | +0.97 us / +0.68 KB | +0.58 us / +0.41 KB | -40% time, -40% alloc |
| Query 2 params | +1.07 us / +0.89 KB | +0.49 us / +0.41 KB | -54% time, -54% alloc |
| Query 5 params | +1.76 us / +1.54 KB | +0.75 us / +0.44 KB | -58% time, -72% alloc |
| Execute insert | +1.05 us / +1.12 KB | +0.32 us / +0.21 KB | -70% time, -81% alloc |

### IN list overhead

| Scenario | Dapper | StringThing | ST vs Dapper |
|----------|--------|-------------|--------------|
| IN 10 items | +3.04 us / +3.87 KB | +1.86 us / +3.68 KB | -39% time, -5% alloc |
| IN 100 items | +69.90 us / +28.23 KB | +15.46 us / +24.44 KB | -78% time, -13% alloc |

StringThing is faster than Dapper and allocates less on every measured scenario after subtracting the raw ADO.NET cost. The gap widens on parameter-heavy paths — a 5-param query has 58% less time overhead and 72% less allocation, and an `Execute` insert has 70% less time and 81% less allocation. IN list expansion pulls the furthest ahead on time: Dapper rewrites the SQL string at runtime, StringThing builds the parameterized list directly, finishing at 78% less time on a 100-item list.

The source-generated row mapper resolves column ordinals once per call site and caches them together with the result's column names. Subsequent queries skip the name→ordinal lookups and only confirm the result columns are unchanged before reusing the ordinals.

Benchmark source: [EndToEndBenchmarks.cs](benchmarks/StringThing.Benchmarks/EndToEndBenchmarks.cs), [InListBenchmarks.cs](benchmarks/StringThing.Benchmarks/InListBenchmarks.cs), [CommandCreationBenchmarks.cs](benchmarks/StringThing.Benchmarks/CommandCreationBenchmarks.cs), [InsertRowsBenchmarks.cs](benchmarks/StringThing.Benchmarks/InsertRowsBenchmarks.cs)

## Analyzer

StringThing ships a Roslyn analyzer that runs in your IDE and at build time:

| ID | Severity | Description |
|----|----------|-------------|
| ST0001 | Error | Multiple interpolated SQL statements on the same source line |
| ST0002 | Error | `QueryString<T>` called with a `T` that is neither a supported scalar nor a `[StringThingRow]` type |
| ST0003 | Error | Interpolation hole in a SQL statement or fragment changes state (`{x++}`, `{x = 5}`, `{x += 1}`, `{Interlocked.Increment(ref x)}`) |

StringThing caches interpolated string templates by source location. Two SQL statements on the same line share a cache key, which causes silent incorrect parameter binding. The analyzer prevents this at compile time.

```csharp
// ST0001 — move to separate lines
PostgresSql statement = condition ? $"SELECT {x}" : $"SELECT {y}";

// OK
PostgresSql statement = condition
    ? $"SELECT {x}"
    : $"SELECT {y}";
```

Parameters are deduplicated by hole expression text, so a hole that mutates state can make same-text holes bind the wrong value. Compute the value first:

```csharp
// ST0003 — the last {x} merges with the first and binds the value from before the increment
PostgresSql statement = $"SELECT {x}, {x++}, {x}";

// OK
var previous = x++;
PostgresSql statement = $"SELECT {previous}, {previous}, {x}";
```

ST0003 sees mutations written in the hole itself. It cannot see a method or property getter that changes a variable another hole reads: in `{x} {Bump()} {x}`, where `Bump()` increments `x`, both `{x}` holes still share the first value. Read such values into locals before building the statement.

The analyzer is included automatically when you reference any StringThing package.

## Caching

StringThing caches the SQL template for each call site after the first execution, keyed on `CallerFilePath` + `CallerLineNumber`. Only the parts written in the source are cached: literal text and parameter placeholders. Subsequent calls at the same site skip building that text and resolving parameter names. Cache entries are never evicted — the total number is bounded by the number of unique SQL statements in your compiled code, not by runtime behavior. Each entry is roughly the size of the SQL string plus a small array for parameter metadata.

Spliced fragments and `Sql.Unsafe(...)` text are never cached. They are rendered again on every call, so the same call site can produce different SQL:

```csharp
Task<List<User>> Load(string table, string orderBy) =>
    connection.QueryStringAsync<User>(
        $"SELECT * FROM {Sql.Unsafe(table)} WHERE active = {true} {Sql.Unsafe(orderBy)}");

await Load("users", "ORDER BY name");      // SELECT * FROM users WHERE active = $1 ORDER BY name
await Load("archive", "ORDER BY id DESC"); // SELECT * FROM archive WHERE active = $1 ORDER BY id DESC
```

When using `QueryString<T>`, resolved column ordinals are also cached per `(call site, T)`, along with the column names of the result they were resolved against. On each query the cached ordinals are reused only if the result has exactly the same columns in the same order. Otherwise they are resolved again. This covers a fragment or `Sql.Unsafe(...)` that changes the selected columns or the table, and also identical SQL returning a different layout, such as `SELECT *` against databases whose tables order their columns differently, or a table rebuilt by a migration while the application is running.

## What it is not

Not a driver. Not an ORM. Not a query builder. It sits on top of ADO.NET providers and adds parameterized interpolation they don't have.

## Prior art

- **[`porsager/postgres`](https://github.com/porsager/postgres)** (Node/TS) — tagged template literals as the only query API. The direct inspiration for "interpolation-only, no string escape hatch."
- **[`InterpolatedSql`](https://github.com/Drizin/InterpolatedSql)** — existing .NET library for interpolated SQL parameterization. Uses `FormattableString`, accepts any type at runtime, database-agnostic. StringThing differs by restricting types per provider at compile time.
- **EF Core `FromSqlInterpolated`** — proves the ergonomic model works for .NET developers. StringThing removes the EF dependency.

---

Built by [Immersus Machina](https://www.immersus-machina.com)
