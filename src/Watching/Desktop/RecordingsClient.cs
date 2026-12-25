using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Desktop;

/// <summary>服务端 /api/recordings 返回的一段录屏（一个 .mjpg = 一小时）。</summary>
public sealed class SegmentInfo
{
    public string file { get; set; }
    public int frames { get; set; }
    public double fps { get; set; }
    public string start { get; set; }
    public string end { get; set; }
    public long bytes { get; set; }

    /// <summary>服务端是否有同名的 MP4（H.264 + AAC）。</summary>
    public bool mp4 { get; set; }


}

/// <summary>
/// 录屏接口的只读客户端：列表 / 按帧取图 / 删除。
/// 服务端只负责录，这里只负责看 —— 看录屏不会让服务端多抓一次屏。
/// </summary>
public sealed class RecordingsClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public RecordingsClient(string host, int port, string password)
    {
        BaseUrl = $"http://{host}:{port}";

        _http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            // 首次打开一段旧录屏，服务端要扫一遍文件建帧索引（1~2 秒），超时给宽一点
            Timeout = TimeSpan.FromSeconds(60)
        };

        if (!string.IsNullOrEmpty(password))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
    }

    /// <summary>GET /api/recordings —— 段列表（服务端已按时间倒序）。</summary>
    public async Task<List<SegmentInfo>> GetIndexAsync(CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("RecordingsClient.GetIndexAsync")) {
        using var resp = await _http.GetAsync("api/recordings", ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("服务端需要访问密码");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"服务端返回 HTTP {(int)resp.StatusCode}");

        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<SegmentInfo>>(json, JsonOpts) ?? new List<SegmentInfo>();
    } }

    /// <summary>GET /api/recordings/{file}/frame?i=N —— 单帧 JPEG；越界/失败返回 null。</summary>
    public async Task<byte[]> GetFrameAsync(string file, int index, CancellationToken ct = default)
    {
        var url = "api/recordings/" + Uri.EscapeDataString(file) + "/frame?i=" + index;
        try
        {
            using var resp = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>GET /api/storage —— 各录屏文件夹占用 + 各磁盘空间（#7/#18）。</summary>
    public async Task<string> GetStorageJsonAsync(CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("RecordingsClient.GetStorageJsonAsync")) {
        try
        {
            using var resp = await _http.GetAsync("api/storage", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch { return null; }
    } }

    /// <summary>GET /api/recordings/{file}/mp4 —— 下载同名 MP4；没有返回 null。</summary>
    public async Task<byte[]> GetVideoAsync(string file, string extension, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("RecordingsClient.GetVideoAsync")) {
        string ext = (extension ?? "").ToLowerInvariant();
        if (ext != "mp4") throw new ArgumentException("extension");

        var url = "api/recordings/" + Uri.EscapeDataString(file) + "/" + ext;
        try
        {
            using var resp = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    } }

    /// <summary>GET /api/recordings/{file}/audio —— 该段的麦克风音频（WAV / µ-law）；没有音频返回 null。</summary>
    public async Task<byte[]> GetAudioAsync(string file, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("RecordingsClient.GetAudioAsync")) {
        var url = "api/recordings/" + Uri.EscapeDataString(file) + "/audio";
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    } }

    /// <summary>DELETE /api/recordings/{file}</summary>
    public async Task<bool> DeleteAsync(string file, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("RecordingsClient.DeleteAsync")) {
        try
        {
            using var resp = await _http
                .DeleteAsync("api/recordings/" + Uri.EscapeDataString(file), ct)
                .ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) { return false; }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("RecordingsClient.Dispose")) {
        try { _http.Dispose(); } catch { }
    } }
}

// TracePatch:done
