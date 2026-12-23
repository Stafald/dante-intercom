using System.Text.Json;
using System.Text.Json.Serialization;

namespace DanteIntercom.Protocol;

public enum TargetKind { None, Role, Dante, Conference, Group }

/// <summary>Роль = панель оператора (Режиссёр, Камера 1, …).</summary>
public sealed class RoleDef
{
    public string Id { get; set; } = ShowConfig.NewId();
    public string Name { get; set; } = "Роль";
    public List<KeyDef> Keys { get; set; } = new();
}

/// <summary>Кнопка панели. Target — id роли, Dante-порта, конференции или группы.</summary>
public sealed class KeyDef
{
    public string Target { get; set; } = "";
    /// <summary>Для конференций: слушать по умолчанию при подключении.</summary>
    public bool ListenDefault { get; set; } = true;
}

/// <summary>Конференция (party line): все, кто её слушает, слышат всех, кто в неё говорит.</summary>
public sealed class ConferenceDef
{
    public string Id { get; set; } = ShowConfig.NewId();
    public string Name { get; set; } = "Конференция";
}

/// <summary>Группа: одна кнопка говорит сразу нескольким ролям/портам/конференциям.</summary>
public sealed class GroupDef
{
    public string Id { get; set; } = ShowConfig.NewId();
    public string Name { get; set; } = "Группа";
    public List<string> Targets { get; set; } = new();
}

/// <summary>Порт Dante-шлюза: вход DVS → в матрицу, микс из матрицы → выход DVS.</summary>
public sealed class DantePortDef
{
    public string Id { get; set; } = ShowConfig.NewId();
    public string Name { get; set; } = "Dante";
    /// <summary>Входной канал DVS (1-based), 0 — не использовать.</summary>
    public int In { get; set; }
    /// <summary>Выходной канал DVS (1-based), 0 — не использовать.</summary>
    public int Out { get; set; }
    /// <summary>Куда постоянно говорит этот порт (роли, порты, конференции, группы).</summary>
    public List<string> TalkTo { get; set; } = new();
    /// <summary>Какие конференции подаются на выход порта.</summary>
    public List<string> ListenTo { get; set; } = new();
    /// <summary>VOX: порт «говорит», только когда уровень выше порога (иначе — всегда).</summary>
    public bool Vox { get; set; } = true;
    public float VoxThresholdDb { get; set; } = -45f;
    public float InputGainDb { get; set; } = 0f;
    public float OutputGainDb { get; set; } = 0f;
}

public enum ServerRole { Primary, Backup }

/// <summary>Как шлюз подключается к Dante Virtual Soundcard.</summary>
public enum DanteApi { Asio, Wdm }

public sealed class ServerSettings
{
    public string Name { get; set; } = Environment.MachineName;
    public int Port { get; set; } = Net.DefaultPort;
    public ServerRole Role { get; set; } = ServerRole.Primary;
    /// <summary>Для резервного сервера: адрес основного (пусто — найти автоматически).</summary>
    public string PrimaryAddress { get; set; } = "";
    /// <summary>Буфер выравнивания джиттера для входящего голоса, мс.</summary>
    public int JitterMs { get; set; } = 20;

    public bool DanteEnabled { get; set; } = false;
    public DanteApi DanteApi { get; set; } = DanteApi.Asio;
    public string AsioDriver { get; set; } = "";
    /// <summary>Включать Dante-шлюз на резервном сервере, когда он стал активным.</summary>
    public bool DanteOnBackup { get; set; } = false;
}

/// <summary>Профиль шоу: всё, что настраивает техдиректор на матрице.</summary>
public sealed class ShowConfig
{
    public const int MaxDantePorts = 16;

    public string ShowName { get; set; } = "Шоу";
    public int Revision { get; set; }
    public List<RoleDef> Roles { get; set; } = new();
    public List<ConferenceDef> Conferences { get; set; } = new();
    public List<GroupDef> Groups { get; set; } = new();
    public List<DantePortDef> DantePorts { get; set; } = new();
    public ServerSettings Server { get; set; } = new();

    public static string NewId() => Guid.NewGuid().ToString("N").Substring(0, 8);

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string FilePath => Path.Combine(AppSettings.Folder, "matrix.json");

    public static ShowConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<ShowConfig>(File.ReadAllText(FilePath), Json);
                if (c != null) { c.Normalize(); return c; }
            }
        }
        catch
        {
            try { File.Copy(FilePath, FilePath + ".broken", true); } catch { }
        }
        var d = CreateDefault();
        d.Normalize();
        return d;
    }

    public void Save()
    {
        Directory.CreateDirectory(AppSettings.Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, true);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ShowConfig FromJson(string json)
    {
        var c = JsonSerializer.Deserialize<ShowConfig>(json, Json) ?? new ShowConfig();
        c.Normalize();
        return c;
    }

    public ShowConfig Clone() => FromJson(ToJson());

    public void Normalize()
    {
        Roles ??= new(); Conferences ??= new(); Groups ??= new(); DantePorts ??= new();
        Server ??= new ServerSettings();
        foreach (var r in Roles) { r.Keys ??= new(); r.Name ??= "Роль"; r.Id ??= NewId(); }
        foreach (var g in Groups) { g.Targets ??= new(); g.Id ??= NewId(); }
        foreach (var c in Conferences) c.Id ??= NewId();
        foreach (var p in DantePorts)
        {
            p.Id ??= NewId(); p.TalkTo ??= new(); p.ListenTo ??= new();
            p.In = Math.Clamp(p.In, 0, 64); p.Out = Math.Clamp(p.Out, 0, 64);
        }
        if (DantePorts.Count > MaxDantePorts) DantePorts.RemoveRange(MaxDantePorts, DantePorts.Count - MaxDantePorts);
        Server.Port = Server.Port is > 1024 and < 65535 ? Server.Port : Net.DefaultPort;
        Server.JitterMs = Math.Clamp(Server.JitterMs, 5, 200);

        // убираем ссылки на удалённые объекты
        var ids = new HashSet<string>(AllTargetIds());
        foreach (var r in Roles) r.Keys.RemoveAll(k => !ids.Contains(k.Target));
        foreach (var g in Groups) g.Targets.RemoveAll(t => !ids.Contains(t) || t == g.Id || KindOf(t) == TargetKind.Group);
        var confIds = Conferences.Select(c => c.Id).ToHashSet();
        foreach (var p in DantePorts)
        {
            p.TalkTo.RemoveAll(t => !ids.Contains(t) || t == p.Id);
            p.ListenTo.RemoveAll(t => !confIds.Contains(t));
        }
    }

    public IEnumerable<string> AllTargetIds() =>
        Roles.Select(r => r.Id).Concat(DantePorts.Select(p => p.Id))
             .Concat(Conferences.Select(c => c.Id)).Concat(Groups.Select(g => g.Id));

    public TargetKind KindOf(string id)
    {
        if (string.IsNullOrEmpty(id)) return TargetKind.None;
        if (Roles.Any(r => r.Id == id)) return TargetKind.Role;
        if (DantePorts.Any(p => p.Id == id)) return TargetKind.Dante;
        if (Conferences.Any(c => c.Id == id)) return TargetKind.Conference;
        if (Groups.Any(g => g.Id == id)) return TargetKind.Group;
        return TargetKind.None;
    }

    public string NameOf(string id) =>
        Roles.FirstOrDefault(r => r.Id == id)?.Name
        ?? DantePorts.FirstOrDefault(p => p.Id == id)?.Name
        ?? Conferences.FirstOrDefault(c => c.Id == id)?.Name
        ?? Groups.FirstOrDefault(g => g.Id == id)?.Name
        ?? "?";

    public static string KindLabel(TargetKind k) => k switch
    {
        TargetKind.Role => "роль",
        TargetKind.Dante => "Dante",
        TargetKind.Conference => "конференция",
        TargetKind.Group => "группа",
        _ => "",
    };

    /// <summary>Пример стартовой конфигурации, чтобы система заработала «из коробки».</summary>
    public static ShowConfig CreateDefault()
    {
        var c = new ShowConfig { ShowName = "Новое шоу" };
        var all = new ConferenceDef { Name = "Общий" };
        var prod = new ConferenceDef { Name = "Продакшн" };
        var cams = new ConferenceDef { Name = "Камеры" };
        c.Conferences.AddRange(new[] { all, prod, cams });

        var dir = new RoleDef { Name = "Режиссёр" };
        var td = new RoleDef { Name = "Техдиректор" };
        var snd = new RoleDef { Name = "Звукорежиссёр" };
        var rep = new RoleDef { Name = "Повторы" };
        var cg = new RoleDef { Name = "Графика" };
        var camRoles = Enumerable.Range(1, 4).Select(i => new RoleDef { Name = $"Камера {i}" }).ToList();
        c.Roles.AddRange(new[] { dir, td, snd, rep, cg });
        c.Roles.AddRange(camRoles);

        var allCams = new GroupDef { Name = "Все камеры", Targets = camRoles.Select(r => r.Id).ToList() };
        c.Groups.Add(allCams);

        void Keys(RoleDef r, params string[] targets)
        {
            foreach (var t in targets) r.Keys.Add(new KeyDef { Target = t, ListenDefault = true });
        }
        Keys(dir, all.Id, prod.Id, cams.Id, allCams.Id, camRoles[0].Id, camRoles[1].Id, camRoles[2].Id, camRoles[3].Id, td.Id, snd.Id, rep.Id, cg.Id);
        Keys(td, all.Id, prod.Id, cams.Id, dir.Id, snd.Id);
        Keys(snd, all.Id, prod.Id, dir.Id, td.Id);
        Keys(rep, all.Id, prod.Id, dir.Id);
        Keys(cg, all.Id, prod.Id, dir.Id);
        foreach (var cam in camRoles) Keys(cam, all.Id, cams.Id, dir.Id);
        return c;
    }
}
