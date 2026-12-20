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

public sealed class AppSettings
{
    // --- Режим запуска: "" (спросить), "panel", "matrix" ---
    public string Mode { get; set; } = "";
    /// <summary>Режим выбран явно в этом экземпляре — только тогда он перезаписывается на диске.</summary>
    [JsonIgnore] public bool ModeExplicit { get; set; }

    // --- Подключение панели ---
    /// <summary>Адрес матрицы (host[:port]). Пусто — автопоиск в сети.</summary>
    public string ServerAddress { get; set; } = "";
    public int ServerPort { get; set; } = Protocol.Net.DefaultPort;
    public string ClientName { get; set; } = Environment.MachineName;
    public string LastRoleId { get; set; } = "";

    // --- Аудио панели ---
    public string MicDeviceId { get; set; } = "";
    public string HeadphonesDeviceId { get; set; } = "";
    /// <summary>Джиттер-буфер приёма, мс.</summary>
    public int BufferMs { get; set; } = 40;
    public float MicGainDb { get; set; } = 0f;
    public float MasterVolume { get; set; } = 1f;

    // --- Клавиши (ключ — "roleId|targetId") ---
    public Dictionary<string, Hotkey> KeyHotkeys { get; set; } = new();
    public Dictionary<string, float> KeyVolumes { get; set; } = new();
    public Dictionary<string, bool> KeyListen { get; set; } = new();
    public Hotkey ReplyHotkey { get; set; } = Hotkey.None;
    public Hotkey ClearAllHotkey { get; set; } = Hotkey.None;

    // --- PTT ---
    public PttMode PttMode { get; set; } = PttMode.Auto;
    public int TapThresholdMs { get; set; } = 300;
    public bool SuppressHotkeys { get; set; } = false;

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

    public static string KeyId(string roleId, string target) => roleId + "|" + target;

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
            if (!ModeExplicit && File.Exists(FilePath))
            {
                // другой экземпляр (панель/матрица) мог сменить режим — не затираем его
                try
                {
                    var disk = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
                    if (disk != null) Mode = disk.Mode ?? "";
                }
                catch { }
            }
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, FilePath, true);
        }
        catch { /* не критично */ }
    }

    public void Normalize()
    {
        Mode ??= "";
        ServerAddress ??= "";
        if (ServerPort <= 0 || ServerPort > 65000) ServerPort = Protocol.Net.DefaultPort;
        if (string.IsNullOrWhiteSpace(ClientName)) ClientName = Environment.MachineName;
        LastRoleId ??= "";
        KeyHotkeys ??= new(); KeyVolumes ??= new(); KeyListen ??= new();
        foreach (var k in KeyHotkeys.Keys.ToList()) KeyHotkeys[k] ??= Hotkey.None;
        ReplyHotkey ??= Hotkey.None;
        ClearAllHotkey ??= Hotkey.None;
        BufferMs = Math.Clamp(BufferMs, 10, 300);
        TapThresholdMs = Math.Clamp(TapThresholdMs, 100, 1500);
        MasterVolume = Math.Clamp(MasterVolume, 0f, 2f);
        MicGainDb = Math.Clamp(MicGainDb, -30f, 30f);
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
