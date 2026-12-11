namespace Espmon;

/// <summary>What sits between a COM port and the ESP32 on the other end of it.</summary>
public readonly record struct UsbBridge(string Label, string Description, bool IsNative)
{
    public static readonly UsbBridge None = new(string.Empty, string.Empty, false);
    public bool IsKnown => Label.Length > 0;
}

/// <summary>
/// Identifies the USB-to-UART bridge chip (or native USB) from a port's USB
/// vendor and product IDs. The IDs are what the chip reports when it is
/// plugged in, so this works before anything answers on the port.
/// </summary>
public static class UsbBridges
{
    const ushort Wch = 0x1A86;
    const ushort SiliconLabs = 0x10C4;
    const ushort Ftdi = 0x0403;
    const ushort Prolific = 0x067B;
    const ushort Espressif = 0x303A;
    const ushort Adafruit = 0x239A;

    public static UsbBridge Identify(ushort vid, ushort pid)
    {
        if (vid == 0 && pid == 0) return UsbBridge.None; // not a USB port
        return vid switch
        {
            Wch => pid switch
            {
                0x7523 => Bridge("CH340", "WCH CH340"),
                0x7522 => Bridge("CH340", "WCH CH340K"),
                0x5523 => Bridge("CH341", "WCH CH341"),
                0x55D2 => Bridge("CH342", "WCH CH342 (dual)"),
                0x55D3 => Bridge("CH343", "WCH CH343"),
                0x55D4 => Bridge("CH9102", "WCH CH9102"),
                0x55D5 => Bridge("CH344", "WCH CH344 (quad)"),
                0x55D7 => Bridge("CH9103", "WCH CH9103 (dual)"),
                0x55D8 => Bridge("CH9101", "WCH CH9101"),
                _ => Bridge("WCH", "WCH bridge"),
            },
            // CP2102, CP2102N and CP2104 all report EA60, so they can't be told apart.
            SiliconLabs => pid switch
            {
                0xEA60 => Bridge("CP210x", "Silicon Labs CP2102 / CP2102N / CP2104"),
                0xEA70 => Bridge("CP2105", "Silicon Labs CP2105 (dual)"),
                0xEA71 => Bridge("CP2108", "Silicon Labs CP2108 (quad)"),
                _ => Bridge("SiLabs", "Silicon Labs bridge"),
            },
            Ftdi => pid switch
            {
                0x6001 => Bridge("FT232R", "FTDI FT232R"),
                0x6010 => Bridge("FT2232", "FTDI FT2232 (dual)"),
                0x6011 => Bridge("FT4232", "FTDI FT4232 (quad)"),
                0x6014 => Bridge("FT232H", "FTDI FT232H"),
                0x6015 => Bridge("FT-X", "FTDI FT-X series (FT231X / FT230X)"),
                _ => Bridge("FTDI", "FTDI bridge"),
            },
            Prolific => Bridge("PL2303", "Prolific PL2303"),
            // The ESP32's own USB: the S2/S3's USB-OTG (ROM or TinyUSB CDC) or the
            // C3/S3/C6/H2's USB Serial/JTAG controller.
            Espressif => new UsbBridge("USB", pid == 0x1001 ? "Native USB (Espressif USB Serial/JTAG)" : "Native USB (Espressif)", true),
            Adafruit => new UsbBridge("USB", "Native USB (Adafruit)", true),
            _ => Bridge("?", "Unknown USB device"),
        };

        static UsbBridge Bridge(string label, string description) => new(label, description, false);
    }

    /// <summary>The chip's name plus its IDs, for a tooltip.</summary>
    public static string ToolTip(ushort vid, ushort pid)
    {
        var bridge = Identify(vid, pid);
        return bridge.IsKnown ? $"{bridge.Description} ({vid:X4}:{pid:X4})" : string.Empty;
    }
}
