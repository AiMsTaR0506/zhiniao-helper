using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace ZhiNiaoRunner;

/// <summary>
/// 从 GitHub Releases 自动更新：
/// 检查 latest → 下载到 ZhiNiaoAll.new.exe → 下次启动或点按钮时由 bat 换文件重启。
/// </summary>
internal static class Updater
{
    public const string Owner = "AiMsTaR0506";
    public const string Repo = "zhiniao-helper";
    public const string AssetName = "ZhiNiaoAll.exe";

    public static string AppDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public static string ExePath => Path.Combine(AppDir, "ZhiNiaoAll.exe");
    public static string PendingPath => Path.Combine(AppDir, "ZhiNiaoAll.new.exe");

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            var build = v.Build < 0 ? 0 : v.Build;
            return new Version(v.Major, v.Minor, build);
        }
    }

    public static string CurrentText => Current.ToString(3);

    public sealed class Result
    {
        public bool Ok;
        public string Error = "";
        public bool HasNew;
        public string Version = "";
        public string Url = "";
        public long Size;
        public string Notes = "";
    }

    /// <summary>查 latest release，比版本号。</summary>
    public static async Task<Result> CheckAsync()
    {
        var r = new Result();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ZhiNiaoAll-Updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Owner}/{Repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            r.Notes = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
            var verTxt = tag.TrimStart('v', 'V');
            if (!Version.TryParse(verTxt, out var latest)) { r.Error = "版本号解析失败: " + tag; return r; }
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        r.Url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                        r.Size = a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;
                        break;
                    }
                }
            }
            r.Ok = true;
            r.Version = latest.ToString(3);
            r.HasNew = latest > Current && r.Url.Length > 0;
            return r;
        }
        catch (Exception ex)
        {
            r.Error = ex.Message;
            return r;
        }
    }

    /// <summary>国内可用的下载加速镜像（GitHub 资产会 302 到 Azure，直连基本断流）。
    /// 按顺序回退，慢总比下不动强。</summary>
    private static readonly string[] Mirrors =
    {
        "https://ghproxy.net/",
        "https://gh-proxy.com/"
    };

    /// <summary>下载到 ZhiNiaoAll.new.exe（先写 .part，成功再改名，避免半个 exe）。
    /// 通道顺序：GitHub 直连 → 镜像 1 → 镜像 2 → HttpClient 直连。
    /// 每个通道带最低速度限制，太慢会自动中断换下一个，不会干等半小时。</summary>
    public static async Task<bool> DownloadAsync(string url, long expected, Action<string>? log = null)
    {
        var part = PendingPath + ".part";
        try { if (File.Exists(part)) File.Delete(part); } catch { }
        try { if (File.Exists(PendingPath)) File.Delete(PendingPath); } catch { }

        var tries = new List<(string Label, string Url, int MinKb)>();
        tries.Add(("GitHub直连", url, 60));
        foreach (var m in Mirrors)
        {
            var host = m.Replace("https://", "").TrimEnd('/');
            tries.Add((host, m + url, 16));
        }

        foreach (var t in tries)
        {
            log?.Invoke("UPD-DL 尝试 " + t.Label);
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            if (await TryCurlAsync(t.Url, part, expected, t.MinKb, log))
            {
                try
                {
                    File.Move(part, PendingPath, true);
                    log?.Invoke("UPD-DL 完成，来源 " + t.Label);
                    return true;
                }
                catch { }
            }
        }

        if (await TryHttpAsync(url, part, expected, log))
        {
            try { File.Move(part, PendingPath, true); log?.Invoke("UPD-DL 完成，来源 HttpClient"); return true; }
            catch { }
        }

        log?.Invoke("UPD-DL 所有通道均失败");
        try { if (File.Exists(part)) File.Delete(part); } catch { }
        return false;
    }

    private static bool SizeOk(string part, long expected)
    {
        var len = new FileInfo(part).Length;
        return expected > 0 ? len == expected : len > 20L * 1024 * 1024;
    }

    private static async Task<bool> TryCurlAsync(string url, string part, long expected, int minKb, Action<string>? log)
    {
        try
        {
            var limit = $"--speed-limit {minKb * 1024} --speed-time 20 ";
            var psi = new ProcessStartInfo("curl.exe",
                "-L --retry 1 --retry-delay 2 --connect-timeout 15 --max-time 3600 " + limit + $"-sS -o \"{part}\" \"{url}\"")
            { UseShellExecute = false, CreateNoWindow = true };
            var p = Process.Start(psi);
            if (p is null) return false;
            var timer = new System.Threading.Timer(_ =>
            {
                try
                {
                    if (!File.Exists(part)) return;
                    var mb = new FileInfo(part).Length / 1048576.0;
                    log?.Invoke($"UPD-DL {mb:0.0}MB" + (expected > 0 ? $" / {expected / 1048576.0:0.0}MB" : ""));
                }
                catch { }
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
            await p.WaitForExitAsync();
            timer.Dispose();
            if (p.ExitCode != 0) { log?.Invoke("UPD-DL curl 退出码 " + p.ExitCode); return false; }
            return SizeOk(part, expected);
        }
        catch { return false; }
    }

    private static async Task<bool> TryHttpAsync(string url, string part, long expected, Action<string>? log)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromMinutes(20),
                DefaultRequestVersion = System.Net.HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ZhiNiaoAll-Updater");
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await resp.Content.CopyToAsync(fs);
            await fs.FlushAsync();
            return SizeOk(part, expected);
        }
        catch (Exception ex) { log?.Invoke("UPD-DL http 失败 " + ex.Message); return false; }
    }

    public static bool PendingReady => File.Exists(PendingPath) && (FileVersion(PendingPath) ?? new Version(0, 0, 0)) > Current;

    /// <summary>启动时先换文件：新版下好以后，用户下次打开就是新的。</summary>
    public static bool ApplyPendingOnStartup()
    {
        if (!PendingReady) return false;
        SwapAndRestart();
        return true;
    }

    /// <summary>写一个 bat：等本进程退出 → 备份旧 exe → 换新 exe → 启动 → 删自己。</summary>
    public static void SwapAndRestart()
    {
        try
        {
            var bat = Path.Combine(AppDir, "apply-update.bat");
            var lines = new[]
            {
                "@echo off",
                "chcp 65001 >nul",
                "cd /d \"%~dp0\"",
                ":wait",
                "tasklist /fi \"imagename eq ZhiNiaoAll.exe\" 2>nul | find /i \"ZhiNiaoAll.exe\" >nul",
                "if not errorlevel 1 (timeout /t 1 /nobreak >nul & goto wait)",
                "if exist \"ZhiNiaoAll.exe\" copy /y \"ZhiNiaoAll.exe\" \"ZhiNiaoAll.exe.old\" >nul 2>nul",
                "move /y \"ZhiNiaoAll.new.exe\" \"ZhiNiaoAll.exe\" >nul 2>nul",
                "start \"\" \"ZhiNiaoAll.exe\"",
                "del \"%~f0\" >nul 2>nul"
            };
            File.WriteAllText(bat, string.Join("\r\n", lines) + "\r\n", System.Text.Encoding.UTF8);
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + bat + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppDir
            });
        }
        catch { }
    }

    private static Version? FileVersion(string path)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            if (Version.TryParse(vi.FileVersion ?? "", out var v)) return v;
            if (Version.TryParse(vi.ProductVersion ?? "", out var v2)) return v2;
        }
        catch { }
        return null;
    }
}
