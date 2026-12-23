namespace Net.Dispatcher;

/// <summary>
/// A Command that runs once per <see cref="IdempotencyKey"/>, with WithIdempotency on the builder of AddDispatcher: when
/// the same user sends it again, the Dispatcher returns the Response of the first time, without running the Handler. The
/// Command and its Response must be readable and writable as JSON.
/// </summary>
/// <example>
/// <code>
/// public sealed record Command(Guid OrderId, decimal Amount) : ICommand&lt;int&gt;, IIdempotentCommand
/// {
///     string? IIdempotentCommand.IdempotencyKey => OrderId.ToString();
/// }
/// </code>
/// </example>
public interface IIdempotentCommand
{
    /// <summary>
    /// What makes this Command the same as an earlier one, such as an id that the form creates when it opens; null to run it
    /// every time. It only has to be unique for this Command and this user.
    /// </summary>
    string? IdempotencyKey { get; }
}

/// <summary>How the Dispatcher recognizes a repeated Command: set them in WithIdempotency.</summary>
public sealed class IdempotencyOptions
{
    /// <summary>How long a handled Command is remembered; default 1 day. After that, the same key runs it again.</summary>
    public TimeSpan RememberFor { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>A Command with an idempotency key that was handled, as the <see cref="IIdempotencyStore"/> keeps it.</summary>
/// <param name="Id">A hash of the Command, its user and its key: 64 hexadecimal digits.</param>
/// <param name="RequestHash">A hash of the contents of the Command, to refuse the key for other contents: 64 hexadecimal digits.</param>
/// <param name="Response">Its Response as JSON, or null when it has none.</param>
/// <param name="HandledAt">When it was handled, in UTC.</param>
public sealed record HandledCommand(string Id, string RequestHash, string? Response, DateTime HandledAt);

/// <summary>
/// The table of handled Commands. Every transaction provider of the Net.Dispatcher packages has one, which works in the
/// transaction of its Commands. For a provider of your own, choose yours with <see cref="DispatcherBuilder.WithIdempotencyStore{TStore}"/>.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>Finds a handled Command.</summary>
    /// <param name="id">Its <see cref="HandledCommand.Id"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The Command, or null when it was not handled yet.</returns>
    Task<HandledCommand?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Adds <paramref name="command"/> in the transaction of the Command that runs. When another one with the same id
    /// commits first, the transaction must fail, such as on the primary key: the Dispatcher then returns the Response of that one.
    /// </summary>
    /// <param name="command">The Command that was handled.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when it is added.</returns>
    Task AddAsync(HandledCommand command, CancellationToken cancellationToken);

    /// <summary>Forgets the Commands that were handled before <paramref name="before"/>.</summary>
    /// <param name="before">The time, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many were forgotten.</returns>
    Task<int> ForgetAsync(DateTime before, CancellationToken cancellationToken);
}
