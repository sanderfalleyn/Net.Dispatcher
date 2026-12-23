using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Net.Dispatcher;

/// <summary>Creates the topic, a subscription per event handler, and a rule per event it handles, unless CreateEntities is off.</summary>
internal sealed class AzureServiceBusEntities(AzureServiceBusClients clients, AzureServiceBusOptions options) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, bool> ready = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool topicExists;
    private volatile bool isComplete;

    /// <summary>
    /// Creates the topic and the subscription of every handler, once: the first event of a new app may be published before its
    /// consumer has set them up, and would be lost.
    /// </summary>
    public async Task EnsureAllAsync(IReadOnlyList<EventSubscription> subscriptions, CancellationToken cancellationToken)
    {
        if (isComplete || !options.CreateEntities) return;

        await EnsureTopicAsync(cancellationToken);
        foreach (var subscription in subscriptions)
        {
            await EnsureSubscriptionAsync(options.SubscriptionOf(subscription.Handler), subscription.Events, cancellationToken);
        }

        isComplete = true;
    }

    /// <summary>Creates the topic once.</summary>
    public async Task EnsureTopicAsync(CancellationToken cancellationToken)
    {
        if (topicExists || !options.CreateEntities) return;

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!topicExists && !await clients.Administration.TopicExistsAsync(options.Topic, cancellationToken))
            {
                await IgnoreExistingAsync(() => clients.Administration.CreateTopicAsync(new CreateTopicOptions(options.Topic), cancellationToken));
            }

            topicExists = true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Creates the subscription of a handler, and makes its rules those of the events it handles.</summary>
    public async Task EnsureSubscriptionAsync(string subscription, IReadOnlyList<string> events, CancellationToken cancellationToken)
    {
        if (!options.CreateEntities || ready.ContainsKey(subscription)) return;

        // With a rule of its own from the start, a subscription does not get the default one, which lets every event in.
        if (!await clients.Administration.SubscriptionExistsAsync(options.Topic, subscription, cancellationToken))
        {
            var create = new CreateSubscriptionOptions(options.Topic, subscription) { MaxDeliveryCount = options.MaxDeliveryCount, DeadLetteringOnMessageExpiration = true };
            await IgnoreExistingAsync(() => clients.Administration.CreateSubscriptionAsync(create, RuleOf(events[0]), cancellationToken));
        }

        var existing = await RulesOfAsync(subscription, cancellationToken);
        foreach (var eventName in events.Where(eventName => !existing.Exists(rule => IsRuleOf(rule, eventName))))
        {
            await IgnoreExistingAsync(() => clients.Administration.CreateRuleAsync(options.Topic, subscription, RuleOf(eventName), cancellationToken));
        }

        // An event that the handler no longer handles. A rule that someone made by hand stays.
        foreach (var rule in existing.Where(rule => rule.Filter is CorrelationRuleFilter { Subject: { } subject } && IsRuleOf(rule, subject) && !events.Contains(subject)))
        {
            await IgnoreMissingAsync(() => clients.Administration.DeleteRuleAsync(options.Topic, subscription, rule.Name, cancellationToken));
        }

        ready[subscription] = true;
    }

    /// <summary>
    /// Lets no more events into the subscription of an old handler name; false when there is none. Without CreateEntities it
    /// only looks whether it is there: its rules are the app's own to remove.
    /// </summary>
    public async Task<bool> CloseOldSubscriptionAsync(string subscription, CancellationToken cancellationToken)
    {
        if (!options.CreateEntities) return await CanReadAsync(subscription, cancellationToken);
        if (!await clients.Administration.SubscriptionExistsAsync(options.Topic, subscription, cancellationToken)) return false;

        foreach (var rule in await RulesOfAsync(subscription, cancellationToken))
        {
            await IgnoreMissingAsync(() => clients.Administration.DeleteRuleAsync(options.Topic, subscription, rule.Name, cancellationToken));
        }

        return true;
    }

    public void Dispose() => gate.Dispose();

    // Peeking takes only the right to receive.
    private async Task<bool> CanReadAsync(string subscription, CancellationToken cancellationToken)
    {
        await using var receiver = clients.Client.CreateReceiver(options.Topic, subscription);
        try
        {
            await receiver.PeekMessageAsync(cancellationToken: cancellationToken);
            return true;
        }
        catch (ServiceBusException exception) when (exception.Reason is ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return false;
        }
    }

    private async Task<List<RuleProperties>> RulesOfAsync(string subscription, CancellationToken cancellationToken)
    {
        var rules = new List<RuleProperties>();
        await foreach (var rule in clients.Administration.GetRulesAsync(options.Topic, subscription, cancellationToken))
        {
            rules.Add(rule);
        }

        return rules;
    }

    private static CreateRuleOptions RuleOf(string eventName) => new(EntityName.Of(eventName), new CorrelationRuleFilter { Subject = eventName });

    private static bool IsRuleOf(RuleProperties rule, string eventName) => string.Equals(rule.Name, EntityName.Of(eventName), StringComparison.OrdinalIgnoreCase);

    // Another instance of the app may delete it at the same time.
    private static async Task IgnoreMissingAsync(Func<Task> delete)
    {
        try
        {
            await delete();
        }
        catch (ServiceBusException exception) when (exception.Reason is ServiceBusFailureReason.MessagingEntityNotFound)
        {
            // It is gone, which is what counts.
        }
    }

    // Another instance of the app may create it at the same time.
    private static async Task IgnoreExistingAsync(Func<Task> create)
    {
        try
        {
            await create();
        }
        catch (ServiceBusException exception) when (exception.Reason is ServiceBusFailureReason.MessagingEntityAlreadyExists)
        {
            // It is there, which is what counts.
        }
    }
}
