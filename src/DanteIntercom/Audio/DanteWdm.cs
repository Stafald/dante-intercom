using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;

namespace DanteIntercom.Audio;

/// <summary>Устройство Windows, за которым стоят каналы DVS с First по Last (нумерация с 1).</summary>
public sealed record DanteWdmDevice(string Id, string Name, int First, int Last);

/// <summary>Поиск стереопар Dante Virtual Soundcard среди звуковых устройств Windows.</summary>
public static class DanteWdm
{
    private static readonly Regex Range = new(@"(\d+)\s*[-–]\s*(\d+)", RegexOptions.Compiled);

    /// <summary>«DVS Receive 3-4 (Dante Virtual Soundcard)» → 3..4; чужие устройства → null.</summary>
    public static (int First, int Last)? ParseChannels(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (!name.Contains("DVS", StringComparison.OrdinalIgnoreCase) && !name.Contains("Dante", StringComparison.OrdinalIgnoreCase)) return null;
        var m = Range.Match(name);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int a) || !int.TryParse(m.Groups[2].Value, out int b)) return null;
        return a >= 1 && b >= a && b <= 128 ? (a, b) : null;
    }

    public static List<DanteWdmDevice> Find(DataFlow flow) => Pick(AudioEngine.GetDevices(flow));

    public static List<DanteWdmDevice> Pick(IEnumerable<DeviceInfo> devices) =>
        devices.Select(d => (d, ch: ParseChannels(d.Name))).Where(x => x.ch != null)
               .Select(x => new DanteWdmDevice(x.d.Id, x.d.Name, x.ch.Value.First, x.ch.Value.Last))
               .OrderByDescending(d => d.Name.Contains("DVS", StringComparison.OrdinalIgnoreCase)).ThenBy(d => d.First).ToList();

    /// <summary>«1–16» или «1–4, 7–8» — для подсказки в интерфейсе.</summary>
    public static string Describe(IEnumerable<DanteWdmDevice> devs)
    {
        var parts = new List<(int A, int B)>();
        foreach (var d in devs.OrderBy(x => x.First))
        {
            if (parts.Count > 0 && d.First <= parts[^1].B + 1) parts[^1] = (parts[^1].A, Math.Max(parts[^1].B, d.Last));
            else parts.Add((d.First, d.Last));
        }
        return parts.Count == 0 ? "нет" : string.Join(", ", parts.Select(p => $"{p.A}–{p.B}"));
    }
}
