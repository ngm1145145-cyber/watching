using System;
using System.IO;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Path = System.IO.Path;

namespace Watching.Mobile;

/// <summary>
/// 把截图/帧图存到公共「下载」目录（#25，安卓）。
/// Android 10+ 走 MediaStore（scoped storage），更老的版本走 Environment 公共目录。
///
/// 注意：这里会做 PNG 压缩 + 写盘，属于重活，调用方必须放到后台线程（Task.Run），
/// 千万别在 UI 线程上直接调 —— 1080p 一帧压 PNG 能把界面卡住半秒。
/// </summary>
public static class AndroidSaver
{
    public const string FolderName = "Watching";

    /// <summary>Android 7~9 写公共「下载」目录需要的权限名（Android 10+ 走 MediaStore，不再需要）。</summary>
    public const string StoragePermission = "android.permission.WRITE_EXTERNAL_STORAGE";

    /// <summary>
    /// 保存 PNG，返回给用户看的位置（不返回失败时的半截信息）。失败返回 null。
    /// 返回的字符串只承诺「到哪个文件夹」，因为 MediaStore 遇到重名会自动改名，
    /// 这里写死文件名就会骗人（用户按那个名字去找，文件根本不在）。
    /// </summary>
    public static string SavePng(Context context, Bitmap bitmap, string fileName)
    {
        if (context == null || bitmap == null) return null;
        if (bitmap.IsRecycled) return null;
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "watching";
        if (!fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) fileName += ".png";

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) return SaveViaMediaStore(context, bitmap, fileName);
            return SaveLegacy(bitmap, fileName);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("保存失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Android 7~9（API 24~28）写公共目录需要在运行时申请 WRITE_EXTERNAL_STORAGE；
    /// Android 10+ 不需要（也申请不到，清单里已经用 maxSdkVersion=28 限死）。
    /// </summary>
    public static bool NeedsLegacyStoragePermission(Context context)
    {
        if (context == null) return false;

        // 太低（API 23 以下，权限安装时就有）或太高（API 29+，走 MediaStore）都不用问
        if (Build.VERSION.SdkInt < BuildVersionCodes.M) return false;
        if (Build.VERSION.SdkInt > BuildVersionCodes.P) return false;

        try
        {
            return context.CheckSelfPermission(StoragePermission) != Android.Content.PM.Permission.Granted;
        }
        catch
        {
            return false;   // 判断不出来就别拦着保存，让 SavePng 自己去失败
        }
    }

    private static string SaveViaMediaStore(Context context, Bitmap bitmap, string fileName)
    {
        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(MediaStore.IMediaColumns.MimeType, "image/png");
        values.Put(MediaStore.IMediaColumns.RelativePath, Path.Combine(Android.OS.Environment.DirectoryDownloads!, FolderName));
        values.Put(MediaStore.IMediaColumns.IsPending, 1);

        var resolver = context.ContentResolver;
        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values);
        if (uri == null) return null;

        using (var stream = resolver.OpenOutputStream(uri))
        {
            if (stream == null) return null;
            bitmap.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        }

        values.Clear();
        values.Put(MediaStore.IMediaColumns.IsPending, 0);
        resolver.Update(uri, values, null, null);

        // MediaStore 会按自己的规则改名（重名加 (1) 之类），
        // 所以先查一下真正的文件名；查不到就只说文件夹，别编一个名字骗用户。
        string actual = QueryDisplayName(context, uri);
        return string.IsNullOrWhiteSpace(actual)
            ? "下载/" + FolderName
            : "下载/" + FolderName + "/" + actual;
    }

    /// <summary>查 MediaStore 里这条记录最终的文件名；查不到返回 null。</summary>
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

    private static string SaveLegacy(Bitmap bitmap, string fileName)
    {
#pragma warning disable CS0618
        string dir = Path.Combine(
            Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)!.AbsolutePath,
            FolderName);
#pragma warning restore CS0618

        Directory.CreateDirectory(dir);
        string full = Path.Combine(dir, fileName);

        using (var stream = new FileStream(full, FileMode.Create, FileAccess.Write))
        {
            bitmap.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        }

        // 这里是我们自己写文件，名字就是 fileName（重名会覆盖，不会改名）
        return "下载/" + FolderName + "/" + fileName;
    }
}
