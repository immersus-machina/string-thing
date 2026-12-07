using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using StringThing.UnsafeSql;

namespace StringThing.Core;

public abstract class SqlStatement<TNamer, TParameter>
    where TNamer : IParameterNamer
    where TParameter : class
{
    private static readonly ConcurrentDictionary<(string File, int Line), IBuilderTemplate> _cache = new();
    private static readonly ConcurrentDictionary<(string File, int Line, Type RowType), ResolvedOrdinals> _ordinalCache = new();

    private readonly (string File, int Line) _cacheKey;
    private readonly IStatementBuilder _builder;
    private readonly IReadOnlyList<TParameter> _parameters;
    private string? _resolvedSql;

    public SqlStatement(
        int literalLength,
        int formattedCount,
        [CallerFilePath] string filePath = "",
        [CallerLineNumber] int lineNumber = 0)
    {
        _cacheKey = (filePath, lineNumber);

        if (formattedCount == 0)
        {
            _parameters = Array.Empty<TParameter>();
            if (_cache.TryGetValue(_cacheKey, out var template))
            {
                _builder = template.CreateBuilder(null!);
            }
            else
            {
                _builder = new ZeroParamFreshBuilder(_cacheKey);
            }

            return;
        }

        var parameterList = new List<TParameter>(formattedCount);
        _parameters = parameterList;

        if (_cache.TryGetValue(_cacheKey, out var nonZeroTemplate))
        {
            _builder = nonZeroTemplate.CreateBuilder(parameterList);
        }
        else
        {
            _builder = new FreshBuilder(_cacheKey, parameterList);
        }
    }

    internal int[] ResolveOrdinals(DbDataReader reader, Type rowType, string[] mappedColumnNames)
    {
        var ordinalCacheKey = (_cacheKey.File, _cacheKey.Line, rowType);
        if (_ordinalCache.TryGetValue(ordinalCacheKey, out var cached) && cached.MatchesResultColumnsOf(reader))
        {
            return cached.Ordinals;
        }

        var ordinals = new int[mappedColumnNames.Length];
        for (var i = 0; i < mappedColumnNames.Length; i++)
        {
            ordinals[i] = reader.GetOrdinal(mappedColumnNames[i]);
        }

        _ordinalCache[ordinalCacheKey] = new ResolvedOrdinals(ReadResultColumnNames(reader), ordinals);
        return ordinals;
    }

    private static string[] ReadResultColumnNames(DbDataReader reader)
    {
        var resultColumnNames = new string[reader.FieldCount];
        for (var i = 0; i < resultColumnNames.Length; i++)
        {
            resultColumnNames[i] = reader.GetName(i);
        }

        return resultColumnNames;
    }

    private sealed record ResolvedOrdinals(string[] ResultColumnNames, int[] Ordinals)
    {
        public bool MatchesResultColumnsOf(DbDataReader reader)
        {
            if (reader.FieldCount != ResultColumnNames.Length)
            {
                return false;
            }

            for (var i = 0; i < ResultColumnNames.Length; i++)
            {
                if (!string.Equals(reader.GetName(i), ResultColumnNames[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendLiteral(string literalText)
    {
        _builder.AppendLiteral(literalText);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted(UnsafeSqlFragment rawSqlFragment)
    {
        _builder.AppendHole(DeferredHole.ForRawSql(rawSqlFragment.RawText));
    }

    public void AppendFormatted(SqlFragment<TParameter> fragment,
        [CallerArgumentExpression(nameof(fragment))] string? expression = null)
    {
        _builder.AppendHole(DeferredHole.ForFragment(fragment, expression));
    }

    protected void AppendParameter(TParameter parameter, string? expression)
    {
        _builder.AppendParameter(parameter, expression);
    }

    private void EnsureResolved()
    {
        _resolvedSql ??= _builder.GetSql();
    }

    internal string Sql
    {
        get
        {
            EnsureResolved();
            return _resolvedSql!;
        }
    }

    internal IReadOnlyList<TParameter> Parameters
    {
        get
        {
            EnsureResolved();
            return _parameters;
        }
    }

    internal IReadOnlyList<string?> ParameterNames
    {
        get
        {
            EnsureResolved();
            return _builder.GetParameterNames();
        }
    }

    internal IReadOnlyList<string>? CachedPlaceholders
    {
        get
        {
            EnsureResolved();
            return _builder.GetCachedPlaceholders();
        }
    }

    private static int FindDuplicate(List<string?> names, string? expression)
    {
        if (expression is null || MayEvaluateDifferentlyEachTime(expression))
        {
            return -1;
        }

        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], expression, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool MayEvaluateDifferentlyEachTime(string expression) =>
        expression.Contains('(')
        || expression.Contains('=')
        || expression.Contains("++", StringComparison.Ordinal)
        || expression.Contains("--", StringComparison.Ordinal);

    private static void WriteFragmentSql(
        StringBuilder sql,
        List<TParameter> parameters,
        List<string?> resolvedNames,
        SqlFragment<TParameter> fragment,
        string? expression)
    {
        var prefix = SqlFragment<TParameter>.ResolveNamePrefix(expression);
        var elements = fragment.Elements;
        for (var j = 0; j < elements.Count; j++)
        {
            var element = elements[j];
            if (element.TryGetLiteral(out var literalText))
            {
                sql.Append(literalText);
            }
            else if (element.TryGetParameter(out var param, out var nestedExpr))
            {
                var combinedName = SqlFragment<TParameter>.CombineNames(prefix, nestedExpr);
                var existingIndex = FindDuplicate(resolvedNames, combinedName);
                if (existingIndex >= 0)
                {
                    sql.Append(TNamer.WritePlaceholder(existingIndex, combinedName));
                }
                else
                {
                    var paramIndex = parameters.Count;
                    parameters.Add(param);
                    resolvedNames.Add(combinedName);
                    sql.Append(TNamer.WritePlaceholder(paramIndex, combinedName));
                }
            }
        }
    }

    private readonly record struct DeferredHole(SqlFragment<TParameter>? Fragment, string? RawSql, string? Expression)
    {
        public static DeferredHole ForFragment(SqlFragment<TParameter> fragment, string? expression) =>
            new(fragment, null, expression);

        public static DeferredHole ForRawSql(string rawSql) =>
            new(null, rawSql, null);

        public void WriteSql(StringBuilder sql, List<TParameter> parameters, List<string?>? resolvedNames)
        {
            if (Fragment is null)
            {
                sql.Append(RawSql);
            }
            else
            {
                WriteFragmentSql(sql, parameters, resolvedNames!, Fragment, Expression);
            }
        }
    }

    private interface IStatementBuilder
    {
        void AppendLiteral(string text);
        void AppendParameter(TParameter parameter, string? expression);
        void AppendHole(DeferredHole hole);
        string GetSql();
        IReadOnlyList<string?> GetParameterNames();
        IReadOnlyList<string>? GetCachedPlaceholders();
    }

    private interface IBuilderTemplate
    {
        IStatementBuilder CreateBuilder(List<TParameter> parameters);
    }

    private sealed class FreshBuilder : IStatementBuilder
    {
        private readonly (string File, int Line) _cacheKey;
        private readonly List<TParameter> _parameters;

        private enum SegmentKind : byte { Literal, Parameter, Hole }
        private readonly List<(SegmentKind Kind, int Index)> _segments = [];
        private readonly List<string> _literals = [];
        private readonly List<(TParameter Parameter, string? Expression)> _staticParams = [];
        private readonly List<DeferredHole> _deferredHoles = [];
        private List<string?>? _resolvedNames;

        public FreshBuilder((string File, int Line) cacheKey, List<TParameter> parameters)
        {
            _cacheKey = cacheKey;
            _parameters = parameters;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendLiteral(string text)
        {
            _segments.Add((SegmentKind.Literal, _literals.Count));
            _literals.Add(text);
        }

        public void AppendParameter(TParameter parameter, string? expression)
        {
            _segments.Add((SegmentKind.Parameter, _staticParams.Count));
            _staticParams.Add((parameter, expression));
        }

        public void AppendHole(DeferredHole hole)
        {
            _segments.Add((SegmentKind.Hole, _deferredHoles.Count));
            _deferredHoles.Add(hole);
        }

        public string GetSql()
        {
            var staticNames = new List<string?>(_staticParams.Count);
            var slotIndices = new int[_staticParams.Count];
            var slotAdded = new bool[_staticParams.Count];

            for (var i = 0; i < _staticParams.Count; i++)
            {
                var (param, expr) = _staticParams[i];
                var existing = FindDuplicate(staticNames, expr);
                if (existing >= 0)
                {
                    slotIndices[i] = existing;
                    slotAdded[i] = false;
                }
                else
                {
                    slotIndices[i] = _parameters.Count;
                    slotAdded[i] = true;
                    _parameters.Add(param);
                    staticNames.Add(expr);
                }
            }

            _resolvedNames = new List<string?>(staticNames);

            var hasHoles = _deferredHoles.Count > 0;
            var sql = new StringBuilder();
            StringBuilder? segmentBuilder = hasHoles ? new StringBuilder() : null;
            List<string>? sqlSegments = hasHoles ? new(_deferredHoles.Count + 1) : null;
            var placeholders = new string[_parameters.Count];
            var staticCursor = 0;

            for (var i = 0; i < _segments.Count; i++)
            {
                var (kind, index) = _segments[i];
                switch (kind)
                {
                    case SegmentKind.Literal:
                        sql.Append(_literals[index]);
                        segmentBuilder?.Append(_literals[index]);
                        break;

                    case SegmentKind.Parameter:
                    {
                        var paramIndex = slotIndices[staticCursor];
                        var placeholder = TNamer.WritePlaceholder(
                            paramIndex,
                            _staticParams[staticCursor].Expression);
                        sql.Append(placeholder);
                        segmentBuilder?.Append(placeholder);
                        if (slotAdded[staticCursor])
                        {
                            placeholders[paramIndex] = placeholder;
                        }

                        staticCursor++;
                        break;
                    }

                    case SegmentKind.Hole:
                    {
                        sqlSegments!.Add(segmentBuilder!.ToString());
                        segmentBuilder.Clear();
                        _deferredHoles[index].WriteSql(sql, _parameters, _resolvedNames);
                        break;
                    }
                }
            }

            if (!hasHoles)
            {
                var sqlText = sql.ToString();
                _cache.TryAdd(_cacheKey, new StaticTemplate(sqlText, slotAdded, staticNames.ToArray(), placeholders));
                return sqlText;
            }

            sqlSegments!.Add(segmentBuilder!.ToString());
            var placeholdersIndependentOfHoles = _deferredHoles.TrueForAll(hole => hole.Fragment is null);
            _cache.TryAdd(_cacheKey, new DynamicTemplate(
                sqlSegments.ToArray(),
                slotAdded,
                staticNames.ToArray(),
                placeholdersIndependentOfHoles ? placeholders : null));
            return sql.ToString();
        }

        public IReadOnlyList<string?> GetParameterNames() => _resolvedNames ?? [];

        public IReadOnlyList<string>? GetCachedPlaceholders() => null;
    }

    private sealed class StaticTemplate(
        string sqlText,
        bool[] slotAdded,
        string?[] parameterNames,
        string[] placeholders) : IBuilderTemplate
    {
        public IStatementBuilder CreateBuilder(List<TParameter> parameters) =>
            new StaticReplayBuilder(sqlText, slotAdded, parameterNames, placeholders, parameters);
    }

    private sealed class StaticReplayBuilder(
        string sqlText,
        bool[] slotAdded,
        string?[] parameterNames,
        string[] placeholders,
        List<TParameter> parameters) : IStatementBuilder
    {
        private int _cursor;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendLiteral(string text) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendParameter(TParameter parameter, string? expression)
        {
            if (slotAdded[_cursor++])
            {
                parameters.Add(parameter);
            }
        }

        public void AppendHole(DeferredHole hole) { }

        public string GetSql() => sqlText;

        public IReadOnlyList<string?> GetParameterNames() => parameterNames;

        public IReadOnlyList<string> GetCachedPlaceholders() => placeholders;
    }

    private sealed class DynamicTemplate(
        string[] sqlSegments,
        bool[] staticSlotAdded,
        string?[] staticParameterNames,
        string[]? placeholdersWhenHolesAreRawSqlOnly) : IBuilderTemplate
    {
        public IStatementBuilder CreateBuilder(List<TParameter> parameters) =>
            new DynamicReplayBuilder(
                sqlSegments,
                staticSlotAdded,
                staticParameterNames,
                placeholdersWhenHolesAreRawSqlOnly,
                parameters);
    }

    private sealed class DynamicReplayBuilder : IStatementBuilder
    {
        private readonly string[] _sqlSegments;
        private readonly bool[] _staticSlotAdded;
        private readonly string?[] _staticParameterNames;
        private readonly string[]? _placeholdersWhenHolesAreRawSqlOnly;
        private readonly List<TParameter> _parameters;
        private int _staticCursor;
        private readonly List<DeferredHole> _deferredHoles = [];
        private List<string?>? _resolvedNames;

        public DynamicReplayBuilder(
            string[] sqlSegments,
            bool[] staticSlotAdded,
            string?[] staticParameterNames,
            string[]? placeholdersWhenHolesAreRawSqlOnly,
            List<TParameter> parameters)
        {
            _sqlSegments = sqlSegments;
            _staticSlotAdded = staticSlotAdded;
            _staticParameterNames = staticParameterNames;
            _placeholdersWhenHolesAreRawSqlOnly = placeholdersWhenHolesAreRawSqlOnly;
            _parameters = parameters;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendLiteral(string text) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendParameter(TParameter parameter, string? expression)
        {
            if (_staticSlotAdded[_staticCursor++])
            {
                _parameters.Add(parameter);
            }
        }

        public void AppendHole(DeferredHole hole)
        {
            _deferredHoles.Add(hole);
        }

        public string GetSql()
        {
            if (_placeholdersWhenHolesAreRawSqlOnly is null)
            {
                _resolvedNames = new List<string?>(_staticParameterNames);
            }

            var sql = new StringBuilder();
            for (var i = 0; i < _sqlSegments.Length; i++)
            {
                sql.Append(_sqlSegments[i]);
                if (i < _deferredHoles.Count)
                {
                    _deferredHoles[i].WriteSql(sql, _parameters, _resolvedNames);
                }
            }

            return sql.ToString();
        }

        public IReadOnlyList<string?> GetParameterNames() =>
            (IReadOnlyList<string?>?)_resolvedNames ?? _staticParameterNames;

        public IReadOnlyList<string>? GetCachedPlaceholders() => _placeholdersWhenHolesAreRawSqlOnly;
    }

    private sealed class ZeroParamFreshBuilder : IStatementBuilder
    {
        private readonly (string File, int Line) _cacheKey;
        private string? _sql;

        public ZeroParamFreshBuilder((string File, int Line) cacheKey)
        {
            _cacheKey = cacheKey;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendLiteral(string text) => _sql = _sql is null ? text : string.Concat(_sql, text);

        public void AppendParameter(TParameter parameter, string? expression) { }

        public void AppendHole(DeferredHole hole) { }

        public string GetSql()
        {
            var sqlText = _sql ?? string.Empty;
            _cache.TryAdd(_cacheKey, new ZeroParamTemplate(sqlText));
            return sqlText;
        }

        public IReadOnlyList<string?> GetParameterNames() => [];

        public IReadOnlyList<string>? GetCachedPlaceholders() => null;
    }

    private sealed class ZeroParamTemplate : IBuilderTemplate
    {
        private readonly IStatementBuilder _sharedBuilder;

        public ZeroParamTemplate(string sql)
        {
            _sharedBuilder = new ZeroParamBuilder(sql);
        }

        public IStatementBuilder CreateBuilder(List<TParameter> parameters) => _sharedBuilder;
    }

    private sealed class ZeroParamBuilder(string sql) : IStatementBuilder
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AppendLiteral(string text) { }

        public void AppendParameter(TParameter parameter, string? expression) { }

        public void AppendHole(DeferredHole hole) { }

        public string GetSql() => sql;

        public IReadOnlyList<string?> GetParameterNames() => [];

        public IReadOnlyList<string>? GetCachedPlaceholders() => null;
    }
}
