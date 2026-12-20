using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DanteIntercom.Audio;

public sealed record DeviceInfo(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Перечисление звуковых устройств Windows и ASIO-драйверов.</summary>
public static class AudioEngine
{
    public static string[] GetAsioDrivers()
    {
        try { return AsioOut.GetDriverNames(); } catch { return Array.Empty<string>(); }
    }

    public static string PickDanteDriver(string preferred)
    {
        var drivers = GetAsioDrivers();
        if (!string.IsNullOrEmpty(preferred) && drivers.Contains(preferred)) return preferred;
        return drivers.FirstOrDefault(d => d.Contains("Dante", StringComparison.OrdinalIgnoreCase))
               ?? drivers.FirstOrDefault(d => d.Contains("DVS", StringComparison.OrdinalIgnoreCase))
               ?? "";
    }

    public static List<DeviceInfo> GetDevices(DataFlow flow)
    {
        var list = new List<DeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try { list.Add(new DeviceInfo(d.ID, d.FriendlyName)); } catch { }
            }
        }
        catch { }
        return list;
    }

}
