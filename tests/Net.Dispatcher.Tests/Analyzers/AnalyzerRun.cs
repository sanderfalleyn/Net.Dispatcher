using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Net.Dispatcher.Tests.Analyzers;

/// <summary>Compiles a piece of source and returns what one analyzer reports on it.</summary>
internal static class AnalyzerRun
{
    private static readonly MetadataReference[] references =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
    ];

    /// <summary>Everything this test runs with: .NET, ASP.NET Core and Net.Dispatcher.</summary>
    public static IReadOnlyList<MetadataReference> AllReferences { get; } =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path))];

    public static async Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(DiagnosticAnalyzer analyzer, string source, IReadOnlyList<MetadataReference>? with = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "Probe",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: cancellationToken)],
            with ?? references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // Code that does not compile would make a rule pass for the wrong reason.
        compilation.GetDiagnostics(cancellationToken).Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        return await compilation.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync(cancellationToken);
    }
}
