using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Common;

// =====================================================================================
// #17 在线升级检查（纯逻辑，界面在 Desktop/UpdateWindow.xaml 和 WatchingMobile 里）
//
// 数据源：gitee 的 Release（只有 gitee，gitcode 只是镜像，升级不看它）
//   GET https://gitee.com/api/v5/repos/ngm1145145-cyber/watching/releases/latest
//   GET https://gitee.com/api/v5/repos/ngm1145145-cyber/watching/releases?per_page=100&direction=desc
// 返回里我们只关心：tag_name / name / body / assets[].name / assets[].browser_download_url
// （注意：gitee 的 assets 里**没有 size 字段**，下载进度靠响应头 Content-Length 兜）
//
// 这个文件同时被现代版（net10）和 Win7 版（net48）编译，所以：
//   * 只用两边都有的 API：HttpClient + GetAsync + ReadAsStringAsync，**没有** GetFromJsonAsync；
//   * JSON 用 System.Text.Json —— net48 走 Watching.Win7.Core\Compat\Json.cs 里的自研 shim
//     （POCO / List / 基本类型都支持，[JsonPropertyName] / [JsonIgnore] 也支持）；
//   * HttpClient 的 GetStringAsync 在 net48 没有带 CancellationToken 的重载，所以统一走 GetAsync。
// =====================================================================================

/// <summary>Release 里的一个附件（就是下载包）。</summary>
public sealed class UpdateAsset
{
    /// <summary>文件名，例如 WatchingServer-win-x64-selfcontained.zip。**平台就是靠它区分的**。</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; }

    /// <summary>下载地址（gitee 的 releases/download/... 直链）。</summary>
    [JsonPropertyName("browser_download_url")]
    public string Url { get; set; }

    /// <summary>文件大小（字节）。gitee 现在**不返回**这个字段，所以常常是 0，别当成有值用。</summary>
    [JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>给人看的大小；未知（0）时返回空字符串。</summary>
    [JsonIgnore]
    public string SizeText => Size > 0 ? UpdateChecker.FormatSize(Size) : "";

    /// <summary>日志/提示里用的描述（方法不是属性，谁也序列化不到它）。</summary>
    public string Describe() { using (Watching.Common.Trace.Enter("UpdateAsset.Describe")) { return string.IsNullOrEmpty(SizeText) ? (Name ?? "") : $"{Name}（{SizeText}）"; } }
}

/// <summary>一个 Release。</summary>
public sealed class UpdateRelease
{
    /// <summary>tag，例如 v1.0.21（版本比较只看这里的数字）。</summary>
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; }

    /// <summary>发行版标题，例如「v1.0.21」。</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; }

    /// <summary>更新说明（Markdown 原文，界面上原样显示，不渲染）。</summary>
    [JsonPropertyName("body")]
    public string Body { get; set; }

    /// <summary>附件列表。</summary>
    [JsonPropertyName("assets")]
    public List<UpdateAsset> Assets { get; set; }

    /// <summary>标题为空时退回用 tag。</summary>
    [JsonIgnore]
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? (TagName ?? "") : Name.Trim();
}

/// <summary>一次检查更新的结果（给界面用）。</summary>
public sealed class UpdateResult
{
    /// <summary>网络 / 解析是否成功。false 时看 <see cref="Error"/>。</summary>
    public bool Ok { get; set; }

    /// <summary>失败原因（已经是人话，不给孩子看堆栈）。</summary>
    public string Error { get; set; }

    /// <summary>线上最新的 Release（可能为 null）。</summary>
    public UpdateRelease Release { get; set; }

    /// <summary>从 Release 里挑出来的、当前平台能用的包；没有就是 null。</summary>
    public UpdateAsset Asset { get; set; }

    /// <summary>本地版本号，例如 1.0.20。</summary>
    public string LocalVersion { get; set; }

    /// <summary>线上最新版本（规整成点分数字，例如 1.0.21；原始 tag 在 Release.TagName）。</summary>
    public string LatestVersion { get; set; }

    /// <summary>线上版本是不是比本地新。</summary>
    public bool HasUpdate { get; set; }

    /// <summary>有新版本、但这个 Release 里没有当前平台的包。</summary>
    public bool NoPackageForPlatform => Ok && HasUpdate && Asset == null;

    /// <summary>这次结果来自哪个源（gitee / github；auto 模式下就是实际命中那家）。</summary>
    public string Source { get; set; }

    /// <summary>源的中文名（界面里显示）。</summary>
    [JsonIgnore]
    public string SourceLabel => Source == SourceGithubName ? "GitHub" : (Source == SourceGiteeName ? "Gitee" : (Source ?? ""));
    private const string SourceGithubName = "github";
    private const string SourceGiteeName = "gitee";

    /// <summary>一句给托盘气泡 / 标题用的话。</summary>
    [JsonIgnore]
    public string Summary =>
        !Ok ? (Error ?? "检查更新失败，稍后再试")
            : !HasUpdate ? $"已是最新版本（{LocalVersion}）"
            : NoPackageForPlatform ? $"有 {LatestVersion}，但没有当前平台的包"
            : $"发现新版本 {LatestVersion}（当前 {LocalVersion}）";
}

/// <summary>下载进度（已下载 / 总大小）。</summary>
public sealed class UpdateProgress
{
    public UpdateProgress(long downloaded, long total)
    {
        Downloaded = downloaded;
        Total = total;
    }

    /// <summary>已下载字节数。</summary>
    public long Downloaded { get; }

    /// <summary>总字节数；未知（服务端没给 Content-Length 且 Release 里也没 size）时是 0。</summary>
    public long Total { get; }

    /// <summary>总量未知时是 false（界面画不确定进度条）。</summary>
    public bool HasTotal => Total > 0;

    /// <summary>百分比 0~100；总量未知时返回 -1。</summary>
    public int Percent => HasTotal ? (int)Math.Min(100, Downloaded * 100 / Total) : -1;

    /// <summary>界面显示用：12.3 MB / 45.6 MB（27%）。</summary>
    public string Describe()
    { using (Watching.Common.Trace.Enter("UpdateAsset.Describe")) {
        if (!HasTotal)
            return "已下载 " + UpdateChecker.FormatSize(Downloaded);
        return $"已下载 {UpdateChecker.FormatSize(Downloaded)} / {UpdateChecker.FormatSize(Total)}（{Percent}%）";
    } }
}

/// <summary>
/// 「上次检查时间」的本地小记录，存在 %AppData%\Watching\update.json。
/// **故意不塞进 AppConfig**：那个文件是设置窗口的东西，升级检查只是附带状态，
/// 单独一个文件就不会和设置互相干扰（也不会让配置窗口多出一堆看不懂的项）。
/// 服务端和客户端各记一份时间：同一台机器上两个进程都跑着时，
/// 谁先启动就「代表全家查过了」这种坑不要踩（否则客户端永远不会自动发现新版本）。
/// </summary>
public sealed class UpdateState
{
    /// <summary>上次检查的时间（ISO 8601 字符串；用 string 是为了 net48 的 JSON shim 也能原样存回来）。</summary>
    [JsonPropertyName("lastCheckUtc")]
    public string LastCheckUtc { get; set; }

    /// <summary>客户端进程上次检查的时间（服务端用上面那个，互不影响）。</summary>
    [JsonPropertyName("lastCheckClientUtc")]
    public string LastCheckClientUtc { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
    {
        WriteIndented = true
    };

    /// <summary>update.json 的完整路径。</summary>
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching", "update.json");

    /// <summary>读取；文件不存在 / 坏了都返回空记录（绝不抛）。</summary>
    public static UpdateState Load()
    { using (Watching.Common.Trace.Enter("UpdateAsset.Load")) {
        try
        {
            if (File.Exists(FilePath))
            {
                var state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(FilePath), JsonOpts);
                if (state != null) return state;
            }
        }
        catch (Exception ex)
        {
            Log.Write("读取 update.json 失败（忽略）：" + ex.Message);
        }
        return new UpdateState();
    } }

    /// <summary>保存；失败只写日志（升级检查的附带状态，不值得弹窗）。</summary>
    public void Save()
    { using (Watching.Common.Trace.Enter("UpdateAsset.Save")) {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Write("保存 update.json 失败（忽略）：" + ex.Message);
        }
    } }

    /// <summary>
    /// 距离上次检查是不是已经超过 <paramref name="interval"/>（从没查过也算超时）。
    /// <paramref name="isServer"/> 区分是哪个进程记的时间。
    /// </summary>
    public bool IsCheckDue(TimeSpan interval, bool isServer)
    { using (Watching.Common.Trace.Enter("UpdateAsset.IsCheckDue")) {
        var last = ParseUtc(isServer ? LastCheckUtc : LastCheckClientUtc);
        if (last == null) return true;
        var elapsed = DateTime.UtcNow - last.Value;
        return elapsed < TimeSpan.Zero || elapsed >= interval;   // 时钟回拨也当作该查
    } }

    /// <summary>把「现在」记下来（检查一开始就记，失败也记，避免离线时每次启动都打一次 API）。</summary>
    public void MarkCheckedNow(bool isServer)
    { using (Watching.Common.Trace.Enter("UpdateAsset.MarkCheckedNow")) {
        var stamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        if (isServer) LastCheckUtc = stamp;
        else LastCheckClientUtc = stamp;
        Save();
    } }

    private static DateTime? ParseUtc(string text)
    { using (Watching.Common.Trace.Enter("UpdateAsset.ParseUtc")) {
        if (string.IsNullOrWhiteSpace(text)) return null;
        DateTime parsed;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed))
            return parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
        return null;
    } }
}

/// <summary>
/// 在线升级检查的纯逻辑：查最新 Release → 比版本 → 挑当前平台的包 → 流式下载。
///
/// **只负责「查」和「下」，不负责装**：Windows 版下载完只提示路径（正在跑的 exe 不能自己替换自己），
/// 安卓版由 WatchingMobile 那边用 Intent 交给系统安装器。
/// </summary>
public static class UpdateChecker
{
    /// <summary>gitee 仓库（升级默认源）。</summary>
    public const string RepoOwner = "ngm1145145-cyber";

    /// <summary>仓库名（两家的 owner/name 一样）。</summary>
    public const string RepoName = "watching";

    /// <summary>GitHub 的 owner（和 gitee 同名）。</summary>
    public const string GithubRepoOwner = "ngm1145145-cyber";

    /// <summary>最新 Release 的 API（gitee）。</summary>
    public const string LatestApiUrl =
        "https://gitee.com/api/v5/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";

    /// <summary>Release 列表的 API（gitee；latest 挂了或返回空时退化用它）。</summary>
    public const string ReleasesApiUrl =
        "https://gitee.com/api/v5/repos/" + RepoOwner + "/" + RepoName +
        "/releases?per_page=100&direction=desc";

    /// <summary>最新 Release 的 API（GitHub）。</summary>
    public const string GithubLatestApiUrl =
        "https://api.github.com/repos/" + GithubRepoOwner + "/" + RepoName + "/releases/latest";

    /// <summary>Release 列表的 API（GitHub）。</summary>
    public const string GithubReleasesApiUrl =
        "https://api.github.com/repos/" + GithubRepoOwner + "/" + RepoName + "/releases?per_page=100";

    /// <summary>更新源常量：gitee（默认）/ github / auto（两家都查，取版本号高的）。</summary>
    public const string SourceGitee = "gitee";
    public const string SourceGithub = "github";
    public const string SourceAuto = "auto";

    /// <summary>把配置里的 UpdateSource 规整成合法值（不合法回退 gitee）。</summary>
    public static string NormalizeSource(string value)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(value)) return SourceGitee;
            var v = value.Trim().ToLowerInvariant();
            if (v == SourceGithub || v == SourceAuto || v == SourceGitee) return v;
        }
        catch { }
        return SourceGitee;
    }

    /// <summary>检查更新的网络超时：5 秒，超时就当失败（不阻塞界面）。</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>下载的兜底超时（大文件不能 5 秒，但也不能无限挂着）。</summary>
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>下载目录：%AppData%\Watching\updates（不是 %TEMP%，免得被清理工具删掉、也方便用户找）。</summary>
    public static string DownloadFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching", "updates");

    /// <summary>本地版本号（唯一来源：<see cref="AppConfig.AppVersion"/>）。</summary>
    public static string LocalVersion => AppConfig.AppVersion;

#if WIN7
    /// <summary>
    /// Win7 版在 net48 上跑：gitee 是 HTTPS，Win7 默认可能只开了 TLS 1.0，
    /// 这里显式补上 TLS 1.2（拿不到就算了，失败也就是「检查更新失败」）。
    /// </summary>
    static UpdateChecker()
    {
        try
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
        }
        catch { }
    }
#endif

    // ---------------- 当前进程是哪个通道 ----------------

    /// <summary>当前进程是不是服务端（服务端 → Server 包，客户端 → Client 包）。</summary>
    public static bool IsServerProcess
    {
        get
        {
            try { return App.LaunchedAsServer; }
            catch { return false; }
        }
    }

    /// <summary>
    /// 当前进程是不是 Win7 版：编译时定死了 WIN7，或者 **exe 文件名里带 Win7**
    /// （防止有人把 Win7 的产物改名成 WatchingServer.exe 拿去买萌）。
    /// 只看文件名，不看目录 —— 免得把装在 C:\win7tools\ 下面的现代版认成 Win7 版。
    /// </summary>
    public static bool IsWin7Build
    {
        get
        {
#if WIN7
            return true;
#else
            try
            {
                var exe = Compat.ExecutablePath;
                if (string.IsNullOrEmpty(exe)) return false;
                var fileName = Path.GetFileName(exe) ?? "";
                return fileName.IndexOf("win7", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
#endif
        }
    }

    /// <summary>平台名（提示语里用）。</summary>
    public static string PlatformName
    {
        get
        {
            var role = IsServerProcess ? "服务端" : "客户端";
            return IsWin7Build ? "Win7 版" + role : "Windows " + role;
        }
    }

    // ---------------- 版本比较 ----------------

    /// <summary>
    /// 点分数字逐段比较（忽略 v 前缀、忽略数字后面的一切后缀）。
    /// 返回 &lt;0 表示 a 比 b 旧，0 等于，&gt;0 表示 a 比 b 新。
    /// 例：v1.0.21 &gt; 1.0.9；1.0 = 1.0.0；1.0.21-beta2 与 1.0.21 相等。
    /// </summary>
    public static int CompareVersions(string a, string b)
    { using (Watching.Common.Trace.Enter("UpdateAsset.CompareVersions")) {
        if (ReferenceEquals(a, b)) return 0;

        var pa = ParseVersionParts(a);
        var pb = ParseVersionParts(b);

        int count = Math.Max(pa.Count, pb.Count);
        for (int i = 0; i < count; i++)
        {
            int x = i < pa.Count ? pa[i] : 0;
            int y = i < pb.Count ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    } }

    /// <summary>线上版本是不是比本地新（<paramref name="localVersion"/> 传 null 用 AppConfig.AppVersion）。</summary>
    public static bool IsNewer(string latest, string localVersion = null)
    { using (Watching.Common.Trace.Enter("UpdateAsset.IsNewer")) {
        var local = string.IsNullOrWhiteSpace(localVersion) ? LocalVersion : localVersion;
        return CompareVersions(latest, local) > 0;
    } }

    /// <summary>
    /// 把 "v1.0.21" / "1.0.21-beta" 规整成 "1.0.21"（只留开头的点分数字）；
    /// 完全认不出来时返回去掉 v 前缀的原串（不抛异常）。
    /// </summary>
    public static string NormalizeVersion(string raw)
    { using (Watching.Common.Trace.Enter("UpdateAsset.NormalizeVersion")) {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = raw.Trim();
        if (text.Length > 0 && (text[0] == 'v' || text[0] == 'V')) text = text.Substring(1);

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if ((ch >= '0' && ch <= '9') || ch == '.') sb.Append(ch);
            else break;
        }
        var trimmed = sb.ToString().Trim('.');
        return trimmed.Length > 0 ? trimmed : text;
    } }

    private static List<int> ParseVersionParts(string raw)
    { using (Watching.Common.Trace.Enter("UpdateAsset.ParseVersionParts")) {
        var parts = new List<int>(4);
        var normalized = NormalizeVersion(raw);
        if (string.IsNullOrEmpty(normalized)) return parts;

        foreach (var segment in normalized.Split('.'))
        {
            int value;
            // 每段最多 9 位：防止 "99999999999999" 溢出成 0 反而更小
            parts.Add(int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? Compat.Clamp(value, 0, 999999999)
                : 0);
        }
        return parts;
    } }

    // ---------------- 挑当前平台的包 ----------------

    /// <summary>
    /// 按资产文件名挑出当前进程该用的包；没有匹配返回 null（界面负责说「这个版本没有提供当前平台的包」）。
    /// 规则见 <see cref="CandidateNames"/> / <see cref="CandidatePrefixes"/>。
    /// </summary>
    public static UpdateAsset PickAsset(UpdateRelease release, bool? isServer = null, bool? isWin7 = null)
    { using (Watching.Common.Trace.Enter("UpdateAsset.PickAsset")) {
        if (release == null || release.Assets == null || release.Assets.Count == 0) return null;

        bool server = isServer ?? IsServerProcess;
        bool win7 = isWin7 ?? IsWin7Build;

        // 1) 先按精确文件名匹配（顺序就是优先级：自包含版优先，然后是依赖运行时的框架版）
        foreach (var wanted in CandidateNames(server, win7))
        {
            foreach (var asset in release.Assets)
            {
                if (asset == null || string.IsNullOrEmpty(asset.Name)) continue;
                if (string.Equals(asset.Name, wanted, StringComparison.OrdinalIgnoreCase)) return asset;
            }
        }

        // 2) 再按前缀兜底（比如以后加了 -x86、-arm64、带版本号的文件名）
        foreach (var prefix in CandidatePrefixes(server, win7))
        {
            foreach (var asset in release.Assets)
            {
                if (asset == null || string.IsNullOrEmpty(asset.Name)) continue;
                if (!asset.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    !asset.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)) continue;
                return asset;
            }
        }

        return null;
    } }

    /// <summary>
    /// 当前进程是不是「自包含版」（.NET 运行时打包在程序目录里）。
    /// 判断依据：自包含版旁边一定有 System.Private.CoreLib.dll / hostpolicy.dll。
    /// 用来保证「自包含版下自包含包、框架版下框架包」，
    /// 不让 45MB 的框架版去下一个 110MB 的自包含包。
    /// </summary>
    public static bool IsSelfContainedBuild
    {
        get
        {
            try
            {
                string dir = AppContext.BaseDirectory;
                return File.Exists(Path.Combine(dir, "System.Private.CoreLib.dll"))
                    || File.Exists(Path.Combine(dir, "hostpolicy.dll"));
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 精确文件名，按优先级排列，**按当前版本类型分流**：
    ///   自包含版 → selfcontained 优先（.7z 又优先于 .zip，因为 gitee 单文件限 100MB，zip 110MB 传不上）
    ///   框架版   → framework 优先
    /// 另一档保留为兜底，避免「我这个版本线上没发」时下不到任何东西。
    /// 最后两行是老合并包（服务端+客户端一体），gitee 上的历史 Release 仍是这种。
    /// </summary>
    private static IEnumerable<string> CandidateNames(bool server, bool win7)
    { using (Watching.Common.Trace.Enter("UpdateAsset.CandidateNames")) {
        if (win7)
        {
            // build-win7.ps1 的产物名（net48 只有一种，不分自包含/框架）
            yield return server ? "WatchingWin7-Server.zip" : "WatchingWin7-Client.zip";
            yield break;
        }

        var role = server ? "WatchingServer" : "WatchingClient";

        if (IsSelfContainedBuild)
        {
            yield return role + "-win-x64-selfcontained.7z";     // 首选：7z 更小，唯一能传上 gitee 的自包含包
            yield return role + "-win-x64-selfcontained.zip";
            yield return role + "-win-x64.zip";
            yield return role + "-win-x64-framework.zip";        // 兜底
        }
        else
        {
            yield return role + "-win-x64-framework.zip";        // 框架版就下框架包
            yield return role + "-win-x64.zip";
            yield return role + "-win-x64-selfcontained.zip";    // 兜底
            yield return role + "-win-x64-selfcontained.7z";
        }

        // 老合并包（服务端+客户端都在里面）
        yield return "Watching-win-x64-selfcontained.zip";
        yield return "Watching-win-x64-framework.zip";
    } }

    /// <summary>前缀兜底（只匹配 .zip）。</summary>
    private static IEnumerable<string> CandidatePrefixes(bool server, bool win7)
    { using (Watching.Common.Trace.Enter("UpdateAsset.CandidatePrefixes")) {
        if (win7)
        {
            yield return server ? "WatchingWin7-Server" : "WatchingWin7-Client";
            yield break;
        }

        yield return server ? "WatchingServer-win" : "WatchingClient-win";
        yield return "Watching-win";      // 老合并包
    } }

    // ---------------- 检查 ----------------

    /// <summary>
    /// 按 AppConfig.UpdateSource 选源查最新 Release 并和本地版本比。
    /// 源：gitee（默认）/ github / auto（两家都查，取版本号更高的那个）。
    /// **不会抛异常**：任何失败都变成 <see cref="UpdateResult.Ok"/>=false + 一句人话。
    /// </summary>
    public static async Task<UpdateResult> CheckAsync(CancellationToken ct = default(CancellationToken))
    { using (Watching.Common.Trace.Enter("UpdateAsset.CheckAsync")) {
        string source = SourceGitee;
        try { source = NormalizeSource(AppConfig.Load().UpdateSource); } catch { }

        if (source == SourceGithub) return await CheckFromSourceAsync(SourceGithub, ct).ConfigureAwait(false);
        if (source == SourceAuto)
        {
            // 两家都查，取版本号高的那个；一家失败就用另一家
            var a = await CheckFromSourceAsync(SourceGitee, ct).ConfigureAwait(false);
            var b = await CheckFromSourceAsync(SourceGithub, ct).ConfigureAwait(false);
            if (!b.Ok) return a;
            if (!a.Ok) return b;
            if (CompareVersions(b.LatestVersion, a.LatestVersion) > 0) return b;
            return a;
        }
        return await CheckFromSourceAsync(SourceGitee, ct).ConfigureAwait(false);
    } }

    /// <summary>查某个源（gitee 或 github）的最新 Release 并和本地版本比。</summary>
    public static async Task<UpdateResult> CheckFromSourceAsync(string source, CancellationToken ct = default(CancellationToken))
    { using (Watching.Common.Trace.Enter("UpdateAsset.CheckFromSourceAsync")) {
        source = source == SourceGithub ? SourceGithub : SourceGitee;
        var result = new UpdateResult { Ok = false, LocalVersion = LocalVersion, Source = source };

        try
        {
            UpdateRelease release = null;
            string latestUrl = source == SourceGithub ? GithubLatestApiUrl : LatestApiUrl;
            string listUrl = source == SourceGithub ? GithubReleasesApiUrl : ReleasesApiUrl;
            string label = source == SourceGithub ? "GitHub" : "gitee";

            // 1) 首选 releases/latest
            var json = await GetJsonAsync(latestUrl, ct, source).ConfigureAwait(false);
            release = ParseSingle(json);

            // 2) 退化：拉列表，自己挑版本号最大的那个（列表顺序不一定可靠，比一次更稳）
            if (release == null || string.IsNullOrEmpty(release.TagName))
            {
                Log.Write("检查更新：" + label + " 的 releases/latest 没有可用数据，改用 releases 列表");
                json = await GetJsonAsync(listUrl, ct, source).ConfigureAwait(false);
                release = PickNewest(ParseList(json));
            }

            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                Log.Write("检查更新：" + label + " 上没有找到可用的 Release（可能还没发版）");
                result.Error = "检查更新失败，稍后再试";
                return result;
            }

            result.Ok = true;
            result.Release = release;
            result.LatestVersion = NormalizeVersion(release.TagName);
            result.HasUpdate = IsNewer(release.TagName, result.LocalVersion);
            result.Asset = PickAsset(release);

            Log.Write($"检查更新（{label}）：本地 {result.LocalVersion}，线上 {release.TagName}，" +
                      (result.HasUpdate ? "有新版本" : "已是最新") + "，" +
                      (result.Asset != null ? "匹配到 " + result.Asset.Name : "没有当前平台的包"));
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Error = "检查更新失败，稍后再试";
            Log.Write("检查更新：已取消或超时");
            return result;
        }
        catch (Exception ex)
        {
            // 网络不通 / 限流 / JSON 变了 都走这里：只记日志，界面上只说一句人话
            result.Error = "检查更新失败，稍后再试";
            Log.Error("检查更新失败（" + source + "）", ex);
            return result;
        }
    } }

    private static async Task<string> GetJsonAsync(string url, CancellationToken ct, string source = null)
    { using (Watching.Common.Trace.Enter("UpdateAsset.GetJsonAsync")) {
        using (var http = CreateApiClient(source))
        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            // 404（还没发 Release）/ 403（未认证限流）都当成「没有数据」，不打日志吓人
            if (!resp.IsSuccessStatusCode)
            {
                Log.Write($"检查更新：{url} 返回 {(int)resp.StatusCode}");
                return null;
            }
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
    } }

    private static HttpClient CreateApiClient(string source = null)
    { using (Watching.Common.Trace.Enter("UpdateAsset.CreateApiClient")) {
        var http = new HttpClient { Timeout = CheckTimeout };
        try
        {
            // gitee 对没有 UA 的请求不太友好，显式带上（顺便让对面知道这不是爬虫）
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Watching-Updater/1.0");
            // GitHub API 要求 Accept，也认 application/json；加上 vnd.github 版本头
            if (source == SourceGithub)
            {
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }
            else
            {
                http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            }
        }
        catch { }
        return http;
    } }

    /// <summary>解析单个 Release 对象；解析不了返回 null（gitee 出错时会返回 {"message": "..."}）。</summary>
    private static UpdateRelease ParseSingle(string json)
    { using (Watching.Common.Trace.Enter("UpdateAsset.ParseSingle")) {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var release = JsonSerializer.Deserialize<UpdateRelease>(json);
            return release;
        }
        catch (Exception ex)
        {
            Log.Write("检查更新：解析 Release 失败（" + ex.Message + "）");
            return null;
        }
    } }

    /// <summary>解析 Release 数组；解析不了返回空列表。</summary>
    private static List<UpdateRelease> ParseList(string json)
    { using (Watching.Common.Trace.Enter("UpdateAsset.ParseList")) {
        if (string.IsNullOrWhiteSpace(json)) return new List<UpdateRelease>();
        try
        {
            var list = JsonSerializer.Deserialize<List<UpdateRelease>>(json);
            return list ?? new List<UpdateRelease>();
        }
        catch (Exception ex)
        {
            Log.Write("检查更新：解析 Release 列表失败（" + ex.Message + "）");
            return new List<UpdateRelease>();
        }
    } }

    /// <summary>从列表里挑 tag 版本号最大的（顺序不可靠，比出来最稳）。</summary>
    private static UpdateRelease PickNewest(List<UpdateRelease> releases)
    { using (Watching.Common.Trace.Enter("UpdateAsset.PickNewest")) {
        if (releases == null || releases.Count == 0) return null;

        UpdateRelease best = null;
        foreach (var candidate in releases)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.TagName)) continue;
            if (best == null || CompareVersions(candidate.TagName, best.TagName) > 0) best = candidate;
        }
        return best;
    } }

    // ---------------- 下载 ----------------

    /// <summary>下载文件的落地路径（%AppData%\Watching\updates\&lt;资产文件名&gt;）。</summary>
    public static string DefaultDownloadPath(UpdateAsset asset)
    { using (Watching.Common.Trace.Enter("UpdateAsset.DefaultDownloadPath")) {
        var name = SanitizeFileName(asset == null ? null : asset.Name);
        if (string.IsNullOrEmpty(name)) name = "watching-update.zip";
        return Path.Combine(DownloadFolder, name);
    } }

    /// <summary>
    /// 流式下载到 <paramref name="destinationPath"/>（整块进内存的是 80KB 缓冲区，不是整个包）。
    /// 失败会删掉半截文件再抛；界面自己决定说什么话。
    /// </summary>
    public static async Task DownloadAsync(UpdateAsset asset, string destinationPath,
        IProgress<UpdateProgress> progress = null, CancellationToken ct = default(CancellationToken))
    { using (Watching.Common.Trace.Enter("UpdateAsset.DownloadAsync")) {
        if (asset == null) throw new ArgumentNullException(nameof(asset));
        if (string.IsNullOrWhiteSpace(asset.Url)) throw new InvalidOperationException("这个包没有下载地址");

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        try
        {
            using (var http = new HttpClient { Timeout = DownloadTimeout })
            using (var resp = await http
                       .GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct)
                       .ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"下载失败：HTTP {(int)resp.StatusCode}");

                // 总大小：优先响应头（gitee Release 里没有 size 字段），再退 asset.Size，都没有就 0
                long total = asset.Size;
                try
                {
                    var contentLength = resp.Content.Headers.ContentLength;
                    if (contentLength.HasValue && contentLength.Value > 0) total = contentLength.Value;
                }
                catch { }

                Report(progress, new UpdateProgress(0, total));

                using (var remote = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var file = new FileStream(destinationPath, FileMode.Create, FileAccess.Write,
                           FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();

                        int read = await Compat.ReadAsync(remote, buffer, 0, buffer.Length, ct)
                            .ConfigureAwait(false);
                        if (read <= 0) break;

                        await Compat.WriteAsync(file, buffer, 0, read, ct).ConfigureAwait(false);
                        done += read;
                        Report(progress, new UpdateProgress(done, total));
                    }

                    file.Flush();
                }
            }
        }
        catch
        {
            // 半截的 zip 留在那儿只会害人：删掉再往上抛
            try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
            throw;
        }
    } }

    private static void Report(IProgress<UpdateProgress> progress, UpdateProgress value)
    { using (Watching.Common.Trace.Enter("UpdateAsset.Report")) {
        if (progress == null) return;
        try { progress.Report(value); } catch { }
    } }

    // ---------------- 小工具 ----------------

    /// <summary>字节数 → 「12.3 MB」。</summary>
    public static string FormatSize(long bytes)
    { using (Watching.Common.Trace.Enter("UpdateAsset.FormatSize")) {
        if (bytes <= 0) return "0 B";
        const double kb = 1024.0, mb = kb * 1024.0, gb = mb * 1024.0;
        if (bytes < kb) return bytes + " B";
        if (bytes < mb) return (bytes / kb).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        if (bytes < gb) return (bytes / mb).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / gb).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    } }

    /// <summary>把资产文件名洗成合法文件名（Release 里的名字一般本来就干净，防一手）。</summary>
    public static string SanitizeFileName(string name)
    { using (Watching.Common.Trace.Enter("UpdateAsset.SanitizeFileName")) {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            bool bad = false;
            foreach (var c in invalid)
            {
                if (ch == c) { bad = true; break; }
            }
            sb.Append(bad ? '_' : ch);
        }
        return sb.ToString().Trim();
    } }

    /// <summary>打开「下载文件所在文件夹」并选中它（Windows 专用；失败只记日志）。</summary>
    public static void ShowInExplorer(string filePath)
    { using (Watching.Common.Trace.Enter("UpdateAsset.ShowInExplorer")) {
        try
        {
            if (string.IsNullOrEmpty(filePath)) return;
            if (File.Exists(filePath))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + filePath + "\"");
            else
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
        }
        catch (Exception ex)
        {
            Log.Write("打开下载文件夹失败：" + ex.Message);
        }
    } }
}

// TracePatch:done
