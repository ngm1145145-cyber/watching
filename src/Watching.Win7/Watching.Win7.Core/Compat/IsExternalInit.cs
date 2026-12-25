#if WIN7
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// net48 没有 <c>IsExternalInit</c>：C# 9 的 <c>init;</c> 访问器编译时需要它才能生成 modreq。
    /// 只是个标记类型，没有任何实现。
    /// </summary>
    public static class IsExternalInit { }
}
#endif
