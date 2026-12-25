using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Watching.Desktop;

/// <summary>
/// ListView 滚动位置的小工具（#16）：任务管理器 / 窗口管理器每 2 秒刷新一次，
/// 刷新时必须把用户的滚动位置放回去，所以这里统一「找 ScrollViewer / 读偏移 / 写偏移」。
///
/// FileBrowserWindow 里有一份私有实现（那个窗口是先写的，不动它）；
/// 这两个新窗口共用这一份，免得同样的 40 行代码抄三遍。
/// </summary>
internal static class ListScrollHelper
{
    /// <summary>在可视树里找 ListView 内部那个 ScrollViewer（找不到返回 null）。</summary>
    public static ScrollViewer Find(DependencyObject root)
    { using (Watching.Common.Trace.Enter("ListScrollHelper.Find")) {
        if (root == null) return null;

        int count;
        try { count = VisualTreeHelper.GetChildrenCount(root); }
        catch { return null; }

        for (int i = 0; i < count; i++)
        {
            DependencyObject child;
            try { child = VisualTreeHelper.GetChild(root, i); } catch { continue; }
            if (child == null) continue;

            if (child is ScrollViewer viewer) return viewer;

            var nested = Find(child);
            if (nested != null) return nested;
        }

        return null;
    } }

    /// <summary>当前纵向偏移（拿不到返回 0）。</summary>
    public static double Offset(DependencyObject list)
    { using (Watching.Common.Trace.Enter("ListScrollHelper.Offset")) {
        try
        {
            var viewer = Find(list);
            return viewer == null ? 0 : viewer.VerticalOffset;
        }
        catch { return 0; }
    } }

    /// <summary>设置纵向偏移（布局还没做完时先忽略，下一次 BeginInvoke 会再试一次）。</summary>
    public static void SetOffset(DependencyObject list, double offset)
    { using (Watching.Common.Trace.Enter("ListScrollHelper.SetOffset")) {
        if (offset < 0) offset = 0;
        try
        {
            var viewer = Find(list);
            if (viewer != null) viewer.ScrollToVerticalOffset(offset);
        }
        catch { }
    } }
}

// TracePatch:done
