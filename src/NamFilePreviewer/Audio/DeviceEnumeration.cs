using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace NamFilePreviewer.Audio;

public enum MonitorBackend
{
    Asio,
    Wasapi
}

public sealed record AsioDriverInfo(string Name);

public sealed record WasapiEndpointInfo(string Id, string FriendlyName, DataFlow Flow);

public static class DeviceEnumeration
{
    private static readonly Regex AudioBoxHint = new(
        @"AudioBox|PreSonus",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<AsioDriverInfo> ListAsioDrivers()
    {
        try
        {
            return AsioDevice.GetDriverNames()
                .Select(n => new AsioDriverInfo(n))
                .ToArray();
        }
        catch
        {
            return Array.Empty<AsioDriverInfo>();
        }
    }

    public static AsioDriverInfo? PreferAudioBox(IReadOnlyList<AsioDriverInfo> drivers)
    {
        return drivers.FirstOrDefault(d => AudioBoxHint.IsMatch(d.Name))
               ?? drivers.FirstOrDefault();
    }

    public static IReadOnlyList<WasapiEndpointInfo> ListWasapiEndpoints(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator
            .EnumerateAudioEndPoints(flow, DeviceState.Active)
            .Select(d => new WasapiEndpointInfo(d.ID, d.FriendlyName, flow))
            .OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static WasapiEndpointInfo? PreferAudioBox(IReadOnlyList<WasapiEndpointInfo> endpoints)
    {
        return endpoints.FirstOrDefault(e => AudioBoxHint.IsMatch(e.FriendlyName))
               ?? endpoints.FirstOrDefault();
    }
}
