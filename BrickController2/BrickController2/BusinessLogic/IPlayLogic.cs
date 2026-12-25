using BrickController2.CreationManagement;
using BrickController2.PlatformServices.InputDevice;
using System.Threading.Tasks;

namespace BrickController2.BusinessLogic
{
    public interface IPlayLogic
    {
        ControllerProfile? ActiveProfile { get; set; }

        /// <summary>
        /// The creation this playback plays (set by the Play page); only used to tell observers what is played.
        /// </summary>
        Creation? Creation { get; set; }

        CreationValidationResult ValidateCreation(Creation creation);
        bool ValidateControllerAction(ControllerAction controllerAction);

        void StartPlay();
        void StopPlay();

        void ProcessGameControllerEvent(InputDeviceEventArgs e);

        /// <summary>
        /// Stops everything of this playback: stops all sequences and toggle macros, forgets the latched state of the
        /// controller actions (toggle buttons, accelerators, trains, axis values) and writes zero to every output of the
        /// active profile.
        /// Safe to call from any thread, also while input events are processed.
        /// The zero writes use <c>SetOutput</c> directly; a caller that tracks output values writes zero itself afterwards.
        /// Best effort for the outputs: the profile is read with up to three attempts; if it keeps being edited at that very
        /// moment, only the outputs read so far are zeroed. The state reset and the stop of sequences and macros always happen.
        /// </summary>
        void StopAllOutputs();
    }
}
