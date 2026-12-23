using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Net.Dispatcher.Tests.TestInfrastructure;

// DataAnnotations has a ValidationException of its own.
using EmailAddressAttribute = System.ComponentModel.DataAnnotations.EmailAddressAttribute;

namespace Net.Dispatcher.Tests;

/// <summary>The Features of the test app, written the way an app writes its own.</summary>
public static class PipelineTestFeatures
{
    public static IEnumerable<Type> Types => FeatureTypes.NestedIn(typeof(PipelineTestFeatures));

    /// <summary>Adds a Probe and leaves saving to the Dispatcher.</summary>
    public static class AddProbe
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id) : ICommand;

        public sealed class Handler(TestDbContext db) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                db.Probes.Add(new Probe(command.Id));
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Saves a Probe itself, as a Handler does that needs a generated id, and may fail afterwards.</summary>
    public static class InsertProbe
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id, bool FailAfterInsert) : ICommand;

        public sealed class Handler(TestDbContext db) : ICommandHandler<Command>
        {
            public async Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                db.Probes.Add(new Probe(command.Id));
                await db.SaveChangesAsync(cancellationToken);
                if (command.FailAfterInsert) throw new InvalidOperationException("The Handler failed after its insert.");
            }
        }
    }

    /// <summary>Adds a Probe and fails before anything is saved, so the Probe is left in the DbContext.</summary>
    public static class AddProbeThenFail
    {
        [AllowAnonymous]
        public sealed record Command(Guid Id) : ICommand;

        public sealed class Handler(TestDbContext db) : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken)
            {
                db.Probes.Add(new Probe(command.Id));
                throw new InvalidOperationException("The Handler failed after adding a Probe.");
            }
        }
    }

    /// <summary>Gives back the id of the DI scope its Handler runs in.</summary>
    public static class ScopeId
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        public sealed record Response(Guid Id);

        public sealed class Handler(ScopeMarker scope) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(scope.Id));
        }
    }

    public static class Echo
    {
        [AllowAnonymous]
        public sealed record Request(string Text) : IRequest<Response>;

        public sealed record Response(string Text);

        public sealed class Validator : AbstractValidator<Request>
        {
            public Validator() => RuleFor(request => request.Text).NotEmpty();
        }

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.Text));
        }
    }

    /// <summary>Checked by a FluentValidation Validator and by a DataAnnotations attribute, for a validation provider.</summary>
    public static class Register
    {
        [AllowAnonymous]
        public sealed record Command(string Name, [property: EmailAddress] string Email) : ICommand;

        public sealed class Validator : AbstractValidator<Command>
        {
            public Validator() => RuleFor(command => command.Name).NotEmpty();
        }

        public sealed class Handler : ICommandHandler<Command>
        {
            public Task HandleAsync(Command command, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }

    /// <summary>Has a validator of its own, without FluentValidation.</summary>
    public static class CheckedByHand
    {
        [AllowAnonymous]
        public sealed record Request(string Text) : IRequest<Response>;

        public sealed record Response(string Text);

        public sealed class Validator : IRequestValidator<Request>
        {
            public Task<IReadOnlyList<ValidationError>> ValidateAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<ValidationError>>(request.Text is "" ? [new ValidationError(nameof(Request.Text), "Text is required.")] : []);
        }

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.Text));
        }
    }

    /// <summary>Its Handler throws a FluentValidation ValidationException, as ValidateAndThrowAsync does.</summary>
    public static class ThrowsValidationException
    {
        [AllowAnonymous]
        public sealed record Request(string? Message = null) : IRequest<Response>;

        public sealed record Response;

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                throw (request.Message is { } message ? new ValidationException(message) : new ValidationException([new ValidationFailure("Text", "Checked in the Handler.")]));
        }
    }

    public static class AdminEcho
    {
        [Authorize(Policy = Users.AdminPolicy)]
        public sealed record Request(string Text) : IRequest<Response>;

        public sealed record Response(string Text);

        public sealed class Validator : AbstractValidator<Request>
        {
            public Validator() => RuleFor(request => request.Text).NotEmpty();
        }

        public sealed class Handler : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(request.Text));
        }
    }

    public static class SendsAnotherRequest
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        public sealed record Response;

        public sealed class Handler(IDispatcher dispatcher) : IRequestHandler<Request, Response>
        {
            public async Task<Response> HandleAsync(Request request, CancellationToken cancellationToken)
            {
                await dispatcher.SendAsync(new Echo.Request("inner"), cancellationToken);
                return new Response();
            }
        }
    }

    public static class Tracking
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        [AllowAnonymous]
        public sealed record Command : ICommand<Response>;

        public sealed record Response(QueryTrackingBehavior Behavior);

        public sealed class Handler(TestDbContext db) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(db.ChangeTracker.QueryTrackingBehavior));
        }

        public sealed class CommandHandler(TestDbContext db) : ICommandHandler<Command, Response>
        {
            public Task<Response> HandleAsync(Command command, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(db.ChangeTracker.QueryTrackingBehavior));
        }
    }

    public static class CurrentUserId
    {
        [AllowAnonymous]
        public sealed record Request : IRequest<Response>;

        public sealed record Response(string? Id);

        public sealed class Handler(ICurrentUser currentUser) : IRequestHandler<Request, Response>
        {
            public Task<Response> HandleAsync(Request request, CancellationToken cancellationToken) =>
                Task.FromResult(new Response(currentUser.Id));
        }
    }
}

/// <summary>Pipeline steps that a test adds with <see cref="DispatcherOptions.AddStep(Type)"/>.</summary>
public static class TestSteps
{
    public const string FailingStepMessage = "The failing step ran.";

    public sealed class FailingStep<TRequest, TResponse> : IPipelineStep<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(FailingStepMessage);
    }

    /// <summary>Stops every Request and reports whether it found a transaction open.</summary>
    public sealed class TransactionReportingStep<TRequest, TResponse>(TestDbContext db) : IPipelineStep<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        public Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"In a transaction: {db.Database.CurrentTransaction is not null}");
    }
}
