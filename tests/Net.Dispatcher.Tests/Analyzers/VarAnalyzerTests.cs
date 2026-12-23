using Net.Dispatcher.CodingRules;
using Microsoft.CodeAnalysis;

namespace Net.Dispatcher.Tests.Analyzers;

public sealed class VarAnalyzerTests
{
    [Theory]
    [InlineData("var next = () => 1;")]
    [InlineData("var work = Work;")]
    [InlineData("int number = 5;")] // IDE0007's case, not CG0002's
    [InlineData("Func<int, int> next = x => x + 1;")] // untyped parameter: var cannot infer a type
    [InlineData("Func<object> next = () => \"text\";")] // var would make it Func<string>
    [InlineData("Expression<Func<int>> expression = () => 1;")] // var would make it a delegate
    [InlineData("Func<int> next = Number;")] // overloaded method group: var cannot infer a type
    public async Task Allows(string statement) =>
        (await DiagnosticsAsync(statement)).Should().BeEmpty();

    [Theory]
    [InlineData("Func<int> next = () => 1;")]
    [InlineData("Func<int, int> next = (int x) => x + 1;")]
    [InlineData("Action work = Work;")]
    [InlineData("Action work = this.Work;")]
    public async Task Rejects(string statement) =>
        (await DiagnosticsAsync(statement)).Should().ContainSingle().Which.Id.Should().Be(VarAnalyzer.DiagnosticId);

    private static Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(string statement) =>
        AnalyzerRun.DiagnosticsAsync(new VarAnalyzer(), $$"""
            using System;
            using System.Linq.Expressions;

            class Probe
            {
                void Run()
                {
                    {{statement}}
                }

                void Work() { }

                int Number() => 1;

                int Number(int x) => x;
            }
            """);
}
