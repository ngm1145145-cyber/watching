using System;
using System.Diagnostics;
using System.Text;

namespace Watching.Common
{
    /// <summary>
    /// #12 函数级日志：方法进出都记一行（含耗时），只在 --debug 下生效。
    ///
    /// 用法（一行，包住整个方法体）：
    ///   using var _ = Trace.Enter("ScreenRecorder.Submit", "jpeg=" + (jpeg == null ? 0 : jpeg.Length));
    ///
    /// 输出：
    ///   [→] ScreenRecorder.Submit  jpeg=45821
    ///   [←] ScreenRecorder.Submit  0.4ms
    ///
    /// 注意：**不要在每秒几十次的热点循环里用**（比如每帧编码、每 20ms 音频块），
    /// 会把 debug.log 刷爆；那些地方只记"每秒一次"的统计。
    /// </summary>
    public static class Trace
    {
        public static IDisposable Enter(string what)
        {
            if (!DebugMode.Enabled) return null;
            return new Scope(what, null);
        }

        public static IDisposable Enter(string what, string args)
        {
            if (!DebugMode.Enabled) return null;
            return new Scope(what, args);
        }

        /// <summary>只记一个点（进出都记太啰嗦的地方用这个）。</summary>
        public static void Point(string what)
        {
            if (!DebugMode.Enabled) return;
            DebugMode.Write("·", what);
        }

        /// <summary>记变量值（用户要求"记录变量"）。</summary>
        public static void Value(string name, object value)
        {
            if (!DebugMode.Enabled) return;
            DebugMode.Write("变量", name + " = " + (value == null ? "null" : value.ToString()));
        }

        private sealed class Scope : IDisposable
        {
            private readonly string _what;
            private readonly long _start;
            private bool _done;

            public Scope(string what, string args)
            {
                _what = what;
                _start = Stopwatch.GetTimestamp();
                DebugMode.Write("→", string.IsNullOrEmpty(args) ? what : what + "  " + args);
            }

            public void Dispose()
            {
                if (_done) return;
                _done = true;
                double ms = (Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency;
                DebugMode.Write("←", _what + "  " + ms.ToString("0.0") + "ms");
            }
        }
    }
}
