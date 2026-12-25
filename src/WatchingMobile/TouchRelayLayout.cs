using System;
using Android.Content;
using Android.Views;
using Android.Widget;

namespace Watching.Mobile;

/// <summary>
/// 会把「有人碰了一下」转发出去的 FrameLayout。
///
/// 顶栏 3 秒自动隐藏要靠「任何一次触摸都重置计时」，但普通 FrameLayout 拦不到子控件
/// （画面、按钮、小圆点）的触摸事件 —— 在 DispatchTouchEvent 里统一转发最省事。
/// </summary>
public sealed class TouchRelayLayout : FrameLayout
{
    /// <summary>每次触摸（含 MOVE）都会触发一次，调用方自己节流。</summary>
    public event Action Touched;

    public TouchRelayLayout(Context context) : base(context) { }

    public override bool DispatchTouchEvent(MotionEvent e)
    {
        try { Touched?.Invoke(); } catch { }
        return base.DispatchTouchEvent(e);
    }
}
