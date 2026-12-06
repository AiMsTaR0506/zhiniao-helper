using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ZhiNiaoRunner.Neiqin;

/// <summary>一个账号 = 一个 WebView2 + 一套“任意课程凑满每日分钟”的引擎。</summary>
public sealed class AccountRunner : IEngine
{
    public const string PortalRoot = "https://www.zhi-niao.com/znWeb/znPortal/";
    public const string CourseRoute = "#/home/course";
    public const string DetailRoute = "#/home/courseDetail/";
    public const string HomeRoute = "#/home/homePage";

    public bool IsJunior => false;

    public string Name { get; }
    public string CacheDir { get; }
    public int DebugPort { get; }
    public WebView2 Web { get; } = new();
    public bool Auto { get; set; } = true;
    public bool Muted { get; private set; } = true;
    public double Rate { get; set; } = 1.0;

    /// <summary>每日目标：积分。平台学习每分钟记 1 分，所以 200 分≈200 分钟。</summary>
    public double DailyTargetPoints { get; set; } = 200;

    /// <summary>一门课连续这么多分钟没有任何积分增长，就判定“白学”，拉黑换课。</summary>
    public int NoPointsMinutes { get; set; } = 10;

    public string StatusText { get; private set; } = "初始化…";
    public string Nick { get; private set; } = "";
    public string Display => string.IsNullOrEmpty(Nick) ? Name : Nick;
    public string CurrentUrl => Web.CoreWebView2?.Source ?? "";

    public event Action? StatusChanged;
    public event Action? NameChanged;
    public event Action<string, string>? TitleChanged;
    /// <summary>跨天时“暂停接管”被强制恢复成自动，通知界面把按钮同步成“自动切换：开”。</summary>
    public event Action? AutoForcedOn;

    private readonly Action<string> _log;
    private SemaphoreSlim _gate = new(1, 1);
    private int _stuckTicks;

    private DateTime _navAt = DateTime.MinValue;
    private string _lastClickKey = "";
    private DateTime _lastClickAt = DateTime.MinValue;

    // ---------------- 课程池 ----------------
    private sealed class CourseItem
    {
        public string Id = "";
        public string Name = "";
        public double Minutes;
        public int WareType;
        public int Audio;
        public bool Done;
        public bool Skipped;
        public bool NoPts;          // 学过但一直不涨分：不拉黑，只排到队尾，空了再回头试
        public double PtsGain;
        public DateTime AttemptAt = DateTime.MinValue;
    }

    private readonly List<CourseItem> _pool = new();
    private readonly object _poolLock = new();
    private DateTime _poolAt = DateTime.MinValue;
    private int _listBodies;
    private int _listScrolls;
    private int _listIdle;        // 连续多少次滚动/点“查看更多”都没拿到新的一页
    private int _lastBodies;
    private DateTime _poolEmptyAt = DateTime.MinValue;   // 课程全学完的时间（冷却用，避免无限重抓）
    private DateTime _listStartAt = DateTime.MinValue;
    private bool _poolLoaded;
    private bool _poolReloadRequested;

    // ---- 池子学完后的“搜索补课”（以后课越学越少靠它续命）----
    private int _searchIdx = -1;
    private int _searchStage;     // 0 不搜 / 1 输入关键词 / 2 进课程结果 / 3 翻搜索结果 / 4 收尾
    private int _searchMore;
    private DateTime _searchAt = DateTime.MinValue;

    // 手动“全局搜索课程”：点按钮就停课，把所有关键词挨个搜一遍，搜到的存盘
    private bool _searchAllMode;
    private int _searchAllIdx;
    private int _searchAllPhase;     // 1 搜关键词 / 2 翻课程中心全部页核对已学
    private bool _searchAllListMode; // 全量翻页：不按“未学够用”提前收手
    private static readonly string[] SearchWords =
    {
        "反洗钱", "合规", "保险", "理赔", "客户服务", "销售", "风险管理", "法律法规",
        "职业道德", "消费者权益", "信息安全", "财务", "管理", "职场", "数字化", "人工智能"
    };

    // ---------------- 当前课程 ----------------
    private CourseItem? _active;
    private DateTime _activeAt = DateTime.MinValue;
    private DateTime _endedAt = DateTime.MinValue;
    private DateTime _progLogAt = DateTime.MinValue;
    // ---- 反机器人味道：随机间隔 / 弧线鼠标 ----
    private static readonly Random _rnd = new();
    private int _lastMx = -1, _lastMy = -1;
    private DateTime _dbgAt = DateTime.MinValue;
    private int _noPlayerTicks;
    private bool _centerClicked;
    private DateTime _mixedAt = DateTime.MinValue;
    private DateTime _centerAt = DateTime.MinValue;

    // 混合课“到底播没播”要看画面变化，不能光靠计时，否则会白送学时
    private bool _mixMoving;
    private int _mixSame;
    private string _mixHash = "";
    private DateTime _mixShotAt = DateTime.MinValue;
    private int _mixTry;
    private DateTime _mixTryAt = DateTime.MinValue;
    private bool _mixHasVid;
    private int _mixNoVid;
    private string _mixNextSec = "";
    // 图文/混合课件（十几张图片逐页翻，最后弹“求评价”）：没有视频播放器，靠翻页 + 满 15 分钟判定已学
    private bool _imgMode;
    private DateTime _imgAt = DateTime.MinValue;
    private DateTime _imgFlipAt = DateTime.MinValue;
    private int _imgGap = 12;   // 每页停留秒数，每翻一页重新随机，别固定 12 秒
    private int _imgFlips;
    private bool _imgToEnd;
    private int _imgRateStage;
    private DateTime _imgRateAt = DateTime.MinValue;
    private DateTime _imgProbeAt = DateTime.MinValue;
    private DateTime _imgLogAt = DateTime.MinValue;
    private bool _imgInFrame;
    private bool _loginSeen;
    private DateTime _openAt = DateTime.MinValue;
    private bool _activeSawDetail;
    private int _leftTicks;

    // 这门课到底给不给积分：连续 NoPointsMinutes 分钟没涨就换课并拉黑
    private double _coursePtsBase = -1;
    private DateTime _coursePtsAt = DateTime.MinValue;

    // 当前课件的小节列表（混合课时要靠它判断“这一节播完了，该切下一节还是收尾”）
    private List<Section> _sections = new();
    private DateTime _replayAt = DateTime.MinValue;
    private bool _replayHit;

    // 平台播放器自带倍速菜单（有的课允许 2X，有的不许），能选就选 2X 省一半时间
    private DateTime _spdAt = DateTime.MinValue;
    private int _spdStage;
    private int _spdTry;
    private bool _spdBlocked;
    private int _spdX, _spdY;

    // 混合类/Scorm 课件的真播放器在跨域 iframe 里，得进 frame 里执行脚本才读得到进度
    private bool _frameHooked;
    private readonly List<CoreWebView2Frame> _frames = new();
    private string _frameSpd = "";
    private int _fspdTry;
    private DateTime _frameDbgAt = DateTime.MinValue;
    private DateTime _frameErrAt = DateTime.MinValue;

    // 完成后要回课程列表核对平台是否真的记成“已学”，确认了才计入今日分钟
    private CourseItem? _verify;
    private DateTime _verifyAt = DateTime.MinValue;
    private readonly Dictionary<string, int> _vfail = new();   // 课程Id -> 核对未通过次数（≥2 才跳过）
    private readonly HashSet<int> _badTypes = new();
    private readonly Dictionary<int, int> _typeFail = new();   // 课件类型 -> 连续打不开次数（≥2 才整类拉黑）

    // ---------------- 今日学时 ----------------
    private sealed class Entry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double Minutes { get; set; }
        public double Points { get; set; }
        public string At { get; set; } = "";
    }

    private sealed class DayState
    {
        public List<Entry> Entries { get; set; } = new();
        public double Seconds { get; set; }
        /// <summary>当天开学的当月积分基准（-1 = 还没读到）</summary>
        public double PointsBase { get; set; } = -1;
        /// <summary>当月积分最后一次上涨的时间（hh:mm:ss）。重启后接着算“1 小时没涨分”。</summary>
        public string PtsMovedAt { get; set; } = "";
    }

    private sealed class StateFile
    {
        public string Date { get; set; } = "";
        public Dictionary<string, DayState> Accounts { get; set; } = new();
    }

    private static string StatePath => Path.Combine(AppContext.BaseDirectory, "neiqin-state.json");
    private static StateFile? _state;
    private DayState _day = new();

    public double TodayMinutes => Math.Round(_day.Entries.Sum(e => e.Minutes), 1);
    public int TodayCourses => _day.Entries.Count;

    /// <summary>当天起始的当月积分基准（读到之前是 -1）。</summary>
    private double _ptsBase = -1;
    private DateTime _bootAt = DateTime.Now;

    /// <summary>
    /// 今日积分。优先用平台积分明细接口里"今天"的流水累加（准，换设备/重启都不会归零）；
    /// 拿不到明细时退回"当月积分 - 当天基准"；再不行按学时分钟估算，避免整天不停。
    /// </summary>
    public double TodayPoints
    {
        get
        {
            var byBase = (_ptsMonth >= 0 && _ptsBase >= 0) ? Math.Max(0, Math.Round(_ptsMonth - _ptsBase, 1)) : -1;
            if (_ptsTodayApi >= 0) return Math.Round(Math.Max(byBase, _ptsTodayApi), 1);
            if (byBase >= 0) return byBase;
            if ((DateTime.Now - _bootAt).TotalMinutes < 10) return 0;
            return TodayMinutes;
        }
    }
    public double RemainingPoints => Math.Max(0, DailyTargetPoints - TodayPoints);
    public int UnlearnedCount
    {
        get { lock (_poolLock) return _pool.Count(c => !c.Done && !c.Skipped); }
    }
    public int PoolCount { get { lock (_poolLock) return _pool.Count; } }

    // 个人中心「当月积分」：用隐藏 iframe 读，不打断正在播的课
    private double _ptsMonth = -1, _ptsTotal = -1;
    private DateTime _ptsKickAt = DateTime.MinValue;
    private DateTime _ptsPollAt = DateTime.MinValue;
    private string _ptsRaw = "";
    // 平台积分明细：今日已得积分（没拿到是 -1）+ 已统计过的流水时间戳（防重复累加）
    private double _ptsTodayApi = -1;
    private readonly HashSet<string> _ptsDetailSeen = new();

    // 连续 1 小时学习没涨积分 → 当天停学（程序不退，只搜集课程并存档）
    private DateTime _ptsMovedAt = DateTime.MinValue;   // 当月积分最后一次真正上涨的时间
    private DateTime _ptsSaveAt = DateTime.MinValue;
    private bool _todayStopped;
    private DateTime _harvestWaitAt = DateTime.MinValue;

    // ---------------- 每日开学时间（默认 00:00） ----------------
    // 用户可自己设置每天几点开始自动学习；不设置就是 00:00。
    // 跨天（0 点）后不立刻开学，等到设定时间再自动开始；一天只自动开一次。
    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "neiqin-config.json");
    private static TimeSpan _startAt = new(0, 0, 0);
    private static bool _randomMode;
    private static bool _cfgLoaded;
    private static readonly object _cfgLock = new();

    public static event Action? StartAtChanged;

    public static TimeSpan StartAt
    {
        get { EnsureConfig(); lock (_cfgLock) return _startAt; }
    }

    public static string StartAtText
    {
        get { var t = StartAt; return $"{t.Hours:00}:{t.Minutes:00}"; }
    }

    /// <summary>true = 随机时间学习：每天 0 点后 0–30 分钟里随机一个时刻开始。</summary>
    public static bool RandomMode
    {
        get { EnsureConfig(); lock (_cfgLock) return _randomMode; }
    }

    /// <summary>按钮上显示的文字：定时显示时间，随机显示「随机」。</summary>
    public static string StartModeText => RandomMode ? "随机" : StartAtText;

    /// <summary>今天实际开始学习的时间。随机模式下按日期凑出一个固定的偏移，重启也不会变。</summary>
    public static TimeSpan TodayStart
    {
        get
        {
            var b = StartAt;
            if (!RandomMode) return b;
            var d = DateTime.Today;
            var off = Math.Abs((d.Year * 372 + d.DayOfYear) * 37 % 31);   // 0–30 分钟，当天固定
            return TimeSpan.FromMinutes((b.TotalMinutes + off) % 1440);
        }
    }

    public static string TodayStartText
    {
        get { var t = TodayStart; return $"{t.Hours:00}:{t.Minutes:00}"; }
    }

    private sealed class ConfigFile
    {
        public string StartAt { get; set; } = "00:00";
        public bool RandomMode { get; set; }
    }

    private static void EnsureConfig()
    {
        if (_cfgLoaded) return;
        lock (_cfgLock)
        {
            if (_cfgLoaded) return;
            _cfgLoaded = true;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var c = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(ConfigPath));
                    if (c is not null && TryParseHhmm(c.StartAt, out var t)) _startAt = t;
                    if (c is not null) _randomMode = c.RandomMode;
                }
            }
            catch { }
        }
    }

    /// <summary>接受 12:00 / 8:30 / 8.30 / 0800 / 12 这几种写法。</summary>
    private static bool TryParseHhmm(string s, out TimeSpan t)
    {
        t = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().Replace('：', ':').Replace('.', ':');
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{3,4}$"))
            s = s.PadLeft(4, '0').Insert(2, ":");
        else if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{1,2}$"))
            s += ":00";
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^(\d{1,2}):(\d{1,2})$");
        if (!m.Success) return false;
        var h = int.Parse(m.Groups[1].Value);
        var mi = int.Parse(m.Groups[2].Value);
        if (h > 23 || mi > 59) return false;
        t = new TimeSpan(h, mi, 0);
        return true;
    }

    /// <summary>设置开学时间（和是否随机）并写盘。</summary>
    public static bool TrySetStartAt(string text, bool random, out string error)
    {
        EnsureConfig();
        if (!TryParseHhmm(text, out var t))
        {
            error = "时间格式不对，请填 24 小时制的 HH:mm，例如 00:00 或 08:30";
            return false;
        }
        lock (_cfgLock)
        {
            _startAt = t;
            _randomMode = random;
            try
            {
                File.WriteAllText(ConfigPath,
                    JsonSerializer.Serialize(new ConfigFile { StartAt = $"{t.Hours:00}:{t.Minutes:00}", RandomMode = random },
                        new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { error = "写配置失败：" + ex.Message; return false; }
        }
        error = "";
        StartAtChanged?.Invoke();
        return true;
    }

    /// <summary>已经按设定时间自动开过学的日期（yyyy-MM-dd）。一天只自动开一次。</summary>
    private string _autoStartDate = "";

    // 跨天判定用“进程内看到的日期”，不依赖状态文件（启动时状态文件会被刷新成当天，靠它判断不了跨夜）
    private string _dayStamp = DateTime.Now.ToString("yyyy-MM-dd");
    private readonly DateTime _born = DateTime.Now;
    private bool _rolloverTested;
    private static string StopPath => Path.Combine(AppContext.BaseDirectory, "neiqin-stop.json");
    private static string PoolPath => Path.Combine(AppContext.BaseDirectory, "neiqin-pool.json");
    public double MonthPoints => _ptsMonth;
    public double TotalPoints => _ptsTotal;

    // ---------------- 课程黑名单（学了半天不给积分的课，永久不再碰） ----------------
    private static string BlackPath => Path.Combine(AppContext.BaseDirectory, "neiqin-blacklist.json");
    private static Dictionary<string, string>? _black;
    private static readonly object _blackLock = new();

    private static Dictionary<string, string> BlackMap
    {
        get
        {
            lock (_blackLock)
            {
                if (_black is not null) return _black;
                try
                {
                    _black = File.Exists(BlackPath)
                        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(BlackPath)) ?? new()
                        : new();
                }
                catch { _black = new(); }

                // 30 天自动解禁：课程可能改版后开始给积分，不能永久错过
                var stale = _black.Where(kv => BlackExpired(kv.Value)).Select(kv => kv.Key).ToList();
                if (stale.Count > 0)
                {
                    foreach (var k in stale) _black.Remove(k);
                    try { File.WriteAllText(BlackPath, JsonSerializer.Serialize(_black, new JsonSerializerOptions { WriteIndented = true })); }
                    catch { }
                }
                return _black;
            }
        }
    }

    public int BlacklistCount { get { lock (_blackLock) return BlackMap.Count; } }

    /// <summary>黑名单条目超过 30 天就自动解禁（课程改版后可能开始给积分）。</summary>
    private static bool BlackExpired(string v)
    {
        var s = v ?? "";
        if (s.Length < 16) return true;
        return DateTime.TryParseExact(s.Substring(0, 16), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                   DateTimeStyles.None, out var at) && (DateTime.Now - at).TotalDays > 30;
    }

    /// <summary>课程 Id 是否已拉黑（不给积分 / 同类型打不开）。</summary>
    private bool IsBlack(string id)
    {
        var s = id ?? "";
        if (_blackIds.Contains(s)) return true;
        lock (_blackLock) return BlackMap.ContainsKey(s);
    }

    /// <summary>本次运行内临时拉黑（课件类型整类跳过），写进内存集合即可。</summary>
    private readonly HashSet<string> _blackIds = new();

    private void Blacklist(string id, string name, string reason)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_blackLock)
        {
            var map = BlackMap;
            if (map.ContainsKey(id)) return;
            map[id] = $"{DateTime.Now:yyyy-MM-dd HH:mm} | {name} | {reason}";
            try { File.WriteAllText(BlackPath, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) { Log("BLACK-SAVE-ERR " + ex.Message); }
        }
        Log($"BLACKLIST {id} 《{name}》 {reason}，以后不再学这门");
    }

    public AccountRunner(string name, string cacheDir, int debugPort, Action<string> log)
    {
        Name = name;
        CacheDir = cacheDir;
        DebugPort = debugPort;
        _log = log;
        Web.Dock = DockStyle.Fill;
        // 启动时程序默认是「暂停接管」；如果此刻已经过了开学时间，今天就不再自动开，
        // 需要手动点「恢复接管」；如果还没到点，等到点会自动开始。
        _autoStartDate = DateTime.Now.TimeOfDay >= TodayStart ? DateTime.Now.ToString("yyyy-MM-dd") : "";
    }

    private void Log(string msg) => _log($"[{Name}] {msg}");

    private void SetStatus(string s)
    {
        if (s == StatusText) return;
        StatusText = s;
        StatusChanged?.Invoke();
    }

    // ================= 初始化 =================
    public async Task InitAsync(string? startUrl)
    {
        Directory.CreateDirectory(CacheDir);
        Log($"启动 cache={CacheDir}");

        LoadState();
        LoadSavedPool();
        if (LoadStop())
        {
            _todayStopped = true;
            Log("TODAY-STOP 今天已经判定过“1 小时没涨积分”，本次启动不再学习，只搜集课程存档");
        }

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

        // 课程列表接口（CORS 拦住了页面内 fetch，这里直接读浏览器自己的响应体）
        core.WebResourceResponseReceived += async (_, e) =>
        {
            var uri = e.Request.Uri;
            // 平台积分明细接口：直接按「今天」的流水累加，换设备 / 重启也不会把今日积分算成 0
            if (uri.Contains("point/queryPointDetail.do"))
            {
                try
                {
                    using var ms3 = new MemoryStream();
                    var c3 = await e.Response.GetContentAsync();
                    if (c3 is not null)
                    {
                        await c3.CopyToAsync(ms3);
                        if (ms3.Length > 2) OnPointDetailBody(Encoding.UTF8.GetString(ms3.ToArray()));
                    }
                }
                catch (Exception ex) { Log("PTS-API-ERR " + ex.Message); }
            }
            var isCol = uri.Contains("queryColumnDetailByPage.do");
            var isHome = uri.Contains("loadHome.do");
            if (!uri.Contains("courselist.do") && !uri.Contains("flexSearch.do") && !isCol && !isHome) return;
            try
            {
                using var ms = new MemoryStream();
                var content = await e.Response.GetContentAsync();
                if (content is not null)
                {
                    await content.CopyToAsync(ms);
                    if (ms.Length == 0) return;
                    var body = Encoding.UTF8.GetString(ms.ToArray());
                    if (isCol) OnColumnBody(body);
                    else if (isHome) OnHomeBody(body);
                    else OnListBody(uri, body);
                }
            }
            catch (Exception ex) { Log("LIST-CAP-ERR " + ex.Message); }
        };

        core.NavigationCompleted += (_, ev) =>
        {
            Log($"NAV-DONE {(ev.IsSuccess ? "OK" : "FAIL " + ev.WebErrorStatus)} {core.Source}");
            _navAt = DateTime.Now;
            _endedAt = DateTime.MinValue;
            _noPlayerTicks = 0;
            _ = ApplyMuteAsync();
            _ = ReadNickAsync();
        };

        await ApplyMuteAsync();
        Navigate(string.IsNullOrWhiteSpace(startUrl) ? PortalRoot + CourseRoute : startUrl);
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

    // ================= 课程池解析 =================
    private void OnListBody(string uri, string body)
    {
        try
        {
            var page = 0;
            var m = System.Text.RegularExpressions.Regex.Match(uri, "curPage=(\\d+)");
            if (m.Success) page = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("body", out var b)) return;
            // 课程中心列表：body.courseArr；搜索结果（flexSearch.do）：body.comCourse.arr
            JsonElement arr;
            if (b.TryGetProperty("courseArr", out arr)) { }
            else if (b.TryGetProperty("comCourse", out var cc) && cc.TryGetProperty("arr", out arr)) { }
            else return;

            var added = 0; var done = 0; var seenVerify = false;
            lock (_poolLock)
            {
                for (var i = 0; i < arr.GetArrayLength(); i++)
                {
                    var c = arr[i];
                    var id = Str(c, "courseId");
                    if (id.Length == 0) continue;
                    if (_verify is not null && id == _verify.Id) seenVerify = true;
                    var name = Str(c, "courseName");
                    var mins = Num(c, "costTime");
                    // 搜索结果不带时长，先按 60 分钟估，真播的时候以播放器时长为准
                    if (mins <= 0) mins = 60;
                    var isDone = Str(c, "isCompleted") == "1";
                    var ware = (int)Num(c, "coursewareType");
                    var audio = (int)Num(c, "audio");
                    var hasExam = c.TryGetProperty("exams", out var ex) && ex.ValueKind == JsonValueKind.Array && ex.GetArrayLength() > 0;

                    var exist = _pool.FirstOrDefault(x => x.Id == id);
                    if (exist is null)
                    {
                        _pool.Add(new CourseItem
                        {
                            Id = id, Name = name, Minutes = mins, WareType = ware, Audio = audio,
                            Done = isDone, Skipped = isDone || hasExam
                        });
                        added++;
                    }
                    else
                    {
                        exist.Name = name;
                        exist.Minutes = mins;
                        exist.WareType = ware;
                        exist.Audio = audio;
                        exist.Done = isDone;
                        if (isDone) exist.Skipped = true;
                    }
                    if (isDone) done++;
                }

                // 今天亲自学过的课，只要平台已记“已学”就补记学时（避免页面自动跳走漏记）
                foreach (var c in _pool)
                    if (c.Done && c.AttemptAt != DateTime.MinValue && c.AttemptAt.Date == DateTime.Now.Date) Credit(c);
            }

            // 回来核对刚才那门课到底记没记上（只认这一页真出现过的数据，避免拿旧数据误判）
            if (_verify is not null && seenVerify)
            {
                var v = _pool.FirstOrDefault(x => x.Id == _verify.Id);
                if (v is not null)
                {
                    if (v.Done) { Credit(v); Log("VERIFY-OK 《" + v.Name + "》 平台已学"); }
                    else
                    {
                        var f = (_vfail.TryGetValue(v.Id, out var n) ? n : 0) + 1;
                        _vfail[v.Id] = f;
                        v.AttemptAt = DateTime.Now;
                        if (f >= 2) { v.Skipped = true; Log($"VERIFY-FAIL 《{v.Name}》 两次未记已学，跳过"); }
                        else Log($"VERIFY-FAIL 《{v.Name}》 平台暂未记已学，稍后重学续播（第{f}次）");
                    }
                    _verify = null;
                }
            }

            _listBodies++;
            _poolAt = DateTime.Now;
            Log($"LIST p{page} +{added} 已学{done}/{arr.GetArrayLength()} 池{_pool.Count} 未学{UnlearnedCount}");
        }
        catch (Exception ex) { Log("LIST-PARSE-ERR " + ex.Message); }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    // ---------------- 首页栏目 / 每周上新 ----------------
    private readonly List<(string Id, string Title)> _cols = new();
    private int _colScanIdx;
    private int _colStage;      // 0 停 / 1 抓首页 / 2 逐个栏目 / 3 换下一个 / 4 收尾
    private int _colMore;
    private bool _colDone;
    private bool _forceColScanned;
    private DateTime _colAt = DateTime.MinValue;

    /// <summary>栏目列表页（每周上新 / 金融文化 / 反洗钱专栏…）返回的课程。</summary>
    private void OnColumnBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("body", out var b)) return;
            if (!b.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            var added = AddFromItems(arr);
            Log($"COLUMN +{added} 池{_pool.Count} 未学{UnlearnedCount}");
        }
        catch (Exception ex) { Log("COLUMN-PARSE-ERR " + ex.Message); }
    }

    /// <summary>首页接口：把每个栏目的 id 记下来，顺手把栏目里已带的课程收进池子。</summary>
    private void OnHomeBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var added = 0;
            CollectColumns(doc.RootElement, ref added, 0);
            if (added > 0) Log($"HOME-COL +{added} 栏目{_cols.Count} 个 池{_pool.Count} 未学{UnlearnedCount}");
        }
        catch (Exception ex) { Log("HOME-PARSE-ERR " + ex.Message); }
    }

    private void CollectColumns(JsonElement e, ref int added, int depth)
    {
        if (depth > 8) return;
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("columnElementList", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                var id = Str(e, "id");
                var title = Str(e, "title");
                if (id.Length >= 20 && id.IndexOf('-') < 0 && !_cols.Any(c => c.Id == id)) _cols.Add((id, title));
                added += AddFromItems(list);
            }
            foreach (var p in e.EnumerateObject()) CollectColumns(p.Value, ref added, depth + 1);
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in e.EnumerateArray()) CollectColumns(it, ref added, depth + 1);
        }
    }

    /// <summary>栏目条目里 resourceId 就是课程 Id；这类接口不给时长和已学状态，先按 60 分钟估。</summary>
    private int AddFromItems(JsonElement arr)
    {
        var added = 0;
        lock (_poolLock)
        {
            for (var i = 0; i < arr.GetArrayLength(); i++)
            {
                var c = arr[i];
                if (c.ValueKind != JsonValueKind.Object) continue;
                var id = Str(c, "resourceId");
                if (id.Length == 0) continue;
                var name = Str(c, "title");
                if (name.Length == 0) name = Str(c, "courseName");
                if (_pool.Any(x => x.Id == id)) continue;
                _pool.Add(new CourseItem { Id = id, Name = name, Minutes = 60, WareType = 0, Done = false, Skipped = false });
                added++;
            }
        }
        return added;
    }

    private string ColumnUrl((string Id, string Title) c)
        => PortalBase() + $"#/home/columnList/id={c.Id}&title={Uri.EscapeDataString(c.Title)}";

    private void StartColumnScan()
    {
        _poolLoaded = true;
        _colAt = DateTime.Now;
        _colMore = 0;
        _colScanIdx = 0;
        if (_cols.Count == 0)
        {
            _colStage = 1;
            Log("COL-SCAN 回首页抓栏目（每周上新等）");
            Navigate(PortalBase() + HomeRoute);
        }
        else
        {
            _colStage = 2;
            Log($"COL-SCAN 进栏目「{_cols[0].Title}」");
            Navigate(ColumnUrl(_cols[0]));
        }
        SetStatus(Head() + " · 正在扫首页栏目（每周上新等）…");
    }

    private async Task ColumnScanStep()
    {
        var wait = (DateTime.Now - _colAt).TotalSeconds;
        switch (_colStage)
        {
            case 1:
                if (wait < 8) { SetStatus(Head() + " · 抓首页栏目…"); return; }
                if (_cols.Count == 0) { _colStage = 4; _colAt = DateTime.Now; return; }
                _colStage = 2;
                _colAt = DateTime.Now;
                Log($"COL-SCAN 抓到 {_cols.Count} 个栏目，开始逐个扫");
                Navigate(ColumnUrl(_cols[0]));
                return;

            case 2:
                if (wait < 5) { SetStatus(Head() + $" · 扫栏目「{_cols[_colScanIdx].Title}」…"); return; }
                if (_colMore < 2)
                {
                    _colMore++;
                    Log($"COL-MORE「{_cols[_colScanIdx].Title}」{_colMore} " + Trim(await RunJsText(ScrollListJs), 18));
                    _colAt = DateTime.Now;
                    return;
                }
                _colStage = 3;
                _colAt = DateTime.Now;
                return;

            case 3:
                _colScanIdx++;
                _colMore = 0;
                if (_colScanIdx < _cols.Count)
                {
                    _colStage = 2;
                    _colAt = DateTime.Now;
                    Log($"COL-SCAN 进栏目「{_cols[_colScanIdx].Title}」");
                    Navigate(ColumnUrl(_cols[_colScanIdx]));
                    return;
                }
                _colStage = 4;
                _colAt = DateTime.Now;
                return;

            default:
                _colStage = 0;
                _colScanIdx = 0;
                _colDone = true;
                _poolAt = DateTime.MinValue;
                _poolLoaded = false;
                Log($"COL-DONE 栏目录入完成 池{_pool.Count} 未学{UnlearnedCount}");
                SetStatus(Head() + $" · 栏目课程已并入（池 {_pool.Count} / 未学 {UnlearnedCount}）");
                return;
        }
    }

    private static double Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    public void ResetPool()
    {
        lock (_poolLock) { _pool.RemoveAll(c => !c.Done); }
        _poolLoaded = false;
        _poolReloadRequested = true;
        _poolEmptyAt = DateTime.MinValue;
        _poolAt = DateTime.MinValue;
        _colDone = false;
        _listBodies = 0;
        Log("POOL-RESET");
    }

    public void ForceNext()
    {
        if (_active is not null) { _active.Skipped = true; _active.AttemptAt = DateTime.Now; }
        _active = null;
        _poolReloadRequested = true;
        Log("FORCE-NEXT");
    }

    // ================= 今日学时存储 =================
    private string SlotKey => Path.GetFileName(CacheDir);

    private void LoadState()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        try
        {
            if (File.Exists(StatePath))
                _state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(StatePath));
            if (_state is null || _state.Date != today)
                _state = new StateFile { Date = today, Accounts = new() };
            if (!_state.Accounts.TryGetValue(SlotKey, out _day))
            {
                _day = new DayState();
                _state.Accounts[SlotKey] = _day;
            }
        }
        catch { _state = new StateFile { Date = today, Accounts = new() }; _day = new DayState(); }
        _ptsBase = _day.PointsBase;
        if (!string.IsNullOrEmpty(_day.PtsMovedAt) &&
            DateTime.TryParseExact(DateTime.Now.ToString("yyyy-MM-dd") + " " + _day.PtsMovedAt, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var moved))
            _ptsMovedAt = moved;
        _bootAt = DateTime.Now;
        Log($"今日积分 {TodayPoints:0.#}/{DailyTargetPoints:0}（基准 {_ptsBase:0.#}，{TodayCourses} 门）");
    }

    private void SaveState()
    {
        try
        {
            _state ??= new StateFile { Date = DateTime.Now.ToString("yyyy-MM-dd"), Accounts = new() };
            _day.PtsMovedAt = _ptsMovedAt == DateTime.MinValue ? "" : _ptsMovedAt.ToString("HH:mm:ss");
            _state.Accounts[SlotKey] = _day;
            File.WriteAllText(StatePath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log("STATE-SAVE-ERR " + ex.Message); }
    }

    private void Credit(CourseItem c)
    {
        if (_day.Entries.Any(e => e.Id == c.Id)) return;
        _day.Entries.Add(new Entry
        {
            Id = c.Id,
            Name = c.Name,
            Minutes = c.Minutes,
            Points = c.PtsGain,
            At = DateTime.Now.ToString("HH:mm")
        });
        SaveState();
        Log($"CREDIT +{c.Minutes:0.#}min +{c.PtsGain:0.#}分 《{c.Name}》 今日 {TodayPoints:0.#}/{DailyTargetPoints:0} 积分");
    }

    // ================= 停学 + 课程池存档 =================
    private sealed class PoolFile
    {
        public string SavedAt { get; set; } = "";
        public List<PoolItem> Items { get; set; } = new();
    }

    private sealed class PoolItem
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double Minutes { get; set; }
        public int WareType { get; set; }
        public bool Done { get; set; }
    }

    /// <summary>把课程池写盘，重开程序也能直接用（搜到的课不会白搜）。</summary>
    private void SavePool()
    {
        try
        {
            var pf = new PoolFile { SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
            lock (_poolLock)
            {
                foreach (var c in _pool)
                    pf.Items.Add(new PoolItem { Id = c.Id, Name = c.Name, Minutes = c.Minutes, WareType = c.WareType, Done = c.Done });
            }
            File.WriteAllText(PoolPath, JsonSerializer.Serialize(pf, new JsonSerializerOptions { WriteIndented = true }));
            Log($"POOL-SAVE 已把 {pf.Items.Count} 门课存入 neiqin-pool.json");
        }
        catch (Exception ex) { Log("POOL-SAVE-ERR " + ex.Message); }
    }

    private void LoadSavedPool()
    {
        try
        {
            if (!File.Exists(PoolPath)) return;
            var pf = JsonSerializer.Deserialize<PoolFile>(File.ReadAllText(PoolPath));
            if (pf?.Items is null || pf.Items.Count == 0) return;
            var add = 0;
            lock (_poolLock)
            {
                foreach (var it in pf.Items)
                {
                    if (string.IsNullOrEmpty(it.Id) || _pool.Any(x => x.Id == it.Id)) continue;
                    _pool.Add(new CourseItem
                    {
                        Id = it.Id,
                        Name = it.Name,
                        Minutes = it.Minutes <= 0 ? 60 : it.Minutes,
                        WareType = it.WareType,
                        Done = it.Done
                    });
                    add++;
                }
            }
            Log($"POOL-LOAD 从存档读回 {add} 门课（池 {_pool.Count}）");
        }
        catch (Exception ex) { Log("POOL-LOAD-ERR " + ex.Message); }
    }

    private void SaveStop()
    {
        try
        {
            var map = new Dictionary<string, string>
            {
                ["Date"] = DateTime.Now.ToString("yyyy-MM-dd"),
                ["At"] = DateTime.Now.ToString("HH:mm"),
                ["Reason"] = "连续60分钟没涨积分"
            };
            File.WriteAllText(StopPath, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private bool LoadStop()
    {
        try
        {
            if (!File.Exists(StopPath)) return false;
            using var d = JsonDocument.Parse(File.ReadAllText(StopPath));
            var date = d.RootElement.TryGetProperty("Date", out var v) ? v.GetString() ?? "" : "";
            return date == DateTime.Now.ToString("yyyy-MM-dd");
        }
        catch { return false; }
    }

    /// <summary>
    /// 停学以后还留在后台：用首页栏目 + 搜索关键词把平台上的课尽量抓进课程池并写盘，
    /// 第二天打开程序就能直接用这份存档，不用重新找课。
    /// </summary>
    private async Task HarvestStepAsync()
    {
        if (_colStage > 0)
        {
            await ColumnScanStep();
            if (_colStage == 0) { SavePool(); _harvestWaitAt = DateTime.Now; }
            return;
        }
        if (!_colDone && (DateTime.Now - _harvestWaitAt).TotalSeconds >= 30)
        {
            _harvestWaitAt = DateTime.Now;
            Log("HARVEST-COL 停学期间扫一遍首页栏目存课");
            StartColumnScan();
            return;
        }
        if (_searchStage > 0)
        {
            await SearchExpandStep();
            if (_searchStage == 0) { SavePool(); _harvestWaitAt = DateTime.Now; }
            return;
        }
        if ((DateTime.Now - _harvestWaitAt).TotalSeconds < 120)
        {
            SetStatus($"今日已停止学习（1 小时没涨积分）· 课程池 {_pool.Count} 门已存档");
            return;
        }
        _searchIdx = (_searchIdx + 1) % SearchWords.Length;
        Log($"HARVEST-SEARCH 停学期间搜「{SearchWords[_searchIdx]}」收集课程");
        StartSearchExpand();
    }

    // ================= 主循环 =================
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

    private static bool IsLogin(string url) => url.Contains("/login");

    // 平台掉登录后不一定跳到 /login，常常就停在首页 #/ 上挂着登录表单，
    // 所以除了看网址，还要看页面上有没有登录框。
    private DateTime _loginUiAt = DateTime.MinValue;
    private bool _loginUi;

    private async Task<bool> IsLoginUiAsync()
    {
        if (Web.CoreWebView2 is null) return false;
        if ((DateTime.Now - _loginUiAt).TotalSeconds < 3) return _loginUi;
        _loginUiAt = DateTime.Now;
        try
        {
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(LoginUiJs);
            _loginUi = raw.Contains("login");
        }
        catch { }
        return _loginUi;
    }

    private const string LoginUiJs = """
        (function () {
          try {
            if (document.querySelector('input[type=password]')) return 'login';
            const t = document.body ? (document.body.innerText || '') : '';
            if (/手机号登录|验证码登录|账号登录|扫码登录|欢迎使用知鸟平台/.test(t)
                && !/我的课程|课程中心|学习地图|未学/.test(t)) return 'login';
            return 'ok';
          } catch (e) { return 'ok'; }
        })()
        """;

    /// <summary>
    /// 到了用户设定的开学时间（默认 00:00）就自动开始学习。
    /// 每天只触发一次；已经手动「恢复接管」的不重复打扰；暂停接管也挡不住。
    /// </summary>
    private void CheckStartAt()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_autoStartDate == today) return;
        if (DateTime.Now.TimeOfDay < TodayStart) return;
        _autoStartDate = today;
        if (Auto)
        {
            Log($"AUTO-SKIP 已到开学时间 {TodayStartText}，但已经在学，不重复触发");
            return;
        }
        if (_searchAllMode) EndSearchAll();
        ResetMixedState();
        _active = null;
        _leftTicks = 0;
        _imgMode = false;
        _noPlayerTicks = 0;
        _harvestWaitAt = DateTime.Now;
        _colStage = 0;
        _colDone = true;
        _searchStage = 0;
        _poolLoaded = false;
        Auto = true;
        Log($"AUTO-ON 到达开学时间 {TodayStartText}，自动开始学习");
        StatusChanged?.Invoke();
        AutoForcedOn?.Invoke();
        SetStatus(Head() + $" · 已到开学时间 {TodayStartText}，自动开始学习");
        Navigate(CourseCenterUrl());
        _navAt = DateTime.Now;
    }

    private async Task EngineStep()
    {
        if (Web.CoreWebView2 is null) return;
        HookFrames();
        CheckStartAt();          // 到点自动开学，放在登录检查之前，登录失效时也能切过去
        await ReadNickAsync();
        var url = CurrentUrl;
        if (IsLogin(url) || await IsLoginUiAsync())
        {
            if (!_loginSeen)
            {
                _loginSeen = true;
                Log("SESSION-EXPIRED 登录已失效，等你在窗口里重新登录（登录后自动接着学）");
            }
            SetStatus(Head() + " · 登录已失效，请在窗口里重新登录");
            return;
        }
        if (_loginSeen)
        {
            _loginSeen = false;
            Log("SESSION-RESTORED 已重新登录，继续学习");
            ResetMixedState();
            if (_active is not null)
            {
                _activeSawDetail = false;
                _leftTicks = 0;
                _openAt = DateTime.Now;
                _noPlayerTicks = 0;
                Log($"RESUME {_active.Id} 《{_active.Name}》");
                Navigate(DetailUrl(_active.Id));
                return;
            }
        }
        if ((DateTime.Now - _navAt).TotalSeconds < 2.0) return;

        await TickPointsAsync();

        // 连续 1 小时没涨积分：今天不学了，程序留着只搜集课程并存档
        // （NEIQIN_STOP_MIN 可临时改阈值，自检用）
        var stopMin = double.TryParse(Environment.GetEnvironmentVariable("NEIQIN_STOP_MIN"), out var sm) && sm > 0 ? sm : 30;
        if (!_todayStopped && _ptsMovedAt != DateTime.MinValue && (DateTime.Now - _ptsMovedAt).TotalMinutes >= stopMin)
        {
            _todayStopped = true;
            SaveStop();
            Log($"TODAY-STOP 连续 {stopMin:0} 分钟没涨积分（当月仍 {_ptsMonth:0.#}），今天停止学习，只搜集课程存档");
            if (_active is not null) { _active = null; _coursePtsBase = -1; _imgMode = false; }
            _harvestWaitAt = DateTime.Now;
            SavePool();
            Navigate(CourseCenterUrl());
            return;
        }
        if (_todayStopped)
        {
            if (Auto) await HarvestStepAsync();
            else SetStatus($"今日已停止学习（1 小时没涨积分）· 自动：关");
            return;
        }

        // 手动“全局搜索课程”：不刷课，先把每个关键词搜一遍，再把课程中心全部页翻一遍核对已学
        if (_searchAllMode)
        {
            if (_searchAllPhase == 1)
            {
                if (_searchStage > 0)
                {
                    await SearchExpandStep();
                    if (_searchStage == 0)     // 这个词搜完了
                    {
                        SavePool();
                        _searchAllIdx++;
                        if (_searchAllIdx < SearchWords.Length) StartSearchAllWord();
                        else StartSearchAllList();
                    }
                }
                else StartSearchAllWord();
            }
            else if (_searchAllPhase == 2)
            {
                await LoadPoolStep();
                if (_poolLoaded) EndSearchAll();
            }
            return;
        }

        var raw = await Web.CoreWebView2.ExecuteScriptAsync(JsProbe);
        var json = JsonSerializer.Deserialize<string>(raw) ?? "{}";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var route = root.TryGetProperty("route", out var r) ? r.GetString() ?? "" : "";
        var vh = root.TryGetProperty("vh", out var h) ? h.GetInt32() : 800;

        // 每 30 秒打一条心跳，出问题时至少能看出引擎停在哪一步
        if (Throttle("hb", 30))
            Log($"HB route={Trim(route, 40)} 池{_pool.Count} 未学{UnlearnedCount} 页{_listBodies} 自动{(Auto ? 1 : 0)}");

        if (route.Contains("courseDetail"))
        {
            _activeSawDetail = true;
            _leftTicks = 0;

            // 程序重启/续学会直接落在详情页，但内存里没有“当前课程”对象：
            // 标称时长、超时保护、播完收尾全都会失效（以前就卡死在这种状态里，计时一直涨、不返回）
            if (_active is null)
            {
                var cid = ExtractCourseId(url);
                CourseItem? hit = null;
                if (cid.Length > 0) { lock (_poolLock) hit = _pool.FirstOrDefault(x => x.Id == cid); }
                if (hit is not null)
                {
                    _active = hit;
                    _activeAt = DateTime.Now;
                    _mixedAt = DateTime.MinValue;
                    _noPlayerTicks = 0;
                    Log($"RESUME-ORPHAN {hit.Id} 《{hit.Name}》 {hit.Minutes:0}分 已从课程池补回当前课程");
                }
                else if (Throttle("orph", 20))
                {
                    Log("ORPHAN 详情页没有当前课程对象，回课程中心重新挑课");
                    Navigate(CourseCenterUrl());
                    return;
                }
            }

            if (Auto) { await CheckCoursePointsAsync(); if (Auto) await DriveCourse(root, vh); }
            else SetStatus(Head() + " · 已暂停（自动：关）");
            return;
        }

        if (!Auto) { SetStatus(Head() + " · 已暂停（自动：关）"); return; }

        // 平台自己把页面从课程详情跳走了（多数是把课播完后自动回课程列表）：
        // 这时不能直接开下一门，必须先把这门课记成“待核对”，否则今日学时会漏记。
        // 但刚点开课程时路由还没切过去，会误判成“已离开”，所以要求连续 3 次（≈6 秒）都不在详情页才算。
        if (_active is not null)
        {
            if ((DateTime.Now - _openAt).TotalSeconds < 10 || !_activeSawDetail)
            {
                SetStatus(Head() + $" · 正在打开《{_active.Name}》…");
                return;
            }
            _leftTicks++;
            if (_leftTicks < 3)
            {
                SetStatus(Head() + " · 等待课程页面…");
                return;
            }
            var left = _active;
            _verify = left;
            _verifyAt = DateTime.Now;
            _active = null;
            Log($"COURSE-LEFT 《{left.Name}》 页面已离开详情页，开始核对是否记已学");
            Navigate(CourseCenterUrl());
            return;
        }

        // 刚播完的课要回列表核对平台是否记成“已学”
        if (_verify is not null)
        {
            if ((DateTime.Now - _verifyAt).TotalSeconds > 40)
            {
                var f = (_vfail.TryGetValue(_verify.Id, out var n) ? n : 0) + 1;
                _vfail[_verify.Id] = f;
                if (f >= 2)
                {
                    Log($"VERIFY-TIMEOUT 《{_verify.Name}》 两次核对都不通过，先跳过");
                    _verify.Skipped = true;
                    _verify.AttemptAt = DateTime.Now;
                }
                else
                {
                    Log($"VERIFY-TIMEOUT 《{_verify.Name}》 平台暂时没记上，稍后重学续播（第{f}次）");
                    _verify.AttemptAt = DateTime.Now;
                }
                _verify = null;
            }
            else
            {
                SetStatus(Head() + " · 核对平台完成状态…");
                return;
            }
        }

        if (RemainingPoints <= 0)
        {
            SetStatus($"今日已达标 {TodayPoints:0.#}/{DailyTargetPoints:0} 积分 · {TodayCourses} 门");
            return;
        }

        if (!_poolLoaded) { await LoadPoolStep(); return; }

        if (_colStage > 0) { await ColumnScanStep(); return; }

        // 自检用：NEIQIN_FORCE_COLSCAN=1 启动一次，强制跑一遍首页栏目扫描
        if (!_forceColScanned && Environment.GetEnvironmentVariable("NEIQIN_FORCE_COLSCAN") == "1")
        {
            _forceColScanned = true;
            _poolLoaded = true;
            StartColumnScan();
            return;
        }

        if (_searchStage > 0) { await SearchExpandStep(); return; }

        OpenNextCourse();
    }

    private string Head() => $"今日 {TodayPoints:0.#}/{DailyTargetPoints:0} 积分";

    /// <summary>拼当前门户前缀（带上 enterpriseId），不要在跳转时丢掉企业参数。</summary>
    private string PortalBase()
    {
        var u = CurrentUrl;
        var i = u.IndexOf("/znPortal/", StringComparison.OrdinalIgnoreCase);
        if (i > 0)
        {
            var head = u.Substring(0, i + "/znPortal/".Length);
            var q = u.IndexOf("enterpriseId=", i, StringComparison.OrdinalIgnoreCase);
            if (q > 0)
            {
                var end = u.Length;
                var amp = u.IndexOf('&', q);
                if (amp > 0 && amp < end) end = amp;
                var hashMark = u.IndexOf('#', q);
                if (hashMark > 0 && hashMark < end) end = hashMark;
                var ent = u.Substring(q, end - q);
                return head + "?" + ent;
            }
            return head;
        }
        return PortalRoot;
    }

    private string CourseCenterUrl() => PortalBase() + CourseRoute;
    private string DetailUrl(string id) => PortalBase() + DetailRoute + id;

    // 课程中心：一页只有 30 门，必须滚到底再点“查看更多”，一直翻到没有新页为止
    private async Task LoadPoolStep()
    {
        // 真的全学完了（或池里没有一门可用）：进冷却，别每秒重抓
        if (_poolEmptyAt != DateTime.MinValue)
        {
            var left = 30 - (int)(DateTime.Now - _poolEmptyAt).TotalMinutes;
            if (left > 0)
            {
                _poolLoaded = true;
                SetStatus($"课程池暂时没有可学的课（池 {_pool.Count} 门 · 未学 {UnlearnedCount}）· {left} 分钟后重试");
                return;
            }
            _poolEmptyAt = DateTime.MinValue;
            _colDone = false;   // 冷却到点后允许再扫一遍首页栏目（每周上新会更新）
        }

        var needReload = _poolReloadRequested || _poolAt == DateTime.MinValue
                      || (DateTime.Now - _poolAt).TotalMinutes > 30 || UnlearnedCount == 0;

        if (needReload && _listStartAt == DateTime.MinValue)
        {
            _poolReloadRequested = false;
            _poolLoaded = false;
            _listBodies = 0;
            _listScrolls = 0;
            _listIdle = 0;
            _lastBodies = 0;
            _listStartAt = DateTime.Now;
            // 全量核对时不能把搜到的课清掉，否则白搜
            if (!_searchAllListMode) lock (_poolLock) _pool.RemoveAll(c => !c.Done);
            Log("POOL-START 重新抓课程池（滚到底 + 点查看更多）");
            Navigate(CourseCenterUrl());
            SetStatus(Head() + " · 正在加载课程池…");
            return;
        }

        if (_listStartAt == DateTime.MinValue) _listStartAt = DateTime.Now;

        var js = await RunJsText(ScrollListJs);
        _listScrolls++;
        // 有些“查看更多/加载更多”会把主页面带跑（课程中心右边栏的“查看更多学习足迹”就把路由切走了），
        // 一旦发现被带走，立即退回课程中心，并且不计入“翻到底”
        if (CurrentUrl.Contains("learnRecord", StringComparison.OrdinalIgnoreCase)
            || CurrentUrl.Contains("/home/personalCenter", StringComparison.OrdinalIgnoreCase))
        {
            Log($"LIST-STRAY 被带到 {Trim(CurrentUrl, 50)}，回课程中心");
            _listIdle = 0;
            Navigate(CourseCenterUrl());
            return;
        }
        if (js.Contains("+more")) Log("LIST-MORE " + Trim(js, 30));
        if (_listBodies > _lastBodies) { _lastBodies = _listBodies; _listIdle = 0; }
        else _listIdle++;

        SetStatus(Head() + $" · 课程池 p{_listBodies} 未学 {UnlearnedCount}");

        var elapsed = (DateTime.Now - _listStartAt).TotalSeconds;
        var reason = (!_searchAllListMode && UnlearnedCount >= 25) ? "未学够用"
                   : _listIdle >= 5 ? "翻到底了"
                   : _listBodies >= (_searchAllListMode ? 60 : 45) ? "页数上限"
                   : elapsed > (_searchAllListMode ? 600 : 180) ? "超时"
                   : "";
        if (reason.Length > 0)
        {
            _poolLoaded = true;
            _listStartAt = DateTime.MinValue;
            Log($"POOL-READY {_listBodies}页 池{_pool.Count} 未学{UnlearnedCount}（{reason}）");
            if (UnlearnedCount == 0)
            {
                _poolEmptyAt = DateTime.Now;
                _poolLoaded = false;
                _poolReloadRequested = false;
                SetStatus($"课程池已全部学完（{_pool.Count} 门）· 30 分钟后重试 / 也可手动在搜索里找课");
            }
        }
    }

    // ================= 搜索补课（池子翻到底也没有可学的课时用） =================
    private static string SearchTypeJs(string kw) => $$"""
        (function () {
          const kw = "{{kw}}";
          const i = [...document.querySelectorAll('input')].find(e => (e.placeholder || '').indexOf('搜索') >= 0 && e.offsetParent !== null);
          if (!i) return 'NOINPUT';
          const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
          setter.call(i, kw);
          i.dispatchEvent(new Event('input', { bubbles: true }));
          i.dispatchEvent(new Event('change', { bubbles: true }));
          const b = [...document.querySelectorAll('button,div,span')].filter(e => (e.innerText || '').trim() === '搜索' && e.offsetParent !== null);
          if (!b.length) return 'NOBTN';
          b[b.length - 1].click();
          return 'ok ' + kw;
        })()
        """;

    private const string SearchCourseTabJs = """
        (function () {
          const all = [...document.querySelectorAll('div,span')].filter(e => {
            const s = (e.innerText || '').replace(/\s+/g, ' ').trim();
            return /^全部（\d+）$/.test(s) && e.offsetParent !== null;
          });
          if (!all.length) return 'NOALL';
          all[0].click();
          return 'comcourse ' + all.length;
        })()
        """;

    private const string SearchMoreJs = """
        (function () {
          const b = [...document.querySelectorAll('button,div,span')].filter(e => (e.innerText || '').trim() === '查看更多' && e.offsetParent !== null);
          if (!b.length) return 'NOMORE';
          b[b.length - 1].click();
          return 'more ' + b.length;
        })()
        """;

    private async Task SearchExpandStep()
    {
        var wait = (DateTime.Now - _searchAt).TotalSeconds;
        var kw = _searchIdx >= 0 && _searchIdx < SearchWords.Length ? SearchWords[_searchIdx] : "";

        switch (_searchStage)
        {
            case 1:
                if (wait < 3) { SetStatus(Head() + $" · 搜索补课「{kw}」…"); return; }
                Log("SEARCH-TYPE " + Trim(await RunJsText(SearchTypeJs(kw)), 26));
                _searchStage = 2;
                _searchAt = DateTime.Now;
                return;

            case 2:
                if (wait < 5) { SetStatus(Head() + " · 等搜索结果…"); return; }
                Log("SEARCH-TAB " + Trim(await RunJsText(SearchCourseTabJs), 24));
                _searchStage = 3;
                _searchMore = 0;
                _searchAt = DateTime.Now;
                return;

            case 3:
                if (wait < 4) { SetStatus(Head() + " · 翻搜索结果…"); return; }
                if (_searchMore < 3)
                {
                    _searchMore++;
                    Log($"SEARCH-MORE {_searchMore} " + Trim(await RunJsText(SearchMoreJs), 20));
                    _searchAt = DateTime.Now;
                    return;
                }
                _searchStage = 4;
                _searchAt = DateTime.Now;
                return;

            default:
                _searchStage = 0;
                _searchAt = DateTime.MinValue;
                _poolAt = DateTime.MinValue;
                _poolLoaded = false;
                Log($"SEARCH-DONE「{kw}」池{_pool.Count} 未学{UnlearnedCount}");
                SetStatus(Head() + $" · 搜索「{kw}」已并入课程池（池 {_pool.Count} / 未学 {UnlearnedCount}）");
                return;
        }
    }

    private void StartSearchExpand()
    {
        _poolLoaded = true;
        _searchStage = 1;
        _searchMore = 0;
        _searchAt = DateTime.Now;
        var kw = SearchWords[_searchIdx];
        Log($"SEARCH-START 池里没课了，搜「{kw}」补课");
        SetStatus(Head() + $" · 池里没课了，搜索「{kw}」找新课程");
        Navigate(CourseCenterUrl());
    }

    // ================= 手动全局搜索课程 =================
    /// <summary>
    /// 工具条上的「全局搜索课程」：先把正在上的课停掉，再按 16 个关键词把平台上的课
    /// 挨个搜一遍并入池，每搜完一个词就写盘，重开程序还在。
    /// </summary>
    public void SearchAllCourses()
    {
        _active = null;
        _verify = null;
        _imgMode = false;
        _coursePtsBase = -1;
        _searchAllMode = true;
        _searchAllIdx = 0;
        _searchAllPhase = 1;
        _searchAllListMode = false;
        _searchStage = 0;
        _searchIdx = 0;
        _poolLoaded = true;
        Log($"SEARCH-ALL-START 手动全局搜索：已停课，开始按 {SearchWords.Length} 个关键词搜课");
        SetStatus($"全局搜索：先停课，然后逐个关键词搜课（0/{SearchWords.Length}）");
        StartSearchAllWord();
    }

    private void StartSearchAllWord()
    {
        _searchIdx = _searchAllIdx;
        var kw = SearchWords[_searchAllIdx];
        _poolLoaded = true;
        _searchStage = 1;
        _searchMore = 0;
        _searchAt = DateTime.Now;
        Log($"SEARCH-ALL {_searchAllIdx + 1}/{SearchWords.Length} 搜「{kw}」");
        SetStatus($"全局搜索 {_searchAllIdx + 1}/{SearchWords.Length}「{kw}」· 池 {_pool.Count} 门");
        Navigate(CourseCenterUrl());
    }

    /// 关键词搜完后：把课程中心 43 页全部翻一遍，用列表里的 isCompleted 把“已学”核对准确
    /// （搜索页没有已学标签，只能靠这一步）
    private void StartSearchAllList()
    {
        _searchAllPhase = 2;
        _searchAllListMode = true;
        _poolReloadRequested = true;
        _poolEmptyAt = DateTime.MinValue;
        _listStartAt = DateTime.MinValue;
        SavePool();
        Log($"SEARCH-ALL-LIST 关键词搜完，翻课程中心全部页核对已学（池 {_pool.Count} 门）");
        SetStatus("全局搜索：关键词搜完，正在翻课程中心全部页核对已学…");
    }

    private void EndSearchAll()
    {
        _searchAllMode = false;
        _searchAllListMode = false;
        _searchAllPhase = 0;
        _searchStage = 0;
        _searchAt = DateTime.MinValue;
        _poolLoaded = false;
        _poolAt = DateTime.MinValue;
        SavePool();
        Log($"SEARCH-ALL-DONE 全局搜索完成，池 {_pool.Count} 门（未学 {UnlearnedCount}）已存档");
        SetStatus($"全局搜索完成 · 课程池 {_pool.Count} 门（未学 {UnlearnedCount}）已存档 · 点「自动切换：开」继续学");
        Navigate(CourseCenterUrl());
    }

    private void OpenNextCourse()
    {
        lock (_poolLock)
        {
            var cands = _pool.Where(c => !c.Done && !c.Skipped
                        && !IsBlack(c.Id)
                        && !_badTypes.Contains(c.WareType)
                        && c.Minutes > 0
                        && (DateTime.Now - c.AttemptAt).TotalMinutes > 2
                        && (!c.NoPts || (DateTime.Now - c.AttemptAt).TotalMinutes > 10)).ToList();

            if (cands.Count == 0)
            {
                // 分清两种“没课”：全都刚试过（等两分钟就行）vs 剩下的全被拉黑/不合适（重抓也没用）
                var allOk = _pool.Where(c => !c.Done && !c.Skipped
                            && !IsBlack(c.Id) && !_badTypes.Contains(c.WareType) && c.Minutes > 0).ToList();
                if (allOk.Count > 0)
                {
                    SetStatus(Head() + $" · 剩下的 {allOk.Count} 门刚试过，等冷却");
                    return;
                }

                // 池子翻到底也没课了：先扫首页栏目（每周上新等），再换关键词搜，最后才冷却
                if (!_colDone)
                {
                    StartColumnScan();
                    return;
                }
                if (_searchIdx + 1 < SearchWords.Length)
                {
                    _searchIdx++;
                    StartSearchExpand();
                    return;
                }
                _searchIdx = -1;
                _poolLoaded = true;
                _poolEmptyAt = DateTime.Now;
                Log($"POOL-EMPTY 池{_pool.Count} 门里没有可用课（拉黑/类型不合适/时长为0），搜索关键词也已轮完");
                SetStatus($"池里 {_pool.Count} 门课都不给积分或不合适 · 30 分钟后重抓 / 也可手动搜课");
                return;
            }

            var remaining = RemainingPoints;
            var preferShort = Environment.GetEnvironmentVariable("NEIQIN_PREFER_SHORT") == "1";
            // 正常课优先，被标过“不涨分”的只在没有别的课时才回头学
            var fresh = cands.Where(c => !c.NoPts).ToList();
            var use = fresh.Count > 0 ? fresh : cands;
            var pick = preferShort
                ? (use.Where(c => c.Minutes <= remaining + 5).OrderBy(c => c.Minutes).FirstOrDefault()
                   ?? use.OrderBy(c => c.Minutes).First())
                : (use.Where(c => c.Minutes <= remaining + 5).OrderByDescending(c => c.Minutes).FirstOrDefault()
                   ?? use.OrderBy(c => c.Minutes).First());
            pick.AttemptAt = DateTime.Now;
            _active = pick;
            _activeAt = DateTime.Now;
            _openAt = DateTime.Now;
            _activeSawDetail = false;
            _leftTicks = 0;
            _spdStage = 0;
            _spdTry = 0;
            _spdBlocked = false;
            _endedAt = DateTime.MinValue;
            _noPlayerTicks = 0;
            _centerClicked = false;
            _mixedAt = DateTime.MinValue;
            _centerAt = DateTime.MinValue;
            _fspdTry = 0;
            _frameSpd = "";
            _mixNextSec = "";
            _imgMode = false;
            _imgAt = DateTime.MinValue;
            _imgFlips = 0;
            _imgToEnd = false;
            _imgRateStage = 0;
            _imgFlipAt = DateTime.MinValue;
            Rate = 1.0;
            _coursePtsBase = -1;
            _coursePtsAt = DateTime.Now;
            Log($"OPEN {pick.Id} 《{pick.Name}》 {pick.Minutes:0.#}min type{pick.WareType} 今日 {TodayPoints:0.#}/{DailyTargetPoints:0} 积分");
            Navigate(DetailUrl(pick.Id));
            SetStatus(Head() + $" · 打开《{pick.Name}》");
        }
    }

    private sealed record Section(string Name, bool Done, bool Sel, int X, int Y);

    // ================= 跨域 iframe（Scorm/混合课件）监控 =================
    private void HookFrames()
    {
        var core = Web.CoreWebView2;
        if (core is null || _frameHooked) return;
        _frameHooked = true;
        core.FrameCreated += (s, e) =>
        {
            try
            {
                _frames.Add(e.Frame);
                Log($"FRAME 新增 {_frames.Count} 个");
            }
            catch { }
        };
        // 页面一换旧 frame 就作废了，不清理只会每轮刷 FRAME-ERR
        core.NavigationCompleted += (s, e) => { try { _frames.Clear(); _frameSpd = ""; } catch { } };
        core.SourceChanged += (s, e) =>
        {
            try { if (e.IsNewDocument) { _frames.Clear(); _frameSpd = ""; } } catch { }
        };
    }

    private sealed record FVid(double T, double Dur, bool Paused, bool Ended, int Ready, string SpdTxt, int SpdX, int SpdY, CoreWebView2Frame Frame);

    private async Task<FVid?> ProbeFrameAsync()
    {
        List<CoreWebView2Frame>? dead = null;
        foreach (var f in _frames.ToArray())
        {
            try
            {
                var raw = await f.ExecuteScriptAsync(FrameVidJs);
                var s = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (_frameDbgAt == DateTime.MinValue || (DateTime.Now - _frameDbgAt).TotalSeconds > 30)
                {
                    _frameDbgAt = DateTime.Now;
                    Log("FRAME-RAW " + Trim(s, 80));
                }
                if (s.Length < 8) continue;
                using var doc = JsonDocument.Parse(s);
                var el = doc.RootElement;
                var n = el.TryGetProperty("n", out var nn) && nn.ValueKind == JsonValueKind.Number ? nn.GetInt32() : 0;
                if (n == 0) continue;
                var dur = el.TryGetProperty("dur", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                var ready = el.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : 0;
                if (dur < 1 && ready == 0) continue;
                var t = el.TryGetProperty("t", out var tt) && tt.ValueKind == JsonValueKind.Number ? tt.GetDouble() : 0;
                var paused = el.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.True;
                var ended = el.TryGetProperty("e", out var en) && en.ValueKind == JsonValueKind.True;
                var spTxt = ""; var spX = 0; var spY = 0;
                if (el.TryGetProperty("sp", out var sp) && sp.ValueKind == JsonValueKind.Object)
                {
                    spTxt = sp.TryGetProperty("s", out var ss) ? ss.GetString() ?? "" : "";
                    spX = sp.TryGetProperty("x", out var sx) && sx.ValueKind == JsonValueKind.Number ? sx.GetInt32() : 0;
                    spY = sp.TryGetProperty("y", out var sy) && sy.ValueKind == JsonValueKind.Number ? sy.GetInt32() : 0;
                }
                return new FVid(t, dur, paused, ended, ready, spTxt, spX, spY, f);
            }
            catch (Exception ex)
            {
                (dead ??= new()).Add(f);
                if (_frameErrAt == DateTime.MinValue || (DateTime.Now - _frameErrAt).TotalSeconds > 60)
                {
                    _frameErrAt = DateTime.Now;
                    Log("FRAME-DEAD " + Trim(ex.Message, 60) + "（作废的 frame 已丢弃）");
                }
            }
        }
        if (dead is not null) foreach (var d in dead) _frames.Remove(d);
        return null;
    }

    /// <summary>iframe 在页面里的位置：跨域 frame 内部的坐标要加上这个偏移才能点。</summary>
    private async Task<(int X, int Y, int W, int H)> BigIframeRectAsync()
    {
        try
        {
            var raw = await Web.CoreWebView2!.ExecuteScriptAsync(BigIframeJs);
            var s = JsonSerializer.Deserialize<string>(raw) ?? "none";
            if (!s.StartsWith("{")) return (0, 0, 0, 0);
            using var doc = JsonDocument.Parse(s);
            return (doc.RootElement.GetProperty("x").GetInt32(), doc.RootElement.GetProperty("y").GetInt32(),
                    doc.RootElement.GetProperty("w").GetInt32(), doc.RootElement.GetProperty("h").GetInt32());
        }
        catch { return (0, 0, 0, 0); }
    }

    private const string BigIframeJs = """
        (function () {
          let b = null, a = 0;
          document.querySelectorAll('iframe').forEach(f => {
            const r = f.getBoundingClientRect();
            const ar = r.width * r.height;
            if (ar > a) { a = ar; b = r; }
          });
          return b ? JSON.stringify({ x: Math.round(b.x), y: Math.round(b.y), w: Math.round(b.width), h: Math.round(b.height) }) : 'none';
        })()
        """;

    private const string FrameVidJs = """
        (function () {
          const vs = Array.from(document.querySelectorAll('video,audio'));
          if (!vs.length) return JSON.stringify({ n: 0 });
          let v = vs[0];
          vs.forEach(x => { if ((x.duration || 0) > (v.duration || 0)) v = x; });
          let sp = null;
          Array.from(document.querySelectorAll('div,span,a,button,li')).forEach(e => {
            if (sp) return;
            const s = (e.innerText || '').replace(/\s+/g, '').trim();
            if (!/^\d+(\.\d+)?x$/i.test(s)) return;
            const r = e.getBoundingClientRect();
            if (r.width < 8 || r.height < 8) return;
            sp = { s: s, x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          });
          return JSON.stringify({
            n: vs.length,
            t: Number((v.currentTime || 0).toFixed(1)),
            dur: (isFinite(v.duration) ? Number(v.duration.toFixed(1)) : 0),
            p: v.paused, e: v.ended, r: v.readyState, sp: sp,
            rate: v.playbackRate
          });
        })()
        """;

    private const string FramePlayJs = """
        (function () {
          const vs = Array.from(document.querySelectorAll('video,audio'));
          if (!vs.length) return 'none';
          let v = vs[0];
          vs.forEach(x => { if ((x.duration || 0) > (v.duration || 0)) v = x; });
          try { v.muted = true; v.volume = 0; } catch (e) {}
          if (v.paused && !v.ended) { try { v.play().catch(() => {}); } catch (e) {} }
          return 'ok ' + v.currentTime.toFixed(0) + '/' + (v.duration || 0).toFixed(0) + ' ' + v.playbackRate + 'x';
        })()
        """;


    private async Task DriveCourse(JsonElement root, int vh)
    {
        var title = root.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";
        var courseName = title.Split('-')[0].Trim();

        await DismissBlockersAsync();
        if (await TrySubmitRatingAsync())
        {
            SetStatus(Head() + " · 已提交课程评分，等待平台记录");
            return;
        }
        await TrySetSpeedAsync();

        var sections = new List<Section>();
        if (root.TryGetProperty("sections", out var secs))
        {
            for (var i = 0; i < secs.GetArrayLength(); i++)
            {
                var s = secs[i];
                sections.Add(new Section(
                    s.GetProperty("name").GetString() ?? "",
                    s.GetProperty("done").GetBoolean(),
                    s.TryGetProperty("sel", out var se) && se.ValueKind == JsonValueKind.True,
                    s.GetProperty("x").GetInt32(),
                    s.GetProperty("y").GetInt32()));
            }
        }
        _sections = sections;

        var hasPlayer = false; var cur = 0d; var dur = 0d; var paused = false; var ended = false; var ready = 0;
        var ifrN = 0; var ifrVid = 0; var ifrSrc = "";
        if (root.TryGetProperty("ifr", out var ifr) && ifr.ValueKind == JsonValueKind.Object)
        {
            ifrN = ifr.TryGetProperty("n", out var a1) && a1.ValueKind == JsonValueKind.Number ? a1.GetInt32() : 0;
            ifrVid = ifr.TryGetProperty("vid", out var a2) && a2.ValueKind == JsonValueKind.Number ? a2.GetInt32() : 0;
            ifrSrc = ifr.TryGetProperty("src", out var a3) ? a3.GetString() ?? "" : "";
        }
        if (root.TryGetProperty("player", out var pv) && pv.ValueKind == JsonValueKind.Object)
        {
            hasPlayer = true;
            ready = pv.TryGetProperty("ready", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetInt32() : 0;
            paused = pv.TryGetProperty("paused", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            ended = pv.TryGetProperty("ended", out var en) && en.ValueKind == JsonValueKind.True;
            cur = pv.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetDouble() : 0;
            dur = pv.TryGetProperty("dur", out var dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDouble() : 0;
        }

        // 混合类/Scorm：真播放器在跨域 iframe 里，主页面读不到进度，改在 frame 里读
        FVid? fv = null;
        if (ready == 0 && ifrN > 0 && _noPlayerTicks >= 1)
        {
            fv = await ProbeFrameAsync();
            if (fv is not null)
            {
                cur = fv.T; dur = fv.Dur; paused = fv.Paused; ended = fv.Ended; ready = fv.Ready;
                if (!string.IsNullOrEmpty(fv.SpdTxt)) _frameSpd = fv.SpdTxt;
                Log($"FRAME-PROG {Fmt(fv.T)}/{Fmt(fv.Dur)} 暂停={fv.Paused} 结束={fv.Ended} 倍速={fv.SpdTxt}");
            }
        }

        // 平台有时把播放器停在最后一帧（ended=false、paused=true），补一个“已到结尾”的判定
        if (!ended && dur > 1 && cur >= dur - 1.5) ended = true;

        if ((DateTime.Now - _dbgAt).TotalSeconds > 15)
        {
            _dbgAt = DateTime.Now;
            Log($"DBG 小节{sections.Count} 播放器{(hasPlayer ? "有" : "无")} ready={ready} {cur:0}/{dur:0} 暂停={paused} 结束={ended} ifr={ifrN}/{ifrVid} {Trim(courseName, 12)}");
        }

        // URL 类课件（目录每章挂着“URL”徽标，封面 + 「立即学习」）：点开链接平台就记“已学”，
        // 没有视频也没有翻页，必须排在图文逻辑前面认领，否则会两套逻辑来回抢
        if (ready == 0 && fv is null && ifrVid == 0 && await UrlDocStepAsync(courseName)) return;

        // 图文/混合课件（封面 + “立即学习”，进去是十几张图要一张张翻，最后弹“求评价”）：
        // 没有视频播放器也要能学，走专门的翻页逻辑
        if (ready == 0 && fv is null && ifrVid == 0)
        {
            var (ip, inFrame) = await ProbeImageDocAsync();
            _imgInFrame = inFrame;
            if (ip is not null && (ip.Learn == 1 || ip.HasNext || ip.Total > 1 || ip.Rating == 1))
            {
                if (!_imgMode)
                {
                    _imgMode = true;
                    Log($"IMG-DOC 《{Trim(courseName, 16)}》 识别为图文课件（第 {ip.Idx}/{ip.Total} 页，下一页 {(ip.HasNext ? "有" : "无")}）");
                }
                await ImageDocStepAsync(courseName);
                return;
            }
        }

        // 混合类/嵌入式播放器：<video> 已在页面上但还没加载（ready=0，封面中间一个大播放按钮），要先点一下画面才开始
        if (hasPlayer && ready == 0)
        {
            await StartEmbeddedAsync(courseName, "ready=0");
            return;
        }

        // 超时保护：一门课最多给 时长/倍速 + 5 分钟
        var budget = (_active?.Minutes ?? 30) * 60 / Math.Max(1, Rate) + 300;
        if (_active is not null && (DateTime.Now - _activeAt).TotalSeconds > budget)
        {
            SkipCurrent("超时");
            return;
        }

        var nextSec = sections.FirstOrDefault(s => !s.Done);
        var allDone = sections.Count > 0 && nextSec is null;

        if (allDone) { FinishCourse(courseName); return; }

        // 播放器：保持播放 + 倍速 + 静音
        if (hasPlayer && ready > 0)
        {
            if (fv is not null)
            {
                try { await fv.Frame.ExecuteScriptAsync(FramePlayJs); } catch { }
                if (!string.IsNullOrEmpty(fv.SpdTxt) && !fv.SpdTxt.StartsWith("2") && _fspdTry < 5 && Throttle("fspd|" + courseName, 6))
                {
                    _fspdTry++;
                    var (ox, oy, _, _) = await BigIframeRectAsync();
                    Log($"SPD-FRAME 点课件倍速 {fv.SpdTxt} -> {ox + fv.SpdX},{oy + fv.SpdY}");
                    await ClickAt(ox + fv.SpdX, oy + fv.SpdY);
                }
            }
            else SyncRate(await RunJsText(PlayJs));
            if (ended)
            {
                if (_endedAt == DateTime.MinValue) _endedAt = DateTime.Now;
                SetStatus(Head() + $" · 《{Trim(courseName, 16)}》本节播完 {Fmt(cur)}/{Fmt(dur)}");
                if ((DateTime.Now - _endedAt).TotalSeconds < 8) return;

                var selIdx = sections.FindIndex(s => s.Sel);
                var nextIdx = selIdx >= 0 ? selIdx + 1 : sections.FindIndex(s => !s.Done);
                if (nextIdx < 0 || nextIdx >= sections.Count)
                {
                    // 播完后平台常会弹“评分”，评分不提交课程不算完成，所以在这里多等一会儿
                    var rated = (DateTime.Now - _ratedAt).TotalSeconds < 40;
                    var wait = rated ? 10 : 45;
                    if ((DateTime.Now - _endedAt).TotalSeconds > wait) { FinishCourse(courseName); return; }
                    SetStatus(Head() + (rated ? " · 已评分，等待平台标记" : " · 最后一节已播完，等待平台标记/评分"));
                    return;
                }
                var ns = sections[nextIdx];
                if (ns.Y < 80 || ns.Y > vh - 10) { await ScrollSection(nextIdx); return; }
                if (Throttle("next|" + ns.Name, 8))
                {
                    Log($"CLICK-NEXT {ns.Name} @{ns.X},{ns.Y}");
                    await ClickAt(ns.X, ns.Y);
                }
                return;
            }

            SetStatus(Head() + $" · 《{Trim(courseName, 16)}》 {Fmt(cur)}/{Fmt(dur)} {Rate:0.#}×");
            // 播着的时候偶尔挪一下鼠标，别一直僵在同一个点
            if (Throttle("human|" + courseName, Rnd(40, 100)))
            {
                await HumanIdleAsync(vh);
                return;
            }
            if ((DateTime.Now - _progLogAt).TotalSeconds > 60)
            {
                _progLogAt = DateTime.Now;
                var pctTxt = dur > 0 ? (cur / dur * 100).ToString("0") + "%" : "-";
                Log($"PLAY 《{Trim(courseName, 20)}》 {Fmt(cur)}/{Fmt(dur)} {pctTxt} 小节 {sections.Count(s => s.Done)}/{sections.Count} 节 今日 {TodayPoints:0.#}/{DailyTargetPoints:0} 积分");
            }
            _endedAt = DateTime.MinValue;
            _noPlayerTicks = 0;
            _centerClicked = false;
            return;
        }

        // 认不出小节（Scorm 第三方课件）：先看看是不是内嵌了第三方播放页（混合类），能点开就点
        if (sections.Count == 0)
        {
            if (ifrN > 0 && ifrN < 30)
            {
                await StartEmbeddedAsync(courseName, $"iframe×{ifrN} {ifrSrc}");
                return;
            }

            _noPlayerTicks++;
            if (_noPlayerTicks <= 6) await RunJs(ScormStartJs);
            if (_noPlayerTicks > 6) { SkipCurrent("Scorm/图文课无视频播放器"); return; }
            SetStatus(Head() + $" · 正在尝试打开《{Trim(courseName, 16)}》");
            return;
        }

        // 有小节但没播放器（混合/图文）：点开小节；混合类多是第三方 H5，要在画面中间点一下才开始播
        if (nextSec is null) return;
        var idx = sections.IndexOf(nextSec);
        if (nextSec.Y < 80 || nextSec.Y > vh - 10) { await ScrollSection(idx); return; }

        _noPlayerTicks++;
        if (_noPlayerTicks > 9) { SkipCurrent("小节无视频播放器"); return; }
        if (_noPlayerTicks >= 3 && Throttle("ctr|" + nextSec.Name, 5) && !_centerClicked)
        {
            _centerClicked = true;
            Log("MIXED 点击画面中间尝试开始播放");
            await ClickContentCenterAsync();
            return;
        }
        if (Throttle("open|" + nextSec.Name, 6))
        {
            Log($"OPEN-SECTION {nextSec.Name} @{nextSec.X},{nextSec.Y}");
            await ClickAt(nextSec.X, nextSec.Y);
        }
    }

    /// <summary>
    /// 混合类/Scorm 课件：真正的播放器是内嵌的第三方 H5（iframe 里连 video 元素都没有），读不到进度，
    /// 只能滚“点立即学习 → 点画面开始播”，然后按课程标称时长计时，到点回列表核对平台是否记成已学。
    /// </summary>
    private void ResetMixedState()
    {
        _mixMoving = false;
        _mixSame = 0;
        _mixHash = "";
        _mixShotAt = DateTime.MinValue;
        _mixTry = 0;
        _mixTryAt = DateTime.MinValue;
        _mixHasVid = false;
        _mixNoVid = 0;
    }

    private async Task StartEmbeddedAsync(string courseName, string tag)
    {
        if (_mixedAt == DateTime.MinValue) { _mixedAt = DateTime.Now; ResetMixedState(); }
        _noPlayerTicks++;

        // 入口页有“立即学习/开始学习”就先点进去（只在最开始几次尝试，避免反复重开课件）
        if (_noPlayerTicks <= 3 && Throttle("scorm|" + courseName, 8))
        {
            var btn = await RunJsText(ScormStartJs);
            if (btn.Contains("clicked"))
            {
                Log("MIXED 已点“立即学习”进入课件");
                return;
            }
        }

        var elapsed = (DateTime.Now - _mixedAt).TotalSeconds;

        // 第一步：点画面中间启动
        if (!_centerClicked && elapsed < 30)
        {
            _centerClicked = true;
            Log($"MIXED {tag} 点击画面中间启动");
            await ClickContentCenterAsync();
            return;
        }

        // 判活：先看 iframe 里的 video 有没有在走，读不到就每 25 秒截一张图比像素
        if (!_mixMoving)
        {
            var fv = await ProbeFrameAsync();
            if (fv is not null)
            {
                _mixNoVid = 0;
                if (fv.T > 0.5 || !fv.Paused || fv.Ended) _mixMoving = true;
                else _mixHasVid = true;   // 有播放器但没播，属于“该播没播”
            }
            else if (++_mixNoVid >= 5) _mixHasVid = false;   // 一直没有播放器：图文/文档课
        }
        if (!_mixMoving && (DateTime.Now - _mixShotAt).TotalSeconds >= 25)
        {
            _mixShotAt = DateTime.Now;
            var h = await ShotHashAsync();
            if (h.Length > 0)
            {
                if (_mixHash.Length > 0 && h != _mixHash) { _mixMoving = true; _mixSame = 0; }
                else if (_mixHash.Length > 0) _mixSame++;
                _mixHash = h;
                if (_mixMoving) Log("MIXED 画面已在动，确认开始播放");
            }
        }

        if (_mixMoving)
        {
            var nominal = _active?.Minutes ?? 0;
            SetStatus(Head() + $" · 《{Trim(courseName, 16)}》第三方课件播放中 · 计时 {MixedElapsedMin:0}/{(nominal > 0 ? nominal : 80):0} 分");

            // 播完必须能自己收尾：① 课件出现“重播/重新播放” ② 计时到标称时长（标称未知时给 95 分钟硬上限）
            var ended = await IsReplayShownAsync();
            if (ended || (nominal > 0 && MixedElapsedMin >= nominal + 3) || MixedElapsedMin >= 95)
            {
                await FinishMixedAsync(courseName, ended ? "出现重播按钮" : "计时到标称时长");
                return;
            }
            return;
        }

        // 图文/文档课件本来就没有播放器：按停留时长记，跟以前一致
        if (!_mixHasVid && _mixNoVid >= 5)
        {
            SetStatus(Head() + $" · 《{Trim(courseName, 16)}》图文课件阅读中 · 计时 {MixedElapsedMin:0}/{(_active?.Minutes ?? 30):0} 分");
            if (MixedElapsedMin >= (_active?.Minutes ?? 30) + 3) FinishCourse(courseName);
            return;
        }

        // 还没动：按阶梯补救（左下播放键 → 空格 → 再点中间），20 秒一次，最多 6 次
        if (elapsed > 45 && _mixTry < 6 && (DateTime.Now - _mixTryAt).TotalSeconds >= 20)
        {
            _mixTryAt = DateTime.Now;
            _mixTry++;
            if (_mixTry % 3 == 1)
            {
                var rect = await BigIframeRectAsync();
                if (rect.W > 80)
                {
                    var x = rect.X + Math.Max(40, rect.W / 12);
                    var y = rect.Y + rect.H - Math.Max(24, rect.H / 10);
                    Log($"MIXED-RETRY{_mixTry} 点课件左下播放键 {x},{y}");
                    await ClickAt(x, y);
                }
                else
                {
                    Log($"MIXED-RETRY{_mixTry} 再点画面中间");
                    await ClickContentCenterAsync();
                }
            }
            else if (_mixTry % 3 == 2)
            {
                Log($"MIXED-RETRY{_mixTry} 发送空格键");
                await PressSpaceAsync();
            }
            else
            {
                Log($"MIXED-RETRY{_mixTry} 再点画面中间");
                await ClickContentCenterAsync();
            }
            SetStatus(Head() + $" · 《{Trim(courseName, 16)}》课件没动，第 {_mixTry} 次尝试启动");
            return;
        }

        // 折腾两分半还是不动：跳过，绝不按标称时长白记学时（跳过前再确认一次真的没在播）
        if (elapsed > 150 && _mixSame >= 3 && _mixHasVid)
        {
            var again = await ProbeFrameAsync();
            if (again is not null && (again.T > 0.5 || !again.Paused)) { _mixMoving = true; return; }
            Log($"MIXED-STUCK 《{courseName}》 画面 75 秒没变化，跳过且不记学时");
            SkipCurrent("第三方课件点不播");
            return;
        }

        SetStatus(Head() + $" · 《{Trim(courseName, 16)}》第三方课件加载中 · 计时 {MixedElapsedMin:0}/{(_active?.Minutes ?? 30):0} 分");
    }

    /// <summary>混合课播完了：能切下一小节就切，切过还不算完就收尾回列表。</summary>
    private async Task FinishMixedAsync(string courseName, string why)
    {
        var next = _sections.FirstOrDefault(s => !s.Done);
        if (next is not null && next.Name != _mixNextSec && Throttle("mixnext|" + next.Name, 20))
        {
            _mixNextSec = next.Name;
            Log($"MIXED-DONE 《{Trim(courseName, 16)}》{why}，切下一小节 {next.Name} @{next.X},{next.Y}");
            await ClickAt(next.X, next.Y);
            ResetMixedState();
            _mixNextSec = next.Name;
            _mixedAt = DateTime.Now;
            _centerClicked = false;
            _noPlayerTicks = 0;
            return;
        }
        Log($"MIXED-DONE 《{Trim(courseName, 16)}》{why}，收尾回列表");
        FinishCourse(courseName);
    }

    // ================= 图文 / 混合课件（逐页翻 + 求评价） =================

    private sealed record ImgProbe(int Rating, int Learn, int LearnX, int LearnY, int Idx, int Total, int NX, int NY, bool HasNext, bool Big, bool Vid);

    private const string ImgProbeJs = """
        (function () {
          const t = e => ((e.innerText || e.textContent || '') + '').replace(/\s+/g, '');
          const vis = e => !!e && e.offsetParent !== null && e.getBoundingClientRect().width > 0;
          const all = Array.from(document.querySelectorAll('div,span,p,em,i,button,a,li'));

          const has = s => all.some(e => vis(e) && t(e) === s);
          const rating = (has('求评价') || (has('提交') && has('值') && has('赞'))) ? 1 : 0;

          let learn = null;
          for (const e of all) {
            if (!vis(e)) continue;
            if (/^(立即学习|开始学习|继续学习|进入学习)$/.test(t(e))) {
              const r = e.getBoundingClientRect();
              if (r.width > 60 && r.height > 20) { learn = [Math.round(r.x + r.width / 2), Math.round(r.y + r.height / 2)]; break; }
            }
          }

          let idx = 0, total = 0;
          for (const e of all) {
            const s = t(e);
            if (!s || s.length > 12) continue;
            const m = s.match(/^(\d{1,3})\s*\/\s*(\d{1,3})$/);
            if (m && +m[2] > 1) { idx = +m[1]; total = +m[2]; break; }
          }

          let next = null;
          const cands = all.filter(e => {
            if (!vis(e)) return false;
            const s = t(e);
            if (!s || s.length > 6) return false;
            if (!/^(下一页|下一张|下页|下一节|›|»|→|>|&gt;)$/.test(s)) return false;
            const r = e.getBoundingClientRect();
            return r.width >= 8 && r.width <= 200 && r.height >= 8 && r.height <= 200;
          });
          if (cands.length) {
            const r = cands[cands.length - 1].getBoundingClientRect();
            next = [Math.round(r.x + r.width / 2), Math.round(r.y + r.height / 2)];
          }

          let big = 0, vid = 0;
          for (const e of document.querySelectorAll('img,canvas')) {
            const r = e.getBoundingClientRect();
            if (e.offsetParent !== null && r.width > 380 && r.height > 250) { big = 1; break; }
          }
          for (const v of document.querySelectorAll('video')) {
            const r = v.getBoundingClientRect();
            if (r.width > 200 && r.height > 120) { vid = 1; break; }
          }

          return JSON.stringify({
            rating: rating,
            learn: learn ? 1 : 0,
            lx: learn ? learn[0] : 0,
            ly: learn ? learn[1] : 0,
            idx: idx, total: total,
            next: !!next,
            nx: next ? next[0] : 0,
            ny: next ? next[1] : 0,
            big: big, vid: vid
          });
        })()
        """;

    private const string ImgRatePickJs = """
        (function () {
          const t = e => ((e.innerText || e.textContent || '') + '').replace(/\s+/g, '');
          const vis = e => !!e && e.offsetParent !== null;
          const pick = txt => {
            const el = Array.from(document.querySelectorAll('div,span,li,button,a,p,i')).find(e => vis(e) && t(e) === txt);
            if (!el) return 0;
            el.click();
            return 1;
          };
          let n = 0;
          n += pick('值');
          n += pick('赞');
          return 'pick' + n;
        })()
        """;

    private const string ImgRateSubmitJs = """
        (function () {
          const t = e => ((e.innerText || e.textContent || '') + '').replace(/\s+/g, '');
          const vis = e => !!e && e.offsetParent !== null;
          const btn = Array.from(document.querySelectorAll('button,a,div,span')).find(e => {
            if (!vis(e)) return false;
            const s = t(e);
            if (!/^(提交|提交评价|提交评分|确定)$/.test(s)) return false;
            const r = e.getBoundingClientRect();
            return r.width > 60 && r.height > 20;
          });
          if (!btn) return 'none';
          btn.click();
          return 'submit';
        })()
        """;

    private ImgProbe? ParseImgProbe(string raw)
    {
        var s = JsonSerializer.Deserialize<string>(raw) ?? "";
        if (s.Length < 5) return null;
        try
        {
            using var doc = JsonDocument.Parse(s);
            var r = doc.RootElement;
            return new ImgProbe(
                r.GetProperty("rating").GetInt32(),
                r.GetProperty("learn").GetInt32(),
                r.GetProperty("lx").GetInt32(),
                r.GetProperty("ly").GetInt32(),
                r.GetProperty("idx").GetInt32(),
                r.GetProperty("total").GetInt32(),
                r.GetProperty("nx").GetInt32(),
                r.GetProperty("ny").GetInt32(),
                r.GetProperty("next").GetBoolean(),
                r.GetProperty("big").GetInt32() == 1,
                r.GetProperty("vid").GetInt32() == 1);
        }
        catch { return null; }
    }

    // ---------------- URL 类课件 ----------------
    // 目录里每章前面是“URL”徽标，中间是封面 + 红色「立即学习」。点一下就会开外链（12371.cn 之类），
    // 平台当场把这一章记成“已学”，不看时长也不用评价。所以按章节挨个点过去就学完了。
    private bool _urlMode;
    private int _urlIdx = -1;
    private int _urlPhase;              // 0 选章节 / 1 点立即学习 / 2 核对
    private int _urlTries;
    private DateTime _urlAt = DateTime.MinValue;
    private DateTime _urlProbeAt = DateTime.MinValue;
    private UrlProbe? _urlCache;
    private readonly HashSet<int> _urlSkip = new();

    // 章节点完 ≠ 学分拿到手：平台加学分看的是“学习中”状态，不是时长。
    // 所以点完后留在原地观察当月积分：涨就继续等，连续 UrlWatchIdleMinutes 分钟不涨就算给满了。
    private bool _urlWatch;
    private DateTime _urlWatchAt = DateTime.MinValue;
    private DateTime _urlWatchChkAt = DateTime.MinValue;
    private DateTime _urlWatchMoveAt = DateTime.MinValue;
    private double _urlWatchBase = -1;

    /// <summary>URL 课观察积分的最长分钟数（课程标称时长和这个值取小的），防止一门课吃掉一整晚。</summary>
    private const double UrlWatchMaxMinutes = 30;
    /// <summary>URL 课连续这么多分钟不涨分，判定这门课的学分给满了，换下一门。</summary>
    private const double UrlWatchIdleMinutes = 2;

    private sealed record UrlProbe(List<string> Titles, List<bool> Done, int Learn);

    private const string UrlProbeJs = """
        (function () {
          try {
            var body = document.body ? (document.body.innerText || '') : '';
            if (body.indexOf('目录') < 0) return JSON.stringify({ n: 0 });
            var cand = Array.prototype.slice.call(document.querySelectorAll('span,div,em,i'));
            var marks = cand.filter(function (e) {
              return e.offsetParent !== null && (e.innerText || e.textContent || '').trim() === 'URL';
            });
            if (marks.length === 0) return JSON.stringify({ n: 0 });
            var titles = [], done = [];
            marks.forEach(function (m) {
              var row = m.parentElement || m;
              var s = ((row.innerText || row.textContent || '') + '').replace(/\s+/g, ' ').trim();
              var title = s.replace(/^URL\s*/, '').replace(/\s*已学\s*$/, '').trim();
              if (!title && row.parentElement) {
                var row2 = row.parentElement;
                var s2 = ((row2.innerText || row2.textContent || '') + '').replace(/\s+/g, ' ').trim();
                title = s2.replace(/^URL\s*/, '').replace(/\s*已学\s*$/, '').trim();
                s = s2;
              }
              if (!title || title.length > 80) return;
              titles.push(title);
              done.push(/已学/.test(s) ? 1 : 0);
            });
            var learn = cand.some(function (e) {
              return e.offsetParent !== null && (e.innerText || '').trim() === '立即学习';
            }) ? 1 : 0;
            return JSON.stringify({ n: titles.length, titles: titles, done: done, learn: learn });
          } catch (e) { return JSON.stringify({ n: 0 }); }
        })()
        """;

    private UrlProbe? ParseUrlProbe(string raw)
    {
        var s = JsonSerializer.Deserialize<string>(raw) ?? "";
        if (s.Length < 5) return null;
        try
        {
            using var doc = JsonDocument.Parse(s);
            var r = doc.RootElement;
            var n = r.TryGetProperty("n", out var nn) ? nn.GetInt32() : 0;
            if (n <= 0) return null;
            var titles = new List<string>();
            var done = new List<bool>();
            if (r.TryGetProperty("titles", out var ts) && ts.ValueKind == JsonValueKind.Array)
                foreach (var t in ts.EnumerateArray()) titles.Add(t.GetString() ?? "");
            if (r.TryGetProperty("done", out var ds) && ds.ValueKind == JsonValueKind.Array)
                foreach (var d in ds.EnumerateArray()) done.Add(d.GetInt32() == 1);
            if (titles.Count == 0 || titles.Count != done.Count) return null;
            var learn = r.TryGetProperty("learn", out var l) ? l.GetInt32() : 0;
            return new UrlProbe(titles, done, learn);
        }
        catch { return null; }
    }

    private async Task<UrlProbe?> ProbeUrlDocAsync()
    {
        if (Web.CoreWebView2 is null) return null;
        if (_urlCache is not null && (DateTime.Now - _urlProbeAt).TotalSeconds < 2) return _urlCache;
        _urlProbeAt = DateTime.Now;
        _urlCache = ParseUrlProbe(await RunJsText(UrlProbeJs));
        return _urlCache;
    }

    /// <summary>点目录里第 idx 章（按标题文本定位，点击行本身）。</summary>
    private Task UrlPickJs(string title)
    {
        var lit = JsonSerializer.Serialize(title);
        return RunJs($$"""
            (function () {
              try {
                var t = {{lit}};
                var sp = Array.prototype.slice.call(document.querySelectorAll('span')).filter(function (e) {
                  return (e.textContent || '').trim() === t;
                })[0];
                if (!sp) return 'nospan';
                var row = sp.parentElement && sp.parentElement.parentElement ? sp.parentElement.parentElement : sp.parentElement;
                row.click();
                return 'ok';
              } catch (e) { return 'err'; }
            })()
            """);
    }

    private const string UrlLearnClickJs = """
        (function () {
          try {
            window.__znOpen = window.__znOpen || window.open;
            window.open = function () { return null; };      // 不真开外链窗口，避免满屏弹窗
            var b = Array.prototype.slice.call(document.querySelectorAll('span,button,div')).filter(function (e) {
              return e.offsetParent !== null && (e.innerText || '').trim() === '立即学习';
            })[0];
            if (!b) return 'nobtn';
            (b.closest('button') || b.parentElement || b).click();
            return 'ok';
          } catch (e) { return 'err'; }
        })()
        """;

    private void ResetUrlState()
    {
        _urlMode = false;
        _urlIdx = -1;
        _urlPhase = 0;
        _urlTries = 0;
        _urlAt = DateTime.MinValue;
        _urlCache = null;
        _urlSkip.Clear();
        _urlWatch = false;
        _urlWatchAt = DateTime.MinValue;
        _urlWatchChkAt = DateTime.MinValue;
        _urlWatchMoveAt = DateTime.MinValue;
        _urlWatchBase = -1;
    }

    /// <summary>
    /// URL 课观察期收尾：记本课得分 → 标记 Done（本次运行不再回头挑它，否则列表状态滞后会反复重进观察）
    /// → 不回详情页核对，直接回课程中心换下一门。
    /// </summary>
    private bool UrlWatchFinish(string courseName)
    {
        var c = _active;
        if (c is not null)
        {
            c.PtsGain = _ptsMonth >= 0 && _coursePtsBase >= 0 ? Math.Max(0, Math.Round(_ptsMonth - _coursePtsBase, 1)) : 0;
            c.Done = true;
            c.Skipped = true;
            Credit(c);
            Log($"URL-DONE 《{Trim(courseName, 16)}》 学习结束，本课 +{c.PtsGain:0.#} 分");
            _active = null;
        }
        _verify = null;
        _coursePtsBase = -1;
        ResetUrlState();
        BackToList();
        return true;
    }

    /// <summary>返回 true 表示这一步由 URL 课件逻辑接管（调用方直接 return）。</summary>
    private async Task<bool> UrlDocStepAsync(string courseName)
    {
        var probe = await ProbeUrlDocAsync();
        if (probe is null) return false;

        if (!_urlMode)
        {
            _urlMode = true;
            _urlIdx = -1; _urlPhase = 0; _urlTries = 0;
            Log($"URL-DOC 《{Trim(courseName, 16)}》 链接类课件，{probe.Titles.Count} 章（点开链接即记已学）");
        }

        var pending = -1;
        for (var i = 0; i < probe.Titles.Count; i++)
            if (!probe.Done[i] && !_urlSkip.Contains(i)) { pending = i; break; }

        if (pending < 0)
        {
            var capMin = Math.Min(_active?.Minutes ?? 15, UrlWatchMaxMinutes);
            if (!_urlWatch)
            {
                _urlWatch = true;
                _urlWatchAt = DateTime.Now;
                _urlWatchChkAt = DateTime.Now;
                _urlWatchMoveAt = DateTime.Now;
                _urlWatchBase = _ptsMonth;
                if (_ptsMonth >= 0) _coursePtsBase = _ptsMonth;
                Log($"URL-WATCH 《{Trim(courseName, 16)}》 {probe.Titles.Count} 章点完，留在这里看还给不给分（最长 {capMin:0} 分钟 / 连续 {UrlWatchIdleMinutes:0} 分钟不涨就换课）");
                return true;
            }

            // 读不到积分就没法判断，别死等
            if (_ptsMonth < 0 && (DateTime.Now - _urlWatchAt).TotalMinutes >= 3)
            {
                Log($"URL-WATCH-END 《{Trim(courseName, 16)}》 读不到当月积分，判断不了是否给分，直接换下一门");
                return UrlWatchFinish(courseName);
            }

            if ((DateTime.Now - _urlWatchChkAt).TotalSeconds >= 60)
            {
                _urlWatchChkAt = DateTime.Now;
                if (_ptsMonth >= 0)
                {
                    if (_urlWatchBase < 0) { _urlWatchBase = _ptsMonth; _urlWatchMoveAt = DateTime.Now; }
                    else if (_ptsMonth > _urlWatchBase + 0.001)
                    {
                        Log($"URL-PTS 《{Trim(courseName, 16)}》 观察中已 +{_ptsMonth - _urlWatchBase:0.#} 分（当月 {_ptsMonth:0.#}）");
                        _urlWatchBase = _ptsMonth;
                        _urlWatchMoveAt = DateTime.Now;
                    }
                }
            }

            if ((DateTime.Now - _urlWatchMoveAt).TotalMinutes >= UrlWatchIdleMinutes)
            {
                Log($"URL-WATCH-END 《{Trim(courseName, 16)}》 连续 {UrlWatchIdleMinutes:0} 分钟没涨分，这门课给满了，换下一门");
                return UrlWatchFinish(courseName);
            }

            if ((DateTime.Now - _urlWatchAt).TotalMinutes >= capMin)
            {
                Log($"URL-WATCH-CAP 《{Trim(courseName, 16)}》 已观察 {capMin:0} 分钟（标称 {_active?.Minutes:0.#} 分钟封顶），换下一门");
                return UrlWatchFinish(courseName);
            }
            return true;
        }

        if (_urlIdx != pending) { _urlIdx = pending; _urlPhase = 0; }

        if (_urlPhase == 0)
        {
            await Task.Delay(Rnd(400, 1100));
            await UrlPickJs(probe.Titles[pending]);
            _urlPhase = 1;
            _urlAt = DateTime.Now;
            Log($"URL-PICK 第 {pending + 1}/{probe.Titles.Count} 章《{Trim(probe.Titles[pending], 24)}》");
            return true;
        }

        if (_urlPhase == 1)
        {
            if (probe.Learn != 1)
            {
                if ((DateTime.Now - _urlAt).TotalSeconds > 6) { _urlPhase = 2; _urlAt = DateTime.Now; }
                return true;
            }
            await Task.Delay(Rnd(300, 900));
            var r = JsonSerializer.Deserialize<string>(await RunJsText(UrlLearnClickJs)) ?? "";
            _urlPhase = 2;
            _urlAt = DateTime.Now;
            Log($"URL-OPEN 第 {pending + 1}/{probe.Titles.Count} 章 点「立即学习」{r}");
            return true;
        }

        // 核对：徽标后面出现“已学”就算这一章过
        if (probe.Done[pending])
        {
            Log($"URL-CH-DONE 第 {pending + 1}/{probe.Titles.Count} 章 已学");
            _urlIdx = -1; _urlPhase = 0; _urlTries = 0;
            await Task.Delay(Rnd(1200, 3200));
            return true;
        }
        if ((DateTime.Now - _urlAt).TotalSeconds > 12)
        {
            _urlTries++;
            _urlPhase = 0;
            if (_urlTries >= 3)
            {
                _urlSkip.Add(pending);
                Log($"URL-FAIL 第 {pending + 1}/{probe.Titles.Count} 章 点了三次都没记已学，先跳过");
                _urlIdx = -1; _urlPhase = 0; _urlTries = 0;
            }
        }
        return true;
    }

    /// <summary>返回 (探测结果, 是否来自内嵌 iframe)。iframe 里的坐标要加上 iframe 的位置才是窗口坐标。</summary>
    private async Task<(ImgProbe? P, bool InFrame)> ProbeImageDocAsync()
    {
        if (Web.CoreWebView2 is null) return (null, false);
        if ((DateTime.Now - _imgProbeAt).TotalSeconds < 1) return (null, false);
        _imgProbeAt = DateTime.Now;

        var best = ParseImgProbe(await RunJsText(ImgProbeJs));
        if (best is not null && (best.Rating == 1 || best.HasNext || best.Total > 1 || best.Learn == 1)) return (best, false);

        foreach (var f in _frames.ToArray())
        {
            try
            {
                var p2 = ParseImgProbe(await f.ExecuteScriptAsync(ImgProbeJs));
                if (p2 is not null && (p2.Rating == 1 || p2.HasNext || p2.Total > 1 || p2.Learn == 1 || p2.Vid)) return (p2, true);
            }
            catch { }
        }
        return (best, false);
    }

    /// <summary>主页面和所有 iframe 里都执行一遍（评价弹层常在内嵌页里）。</summary>
    private async Task RunJsAllAsync(string js)
    {
        await RunJs(js);
        foreach (var f in _frames.ToArray())
        {
            try { await f.ExecuteScriptAsync(js); } catch { }
        }
    }

    /// <summary>图文课件在 iframe 里时，frame 给的是相对坐标，要加上 iframe 在窗口里的位置。</summary>
    private async Task ImgClickAsync(int x, int y)
    {
        if (_imgInFrame)
        {
            try
            {
                var (ox, oy, _, _) = await BigIframeRectAsync();
                x += ox; y += oy;
            }
            catch { }
        }
        await ClickAt(x, y);
    }

    private async Task<(int X, int Y)> ContentCenterPointAsync()
    {
        try
        {
            var raw = await RunJsText(ContentCenterJs);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            using var doc = JsonDocument.Parse(inner);
            return (doc.RootElement.GetProperty("x").GetInt32(), doc.RootElement.GetProperty("y").GetInt32());
        }
        catch { return (760, 470); }
    }

    /// <summary>
    /// 图文/混合课件：平台写的是“已学条件：学习时长满 15 分钟 且 翻到最后一页”。
    /// 所以这里按页翻（每页停 12 秒），翻到头后等满 15 分钟，再点“值 + 赞 + 提交”，最后回列表核对。
    /// </summary>
    private async Task ImageDocStepAsync(string courseName)
    {
        if (_imgAt == DateTime.MinValue)
        {
            _imgAt = DateTime.Now;
            _imgFlips = 0;
            _imgToEnd = false;
            _imgRateStage = 0;
            _imgFlipAt = DateTime.Now;
            _imgGap = Rnd(9, 19);
            Log($"IMG-DOC 《{Trim(courseName, 16)}》 开始图文学习（每页停 9~19 秒，满 15 分钟且翻到最后一页算完成）");
        }

        var elapsed = (DateTime.Now - _imgAt).TotalSeconds;
        var (p, inFrame) = await ProbeImageDocAsync();
        _imgInFrame = inFrame;

        // ① 入口页的“立即学习”
        if (p is not null && p.Learn == 1 && elapsed < 90 && Throttle("imglearn|" + courseName, 10))
        {
            Log($"IMG-DOC 点“立即学习”进入课件 @{p.LearnX},{p.LearnY}{(inFrame ? "（iframe 内）" : "")}");
            await ImgClickAsync(p.LearnX, p.LearnY);
            return;
        }

        // ② 结束后的“求评价,求鞭策”：先点“值 / 赞”，2 秒后提交
        if (p is not null && p.Rating == 1)
        {
            if (_imgRateStage == 0)
            {
                _imgRateStage = 1;
                _imgRateAt = DateTime.Now;
                await RunJsAllAsync(ImgRatePickJs);
                Log($"IMG-RATE 《{Trim(courseName, 16)}》 已选“值 + 赞”，准备提交");
                return;
            }
            if ((DateTime.Now - _imgRateAt).TotalSeconds >= 2)
            {
                await RunJsAllAsync(ImgRateSubmitJs);
                Log($"IMG-RATE 《{Trim(courseName, 16)}》 已提交评价，收尾");
                FinishCourse(courseName);
            }
            return;
        }

        // 点了“立即学习”之后如果既没有页码、也没有下一页、也不是评价页，
        // 说明这门其实是带视频的混合课：退出图文模式，交回正常播放逻辑，别乱点画面
        if (elapsed > 25 && (p is null || p.Vid || (p.Learn == 0 && !p.HasNext && p.Total == 0 && p.Rating == 0 && !p.Big)))
        {
            Log($"IMG-DOC 《{Trim(courseName, 16)}》 页面没有翻页控件，交回视频播放逻辑");
            _imgMode = false;
            _imgAt = DateTime.MinValue;
            return;
        }

        // ③ 逐页翻：每 12 秒一页
        if ((DateTime.Now - _imgFlipAt).TotalSeconds >= _imgGap)
        {
            _imgFlipAt = DateTime.Now;
            _imgGap = Rnd(9, 19);
            if (p is not null && p.HasNext)
            {
                _imgFlips++;
                Log($"IMG-FLIP 第 {_imgFlips} 页 → 下一页 @{p.NX},{p.NY}");
                await ImgClickAsync(p.NX, p.NY);
                if (p.Total > 1 && p.Idx >= p.Total) _imgToEnd = true;
            }
            else if (p is not null && (p.Total > 1 || p.Big) && _imgFlips < 80)
            {
                // 有页码但没有“下一页”按钮：点内容区右侧（平台是整页点击翻页）
                var (cx, cy) = await ContentCenterPointAsync();
                _imgFlips++;
                Log($"IMG-FLIP 第 {_imgFlips} 页 → 点画面右侧 @{cx + 260},{cy}");
                await ClickAt(cx + 260, cy);
            }
            else if (p is not null && p.Total > 1 && p.Idx >= p.Total)
            {
                if (!_imgToEnd) { _imgToEnd = true; Log($"IMG-END 已翻到最后一页（{p.Idx}/{p.Total}）"); }
            }

            if (p is not null && p.Total > 1 && p.Idx >= p.Total) { _imgToEnd = true; Log($"IMG-END 已翻到最后一页（{p.Idx}/{p.Total}）"); }
            else if (p is not null && p.Big && p.Total <= 1 && _imgFlips >= 20 && !_imgToEnd) { _imgToEnd = true; Log($"IMG-END 没有页码，翻满 {_imgFlips} 页视为到底"); }
        }

        var need = 15 * 60.0;
        SetStatus(Head() + $" · 《{Trim(courseName, 16)}》图文课件 翻页 {_imgFlips} 次 · {elapsed / 60:0}/{need / 60:0} 分钟");

        if ((_imgToEnd && elapsed >= need) || elapsed >= 40 * 60)
        {
            await RunJsAllAsync(ImgRatePickJs);
            await Task.Delay(600);
            await RunJsAllAsync(ImgRateSubmitJs);
            Log($"IMG-DONE 《{Trim(courseName, 16)}》 翻页 {_imgFlips} 次，用时 {elapsed / 60:0} 分钟，收尾回列表");
            FinishCourse(courseName);
        }
    }

    /// <summary>课件里出现“重播/重新播放”按钮 = 这一节已经播完（iframe 读不到 video 时的替代判据）。</summary>
    private async Task<bool> IsReplayShownAsync()
    {
        if ((DateTime.Now - _replayAt).TotalSeconds < 10) return _replayHit;
        _replayAt = DateTime.Now;
        _replayHit = false;
        const string js = """
            (function () {
              const ok = e => {
                const s = (e.innerText || e.textContent || '').replace(/\s+/g, '');
                return s === '重播' || s === '重新播放' || s === '再学一遍' || s === '重新学习';
              };
              for (const e of document.querySelectorAll('div,span,a,button,i')) {
                if (ok(e) && e.offsetParent !== null) return 'replay';
              }
              return 'no';
            })()
            """;
        try
        {
            var raw = await Web.CoreWebView2!.ExecuteScriptAsync(js);
            if ((JsonSerializer.Deserialize<string>(raw) ?? "").Contains("replay")) { _replayHit = true; return true; }
            foreach (var f in _frames.ToArray())
            {
                try
                {
                    var r2 = await f.ExecuteScriptAsync(js);
                    if ((JsonSerializer.Deserialize<string>(r2) ?? "").Contains("replay")) { _replayHit = true; return true; }
                }
                catch { }
            }
        }
        catch { }
        return _replayHit;
    }

    /// <summary>截一张当前页面，取个粗指纹：两次不一样就说明画面在动（视频在播）。</summary>
    private async Task<string> ShotHashAsync()
    {
        try
        {
            if (Web.CoreWebView2 is null) return "";
            using var ms = new MemoryStream();
            await Web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            var b = ms.ToArray();
            if (b.Length < 2000) return "";
            ulong h = 14695981039346656037UL;
            for (var i = 0; i < b.Length; i += 61) h = (h ^ b[i]) * 1099511628211UL;
            return b.Length + ":" + h.ToString("X");
        }
        catch { return ""; }
    }

    private async Task PressSpaceAsync()
    {
        const string js = "(function(){try{const o={key:' ',code:'Space',keyCode:32,which:32,bubbles:true};document.dispatchEvent(new KeyboardEvent('keydown',o));window.dispatchEvent(new KeyboardEvent('keydown',o));document.dispatchEvent(new KeyboardEvent('keyup',o));return 'ok';}catch(e){return 'err';}})()";
        try { if (Web.CoreWebView2 is not null) await Web.CoreWebView2.ExecuteScriptAsync(js); } catch { }
        foreach (var f in _frames.ToArray())
        {
            try { await f.ExecuteScriptAsync(js); } catch { }
        }
    }

    private double MixedElapsedMin => _mixedAt == DateTime.MinValue ? 0 : (DateTime.Now - _mixedAt).TotalSeconds / 60;

    /// <summary>混合类课件（第三方 H5/网页）通常要点画面中间才会播放，这里取内容区中心点一下。</summary>
    private async Task ClickContentCenterAsync()
    {
        if (Web.CoreWebView2 is null) return;
        try
        {
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(ContentCenterJs);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            using var doc = JsonDocument.Parse(inner);
            var x = doc.RootElement.GetProperty("x").GetInt32();
            var y = doc.RootElement.GetProperty("y").GetInt32();
            var tag = doc.RootElement.TryGetProperty("tag", out var tg) ? tg.GetString() ?? "" : "";
            Log($"MIXED 点击 {x},{y} 目标={tag}");
            await ClickAt(x, y);
        }
        catch (Exception ex) { Log("MIXED-ERR " + ex.Message); }
    }

    private DateTime _dialogLogAt = DateTime.MinValue;
    private DateTime _rateProbeAt = DateTime.MinValue;
    private DateTime _ratedAt = DateTime.MinValue;

    /// <summary>课程播完后平台会弹“评分”，不打分课程不算完成——这里自动给满星并提交。</summary>
    private const string RateProbeJs = """
        (function () {
          const t = el => (el.innerText || '').replace(/\s+/g, '').trim();
          const vis = el => !!el && el.offsetParent !== null;
          const btn = Array.from(document.querySelectorAll('button,a,div,span')).find(e =>
            vis(e) && /^(提交评分|提交评价|提交打分|立即评价|去评价)$/.test(t(e)) && e.children.length <= 2);
          if (!btn) return 'none';
          let stars = Array.from(document.querySelectorAll('i,span,div,svg,img')).filter(e => {
            if (!vis(e)) return false;
            const c = (e.className && e.className.toString()) || '';
            const r = e.getBoundingClientRect();
            return /star|rate/i.test(c) && r.width > 6 && r.width < 60 && r.height > 6;
          });
          if (stars.length < 3) {
            const groups = Array.from(document.querySelectorAll('div,ul,li')).filter(e => vis(e) && e.children.length === 5);
            for (const g of groups) {
              const kids = Array.from(g.children);
              const w = kids[0].getBoundingClientRect().width;
              if (w > 6 && w < 60 && kids.every(k => Math.abs(k.getBoundingClientRect().width - w) < 4)) { stars = kids; break; }
            }
          }
          const b = btn.getBoundingClientRect();
          return JSON.stringify({
            btn: [Math.round(b.x + b.width / 2), Math.round(b.y + b.height / 2)],
            stars: stars.map(s => { const r = s.getBoundingClientRect(); return [Math.round(r.x + r.width / 2), Math.round(r.y + r.height / 2)]; })
          });
        })()
        """;

    private async Task<bool> TrySubmitRatingAsync()
    {
        if (Web.CoreWebView2 is null) return false;
        if ((DateTime.Now - _rateProbeAt).TotalSeconds < 2) return false;
        if ((DateTime.Now - _ratedAt).TotalSeconds < 15) return false;
        _rateProbeAt = DateTime.Now;

        string raw;
        try { raw = await Web.CoreWebView2.ExecuteScriptAsync(RateProbeJs); }
        catch { return false; }
        var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
        if (inner == "none" || inner.Length < 5) return false;

        try
        {
            using var doc = JsonDocument.Parse(inner);
            var root = doc.RootElement;
            var btn = root.GetProperty("btn");
            var bx = btn[0].GetInt32();
            var by = btn[1].GetInt32();

            var stars = new List<(int X, int Y)>();
            if (root.TryGetProperty("stars", out var st) && st.ValueKind == JsonValueKind.Array)
                foreach (var s in st.EnumerateArray())
                    stars.Add((s[0].GetInt32(), s[1].GetInt32()));

            if (stars.Count > 0)
            {
                var target = stars[^1];   // 最后一颗 = 满分
                var cdp = Web.CoreWebView2!;
                await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    $$"""{"type":"mouseMoved","x":{{target.X}},"y":{{target.Y}}}""");
                await Task.Delay(150);
                await ClickAt(target.X, target.Y);
                await Task.Delay(250);
            }

            await ClickAt(bx, by);
            _ratedAt = DateTime.Now;
            Log($"RATE 已提交{stars.Count}星评分");
            return true;
        }
        catch (Exception ex)
        {
            Log("RATE-ERR " + ex.Message);
            return false;
        }
    }

    /// <summary>点平台播放器自带的倍速菜单，能选 2X 就选 2X（自己改 playbackRate 会触发反作弊）。</summary>
    private async Task TrySetSpeedAsync()
    {
        if (Web.CoreWebView2 is null || _spdBlocked || _spdStage >= 2) return;
        if ((DateTime.Now - _spdAt).TotalSeconds < 3) return;
        _spdAt = DateTime.Now;
        _spdTry++;

        string raw;
        try { raw = await Web.CoreWebView2.ExecuteScriptAsync(SpeedProbeJs); }
        catch { return; }
        var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
        if (inner.Length < 5) return;

        List<(string S, int X, int Y)> items;
        try
        {
            items = new();
            using var doc = JsonDocument.Parse(inner);
            foreach (var it in doc.RootElement.EnumerateArray())
                items.Add((it.GetProperty("s").GetString() ?? "", it.GetProperty("x").GetInt32(), it.GetProperty("y").GetInt32()));
        }
        catch { return; }

        // 已经是 2X 就不再折腾
        if (items.Any(i => i.S.StartsWith("2"))) { _spdStage = 2; Log("SPD 已是2倍速"); return; }

        if (_spdStage >= 1 && _spdTry == 1)
        {
            Log("SPD-PROBE " + string.Join("|", items.Select(i => i.S + "@" + i.X + "," + i.Y)));
            try
            {
                var dump = await Web.CoreWebView2.ExecuteScriptAsync(SpeedDumpJs);
                Log("SPD-DUMP " + (JsonSerializer.Deserialize<string>(dump) ?? ""));
            }
            catch { }
            try
            {
                var top = await Web.CoreWebView2.ExecuteScriptAsync(SpeedTopJs(_spdX, _spdY));
                Log("SPD-TOP " + (JsonSerializer.Deserialize<string>(top) ?? ""));
            }
            catch { }
        }

        if (_spdStage == 0)
        {
            var btns = items.Where(i => System.Text.RegularExpressions.Regex.IsMatch(i.S ?? "", "^倍速$|^1(\\.0)?(X|倍速)$|^正常$")).ToList();
            if (btns.Count == 0) return;
            var btn = btns[^1];
            await HoverAt(btn.X, btn.Y);
            await Task.Delay(350);
            await ClickAt(btn.X, btn.Y);
            _spdX = btn.X; _spdY = btn.Y;
            _spdStage = 1;
            _spdTry = 0;
            Log($"SPD 点开倍速菜单 {btn.S} @{btn.X},{btn.Y}");
            return;
        }

        var opt = items.FirstOrDefault(i => System.Text.RegularExpressions.Regex.IsMatch(i.S ?? "", "^2(\\.0)?(X|倍速)$|^2倍$|^2\\.0倍$"));
        if (!string.IsNullOrEmpty(opt.S))
        {
            await ClickAt(opt.X, opt.Y);
            _spdStage = 2;
            Log($"SPD 已切换2倍速 {opt.S} @{opt.X},{opt.Y}");
            return;
        }

        if (_spdTry >= 4)
        {
            _spdBlocked = true;
            Log("SPD 本课没有2倍速选项，按原速学");
        }
    }

    private async Task DismissBlockersAsync()
    {
        if (Web.CoreWebView2 is null) return;
        try
        {
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(DismissJs);
            if (int.TryParse(raw, out var hit) && hit > 0 && (DateTime.Now - _dialogLogAt).TotalSeconds > 5)
            {
                _dialogLogAt = DateTime.Now;
                Log($"DIALOG 已关闭平台弹窗 {hit} 个（倍速/异常提醒）");
            }
            if (hit > 0 && _spdStage == 2 && !_spdBlocked)
            {
                _spdBlocked = true;
                Log("SPD 平台仍提示倍速异常，本课退回原速");
                try
                {
                    await Web.CoreWebView2.ExecuteScriptAsync(
                        "(function(){document.querySelectorAll('video,audio').forEach(function(v){try{v.playbackRate=1;}catch(e){}});return 'reset';})()");
                }
                catch { }
            }
        }
        catch { }
    }

    private void FinishCourse(string name)
    {
        if (_active is null)
        {
            // 没有课程对象也要把页面带走，否则会永远停在这门课的详情页
            Log($"COURSE-TAIL 《{name}》 无当前课程对象，直接回课程中心");
            ResetMixedState();
            _mixedAt = DateTime.MinValue;
            _imgMode = false;
            _imgAt = DateTime.MinValue;
            ResetUrlState();
            BackToList();
            return;
        }
        var gain = _ptsMonth >= 0 && _coursePtsBase >= 0 ? Math.Max(0, Math.Round(_ptsMonth - _coursePtsBase, 1)) : 0;
        _active.PtsGain = gain;
        Log($"POINTS-GAIN 《{_active.Name}》 本课 +{gain:0.#} 分（当月 {_ptsMonth:0.#}）");
        _coursePtsBase = -1;
        _verify = _active;
        _verifyAt = DateTime.Now;
        Log($"COURSE-TAIL 《{name}》 小节播完，回去核对平台状态");
        _active = null;
        ResetMixedState();
        _mixedAt = DateTime.MinValue;
        _imgMode = false;
        _imgAt = DateTime.MinValue;
        ResetUrlState();
        BackToList();
    }

    private static string ExtractCourseId(string url)
    {
        var m = System.Text.RegularExpressions.Regex.Match(url ?? "", @"courseDetail/([A-Za-z0-9]+)");
        return m.Success ? m.Groups[1].Value : "";
    }

    private void SkipCurrent(string reason)
    {
        if (_active is not null)
        {
            _active.Skipped = true;
            _active.AttemptAt = DateTime.Now;
            if (reason.Contains("Scorm") || reason.Contains("无视频播放器"))
            {
                // 同一种课件类型连续两次都打不开，才整类跳过（避免误伤个别正常视频）
                var t = _active.WareType;
                _typeFail[t] = (_typeFail.TryGetValue(t, out var n) ? n : 0) + 1;
                if (_typeFail[t] >= 2 && _badTypes.Add(t))
                    Log($"BLACKLIST type{t} 连续{_typeFail[t]}次打不开，整类跳过");
            }
            Log($"SKIP {_active.Id} type{_active.WareType} 《{_active.Name}》 {reason}");
            _active = null;
        }
        _coursePtsBase = -1;
        _imgMode = false;
        _imgAt = DateTime.MinValue;
        ResetUrlState();
        BackToList();
    }

    /// <summary>
    /// 边学边验积分：平台按“学习每分钟 +1 分”记账，所以只要真在播，当月积分就会涨。
    /// 一门课连续 NoPointsMinutes 分钟一分不涨，说明这门课白学（不记分/被平台判无效），
    /// 当场换课并把它写进黑名单，以后不再挑它。
    /// </summary>
    private async Task CheckCoursePointsAsync()
    {
        if (_active is null || _ptsMonth < 0) return;
        if (_urlWatch) return;      // URL 课自己按观察期判断，别被「10 分钟不涨分」提前踢走
        if (_coursePtsBase < 0)
        {
            _coursePtsBase = _ptsMonth;
            _coursePtsAt = DateTime.Now;
            return;
        }
        if (_ptsMonth > _coursePtsBase + 0.001)
        {
            var gain = _ptsMonth - _coursePtsBase;
            _coursePtsBase = _ptsMonth;
            _coursePtsAt = DateTime.Now;
            if (gain >= 1) Log($"PTS-LIVE 《{Trim(_active.Name, 16)}》 本课已 +{gain:0.#} 分");
            return;
        }
        var idle = (DateTime.Now - _coursePtsAt).TotalMinutes;
        // 每周上新/栏目里的课不会告诉你学没学过，进来先看几眼：
        // 进度已经到底 + 目录显示“已学”，说明这门早就学完了，直接跳过（不拉黑）
        if (idle >= 5 && await LooksFinishedAsync())
        {
            var done = _active;
            done.Done = true;
            done.Skipped = true;
            _active = null;
            _verify = null;
            Log($"ALREADY-DONE 《{Trim(done.Name, 18)}》 页面显示已学完，跳过这门（不拉黑）");
            Navigate(CourseCenterUrl());
            return;
        }
        if (idle < NoPointsMinutes) return;
        // 图文课要“满 15 分钟 + 翻到最后一页”才计分，没翻完之前不算不给分
        if (_imgMode) return;
        var c = _active;
        Log($"NO-POINTS 《{c.Name}》 连续 {idle:0} 分钟没有积分增长（当月仍 {_ptsMonth:0.#}），先换课（不拉黑，排到队尾）");
        DeferCurrent($"{idle:0}分钟没涨分，排队尾稍后再试");
        await Task.Yield();
    }

    private void BackToList() => Navigate(CourseCenterUrl());

    /// <summary>这门课学了不涨分：不拉黑（可能只是当天/当天该课程池不给分），标一下排到队尾，10 分钟后还能再试。</summary>
    private void DeferCurrent(string reason)
    {
        if (_active is not null)
        {
            _active.NoPts = true;
            _active.AttemptAt = DateTime.Now;
            Log($"DEFER {_active.Id} 《{_active.Name}》 {reason}");
            _active = null;
        }
        _coursePtsBase = -1;
        _imgMode = false;
        _imgAt = DateTime.MinValue;
        BackToList();
    }

    private const string FinishedProbeJs = """
        (function () {
          const t = (document.body.innerText || '').replace(/\s+/g, ' ');
          const m = t.match(/(\d+):(\d+)\s*\/\s*(\d+):(\d+)/);
          let ratio = 0;
          if (m) {
            const a = (+m[1]) * 60 + (+m[2]), b = (+m[3]) * 60 + (+m[4]);
            if (b > 0) ratio = a / b;
          }
          return ratio.toFixed(2) + '|' + (t.indexOf('已学') >= 0 ? 1 : 0);
        })()
        """;

    private async Task<bool> LooksFinishedAsync()
    {
        try
        {
            var raw = await RunJsText(FinishedProbeJs);
            if (raw.Length < 3) return false;
            var s = raw.Trim('"');
            var parts = s.Split('|');
            if (parts.Length < 2) return false;
            var ratio = double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : 0;
            var hasDone = parts[1] == "1";
            return hasDone && ratio >= 0.9;
        }
        catch { return false; }
    }

    private async Task ScrollSection(int idx)
        => await RunJs($"(function(){{const a=Array.from(document.querySelectorAll('i')).filter(x=>/^(视频|音频|图文|文档|混合)$/.test((x.innerText||'').trim())).map(x=>x.parentElement);const e=a[{idx}];if(e)e.scrollIntoView({{block:'center'}});return 'ok';}})()");

    private const string ScormStartJs = """
        (function () {
          const t = el => (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
          const re = /(立即学习|开始学习|继续学习|进入学习|开始播放|立即播放|继续播放)/;
          const cand = [...document.querySelectorAll('button,a,div,span,p,i,li')].filter(e => {
            const s = t(e);
            return s && s.length <= 14 && re.test(s) && e.offsetParent !== null;
          });
          if (!cand.length) return 'no-btn';
          cand.sort((a, b) => t(a).length - t(b).length || a.children.length - b.children.length);
          const b = cand[0];
          try { b.scrollIntoView({ block: 'center' }); } catch (e) { }
          b.click();
          return 'clicked:' + t(b).slice(0, 12);
        })()
        """;

    private static string Fmt(double sec)
    {
        if (double.IsNaN(sec) || sec <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(sec);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private bool Throttle(string key, int seconds)
    {
        // 间隔加随机量：真实操作不会每 60 秒准点一次
        var need = seconds * RndD(0.8, 1.4);
        if (key == _lastClickKey && (DateTime.Now - _lastClickAt).TotalSeconds < need) return false;
        _lastClickKey = key;
        _lastClickAt = DateTime.Now;
        return true;
    }

    private async Task RunJs(string js)
    {
        try { await Web.CoreWebView2!.ExecuteScriptAsync(js); } catch (Exception ex) { Log("JS-ERR " + ex.Message); }
    }

    private async Task<string> RunJsText(string js)
    {
        try { return await Web.CoreWebView2!.ExecuteScriptAsync(js); } catch (Exception ex) { Log("JS-ERR " + ex.Message); return ""; }
    }

    /// <summary>
    /// 个人中心「当月积分」：主页面上挂一个隐藏 iframe 打开个人中心，6 秒后读 iframe 里的文字，
    /// 只取数字不动当前页面，所以正在播的课不会被中断。
    /// </summary>
    private const string PointsKickJs = """
        (function () {
          try {
            if (window.__znPtsBusy) return 'busy';
            window.__znPtsBusy = 1; window.__znPts = '';
            const m = (location.search.match(/enterpriseId=([^&#]+)/) || [])[1] || '';
            const url = location.origin + '/znWeb/znPortal/' + (m ? ('?enterpriseId=' + m) : '') + '#/home/personalCenter?tab=3';
            const f = document.createElement('iframe');
            f.style.cssText = 'position:fixed;left:-9999px;top:0;width:1280px;height:900px;border:0;visibility:hidden';
            f.src = url;
            document.body.appendChild(f);
            f.onload = function () {
              setTimeout(function () {
                const start = Date.now();
                const iv = setInterval(function () {
                  let t = '';
                  try { t = (f.contentDocument && f.contentDocument.body) ? (f.contentDocument.body.innerText || '') : ''; } catch (e) { t = ''; }
                  const m1 = t.match(/当月积分\s*([\d,]+(?:\.\d+)?)/);
                  const m2 = t.match(/我的积分\s*([\d,]+(?:\.\d+)?)/);
                  const ok = m1 && m2 && m2[1] !== '0';
                  if (ok || Date.now() - start > 20000) {
                    clearInterval(iv);
                    window.__znPts = JSON.stringify({ m: m1 ? m1[1] : '', t: m2 ? m2[1] : '' });
                    // 顺带把页面上所有提到「积分」的字样抓出来，用于核对平台有没有「今日积分」字段
                    try {
                      var hits = [], re = /.{0,14}积分.{0,26}/g, mm;
                      var flat = String(t).replace(/\s+/g, ' ');
                      while ((mm = re.exec(flat)) && hits.length < 14) hits.push(mm[0].trim());
                      window.__znPtsRaw = JSON.stringify(hits);
                    } catch (e) { }
                    try { f.remove(); } catch (e) { }
                    window.__znPtsBusy = 0;
                  }
                }, 2000);
              }, 6000);
            };
            return 'kick';
          } catch (e) { window.__znPtsBusy = 0; return 'err'; }
        })()
        """;

    /// <summary>
    /// 解析平台积分明细 /point/queryPointDetail.do 的返回。body.list 每条形如
    /// {behavior:"课程学习", point:1.0, receiveTime:"2026.12.06 13:20:59"}。
    /// 只累加「今天」的流水并按时分秒去重，得到今天真正到账的积分（换设备、重启都不会归零）。
    /// </summary>
    private void OnPointDetailBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("body", out var b) || b.ValueKind != JsonValueKind.Object) return;
            if (!b.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return;
            var today = DateTime.Now.ToString("yyyy.MM.dd");
            var before = _ptsTodayApi;
            var n = 0;
            foreach (var it in list.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                var rt = it.TryGetProperty("receiveTime", out var r) ? (r.GetString() ?? "") : "";
                if (rt.Length < 10 || !rt.StartsWith(today)) continue;
                if (!_ptsDetailSeen.Add(rt)) continue;
                var p = it.TryGetProperty("point", out var pv) && pv.ValueKind == JsonValueKind.Number ? pv.GetDouble() : 0;
                if (p <= 0) continue;
                if (_ptsTodayApi < 0) _ptsTodayApi = 0;
                _ptsTodayApi += p;
                n++;
            }
            if (n == 0) return;
            Log($"PTS-API 平台明细 {n} 条，今日累计 {_ptsTodayApi:0.#} 分（之前 {(before < 0 ? 0 : before):0.#}）");
            if (_ptsTodayApi > Math.Max(0, before) + 0.01)
            {
                _ptsMovedAt = DateTime.Now;      // 有分进账：不涨分计时重开
                if (_active is not null) _coursePtsAt = DateTime.Now;   // 正在学的这门确实在给分，别被换掉
            }
            StatusChanged?.Invoke();
            if ((DateTime.Now - _ptsSaveAt).TotalSeconds >= 60) { _ptsSaveAt = DateTime.Now; SaveState(); }
        }
        catch (Exception ex) { Log("PTS-API-PARSE " + ex.Message); }
    }

    private async Task TickPointsAsync()
    {
        try
        {
            // 自检：NEIQIN_ROLLOVER_TEST=1 时启动 25 秒后假装“昨天”，走一遍跨夜流程
            if (!_rolloverTested && Environment.GetEnvironmentVariable("NEIQIN_ROLLOVER_TEST") == "1"
                && (DateTime.Now - _born).TotalSeconds > 25)
            {
                _rolloverTested = true;
                _dayStamp = DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd");
                Log("ROLLOVER-TEST 模拟跨夜（NEIQIN_ROLLOVER_TEST=1）");
            }

            // 跨天：今日积分归零重算 + 自动接着学（程序常驻过夜时必须处理）
            var nowDay = DateTime.Now.ToString("yyyy-MM-dd");
            if (_dayStamp != nowDay)
            {
                var wasStopped = _todayStopped;
                Log($"DAY-ROLLOVER 日期变到 {nowDay}，今日积分清零重算");
                _dayStamp = nowDay;
                if (_state is not null)
                {
                    _state.Date = nowDay;
                    _state.Accounts.Clear();
                    _day = new DayState();
                    _state.Accounts[SlotKey] = _day;
                }
                _ptsBase = -1;
                _coursePtsBase = -1;
                _ptsTodayApi = -1;
                _ptsDetailSeen.Clear();
                _ptsMovedAt = DateTime.MinValue;
                if (_todayStopped)
                {
                    _todayStopped = false;
                    try { File.Delete(StopPath); } catch { }
                    Log("TODAY-STOP-RESET 新的一天，恢复学习");
                }
                SaveState();
                StatusChanged?.Invoke();

                // 0 点后自动开始学习：把昨晚的残留状态全清掉，回课程中心从头开一门
                if (_searchAllMode) EndSearchAll();      // 昨夜没搜完的搜课任务就此收尾，别挡着学习
                ResetMixedState();
                _active = null;
                _leftTicks = 0;
                _imgMode = false;
                _noPlayerTicks = 0;
                _harvestWaitAt = DateTime.Now;
                // 昨夜没扫完的栏目 / 没搜完的关键词就此打断，先学课，缺课再补
                _colStage = 0;
                _colDone = true;
                _searchStage = 0;
                _poolLoaded = false;
                Log("MIDNIGHT-RESUME 0 点已过，新的一天开始" + (wasStopped ? "（昨天已停学）" : ""));

                // 开学时间可自己设置（默认 00:00）：0 点不立刻开学，等到设定时间再自动开始。
                // 一天只自动开一次；已经手动「恢复接管」的话到点也不重复触发。
                if (DateTime.Now.TimeOfDay >= TodayStart)
                {
                    _autoStartDate = DateTime.Now.ToString("yyyy-MM-dd");
                    Log($"AUTO-ON 跨天时已过开学时间 {TodayStartText}，立即开始学习");
                    if (!Auto)
                    {
                        Auto = true;
                        StatusChanged?.Invoke();
                        AutoForcedOn?.Invoke();
                    }
                    SetStatus(Head() + " · 新的一天，自动开始学习");
                }
                else
                {
                    _autoStartDate = "";
                    Log($"AUTO-WAIT 等 {TodayStartText} 自动开始学习（现在是 {DateTime.Now:HH:mm}）");
                    SetStatus(Head() + $" · 等待 {TodayStartText} 自动开学");
                }
                Navigate(CourseCenterUrl());
                _navAt = DateTime.Now;
                return;
            }
            if ((DateTime.Now - _ptsPollAt).TotalSeconds >= 5)
            {
                _ptsPollAt = DateTime.Now;
                var raw = await RunJsText("(window.__znPts||'')");
                var s = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (s.Length > 2 && s != _ptsRaw)
                {
                    _ptsRaw = s;
                    using var d = JsonDocument.Parse(s);
                    var m = d.RootElement.TryGetProperty("m", out var mm) ? mm.GetString() ?? "" : "";
                    var t = d.RootElement.TryGetProperty("t", out var tt) ? tt.GetString() ?? "" : "";
                    var changed = false;
                    if (double.TryParse(m.Replace(",", ""), out var mv) && Math.Abs(mv - _ptsMonth) > 0.01)
                    {
                        if (mv > _ptsMonth + 0.01)
                        {
                            _ptsMovedAt = DateTime.Now;   // 真的涨了才算“有积分”
                            if ((DateTime.Now - _ptsSaveAt).TotalSeconds >= 60) { _ptsSaveAt = DateTime.Now; SaveState(); }
                        }
                        if (_ptsMovedAt == DateTime.MinValue) _ptsMovedAt = DateTime.Now;
                        _ptsMonth = mv; changed = true;
                    }
                    if (double.TryParse(t.Replace(",", ""), out var tv) && tv > 0 && Math.Abs(tv - _ptsTotal) > 0.01) { _ptsTotal = tv; changed = true; }
                    if (_ptsMonth >= 0 && (_ptsBase < 0 || _ptsMonth + 1 < _ptsBase))
                    {
                        // 首次读到 / 跨月归零：把当前值记为今天的起点，今日积分从此开始算
                        _ptsBase = _ptsMonth;
                        _day.PointsBase = _ptsBase;
                        SaveState();
                        Log($"PTS-BASE 今日积分起点 {_ptsBase:0.#}（当月积分）");
                        changed = true;
                    }
                    if (changed)
                    {
                        Log($"POINTS 当月积分 {_ptsMonth:0.#} 总积分 {_ptsTotal:0.#}");
                        StatusChanged?.Invoke();
                    }
                }
            }
            // 每 3 分钟重新挂一次（掉登录/切账号后 iframe 里的登录态也会跟着变）
            if ((DateTime.Now - _ptsKickAt).TotalSeconds >= 180)
            {
                _ptsKickAt = DateTime.Now;
                await RunJs(PointsKickJs);
            }
        }
        catch { }
    }

    /// <summary>PlayJs 返回 "playing 当前/总长 速率x readyN"，据此同步倍速（含用户手动切到 2 倍的情况）。</summary>
    private void SyncRate(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return;
        var m = System.Text.RegularExpressions.Regex.Match(raw, @"([\d.]+)x");
        if (m.Success && double.TryParse(m.Groups[1].Value, out var r) && r >= 0.3 && r <= 4) Rate = r;
    }

    private async Task HoverAt(int x, int y)
    {
        await HumanMove(x + Rnd(-4, 4), y + Rnd(-4, 4));
    }

    private static int Rnd(int a, int b) => b < a ? a : _rnd.Next(a, b + 1);
    private static double RndD(double a, double b) => a + _rnd.NextDouble() * (Math.Max(a, b) - a);

    /// <summary>真鼠标是沿着带弧度的轨迹一格格挪过去的，瞬移最容易露馅。</summary>
    private async Task HumanMove(int x, int y)
    {
        if (Web.CoreWebView2 is null) return;
        try
        {
            var cdp = Web.CoreWebView2;
            var cx = _lastMx >= 0 ? _lastMx : x + Rnd(-200, 200);
            var cy = _lastMy >= 0 ? _lastMy : y + Rnd(-150, 150);
            var steps = Rnd(5, 11);
            var bend = RndD(-30, 30);
            for (var i = 1; i <= steps; i++)
            {
                var t = (double)i / steps;
                // 先快后慢，接近目标时步子变小（和手一样）
                var ease = 1 - Math.Pow(1 - t, 2.2);
                var arc = Math.Sin(ease * Math.PI) * bend;
                var px = (int)(cx + (x - cx) * ease + arc);
                var py = (int)(cy + (y - cy) * ease + arc * 0.5);
                await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    $"{{\"type\":\"mouseMoved\",\"x\":{px},\"y\":{py}}}");
                await Task.Delay(Rnd(10, 34));
            }
            _lastMx = x; _lastMy = y;
        }
        catch { }
    }

    /// <summary>播放中偶尔动一下鼠标：长时间一动不动反而像挂机脚本。</summary>
    private async Task HumanIdleAsync(int vh)
    {
        var x = Rnd(60, 900);
        var y = Rnd(80, Math.Max(120, vh - 80));
        await HumanMove(x, y);
        if (Rnd(0, 100) < 35) await Task.Delay(Rnd(300, 1200));
    }

    private async Task ClickAt(int x, int y)
    {
        var cdp = Web.CoreWebView2!;
        // 落点带 2~4px 抖动，别每次都正中像素
        var tx = Math.Max(1, x + Rnd(-4, 4));
        var ty = Math.Max(1, y + Rnd(-4, 4));
        await HumanMove(tx, ty);
        await Task.Delay(Rnd(130, 380));                      // 手停稳再按
        await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $"{{\"type\":\"mousePressed\",\"x\":{tx},\"y\":{ty},\"button\":\"left\",\"buttons\":1,\"clickCount\":1}}");
        await Task.Delay(Rnd(65, 165));                       // 按压时长每次不一样
        await cdp.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", $"{{\"type\":\"mouseReleased\",\"x\":{tx},\"y\":{ty},\"button\":\"left\",\"buttons\":0,\"clickCount\":1}}");
        _lastMx = tx; _lastMy = ty;
    }

    // ================= 姓名 =================
    private DateTime _nickAt = DateTime.MinValue;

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

    // ================= 页面脚本 =================
    private const string ScrollListJs = """
        (function () {
          const t = el => (el.innerText || '').replace(/\s+/g, ' ').trim();
          const list = [...document.querySelectorAll('div')].find(d => {
            if (d.scrollHeight <= d.clientHeight + 40) return false;
            return /课程/.test(t(d).slice(0, 400));
          });
          if (list) list.scrollTop = list.scrollHeight;
          else window.scrollTo(0, document.body.scrollHeight);
          // 列表一页只给 30 门，滚到底之后要点“查看更多/加载更多”才会请求下一页。
          // 右边栏还有个“查看更多学习足迹”，点它会被带到学习足迹页，必须严格排除。
          const exact = /^(查看更多|加载更多|查看更多课程|加载更多课程|点击加载更多)$/;
          const ban = /足迹|记录|排行|公告|积分|考试|问卷|通知|消息/;
          const cand = [...document.querySelectorAll('div,span,a,button,li,p')].filter(e => {
            const s = t(e);
            if (!s || !exact.test(s) || ban.test(s)) return false;
            if (e.offsetParent === null) return false;
            const r = e.getBoundingClientRect();
            return r.width > 120 && r.height > 10;
          }).sort((a, b) => b.getBoundingClientRect().top - a.getBoundingClientRect().top);
          if (cand.length) {
            const b = cand[0];
            try { b.scrollIntoView({ block: 'center' }); } catch (e) { }
            b.click();
            return (list ? 'list ' : 'win ') + '+more ' + t(b);
          }
          return (list ? 'list ' : 'win ') + 'nomore';
        })()
        """;

    private const string ContentCenterJs = """
        (function () {
          const vw = innerWidth, vh = innerHeight;
          const vis = e => {
            const r = e.getBoundingClientRect();
            const s = getComputedStyle(e);
            return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none' && parseFloat(s.opacity || 1) > 0.05;
          };
          // 1) 优先找播放按钮：class/id 带 play 的小圆钮
          let btn = null, btnD = 1e9;
          document.querySelectorAll('div,span,button,a,svg,img,li').forEach(e => {
            if (!vis(e)) return;
            const c = String(e.className || '') + ' ' + String(e.id || '');
            if (!/play/i.test(c)) return;
            const r = e.getBoundingClientRect();
            if (r.width < 18 || r.width > 170 || r.height < 18 || r.height > 170) return;
            if (r.top < 0 || r.bottom > vh + 2) return;
            const d = Math.abs(r.width - r.height) + Math.abs(r.width - 62);
            if (d < btnD) { btnD = d; btn = r; }
          });
          if (btn) return JSON.stringify({ x: Math.round(btn.x + btn.width / 2), y: Math.round(btn.y + btn.height / 2), tag: 'playbtn' });

          // 2) 视口内最大的嵌入播放器
          let best = null, area = 0, tag = '';
          document.querySelectorAll('iframe,video,canvas').forEach(e => {
            if (!vis(e)) return;
            const r = e.getBoundingClientRect();
            if (r.width < 240 || r.height < 130 || r.top < 0 || r.bottom > vh + 2) return;
            const a = r.width * r.height;
            if (a > area) { area = a; best = r; tag = e.tagName.toLowerCase(); }
          });
          if (best) return JSON.stringify({ x: Math.round(best.x + best.width / 2), y: Math.round(best.y + best.height / 2), tag: tag });

          // 3) 视口内最大的可见容器（取内容多的，避免选到整页外壳）
          document.querySelectorAll('div,section,main').forEach(e => {
            if (!vis(e)) return;
            const r = e.getBoundingClientRect();
            if (r.width < 400 || r.height < 200 || r.top < 40 || r.bottom > vh + 2) return;
            const a = r.width * r.height * (0.5 + Math.min(0.5, e.querySelectorAll('*').length / 400));
            if (a > area) { area = a; best = r; tag = 'div'; }
          });
          if (best) return JSON.stringify({ x: Math.round(best.x + best.width / 2), y: Math.round(best.y + best.height / 2), tag: tag });

          return JSON.stringify({ x: Math.round(vw / 2), y: Math.round(vh * 0.42), tag: 'viewport' });
        })()
        """;

    private const string SpeedDumpJs = """
        (function () {
          const t = el => (el.innerText || '').replace(/\s+/g, '').trim();
          const out = [];
          for (const e of Array.from(document.querySelectorAll('body *'))) {
            const s = t(e);
            if (!s || s.length > 12) continue;
            const r = e.getBoundingClientRect();
            if (r.width < 4 || r.height < 4) continue;
            if (r.top < window.innerHeight * 0.55 || r.top > window.innerHeight) continue;
            out.push(s + '@' + Math.round(r.x + r.width / 2) + ',' + Math.round(r.y + r.height / 2));
            if (out.length >= 24) break;
          }
          return JSON.stringify(out.join(' | '));
        })()
        """;

    private static string SpeedTopJs(int x, int y) =>
        "(function(){const e=document.elementFromPoint(" + x + "," + y + ");if(!e)return 'none';" +
        "const r=e.getBoundingClientRect();const s=(e.innerText||'').replace(/\\s+/g,'').slice(0,16);" +
        "return e.tagName+'|'+String(e.className).slice(0,50)+'|'+s+'|'+Math.round(r.x)+','+Math.round(r.y)+' '+Math.round(r.width)+'x'+Math.round(r.height)+'|kids'+e.children.length;})()";

    private const string SpeedProbeJs = """
        (function () {
          const t = el => (el.innerText || '').replace(/\s+/g, '').trim();
          const pat = /^(倍速|正常|0\.5X|0\.8X|1X|1\.0X|1\.25X|1\.5X|2X|2\.0X|2倍|2\.0倍|1倍速|2倍速|2\.0倍速|1\.0倍速)$/i;
          const out = [];
          for (const e of Array.from(document.querySelectorAll('div,span,button,a,p,li,td'))) {
            if (e.children.length > 2) continue;
            const s = t(e);
            if (!s || s.length > 9 || !pat.test(s)) continue;
            const r = e.getBoundingClientRect();
            if (r.width < 4 || r.height < 4) continue;
            if (r.top < 0 || r.left < 0 || r.top > window.innerHeight) continue;
            out.push({ s: s, x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) });
          }
          return JSON.stringify(out.slice(0, 14));
        })()
        """;

    private const string PlayJs = """
        (function () {
          // 倍速交给平台自己的菜单（通过 SpeedProbeJs 去点），这里绝不自己改 playbackRate，否则会触发「播放倍速异常」
          const pick = () => {
            let v = Array.from(document.querySelectorAll('video,audio')).filter(x => x.readyState > 0 || x.duration > 0)[0];
            if (v) return v;
            v = document.querySelector('video') || document.querySelector('audio');
            if (v) return v;
            for (const f of Array.from(document.querySelectorAll('iframe'))) {
              try { const d = f.contentDocument; const x = d && (d.querySelector('video') || d.querySelector('audio')); if (x) return x; } catch (e) {}
            }
            return null;
          };
          const p = pick();
          if (!p) return 'no-player';
          try { p.muted = true; p.volume = 0; } catch (e) {}
          try { if (p.readyState === 0 && p.preload === 'none') p.preload = 'auto'; } catch (e) {}
          if (p.paused && !p.ended) { try { p.play().catch(() => {}); } catch (e) {} }
          return 'playing ' + (p.currentTime || 0).toFixed(0) + '/' + (p.duration ? p.duration.toFixed(0) : '?') + ' ' + p.playbackRate + 'x r' + p.readyState;
        })()
        """;

    /// <summary>平台反作弊弹窗（播放倍速异常 / 行为异常提醒）自动点掉，否则视频一直停在那。</summary>
    private const string DismissJs = """
        (function () {
          const t = el => (el.innerText || '').replace(/\s+/g, '').trim();
          const words = /播放倍速异常|倍速异常|学习行为异常|检测到异常|请勿使用|请不要使用|违规操作|禁止拖动|禁止快进|禁止拖拽|禁止调节进度/;
          let hit = 0;
          const btns = Array.from(document.querySelectorAll('button,a,div,span')).filter(e =>
            e.offsetParent !== null && /^(确定|我知道了|知道了|好的)$/.test(t(e)) && e.children.length <= 1);
          for (const b of btns) {
            let p = b.parentElement, ok = false;
            for (let i = 0; i < 5 && p; i++) { if (words.test(t(p))) { ok = true; break; } p = p.parentElement; }
            if (ok) { try { b.click(); hit++; } catch (e) {} }
          }
          return hit;
        })()
        """;

    private const string MuteJs = """
        (function () {
          window.__znMuteOn = true;
          const m = v => { if (!v || window.__znMuteOn === false) return; try { v.muted = true; v.volume = 0; } catch (e) {} };
          document.querySelectorAll('video,audio').forEach(m);
          if (!window.__znMuteHook) {
            window.__znMuteHook = true;
            document.addEventListener('play', e => { const n = e.target && e.target.tagName; if (n === 'VIDEO' || n === 'AUDIO') m(e.target); }, true);
            new MutationObserver(list => list.forEach(rec => rec.addedNodes.forEach(n => {
              if (!n) return;
              if (n.tagName === 'VIDEO' || n.tagName === 'AUDIO') m(n);
              else if (n.querySelectorAll) n.querySelectorAll('video,audio').forEach(m);
            }))).observe(document.documentElement || document, { childList: true, subtree: true });
          }
          return 'mute-on';
        })()
        """;

    private const string UnmuteJs = """
        (function () {
          window.__znMuteOn = false;
          document.querySelectorAll('video,audio').forEach(v => { try { v.muted = false; v.volume = 1; } catch (e) {} });
          return 'mute-off';
        })()
        """;

    private const string JsProbe = """
        (() => {
          const t = el => (el.innerText || '').replace(/\s+/g, ' ').trim();
          const out = { route: location.hash || '', url: location.href, title: document.title, vh: innerHeight };

          let p = document.querySelector('video') || document.querySelector('audio');
          let ifrN = 0, ifrVid = 0, ifrSrc = '';
          Array.from(document.querySelectorAll('iframe')).forEach(f => {
            ifrN++;
            try {
              const d = f.contentDocument;
              const v = d && (d.querySelector('video') || d.querySelector('audio'));
              if (v) { ifrVid++; if (!p) { p = v; ifrSrc = String(f.src || '').slice(0, 120); } }
            } catch (e) {}
          });
          out.ifr = { n: ifrN, vid: ifrVid, src: ifrSrc };
          if (p) {
            out.player = {
              kind: p.tagName.toLowerCase(),
              ready: p.readyState,
              paused: p.paused,
              ended: p.ended,
              t: Number((p.currentTime || 0).toFixed(1)),
              dur: (typeof p.duration === 'number' && isFinite(p.duration) && p.duration > 0) ? Number(p.duration.toFixed(1)) : 0
            };
          }

          const kinds = /^(视频|音频|图文|文档|混合)$/;
          const secEls = [];
          Array.from(document.querySelectorAll('i')).forEach(i => {
            if (!kinds.test(t(i))) return;
            const par = i.parentElement;
            if (par && secEls.indexOf(par) < 0) secEls.push(par);
          });

          if (secEls.length) {
            out.sections = secEls.map(s => {
              const statusEl = Array.from(s.querySelectorAll('i')).find(i => /^(已学|已完成|学习中|未学|未开始)/.test(t(i)));
              const titleEl = s.querySelector('span');
              const st = statusEl ? t(statusEl) : '';
              const r = s.getBoundingClientRect();
              const cls = String(s.className || '').split(/\s+/).filter(Boolean).length;
              return {
                name: ((titleEl ? t(titleEl) : t(s)) || '').slice(0, 60),
                status: st,
                done: /已学|已完成/.test(st),
                sel: cls >= 2 || /active|current|sel/i.test(String(s.className || '')),
                x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2)
              };
            });
          }

          return JSON.stringify(out);
        })()
        """;
}

