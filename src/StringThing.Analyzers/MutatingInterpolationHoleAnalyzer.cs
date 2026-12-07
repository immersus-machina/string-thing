using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace StringThing.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MutatingInterpolationHoleAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ST0003";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Interpolation hole in SQL changes state",
        "Interpolation hole '{0}' changes state. StringThing deduplicates parameters by expression text, so a mutating hole can bind the wrong value. Compute the value before the interpolated string.",
        "Correctness",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var sqlHandlerBaseTypes = new[]
            {
                context.Compilation.GetTypeByMetadataName("StringThing.Core.SqlStatement`2"),
                context.Compilation.GetTypeByMetadataName("StringThing.Core.SqlFragment`1"),
            }
            .OfType<INamedTypeSymbol>()
            .ToImmutableArray();

        if (sqlHandlerBaseTypes.IsEmpty)
        {
            return;
        }

        context.RegisterOperationAction(
            operationContext => AnalyzeInterpolatedString(operationContext, sqlHandlerBaseTypes),
            OperationKind.InterpolatedString);
    }

    private static void AnalyzeInterpolatedString(
        OperationAnalysisContext context,
        ImmutableArray<INamedTypeSymbol> sqlHandlerBaseTypes)
    {
        var interpolatedString = (IInterpolatedStringOperation)context.Operation;

        if (!IsSqlHandler(HandlerType(interpolatedString), sqlHandlerBaseTypes))
        {
            return;
        }

        if (interpolatedString.Syntax is not InterpolatedStringExpressionSyntax interpolatedStringSyntax
            || interpolatedString.SemanticModel is not { } semanticModel)
        {
            return;
        }

        foreach (var interpolation in interpolatedStringSyntax.Contents.OfType<InterpolationSyntax>())
        {
            var holeOperation = semanticModel.GetOperation(
                WithoutOperationlessWrappers(interpolation.Expression),
                context.CancellationToken);
            if (holeOperation is null || !ChangesState(holeOperation, sqlHandlerBaseTypes))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                interpolation.Expression.GetLocation(),
                interpolation.Expression.ToString()));
        }
    }

    private static ExpressionSyntax WithoutOperationlessWrappers(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case CheckedExpressionSyntax checkedOrUnchecked:
                    expression = checkedOrUnchecked.Expression;
                    break;
                default:
                    return expression;
            }
        }
    }

    private static ITypeSymbol? HandlerType(IInterpolatedStringOperation interpolatedString)
    {
        var parent = interpolatedString.Parent;
        while (parent is IInterpolatedStringAdditionOperation)
        {
            parent = parent.Parent;
        }

        return parent is IInterpolatedStringHandlerCreationOperation handlerCreation
            ? handlerCreation.Type
            : null;
    }

    private static bool IsSqlHandler(ITypeSymbol? handlerType, ImmutableArray<INamedTypeSymbol> sqlHandlerBaseTypes)
    {
        return handlerType is not null && sqlHandlerBaseTypes.Any(baseType => DerivesFrom(handlerType, baseType));
    }

    private static bool ChangesState(IOperation operation, ImmutableArray<INamedTypeSymbol> sqlHandlerBaseTypes)
    {
        switch (operation)
        {
            case IAnonymousFunctionOperation:
            case ILocalFunctionOperation:
                return false;
            case IInterpolatedStringHandlerCreationOperation nestedHandler when IsSqlHandler(nestedHandler.Type, sqlHandlerBaseTypes):
                return false;
            case IIncrementOrDecrementOperation:
            case ICompoundAssignmentOperation:
            case ICoalesceAssignmentOperation:
            case IDeconstructionAssignmentOperation:
                return true;
            case ISimpleAssignmentOperation when !IsInitializerOfNewObject(operation):
                return true;
            case IArgumentOperation argument when PassesExistingVariableByReference(argument):
                return true;
        }

        return operation.ChildOperations.Any(child => ChangesState(child, sqlHandlerBaseTypes));
    }

    private static bool PassesExistingVariableByReference(IArgumentOperation argument)
    {
        return argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out
            && argument.Value is not (IDeclarationExpressionOperation or IDiscardOperation);
    }

    private static bool IsInitializerOfNewObject(IOperation assignment)
    {
        return assignment.Parent is IObjectOrCollectionInitializerOperation or IAnonymousObjectCreationOperation;
    }

    private static bool DerivesFrom(ITypeSymbol type, INamedTypeSymbol baseType)
    {
        var current = type.BaseType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
            {
                return true;
            }

            current = current.BaseType;
        }
        return false;
    }
}
