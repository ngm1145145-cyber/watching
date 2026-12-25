using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Watching.Common;

/// <summary>
/// 客户端访问记录（#13）：谁、什么设备、什么时候连的、连了多久、收发多少数据。
/// 存 %AppData%\Watching\access-log.json，最多保留 2000 条（最新的在前）。
///
/// 独立文件、不依赖服务端/UI，任何一端都能调用；写入失败一律静默（不能因为记日志影响推流）。
/// </summary>
public static class AccessLog
{
    private const int MaxEntries = 2000;
    private static readonly object Gate = new();

    public sealed class Entry
    {
        /// <summary>连接时间（本地时间，ISO 8601）。</summary>
        public string time { get; set; }

        /// <summary>客户端类型：pc / android / web / unknown。</summary>
        public string kind { get; set; }

        /// <summary>客户端上报的名字（手机型号/电脑名，可能为空）。</summary>
        public string name { get; set; }

        /// <summary>客户端版本号。</summary>
        public string version { get; set; }

        /// <summary>来源 IP。</summary>
        public string ip { get; set; }

        /// <summary>连了多久（秒）。</summary>
        public double seconds { get; set; }

        /// <summary>服务端发出去多少字节（视频+控制）。</summary>
        public long bytesOut { get; set; }

        /// <summary>客户端发上来多少字节（控制消息）。</summary>
        public long bytesIn { get; set; }

        /// <summary>结束方式：closed / error / timeout。</summary>
        public string end { get; set; }
    }

    public static string LogPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching");
            return Path.Combine(dir, "access-log.json");
        }
    }

    /// <summary>追加一条记录（最新的放最前面）。</summary>
    public static void Add(Entry entry)
    {
        if (entry == null) return;

        try
        {
            lock (Gate)
            {
                var list = LoadInternal();
                list.Insert(0, entry);

                if (list.Count > MaxEntries)
                    list.RemoveRange(MaxEntries, list.Count - MaxEntries);

                string dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(LogPath, json, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    /// <summary>读最近 N 条（默认 200）。</summary>
    public static List<Entry> Recent(int count = 200)
    {
        try
        {
            lock (Gate)
            {
                var list = LoadInternal();
                if (count > 0 && list.Count > count) return list.GetRange(0, count);
                return list;
            }
        }
        catch { return new List<Entry>(); }
    }

    /// <summary>清空记录。</summary>
    public static void Clear()
    {
        try
        {
            lock (Gate)
            {
                if (File.Exists(LogPath)) File.Delete(LogPath);
            }
        }
        catch { }
    }

    private static List<Entry> LoadInternal()
    {
        try
        {
            if (!File.Exists(LogPath)) return new List<Entry>();

            var json = File.ReadAllText(LogPath);
            var list = JsonSerializer.Deserialize<List<Entry>>(json);
            return list ?? new List<Entry>();
        }
        catch { return new List<Entry>(); }
    }

    // ---------------- 超详细访问日志（按天滚动，永不删除） ----------------

    /// <summary>详细事件文件：access-detail-yyyyMMdd.jsonl，一行一个事件，追加写不删除。</summary>
    private static string DetailPath
    {
        get
        {
            string dir = Path.GetDirectoryName(LogPath);
            return Path.Combine(dir ?? "", "access-detail-" + DateTime.Now.ToString("yyyyMMdd") + ".jsonl");
        }
    }

    /// <summary>
    /// 记一条极详细的访问/控制事件。
    /// </summary>
    /// <param name="category">control / input / files / windows / tasks / auth / record</param>
    /// <param name="action">具体动作，如 click / wheel / key / list / detail / run / kill</param>
    /// <param name="ip">来源 IP</param>
    /// <param name="detail">细节原文（坐标、按键内容、路径、句柄、PID 等）</param>
    public static void Detail(string category, string action, string ip, string detail)
    {
        try
        {
            var payload = new
            {
                time = DateTime.Now.ToString("o"),
                category = category ?? "",
                action = action ?? "",
                ip = ip ?? "",
                detail = detail ?? ""
            };
            string line = JsonSerializer.Serialize(payload);
            lock (Gate)
            {
                string p = DetailPath;
                string dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(p, line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    /// <summary>控制开关 / 点击 / 滚轮 / 键盘输入的统一记录入口。</summary>
    public static void Control(string action, string ip, string detail)
    {
        Detail("control", action, ip, detail);
    }

    // ---------------- 便捷构造 ----------------

    /// <summary>开一条记录（连接建立时调用，结束时填 seconds/bytes/end 再 Add）。</summary>
    public static Entry Start(string kind, string name, string version, string ip)
    {
        return new Entry
        {
            time = DateTime.Now.ToString("o"),
            kind = string.IsNullOrWhiteSpace(kind) ? "unknown" : kind,
            name = name ?? "",
            version = version ?? "",
            ip = ip ?? ""
        };
    }
}
