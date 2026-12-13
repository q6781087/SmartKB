using System.Security.Cryptography;
using System.Text;

namespace SmartKB.Abstractions.Auth;

/// <summary>
/// 密钥常量时间比对。先哈希到定长再比较，避免长度差异泄露；
/// 不使用字符串相等（会短路、暴露前缀匹配长度）。
///
/// 纯函数、无状态，因此不引入接口与 DI —— 它的唯一职责就是"密文比对"，
/// 调用方直接引用即可，测试也无需构造容器。
/// </summary>
public static class GatewaySecretComparer
{
    /// <summary>supplied 与 configured 是否相同。任一为空返回 false。</summary>
    public static bool Matches(string? supplied, string? configured)
    {
        if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(configured)) return false;

        var a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
