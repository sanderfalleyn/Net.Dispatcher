using Net.Dispatcher.Tests.TestInfrastructure;
using static Net.Dispatcher.Tests.PipelineTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>A validation provider checks every Request, next to the validators of each Request.</summary>
public sealed class ValidationProviderTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_validation_provider_runs_next_to_fluent_validation()
    {
        await using var app = CreateApp(dispatcher => dispatcher.WithFluentValidation().WithValidation<DataAnnotationsValidation>());

        var send = () => app.Dispatcher.SendAsync(new Register.Command("", "not-an-email"), CancellationToken);

        (await send.Should().ThrowAsync<InvalidRequestException>())
            .Which.Errors.Should().HaveCount(2)
            .And.Contain(error => error.PropertyName == nameof(Register.Command.Name))
            .And.Contain(error => error.PropertyName == nameof(Register.Command.Email));
    }

    [Fact]
    public async Task A_valid_request_passes_the_validation_provider()
    {
        await using var app = CreateApp(dispatcher => dispatcher.WithFluentValidation().WithValidation<DataAnnotationsValidation>());

        var send = () => app.Dispatcher.SendAsync(new Register.Command("Ann", "ann@example.com"), CancellationToken);

        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Without_fluent_validation_a_validation_provider_runs_on_its_own()
    {
        await using var app = CreateApp(dispatcher => dispatcher.WithValidation<DataAnnotationsValidation>());

        var send = () => app.Dispatcher.SendAsync(new Register.Command("", "not-an-email"), CancellationToken);

        (await send.Should().ThrowAsync<InvalidRequestException>())
            .Which.Errors.Should().ContainSingle(error => error.PropertyName == nameof(Register.Command.Email));
    }

    [Fact]
    public async Task ValidateAsync_runs_the_validation_providers()
    {
        await using var app = CreateApp(dispatcher => dispatcher.WithFluentValidation().WithValidation<DataAnnotationsValidation>());

        var errors = await app.Dispatcher.ValidateAsync(new Register.Command("Ann", "not-an-email"), CancellationToken);

        errors.Should().ContainSingle(error => error.PropertyName == nameof(Register.Command.Email));
    }

    [Fact]
    public async Task A_validation_provider_added_twice_runs_once()
    {
        await using var app = CreateApp(dispatcher => dispatcher.WithValidation<DataAnnotationsValidation>().WithValidation<DataAnnotationsValidation>());

        var errors = await app.Dispatcher.ValidateAsync(new Register.Command("Ann", "not-an-email"), CancellationToken);

        errors.Should().ContainSingle();
    }

    private static TestApp CreateApp(Action<DispatcherBuilder> choose) =>
        TestApp.Create(PipelineTestFeatures.Types, (dispatcher, _) => choose(dispatcher));
}
