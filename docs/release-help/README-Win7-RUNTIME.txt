Watching  Windows 7 版（WatchingServerWin7.exe / WatchingClientWin7.exe）
================================================================================

【为什么只有 0.3 MB】
这个包用的是 .NET Framework，运行时是 Windows 的系统组件，不在（也不能在）
exe 里——所以包只有几百 KB。

对比一下 dist 里的其它包：
  WatchingServer-win-x64-selfcontained.zip   64.7 MB  ← 自带 .NET 10 运行时
  WatchingServer-win-x64-framework.zip        0.27 MB ← 只有程序，要装 .NET 10 桌面运行时
  WatchingWin7-Server.zip                     0.30 MB ← 只有程序，要装 .NET Framework 4.8

小不代表缺东西；能不能跑取决于机器上装没装运行时。

【Win7 需要什么】
  * Windows 7 SP1
  * .NET Framework 4.8（或更高的 4.x）

Windows 7 出厂只带 .NET 3.5；4.8 要单独装一次（很多机器打过补丁后已经有了）。

【先自查】
双击本目录里的 check-dotnet.cmd，看输出：
  Release = 528040 或更大   → 4.8 / 4.8.1，可以直接用
  Release = 533320          → 4.8.1
  Release = 461808 及以下   → 版本太旧，需要升级到 4.8

如果双击 exe 弹「需要 .NET Framework 版本 v4.0.30319」或程序一闪就退，
基本就是没装 4.8。

【安装】
  官方下载页（在线安装 / 离线安装包都在这里）：
      https://dotnet.microsoft.com/download/dotnet-framework/net48
  选 "Runtime"（不是 Developer Pack），离线包约 110 MB。
  装完重启电脑，再运行本程序。

【离线机器怎么办】
在能上网的电脑上下载离线安装包（ndp48-x86-x64-allos-*.exe），
拷到 Win7 上双击安装即可，不需要联网。

【提示】
  * 程序是 32/64 位通用的（AnyCPU），Win7 32 位也能跑
  * 如果机器装不了 4.8（比如没打 SP1），只能用 Windows 10/11 那套自包含包
