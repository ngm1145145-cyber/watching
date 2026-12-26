using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Log = Android.Util.Log;

namespace Watching.Mobile;

/// <summary>
/// #17 安卓端的「检查更新」对话框（连接页右上角「⭱」按钮弹它）。
///
/// 里面按顺序显示：本地/线上版本 → 更新说明 → 更新包 → 进度条 →
/// 「下载」/「关闭」两个按钮。下载走「下载/Watching」，下完问一句要不要安装：
///   * Android 10+：MediaStore 给的 content:// URI + ACTION_VIEW 交给系统安装器；
///   * Android 7~9：没有 FileProvider（工程没引 androidx），**只提示路径**，不硬发 file:// 的
///     Intent（那会 FileUriExposedException 直接崩）。
///
/// 没有用 AlertDialog 自带的按钮，因为要自己控制「下载 → 安装」按钮文字和可用状态，
/// 自建两个按钮最省事（也就少一次 GetButton 的绑定踩坑）。
/// </summary>
public sealed class UpdateDialog
{
    private const string Tag = "Watching";

    // 和 MainActivity 一致的配色
    private const string ColorFg = "#E6EAF2";
    private const string ColorDim = "#98A2B3";
    private const string ColorAccent = "#3B82F6";
    private const string ColorOk = "#86EFAC";
    private const string ColorBad = "#FCA5A5";
    private const string ColorPanelHi = "#232A36";
    private const string ColorBox = "#0E1116";

    private readonly MainActivity _activity;

    private AlertDialog _dialog;
    private TextView _versionText;
    private TextView _statusText;
    private TextView _assetText;
    private TextView _progressText;
    private ScrollView _notesBox;
    private TextView _notesText;
    private ProgressBar _bar;
    private Button _downloadButton;

    /// <summary>更新源 3 个小按钮（Gitee / GitHub / 自动），跟 _sourceKeys 对齐。</summary>
    private System.Collections.Generic.List<Button> _sourceButtons;
    private readonly string[] _sourceKeys = { UpdateChecker.SourceGitee, UpdateChecker.SourceGithub, UpdateChecker.SourceAuto };
    private string _source = UpdateChecker.SourceGitee;

    private UpdateCheck _check;
    private CancellationTokenSource _cts;
    private ApkDownload _download;
    private bool _downloading;
    private bool _closed;

    public UpdateDialog(MainActivity activity)
    {
        _activity = activity;
        try
        {
            var prefs = _activity.GetSharedPreferences("watching", Android.Content.FileCreationMode.Private);
            _source = UpdateChecker.NormalizeSource(prefs.GetString(UpdateChecker.SourcePrefKey, UpdateChecker.SourceGitee));
        }
        catch { _source = UpdateChecker.SourceGitee; }
    }

    // ---------------- 显示 ----------------

    public void Show()
    {
        if (_activity == null || _activity.IsFinishing) return;

        try
        {
            var root = BuildView();
            _dialog = new AlertDialog.Builder(_activity).SetView(root).Create();
            _dialog.SetCanceledOnTouchOutside(true);
            _dialog.DismissEvent += (_, _) =>
            {
                _closed = true;
                try { _cts?.Cancel(); } catch { }
            };
            _dialog.Show();

            // 打开就查（手动入口永远立即查）
            _ = StartCheckAsync();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "打开检查更新对话框失败: " + ex.Message);
            Toast.MakeText(_activity, "打开检查更新失败", ToastLength.Short).Show();
        }
    }

    private View BuildView()
    {
        var root = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(20), Dp(16), Dp(20), Dp(8));

        var title = new TextView(_activity) { Text = "检查更新" };
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 17f);
        title.SetTextColor(Color.ParseColor(ColorFg));
        title.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(title);

        _versionText = new TextView(_activity) { Text = "本地版本 " + UpdateChecker.LocalVersion(_activity) };
        _versionText.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _versionText.SetTextColor(Color.ParseColor(ColorDim));
        _versionText.SetPadding(0, Dp(6), 0, 0);
        root.AddView(_versionText);

        // 更新源：Gitee / GitHub / 自动（三家小按钮，选中高亮；换源立即重查）
        var srcRow = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        srcRow.SetPadding(0, Dp(8), 0, 0);

        var srcLabel = new TextView(_activity) { Text = "更新源 " };
        srcLabel.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        srcLabel.SetTextColor(Color.ParseColor(ColorDim));
        srcRow.AddView(srcLabel);

        _sourceButtons = new System.Collections.Generic.List<Button>();
        void AddSourceButton(string text, string key)
        {
            var b = MakeSourceButton(text, key);
            b.Click += (_, _) => { SetSource(key); };
            _sourceButtons.Add(b);
            srcRow.AddView(b);
        }
        AddSourceButton("Gitee", UpdateChecker.SourceGitee);
        AddSourceButton("GitHub", UpdateChecker.SourceGithub);
        AddSourceButton("自动", UpdateChecker.SourceAuto);
        root.AddView(srcRow);
        RefreshSourceButtons();

        _statusText = new TextView(_activity) { Text = "正在查询 gitee 上的最新版本…" };
        _statusText.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        _statusText.SetTextColor(Color.ParseColor(ColorFg));
        _statusText.SetPadding(0, Dp(10), 0, 0);
        root.AddView(_statusText);

        // 更新说明：定高滚动区（说明可能很长，但不能把对话框撑出屏幕）
        _notesBox = new ScrollView(_activity);
        _notesBox.SetBackgroundColor(Color.ParseColor(ColorBox));
        _notesBox.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        _notesBox.Visibility = ViewStates.Gone;
        var notesLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(150));
        notesLp.TopMargin = Dp(10);
        _notesBox.LayoutParameters = notesLp;

        _notesText = new TextView(_activity);
        _notesText.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _notesText.SetTextColor(Color.ParseColor(ColorDim));
        _notesBox.AddView(_notesText, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(_notesBox);

        _assetText = new TextView(_activity);
        _assetText.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _assetText.SetTextColor(Color.ParseColor(ColorDim));
        _assetText.SetPadding(0, Dp(8), 0, 0);
        _assetText.Visibility = ViewStates.Gone;
        root.AddView(_assetText);

        // 进度条（横向）
        _bar = new ProgressBar(_activity, null, Android.Resource.Attribute.ProgressBarStyleHorizontal);
        _bar.Max = 100;
        _bar.Progress = 0;
        _bar.Visibility = ViewStates.Gone;
        var barLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(6));
        barLp.TopMargin = Dp(12);
        _bar.LayoutParameters = barLp;
        root.AddView(_bar);

        _progressText = new TextView(_activity);
        _progressText.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _progressText.SetTextColor(Color.ParseColor(ColorDim));
        _progressText.SetPadding(0, Dp(6), 0, 0);
        _progressText.Visibility = ViewStates.Gone;
        root.AddView(_progressText);

        // 按钮行：下载 / 关闭
        var buttons = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        buttons.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
        var buttonsLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        buttonsLp.TopMargin = Dp(16);
        buttons.LayoutParameters = buttonsLp;

        _downloadButton = MakeButton("下载", ColorAccent, "#FFFFFF");
        _downloadButton.Visibility = ViewStates.Gone;
        _downloadButton.Click += (_, _) => OnDownloadClicked();
        buttons.AddView(_downloadButton);

        var closeButton = MakeButton("关闭", ColorPanelHi, ColorFg);
        var closeLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        closeLp.LeftMargin = Dp(8);
        closeButton.LayoutParameters = closeLp;
        closeButton.Click += (_, _) => Close();
        buttons.AddView(closeButton);

        root.AddView(buttons);
        return root;
    }

    private Button MakeButton(string text, string background, string foreground)
    {
        var button = new Button(_activity) { Text = text };
        button.SetTextColor(Color.ParseColor(foreground));
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        button.SetAllCaps(false);

        var shape = new GradientDrawable();
        shape.SetShape(ShapeType.Rectangle);
        shape.SetCornerRadius(Dp(6));
        shape.SetColor(Color.ParseColor(background));
        button.Background = shape;

        button.SetMinWidth(Dp(72));
        button.SetMinHeight(Dp(38));
        button.SetPadding(Dp(10), 0, Dp(10), 0);
        return button;
    }

    private int Dp(float value) => (int)(value * _activity.Resources.DisplayMetrics.Density + 0.5f);

    private Button MakeSourceButton(string text, string key)
    {
        var b = new Button(_activity) { Text = text };
        b.SetAllCaps(false);
        b.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        b.SetMinWidth(Dp(56));
        b.SetMinHeight(Dp(28));
        b.SetPadding(Dp(8), 0, Dp(8), 0);
        return b;
    }

    private void RefreshSourceButtons()
    {
        try
        {
            _source = UpdateChecker.NormalizeSource(_source);
            for (int i = 0; i < _sourceKeys.Length && i < _sourceButtons.Count; i++)
            {
                var b = _sourceButtons[i];
                bool on = string.Equals(_sourceKeys[i], _source, StringComparison.OrdinalIgnoreCase);
                b.SetTextColor(Color.ParseColor(on ? "#FFFFFF" : ColorDim));
                var shape = new GradientDrawable();
                shape.SetShape(ShapeType.Rectangle);
                shape.SetCornerRadius(Dp(4));
                shape.SetColor(Color.ParseColor(on ? ColorAccent : ColorPanelHi));
                b.Background = shape;
            }
        }
        catch { }
    }

    private void SetSource(string key)
    {
        try
        {
            _source = UpdateChecker.NormalizeSource(key);
            RefreshSourceButtons();

            // 存到 SharedPreferences（MainActivity 的 PrefsName = "watching"），下次自动检查也按这个源
            var prefs = _activity.GetSharedPreferences("watching", Android.Content.FileCreationMode.Private);
            prefs.Edit().PutString(UpdateChecker.SourcePrefKey, _source).Apply();

            if (_closed) return;
            _ = StartCheckAsync();     // 换源后立即重查
        }
        catch (Exception ex) { Log.Warn(Tag, "切换更新源失败: " + ex.Message); }
    }

    /// <summary>关掉对话框（下载中会顺手取消）。</summary>
    public void Close()
    {
        try { _dialog?.Dismiss(); } catch { }
    }

    // ---------------- 检查 ----------------

    private async Task StartCheckAsync()
    {
        try
        {
            var check = await UpdateChecker.CheckAsync(_activity);
            if (_closed) return;
            ApplyCheck(check);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "检查更新失败: " + ex.Message);
            if (_closed) return;
            SetStatus("检查更新失败，稍后再试", ColorBad);
        }
    }

    private void ApplyCheck(UpdateCheck check)
    {
        _check = check;
        _download = null;          // 重新检查过：之前的下载记录作废（按钮回到「下载」）

        _downloadButton.Visibility = ViewStates.Gone;
        _notesBox.Visibility = ViewStates.Gone;
        _assetText.Visibility = ViewStates.Gone;

        if (check == null)
        {
            SetStatus("检查更新失败，稍后再试", ColorBad);
            return;
        }

        _versionText.Text = check.Ok
            ? $"本地版本 {check.LocalVersion}　·　最新版本 {check.LatestVersion}"
            : $"本地版本 {check.LocalVersion}";

        // 网络失败 / 解析失败
        if (!check.Ok)
        {
            SetStatus(check.Error ?? "检查更新失败，稍后再试", ColorBad);
            return;
        }

        // 更新说明
        var body = check.Release == null ? null : check.Release.Body;
        if (!string.IsNullOrWhiteSpace(body))
        {
            _notesText.Text = body.Replace("\r\n", "\n").Trim();
            _notesBox.Visibility = ViewStates.Visible;
        }

        if (!check.HasUpdate)
        {
            SetStatus($"已是最新版本（{check.LocalVersion}），不用更新。", ColorOk);
            return;
        }

        if (check.Asset == null)
        {
            SetStatus($"线上最新是 {check.LatestVersion}，但这个版本没有提供安卓安装包。\n" +
                      "可以去 gitee 的 Release 页面手动看看。", ColorBad);
            return;
        }

        SetStatus($"发现新版本 {check.LatestVersion}（当前 {check.LocalVersion}）", ColorOk);
        _assetText.Text = "安装包：" + (check.Asset.Name ?? "") +
                          (check.Asset.Size > 0 ? "（" + UpdateChecker.FormatSize(check.Asset.Size) + "）" : "");
        _assetText.Visibility = ViewStates.Visible;

        _downloadButton.Text = "下载 " + check.LatestVersion;
        _downloadButton.Enabled = true;
        _downloadButton.Visibility = ViewStates.Visible;
    }

    private void SetStatus(string text, string color)
    {
        if (_statusText == null) return;
        _statusText.Text = text ?? "";
        try { _statusText.SetTextColor(Color.ParseColor(color ?? ColorFg)); } catch { }
    }

    // ---------------- 下载 / 安装 ----------------

    private void OnDownloadClicked()
    {
        if (_closed) return;
        if (_check == null || _check.Asset == null || _downloading) return;

        // 已经下完了：这个按钮现在是「安装」，别再下一遍
        if (_download != null && _download.Ok)
        {
            if (!string.IsNullOrEmpty(_download.ContentUri) &&
                UpdateChecker.TryStartInstall(_activity, _download.ContentUri))
            {
                return;
            }

            Toast.MakeText(_activity,
                "这个安卓版本没法自动安装，请到「下载/Watching」里点安装包",
                ToastLength.Long).Show();
            return;
        }

        // Android 7~9 写公共「下载」要存储权限：没授权就先问，授权成功后回到这里接着下
        if (!_activity.EnsureStoragePermission(OnDownloadClicked)) return;

        _ = DownloadAsync();
    }

    private async Task DownloadAsync()
    {
        if (_downloading || _check == null || _check.Asset == null) return;

        _downloading = true;
        _downloadButton.Enabled = false;
        _bar.Visibility = ViewStates.Visible;
        _bar.Progress = 0;
        _progressText.Visibility = ViewStates.Visible;
        _progressText.Text = "正在连接…";
        SetStatus("正在下载 " + (_check.Asset.Name ?? "安装包") + "…", ColorFg);

        var cts = new CancellationTokenSource();
        _cts = cts;

        // 进度回调在后台线程上：用 RunOnUiThread 回 UI，并且做节流（每 80KB 回调一次，太密了）
        int lastPercent = -1;
        long lastBucket = -1;
        Action<long, long> progress = (done, total) =>
        {
            if (_closed) return;
            try
            {
                if (total > 0)
                {
                    int percent = (int)(done * 100 / total);
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    _activity.RunOnUiThread(() =>
                    {
                        if (_closed || _bar == null) return;
                        _bar.Progress = percent;
                        _progressText.Text = UpdateChecker.FormatSize(done) + " / " +
                                             UpdateChecker.FormatSize(total) + "（" + percent + "%）";
                    });
                }
                else
                {
                    long bucket = done / (512 * 1024);   // 总量未知时每 512KB 刷一次
                    if (bucket == lastBucket) return;
                    lastBucket = bucket;
                    _activity.RunOnUiThread(() =>
                    {
                        if (_closed || _progressText == null) return;
                        _progressText.Text = "已下载 " + UpdateChecker.FormatSize(done);
                    });
                }
            }
            catch { }
        };

        try
        {
            var result = await UpdateChecker.DownloadAsync(_activity, _check.Asset, progress, cts.Token);
            if (_closed) return;

            if (result == null || !result.Ok)
            {
                SetStatus(result == null ? "下载失败，稍后再试" : (result.Error ?? "下载失败，稍后再试"), ColorBad);
                _progressText.Text = "下载失败";
                _downloadButton.Text = "重试下载";
                _downloadButton.Enabled = true;
                return;
            }

            _download = result;
            _bar.Progress = 100;
            _progressText.Text = "已下载到 " + result.DisplayPath;
            SetStatus("已下载，点「安装」交给系统安装器", ColorOk);
            _downloadButton.Text = "安装";
            _downloadButton.Enabled = true;

            PromptInstall(result);
        }
        catch (OperationCanceledException)
        {
            if (_closed) return;
            SetStatus("下载已取消", ColorBad);
            _progressText.Text = "已取消";
            _downloadButton.Enabled = true;
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "下载安装包失败: " + ex.Message);
            if (_closed) return;
            SetStatus("下载失败，稍后再试", ColorBad);
            _progressText.Text = "下载失败";
            _downloadButton.Text = "重试下载";
            _downloadButton.Enabled = true;
        }
        finally
        {
            _downloading = false;
            try { cts.Dispose(); } catch { }
            if (ReferenceEquals(_cts, cts)) _cts = null;
        }
    }

    /// <summary>下完提示一句：能自动弹安装器就问要不要装，不能就只告诉路径。</summary>
    private void PromptInstall(ApkDownload download)
    {
        if (download == null || _closed) return;

        try
        {
            var builder = new AlertDialog.Builder(_activity).SetTitle("更新包已下载");

            bool canInstall = !string.IsNullOrEmpty(download.ContentUri);
            builder.SetMessage(canInstall
                ? "已下载到：" + download.DisplayPath + "\n\n现在交给系统安装吗？"
                : "已下载到：" + download.DisplayPath +
                  "\n\n这个安卓版本没法自动弹出安装界面，请打开文件管理器到「下载/Watching」里点这个安装包。");

            if (canInstall)
            {
                builder.SetPositiveButton("安装", (_, _) =>
                {
                    if (!UpdateChecker.TryStartInstall(_activity, download.ContentUri))
                    {
                        Toast.MakeText(_activity,
                            "没能自动安装，请到「下载/Watching」手动点安装包",
                            ToastLength.Long).Show();
                    }
                });
            }

            builder.SetNegativeButton(canInstall ? "稍后" : "知道了", (_, _) => { });
            builder.SetCancelable(true);
            builder.Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "提示安装失败: " + ex.Message);
            Toast.MakeText(_activity, "已下载到 " + (download.DisplayPath ?? "下载/Watching"), ToastLength.Long).Show();
        }
    }

    /// <summary>下载完成的结构（给需要的地方留个只读入口，比如以后做「已下载过」判断）。</summary>
    public ApkDownload LastDownload => _download;
}
