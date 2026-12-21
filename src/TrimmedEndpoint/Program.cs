using System.Text.Json;
using System.Text.Json.Serialization;
using NServiceBus.Features;
using NServiceBus.Installation;
using NServiceBus.MessageMutator;
using NServiceBus.Pipeline;

using NServiceBus.Configuration.AdvancedExtensibility;

using var temporaryStorage = new TemporaryStorage();

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: TrimmedEndpoint <queue and topic name prefix>");
    return 10;
}

var namePrefix = args[0];
var s3Bucket = Environment.GetEnvironmentVariable("NSERVICEBUS_AMAZONSQS_S3BUCKET");

var configuration = new EndpointConfiguration("TrimmedEndpoint");
string? startupDiagnostics = null;
configuration.CustomDiagnosticsWriter((diagnostics, _) =>
{
    startupDiagnostics = diagnostics;
    return Task.CompletedTask;
});
configuration.AssemblyScanner().Disable = true;
configuration.UseSerialization<SystemJsonSerializer>().Options(new JsonSerializerOptions
{
    TypeInfoResolver = TrimmedEndpointJsonContext.Default
});
var transport = new SqsTransport
{
    QueueNamePrefix = namePrefix,
    TopicNamePrefix = namePrefix
};
if (!string.IsNullOrWhiteSpace(s3Bucket))
{
    transport.S3 = new S3Settings(s3Bucket, "test");
}
configuration.UseTransport(transport);
configuration.UsePersistence<LearningPersistence>().SagaStorageDirectory(Path.Combine(temporaryStorage.Path, "sagas"));
// The learning saga persister serializes saga data with System.Text.Json; provide source-generated metadata for AOT.
configuration.GetSettings().Set("LearningSagaPersistence.SerializerOptions", new JsonSerializerOptions
{
    TypeInfoResolver = SagaDataJsonContext.Default
});

// Only send-only message types need explicit registration: types handled by AddHandler/AddSaga are
// registered by the generated code, and duplicating them here would mask failures in that automatic path.
// Duplicate registration must be harmless (first registration wins).
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<UnobtrusiveCommand>();
configuration.Conventions().DefiningCommandsAs(type =>
    type == typeof(UnobtrusiveCommand) ||
    (type != typeof(ICommand) && typeof(ICommand).IsAssignableFrom(type)));
configuration.EnableFeature<TrimmedScenarioFeature>();
configuration.EnableInstallers();
configuration.AddHandler<MyHandler>();
configuration.AddHandler<OrderPlacedHandler>();
configuration.AddHandler<LargeCommandHandler>();
// Exercise the typed replacement APIs so their trimming-sensitive, annotated paths are covered.
configuration.RegisterMessageMutator(new ReplacesIncomingMessageInstance());
configuration.RegisterMessageMutator(new ReplacesOutgoingMessage());
configuration.AddSaga<OrderSaga>();

var endpoint = await Endpoint.Start(configuration);
IMessageSession session = endpoint;

// Generated handler path.
await session.SendLocal<MyCommand>(new MyCommand { SomeValue = "hello" });
await WaitFor(() => MyHandler.Invoked);
if (MyHandler.Invoked)
{
    Console.WriteLine("SQS-SEND-RECEIVE-SUCCESS");
}

// Native SNS publish/subscribe; the endpoint subscribed to OrderPlaced at startup.
// Publish again until delivered because the subscription and queue policy apply eventually.
for (var attempt = 0; attempt < 12 && !OrderPlacedHandler.Invoked; attempt++)
{
    await session.Publish<OrderPlaced>(new OrderPlaced { OrderId = "order-1" });
    await WaitFor(() => OrderPlacedHandler.Invoked, iterations: 50);
}
if (OrderPlacedHandler.Invoked)
{
    Console.WriteLine("SQS-PUBSUB-SUCCESS");
}

// A body above the SQS message size limit is stored in S3.
if (transport.S3 is not null)
{
    await session.SendLocal<LargeCommand>(new LargeCommand { Payload = new string('x', LargeCommand.PayloadLength) });
    await WaitFor(() => LargeCommandHandler.Invoked);
    if (LargeCommandHandler.Invoked)
    {
        Console.WriteLine("SQS-S3-SUCCESS");
    }
}

// Saga start + timeout path; the timeout uses SQS native delayed delivery.
await session.SendLocal<StartOrderCommand>(new StartOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Started && OrderSaga.TimedOut);
if (OrderSaga.TimedOut)
{
    Console.WriteLine("SQS-DELAYED-DELIVERY-SUCCESS");
}

// Saga handle path (correlated via OrderId).
await session.SendLocal<HandleOrderCommand>(new HandleOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Handled);

// Outgoing-only AddMessageType path. The installers create the error queue and nothing consumes it.
await session.Send<OutgoingCommand>("error", new OutgoingCommand { SomeValue = "outgoing" });

// Unobtrusive message type: AddMessageType was called before the convention was configured, proving that
// generated registration is evaluated against the finalized conventions in trimmed and AOT deployments.
await session.Send<UnobtrusiveCommand>("error", new UnobtrusiveCommand { SomeValue = "unobtrusive" });

// The endpoint runs with assembly scanning disabled in a trimmed/AOT application, so strict registered-only
// message metadata mode must be active: sending an unregistered message type has to fail with an actionable
// error instead of being registered on demand.
var strictModeVerified = false;
try
{
    await session.SendLocal<UnregisteredMessage>(new UnregisteredMessage());
}
catch (Exception ex)
{
    strictModeVerified = ContainsStrictModeMessage(ex);
}

await endpoint.Stop();

var startupDiagnosticsVerified = false;
if (startupDiagnostics is not null)
{
    using var diagnosticsDocument = JsonDocument.Parse(startupDiagnostics);
    var root = diagnosticsDocument.RootElement;
    startupDiagnosticsVerified = root.TryGetProperty("Endpoint", out _) &&
                                 root.TryGetProperty("Hosting", out _) &&
                                 root.TryGetProperty("Messages", out _) &&
                                 root.TryGetProperty(TrimmedScenarioFeature.DiagnosticsSectionName, out var featureDiagnostics) &&
                                 featureDiagnostics.TryGetProperty("FeatureConfigured", out var featureConfigured) &&
                                 featureConfigured.GetBoolean();
}

if (!MyHandler.Invoked)
{
    Console.Error.WriteLine("Handler was not invoked.");
    return 1;
}

if (!OrderPlacedHandler.Invoked)
{
    Console.Error.WriteLine("Published event was not received.");
    return 7;
}

if (transport.S3 is not null && !LargeCommandHandler.Invoked)
{
    Console.Error.WriteLine("Message with an S3 body was not received.");
    return 8;
}

if (!OrderSaga.Started || !OrderSaga.TimedOut || !OrderSaga.Handled)
{
    Console.Error.WriteLine($"SagaStarted={OrderSaga.Started} SagaTimedOut={OrderSaga.TimedOut} SagaHandled={OrderSaga.Handled}");
    return 2;
}

if (!strictModeVerified)
{
    Console.Error.WriteLine("Strict registered-only message metadata mode was not active.");
    return 3;
}

if (!startupDiagnosticsVerified)
{
    Console.Error.WriteLine("Startup diagnostics did not contain the expected Core and custom feature sections.");
    return 4;
}

if (!TrimmedScenarioInstaller.Invoked || !TrimmedScenarioBehavior.Invoked)
{
    Console.Error.WriteLine($"InstallerInvoked={TrimmedScenarioInstaller.Invoked} BehaviorInvoked={TrimmedScenarioBehavior.Invoked}");
    return 5;
}

if (!ReplacesIncomingMessageInstance.Replaced || !MyHandler.ReceivedReplacedInstance || !ReplacesOutgoingMessage.Replaced)
{
    Console.Error.WriteLine($"IncomingReplaced={ReplacesIncomingMessageInstance.Replaced} HandlerReceivedReplacedInstance={MyHandler.ReceivedReplacedInstance} OutgoingReplaced={ReplacesOutgoingMessage.Replaced}");
    return 6;
}

Console.WriteLine("TRIM-VALIDATION-SUCCESS");
return 0;

static async Task WaitFor(Func<bool> condition, int iterations = 150)
{
    for (var i = 0; i < iterations && !condition(); i++)
    {
        await Task.Delay(100);
    }
}

static bool ContainsStrictModeMessage(Exception exception)
{
    for (var current = exception; current is not null; current = current.InnerException)
    {
        if (current.Message.Contains("strict registered-only message metadata mode"))
        {
            return true;
        }
    }

    return false;
}

[Handler]
public class MyHandler : IHandleMessages<MyCommand>
{
    public static bool Invoked;
    public static bool ReceivedReplacedInstance;

    public Task Handle(MyCommand message, IMessageHandlerContext context)
    {
        Invoked = true;
        ReceivedReplacedInstance = message.SomeValue == "replaced";
        return Task.CompletedTask;
    }
}

[Handler]
public class OrderPlacedHandler : IHandleMessages<OrderPlaced>
{
    public static bool Invoked;

    public Task Handle(OrderPlaced message, IMessageHandlerContext context)
    {
        Invoked = message.OrderId == "order-1";
        return Task.CompletedTask;
    }
}

[Handler]
public class LargeCommandHandler : IHandleMessages<LargeCommand>
{
    public static bool Invoked;

    public Task Handle(LargeCommand message, IMessageHandlerContext context)
    {
        Invoked = message.Payload.Length == LargeCommand.PayloadLength;
        return Task.CompletedTask;
    }
}

public sealed class ReplacesIncomingMessageInstance : IMutateIncomingMessages
{
    public static bool Replaced;

    public Task MutateIncoming(MutateIncomingMessageContext context)
    {
        if (context.Message is MyCommand)
        {
            context.UpdateMessageInstance(new MyCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

public sealed class ReplacesOutgoingMessage : IMutateOutgoingMessages
{
    public static bool Replaced;

    public Task MutateOutgoing(MutateOutgoingMessageContext context)
    {
        if (context.OutgoingMessage is OutgoingCommand)
        {
            context.UpdateMessage(new OutgoingCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

[Saga]
public class OrderSaga : Saga<OrderSagaData>,
    IAmStartedByMessages<StartOrderCommand>,
    IHandleMessages<HandleOrderCommand>,
    IHandleTimeouts<OrderTimeout>
{
    public static bool Started;
    public static bool Handled;
    public static bool TimedOut;

    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<OrderSagaData> mapper)
    {
        mapper.MapSaga(s => s.OrderId)
            .ToMessage<StartOrderCommand>(m => m.OrderId)
            .ToMessage<HandleOrderCommand>(m => m.OrderId);
    }

    public Task Handle(StartOrderCommand message, IMessageHandlerContext context)
    {
        Started = true;
        return RequestTimeout<OrderTimeout>(context, TimeSpan.FromMilliseconds(300));
    }

    public Task Handle(HandleOrderCommand message, IMessageHandlerContext context)
    {
        Handled = true;
        return Task.CompletedTask;
    }

    public Task Timeout(OrderTimeout state, IMessageHandlerContext context)
    {
        TimedOut = true;
        return Task.CompletedTask;
    }
}

public class OrderSagaData : ContainSagaData
{
    public string OrderId { get; set; } = string.Empty;
}

public class StartOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class HandleOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class OrderTimeout : IMessage;

public class MyCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class OutgoingCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class OrderPlaced : IEvent
{
    public string OrderId { get; set; } = string.Empty;
}

public class LargeCommand : ICommand
{
    // Above the 1 MiB SQS message size limit.
    public const int PayloadLength = 1100 * 1024;

    public string Payload { get; set; } = string.Empty;
}

public class UnregisteredMessage : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class UnobtrusiveCommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public sealed class TrimmedScenarioFeature : Feature
{
    public const string DiagnosticsSectionName = "TrimmedScenario";

    protected override void Setup(FeatureConfigurationContext context)
    {
        context.AddInstaller<TrimmedScenarioInstaller>();
        context.Pipeline.Register("TrimmedScenarioBehavior", new TrimmedScenarioBehavior(), "Verifies a user-defined behavior under trimming and NativeAOT");
        context.Settings.AddStartupDiagnosticsSection(
            DiagnosticsSectionName,
            new TrimmedScenarioDiagnostics { FeatureConfigured = true },
            TrimmedScenarioJsonContext.Default.TrimmedScenarioDiagnostics);
    }
}

public sealed class TrimmedScenarioInstaller : INeedToInstallSomething
{
    public static bool Invoked;

    public Task Install(string identity, CancellationToken cancellationToken = default)
    {
        Invoked = true;
        return Task.CompletedTask;
    }
}

public sealed class TrimmedScenarioBehavior : Behavior<IOutgoingLogicalMessageContext>
{
    public static bool Invoked;

    public override Task Invoke(IOutgoingLogicalMessageContext context, Func<Task> next)
    {
        Invoked = true;
        return next();
    }
}

public sealed class TrimmedScenarioDiagnostics
{
    public bool FeatureConfigured { get; set; }
}

[JsonSerializable(typeof(MyCommand))]
[JsonSerializable(typeof(OutgoingCommand))]
[JsonSerializable(typeof(UnobtrusiveCommand))]
[JsonSerializable(typeof(UnregisteredMessage))]
[JsonSerializable(typeof(StartOrderCommand))]
[JsonSerializable(typeof(HandleOrderCommand))]
[JsonSerializable(typeof(OrderTimeout))]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(LargeCommand))]
public partial class TrimmedEndpointJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(TrimmedScenarioDiagnostics))]
public partial class TrimmedScenarioJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(OrderSagaData))]
public partial class SagaDataJsonContext : JsonSerializerContext
{
}
