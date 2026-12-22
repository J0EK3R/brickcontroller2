using BrickController2.CreationManagement;
using BrickController2.Helpers;
using BrickController2.DeviceManagement.Macros;
using BrickController2.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.DeviceManagement
{
    public abstract class Device : NotifyPropertyChangedSource
    {
        private readonly IDeviceRepository _deviceRepository;
        private readonly Dictionary<string, NamedSetting> _settings = [];
        protected readonly AsyncLock _asyncLock = new AsyncLock();

        private string _name;
        private string _firmwareVersion = "-";
        private string _hardwareVersion = "-";
        private string _batteryVoltage = "-";

        private volatile DeviceState _deviceState;
        private int _outputLevel;

        internal Device(string name, string address, IDeviceRepository deviceRepository)
        {
            _deviceRepository = deviceRepository;

            _name = name;
            Address = address;
            _deviceState = DeviceState.Disconnected;
            _outputLevel = DefaultOutputLevel;
        }

        public abstract DeviceType DeviceType { get; }
        public string Address { get; }
        public string Id => DeviceId.Get(DeviceType, Address);

        public string Name
        {
            get { return _name; }
            set { _name = value; RaisePropertyChanged(); }
        }

        public string FirmwareVersion
        {
            get { return _firmwareVersion; }
            protected set { _firmwareVersion = value; RaisePropertyChanged(); }
        }

        public string HardwareVersion
        {
            get { return _hardwareVersion; }
            protected set { _hardwareVersion = value; RaisePropertyChanged(); }
        }

        public string BatteryVoltage
        {
            get { return _batteryVoltage; }
            protected set { _batteryVoltage = value; RaisePropertyChanged(); }
        }

        public virtual string BatteryVoltageSign => string.Empty;

        public DeviceState DeviceState
        {
            get { return _deviceState; }
            protected set { _deviceState = value; RaisePropertyChanged(); }
        }

        public int OutputLevel
        {
            get => Volatile.Read(ref _outputLevel);
            protected set
            {
                if (Interlocked.Exchange(ref _outputLevel, value) != value)
                {
                    RaisePropertyChanged();
                }
            }
        }
        public bool HasOutputChannel => NumberOfChannels > 0;

        public abstract int NumberOfChannels { get; }
        public virtual int NumberOfOutputLevels => 1;
        public virtual int DefaultOutputLevel => 1;

        public virtual float AccelarationStep => 0.1F;
        public virtual bool SupportsMacros => false;
        public virtual bool SupportsDynamicMacros => false;
        public virtual IReadOnlyList<MacroDescriptor> AvailableMacros => [];

        /// <summary>
        /// Check whether the output type specified in <paramref name="outputType"/> is supported
        /// for given channel <paramref name="channel"/> 
        /// </summary>
        public virtual bool IsOutputTypeSupported(int channel, ChannelOutputType outputType)
            // by default support motor output type only
            => outputType == ChannelOutputType.NormalMotor;

        public abstract Task<DeviceConnectionResult> ConnectAsync(
            bool reconnect,
            Action<Device> onDeviceDisconnected,
            IEnumerable<ChannelConfiguration> channelConfigurations,
            bool startOutputProcessing,
            bool requestDeviceInformation,
            CancellationToken token);
        public abstract Task DisconnectAsync();

        public abstract void SetOutput(int channel, float value);

        /// <summary>
        /// Sets the output like <see cref="SetOutput"/> and then informs the registered <see cref="IDeviceOutputObserver"/>s.
        /// Used for values that come from the playback of creations and from the manual test controls
        /// of the device page and the channel setup page. If <see cref="SetOutput"/> throws, nothing is published.
        /// The published value is the requested one, not the value the device may have quantised it to.
        /// </summary>
        public void ApplyOutput(int channel, float value)
        {
            SetOutput(channel, value);
            DeviceOutputObservers.Publish(this, channel, value);
        }

        /// <summary>
        /// The lock object of a telegram that this device shares with other devices, or null if it has its own.
        /// Devices of the same batch that return the same object are set while holding this lock, so the shared
        /// telegram is never read between the batches of two devices.
        /// </summary>
        public virtual object? SharedOutputLock => null;

        /// <summary>
        /// Sets several outputs at once, in the given order (a later value of the same channel wins).
        /// Devices that send all channels in one telegram override this to apply the batch atomically.
        /// </summary>
        /// <param name="outputs">The channel outputs to set.</param>
        public virtual void SetOutputs(ReadOnlySpan<ChannelOutput> outputs)
        {
            foreach (var output in outputs)
            {
                SetOutput(output.Channel, output.Value);
            }
        }

        /// <summary>
        /// Sets the outputs like <see cref="SetOutputs"/> and then informs the registered
        /// <see cref="IDeviceOutputObserver"/>s of every entry, in the given order. The observers are
        /// called after <see cref="SetOutputs"/> returned, i.e. never while a shared output lock is held.
        /// If <see cref="SetOutputs"/> throws, nothing is published.
        /// </summary>
        /// <param name="outputs">The channel outputs to set and publish.</param>
        public void ApplyOutputs(ReadOnlySpan<ChannelOutput> outputs)
        {
            SetOutputs(outputs);
            foreach (var output in outputs)
            {
                DeviceOutputObservers.Publish(this, output.Channel, output.Value);
            }
        }

        public virtual bool CanSetOutputLevel => false;
        public virtual void SetOutputLevel(int value) { }

        public virtual ValueTask<IReadOnlyList<MacroDescriptor>> GetMacrosAsync(bool forceRefresh = false, CancellationToken token = default)
             => ValueTask.FromResult(AvailableMacros);
        public virtual Task<bool> ExecuteMacroAsync(MacroInvocation invocation, CancellationToken token)
            => throw new InvalidOperationException("Macros are not supported for this type of device.");

        public virtual bool CanResetOutput(int channel) => false;
        public virtual Task ResetOutputAsync(int channel, float value, CancellationToken token)
        {
            return Task.FromResult(true);
        }

        public virtual bool CanAutoCalibrateOutput(int channel) => false;
        public virtual bool CanChangeMaxServoAngle(int channel) => false;
        public virtual Task<(bool Success, float BaseServoAngle)> AutoCalibrateOutputAsync(int channel, CancellationToken token)
        {
            return Task.FromResult((true, 0F));
        }

        public virtual bool CanBePowerSource => false;

        public virtual bool CanActivateShelfMode => false;

        public virtual Task ActiveShelfModeAsync(CancellationToken token = default)
            => throw new InvalidOperationException("Shelf mode is not supported for this type of device.");

        public async Task RenameDeviceAsync(string newName)
        {
            using (await _asyncLock.LockAsync())
            {
                await _deviceRepository.UpdateDeviceAsync(DeviceType, Address, newName);
                Name = newName;
            }
        }

        public async Task UpdateDeviceSettingsAsync(IEnumerable<NamedSetting> settings)
        {
            using (await _asyncLock.LockAsync())
            {
                // update provided settings, but existing with matching type only
                foreach (var setting in settings ?? [])
                {
                    if (_settings.TryGetValue(setting.Name, out var storedSetting) && setting.Type == storedSetting.Type)
                    {
                        storedSetting.Value = setting.Value;
                    }
                }

                await _deviceRepository.UpdateDeviceAsync(DeviceType, Address, CurrentSettings);

                // let the device apply the new settings (e.g. send them to a connected module)
                await OnDeviceSettingsUpdatedAsync();
            }
        }

        /// <summary>
        /// Called after the device settings were updated and stored. It runs while the device lock is held.
        /// The default implementation does nothing, devices override it to apply the new settings.
        /// </summary>
        protected virtual Task OnDeviceSettingsUpdatedAsync() => Task.CompletedTask;

        public bool HasSettings => _settings.Values.Any();
        public IReadOnlyCollection<NamedSetting> CurrentSettings => _settings.Values;

        protected TValue GetSettingValue<TValue>(string settingName, TValue defaultValue = default!)
        {
            if (_settings.TryGetValue(settingName, out var setting) && setting.Value is TValue value)
            {
                return value;
            }

            return defaultValue;
        }

        protected void SetSettingValue<TValue>(string settingName, IEnumerable<NamedSetting>? settings, string group, TValue defaultValue)
            where TValue: struct
        {
            var foundSetting = settings?.FirstOrDefault(s => s.Name == settingName);
            _settings[settingName] = new NamedSetting
            {
                Name = settingName,
                Value = foundSetting.GetValue(defaultValue),
                Group = group,
                DefaultValue = defaultValue
            };
        }
        protected void SetSettingValue<TValue>(string settingName, IEnumerable<NamedSetting>? settings, TValue defaultValue)
            where TValue : struct
            => SetSettingValue(settingName, settings, string.Empty, defaultValue);

        public override string ToString()
        {
            return Name;
        }

        protected int CheckChannel(int channel)
        {
            if (channel < 0 || channel >= NumberOfChannels)
            {
                throw new ArgumentOutOfRangeException(nameof(channel), $"Invalid channel value: {channel}.");
            }
            return channel;
        }

        protected static float CutOutputValue(float outputValue)
        {
            return Math.Max(-1F, Math.Min(1F, outputValue));
        }
    }
}
