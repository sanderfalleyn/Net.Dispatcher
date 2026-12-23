using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Net.Dispatcher.Forms;
using Net.Dispatcher.Testing;
using Net.Dispatcher.Tests.TestInfrastructure;
using NSubstitute;

namespace Net.Dispatcher.Tests;

/// <summary>DispatcherValidation in a form: every error ends up on the field it is about.</summary>
public sealed class FormTests
{
    private readonly Order.Command command = new() { Lines = [new Line(), new Line()] };

    [Fact]
    public async Task A_change_shows_the_errors_of_that_field_only()
    {
        var dispatcher = new FakeDispatcher().Invalidate<Order.Command>(new("Name", "Enter a name."), new("Address.Street", "Enter a street."));
        await using var form = await Form.CreateAsync(command, dispatcher);

        await form.ChangeAsync(() => command.Name);

        form.ErrorsOf(() => command.Name).Should().Equal("Enter a name.");
        form.ErrorsOf(() => command.Address.Street).Should().BeEmpty();
    }

    [Fact]
    public async Task Errors_find_the_field_of_an_object_or_a_list_in_the_command()
    {
        var dispatcher = new FakeDispatcher().Invalidate<Order.Command>(
            new("Address.Street", "Enter a street."), new("Lines[1].Product", "Enter a product."), new("Tags[0]", "Enter a tag."), new("Name", "Enter a name."));
        await using var form = await Form.CreateAsync(command, dispatcher);

        await form.ChangeAsync(() => command.Address.Street);
        await form.ChangeAsync(() => command.Lines[1].Product);
        await form.ChangeAsync(() => command.Tags[0]);

        form.ErrorsOf(() => command.Address.Street).Should().Equal("Enter a street.");
        form.ErrorsOf(() => command.Lines[1].Product).Should().Equal("Enter a product.");
        form.ErrorsOf(() => command.Lines[0].Product).Should().BeEmpty();
        form.ErrorsOf(() => command.Tags[0]).Should().Equal("Enter a tag.");
        form.ErrorsOf(() => command.Name).Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_in_the_address_does_not_get_the_error_of_the_name_of_the_command()
    {
        var dispatcher = new FakeDispatcher().Invalidate<Order.Command>(new ValidationError("Name", "Enter a name."));
        await using var form = await Form.CreateAsync(command, dispatcher);

        await form.ChangeAsync(() => command.Address.Name);

        form.ErrorsOf(() => command.Address.Name).Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejected_submit_shows_every_error_also_one_of_no_field()
    {
        await using var form = await Form.CreateAsync(command, new FakeDispatcher());

        var submitted = await form.SubmitAsync(() => throw new InvalidRequestException(
            [new("Address.Street", "Enter a street."), new("", "Not today."), new("Lines[7].Product", "There is no such line.")]));

        submitted.Should().BeFalse();
        form.ErrorsOf(() => command.Address.Street).Should().Equal("Enter a street.");
        form.Errors.Should().BeEquivalentTo("Enter a street.", "Not today.", "There is no such line.");
    }

    [Fact]
    public async Task A_slow_validation_does_not_undo_a_later_one()
    {
        var slow = new TaskCompletionSource<IReadOnlyList<ValidationError>>();
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher.ValidateAsync(command, Arg.Any<CancellationToken>()).Returns(slow.Task, Task.FromResult<IReadOnlyList<ValidationError>>([new("Address.Street", "Enter a street.")]));
        await using var form = await Form.CreateAsync(command, dispatcher);

        await form.ChangeAsync(() => command.Name);
        await form.ChangeAsync(() => command.Address.Street);
        await form.RunAsync(() => slow.SetResult([new("Name", "Too old."), new("Address.Street", "Too old.")]));

        form.Errors.Should().Equal("Enter a street.");
    }

    public static class Order
    {
        public sealed record Command : ICommand
        {
            public string Name { get; set; } = "";

            public Address Address { get; set; } = new();

            public List<Line> Lines { get; set; } = [];

            public List<string> Tags { get; set; } = ["new"];
        }
    }

    public sealed record Address
    {
        public string Name { get; set; } = "";

        public string Street { get; set; } = "";
    }

    public sealed record Line
    {
        public string Product { get; set; } = "";
    }

    /// <summary>A form with a DispatcherValidation in it, as a browser would show it.</summary>
    private sealed class Form : IAsyncDisposable
    {
        private readonly EditContext editContext;
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private DispatcherValidation validation = null!;

        private Form(object model, IDispatcher dispatcher)
        {
            editContext = new EditContext(model);
            services = new ServiceCollection().AddLogging().AddSingleton(dispatcher).BuildServiceProvider();
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public IEnumerable<string> Errors => editContext.GetValidationMessages();

        public static async Task<Form> CreateAsync(object model, IDispatcher dispatcher)
        {
            var form = new Form(model, dispatcher);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(Host.EditContext)] = form.editContext,
                [nameof(Host.Created)] = (Action<DispatcherValidation>)(created => form.validation = created),
            });
            await form.renderer.Dispatcher.InvokeAsync(() => form.renderer.RenderComponentAsync<Host>(parameters));
            return form;
        }

        public IEnumerable<string> ErrorsOf(System.Linq.Expressions.Expression<Func<string>> field) => editContext.GetValidationMessages(FieldIdentifier.Create(field));

        public Task ChangeAsync(System.Linq.Expressions.Expression<Func<string>> field) => RunAsync(() => editContext.NotifyFieldChanged(FieldIdentifier.Create(field)));

        public Task<bool> SubmitAsync(Func<Task> send) => renderer.Dispatcher.InvokeAsync(() => validation.SubmitAsync(send));

        public Task RunAsync(Action action) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            action();

            // What the action set going runs first.
            await Task.Yield();
        });

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class Host : ComponentBase
    {
        [Parameter]
        public EditContext EditContext { get; set; } = null!;

        [Parameter]
        public Action<DispatcherValidation> Created { get; set; } = null!;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<EditContext>>(0);
            builder.AddComponentParameter(1, nameof(CascadingValue<>.Value), EditContext);
            builder.AddComponentParameter(2, nameof(CascadingValue<>.ChildContent), (RenderFragment)(child =>
            {
                child.OpenComponent<DispatcherValidation>(0);
                child.AddComponentReferenceCapture(1, created => Created((DispatcherValidation)created));
                child.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }
}
