using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Android.Provider;
using Path = System.IO.Path;

namespace Watching.Mobile;

/// <summary>
/// 把服务端上的文件存到公共「下载/Watching」。
///
/// 和 <see cref="AndroidSaver"/> 的区别：那个是「Bitmap → PNG」小文件，
/// 这个要下**任意大小**的文件，所以必须流式：
///   * 安卓 10+ 走 MediaStore.Downloads（scoped storage），先插一条 IsPending 记录再往它的
///     OutputStream 里流式写，写完把 IsPending 清掉 —— 中途失败/取消就把那条记录删掉，
///     不会在「下载」里留半截文件。
///   * 安卓 7~9 直接写到公共下载目录（需要在运行时申请存储权限，调用方用
///     MainActivity.EnsureStoragePermission 处理）。
/// 全程不把文件读进内存，几十 GB 的镜像也不会 OOM。
/// </summary>
public static class FileDownloader
{
    private const string LogTag = "Watching";

    /// <summary>
    /// 流式下载 <paramref name="remotePath"/> 到「下载/Watching」。
    /// 返回给用户看的位置（"下载/Watching/xxx"）；失败/取消返回 null。
    /// </summary>
    public static async Task<string> DownloadAsync(Context context, FilesApi api, string remotePath,
        Action<long, long> progress, CancellationToken ct)
    {
        if (context == null || api == null || string.IsNullOrEmpty(remotePath)) return null;

        string fileName = FileNameOf(remotePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "watching-download";
        string mime = MimeOf(fileName);

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                return await DownloadViaMediaStoreAsync(context, api, remotePath, fileName, mime, progress, ct)
                    .ConfigureAwait(false);

            return await DownloadLegacyAsync(api, remotePath, fileName, progress, ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn(LogTag, "下载文件失败: " + ex.Message);
            return null;
        }
    }

    // ---------------- 安卓 10+ ----------------

    // 这一段只在 Build.VERSION.SdkInt >= Q（安卓 10）时执行，但分析器看调用点没有平台标注，
    // 会报 CA1416；和 AndroidSaver 里同样的写法一致，这里显式压掉。
#pragma warning disable CA1416
    private static async Task<string> DownloadViaMediaStoreAsync(Context context, FilesApi api,
        string remotePath, string fileName, string mime, Action<long, long> progress, CancellationToken ct)
    {
        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(MediaStore.IMediaColumns.MimeType, mime);
        values.Put(MediaStore.IMediaColumns.RelativePath,
            Path.Combine(Android.OS.Environment.DirectoryDownloads!, AndroidSaver.FolderName));
        values.Put(MediaStore.IMediaColumns.IsPending, 1);

        var resolver = context.ContentResolver;
        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values);
        if (uri == null) return null;

        try
        {
            using (var stream = resolver.OpenOutputStream(uri))
            {
                if (stream == null)
                {
                    TryDelete(resolver, uri);
                    return null;
                }

                await api.DownloadToStreamAsync(remotePath, stream, progress, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            // 写完再把它从「待定」变成正式文件（这之前别的 App 看不到它）
            values.Clear();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, values, null, null);
        }
        catch (System.OperationCanceledException)
        {
            TryDelete(resolver, uri);
            throw;
        }
        catch
        {
            TryDelete(resolver, uri);
            throw;
        }

        string actual = QueryDisplayName(context, uri);
        return "下载/" + AndroidSaver.FolderName + "/" +
               (string.IsNullOrWhiteSpace(actual) ? fileName : actual);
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
            using var cursor = context.ContentResolver.Query(
                uri, new[] { MediaStore.IMediaColumns.DisplayName }, null, null, null);
            if (cursor == null || !cursor.MoveToFirst()) return null;

            int index = cursor.GetColumnIndex(MediaStore.IMediaColumns.DisplayName);
            return index < 0 ? null : cursor.GetString(index);
        }
        catch
        {
            return null;
        }
    }

    // ---------------- 安卓 7~9 ----------------

    private static async Task<string> DownloadLegacyAsync(FilesApi api, string remotePath, string fileName,
        Action<long, long> progress, CancellationToken ct)
    {
#pragma warning disable CS0618
        string dir = Path.Combine(
            Android.OS.Environment.GetExternalStoragePublicDirectory(
                Android.OS.Environment.DirectoryDownloads)!.AbsolutePath,
            AndroidSaver.FolderName);
#pragma warning restore CS0618

        Directory.CreateDirectory(dir);
        string full = Path.Combine(dir, fileName);

        try
        {
            using (var stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None,
                       81920, true))
            {
                await api.DownloadToStreamAsync(remotePath, stream, progress, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 半截文件别留在用户的下载目录里
            try { if (File.Exists(full)) File.Delete(full); } catch { }
            throw;
        }

        return "下载/" + AndroidSaver.FolderName + "/" + fileName;
    }

    // ---------------- 小工具 ----------------

    /// <summary>远程路径的最后一段（"D:\Media\a.mp4" → "a.mp4"）。</summary>
    public static string FileNameOf(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        int cut = path.LastIndexOfAny(new[] { '\\', '/' });
        string name = cut >= 0 ? path.Substring(cut + 1) : path;
        return string.IsNullOrWhiteSpace(name) ? "" : name;
    }

    private static string MimeOf(string fileName)
    {
        // 不用 MimeTypeMap（不同绑定版本的方法名不一样），常用类型手工列一下就够了：
        // MediaStore 只拿它决定文件在「下载」里显示成什么图标，给错了也能正常打开。
        string ext = Path.GetExtension(fileName ?? "");
        if (!string.IsNullOrEmpty(ext) && ext.StartsWith(".", StringComparison.Ordinal))
            ext = ext.Substring(1);
        ext = ext.ToLowerInvariant();

        switch (ext)
        {
            case "png": return "image/png";
            case "jpg": case "jpeg": return "image/jpeg";
            case "gif": return "image/gif";
            case "webp": return "image/webp";
            case "bmp": return "image/bmp";
            case "heic": return "image/heic";
            case "mp4": case "m4v": return "video/mp4";
            case "mkv": return "video/x-matroska";
            case "avi": return "video/x-msvideo";
            case "mov": return "video/quicktime";
            case "webm": return "video/webm";
            case "3gp": return "video/3gpp";
            case "mp3": return "audio/mpeg";
            case "wav": return "audio/wav";
            case "flac": return "audio/flac";
            case "aac": case "m4a": return "audio/mp4";
            case "ogg": return "audio/ogg";
            case "txt": case "log": return "text/plain";
            case "json": return "application/json";
            case "xml": return "text/xml";
            case "pdf": return "application/pdf";
            case "zip": return "application/zip";
            case "apk": return "application/vnd.android.package-archive";
            default: return "application/octet-stream";
        }
    }
}
