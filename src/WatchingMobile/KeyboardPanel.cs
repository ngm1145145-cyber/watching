using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace Watching.Mobile;

/// <summary>
/// 安卓屏幕键盘（#15）：直接发键码给服务端，**不经过系统输入法**。
///
/// 为什么不用输入法：输入法只能上屏字符，发不出方向键 / F1~F12 / Ctrl 组合，
/// 而且会顶起半个屏幕、把被控电脑的画面挡住。
///
/// 协议上复用服务端已有的格式（<c>{"t":"input","kind":"key","key":"enter","ctrl":...}</c>），
/// 只多加一个可选的 <c>up</c> 标记：
///   * 手指按下 → <c>Up=false</c>，服务端只发 keydown；
///   * 手指抬起 → <c>Up=true</c>，服务端只发 keyup。
/// 老客户端不传 up，服务端照旧做「按下+抬起」的一次完整敲击，向后兼容。
///
/// 修饰键（Shift/Ctrl/Alt/Win）是**粘滞**的：按一下亮起，之后每个按键都带着它发出去，
/// 服务端在注入时自己按下/松开，不需要手机这边维护「按住的修饰键」状态
/// （网络一断也不会把对方电脑的 Ctrl 卡住）。
/// Caps 只影响字母大小写（手机这边算好再发）。
/// </summary>
public sealed class KeyboardPanel : FrameLayout
{
    private static Color ColBg => Color.ParseColor("#F00B0E13");
    private static Color ColKey => Color.ParseColor("#232A36");
    private static Color ColKeyOn => Color.ParseColor("#3B82F6");
    private static Color ColFg => Color.ParseColor("#E6EAF2");
    private static Color ColDim => Color.ParseColor("#98A2B3");

    /// <summary>往服务端发一条控制消息（由 MainActivity 接到 ScreenClient.Send）。</summary>
    public event Action<ClientMessage> Send;

    /// <summary>用户点「关闭」：由 MainActivity 负责收起来。</summary>
    public event Action CloseRequested;

    /// <summary>一个键：Base 是发给服务端的键名，Shifted 是 Shift 之后显示/发出的字符。</summary>
    private sealed class KeySpec
    {
        public Button Button;
        public string Base;
        public string Shifted;        // null = 功能键（enter/f5/left…），Shift 不改字符
        public bool IsLetter;         // 字母：Caps 也参与大小写
        public bool Repeatable;       // 按住可连发（方向键 / 退格 / 删除）
    }

    private readonly Context _ctx;
    private readonly Handler _handler = new Handler(Looper.MainLooper);
    private readonly TextView _status;
    private readonly List<KeySpec> _keys = new();
    private readonly List<(Button Button, Func<bool> Active)> _mods = new();

    /// <summary>已经按下、还没抬起的键（→ 按下那一刻真正发出去的键名与 Shift 状态）。</summary>
    private readonly Dictionary<KeySpec, (string key, bool shift)> _held = new();

    private readonly Java.Lang.Runnable _repeatTick;

    private bool _shift, _ctrl, _alt, _win, _caps;
    private KeySpec _repeatSpec;

    public KeyboardPanel(Context context) : base(context)
    {
        _ctx = context;
        SetBackgroundColor(ColBg);
        Visibility = ViewStates.Gone;
        Clickable = true;          // 挡住下面的画面，别让点击穿透到被控电脑
        Focusable = true;

        _repeatTick = new Java.Lang.Runnable(() => RepeatTick());

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(8), Dp(6), Dp(8), Dp(8));
        AddView(root, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        // ---------------- 顶栏 ----------------
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);

        var title = new TextView(context) { Text = "⌨ 屏幕键盘" };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        title.SetTypeface(null, TypefaceStyle.Bold);
        header.AddView(title);

        var tip = new TextView(context) { Text = " · 直接发键码，Shift/Ctrl/Alt/Win 为粘滞键" };
        tip.SetTextColor(ColDim);
        tip.SetTextSize(Android.Util.ComplexUnitType.Sp, 10f);
        header.AddView(tip, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        var close = FlatButton("关闭");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.AddView(close, new LinearLayout.LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent));

        root.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _status = new TextView(context);
        _status.SetTextColor(ColDim);
        _status.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _status.SetPadding(0, Dp(2), 0, Dp(2));
        root.AddView(_status, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ---------------- 键区（可上下滚，横屏一屏放得下） ----------------
        var scroll = new ScrollView(context);
        var rows = new LinearLayout(context) { Orientation = Orientation.Vertical };
        scroll.AddView(rows, new ScrollView.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        // 修饰键 + 功能键
        var r1 = Row(rows);
        AddTap(r1, "Esc", "esc", 1f);
        AddTap(r1, "Tab", "tab", 1f);
        AddModifier(r1, "Caps", () => _caps = !_caps, () => _caps, 1.05f);
        AddModifier(r1, "Shift", () => _shift = !_shift, () => _shift, 1.15f);
        AddModifier(r1, "Ctrl", () => _ctrl = !_ctrl, () => _ctrl, 1f);
        AddModifier(r1, "Alt", () => _alt = !_alt, () => _alt, 1f);
        AddModifier(r1, "Win", () => _win = !_win, () => _win, 1f);

        var r2 = Row(rows);
        AddTap(r2, "Ins", "insert", 1f);
        AddTap(r2, "Home", "home", 1.1f);
        AddTap(r2, "PgUp", "pageup", 1.1f);
        AddTap(r2, "Del", "delete", 1f, repeatable: true);
        AddTap(r2, "End", "end", 1f);
        AddTap(r2, "PgDn", "pagedown", 1.1f);
        AddTap(r2, "⌫", "backspace", 1.3f, repeatable: true);

        var r3 = Row(rows);
        for (int i = 1; i <= 6; i++) AddTap(r3, "F" + i, "f" + i, 1f);

        var r4 = Row(rows);
        for (int i = 7; i <= 12; i++) AddTap(r4, "F" + i, "f" + i, 1f);

        var r5 = Row(rows);
        AddTap(r5, "←", "left", 1f, repeatable: true);
        AddTap(r5, "↑", "up", 1f, repeatable: true);
        AddTap(r5, "↓", "down", 1f, repeatable: true);
        AddTap(r5, "→", "right", 1f, repeatable: true);

        // 数字（Shift 上档就是 ! @ # …）
        var r6 = Row(rows);
        AddChar(r6, "1", "!", false);
        AddChar(r6, "2", "@", false);
        AddChar(r6, "3", "#", false);
        AddChar(r6, "4", "$", false);
        AddChar(r6, "5", "%", false);
        AddChar(r6, "6", "^", false);
        AddChar(r6, "7", "&", false);
        AddChar(r6, "8", "*", false);
        AddChar(r6, "9", "(", false);
        AddChar(r6, "0", ")", false);

        // 字母（Shift / Caps 决定大小写）
        var r7 = Row(rows);
        foreach (var c in "qwertyuiop") AddChar(r7, c.ToString(), char.ToUpperInvariant(c).ToString(), true);

        var r8 = Row(rows);
        foreach (var c in "asdfghjkl") AddChar(r8, c.ToString(), char.ToUpperInvariant(c).ToString(), true);

        var r9 = Row(rows);
        foreach (var c in "zxcvbnm") AddChar(r9, c.ToString(), char.ToUpperInvariant(c).ToString(), true);

        // 常用符号（和 Windows 布局一致：发基础字符 + Shift 标记，上档字符由电脑自己换）
        var r10 = Row(rows);
        AddChar(r10, "`", "~", false);
        AddChar(r10, "-", "_", false);
        AddChar(r10, "=", "+", false);
        AddChar(r10, "[", "{", false);
        AddChar(r10, "]", "}", false);
        AddChar(r10, "\\", "|", false);
        AddChar(r10, ";", ":", false);
        AddChar(r10, "'", "\"", false);
        AddChar(r10, ",", "<", false);
        AddChar(r10, ".", ">", false);
        AddChar(r10, "/", "?", false);

        // 空格 + 回车
        var r11 = Row(rows);
        AddTap(r11, "空格", "space", 4f, repeatable: true);
        AddTap(r11, "⏎ Enter", "enter", 2f);

        RefreshKeyLabels();
        SetStatus("点一下发到电脑；按住方向键 / 退格 / 空格可以连发");
    }

    // ---------------- 对外接口 ----------------

    /// <summary>打开面板：清掉上一轮的修饰键和「按住的键」。</summary>
    public void Open()
    {
        ReleaseAllKeys();
        RefreshKeyLabels();
        SetStatus("点一下发到电脑；按住方向键 / 退格 / 空格可以连发");
        Visibility = ViewStates.Visible;
        BringToFront();
    }

    /// <summary>收起面板：先把还按着的键补一个「抬起」，否则对方电脑会卡在按住状态。</summary>
    public void Close()
    {
        ReleaseAllKeys();
        Visibility = ViewStates.Gone;
    }

    /// <summary>把还按着的键全部松开（断开连接 / 切后台时 MainActivity 也会调）。</summary>
    public void ReleaseAllKeys()
    {
        StopRepeat();

        if (_held.Count > 0)
        {
            foreach (var pair in new List<KeyValuePair<KeySpec, (string key, bool shift)>>(_held))
                SendKey(pair.Value.key, pair.Value.shift, down: false, announce: false);
        }
        _held.Clear();

        _shift = _ctrl = _alt = _win = _caps = false;
        RefreshKeyLabels();
    }

    // ---------------- 发键 ----------------

    private string ResolveKey(KeySpec spec, out bool shift)
    {
        shift = _shift;
        if (spec.Shifted == null) return spec.Base;   // 功能键：enter / f5 / left …

        if (spec.IsLetter)
        {
            // 大小写 = Shift XOR Caps（和真键盘一样）；大写靠 Shift 标记让服务端自己出
            bool upper = _shift ^ _caps;
            shift = upper;
            return upper ? spec.Shifted : spec.Base;
        }

        // 数字 / 符号：发基础字符 + Shift 标记 → 上档字符由 Windows 布局换出来（布局无关）
        return spec.Base;
    }

    private void SendKey(string key, bool shift, bool down, bool announce = true)
    {
        try
        {
            Send?.Invoke(new ClientMessage
            {
                Type = "input",
                Kind = "key",
                Key = key,
                Ctrl = _ctrl,
                Alt = _alt,
                Shift = shift,
                Win = _win,
                Up = !down          // false = 只按下，true = 只抬起
            });
        }
        catch
        {
        }

        if (announce && down) SetStatus("已发送：" + ModifierText() + KeyText(key));
    }

    private void PressKey(KeySpec spec)
    {
        string key = ResolveKey(spec, out bool shift);
        _held[spec] = (key, shift);
        SendKey(key, shift, down: true);

        if (spec.Repeatable) StartRepeat(spec);
    }

    private void ReleaseKey(KeySpec spec)
    {
        if (_repeatSpec == spec) StopRepeat();
        if (!_held.TryGetValue(spec, out var sent)) return;

        _held.Remove(spec);
        SendKey(sent.key, sent.shift, down: false, announce: false);
    }

    private void RepeatTick()
    {
        var spec = _repeatSpec;
        if (spec == null || Visibility != ViewStates.Visible)
        {
            _repeatSpec = null;
            return;
        }

        // 按住不放：再发一次 keydown，Windows 收到连续的 WM_KEYDOWN 就会连发
        if (_held.TryGetValue(spec, out var sent))
            SendKey(sent.key, sent.shift, down: true, announce: false);

        _handler.PostDelayed(_repeatTick, 70);
    }

    private void StartRepeat(KeySpec spec)
    {
        StopRepeat();
        _repeatSpec = spec;
        _handler.PostDelayed(_repeatTick, 420);   // 先等一下，别让轻点一下就打出好几个字
    }

    private void StopRepeat()
    {
        _repeatSpec = null;
        try { _handler.RemoveCallbacks(_repeatTick); } catch { }
    }

    // ---------------- 界面构建 ----------------

    private int Dp(float value) => (int)(value * _ctx.Resources.DisplayMetrics.Density + 0.5f);

    private Button FlatButton(string text)
    {
        var b = new Button(_ctx) { Text = text };
        b.SetTextColor(ColFg);
        b.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        b.SetBackgroundColor(ColKey);
        b.SetPadding(Dp(2), 0, Dp(2), 0);
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetAllCaps(false);
        return b;
    }

    private LinearLayout Row(LinearLayout parent, int heightDp = 36, int topMarginDp = 5)
    {
        var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        var lp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, Dp(heightDp));
        if (topMarginDp > 0) lp.TopMargin = Dp(topMarginDp);
        parent.AddView(row, lp);
        return row;
    }

    private LinearLayout.LayoutParams KeyLp(float weight)
    {
        var lp = new LinearLayout.LayoutParams(0, LayoutParams.MatchParent) { Weight = weight };
        lp.LeftMargin = Dp(3);
        return lp;
    }

    /// <summary>普通键（功能键名，如 enter / f5 / left）。</summary>
    private void AddTap(LinearLayout row, string label, string sendName, float weight = 1f, bool repeatable = false)
    {
        var b = FlatButton(label);
        var spec = new KeySpec { Button = b, Base = sendName, Repeatable = repeatable };
        _keys.Add(spec);
        HookKey(spec);
        row.AddView(b, KeyLp(weight));
    }

    /// <summary>字符键（字母 / 数字 / 符号）：Shift 时显示并发出 Shifted。</summary>
    private void AddChar(LinearLayout row, string lower, string upper, bool letter, float weight = 1f)
    {
        var b = FlatButton(lower);
        var spec = new KeySpec { Button = b, Base = lower, Shifted = upper, IsLetter = letter };
        _keys.Add(spec);
        HookKey(spec);
        row.AddView(b, KeyLp(weight));
    }

    private void AddModifier(LinearLayout row, string label, Action toggle, Func<bool> active, float weight = 1f)
    {
        var b = FlatButton(label);
        b.Click += (_, _) =>
        {
            toggle();
            RefreshKeyLabels();
            SetStatus("修饰键：" + ModifierText());
        };
        _mods.Add((b, active));
        row.AddView(b, KeyLp(weight));
    }

    /// <summary>
    /// 按下 / 抬起分开处理：用 Touch 而不是 Click —— Click 只有抬起，发不出「按住」。
    /// </summary>
    private void HookKey(KeySpec spec)
    {
        spec.Button.Touch += (_, e) =>
        {
            var ev = e.Event;
            if (ev == null) return;

            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                case MotionEventActions.PointerDown:   // 第二根手指落下也要算按下（否则双拇指打字会丢键）
                    PressKey(spec);
                    e.Handled = true;
                    break;

                case MotionEventActions.Up:
                case MotionEventActions.PointerUp:
                case MotionEventActions.Cancel:
                    ReleaseKey(spec);
                    e.Handled = true;
                    break;
            }
        };
    }

    private void RefreshKeyLabels()
    {
        foreach (var spec in _keys)
        {
            if (spec.Shifted == null) continue;
            bool upper = spec.IsLetter ? (_shift ^ _caps) : _shift;
            spec.Button.Text = upper ? spec.Shifted : spec.Base;
        }

        foreach (var (button, active) in _mods)
            button.SetBackgroundColor(active() ? ColKeyOn : ColKey);
    }

    private void SetStatus(string text)
    {
        if (_status != null) _status.Text = text;
    }

    /// <summary>「Ctrl+Shift+」这样的前缀，没有修饰键就是空串。</summary>
    private string ModifierText()
    {
        var parts = new List<string>(4);
        if (_ctrl) parts.Add("Ctrl");
        if (_alt) parts.Add("Alt");
        if (_shift) parts.Add("Shift");
        if (_win) parts.Add("Win");
        if (_caps) parts.Add("Caps");
        return parts.Count == 0 ? "" : string.Join("+", parts) + "+";
    }

    /// <summary>给用户看的键名（空格 / 回车别显示成 space / enter）。</summary>
    private static string KeyText(string key)
    {
        return key switch
        {
            "space" => "空格",
            "enter" => "Enter",
            "backspace" => "退格",
            "delete" => "Delete",
            "esc" => "Esc",
            "tab" => "Tab",
            _ => key
        };
    }
}
