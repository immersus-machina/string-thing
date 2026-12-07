using System.Runtime.CompilerServices;
using StringThing.UnsafeSql;


namespace StringThing.Core;

/// <summary>
/// A composable SQL fragment that captures parameters for splicing into a <see cref="SqlStatement{TNamer, TParameter}"/>.
/// </summary>
public class SqlFragment<TParameter> where TParameter : class
{
    private List<SqlElement<TParameter>> _elements;

    internal SqlFragment(int literalLength, int formattedCount)
    {
        _elements = new List<SqlElement<TParameter>>((formattedCount * 2) + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendLiteral(string literalText)
    {
        _elements.Add(SqlElement<TParameter>.Literal(literalText));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted(UnsafeSqlFragment rawSqlFragment)
    {
        _elements.Add(SqlElement<TParameter>.Literal(rawSqlFragment.RawText));
    }

    public void AppendFormatted(SqlFragment<TParameter> nestedFragment,
        [CallerArgumentExpression(nameof(nestedFragment))] string? expression = null)
    {
        var nestedElements = nestedFragment.Elements;
        var prefix = ResolveNamePrefix(expression);
        for (var i = 0; i < nestedElements.Count; i++)
        {
            var element = nestedElements[i];
            if (element.TryGetLiteral(out _))
            {
                _elements.Add(element);
            }
            else if (element.TryGetParameter(out var parameter, out var nestedExpression))
            {
                var combinedName = CombineNames(prefix, nestedExpression);
                _elements.Add(SqlElement<TParameter>.Param(parameter, combinedName));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected void RecordParameter(TParameter parameter, string? capturedExpression)
    {
        _elements.Add(SqlElement<TParameter>.Param(parameter, capturedExpression));
    }

    internal static string? ResolveNamePrefix(string? capturedExpression)
    {
        if (capturedExpression is null ||
            capturedExpression.Contains('('))
        {
            return null;
        }
        return capturedExpression;
    }

    internal static string? CombineNames(string? prefix, string? innerName)
    {
        if (prefix is null || innerName is null)
        {
            return null;
        }

        return $"{prefix}.{innerName}";
    }

    internal static void AppendRowElements(List<SqlElement<TParameter>> elements, SqlFragment<TParameter> row, int rowIndex)
    {
        var rowElements = row.Elements;
        for (var i = 0; i < rowElements.Count; i++)
        {
            var element = rowElements[i];
            if (element.TryGetParameter(out var parameter, out var capturedExpression))
            {
                var rowQualifiedName = capturedExpression is null ? null : $"[{rowIndex}].{capturedExpression}";
                elements.Add(SqlElement<TParameter>.Param(parameter, rowQualifiedName));
            }
            else
            {
                elements.Add(element);
            }
        }
    }

    internal static SqlFragment<TParameter> CreateRecording(List<SqlElement<TParameter>> elements)
    {
        return new SqlFragment<TParameter>(0, 0) { _elements = elements };
    }

    internal IReadOnlyList<SqlElement<TParameter>> Elements => _elements;
}
