using System;
using System.Diagnostics;
using System.Security.Principal;

namespace Watching.Common
{
    /// <summary>
    /// 「每次打开都自动获取管理员权限」+「开机自启静默提权」。
    ///
    /// 前提：普通进程拿不到管理员权限，唯一不弹 UAC 的办法是
    /// 让「已经提权的计划任务（RunLevel=HIGHEST）」来启动程序。流程：
    ///
    ///   第一次运行（未提权、无任务）
    ///     → 弹一次 UAC 运行 --elevate-setup（仅此一次）装计划任务
    ///     → 同时**本进程继续按普通权限把窗口打开** —— 绝不让启动被提权流程挡住
    ///   之后每次运行 / 开机自启
    ///     → 任务已存在 → schtasks /Run 静默拉起提权实例 → 本进程退出
    ///   任务存在但 /Run 失败 / 任务被删除 / UAC 被拒
    ///     → 一律按普通权限继续运行
    ///
    /// 修复记录（2026-12-19）：
    ///   旧实现里 HandleSetup 依赖 schtasks 建任务并 /Run 拉起主程序，
    ///   但 /TR 的引号转义写错（多转了一层），任务命令行损坏，
    ///   导致「主进程已退出、提权实例没人拉起来」→ 双击客户端毫无反应/一闪而退。
    ///   现在 HandleSetup 无论任务成败都直接以管理员身份拉起主程序；
    ///   Ensure 只在静默链确认成功时才退出，其它情况全部回退普通权限。
    /// </summary>
    public static class SilentElevation
    {
        public const string SetupSwitch = "--elevate-setup";
        public const string ElevatedSwitch = "--elevated";

        public static bool IsAdministrator
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch { return false; }
            }
        }

        private static string TaskName(string role) => "WatchingElev-" + role;

        private static bool HasArg(string[] args, string name)
        {
            if (args == null) return false;
            foreach (var a in args)
                if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string Executable
        {
            get
            {
                try { return Process.GetCurrentProcess().MainModule.FileName; }
                catch { return System.Reflection.Assembly.GetEntryAssembly()?.Location; }
            }
        }

        /// <summary>提权子进程（UAC 提权上下文）执行：创建高权限计划任务 + 直接拉起提权主程序。</summary>
        /// <returns>是否已处理（调用方应直接退出）。</returns>
        public static bool HandleSetup(string[] args, string role)
        {
            if (!HasArg(args, SetupSwitch)) return false;

            // 其余参数原样传给被拉起的进程，并补 --elevated 防重入
            var rest = new System.Collections.Generic.List<string>();
            if (args != null)
                foreach (var a in args)
                    if (!string.Equals(a, SetupSwitch, StringComparison.OrdinalIgnoreCase)) rest.Add(a);
            rest.Add(ElevatedSwitch);

            string exe = Executable;
            string task = TaskName(role);
            try
            {
                // 1) 创建登录时最高权限计划任务（开机自启静默提权用）。
                //    /TR 里的内嵌引号用 schtasks 标准写法：整个命令行先包一层引号。
                string cmdline = Quote(exe) + " " + string.Join(" ", rest.ConvertAll(Quote));
                int rc = RunHidden("schtasks.exe",
                    "/Create /TN \"" + task + "\" /TR \"" + cmdline + "\" /SC ONLOGON /RL HIGHEST /F");
                Log.Write("[提权] 创建计划任务 rc=" + rc + "：" + task);
            }
            catch (Exception ex)
            {
                Log.Write("[提权] 创建计划任务失败（不阻塞启动）：" + ex.Message);
            }

            // 2) 无论任务成败，直接以管理员身份拉起主程序。
            //    本进程是 UAC 提权上下文，这样启动的程序继承管理员权限，必然成功。
            //    （若任务也 /Run 成功，会再拉起一个提权实例 → 撞单实例互斥体 → 自动退出，无害。）
            try
            {
                Process.Start(new ProcessStartInfo(exe, string.Join(" ", rest))
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                });
                Log.Write("[提权] 已直接拉起提权实例");
            }
            catch (Exception ex)
            {
                Log.Write("[提权] 直接拉起提权实例失败：" + ex.Message);
            }

            return true;
        }

        /// <summary>
        /// 主进程启动时调用。**保证不挡启动**：
        ///   已经是管理员 / 带 --elevated / 静默链成功 → 按对应路径走；
        ///   其余一切失败都返回 true（普通权限继续运行）。
        /// </summary>
        public static bool Ensure(string[] args, string role)
        {
            args ??= Array.Empty<string>();
            if (IsAdministrator) return true;
            if (HasArg(args, ElevatedSwitch)) return true;

            string exe = Executable;
            string task = TaskName(role);
            try
            {
                // 任务已装好：静默提权路径 —— /Run 成功才退出当前进程
                if (TaskExists(task))
                {
                    int rc = RunHidden("schtasks.exe", "/Run /TN \"" + task + "\"");
                    if (rc == 0)
                    {
                        Log.Write("[提权] 已由高权限计划任务接管，当前进程退出：" + task);
                        return false;
                    }
                    Log.Write("[提权] 计划任务运行失败 rc=" + rc + "，按普通权限继续");
                    return true;
                }

                // 首次运行：弹一次 UAC 装任务（后台进行），本进程照样把窗口打开
                try
                {
                    var psi = new ProcessStartInfo(exe, SetupSwitch)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = AppContext.BaseDirectory
                    };
                    Process.Start(psi);
                    Log.Write("[提权] 首次运行：请求安装计划任务（窗口先以普通权限打开）");
                }
                catch (Exception ex)
                {
                    Log.Write("[提权] 提权被拒绝，以普通权限运行：" + ex.Message);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("[提权] 提权流程异常，以普通权限运行：" + ex.Message);
                return true;
            }
        }

        private static bool TaskExists(string task)
        {
            try
            {
                int rc = RunHidden("schtasks.exe", "/Query /TN \"" + task + "\"");
                return rc == 0;
            }
            catch { return false; }
        }

        private static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            return s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>运行隐藏命令行进程，返回退出码（0 表示成功）。</summary>
        private static int RunHidden(string file, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo(file, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    string so = p.StandardOutput.ReadToEnd();
                    string se = p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    if (p.ExitCode != 0)
                        Log.Write("[提权] " + file + " 退出码 " + p.ExitCode + "：" + (se ?? so ?? "").Trim());
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Log.Write("[提权] 运行 " + file + " 失败：" + ex.Message);
                return -1;
            }
        }
    }
}