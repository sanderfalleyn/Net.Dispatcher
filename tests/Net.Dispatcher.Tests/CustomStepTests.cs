using FluentValidation;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.PipelineTestFeatures;

namespace Net.Dispatcher.Tests;

public sealed class CustomStepTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_custom_step_runs_after_validation()
    {
        await using var app = TestApp.Create(configure: options => options.AddStep(typeof(TestSteps.FailingStep<,>)));

        var sendInvalid = () => app.Dispatcher.SendAsync(new Echo.Request(""), CancellationToken);
        var sendValid = () => app.Dispatcher.SendAsync(new Echo.Request("hello"), CancellationToken);

        await sendInvalid.Should().ThrowAsync<ValidationException>();
        (await sendValid.Should().ThrowAsync<InvalidOperationException>()).WithMessage(TestSteps.FailingStepMessage);
    }

    [Fact]
    public async Task A_custom_step_runs_inside_the_transaction_of_a_command()
    {
        await using var app = TestApp.Create(configure: options => options.AddStep(typeof(TestSteps.TransactionReportingStep<,>)));

        var send = () => app.Dispatcher.SendAsync(new AddProbe.Command(Guid.NewGuid()), CancellationToken);

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("In a transaction: True");
    }

    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(TestSteps.FailingStep<Echo.Request, Echo.Response>))]
    [InlineData(typeof(IPipelineStep<,>))]
    public void AddStep_accepts_only_an_open_generic_step_class(Type stepType)
    {
        var add = () => new DispatcherOptions().AddStep(stepType);

        add.Should().Throw<ArgumentException>();
    }
}
