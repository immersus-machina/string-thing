# StringThing

Compile-time type-safe interpolated SQL for .NET. Built on C# 10 interpolated string handlers.

## Project structure

- `src/StringThing.Core/` — `SqlStatement<TNamer, TParameter>`, `SqlFragment<TParameter>`, `SqlElement<TParameter>`, `IParameterNamer`, `UnsafeSql` (namespace: `StringThing.Core`)
- `src/StringThing.Npgsql/` — `PostgresSql`, `PostgresValue`, Postgres-specific overloads (namespace: `StringThing.Npgsql`)
- `src/StringThing.SqlClient/` — `SqlServerSql`, `SqlServerValue` (namespace: `StringThing.SqlClient`)
- `src/StringThing.MySql/` — `MySql`, `MySqlValue` (namespace: `StringThing.MySql`)
- `src/StringThing.Sqlite/` — `SqliteSql`, `SqliteValue` (namespace: `StringThing.Sqlite`)
- `src/StringThing.Core/Aot/` — `IStringThingRow<TSelf>` interface and `[StringThingRow]` attribute (namespace: `StringThing.Aot`); each provider's `<Provider>ResultExtensions.cs` houses `QueryString<T>`, `ExecuteString`, etc. constrained on `IStringThingRow<T>`
- `src/StringThing.Analyzers/` — Roslyn analyzer (targets `netstandard2.0`), ships `ST0001`, `ST0002`, `ST0003`
- `src/StringThing.Aot.Generator/` — Roslyn incremental source generator (targets `netstandard2.0`), emits `IStringThingRow<T>` implementations for `[StringThingRow]`-marked types. Ships in `analyzers/dotnet/cs/` of each provider package
- `test/` — one test project per library, xUnit v3, runs via `dotnet run`
- `benchmarks/StringThing.Benchmarks/` — BenchmarkDotNet, SQLite in-memory

## Analyzer: ST0001

`SqlStatement` caches interpolated string templates keyed on `(CallerFilePath, CallerLineNumber)`. Two handler invocations on the same source line share a cache key, causing silent incorrect parameter binding. The analyzer `ST0001` makes this a compile error.

## Analyzer: ST0003

Parameters inside one statement or fragment are deduplicated by hole expression text. A hole that changes state (`{x++}`, `{x = 5}`, `{x ??= y}`) lets same-text holes carry different values that still merge into one parameter. `ST0003` makes a hole in a `SqlStatement`/`SqlFragment` interpolated string a compile error when its expression contains an increment, decrement, assignment, compound or `??=` assignment, deconstruction assignment, or a `ref`/`out` argument that passes an existing variable.

Deliberately not flagged: code inside lambdas and local functions (it does not run as part of the hole), object/collection initializer and anonymous-object member assignments (they initialize a new object), `out var`/`out _` (they declare rather than mutate), and holes of a nested SQL statement/fragment (analyzed on their own). Mutations hidden inside a called method or property getter (`{x} {Bump()} {x}`) are not detectable and remain a documented limitation.

The analyzers are wired to all projects in the solution via `Directory.Build.props`. For NuGet distribution, include the analyzer DLL under `analyzers/dotnet/cs/` in the package.

## Caching invariants

- The per-call-site template caches only what is written in the source: literal text, parameter placeholders, and deduplication decisions. Anything whose content can change between calls (fragment holes, `Sql.Unsafe` text) must be a deferred hole re-rendered on every call, never an `AppendLiteral`.
- Placeholders stay cacheable when every hole is raw `Sql.Unsafe` text, because raw text adds no parameters. A fragment hole disables placeholder caching.
- Cached column ordinals are reused only after the reader's column names match the layout they were resolved against. Never key reuse on the call site or SQL text alone.
- Regression tests for caching must call one call site at least twice with different inputs (route the calls through a helper method).

## Build and test

```
dotnet build
dotnet run --project test/StringThing.Npgsql.Tests
```

Target framework: `net10.0`. SDK pinned in `global.json` (10.0 feature band).

- Package versions live only in `Directory.Packages.props` (central package management). `PackageReference` items carry no `Version`.
- Warnings are errors. Library projects use `AnalysisLevel` `latest-recommended`; `test/` and `benchmarks/` use the default `latest`. Code style rules with a severity in `.editorconfig` are enforced in build.
- NuGet vulnerability warnings (`NU1901`–`NU1904`) stay warnings so a new advisory does not break unrelated builds.

## Code style

The code must be self-documenting. Favor clarity from identifiers, types, and structure rather than from comments.

- **Verbose, descriptive identifiers. No acronyms.** `parameterBuffer` over `paramBuf`, `interpolatedStringHandler` over `isHandler`. Industry-universal abbreviations are allowed (`Sql`, `Http`, `Url`).
- **Comments are forbidden except for unobvious business logic.** Do not write comments that restate what the code plainly does. Write a comment only when there is a reason behind the code that cannot be expressed _in_ the code — a platform quirk, a performance trick with surprising semantics, a workaround for a specific bug, a business rule that cannot be named.
- **XML documentation comments on public API members are allowed** but must be short and functional (one or two sentences). They are API documentation, not explanations.
- When editing existing code that has long explanatory comments, strip them.

## Test conventions

Tests live under `test/`, one project per library being tested, named `{ProjectUnderTest}.Tests.csproj`. The test framework is **xUnit v3** (`xunit.v3` package only — neither `Microsoft.NET.Test.Sdk` nor `xunit.runner.visualstudio` is required, because xUnit v3 ships its own in-process runner that runs via `dotnet run`).

Test code follows different conventions than production code. The "no comments" rule from the production code style does **not** apply to tests; tests get an explicit exception for structural Arrange/Act/Assert markers.

- **`// Arrange`, `// Act`, and `// Assert` comments mark the sections that exist.** Each section that has actual code gets its corresponding comment. Omit the comment for any section that has no code — if a test has no arrange step, it begins with `// Act`. The comments are structural markers for sections that exist, not placeholders for sections that don't.
- **Test names follow `SubjectMethod_WhenCondition_ExpectedOutcome`**, in PascalCase with underscores between the three sections. The test class already names the type, so SubjectMethod names the specific method under test. For general behavior tests where no single method is the subject, SubjectMethod can be omitted (e.g. `WhenInterpolatingSingleInteger_CapturesAsDollarOnePlaceholder`). For specific method tests, include it (e.g. `Dispose_WhenCalledTwice_DoesNotThrow`).
- **Expected values are declared in the Assert section**, not in Arrange. Inputs belong to Arrange; expected outputs belong with the assertion that uses them. When the expected value depends on Arrange variables, reference them rather than duplicating literals.
