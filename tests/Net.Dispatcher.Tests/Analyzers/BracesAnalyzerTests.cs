using Net.Dispatcher.CodingRules;
using Microsoft.CodeAnalysis;

namespace Net.Dispatcher.Tests.Analyzers;

public sealed class BracesAnalyzerTests
{
    [Theory]
    [InlineData("if (x) return;")]
    [InlineData("if (x) throw new System.Exception();")]
    [InlineData("while (x) { if (x) break; }")]
    [InlineData("while (x) { if (x) continue; }")]
    [InlineData("if (x) { Work(); }")]
    [InlineData("if (x) { Work(); } else if (!x) { Work(); } else { Work(); }")]
    [InlineData("foreach (var item in new int[0]) { Work(); }")]
    [InlineData("using (var first = new System.IO.MemoryStream()) using (var second = new System.IO.MemoryStream()) { Work(); }")]
    public async Task Allows(string statements) =>
        (await DiagnosticsAsync(statements)).Should().BeEmpty();

    [Theory]
    [InlineData("if (x) Work();")]
    [InlineData("if (x)\n    return;")]
    [InlineData("if (x) return; else Work();")]
    [InlineData("if (x) { Work(); } else Work();")]
    [InlineData("foreach (var item in new int[0]) Work();")]
    [InlineData("for (;;) break;")]
    [InlineData("while (x) Work();")]
    [InlineData("do Work(); while (x);")]
    [InlineData("lock (this) Work();")]
    public async Task Rejects(string statements) =>
        (await DiagnosticsAsync(statements)).Should().NotBeEmpty().And.OnlyContain(diagnostic => diagnostic.Id == BracesAnalyzer.DiagnosticId);

    private static Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(string statements) =>
        AnalyzerRun.DiagnosticsAsync(new BracesAnalyzer(), $$"""
            class Probe
            {
                void Run(bool x)
                {
                    {{statements}}
                }

                void Work() { }
            }
            """);
}
