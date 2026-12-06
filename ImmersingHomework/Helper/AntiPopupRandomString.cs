using System.Security.Cryptography;

namespace ImmersingHomework.Helper;

/// <summary>
/// 反弹窗拦截使用的随机字符串生成器，行为对齐 ClassIslandHide 的
/// <c>Plugin.GetRandomString</c>：长度 8~31，字符从指定字符集中逐位随机取。
/// </summary>
public static class AntiPopupRandomString
{
    /// <summary>窗口标题用字符集：字母、数字与常见符号。</summary>
    public const string TitleCharset =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!@#$%^&*()_+-={}|:\"<>?[]\\;',./~`";

    /// <summary>进程名用字符集：只使用字母和数字，避免文件名中出现非法字符。</summary>
    public const string ProcessNameCharset =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>
    /// 生成 8~31 位的随机字符串。ClassIslandHide 使用 <c>GetInt(24) + 8</c>，
    /// 因此长度范围是 8 到 31（含两端）。
    /// </summary>
    public static string Create(string charset)
    {
        var length = RandomNumberGenerator.GetInt32(8, 32);
        var buffer = new char[length];

        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = charset[RandomNumberGenerator.GetInt32(charset.Length)];

        return new string(buffer);
    }
}
