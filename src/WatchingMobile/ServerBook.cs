using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Android.Content;

namespace Watching.Mobile;

/// <summary>一条收藏的服务端记录（存在 SharedPreferences 里的 JSON 字符串，不引第三方库）。</summary>
public sealed class SavedServer
{
    public string name { get; set; }
    public string host { get; set; }
    public int port { get; set; }
    public string pwd { get; set; }

    /// <summary>最后一次连接时间（ISO8601），列表按它倒序。</summary>
    public string last { get; set; }

    public string Key => (host ?? "").Trim().ToLowerInvariant() + ":" + port;

    public string Describe()
    {
        var who = string.IsNullOrWhiteSpace(name) ? "未命名" : name;
        return who + " · " + host + ":" + port;
    }
}

/// <summary>
/// 多服务端收藏：最多 12 条，按最近连接时间倒序。
/// 存储用 SharedPreferences 里的一个 JSON 字符串（键 <c>servers</c>），
/// 和 PLAN 里说的 servers.json 等价，但不引第三方库、也不用额外文件权限。
/// </summary>
public sealed class ServerBook
{
    private const string Key = "servers";
    private const int MaxEntries = 12;

    private readonly ISharedPreferences _prefs;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public ServerBook(ISharedPreferences prefs)
    {
        _prefs = prefs;
    }

    public List<SavedServer> Load()
    {
        try
        {
            var json = _prefs.GetString(Key, null);
            if (string.IsNullOrWhiteSpace(json)) return new List<SavedServer>();

            var list = JsonSerializer.Deserialize<List<SavedServer>>(json, JsonOpts) ?? new List<SavedServer>();
            return list
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.host))
                .OrderByDescending(s => s.last ?? "")
                .Take(MaxEntries)
                .ToList();
        }
        catch
        {
            // 存坏了就当没有，别让登录页因为一条脏数据打不开
            return new List<SavedServer>();
        }
    }

    private void Save(List<SavedServer> list)
    {
        try
        {
            var json = JsonSerializer.Serialize(list, JsonOpts);
            _prefs.Edit().PutString(Key, json).Apply();
        }
        catch { }
    }

    /// <summary>连接成功后记住这台机器（同 host:port 就更新名字/密码/时间）。</summary>
    public List<SavedServer> Remember(string name, string host, int port, string password)
    {
        host = (host ?? "").Trim();
        if (host.Length == 0) return Load();

        var list = Load();
        var item = list.FirstOrDefault(s =>
            string.Equals(s.host, host, StringComparison.OrdinalIgnoreCase) && s.port == port);

        if (item == null)
        {
            item = new SavedServer { host = host, port = port };
            list.Add(item);
        }

        item.name = string.IsNullOrWhiteSpace(name) ? item.name : name;
        item.pwd = password ?? "";
        item.last = DateTime.UtcNow.ToString("o");

        list = list.OrderByDescending(s => s.last ?? "").Take(MaxEntries).ToList();
        Save(list);
        return list;
    }

    public List<SavedServer> Remove(SavedServer server)
    {
        var list = Load();
        list.RemoveAll(s => string.Equals(s.Key, server.Key, StringComparison.OrdinalIgnoreCase));
        Save(list);
        return list;
    }
}
