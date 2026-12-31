// StickWorld: a fake sysfs / dev tree with USB sticks, a bundled firmware folder and a fake esptool, for the MCP tool tests.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// Redirects the stick locator (BC2_STICK_SYSFS_ROOT / BC2_STICK_DEV_ROOT), the bundled image folder (BC2_STICK_FIRMWARE_DIR) and esptool
/// (BC2_ESPTOOL) to a temporary folder for the life of the object. The ports are plain files, not ttys, so no stick answers: the tests
/// exercise the refusals of the tools, never a write. Create it BEFORE the <see cref="ExtensionHost"/>.
/// </summary>
public sealed class StickWorld : IDisposable
{
    /// <summary>
    /// MAC of the stick with the lower address.
    /// </summary>
    public const string NewMac = "70:AF:09:DF:54:68";

    /// <summary>
    /// MAC of the other stick.
    /// </summary>
    public const string OldMac = "9C:CC:01:E0:5E:1C";

    private static readonly string[] Variables = ["BC2_STICK_SYSFS_ROOT", "BC2_STICK_DEV_ROOT", "BC2_STICK_FIRMWARE_DIR", "BC2_ESPTOOL"];

    private readonly string _root = Directory.CreateTempSubdirectory("bc2-stickworld").FullName;
    private readonly string?[] _old;

    /// <summary>
    /// Creates the folder with a bundled image 0.4.0 and a fake esptool, and sets the variables.
    /// </summary>
    public StickWorld()
    {
        _old = Array.ConvertAll(Variables, Environment.GetEnvironmentVariable);
        Directory.CreateDirectory(Path.Combine(_root, "sys"));
        Directory.CreateDirectory(Path.Combine(_root, "dev", "serial", "by-id"));
        var firmware = Directory.CreateDirectory(Path.Combine(_root, "firmware")).FullName;
        var image = Image();
        File.WriteAllBytes(Path.Combine(firmware, "fw.bin"), image);
        File.WriteAllText(Path.Combine(firmware, "manifest.json"),
            $$"""{"version":"0.4.0","protocol":"1.3","chip":"esp32s3","flashSize":"8MB","sha256":"{{Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant()}}","file":"fw.bin","sourceCommit":"4342d39"}""");
        var esptool = Path.Combine(_root, "esptool");
        File.WriteAllText(esptool, "#!/bin/sh\necho esptool v5.7.0\n");
        File.SetUnixFileMode(esptool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Environment.SetEnvironmentVariable("BC2_STICK_SYSFS_ROOT", Path.Combine(_root, "sys"));
        Environment.SetEnvironmentVariable("BC2_STICK_DEV_ROOT", Path.Combine(_root, "dev"));
        Environment.SetEnvironmentVariable("BC2_STICK_FIRMWARE_DIR", firmware);
        Environment.SetEnvironmentVariable("BC2_ESPTOOL", esptool);
    }

    /// <summary>
    /// Plugs a stick: creates the sysfs entries like the kernel, the device node and the by-id link like udev.
    /// </summary>
    /// <param name="name">tty name, for example ttyACM0.</param>
    /// <param name="mac">MAC of the stick (its USB serial number).</param>
    public void Plug(string name, string mac)
    {
        var usbDevice = Path.Combine(_root, "devices", name);
        var usbInterface = Path.Combine(usbDevice, name + ":1.0");
        var tty = Path.Combine(usbInterface, "tty", name);
        Directory.CreateDirectory(tty);
        File.WriteAllText(Path.Combine(usbDevice, "idVendor"), "303a\n");
        File.WriteAllText(Path.Combine(usbDevice, "idProduct"), "1001\n");
        File.WriteAllText(Path.Combine(usbDevice, "serial"), mac + "\n");
        Directory.CreateSymbolicLink(Path.Combine(tty, "device"), "../../../" + name + ":1.0");
        Directory.CreateSymbolicLink(Path.Combine(_root, "sys", name), tty);
        File.WriteAllText(Path.Combine(_root, "dev", name), string.Empty);
        File.CreateSymbolicLink(Path.Combine(_root, "dev", "serial", "by-id", $"usb-fake-{mac}-if00"), "../../" + name);
    }

    /// <summary>
    /// A minimal merged ESP32-S3 image with the BC2 application descriptor.
    /// </summary>
    /// <param name="length">Size of the image in bytes (the real image is about 0.5 MB, the largest accepted one 8 MB).</param>
    public static byte[] Image(int length = 0x11000)
    {
        var image = new byte[length];
        image[0] = 0xE9;
        image[3] = 0x3F; // 8 MB
        image[12] = 0x09; // chip id ESP32-S3
        BitConverter.GetBytes(0xABCD5432u).CopyTo(image, 0x10020);
        Encoding.ASCII.GetBytes("v0.4.0").CopyTo(image, 0x10020 + 16);
        Encoding.ASCII.GetBytes("bc2-usb-advertiser").CopyTo(image, 0x10020 + 48);
        return image;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        for (var i = 0; i < Variables.Length; i++)
        {
            Environment.SetEnvironmentVariable(Variables[i], _old[i]);
        }

        Directory.Delete(_root, recursive: true);
    }
}
