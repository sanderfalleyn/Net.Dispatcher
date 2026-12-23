using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Net.Dispatcher.Analyzers;

/// <summary>
/// The startup checks of the Dispatcher, while you type. It reports per type and not at the end of the compilation, because
/// an editor shows only those as you go.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FeatureAnalyzer : DiagnosticAnalyzer
{
    private static readonly SymbolDisplayFormat contractFormat = SymbolDisplayFormat.CSharpShortErrorMessageFormat;

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Rules.NoHandler, Rules.SeveralHandlers, Rules.NoAuthorization, Rules.SendsRequests, Rules.NoEventHandler];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (DispatcherTypes.Of(start.Compilation) is not { } known) return;

            var features = new Features(start.Compilation.Assembly, known);
            start.RegisterSymbolAction(symbol => Analyze(symbol, known, features), SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context, DispatcherTypes known, Features features)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (!DispatcherTypes.IsConcrete(type) || type.AllInterfaces.IsEmpty) return;

        if (known.HandlerContractOf(type) is { } expected)
        {
            AnalyzeRequest(context, type, expected, known, features.Map(context.CancellationToken));
        }

        if (known.Event is { } @event && type.AllInterfaces.Contains(@event, SymbolEqualityComparer.Default) && !features.Map(context.CancellationToken).IsHandled(type))
        {
            Report(context, Rules.NoEventHandler, type, NameOf(type));
        }

        if (type.AllInterfaces.Any(known.RunsInsideTheDispatcher))
        {
            AnalyzeConstructors(context, type, known);
        }
    }

    private static void AnalyzeRequest(SymbolAnalysisContext context, INamedTypeSymbol request, INamedTypeSymbol expected, DispatcherTypes known, FeatureMap features)
    {
        var handlers = features.HandlersOf(request);
        var matching = handlers.Where(handler => DispatcherTypes.Fits(handler.Contract, expected)).ToList();
        if (matching.Count is 0)
        {
            var wrongKind = string.Join(", ", handlers.Select(handler => $"{NameOf(handler.Handler)} : {handler.Contract.ToDisplayString(contractFormat)}"));
            Report(context, Rules.NoHandler, request, NameOf(request), expected.ToDisplayString(contractFormat), wrongKind is "" ? "" : $", instead of {wrongKind}");
        }

        if (matching.Count > 1)
        {
            Report(context, Rules.SeveralHandlers, request, NameOf(request), matching.Count, string.Join(", ", matching.Select(handler => NameOf(handler.Handler))));
        }

        if (!features.HasAuthorizationProvider && !known.StatesAuthorization(request))
        {
            Report(context, Rules.NoAuthorization, request, NameOf(request));
        }
    }

    private static void AnalyzeConstructors(SymbolAnalysisContext context, INamedTypeSymbol type, DispatcherTypes known)
    {
        foreach (var parameter in type.InstanceConstructors.SelectMany(constructor => constructor.Parameters))
        {
            if (known.Dispatcher is { } dispatcher && SymbolEqualityComparer.Default.Equals(parameter.Type, dispatcher))
            {
                Report(context, Rules.SendsRequests, parameter, NameOf(type));
            }
        }
    }

    private static void Report(SymbolAnalysisContext context, DiagnosticDescriptor rule, ISymbol symbol, params object[] arguments) =>
        context.ReportDiagnostic(Diagnostic.Create(rule, symbol.Locations[0], arguments));

    // "CreateTodo.Command", as the Dispatcher names it.
    private static string NameOf(INamedTypeSymbol type) => type.ContainingType is { } feature ? $"{feature.Name}.{type.Name}" : type.Name;

    /// <summary>
    /// One walk per compilation, and only when it has a Request or an event. An editor asks again and again, and cancels: each
    /// walk uses the token of the one that asks, and only a finished one is kept.
    /// </summary>
    private sealed class Features(IAssemblySymbol assembly, DispatcherTypes known)
    {
        private FeatureMap? map;

        public FeatureMap Map(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref map) is { } done) return done;

            var walked = FeatureMap.Of(assembly, known, cancellationToken);
            return Interlocked.CompareExchange(ref map, walked, null) ?? walked;
        }
    }
}
