namespace NServiceBus.Transport.SQS;

using System.Text.Json.Serialization;

[JsonSourceGenerationOptions(Converters = [typeof(ReducedPayloadSerializerConverter)])]
[JsonSerializable(typeof(TransportMessage))]
partial class OutgoingTransportMessageSerializerContext : JsonSerializerContext
{
}
