Watching  Windows 10 / 11 版（framework 依赖版）
================================================================================

【为什么只有 0.27 MB】
这个包只带程序本身，不带 .NET 运行时，所以小。

  WatchingServer-win-x64-selfcontained.zip   64.7 MB  ← 自带运行时，双击就能跑（推荐）
  WatchingServer-win-x64-framework.zip        0.27 MB ← 就是本包，需要先装 .NET 10 桌面运行时

【需要什么】
  * Windows 10 / 11（x64）
  * .NET 10 Desktop Runtime（**桌面**运行时，不是 ASP.NET 或控制台运行时）

【先自查】
双击 check-dotnet10.cmd：
  看到 "Microsoft.WindowsDesktop.App 10.x.x"  → 已装好，可以直接用
  看到 "dotnet NOT FOUND"                     → 没装 .NET，按下面装

【安装】
  https://dotnet.microsoft.com/download/dotnet/10.0
  选 "Windows Desktop Runtime" → x64 安装包，装完不用重启。

【不想装运行时？】
直接用同版本的 selfcontained 包（64.7 MB），里面已经把运行时打包好了，
拷到任何 Win10/11 x64 机器上双击就能运行。
