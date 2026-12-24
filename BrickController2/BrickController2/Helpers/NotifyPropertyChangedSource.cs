using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BrickController2.Helpers
{
    /// <summary>
    /// Base class of the observable core objects. Property change notifications are posted to a dispatcher, by default the
    /// MAUI main thread (the behaviour of every MAUI head).
    /// </summary>
    public abstract class NotifyPropertyChangedSource : INotifyPropertyChanged
    {
        /// <summary>
        /// Posts an action to the thread that delivers the notifications. The MAUI heads keep the default; a host without
        /// MAUI Essentials (the Linux host) replaces it once at composition time, before any device exists, because the
        /// reference assembly of MAUI Essentials throws on <c>MainThread</c>.
        /// </summary>
        public static Action<Action> Dispatch { get; set; } = Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread;

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void RaisePropertyChanged([CallerMemberName]string? propertyName = null)
        {
            if (PropertyChanged is null)
                return;

            Dispatch(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName)));
        }
    }
}
