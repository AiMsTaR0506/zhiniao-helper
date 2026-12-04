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

    /// <summary>下载到 ZhiNiaoAll.new.exe（先写 .part，成功再改名，避免半个 exe）。</summary>
    public static async Task<bool> DownloadAsync(string url)
    {
        try
        {
            var part = PendingPath + ".part";
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ZhiNiaoAll-Updater");
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                await using var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await resp.Content.CopyToAsync(fs);
            }
            if (!File.Exists(part) || new FileInfo(part).Length < 20 * 1024 * 1024) return false;   // 明显不完整
            if (File.Exists(PendingPath)) File.Delete(PendingPath);
            File.Move(part, PendingPath);
            return true;
        }
        catch
        {
            try { File.Delete(PendingPath + ".part"); } catch { }
            return false;
        }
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
