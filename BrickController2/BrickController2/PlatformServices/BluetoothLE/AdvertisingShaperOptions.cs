using System;

namespace BrickController2.PlatformServices.BluetoothLE
{
    /// <summary>
    /// All tunable values of the advertising shaper in one place.
    /// The defaults are derived from the advertising interval of 100 ms plus a random delay of 0-10 ms per
    /// advertising event and from the receivers, which stop after about 2 s without a telegram.
    /// </summary>
    public sealed class AdvertisingShaperOptions
    {
        /// <summary>
        /// Time a telegram stays on a set before the set may be given to another stream (multiplexing).
        /// One advertising interval (100 ms) + random delay (10 ms) + margin (10 ms), so at least one advertising
        /// event surely happens while the telegram is on the set.
        /// </summary>
        public TimeSpan Dwell { get; init; } = TimeSpan.FromMilliseconds(120);

        /// <summary>
        /// Switch the advertising of a set off and on again when its data is replaced ("kick", see
        /// <see cref="IAdvertisingSlot.KickAsync"/>). The first event then follows within a few milliseconds, so the shorter
        /// <see cref="KickDwell"/> is enough. It costs three controller commands per replacement and is not proven on
        /// every phone, therefore it is off by default.
        /// </summary>
        public bool UseKick { get; init; }

        /// <summary>
        /// The <see cref="Dwell"/> used instead when <see cref="UseKick"/> is on: no wait for the next advertising event,
        /// only the time for the commands plus the first event.
        /// </summary>
        public TimeSpan KickDwell { get; init; } = TimeSpan.FromMilliseconds(50);

        /// <summary>
        /// Time within which every stream should get a set at least once while multiplexing (about four chances
        /// inside the 2 s receiver timeout). Decides how many streams may be pinned to a set, see <see cref="HotWindow"/>.
        /// </summary>
        public TimeSpan RepeatBudget { get; init; } = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// A stream that was not on air for this long goes first in the queue. Half of the receiver timeout, clearly
        /// longer than a normal rotation cycle so that changed streams are not outrun by streams that are only "late".
        /// </summary>
        public TimeSpan OverdueAfter { get; init; } = TimeSpan.FromMilliseconds(1000);

        /// <summary>
        /// A stream whose data changed within this time is "hot". Hot streams keep a set of their own (are pinned)
        /// as long as the other streams still meet the <see cref="RepeatBudget"/>.
        /// </summary>
        public TimeSpan HotWindow { get; init; } = TimeSpan.FromMilliseconds(1000);

        /// <summary>
        /// Upper limit for the number of sets the shaper tries to start (the real limit is found at runtime).
        /// </summary>
        public int MaxSets { get; init; } = 8;

        /// <summary>
        /// Delay before the first attempt to start another set after a start failed while other sets run (set limit reached).
        /// </summary>
        public TimeSpan InitialProbeDelay { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The probe delay doubles while the attempts keep failing, up to this value.
        /// </summary>
        public TimeSpan MaxProbeDelay { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Minimum delay before a set that was lost or failed is created again; also the first retry delay while no set runs.
        /// </summary>
        public TimeSpan RestartDelay { get; init; } = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// Upper limit for the time a stopping stream waits for its last telegram to be on air.
        /// </summary>
        public TimeSpan StopFlushTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Time a set may take to report its start. A slow start must not be taken for "no set free", so this is
        /// much longer than the normal callback time; a successful start returns at once. The platform passes it to the
        /// slot it creates, the shaper waits a little longer than that.
        /// </summary>
        public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Time the start of the first stream waits for the first start attempt of a set. A start that takes
        /// longer continues in the background.
        /// </summary>
        public TimeSpan StartAttemptWait { get; init; } = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// While no set runs at all a failed start is retried after <see cref="RestartDelay"/>, doubling up to this value.
        /// There is nothing to protect then and the set limit is not worth learning.
        /// </summary>
        public TimeSpan MaxNoSetRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Upper limit for one operation on a slot. The slots have their own, shorter callback timeouts;
        /// this only guarantees that the scheduler can never hang on a slot.
        /// </summary>
        public TimeSpan SlotOperationTimeout { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Minimum spacing the handlers keep between two updates of a stream (reported as
        /// <see cref="IBluetoothLEAdvertiserDevice.MinUpdateInterval"/>). It only prevents a busy loop: updates are
        /// merged by the shaper anyway.
        /// </summary>
        public TimeSpan MinUpdateInterval { get; init; } = TimeSpan.FromMilliseconds(20);
    }
}
