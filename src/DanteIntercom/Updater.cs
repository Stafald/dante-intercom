using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DanteIntercom;

/// <summary>
/// Автообновление через GitHub Releases.
/// 1) При запуске в фоне проверяется последний релиз.
/// 2) Новый exe скачивается в %LOCALAPPDATA%\DanteIntercom\update (эфир не прерывается).
/// 3) Обновление ставится при следующем запуске или по кнопке «Перезапустить» — никогда без ведома оператора.
/// </summary>
public static class Updater
{
    public const string Owner = "Stafald";
    public const string Repo = "dante-intercom";
    public const string AssetName = "DanteIntercom.exe";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, AssetName);

    private static string StageDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DanteIntercom", "update");
    private static string StagedExe => Path.Combine(StageDir, AssetName);
    private static string StagedInfo => Path.Combine(StageDir, "pending.json");

    public sealed record ReleaseInfo(Version Version, string Tag, string DownloadUrl, long Size, string Sha256, string Notes);

    public static Version ParseTag(string tag)
    {
        var t = (tag ?? "").Trim().TrimStart('v', 'V');
        int dash = t.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) t = t.Substring(0, dash);
        if (Version.TryParse(t, out var v)) return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        if (int.TryParse(t, out var major)) return new Version(major, 0, 0);
        return new Version(0, 0, 0);
    }

    private static HttpClient CreateClient(string token)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DanteIntercom", CurrentVersion.ToString()));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        return http;
    }

    public static async Task<ReleaseInfo> GetLatestAsync(string token, CancellationToken ct = default)
    {
        using var http = CreateClient(token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var resp = await http.GetAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("Релизы не найдены (репозиторий приватный без токена или релизов ещё нет).");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString();
            if (!string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase)) continue;
            // Для приватного репозитория качаем через API (url + Accept: octet-stream), для публичного — browser_download_url.
            string url = string.IsNullOrWhiteSpace(token)
                ? a.GetProperty("browser_download_url").GetString()
                : a.GetProperty("url").GetString();
            long size = a.GetProperty("size").GetInt64();
            string sha = null;
            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
            {
                var ds = d.GetString();
                if (ds != null && ds.StartsWith("sha256:")) sha = ds.Substring(7);
            }
            return new ReleaseInfo(ParseTag(tag), tag, url, size, sha, notes);
        }
        throw new InvalidOperationException($"В релизе {tag} нет файла {AssetName}.");
    }

    /// <summary>Проверить и, если есть новая версия, скачать её. Возвращает версию готового к установке обновления или null.</summary>
    public static async Task<Version> CheckAndDownloadAsync(string token, IProgress<string> status, CancellationToken ct = default)
    {
        status?.Report("Проверка обновлений…");
        var rel = await GetLatestAsync(token, ct);
        if (rel.Version <= CurrentVersion)
        {
            status?.Report($"Версия {CurrentVersion} — актуальная");
            return null;
        }

        var pending = GetPendingVersion();
        if (pending != null && pending >= rel.Version)
        {
            status?.Report($"Обновление {pending} загружено");
            return pending;
        }

        status?.Report($"Загрузка обновления {rel.Version}…");
        Directory.CreateDirectory(StageDir);
        var tmp = StagedExe + ".download";
        using (var http = CreateClient(token))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, rel.DownloadUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(tmp);
            await resp.Content.CopyToAsync(fs, ct);
        }

        var fi = new FileInfo(tmp);
        if (rel.Size > 0 && fi.Length != rel.Size)
            throw new InvalidOperationException("Файл обновления повреждён (размер не совпадает).");
        if (!string.IsNullOrEmpty(rel.Sha256))
        {
            await using var fs = File.OpenRead(tmp);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!hash.Equals(rel.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Файл обновления повреждён (SHA-256 не совпадает).");
        }

        File.Move(tmp, StagedExe, true);
        File.WriteAllText(StagedInfo, JsonSerializer.Serialize(new { version = rel.Version.ToString(), tag = rel.Tag }));
        status?.Report($"Обновление {rel.Version} готово");
        return rel.Version;
    }

    public static Version GetPendingVersion()
    {
        try
        {
            if (!File.Exists(StagedInfo) || !File.Exists(StagedExe)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(StagedInfo));
            return Version.Parse(doc.RootElement.GetProperty("version").GetString());
        }
        catch { return null; }
    }

    /// <summary>
    /// Подменяет текущий exe скачанным. Работающий exe в Windows нельзя перезаписать, но можно переименовать —
    /// поэтому текущий файл переименовывается в .old, новый кладётся на его место.
    /// </summary>
    public static bool TryApplyPending(out string error)
    {
        error = null;
        var pending = GetPendingVersion();
        if (pending == null) return false;
        if (pending <= CurrentVersion) { CleanupStaged(); return false; }
        var exe = ExePath;
        var old = exe + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Copy(StagedExe, exe, true); }
            catch
            {
                File.Move(old, exe); // откат
                throw;
            }
            CleanupStaged();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void Restart(string args = "--updated")
    {
        Process.Start(new ProcessStartInfo(ExePath, args) { UseShellExecute = false });
    }

    public static void CleanupAfterUpdate()
    {
        var old = ExePath + ".old";
        for (int i = 0; i < 10 && File.Exists(old); i++)
        {
            try { File.Delete(old); }
            catch { Thread.Sleep(300); }
        }
    }

    private static void CleanupStaged()
    {
        try { File.Delete(StagedExe); } catch { }
        try { File.Delete(StagedInfo); } catch { }
    }
}
