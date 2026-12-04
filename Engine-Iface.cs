using Microsoft.Web.WebView2.WinForms;

namespace ZhiNiaoRunner;

/// <summary>
/// 内勤 / 外勤两套引擎共用的接口：账号列表、卡片、状态条只认这一套签名，
/// 具体是哪种引擎由账号自己的类型决定。
/// </summary>
public interface IEngine
{
    /// <summary>true = 外勤（学习合规课程 / 中级考试），false = 内勤（每日学时）。</summary>
    bool IsJunior { get; }

    string Name { get; }
    string CacheDir { get; }
    int DebugPort { get; }
    WebView2 Web { get; }
    bool Auto { get; set; }
    bool Muted { get; }
    string StatusText { get; }
    string Nick { get; }
    string Display { get; }
    string CurrentUrl { get; }

    event Action? StatusChanged;
    event Action? NameChanged;
    event Action<string, string>? TitleChanged;
    /// <summary>跨天把「暂停接管」强制恢复成自动时触发，界面同步按钮状态（外勤引擎不会触发）。</summary>
    event Action? AutoForcedOn;

    Task InitAsync(string? startUrl);
    void Navigate(string url);
    Task SetMutedAsync(bool muted);
    Task TickAsync();
    Task ReadNickAsync();

    // 内勤专用（外勤引擎为空实现）
    void ResetPool();
    void ForceNext();
    void SearchAllCourses();
}
