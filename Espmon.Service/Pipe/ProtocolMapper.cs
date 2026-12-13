using System.Runtime.Versioning;

namespace Espmon.Service;

/// <summary>Converts controller state into protocol structs.</summary>
[SupportedOSPlatform("windows")]
static class ProtocolMapper
{
    public static ProviderInfo ToInfo(ProviderController provider) => new()
    {
        Identifier = provider.Identifier,
        Name = provider.Name,
        Description = provider.Description,
        IsStarted = provider.IsStarted,
        Revision = provider.Revision,
        IsRemovable = provider.IsRemovable
    };

    public static ScreenInfo ToInfo(ScreenController screen)
    {
        var json = screen.ToJsonString();
        if (!ServiceFrame.Fits(json, 16384))
        {
            throw new ServiceException(ServiceResult.ResultError, $"Screen '{screen.Name}' is too large to transfer.");
        }
        return new ScreenInfo { Name = screen.Name, Revision = screen.Revision, Json = json };
    }

    public static DeviceInfo ToInfo(DeviceController device)
    {
        var json = device.ToJsonString();
        if (!ServiceFrame.Fits(json, 4096))
        {
            throw new ServiceException(ServiceResult.ResultError, $"Device '{device.Name}' is too large to transfer.");
        }
        return new DeviceInfo { Name = device.Name, Revision = device.Revision, Json = json };
    }

    public static SessionInfo ToInfo(SessionController session) => new()
    {
        SerialNumber = session.SerialNumber,
        PortName = session.PortName,
        Status = session.Status,
        DeviceName = session.Device?.Name ?? string.Empty,
        ScreenIndex = session.ScreenIndex,
        ScreenName = session.Screen?.Name ?? string.Empty,
        Upgrade = session.Upgrade,
        ID = (short)session.Id,
        VersionMajor = (ushort)session.VersionMajor,
        VersionMinor = (ushort)session.VersionMinor,
        Build = session.Build,
        MacAddress = session.MacAddress,
        DisplayName = session.DisplayName,
        Slug = session.Slug,
        HorizontalResolution = (ushort)session.HorizontalResolution,
        VerticalResolution = (ushort)session.VerticalResolution,
        IsMonochrome = session.IsMonochrome,
        Dpi = session.Dpi,
        PixelSize = session.PixelSize,
        Input = session.Input,
        UsbVid = session.UsbVid,
        UsbPid = session.UsbPid,
        AutoUpgrading = session.AutoUpgrading,
        AutoUpgradeError = session.AutoUpgradeError
    };
}
