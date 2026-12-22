using BrickController2.CreationManagement;
using BrickController2.DeviceManagement;
using System.Collections.Generic;
using System.Threading;

namespace BrickController2.BusinessLogic
{
    public class SequencePlayer : ISequencePlayer
    {
        private const int _playerIntervalMs = 50;

        private readonly IDeviceManager _deviceManager;

        private readonly IDictionary<(string DeviceId, int Channel), (Sequence Sequence, bool Invert, int? StartTimeMs)> _sequences = new Dictionary<(string, int), (Sequence, bool, int?)>();
        private readonly object _lock = new object();

        private Timer? _playerTimer;
        private int _timeSinceStartMs;

        public SequencePlayer(IDeviceManager deviceManager)
        {
            _deviceManager = deviceManager;
        }

        public void StartPlayer()
        {
            lock (_lock)
            {
                StopPlayer();

                lock (_sequences)
                {
                    _sequences.Clear();
                }

                _timeSinceStartMs = 0;
                _playerTimer = new Timer((_) =>
                {
                    lock (_lock)
                    {
                        ProcessSequences();
                        _timeSinceStartMs += _playerIntervalMs;
                    }
                },
                null,
                0,
                _playerIntervalMs);
            }
        }

        public void StopPlayer()
        {
            lock (_lock)
            {
                _playerTimer?.Dispose();
                _playerTimer = null;

                lock (_sequences)
                {
                    _sequences.Clear();
                }
            }
        }

        public void ToggleSequence(string deviceId, int channel, bool invert, Sequence sequence)
        {
            lock (_sequences)
            {
                if (_sequences.ContainsKey((deviceId, channel)))
                {
                    _sequences.Remove((deviceId, channel));

                    var device = _deviceManager.GetDeviceById(deviceId);
                    device?.ApplyOutput(channel, 0);
                }
                else
                {
                    _sequences[(deviceId, channel)] = (sequence, invert, null);
                }
            }
        }

        public void StartSequence(string deviceId, int channel, bool invert, Sequence sequence)
        {
            lock (_sequences)
            {
                if (!_sequences.ContainsKey((deviceId, channel)))
                {
                    _sequences[(deviceId, channel)] = (sequence, invert, null);
                }
            }
        }

        public void StopSequence(string deviceId, int channel)
        {
            lock (_sequences)
            {
                if (_sequences.Remove((deviceId, channel)))
                {
                    var device = _deviceManager.GetDeviceById(deviceId);
                    device?.ApplyOutput(channel, 0);
                }
            }
        }

        public void StopAllSequences()
        {
            // same lock as StopSequence: the player tick cannot re-drive a sequence that was removed here
            lock (_sequences)
            {
                var running = new List<(string DeviceId, int Channel)>(_sequences.Keys);
                _sequences.Clear();

                foreach (var (deviceId, channel) in running)
                {
                    try
                    {
                        _deviceManager.GetDeviceById(deviceId)?.SetOutput(channel, 0);
                    }
                    catch
                    {
                        // best effort: one failing device must not keep the others running
                    }
                }
            }
        }

        private void ProcessSequences()
        {
            // outputs of this tick, so each device gets them as one batch
            var outputBatch = new OutputBatch();

            try
            {
                lock (_sequences)
                {
                    // the outputs are set while the lock is held, so a stop or toggle of a sequence cannot be
                    // overwritten by a stale value of this tick, and they are set even if a sequence failed
                    try
                    {
                        IList<(string DeviceId, int Channel)> sequencesToRemove = new List<(string, int)>();

                        foreach (var kvp in _sequences)
                        {
                            // Start the sequence "now" if it hasn't been started yet
                            // (kvp is a copy taken before the start time was stored, so it is read back from the dictionary below)
                            if (!kvp.Value.StartTimeMs.HasValue)
                            {
                                _sequences[kvp.Key] = (kvp.Value.Sequence, kvp.Value.Invert, _timeSinceStartMs);
                            }

                            if (!ProcessSequence(kvp.Key.DeviceId, kvp.Key.Channel, kvp.Value.Sequence, kvp.Value.Invert, _sequences[kvp.Key].StartTimeMs!.Value, _timeSinceStartMs, outputBatch))
                            {
                                sequencesToRemove.Add((kvp.Key.DeviceId, kvp.Key.Channel));
                            }
                        }

                        foreach (var key in sequencesToRemove)
                        {
                            _sequences.Remove(key);
                        }
                    }
                    finally
                    {
                        outputBatch.Apply();
                    }
                }
            }
            catch
            {
            }
        }

        private bool ProcessSequence(string deviceId, int channel, Sequence sequence, bool invert, int startTimeMs, int nowMs, OutputBatch outputBatch)
        {
            if (sequence.ControlPoints.Count == 0)
            {
                return false;
            }

            var sequenceDurationMs = sequence.TotalDurationMs;
            var elapsedTimeMs = nowMs - startTimeMs;

            if ((!sequence.Loop && (sequenceDurationMs <= elapsedTimeMs)) || sequenceDurationMs == 0)
            {
                // Sequence is not looping and has finished
                return false;
            }

            var sequenceTimeMs = elapsedTimeMs - ((elapsedTimeMs / sequenceDurationMs) * sequenceDurationMs);

            SequenceControlPoint controlPoint1 = sequence.ControlPoints[0];
            SequenceControlPoint? controlPoint2 = controlPoint1;
            var controlPoint1StartTimeMs = 0;
            var controlPoint1DurationMs = controlPoint1.DurationMs;

            for (int i = 1; i <= sequence.ControlPoints.Count; i++)
            {
                controlPoint2 = i < sequence.ControlPoints.Count ? 
                    sequence.ControlPoints[i] :
                    sequence.Loop ?
                        sequence.ControlPoints[0] :
                        controlPoint1;

                var controlPoint2StartTimeMs = controlPoint1StartTimeMs + controlPoint1DurationMs;

                if (controlPoint1StartTimeMs <= sequenceTimeMs && sequenceTimeMs < controlPoint2StartTimeMs)
                {
                    // Found the 2 control points where the player is at the moment
                    break;
                }
                else
                {
                    controlPoint1 = controlPoint2;
                    controlPoint1StartTimeMs = controlPoint2StartTimeMs;
                    controlPoint1DurationMs = controlPoint2.DurationMs;
                    controlPoint2 = null;
                }
            }

            var value = controlPoint1.Value;

            if (sequence.Interpolate)
            {
                var value1 = controlPoint1.Value;
                var value2 = controlPoint2?.Value ?? value1;

                var relativeSequenceTime = (float)(sequenceTimeMs - controlPoint1StartTimeMs);

                if (relativeSequenceTime != 0 && controlPoint1DurationMs != 0)
                {
                    value = value1 + ((relativeSequenceTime / controlPoint1DurationMs) * (value2 - value1));
                }
            }

            var device = _deviceManager.GetDeviceById(deviceId);
            value = invert ? -1 * value : value;
            if (device != null)
            {
                outputBatch.Add(device, channel, value);
            }

            return true;
        }
    }
}
