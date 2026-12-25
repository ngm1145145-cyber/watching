using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Mobile;

// ---------------- 服务端 /api/files/* 的返回结构 ----------------
// 字段**逐个照抄服务端 FileService.cs 的 POCO**，JSON 名用 [JsonPropertyName] 钉死：
// 服务端发的是 isDir / canUp / entries / totalBytes，客户端以前写的是 dir / canGoUp / items / total，
// 名字对不上时 PropertyNameCaseInsensitive 一点用都没有（isDir ≠ dir），列表会整片空。
// 服务端用 WhenWritingNull 序列化，缺字段是常态，所以每个属性都得能缺省。

/// <summary>一块磁盘（GET /api/files/drives → drives[]）。</summary>
public sealed class FsDrive
{
    /// <summary>盘符根 "C:\"。</summary>
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>盘符 "C:"。</summary>
    [JsonPropertyName("letter")] public string letter { get; set; }

    [JsonPropertyName("label")] public string label { get; set; }
    [JsonPropertyName("format")] public string format { get; set; }

    /// <summary>fixed / removable / network / cdrom / ram / unknown。</summary>
    [JsonPropertyName("type")] public string type { get; set; }

    /// <summary>是否就绪（没插盘的读卡器是 false）。</summary>
    [JsonPropertyName("ready")] public bool ready { get; set; }

    [JsonPropertyName("totalBytes")] public long totalBytes { get; set; }
    [JsonPropertyName("freeBytes")] public long freeBytes { get; set; }
    [JsonPropertyName("usedBytes")] public long usedBytes { get; set; }

    /// <summary>已用百分比（0~100，服务端保留 1 位小数）。</summary>
    [JsonPropertyName("usedPercent")] public double usedPercent { get; set; }

    [JsonPropertyName("totalText")] public string totalText { get; set; }
    [JsonPropertyName("freeText")] public string freeText { get; set; }

    /// <summary>
    /// 已用百分比（服务端没给就自己算）。名字特意不叫 UsedPercent：
    /// 和 JSON 的 usedPercent 只差大小写，在 PropertyNameCaseInsensitive 下会被当成重复成员抛异常。
    /// </summary>
    [JsonIgnore]
    public double UsedPercentValue
    {
        get
        {
            if (usedPercent > 0) return Math.Max(0, Math.Min(100, usedPercent));
            if (totalBytes <= 0) return 0;

            long used = usedBytes > 0 ? usedBytes : totalBytes - freeBytes;
            if (used < 0) used = 0;
            return Math.Max(0, Math.Min(100, used * 100.0 / totalBytes));
        }
    }

    public string NameText => string.IsNullOrEmpty(name) ? "?" : name;
    public string LabelText => string.IsNullOrEmpty(label) ? "本地磁盘" : label;
}

/// <summary>盘符列表（GET /api/files/drives）。</summary>
public sealed class FsDriveList
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("count")] public int count { get; set; }
    [JsonPropertyName("drives")] public List<FsDrive> drives { get; set; }
}

/// <summary>目录里的一项（GET /api/files → entries[]）。</summary>
public sealed class FsEntry
{
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>完整路径（服务端拼好了，手机端直接用，不用自己拼）。</summary>
    [JsonPropertyName("path")] public string path { get; set; }

    /// <summary>"dir" / "file"。</summary>
    [JsonPropertyName("kind")] public string kind { get; set; }

    /// <summary>是不是目录（服务端主字段）。</summary>
    [JsonPropertyName("isDir")] public bool isDir { get; set; }

    [JsonPropertyName("size")] public long size { get; set; }
    [JsonPropertyName("sizeText")] public string sizeText { get; set; }

    /// <summary>修改时间 "yyyy-MM-dd HH:mm:ss"（不是 mtime）。</summary>
    [JsonPropertyName("modified")] public string modified { get; set; }

    [JsonPropertyName("modifiedMs")] public long modifiedMs { get; set; }

    /// <summary>扩展名（含点、小写，目录为空串）。</summary>
    [JsonPropertyName("ext")] public string ext { get; set; }

    [JsonPropertyName("hidden")] public bool hidden { get; set; }
    [JsonPropertyName("link")] public bool link { get; set; }

    /// <summary>isDir / kind 任一给全就能判断（服务端两个都发）。</summary>
    [JsonIgnore]
    public bool IsDirectory => isDir || string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一个目录的内容（GET /api/files?path=...）。</summary>
public sealed class FsListing
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("code")] public string code { get; set; }
    [JsonPropertyName("error")] public string error { get; set; }

    [JsonPropertyName("path")] public string path { get; set; }
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>上一级目录（盘符根 / 此电脑时是 null）。</summary>
    [JsonPropertyName("parent")] public string parent { get; set; }

    /// <summary>还能不能往上（不是 canGoUp）。</summary>
    [JsonPropertyName("canUp")] public bool canUp { get; set; }

    /// <summary>"computer" 或 "directory"。</summary>
    [JsonPropertyName("kind")] public string kind { get; set; }

    [JsonPropertyName("count")] public int count { get; set; }
    [JsonPropertyName("truncated")] public bool truncated { get; set; }
    [JsonPropertyName("maxEntries")] public int maxEntries { get; set; }
    [JsonPropertyName("cacheMs")] public int cacheMs { get; set; }
    [JsonPropertyName("cached")] public bool cached { get; set; }

    /// <summary>目录里的项（不是 items）。</summary>
    [JsonPropertyName("entries")] public List<FsEntry> entries { get; set; }

    /// <summary>path 为空（「此电脑」）时才有内容。</summary>
    [JsonPropertyName("drives")] public List<FsDrive> drives { get; set; }
}

/// <summary>
/// 单个文件的详情（GET /api/files/detail?path=...）。
/// 图片尺寸 / 音视频参数都是**平铺的顶层字段**，服务端没有嵌套的 "extra" 对象。
/// </summary>
public sealed class FsDetail
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("code")] public string code { get; set; }
    [JsonPropertyName("error")] public string error { get; set; }

    [JsonPropertyName("path")] public string path { get; set; }
    [JsonPropertyName("name")] public string name { get; set; }
    [JsonPropertyName("ext")] public string ext { get; set; }

    /// <summary>"file" / "dir"。</summary>
    [JsonPropertyName("kind")] public string kind { get; set; }

    [JsonPropertyName("isDir")] public bool isDir { get; set; }
    [JsonPropertyName("size")] public long size { get; set; }
    [JsonPropertyName("sizeText")] public string sizeText { get; set; }
    [JsonPropertyName("drive")] public string drive { get; set; }

    [JsonPropertyName("created")] public string created { get; set; }
    [JsonPropertyName("modified")] public string modified { get; set; }
    [JsonPropertyName("accessed")] public string accessed { get; set; }

    [JsonPropertyName("readOnly")] public bool readOnly { get; set; }
    [JsonPropertyName("hidden")] public bool hidden { get; set; }
    [JsonPropertyName("system")] public bool system { get; set; }
    [JsonPropertyName("archive")] public bool archive { get; set; }
    [JsonPropertyName("link")] public bool link { get; set; }
    [JsonPropertyName("attributes")] public string attributes { get; set; }

    /// <summary>image / video / audio / text / binary / directory（不是 kind）。</summary>
    [JsonPropertyName("preview")] public string preview { get; set; }

    [JsonPropertyName("mime")] public string mime { get; set; }

    // ---------------- 图片 ----------------
    [JsonPropertyName("width")] public int? width { get; set; }
    [JsonPropertyName("height")] public int? height { get; set; }
    [JsonPropertyName("pixelFormat")] public string pixelFormat { get; set; }
    [JsonPropertyName("imageFormat")] public string imageFormat { get; set; }

    // ---------------- 视频 / 音频 ----------------
    [JsonPropertyName("container")] public string container { get; set; }
    [JsonPropertyName("durationSeconds")] public double? durationSeconds { get; set; }
    [JsonPropertyName("durationText")] public string durationText { get; set; }
    [JsonPropertyName("bitrateKbps")] public int? bitrateKbps { get; set; }
    [JsonPropertyName("sampleRate")] public int? sampleRate { get; set; }
    [JsonPropertyName("channels")] public int? channels { get; set; }
    [JsonPropertyName("bitsPerSample")] public int? bitsPerSample { get; set; }
    [JsonPropertyName("hasVideo")] public bool? hasVideo { get; set; }
    [JsonPropertyName("hasAudio")] public bool? hasAudio { get; set; }
    [JsonPropertyName("mediaError")] public string mediaError { get; set; }

    // ---------------- 文本 ----------------
    [JsonPropertyName("lines")] public int? lines { get; set; }
    [JsonPropertyName("encoding")] public string encoding { get; set; }
    [JsonPropertyName("textPreview")] public string textPreview { get; set; }
    [JsonPropertyName("textTruncated")] public bool textTruncated { get; set; }

    // ---------------- 目录统计 ----------------
    [JsonPropertyName("fileCount")] public int? fileCount { get; set; }
    [JsonPropertyName("dirCount")] public int? dirCount { get; set; }
    [JsonPropertyName("totalBytes")] public long? totalBytes { get; set; }
    [JsonPropertyName("totalBytesText")] public string totalBytesText { get; set; }
    [JsonPropertyName("statPartial")] public bool? statPartial { get; set; }

    [JsonIgnore]
    public bool HasMediaInfo =>
        (width.HasValue && width.Value > 0) || (height.HasValue && height.Value > 0) ||
        (durationSeconds.HasValue && durationSeconds.Value > 0) ||
        (bitrateKbps.HasValue && bitrateKbps.Value > 0);
}

/// <summary>文件接口返回了 401/403/其它非成功状态码。</summary>
public sealed class FilesApiException : Exception
{
    public HttpStatusCode Status { get; }

    /// <summary>服务端错误体里的机器可读原因（badpath / link / denied / notfound / notdir …）。</summary>
    public string Code { get; }

    /// <summary>服务端错误体里的中文说明（{ok:false,code,error} 的 error）。</summary>
    public string ServerError { get; }

    public FilesApiException(HttpStatusCode status, string message, string code = null, string serverError = null)
        : base(message)
    {
        Status = status;
        Code = code;
        ServerError = serverError;
    }

    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;

    public bool IsForbidden => Status == HttpStatusCode.Forbidden;

    /// <summary>401 = 密码错，403 = 服务端没授权这台设备（第一次会在服务端弹窗确认）。</summary>
    public string FriendlyMessage
    {
        get
        {
            if (IsUnauthorized) return "密码错误：服务端拒绝了这个访问密码";
            if (!string.IsNullOrEmpty(ServerError)) return ServerError;
            if (IsForbidden) return "需要服务端授权（第一次访问会在服务端弹窗确认）";
            return "服务端返回 HTTP " + (int)Status;
        }
    }
}

/// <summary>
/// 服务端文件接口的手机端客户端（和 Windows 客户端用同一套接口）：
/// 盘符 / 目录 / 详情 / 文本预览 / 流式下载。
/// 写法照 RecordingsApi：HttpClient + Basic 鉴权 + BaseUrl。
/// 下载一律 HttpCompletionOption.ResponseHeadersRead 流式读，绝不 ReadAsByteArrayAsync。
/// </summary>
public sealed class FilesApi : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public FilesApi(string host, int port, string password)
    {
        BaseUrl = "http://" + host + ":" + port;

        _http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            // 目录最多 5000 项，JSON 可能一两兆；再加上手机 WiFi 不稳，超时给宽一点
            Timeout = TimeSpan.FromSeconds(60)
        };

        if (!string.IsNullOrEmpty(password))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
    }

    // ---------------- 元数据 ----------------

    public async Task<List<FsDrive>> GetDrivesAsync(CancellationToken ct)
    {
        var json = await GetJsonAsync("api/files/drives", ct).ConfigureAwait(false);
        var resp = Parse<FsDriveList>(json);

        var list = new List<FsDrive>();
        if (resp?.drives == null) return list;
        foreach (var drive in resp.drives)
        {
            if (drive == null || string.IsNullOrEmpty(drive.name)) continue;
            list.Add(drive);
        }
        return list;
    }

    public async Task<FsListing> GetFilesAsync(string path, CancellationToken ct)
    {
        var json = await GetJsonAsync("api/files?path=" + Uri.EscapeDataString(path ?? ""), ct)
            .ConfigureAwait(false);
        var resp = Parse<FsListing>(json);
        if (resp == null) throw new InvalidOperationException("服务端返回了空的目录列表");

        if (resp.entries == null) resp.entries = new List<FsEntry>();
        resp.entries.RemoveAll(x => x == null || string.IsNullOrEmpty(x.name));

        // 服务端已经排好（目录在前、按名），这里兜底再排一次
        resp.entries.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
        });

        return resp;
    }

    public async Task<FsDetail> GetDetailAsync(string path, CancellationToken ct)
    {
        var json = await GetJsonAsync("api/files/detail?path=" + Uri.EscapeDataString(path ?? ""), ct)
            .ConfigureAwait(false);
        return Parse<FsDetail>(json);
    }

    /// <summary>
    /// 文本预览：二进制服务端返回 415，这里返回 null（不是错误）。
    /// **maxChars 的单位是字符**（服务端 ReadTextPreview 直接当字符上限，1~200000 截断），不是 KB。
    /// </summary>
    public async Task<string> GetTextPreviewAsync(string path, int maxChars, CancellationToken ct)
    {
        var url = "api/files/preview?path=" + Uri.EscapeDataString(path ?? "") + "&max=" + maxChars;
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.UnsupportedMediaType) return null;
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;

        await EnsureSuccessAsync(resp).ConfigureAwait(false);

        var type = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (type.Length > 0 && type.IndexOf("text", StringComparison.OrdinalIgnoreCase) < 0 &&
            type.IndexOf("json", StringComparison.OrdinalIgnoreCase) < 0 &&
            type.IndexOf("xml", StringComparison.OrdinalIgnoreCase) < 0)
            return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0) return "";

        int start = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3;
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) start = 2;
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) start = 2;

        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    // ---------------- 下载（流式） ----------------

    /// <summary>
    /// 把文件流式写进 dest（调用方负责打开/关闭 dest）。
    /// progress 在后台线程回调：(已收字节, 总字节)；总字节为 0 表示服务端没给 Content-Length。
    /// </summary>
    public async Task DownloadToStreamAsync(string path, Stream dest, Action<long, long> progress,
        CancellationToken ct)
    {
        if (dest == null) throw new ArgumentNullException(nameof(dest));

        var url = "api/files/download?path=" + Uri.EscapeDataString(path ?? "");
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);

        long total = resp.Content.Headers.ContentLength ?? 0;
        using var source = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        if (source == null) throw new InvalidOperationException("服务端没有返回文件内容");

        var buffer = new byte[81920];
        long received = 0;
        progress?.Invoke(0, total);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read <= 0) break;

            await dest.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            received += read;
            progress?.Invoke(received, total);
        }

        await dest.FlushAsync(ct).ConfigureAwait(false);
        progress?.Invoke(received, total <= 0 ? received : total);
    }

    /// <summary>下载到内存（图片预览用）；超过 maxBytes 返回 null，别把大文件读进内存。</summary>
    public async Task<byte[]> DownloadBytesAsync(string path, long maxBytes, CancellationToken ct)
    {
        var url = "api/files/download?path=" + Uri.EscapeDataString(path ?? "");
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);

        long total = resp.Content.Headers.ContentLength ?? 0;
        if (maxBytes > 0 && total > maxBytes) return null;

        using var source = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        if (source == null) return null;

        using var ms = new MemoryStream(total > 0 && total < int.MaxValue ? (int)total : 64 * 1024);
        var buffer = new byte[81920];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read <= 0) break;

            if (maxBytes > 0 && ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    // ---------------- 内部 ----------------

    private async Task<string> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    /// <summary>服务端错误体：{ok:false, code:"…", error:"中文"}（401 是纯文本，解析不出来就忽略）。</summary>
    private sealed class ServerErrorBody
    {
        [JsonPropertyName("ok")] public bool ok { get; set; }
        [JsonPropertyName("code")] public string code { get; set; }
        [JsonPropertyName("error")] public string error { get; set; }
    }

    /// <summary>401/403/其它非 2xx 统一抛 FilesApiException（带上服务端的 code/error）。</summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;

        string body = null;
        try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }

        string code = null;
        string serverError = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var err = JsonSerializer.Deserialize<ServerErrorBody>(body, JsonOpts);
                if (err != null)
                {
                    code = string.IsNullOrEmpty(err.code) ? null : err.code;
                    serverError = string.IsNullOrEmpty(err.error) ? null : err.error;
                }
            }
        }
        catch
        {
            // 401 那种纯文本 body 不是 JSON：用状态码兜底
        }

        var status = resp.StatusCode;
        string fallback;
        if (status == HttpStatusCode.Unauthorized) fallback = "服务端需要访问密码（401）";
        else if (status == HttpStatusCode.Forbidden) fallback = "服务端没有授权这台设备访问文件（403）";
        else fallback = "服务端返回 HTTP " + (int)status;

        throw new FilesApiException(status, serverError ?? fallback, code, serverError);
    }

    private static T Parse<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("服务端返回的数据格式不对（可能版本不匹配）：" + ex.Message, ex);
        }
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
