using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Provider;
using Android.Util;
using Path = System.IO.Path;

namespace Watching.Mobile;

// =====================================================================================
// #17 安卓端的「检查更新 + 下载」逻辑（界面见 UpdateDialog.cs）。
//
// 只查 gitee（gitcode 是镜像，升级不看它）：
//   GET https://gitee.com/api/v5/repos/ngm1145145-cyber/watching/releases/latest
//   GET .../releases?per_page=100&direction=desc      ← latest 没数据时退化用
//
// 和 Windows 版（src\Watching\Common\UpdateChecker.cs）是**两份独立实现**：
// 安卓工程不引用 Watching.Core（那是 WPF 的），共享不了；逻辑本身很短，
// 复制一份比让安卓去依赖桌面库划算得多。两边规则保持一致：
//   * 版本比较：点分数字逐段比，忽略 v 前缀和后缀；
//   * 资产匹配：文件名 WatchingMobile-*.apk；
//   * 只下载 + 提示，不静默安装。
//
// 安装：Android 10+ 走 MediaStore 拿 content:// URI 交给系统安装器；
// Android 7~9 没有 FileProvider（工程里没有 androidx），只能下到「下载/Watching」后提示路径，
// **不硬发 file:// 的 Intent**（那会 FileUriExposedException 直接崩）。
// =====================================================================================

/// <summary>Release 里的一个附件。</summary>
public sealed class ReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string Url { get; set; }

    /// <summary>gitee 现在不返回这个字段，所以基本都是 0（进度靠响应头）。</summary>
    [JsonPropertyName("size")]
    public long Size { get; set; }
}

/// <summary>一个 Release。</summary>
public sealed class ReleaseInfo
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; }

    [JsonPropertyName("body")]
    public string Body { get; set; }

    [JsonPropertyName("assets")]
    public List<ReleaseAsset> Assets { get; set; }
}

/// <summary>一次检查的结果。</summary>
public sealed class UpdateCheck
{
    public bool Ok { get; set; }
    public string Error { get; set; }
    public ReleaseInfo Release { get; set; }
    public ReleaseAsset Asset { get; set; }
    public string LocalVersion { get; set; }
    public string LatestVersion { get; set; }
    public bool HasUpdate { get; set; }

    /// <summary>有新版本但没有 apk 附件。</summary>
    public bool NoPackageForPlatform => Ok && HasUpdate && Asset == null;

    /// <summary>结果来自哪个源（gitee / github）。</summary>
    public string Source { get; set; }

    /// <summary>源的中文名。</summary>
    public string SourceLabel => Source == UpdateChecker.SourceGithub ? "GitHub" : "Gitee";
}

/// <summary>下载结果。</summary>
public sealed class ApkDownload
{
    public bool Ok { get; set; }

    /// <summary>失败原因（人话）。</summary>
    public string Error { get; set; }

    /// <summary>给用户看的位置，例如「下载/Watching/WatchingMobile-1.0.21.apk」。</summary>
    public string DisplayPath { get; set; }

    /// <summary>
    /// 可以交给系统安装器的 content:// URI（只有 Android 10+ 有）。
    /// 空表示这台系统上没法自动安装，只能提示路径。
    /// </summary>
    public string ContentUri { get; set; }
}

/// <summary>安卓端的升级检查（纯逻辑，不认识任何界面）。</summary>
public static class UpdateChecker
{
    private const string LogTag = "Watching";
    private const string ApkMime = "application/vnd.android.package-archive";

    /// <summary>gitee 仓库（和 Windows 端一致）。</summary>
    private const string RepoOwner = "ngm1145145-cyber";
    private const string RepoName = "watching";

    private const string LatestApiUrl =
        "https://gitee.com/api/v5/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";

    private const string ReleasesApiUrl =
        "https://gitee.com/api/v5/repos/" + RepoOwner + "/" + RepoName +
        "/releases?per_page=100&direction=desc";

    /// <summary>GitHub 仓库（owner 和 gitee 同名）。</summary>
    private const string GithubRepoOwner = "ngm1145145-cyber";

    private const string GithubLatestApiUrl =
        "https://api.github.com/repos/" + GithubRepoOwner + "/" + RepoName + "/releases/latest";

    private const string GithubReleasesApiUrl =
        "https://api.github.com/repos/" + GithubRepoOwner + "/" + RepoName + "/releases?per_page=100";

    /// <summary>更新源：gitee（默认）/ github / auto（两家都查，取版本号高的）。</summary>
    public const string SourceGitee = "gitee";
    public const string SourceGithub = "github";
    public const string SourceAuto = "auto";

    /// <summary>安卓的 SharedPreferences 里保存更新源的 key（和 MainActivity 的 PrefsName = "watching" 一致）。</summary>
    public const string SourcePrefKey = "updateSource";

    /// <summary>把 updateSource 规整成合法值（不合法回退 gitee）。</summary>
    public static string NormalizeSource(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return SourceGitee;
        var v = value.Trim().ToLowerInvariant();
        if (v == SourceGithub || v == SourceAuto || v == SourceGitee) return v;
        return SourceGitee;
    }

    private static string ReadSource(Context context)
    {
        try
        {
            if (context != null)
            {
                var prefs = context.GetSharedPreferences("watching", Android.Content.FileCreationMode.Private);
                return NormalizeSource(prefs.GetString(SourcePrefKey, SourceGitee));
            }
        }
        catch { }
        return SourceGitee;
    }

    /// <summary>检查更新的超时：5 秒（网络慢就当失败，不阻塞界面）。</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>下载的兜底超时。</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private static readonly HttpClient ApiHttp = CreateHttp(CheckTimeout);
    private static readonly HttpClient DownloadHttp = CreateHttp(DownloadTimeout);

    private static HttpClient CreateHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        try
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WatchingMobile-Updater/1.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }
        catch { }
        return http;
    }

    // ---------------- 本地版本 ----------------

    /// <summary>
    /// 本地版本号：直接用安装包的 versionName（来自 csproj 的 ApplicationDisplayVersion）。
    /// 这样**不用在代码里再抄一份版本号**，改 csproj 就够了。
    /// </summary>
    public static string LocalVersion(Context context)
    {
        try
        {
            if (context != null)
            {
                // GetPackageInfo(string,int) 在 API 33 上被标了过时（换成 PackageInfoFlags），
                // 但老的 int 重载在 API 24+ 全都能用，这里就是要兼容老系统。
#pragma warning disable CS0618, CA1422
                var info = context.PackageManager.GetPackageInfo(context.PackageName, 0);
#pragma warning restore CS0618, CA1422
                if (info != null && !string.IsNullOrWhiteSpace(info.VersionName)) return info.VersionName;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "读不到 App 版本号: " + ex.Message);
        }
        return "0.0.0";
    }

    // ---------------- 版本比较（规则和 Windows 端一致） ----------------

    /// <summary>点分数字逐段比较；忽略 v 前缀和数字后面的后缀。&lt;0 表示 a 更旧。</summary>
    public static int CompareVersions(string a, string b)
    {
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
    }

    /// <summary>线上版本是不是比本地新。</summary>
    public static bool IsNewer(string latest, string localVersion)
        => CompareVersions(latest, localVersion) > 0;

    /// <summary>"v1.0.21-beta" → "1.0.21"。</summary>
    public static string NormalizeVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = raw.Trim();
        if (text.Length > 0 && (text[0] == 'v' || text[0] == 'V')) text = text.Substring(1);

        var buffer = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if ((ch >= '0' && ch <= '9') || ch == '.') buffer.Append(ch);
            else break;
        }
        var trimmed = buffer.ToString().Trim('.');
        return trimmed.Length > 0 ? trimmed : text;
    }

    private static List<int> ParseVersionParts(string raw)
    {
        var parts = new List<int>(4);
        var normalized = NormalizeVersion(raw);
        if (string.IsNullOrEmpty(normalized)) return parts;

        foreach (var segment in normalized.Split('.'))
        {
            int value;
            // 每段限 9 位，防溢出后反而变 0
            if (!int.TryParse(segment, out value)) value = 0;
            if (value < 0) value = 0;
            if (value > 999999999) value = 999999999;
            parts.Add(value);
        }
        return parts;
    }

    // ---------------- 检查 ----------------

    /// <summary>查 gitee 上最新的 Release 并和本地版本比；不抛异常（失败返回 Ok=false + 人话）。</summary>
    public static async Task<UpdateCheck> CheckAsync(Context context, CancellationToken ct = default(CancellationToken))
    {
        var source = ReadSource(context);
        if (source == SourceGithub) return await CheckFromSourceAsync(context, SourceGithub, ct).ConfigureAwait(false);
        if (source == SourceAuto)
        {
            // 两家都查，取版本号高的；一家失败用另一家
            var a = await CheckFromSourceAsync(context, SourceGitee, ct).ConfigureAwait(false);
            var b = await CheckFromSourceAsync(context, SourceGithub, ct).ConfigureAwait(false);
            if (!b.Ok) return a;
            if (!a.Ok) return b;
            if (CompareVersions(b.LatestVersion, a.LatestVersion) > 0) return b;
            return a;
        }
        return await CheckFromSourceAsync(context, SourceGitee, ct).ConfigureAwait(false);
    }

    /// <summary>查某个源（gitee 或 github）的最新 Release 并和本地版本比；不抛异常。</summary>
    public static async Task<UpdateCheck> CheckFromSourceAsync(Context context, string source, CancellationToken ct = default(CancellationToken))
    {
        source = source == SourceGithub ? SourceGithub : SourceGitee;
        var result = new UpdateCheck { Ok = false, LocalVersion = LocalVersion(context), Source = source };

        try
        {
            ReleaseInfo release = null;
            string latestUrl = source == SourceGithub ? GithubLatestApiUrl : LatestApiUrl;
            string listUrl = source == SourceGithub ? GithubReleasesApiUrl : ReleasesApiUrl;
            string label = source == SourceGithub ? "GitHub" : "gitee";

            var json = await GetJsonAsync(latestUrl, ct, source).ConfigureAwait(false);
            release = ParseSingle(json);

            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                Log.Info(LogTag, "检查更新（" + label + "）：latest 没数据，改用 releases 列表");
                json = await GetJsonAsync(listUrl, ct, source).ConfigureAwait(false);
                release = PickNewest(ParseList(json));
            }

            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                Log.Info(LogTag, "检查更新：" + label + " 上没有可用的 Release");
                result.Error = "检查更新失败，稍后再试";
                return result;
            }

            result.Ok = true;
            result.Release = release;
            result.LatestVersion = NormalizeVersion(release.TagName);
            result.HasUpdate = IsNewer(release.TagName, result.LocalVersion);
            result.Asset = PickApk(release);

            Log.Info(LogTag, $"检查更新（{label}）：本地 {result.LocalVersion} / 线上 {release.TagName} / " +
                             (result.Asset == null ? "没有 apk 附件" : "匹配到 " + result.Asset.Name));
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Error = "检查更新失败，稍后再试";
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "检查更新失败: " + ex.Message);
            result.Error = "检查更新失败，稍后再试";
            return result;
        }
    }

    private static async Task<string> GetJsonAsync(string url, CancellationToken ct, string source = null)
    {
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            // GitHub API 的推荐 Accept（也认 application/json；给 GitHub 时带 vnd 头）
            if (source == SourceGithub)
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using (var resp = await ApiHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                       .ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Info(LogTag, $"检查更新：{url} 返回 {(int)resp.StatusCode}");
                    return null;
                }
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }
    }

    private static ReleaseInfo ParseSingle(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ReleaseInfo>(json); }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "解析 Release 失败: " + ex.Message);
            return null;
        }
    }

    private static List<ReleaseInfo> ParseList(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<ReleaseInfo>();
        try { return JsonSerializer.Deserialize<List<ReleaseInfo>>(json) ?? new List<ReleaseInfo>(); }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "解析 Release 列表失败: " + ex.Message);
            return new List<ReleaseInfo>();
        }
    }

    /// <summary>列表顺序不一定可靠，挑 tag 版本号最大的。</summary>
    private static ReleaseInfo PickNewest(List<ReleaseInfo> releases)
    {
        if (releases == null || releases.Count == 0) return null;

        ReleaseInfo best = null;
        foreach (var candidate in releases)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.TagName)) continue;
            if (best == null || CompareVersions(candidate.TagName, best.TagName) > 0) best = candidate;
        }
        return best;
    }

    /// <summary>安卓只认 WatchingMobile-*.apk（build-apk.ps1 / CI 的产物名）。</summary>
    public static ReleaseAsset PickApk(ReleaseInfo release)
    {
        if (release == null || release.Assets == null) return null;

        foreach (var asset in release.Assets)
        {
            if (asset == null || string.IsNullOrWhiteSpace(asset.Name)) continue;
            if (!asset.Name.StartsWith("WatchingMobile-", StringComparison.OrdinalIgnoreCase)) continue;
            if (!asset.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) continue;
            return asset;
        }

        // 兜底：任何 .apk 都行（以后改名了也不至于完全找不到）
        foreach (var asset in release.Assets)
        {
            if (asset == null || string.IsNullOrWhiteSpace(asset.Name)) continue;
            if (asset.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return asset;
        }

        return null;
    }

    // ---------------- 下载 ----------------

    /// <summary>
    /// 流式下载 APK 到公共「下载/Watching」。
    /// 失败返回 Ok=false；绝不抛（界面上只说一句人话）。
    /// </summary>
    public static async Task<ApkDownload> DownloadAsync(Context context, ReleaseAsset asset,
        Action<long, long> progress, CancellationToken ct)
    {
        var result = new ApkDownload { Ok = false };
        if (context == null || asset == null || string.IsNullOrWhiteSpace(asset.Url))
        {
            result.Error = "这个版本没有可下载的安装包";
            return result;
        }

        string fileName = SanitizeFileName(asset.Name);
        if (string.IsNullOrEmpty(fileName)) fileName = "WatchingMobile.apk";
        if (!fileName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) fileName += ".apk";

        try
        {
            using (var resp = await DownloadHttp
                       .GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct)
                       .ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    result.Error = $"下载失败（HTTP {(int)resp.StatusCode}）";
                    return result;
                }

                long total = asset.Size;
                try
                {
                    var contentLength = resp.Content.Headers.ContentLength;
                    if (contentLength.HasValue && contentLength.Value > 0) total = contentLength.Value;
                }
                catch { }

                using (var remote = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    if (Android.OS.Build.VERSION.SdkInt >= Android.OS.BuildVersionCodes.Q)
                    {
                        return await SaveViaMediaStoreAsync(context, remote, fileName, total, progress, ct)
                            .ConfigureAwait(false);
                    }

                    return await SaveToPublicDownloadsAsync(remote, fileName, total, progress, ct)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            result.Error = "下载已取消";
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "下载 APK 失败: " + ex.Message);
            result.Error = "下载失败，稍后再试";
            return result;
        }
    }

    // 这一段只在 Android 10+ 执行；分析器看调用点没有平台标注会报 CA1416，和 FileDownloader 里同样压掉
#pragma warning disable CA1416
    private static async Task<ApkDownload> SaveViaMediaStoreAsync(Context context, Stream remote,
        string fileName, long total, Action<long, long> progress, CancellationToken ct)
    {
        var result = new ApkDownload { Ok = false };

        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(MediaStore.IMediaColumns.MimeType, ApkMime);
        values.Put(MediaStore.IMediaColumns.RelativePath,
            Path.Combine(Android.OS.Environment.DirectoryDownloads, AndroidSaver.FolderName));
        values.Put(MediaStore.IMediaColumns.IsPending, 1);

        var resolver = context.ContentResolver;
        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values);
        if (uri == null)
        {
            result.Error = "系统不让写「下载」目录";
            return result;
        }

        try
        {
            using (var stream = resolver.OpenOutputStream(uri))
            {
                if (stream == null)
                {
                    TryDelete(resolver, uri);
                    result.Error = "系统不让写「下载」目录";
                    return result;
                }

                await CopyAsync(remote, stream, total, progress, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            // 写完再把它从「待定」变成正式文件（之前别的 App 看不到）
            values.Clear();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, values, null, null);
        }
        catch
        {
            TryDelete(resolver, uri);
            throw;
        }

        string actual = QueryDisplayName(context, uri);
        result.Ok = true;
        result.ContentUri = uri.ToString();
        result.DisplayPath = "下载/" + AndroidSaver.FolderName + "/" +
                             (string.IsNullOrWhiteSpace(actual) ? fileName : actual);
        return result;
    }
#pragma warning restore CA1416

    private static void TryDelete(ContentResolver resolver, Android.Net.Uri uri)
    {
        try { resolver.Delete(uri, null, null); } catch { }
    }

    private static string QueryDisplayName(Context context, Android.Net.Uri uri)
    {
        try
        {
            using (var cursor = context.ContentResolver.Query(
                       uri, new[] { MediaStore.IMediaColumns.DisplayName }, null, null, null))
            {
                if (cursor == null || !cursor.MoveToFirst()) return null;
                int index = cursor.GetColumnIndex(MediaStore.IMediaColumns.DisplayName);
                return index < 0 ? null : cursor.GetString(index);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Android 7~9：直接写公共「下载/Watching」（需要存储权限，调用方先 EnsureStoragePermission）。</summary>
    private static async Task<ApkDownload> SaveToPublicDownloadsAsync(Stream remote, string fileName,
        long total, Action<long, long> progress, CancellationToken ct)
    {
        var result = new ApkDownload { Ok = false };

#pragma warning disable CS0618
        string dir = Path.Combine(
            Android.OS.Environment.GetExternalStoragePublicDirectory(
                Android.OS.Environment.DirectoryDownloads).AbsolutePath,
            AndroidSaver.FolderName);
#pragma warning restore CS0618

        Directory.CreateDirectory(dir);
        string full = Path.Combine(dir, fileName);

        try
        {
            using (var file = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None,
                       81920, true))
            {
                await CopyAsync(remote, file, total, progress, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 半截 apk 别留着（用户点了会「解析包错误」）
            try { if (File.Exists(full)) File.Delete(full); } catch { }
            throw;
        }

        result.Ok = true;
        // 7~9 没有 FileProvider，拿不到可分享的 content:// URI → 只能提示路径
        result.ContentUri = null;
        result.DisplayPath = "下载/" + AndroidSaver.FolderName + "/" + fileName;
        return result;
    }

    private static async Task CopyAsync(Stream remote, Stream target, long total,
        Action<long, long> progress, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long done = 0;

        if (progress != null) progress(0, total);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int read = await remote.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read <= 0) break;

            await target.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            done += read;

            if (progress != null) progress(done, total);
        }
    }

    // ---------------- 安装 ----------------

    /// <summary>
    /// 触发系统安装器。只有 Android 10+（MediaStore 给了 content:// URI）才有机会成功；
    /// 失败只记日志并返回 false，界面退化成「请到下载目录手动安装」。
    /// </summary>
    public static bool TryStartInstall(Context context, string contentUri)
    {
        if (context == null || string.IsNullOrWhiteSpace(contentUri)) return false;

        try
        {
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(Android.Net.Uri.Parse(contentUri), ApkMime);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "启动安装器失败: " + ex.Message);
            return false;
        }
    }

    // ---------------- 小工具 ----------------

    /// <summary>字节数 → 「12.3 MB」。</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        const double kb = 1024.0, mb = kb * 1024.0, gb = mb * 1024.0;
        if (bytes < kb) return bytes + " B";
        if (bytes < mb) return (bytes / kb).ToString("0.0") + " KB";
        if (bytes < gb) return (bytes / mb).ToString("0.0") + " MB";
        return (bytes / gb).ToString("0.00") + " GB";
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var buffer = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            bool bad = false;
            foreach (var c in invalid)
            {
                if (ch == c) { bad = true; break; }
            }
            buffer.Append(bad ? '_' : ch);
        }
        return buffer.ToString().Trim();
    }
}
