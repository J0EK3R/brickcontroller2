// Constants of the MQTT control source: timings, limits and names (not user-configurable on purpose).
using System;

namespace BrickController2.Mqtt.Control;

/// <summary>
/// Fixed parameters of the control source. They are constants, not settings: a safe watchdog must not be configurable
/// into an unsafe state from the settings page.
/// </summary>
public static class MqttControlOptions
{
    /// <summary>
    /// How long a held input (button down, axis not zero) or the optional session heartbeat may stay silent before everything stops.
    /// A publisher has to repeat a held value at least this often; recommended is every 500 ms.
    /// </summary>
    public static readonly TimeSpan LeaseTimeout = TimeSpan.FromMilliseconds(2000);

    /// <summary>
    /// Period of the watchdog timer. The worst case delay of a stop is <see cref="LeaseTimeout"/> plus this period.
    /// </summary>
    public static readonly TimeSpan WatchdogTick = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Minimum time between two honoured <c>cmd/refresh</c> messages.
    /// </summary>
    public static readonly TimeSpan RefreshMinInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Selectable values (seconds) of the "MQTT max hold time" setting.
    /// </summary>
    public static readonly int[] HoldChoices = [5, 10, 20, 30, 60];

    /// <summary>
    /// Default of the maximum hold time (seconds).
    /// </summary>
    public const int DefaultHoldSeconds = 10;

    /// <summary>
    /// Shortest watchdog timer delay when a hold deadline is near (a 0.2 s tap is released after about 0.2-0.25 s).
    /// </summary>
    public static readonly TimeSpan MinTimerDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Id of the single controller; also the topic segment (<c>input/1</c>).
    /// </summary>
    public const int ControllerNumber = 1;

    /// <summary>
    /// Id of the input device as used in controller profiles ("specific controller" mappings store it).
    /// </summary>
    public const string InputDeviceId = "MQTT 1";

    /// <summary>
    /// Display name of the input device.
    /// </summary>
    public const string InputDeviceName = "MQTT controller 1";

    /// <summary>
    /// Longest accepted input code (topic segment after <c>button/</c> or <c>axis/</c>).
    /// </summary>
    public const int MaxCodeLength = 32;

    /// <summary>
    /// Most distinct codes the input device remembers; further new codes are ignored (the device never forgets a key).
    /// </summary>
    public const int MaxCodes = 256;

    /// <summary>
    /// Most inputs that may be held (non-neutral) at the same time.
    /// </summary>
    public const int MaxLeases = 64;

    /// <summary>
    /// Most inputs that are remembered as "blocked until neutral" after a stop.
    /// </summary>
    public const int MaxBlocked = 64;

    /// <summary>
    /// Capacity of the queue between the MQTT thread and the UI thread; when it is full everything is stopped.
    /// </summary>
    public const int QueueCapacity = 512;

    /// <summary>
    /// Most samples handed to the input device per UI thread run (then the pump re-posts itself).
    /// </summary>
    public const int DrainBatch = 64;

    /// <summary>
    /// Rate limit (messages per second, also the burst size) of all button, axis and heartbeat messages.
    /// </summary>
    public const int MessagesPerSecond = 200;

    /// <summary>
    /// Rate limit (per second, also the burst size) of honoured <c>cmd/stop_all</c> messages.
    /// </summary>
    public const int StopAllPerSecond = 5;

    /// <summary>
    /// Name in the <c>features</c> object of the info topic.
    /// </summary>
    public const string FeatureName = "control";

    /// <summary>
    /// Logger category of the control source. It deliberately does not start with <c>BrickController2.Mqtt</c>, because the
    /// log pipeline excludes that prefix (feedback loop guard) and the stop reasons must reach <c>P/log/warn</c>.
    /// Logging only queues a message, an incoming message cannot cause a log line that causes an incoming message.
    /// </summary>
    public const string LogCategory = "BrickController2.Control.Mqtt";
}
