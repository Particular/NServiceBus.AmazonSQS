namespace NServiceBus.Transport.SQS;

using System;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// This converter is only used to make sure we are not double storing TimeToBeReceived and ReplyAddress both in
/// the headers and on the transport message wrapper to save space on the SQS message body.
/// The read method is implemented but never used because only the dispatcher uses it to serialize the transport
/// message.
/// </summary>
sealed class ReducedPayloadSerializerConverter : JsonConverter<TransportMessage>
{
    public override TransportMessage Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options) =>
        throw new NotImplementedException("The converter should only be used to serialize outgoing transport messages but never to read incoming transport messages.");

    public override void Write(Utf8JsonWriter writer, TransportMessage value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteString(nameof(TransportMessage.Body), value.Body);
        writer.WriteString(nameof(TransportMessage.S3BodyKey), value.S3BodyKey);

        writer.WritePropertyName(nameof(TransportMessage.Headers));

        writer.WriteStartObject();

        foreach (var kvp in value.Headers)
        {
            writer.WriteString(kvp.Key, kvp.Value);
        }

        writer.WriteEndObject();

        writer.WriteEndObject();
    }
}
