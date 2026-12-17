// Policy check that every control tool runs first.
using BrickController2.McpServer.Control.Settings;

namespace BrickController2.McpServer.Control;

/// <summary>
/// Checks the two switches. The tools stay listed while the switches are off (the tool list is static) but fail here.
/// The switches are read at every call.
/// </summary>
public sealed class ControlGate
{
    private readonly IMcpControlSettings _settings;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the gate.
    /// </summary>
    /// <param name="settings">The switches.</param>
    /// <param name="audit">Audit trace.</param>
    public ControlGate(IMcpControlSettings settings, ControlAudit audit)
    {
        _settings = settings;
        _audit = audit;
    }

    /// <summary>
    /// Requires "allow control".
    /// </summary>
    public void RequireControl()
    {
        if (!_settings.AllowControl)
        {
            _audit.Warning("control call refused: allow control is off");
            throw ControlErrors.Make(ControlErrors.ControlDisabled, "Device control is switched off. The user must enable 'MCP allow control' in the app settings.");
        }
    }

    /// <summary>
    /// Requires "allow control" and "allow raw send".
    /// </summary>
    public void RequireRaw()
    {
        RequireControl();
        if (!_settings.AllowRaw)
        {
            _audit.Warning("raw call refused: allow raw send is off");
            throw ControlErrors.Make(ControlErrors.RawDisabled, "Raw sending is switched off. The user must enable 'MCP allow raw send' in the app settings.");
        }
    }
}
