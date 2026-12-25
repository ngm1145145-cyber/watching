using System;
using System.Windows;
using System.Windows.Controls;
using Watching.Common;

namespace Watching.Common
{
    /// <summary>
    /// #12 点击日志：一个窗口挂一次，就能记录该窗口里所有按钮/勾选框/单选框的点击。
    /// 服务端设置窗口有 80 多个控件，逐个加埋点既容易漏又会污染业务代码，
    /// 所以在窗口级用路由事件统一记录。
    ///
    /// 记录内容示例：
    ///   [点击] 设置/SaveButton（保存）
    ///   [点击] 设置/RecMp4Check（同时录成 MP4），现在=True
    ///
    /// 只在 DebugMode.Enabled（--debug）时写，正常运行零开销。
    /// </summary>
    internal static class ClickLog
    {
        /// <summary>给一个窗口挂上点击记录（重复调用安全）。</summary>
        public static void Attach(Window window, string windowName)
        { using (Watching.Common.Trace.Enter("ClickLog.Attach")) {
            if (window == null) return;

            // ButtonBase 覆盖 Button / CheckBox / RadioButton / ToggleButton
            window.AddHandler(
                System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
                new RoutedEventHandler((sender, e) => Record(windowName, sender)),
                handledEventsToo: true);
        } }

        private static void Record(string windowName, object sender)
        { using (Watching.Common.Trace.Enter("ClickLog.Record")) {
            try
            {
                if (!DebugMode.Enabled) return;

                string name = sender is FrameworkElement fe && !string.IsNullOrEmpty(fe.Name)
                    ? fe.Name
                    : sender?.GetType().Name ?? "?";

                string text = "";
                string extra = "";

                if (sender is System.Windows.Controls.CheckBox chk)
                {
                    text = chk.Content?.ToString() ?? "";
                    extra = "，现在=" + chk.IsChecked;
                }
                else if (sender is System.Windows.Controls.RadioButton rb)
                {
                    text = rb.Content?.ToString() ?? "";
                }
                else if (sender is ContentControl cc)
                {
                    text = cc.Content?.ToString() ?? "";
                }

                DebugMode.Write("点击", windowName + "/" + name +
                    (string.IsNullOrEmpty(text) ? "" : "（" + Trim(text, 40) + "）") + extra);
            }
            catch { }
        } }

        private static string Trim(string s, int max)
        { using (Watching.Common.Trace.Enter("ClickLog.Trim")) {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        } }
    }
}

// TracePatch:done
