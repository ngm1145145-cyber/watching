using System;
using System.Globalization;
using System.IO;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using Watching.Mobile;
using Log = Android.Util.Log;
using Environment = System.Environment;

namespace Watching.Mobile;

[Activity(
    Name = "com.watching.mobile.MainActivity",
    Label = "Watching",
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
                           ConfigChanges.KeyboardHidden | ConfigChanges.SmallestScreenSize |
                           ConfigChanges.UiMode | ConfigChanges.Density,
    Theme = "@style/WatchingTheme")]
[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLauncher })]
public class MainActivity : Activity
{
    private const string Tag = "Watching";
    private const string PrefsName = "watching";
    private static readonly int[] QualityLevels = { 60, 80, 92 };
    private static readonly int[] FpsLevels = { 20, 30, 60 };
    private static readonly int[] WidthLevels = { 1600, 2560, 0 };
    private static readonly string[] QualityNames = { "流畅", "中", "高清" };

    private ISharedPreferences _prefs;

    // 登录界面
    private LinearLayout _loginPanel;
    private EditText _hostBox, _portBox, _pwdBox;
    private CheckBox _rememberBox;
    private TextView _loginStatus;
    private Button _searchButton;

    // 观看界面
    private FrameLayout _viewerPanel;
    private ScreenImageView _image;
    private View _hud;
    private TextView _statusText, _detailText;
    private Button _qualityButton, _fullscreenButton;

    // 远程控制
    private Button _controlButton, _keyboardButton;
    private TextView _controlHint;
    private EditText _keyInput;
    private bool _controlMode;
    private bool _remoteKeyDown;

    // 单指手势状态
    private float _remoteStartX, _remoteStartY;      // 控件坐标（判定位移用）
    private float _remoteCurNx, _remoteCurNy;        // 归一化当前位置
    private float _remoteDownNx;                     // 按下点（归一化坐标）：单击/拖动的基准点
    private float _remoteDownNy;
    private float _remoteMoved;                      // 最大位移（控件像素）
    private bool _remoteLongPressFired;

    // 长按 = 右键
    private Handler _longPressHandler;
    private Java.Lang.Runnable _longPressRunnable;

    // 双指滚动
    private bool _twoFingerActive;
    private bool _threeFingerActive;                 // 三指滚动会话
    private float _threeFingerLastY;
    private float _threeFingerAcc;
    private bool _longPressActive;                  // 长按已生效（未松手）：拖动=长按拖动，松开=右键
    private long _lastTapMs;                        // 上一次单击时间（双击判定）
    private float _lastTapNx, _lastTapNy;
    private float _twoFingerStartDist;
    private float _twoFingerLastY;
    private float _twoFingerAcc;

    private ScreenClient _client;
    private bool _fullscreen;
    private bool _hudVisible = true;
    private int _qualityLevel = 1;
    private long _lastStatsTick;
    private double _lastFps, _lastKbps;
    private int _frameWidth, _frameHeight;
    private volatile bool _decoding;
    private bool _searching;

    // 分块增量合成用的基准位图（整帧替换，增量帧往上面贴变化块）
    private Bitmap _composite;
    private double _lastDeltaRatio;
    private string _detailBase;

    // 断线重连用（回到前台时恢复）
    private string _lastHost;
    private int _lastPort;
    private string _lastPassword;
    private bool _wasWatching;

    // ---- 顶栏 3 秒自动隐藏成小圆点 ----
    private View _hudDot;
    private Handler _hudHandler;
    private Java.Lang.Runnable _hudHideRunnable;
    private bool _hudHidden;
    private long _lastPokeTick;

    // ---- 横竖屏锁定三态：0 跟随系统 / 1 锁竖屏 / 2 锁横屏 ----
    private int _orientationMode;
    private Button _rotateButton;

    // ---- 多服务端收藏 ----
    private ServerBook _serverBook;
    private Button _savedButton;
    private List<SavedServer> _saved = new();

    // ---- 录屏回放 ----
    private Button _recButton;
    private RecordingView _recordings;

    // ---- 服务端文件浏览（📁 文件） ----
    private FileBrowserView _files;

    // ---- #16 任务管理器 / 窗口管理器（📋 任务 / 🗔 窗口） ----
    private TaskManagerView _tasks;
    private WindowManagerView _windows;

    // ---- 实时听服务端麦克风 ----
    private AudioStream _audio;
    private bool _audioHooked;
    private string _listeningName;

    // ---- 对讲（#19：手机麦克风 → 服务端） ----
    private TalkStream _talk;
    private Button _talkButton;
    private bool _talkHooked;
    private bool _talkPendingStart;
    private const int TalkPermissionRequest = 7101;

    // ---- 远程命令 ----
    private AlertDialog _execDialog;
    private TextView _execStatus, _execOutput;
    private string _execId;

    // ---- Debug 开关（#14/#21） ----
    private const string DebugPrefKey = "debugMode";
    private View _debugBar;
    private Switch _debugSwitch;
    private TextView _debugLabel;
    private View _debugMask;
    private AlertDialog _debugDialog;
    private Button _connectButton;
    private bool _debugSwitchReady;

    // ---- 检查更新（#17：右上角「⭱ 更新」，只查 + 下载，不静默安装） ----
    private const string UpdateCheckPrefKey = "updateLastCheckMs";
    private Button _updateButton;

    // ---- 捐赠作者（#35：连接页右下角「❤ 捐赠」，点开是三页收款码） ----
    private Button _donateButton;

    // ---- 屏幕键盘（#15） ----
    private KeyboardPanel _keyPanel;
    private Button _screenKeyButton;

    private void StartClient(string host, int port, string password)
    {
        Disconnect(keepUi: true);

        _lastHost = host;
        _lastPort = port;
        _lastPassword = password;

        _client = new ScreenClient(host, port, password)
        {
            ClientName = Build.Model ?? "安卓手机"
        };
        _client.StateChanged += OnStateChanged;
        _client.FrameReceived += OnFrame;
        _client.StatsUpdated += OnStats;
        _client.MessageReceived += OnMessage;

        _statusText.Text = "连接中…";
        _detailText.Text = $"{host}:{port}";
        _client.Start();
        ApplyQuality();
    }

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _prefs = GetSharedPreferences(PrefsName, FileCreationMode.Private);

        // Debug 日志写在 App 私有目录（FilesDir/debug.log），不需要存储权限
        DebugMode.Init(this);

        _hudHandler = new Handler(Looper.MainLooper);
        _hudHideRunnable = new Java.Lang.Runnable(HideHud);
        _serverBook = new ServerBook(_prefs);

        BuildUi();
        RestorePrefs();

        _orientationMode = _prefs.GetInt("orientation", 0);
        ApplyOrientation();
        RefreshSavedButton();

        // #17：启动 3 秒后在后台静默查一次更新（24 小时内只查一次，失败不打扰）
        ScheduleUpdateCheck();

        // 支持从分享/链接带 IP 启动：watching://?ip=192.168.1.8&port=8899&pwd=xxx
        HandleIntent(Intent);
    }

    protected override void OnNewIntent(Intent intent)
    {
        base.OnNewIntent(intent);
        HandleIntent(intent);
    }

    private void HandleIntent(Intent intent)
    {
        var data = intent?.Data;
        if (data == null) return;

        var host = data.GetQueryParameter("ip") ?? data.GetQueryParameter("host");
        var port = data.GetQueryParameter("port");
        var pwd = data.GetQueryParameter("pwd");

        if (!string.IsNullOrEmpty(host)) _hostBox.Text = host;
        if (!string.IsNullOrEmpty(port)) _portBox.Text = port;
        if (!string.IsNullOrEmpty(pwd)) _pwdBox.Text = pwd;

        if (!string.IsNullOrEmpty(host)) Connect();
    }

    // ---------------- 界面 ----------------

    private int Dp(float value) => (int)(value * Resources.DisplayMetrics.Density + 0.5f);

    private static TextView Label(Context ctx, string text, float size = 13f)
    {
        var tv = new TextView(ctx) { Text = text };
        tv.SetTextSize(Android.Util.ComplexUnitType.Sp, size);
        tv.SetTextColor(Color.ParseColor("#98A2B3"));
        return tv;
    }

    private EditText Field(string hint)
    {
        var et = new EditText(this) { Hint = hint };
        et.SetTextColor(Color.ParseColor("#E6EAF2"));
        et.SetHintTextColor(Color.ParseColor("#5B6675"));
        et.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        et.SetSingleLine(true);
        et.SetBackgroundColor(Color.ParseColor("#0E1116"));
        et.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        return et;
    }

    private Button FlatButton(string text)
    {
        var b = new Button(this) { Text = text };
        b.SetTextColor(Color.ParseColor("#E6EAF2"));
        // 小按钮：以前 14sp + 14/8 内边距，横竖屏都太占地方，会挡住被控电脑的画面
        b.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        b.SetBackgroundColor(Color.ParseColor("#232A36"));
        b.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetAllCaps(false);
        b.Alpha = 0.82f;   // 半透明：底下的画面能透出来
        return b;
    }

    private LinearLayout.LayoutParams Lp(int width, int height, float weight = 0f, int topMarginDp = 0)
    {
        var lp = new LinearLayout.LayoutParams(width, height);
        if (weight > 0) lp.Weight = weight;
        if (topMarginDp > 0) lp.TopMargin = Dp(topMarginDp);
        return lp;
    }

    private void BuildUi()
    {
        var root = new FrameLayout(this);
        root.SetBackgroundColor(Color.ParseColor("#0B0E14"));

        // ---------- 登录面板 ----------
        _loginPanel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _loginPanel.SetGravity(GravityFlags.Center);
        _loginPanel.SetPadding(Dp(24), Dp(24), Dp(24), Dp(24));

        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetBackgroundColor(Color.ParseColor("#161B26"));
        card.SetPadding(Dp(20), Dp(22), Dp(20), Dp(22));

        var logo = new TextView(this) { Text = "Watching" };
        logo.SetTextSize(Android.Util.ComplexUnitType.Sp, 26f);
        logo.SetTextColor(Color.ParseColor("#E6EAF2"));
        logo.SetTypeface(null, TypefaceStyle.Bold);
        card.AddView(logo);

        var sub = new TextView(this) { Text = "安卓手机客户端 · 连接电脑服务端查看屏幕" };
        sub.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        sub.SetTextColor(Color.ParseColor("#98A2B3"));
        card.AddView(sub, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 6));

        // 收藏的服务端：点开选一台，自动填 IP / 端口 / 密码（连成功一次就会自动记住）
        _savedButton = FlatButton("收藏 ▾");
        _savedButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        _savedButton.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
        _savedButton.Click += (_, _) => ShowServerPicker();
        card.AddView(_savedButton, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 14));
        card.AddView(Label(this, "服务端 IP 地址"), Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 18));
        _hostBox = Field("例如 192.168.1.8");
        _hostBox.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri;
        card.AddView(_hostBox, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 6));

        card.AddView(Label(this, "端口"), Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 12));
        _portBox = Field("8899");
        _portBox.InputType = Android.Text.InputTypes.ClassNumber;
        _portBox.Text = "8899";
        card.AddView(_portBox, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 6));

        card.AddView(Label(this, "访问密码（没设置就留空）"), Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 12));
        _pwdBox = Field("服务端未开启访问密码时留空");
        _pwdBox.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword;
        card.AddView(_pwdBox, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 6));

        _rememberBox = new CheckBox(this) { Text = "记住这个地址", Checked = true };
        _rememberBox.SetTextColor(Color.ParseColor("#E6EAF2"));
        card.AddView(_rememberBox, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 12));

        _connectButton = new Button(this) { Text = "开始观看" };
        _connectButton.SetTextColor(Color.White);
        _connectButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        _connectButton.SetBackgroundColor(Color.ParseColor("#3B82F6"));
        _connectButton.SetAllCaps(false);
        _connectButton.Click += (_, _) => Connect();

        // 「搜索服务端」：UDP 广播自动找，不用手抄 IP
        _searchButton = new Button(this) { Text = "搜索局域网服务端" };
        _searchButton.SetTextColor(Color.ParseColor("#E6EAF2"));
        _searchButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        _searchButton.SetBackgroundColor(Color.ParseColor("#232A36"));
        _searchButton.SetAllCaps(false);
        _searchButton.Click += async (_, _) => await SearchServersAsync();

        var buttonRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var connectLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 1f };
        buttonRow.AddView(_connectButton, connectLp);
        var searchLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 1f };
        searchLp.LeftMargin = Dp(8);
        buttonRow.AddView(_searchButton, searchLp);
        card.AddView(buttonRow, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 8));

        _loginStatus = new TextView(this) { Text = "" };
        _loginStatus.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        _loginStatus.SetTextColor(Color.ParseColor("#FCA5A5"));
        card.AddView(_loginStatus, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 10));

        var hint = new TextView(this)
        {
            Text = "提示：手机和电脑要在同一个 WiFi 下。不知道 IP 就点「搜索局域网服务端」；\n" +
                   "地址也可以直接写 192.168.1.8:8899。连不上时请检查服务端是否已放行防火墙。"
        };
        hint.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        hint.SetTextColor(Color.ParseColor("#5B6675"));
        card.AddView(hint, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 10));

        var cardWrap = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        _loginPanel.AddView(card, cardWrap);
        root.AddView(_loginPanel, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // ---------- 观看面板 ----------
        // 用 TouchRelayLayout 而不是裸 FrameLayout：任何一次触摸（画面/顶栏/圆点）都要重置
        // 「顶栏 3 秒后自动隐藏」的计时器，普通 FrameLayout 拦不到子控件的触摸。
        _viewerPanel = new TouchRelayLayout(this);
        _viewerPanel.SetBackgroundColor(Color.Black);
        _viewerPanel.Visibility = ViewStates.Gone;
        ((TouchRelayLayout)_viewerPanel).Touched += PokeHud;

        _image = new ScreenImageView(this);
        _image.DoubleTapped += ToggleImmersive;
        // 控制模式下：单指当鼠标，双指当滚轮/缩放
        _image.RemoteTouchHandler = e => OnRemoteTouch(e, false);
        _image.RemoteMultiTouchHandler = e => OnRemoteTouch(e, true);
        _image.RemoteGestureCancel = OnRemoteGestureCancel;
        _viewerPanel.AddView(_image, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 顶部信息条
        _hud = BuildHud();
        _viewerPanel.AddView(_hud, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));

        // 顶栏淡出后的「小圆点」：右下角，点一下把顶栏叫回来
        _hudDot = BuildHudDot();
        var dotLp = new FrameLayout.LayoutParams(Dp(36), Dp(36),
            GravityFlags.Bottom | GravityFlags.Right);
        dotLp.RightMargin = Dp(12);
        dotLp.BottomMargin = Dp(12);
        _viewerPanel.AddView(_hudDot, dotLp);

        root.AddView(_viewerPanel, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 录屏回放页（盖在最上层，默认隐藏）
        _recordings = new RecordingView(this);
        _recordings.CloseRequested += () => _recordings.Close();
        root.AddView(_recordings, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 服务端文件浏览页（同样盖在最上层，默认隐藏）
        _files = new FileBrowserView(this);
        _files.CloseRequested += () => _files.Close();
        root.AddView(_files, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // #16 任务管理器 / 窗口管理器（同样盖在最上层，默认隐藏）
        _tasks = new TaskManagerView(this);
        _tasks.CloseRequested += () => _tasks.Close();
        root.AddView(_tasks, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _windows = new WindowManagerView(this);
        _windows.CloseRequested += () => _windows.Close();
        root.AddView(_windows, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 连接页右上角的 Debug 开关（#14/#21）
        _debugBar = BuildDebugToggle();
        var debugLp = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.Right);
        debugLp.TopMargin = Dp(10);
        debugLp.RightMargin = Dp(12);
        root.AddView(_debugBar, debugLp);

        // #35 捐赠作者：连接页右下角一个低调的小字入口（连上以后和 Debug 开关一起收起）
        _donateButton = BuildDonateEntry();
        var donateLp = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.Right);
        donateLp.BottomMargin = Dp(14);
        donateLp.RightMargin = Dp(12);
        root.AddView(_donateButton, donateLp);

        // 屏幕键盘（#15）：全屏覆盖层，默认隐藏
        _keyPanel = new KeyboardPanel(this);
        _keyPanel.Send += msg => _client?.Send(msg);
        _keyPanel.CloseRequested += () => _keyPanel.Close();
        root.AddView(_keyPanel, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 弹确认框时压在所有控件上的遮罩（默认隐藏）：把点击全部吃掉。
        // AlertDialog 本身是另一个窗口、已经模态；这层是额外保险，避免确认框
        // 显示期间还能点到「开始观看」。
        _debugMask = new View(this) { Clickable = true, Focusable = true };
        _debugMask.SetBackgroundColor(Color.ParseColor("#B3000000"));
        _debugMask.Visibility = ViewStates.Gone;
        root.AddView(_debugMask, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        SetContentView(root);   // 键盘面板 / 遮罩也要挂到同一个 root 上

        SyncDebugSwitch();
    }

    // ---------------- Debug 开关（#14/#21） ----------------

    /// <summary>连接页右上角的「Debug」开关。</summary>
    private View BuildDebugToggle()
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetPadding(Dp(10), Dp(2), Dp(2), Dp(2));

        var bg = new GradientDrawable();
        bg.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
        bg.SetCornerRadius(Dp(14));
        bg.SetColor(Color.ParseColor("#CC161B26"));
        bg.SetStroke(Dp(1), Color.ParseColor("#332A3341"));
        bar.Background = bg;

        _debugLabel = new TextView(this) { Text = "Debug" };
        _debugLabel.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _debugLabel.SetTextColor(Color.ParseColor("#98A2B3"));
        _debugLabel.Clickable = true;
        _debugLabel.Click += (_, _) => _debugSwitch.Checked = !(_debugSwitch?.Checked ?? false);

        // #17「⭱ 更新」：紧挨着 Debug 开关（连接页右上角）。
        // 样式跟着这排小控件走：透明底、12sp、半透明，尽量不占地方。
        _updateButton = new Button(this) { Text = "⭱ 更新" };
        _updateButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _updateButton.SetTextColor(Color.ParseColor("#98A2B3"));
        _updateButton.SetAllCaps(false);
        _updateButton.SetMinWidth(0);
        _updateButton.SetMinimumWidth(0);
        _updateButton.SetMinHeight(0);
        _updateButton.SetMinimumHeight(0);
        _updateButton.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
        _updateButton.SetBackgroundColor(Color.Transparent);
        _updateButton.Click += (_, _) => ShowUpdateDialog();
        bar.AddView(_updateButton);

        bar.AddView(_debugLabel);

        _debugSwitch = new Switch(this);
        var swLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        swLp.LeftMargin = Dp(4);
        bar.AddView(_debugSwitch, swLp);

        _debugSwitch.CheckedChange += (_, e) => OnDebugSwitchChanged(e.IsChecked);
        return bar;
    }

    /// <summary>开关状态变化：打开要先确认，关闭直接生效。</summary>
    private void OnDebugSwitchChanged(bool wanted)
    {
        if (!_debugSwitchReady) return;     // SyncDebugSwitch 改状态时不弹框

        if (!wanted)
        {
            ApplyDebugMode(false);
            return;
        }

        ConfirmEnableDebug();
    }

    /// <summary>
    /// 打开 Debug 前的确认框：必须点「打开」或「取消」才能继续
    /// （SetCancelable(false)：点空白、按返回键都关不掉），
    /// 期间遮罩盖住连接页，其它控件点不动。
    /// </summary>
    private void ConfirmEnableDebug()
    {
        SetUiBlocked(true);

        var dialog = new AlertDialog.Builder(this)
            .SetTitle("打开 Debug 模式？")
            .SetMessage(
                "会记录非常详细的日志，包含：\n" +
                "· 画面信息：每一帧的序号、大小、整帧 / 增量\n" +
                "· 网络信息：每一条控制消息、按键、画质设置\n" +
                "· 连接状态与错误\n\n" +
                "日志只写在 App 私有目录（不进「下载」）：\n" + DebugMode.LogPath +
                "\n\n排查完记得关掉，Debug 期间耗电和存储占用都会增加。")
            .SetPositiveButton("打开", (_, _) =>
            {
                ApplyDebugMode(true);
                SetUiBlocked(false);
            })
            .SetNegativeButton("取消", (_, _) =>
            {
                SyncDebugSwitch();      // 开关弹回去
                SetUiBlocked(false);
            })
            .SetCancelable(false)
            .Create();

        _debugDialog = dialog;
        dialog.DismissEvent += (_, _) =>
        {
            if (ReferenceEquals(_debugDialog, dialog)) _debugDialog = null;
            SetUiBlocked(false);
        };
        dialog.Show();
    }

    /// <summary>真正切换 Debug 并记住选择（SharedPreferences 键名 debugMode）。</summary>
    private void ApplyDebugMode(bool on)
    {
        DebugMode.Enabled = on;
        _prefs.Edit().PutBoolean(DebugPrefKey, on).Apply();

        if (on)
        {
            DebugMode.Write("DEBUG",
                $"设备 {Build.Manufacturer} {Build.Model} · Android {Build.VERSION.Release} " +
                $"(API {(int)Build.VERSION.SdkInt}) · 日志 {DebugMode.LogPath}");
        }

        SyncDebugSwitch();

        Toast.MakeText(this,
            on ? "Debug 已开启，日志：" + DebugMode.LogPath : "Debug 已关闭",
            on ? ToastLength.Long : ToastLength.Short).Show();
    }

    /// <summary>把开关 / 文字颜色同步成 DebugMode.Enabled（启动恢复、取消时用）。</summary>
    private void SyncDebugSwitch()
    {
        _debugSwitchReady = false;
        try
        {
            if (_debugSwitch != null) _debugSwitch.Checked = DebugMode.Enabled;
            if (_debugLabel != null)
                _debugLabel.SetTextColor(Color.ParseColor(DebugMode.Enabled ? "#3B82F6" : "#98A2B3"));
        }
        finally
        {
            _debugSwitchReady = true;
        }
    }

    /// <summary>
    /// 确认框显示期间把界面「关掉」：遮罩吃掉所有点击，顺手禁用连接页上的可交互控件。
    /// 取消 / 关闭后原样恢复。
    /// </summary>
    private void SetUiBlocked(bool blocked)
    {
        if (_debugMask != null)
            _debugMask.Visibility = blocked ? ViewStates.Visible : ViewStates.Gone;

        var widgets = new View[]
        {
            _hostBox, _portBox, _pwdBox, _rememberBox, _connectButton, _searchButton,
            _savedButton, _debugSwitch, _debugLabel
        };

        foreach (var widget in widgets)
        {
            if (widget != null) widget.Enabled = !blocked;
        }
    }

    // ---------------- 检查更新（#17） ----------------

    /// <summary>右上角「⭱ 更新」：弹检查更新对话框（手动入口，永远立即查）。</summary>
    private void ShowUpdateDialog()
    {
        try
        {
            new UpdateDialog(this).Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "打开检查更新失败: " + ex.Message);
            Toast.MakeText(this, "打开检查更新失败", ToastLength.Short).Show();
        }
    }

    // ---------------- 捐赠作者（#35） ----------------

    /// <summary>连接页右下角的「❤ 捐赠」：11sp、暗色、透明底，尽量不抢「开始观看」的视觉。</summary>
    private Button BuildDonateEntry()
    {
        var button = new Button(this) { Text = "❤ 捐赠" };
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        button.SetTextColor(Color.ParseColor("#98A2B3"));
        button.SetAllCaps(false);
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetMinHeight(0);
        button.SetMinimumHeight(0);
        button.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        button.SetBackgroundColor(Color.Transparent);
        button.Click += (_, _) => ShowDonateDialog();
        return button;
    }

    /// <summary>#35「❤ 捐赠」：弹捐赠对话框（三页收款码，图是内嵌资源，不联网、不影响连接）。</summary>
    private void ShowDonateDialog()
    {
        try
        {
            new DonateDialog(this).Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "打开捐赠对话框失败: " + ex.Message);
            Toast.MakeText(this, "打开捐赠失败", ToastLength.Short).Show();
        }
    }

    /// <summary>
    /// 启动 3 秒后在后台静默查一次（24 小时内只查一次，记录在 SharedPreferences）。
    /// 查到新版本只把按钮文字改成「⭱ 新版」+ 一个 Toast，不弹窗、不打断。
    /// 网络失败完全静默。
    /// </summary>
    private void ScheduleUpdateCheck()
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long last = _prefs.GetLong(UpdateCheckPrefKey, 0);
            if (last > 0 && now - last < 24L * 60 * 60 * 1000) return;

            // 先记下来：失败也记，免得每次启动都去撞一次 gitee 的限流
            _prefs.Edit().PutLong(UpdateCheckPrefKey, now).Apply();

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000).ConfigureAwait(false);

                    var check = await UpdateChecker.CheckAsync(this).ConfigureAwait(false);
                    if (check == null || !check.Ok || !check.HasUpdate || check.Asset == null) return;

                    RunOnUiThread(() =>
                    {
                        if (IsFinishing || IsDestroyed) return;
                        if (_updateButton != null)
                        {
                            _updateButton.Text = "⭱ 新版";
                            _updateButton.SetTextColor(Color.ParseColor("#86EFAC"));
                        }
                        Toast.MakeText(this,
                            $"发现新版本 {check.LatestVersion}（当前 {check.LocalVersion}），点右上角「⭱」更新",
                            ToastLength.Long).Show();
                    });
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, "自动检查更新失败（忽略）: " + ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "安排检查更新失败（忽略）: " + ex.Message);
        }
    }

    private View BuildHud()
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bar.SetBackgroundColor(Color.ParseColor("#CC0B0E14"));
        bar.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));
        bar.Alpha = 0.86f;   // 顶栏也半透明，横竖屏都尽量少挡画面

        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);

        _statusText = new TextView(this) { Text = "连接中…" };
        _statusText.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        _statusText.SetTextColor(Color.ParseColor("#E6EAF2"));
        top.AddView(_statusText, Lp(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 1f));

        _qualityButton = FlatButton("画质:中");
        _qualityButton.Click += (_, _) => CycleQuality();
        top.AddView(_qualityButton, Lp(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        var fit = FlatButton("适应");
        fit.Click += (_, _) => { _image.FitToScreen = true; };
        top.AddView(fit, Lp(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        _fullscreenButton = FlatButton("全屏");
        _fullscreenButton.Click += (_, _) => ToggleImmersive();
        top.AddView(_fullscreenButton);

        var exit = FlatButton("断开");
        exit.SetTextColor(Color.ParseColor("#FCA5A5"));
        exit.Click += (_, _) => Disconnect();
        top.AddView(exit);

        bar.AddView(top);

        // 第二行：远程控制开关 + 键盘
        var ctrlRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        ctrlRow.SetGravity(GravityFlags.CenterVertical);

        _controlButton = FlatButton("控制:关");
        _controlButton.Click += (_, _) => ToggleControl();
        ctrlRow.AddView(_controlButton, Lp(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        // 自定义屏幕键盘（#15）：直接发键码给服务端，方向键 / F1~F12 / Ctrl 组合都能发
        _screenKeyButton = FlatButton("⌨ 键盘");
        _screenKeyButton.Visibility = ViewStates.Gone;
        _screenKeyButton.Click += (_, _) => OpenKeyboardPanel();
        ctrlRow.AddView(_screenKeyButton);

        // 系统输入法：用来打中文 / 表情（只能上屏字符，发不出方向键）
        _keyboardButton = FlatButton("输入法");
        _keyboardButton.Visibility = ViewStates.Gone;
        _keyboardButton.Click += (_, _) => ShowSoftKeyboard();
        ctrlRow.AddView(_keyboardButton);

        // 横竖屏三态：跟随系统 → 锁竖屏 → 锁横屏
        _rotateButton = FlatButton("旋转:跟随");
        _rotateButton.Click += (_, _) => CycleOrientation();
        ctrlRow.AddView(_rotateButton);

        // 录屏回放（服务端只录，这里只读）
        _recButton = FlatButton("📼 录屏");
        _recButton.Click += (_, _) => OpenRecordings();
        ctrlRow.AddView(_recButton);

        // 服务端文件（盘符 / 目录 / 预览 / 下载到「下载/Watching」）
        var filesButton = FlatButton("📁 文件");
        filesButton.Click += (_, _) => OpenFiles();
        ctrlRow.AddView(filesButton);

        // 实时听服务端麦克风（可选听哪台录音设备）
        var audioButton = FlatButton("🔊 声音");
        audioButton.Click += (_, _) => ShowAudioDialog();
        ctrlRow.AddView(audioButton);

        // 对讲（#19）：把手机麦克风的声音送到服务端（要服务端在「设置 → 对讲」里开，
        // 第一次点还要给录音权限）。再点一次就关，绝不留后台偷录。
        _talkButton = FlatButton("🎤 对讲");
        _talkButton.Click += (_, _) => ToggleTalk();
        ctrlRow.AddView(_talkButton);

        // 远程命令（服务端第一次会弹窗确认，之后永久信任）
        var execButton = FlatButton("⌨ 命令");
        execButton.Click += (_, _) => ShowExecDialog();
        ctrlRow.AddView(execButton);

        // 本机截图到「下载」（#25）
        var shotButton = FlatButton("📷 截图");
        shotButton.Click += (_, _) => SaveScreenshot();
        ctrlRow.AddView(shotButton);

        _controlHint = new TextView(this) { Text = "" };
        _controlHint.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _controlHint.SetTextColor(Color.ParseColor("#98A2B3"));
        ctrlRow.AddView(_controlHint, Lp(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 1f));

        bar.AddView(ctrlRow);

        // 第三行：#16 任务管理器 / 窗口管理器。
        // 单独一行而不是塞进上面那行 —— 上面已经有「控制/旋转/录屏/文件/声音/对讲/命令/截图」
        // 8 个按钮，竖屏一行根本放不下，再加两个会把「📷 截图」直接挤到屏幕外。
        // 也不收进「⋮ 工具」菜单：这两个是常用的，收进菜单要多点一次（顶栏反正 3 秒就自己淡出）。
        var toolsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        toolsRow.SetGravity(GravityFlags.CenterVertical);

        // 服务端进程列表：切换到前台 / 最小化 / 结束进程
        var tasksButton = FlatButton("📋 任务");
        tasksButton.Click += (_, _) => OpenTasks();
        toolsRow.AddView(tasksButton);

        // 服务端窗口列表：置顶 / 显示隐藏 / 移动缩放 / 关闭
        var windowsButton = FlatButton("🗔 窗口");
        windowsButton.Click += (_, _) => OpenWindows();
        toolsRow.AddView(windowsButton);

        bar.AddView(toolsRow);

        // 隐藏的输入框：控制模式下点「键盘」聚焦它，用输入法打字
        _keyInput = new EditText(this);
        _keyInput.SetSingleLine(true);
        _keyInput.SetTextColor(Color.Transparent);
        _keyInput.SetBackgroundColor(Color.Transparent);
        _keyInput.SetCursorVisible(false);
        _keyInput.Focusable = true;
        _keyInput.FocusableInTouchMode = true;   // 隐藏输入框必须能在触摸模式下拿焦点，否则输入法弹不出来
        _keyInput.ImeOptions = Android.Views.InputMethods.ImeAction.Done;
        _keyInput.AddTextChangedListener(new KeyWatcher(this));
        // 退格 / 回车 / Tab 不会产生文字变化，TextWatcher 收不到，必须单独听按键。
        // 以前只有 TextWatcher，所以手机上按退格没有任何反应（README 里写的「支持退格、回车」是假的）。
        _keyInput.KeyPress += OnKeyInputKeyPress;
        _keyInput.EditorAction += (_, e) =>
        {
            if (!_controlMode || _client == null) return;
            if (e.ActionId == Android.Views.InputMethods.ImeAction.Done ||
                e.ActionId == Android.Views.InputMethods.ImeAction.Go ||
                e.ActionId == Android.Views.InputMethods.ImeAction.Send ||
                e.ActionId == Android.Views.InputMethods.ImeAction.Next)
            {
                _client.Send(new ClientMessage { Type = "input", Kind = "key", Key = "enter" });
                e.Handled = true;
            }
        };
        var hiddenLp = new LinearLayout.LayoutParams(2, 2);
        bar.AddView(_keyInput, hiddenLp);

        _detailText = new TextView(this) { Text = "" };
        _detailText.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _detailText.SetTextColor(Color.ParseColor("#98A2B3"));
        bar.AddView(_detailText, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 4));

        return bar;
    }

    // ---------------- 连接 ----------------

    private void RestorePrefs()
    {
        // Debug 开关（#14/#21）：上次开着就继续保持开
        DebugMode.Enabled = _prefs.GetBoolean(DebugPrefKey, false);
        SyncDebugSwitch();

        if (_prefs.GetBoolean("remember", true))
        {
            _hostBox.Text = _prefs.GetString("host", "") ?? "";
            _portBox.Text = _prefs.GetString("port", "8899") ?? "8899";
            _pwdBox.Text = _prefs.GetString("pwd", "") ?? "";
            _rememberBox.Checked = true;
        }
        else
        {
            _rememberBox.Checked = false;
        }
    }

    private void SavePrefs(string host, int port, string pwd)
    {
        var editor = _prefs.Edit();
        if (_rememberBox.Checked)
        {
            editor.PutBoolean("remember", true);
            editor.PutString("host", host);
            editor.PutString("port", port.ToString());
            editor.PutString("pwd", pwd ?? "");
        }
        else
        {
            editor.PutBoolean("remember", false);
        }
        editor.Apply();
    }

    /// <summary>
    /// 搜索局域网里的服务端（UDP 广播）。只找到一个就直接填上，多个则弹列表让用户选。
    /// </summary>
    private async Task SearchServersAsync()
    {
        if (_searching) return;
        _searching = true;

        try
        {
            _searchButton.Enabled = false;
            _searchButton.Text = "搜索中…";
            _loginStatus.SetTextColor(Color.ParseColor("#98A2B3"));
            _loginStatus.Text = "正在局域网内搜索服务端…";

            int port = int.TryParse((_portBox.Text ?? "8899").Trim(), out var p) && p > 0 ? p : 8899;
            var servers = await UdpDiscovery.SearchAsync(this, port, 3500);

            // 搜到的服务端顺手进收藏（名字用服务端自己的机器名），下次不用再搜
            if (servers.Count > 0)
            {
                foreach (var found in servers)
                    _saved = _serverBook.Remember(found.MachineName, found.Host, found.Port, "");
                RefreshSavedButton();
            }

            if (servers.Count == 0)
            {
                _loginStatus.SetTextColor(Color.ParseColor("#FCA5A5"));
                _loginStatus.Text = "没搜到服务端。请确认：①服务端已启动 ②同一个 WiFi " +
                                    "③服务端已放行防火墙（托盘右键 → 网络自检 → 一键放行）";
                return;
            }

            if (servers.Count == 1)
            {
                var s = servers[0];
                _hostBox.Text = s.Host;
                _portBox.Text = s.Port.ToString();
                _loginStatus.SetTextColor(Color.ParseColor("#86EFAC"));
                _loginStatus.Text = $"找到 {s.MachineName}（{s.Host}:{s.Port}），正在连接…";
                Connect();
                return;
            }

            _loginStatus.SetTextColor(Color.ParseColor("#86EFAC"));
            _loginStatus.Text = $"找到 {servers.Count} 个服务端，请选择：";

            var labels = servers.Select(s => s.Describe()).ToArray();
            new AlertDialog.Builder(this)
                .SetTitle("选择要连接的服务端")
                .SetItems(labels, (_, args) =>
                {
                    var s = servers[args.Which];
                    _hostBox.Text = s.Host;
                    _portBox.Text = s.Port.ToString();
                    _loginStatus.Text = $"已选择 {s.Host}:{s.Port}";
                    Connect();
                })
                .SetNegativeButton("取消", (_, _) => { })
                .Show();
        }
        catch (Exception ex)
        {
            _loginStatus.SetTextColor(Color.ParseColor("#FCA5A5"));
            _loginStatus.Text = "搜索失败：" + ex.Message;
            Log.Warn(Tag, "搜索失败: " + ex);
        }
        finally
        {
            _searching = false;
            _searchButton.Enabled = true;
            _searchButton.Text = "搜索局域网服务端";
        }
    }

    private void Connect()
    {
        var raw = (_hostBox.Text ?? "").Trim();
        var portText = (_portBox.Text ?? "8899").Trim();
        var pwd = _pwdBox.Text ?? "";

        if (raw.Length == 0)
        {
            _loginStatus.Text = "请输入服务端 IP 地址";
            return;
        }

        raw = raw.Replace("http://", "").Replace("https://", "").Replace("ws://", "").TrimEnd('/');
        if (raw.Contains('/')) raw = raw.Substring(0, raw.IndexOf('/'));

        string host = raw;
        if (raw.Contains(':'))
        {
            var parts = raw.Split(':');
            host = parts[0];
            if (parts.Length > 1 && parts[1].Length > 0) portText = parts[1];
        }

        if (!int.TryParse(portText, out int port) || port <= 0 || port > 65535)
        {
            _loginStatus.Text = "端口不正确";
            return;
        }

        _loginStatus.Text = "";
        SavePrefs(host, port, pwd);

        _loginPanel.Visibility = ViewStates.Gone;
        _viewerPanel.Visibility = ViewStates.Visible;
        if (_debugBar != null) _debugBar.Visibility = ViewStates.Gone;   // Debug 开关只在连接页
        if (_donateButton != null) _donateButton.Visibility = ViewStates.Gone;   // 捐赠入口也只在连接页
        _image.FitToScreen = true;
        SetHud(true);
        _wasWatching = true;

        StartClient(host, port, pwd);
    }

    private void Disconnect(bool keepUi = false)
    {
        ReleaseRemoteButton();

        try { _recordings?.Close(); } catch { }
        try { _files?.Close(); } catch { }       // 断开就别留着文件页
        try { _tasks?.Close(); } catch { }       // #16 任务管理器页：关掉、取消请求、清空列表
        try { _windows?.Close(); } catch { }     // #16 窗口管理器页：同上
        try { _keyPanel?.Close(); } catch { }   // 屏幕键盘还按着的键先补松
        StopListening();
        StopTalking();                          // 断开就别再录麦克风了（隐私）
        try { _execDialog?.Dismiss(); } catch { }
        _execDialog = null;
        _execId = null;

        if (_client != null)
        {
            _client.StateChanged -= OnStateChanged;
            _client.FrameReceived -= OnFrame;
            _client.StatsUpdated -= OnStats;
            _client.MessageReceived -= OnMessage;
            _client.Dispose();
            _client = null;
        }

        if (!keepUi)
        {
            // 只有用户主动断开才退出沉浸式；自动重连（切后台再回来）不该把全屏弄没
            ExitImmersive();
            _wasWatching = false;
            _viewerPanel.Visibility = ViewStates.Gone;
            _loginPanel.Visibility = ViewStates.Visible;
            if (_debugBar != null) _debugBar.Visibility = ViewStates.Visible;
            if (_donateButton != null) _donateButton.Visibility = ViewStates.Visible;

            _image.SetImageDrawable(null);
            try { _composite?.Recycle(); } catch { }
            _composite = null;
            _lastDeltaRatio = 0;
            _detailBase = null;
        }
    }

    /// <summary>把还按着的左键松开（断开 / 切后台时调用，否则对方电脑会一直停在拖动状态）。</summary>
    private void ReleaseRemoteButton()
    {
        CancelLongPressWatch();
        _remoteLongPressFired = false;
        if (_client == null || !_remoteKeyDown) { _remoteKeyDown = false; return; }

        try
        {
            _client.Send(new ClientMessage
            {
                Type = "input", Kind = "up", Button = "left",
                X = _remoteCurNx, Y = _remoteCurNy
            });
        }
        catch { }
        _remoteKeyDown = false;
    }

    private void OnStateChanged(object sender, ScreenClientState state)
    {
        RunOnUiThread(() =>
        {
            switch (state)
            {
                case ScreenClientState.Connecting:
                    _statusText.Text = "连接中…";
                    break;
                case ScreenClientState.Connected:
                    _statusText.Text = "已连接";
                    break;
                case ScreenClientState.Reconnecting:
                    _statusText.Text = "已断开，正在重连…";
                    break;
                case ScreenClientState.AuthFailed:
                    _statusText.Text = "访问密码错误";
                    _loginStatus.Text = _client?.LastError ?? "访问密码不正确";
                    Disconnect();
                    _loginPanel.Visibility = ViewStates.Visible;
                    _viewerPanel.Visibility = ViewStates.Gone;
                    if (_debugBar != null) _debugBar.Visibility = ViewStates.Visible;
                    if (_donateButton != null) _donateButton.Visibility = ViewStates.Visible;
                    break;
                case ScreenClientState.Closed:
                    break;
            }

            if (state == ScreenClientState.Reconnecting && _client != null && !string.IsNullOrEmpty(_client.LastError))
                _detailText.Text = _client.LastError;
        });
    }

    private void OnMessage(object sender, ServerMessage msg)
    {
        RunOnUiThread(() =>
        {
            if (msg.Type == "welcome")
            {
                var who = string.IsNullOrEmpty(msg.MachineName) ? _client?.Host : msg.MachineName;
                _detailBase = $"服务端 {who} · 屏幕 {msg.ScreenWidth}×{msg.ScreenHeight}" +
                              (msg.RemoteControl ? " · 可远程控制" : " · 仅观看");
                UpdateDetailWithDelta();
                UpdateControlUi();
                TryRememberServer(msg.MachineName);   // 连成功一次就记住这台机器
            }
            else if (msg.Type == "state")
            {
                // 服务端开关远程控制时，客户端界面跟着更新
                UpdateControlUi();
            }
            else if (msg.Type == "error" && !string.IsNullOrEmpty(msg.Message))
            {
                _detailText.Text = msg.Message;
            }
            else if (msg.Type == "device")
            {
                // #31 #32：服务端有 U 盘 / USB 设备接入（或拔出）。
                // 用 Toast 提示即可：不打断操作，也不加任何新权限。
                var notice = DeviceNoticeText(msg);
                if (!string.IsNullOrEmpty(notice))
                {
                    Log.Info(Tag, "设备提示: " + notice);
                    Toast.MakeText(this, notice, ToastLength.Long).Show();
                }
            }
            else if (msg.Type == "exec")
            {
                UpdateExecResult(msg);
            }
        });
    }

    /// <summary>
    /// #31 #32：设备接入提示的文案 —— 和 Windows 客户端 / 服务端日志用同一套说法：
    ///   U 盘已接入：F: 我的U盘（可用 12.3 GB / 共 29.8 GB）
    ///   U 盘已拔出：F:
    ///   USB 设备已接入：USB 大容量存储设备
    /// </summary>
    private static string DeviceNoticeText(ServerMessage msg)
    {
        bool removed = string.Equals((msg.DeviceAction ?? "").Trim(), "removed", StringComparison.OrdinalIgnoreCase);
        bool drive = string.Equals((msg.DeviceKind ?? "").Trim(), "usbdrive", StringComparison.OrdinalIgnoreCase);

        if (drive)
        {
            string letter = (msg.DeviceLetter ?? "").Trim();

            if (removed) return letter.Length > 0 ? "U 盘已拔出：" + letter : "U 盘已拔出";

            var text = "U 盘已接入：" + letter;
            string label = (msg.DeviceLabel ?? "").Trim();
            if (label.Length > 0) text += " " + label;
            if (msg.DeviceTotal.HasValue && msg.DeviceTotal.Value > 0)
                text += "（可用 " + FormatBytes(msg.DeviceFree ?? 0) + " / 共 " + FormatBytes(msg.DeviceTotal.Value) + "）";
            return text;
        }

        // 其它都当 USB 设备：服务端已经兜过底（拿不到友好名就是 PnP 设备 ID）
        string name = (msg.DeviceName ?? "").Trim();
        if (name.Length == 0) name = "未知设备";
        return removed ? "USB 设备已拔出：" + name : "USB 设备已接入：" + name;
    }

    /// <summary>字节数转人能看的容量：12.3 GB / 512 MB（不变区域格式化，避免小数点变逗号）。</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "未知";

        const double Kb = 1024.0;
        const double Mb = Kb * 1024.0;
        const double Gb = Mb * 1024.0;
        const double Tb = Gb * 1024.0;

        if (bytes >= Tb) return (bytes / Tb).ToString("0.0", CultureInfo.InvariantCulture) + " TB";
        if (bytes >= Gb) return (bytes / Gb).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= Mb) return (bytes / Mb).ToString("0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / Kb).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }

    private void OnStats(object sender, StatsEventArgs stats)
    {
        _lastFps = stats.Fps;
        _lastKbps = stats.Kbps;
        _frameWidth = stats.Width;
        _frameHeight = stats.Height;
        _lastStatsTick = System.Environment.TickCount64;

        RunOnUiThread(() =>
        {
            var text = $"{stats.Fps:F0} fps · {stats.Kbps:F0} KB/s";
            if (stats.Width > 0) text += $" · {stats.Width}×{stats.Height}";
            _statusText.Text = text;
        });
    }

    private void OnFrame(object sender, FrameEventArgs e)
    {
        if (_decoding) return;
        _decoding = true;

        try
        {
            var parsed = e.Frame;
            if (parsed == null) return;

            if (!parsed.IsDelta)
            {
                // 整帧：作为新的合成基准
                var bmp = BitmapFactory.DecodeByteArray(parsed.FullJpeg, 0, parsed.FullJpeg.Length);
                if (bmp == null) return;

                var mutable = bmp.GetConfig() == Bitmap.Config.Argb8888 && bmp.IsMutable
                    ? bmp
                    : bmp.Copy(Bitmap.Config.Argb8888, true);
                if (mutable == null)
                {
                    // 内存紧张时 Copy 会返回 null，直接跳过这一帧，
                    // 不然后面在 UI 线程上取 Width 会崩
                    bmp.Recycle();
                    return;
                }
                if (!ReferenceEquals(mutable, bmp)) bmp.Recycle();

                RunOnUiThread(() =>
                {
                    if (IsFinishing || IsDestroyed) return;
                    _composite = mutable;
                    _image.SetSourceSize(mutable.Width, mutable.Height);
                    _image.SetImageBitmap(mutable);
                    UpdateDetailWithDelta();
                });
                return;
            }

            // 增量帧：把变化的分块画到基准上
            var baseBmp = _composite;
            if (baseBmp == null) return;   // 还没有基准，等关键帧

            var decoded = new System.Collections.Generic.List<(int x, int y, Bitmap bmp)>();
            foreach (var tile in parsed.Tiles)
            {
                var tb = BitmapFactory.DecodeByteArray(tile.Jpeg, 0, tile.Jpeg.Length);
                if (tb != null) decoded.Add((tile.X, tile.Y, tb));
            }
            if (decoded.Count == 0) return;

            long totalFrames = e.DeltaFrames + e.FullFrames;
            _lastDeltaRatio = totalFrames > 0 ? e.DeltaFrames / (double)totalFrames : 0;

            RunOnUiThread(() =>
            {
                try
                {
                    using var canvas = new Canvas(baseBmp);
                    using var paint = new Paint { FilterBitmap = false };
                    foreach (var (x, y, bmp) in decoded)
                    {
                        canvas.DrawBitmap(bmp, x, y, paint);
                        bmp.Recycle();
                    }
                    // 复用同一个 Bitmap 时需要通知控件重绘
                    _image.Invalidate();
                    UpdateDetailWithDelta();
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, "分块合成失败: " + ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "解码失败: " + ex.Message);
        }
        finally
        {
            _decoding = false;
        }
    }

    private void UpdateDetailWithDelta() => RefreshDetail();

    /// <summary>底部那行小字：服务端/屏幕 + 增量比例 + 🔊 正在听谁 + 🎤 对讲中。</summary>
    private void RefreshDetail()
    {
        if (_detailText == null) return;

        string baseText = _detailBase;
        if (string.IsNullOrEmpty(baseText) && _client != null && !string.IsNullOrEmpty(_client.ServerName))
            baseText = $"服务端 {_client.ServerName} · 屏幕 {_client.ScreenWidth}×{_client.ScreenHeight}";

        var text = baseText ?? "";
        if (_lastDeltaRatio > 0.01) text += $" · 增量 {_lastDeltaRatio:P0}";
        if (!string.IsNullOrEmpty(_listeningName)) text += " · 🔊 " + _listeningName;
        if (_talk != null && _talk.IsRunning) text += " · 🎤 对讲中";

        _detailText.Text = text;
    }

    // ---------------- 远程控制 ----------------

    /// <summary>切换「控制」开关。服务端没开远程控制时给出提示。</summary>
    private void ToggleControl()
    {
        if (_client == null) return;

        if (!_client.RemoteControlEnabled)
        {
            _controlHint.Text = "服务端未开启远程控制";
            new AlertDialog.Builder(this)
                .SetTitle("无法控制")
                .SetMessage("服务端没有开启「允许远程控制」。\n\n请在服务端那台电脑上：托盘图标右键 → 设置 → " +
                            "勾选「允许客户端远程控制本机鼠标和键盘」（需要先设置密码并验证）。")
                .SetPositiveButton("知道了", (_, _) => { })
                .Show();
            UpdateControlUi();
            return;
        }

        _controlMode = !_controlMode;
        UpdateControlUi();
        SetHud(true);   // 切模式时把顶栏叫回来；控制模式下不会被自动隐藏

        if (_controlMode)
        {
            _controlHint.Text = ControlHintText;
            _image.FitToScreen = true;   // 控制时用适应窗口，坐标最直观
        }
        else
        {
            _controlHint.Text = "";
            _remoteKeyDown = false;
            CancelLongPressWatch();
            _twoFingerActive = false;
            _twoFingerAcc = 0;
            _keyPanel?.Close();     // 控制模式关掉时，屏幕键盘也一起收（顺便松开按住的键）
            HideSoftKeyboard();
        }
    }

    private void UpdateControlUi()
    {
        if (_controlButton == null) return;

        bool allowed = _client?.RemoteControlEnabled == true;
        _controlButton.Text = !allowed ? "控制:不可用" : (_controlMode ? "控制:开" : "控制:关");
        _keyboardButton.Visibility = (_client != null && allowed) ? ViewStates.Visible : ViewStates.Gone;
        _screenKeyButton.Visibility = (_client != null && allowed) ? ViewStates.Visible : ViewStates.Gone;

        if (!allowed && _controlMode)
        {
            _controlMode = false;
        }
    }

    /// <summary>
    /// 触摸 → 鼠标事件。支持：
    ///   单指点按 = 左键单击；单指拖动 = 按住左键拖动；长按 = 右键单击；双指上下滑 = 滚轮。
    /// </summary>
    private bool OnRemoteTouch(MotionEvent e, bool allowMultiTouch)
    {
        if (!_controlMode || _client == null) return false;

        // ---------- 三指上下滑 = 滚动（固定步长，不做加速） ----------
        if (allowMultiTouch && e.PointerCount >= 3)
        {
            float midY3 = (e.GetY(0) + e.GetY(1) + e.GetY(2)) / 3f;
            switch (e.ActionMasked)
            {
                case MotionEventActions.PointerDown:
                case MotionEventActions.Move:
                    if (!_threeFingerActive)
                    {
                        _threeFingerActive = true;
                        _threeFingerLastY = midY3;
                        _threeFingerAcc = 0;
                        CancelLongPressWatch();
                        break;
                    }
                    // 固定步长：每 30px 一格滚轮，不随速度变化
                    _threeFingerAcc += _threeFingerLastY - midY3;
                    _threeFingerLastY = midY3;
                    const float ThreeNotch = 30f;
                    while (Math.Abs(_threeFingerAcc) >= ThreeNotch)
                    {
                        int step = _threeFingerAcc > 0 ? -120 : 120;
                        _threeFingerAcc -= (_threeFingerAcc > 0 ? ThreeNotch : -ThreeNotch);
                        _client.Send(new ClientMessage { Type = "input", Kind = "wheel", Delta = step });
                    }
                    break;

                case MotionEventActions.PointerUp:
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    _threeFingerActive = false;
                    _threeFingerAcc = 0;
                    break;
            }
            return true;   // 三指全部吃掉，不传给双指/缩放
        }

        // ---------- 双指上下滑 = 滚动（距离稳定时按滚动处理，明显变化时留给缩放手势） ----------
        if (allowMultiTouch && e.PointerCount >= 2)
        {
            // 只有两根手指都落在画面上才算滚动，否则还给本地缩放
            if (!_image.TryMapToImage(e.GetX(0), e.GetY(0), out _, out _)) return false;
            if (!_image.TryMapToImage(e.GetX(1), e.GetY(1), out _, out _)) return false;

            float dist = (float)Math.Sqrt((e.GetX(1) - e.GetX(0)) * (e.GetX(1) - e.GetX(0)) +
                                          (e.GetY(1) - e.GetY(0)) * (e.GetY(1) - e.GetY(0)));
            float midY = (e.GetY(0) + e.GetY(1)) / 2f;

            switch (e.ActionMasked)
            {
                case MotionEventActions.PointerDown:
                    _twoFingerActive = true;
                    _twoFingerStartDist = dist;
                    _twoFingerLastY = midY;
                    _twoFingerAcc = 0;
                    break;

                case MotionEventActions.Move:
                    if (!_twoFingerActive)
                    {
                        _twoFingerActive = true;
                        _twoFingerStartDist = dist;
                        _twoFingerLastY = midY;
                        _twoFingerAcc = 0;
                        break;
                    }

                    float ratio = _twoFingerStartDist > 1 ? dist / _twoFingerStartDist : 1f;

                    // 距离基本没变 → 当作滚动；明显变化 → 交给缩放手势
                    if (ratio > 0.85f && ratio < 1.15f)
                    {
                        // 手指上滑 = 内容跟着往上走 = 滚轮向下（和触屏直觉一致）
                        _twoFingerAcc += _twoFingerLastY - midY;
                        _twoFingerLastY = midY;

                        const float Notch = 60f;                    // 每 60px 算一格滚轮
                        if (Math.Abs(_twoFingerAcc) >= Notch)
                        {
                            int notches = (int)(_twoFingerAcc / Notch);
                            _twoFingerAcc -= notches * Notch;
                            int delta = notches > 0 ? -120 : 120;
                            for (int i = 0; i < Math.Min(Math.Abs(notches), 5); i++)
                            {
                                _client.Send(new ClientMessage
                                {
                                    Type = "input",
                                    Kind = "wheel",
                                    Delta = delta
                                });
                            }
                        }
                    }
                    else
                    {
                        // 明显缩放：让 ScreenImageView 自己处理缩放，本轮不当作滚动
                        return false;
                    }
                    break;

                case MotionEventActions.PointerUp:
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    _twoFingerActive = false;
                    _twoFingerAcc = 0;
                    break;
            }

            return true;   // 消费掉，避免本地缩放
        }

        // ---------- 单指 ----------
        // 会话已经开始之后，坐标一律夹到画面边缘（TryMapToImageClamped）：
        // 手指从画面拖到上下黑边是常事，以前这里直接 return false，
        // 结果「松手了却不发 up」→ 对方电脑左键一直按着不放，
        // 而且长按计时器没被取消，手指抬起后还会补一个莫名的右键。
        float nx, ny;
        bool mapped = _remoteTouchActive
            ? _image.TryMapToImageClamped(e.GetX(), e.GetY(), out nx, out ny)
            : _image.TryMapToImage(e.GetX(), e.GetY(), out nx, out ny);
        if (!mapped) return false;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _remoteTouchActive = true;
                _remoteCurNx = nx;
                _remoteCurNy = ny;
                _remoteDownNx = nx;
                _remoteDownNy = ny;
                _remoteMoved = 0;
                _remoteKeyDown = false;
                _remoteLongPressFired = false;
                _remoteStartX = e.GetX();
                _remoteStartY = e.GetY();

                // 只把指针移到按下点（hover），**不**发左键 down：
                // 这样单击就是「移动到该点再点一下」，拖动要等超过阈值才按下，
                // 不会一碰就把左键按住（以前正是这一点导致「单击只是移动鼠标」和误触）。
                _client.Send(new ClientMessage { Type = "input", Kind = "move", X = nx, Y = ny });
                StartLongPressWatch();
                return true;

            case MotionEventActions.Move:
                _remoteCurNx = nx;
                _remoteCurNy = ny;
                _remoteMoved = Math.Max(_remoteMoved,
                    (float)Math.Sqrt((e.GetX() - _remoteStartX) * (e.GetX() - _remoteStartX) +
                                     (e.GetY() - _remoteStartY) * (e.GetY() - _remoteStartY)));

                if (_remoteLongPressFired) return true;      // 右键/长按模式，后续由长按分支处理

                // 动了就取消长按计时（但如果长按已经生效，进入「长按拖动」而不是取消）
                if (_remoteMoved >= MoveSlop && !_longPressActive) CancelLongPressWatch();

                // 长按已生效 → 拖动 = 按住左键移动（长按拖动）
                if (_longPressActive)
                {
                    if (!_remoteKeyDown)
                    {
                        _remoteKeyDown = true;
                        _client.Send(new ClientMessage { Type = "input", Kind = "down", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });
                        ShowHint("长按拖动中…");
                    }
                    _client.Send(new ClientMessage { Type = "input", Kind = "move", X = nx, Y = ny });
                    return true;
                }

                // 位移超过阈值 → 升级成「按住左键拖动」。
                // down 要发在**起点**（_remoteDownNx/Ny），不是当前点：
                // 否则等于「先飘到别处再按下」，拖动会从错的位置开始，还会误点到别的窗口/按钮。
                if (!_remoteKeyDown && _remoteMoved >= MoveSlop)
                {
                    _remoteKeyDown = true;
                    _client.Send(new ClientMessage { Type = "input", Kind = "down", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });
                }

                _client.Send(new ClientMessage { Type = "input", Kind = "move", X = nx, Y = ny });
                return true;

            case MotionEventActions.Up:
                CancelLongPressWatch();
                _remoteTouchActive = false;

                // 长按后没拖过 → 松开才算右键单击
                if (_longPressActive)
                {
                    _longPressActive = false;
                    if (_remoteKeyDown)
                    {
                        _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = nx, Y = ny });
                        _remoteKeyDown = false;
                    }
                    else
                    {
                        _client.Send(new ClientMessage { Type = "input", Kind = "move", X = _remoteDownNx, Y = _remoteDownNy });
                        _client.Send(new ClientMessage { Type = "input", Kind = "down", Button = "right", X = _remoteDownNx, Y = _remoteDownNy });
                        _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "right", X = _remoteDownNx, Y = _remoteDownNy });
                        ShowHint("已发送右键单击");
                    }
                    return true;
                }

                _remoteLongPressFired = false;

                if (_remoteKeyDown)
                {
                    _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = nx, Y = ny });
                    _remoteKeyDown = false;
                }
                else
                {
                    // 位移小 = 单击：在**按下点**完成 down+up（不是松手点，避免点在别处）
                    _client.Send(new ClientMessage { Type = "input", Kind = "move", X = _remoteDownNx, Y = _remoteDownNy });
                    _client.Send(new ClientMessage { Type = "input", Kind = "down", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });
                    _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });

                    // 双击：300ms 内、位置相近的第二次单击 → 立刻再发一对 down+up（系统会识别成双击）
                    long nowMs = Java.Lang.JavaSystem.CurrentTimeMillis();
                    float dx = _remoteDownNx - _lastTapNx, dy = _remoteDownNy - _lastTapNy;
                    bool near = (float)Math.Sqrt(dx * dx + dy * dy) <= 0.04f;   // 约 4% 画面宽
                    if (nowMs - _lastTapMs <= 300 && near)
                    {
                        _client.Send(new ClientMessage { Type = "input", Kind = "down", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });
                        _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = _remoteDownNx, Y = _remoteDownNy });
                        ShowHint("双击");
                        _lastTapMs = 0;      // 清掉，避免三连击变成多次双击
                    }
                    else
                    {
                        _lastTapMs = nowMs;
                        _lastTapNx = _remoteDownNx;
                        _lastTapNy = _remoteDownNy;
                    }
                }
                return true;

            case MotionEventActions.Cancel:
                CancelLongPressWatch();
                _remoteTouchActive = false;
                if (_remoteKeyDown)
                {
                    _client.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = nx, Y = ny });
                    _remoteKeyDown = false;
                }
                return true;
        }

        return false;
    }

    /// <summary>单指远程操作是否正在进行（用于把坐标夹到边缘而不是直接放弃这次触摸）。</summary>
    private bool _remoteTouchActive;

    // ---- 长按 = 右键 ----

    /// <summary>长按阈值：480ms。比双击间隔(300ms)长、比单击响应(120ms)长，
    /// 又不会让人觉得"按了半天没反应"。</summary>
    private const int LongPressMs = 480;
    private const float MoveSlop = 12f;   // 手指抖动容差（8 太小，轻微抖动就会变成拖动）
    private const string ControlHintText = "点按=单击（快速两次=双击）· 拖动=按住左键 · 长按=右键/长按拖动 · 双指/三指上下滑=滚动";

    private void StartLongPressWatch()
    {
        CancelLongPressWatch();
        var handler = new Handler(Looper.MainLooper);
        _longPressRunnable = new Java.Lang.Runnable(() =>
        {
            if (!_controlMode || _client == null) return;
            if (_remoteMoved >= MoveSlop || _remoteKeyDown || _remoteLongPressFired) return;

            // 长按到点：**先不右键**，进入长按模式。
            //   - 松手 → 右键单击
            //   - 拖动 → 长按拖动（按住左键移动）
            _longPressActive = true;
            _remoteLongPressFired = true;
            VibrateShort();
            ShowHint("长按：拖动=长按拖动，松开=右键");

            handler.PostDelayed(new Java.Lang.Runnable(() =>
            {
                if (_controlHint != null && _controlMode) _controlHint.Text = ControlHintText;
            }), 1500);
        });
        handler.PostDelayed(_longPressRunnable, LongPressMs);
        _longPressHandler = handler;
    }

    private void CancelLongPressWatch()
    {
        if (_longPressHandler != null && _longPressRunnable != null)
        {
            _longPressHandler.RemoveCallbacks(_longPressRunnable);
        }
        _longPressHandler = null;
        _longPressRunnable = null;
    }

    /// <summary>第二根手指落下时调用：结束单指会话，别留下按住的左键或没取消的右键计时。</summary>
    private void OnRemoteGestureCancel()
    {
        CancelLongPressWatch();
        _remoteLongPressFired = false;

        if (_client != null && _remoteKeyDown)
        {
            _client.Send(new ClientMessage
            {
                Type = "input", Kind = "up", Button = "left",
                X = _remoteCurNx, Y = _remoteCurNy
            });
            _remoteKeyDown = false;
        }

        _twoFingerActive = true;
    }

    private void ShowHint(string text)
    {
        if (_controlHint != null) _controlHint.Text = text;
    }

    private void VibrateShort()
    {
        try
        {
            Vibrator v;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                v = (GetSystemService(VibratorManagerService) as VibratorManager)?.DefaultVibrator;
            }
            else
            {
#pragma warning disable CA1422 // API 31 之前只有 Context.VibratorService
                v = GetSystemService(VibratorService) as Vibrator;
#pragma warning restore CA1422
            }
            if (v == null) return;

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                v.Vibrate(VibrationEffect.CreateOneShot(30, 80));
            else
#pragma warning disable CA1422 // API 26 之前只有 Vibrate(long)
                v.Vibrate(30);
#pragma warning restore CA1422
        }
        catch
        {
            // 没有振动权限或无马达：静默忽略
        }
    }

    /// <summary>
    /// 「⌨ 键盘」按钮（#15）：打开自定义屏幕键盘，直接发键码给服务端。
    /// 没进控制模式时不弹，先提示（服务端没开远程控制的话发过去也会被拒）。
    /// </summary>
    private void OpenKeyboardPanel()
    {
        if (_client == null)
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        if (!_controlMode)
        {
            Toast.MakeText(this, "先打开「控制:开」才能用屏幕键盘", ToastLength.Short).Show();
            return;
        }

        HideSoftKeyboard();     // 系统输入法和屏幕键盘别抢焦点
        SetHud(true);
        _keyPanel?.Open();
    }

    private void ShowSoftKeyboard()
    {
        if (_client == null || !_client.RemoteControlEnabled) return;

        // 键盘按钮现在连接后常驻，用户可能还没开「控制」就点了它：自动帮忙开一次
        if (!_controlMode)
        {
            _controlMode = true;
            UpdateControlUi();
            SetHud(true);
            _controlHint.Text = ControlHintText;
        }

        _keyInput.Text = "";
        _keyInput.RequestFocus();
        _keyInput.RequestFocusFromTouch();
        var imm = (Android.Views.InputMethods.InputMethodManager)
            GetSystemService(Android.Content.Context.InputMethodService);
        if (imm == null) return;

        // 隐藏 EditText 只有 2x2，某些输入法用 Implicit 会拒绝弹出；
        // 延迟一拍等窗口拿到焦点后用 Forced 强弹，这是「没有小键盘」最常见的修法。
        _keyInput.Post(() =>
        {
            try
            {
                imm.ShowSoftInput(_keyInput, Android.Views.InputMethods.ShowFlags.Forced);
                imm.ToggleSoftInput(Android.Views.InputMethods.ShowFlags.Forced,
                                    Android.Views.InputMethods.HideSoftInputFlags.ImplicitOnly);
            }
            catch { }
        });
    }

    private void HideSoftKeyboard()
    {
        var imm = (Android.Views.InputMethods.InputMethodManager)GetSystemService(InputMethodService);
        imm?.HideSoftInputFromWindow(_keyInput.WindowToken, 0);
        _keyInput.ClearFocus();
    }

    /// <summary>
    /// 退格 / 回车 / Tab / 方向键：这些键不会让输入框文字变化，TextWatcher 收不到，
    /// 必须在这里单独转发（以前手机上按退格完全没反应）。
    /// </summary>
    private void OnKeyInputKeyPress(object sender, Android.Views.View.KeyEventArgs e)
    {
        if (!_controlMode || _client == null || e.Event == null) return;
        if (e.Event.Action != KeyEventActions.Down) return;

        string key = e.Event.KeyCode switch
        {
            Keycode.Del => "backspace",
            Keycode.ForwardDel => "delete",
            Keycode.Enter => "enter",
            Keycode.Tab => "tab",
            Keycode.Escape => "esc",
            Keycode.DpadUp => "up",
            Keycode.DpadDown => "down",
            Keycode.DpadLeft => "left",
            Keycode.DpadRight => "right",
            Keycode.MoveHome => "home",
            Keycode.MoveEnd => "end",
            _ => null
        };
        if (key == null) return;

        _client.Send(new ClientMessage { Type = "input", Kind = "key", Key = key });
        e.Handled = true;
    }

    /// <summary>把输入法上屏的字符发到服务端（中文、表情等也能用）。</summary>
    private sealed class KeyWatcher : Java.Lang.Object, Android.Text.ITextWatcher
    {
        private readonly MainActivity _owner;
        public KeyWatcher(MainActivity owner) => _owner = owner;

        public void AfterTextChanged(Android.Text.IEditable s)
        {
            if (!_owner._controlMode || s == null || s.Length() == 0) return;

            string text = s.ToString();
            for (int i = 0; i < text.Length; i++)
            {
                string ch = text.Substring(i, 1);
                // 空白字符发名字更稳（旧版服务端会把 " " / "\n" 裁掉）
                ch = ch switch
                {
                    " " => "space",
                    "\n" or "\r" => "enter",
                    "\t" => "tab",
                    _ => ch
                };
                _owner._client?.Send(new ClientMessage { Type = "input", Kind = "key", Key = ch });
            }
            s.Clear();
        }

        public void BeforeTextChanged(Java.Lang.ICharSequence s, int start, int count, int after) { }
        public void OnTextChanged(Java.Lang.ICharSequence s, int start, int before, int count) { }
    }

    // ---------------- 画质 / 全屏 ----------------

    private void CycleQuality()
    {
        _qualityLevel = (_qualityLevel + 1) % QualityLevels.Length;
        _qualityButton.Text = "画质:" + QualityNames[_qualityLevel];
        ApplyQuality();
    }

    private void ApplyQuality()
    {
        _client?.SendQuality(QualityLevels[_qualityLevel], FpsLevels[_qualityLevel], WidthLevels[_qualityLevel]);
    }

    private void SetHud(bool visible)
    {
        _hudVisible = visible;
        if (_hud == null) return;

        if (visible)
        {
            ShowHudNow();
            return;
        }

        _hudHidden = true;
        try { _hudHandler.RemoveCallbacks(_hudHideRunnable); } catch { }
        _hud.Visibility = ViewStates.Gone;
        if (_hudDot != null) _hudDot.Visibility = ViewStates.Gone;
    }

    // ---------------- 顶栏 3 秒自动隐藏 → 小圆点 ----------------

    private View BuildHudDot()
    {
        var dot = new View(this);
        var bg = new GradientDrawable();
        bg.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
        bg.SetColor(Color.ParseColor("#CC1B2029"));
        bg.SetStroke(Dp(1), Color.ParseColor("#4DFFFFFF"));
        dot.Background = bg;
        dot.Clickable = true;
        dot.Visibility = ViewStates.Gone;
        dot.Click += (_, _) => ShowHudNow();
        return dot;
    }

    /// <summary>任何一次触摸都调这里：把顶栏叫回来并重置 3 秒计时（控制模式不隐藏）。</summary>
    private void PokeHud()
    {
        if (_hud == null || _viewerPanel == null) return;
        if (_viewerPanel.Visibility != ViewStates.Visible) return;
        if (_recordings != null && _recordings.Visibility == ViewStates.Visible) return;

        if (_hudHidden) ShowHudNow();

        // 手指拖动时触摸事件每几毫秒一个，节流一下，别把 Handler 队列刷爆
        long now = Environment.TickCount64;
        if (now - _lastPokeTick < 400) return;
        _lastPokeTick = now;

        if (_controlMode) return;   // 控制模式要一直看得到「控制:开」

        try { _hudHandler.RemoveCallbacks(_hudHideRunnable); } catch { }
        _hudHandler.PostDelayed(_hudHideRunnable, 3000);
    }

    private void ShowHudNow()
    {
        _hudHidden = false;
        try { _hudHandler.RemoveCallbacks(_hudHideRunnable); } catch { }

        if (_hud != null)
        {
            _hud.Visibility = ViewStates.Visible;
            _hud.Animate().Alpha(0.86f).SetDuration(160);
        }
        if (_hudDot != null) _hudDot.Visibility = ViewStates.Gone;

        if (!_controlMode && _viewerPanel != null && _viewerPanel.Visibility == ViewStates.Visible)
            _hudHandler.PostDelayed(_hudHideRunnable, 3000);
    }

    private void HideHud()
    {
        if (_controlMode) return;
        if (_viewerPanel == null || _viewerPanel.Visibility != ViewStates.Visible) return;
        if (_recordings != null && _recordings.Visibility == ViewStates.Visible) return;

        _hudHidden = true;
        if (_hud != null)
        {
            _hud.Visibility = ViewStates.Visible;   // 淡出期间还得在
            _hud.Animate().Alpha(0f).SetDuration(220).WithEndAction(new Java.Lang.Runnable(() =>
            {
                if (_hudHidden && _hud != null) _hud.Visibility = ViewStates.Gone;
            }));
        }
        if (_hudDot != null) _hudDot.Visibility = ViewStates.Visible;
    }

    // ---------------- 横竖屏三态 ----------------

    private void CycleOrientation()
    {
        _orientationMode = (_orientationMode + 1) % 3;
        _prefs.Edit().PutInt("orientation", _orientationMode).Apply();
        ApplyOrientation();
    }

    private void ApplyOrientation()
    {
        switch (_orientationMode)
        {
            case 1: RequestedOrientation = ScreenOrientation.Portrait; break;
            case 2: RequestedOrientation = ScreenOrientation.Landscape; break;
            default: RequestedOrientation = ScreenOrientation.Unspecified; break;
        }

        if (_rotateButton != null)
        {
            _rotateButton.Text = "旋转:" + (_orientationMode switch
            {
                1 => "竖屏",
                2 => "横屏",
                _ => "跟随"
            });
        }
    }

    // ---------------- 多服务端收藏 ----------------

    private void RefreshSavedButton()
    {
        if (_savedButton == null) return;
        var count = _serverBook?.Load().Count ?? 0;
        _savedButton.Text = count == 0 ? "收藏 ▾（还没有）" : "收藏 ▾ (" + count + ")";
    }

    private void ShowServerPicker()
    {
        _saved = _serverBook.Load();
        RefreshSavedButton();

        if (_saved.Count == 0)
        {
            Toast.MakeText(this, "还没有收藏。连接成功一次就会自动记住，搜索到的服务端也会自动进列表。",
                ToastLength.Long).Show();
            return;
        }

        var labels = _saved.Select(s => s.Describe()).ToArray();
        new AlertDialog.Builder(this)
            .SetTitle("选择收藏的服务端")
            .SetItems(labels, (_, e) =>
            {
                if (e.Which >= 0 && e.Which < _saved.Count) FillFromSaved(_saved[e.Which]);
            })
            .SetNeutralButton("管理", (_, _) => ShowServerManager())
            .SetNegativeButton("取消", (_, _) => { })
            .Show();
    }

    private void FillFromSaved(SavedServer server)
    {
        if (server == null) return;
        _hostBox.Text = server.host;
        _portBox.Text = server.port.ToString();
        _pwdBox.Text = server.pwd ?? "";
        _loginStatus.SetTextColor(Color.ParseColor("#86EFAC"));
        _loginStatus.Text = "已填入 " + server.Describe() + "，点「开始观看」连接";
    }

    private void ShowServerManager()
    {
        var list = _serverBook.Load();
        if (list.Count == 0)
        {
            Toast.MakeText(this, "还没有收藏", ToastLength.Short).Show();
            return;
        }

        var rows = new LinearLayout(this) { Orientation = Orientation.Vertical };
        rows.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));

        AlertDialog dialog = null;
        foreach (var server in list)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);

            var text = new TextView(this) { Text = server.Describe() };
            text.SetTextColor(Color.ParseColor("#E6EAF2"));
            text.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
            row.AddView(text, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 1f });

            var remove = FlatButton("删除");
            var captured = server;
            remove.Click += (_, _) =>
            {
                _saved = _serverBook.Remove(captured);
                RefreshSavedButton();
                dialog?.Dismiss();
                ShowServerManager();
            };
            row.AddView(remove);

            rows.AddView(row, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 6));
        }

        var scroll = new ScrollView(this);
        scroll.AddView(rows);

        dialog = new AlertDialog.Builder(this)
            .SetTitle("管理收藏")
            .SetView(scroll)
            .SetNegativeButton("关闭", (_, _) => { })
            .Create();
        dialog.Show();
    }

    private void TryRememberServer(string machineName)
    {
        if (string.IsNullOrEmpty(_lastHost)) return;
        try
        {
            _saved = _serverBook.Remember(machineName, _lastHost, _lastPort, _lastPassword);
            RefreshSavedButton();
        }
        catch { }
    }

    // ---------------- 录屏回放 ----------------

    // ---------------- 远程命令 ----------------

    /// <summary>把当前画面存到「下载/Watching」（#25）。</summary>
    private void SaveScreenshot()
    {
        var bitmap = _composite;
        if (bitmap == null || bitmap.IsRecycled)
        {
            Toast.MakeText(this, "还没有画面可以截图", ToastLength.Short).Show();
            return;
        }

        // UI 线程上只做一次内存拷贝（几毫秒），PNG 压缩 + 写盘全部丢到后台线程，
        // 否则 1080p 截图会把界面卡住半秒（正好是用户点完「截图」那一下）。
        Bitmap snapshot;
        try
        {
            snapshot = bitmap.Copy(Bitmap.Config.Argb8888, false);
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, "截图失败：" + ex.Message, ToastLength.Long).Show();
            return;
        }

        if (snapshot == null)
        {
            Toast.MakeText(this, "内存不足，截图失败", ToastLength.Long).Show();
            return;
        }

        string name = "watching_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
        SaveScreenshotAsync(snapshot, name);
    }

    /// <summary>后台线程写文件；Android 7~9 先申请存储权限，授权后再存。</summary>
    private void SaveScreenshotAsync(Bitmap snapshot, string name)
    {
        // 老系统（7~9）写公共下载目录要存储权限：没授权就先问，授权成功后回调再来一次
        if (!EnsureStoragePermission(() => SaveScreenshotAsync(snapshot, name))) return;

        Toast.MakeText(this, "正在保存截图…", ToastLength.Short).Show();

        Task.Run(() =>
        {
            string saved = null;
            try { saved = AndroidSaver.SavePng(this, snapshot, name); }
            catch (Exception ex) { Log.Warn(Tag, "保存截图失败: " + ex.Message); }
            finally { try { snapshot.Recycle(); } catch { } }

            RunOnUiThread(() =>
            {
                Toast.MakeText(this,
                    saved == null ? "保存失败（检查存储权限）" : "已保存到 " + saved,
                    ToastLength.Long).Show();
            });
        });
    }

    // ---------------- 存储权限（仅 Android 7~9 需要，见 #25 / 清单里的 maxSdkVersion=28） ----------------

    private const int StoragePermissionRequest = 0x5301;

    /// <summary>权限拿到后要接着做的事（比如「先申请权限，再保存」）。</summary>
    private Action _pendingAfterPermission;

    /// <summary>
    /// 保存图片前的权限闸门。
    /// 已经有权、或系统根本不需要（Android 10+ 走 MediaStore）时返回 true，调用方直接保存；
    /// 需要申请时返回 false（这次先别保存），授权成功后会回调 afterGranted。
    /// </summary>
    public bool EnsureStoragePermission(Action afterGranted)
    {
        if (!AndroidSaver.NeedsLegacyStoragePermission(this)) return true;

        _pendingAfterPermission = afterGranted;

        try
        {
            RequestPermissions(new[] { AndroidSaver.StoragePermission }, StoragePermissionRequest);
            Toast.MakeText(this, "保存到「下载」需要存储权限，请点「允许」", ToastLength.Long).Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "申请存储权限失败: " + ex.Message);
            _pendingAfterPermission = null;
            Toast.MakeText(this, "申请存储权限失败，可能存不了图片", ToastLength.Long).Show();
        }

        return false;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Android.Content.PM.Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        // 对讲（#19）的录音权限走这里
        if (requestCode == TalkPermissionRequest)
        {
            HandleTalkPermission(grantResults);
            return;
        }

        if (requestCode != StoragePermissionRequest) return;

        bool granted = grantResults != null && grantResults.Length > 0 &&
                       grantResults[0] == Android.Content.PM.Permission.Granted;

        var pending = _pendingAfterPermission;
        _pendingAfterPermission = null;

        if (!granted)
        {
            Toast.MakeText(this,
                "没有存储权限，图片存不到「下载/Watching」。可以去系统设置里给 Watching 打开存储权限再试。",
                ToastLength.Long).Show();
            return;
        }

        try { pending?.Invoke(); }
        catch (Exception ex) { Log.Warn(Tag, "授权后继续保存失败: " + ex.Message); }
    }

    /// <summary>「命令」按钮：输入一条 cmd 命令发给服务端；服务端第一次弹窗确认，之后永久信任。</summary>
    private void ShowExecDialog()
    {
        if (_client == null)
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(20), Dp(10), Dp(20), Dp(4));

        var input = new EditText(this) { Hint = "例如：ipconfig /all" };
        input.SetSingleLine(true);
        input.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        input.SetTextColor(Color.ParseColor("#E6EAF2"));
        input.SetHintTextColor(Color.ParseColor("#5B6675"));
        input.SetBackgroundColor(Color.ParseColor("#0E1116"));
        input.SetPadding(Dp(10), Dp(10), Dp(10), Dp(10));
        box.AddView(input, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        // 超时选择（长命令：clone、编译）
        var timeoutRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        timeoutRow.SetPadding(0, Dp(8), 0, 0);
        var timeoutLabel = new TextView(this) { Text = "超时" };
        timeoutLabel.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        timeoutLabel.SetTextColor(Color.ParseColor("#98A2B3"));
        timeoutLabel.SetPadding(0, 0, Dp(8), 0);
        timeoutRow.AddView(timeoutLabel);

        var timeoutButtons = new List<Button>();
        var presets = new[] { new[] { "30 秒", "30" }, new[] { "5 分钟", "300" }, new[] { "30 分钟", "1800" } };
        _execTimeout = 30;

        foreach (var preset in presets)
        {
            int seconds = int.Parse(preset[1]);
            var b = FlatButton(preset[0]);
            b.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
            b.Click += (_, _) =>
            {
                _execTimeout = seconds;
                foreach (var other in timeoutButtons)
                {
                    bool on = other.Text == preset[0];
                    other.SetBackgroundColor(Color.ParseColor(on ? "#3B82F6" : "#232A36"));
                }
            };
            if (seconds == 30) b.SetBackgroundColor(Color.ParseColor("#3B82F6"));
            timeoutButtons.Add(b);
            var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 1f };
            lp.RightMargin = Dp(6);
            timeoutRow.AddView(b, lp);
        }
        box.AddView(timeoutRow, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        // 执行 / 历史
        var actionRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        actionRow.SetPadding(0, Dp(8), 0, 0);

        var run = FlatButton("执行");
        run.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        actionRow.AddView(run, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 1f });

        var historyButton = FlatButton("历史");
        historyButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        historyButton.Click += (_, _) => ShowExecHistory(input);
        var hLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent) { Weight = 0.55f };
        hLp.LeftMargin = Dp(6);
        actionRow.AddView(historyButton, hLp);

        run.Click += (_, _) =>
        {
            var cmd = (input.Text ?? "").Trim();
            if (cmd.Length == 0) { _execStatus.Text = "先输入要执行的命令"; return; }

            _execId = Guid.NewGuid().ToString("N").Substring(0, 8);
            _client?.Send(new ClientMessage
            {
                Type = "exec",
                ExecId = _execId,
                Command = cmd,
                TimeoutSeconds = _execTimeout
            });

            RememberExecCommand(cmd);
            _execStatus.Text = "已发送（超时 " + _execTimeout + " 秒），等待服务端处理…";
            _execOutput.Text = "";
            run.Enabled = false;
            _execRunButton = run;
        };

        box.AddView(actionRow, Lp(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 0, 0));

        _execStatus = new TextView(this) { Text = "服务端第一次会弹窗确认（按设备信任），允许后不再询问" };
        _execStatus.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _execStatus.SetTextColor(Color.ParseColor("#98A2B3"));
        _execStatus.SetPadding(0, Dp(8), 0, Dp(4));
        box.AddView(_execStatus);

        var scroll = new ScrollView(this);
        _execOutput = new TextView(this);
        _execOutput.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _execOutput.SetTextColor(Color.ParseColor("#E6EAF2"));
        _execOutput.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        _execOutput.SetTextIsSelectable(true);
        scroll.AddView(_execOutput);
        box.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(190)));

        _execDialog = new AlertDialog.Builder(this)
            .SetTitle("远程命令")
            .SetView(box)
            .SetNegativeButton("关闭", (_, _) => { })
            .Create();
        _execDialog.Show();
    }

    // ---- 命令历史（存 SharedPreferences，最新在前，最多 30 条） ----

    private const string ExecHistoryKey = "execHistory";
    private int _execTimeout = 30;

    private List<string> LoadExecHistory()
    {
        try
        {
            var json = _prefs.GetString(ExecHistoryKey, null);
            if (string.IsNullOrEmpty(json)) return new List<string>();
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch { return new List<string>(); }
    }

    private void RememberExecCommand(string command)
    {
        try
        {
            var list = LoadExecHistory();
            list.RemoveAll(x => string.Equals(x, command, StringComparison.Ordinal));
            list.Insert(0, command);
            if (list.Count > 30) list.RemoveRange(30, list.Count - 30);
            _prefs.Edit().PutString(ExecHistoryKey, System.Text.Json.JsonSerializer.Serialize(list)).Apply();
        }
        catch { }
    }

    private void ShowExecHistory(EditText input)
    {
        var list = LoadExecHistory();
        if (list.Count == 0)
        {
            Toast.MakeText(this, "还没有执行过命令", ToastLength.Short).Show();
            return;
        }

        new AlertDialog.Builder(this)
            .SetTitle("命令历史（点一条填进输入框）")
            .SetItems(list.ToArray(), (_, e) =>
            {
                input.Text = list[e.Which];
                input.SetSelection(input.Text.Length);
            })
            .SetNegativeButton("关闭", (_, _) => { })
            .Show();
    }


    private Button _execRunButton;

    private void UpdateExecResult(ServerMessage msg)
    {
        if (_execDialog == null || string.IsNullOrEmpty(_execId) || msg.ExecId != _execId) return;

        RunOnUiThread(() =>
        {
            if (_execStatus == null) return;

            switch ((msg.ExecState ?? "").ToLowerInvariant())
            {
                case "pending":
                    _execStatus.Text = "等待服务端授权…（第一次会弹窗，点「允许并永久信任」）";
                    break;
                case "running":
                    _execStatus.Text = "服务端执行中…";
                    break;
                case "denied":
                    _execStatus.Text = "被拒绝：" + (msg.Message ?? "服务端没有允许");
                    if (_execRunButton != null) _execRunButton.Enabled = true;
                    break;
                case "done":
                    _execStatus.Text = "完成 · 退出码 " + msg.ExitCode +
                                       (string.IsNullOrEmpty(msg.Message) ? "" : " · " + msg.Message);
                    var text = "";
                    if (!string.IsNullOrEmpty(msg.Output)) text += msg.Output;
                    if (!string.IsNullOrEmpty(msg.OutputError))
                        text += (text.Length > 0 ? "\n" : "") + "[错误]\n" + msg.OutputError;
                    if (_execOutput != null) _execOutput.Text = text.Length == 0 ? "（没有输出）" : text;
                    if (_execRunButton != null) _execRunButton.Enabled = true;
                    break;
            }
        });
    }

    /// <summary>「声音」按钮：正在听就提示停止；没在听就拉服务端麦克风列表让用户选。</summary>
    private async void ShowAudioDialog()
    {
        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        if (_audio != null && _audio.IsRunning)
        {
            new AlertDialog.Builder(this)
                .SetTitle("正在听服务端的声音")
                .SetMessage("声音已经从手机扬声器/耳机播出来了。")
                .SetPositiveButton("停止监听", (_, _) => StopListening())
                .SetNegativeButton("继续听", (_, _) => { })
                .Show();
            return;
        }

        Toast.MakeText(this, "正在读取服务端的录音设备…", ToastLength.Short).Show();
        try
        {
            var result = await AudioStream.GetServerDevicesAsync(_lastHost, _lastPort, _lastPassword);
            if (result.devices.Count == 0)
            {
                Toast.MakeText(this, "服务端没有可用的录音设备", ToastLength.Long).Show();
                return;
            }

            var items = result.devices.ToArray();
            new AlertDialog.Builder(this)
                .SetTitle("选择服务端的麦克风")
                .SetItems(items, (_, e) => StartListening(e.Which, items[e.Which]))
                .SetNegativeButton("取消", (_, _) => { })
                .Show();
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, "读取失败：" + ex.Message, ToastLength.Long).Show();
        }
    }

    private void StartListening(int device, string name)
    {
        if (_audio == null)
        {
            _audio = new AudioStream();
            if (!_audioHooked)
            {
                _audioHooked = true;
                _audio.StatusChanged += message => RunOnUiThread(() =>
                {
                    if (message == "已停止") { _listeningName = null; RefreshDetail(); }
                });
            }
        }

        try
        {
            _audio.Start(_lastHost, _lastPort, _lastPassword, device);
            _listeningName = name;
            RefreshDetail();
            Toast.MakeText(this, "开始监听：" + name, ToastLength.Short).Show();
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, "监听失败：" + ex.Message, ToastLength.Long).Show();
        }
    }

    private void StopListening()
    {
        try { _audio?.Stop(); } catch { }
        _listeningName = null;
        RefreshDetail();
    }

    // ---------------- 对讲（#19：手机麦克风 → 服务端） ----------------

    /// <summary>HUD「🎤 对讲」：正在说就停，没在说就先要权限、再问服务端开没开、然后开录。</summary>
    private void ToggleTalk()
    {
        if (_talk != null && _talk.IsRunning)
        {
            StopTalking();
            return;
        }

        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        // API 23+ 录音权限要运行时申请
        if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            _talkPendingStart = true;
            RequestPermissions(new[] { Android.Manifest.Permission.RecordAudio }, TalkPermissionRequest);
            return;
        }

        _ = StartTalkingAsync();
    }

    private async Task StartTalkingAsync()
    {
        if (string.IsNullOrEmpty(_lastHost)) return;

        try
        {
            // 先问服务端开没开：没开就别白开麦克风（隐私优先）
            var info = await TalkStream.GetServerInfoAsync(_lastHost, _lastPort, _lastPassword);
            if (!info.enabled)
            {
                new AlertDialog.Builder(this)
                    .SetTitle("服务端没有开启对讲")
                    .SetMessage("请在服务端电脑上打开「设置 → 对讲」，勾上「允许客户端对讲」并保存，然后再点一次「🎤 对讲」。\n\n" +
                                "（服务端默认关闭是为了隐私：不打开的话，谁也不能把声音送过去）")
                    .SetPositiveButton("知道了", (_, _) => { })
                    .Show();
                return;
            }

            if (_talk == null)
            {
                _talk = new TalkStream();
                if (!_talkHooked)
                {
                    _talkHooked = true;
                    _talk.StatusChanged += message => RunOnUiThread(() =>
                    {
                        if (!_talk.IsRunning)
                        {
                            if (_talkButton != null) _talkButton.Text = "🎤 对讲";
                            RefreshDetail();
                            if (message != "已停止" && !string.IsNullOrEmpty(message))
                                Toast.MakeText(this, message, ToastLength.Long).Show();
                        }
                    });
                    _talk.StatsChanged += (sent, dropped) => RunOnUiThread(() => RefreshDetail());
                }
            }

            if (!_talk.Start(_lastHost, _lastPort, _lastPassword, Build.Model ?? "安卓手机"))
            {
                Toast.MakeText(this, "对讲没能启动（见弹出的原因）", ToastLength.Long).Show();
                return;
            }

            if (_talkButton != null) _talkButton.Text = "🎤 对讲:开";
            RefreshDetail();

            Toast.MakeText(this, "开始对讲：服务端会放到它自己的扬声器", ToastLength.Short).Show();
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, "对讲失败：" + ex.Message, ToastLength.Long).Show();
        }
    }

    private void StopTalking()
    {
        try { _talk?.Stop(); } catch { }
        if (_talkButton != null) _talkButton.Text = "🎤 对讲";
        RefreshDetail();
    }

    /// <summary>对讲录音权限的结果（从 OnRequestPermissionsResult 里转过来）。</summary>
    private void HandleTalkPermission(Permission[] grantResults)
    {
        bool granted = grantResults != null && grantResults.Length > 0 &&
                       grantResults[0] == Permission.Granted;

        if (granted)
        {
            if (_talkPendingStart)
            {
                _talkPendingStart = false;
                _ = StartTalkingAsync();
            }
            return;
        }

        _talkPendingStart = false;
        Toast.MakeText(this,
            "没有录音权限，没法对讲。到「系统设置 → 应用 → Watching → 权限」里打开「麦克风」再试。",
            ToastLength.Long).Show();
    }

    private void OpenRecordings()
    {
        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        SetHud(true);
        _keyPanel?.Close();                                        // 键盘面板别压在录屏页上
        if (_debugBar != null) _debugBar.Visibility = ViewStates.Gone;
        _recordings?.Open(_lastHost, _lastPort, _lastPassword);
    }

    /// <summary>HUD「📁 文件」：打开服务端文件浏览页（盘符 → 目录 → 预览 / 下载）。</summary>
    private void OpenFiles()
    {
        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        SetHud(true);
        _keyPanel?.Close();                                        // 键盘面板别压在文件页上
        if (_debugBar != null) _debugBar.Visibility = ViewStates.Gone;
        _files?.Open(_lastHost, _lastPort, _lastPassword);
    }

    /// <summary>
    /// HUD「📋 任务」：打开服务端任务管理器（进程列表 → 切换前台 / 最小化 / 结束进程）。
    /// 第一次访问服务端会弹窗确认（和 📁 文件同一个访问密码）。
    /// </summary>
    private void OpenTasks()
    {
        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        SetHud(true);
        _keyPanel?.Close();                                        // 键盘面板别压在任务页上
        if (_debugBar != null) _debugBar.Visibility = ViewStates.Gone;
        _tasks?.Open(_lastHost, _lastPort, _lastPassword);
    }

    /// <summary>
    /// HUD「🗔 窗口」：打开服务端窗口管理器
    /// （置顶 / 显示隐藏 / 切换到该窗口 / 移动缩放 / 关闭窗口）。
    /// </summary>
    private void OpenWindows()
    {
        if (string.IsNullOrEmpty(_lastHost))
        {
            Toast.MakeText(this, "请先连接一台服务端", ToastLength.Short).Show();
            return;
        }

        SetHud(true);
        _keyPanel?.Close();                                        // 键盘面板别压在窗口页上
        if (_debugBar != null) _debugBar.Visibility = ViewStates.Gone;
        _windows?.Open(_lastHost, _lastPort, _lastPassword);
    }

    private void ToggleImmersive()
    {
        if (_fullscreen) ExitImmersive();
        else EnterImmersive();
    }

    private void EnterImmersive()
    {
        _fullscreen = true;
        _fullscreenButton.Text = "退出全屏";
#pragma warning disable CS0618
        Window.DecorView.SystemUiVisibility = (StatusBarVisibility)(
            SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation |
            SystemUiFlags.LayoutFullscreen | SystemUiFlags.HideNavigation |
            SystemUiFlags.Fullscreen | SystemUiFlags.ImmersiveSticky);
#pragma warning restore CS0618

        SetHud(true);
        _image.FitToScreen = true;
    }

    private void ExitImmersive()
    {
        _fullscreen = false;
        if (_fullscreenButton != null) _fullscreenButton.Text = "全屏";
#pragma warning disable CS0618
        Window.DecorView.SystemUiVisibility = StatusBarVisibility.Visible;
#pragma warning restore CS0618
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent e)
    {
        // 屏幕键盘开着时，返回键先收键盘，别一下把连接断了
        if (keyCode == Keycode.Back && _keyPanel != null && _keyPanel.Visibility == ViewStates.Visible)
        {
            _keyPanel.Close();
            return true;
        }

        // 录屏页开着时，返回键先关录屏页，别一下把连接断了
        if (keyCode == Keycode.Back && _recordings != null && _recordings.Visibility == ViewStates.Visible)
        {
            _recordings.Close();
            return true;
        }

        // 文件页同理：先关文件页
        if (keyCode == Keycode.Back && _files != null && _files.Visibility == ViewStates.Visible)
        {
            _files.Close();
            return true;
        }

        // #16 任务管理器页：先关它，别一下把连接断了
        if (keyCode == Keycode.Back && _tasks != null && _tasks.Visibility == ViewStates.Visible)
        {
            _tasks.Close();
            return true;
        }

        // #16 窗口管理器页：同上
        if (keyCode == Keycode.Back && _windows != null && _windows.Visibility == ViewStates.Visible)
        {
            _windows.Close();
            return true;
        }

        if (keyCode == Keycode.Back && _viewerPanel.Visibility == ViewStates.Visible)
        {
            if (_fullscreen) { ExitImmersive(); return true; }
            Disconnect();
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    protected override void OnPause()
    {
        base.OnPause();

        // 退到后台要停的东西：录屏播放定时器 + 声音监听（别在后台一直放声音/耗流量）
        try { _recordings?.PausePlayback(); } catch { }
        try { _files?.PauseRefresh(); } catch { }        // 文件页的 5 秒自动刷新也停掉
        try { _tasks?.PauseRefresh(); } catch { }        // 任务页的 2 秒自动刷新停掉
        try { _windows?.PauseRefresh(); } catch { }      // 窗口页的 2 秒自动刷新停掉
        try { _keyPanel?.ReleaseAllKeys(); } catch { }   // 切后台别把键一直按在对方电脑上
        StopListening();
        StopTalking();                                   // 切后台立刻停麦克风（隐私）
        try { _hudHandler?.RemoveCallbacks(_hudHideRunnable); } catch { }

        // 退到后台就断开，省电；回到前台在 OnResume 里自动重连
        if (_client != null)
        {
            _client.StateChanged -= OnStateChanged;
            _client.FrameReceived -= OnFrame;
            _client.StatsUpdated -= OnStats;
            _client.MessageReceived -= OnMessage;
            _client.Dispose();
            _client = null;
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_wasWatching && _client == null && !string.IsNullOrEmpty(_lastHost))
        {
            StartClient(_lastHost, _lastPort, _lastPassword);
        }

        // 录屏页如果还开着，把它的列表自动刷新接回来
        try { _recordings?.ResumeRefresh(); } catch { }

        // 文件页同理
        try { _files?.ResumeRefresh(); } catch { }

        // #16 任务页 / 窗口页同理
        try { _tasks?.ResumeRefresh(); } catch { }
        try { _windows?.ResumeRefresh(); } catch { }
    }

    protected override void OnDestroy()
    {
        Disconnect();
        base.OnDestroy();
    }
}
