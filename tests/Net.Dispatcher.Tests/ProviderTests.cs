using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.PipelineTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>What the core does without a transaction provider or without FluentValidation, and how it combines them.</summary>
public sealed class ProviderTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Without_a_provider_a_command_gets_no_transaction()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithFluentValidation());
        var id = Guid.NewGuid();

        var send = () => app.Dispatcher.SendAsync(new InsertProbe.Command(id, FailAfterInsert: true), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>();
        (await CountProbesAsync(app, id)).Should().Be(1);
    }

    [Fact]
    public async Task Without_a_provider_nothing_is_saved_for_the_handler()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithFluentValidation());
        var id = Guid.NewGuid();

        await app.Dispatcher.SendAsync(new AddProbe.Command(id), CancellationToken);

        (await CountProbesAsync(app, id)).Should().Be(0);
    }

    [Fact]
    public void A_second_provider_is_refused()
    {
        var dispatcher = new ServiceCollection().AddDispatcher(PipelineTestFeatures.Types).WithEntityFrameworkCore<TestDbContext>();

        var choose = () => dispatcher.WithDapper(_ => new SqliteConnection());

        choose.Should().Throw<InvalidOperationException>().WithMessage("*already runs its transactions*");
    }

    [Fact]
    public async Task A_validator_of_its_own_runs_without_FluentValidation()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithEntityFrameworkCore<TestDbContext>());

        var send = () => app.Dispatcher.SendAsync(new CheckedByHand.Request(""), CancellationToken);

        (await send.Should().ThrowAsync<InvalidRequestException>())
            .Which.Errors.Should().Equal(new ValidationError(nameof(CheckedByHand.Request.Text), "Text is required."));
    }

    [Fact]
    public async Task FluentValidation_validators_run_only_with_WithFluentValidation()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithEntityFrameworkCore<TestDbContext>());

        var response = await app.Dispatcher.SendAsync(new Echo.Request(""), CancellationToken);

        response.Text.Should().BeEmpty();
    }

    [Fact]
    public async Task WithFluentValidation_twice_runs_each_validator_once()
    {
        await using var app = TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => dispatcher.WithFluentValidation().WithFluentValidation());

        var errors = await app.Dispatcher.ValidateAsync(new Echo.Request(""), CancellationToken);

        errors.Should().ContainSingle();
    }

    [Fact]
    public async Task A_ValidationException_from_a_handler_becomes_an_InvalidRequestException()
    {
        await using var app = TestApp.Create();

        var withMessage = () => app.Dispatcher.SendAsync(new ThrowsValidationException.Request("Not today."), CancellationToken);
        (await withMessage.Should().ThrowAsync<InvalidRequestException>()).Which.Errors.Should().Equal(new ValidationError("", "Not today."));

        var send = () => app.Dispatcher.SendAsync(new ThrowsValidationException.Request(), CancellationToken);

        (await send.Should().ThrowAsync<InvalidRequestException>())
            .Which.Errors.Should().Equal(new ValidationError("Text", "Checked in the Handler."));
    }

    private static Task<int> CountProbesAsync(TestApp app, Guid id) =>
        app.QueryAsync(db => db.Probes.CountAsync(probe => probe.Id == id, CancellationToken));
}
