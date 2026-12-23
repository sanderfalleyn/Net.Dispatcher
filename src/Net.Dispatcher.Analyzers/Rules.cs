using Microsoft.CodeAnalysis;

namespace Net.Dispatcher.Analyzers;

/// <summary>What the analyzers report.</summary>
internal static class Rules
{
    private const string Category = "Net.Dispatcher";
    private const string Help = "https://github.com/sanderfalleyn/Net.Dispatcher/blob/main/src/Net.Dispatcher.Analyzers/README.md#";

    public static readonly DiagnosticDescriptor NoHandler = new(
        "DISP001", "A Request has no Handler", "{0} has no Handler: add a class that implements {1}{2}",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        "The app refuses to start when a Request has no Handler in its assembly.", Help + "disp001");

    public static readonly DiagnosticDescriptor SeveralHandlers = new(
        "DISP002", "A Request has more than one Handler", "{0} has {1} Handlers ({2}); it needs exactly one",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        "The app refuses to start when a Request has more than one Handler.", Help + "disp002");

    public static readonly DiagnosticDescriptor NoAuthorization = new(
        "DISP003", "A Request does not state who may send it", "{0} has neither [Authorize] nor [AllowAnonymous]; every Request states who may send it",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        "The app refuses to start when a Request has neither attribute, unless AuthorizeWith chose an authorization provider of its own.", Help + "disp003");

    public static readonly DiagnosticDescriptor SendsRequests = new(
        "DISP004", "A Handler, a validator or an event handler sends Requests", "{0} runs while the Dispatcher handles something, and may not send another Request: put shared logic in a Query or a service",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        "The Dispatcher throws when a Handler, a validator or an authorizer sends a Request, and an event handler runs outside the pipeline.", Help + "disp004");

    public static readonly DiagnosticDescriptor NoEventHandler = new(
        "DISP005", "An event has no handler in this project", "{0} has no IEventHandler<{0}> in this project: unless another app handles it, nothing happens when it is raised",
        Category, DiagnosticSeverity.Info, isEnabledByDefault: true,
        "An event without a handler is only of use with a message broker, which brings it to other apps.", Help + "disp005");
}
