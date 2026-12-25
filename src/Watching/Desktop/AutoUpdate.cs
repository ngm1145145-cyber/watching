using System;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Desktop;

/// <summary>
/// #17 启动时的**后台静默**检查更新（服务端托盘 / 电脑客户端共用）。
///
/// 规矩：
///   * 启动 3 秒后才查（不跟 Main 抢网络、不阻塞界面）；
///   * 距上次检查不到 24 小时就跳过（gitee 未认证限流约 60 次/小时/IP，别做高频轮询）；
///   * 线程池里查，结果回到 UI 线程再通知订阅者；
///   * **失败完全静默**（只写日志）——没网、被墙都不该在启动时弹个错误框；
///   * 只提示，不弹窗、不下载：界面自己把「有新版本」显示成按钮文字 / 托盘气泡。
/// </summary>
public static class AutoUpdate
{
    /// <summary>自动检查的最小间隔（24 小时）。</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromHours(24);

    /// <summary>启动后等多久开始查（秒）。</summary>
    private const int StartupDelaySeconds = 3;

    private static readonly object Gate = new object();
    private static bool _scheduled;
    private static int _running;

    /// <summary>最近一次自动检查的结果（没查过 / 失败时是 null）。</summary>
    public static UpdateResult LastResult { get; private set; }

    /// <summary>自动检查完成且**网络成功**时触发（在 UI 线程上）。失败不会触发。</summary>
    public static event Action<UpdateResult> Checked;

    /// <summary>
    /// 安排一次启动检查。多次调用只有第一次生效（同一进程内）。
    /// 调用方：TrayIcon 构造函数（服务端）、MainWindow（客户端）。
    /// </summary>
    public static void ScheduleCheckOnce()
    { using (Watching.Common.Trace.Enter("AutoUpdate.ScheduleCheckOnce")) {
        lock (Gate)
        {
            if (_scheduled) return;
            _scheduled = true;
        }

        // 服务端和客户端各记各的「上次检查时间」（同一个 update.json 里的两个字段），
        // 免得同一台机器上开了服务端之后，客户端 24 小时都不自动查。
        bool isServer = UpdateChecker.IsServerProcess;

        try
        {
            var state = UpdateState.Load();
            if (!state.IsCheckDue(MinimumInterval, isServer))
            {
                Log.Write($"自动检查更新：距上次检查不到 {MinimumInterval.TotalHours} 小时，跳过");
                return;
            }

            // 先把「查过了」记下来：失败也记，免得离线时每次启动都去撞一次 API（限流）
            state.MarkCheckedNow(isServer);
        }
        catch (Exception ex)
        {
            Log.Write("自动检查更新：读写 update.json 失败（继续查）：" + ex.Message);
        }

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(StartupDelaySeconds)).ConfigureAwait(false);
            }
            catch { }

            if (Interlocked.Exchange(ref _running, 1) != 0) return;   // 已经有一次在跑了
            try
            {
                var result = await UpdateChecker.CheckAsync(CancellationToken.None).ConfigureAwait(false);
                if (result == null || !result.Ok) return;              // 网络失败：静默

                LastResult = result;
                Dispatch(() => Checked?.Invoke(result));
            }
            catch (Exception ex)
            {
                Log.Write("自动检查更新失败（忽略）：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    } }

    /// <summary>把动作扔回 WPF 的 UI 线程（Application 还没建好 / 已经退了就悄悄放弃）。</summary>
    private static void Dispatch(Action action)
    { using (Watching.Common.Trace.Enter("AutoUpdate.Dispatch")) {
        if (action == null) return;
        try
        {
            // 写全名：这个工程同时引用了 WinForms，System.Windows.Forms.Application 会撞车
            var app = System.Windows.Application.Current;
            var dispatcher = app == null ? null : app.Dispatcher;
            if (dispatcher == null) return;
            dispatcher.InvokeAsync(action);   // net48 / net10 WPF 都有这个重载
        }
        catch (Exception ex)
        {
            Log.Write("自动检查更新：回到 UI 线程失败（忽略）：" + ex.Message);
        }
    } }
}

// TracePatch:done
