using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace StringThing.Analyzers.Tests;

public class MutatingInterpolationHoleAnalyzerTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private const string StubTypes = """
        using System.Runtime.CompilerServices;

        namespace StringThing.Core
        {
            public abstract class SqlStatement<TNamer, TParameter>
                where TNamer : class
                where TParameter : class
            {
                public SqlStatement(
                    int literalLength,
                    int formattedCount,
                    [CallerFilePath] string filePath = "",
                    [CallerLineNumber] int lineNumber = 0) { }

                public void AppendLiteral(string text) { }
                public void AppendFormatted<T>(T value) { }
            }

            public class SqlFragment<TParameter> where TParameter : class
            {
                public SqlFragment(int literalLength, int formattedCount) { }
                public void AppendLiteral(string text) { }
                public void AppendFormatted<T>(T value) { }
            }
        }

        namespace TestApp
        {
            public class TestNamer { }
            public class TestParameter { }

            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public sealed class TestSql : StringThing.Core.SqlStatement<TestNamer, TestParameter>
            {
                public TestSql(
                    int literalLength,
                    int formattedCount,
                    [System.Runtime.CompilerServices.CallerFilePath] string filePath = "",
                    [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0)
                    : base(literalLength, formattedCount, filePath, lineNumber) { }
            }

            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public sealed class TestFragment : StringThing.Core.SqlFragment<TestParameter>
            {
                public TestFragment(int literalLength, int formattedCount)
                    : base(literalLength, formattedCount) { }
            }

            public class Point
            {
                public int X { get; set; }
            }
        }
        """;

    private static CSharpAnalyzerTest<MutatingInterpolationHoleAnalyzer, DefaultVerifier> CreateTest(
        string testCode,
        params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<MutatingInterpolationHoleAnalyzer, DefaultVerifier>
        {
            TestCode = testCode,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        return test;
    }

    private static string Program(string body) => StubTypes + $$"""

        namespace TestApp
        {
            class Program
            {
                static int Get() => 1;

                static void Execute(TestSql statement) { }

                static void Run(int x, int y, int? maybe)
                {
                    {{body}}
                }
            }
        }
        """;

    private static DiagnosticResult ExpectedDiagnostic(string holeText) =>
        new DiagnosticResult(MutatingInterpolationHoleAnalyzer.DiagnosticId, DiagnosticSeverity.Error)
            .WithLocation(0)
            .WithArguments(holeText);

    [Theory]
    [InlineData("x++")]
    [InlineData("++x")]
    [InlineData("x--")]
    [InlineData("--x")]
    [InlineData("x = 5")]
    [InlineData("x += 1")]
    [InlineData("maybe ??= y")]
    [InlineData("(x, y) = (y, x)")]
    [InlineData("(x = 5)")]
    [InlineData("(x += 1)")]
    [InlineData("((x++))")]
    [InlineData("(x > 0 ? x++ : 0)")]
    [InlineData("checked(x++)")]
    [InlineData("System.Threading.Interlocked.Increment(ref x)")]
    [InlineData("int.TryParse(\"5\", out x)")]
    public async Task WhenStatementHoleChangesState_ReportsDiagnostic(string holeText)
    {
        // Arrange
        var testCode = Program($$$"""TestSql statement = $"SELECT {x} {{|#0:{{{holeText}}}|}} {x}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic(holeText)).RunAsync(CancellationToken);
    }

    [Theory]
    [InlineData("x++")]
    [InlineData("++x")]
    [InlineData("x--")]
    [InlineData("--x")]
    [InlineData("x = 5")]
    [InlineData("x += 1")]
    [InlineData("maybe ??= y")]
    [InlineData("(x, y) = (y, x)")]
    [InlineData("(x = 5)")]
    [InlineData("(x += 1)")]
    [InlineData("((x++))")]
    [InlineData("(x > 0 ? x++ : 0)")]
    [InlineData("checked(x++)")]
    [InlineData("System.Threading.Interlocked.Increment(ref x)")]
    [InlineData("int.TryParse(\"5\", out x)")]
    public async Task WhenFragmentHoleChangesState_ReportsDiagnostic(string holeText)
    {
        // Arrange
        var testCode = Program($$$"""TestFragment fragment = $"{x} {{|#0:{{{holeText}}}|}} {x}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic(holeText)).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutationIsNestedInsideHoleExpression_ReportsDiagnostic()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {x} {{|#0:Get() + x++|}} {x}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("Get() + x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutatingHoleIsInCastInterpolatedString_ReportsDiagnostic()
    {
        // Arrange
        var testCode = Program("""var statement = (TestSql)$"SELECT {x} {{|#0:x++|}}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutatingHoleIsInInterpolatedStringPassedAsArgument_ReportsDiagnostic()
    {
        // Arrange
        var testCode = Program("""Execute($"SELECT {x} {{|#0:x++|}}");""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutatingHoleIsInRawInterpolatedString_ReportsDiagnostic()
    {
        // Arrange
        var testCode = Program(""""TestSql statement = $"""SELECT {x} {{|#0:x++|}}""";"""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutatingHoleIsInConcatenatedInterpolatedStrings_ReportsDiagnostic()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {x} " + $"{{|#0:x++|}}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenSeveralHolesChangeState_ReportsEachHole()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {{|#0:x++|}} {{|#1:y = 2|}}";""");

        // Assert
        await CreateTest(
            testCode,
            ExpectedDiagnostic("x++"),
            new DiagnosticResult(MutatingInterpolationHoleAnalyzer.DiagnosticId, DiagnosticSeverity.Error)
                .WithLocation(1)
                .WithArguments("y = 2")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutationIsInNestedSqlFragment_ReportsOnlyTheInnerHole()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {x} {(TestFragment)$"{{|#0:x++|}}"} {x}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("x++")).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenMutationIsInNestedPlainString_ReportsTheSqlHole()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {x} {{|#0:$"{x++}"|}} {x}";""");

        // Assert
        await CreateTest(testCode, ExpectedDiagnostic("$\"{x++}\"")).RunAsync(CancellationToken);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("x + 1")]
    [InlineData("x == y")]
    [InlineData("Get()")]
    [InlineData("maybe ?? y")]
    [InlineData("new Point { X = x }.X")]
    [InlineData("new { Value = x }.Value")]
    [InlineData("((System.Func<int, int>)(value => value += 1))(x)")]
    [InlineData("Local(x)")]
    [InlineData("int.TryParse(\"5\", out _)")]
    public async Task WhenHoleDoesNotChangeState_NoDiagnostic(string holeText)
    {
        // Arrange
        var testCode = Program($$"""
            TestSql statement = $"SELECT {x} {{{holeText}}} {x}";
                    TestFragment fragment = $"{x} {{{holeText}}} {x}";
                    static int Local(int value)
                    {
                        value++;
                        return value;
                    }
            """);

        // Assert
        await CreateTest(testCode).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenHoleDeclaresOutVariable_NoDiagnostic()
    {
        // Arrange
        var testCode = Program("""TestSql statement = $"SELECT {x} {int.TryParse("5", out var parsed)} {x}";""");

        // Assert
        await CreateTest(testCode).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenPlainStringHoleChangesState_NoDiagnostic()
    {
        // Arrange
        var testCode = Program("""string text = $"SELECT {x} {x++} {x}";""");

        // Assert
        await CreateTest(testCode).RunAsync(CancellationToken);
    }

    [Fact]
    public async Task WhenProjectDoesNotReferenceStringThing_NoDiagnostic()
    {
        // Arrange
        var testCode = """
            class Program
            {
                static void Main()
                {
                    var x = 1;
                    var text = $"{x} {x++} {x}";
                }
            }
            """;

        // Assert
        await CreateTest(testCode).RunAsync(CancellationToken);
    }
}
