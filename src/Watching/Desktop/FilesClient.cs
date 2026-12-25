using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Desktop;

// ---------------- 服务端 /api/files/* 的返回结构（POCO） ----------------
// 字段**全部照抄服务端 FileService.cs 的 POCO**（JSON 属性名逐个用 [JsonPropertyName] 钉死）：
// 两端字段名不一致时 PropertyNameCaseInsensitive 帮不上忙（isDir ≠ dir），
// 所以这里不依赖大小写，也不依赖"名字碰巧一样"。
// 不用 JsonNumberHandling / JsonConverter：net48（Win7 版）的 System.Text.Json 是 Compat\Json.cs
// 的替代实现，只认 [JsonPropertyName] 和 [JsonIgnore]。
// 服务端用 DefaultIgnoreCondition=WhenWritingNull 序列化，所以"没这个字段"是常态，
// 客户端所有属性都必须能缺省。

/// <summary>一块磁盘（GET /api/files/drives → drives[]、GET /api/files?path=（此电脑）→ drives[]）。</summary>
public sealed class DriveEntry
{
    /// <summary>盘符根，例如 "C:\"（进这个路径就能列目录）。</summary>
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>盘符，例如 "C:"。</summary>
    [JsonPropertyName("letter")] public string letter { get; set; }

    /// <summary>卷标（未就绪/无卷标时是空串）。</summary>
    [JsonPropertyName("label")] public string label { get; set; }

    /// <summary>文件系统格式（NTFS / exFAT / FAT32…）。</summary>
    [JsonPropertyName("format")] public string format { get; set; }

    /// <summary>fixed / removable / network / cdrom / ram / unknown。</summary>
    [JsonPropertyName("type")] public string type { get; set; }

    /// <summary>是否就绪（没插盘的读卡器是 false，容量字段全 0）。</summary>
    [JsonPropertyName("ready")] public bool ready { get; set; }

    [JsonPropertyName("totalBytes")] public long totalBytes { get; set; }
    [JsonPropertyName("freeBytes")] public long freeBytes { get; set; }
    [JsonPropertyName("usedBytes")] public long usedBytes { get; set; }

    /// <summary>已用百分比（0~100，服务端保留 1 位小数）。</summary>
    [JsonPropertyName("usedPercent")] public double usedPercent { get; set; }

    /// <summary>服务端格式化好的容量文本（"238.4 GB"），没有就自己算。</summary>
    [JsonPropertyName("totalText")] public string totalText { get; set; }

    /// <summary>服务端格式化好的可用空间文本。</summary>
    [JsonPropertyName("freeText")] public string freeText { get; set; }

    /// <summary>
    /// 已用百分比（服务端没给 usedPercent 时用 usedBytes/totalBytes 自己算）。
    /// 名字特意不叫 UsedPercent：那个名字和 JSON 里的 usedPercent 只差大小写，
    /// 在 PropertyNameCaseInsensitive 下会被 System.Text.Json 当成重复成员直接抛异常。
    /// 计算属性不进 JSON，必须 [JsonIgnore]。
    /// </summary>
    [JsonIgnore]
    public double UsedPercentValue
    {
        get
        {
            if (usedPercent > 0) return Compat.Clamp(usedPercent, 0, 100);
            if (totalBytes <= 0) return 0;

            long used = usedBytes > 0 ? usedBytes : totalBytes - freeBytes;
            if (used < 0) used = 0;
            return Compat.Clamp(used * 100.0 / totalBytes, 0, 100);
        }
    }

    /// <summary>是否就绪（老服务端不给 ready 时按"有容量"算）。</summary>
    [JsonIgnore]
    public bool ReadyOrHasSpace => ready || totalBytes > 0;
}

/// <summary>盘符列表（GET /api/files/drives）。</summary>
public sealed class DriveListResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("count")] public int count { get; set; }
    [JsonPropertyName("drives")] public List<DriveEntry> drives { get; set; }
}

/// <summary>目录里的一项（GET /api/files → entries[] 元素）。</summary>
public sealed class FileEntry
{
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>完整路径（服务端已经拼好，客户端直接用，不用自己拼）。</summary>
    [JsonPropertyName("path")] public string path { get; set; }

    /// <summary>"dir" / "file"。</summary>
    [JsonPropertyName("kind")] public string kind { get; set; }

    /// <summary>是不是目录（服务端主字段；kind 是同一件事的字符串形态）。</summary>
    [JsonPropertyName("isDir")] public bool isDir { get; set; }

    [JsonPropertyName("size")] public long size { get; set; }

    /// <summary>服务端格式化好的大小文本（目录是空串）。</summary>
    [JsonPropertyName("sizeText")] public string sizeText { get; set; }

    /// <summary>修改时间 "yyyy-MM-dd HH:mm:ss"（拿不到就是空串）。</summary>
    [JsonPropertyName("modified")] public string modified { get; set; }

    /// <summary>修改时间的 Unix 毫秒（排序用，拿不到就是 0）。</summary>
    [JsonPropertyName("modifiedMs")] public long modifiedMs { get; set; }

    /// <summary>扩展名（含点、小写，目录为空串）。</summary>
    [JsonPropertyName("ext")] public string ext { get; set; }

    [JsonPropertyName("hidden")] public bool hidden { get; set; }

    /// <summary>符号链接 / 联接点：列出来但不允许进入（服务端会拒绝），客户端可以灰显。</summary>
    [JsonPropertyName("link")] public bool link { get; set; }

    /// <summary>isDir 和 kind 二选一都能判断（服务端两个都发，老服务端只发其中一个也不至于认错）。</summary>
    [JsonIgnore]
    public bool IsDirectory => isDir || string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一个目录的内容（GET /api/files?path=...；path 为空 = 「此电脑」）。</summary>
public sealed class FilesListingResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }

    /// <summary>出错时的机器可读原因：badpath / link / denied / notfound / notdir / error。</summary>
    [JsonPropertyName("code")] public string code { get; set; }

    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>当前目录完整路径（"此电脑" 时是空串）。</summary>
    [JsonPropertyName("path")] public string path { get; set; }

    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>上一级目录；已经是盘符根 / "此电脑" 时为 null。</summary>
    [JsonPropertyName("parent")] public string parent { get; set; }

    /// <summary>还能不能往上（false = 客户端显示「此电脑」）。</summary>
    [JsonPropertyName("canUp")] public bool canUp { get; set; }

    /// <summary>"computer"（盘符列表）或 "directory"。</summary>
    [JsonPropertyName("kind")] public string kind { get; set; }

    [JsonPropertyName("count")] public int count { get; set; }

    /// <summary>是否因为超过 5000 项被截断。</summary>
    [JsonPropertyName("truncated")] public bool truncated { get; set; }

    [JsonPropertyName("maxEntries")] public int maxEntries { get; set; }
    [JsonPropertyName("elapsedMs")] public int elapsedMs { get; set; }
    [JsonPropertyName("cacheMs")] public int cacheMs { get; set; }
    [JsonPropertyName("cached")] public bool cached { get; set; }

    [JsonPropertyName("entries")] public List<FileEntry> entries { get; set; }

    /// <summary>只有 path 为空（代表「此电脑」）时才有内容。</summary>
    [JsonPropertyName("drives")] public List<DriveEntry> drives { get; set; }
}

/// <summary>
/// 单个文件 / 文件夹的详情（GET /api/files/detail?path=...）。
/// 服务端没有嵌套的 "extra" 对象：图片尺寸、时长、码率都是**平铺的顶层字段**，没有就是 null。
/// </summary>
public sealed class FileDetailResponse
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

    /// <summary>所在盘符根（"C:\"）。</summary>
    [JsonPropertyName("drive")] public string drive { get; set; }

    [JsonPropertyName("created")] public string created { get; set; }
    [JsonPropertyName("modified")] public string modified { get; set; }
    [JsonPropertyName("accessed")] public string accessed { get; set; }
    [JsonPropertyName("createdMs")] public long createdMs { get; set; }
    [JsonPropertyName("modifiedMs")] public long modifiedMs { get; set; }
    [JsonPropertyName("accessedMs")] public long accessedMs { get; set; }

    [JsonPropertyName("readOnly")] public bool readOnly { get; set; }
    [JsonPropertyName("hidden")] public bool hidden { get; set; }
    [JsonPropertyName("system")] public bool system { get; set; }
    [JsonPropertyName("archive")] public bool archive { get; set; }
    [JsonPropertyName("link")] public bool link { get; set; }

    /// <summary>人类可读的属性串，例如「只读 隐藏」。</summary>
    [JsonPropertyName("attributes")] public string attributes { get; set; }

    /// <summary>
    /// 能不能在线看：image / video / audio / text / binary / directory。
    /// 注意这**不是** <see cref="kind"/>：kind 只说 file/dir。
    /// </summary>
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

    /// <summary>解析失败时的说明（不影响其它字段）。</summary>
    [JsonPropertyName("mediaError")] public string mediaError { get; set; }

    // ---------------- 文本 / 文档 ----------------
    [JsonPropertyName("lines")] public int? lines { get; set; }
    [JsonPropertyName("encoding")] public string encoding { get; set; }
    [JsonPropertyName("textPreview")] public string textPreview { get; set; }
    [JsonPropertyName("textTruncated")] public bool textTruncated { get; set; }

    // ---------------- 可执行 ----------------
    [JsonPropertyName("fileVersion")] public string fileVersion { get; set; }
    [JsonPropertyName("productVersion")] public string productVersion { get; set; }
    [JsonPropertyName("productName")] public string productName { get; set; }
    [JsonPropertyName("fileDescription")] public string fileDescription { get; set; }
    [JsonPropertyName("companyName")] public string companyName { get; set; }

    // ---------------- 目录统计 ----------------
    [JsonPropertyName("fileCount")] public int? fileCount { get; set; }
    [JsonPropertyName("dirCount")] public int? dirCount { get; set; }
    [JsonPropertyName("totalBytes")] public long? totalBytes { get; set; }
    [JsonPropertyName("totalBytesText")] public string totalBytesText { get; set; }

    /// <summary>true = 到了 2 秒 / 20 万项上限，数字只是「部分统计」。</summary>
    [JsonPropertyName("statPartial")] public bool? statPartial { get; set; }

    [JsonPropertyName("statMs")] public int? statMs { get; set; }
    [JsonPropertyName("statItems")] public int? statItems { get; set; }

    [JsonPropertyName("cached")] public bool cached { get; set; }

    /// <summary>详情里有没有"图片尺寸 / 音视频参数"这类附加信息。</summary>
    [JsonIgnore]
    public bool HasMediaInfo =>
        (width.HasValue && width.Value > 0) || (height.HasValue && height.Value > 0) ||
        (durationSeconds.HasValue && durationSeconds.Value > 0) ||
        (bitrateKbps.HasValue && bitrateKbps.Value > 0);
}

/// <summary>下载进度（Received 已收字节，Total 总字节；Total 为 0 表示服务端没给 Content-Length）。</summary>
public sealed class FileDownloadProgress
{
    public long Received { get; }
    public long Total { get; }

    public FileDownloadProgress(long received, long total)
    {
        Received = received;
        Total = total;
    }
}

/// <summary>文件接口返回了 401/403/其它非成功状态码。</summary>
public sealed class FilesHttpException : Exception
{
    public HttpStatusCode Status { get; }

    /// <summary>服务端错误体里的机器可读原因（badpath / link / denied / notfound / notdir / error…）。</summary>
    public string Code { get; }

    /// <summary>服务端错误体里的中文说明（{ok:false,code,error} 的 error 字段）。</summary>
    public string ServerError { get; }

    public FilesHttpException(HttpStatusCode status, string message, string code = null, string serverError = null)
        : base(message)
    {
        Status = status;
        Code = code;
        ServerError = serverError;
    }

    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;
    public bool IsForbidden => Status == HttpStatusCode.Forbidden;

    /// <summary>给用户看的说法：401 = 密码错，403 = 服务端没授权这台设备。</summary>
    public string FriendlyMessage
    {
        get
        {
            if (IsUnauthorized) return "密码错误：服务端拒绝了这个访问密码。";

            // 403 时服务端会给出具体原因（没开文件访问 / 正在等确认 / 路径越界…），优先用它
            if (!string.IsNullOrEmpty(ServerError)) return ServerError;
            if (IsForbidden) return "需要服务端授权（第一次访问会在服务端弹窗确认）。";
            return "服务端返回 HTTP " + (int)Status;
        }
    }
}

/// <summary>
/// 服务端文件接口的客户端（列表 / 盘符 / 详情 / 文本预览 / 流式下载）。
/// 写法照 RecordingsClient：HttpClient + Basic 鉴权 + BaseUrl，一处只管一件事。
/// 下载**必须**流式（ResponseHeadersRead），大文件不能整个读进内存。
/// </summary>
public sealed class FilesClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>目录最多 5000 项，JSON 可能 1~2MB：超时和录屏那块一样宽一点。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public FilesClient(string host, int port, string password)
    {
        BaseUrl = $"http://{host}:{port}";

        _http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            Timeout = RequestTimeout
        };

        if (!string.IsNullOrEmpty(password))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
    }

    // ---------------- 元数据 ----------------

    /// <summary>GET /api/files/drives —— 「此电脑」的盘符列表。</summary>
    public async Task<List<DriveEntry>> GetDrivesAsync(CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.GetDrivesAsync")) {
        var json = await GetJsonAsync("api/files/drives", ct).ConfigureAwait(false);
        var resp = Parse<DriveListResponse>(json);

        var list = new List<DriveEntry>();
        if (resp?.drives == null) return list;
        foreach (var d in resp.drives)
        {
            if (d == null || string.IsNullOrEmpty(d.name)) continue;
            list.Add(d);
        }
        return list;
    } }

    /// <summary>GET /api/files?path=D:\Media —— 目录内容（服务端已排好：目录在前、按名排序）。</summary>
    public async Task<FilesListingResponse> GetFilesAsync(string path, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.GetFilesAsync")) {
        var json = await GetJsonAsync("api/files?path=" + Uri.EscapeDataString(path ?? ""), ct)
            .ConfigureAwait(false);
        var resp = Parse<FilesListingResponse>(json);
        if (resp == null) throw new InvalidOperationException("服务端返回了空的目录列表");

        if (resp.entries == null) resp.entries = new List<FileEntry>();
        resp.entries.RemoveAll(x => x == null || string.IsNullOrEmpty(x.name));

        // 服务端保证「目录在前、按名排序」，这里再排一次只是兜底（老服务端/字段缺失时不至于乱序）
        resp.entries.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
        });

        return resp;
    } }

    /// <summary>GET /api/files/detail?path=... —— 文件详情（预览对话框顶部那一行）。</summary>
    public async Task<FileDetailResponse> GetDetailAsync(string path, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.GetDetailAsync")) {
        var json = await GetJsonAsync("api/files/detail?path=" + Uri.EscapeDataString(path ?? ""), ct)
            .ConfigureAwait(false);
        return Parse<FileDetailResponse>(json);
    } }

    // ---------------- 预览 ----------------

    /// <summary>
    /// GET /api/files/preview?path=...&amp;max=... —— 文本返回正文；
    /// 二进制服务端返回 415，这里就返回 null（不是错误，代表「没法当文本预览」）。
    ///
    /// **max 的单位是「字符」，不是 KB**：服务端 ReadTextPreview 直接把它当字符上限
    /// （1~200000 之间截断），客户端以前按 KB 传 512，结果只拿到 512 个字符。
    /// </summary>
    public async Task<string> GetTextPreviewAsync(string path, int maxChars = 200000, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.GetTextPreviewAsync")) {
        var url = "api/files/preview?path=" + Uri.EscapeDataString(path ?? "") + "&max=" + maxChars;
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        // 415 = 不是文本；404 = 文件没了/没权限预览，都不弹错误，交给上层走图片/下载那条路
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

        // 服务端可能发 GBK（老 txt），先去 BOM 再按 UTF-8 解，非法字节用替换字符顶上
        return DecodeText(bytes);
    } }

    /// <summary>把文件整个流式下载到 dest（调用方负责打开/关闭 dest）。</summary>
    /// <summary>在服务端启动一个程序（#新功能）。必须先经过客户端的信任确认，才带 confirm=1。</summary>
    public async Task<string> RunProgramAsync(string path, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.RunProgramAsync")) {
        var url = "api/files/run?confirm=1&path=" + Uri.EscapeDataString(path ?? "");
        using var resp = await _http.PostAsync(url, null, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new FilesHttpException(resp.StatusCode, body ?? "");
        return body;
    } }

    public async Task DownloadToStreamAsync(string path, Stream dest,
        IProgress<FileDownloadProgress> progress = null, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.DownloadToStreamAsync")) {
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
        progress?.Report(new FileDownloadProgress(0, total));

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // net48 没有 ReadAsync(Memory<byte>) / ReadAsync(ct)：统一用 (buffer, offset, count, ct)
            int read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read <= 0) break;

            await dest.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            received += read;
            progress?.Report(new FileDownloadProgress(received, total));
        }

        await dest.FlushAsync(ct).ConfigureAwait(false);
        progress?.Report(new FileDownloadProgress(received, total <= 0 ? received : total));
    } }

    /// <summary>
    /// 下载到内存（图片预览用）。超过 maxBytes 就放弃（返回 null）——
    /// 预览不该把一张 300MB 的图整个读进内存。
    /// </summary>
    public async Task<byte[]> DownloadBytesAsync(string path, long maxBytes, CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("FilesClient.DownloadBytesAsync")) {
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
    } }

    // ---------------- 内部 ----------------

    private async Task<string> GetJsonAsync(string url, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("FilesClient.GetJsonAsync")) {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    } }

    /// <summary>服务端错误体：{ok:false, code:"…", error:"中文"}（401 是纯文本，解析不出来就忽略）。</summary>
    private sealed class ServerErrorBody
    {
        [JsonPropertyName("ok")] public bool ok { get; set; }
        [JsonPropertyName("code")] public string code { get; set; }
        [JsonPropertyName("error")] public string error { get; set; }
    }

    /// <summary>
    /// 401/403/其它非 2xx 统一抛 FilesHttpException（带上服务端错误体里的 code/error）。
    /// 只读 body 前几百字节就够：错误提示本来就不长。
    /// </summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
    { using (Watching.Common.Trace.Enter("FilesClient.EnsureSuccessAsync")) {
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

        throw new FilesHttpException(status, serverError ?? fallback, code, serverError);
    } }

    /// <summary>JSON → POCO；解析失败给出人能看懂的异常，别把 JsonException 直接甩给用户。</summary>
    private static T Parse<T>(string json) where T : class
    { using (Watching.Common.Trace.Enter("FilesClient.Parse")) {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("服务端返回的数据格式不对（可能版本不匹配）：" + ex.Message, ex);
        }
    } }

    private static string DecodeText(byte[] bytes)
    { using (Watching.Common.Trace.Enter("FilesClient.DecodeText")) {
        int start = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3;
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) start = 2;
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) start = 2;
        else if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B) return "（这是 gz 压缩文件，不能当文本预览）";

        try
        {
            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }
        catch
        {
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length);
        }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("FilesClient.Dispose")) {
        try { _http.Dispose(); } catch { }
    } }
}

// TracePatch:done
