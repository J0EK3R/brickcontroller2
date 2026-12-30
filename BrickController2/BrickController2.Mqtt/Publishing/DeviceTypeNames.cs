// Maps the internal device type name (enum name) to the manufacturer and the readable model name shown in Home Assistant.
using System.Collections.Generic;

namespace BrickController2.Mqtt.Publishing;

/// <summary>
/// Manufacturer and readable model of a device type. The table is keyed by the enum NAME (a string), so types that exist
/// only on other branches (MKH4, MKH6) can be listed without a compile-time dependency on them. The model names are the
/// ones the app shows (the device type names of the device classes).
/// </summary>
public static class DeviceTypeNames
{
    private const string FallbackManufacturer = "BrickController2";

    private static readonly Dictionary<string, (string Manufacturer, string Model)> Table = new()
    {
        ["SBrick"] = ("SBrick", "SBrick"),
        ["SBrickLight"] = ("SBrick", "SBrick Light"),
        ["BuWizz"] = ("BuWizz", "BuWizz"),
        ["BuWizz2"] = ("BuWizz", "BuWizz 2"),
        ["BuWizz3"] = ("BuWizz", "BuWizz 3"),
        ["Infrared"] = ("LEGO", "Power Functions"),
        ["Boost"] = ("LEGO", "Boost"),
        ["PoweredUp"] = ("LEGO", "Powered Up"),
        ["TechnicHub"] = ("LEGO", "Technic Hub"),
        ["DuploTrainHub"] = ("LEGO", "Duplo Train Hub"),
        ["WeDo2"] = ("LEGO", "WeDo 2.0"),
        ["TechnicMove"] = ("LEGO", "Technic Move"),
        ["RemoteControl"] = ("LEGO", "Remote Control"),
        ["CircuitCubes"] = ("Circuit Cubes", "Circuit Cubes"),
        ["PfxBrick"] = ("PFx Brick", "PFx Brick"),
        ["CaDA_RaceCar"] = ("CaDA", "Race Car"),
        ["MK_DIY"] = ("Mould King", "MK DIY"),
        ["MK3"] = ("Mould King", "MK 3.0"),
        ["MK3_8"] = ("Mould King", "MK 3.8"),
        ["MK4"] = ("Mould King", "MK 4.0"),
        ["MK5"] = ("Mould King", "MK 5.0"),
        ["MK6"] = ("Mould King", "MK 6.0"),
        ["MKH4"] = ("Mould King", "MKH 4.0"),
        ["MKH6"] = ("Mould King", "MKH 6.0"),
        ["JieStarSCM4"] = ("JieStar", "SCM 4"),
        ["JieStarSCM8"] = ("JieStar", "SCM 8"),
        ["PowerBoxMBattery"] = ("PowerBox", "M Battery"),
        ["PowerBoxASeries"] = ("PowerBox", "A Series"),
    };

    /// <summary>
    /// Manufacturer of a device type; <c>BrickController2</c> for unknown types.
    /// </summary>
    /// <param name="typeName">The enum name of the device type.</param>
    public static string Manufacturer(string typeName)
        => Table.TryGetValue(typeName, out var entry) ? entry.Manufacturer : FallbackManufacturer;

    /// <summary>
    /// Readable model name of a device type; the enum name itself for unknown types.
    /// </summary>
    /// <param name="typeName">The enum name of the device type.</param>
    public static string Model(string typeName)
        => Table.TryGetValue(typeName, out var entry) ? entry.Model : typeName;
}
