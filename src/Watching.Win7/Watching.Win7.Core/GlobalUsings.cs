#if WIN7
// net48 工程关了 ImplicitUsings（.NET Framework 的 SDK 不会自动加 WPF/WinForms 那几条），
// 这里手工补齐，保证和现代版 Watching.Core 的编译环境一致 —— 共享源码在两个工程里
// 看到的隐式 using 一样，才不会出现「现代版能编、Win7 版少个 using」的怪问题。
global using System;
global using System.Collections.Generic;
global using System.Drawing;
global using System.IO;
global using System.Linq;
global using System.Net.Http;
global using System.Threading;
global using System.Threading.Tasks;
global using System.Windows.Forms;
#endif
