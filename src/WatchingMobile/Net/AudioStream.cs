using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;

namespace Watching.Mobile;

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
/// 实时监听服务端麦克风：拉 /api/audio（chunked µ-law 流）→ 解码成 PCM16 → AudioTrack 播放。
///
/// 和 Windows 客户端用的是同一套接口，所以手机上听到的就是服务端那台机器的麦克风。
/// </summary>
public sealed class AudioStream : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private CancellationTokenSource _cts;
    private Task _task;
    private AudioTrack _track;

    public event Action<string> StatusChanged;
    public event Action<long> BytesReceived;

    public bool IsRunning => _task != null && !_task.IsCompleted;

    private static HttpClient CreateHttp(string host, int port, string password, TimeSpan timeout)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri("http://" + host + ":" + port + "/"),
            Timeout = timeout
        };
        if (!string.IsNullOrEmpty(password))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":" + password)));
        }
        return http;
    }

    public static async Task<AudioDevicesResponse> GetServerDevicesAsync(string host, int port, string password,
        CancellationToken ct = default)
    {
        using var http = CreateHttp(host, port, password, TimeSpan.FromSeconds(15));
        var json = await http.GetStringAsync("api/audio/devices", ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<AudioDevicesResponse>(json, JsonOpts) ?? new AudioDevicesResponse();
    }

    public void Start(string host, int port, string password, int serverDevice)
    {
        Stop();

        try
        {
            int rate = ULaw.SampleRate;
            int minBuffer = AudioTrack.GetMinBufferSize(rate, ChannelOut.Mono, Android.Media.Encoding.Pcm16bit);
            int bufferBytes = Math.Max(minBuffer * 2, 16000);

            _track = new AudioTrack(Android.Media.Stream.Music, rate, ChannelConfiguration.Mono,
                Android.Media.Encoding.Pcm16bit, bufferBytes, AudioTrackMode.Stream);
            _track.Play();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("打不开音频输出：" + ex.Message);
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => LoopAsync(host, port, password, serverDevice, token));
    }

    private async Task LoopAsync(string host, int port, string password, int serverDevice, CancellationToken ct)
    {
        long total = 0;
        try
        {
            using var http = CreateHttp(host, port, password, Timeout.InfiniteTimeSpan);
            using var response = await http
                .GetAsync("api/audio?dev=" + serverDevice, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string message = "";
                try { message = await response.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }
                StatusChanged?.Invoke("服务端返回 HTTP " + (int)response.StatusCode + " " + message);
                return;
            }

            StatusChanged?.Invoke("正在监听…");

            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var block = new byte[ULaw.BlockBytes];
            int filled = 0;

            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(block, filled, block.Length - filled, ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    StatusChanged?.Invoke("服务端把声音流断了");
                    return;
                }

                filled += n;
                if (filled < block.Length) continue;
                filled = 0;

                var pcm = ULaw.Decode(block, 0, block.Length);
                total += block.Length;
                BytesReceived?.Invoke(total);

                try { _track?.Write(pcm, 0, pcm.Length); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("监听失败：" + ex.Message);
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _task?.Wait(600); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _task = null;

        try
        {
            if (_track != null)
            {
                _track.Stop();
                _track.Release();
                _track.Dispose();
            }
        }
        catch { }
        _track = null;

        StatusChanged?.Invoke("已停止");
    }

    public void Dispose() => Stop();
}
