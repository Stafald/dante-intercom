using System.Text.Json;
using System.Text.Json.Serialization;

namespace DanteIntercom;

public enum PttMode
{
    /// <summary>Короткое нажатие фиксирует, удержание — работает пока держишь (как на панелях Riedel).</summary>
    Auto = 0,
    /// <summary>Только удержание.</summary>
    Momentary = 1,
    /// <summary>Каждое нажатие включает/выключает.</summary>
    Latch = 2,
}

public sealed class ChannelSettings
{
    public string Name { get; set; } = "";
    public bool Listen { get; set; } = true;
    /// <summary>Громкость прослушивания 0..2 (1 = 0 dB).</summary>
    public float Volume { get; set; } = 1f;
    public Hotkey Hotkey { get; set; } = Hotkey.None;
}

public sealed class AppSettings
{
    public const int ChannelCount = 10;

    // --- Аудио ---
    public string AsioDriver { get; set; } = "";
    public int SampleRate { get; set; } = 48000;
    /// <summary>Первый входной канал DVS (1-based). По умолчанию 11 → каналы 11..20.</summary>
    public int FirstInputChannel { get; set; } = 11;
    /// <summary>Первый выходной канал DVS (1-based). По умолчанию 11 → каналы 11..20.</summary>
    public int FirstOutputChannel { get; set; } = 11;
    public string MicDeviceId { get; set; } = "";
    public string HeadphonesDeviceId { get; set; } = "";
    /// <summary>Целевой буфер синхронизации между ASIO и устройствами Windows, мс.</summary>
    public int BufferMs { get; set; } = 30;
    public float MicGainDb { get; set; } = 0f;
    public float MasterVolume { get; set; } = 1f;

    // --- Каналы ---
    public List<ChannelSettings> Channels { get; set; } = new();
    public Hotkey ReplyHotkey { get; set; } = Hotkey.None;
    public Hotkey ClearAllHotkey { get; set; } = Hotkey.None;

    // --- PTT ---
    public PttMode PttMode { get; set; } = PttMode.Auto;
    public int TapThresholdMs { get; set; } = 300;
    public bool SuppressHotkeys { get; set; } = false;

    // --- Индикация ---
    public float ActivityThresholdDb { get; set; } = -45f;
    public int ActivityHoldMs { get; set; } = 700;

    // --- Окно ---
    public bool AlwaysOnTop { get; set; } = false;
    public int WindowX { get; set; } = int.MinValue;
    public int WindowY { get; set; } = int.MinValue;
    public int WindowW { get; set; } = 0;
    public int WindowH { get; set; } = 0;

    // --- Обновления ---
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Необязательный токен GitHub (нужен только если репозиторий приватный).</summary>
    public string GitHubToken { get; set; } = "";

    [JsonIgnore]
    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DanteIntercom");

    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        AppSettings s = null;
        try
        {
            if (File.Exists(FilePath))
                s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
        }
        catch
        {
            try { File.Copy(FilePath, FilePath + ".broken", true); } catch { }
        }
        s ??= new AppSettings();
        s.Normalize();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, FilePath, true);
        }
        catch { /* не критично */ }
    }

    public void Normalize()
    {
        Channels ??= new List<ChannelSettings>();
        while (Channels.Count < ChannelCount) Channels.Add(new ChannelSettings());
        if (Channels.Count > ChannelCount) Channels.RemoveRange(ChannelCount, Channels.Count - ChannelCount);
        for (int i = 0; i < ChannelCount; i++)
        {
            Channels[i] ??= new ChannelSettings();
            if (string.IsNullOrWhiteSpace(Channels[i].Name)) Channels[i].Name = $"Канал {i + 1}";
            Channels[i].Hotkey ??= Hotkey.None;
            Channels[i].Volume = Math.Clamp(Channels[i].Volume, 0f, 2f);
        }
        ReplyHotkey ??= Hotkey.None;
        ClearAllHotkey ??= Hotkey.None;
        if (SampleRate <= 0) SampleRate = 48000;
        FirstInputChannel = Math.Clamp(FirstInputChannel, 1, 512);
        FirstOutputChannel = Math.Clamp(FirstOutputChannel, 1, 512);
        BufferMs = Math.Clamp(BufferMs, 5, 500);
        TapThresholdMs = Math.Clamp(TapThresholdMs, 100, 1500);
        ActivityHoldMs = Math.Clamp(ActivityHoldMs, 100, 5000);
        MasterVolume = Math.Clamp(MasterVolume, 0f, 2f);
        MicGainDb = Math.Clamp(MicGainDb, -30f, 30f);
        AsioDriver ??= "";
        MicDeviceId ??= "";
        HeadphonesDeviceId ??= "";
        GitHubToken ??= "";
    }

    public AppSettings Clone()
    {
        var c = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOpts), JsonOpts);
        c.Normalize();
        return c;
    }
}
