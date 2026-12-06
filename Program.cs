using System.Windows.Forms;

namespace ZhiNiaoRunner;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            var runtime = Path.Combine(AppContext.BaseDirectory, "WebView2Runtime");
            if (Directory.Exists(runtime))
                Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", runtime);
        }
        catch { /* 忽略 */ }

        ApplicationConfiguration.Initialize();

        // 自检用：只弹「开学时间」设置窗，方便核对界面（正常运行时不会走这里）
        if (Environment.GetEnvironmentVariable("ZHINIAO_PREVIEW_STARTAT") == "1")
        {
            try { ZhiNiaoRunner.Neiqin.StartAtDialog.Prompt(null, "00:00", false); }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "preview-err.txt"), ex.ToString()); } catch { }
            }
            return;
        }

        // 自检用：只弹「清除登录信息」选择窗，用假账号，不碰真实数据
        if (Environment.GetEnvironmentVariable("ZHINIAO_PREVIEW_CLEARLOGIN") == "1")
        {
            try
            {
                var demo = new List<ZhiNiaoRunner.Neiqin.ClearLoginDialog.Item>
                {
                    new("袁航", "profile", true),
                    new("内勤2", "profile-2", true),
                    new("贾会娜", "profile-jb", false),
                };
                ZhiNiaoRunner.Neiqin.ClearLoginDialog.Prompt(null, demo);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "preview-err.txt"), ex.ToString()); } catch { }
            }
            return;
        }

        // 上次已经把新版下好了：直接换文件重启（用户看到的就是“打开就是新版”）
        try { if (ZhiNiaoRunner.Updater.ApplyPendingOnStartup()) return; } catch { }

        Application.Run(new ZhiNiaoRunner.Neiqin.MainForm(args));
    }
}
