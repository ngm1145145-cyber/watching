using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Desktop;

/// <summary>服务端 /api/audio/devices 的返回。</summary>
public sealed class AudioDevicesResponse
{
    public List<string> devices { get; set; } = new();
    public int current { get; set; } = -1;
    public bool running { get; set; }
    public int listeners { get; set; }
    public bool recordMicAudio { get; set; }
}

/// <summary>
/// 实时监听服务端麦克风：拉 /api/audio（chunked µ-law 流）→ 解码成 PCM16 → 本机播放。
///
/// 音频走独立的 HTTP 流，而不是挤进视频那条 WebSocket：
///  * 视频链路完全不用改，出问题也不会互相拖累；
///  * 声音断了重连、换麦克风都只影响这一条流。
/// </summary>
public sealed class AudioStreamClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private CancellationTokenSource _cts;
    private AudioPlayer _player;
    private Task _task;

    /// <summary>状态文字（给界面显示）。</summary>
    public event Action<string> StatusChanged;

    /// <summary>累计收到的 µ-law 字节数（16000 ≈ 1 秒）。</summary>
    public event Action<long> BytesReceived;

    public bool IsRunning => _task != null && !_task.IsCompleted;

    private static HttpClient CreateHttp(string host, int port, string password, TimeSpan timeout)
    { using (Watching.Common.Trace.Enter("AudioStreamClient.CreateHttp")) {
        var http = new HttpClient
        {
            BaseAddress = new Uri($"http://{host}:{port}/"),
            Timeout = timeout
        };
        if (!string.IsNullOrEmpty(password))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
        return http;
    } }

    /// <summary>读服务端的录音设备列表。</summary>
    public static async Task<AudioDevicesResponse> GetServerDevicesAsync(string host, int port, string password,
        CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("AudioStreamClient.GetServerDevicesAsync")) {
        using var http = CreateHttp(host, port, password, TimeSpan.FromSeconds(15));
        // net48 的 HttpClient 没有 GetStringAsync(string, CancellationToken)：走 GetAsync + 读字符串
        using var response = await http.GetAsync("api/audio/devices", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<AudioDevicesResponse>(json, JsonOpts) ?? new AudioDevicesResponse();
    } }

    /// <summary>开始监听。<paramref name="serverDevice"/> = 服务端录音设备序号；<paramref name="outputDevice"/> = 本机播放设备。</summary>
    public void Start(string host, int port, string password, int serverDevice, int outputDevice)
    { using (Watching.Common.Trace.Enter("AudioStreamClient.Start")) {
        Stop();

        try
        {
            _player = new AudioPlayer(outputDevice);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("打不开本机播放设备：" + ex.Message);
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => LoopAsync(host, port, password, serverDevice, token));
    } }

    private async Task LoopAsync(string host, int port, string password, int serverDevice, CancellationToken ct)
    {
        long total = 0;
        try
        {
            // 流式请求：超时必须无限，否则一分钟就被 HttpClient 掐断
            using var http = CreateHttp(host, port, password, Timeout.InfiniteTimeSpan);
            using var response = await http
                .GetAsync("api/audio?dev=" + serverDevice, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string message = "";
                try { message = await response.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }
                StatusChanged?.Invoke($"服务端返回 HTTP {(int)response.StatusCode} {message}".Trim());
                return;
            }

            StatusChanged?.Invoke("正在监听…");

            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var block = new byte[AudioCodec.BlockBytes];
            int filled = 0;

            while (!ct.IsCancellationRequested)
            {
                int n = await Compat.ReadAsync(stream, block, filled, block.Length - filled, ct)
                    .ConfigureAwait(false);
                if (n <= 0)
                {
                    StatusChanged?.Invoke("服务端把声音流断了（重开一次即可重连）");
                    return;
                }

                filled += n;
                if (filled < block.Length) continue;
                filled = 0;

                var pcm = AudioCodec.Decode(block, 0, block.Length);
                total += block.Length;
                BytesReceived?.Invoke(total);
                _player?.Write(pcm, 0, pcm.Length);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("监听失败：" + ex.Message);
        }
    }

    public void Stop()
    { using (Watching.Common.Trace.Enter("AudioStreamClient.Stop")) {
        try { _cts?.Cancel(); } catch { }
        try { _task?.Wait(600); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _task = null;

        try { _player?.Dispose(); } catch { }
        _player = null;

        StatusChanged?.Invoke("已停止");
    } }

    public void Dispose() { using (Watching.Common.Trace.Enter("AudioStreamClient.Dispose")) { Stop(); } }
}

// TracePatch:done
