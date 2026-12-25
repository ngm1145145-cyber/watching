using System;
using System.Text.Json.Serialization;

namespace Watching.Common;

/// <summary>本机 / 服务端信息。</summary>
public sealed class AppInfo
{
    [JsonPropertyName("app")] public string App { get; set; } = "Watching";
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("name")] public string MachineName { get; set; } = Environment.MachineName;
    [JsonPropertyName("user")] public string UserName { get; set; } = Environment.UserName;
    [JsonPropertyName("os")] public string OS { get; set; } = Environment.OSVersion.VersionString;
    [JsonPropertyName("screen")] public string Screen { get; set; }
    [JsonPropertyName("remote")] public bool RemoteControl { get; set; }
    [JsonPropertyName("clients")] public int Clients { get; set; }
}

/// <summary>服务端 → 客户端的文本控制消息。</summary>
public sealed class ServerMessage
{
    [JsonPropertyName("t")] public string Type { get; set; }
    [JsonPropertyName("w")] public int Width { get; set; }
    [JsonPropertyName("h")] public int Height { get; set; }
    [JsonPropertyName("sw")] public int ScreenWidth { get; set; }
    [JsonPropertyName("sh")] public int ScreenHeight { get; set; }
    [JsonPropertyName("q")] public int Quality { get; set; }
    [JsonPropertyName("fps")] public double Fps { get; set; }
    [JsonPropertyName("kbps")] public double Kbps { get; set; }
    [JsonPropertyName("ts")] public long Timestamp { get; set; }
    [JsonPropertyName("crop")] public bool Cropped { get; set; }
    [JsonPropertyName("remote")] public bool RemoteControl { get; set; }
    [JsonPropertyName("maxw")] public int MaxWidth { get; set; }
    [JsonPropertyName("capms")] public double CaptureMs { get; set; }
    [JsonPropertyName("name")] public string MachineName { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; }
    [JsonPropertyName("msg")] public string Message { get; set; }

    // ---- 远程命令（服务端确认后执行） ----
    [JsonPropertyName("id")] public string ExecId { get; set; }
    [JsonPropertyName("state")] public string ExecState { get; set; }   // pending / denied / running / done
    [JsonPropertyName("code")] public int ExitCode { get; set; }
    [JsonPropertyName("out")] public string Output { get; set; }
    [JsonPropertyName("err")] public string OutputError { get; set; }

    // ---- #31 #32 设备接入提示（Type = "device"）----
    // 全部可选：老服务端不发这些字段 → 客户端收到的是 null/0，不会误报；
    // 老客户端收到不认识的 t="device" → 直接忽略（不影响任何已有字段的语义）。
    // 字段名和安卓端 src/WatchingMobile/Net/Protocol.cs 的那一份必须逐字一致。

    /// <summary>"usbdrive"（U 盘 / 移动存储）/ "usbdevice"（USB 设备）。</summary>
    [JsonPropertyName("dev")] public string DeviceKind { get; set; }

    /// <summary>"arrived"（接入）/ "removed"（拔出）。</summary>
    [JsonPropertyName("devt")] public string DeviceAction { get; set; }

    /// <summary>设备名：USB 设备是友好名（拿不到时是 PnP 设备 ID），U 盘这里给卷标。</summary>
    [JsonPropertyName("devn")] public string DeviceName { get; set; }

    /// <summary>盘符，形如 "F:"（U 盘才有）。</summary>
    [JsonPropertyName("devl")] public string DeviceLetter { get; set; }

    /// <summary>卷标（U 盘才有，可能为空）。</summary>
    [JsonPropertyName("devv")] public string DeviceLabel { get; set; }

    /// <summary>总容量（字节，U 盘才有；null = 不知道）。</summary>
    [JsonPropertyName("devs")] public long? DeviceTotal { get; set; }

    /// <summary>可用空间（字节，U 盘才有；null = 不知道）。</summary>
    [JsonPropertyName("devf")] public long? DeviceFree { get; set; }
}

/// <summary>客户端 → 服务端的文本控制消息。</summary>
public sealed class ClientMessage
{
    [JsonPropertyName("t")] public string Type { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; }
    [JsonPropertyName("quality")] public int? Quality { get; set; }
    [JsonPropertyName("fps")] public int? Fps { get; set; }
    [JsonPropertyName("maxWidth")] public int? MaxWidth { get; set; }
    [JsonPropertyName("x0")] public double? X0 { get; set; }
    [JsonPropertyName("y0")] public double? Y0 { get; set; }
    [JsonPropertyName("x1")] public double? X1 { get; set; }
    [JsonPropertyName("y1")] public double? Y1 { get; set; }
    [JsonPropertyName("x")] public double? X { get; set; }
    [JsonPropertyName("y")] public double? Y { get; set; }
    [JsonPropertyName("button")] public string Button { get; set; }
    [JsonPropertyName("delta")] public int? Delta { get; set; }
    [JsonPropertyName("action")] public string Action { get; set; }
    [JsonPropertyName("key")] public string Key { get; set; }
    [JsonPropertyName("ctrl")] public bool? Ctrl { get; set; }
    [JsonPropertyName("alt")] public bool? Alt { get; set; }
    [JsonPropertyName("shift")] public bool? Shift { get; set; }
    [JsonPropertyName("win")] public bool? Win { get; set; }

    /// <summary>
    /// #15 屏幕键盘的按下 / 抬起标记（向后兼容，可选）：
    ///   null（老客户端不传）→ 按下 + 抬起，一次完整敲击；
    ///   false → 只按下（按住不放）；true → 只抬起。
    /// </summary>
    [JsonPropertyName("up")] public bool? Up { get; set; }

    // ---- 远程命令（服务端会弹窗确认） ----
    [JsonPropertyName("id")] public string ExecId { get; set; }
    [JsonPropertyName("cmd")] public string Command { get; set; }
    [JsonPropertyName("secs")] public int? TimeoutSeconds { get; set; }
}
