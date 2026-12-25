using System;
using System.Collections.Generic;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 麦克风音频的分发中心：一路采集，多个客户端各拿一份。
///
/// 每个监听者有一个容量有限的小队列（1 秒）。手机网络慢、播出客户端卡一下时，
/// 队列满了就丢最旧的包 —— 宁可少听半秒，也不要越积越久变成延迟几分钟的「回声」。
/// </summary>
public sealed class AudioHub
{
    private readonly object _gate = new();
    private readonly List<AudioSubscription> _subscriptions = new();

    public int SubscriberCount
    {
        get { lock (_gate) return _subscriptions.Count; }
    }

    public AudioSubscription Subscribe()
    { using (Watching.Common.Trace.Enter("AudioHub.Subscribe")) {
        var sub = new AudioSubscription(this);
        lock (_gate) _subscriptions.Add(sub);
        Log.Write($"[声音] 新增监听者，当前 {_subscriptions.Count} 个");
        return sub;
    } }

    internal void Unsubscribe(AudioSubscription sub)
    { using (Watching.Common.Trace.Enter("AudioHub.Unsubscribe")) {
        lock (_gate) _subscriptions.Remove(sub);
        Log.Write($"[声音] 监听者离开，当前 {_subscriptions.Count} 个");
    } }

    /// <summary>把一包 µ-law 音频发给所有监听者（在采集线程上调用，必须快）。</summary>
    public void Publish(byte[] chunk)
    { using (Watching.Common.Trace.Enter("AudioHub.Publish")) {
        if (chunk == null || chunk.Length == 0) return;

        AudioSubscription[] snapshot;
        lock (_gate)
        {
            if (_subscriptions.Count == 0) return;
            snapshot = _subscriptions.ToArray();
        }

        foreach (var sub in snapshot)
        {
            try { sub.Push(chunk); } catch { }
        }
    } }
}

/// <summary>一个监听者的收件箱（有界队列 + 丢最旧）。</summary>
public sealed class AudioSubscription : IDisposable
{
    private const int MaxQueued = 50;       // 50 × 20ms = 1 秒

    private readonly AudioHub _hub;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new(MaxQueued);
    private bool _disposed;

    internal AudioSubscription(AudioHub hub)
    {
        _hub = hub;
    }

    internal void Push(byte[] chunk)
    { using (Watching.Common.Trace.Enter("AudioHub.Push")) {
        lock (_gate)
        {
            if (_disposed) return;
            while (_queue.Count >= MaxQueued) _queue.Dequeue();
            _queue.Enqueue(chunk);
        }
    } }

    /// <summary>取一包；最多等 <paramref name="waitMs"/> 毫秒。没有就返回 false。</summary>
    public bool TryTake(out byte[] chunk, int waitMs = 500)
    { using (Watching.Common.Trace.Enter("AudioHub.TryTake")) {
        chunk = null;
        long deadline = Compat.NowMs + waitMs;

        while (true)
        {
            lock (_gate)
            {
                if (_disposed) return false;
                if (_queue.Count > 0)
                {
                    chunk = _queue.Dequeue();
                    return true;
                }
            }

            if (Compat.NowMs >= deadline) return false;
            Thread.Sleep(5);
        }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("AudioHub.Dispose")) {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Clear();
        }
        try { _hub.Unsubscribe(this); } catch { }
    } }
}

// TracePatch:done
