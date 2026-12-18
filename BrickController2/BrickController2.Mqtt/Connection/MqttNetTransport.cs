// IMqttTransport over the MQTTnet client library. The only file that knows MQTTnet types (API names of v5).
using System;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace BrickController2.Mqtt.Connection;

/// <summary>
/// Adapter of <see cref="IMqttClient"/> (MQTT 3.1.1, clean session). One instance holds one reusable client.
/// MQTTnet's own event logger is deliberately not subscribed: forwarding it could create a log feedback loop.
/// </summary>
public sealed class MqttNetTransport : IMqttTransport, IDisposable
{
    /// <summary>
    /// Largest accepted payload of an incoming message in bytes; larger messages are ignored.
    /// </summary>
    public const int MaxInboundPayloadBytes = 256;

    // Topics ending like this are delivered even when oversized (without payload): a stop must never be lost to the size cap.
    private const string StopAllTopicSuffix = "/cmd/stop_all";

    private readonly IMqttClient _client;

    // Completed by the client's disconnected event; lets DisconnectAsync wait until that event was delivered (see there).
    private volatile TaskCompletionSource? _disconnectedSignal;

    /// <summary>
    /// Creates the transport.
    /// </summary>
    public MqttNetTransport()
    {
        _client = new MqttClientFactory().CreateMqttClient();
        _client.DisconnectedAsync += _ =>
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
            _disconnectedSignal?.TrySetResult();
            return Task.CompletedTask;
        };
        _client.ApplicationMessageReceivedAsync += args =>
        {
            // Oversized messages are dropped before they are decoded: no subscriber expects more, and a flood of large
            // payloads on a subscribed topic must not cost memory. The one exception is the stop command: its payload is
            // never read, so an oversized one is delivered with an empty payload and still stops.
            var payload = string.Empty;
            if (args.ApplicationMessage.Payload.Length <= MaxInboundPayloadBytes)
            {
                payload = Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray());
            }
            else if (!args.ApplicationMessage.Topic.EndsWith(StopAllTopicSuffix, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            MessageReceived?.Invoke(this, new MqttReceived(args.ApplicationMessage.Topic, payload, args.ApplicationMessage.Retain));
            return Task.CompletedTask;
        };
    }

    /// <inheritdoc />
    public event EventHandler? Disconnected;

    /// <inheritdoc />
    public event EventHandler<MqttReceived>? MessageReceived;

    /// <inheritdoc />
    public bool IsConnected => _client.IsConnected;

    /// <inheritdoc />
    public async Task ConnectAsync(MqttConnectOptions options, CancellationToken token)
    {
        try
        {
            var result = await _client.ConnectAsync(BuildOptions(options), token).ConfigureAwait(false);
            if (result.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized)
            {
                throw new MqttAuthorizationException("not authorised");
            }

            if (result.ResultCode != MqttClientConnectResultCode.Success)
            {
                throw new InvalidOperationException($"broker refused the connection ({result.ResultCode})");
            }
        }
        catch (MqttConnectingFailedException ex) when (IsAuthorizationFailure(ex))
        {
            throw new MqttAuthorizationException("not authorised");
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken token)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        // MQTTnet raises the disconnected event after DisconnectAsync returned. Returning before it arrived lets the event of
        // this (ended) connection hit the handlers of the NEXT connection, which then looks lost and is torn down again
        // (seen: a restart reconnected at once and the retained configs queued for the first connection were discarded).
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _disconnectedSignal = signal;
        await _client.DisconnectAsync(new MqttClientDisconnectOptions(), token).ConfigureAwait(false);
        await signal.Task.WaitAsync(token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PublishAsync(MqttOutgoing message, CancellationToken token)
    {
        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(message.Topic)
            .WithPayload(Encoding.UTF8.GetBytes(message.Payload))
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)message.QosLevel)
            .WithRetainFlag(message.Retain);
        await _client.PublishAsync(builder.Build(), token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> SubscribeAsync(string filter, int qos, CancellationToken token)
    {
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter, (MqttQualityOfServiceLevel)qos)
            .Build();
        var result = await _client.SubscribeAsync(options, token).ConfigureAwait(false);

        // the SUBACK carries one result code per filter; every "granted" code means the broker accepted it
        return result.Items.All(item => item.ResultCode is MqttClientSubscribeResultCode.GrantedQoS0
            or MqttClientSubscribeResultCode.GrantedQoS1
            or MqttClientSubscribeResultCode.GrantedQoS2);
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    // Maps the settings-level options to the MQTTnet builder (the single place where WS/TLS/will are configured).
    private static MqttClientOptions BuildOptions(MqttConnectOptions options)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithClientId(options.ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithKeepAlivePeriod(options.KeepAlive)
            .WithWillTopic(options.WillTopic)
            .WithWillPayload(Encoding.UTF8.GetBytes(options.WillPayload))
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithWillRetain(true);

        if (options.Address.IsWebSocket)
        {
            builder.WithWebSocketServer(ws => ws.WithUri(options.Address.Uri!));
        }
        else
        {
            builder.WithTcpServer(options.Address.Host, options.Address.Port);
        }

        if (options.User is not null)
        {
            builder.WithCredentials(options.User, options.Password ?? string.Empty);
        }

        if (options.UseTls)
        {
            builder.WithTlsOptions(tls =>
            {
                tls.UseTls();
                if (options.AcceptAnyCertificate)
                {
                    // Explicit user choice for self-signed brokers; labelled as such in the settings row.
                    tls.WithCertificateValidationHandler(_ => true);
                }
            });
        }

        return builder.Build();
    }

    // MQTTnet 5 reports a refused connection as MqttConnectingFailedException that carries the result code only in its text.
    // Pinned to MQTTnet 5.2.0.1603 (exception text only; no result code is exposed). Re-check when upgrading:
    // the integration test Credentials_AreAcceptedOrRejectedByTheBroker guards it.
    private static bool IsAuthorizationFailure(MqttConnectingFailedException ex)
        => ex.Message.Contains(nameof(MqttClientConnectResultCode.BadUserNameOrPassword), StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains(nameof(MqttClientConnectResultCode.NotAuthorized), StringComparison.OrdinalIgnoreCase);
}
