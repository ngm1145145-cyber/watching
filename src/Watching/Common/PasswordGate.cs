using System;
using System.Security.Cryptography;

namespace Watching.Common;

/// <summary>
/// 设置窗口的密码门禁。
///
/// 规则（按需求）：
///  * 从未设置过密码 —— 可以直接进入设置（首次进入时引导设置密码）。
///  * 已经设置过密码 —— 必须输入正确密码才能进入设置。
/// </summary>
public static class PasswordGate
{
    private const int Iterations = 600_000;   // #安全：60 万次 PBKDF2-SHA256，暴力破解成本极高

    public static bool HasPassword => AppConfig.Load().HasPassword;

    public static void SetPassword(string password)
    { using (Watching.Common.Trace.Enter("PasswordGate.SetPassword")) {
        var cfg = AppConfig.Load();
        if (string.IsNullOrEmpty(password))
        {
            cfg.PasswordHash = null;
            cfg.PasswordSalt = null;
        }
        else
        {
            var salt = Compat.RandomBytes(16);
            cfg.PasswordSalt = Convert.ToBase64String(salt);
            cfg.PasswordHash = Convert.ToBase64String(Hash(password, salt));
        }
        cfg.Save();
    } }

    public static bool Verify(string password)
    { using (Watching.Common.Trace.Enter("PasswordGate.Verify")) {
        var cfg = AppConfig.Load();
        if (!cfg.HasPassword) return true;
        try
        {
            var salt = Convert.FromBase64String(cfg.PasswordSalt);
            var expected = Convert.FromBase64String(cfg.PasswordHash);
            var actual = Hash(password ?? string.Empty, salt);
            return Compat.FixedTimeEquals(expected, actual);
        }
        catch
        {
            return false;
        }
    } }

    private static byte[] Hash(string password, byte[] salt) { using (Watching.Common.Trace.Enter("PasswordGate.Hash")) { return Compat.Pbkdf2(password, salt, Iterations, 32); } }
}

// TracePatch:done
