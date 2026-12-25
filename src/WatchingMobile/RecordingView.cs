using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using Log = Android.Util.Log;

namespace Watching.Mobile;

/// <summary>
/// 安卓端的「录屏」页：列表 + 逐帧回放。
///
/// 服务端只录不播，播放全部在手机上做：按需拉单帧（/api/recordings/{file}/frame?i=N），
/// 用 BitmapFactory 解码后用 Handler 定时换图 —— MediaPlayer 放不了 MJPEG。
/// 好处是 1.5GB 的录屏也能秒开、随便拖，不用先下完整段。
/// </summary>
public sealed class RecordingView : FrameLayout
{
    private const string LogTag = "Watching";

    private static Color ColBg => Color.ParseColor("#0B0E14");
    private static Color ColPanel => Color.ParseColor("#161B26");
    private static Color ColLine => Color.ParseColor("#2C3442");
    private static Color ColFg => Color.ParseColor("#E6EAF2");
    private static Color ColDim => Color.ParseColor("#98A2B3");
    private static Color ColAccent => Color.ParseColor("#3B82F6");

    /// <summary>用户按了左上角「←」或系统的返回键：由 MainActivity 负责把本页藏起来。</summary>
    public event Action CloseRequested;

    private readonly Context _ctx;
    private readonly Handler _handler = new Handler(Looper.MainLooper);

    private readonly LinearLayout _listPanel;
    private readonly LinearLayout _playerPanel;
    private readonly ListView _list;
    private readonly TextView _status;
    private readonly TextView _title;
    private readonly TextView _pos;
    private readonly TextView _playerStatus;
    private readonly ImageView _photo;
    private readonly SeekBar _seek;
    private readonly Button _playButton;
    private Button _videoButton;
    private Button _saveButton;
    private readonly SegmentAdapter _adapter;

    private RecordingsApi _api;
    private CancellationTokenSource _cts = new();

    private List<RecSegment> _segments = new();
    private RecSegment _current;
    private int _index;
    private bool _playing;
    private bool _pending;          // 正在取当前帧（播放时不并发拉帧）
    private int _loadSeq;           // 拖动进度条时让旧请求作废
    private Bitmap _shown;

    // 双指放大回放（#8）：只缩放 ImageView，不动图片数据
    private ScaleGestureDetector _scaleDetector;
    private float _zoom = 1f;

    private readonly Dictionary<int, byte[]> _cache = new();
    private readonly Java.Lang.Runnable _tick;
    private readonly Java.Lang.Runnable _autoRefresh;
    private bool _listLoading;

    public RecordingView(Context context) : base(context)
    {
        _ctx = context;
        SetBackgroundColor(ColBg);
        Visibility = ViewStates.Gone;
        Clickable = true;           // 挡住下面的画面，别让点击穿透

        _tick = new Java.Lang.Runnable(Tick);
        _autoRefresh = new Java.Lang.Runnable(() =>
        {
            if (Visibility == ViewStates.Visible && _listPanel.Visibility == ViewStates.Visible)
                _ = LoadListAsync();
            _handler.PostDelayed(_autoRefresh, 10000);
        });

        // ---------------- 列表页 ----------------
        _listPanel = new LinearLayout(context) { Orientation = Orientation.Vertical };
        AddView(_listPanel, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetBackgroundColor(ColPanel);
        header.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));

        var titleText = new TextView(context) { Text = "📼 录屏" };
        titleText.SetTextColor(ColFg);
        titleText.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        titleText.SetTypeface(null, TypefaceStyle.Bold);
        header.AddView(titleText, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        var refresh = FlatButton("刷新");
        refresh.Click += async (_, _) => await LoadListAsync();
        header.AddView(refresh);

        var close = FlatButton("关闭");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.AddView(close);
        _listPanel.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _status = new TextView(context) { Text = "正在读取录屏列表…" };
        _status.SetTextColor(ColDim);
        _status.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _status.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        _listPanel.AddView(_status, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _adapter = new SegmentAdapter(this, context, () => _segments);
        _list = new ListView(context) { Adapter = _adapter, DividerHeight = 1 };
        _list.SetBackgroundColor(ColBg);
        _list.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= _segments.Count) return;
            OpenSegment(_segments[e.Position]);
        };
        _listPanel.AddView(_list, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        // ---------------- 播放页 ----------------
        _playerPanel = new LinearLayout(context) { Orientation = Orientation.Vertical };
        _playerPanel.Visibility = ViewStates.Gone;
        AddView(_playerPanel, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        var playerHeader = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        playerHeader.SetGravity(GravityFlags.CenterVertical);
        playerHeader.SetBackgroundColor(ColPanel);
        playerHeader.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));

        var back = FlatButton("← 返回");
        back.Click += (_, _) => ShowList();
        playerHeader.AddView(back);

        _title = new TextView(context) { Text = "" };
        _title.SetTextColor(ColFg);
        _title.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        _title.SetPadding(Dp(10), 0, Dp(10), 0);
        _title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        _title.SetSingleLine(true);
        playerHeader.AddView(_title, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        _saveButton = FlatButton("存图");
        _saveButton.Click += (_, _) => SaveShownFrame();
        playerHeader.AddView(_saveButton);

        _videoButton = FlatButton("▶ 视频");
        _videoButton.SetTextColor(Color.ParseColor("#93C5FD"));
        _videoButton.Enabled = false;
        _videoButton.Click += (_, _) => PlayVideo();
        playerHeader.AddView(_videoButton);

        var del = FlatButton("删除");
        del.SetTextColor(Color.ParseColor("#FCA5A5"));
        del.Click += (_, _) => ConfirmDelete();
        playerHeader.AddView(del);
        _playerPanel.AddView(playerHeader, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _photo = new ImageView(context);
        _photo.SetBackgroundColor(Color.Black);
        _photo.SetScaleType(ImageView.ScaleType.FitCenter);

        _scaleDetector = new ScaleGestureDetector(context, new ZoomListener(this));
        _photo.Touch += (_, e) =>
        {
            _scaleDetector.OnTouchEvent(e.Event);
            if (e.Event.Action == MotionEventActions.Up && e.Event.PointerCount == 1) { /* 保持缩放 */ }
        };
        _photo.Click += (_, _) => { /* 单击不处理，双击走下面的 GestureDetector */ };

        var doubleTap = new GestureDetector(context, new DoubleTapListener(this));
        _photo.Touch += (_, e) => { doubleTap.OnTouchEvent(e.Event); };
        _playerPanel.AddView(_photo, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f, Height = 0 });

        _playerStatus = new TextView(context) { Text = "" };
        _playerStatus.SetTextColor(ColDim);
        _playerStatus.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _playerStatus.SetPadding(Dp(12), Dp(2), Dp(12), 0);
        _playerPanel.AddView(_playerStatus, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        var controls = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        controls.SetGravity(GravityFlags.CenterVertical);
        controls.SetBackgroundColor(ColPanel);
        controls.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));

        _playButton = FlatButton("▶ 播放");
        _playButton.Click += (_, _) => TogglePlay();
        controls.AddView(_playButton);

        _seek = new SeekBar(context);
        _seek.Max = 0;
        _seek.ProgressChanged += (_, e) =>
        {
            if (!e.FromUser) return;
            StopPlayback();
            ShowFrame(e.Progress);
        };
        controls.AddView(_seek, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        _pos = new TextView(context) { Text = "-" };
        _pos.SetTextColor(ColDim);
        _pos.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _pos.SetPadding(Dp(8), 0, 0, 0);
        controls.AddView(_pos);
        _playerPanel.AddView(controls, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
    }

    private int Dp(float value) => (int)(value * _ctx.Resources.DisplayMetrics.Density + 0.5f);

    private Button FlatButton(string text)
    {
        var b = new Button(_ctx) { Text = text };
        b.SetTextColor(ColFg);
        b.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        b.SetBackgroundColor(ColPanel);
        b.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetAllCaps(false);
        return b;
    }

    // ==================== 对外接口 ====================

    /// <summary>打开录屏页（会带上当前连接用的地址/密码重新建 HTTP 客户端）。</summary>
    public void Open(string host, int port, string password)
    {
        if (string.IsNullOrEmpty(host)) return;

        // 上一次打开时可能还有在途请求：先取消，再换新的客户端
        try { _cts.Cancel(); } catch { }
        try { _api?.Dispose(); } catch { }

        _api = new RecordingsApi(host, port, password ?? "");
        _cts = new CancellationTokenSource();
        _segments = new List<RecSegment>();
        _adapter.NotifyDataSetChanged();
        _status.Text = "正在读取录屏列表…";

        ShowList();
        Visibility = ViewStates.Visible;
        _ = LoadListAsync();

        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        _handler.PostDelayed(_autoRefresh, 10000);
    }

    /// <summary>退到后台：停掉播放定时器，别在后台空转。</summary>
    public void PausePlayback()
    {
        StopPlayback();
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
    }

    /// <summary>回到前台：列表页开着就恢复 10 秒自动刷新。</summary>
    public void ResumeRefresh()
    {
        if (Visibility != ViewStates.Visible) return;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        _handler.PostDelayed(_autoRefresh, 10000);
    }

    /// <summary>被关掉（返回键 / 断开连接）：停止播放并取消在途请求。</summary>
    public void Close()
    {
        StopPlayback();
        Visibility = ViewStates.Gone;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        try { _cts.Cancel(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _cts.Cancel(); } catch { }
            try { _handler.RemoveCallbacksAndMessages(null); } catch { }
            try { _api?.Dispose(); } catch { }
            try { _shown?.Recycle(); } catch { }
        }
        base.Dispose(disposing);
    }

    // ==================== 列表 ====================

    private async Task LoadListAsync()
    {
        if (_api == null) return;

        if (_listLoading) return;
        _listLoading = true;

        try
        {
            _status.Text = "正在读取录屏列表…";
            var list = await _api.GetIndexAsync(_cts.Token);
            _segments = list ?? new List<RecSegment>();
            _adapter.NotifyDataSetChanged();

            if (_segments.Count == 0)
                _status.Text = "服务端还没有录屏。在服务端设置里勾选「自动录屏」即可开始录制。";
            else
                _status.Text = _segments.Count + " 段 · 点一段回放（列表每 10 秒自动刷新）";
        }
        catch (System.OperationCanceledException) { }
        catch (UnauthorizedAccessException ex)
        {
            _status.Text = ex.Message + "：请回登录页把密码填对，再进来一次。";
        }
        catch (Exception ex)
        {
            _status.Text = "读取失败：" + ex.Message + "\n请确认服务端在运行、手机和电脑在同一个 WiFi。";
            Log.Warn(LogTag, "读取录屏列表失败: " + ex);
        }
        finally
        {
            _listLoading = false;
        }
    }

    private void ShowList()
    {
        StopPlayback();
        _listPanel.Visibility = ViewStates.Visible;
        _playerPanel.Visibility = ViewStates.Gone;
        _current = null;
        lock (_cache) _cache.Clear();
    }

    /// <summary>
    /// 把当前这一帧存到「下载/Watching」（#25）。
    /// PNG 压缩 + 写盘都放在后台线程（1080p 一帧能把 UI 卡住半秒），
    /// 存完再回主线程更新状态文字。
    /// </summary>
    private void SaveShownFrame()
    {
        var shown = _shown;
        if (shown == null || shown.IsRecycled)
        {
            _playerStatus.Text = "还没有画面可以保存";
            return;
        }

        Bitmap snapshot;
        try { snapshot = shown.Copy(Bitmap.Config.Argb8888, false); }
        catch (Exception ex)
        {
            _playerStatus.Text = "保存失败：" + ex.Message;
            return;
        }

        if (snapshot == null)
        {
            _playerStatus.Text = "内存不足，保存失败";
            return;
        }

        string baseName = _current != null ? System.IO.Path.GetFileNameWithoutExtension(_current.file) : "recording";
        string name = baseName + "_" + (_index + 1).ToString("0000") + ".png";
        SaveShownFrameAsync(snapshot, name);
    }

    private void SaveShownFrameAsync(Bitmap snapshot, string name)
    {
        // Android 7~9 存到公共「下载」目录要存储权限：交给 Activity 去申请，
        // 授权成功后它会回调进来再存一次（这次先不存）。
        var activity = _ctx as MainActivity;
        if (activity != null && !activity.EnsureStoragePermission(() => SaveShownFrameAsync(snapshot, name)))
        {
            _playerStatus.Text = "等待存储权限…";
            return;
        }

        _playerStatus.Text = "正在保存…";

        Task.Run(() =>
        {
            string saved = null;
            try { saved = AndroidSaver.SavePng(_ctx, snapshot, name); }
            catch (Exception ex) { Log.Warn(LogTag, "保存帧失败: " + ex.Message); }
            finally { try { snapshot.Recycle(); } catch { } }

            // 回到 UI 线程再改状态文字（Handler 用的是 MainLooper，等同 RunOnUiThread）
            Action update = () => _playerStatus.Text = saved == null ? "保存失败（检查存储权限）" : "已保存到 " + saved;
            var ui = _ctx as Activity;
            if (ui != null) ui.RunOnUiThread(update);
            else _handler.Post(update);
        });
    }
    // ---------------- 双指放大（#8 安卓） ----------------

    private void ApplyZoom(float factor)
    {
        _zoom = Math.Max(1f, Math.Min(6f, _zoom * factor));
        _photo.ScaleX = _zoom;
        _photo.ScaleY = _zoom;
    }

    private void ResetZoom()
    {
        _zoom = 1f;
        if (_photo == null) return;
        _photo.ScaleX = 1f;
        _photo.ScaleY = 1f;
    }

    private sealed class ZoomListener : Java.Lang.Object, ScaleGestureDetector.IOnScaleGestureListener
    {
        private readonly RecordingView _view;
        public ZoomListener(RecordingView view) { _view = view; }

        public bool OnScale(ScaleGestureDetector detector)
        {
            if (detector.ScaleFactor <= 0) return true;
            _view.ApplyZoom(detector.ScaleFactor);
            return true;
        }

        public bool OnScaleBegin(ScaleGestureDetector detector) => true;
        public void OnScaleEnd(ScaleGestureDetector detector) { }
    }

    private sealed class DoubleTapListener : GestureDetector.SimpleOnGestureListener
    {
        private readonly RecordingView _view;
        public DoubleTapListener(RecordingView view) { _view = view; }

        public override bool OnDoubleTap(MotionEvent e)
        {
            _view.ResetZoom();
            return true;
        }
    }

    /// <summary>下载服务端上的 MP4 并用 VideoView 播放（不依赖外部播放器）。</summary>
    private async void PlayVideo()
    {
        var seg = _current;
        if (seg == null || _api == null) return;

        string ext = seg.mp4 ? "mp4" : null;
        if (ext == null) return;

        _videoButton.Enabled = false;
        _playerStatus.Text = "正在下载 " + ext.ToUpperInvariant() + "…";

        try
        {
            var bytes = await _api.GetVideoAsync(seg.file, ext).ConfigureAwait(true);
            if (bytes == null || bytes.Length == 0)
            {
                _playerStatus.Text = "服务端没有 " + ext.ToUpperInvariant() + " 文件";
                return;
            }

            string dir = _ctx.CacheDir.AbsolutePath;
            string name = System.IO.Path.GetFileNameWithoutExtension(seg.file) + "." + ext;
            string path = System.IO.Path.Combine(dir, name);
            System.IO.File.WriteAllBytes(path, bytes);

            _playerStatus.Text = "已下载 " + (bytes.Length / 1024) + " KB，开始播放";
            ShowVideoDialog(path);
        }
        catch (Exception ex)
        {
            _playerStatus.Text = "播放失败：" + ex.Message;
        }
        finally
        {
            _videoButton.Enabled = seg.mp4;
        }
    }

    private void ShowVideoDialog(string path)
    {
        var activity = _ctx as Activity;
        if (activity == null) return;

        var dialog = new Dialog(activity);
        var root = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.ParseColor("#0B0E13"));

        var video = new VideoView(activity);
        var controller = new MediaController(activity);
        video.SetMediaController(controller);
        root.AddView(video, new LinearLayout.LayoutParams(LayoutParams.MatchParent, Dp(260)));

        var row = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        row.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));

        var close = FlatButton("关闭");
        close.Click += (_, _) => { try { video.StopPlayback(); } catch { } dialog.Dismiss(); };
        row.AddView(close);

        var hint = new TextView(activity) { Text = "  （也可以点右上角用系统播放器打开）" };
        hint.SetTextColor(Color.ParseColor("#98A2B3"));
        hint.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        row.AddView(hint);

        root.AddView(row, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        dialog.SetContentView(root);
        dialog.SetOnDismissListener(new DismissListener(() => { try { video.StopPlayback(); } catch { } }));

        dialog.Show();
        video.SetVideoPath(path);
        video.Start();
    }

    private sealed class DismissListener : Java.Lang.Object, IDialogInterfaceOnDismissListener
    {
        private readonly Action _callback;
        public DismissListener(Action callback) { _callback = callback; }
        public void OnDismiss(IDialogInterface dialog) => _callback?.Invoke();
    }

    private void OpenSegment(RecSegment seg)
    {
        _current = seg;
        _index = 0;
        lock (_cache) _cache.Clear();
        _loadSeq++;

        _listPanel.Visibility = ViewStates.Gone;
        _playerPanel.Visibility = ViewStates.Visible;
        _title.Text = seg.Title;
        _seek.Max = Math.Max(0, seg.frames - 1);
        _seek.Progress = 0;
        _pos.Text = "1 / " + seg.frames;
        _playerStatus.Text = seg.Meta;
        _playButton.Text = "⏸ 暂停";

        if (_videoButton != null)
        {
            bool hasVideo = seg.mp4;
            _videoButton.Enabled = hasVideo;
            _videoButton.Text = seg.mp4 ? "▶ MP4" : "无 MP4";
        }

        ResetZoom();
        _playing = true;
        ShowFrame(0);
        ScheduleTick();
    }

    // ==================== 播放 ====================

    private void TogglePlay()
    {
        if (_current == null) return;
        if (_playing) StopPlayback();
        else
        {
            ResetZoom();
        _playing = true;
            _playButton.Text = "⏸ 暂停";
            ScheduleTick();
        }
    }

    private void StopPlayback()
    {
        _playing = false;
        try { _handler.RemoveCallbacks(_tick); } catch { }
        if (_playButton != null) _playButton.Text = "▶ 播放";
    }

    private void ScheduleTick()
    {
        try { _handler.RemoveCallbacks(_tick); } catch { }
        if (!_playing || _current == null) return;

        double fps = _current.PlaybackFps <= 0 ? 5 : _current.PlaybackFps;
        int interval = (int)Math.Max(60, Math.Round(1000.0 / fps));
        _handler.PostDelayed(_tick, interval);
    }

    private void Tick()
    {
        if (!_playing || _current == null) return;

        // 上一帧还没取回来就跳过这一拍，别把请求堆成山
        if (_pending) { ScheduleTick(); return; }

        int next = _index + 1;
        if (next >= _current.frames) next = 0;      // 循环播放
        ShowFrame(next);
        ScheduleTick();
    }

    private async void ShowFrame(int index)
    {
        var seg = _current;
        if (seg == null || seg.frames <= 0) return;

        index = Math.Max(0, Math.Min(index, seg.frames - 1));
        _index = index;
        _seek.Progress = index;
        _pos.Text = (index + 1) + " / " + seg.frames;

        var seq = ++_loadSeq;
        byte[] bytes;
        lock (_cache) _cache.TryGetValue(index, out bytes);

        if (bytes == null)
        {
            _pending = true;
            _playerStatus.Text = "取帧 " + (index + 1) + " / " + seg.frames + "…";
            try { bytes = await _api.GetFrameAsync(seg.file, index, _cts.Token); }
            catch { bytes = null; }
            finally { _pending = false; }

            if (bytes == null || seq != _loadSeq || _current != seg) return;
            PutCache(index, bytes);
            _playerStatus.Text = seg.Meta;
        }

        Bitmap bmp = null;
        try { bmp = await Task.Run(() => BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length)); }
        catch { }

        if (bmp == null || seq != _loadSeq || _current != seg)
        {
            try { bmp?.Recycle(); } catch { }
            return;
        }

        _photo.SetImageBitmap(bmp);
        // 旧的那张不主动 Recycle：ImageView 的绘制可能还没完全切过去，
        // 在部分机型上回收「正在显示的 Bitmap」会直接抛 "trying to use a recycled bitmap"。
        // 交给 GC 处理，最多多占一两帧内存（一帧约 4MB，播放 2~3 fps 完全扛得住）。
        _shown = bmp;

        Prefetch(seg, index + 1, 4);
    }

    private void Prefetch(RecSegment seg, int start, int count)
    {
        if (_api == null) return;
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            for (int i = start; i < Math.Min(start + count, seg.frames); i++)
            {
                lock (_cache)
                {
                    if (_cache.ContainsKey(i)) continue;
                }
                try
                {
                    var bytes = await _api.GetFrameAsync(seg.file, i, token);
                    if (bytes != null) PutCache(i, bytes);
                }
                catch { return; }
            }
        });
    }

    private void PutCache(int index, byte[] bytes)
    {
        lock (_cache)
        {
            if (_cache.Count >= 30) return;     // 一帧约 60~100KB，30 帧最多 3MB
            _cache[index] = bytes;
        }
    }

    // ==================== 删除 ====================

    private void ConfirmDelete()
    {
        if (_current == null || _api == null) return;

        new AlertDialog.Builder(_ctx)
            .SetTitle("删除这一段录屏？")
            .SetMessage(_current.Title + "\n" + _current.Meta + "\n\n删除后无法恢复。")
            .SetPositiveButton("删除", async (_, _) => await DeleteCurrentAsync())
            .SetNegativeButton("取消", (_, _) => { })
            .Show();
    }

    private async Task DeleteCurrentAsync()
    {
        var seg = _current;
        if (seg == null || _api == null) return;

        StopPlayback();
        try
        {
            var ok = await _api.DeleteAsync(seg.file, _cts.Token);
            if (!ok) Toast.MakeText(_ctx, "删除失败：服务端没有删除这个文件", ToastLength.Short).Show();
        }
        catch (Exception ex)
        {
            Toast.MakeText(_ctx, "删除失败：" + ex.Message, ToastLength.Short).Show();
        }

        ShowList();
        await LoadListAsync();
    }

    // ==================== 列表适配器 ====================

    private sealed class SegmentAdapter : BaseAdapter
    {
        private readonly RecordingView _owner;
        private readonly Context _ctx;
        private readonly Func<List<RecSegment>> _get;

        public SegmentAdapter(RecordingView owner, Context ctx, Func<List<RecSegment>> get)
        {
            _owner = owner;
            _ctx = ctx;
            _get = get;
        }

        public override int Count => _get().Count;

        public override Java.Lang.Object GetItem(int position) => null;

        public override long GetItemId(int position) => position;

        public override View GetView(int position, View convertView, ViewGroup parent)
        {
            var list = _get();
            if (position < 0 || position >= list.Count) return convertView ?? new View(_ctx);
            var seg = list[position];

            LinearLayout root;
            TextView title, meta;
            if (convertView is LinearLayout existing && existing.ChildCount == 2)
            {
                root = existing;
                title = (TextView)root.GetChildAt(0);
                meta = (TextView)root.GetChildAt(1);
            }
            else
            {
                root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
                root.SetPadding(_owner.Dp(14), _owner.Dp(10), _owner.Dp(14), _owner.Dp(10));
                root.SetBackgroundColor(ColBg);

                title = new TextView(_ctx);
                title.SetTextColor(ColFg);
                title.SetTextSize(Android.Util.ComplexUnitType.Sp, 15f);
                root.AddView(title, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

                meta = new TextView(_ctx);
                meta.SetTextColor(ColDim);
                meta.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
                root.AddView(meta, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            }

            title.Text = seg.Title;
            meta.Text = seg.Meta + " · 回放 " + seg.PlaybackFps.ToString("0.#") + " fps";
            return root;
        }
    }
}
