using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Threading;
using Watching.Common;
using Timer = System.Threading.Timer;

namespace Watching.Server;

/// <summary>
/// 一条“抓屏流”。多个请求相同画面（同分辨率/画质/裁剪）的客户端共享一条流。
/// </summary>
public sealed class CaptureStream : IDisposable
{
    private readonly CaptureEngine _engine;
    private int _refs;
    private volatile bool _disposed;

    public string Key { get; }
    public int Quality { get; private set; }
    public int Fps { get; private set; }
    public int MaxWidth { get; private set; }
    public Rectangle Crop { get; private set; }
    public CaptureEngine Engine => _engine;
    public int Clients => _refs;
    public bool IsIdle => _refs <= 0;

    public CaptureStream(string key, int quality, int fps, int maxWidth, Rectangle crop, bool drawCursor = true)
    {
        Key = key;
        Quality = quality;
        Fps = fps;
        MaxWidth = maxWidth;
        Crop = crop;
        _engine = new CaptureEngine(quality, fps, maxWidth);
        _engine.SetCrop(crop);
        _engine.SetDrawCursor(drawCursor);
        _engine.Start();
    }

    /// <summary>占用这条流。已经被回收时返回 false（调用方重新建一条）。</summary>
    public bool TryAcquire()
    { using (Watching.Common.Trace.Enter("CaptureStream.TryAcquire")) {
        if (_disposed) return false;
        Interlocked.Increment(ref _refs);
        if (_disposed)
        {
            // 回收线程刚好在这一瞬间把它 Dispose 了：退回去，别去碰已经释放的等待事件
            Interlocked.Decrement(ref _refs);
            return false;
        }
        try
        {
            _engine.Subscribe();
            return true;
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Decrement(ref _refs);
            return false;
        }
    } }

    public void Release()
    { using (Watching.Common.Trace.Enter("CaptureStream.Release")) {
        if (Interlocked.Decrement(ref _refs) <= 0) Interlocked.Exchange(ref _refs, 0);
        if (!_disposed) _engine.Unsubscribe();
    } }

    /// <summary>同一个客户端改变画质时更新这条流（键已包含这些参数，所以通常只有最后一个客户端会改）。</summary>
    public void Update(int quality, int fps, int maxWidth)
    { using (Watching.Common.Trace.Enter("CaptureStream.Update")) {
        Quality = quality;
        Fps = fps;
        MaxWidth = maxWidth;
        _engine.SetQuality(quality);
        _engine.SetFps(fps);
        _engine.SetMaxWidth(maxWidth);
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("CaptureStream.Dispose")) {
        _disposed = true;
        try { _engine.Dispose(); } catch { }
    } }
}

/// <summary>按需创建 / 回收抓屏流。没客户端时所有流都会被销毁，服务端进入完全空闲状态。</summary>
public sealed class CaptureHub : IDisposable
{
    private readonly ConcurrentDictionary<string, CaptureStream> _streams = new();
    private readonly Timer _reaper;

    public CaptureHub()
    {
        _reaper = new Timer(_ => Reap(), null, 3000, 3000);
    }

    public static string MakeKey(int quality, int fps, int maxWidth, Rectangle crop)
    { using (Watching.Common.Trace.Enter("CaptureStream.MakeKey")) {
        if (crop.IsEmpty || crop.Width <= 0 || crop.Height <= 0)
            return $"{quality}|{fps}|{maxWidth}|full";
        return $"{quality}|{fps}|{maxWidth}|{crop.X},{crop.Y},{crop.Width},{crop.Height}";
    } }

    public CaptureStream Acquire(int quality, int fps, int maxWidth, Rectangle crop)
    { using (Watching.Common.Trace.Enter("CaptureStream.Acquire")) {
        var key = MakeKey(quality, fps, maxWidth, crop);

        // 最多试几次：回收线程可能刚好把这条流收掉，或者 GetOrAdd 的工厂被并发跑了两次
        for (int attempt = 0; attempt < 3; attempt++)
        {
            CaptureStream stream;
            bool created = false;

            if (_streams.TryGetValue(key, out var existing))
            {
                stream = existing;
            }
            else
            {
                var candidate = new CaptureStream(key, quality, fps, maxWidth, crop, DrawCursor);
                if (_streams.TryAdd(key, candidate))
                {
                    stream = candidate;
                    created = true;
                }
                else
                {
                    // 别人抢先放进去了：把自己多建的那条释放掉，
                    // 否则它会留下一个永远不退出的抓屏线程
                    try { candidate.Dispose(); } catch { }
                    continue;
                }
            }

            if (stream.TryAcquire()) return stream;

            // 这条流已经被回收了：从字典里摘掉再重来
            try { ((ICollection<KeyValuePair<string, CaptureStream>>)_streams).Remove(new KeyValuePair<string, CaptureStream>(key, stream)); } catch { }
            if (created) { try { stream.Dispose(); } catch { } }
        }

        // 兜底：极端情况下直接给一条新的（字典里可能留了个已被回收的条目，下次会摘掉）
        var fresh = new CaptureStream(key, quality, fps, maxWidth, crop, DrawCursor);
        _streams[key] = fresh;
        fresh.TryAcquire();
        return fresh;
    } }

    /// <summary>新建抓屏流时是否绘制光标（由设置决定）。</summary>
    public bool DrawCursor { get; set; } = true;

    public void Release(CaptureStream stream)
    { using (Watching.Common.Trace.Enter("CaptureStream.Release")) {
        if (stream == null) return;
        stream.Release();
    } }

    /// <summary>让所有抓屏流下一帧都产出整帧（切换增量开关、改画质后用）。</summary>
    public void RequestAllKeyFrames()
    {
        foreach (var s in _streams.Values)
        {
            try { s.Engine.RequestKeyFrame(); } catch { }
        }
    }

    /// <summary>把「是否绘制光标」应用到所有正在运行的抓屏流。</summary>
    public void ApplyDrawCursor(bool enabled)
    { using (Watching.Common.Trace.Enter("CaptureStream.ApplyDrawCursor")) {
        DrawCursor = enabled;
        foreach (var s in _streams.Values)
        {
            try { s.Engine.SetDrawCursor(enabled); } catch { }
        }
    } }

    public bool IsEmpty => _streams.IsEmpty;
    public int StreamCount => _streams.Count;

    public IEnumerable<CaptureStream> Streams => _streams.Values;

    private void Reap()
    { using (Watching.Common.Trace.Enter("CaptureStream.Reap")) {
        foreach (var kv in _streams)
        {
            if (kv.Value.IsIdle && kv.Value.Clients == 0)
            {
                if (_streams.TryRemove(kv.Key, out var removed))
                {
                    removed.Dispose();
                    Log.Write($"回收空闲抓屏流 {kv.Key}");
                }
            }
        }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("CaptureStream.Dispose")) {
        try { _reaper.Dispose(); } catch { }
        foreach (var s in _streams.Values) s.Dispose();
        _streams.Clear();
    } }
}

// TracePatch:done
