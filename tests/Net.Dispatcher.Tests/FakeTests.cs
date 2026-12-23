using Microsoft.Extensions.DependencyInjection;
using Net.Dispatcher.Testing;
using static Net.Dispatcher.Tests.EndpointTestFeatures;

namespace Net.Dispatcher.Tests;

/// <summary>Net.Dispatcher.Testing: the fakes that the tests of an app use.</summary>
public sealed class FakeTests
{
    private readonly FakeDispatcher dispatcher = new();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task It_answers_what_the_test_says_and_keeps_what_was_sent()
    {
        dispatcher.Answer((GetItem.Request request) => new GetItem.Response(request.Id, "from the test"));
        var id = Guid.NewGuid();

        var response = await dispatcher.SendAsync(new GetItem.Request(id, Filter: null), CancellationToken);
        await dispatcher.SendAsync(new RemoveItem.Command(id), CancellationToken);

        response.Should().Be(new GetItem.Response(id, "from the test"));
        dispatcher.Sent.Should().Equal(new GetItem.Request(id, Filter: null), new RemoveItem.Command(id));
        dispatcher.SentOf<RemoveItem.Command>().Should().Equal(new RemoveItem.Command(id));
    }

    [Fact]
    public async Task A_request_without_an_answer_says_how_to_give_one()
    {
        var send = () => dispatcher.SendAsync(new GetItem.Request(Guid.Empty, Filter: null), CancellationToken);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("The test has no answer for GetItem.Request: call dispatcher.Answer((GetItem.Request request) => ...) first.");
    }

    [Fact]
    public async Task It_can_keep_a_component_waiting()
    {
        var response = new TaskCompletionSource<string>();
        dispatcher.AnswerAsync((GetOwnItem.Request _) => response.Task);

        var sending = dispatcher.SendAsync(new GetOwnItem.Request("ann"), CancellationToken);

        sending.IsCompleted.Should().BeFalse();
        response.SetResult("done");
        (await sending).Should().Be("done");
    }

    [Fact]
    public async Task It_rejects_until_it_gets_another_answer()
    {
        var command = new RenameItem.Command(Guid.Empty, "Milk");
        dispatcher.Reject<RenameItem.Command>(new ConflictException());
        var send = () => dispatcher.SendAsync(command, CancellationToken);

        await send.Should().ThrowAsync<ConflictException>();
        dispatcher.Answer((RenameItem.Command answered) => answered);
        (await send()).Should().Be(command);
    }

    [Fact]
    public async Task It_finds_the_errors_of_the_test()
    {
        var error = new ValidationError("Id", "The item is locked.");
        dispatcher.Invalidate<RemoveItem.Command>(error);
        var command = new RemoveItem.Command(Guid.Empty);
        var send = () => dispatcher.SendAsync(command, CancellationToken);

        (await dispatcher.ValidateAsync(command, CancellationToken)).Should().Equal(error);
        (await send.Should().ThrowAsync<InvalidRequestException>()).Which.Errors.Should().Equal(error);
        dispatcher.Invalidate<RemoveItem.Command>();
        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_forbidden_request_cannot_be_validated_either()
    {
        var command = new RemoveItem.Command(Guid.Empty);
        dispatcher.Reject<RemoveItem.Command>(new ForbiddenException(typeof(RemoveItem.Command)));
        var validate = () => dispatcher.ValidateAsync(command, CancellationToken);

        await validate.Should().ThrowAsync<ForbiddenException>();
        dispatcher.Reject<RemoveItem.Command>(new NotFoundException("Item", Guid.Empty));
        await validate.Should().NotThrowAsync();
    }

    [Fact]
    public async Task It_takes_the_place_of_the_dispatcher()
    {
        var services = new ServiceCollection();
        services.AddDispatcher([]);

        var fake = services.AddFakeDispatcher();

        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IDispatcher>().Should().BeSameAs(fake);
    }

    [Fact]
    public void Events_are_kept_with_their_delay()
    {
        var events = new FakeEvents();

        events.Raise(new RabbitMqTestFeatures.AddNote.NoteAdded("a"));
        events.Raise(new RabbitMqTestFeatures.AddNote.NoteArchived("a"), TimeSpan.FromDays(1));

        events.Raised.Select(raised => raised.After).Should().Equal(TimeSpan.Zero, TimeSpan.FromDays(1));
        events.RaisedOf<RabbitMqTestFeatures.AddNote.NoteArchived>().Should().Equal(new RabbitMqTestFeatures.AddNote.NoteArchived("a"));
    }

    [Fact]
    public void Forgotten_tags_are_kept()
    {
        var responses = new FakeCachedResponses();

        responses.Forget("todos", "todo:5");
        responses.Forget("lists");

        responses.Forgotten.Should().Equal("todos", "todo:5", "lists");
    }

    [Fact]
    public void A_user_is_anonymous_or_signed_in_with_roles()
    {
        var admin = FakeCurrentUser.SignedIn("user-1", "Admin");

        admin.Id.Should().Be("user-1");
        admin.IsAuthenticated.Should().BeTrue();
        admin.Principal.IsInRole("Admin").Should().BeTrue();
        FakeCurrentUser.Anonymous.IsAuthenticated.Should().BeFalse();
        FakeCurrentUser.Anonymous.Id.Should().BeNull();
    }
}
