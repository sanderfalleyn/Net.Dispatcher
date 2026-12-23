using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Net.Dispatcher.CodingRules;

/// <summary>
/// <c>var</c> for a local whose initializer is a lambda, an anonymous method or a method group, whenever <c>var</c>
/// gives it the same type: <c>var next = () => HandleAsync(request);</c>.
/// IDE0007 skips these initializers; this rule covers them. Where <c>var</c> would change the type, as with
/// <c>Expression&lt;Func&lt;int&gt;&gt; e = () => 1;</c>, the explicit type stays.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class VarAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "CG0002";

    private static readonly DiagnosticDescriptor rule = new(
        DiagnosticId,
        title: "Use var",
        messageFormat: "Use 'var' instead of '{0}'",
        category: "Style",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "See CONTRIBUTING.md.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeLocalDeclaration, SyntaxKind.LocalDeclarationStatement);
    }

    private static void AnalyzeLocalDeclaration(SyntaxNodeAnalysisContext context)
    {
        var statement = (LocalDeclarationStatementSyntax)context.Node;
        if (statement is { IsConst: true } or { Declaration.Type.IsVar: true } or { Declaration.Variables.Count: not 1 }) return;
        if (statement.Declaration.Variables[0].Initializer?.Value is not { } value) return;
        if (!IsFunction(value, context.SemanticModel, context.CancellationToken)) return;

        // Bind the same statement with var in place of the type, and compare the types.
        var withVar = statement.WithDeclaration(
            statement.Declaration.WithType(SyntaxFactory.IdentifierName("var").WithTriviaFrom(statement.Declaration.Type)));
        if (!context.SemanticModel.TryGetSpeculativeSemanticModel(statement.SpanStart, withVar, out var speculativeModel)) return;

        var declaredType = context.SemanticModel.GetTypeInfo(statement.Declaration.Type, context.CancellationToken).Type;
        var inferredType = (speculativeModel.GetDeclaredSymbol(withVar.Declaration.Variables[0], context.CancellationToken) as ILocalSymbol)?.Type;
        if (declaredType is null || !SymbolEqualityComparer.Default.Equals(declaredType, inferredType)) return;

        context.ReportDiagnostic(Diagnostic.Create(rule, statement.Declaration.Type.GetLocation(), statement.Declaration.Type.ToString()));
    }

    // Every other initializer is IDE0007's.
    private static bool IsFunction(ExpressionSyntax value, SemanticModel semanticModel, CancellationToken cancellationToken) => value switch
    {
        AnonymousFunctionExpressionSyntax => true,
        IdentifierNameSyntax or GenericNameSyntax or MemberAccessExpressionSyntax => semanticModel.GetSymbolInfo(value, cancellationToken).Symbol is IMethodSymbol,
        _ => false,
    };
}
