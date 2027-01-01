namespace BrickController2.CreationManagement;

public static class ControllerDefaults
{
    public const int DEFAULT_MAX_SERVO_ANGLE = 90;

    /// <summary>
    /// Largest max servo angle (degrees) that a device offers unless it reports a larger one
    /// (see <see cref="BrickController2.DeviceManagement.Device.GetMaxServoAngleLimit"/>).
    /// </summary>
    public const int DEFAULT_MAX_SERVO_ANGLE_LIMIT = 180;
    public const int DEFAULT_SERVO_BASE_ANGLE = 0;
    public const int DEFAULT_STEPPER_ANGLE = 90;
}
