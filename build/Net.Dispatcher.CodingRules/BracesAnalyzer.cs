using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Net.Dispatcher.CodingRules;

/// <summary>
/// Every embedded statement gets braces, except one return, break, continue or throw that follows its if
/// on the same line, without an else: <c>if (todo is null) return;</c>.
/// IDE0011 can only ask for braces always, never or for multi-line bodies, so this rule needs its own analyzer.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BracesAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "CG0001";

    private static readonly DiagnosticDescriptor rule = new(
        DiagnosticId,
        title: "Use braces",
        messageFormat: "Use braces: only a return, break, continue or throw on the line of its if, without an else, may go without them",
        category: "Style",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "See CONTRIBUTING.md.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeIf, SyntaxKind.IfStatement);
        context.RegisterSyntaxNodeAction(AnalyzeElse, SyntaxKind.ElseClause);
        context.RegisterSyntaxNodeAction(
            AnalyzeOtherStatement,
            SyntaxKind.ForStatement,
            SyntaxKind.ForEachStatement,
            SyntaxKind.ForEachVariableStatement,
            SyntaxKind.WhileStatement,
            SyntaxKind.DoStatement,
            SyntaxKind.UsingStatement,
            SyntaxKind.LockStatement,
            SyntaxKind.FixedStatement);
    }

    private static void AnalyzeIf(SyntaxNodeAnalysisContext context)
    {
        var ifStatement = (IfStatementSyntax)context.Node;
        if (ifStatement.Statement is BlockSyntax) return;
        var isLoneJump = ifStatement is { Else: null, Statement: ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax or ThrowStatementSyntax };
        if (isLoneJump && StartsOnLineOf(ifStatement.Statement, ifStatement.CloseParenToken)) return;

        Report(context, ifStatement.Statement);
    }

    private static void AnalyzeElse(SyntaxNodeAnalysisContext context)
    {
        var elseClause = (ElseClauseSyntax)context.Node;
        if (elseClause.Statement is BlockSyntax or IfStatementSyntax) return;

        Report(context, elseClause.Statement);
    }

    private static void AnalyzeOtherStatement(SyntaxNodeAnalysisContext context)
    {
        var body = context.Node switch
        {
            ForStatementSyntax statement => statement.Statement,
            CommonForEachStatementSyntax statement => statement.Statement,
            WhileStatementSyntax statement => statement.Statement,
            DoStatementSyntax statement => statement.Statement,
            UsingStatementSyntax statement => statement.Statement,
            LockStatementSyntax statement => statement.Statement,
            FixedStatementSyntax statement => statement.Statement,
            _ => null,
        };
        if (body is null or BlockSyntax) return;

        // Stacked using and fixed statements share the braces of the innermost one.
        if ((context.Node, body) is (UsingStatementSyntax, UsingStatementSyntax) or (FixedStatementSyntax, FixedStatementSyntax)) return;

        Report(context, body);
    }

    private static bool StartsOnLineOf(SyntaxNode node, SyntaxToken token) =>
        node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition.Line == node.SyntaxTree.GetLineSpan(token.Span).EndLinePosition.Line;

    private static void Report(SyntaxNodeAnalysisContext context, StatementSyntax statement) =>
        context.ReportDiagnostic(Diagnostic.Create(rule, statement.GetLocation()));
}
