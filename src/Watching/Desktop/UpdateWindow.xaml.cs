using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Watching.Common;
// 这个工程同时引用了 WPF 和 WinForms（托盘在服务端用），所以 MessageBox / Brush 必须写全名，
// 否则 System.Windows.Forms.MessageBox 和 System.Windows.MessageBox 会撞车（跟 MainWindow 一个套路）。
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

/// <summary>
/// #17 检查更新窗口（服务端托盘「检查更新…」和电脑客户端「⭱ 更新」共用）。
///
/// 流程：打开就查（手动入口永远立即查）→ 显示本地/最新版本 + 更新说明 →
/// 有新版本就显示「下载」→ 流式下载到 %AppData%\Watching\updates →
/// 下完只提示路径 + 「打开所在文件夹」。
///
/// **故意不自动替换 exe**：Windows 上正在运行的程序没法替换自己的文件
/// （写自己会被拒），硬做就得写一个 bat 延迟替换，风险大、失败率也高，不值当。
/// </summary>
public partial class UpdateWindow : Window
{
    /// <summary>同一时刻只留一个窗口（托盘连点两次不要弹两个）。</summary>
    private static UpdateWindow _open;

    /// <summary>自动检查已经查到的结果：有就直接显示，不再多打一次 API（gitee 有 60 次/小时限流）。</summary>
    private readonly UpdateResult _known;

    private CancellationTokenSource _cts;
    private UpdateResult _result;
    private string _downloadedFile;

    public UpdateWindow(UpdateResult known = null)
    {
        InitializeComponent();
        _known = known;
        Loaded += OnLoaded;
        Closed += OnClosed;

        // 初始选中当前设置里的更新源（不引发一次检查：Checked 事件在 Loaded 之后才接）
        try
        {
            string src = UpdateChecker.NormalizeSource(AppConfig.Load().UpdateSource);
            _suppressSourceChange = true;
            foreach (System.Windows.Controls.ComboBoxItem it in SourceBox.Items)
            {
                if (string.Equals(it.Tag as string, src, StringComparison.OrdinalIgnoreCase))
                { SourceBox.SelectedItem = it; break; }
            }
            _suppressSourceChange = false;
        }
        catch { }
    }

    /// <summary>正在按配置回填下拉框时，不要触发「改源→重查」。</summary>
    private bool _suppressSourceChange;

    private void Source_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.Source_Changed")) {
        if (_suppressSourceChange) return;
        try
        {
            var item = SourceBox.SelectedItem as System.Windows.Controls.ComboBoxItem;
            string src = item == null ? null : (item.Tag as string);
            if (string.IsNullOrEmpty(src)) return;

            var cfg = AppConfig.Load();
            cfg.UpdateSource = UpdateChecker.NormalizeSource(src);
            cfg.Save();

            // 换源后立即重查
            _ = CheckAsync();
        }
        catch (Exception ex) { Log.Error("切换更新源失败", ex); }
    } }

    /// <summary>
    /// 打开窗口（<paramref name="owner"/> 可以是 null：服务端托盘没有主窗口）。
    /// 已经开着的话只把它叫到前面来；<paramref name="known"/> 非空时顺便把新结果刷进去。
    /// </summary>
    public static void ShowWindow(Window owner = null, UpdateResult known = null)
    { using (Watching.Common.Trace.Enter("UpdateWindow.ShowWindow")) {
        try
        {
            if (_open != null)
            {
                if (known != null) _open.ApplyResult(known);
                _open.Activate();
                return;
            }

            var win = new UpdateWindow(known);
            if (owner != null)
            {
                win.Owner = owner;
                win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_open, win)) _open = null;
            };

            _open = win;
            win.Show();
            win.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("打开检查更新窗口失败", ex);
        }
    } }

    // ---------------- 生命周期 ----------------

    private async void OnLoaded(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.OnLoaded")) {
        if (_known != null)
        {
            ApplyResult(_known);
            return;
        }

        await CheckAsync();
    } }

    private void OnClosed(object sender, EventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.OnClosed")) {
        // 关窗口就别在后台继续下了
        try { _cts?.Cancel(); } catch { }
    } }

    // ---------------- 检查 ----------------

    private async Task CheckAsync()
    { using (Watching.Common.Trace.Enter("UpdateWindow.CheckAsync")) {
        TitleText.Text = "正在检查更新…";
        VersionText.Text = $"本地版本 {UpdateChecker.LocalVersion}　·　当前平台 {UpdateChecker.PlatformName}";
        string srcNow = "gitee";
        try { srcNow = UpdateChecker.NormalizeSource(AppConfig.Load().UpdateSource); } catch { }
        SetStatus(srcNow == "github" ? "正在查询 GitHub 上的最新版本…"
                 : srcNow == "auto" ? "正在查询 Gitee / GitHub 上的最新版本…"
                 : "正在查询 gitee 上的最新版本…", null);
        DownloadButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        NotesBox.Visibility = Visibility.Collapsed;
        AssetText.Visibility = Visibility.Collapsed;

        try
        {
            var result = await UpdateChecker.CheckAsync();
            ApplyResult(result);
        }
        catch (Exception ex)
        {
            // CheckAsync 本身不抛，这里是最后一道保险
            Log.Error("检查更新失败", ex);
            SetStatus("检查更新失败，稍后再试", false);
        }
        finally
        {
            TitleText.Text = "检查更新";
        }
    } }

    /// <summary>把结果铺到界面上（所有按钮的可见性都在这里定）。</summary>
    private void ApplyResult(UpdateResult result)
    { using (Watching.Common.Trace.Enter("UpdateWindow.ApplyResult")) {
        _result = result;

        if (result == null)
        {
            SetStatus("检查更新失败，稍后再试", false);
            return;
        }

        TitleText.Text = "检查更新";
        VersionText.Text = result.Ok && result.HasUpdate
            ? $"本地版本 {result.LocalVersion}　·　最新版本 {result.LatestVersion}　·　{UpdateChecker.PlatformName}"
            : $"本地版本 {result.LocalVersion}　·　当前平台 {UpdateChecker.PlatformName}";

        DownloadButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        AssetText.Visibility = Visibility.Collapsed;
        HintText.Visibility = Visibility.Collapsed;
        NotesBox.Visibility = Visibility.Collapsed;

        // 1) 网络 / 解析失败：只说一句人话，不弹堆栈
        if (!result.Ok)
        {
            SetStatus(result.Error ?? "检查更新失败，稍后再试", false);
            return;
        }

        // 2) 更新说明（有就显示）
        ShowNotes(result.Release);

        // 3) 已经是最新
        if (!result.HasUpdate)
        {
            SetStatus($"已是最新版本（{result.LocalVersion}），不用更新。", true);
            return;
        }

        // 4) 有新版本，但这个 Release 里没有当前平台的包
        if (result.Asset == null)
        {
            SetStatus($"线上最新是 {result.LatestVersion}，但这个版本没有提供当前平台的包（{UpdateChecker.PlatformName}）。\n" +
                      "可以去 " + (string.IsNullOrEmpty(result.SourceLabel) ? "gitee" : result.SourceLabel) + " 的 Release 页面手动下载。", false);
            return;
        }

        // 5) 有新版本，而且能下
        SetStatus($"发现新版本 {result.LatestVersion}（当前 {result.LocalVersion}）", true);
        AssetText.Text = "更新包：" + result.Asset.Describe();
        AssetText.Visibility = Visibility.Visible;
        DownloadButton.Content = "下载 " + result.LatestVersion;
        DownloadButton.Visibility = Visibility.Visible;
        DownloadButton.IsEnabled = true;
        HintText.Visibility = Visibility.Visible;

        Bar.Visibility = Visibility.Collapsed;
        ProgressText.Visibility = Visibility.Collapsed;
    } }

    private void ShowNotes(UpdateRelease release)
    { using (Watching.Common.Trace.Enter("UpdateWindow.ShowNotes")) {
        var body = release == null ? null : release.Body;
        if (string.IsNullOrWhiteSpace(body))
        {
            NotesBox.Visibility = Visibility.Collapsed;
            return;
        }

        NotesText.Text = body.Replace("\r\n", "\n").Trim();
        NotesBox.Visibility = Visibility.Visible;
    } }

    private void SetStatus(string text, bool? goodOrBad)
    { using (Watching.Common.Trace.Enter("UpdateWindow.SetStatus")) {
        StatusText.Text = text ?? "";
        try
        {
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource(
                goodOrBad == null ? "Fg" : (goodOrBad.Value ? "Ok" : "Danger"));
        }
        catch
        {
            // 主题字典万一没合并进来也别崩，默认前景色就够看
        }
    } }

    // ---------------- 下载 ----------------

    private async void Download_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.Download_Click")) {
        var asset = _result == null ? null : _result.Asset;
        if (asset == null || _cts != null) return;

        var cts = new CancellationTokenSource();
        _cts = cts;

        DownloadButton.IsEnabled = false;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        Bar.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        Bar.Value = 0;
        ProgressText.Visibility = Visibility.Visible;
        ProgressText.Text = "正在连接…";
        SetStatus("正在下载 " + (asset.Name ?? "更新包") + "…", null);

        string dest = UpdateChecker.DefaultDownloadPath(asset);

        // Progress<T> 会自动把回调扔回 UI 线程（WPF 的 SynchronizationContext）
        var progress = new Progress<UpdateProgress>(value =>
        {
            if (value == null) return;
            ProgressText.Text = value.Describe();
            if (value.HasTotal)
            {
                Bar.IsIndeterminate = false;
                Bar.Value = value.Percent;
            }
            else
            {
                Bar.IsIndeterminate = true;
            }
        });

        try
        {
            await UpdateChecker.DownloadAsync(asset, dest, progress, cts.Token);

            _downloadedFile = dest;
            Bar.IsIndeterminate = false;
            Bar.Value = 100;

            long size = 0;
            try { size = new FileInfo(dest).Length; } catch { }
            ProgressText.Text = "下载完成（" + UpdateChecker.FormatSize(size) + "）";
            SetStatus("已下载到：" + dest, true);
            DownloadButton.Visibility = Visibility.Collapsed;
            OpenFolderButton.Visibility = Visibility.Visible;
            HintText.Visibility = Visibility.Visible;

            var answer = MessageBox.Show(this,
                "已下载到：\n" + dest + "\n\n是否打开所在文件夹？",
                "更新已下载", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes) UpdateChecker.ShowInExplorer(dest);
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消";
            SetStatus("下载已取消", false);
        }
        catch (Exception ex)
        {
            Log.Error("下载更新包失败", ex);
            ProgressText.Text = "下载失败";
            SetStatus("下载失败，稍后再试", false);
        }
        finally
        {
            try { cts.Dispose(); } catch { }
            if (ReferenceEquals(_cts, cts)) _cts = null;
            DownloadButton.IsEnabled = true;
        }
    } }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.OpenFolder_Click")) {
        UpdateChecker.ShowInExplorer(_downloadedFile);
    } }

    private void Close_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("UpdateWindow.Close_Click")) {
        try { Close(); } catch { }
    } }
}

// TracePatch:done
