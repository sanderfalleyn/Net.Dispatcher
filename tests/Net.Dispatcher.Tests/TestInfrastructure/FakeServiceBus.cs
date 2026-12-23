using System.Collections.Concurrent;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>
/// An Azure Service Bus in memory, behind the clients of the SDK: a topic whose subscriptions get a message when a
/// correlation rule matches its subject. It keeps what the Dispatcher did with each message.
/// </summary>
public sealed class FakeServiceBus
{
    public sealed record Settled(string Subscription, string MessageId, string How);

    /// <summary>The rules of each subscription: the name of a rule, and the subject it lets in.</summary>
    public ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Subscriptions { get; } = new();

    public ConcurrentQueue<ServiceBusMessage> Sent { get; } = new();

    public ConcurrentQueue<Settled> SettledMessages { get; } = new();

    public ConcurrentDictionary<string, CreateSubscriptionOptions> Created { get; } = new();

    public ConcurrentDictionary<string, ServiceBusProcessorOptions> ProcessorOptions { get; } = new();

    /// <summary>The subscriptions with a processor that runs.</summary>
    public ConcurrentDictionary<string, FakeProcessor> Running { get; } = new();

    public List<string> Topics { get; } = [];

    /// <summary>What a processor cancels when it stops.</summary>
    public CancellationTokenSource Stopping { get; } = new();

    /// <summary>How many calls went to the administration.</summary>
    public int AdministrationCalls { get; set; }

    private ConcurrentDictionary<string, ConcurrentQueue<ServiceBusMessage>> Waiting { get; } = new();

    public ServiceBusClient CreateClient() => new FakeClient(this);

    public ServiceBusAdministrationClient CreateAdministration() => new FakeAdministration(this);

    /// <summary>Puts a message straight into a subscription, as if a rule had let it in before.</summary>
    public void Leave(string subscription, ServiceBusMessage message) => Waiting.GetOrAdd(subscription, _ => new()).Enqueue(message);

    public async Task SendAsync(ServiceBusMessage message)
    {
        Sent.Enqueue(message);
        foreach (var (subscription, _) in Subscriptions.Where(subscription => subscription.Value.Values.Contains(message.Subject)))
        {
            Leave(subscription, message);
            if (Running.TryGetValue(subscription, out var processor))
            {
                await DrainAsync(subscription, processor);
            }
        }
    }

    private async Task DrainAsync(string subscription, FakeProcessor processor)
    {
        var waiting = Waiting.GetOrAdd(subscription, _ => new());
        while (waiting.TryDequeue(out var message))
        {
            var received = ServiceBusModelFactory.ServiceBusReceivedMessage(
                message.Body,
                messageId: message.MessageId,
                subject: message.Subject,
                contentType: message.ContentType,
                properties: message.ApplicationProperties);
            await processor.DeliverAsync(new ProcessMessageEventArgs(received, new FakeReceiver(this, subscription), Stopping.Token));
        }
    }

    public sealed class FakeProcessor(FakeServiceBus bus, string subscription) : ServiceBusProcessor
    {
        public override async Task StartProcessingAsync(CancellationToken cancellationToken = default)
        {
            bus.Running[subscription] = this;
            await bus.DrainAsync(subscription, this);
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default)
        {
            bus.Running.TryRemove(subscription, out _);
            return Task.CompletedTask;
        }

        public Task DeliverAsync(ProcessMessageEventArgs arrived) => OnProcessMessageAsync(arrived);
    }

    private sealed class FakeClient(FakeServiceBus bus) : ServiceBusClient
    {
        public override ServiceBusSender CreateSender(string queueOrTopicName) => new FakeSender(bus, queueOrTopicName);

        public override ServiceBusProcessor CreateProcessor(string topicName, string subscriptionName, ServiceBusProcessorOptions options)
        {
            bus.ProcessorOptions[subscriptionName] = options;
            return new FakeProcessor(bus, subscriptionName);
        }

        public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName) => new FakeReceiver(bus, subscriptionName);

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSender(FakeServiceBus bus, string topic) : ServiceBusSender
    {
        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default) =>
            bus.Topics.Contains(topic) ? bus.SendAsync(message) : throw new ServiceBusException("There is no such topic.", ServiceBusFailureReason.MessagingEntityNotFound);

        public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default) =>
            bus.Topics.Contains(topic)
                ? ValueTask.FromResult(ServiceBusModelFactory.ServiceBusMessageBatch(256, []))
                : throw new ServiceBusException("There is no such topic.", ServiceBusFailureReason.MessagingEntityNotFound);

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeReceiver(FakeServiceBus bus, string subscription) : ServiceBusReceiver
    {
        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Settle(message, "completed");
        }

        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) => Settle(message, "abandoned");

        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) => Settle(message, "dead-lettered");

        public override Task<ServiceBusReceivedMessage> PeekMessageAsync(long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
            bus.Subscriptions.ContainsKey(subscription) ? Task.FromResult<ServiceBusReceivedMessage>(null!) : throw new ServiceBusException("There is no such subscription.", ServiceBusFailureReason.MessagingEntityNotFound);

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private Task Settle(ServiceBusReceivedMessage message, string how)
        {
            bus.SettledMessages.Enqueue(new Settled(subscription, message.MessageId, how));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAdministration(FakeServiceBus bus) : ServiceBusAdministrationClient
    {
        public override Task<Response<bool>> TopicExistsAsync(string name, CancellationToken cancellationToken = default) => Answer(bus.Topics.Contains(name));

        public override Task<Response<TopicProperties>> CreateTopicAsync(CreateTopicOptions options, CancellationToken cancellationToken = default)
        {
            bus.Topics.Add(options.Name);
            return Answer<TopicProperties>(null!);
        }

        public override Task<Response<bool>> SubscriptionExistsAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default) => Answer(bus.Subscriptions.ContainsKey(subscriptionName));

        public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CreateRuleOptions rule, CancellationToken cancellationToken = default)
        {
            bus.Created[options.SubscriptionName] = options;
            bus.Subscriptions[options.SubscriptionName] = new ConcurrentDictionary<string, string> { [rule.Name] = SubjectOf(rule.Filter) };
            return Answer<SubscriptionProperties>(null!);
        }

        public override Task<Response<RuleProperties>> CreateRuleAsync(string topicName, string subscriptionName, CreateRuleOptions options, CancellationToken cancellationToken = default)
        {
            bus.Subscriptions[subscriptionName][options.Name] = SubjectOf(options.Filter);
            return Answer<RuleProperties>(null!);
        }

        public override Task<Response> DeleteRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
        {
            bus.AdministrationCalls++;
            bus.Subscriptions[subscriptionName].TryRemove(ruleName, out _);
            return Task.FromResult<Response>(null!);
        }

        public override AsyncPageable<RuleProperties> GetRulesAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        {
            bus.AdministrationCalls++;
            var rules = bus.Subscriptions[subscriptionName].Select(rule => ServiceBusModelFactory.RuleProperties(rule.Key, new CorrelationRuleFilter { Subject = rule.Value })).ToList();
            return AsyncPageable<RuleProperties>.FromPages([Page<RuleProperties>.FromValues(rules, continuationToken: null, response: null!)]);
        }

        private Task<Response<T>> Answer<T>(T value)
        {
            bus.AdministrationCalls++;
            return Task.FromResult(Response.FromValue(value, null!));
        }

        private static string SubjectOf(RuleFilter filter) => ((CorrelationRuleFilter)filter).Subject;
    }
}
