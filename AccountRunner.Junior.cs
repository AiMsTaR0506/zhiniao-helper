using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ZhiNiaoRunner.Junior;

/// <summary>一个账号 = 一个 WebView2 + 一套独立状态机。</summary>
public sealed class AccountRunner : IEngine
{
    public const string PortalRoot = "https://www.zhi-niao.com/znWeb/znPortal/";
    public const string MapRoute = "#/home/studyMapList";

    public bool IsJunior => true;

    public string Name { get; }
    public string CacheDir { get; }
    public int DebugPort { get; }
    public WebView2 Web { get; } = new();
    public bool Auto { get; set; } = true;
    public bool Muted { get; private set; } = true;
    public string StatusText { get; private set; } = "初始化…";

    /// <summary>页面里读到的学员姓名（登录后才有）。</summary>
    public string Nick { get; private set; } = "";
    public string Display => string.IsNullOrEmpty(Nick) ? Name : Nick;
    public string CurrentUrl => Web.CoreWebView2?.Source ?? "";

    public event Action? StatusChanged;
    public event Action? NameChanged;
    public event Action<string, string>? TitleChanged; // (账号名, 页面标题)
    public event Action? AutoForcedOn { add { } remove { } }   // 外勤没有跨天强制恢复

    private readonly Action<string> _log;
    private SemaphoreSlim _gate = new(1, 1);
    private int _stuckTicks;

    private string _studyUrl = "";
    private string _currentCourse = "";
    private DateTime _navAt = DateTime.MinValue;
    private DateTime _endedAt = DateTime.MinValue;
    private string _lastClickKey = "";
    private DateTime _lastClickAt = DateTime.MinValue;
    private int _videoRetry;
    private int _stageLockTries;
    private string _stageLockName = "";
    private int _studyNavTries;
    private readonly Dictionary<string, DateTime> _touched = new(StringComparer.Ordinal);
    private readonly HashSet<string> _doneCourses = new(StringComparer.Ordinal);

    public AccountRunner(string name, string cacheDir, int debugPort, Action<string> log)
    {
        Name = name;
        CacheDir = cacheDir;
        DebugPort = debugPort;
        _log = log;
        Web.Dock = DockStyle.Fill;
    }

    private void Log(string msg) => _log($"[{Name}] {msg}");

    private void SetStatus(string s)
    {
        if (s == StatusText) return;
        StatusText = s;
        StatusChanged?.Invoke();
    }

    public async Task InitAsync(string? startUrl)
    {
        Directory.CreateDirectory(CacheDir);
        Log($"启动 cache={CacheDir}");

        var options = new CoreWebView2EnvironmentOptions(string.Join(' ',
            "--disable-features=CalculateNativeWinOcclusion",
            "--autoplay-policy=no-user-gesture-required",
            "--disable-background-timer-throttling",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            $"--remote-debugging-port={DebugPort}"));

        var env = await CoreWebView2Environment.CreateAsync(null, CacheDir, options);
        await Web.EnsureCoreWebView2Async(env);

        var core = Web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsBuiltInErrorPageEnabled = true;

        core.NewWindowRequested += (_, ev) =>
        {
            ev.Handled = true;
            ev.NewWindow = core;
            Log("POPUP->same-window " + ev.Uri);
        };

        core.DocumentTitleChanged += (_, _) => TitleChanged?.Invoke(Name, core.DocumentTitle);

        core.NavigationCompleted += (_, ev) =>
        {
            Log($"NAV-DONE {(ev.IsSuccess ? "OK" : "FAIL " + ev.WebErrorStatus)} {core.Source}");
            _navAt = DateTime.Now;
            _videoRetry = 0;
            _ = ApplyMuteAsync();
            _ = ReadNickAsync();
        };

        await ApplyMuteAsync();
        Navigate(string.IsNullOrWhiteSpace(startUrl) ? PortalRoot : startUrl);
        SetStatus("已就绪");
    }

    public void Navigate(string url)
    {
        if (Web.CoreWebView2 is null || string.IsNullOrWhiteSpace(url)) return;
        if (!url.Contains("://") && !url.StartsWith("#")) url = "https://" + url;
        Log("NAV " + url);
        _navAt = DateTime.Now;
        Web.CoreWebView2.Navigate(url);
    }

    public async Task SetMutedAsync(bool muted)
    {
        Muted = muted;
        await ApplyMuteAsync();
    }

    private async Task ApplyMuteAsync()
    {
        if (Web.CoreWebView2 is null) return;
        try { Web.CoreWebView2.IsMuted = Muted; } catch { }
        await RunJs(Muted ? MuteJs : UnmuteJs);
    }

    public async Task TickAsync()
    {
        if (!await _gate.WaitAsync(0))
        {
            _stuckTicks++;
            if (_stuckTicks % 4 == 0) Log($"STALL 卡住 {_stuckTicks} 轮");
            if (_stuckTicks >= 12)
            {
                Log("GATE-RESET 引擎自恢复");
                _gate = new SemaphoreSlim(1, 1);
                _stuckTicks = 0;
            }
            return;
        }
        _stuckTicks = 0;
        try { await EngineStep(); }
        catch (Exception ex) { Log("ENGINE-ERR " + ex.Message); }
        finally { _gate.Release(); }
    }

    public string StudyUrl
    {
        get => _studyUrl;
        set => _studyUrl = value;
    }

    private sealed record Course(string Name, bool Done, int X, int Y);
    private sealed record Stage(string Name, bool Done, bool Current, bool Locked, int X, int Y, string Cls);
    private sealed record Section(string Name, bool Done, bool Sel, int X, int Y);

    private async Task EngineStep()
    {
        if (Web.CoreWebView2 is null) return;
        await ReadNickAsync();
        if ((DateTime.Now - _navAt).TotalSeconds < 1.8) return;

        var raw = await Web.CoreWebView2.ExecuteScriptAsync(JsProbe);
        var json = JsonSerializer.Deserialize<string>(raw) ?? "{}";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var route = root.TryGetProperty("route", out var r) ? r.GetString() ?? "" : "";
        var url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        var vh = root.TryGetProperty("vh", out var h) ? h.GetInt32() : 800;
        var title = root.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";

        // 登录掉了就停下等人手动登录，别在登录页之间来回跳
        if (root.TryGetProperty("login", out var lg) && lg.GetBoolean())
        {
            SetStatus("未登录 · 请在本窗口手动登录一次");
            if (Throttle("need-login", 300)) Log("LOGIN-EXPIRED 登录已失效，等待手动登录");
            return;
        }

        if (route.Contains("studyDetail"))
        {
            if (url.Contains("studyDetail") && !url.Contains("/login")) _studyUrl = url;
            if (Auto) await HandleStudyDetail(root, vh);
            return;
        }

        if (route.Contains("courseDetail"))
        {
            _currentCourse = title.Split('-')[0].Trim();
            if (Auto) await HandleCourseDetail(root, vh);
            return;
        }

        // 考试页：按本地题库自动作答 + 交卷（题库外的题只跳过标注，不乱选）
        if (route.Contains("examDetail"))
        {
            if (Auto) await HandleExamAsync(route);
            else SetStatus("考试页 · 待接管");
            return;
        }

        // 我的学习地图列表：自动点开“代理人在职教育必修课”那张卡
        if (route.Contains("studyMapList"))
        {
            _studyNavTries = 0;
            if (!Auto) { SetStatus("学习地图 · 待接管"); return; }
            SetStatus("学习地图 · 正在打开地图");
            if (Throttle("open-map", 15))
            {
                var clicked = await RunJsRet(JsOpenMap);
                Log("MAP-OPEN " + clicked);
            }
            return;
        }

        // 首页等其它页面：自动回到上次的学习页，没有就自己开学习地图
        if (Auto && Throttle("go-study", 25))
        {
            // 用当前地址去掉 # 之后的部分当前缀，避免丢掉 enterpriseId 被平台踢回首页
            var baseUrl = url.Contains('#') ? url[..url.IndexOf('#')] : url;
            if (string.IsNullOrEmpty(baseUrl)) baseUrl = PortalRoot.TrimEnd('/');

            if (!string.IsNullOrEmpty(_studyUrl) && _studyNavTries < 3)
            {
                _studyNavTries++;
                Log($"NAV 回到学习页（第 {_studyNavTries} 次）");
                Navigate(_studyUrl);
            }
            else
            {
                if (!string.IsNullOrEmpty(_studyUrl)) { _studyUrl = ""; _studyNavTries = 0; }
                Log("NAV 打开学习地图 " + baseUrl + MapRoute);
                Navigate(baseUrl + MapRoute);
            }
        }
        SetStatus("未在学习页 · " + route);
    }

    private async Task HandleStudyDetail(JsonElement root, int vh)
    {
        if (!root.TryGetProperty("courses", out var cars) || cars.GetArrayLength() == 0)
        {
            SetStatus("学习页已打开，等待课程列表…");
            return;
        }

        var stages = new List<Stage>();
        if (root.TryGetProperty("stages", out var st2))
        {
            for (int i = 0; i < st2.GetArrayLength(); i++)
            {
                var s = st2[i];
                stages.Add(new Stage(
                    s.GetProperty("name").GetString() ?? "",
                    s.GetProperty("done").GetBoolean(),
                    s.GetProperty("current").GetBoolean(),
                    s.GetProperty("locked").GetBoolean(),
                    s.GetProperty("x").GetInt32(),
                    s.GetProperty("y").GetInt32(),
                    s.TryGetProperty("cls", out var clsEl) ? clsEl.GetString() ?? "" : ""));
            }
        }

        var courses = new List<Course>();
        for (int i = 0; i < cars.GetArrayLength(); i++)
        {
            var c = cars[i];
            courses.Add(new Course(
                c.GetProperty("name").GetString() ?? "",
                c.GetProperty("done").GetBoolean(),
                c.GetProperty("x").GetInt32(),
                c.GetProperty("y").GetInt32()));
        }

        var requireText = root.TryGetProperty("requireText", out var rt) ? rt.GetString() ?? "" : "";
        var required = 1;
        var m = Regex.Match(requireText, @"(\d+)\s*门");
        if (m.Success) required = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);

        if (string.IsNullOrEmpty(requireText) || stages.Count == 0)
        {
            SetStatus("学习页渲染中…");
            return;
        }

        var doneCount = courses.Count(c => c.Done);
        var mapIdx = root.TryGetProperty("mapIdx", out var mi) && mi.ValueKind == JsonValueKind.Number ? mi.GetInt32() : -1;
        var mapTitle = root.TryGetProperty("mapTitle", out var mt) ? mt.GetString() ?? "" : "";

        // 以右侧标题“第X关：”为准：课程列表属于右侧这一关，左栏高亮不可靠
        Stage? currentStage = (mapIdx >= 0 && mapIdx < stages.Count) ? stages[mapIdx] : stages.FirstOrDefault(s => s.Current);
        if (currentStage is null && Throttle("map-unknown", 120))
            Log($"STAGE-UNKNOWN 识别不到当前关，右侧标题={mapTitle}");

        SetStatus($"{currentStage?.Name ?? "未知关卡"} · 已完成 {doneCount}/{required}");

        if (doneCount >= required && Throttle("ready|" + (currentStage?.Name ?? "?"), 60))
            Log($"STAGE-READY {currentStage?.Name} {doneCount}/{required}，准备进下一关");

        if (doneCount < required)
        {
            // 已经交过卷的考试不再重复进（免得白白耗考试次数）
            var learnable = courses
                .Where(c => !c.Done && !(_examSubmitted.Contains(c.Name) && c.Name.Contains("考试")))
                .ToList();
            var candidates = learnable.Where(c => !_doneCourses.Contains(c.Name)).ToList();
            if (candidates.Count == 0) candidates = learnable;

            if (candidates.Count > 0)
            {
                var next = candidates
                    .OrderBy(c => _touched.TryGetValue(c.Name, out var dt) ? dt : DateTime.MinValue)
                    .FirstOrDefault();

                if (next is not null)
                {
                    if (_touched.TryGetValue(next.Name, out var touchedAt) && (DateTime.Now - touchedAt).TotalSeconds < 12)
                    {
                        SetStatus(StatusText + " · 等待页面刷新");
                        return;
                    }

                    if (next.Y < 80 || next.Y > vh - 10)
                    {
                        await RunJs("(function(){const l=document.querySelectorAll('li[coursewaretype]');for(const x of l){if(!Array.from(x.querySelectorAll('svg path')).some(p=>(p.getAttribute('d')||'').startsWith('M9 16.2'))){x.scrollIntoView({block:'center'});return 'scrolled';}}return 'none';})()");
                        return;
                    }

                    if (Throttle("open|" + next.Name, 8))
                    {
                        _touched[next.Name] = DateTime.Now;
                        Log($"OPEN-COURSE {next.Name} @{next.X},{next.Y}");
                        await ClickAt(next.X, next.Y);
                        SetStatus(StatusText + " · 正在打开《" + next.Name + "》");
                    }
                    return;
                }
            }

            // 本关已没有可学的课，但 required 计数还没到（平台把考试/评价也计入任务数），按达标往下走
            if (Throttle("nocand|" + (currentStage?.Name ?? "?"), 60))
                Log($"STAGE-NO-CAND {currentStage?.Name} done={doneCount}/{required}，本关无未学课程，按达标处理");
        }

        // 下一关 = 当前关之后第一个未完成的关（已完成但还显示在列表里的关跳过）
        var idx = currentStage is null ? -1 : stages.IndexOf(currentStage);
        var nextIdx = -1;
        for (int i = idx >= 0 ? idx + 1 : 0; i < stages.Count; i++)
        {
            if (!stages[i].Done) { nextIdx = i; break; }
        }

        if (nextIdx < 0)
        {
            SetStatus("所有关卡已完成");
            if (Throttle("stage-all", 240)) Log("STAGE-ALL 所有关卡都已完成");
            return;
        }

        var nst = stages[nextIdx];
        if (nst.Locked)
        {
            if (_stageLockName != nst.Name) { _stageLockName = nst.Name; _stageLockTries = 0; }
            if (!Throttle("stage-lock-" + nst.Name, 45)) return;

            _stageLockTries++;
            if (_stageLockTries <= 12)
            {
                Log($"STAGE-LOCKED {nst.Name} 未解锁，第 {_stageLockTries} 次刷新重试");
                SetStatus(StatusText + $" · {nst.Name} 未解锁，刷新重试 {_stageLockTries}/12");
                if (!string.IsNullOrEmpty(_studyUrl)) Navigate(_studyUrl);
                else Web.CoreWebView2?.Reload();
            }
            else
            {
                SetStatus($"{nst.Name} 一直未解锁");
                if (Throttle("stage-lock-give", 600))
                    Log($"STAGE-LOCK-GIVE {nst.Name} 刷新 12 次仍未解锁，先停在这里（可能需要先考完本关或等平台同步）");
            }
            return;
        }

        _stageLockTries = 0;
        _stageLockName = "";
        if (Throttle("stage|" + nst.Name, 10))
        {
            Log($"STAGE-DONE {currentStage?.Name} 达标 -> 尝试 {nst.Name} @{nst.X},{nst.Y}");
            await ClickAt(nst.X, nst.Y);
            SetStatus(StatusText + " · 正在进入" + nst.Name);
        }
    }

    private async Task HandleCourseDetail(JsonElement root, int vh)
    {
        var errCode = 0;
        if (root.TryGetProperty("video", out var v0) && v0.ValueKind == JsonValueKind.Object)
            errCode = v0.TryGetProperty("err", out var e0) ? e0.GetInt32() : 0;

        if (errCode != 0)
        {
            _videoRetry++;
            SetStatus($"视频加载失败 (code {errCode}) · 第 {_videoRetry} 次重试");
            Log($"VIDEO-ERR code={errCode} retry={_videoRetry}");
            if (_videoRetry <= 2)
            {
                await RunJs("(function(){const b=[...document.querySelectorAll('button')].find(x=>x.innerText.trim()==='确定');if(b)b.click();return 'ok';})()");
                await Task.Delay(1500);
                Web.CoreWebView2?.Reload();
            }
            else
            {
                SetStatus("视频无法加载，请检查网络");
            }
            return;
        }

        var sections = new List<Section>();
        if (root.TryGetProperty("sections", out var secs))
        {
            for (int i = 0; i < secs.GetArrayLength(); i++)
            {
                var s = secs[i];
                sections.Add(new Section(
                    s.GetProperty("name").GetString() ?? "",
                    s.GetProperty("done").GetBoolean(),
                    s.TryGetProperty("sel", out var selEl) && selEl.ValueKind == JsonValueKind.True,
                    s.GetProperty("x").GetInt32(),
                    s.GetProperty("y").GetInt32()));
            }
        }

        var hasVideo = false;
        var cur = 0d;
        var dur = 0d;
        var paused = false;
        var ended = false;
        var ready = 0;
        if (root.TryGetProperty("video", out var vv) && vv.ValueKind == JsonValueKind.Object)
        {
            hasVideo = true;
            ready = vv.TryGetProperty("ready", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetInt32() : 0;
            paused = vv.TryGetProperty("paused", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            ended = vv.TryGetProperty("ended", out var enEl) && enEl.ValueKind == JsonValueKind.True;
            cur = vv.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetDouble() : 0;
            dur = vv.TryGetProperty("dur", out var dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDouble() : 0;
        }

        var nextSec = sections.FirstOrDefault(s => !s.Done);
        var allDone = nextSec is null && sections.Count > 0;

        SetStatus(sections.Count == 0
            ? "课程页加载中…"
            : $"小节 {sections.Count(s => s.Done)}/{sections.Count} · " + (!hasVideo ? "无播放器" : $"{Fmt(cur)}/{Fmt(dur)}{(paused ? " 暂停" : " 播放中")}"));

        if (allDone)
        {
            if (!string.IsNullOrEmpty(_currentCourse))
            {
                _doneCourses.Add(_currentCourse);
                _touched[_currentCourse] = DateTime.Now;
            }
            if (Throttle("back", 12))
            {
                Log("COURSE-DONE " + _currentCourse + " -> back to study detail");
                if (!string.IsNullOrEmpty(_studyUrl)) Navigate(_studyUrl);
                else Navigate(PortalRoot + MapRoute);
            }
            return;
        }

        if (nextSec is null) return;

        var selIdx = sections.FindIndex(x => x.Sel);
        if (selIdx >= 0 && sections[selIdx].Done && Throttle("skipdone|" + nextSec.Name, 8))
        {
            Log($"SKIP-DONE '{sections[selIdx].Name}' -> '{nextSec.Name}'");
            var idxSkip = sections.IndexOf(nextSec);
            if (nextSec.Y < 80 || nextSec.Y > vh - 10) { await ScrollSection(idxSkip); return; }
            await ClickAt(nextSec.X, nextSec.Y);
            return;
        }

        if (hasVideo && ready > 0 && !ended && !paused)
        {
            _endedAt = DateTime.MinValue;
            return;
        }

        if (hasVideo && ready > 0 && paused && !ended)
        {
            _endedAt = DateTime.MinValue;
            await ResumePlay();
            return;
        }

        if (hasVideo && ended)
        {
            if (_endedAt == DateTime.MinValue)
            {
                _endedAt = DateTime.Now;
                SetStatus(StatusText + " · 本节播完，等待自动切换");
                Log("SECTION-ENDED " + (sections.FirstOrDefault(x => x.Sel)?.Name ?? "?"));
                return;
            }
            if ((DateTime.Now - _endedAt).TotalSeconds < 9) return;

            var curIdx = sections.FindIndex(x => x.Sel);
            var nextIdx = curIdx >= 0 ? curIdx + 1 : sections.FindIndex(x => !x.Done);
            if (nextIdx < 0 || nextIdx >= sections.Count)
            {
                SetStatus(StatusText + " · 已是最后一节");
                if ((DateTime.Now - _endedAt).TotalSeconds > 25)
                {
                    Log("COURSE-TAIL-STALE 最后一节播完但状态未更新，回学习页重新取状态");
                    if (!string.IsNullOrEmpty(_studyUrl)) Navigate(_studyUrl);
                    else Navigate(PortalRoot + MapRoute);
                }
                return;
            }

            var ns = sections[nextIdx];
            if (ns.Y < 80 || ns.Y > vh - 10)
            {
                await ScrollSection(nextIdx);
                return;
            }
            if (Throttle("next|" + ns.Name, 10))
            {
                Log($"CLICK-NEXT-SECTION {ns.Name} @{ns.X},{ns.Y}");
                await ClickAt(ns.X, ns.Y);
            }
            return;
        }

        if (!hasVideo || ready == 0)
        {
            var idx = sections.IndexOf(nextSec);
            if (nextSec.Y < 80 || nextSec.Y > vh - 10)
            {
                await ScrollSection(idx);
                return;
            }
            if (Throttle("sec|" + nextSec.Name, 6))
            {
                Log($"OPEN-SECTION {nextSec.Name} @{nextSec.X},{nextSec.Y}");
                await ClickAt(nextSec.X, nextSec.Y);
            }
        }
    }

    private DateTime _nickAt = DateTime.MinValue;

    /// <summary>从 localStorage 的 userInfo 里读学员姓名，登录后才有；每 6 秒最多读一次。</summary>
    public async Task ReadNickAsync()
    {
        if (Web.CoreWebView2 is null) return;
        if ((DateTime.Now - _nickAt).TotalSeconds < 6) return;
        _nickAt = DateTime.Now;
        try
        {
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(NickJs);
            var s = JsonSerializer.Deserialize<string>(raw)?.Trim() ?? "";
            if (s.Length > 0 && s != Nick)
            {
                Nick = s;
                Log("NICK " + s);
                NameChanged?.Invoke();
            }
        }
        catch { }
    }

    private const string NickJs = """
        (function () {
          try {
            if (location.href.indexOf('/login') >= 0) return '';
            const u = JSON.parse(localStorage.getItem('userInfo') || '{}');
            if (!u.userId) return '';
            const n = (u.userName || u.nickName || '').trim();
            return n.length > 12 ? '' : n;
          } catch (e) { return ''; }
        })()
        """;

    private async Task ResumePlay()
        => await RunJs("(function(){const v=document.querySelector('video');if(v&&v.paused&&!v.ended){v.play().catch(()=>{});}return 'ok';})()");

    private async Task ScrollSection(int idx)
        => await RunJs($"(function(){{const a=Array.from(document.querySelectorAll('i')).filter(x=>(x.innerText||'').trim()==='视频').map(x=>x.parentElement);const e=a[{idx}];if(e)e.scrollIntoView({{block:'center'}});return 'ok';}})()");

    private static string Fmt(double sec)
    {
        if (double.IsNaN(sec) || sec <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(sec);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private readonly Dictionary<string, DateTime> _thr = new();

    private bool Throttle(string key, int seconds)
    {
        // 按 key 分别计时：只用“最后一次动作”计时会被不同 key 互相顶掉，导致无限连点
        if (_thr.TryGetValue(key, out var at) && (DateTime.Now - at).TotalSeconds < seconds) return false;
        _thr[key] = DateTime.Now;
        if (_thr.Count > 120)
        {
            foreach (var k in _thr.Where(kv => (DateTime.Now - kv.Value).TotalSeconds > 900).Select(kv => kv.Key).ToList())
                _thr.Remove(k);
        }
        return true;
    }

    private async Task RunJs(string js)
    {
        try { await Web.CoreWebView2!.ExecuteScriptAsync(js); } catch (Exception ex) { Log("JS-ERR " + ex.Message); }
    }

    private async Task<string> RunJsRet(string js)
    {
        try
        {
            var raw = await Web.CoreWebView2!.ExecuteScriptAsync(js);
            return (raw ?? "").Trim('"');
        }
        catch (Exception ex) { Log("JS-ERR " + ex.Message); return "err"; }
    }

    private async Task ClickAt(int x, int y)
    {
        var cdp = Web.CoreWebView2!;
        await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $"{{\"type\":\"mouseMoved\",\"x\":{x},\"y\":{y}}}");
        await Task.Delay(90);
        await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $"{{\"type\":\"mousePressed\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"buttons\":1,\"clickCount\":1}}");
        await Task.Delay(60);
        await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $"{{\"type\":\"mouseReleased\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"buttons\":0,\"clickCount\":1}}");
    }

    private readonly HashSet<string> _examSubmitted = new(StringComparer.Ordinal);
    private readonly List<char> _examQueue = new();
    private string _examStem = "";
    private int _examIdx;
    private DateTime _examAt = DateTime.MinValue;
    private DateTime _examDoneAt = DateTime.MinValue;

    // ---------------- 考试页：题库自动作答 ----------------

    private const string JsExamProbe = """
        (function () {
          const vis = e => e && e.offsetParent !== null && e.getBoundingClientRect().width > 0;
          const rc = e => { const r = e.getBoundingClientRect(); return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) }; };
          const pick = t => {
            const a = Array.from(document.querySelectorAll('button,[role="button"],span,div'))
              .filter(e => e.children.length === 0 && (e.textContent || '').trim() === t && vis(e));
            return a.length ? a[a.length - 1] : null;
          };
          const opts = [];
          document.querySelectorAll('span[class*="single_ption"], span.jss806').forEach(e => {
            const t = (e.textContent || '').trim();
            if (/^[A-F]$/.test(t) && vis(e)) { const p = rc(e); const cls = (e.className || '').toString(); opts.push({ l: t, x: p.x, y: p.y, sel: /single_ption_no\s+\S/.test(cls) }); }
          });
          let dialog = null;
          const dlgs = Array.from(document.querySelectorAll('[role="dialog"], .MuiDialog-root')).filter(vis);
          if (dlgs.length) {
            const d = dlgs[dlgs.length - 1];
            ['确定', '确认', '提交', '是'].some(t => {
              const b = Array.from(d.querySelectorAll('button,[role="button"],span')).filter(e => (e.textContent || '').trim() === t && vis(e)).pop();
              if (b) { dialog = rc(b); return true; }
              return false;
            });
          }
          const findTxt = t => {
            const a = Array.from(document.querySelectorAll('button,[role="button"],div,span'))
              .filter(e => vis(e) && (e.textContent || '').replace(/\s+/g, '') === t);
            return a.length ? a[a.length - 1] : null;
          };
          const bConfirm = findTxt('确认交卷'), bRecheck = findTxt('再检查一下');
          const blanks = [];
          Array.from(document.querySelectorAll('[class*="numberNo--"]')).forEach(e => {
            const t = (e.textContent || '').trim();
            if (!/^\d{1,2}$/.test(t) || !vis(e)) return;
            const n = +t;
            if (blanks.some(b => b.n === n)) return;
            const bg = getComputedStyle(e).backgroundColor;
            if (bg === 'rgba(0, 0, 0, 0)' || bg === 'transparent') { const p = rc(e); blanks.push({ n: n, x: p.x, y: p.y }); }
          });
          const body = document.body ? document.body.innerText : '';
          const m = body.match(/(\d+)\s*\/\s*(\d+)/);
          let s = body;
          if (m) { const i = body.indexOf(m[0]); if (i >= 0) s = body.substring(i + m[0].length); }
          s = s.replace(/^\s*(单选题|多选题|判断题)/, '');
          s = s.replace(/\n{2,}/g, '\n').replace(/\n/g, ' ');
          let cut = -1;
          ['A. ', 'A、', 'A：', 'A:'].forEach(k => { const i = s.indexOf(k); if (i >= 0 && (cut < 0 || i < cut)) cut = i; });
          if (cut < 0) { const i = s.indexOf('答题卡'); if (i >= 0) cut = i; }
          if (cut >= 0) s = s.substring(0, cut);
          const bStart = pick('开始考试'), bNext = pick('下一题'), bSubmit = pick('交卷'), bRetry = pick('再考一次');
          let st = s.trim();
          st = st.replace(/\s+[A-F]$/, '').trim();
          const ma = body.match(/已答：\s*(\d+)/), mu = body.match(/未答：\s*(\d+)/);
          return {
            stem: st.slice(0, 300),
            idx: m ? +m[1] : 0, total: m ? +m[2] : 0,
            ans: ma ? +ma[1] : -1, un: mu ? +mu[1] : -1,
            opts: opts,
            blanks: blanks,
            answering: opts.length > 0 && body.indexOf('答题卡') >= 0,
            detail: body.indexOf('剩余考试次数') >= 0,
            start: bStart ? rc(bStart) : null,
            retry: bRetry ? rc(bRetry) : null,
            next: bNext ? rc(bNext) : null,
            submit: bSubmit ? rc(bSubmit) : null,
            confirm: bConfirm ? rc(bConfirm) : null,
            recheck: bRecheck ? rc(bRecheck) : null,
            dialog: dialog
          };
        })()
        """;

    private static Dictionary<string, string>? _bank;
    private static Dictionary<string, string> Bank
    {
        get
        {
            if (_bank is not null) return _bank;
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var asm = typeof(AccountRunner).Assembly;
                var nm = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("exam-bank.json", StringComparison.OrdinalIgnoreCase));
                if (nm is not null)
                    using (var st = asm.GetManifestResourceStream(nm))
                    using (var sr = new StreamReader(st!))
                    {
                        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(sr.ReadToEnd());
                        if (map is not null) foreach (var kv in map) d[kv.Key] = kv.Value;
                    }
            }
            catch { }
            _bank = d;
            return d;
        }
    }

    private static string Clean(string s)
    {
        s = s.Replace('《', '<').Replace('》', '>').Replace('〈', '<').Replace('〉', '>')
             .Replace('（', '(').Replace('）', ')').Replace('“', '"').Replace('”', '"');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = Regex.Replace(s, @"\([^)]*\)", "").Trim();
        s = Regex.Replace(s, @"[。？?.]+$", "").Trim();
        return s;
    }

    private static string Strip(string s) => Regex.Replace(s, @"[\p{P}\p{S}\s]+", "");

    private static string _matchInfo = "";

    private static string? FindExamAnswer(string stem)
    {
        var n = Strip(stem);
        if (n.Length < 8) return null;
        string? best = null;
        var bestScore = 0;
        foreach (var kv in Bank)
        {
            var b = Strip(kv.Key);
            if (b.Length < 8) continue;
            var m = Math.Min(n.Length, b.Length);
            var k = 0;
            while (k < m && n[k] == b[k]) k++;
            if (k < 12) continue;
            if (k > bestScore) { bestScore = k; best = kv.Value; _matchInfo = k + "/" + b.Length + " " + (kv.Key.Length > 14 ? kv.Key[..14] : kv.Key); }
        }
        return best;
    }

    private async Task HandleExamAsync(string route)
    {
        var raw = await RunJsRet(JsExamProbe);
        var json = (raw ?? "").Trim();
        if (json.StartsWith("\"") && json.EndsWith("\""))
        {
            try { json = JsonSerializer.Deserialize<string>(json) ?? "{}"; } catch { json = "{}"; }
        }
        json = json.Replace("\\\"", "\"");
        if (!json.StartsWith("{")) json = "{}";
        if (json == "{}" && Throttle("exam-probe-raw", 30))
            Log("EXAM-PROBE-RAW " + (raw.Length > 160 ? raw[..160] : raw));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        static int X(JsonElement e) => e.GetProperty("x").GetInt32();
        static int Y(JsonElement e) => e.GetProperty("y").GetInt32();

        var stem = root.TryGetProperty("stem", out var s) ? s.GetString() ?? "" : "";
        var idx = root.TryGetProperty("idx", out var i) ? i.GetInt32() : 0;
        var total = root.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
        var opts = new List<(string L, int X, int Y, bool Sel)>();
        if (root.TryGetProperty("opts", out var oa) && oa.ValueKind == JsonValueKind.Array)
            foreach (var o in oa.EnumerateArray())
                opts.Add((o.GetProperty("l").GetString() ?? "", X(o), Y(o),
                          o.TryGetProperty("sel", out var sv) && sv.ValueKind == JsonValueKind.True));

        // 1) 开始考试 / 再考一次
        if (root.TryGetProperty("start", out var st0) && st0.ValueKind == JsonValueKind.Object)
        {
            SetStatus($"考试 · 正在开始（{idx}/{total}）");
            if (Throttle("exam-start", 15)) { await ClickAt(X(st0), Y(st0)); Log("EXAM-START 点击开始考试"); }
            return;
        }

        if (root.TryGetProperty("retry", out var rt) && rt.ValueKind == JsonValueKind.Object
            && !(root.TryGetProperty("answering", out var aw0) && aw0.ValueKind == JsonValueKind.True))
        {
            SetStatus("考试 · 正在进入答题（再考一次）");
            if (Throttle("exam-retry", 30)) { await ClickAt(X(rt), Y(rt)); Log("EXAM-RETRY 点击再考一次"); }
            return;
        }

        // 2) 交卷弹窗：还有未答就先回去补，全答完才确认交卷
        var un = root.TryGetProperty("un", out var u0) ? u0.GetInt32() : -1;
        if (root.TryGetProperty("confirm", out var cf) && cf.ValueKind == JsonValueKind.Object)
        {
            if (un > 0)
            {
                if (root.TryGetProperty("recheck", out var rc2) && rc2.ValueKind == JsonValueKind.Object && Throttle("exam-recheck", 6))
                {
                    await ClickAt(X(rc2), Y(rc2));
                    Log($"EXAM-RECHECK 还有 {un} 题未答，先回去补");
                }
                return;
            }
            if (Throttle("exam-final", 8))
            {
                await ClickAt(X(cf), Y(cf));
                Log($"EXAM-FINAL 确认交卷（{total} 题已全部作答）");
                if (_currentCourse is not null) _examSubmitted.Add(_currentCourse);
                _examDoneAt = DateTime.Now;
            }
            return;
        }

        // 3) 分批点击选项字母：只点“该选没选 / 不该选却选了”的那一个（点字母是切换，重复点会取消）
        if (_examQueue.Count > 0)
        {
            if (!Throttle("exam-letter", 1)) return;
            var ch = _examQueue[0];
            _examQueue.RemoveAt(0);
            await RunJs($"(function(){{var a=Array.from(document.querySelectorAll('span[class*=\"single_ption\"]')).filter(x=>(x.textContent||'').trim()==='{ch}');if(!a.length)return 'no';var t=a[a.length-1];t.click();return 'ok';}})()");
            return;
        }

        // 4) 正常作答：按“已选 vs 应选”的差集逐字校正，已答对的题不会被动到
        if (opts.Count > 0 && stem.Length > 3)
        {
            if (stem != _examStem)
            {
                _examStem = stem;
                _examIdx = idx;
                _examAt = DateTime.Now;
                var ans0 = FindExamAnswer(stem);
                if (ans0 is null)
                {
                    Log($"EXAM-NOMATCH 第 {idx} 题不在题库里：{stem[..Math.Min(40, stem.Length)]}");
                    SetStatus($"考试 {idx}/{total} · 库里没有这题，已跳过");
                    return;
                }
                Log($"EXAM-ANS 第 {idx} 题 -> {ans0}  [匹配 {_matchInfo}]");
                SetStatus($"考试 {idx}/{total} · 应选 {ans0}");
            }

            var ans = FindExamAnswer(stem);
            if (ans is not null)
            {
                var want = ans.ToCharArray().ToHashSet();
                var sel = opts.Where(o => o.Sel).Select(o => o.L[0]).ToHashSet();
                var wrongPicked = sel.Where(c => !want.Contains(c)).ToList();
                var missing = want.Where(c => !sel.Contains(c)).ToList();
                if (wrongPicked.Count > 0 || missing.Count > 0)
                {
                    var target = wrongPicked.Count > 0 ? wrongPicked[0] : missing[0];
                    await RunJs($"(function(){{var a=Array.from(document.querySelectorAll('span[class*=\"single_ption\"]')).filter(x=>(x.textContent||'').trim()==='{target}');if(!a.length)return 'no';var t=a[a.length-1];t.click();return 'ok';}})()");
                    Log($"EXAM-FIX 第 {idx} 题 {target} -> {(wrongPicked.Count > 0 ? "取消" : "选中")}");
                    await Task.Delay(600);
                    return;
                }
            }

            // 选项已与题库一致，等页面记录后翻下一题
            if ((DateTime.Now - _examAt).TotalSeconds < 2) return;
            var isLast = total > 0 && idx >= total;
            if (!isLast && root.TryGetProperty("next", out var nx) && nx.ValueKind == JsonValueKind.Object)
            {
                if (Throttle("exam-next", 3)) { await ClickAt(X(nx), Y(nx)); Log($"EXAM-NEXT 第 {idx} 题已答，翻下一页"); }
                return;
            }

            // 最后一题：还有漏答就从答题卡点回去补，全部答完再交卷
            if (un > 0 && root.TryGetProperty("blanks", out var bl) && bl.ValueKind == JsonValueKind.Array && bl.GetArrayLength() > 0)
            {
                if (Throttle("exam-blank", 5))
                {
                    var b0 = bl[0];
                    await ClickAt(X(b0), Y(b0));
                    Log($"EXAM-BLANK 跳到第 {b0.GetProperty("n").GetInt32()} 题补答（剩 {un} 题未答）");
                }
                return;
            }

            if (root.TryGetProperty("submit", out var sb) && sb.ValueKind == JsonValueKind.Object)
            {
                if (Throttle("exam-submit", 10))
                {
                    await ClickAt(X(sb), Y(sb));
                    Log($"EXAM-SUBMIT 交卷（共 {total} 题）");
                }
            }
            else if (Throttle("exam-submit-nobtn", 30)) Log("EXAM-SUBMIT-NOBTN 没找到交卷按钮");
            return;
        }

        // 4) 不在答题状态：只能是详情/结果页，确认已交卷后回关卡页
        if (root.TryGetProperty("submit", out var sb2) && sb2.ValueKind == JsonValueKind.Object && Throttle("exam-submit2", 10))
        {
            await ClickAt(X(sb2), Y(sb2));
            Log("EXAM-SUBMIT 交卷（未识别到题目）");
            _examDoneAt = DateTime.Now;
            return;
        }

        SetStatus("考试页 · 等待刷新");
        if (root.TryGetProperty("detail", out var dt) && dt.ValueKind == JsonValueKind.True)
        {
            if (_examDoneAt == DateTime.MinValue) _examDoneAt = DateTime.Now;
            if ((DateTime.Now - _examDoneAt).TotalSeconds > 12 && !string.IsNullOrEmpty(_studyUrl) && Throttle("exam-back", 120))
            {
                Log("EXAM-BACK 考试已结束，回关卡页刷新成绩");
                Navigate(_studyUrl);
            }
        }
        else if (Throttle("exam-idle", 15))
            Log("EXAM-IDLE 考试页状态未识别，未做任何点击");
    }

    public async Task DumpStructureAsync()
    {
        try
        {
            var raw = await Web.CoreWebView2!.ExecuteScriptAsync(JsProbe);
            var json = JsonSerializer.Deserialize<string>(raw) ?? "{}";
            var path = Path.Combine(AppContext.BaseDirectory, "dump.json");
            File.WriteAllText(path, json);
            Log("DUMP " + path);
            SetStatus("结构已导出 dump.json");
        }
        catch (Exception ex) { Log("DUMP-ERR " + ex.Message); }
    }

    private const string MuteJs = """
        (function () {
          window.__znMuteOn = true;
          const m = v => { if (!v || window.__znMuteOn === false) return; try { v.muted = true; v.volume = 0; } catch (e) {} };
          document.querySelectorAll('video').forEach(m);
          if (!window.__znMuteHook) {
            window.__znMuteHook = true;
            document.addEventListener('play', e => { if (e.target && e.target.tagName === 'VIDEO') m(e.target); }, true);
            new MutationObserver(list => list.forEach(rec => rec.addedNodes.forEach(n => {
              if (!n) return;
              if (n.tagName === 'VIDEO') m(n);
              else if (n.querySelectorAll) n.querySelectorAll('video').forEach(m);
            }))).observe(document.documentElement || document, { childList: true, subtree: true });
          }
          return 'mute-on';
        })()
        """;

    private const string UnmuteJs = """
        (function () {
          window.__znMuteOn = false;
          document.querySelectorAll('video').forEach(v => { try { v.muted = false; v.volume = 1; } catch (e) {} });
          return 'mute-off';
        })()
        """;

    private const string JsOpenMap = """
        (() => {
          const t = el => (el.innerText || '').replace(/\s+/g, ' ').trim();
          const lis = Array.from(document.querySelectorAll('li')).filter(li => {
            const s = t(li);
            return /学习截止日期|进行中|未开始|已完成/.test(s) && s.length < 200;
          });
          if (!lis.length) return 'no-card';
          const pick = lis.find(li => /代理人在职教育必修课/.test(t(li)))
                    || lis.find(li => /进行中/.test(t(li)))
                    || lis[0];
          const r = pick.getBoundingClientRect();
          const x = Math.round(r.x + r.width / 2), y = Math.round(r.y + r.height / 2);
          pick.click();
          return 'click ' + x + ',' + y + ' ' + t(pick).slice(0, 24);
        })()
        """;

    private const string JsProbe = """
        (() => {
          const t = el => (el.innerText || '').replace(/\s+/g, ' ').trim();
          const hasPath = (root, prefix) => Array.from(root.querySelectorAll('svg path')).some(p => (p.getAttribute('d') || '').startsWith(prefix));
          const CHECK = 'M9 16.2';
          const LOCK = 'M18 8h-1V6c0-2.76';
          const out = { route: location.hash || '', url: location.href, title: document.title, vh: innerHeight };
          out.login = !!document.querySelector('input[type=password]')
            || Array.from(document.querySelectorAll('*')).some(e => e.children.length === 0 && /手机号登录|验证码登录|企业代码登录/.test((e.innerText || '').trim()));

          const cn2num = s => {
            const d = { '一':1,'二':2,'三':3,'四':4,'五':5,'六':6,'七':7,'八':8,'九':9,'十':10 };
            if (/^\d+$/.test(s)) return parseInt(s, 10);
            if (s.length === 1) return d[s] || 0;
            if (s[0] === '十') return 10 + (d[s[1]] || 0);
            if (s[1] === '十') return (d[s[0]] || 0) * 10 + (d[s[2]] || 0);
            return 0;
          };
          const stageEls = Array.from(document.querySelectorAll('span')).filter(el => /^第\s*[\d一二三四五六七八九十]+\s*关$/.test(t(el)) && el.children.length === 0);
          if (stageEls.length) {
            const cards = stageEls.map(el => (el.parentElement && el.parentElement.parentElement) ? el.parentElement.parentElement : el.parentElement);
            const counts = cards.map(c => String(c.className || '').split(/\s+/).filter(Boolean).length);
            const minC = Math.min.apply(null, counts), maxC = Math.max.apply(null, counts);
            const selIdx = (maxC > minC && counts.filter(n => n === maxC).length === 1) ? counts.indexOf(maxC) : -1;
            let currentFound = false;
            out.stages = stageEls.map((el, i) => {
              const card = cards[i];
              const done = hasPath(card, CHECK);
              const locked = hasPath(card, LOCK);
              const cls = String(card.className || '') + ' | ' + String(el.parentElement ? el.parentElement.className : '');
              const sel = i === selIdx || /active|current|selected/i.test(cls);
              const current = selIdx >= 0 ? (i === selIdx) : (sel || (!done && !locked && !currentFound));
              if (current) currentFound = true;
              const r = card.getBoundingClientRect();
              return { name: t(el), done, locked, current, cls, x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
            });
          }
          const headEl = Array.from(document.querySelectorAll('*')).find(e => e.children.length === 0 && /^第\s*[\d一二三四五六七八九十]+\s*关\s*[：:]/.test(t(e)));
          if (headEl) {
            const ht = t(headEl);
            const hm = ht.match(/^第\s*([\d一二三四五六七八九十]+)\s*关/);
            out.mapTitle = ht.slice(0, 40);
            out.mapIdx = hm ? cn2num(hm[1]) - 1 : -1;
          }

          const lis = Array.from(document.querySelectorAll('li[coursewaretype]'));
          if (lis.length) {
            out.courses = lis.map(li => {
              const p = li.querySelector('p');
              const r = li.getBoundingClientRect();
              return {
                name: (p ? t(p) : t(li)).slice(0, 60),
                done: hasPath(li, CHECK),
                x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2)
              };
            });
          }

          const ruleEl = Array.from(document.querySelectorAll('*')).find(el => el.children.length === 0 && /至少完成\s*\d+\s*门/.test(t(el)));
          out.requireText = ruleEl ? t(ruleEl) : '';

          const v = document.querySelector('video');
          if (v) {
            out.video = {
              ready: v.readyState, net: v.networkState, paused: v.paused,
              ended: v.ended, t: Number(v.currentTime.toFixed(1)),
              dur: (typeof v.duration === 'number' && isFinite(v.duration)) ? Number(v.duration.toFixed(1)) : 0,
              err: v.error ? v.error.code : 0
            };
          }

          const secEls = Array.from(document.querySelectorAll('i')).filter(i => t(i) === '视频').map(i => i.parentElement);
          if (secEls.length) {
            out.sections = secEls.map(s => {
              const statusEl = Array.from(s.querySelectorAll('i')).find(i => /^(已学|未学|学习中|已完成)/.test(t(i)));
              const titleEl = s.querySelector('span');
              const st = statusEl ? t(statusEl) : '';
              const r = s.getBoundingClientRect();
              return {
                name: ((titleEl ? t(titleEl) : t(s)) || '').slice(0, 60),
                status: st,
                done: /已学|已完成/.test(st),
                sel: String(s.className || '').split(/\s+/).filter(Boolean).length >= 2,
                x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2)
              };
            });
          }

          return JSON.stringify(out);
        })()
        """;
    public void ResetPool() { }
    public void ForceNext() { }
    public void SearchAllCourses() { }

}
