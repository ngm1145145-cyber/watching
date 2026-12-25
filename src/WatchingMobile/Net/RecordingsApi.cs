using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Mobile;

/// <summary>服务端 /api/recordings 返回的一段录屏（一个 .mjpg = 一小时）。</summary>
public sealed class RecSegment
{
    public string file { get; set; }
    public int frames { get; set; }
    public double fps { get; set; }
    public string start { get; set; }
    public string end { get; set; }
    public long bytes { get; set; }

    /// <summary>服务端是否有同名的 MP4。</summary>
    public bool mp4 { get; set; }


    /// <summary>按真实时间轴算出来的回放帧率：帧数 / 实际时长（索引里的 fps 固定是 5，靠不住）。</summary>
    public double PlaybackFps { get; private set; } = 5;

    public string Title { get; private set; }
    public string Meta { get; private set; }

    public void Normalize()
    {
        Title = file ?? "";
        if (Title.EndsWith(".mjpg", StringComparison.OrdinalIgnoreCase))
            Title = Title.Substring(0, Title.Length - 5);

        // 新格式：2026-11-06_21-00（5 分钟一段）；老格式：2026-11-01_19（每小时一段）
        if (DateTime.TryParseExact(Title, "yyyy-MM-dd_HH-mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var seg))
        {
            Title = seg.ToString("MM-dd HH:mm");
        }
        else if (DateTime.TryParseExact(Title, "yyyy-MM-dd_HH", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var hour))
        {
            Title = hour.ToString("MM-dd HH:00") + "–" + hour.AddHours(1).ToString("HH:00");
        }

        var s = ParseTime(start);
        var e = ParseTime(end);
        var seconds = 0.0;
        if (s.HasValue && e.HasValue && e.Value > s.Value) seconds = (e.Value - s.Value).TotalSeconds;

        var real = seconds > 1 && frames > 1 ? (frames - 1) / seconds : (fps > 0 ? fps : 5);
        PlaybackFps = Math.Max(1.0, Math.Min(15.0, real));

        var dur = seconds > 1 ? " · " + FormatDuration(TimeSpan.FromSeconds(seconds)) : "";
        Meta = frames + " 帧 · " + FormatSize(bytes) + dur;
    }

    private static DateTime? ParseTime(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return null;
        if (DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var dto))
            return dto.LocalDateTime;
        return null;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }

    public static string FormatDuration(TimeSpan d)
    {
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours} 小时 {d.Minutes} 分";
        if (d.TotalMinutes >= 1) return $"{d.Minutes} 分 {d.Seconds} 秒";
        return $"{d.Seconds} 秒";
    }
}

/// <summary>
/// 录屏接口的只读客户端（和 Windows 客户端用同一套接口）：
/// 列表 / 按帧取图 / 删除。看录屏不会让服务端多抓一次屏。
/// </summary>
public sealed class RecordingsApi : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public RecordingsApi(string host, int port, string password)
    {
        BaseUrl = $"http://{host}:{port}";
        _http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            // 第一次打开一段旧录屏，服务端要扫一遍文件建帧索引（1~2 秒），超时给宽一点
            Timeout = TimeSpan.FromSeconds(60)
        };

        if (!string.IsNullOrEmpty(password))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
    }

    public async Task<List<RecSegment>> GetIndexAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync("api/recordings", ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("服务端需要访问密码");

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("服务端返回 HTTP " + (int)resp.StatusCode);

        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var list = JsonSerializer.Deserialize<List<RecSegment>>(json, JsonOpts) ?? new List<RecSegment>();
        foreach (var seg in list) seg?.Normalize();
        return list;
    }

    public async Task<byte[]> GetFrameAsync(string file, int index, CancellationToken ct)
    {
        var url = "api/recordings/" + Uri.EscapeDataString(file) + "/frame?i=" + index;
        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>下载同名的 MP4 / MKV（没有返回 null）。</summary>
    public async Task<byte[]> GetVideoAsync(string file, string extension, CancellationToken ct = default)
    {
        string ext = (extension ?? "").ToLowerInvariant();
        if (ext != "mp4") return null;

        try
        {
            using var resp = await _http.GetAsync(BaseUrl + "/api/recordings/" + Uri.EscapeDataString(file) + "/" + ext, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
    }

    public async Task<bool> DeleteAsync(string file, CancellationToken ct)
    {
        try
        {
            using var resp = await _http
                .DeleteAsync("api/recordings/" + Uri.EscapeDataString(file), ct)
                .ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) { return false; }
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
