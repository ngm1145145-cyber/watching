using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Watching.Common;

namespace Watching.Desktop
{
    /// <summary>
    /// #新功能「历史程序」：记录**本客户端**在文件管理器里打开过的程序。
    /// 只存在客户端自己机器上（%AppData%\Watching\history-programs.json），
    /// 其它客户端看不到，服务端也不保存。
    /// 记录里同时充当「永久信任」清单：已在历史里的程序再点一次就直接运行，不再弹确认。
    /// </summary>
    public static class ProgramHistory
    {
        [Serializable]
        public sealed class Entry
        {
            [System.Text.Json.Serialization.JsonPropertyName("path")]
            public string Path { get; set; }
            [System.Text.Json.Serialization.JsonPropertyName("name")]
            public string Name { get; set; }
            [System.Text.Json.Serialization.JsonPropertyName("last")]
            public string Last { get; set; }
        }

        private sealed class Store
        {
            [System.Text.Json.Serialization.JsonPropertyName("items")]
            public List<Entry> Items { get; set; } = new List<Entry>();
        }

        private static readonly JsonSerializerOptions Opts = new JsonSerializerOptions { WriteIndented = false };

        private static string FilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching");
                try { Directory.CreateDirectory(dir); } catch { }
                return Path.Combine(dir, "history-programs.json");
            }
        }

        public static List<Entry> List()
        {
            try
            {
                string p = FilePath;
                if (!File.Exists(p)) return new List<Entry>();
                var s = JsonSerializer.Deserialize<Store>(File.ReadAllText(p), Opts);
                return s?.Items ?? new List<Entry>();
            }
            catch { return new List<Entry>(); }
        }

        /// <summary>记录一次运行（也是「永久信任」）；同名路径只保留一条，最新的排最前。</summary>
        public static void Add(string path)
        {
            try
            {
                var list = List();
                list.RemoveAll(e => e == null || string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
                list.Insert(0, new Entry
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    Last = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });
                if (list.Count > 100) list.RemoveRange(100, list.Count - 100);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(new Store { Items = list }, Opts));
                DebugMode.Write("历史程序", "记录 " + path);
            }
            catch (Exception ex) { DebugMode.Write("历史程序", "写入失败：" + ex.Message); }
        }

        /// <summary>这个路径是否已经永久信任过。</summary>
        public static bool Trusted(string path)
        {
            foreach (var e in List())
                if (e != null && string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static void Remove(string path)
        {
            try
            {
                var list = List();
                list.RemoveAll(e => e == null || string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
                File.WriteAllText(FilePath, JsonSerializer.Serialize(new Store { Items = list }, Opts));
            }
            catch { }
        }
    }
}
