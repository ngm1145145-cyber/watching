using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 服务端文件浏览（#26 列表 / #27 下载 / #28 详情 / #29 在线预览 / #33 授权）。
///
/// 设计要点：
///  * **只读**：这里没有任何删除/写入/上传的方法，<see cref="OpenRead"/> 拿到的也是只读流；
///  * **整机可见**：所有盘符，不做白名单目录（授权粒度是「这台设备能不能看」，见 ServerHost）；
///  * **防护**：拒绝 <c>..</c> 越界、拒绝设备路径（<c>\\.\</c>、<c>CON</c>/<c>NUL</c>…）、
///    不跟随符号链接/联接点（<see cref="FileAttributes.ReparsePoint"/>）、单次列目录最多 5000 项；
///  * **不炸线程**：所有磁盘访问都 try/catch，失败返回带 <c>code</c> 的 JSON 错误对象；
///  * **net48 兼容**：不用 Span / async 文件 API / Path.GetRelativePath，时间一律转成字符串
///    （Win7 的 JSON shim 不认 DateTime）；
///  * **性能**：列表和详情在内存里缓存 <see cref="CacheTtlMs"/> 毫秒，
///    客户端 5 秒轮询不会真的每 5 秒把磁盘压一遍。
/// </summary>
public sealed class FileService
{
    /// <summary>单次列目录最多返回多少项（再多就截断并标记 truncated）。</summary>
    public const int MaxEntries = 5000;

    /// <summary>列表/详情的缓存时间（毫秒）：同类请求 5 秒内直接复用。</summary>
    public const int CacheTtlMs = 5000;

    /// <summary>目录统计的时间上限（毫秒）。</summary>
    public const int StatTimeoutMs = 2000;

    /// <summary>目录统计最多数多少个文件系统项，超过就返回「部分统计」。</summary>
    public const int StatMaxItems = 200000;

    private const int CacheMaxEntries = 256;

    // ==================== 返回结构（只用 POCO / List / 基本类型，Win7 的 JSON shim 也认） ====================

    /// <summary>一个盘符。</summary>
    public sealed class DriveEntry
    {
        /// <summary>盘符根，例如 <c>C:\</c>。</summary>
        public string name { get; set; }

        /// <summary>盘符，例如 <c>C:</c>。</summary>
        public string letter { get; set; }

        /// <summary>卷标（可能为空）。</summary>
        public string label { get; set; }

        /// <summary>文件系统格式（NTFS / exFAT / FAT32…）。</summary>
        public string format { get; set; }

        /// <summary>fixed / removable / network / cdrom / ram / unknown。</summary>
        public string type { get; set; }

        /// <summary>是否就绪（没插盘的读卡器是 false）。</summary>
        public bool ready { get; set; }

        public long totalBytes { get; set; }
        public long freeBytes { get; set; }
        public long usedBytes { get; set; }

        /// <summary>已用百分比（0~100，保留 1 位小数）。</summary>
        public double usedPercent { get; set; }

        public string totalText { get; set; }
        public string freeText { get; set; }
    }

    /// <summary>目录里的一个子项。</summary>
    public sealed class FileEntry
    {
        public string name { get; set; }

        /// <summary>完整路径（客户端下次请求直接用这个，不用自己拼）。</summary>
        public string path { get; set; }

        /// <summary>"dir" / "file"。</summary>
        public string kind { get; set; }

        public bool isDir { get; set; }
        public long size { get; set; }
        public string sizeText { get; set; }

        /// <summary>修改时间（"yyyy-MM-dd HH:mm:ss"，拿不到就是空串）。</summary>
        public string modified { get; set; }

        /// <summary>修改时间的 Unix 毫秒（排序用，拿不到就是 0）。</summary>
        public long modifiedMs { get; set; }

        /// <summary>扩展名（含点，小写，目录为空串）。</summary>
        public string ext { get; set; }

        public bool hidden { get; set; }

        /// <summary>
        /// 是不是符号链接 / 联接点：列出来但不允许进入（不跟随），客户端可以灰显。
        /// </summary>
        public bool link { get; set; }
    }

    /// <summary>目录列表结果。</summary>
    public sealed class DirListing
    {
        public bool ok { get; set; }

        /// <summary>出错时的机器可读原因：badpath / link / denied / notfound / notdir / error。</summary>
        public string code { get; set; }

        public string error { get; set; }

        /// <summary>当前目录完整路径（"此电脑" 时为空串）。</summary>
        public string path { get; set; }

        public string name { get; set; }

        /// <summary>上一级目录；已经是盘符根 / "此电脑" 时为 null。</summary>
        public string parent { get; set; }

        /// <summary>还能不能往上（false 时客户端显示「此电脑」）。</summary>
        public bool canUp { get; set; }

        /// <summary>"computer"（盘符列表）或 "directory"。</summary>
        public string kind { get; set; }

        public int count { get; set; }

        /// <summary>是否因为超过 5000 项被截断。</summary>
        public bool truncated { get; set; }

        public int maxEntries { get; set; }
        public int elapsedMs { get; set; }

        /// <summary>客户端下次轮询的间隔建议（= 缓存时间）。</summary>
        public int cacheMs { get; set; }

        public bool cached { get; set; }

        public List<FileEntry> entries { get; set; } = new List<FileEntry>();

        /// <summary>只有 <see cref="path"/> 为空（代表「此电脑」）时才有内容。</summary>
        public List<DriveEntry> drives { get; set; }
    }

    /// <summary>文件 / 文件夹详情（#28）。按类型只填有意义的字段，其余为 null（JSON 里直接不出现）。</summary>
    public sealed class FileDetail
    {
        public bool ok { get; set; }
        public string code { get; set; }
        public string error { get; set; }

        public string path { get; set; }
        public string name { get; set; }
        public string ext { get; set; }

        /// <summary>"file" / "dir"。</summary>
        public string kind { get; set; }

        public bool isDir { get; set; }
        public long size { get; set; }
        public string sizeText { get; set; }

        /// <summary>所在盘符根（"C:\"）。</summary>
        public string drive { get; set; }

        public string created { get; set; }
        public string modified { get; set; }
        public string accessed { get; set; }
        public long createdMs { get; set; }
        public long modifiedMs { get; set; }
        public long accessedMs { get; set; }

        public bool readOnly { get; set; }
        public bool hidden { get; set; }
        public bool system { get; set; }
        public bool archive { get; set; }
        public bool link { get; set; }

        /// <summary>人类可读的属性串，例如「只读 隐藏」。</summary>
        public string attributes { get; set; }

        /// <summary>image / video / audio / text / binary / directory（#29 用它判断能不能在线看）。</summary>
        public string preview { get; set; }

        public string mime { get; set; }

        // ---------------- 图片 ----------------
        public int? width { get; set; }
        public int? height { get; set; }
        public string pixelFormat { get; set; }
        public string imageFormat { get; set; }

        // ---------------- 视频 / 音频 ----------------
        public string container { get; set; }
        public double? durationSeconds { get; set; }
        public string durationText { get; set; }
        public int? bitrateKbps { get; set; }
        public int? sampleRate { get; set; }
        public int? channels { get; set; }
        public int? bitsPerSample { get; set; }
        public bool? hasVideo { get; set; }
        public bool? hasAudio { get; set; }

        /// <summary>解析失败时的说明（不影响其它字段）。</summary>
        public string mediaError { get; set; }

        // ---------------- 文本 / 文档 ----------------
        public int? lines { get; set; }
        public string encoding { get; set; }
        public string textPreview { get; set; }
        public bool textTruncated { get; set; }

        // ---------------- 可执行 ----------------
        public string fileVersion { get; set; }
        public string productVersion { get; set; }
        public string productName { get; set; }
        public string fileDescription { get; set; }
        public string companyName { get; set; }

        // ---------------- 目录统计 ----------------
        public int? fileCount { get; set; }
        public int? dirCount { get; set; }
        public long? totalBytes { get; set; }
        public string totalBytesText { get; set; }

        /// <summary>true = 到了 2 秒 / 20 万项上限，数字只是「部分统计」。</summary>
        public bool? statPartial { get; set; }

        public int? statMs { get; set; }
        public int? statItems { get; set; }

        public bool cached { get; set; }
    }

    /// <summary>文本预览结果（#29）。</summary>
    public sealed class TextPreview
    {
        public bool ok { get; set; }
        public string code { get; set; }
        public string error { get; set; }

        public string path { get; set; }
        public string name { get; set; }
        public long size { get; set; }
        public string encoding { get; set; }

        /// <summary>返回了多少个字符。</summary>
        public int chars { get; set; }

        /// <summary>文件比返回的内容长（客户端显示「已截断」）。</summary>
        public bool truncated { get; set; }

        public string text { get; set; }
    }

    // ==================== 扩展名分类 ====================

    private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".heic"
    };

    private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".f4v", ".ts", ".m2ts",
        ".mpg", ".mpeg", ".3gp", ".3g2", ".rmvb", ".rm", ".vob", ".ogv", ".asf", ".mts", ".mjpg"
    };

    private static readonly HashSet<string> AudioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".wma", ".ogg", ".oga", ".opus", ".ape", ".aiff",
        ".aif", ".mid", ".midi", ".amr", ".ac3", ".dts", ".mka"
    };

    private static readonly HashSet<string> TextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".md", ".markdown", ".ini", ".cfg", ".conf", ".json", ".xml", ".yml", ".yaml",
        ".csv", ".tsv", ".html", ".htm", ".css", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".cs", ".vb",
        ".java", ".kt", ".py", ".c", ".h", ".cpp", ".hpp", ".go", ".rs", ".php", ".rb", ".pl", ".lua",
        ".bat", ".cmd", ".ps1", ".sh", ".sql", ".reg", ".srt", ".ass", ".lrc", ".vtt", ".gitignore",
        ".properties", ".gradle", ".props", ".targets", ".csproj", ".sln", ".editorconfig", ".env",
        ".toml", ".rst", ".tex", ".diff", ".patch", ".map", ".svg", ".xaml", ".axaml", ".resx"
    };

    private static readonly HashSet<string> PeExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".mui", ".node", ".so", ".efi", ".drv"
    };

    // ==================== 缓存（5 秒，避免客户端轮询把磁盘压满） ====================

    private sealed class CacheItem
    {
        public long at;
        public object value;
    }

    private readonly object _cacheGate = new object();
    private readonly Dictionary<string, CacheItem> _cache = new Dictionary<string, CacheItem>(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>取缓存里的结果；没有或过期就重新构建（同一路径 5 秒内只碰一次磁盘）。</summary>
    private T GetCachedObject<T>(string key, Func<T> build) where T : class
    { using (Watching.Common.Trace.Enter("FileService.GetCachedObject")) {
        long now = Compat.NowMs;

        lock (_cacheGate)
        {
            CacheItem hit;
            if (_cache.TryGetValue(key, out hit) && now >= hit.at && now - hit.at < CacheTtlMs)
            {
                var cachedValue = hit.value as T;
                if (cachedValue != null)
                {
                    MarkCached(cachedValue);
                    return cachedValue;
                }
            }
        }

        T value;
        try { value = build(); }
        catch (Exception ex)
        {
            // 兜底：永远给客户端一个能解析的结果，别让请求线程崩
            Log.Error("[文件] 构建结果失败：" + key, ex);

            var listing = new DirListing { code = "error", error = ex.Message };
            if (typeof(T) == typeof(DirListing)) return (T)(object)listing;

            var detail = new FileDetail { code = "error", error = ex.Message };
            return (T)(object)detail;
        }

        lock (_cacheGate)
        {
            if (_cache.Count >= CacheMaxEntries) PruneLocked(now);
            _cache[key] = new CacheItem { at = Compat.NowMs, value = value };
        }
        return value;
    } }

    private static void MarkCached(object value)
    { using (Watching.Common.Trace.Enter("FileService.MarkCached")) {
        var listing = value as DirListing;
        if (listing != null) { listing.cached = true; return; }

        var detail = value as FileDetail;
        if (detail != null) detail.cached = true;
    } }

    private void PruneLocked(long now)
    { using (Watching.Common.Trace.Enter("FileService.PruneLocked")) {
        var dead = new List<string>();
        foreach (var pair in _cache)
        {
            if (now - pair.Value.at >= CacheTtlMs || now < pair.Value.at) dead.Add(pair.Key);
        }
        foreach (var key in dead) _cache.Remove(key);
        if (_cache.Count >= CacheMaxEntries) _cache.Clear();   // 极端情况：整块丢掉重来
    } }

    /// <summary>清空缓存（设置里改完授权/换盘时用得到）。</summary>
    public void ClearCache()
    { using (Watching.Common.Trace.Enter("FileService.ClearCache")) {
        lock (_cacheGate) _cache.Clear();
    } }

    /// <summary>目录列表（5 秒内同一路径复用，客户端轮询不会反复压磁盘）。</summary>
    public DirListing ListDirectoryCached(string path)
    { using (Watching.Common.Trace.Enter("FileService.ListDirectoryCached")) {
        return GetCachedObject("list|" + (path ?? "").Trim(), () => ListDirectory(path));
    } }

    /// <summary>文件详情（5 秒内同一路径复用；目录统计那种 2 秒的活儿就靠它省钱）。</summary>
    public FileDetail DescribeCached(string path)
    { using (Watching.Common.Trace.Enter("FileService.DescribeCached")) {
        return GetCachedObject("detail|" + (path ?? "").Trim(), () => Describe(path));
    } }

    /// <summary>目录列表 → JSON 字符串。</summary>
    public string ListDirectoryJson(string path)
    { using (Watching.Common.Trace.Enter("FileService.ListDirectoryJson")) {
        return JsonSerializer.Serialize(ListDirectoryCached(path), JsonOpts);
    } }

    /// <summary>文件详情 → JSON 字符串。</summary>
    public string DescribeJson(string path)
    { using (Watching.Common.Trace.Enter("FileService.DescribeJson")) {
        return JsonSerializer.Serialize(DescribeCached(path), JsonOpts);
    } }

    // ==================== 盘符 ====================

    /// <summary>列出整机所有盘符（含未就绪的读卡器/光驱，就绪的才统计容量）。</summary>
    public List<DriveEntry> ListDrives()
    { using (Watching.Common.Trace.Enter("FileService.ListDrives")) {
        var list = new List<DriveEntry>();

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) { Log.Write("[文件] 枚举盘符失败：" + ex.Message); return list; }

        foreach (var drive in drives)
        {
            try
            {
                var entry = new DriveEntry
                {
                    name = drive.Name,
                    letter = drive.Name != null ? drive.Name.TrimEnd('\\') : "",
                    type = DriveTypeName(drive.DriveType)
                };

                bool ready = false;
                try { ready = drive.IsReady; } catch { ready = false; }
                entry.ready = ready;

                if (ready)
                {
                    try { entry.label = drive.VolumeLabel ?? ""; } catch { entry.label = ""; }
                    try { entry.format = drive.DriveFormat ?? ""; } catch { entry.format = ""; }
                    try
                    {
                        entry.totalBytes = drive.TotalSize;
                        entry.freeBytes = drive.AvailableFreeSpace;
                        entry.usedBytes = Math.Max(0, entry.totalBytes - entry.freeBytes);
                        entry.usedPercent = entry.totalBytes > 0
                            ? Math.Round(entry.usedBytes * 100.0 / entry.totalBytes, 1)
                            : 0;
                    }
                    catch { }
                }

                entry.totalText = FormatSize(entry.totalBytes);
                entry.freeText = FormatSize(entry.freeBytes);
                list.Add(entry);
            }
            catch (Exception ex)
            {
                Log.Write("[文件] 读盘符信息失败（跳过）：" + ex.Message);
            }
        }

        list.Sort((a, b) => string.Compare(a.name ?? "", b.name ?? "", StringComparison.OrdinalIgnoreCase));
        return list;
    } }

    private static string DriveTypeName(DriveType type)
    { using (Watching.Common.Trace.Enter("FileService.DriveTypeName")) {
        switch (type)
        {
            case DriveType.Fixed: return "fixed";
            case DriveType.Removable: return "removable";
            case DriveType.Network: return "network";
            case DriveType.CDRom: return "cdrom";
            case DriveType.Ram: return "ram";
            default: return "unknown";
        }
    } }

    // ==================== 目录列表（#26） ====================

    /// <summary>
    /// 列目录。<paramref name="path"/> 为空 = 「此电脑」（只返回盘符列表）。
    /// 目录在前按名称排序，最多 <see cref="MaxEntries"/> 项。
    /// </summary>
    public DirListing ListDirectory(string path)
    { using (Watching.Common.Trace.Enter("FileService.ListDirectory")) {
        var sw = Stopwatch.StartNew();
        var listing = new DirListing
        {
            maxEntries = MaxEntries,
            cacheMs = CacheTtlMs,
            entries = new List<FileEntry>()
        };

        try
        {
            // 「此电脑」：盘符列表
            if (string.IsNullOrWhiteSpace(path))
            {
                listing.ok = true;
                listing.kind = "computer";
                listing.path = "";
                listing.name = "此电脑";
                listing.canUp = false;
                listing.parent = null;
                listing.drives = ListDrives();
                listing.count = listing.drives.Count;
                listing.elapsedMs = (int)sw.ElapsedMilliseconds;
                return listing;
            }

            string full, code, error;
            if (!TryNormalizePath(path, out full, out code, out error))
            {
                listing.code = code;
                listing.error = error;
                listing.elapsedMs = (int)sw.ElapsedMilliseconds;
                return listing;
            }

            listing.path = full;
            listing.name = NameOf(full);
            listing.kind = "directory";

            // 父目录（盘符根 → null，客户端回到「此电脑」）
            try
            {
                var parent = Directory.GetParent(full);
                if (parent != null && !string.Equals(parent.FullName, full, StringComparison.OrdinalIgnoreCase))
                {
                    listing.parent = parent.FullName;
                    listing.canUp = true;
                }
            }
            catch { }

            if (!Directory.Exists(full))
            {
                if (File.Exists(full))
                {
                    listing.code = "notdir";
                    listing.error = "这是一个文件，不是目录";
                }
                else
                {
                    listing.code = "notfound";
                    listing.error = "目录不存在或无法访问";
                }
                listing.elapsedMs = (int)sw.ElapsedMilliseconds;
                return listing;
            }

            int seen = 0;
            try
            {
                var dir = new DirectoryInfo(full);
                foreach (var info in dir.EnumerateFileSystemInfos())
                {
                    seen++;

                    // 硬上限：异常目录（比如某些系统目录）不要无限转
                    if (seen > MaxEntries * 4)
                    {
                        listing.truncated = true;
                        break;
                    }

                    var entry = DescribeEntry(info);
                    if (entry == null) continue;

                    if (listing.entries.Count >= MaxEntries)
                    {
                        listing.truncated = true;
                        break;
                    }
                    listing.entries.Add(entry);
                }
            }
            catch (UnauthorizedAccessException)
            {
                listing.ok = false;
                listing.code = "denied";
                listing.error = "没有权限读取这个目录（拒绝访问）";
                listing.count = listing.entries.Count;
                listing.elapsedMs = (int)sw.ElapsedMilliseconds;
                return listing;
            }
            catch (IOException ex)
            {
                listing.ok = false;
                listing.code = "error";
                listing.error = "读取目录失败：" + ex.Message;
                listing.count = listing.entries.Count;
                listing.elapsedMs = (int)sw.ElapsedMilliseconds;
                return listing;
            }

            // 目录在前，再按名称（当前区域规则，中文名也好排）
            listing.entries.Sort((a, b) =>
            {
                if (a.isDir != b.isDir) return a.isDir ? -1 : 1;
                int byName = string.Compare(a.name ?? "", b.name ?? "", StringComparison.CurrentCultureIgnoreCase);
                if (byName != 0) return byName;
                return string.Compare(a.name ?? "", b.name ?? "", StringComparison.Ordinal);
            });

            listing.ok = true;
            listing.count = listing.entries.Count;
            listing.elapsedMs = (int)sw.ElapsedMilliseconds;
            return listing;
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 列目录失败：" + path, ex);
            listing.ok = false;
            listing.code = "error";
            listing.error = ex.Message;
            listing.elapsedMs = (int)sw.ElapsedMilliseconds;
            return listing;
        }
    } }

    /// <summary>把一个 FileSystemInfo 转成列表项（任何异常都返回 null，跳过这一项）。</summary>
    private static FileEntry DescribeEntry(FileSystemInfo info)
    { using (Watching.Common.Trace.Enter("FileService.DescribeEntry")) {
        try
        {
            FileAttributes attrs = 0;
            bool attrsOk = true;
            try { attrs = info.Attributes; }
            catch { attrsOk = false; }

            bool isDir = attrsOk
                ? (attrs & FileAttributes.Directory) != 0
                : info is DirectoryInfo;
            bool link = attrsOk && (attrs & FileAttributes.ReparsePoint) != 0;
            bool hidden = attrsOk && (attrs & FileAttributes.Hidden) != 0;

            var entry = new FileEntry
            {
                name = info.Name,
                path = info.FullName,
                isDir = isDir,
                kind = isDir ? "dir" : "file",
                hidden = hidden,
                link = link,
                ext = isDir ? "" : (Path.GetExtension(info.Name) ?? "").ToLowerInvariant()
            };

            if (!isDir)
            {
                try { entry.size = ((FileInfo)info).Length; }
                catch { entry.size = 0; }
                entry.sizeText = FormatSize(entry.size);
            }
            else
            {
                entry.sizeText = "";
            }

            try
            {
                var when = info.LastWriteTime;
                if (when.Year > 1601 && when.Year < 9999)
                {
                    entry.modified = when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    entry.modifiedMs = ToUnixMs(when);
                }
            }
            catch { }

            return entry;
        }
        catch
        {
            return null;
        }
    } }

    // ==================== 详情（#28） ====================

    /// <summary>文件 / 文件夹详情：时间、属性、大小 + 按类型补充的信息。</summary>
    public FileDetail Describe(string path)
    { using (Watching.Common.Trace.Enter("FileService.Describe")) {
        var detail = new FileDetail();

        try
        {
            string full, code, error;
            if (!TryNormalizePath(path, out full, out code, out error))
            {
                detail.code = code;
                detail.error = error;
                return detail;
            }

            detail.path = full;
            detail.name = NameOf(full);
            detail.drive = SafeRoot(full);

            bool isDir = false;
            try { isDir = Directory.Exists(full); } catch { }

            if (isDir)
            {
                FillDirectory(detail, full);
                return detail;
            }

            var fi = new FileInfo(full);
            if (!fi.Exists)
            {
                detail.code = "notfound";
                detail.error = "文件不存在或无法访问";
                return detail;
            }

            FillCommon(detail, fi.FullName, fi.Name, false, fi.Length, fi.CreationTime, fi.LastWriteTime,
                fi.LastAccessTime, SafeAttributes(fi.FullName));

            detail.ext = (Path.GetExtension(fi.Name) ?? "").ToLowerInvariant();
            detail.preview = PreviewKind(full);
            detail.mime = MimeForFile(full);

            // 按类型给额外信息：图片 / 音视频 / 文本 / 可执行
            if (ImageExts.Contains(detail.ext))
                FillImage(detail, full);
            else if (VideoExts.Contains(detail.ext) || AudioExts.Contains(detail.ext))
                FillMedia(detail, full, detail.ext);
            else if (TextExts.Contains(detail.ext))
                FillText(detail, full);
            else if (PeExts.Contains(detail.ext))
                FillPe(detail, full);
            else if (detail.preview == "text")
                FillText(detail, full);      // 没见过的扩展名但内容是文本

            detail.ok = true;
            return detail;
        }
        catch (UnauthorizedAccessException)
        {
            detail.code = "denied";
            detail.error = "没有权限访问这个文件（拒绝访问）";
            return detail;
        }
        catch (FileNotFoundException)
        {
            detail.code = "notfound";
            detail.error = "文件不存在";
            return detail;
        }
        catch (DirectoryNotFoundException)
        {
            detail.code = "notfound";
            detail.error = "路径不存在";
            return detail;
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 读取详情失败：" + path, ex);
            detail.code = "error";
            detail.error = ex.Message;
            return detail;
        }
    } }

    private void FillDirectory(FileDetail detail, string full)
    { using (Watching.Common.Trace.Enter("FileService.FillDirectory")) {
        var di = new DirectoryInfo(full);
        FillCommon(detail, di.FullName, NameOf(full), true, 0, di.CreationTime, di.LastWriteTime,
            di.LastAccessTime, SafeAttributes(full));

        detail.ext = "";
        detail.preview = "directory";
        detail.mime = "";

        // 目录统计：最多 2 秒 / 20 万项，超时标记「部分统计」
        int files, dirs, items, elapsed;
        long bytes;
        bool partial;
        MeasureDirectory(full, out files, out dirs, out bytes, out items, out partial, out elapsed);

        detail.fileCount = files;
        detail.dirCount = dirs;
        detail.totalBytes = bytes;
        detail.totalBytesText = FormatSize(bytes);
        detail.statPartial = partial;
        detail.statMs = elapsed;
        detail.statItems = items;
        detail.ok = true;
    } }

    private static void FillCommon(FileDetail detail, string full, string name, bool isDir, long size,
        DateTime created, DateTime modified, DateTime accessed, FileAttributes attrs)
    { using (Watching.Common.Trace.Enter("FileService.FillCommon")) {
        detail.kind = isDir ? "dir" : "file";
        detail.isDir = isDir;
        detail.size = size;
        detail.sizeText = isDir ? "" : FormatSize(size);
        detail.name = name;

        detail.created = FormatTime(created);
        detail.modified = FormatTime(modified);
        detail.accessed = FormatTime(accessed);
        detail.createdMs = ToUnixMs(created);
        detail.modifiedMs = ToUnixMs(modified);
        detail.accessedMs = ToUnixMs(accessed);

        detail.readOnly = (attrs & FileAttributes.ReadOnly) != 0;
        detail.hidden = (attrs & FileAttributes.Hidden) != 0;
        detail.system = (attrs & FileAttributes.System) != 0;
        detail.archive = (attrs & FileAttributes.Archive) != 0;
        detail.link = (attrs & FileAttributes.ReparsePoint) != 0;
        detail.attributes = AttributesText(attrs);
    } }

    private static FileAttributes SafeAttributes(string path)
    { using (Watching.Common.Trace.Enter("FileService.SafeAttributes")) {
        try { return File.GetAttributes(path); }
        catch { return 0; }
    } }

    private static string AttributesText(FileAttributes attrs)
    { using (Watching.Common.Trace.Enter("FileService.AttributesText")) {
        var parts = new List<string>();
        if ((attrs & FileAttributes.ReadOnly) != 0) parts.Add("只读");
        if ((attrs & FileAttributes.Hidden) != 0) parts.Add("隐藏");
        if ((attrs & FileAttributes.System) != 0) parts.Add("系统");
        if ((attrs & FileAttributes.Archive) != 0) parts.Add("存档");
        if ((attrs & FileAttributes.ReparsePoint) != 0) parts.Add("链接");
        if ((attrs & FileAttributes.Temporary) != 0) parts.Add("临时");
        if ((attrs & FileAttributes.SparseFile) != 0) parts.Add("稀疏");
        if ((attrs & FileAttributes.Compressed) != 0) parts.Add("压缩");
        if ((attrs & FileAttributes.Encrypted) != 0) parts.Add("加密");
        return parts.Count == 0 ? "普通" : string.Join(" ", parts.ToArray());
    } }

    // ==================== 图片：宽高 + 像素格式（System.Drawing） ====================

    private static void FillImage(FileDetail detail, string path)
    { using (Watching.Common.Trace.Enter("FileService.FillImage")) {
        try
        {
            // Image.FromFile 会锁住文件直到 Dispose，所以必须 using（只读打开）
            using (var image = System.Drawing.Image.FromFile(path))
            {
                detail.width = image.Width;
                detail.height = image.Height;
                detail.pixelFormat = image.PixelFormat.ToString();
                detail.imageFormat = ImageFormatName(image.RawFormat);
            }
        }
        catch (OutOfMemoryException)
        {
            detail.mediaError = "图片解码失败（格式不受支持或文件损坏）";
        }
        catch (Exception ex)
        {
            detail.mediaError = "图片解析失败：" + ex.Message;
        }
    } }

    private static string ImageFormatName(System.Drawing.Imaging.ImageFormat format)
    { using (Watching.Common.Trace.Enter("FileService.ImageFormatName")) {
        try
        {
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Jpeg.Guid) return "jpeg";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Png.Guid) return "png";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Gif.Guid) return "gif";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Bmp.Guid) return "bmp";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Tiff.Guid) return "tiff";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Icon.Guid) return "ico";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Wmf.Guid) return "wmf";
            if (format.Guid == System.Drawing.Imaging.ImageFormat.Emf.Guid) return "emf";
        }
        catch { }
        return "unknown";
    } }

    // ==================== 文本 / 文档：行数 + 编码猜测 + 预览 ====================

    /// <summary>文本详情只读开头这么多字节（够算行数 + 猜编码，又不至于把大日志全读进内存）。</summary>
    private const int TextScanBytes = 2 * 1024 * 1024;

    private static void FillText(FileDetail detail, string path)
    { using (Watching.Common.Trace.Enter("FileService.FillText")) {
        try
        {
            long length;
            try { length = new FileInfo(path).Length; } catch { length = 0; }

            int want = (int)Math.Min(length <= 0 ? 0 : length, TextScanBytes);
            int read;
            byte[] head = ReadHead(path, want, out read);
            if (head == null || read <= 0)
            {
                detail.encoding = "未知";
                detail.lines = 0;
                return;
            }

            Encoding encoding;
            int bom;
            string name;
            DetectEncoding(head, read, out encoding, out bom, out name);

            string text = DecodePart(encoding, head, bom, read - bom);
            detail.encoding = name;
            detail.lines = CountLines(text);
            detail.textTruncated = length > read;
            detail.textPreview = FirstChars(text, 200);
        }
        catch (Exception ex)
        {
            detail.encoding = "未知";
            detail.mediaError = "文本解析失败：" + ex.Message;
        }
    } }

    /// <summary>读文件开头 <paramref name="want"/> 字节（最多 4MB），失败返回 null。</summary>
    private static byte[] ReadHead(string path, int want, out int read)
    { using (Watching.Common.Trace.Enter("FileService.ReadHead")) {
        read = 0;
        if (want <= 0) return new byte[0];
        want = Compat.Clamp(want, 1, 4 * 1024 * 1024);

        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
            {
                var buffer = new byte[want];
                int total = 0;
                while (total < buffer.Length)
                {
                    int n = fs.Read(buffer, total, buffer.Length - total);
                    if (n <= 0) break;
                    total += n;
                }
                read = total;
                return buffer;
            }
        }
        catch (Exception ex)
        {
            Log.Write("[文件] 读取文件头失败：" + path + " —— " + ex.Message);
            return null;
        }
    } }

    private static string FirstChars(string text, int max)
    { using (Watching.Common.Trace.Enter("FileService.FirstChars")) {
        if (string.IsNullOrEmpty(text) || max <= 0) return "";

        var sb = new StringBuilder(Math.Min(max, text.Length));
        for (int i = 0; i < text.Length && sb.Length < max; i++)
        {
            char c = text[i];
            if (c == '\r') continue;
            if (c == '\n' || c == '\t') { sb.Append(c); continue; }
            if (c < 0x20 || c == 0x7F) { sb.Append(' '); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    } }

    private static int CountLines(string text)
    { using (Watching.Common.Trace.Enter("FileService.CountLines")) {
        if (string.IsNullOrEmpty(text)) return 0;

        int lines = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lines++;
        }
        if (text[text.Length - 1] != '\n') lines++;
        return lines;
    } }

    // ==================== 可执行：PE 版本信息 ====================

    private static void FillPe(FileDetail detail, string path)
    { using (Watching.Common.Trace.Enter("FileService.FillPe")) {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            detail.fileVersion = Trim(info.FileVersion);
            detail.productVersion = Trim(info.ProductVersion);
            detail.productName = Trim(info.ProductName);
            detail.fileDescription = Trim(info.FileDescription);
            detail.companyName = Trim(info.CompanyName);
        }
        catch (Exception ex)
        {
            detail.mediaError = "读取 PE 版本信息失败：" + ex.Message;
        }
    } }

    private static string Trim(string text)
    { using (Watching.Common.Trace.Enter("FileService.Trim")) {
        if (string.IsNullOrEmpty(text)) return null;
        text = text.Trim();
        return text.Length == 0 ? null : text;
    } }

    // ==================== 音视频：零依赖头部解析 ====================

    private static void FillMedia(FileDetail detail, string path, string ext)
    { using (Watching.Common.Trace.Enter("FileService.FillMedia")) {
        bool isVideo = VideoExts.Contains(ext);

        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess))
            {
                long length = fs.Length;
                bool parsed = false;

                if (ext == ".mp4" || ext == ".m4v" || ext == ".mov" || ext == ".m4a" ||
                    ext == ".3gp" || ext == ".3g2" || ext == ".f4v")
                {
                    parsed = TryReadMp4(fs, detail);
                }
                else if (ext == ".mkv" || ext == ".webm" || ext == ".mka")
                {
                    parsed = TryReadMatroska(fs, detail);
                }
                else if (ext == ".wav")
                {
                    parsed = TryReadWav(fs, detail);
                }
                else if (ext == ".mp3")
                {
                    parsed = TryReadMp3(fs, length, detail);
                }
                else if (ext == ".flac")
                {
                    parsed = TryReadFlac(fs, detail);
                }

                // 兜底：至少把「这是视频/音频」和大小码率算出来
                if (detail.durationSeconds.HasValue && detail.durationSeconds.Value > 0 && length > 0)
                {
                    if (!detail.bitrateKbps.HasValue)
                        detail.bitrateKbps = (int)Math.Round(length * 8.0 / detail.durationSeconds.Value / 1000.0);
                    detail.durationText = FormatDuration(detail.durationSeconds.Value);
                }

                if (isVideo && !detail.hasVideo.HasValue) detail.hasVideo = true;
                if (!isVideo && !detail.hasAudio.HasValue) detail.hasAudio = true;
                if (detail.container == null) detail.container = ContainerFromExt(ext);
                if (!parsed && detail.mediaError == null) detail.mediaError = "这个容器的头部解析还没实现，只能看大小";
            }
        }
        catch (Exception ex)
        {
            detail.mediaError = "解析音视频头部失败：" + ex.Message;
            if (detail.container == null) detail.container = ContainerFromExt(ext);
        }
    } }

    private static string ContainerFromExt(string ext)
    { using (Watching.Common.Trace.Enter("FileService.ContainerFromExt")) {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".mp4": case ".m4v": case ".mov": case ".m4a": case ".3gp": case ".3g2": case ".f4v":
                return "MP4";
            case ".mkv": return "Matroska";
            case ".webm": return "WebM";
            case ".mka": return "Matroska Audio";
            case ".wav": return "WAV";
            case ".mp3": return "MP3";
            case ".flac": return "FLAC";
            case ".avi": return "AVI";
            case ".wmv": case ".asf": return "ASF/WMV";
            case ".flv": return "FLV";
            case ".ts": case ".m2ts": case ".mts": return "MPEG-TS";
            case ".mpg": case ".mpeg": case ".vob": return "MPEG-PS";
            case ".rm": case ".rmvb": return "RealMedia";
            case ".ogg": case ".oga": case ".ogv": case ".opus": return "Ogg";
            case ".aac": return "AAC";
            case ".wma": return "WMA";
            case ".mid": case ".midi": return "MIDI";
            case ".mjpg": return "MJPEG";
            default: return "未知";
        }
    } }

    private static string FormatDuration(double seconds)
    { using (Watching.Common.Trace.Enter("FileService.FormatDuration")) {
        if (seconds < 0) seconds = 0;
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}",
                (int)span.TotalHours, span.Minutes, span.Seconds);
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", span.Minutes, span.Seconds);
    } }

    // ---------------- 通用小工具：按偏移读字节 ----------------

    private static byte[] ReadAt(FileStream fs, long offset, int count)
    { using (Watching.Common.Trace.Enter("FileService.ReadAt")) {
        if (offset < 0 || count <= 0 || offset >= fs.Length) return null;
        if (offset + count > fs.Length) count = (int)(fs.Length - offset);
        if (count <= 0) return null;

        try
        {
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[count];
            int total = 0;
            while (total < count)
            {
                int n = fs.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            if (total <= 0) return null;
            if (total < count)
            {
                var shortBuf = new byte[total];
                Array.Copy(buffer, shortBuf, total);
                return shortBuf;
            }
            return buffer;
        }
        catch { return null; }
    } }

    private static long ReadUIntBE(byte[] buf, int index, int count)
    { using (Watching.Common.Trace.Enter("FileService.ReadUIntBE")) {
        long value = 0;
        for (int i = 0; i < count; i++)
        {
            if (index + i >= buf.Length) break;
            value = (value << 8) | buf[index + i];
        }
        return value;
    } }

    /// <summary>小端读整数（RIFF/WAV 用；MP4/Matroska/MP3 都是大端，别混用）。</summary>
    private static long ReadUIntLE(byte[] buf, int index, int count)
    { using (Watching.Common.Trace.Enter("FileService.ReadUIntLE")) {
        long value = 0;
        for (int i = count - 1; i >= 0; i--)
        {
            if (index + i >= buf.Length) continue;
            value = (value << 8) | buf[index + i];
        }
        return value;
    } }

    private static double ReadFloatBE(byte[] buf, int index, int count)
    { using (Watching.Common.Trace.Enter("FileService.ReadFloatBE")) {
        if (count == 4)
        {
            int bits = (int)ReadUIntBE(buf, index, 4);
            return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
        }
        if (count == 8)
        {
            long bits = ReadUIntBE(buf, index, 8);
            return BitConverter.Int64BitsToDouble(bits);
        }
        return 0;
    } }

    // ---------------- MP4 / MOV：moov → mvhd（时长）+ tkhd/hdlr（宽高、有无音视频） ----------------

    private static bool TryReadMp4(FileStream fs, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.TryReadMp4")) {
        long length = fs.Length;
        long pos = 0;
        bool foundMoov = false;
        double? duration = null;
        int? width = null, height = null;

        for (int guard = 0; guard < 4096 && pos + 8 <= length; guard++)
        {
            long size;
            string type;
            int headerLen;
            if (!ReadBoxHeader(fs, pos, length, out size, out type, out headerLen)) break;

            if (type == "moov")
            {
                foundMoov = true;
                long end = Math.Min(length, pos + size);
                long child = pos + headerLen;

                for (int g2 = 0; g2 < 4096 && child + 8 <= end; g2++)
                {
                    long childSize;
                    string childType;
                    int childHeaderLen;
                    if (!ReadBoxHeader(fs, child, end, out childSize, out childType, out childHeaderLen)) break;

                    long payload = child + childHeaderLen;
                    long payloadLen = Math.Max(0, childSize - childHeaderLen);

                    if (childType == "mvhd")
                    {
                        duration = ParseMvhdDuration(fs, payload, payloadLen);
                    }
                    else if (childType == "trak")
                    {
                        ParseTrak(fs, payload, payloadLen, detail, ref width, ref height);
                    }

                    if (childSize <= 0) break;
                    child += childSize;
                }
                break;
            }

            if (size <= 0) break;
            pos += size;
        }

        detail.container = detail.container ?? "MP4";

        if (duration.HasValue && duration.Value > 0)
        {
            detail.durationSeconds = Math.Round(duration.Value, 3);
            detail.durationText = FormatDuration(duration.Value);
        }

        if (width.HasValue && height.HasValue)
        {
            detail.width = width;
            detail.height = height;
        }

        return foundMoov;
    } }

    private static bool ReadBoxHeader(FileStream fs, long pos, long limit, out long size, out string type, out int headerLen)
    { using (Watching.Common.Trace.Enter("FileService.ReadBoxHeader")) {
        size = 0;
        type = null;
        headerLen = 0;

        var head = ReadAt(fs, pos, 8);
        if (head == null || head.Length < 8) return false;

        long boxSize = ReadUIntBE(head, 0, 4);
        type = Encoding.ASCII.GetString(head, 4, 4);

        if (boxSize == 1)
        {
            var big = ReadAt(fs, pos + 8, 8);
            if (big == null || big.Length < 8) return false;
            boxSize = ReadUIntBE(big, 0, 8);
            headerLen = 16;
        }
        else if (boxSize == 0)
        {
            boxSize = limit - pos;      // 0 = 一直到文件末尾
            headerLen = 8;
        }
        else
        {
            headerLen = 8;
        }

        if (boxSize < headerLen) return false;

        // 截断到父盒子 / 文件末尾
        if (pos + boxSize > limit) boxSize = limit - pos;
        if (boxSize <= 0) return false;

        size = boxSize;
        return true;
    } }

    private static double? ParseMvhdDuration(FileStream fs, long payload, long payloadLen)
    { using (Watching.Common.Trace.Enter("FileService.ParseMvhdDuration")) {
        if (payloadLen < 20) return null;

        var buf = ReadAt(fs, payload, (int)Math.Min(payloadLen, 40));
        if (buf == null || buf.Length < 20) return null;

        int version = buf[0];
        try
        {
            if (version == 1)
            {
                if (buf.Length < 28) return null;
                long timescale = ReadUIntBE(buf, 20, 4);
                long duration = ReadUIntBE(buf, 24, 8);
                if (timescale <= 0) return null;
                return duration / (double)timescale;
            }
            else
            {
                long timescale = ReadUIntBE(buf, 12, 4);
                long duration = ReadUIntBE(buf, 16, 4);
                if (timescale <= 0) return null;
                return duration / (double)timescale;
            }
        }
        catch { return null; }
    } }

    private static void ParseTrak(FileStream fs, long payload, long payloadLen, FileDetail detail,
        ref int? width, ref int? height)
    { using (Watching.Common.Trace.Enter("FileService.ParseTrak")) {
        long end = payload + payloadLen;

        for (int guard = 0; guard < 512 && payload + 8 <= end; guard++)
        {
            long size;
            string type;
            int headerLen;
            if (!ReadBoxHeader(fs, payload, end, out size, out type, out headerLen)) break;

            long childPayload = payload + headerLen;
            long childLen = Math.Max(0, size - headerLen);

            if (type == "tkhd")
            {
                // tkhd 载荷的最后 8 字节是 width/height（16.16 定点），跟版本无关
                if (childLen >= 8)
                {
                    var tail = ReadAt(fs, childPayload + childLen - 8, 8);
                    if (tail != null && tail.Length == 8)
                    {
                        long w = ReadUIntBE(tail, 0, 4);
                        long h = ReadUIntBE(tail, 4, 4);
                        int wi = (int)(w / 65536);
                        int hi = (int)(h / 65536);
                        if (wi > 0 && wi <= 100000 && hi > 0 && hi <= 100000)
                        {
                            width = wi;
                            height = hi;
                        }
                    }
                }
            }
            else if (type == "mdia")
            {
                ParseMdiaHandler(fs, childPayload, childLen, detail);
            }

            if (size <= 0) break;
            payload += size;
        }
    } }

    private static void ParseMdiaHandler(FileStream fs, long payload, long payloadLen, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMdiaHandler")) {
        long end = payload + payloadLen;

        for (int guard = 0; guard < 512 && payload + 8 <= end; guard++)
        {
            long size;
            string type;
            int headerLen;
            if (!ReadBoxHeader(fs, payload, end, out size, out type, out headerLen)) break;

            if (type == "hdlr")
            {
                var buf = ReadAt(fs, payload + headerLen, 12);
                if (buf != null && buf.Length >= 12)
                {
                    string handler = Encoding.ASCII.GetString(buf, 8, 4);
                    if (handler == "vide") detail.hasVideo = true;
                    else if (handler == "soun") detail.hasAudio = true;
                }
            }

            if (size <= 0) break;
            payload += size;
        }
    } }

    // ---------------- Matroska / WebM：EBML ----------------

    private const long MkvSegment = 0x18538067;
    private const long MkvInfo = 0x1549A966;
    private const long MkvTracks = 0x1654AE6B;
    private const long MkvTimecodeScale = 0x2AD7B1;
    private const long MkvDuration = 0x4489;
    private const long MkvTrackEntry = 0xAE;
    private const long MkvTrackType = 0x83;
    private const long MkvVideo = 0xE0;
    private const long MkvPixelWidth = 0xB0;
    private const long MkvPixelHeight = 0xBA;
    private const long MkvAudio = 0xE1;
    private const long MkvSamplingFrequency = 0xB5;
    private const long MkvChannels = 0x9F;

    private static bool TryReadMatroska(FileStream fs, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.TryReadMatroska")) {
        long length = fs.Length;
        long pos = 0;
        detail.container = detail.container ?? "Matroska";

        for (int guard = 0; guard < 64 && pos < length; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, length, out id)) return false;
            if (!ReadEbmlSize(fs, ref pos, length, out size)) return false;

            long payload = pos;

            if (id == MkvSegment)
            {
                long end = size < 0 ? length : Math.Min(length, payload + size);
                ScanMkvSegment(fs, payload, end, detail);
                return true;
            }

            if (size < 0) return false;
            pos = payload + size;
        }
        return false;
    } }

    private static void ScanMkvSegment(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ScanMkvSegment")) {
        long pos = start;

        for (int guard = 0; guard < 100000 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) return;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) return;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if (id == MkvInfo) ParseMkvInfo(fs, payload, cap, detail);
            else if (id == MkvTracks) ParseMkvTracks(fs, payload, cap, detail);

            if (size < 0) return;                 // 未知长度（流式 Cluster）：没法跳，收工
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }
    } }

    private static void ParseMkvInfo(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMkvInfo")) {
        long pos = start;
        long timecodeScale = 1000000;            // 默认 1ms
        double duration = 0;

        for (int guard = 0; guard < 4096 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) break;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) break;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if (id == MkvTimecodeScale && size > 0 && size <= 8)
            {
                var buf = ReadAt(fs, payload, (int)size);
                if (buf != null) timecodeScale = ReadUIntBE(buf, 0, buf.Length);
            }
            else if (id == MkvDuration && size > 0 && size <= 8)
            {
                var buf = ReadAt(fs, payload, (int)size);
                if (buf != null) duration = ReadFloatBE(buf, 0, buf.Length);
            }

            if (size < 0) break;
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }

        if (duration > 0 && timecodeScale > 0)
        {
            double seconds = duration * timecodeScale / 1000000000.0;
            if (seconds > 0 && seconds < 60.0 * 60 * 24 * 7)
            {
                detail.durationSeconds = Math.Round(seconds, 3);
                detail.durationText = FormatDuration(seconds);
            }
        }
    } }

    private static void ParseMkvTracks(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMkvTracks")) {
        long pos = start;

        for (int guard = 0; guard < 4096 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) break;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) break;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if (id == MkvTrackEntry) ParseMkvTrackEntry(fs, payload, cap, detail);

            if (size < 0) break;
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }
    } }

    private static void ParseMkvTrackEntry(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMkvTrackEntry")) {
        long pos = start;
        long trackType = 0;

        for (int guard = 0; guard < 2048 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) break;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) break;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if (id == MkvTrackType && size > 0 && size <= 8)
            {
                var buf = ReadAt(fs, payload, (int)size);
                if (buf != null) trackType = ReadUIntBE(buf, 0, buf.Length);

                if (trackType == 1) detail.hasVideo = true;
                else if (trackType == 2) detail.hasAudio = true;
            }
            else if (id == MkvVideo)
            {
                ParseMkvVideo(fs, payload, cap, detail);
            }
            else if (id == MkvAudio)
            {
                ParseMkvAudio(fs, payload, cap, detail);
            }

            if (size < 0) break;
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }
    } }

    private static void ParseMkvVideo(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMkvVideo")) {
        long pos = start;

        for (int guard = 0; guard < 256 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) break;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) break;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if ((id == MkvPixelWidth || id == MkvPixelHeight) && size > 0 && size <= 8)
            {
                var buf = ReadAt(fs, payload, (int)size);
                if (buf != null)
                {
                    int value = (int)ReadUIntBE(buf, 0, buf.Length);
                    if (id == MkvPixelWidth) detail.width = value;
                    else detail.height = value;
                }
            }

            if (size < 0) break;
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }
    } }

    private static void ParseMkvAudio(FileStream fs, long start, long end, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.ParseMkvAudio")) {
        long pos = start;

        for (int guard = 0; guard < 256 && pos < end; guard++)
        {
            long id, size;
            if (!ReadEbmlId(fs, ref pos, end, out id)) break;
            if (!ReadEbmlSize(fs, ref pos, end, out size)) break;

            long payload = pos;
            long cap = size < 0 ? end : Math.Min(end, payload + size);

            if (size > 0 && size <= 8)
            {
                var buf = ReadAt(fs, payload, (int)size);
                if (buf != null)
                {
                    if (id == MkvSamplingFrequency)
                    {
                        double rate = ReadFloatBE(buf, 0, buf.Length);
                        if (rate > 0) detail.sampleRate = (int)Math.Round(rate);
                    }
                    else if (id == MkvChannels)
                    {
                        detail.channels = (int)ReadUIntBE(buf, 0, buf.Length);
                    }
                }
            }

            if (size < 0) break;
            if (cap <= payload) { pos = payload + 1; continue; }
            pos = cap;
        }
    } }

    private static bool ReadEbmlId(FileStream fs, ref long pos, long end, out long id)
    { using (Watching.Common.Trace.Enter("FileService.ReadEbmlId")) {
        id = 0;
        if (pos >= end) return false;

        var first = ReadAt(fs, pos, 1);
        if (first == null) return false;

        byte b = first[0];
        int len = 0;
        byte mask = 0x80;
        while (len < 4 && (b & mask) == 0) { mask >>= 1; len++; }
        len++;
        if (len > 4 || b == 0) return false;

        var buf = ReadAt(fs, pos, len);
        if (buf == null || buf.Length < len) return false;

        id = ReadUIntBE(buf, 0, len);
        pos += len;
        return true;
    } }

    private static bool ReadEbmlSize(FileStream fs, ref long pos, long end, out long size)
    { using (Watching.Common.Trace.Enter("FileService.ReadEbmlSize")) {
        size = 0;
        if (pos >= end) return false;

        var first = ReadAt(fs, pos, 1);
        if (first == null) return false;

        byte b = first[0];
        int len = 0;
        byte mask = 0x80;
        while (len < 8 && (b & mask) == 0) { mask >>= 1; len++; }
        len++;
        if (len > 8 || b == 0) return false;

        var buf = ReadAt(fs, pos, len);
        if (buf == null || buf.Length < len) return false;

        long value = b & (long)(mask - 1);
        bool allOnes = value == (mask - 1);
        for (int i = 1; i < len; i++)
        {
            if (buf[i] != 0xFF) allOnes = false;
            value = (value << 8) | buf[i];
        }

        pos += len;
        size = allOnes ? -1 : value;      // 全 1 = 未知长度
        return true;
    } }

    // ---------------- WAV：RIFF → fmt / data ----------------

    private static bool TryReadWav(FileStream fs, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.TryReadWav")) {
        long length = fs.Length;
        detail.container = detail.container ?? "WAV";

        var head = ReadAt(fs, 0, 12);
        if (head == null || head.Length < 12) return false;
        if (head[0] != 'R' || head[1] != 'I' || head[2] != 'F' || head[3] != 'F') return false;
        if (head[8] != 'W' || head[9] != 'A' || head[10] != 'V' || head[11] != 'E') return false;

        int byteRate = 0;
        long dataBytes = 0;
        long pos = 12;

        for (int guard = 0; guard < 1024 && pos + 8 <= length; guard++)
        {
            var chunk = ReadAt(fs, pos, 8);
            if (chunk == null || chunk.Length < 8) break;

            string id = Encoding.ASCII.GetString(chunk, 0, 4);
            long size = ReadUIntLE(chunk, 4, 4);       // RIFF 是小端
            long payload = pos + 8;

            if (id == "fmt ")
            {
                var fmt = ReadAt(fs, payload, (int)Math.Min(size, 40));
                if (fmt != null && fmt.Length >= 16)
                {
                    detail.channels = (int)ReadUIntLE(fmt, 2, 2);
                    detail.sampleRate = (int)ReadUIntLE(fmt, 4, 4);
                    byteRate = (int)ReadUIntLE(fmt, 8, 4);
                    detail.bitsPerSample = (int)ReadUIntLE(fmt, 14, 2);
                    detail.hasAudio = true;
                }
            }
            else if (id == "data")
            {
                dataBytes = Math.Min(size, Math.Max(0, length - payload));
                if (dataBytes <= 0) dataBytes = Math.Max(0, length - payload);
            }

            if (size <= 0) break;
            pos = payload + size + (size & 1);      // RIFF 块按偶数对齐
        }

        if (byteRate > 0 && dataBytes > 0)
        {
            double seconds = dataBytes / (double)byteRate;
            detail.durationSeconds = Math.Round(seconds, 3);
            detail.durationText = FormatDuration(seconds);
            detail.bitrateKbps = (int)Math.Round(byteRate * 8 / 1000.0);
        }

        return detail.sampleRate.HasValue;
    } }

    // ---------------- MP3：跳过 ID3 → 找帧头 → 时长（CBR/Xing） ----------------

    private static readonly int[] Mp3BitrateV1L3 =
        { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
    private static readonly int[] Mp3BitrateV2L3 =
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0 };
    private static readonly int[] Mp3SampleRatesV1 = { 44100, 48000, 32000, 0 };
    private static readonly int[] Mp3SampleRatesV2 = { 22050, 24000, 16000, 0 };
    private static readonly int[] Mp3SampleRatesV25 = { 11025, 12000, 8000, 0 };

    private static bool TryReadMp3(FileStream fs, long length, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.TryReadMp3")) {
        detail.container = detail.container ?? "MP3";

        long pos = 0;
        var id3 = ReadAt(fs, 0, 10);
        if (id3 != null && id3.Length >= 10 && id3[0] == 'I' && id3[1] == 'D' && id3[2] == '3')
        {
            long tagSize = ((long)(id3[6] & 0x7F) << 21) | ((long)(id3[7] & 0x7F) << 14) |
                           ((long)(id3[8] & 0x7F) << 7) | (long)(id3[9] & 0x7F);
            pos = 10 + tagSize;
            if ((id3[5] & 0x10) != 0) pos += 10;      // 有 footer
        }
        if (pos < 0 || pos >= length) pos = 0;

        const int chunkSize = 8192;
        long scanEnd = Math.Min(length, pos + 1024 * 1024);   // 最多往后找 1MB 的帧头
        long scan = pos;

        while (scan < scanEnd)
        {
            int want = (int)Math.Min(chunkSize, scanEnd - scan);
            var buffer = ReadAt(fs, scan, want);
            if (buffer == null || buffer.Length < 4) break;

            for (int i = 0; i + 4 <= buffer.Length; i++)
            {
                if (buffer[i] != 0xFF || (buffer[i + 1] & 0xE0) != 0xE0) continue;

                int versionBits = (buffer[i + 1] >> 3) & 0x03;   // 3=MPEG1, 2=MPEG2, 0=MPEG2.5
                int layerBits = (buffer[i + 1] >> 1) & 0x03;     // 01=Layer III
                int bitrateIndex = (buffer[i + 2] >> 4) & 0x0F;
                int rateIndex = (buffer[i + 2] >> 2) & 0x03;

                if (versionBits == 1 || layerBits != 1) continue;    // 只处理 Layer III
                if (bitrateIndex == 0 || bitrateIndex == 15 || rateIndex == 3) continue;

                int[] rates = versionBits == 3 ? Mp3SampleRatesV1
                    : (versionBits == 2 ? Mp3SampleRatesV2 : Mp3SampleRatesV25);
                int sampleRate = rates[rateIndex];
                if (sampleRate <= 0) continue;

                int[] bitrates = versionBits == 3 ? Mp3BitrateV1L3 : Mp3BitrateV2L3;
                int bitrate = bitrates[bitrateIndex];
                if (bitrate <= 0) continue;

                long frameStart = scan + i;
                int samplesPerFrame = versionBits == 3 ? 1152 : 576;

                detail.sampleRate = sampleRate;
                detail.channels = ((buffer[i + 3] >> 6) & 0x03) == 3 ? 1 : 2;
                detail.hasAudio = true;
                detail.bitsPerSample = 16;
                detail.bitrateKbps = bitrate;

                // VBR 头（Xing / Info）：能拿到准确帧数
                int sideInfo = versionBits == 3
                    ? (detail.channels == 1 ? 17 : 32)
                    : (detail.channels == 1 ? 9 : 17);
                long frames = ReadXingFrames(fs, frameStart + 4 + sideInfo, length);

                double seconds;
                if (frames > 0)
                {
                    seconds = frames * (double)samplesPerFrame / sampleRate;
                }
                else
                {
                    // CBR 估算：剩下多少字节 / 每秒多少字节
                    double bytesPerSecond = bitrate * 1000.0 / 8.0;
                    if (bytesPerSecond <= 0) return true;
                    seconds = (length - frameStart) / bytesPerSecond;
                }

                if (seconds > 0)
                {
                    detail.durationSeconds = Math.Round(seconds, 3);
                    detail.durationText = FormatDuration(seconds);
                }

                return true;
            }

            scan += buffer.Length - 3;
            if (buffer.Length <= 3) break;
        }

        return false;
    } }

    private static long ReadXingFrames(FileStream fs, long offset, long length)
    {
        if (offset < 0 || offset + 16 > length) return 0;

        var buf = ReadAt(fs, offset, 16);
        if (buf == null || buf.Length < 16) return 0;

        bool xing = (buf[0] == 'X' && buf[1] == 'i' && buf[2] == 'n' && buf[3] == 'g') ||
                    (buf[0] == 'I' && buf[1] == 'n' && buf[2] == 'f' && buf[3] == 'o');
        if (!xing) return 0;

        long flags = ReadUIntBE(buf, 4, 4);
        if ((flags & 1) == 0) return 0;

        return ReadUIntBE(buf, 8, 4);
    }

    // ---------------- FLAC：STREAMINFO（顺手支持，不额外依赖） ----------------

    private static bool TryReadFlac(FileStream fs, FileDetail detail)
    { using (Watching.Common.Trace.Enter("FileService.TryReadFlac")) {
        detail.container = detail.container ?? "FLAC";

        var head = ReadAt(fs, 0, 4);
        if (head == null || head.Length < 4) return false;
        if (!(head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')) return false;

        // 第一个 metadata block 必须是 STREAMINFO（34 字节）
        var block = ReadAt(fs, 4, 4 + 34);
        if (block == null || block.Length < 38) return false;

        // bit layout: sampleRate(20) channels-1(3) bitsPerSample-1(5) totalSamples(36)
        long bits = ReadUIntBE(block, 4 + 10, 8);
        int sampleRate = (int)((bits >> 44) & 0xFFFFF);
        int channels = (int)(((bits >> 41) & 0x07) + 1);
        int bps = (int)(((bits >> 36) & 0x1F) + 1);
        long totalSamples = bits & 0xFFFFFFFFFL;

        detail.sampleRate = sampleRate;
        detail.channels = channels;
        detail.bitsPerSample = bps;
        detail.hasAudio = true;

        if (sampleRate > 0 && totalSamples > 0)
        {
            double seconds = totalSamples / (double)sampleRate;
            detail.durationSeconds = Math.Round(seconds, 3);
            detail.durationText = FormatDuration(seconds);
        }
        return true;
    } }

    // ==================== 目录统计（带超时 / 项数上限） ====================

    /// <summary>
    /// 递归统计目录：最多 <see cref="StatTimeoutMs"/> 毫秒或 <see cref="StatMaxItems"/> 项，
    /// 到上限就停并把 <paramref name="partial"/> 置 true（「部分统计」）。
    /// 跳过符号链接/联接点，避免死循环。
    /// </summary>
    public static void MeasureDirectory(string root, out int files, out int dirs, out long bytes,
        out int items, out bool partial, out int elapsedMs)
    { using (Watching.Common.Trace.Enter("FileService.MeasureDirectory")) {
        files = 0;
        dirs = 0;
        bytes = 0;
        items = 0;
        partial = false;
        elapsedMs = 0;

        var sw = Stopwatch.StartNew();
        var stack = new Stack<string>();
        stack.Push(root);

        try
        {
            while (stack.Count > 0)
            {
                if (sw.ElapsedMilliseconds > StatTimeoutMs || items >= StatMaxItems)
                {
                    partial = true;
                    break;
                }

                string current = stack.Pop();

                try
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        items++;

                        if ((items & 0xFF) == 0)
                        {
                            if (sw.ElapsedMilliseconds > StatTimeoutMs || items >= StatMaxItems)
                            {
                                partial = true;
                                break;
                            }
                        }

                        try
                        {
                            var attrs = File.GetAttributes(entry);
                            if ((attrs & FileAttributes.ReparsePoint) != 0) continue;   // 不跟随链接

                            if ((attrs & FileAttributes.Directory) != 0)
                            {
                                dirs++;
                                if (stack.Count < 50000) stack.Push(entry);
                            }
                            else
                            {
                                files++;
                                try { bytes += new FileInfo(entry).Length; }
                                catch { }
                            }
                        }
                        catch { }
                    }
                }
                catch { }   // 没有权限的子目录：跳过，继续统计别的

                if (partial) break;
            }
        }
        catch { }

        elapsedMs = (int)sw.ElapsedMilliseconds;
    } }

    // ==================== 打开文件（供下载，#27） ====================

    /// <summary>
    /// 只读打开一个文件（给下载用）。失败返回 null，并通过 <paramref name="code"/> 说明原因。
    /// 共享读写/删除，免得「正在录的文件」打不开。
    /// </summary>
    public FileStream OpenRead(string path, out string code, out string error)
    { using (Watching.Common.Trace.Enter("FileService.OpenRead")) {
        code = null;
        error = null;

        string full, badCode, badError;
        if (!TryNormalizePath(path, out full, out badCode, out badError))
        {
            code = badCode;
            error = badError;
            return null;
        }

        try
        {
            if (Directory.Exists(full))
            {
                code = "isdir";
                error = "这是一个目录，不能下载";
                return null;
            }
            if (!File.Exists(full))
            {
                code = "notfound";
                error = "文件不存在或无法访问";
                return null;
            }

            return new FileStream(full, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        }
        catch (UnauthorizedAccessException)
        {
            code = "denied";
            error = "没有权限读取这个文件（拒绝访问）";
            return null;
        }
        catch (Exception ex)
        {
            code = "error";
            error = "打开文件失败：" + ex.Message;
            return null;
        }
    } }

    /// <summary>只做校验 + 返回完整路径（下载前的文件名/大小要用）。</summary>
    public bool TryResolve(string path, out string full, out string code, out string error, out bool isDir)
    { using (Watching.Common.Trace.Enter("FileService.TryResolve")) {
        isDir = false;
        if (!TryNormalizePath(path, out full, out code, out error)) return false;

        try
        {
            isDir = Directory.Exists(full);
            if (!isDir && !File.Exists(full))
            {
                code = "notfound";
                error = "文件不存在或无法访问";
                return false;
            }
        }
        catch (Exception ex)
        {
            code = "error";
            error = ex.Message;
            return false;
        }

        return true;
    } }

    // ==================== 预览类型（#29 决策：能在线看 / 只能下载） ====================

    /// <summary>
    /// image / video / audio / text / binary。
    /// 音视频和图片浏览器能直接播/显示（配合 /api/files/download?inline=1，支持 Range），
    /// text 用 /api/files/preview；binary 只能下载。
    /// </summary>
    public string PreviewKind(string path)
    { using (Watching.Common.Trace.Enter("FileService.PreviewKind")) {
        string ext = (Path.GetExtension(path ?? "") ?? "").ToLowerInvariant();

        if (ImageExts.Contains(ext)) return "image";
        if (VideoExts.Contains(ext)) return "video";
        if (AudioExts.Contains(ext)) return "audio";
        if (TextExts.Contains(ext)) return "text";

        // 没见过的扩展名：嗅一下文件头，是文本就当文本（比如 .gitconfig、无扩展名的脚本）
        if (LooksLikeText(path)) return "text";
        return "binary";
    } }

    private static bool LooksLikeText(string path)
    { using (Watching.Common.Trace.Enter("FileService.LooksLikeText")) {
        int read;
        byte[] head = ReadHead(path, 512, out read);
        if (head == null || read <= 0) return false;

        int control = 0;
        for (int i = 0; i < read; i++)
        {
            byte b = head[i];
            if (b == 0) return false;
            if (b == 9 || b == 10 || b == 13) continue;
            if (b < 0x20) control++;
        }
        return control * 20 <= read;      // 控制字符 < 5% 就按文本处理
    } }

    /// <summary>读一段文本预览（最多 <paramref name="maxChars"/> 个字符）。</summary>
    public TextPreview ReadTextPreview(string path, int maxChars)
    { using (Watching.Common.Trace.Enter("FileService.ReadTextPreview")) {
        var preview = new TextPreview();

        try
        {
            string full, code, error;
            bool isDir;
            if (!TryResolve(path, out full, out code, out error, out isDir))
            {
                preview.code = code;
                preview.error = error;
                return preview;
            }
            if (isDir)
            {
                preview.code = "isdir";
                preview.error = "这是一个目录";
                return preview;
            }

            maxChars = Compat.Clamp(maxChars, 1, 200000);

            var fi = new FileInfo(full);
            preview.path = full;
            preview.name = fi.Name;
            preview.size = fi.Length;

            int wantBytes = (int)Math.Min(Math.Max(64, maxChars * 4 + 8), 1024 * 1024);
            int read;
            byte[] head = ReadHead(full, wantBytes, out read);
            if (head == null || read <= 0)
            {
                preview.ok = true;
                preview.text = "";
                preview.encoding = "未知";
                return preview;
            }

            Encoding encoding;
            int bom;
            string name;
            DetectEncoding(head, read, out encoding, out bom, out name);

            string text = DecodePart(encoding, head, bom, read - bom);
            if (text.Length > maxChars) text = text.Substring(0, maxChars);

            preview.encoding = name;
            preview.text = text;
            preview.chars = text.Length;
            preview.truncated = fi.Length > read;
            preview.ok = true;
            return preview;
        }
        catch (UnauthorizedAccessException)
        {
            preview.code = "denied";
            preview.error = "没有权限读取这个文件（拒绝访问）";
            return preview;
        }
        catch (Exception ex)
        {
            preview.code = "error";
            preview.error = ex.Message;
            return preview;
        }
    } }

    // ==================== 编码猜测 ====================

    private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(false, true);
    private static Encoding _ansiEncoding;
    private static bool _ansiEncodingTried;

    /// <summary>
    /// 猜编码：BOM → UTF-8 校验 → 系统 ANSI（936，net48 上有；现代 .NET 上可能拿不到）→ Latin-1。
    /// </summary>
    private static void DetectEncoding(byte[] data, int length, out Encoding encoding, out int bom, out string name)
    { using (Watching.Common.Trace.Enter("FileService.DetectEncoding")) {
        bom = 0;

        if (length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
        {
            encoding = Utf8Strict;
            bom = 3;
            name = "UTF-8 (BOM)";
            return;
        }
        if (length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
        {
            encoding = Encoding.Unicode;
            bom = 2;
            name = "UTF-16 LE (BOM)";
            return;
        }
        if (length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
        {
            encoding = Encoding.BigEndianUnicode;
            bom = 2;
            name = "UTF-16 BE (BOM)";
            return;
        }

        if (IsValidUtf8(data, 0, length))
        {
            encoding = Utf8Strict;
            name = "UTF-8";
            return;
        }

        var ansi = GetAnsiEncoding();
        if (ansi != null)
        {
            encoding = ansi;
            if (ansi.CodePage == 936) name = "ANSI/GBK";
            else if (ansi.CodePage == 28591) name = "非 UTF-8（解码不可用，按 ISO-8859-1 显示）";
            else name = "ANSI(" + ansi.CodePage + ")";
            return;
        }

        encoding = Encoding.GetEncoding(28591);      // ISO-8859-1：不会抛，最差是乱码但不崩
        name = "ISO-8859-1（非 UTF-8）";
    } }

    private static Encoding GetAnsiEncoding()
    { using (Watching.Common.Trace.Enter("FileService.GetAnsiEncoding")) {
        if (_ansiEncodingTried) return _ansiEncoding;
        _ansiEncodingTried = true;

        // 936（GBK）在 net48 / Win7 上一定有；现代 .NET 上要 CodePages 提供程序，
        // 拿不到就退回 ISO-8859-1（一个字节一个字符，不会变成 U+FFFD，也不会崩）。
        try { _ansiEncoding = Encoding.GetEncoding(936); }
        catch
        {
            try { _ansiEncoding = Encoding.GetEncoding(28591); }
            catch { _ansiEncoding = null; }
        }
        return _ansiEncoding;
    } }

    private static bool IsValidUtf8(byte[] data, int offset, int count)
    { using (Watching.Common.Trace.Enter("FileService.IsValidUtf8")) {
        if (count <= 0) return true;

        try
        {
            var decoder = Utf8Strict.GetDecoder();
            var chars = new char[Utf8Strict.GetMaxCharCount(Math.Min(count, 65536)) + 8];

            int pos = offset;
            int end = offset + count;

            while (pos < end)
            {
                int take = Math.Min(65536, end - pos);
                decoder.GetChars(data, pos, take, chars, 0, false);
                pos += take;
            }
            return true;
        }
        catch (DecoderFallbackException) { return false; }
        catch (ArgumentException) { return false; }
    } }

    /// <summary>解码 [start, start+count) 的字节；结尾不完整的多字节字符会被丢掉。</summary>
    private static string DecodePart(Encoding encoding, byte[] data, int start, int count)
    { using (Watching.Common.Trace.Enter("FileService.DecodePart")) {
        if (count <= 0) return "";
        if (start < 0) start = 0;
        if (start + count > data.Length) count = data.Length - start;
        if (count <= 0) return "";

        try
        {
            var decoder = encoding.GetDecoder();
            int chars = decoder.GetCharCount(data, start, count, false);
            if (chars <= 0) return "";

            var buffer = new char[chars];
            int written = decoder.GetChars(data, start, count, buffer, 0, false);
            return written <= 0 ? "" : new string(buffer, 0, written);
        }
        catch
        {
            try { return encoding.GetString(data, start, count); }
            catch { return ""; }
        }
    } }

    // ==================== 路径校验（越界 / 设备路径 / 链接） ====================

    /// <summary>Windows 设备名（不带扩展名比较）：访问这些名字会打到设备而不是文件。</summary>
    private static readonly string[] DeviceNames =
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// 把客户端给的 path 校验成绝对路径。
    /// 拒绝：空、<c>..</c> 越界、设备路径（<c>\\.\</c>、<c>\\?\</c>、<c>CON</c>/<c>NUL</c>…）、网络共享路径、
    /// 以及任何一段是符号链接/联接点的路径（不跟随）。
    /// </summary>
    public static bool TryNormalizePath(string input, out string full, out string code, out string error)
    { using (Watching.Common.Trace.Enter("FileService.TryNormalizePath")) {
        full = null;
        code = null;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            code = "badpath";
            error = "缺少 path 参数";
            return false;
        }

        string raw = input.Trim();
        if (raw.IndexOf('\0') >= 0)
        {
            code = "badpath";
            error = "路径里不能有控制字符";
            return false;
        }
        if (raw.Length > 32767)
        {
            code = "badpath";
            error = "路径太长";
            return false;
        }

        // 设备路径：\\.\  \\?\  \??\（正反斜杠都挡）
        string normalized = raw.Replace('/', '\\');
        if (normalized.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
            normalized.StartsWith("\\\\.\\", StringComparison.Ordinal) ||
            normalized.StartsWith("\\??\\", StringComparison.Ordinal))
        {
            code = "badpath";
            error = "不支持设备路径";
            return false;
        }
        if (normalized.StartsWith("\\\\", StringComparison.Ordinal))
        {
            code = "badpath";
            error = "不支持网络共享路径（只支持本机盘符）";
            return false;
        }

        // 逐段检查：.. 越界 / 设备名
        foreach (var segment in normalized.Split('\\'))
        {
            if (segment.Length == 0) continue;

            if (segment == "..")
            {
                code = "badpath";
                error = "不允许 .. 越界";
                return false;
            }
            if (IsDeviceSegment(segment))
            {
                code = "badpath";
                error = "不支持设备名：" + segment;
                return false;
            }
        }

        try
        {
            full = Path.GetFullPath(normalized);
        }
        catch (Exception ex)
        {
            code = "badpath";
            error = "路径无效：" + ex.Message;
            return false;
        }

        if (string.IsNullOrEmpty(full))
        {
            code = "badpath";
            error = "路径无效";
            return false;
        }

        string root = null;
        try { root = Path.GetPathRoot(full); } catch { }
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
        {
            code = "badpath";
            error = "只支持带盘符的绝对路径";
            return false;
        }

        // 不跟随符号链接 / 联接点：路径上任何一段是 reparse point 都拒绝
        if (!CheckNoReparsePoint(full, root, out code, out error)) return false;

        return true;
    } }

    private static bool IsDeviceSegment(string segment)
    { using (Watching.Common.Trace.Enter("FileService.IsDeviceSegment")) {
        string name = segment;
        int dot = name.IndexOf('.');
        if (dot > 0) name = name.Substring(0, dot);

        name = name.TrimEnd(' ').ToUpperInvariant();
        if (name.Length == 0) return false;

        foreach (var device in DeviceNames)
        {
            if (name == device) return true;
        }
        return false;
    } }

    private static bool CheckNoReparsePoint(string full, string root, out string code, out string error)
    { using (Watching.Common.Trace.Enter("FileService.CheckNoReparsePoint")) {
        code = null;
        error = null;

        try
        {
            string rest = full.Length > root.Length ? full.Substring(root.Length) : "";
            var segments = rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);

            string current = root;
            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);

                bool exists = File.Exists(current) || Directory.Exists(current);
                if (!exists) break;      // 后面还不存在：交给上层报「不存在」

                FileAttributes attrs;
                try { attrs = File.GetAttributes(current); }
                catch (UnauthorizedAccessException)
                {
                    code = "denied";
                    error = "没有权限访问：" + current;
                    return false;
                }
                catch { continue; }      // 拿不到属性就跳过这一段（上层读写时会再报错）

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    code = "link";
                    error = "不跟随符号链接/联接点：" + current;
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            code = "badpath";
            error = "路径校验失败：" + ex.Message;
            return false;
        }
    } }

    // ==================== 小工具：名字 / 大小 / 时间 / MIME ====================

    /// <summary>路径最后一段的名字（盘符根返回 "C:\"）。</summary>
    private static string NameOf(string full)
    { using (Watching.Common.Trace.Enter("FileService.NameOf")) {
        if (string.IsNullOrEmpty(full)) return "";
        try
        {
            string name = Path.GetFileName(full);
            return string.IsNullOrEmpty(name) ? full : name;
        }
        catch { return full; }
    } }

    private static string SafeRoot(string full)
    { using (Watching.Common.Trace.Enter("FileService.SafeRoot")) {
        try { return Path.GetPathRoot(full) ?? ""; }
        catch { return ""; }
    } }

    private static string FormatTime(DateTime when)
    { using (Watching.Common.Trace.Enter("FileService.FormatTime")) {
        try
        {
            if (when.Year <= 1601 || when.Year >= 9999) return "";
            return when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch { return ""; }
    } }

    private static long ToUnixMs(DateTime when)
    { using (Watching.Common.Trace.Enter("FileService.ToUnixMs")) {
        try
        {
            if (when.Year <= 1601 || when.Year >= 9999) return 0;
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return (long)(when.ToUniversalTime() - epoch).TotalMilliseconds;
        }
        catch { return 0; }
    } }

    /// <summary>把字节数变成人类可读的串（"1.2 GB"）。</summary>
    public static string FormatSize(long bytes)
    { using (Watching.Common.Trace.Enter("FileService.FormatSize")) {
        if (bytes < 0) return "";
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";

        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        int index = -1;

        do
        {
            value /= 1024.0;
            index++;
        } while (value >= 1024 && index < units.Length - 1);

        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[index]);
    } }

    /// <summary>按扩展名给 Content-Type（下载 / 在线预览用）。</summary>
    public static string MimeForFile(string path)
    { using (Watching.Common.Trace.Enter("FileService.MimeForFile")) {
        string ext = (Path.GetExtension(path ?? "") ?? "").ToLowerInvariant();

        switch (ext)
        {
            // 图片
            case ".jpg": case ".jpeg": case ".jpe": return "image/jpeg";
            case ".png": return "image/png";
            case ".gif": return "image/gif";
            case ".bmp": return "image/bmp";
            case ".webp": return "image/webp";
            case ".ico": return "image/x-icon";
            case ".tif": case ".tiff": return "image/tiff";
            case ".svg": return "image/svg+xml";
            case ".heic": return "image/heic";

            // 视频
            case ".mp4": case ".m4v": return "video/mp4";
            case ".mov": return "video/quicktime";
            case ".mkv": return "video/x-matroska";
            case ".webm": return "video/webm";
            case ".avi": return "video/x-msvideo";
            case ".wmv": case ".asf": return "video/x-ms-wmv";
            case ".flv": return "video/x-flv";
            case ".ts": case ".m2ts": case ".mts": return "video/mp2t";
            case ".mpg": case ".mpeg": case ".vob": return "video/mpeg";
            case ".3gp": case ".3g2": return "video/3gpp";
            case ".mjpg": return "video/x-motion-jpeg";
            case ".ogv": return "video/ogg";

            // 音频
            case ".mp3": return "audio/mpeg";
            case ".wav": return "audio/wav";
            case ".flac": return "audio/flac";
            case ".aac": return "audio/aac";
            case ".m4a": return "audio/mp4";
            case ".wma": return "audio/x-ms-wma";
            case ".ogg": case ".oga": case ".opus": return "audio/ogg";
            case ".mka": return "audio/x-matroska";
            case ".mid": case ".midi": return "audio/midi";
            case ".amr": return "audio/amr";
            case ".ac3": return "audio/ac3";

            // 文本 / 文档
            case ".txt": case ".log": case ".ini": case ".cfg": case ".conf": return "text/plain; charset=utf-8";
            case ".md": case ".markdown": return "text/markdown; charset=utf-8";
            case ".csv": return "text/csv; charset=utf-8";
            case ".tsv": return "text/tab-separated-values; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".xml": return "application/xml; charset=utf-8";
            case ".html": case ".htm": return "text/html; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".js": case ".mjs": return "application/javascript; charset=utf-8";
            case ".yml": case ".yaml": return "text/yaml; charset=utf-8";
            case ".srt": return "application/x-subrip; charset=utf-8";
            case ".pdf": return "application/pdf";
            case ".doc": return "application/msword";
            case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            case ".xls": return "application/vnd.ms-excel";
            case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            case ".ppt": return "application/vnd.ms-powerpoint";
            case ".pptx": return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
            case ".zip": return "application/zip";
            case ".rar": return "application/vnd.rar";
            case ".7z": return "application/x-7z-compressed";
            case ".exe": return "application/vnd.microsoft.portable-executable";
            case ".apk": return "application/vnd.android.package-archive";

            default: return "application/octet-stream";
        }
    } }
}

// TracePatch:done
