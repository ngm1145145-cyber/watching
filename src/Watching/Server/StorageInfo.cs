using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Watching.Server;

/// <summary>
/// 磁盘/录屏文件夹统计（给「录屏页显示各文件夹大小和所在盘可用空间」用，#7/#18）。
/// 只做只读统计，不动任何文件。
/// </summary>
public static class StorageInfo
{
    /// <summary>一个录屏文件夹的占用情况。</summary>
    public sealed class FolderStat
    {
        public string path { get; set; }
        public long usedBytes { get; set; }     // 目录里所有文件加起来
        public long capBytes { get; set; }      // 允许占用的上限（GB → 字节）
        public long diskFreeBytes { get; set; }
        public long diskTotalBytes { get; set; }
        public bool exists { get; set; }

        /// <summary>还能录多少：min(上限剩余, 磁盘剩余)。</summary>
        public long writableBytes
        {
            get
            {
                long byCap = Math.Max(0, capBytes - usedBytes);
                return Math.Min(byCap, Math.Max(0, diskFreeBytes));
            }
        }
    }

    /// <summary>一个磁盘的占用情况。</summary>
    public sealed class DriveStat
    {
        public string name { get; set; }
        public string label { get; set; }
        public string format { get; set; }
        public long freeBytes { get; set; }
        public long totalBytes { get; set; }
        public bool ready { get; set; }
        public bool recommended { get; set; }
    }

    /// <summary>统计一个目录里所有文件的大小（递归，忽略没权限的）。</summary>
    public static long MeasureFolder(string path)
    { using (Watching.Common.Trace.Enter("StorageInfo.MeasureFolder")) {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { }
            }
        }
        catch { }

        return total;
    } }

    /// <summary>统计某个录屏文件夹（含上限与所在盘的空间）。</summary>
    public static FolderStat Describe(string path, double maxGB)
    { using (Watching.Common.Trace.Enter("StorageInfo.Describe")) {
        var stat = new FolderStat
        {
            path = path,
            capBytes = (long)(Math.Max(0.05, maxGB) * 1024 * 1024 * 1024),
            exists = Directory.Exists(path)
        };

        stat.usedBytes = MeasureFolder(path);

        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    stat.diskFreeBytes = drive.AvailableFreeSpace;
                    stat.diskTotalBytes = drive.TotalSize;
                }
            }
        }
        catch { }

        return stat;
    } }

    /// <summary>所有就绪的固定磁盘（标出「可用空间最大」的那块，供 #12 推荐）。</summary>
    public static List<DriveStat> Drives()
    { using (Watching.Common.Trace.Enter("StorageInfo.Drives")) {
        var list = new List<DriveStat>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;
                    if (!drive.IsReady) continue;

                    list.Add(new DriveStat
                    {
                        name = drive.Name,
                        label = string.IsNullOrWhiteSpace(SafeLabel(drive)) ? "" : SafeLabel(drive),
                        format = drive.DriveFormat,
                        freeBytes = drive.AvailableFreeSpace,
                        totalBytes = drive.TotalSize,
                        ready = true
                    });
                }
                catch { }
            }
        }
        catch { }

        // 推荐：剩余空间最大的那块（只做推荐，不自动选）
        long best = -1;
        DriveStat bestDrive = null;
        foreach (var drive in list)
        {
            if (drive.freeBytes > best) { best = drive.freeBytes; bestDrive = drive; }
        }
        if (bestDrive != null) bestDrive.recommended = true;

        return list;
    } }

    private static string SafeLabel(DriveInfo drive)
    { using (Watching.Common.Trace.Enter("StorageInfo.SafeLabel")) {
        try { return drive.VolumeLabel; } catch { return ""; }
    } }

    /// <summary>
    /// 容量自适应（#2/#6）：上限不超过「已占用 + 磁盘可用」，避免磁盘被别的东西占满后
    /// 还按原上限录、把系统盘写爆；磁盘再次变空时会自然放大回来。
    /// </summary>
    public static double FitCap(double configuredGB, long usedBytes, long diskFreeBytes)
    { using (Watching.Common.Trace.Enter("StorageInfo.FitCap")) {
        double configured = Math.Max(0.05, configuredGB);
        double available = usedBytes / 1024.0 / 1024.0 / 1024.0 + diskFreeBytes / 1024.0 / 1024.0 / 1024.0;

        if (available <= 0) return configured;
        return Math.Min(configured, Math.Max(0.05, Math.Floor(available * 10) / 10.0));
    } }
}

// TracePatch:done
