using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Panz.Cli.License;

/// <summary>
/// 设备标识：Windows <c>MachineGuid</c> 的加盐哈希（不是明文）。盐固定写在代码里，
/// 发出去的是哈希；服务端只存它的哈希、不回显。见 <c>server/docs/API.md</c> §9。
/// </summary>
internal static class DeviceIdentity
{
    private const string Salt = "panz-device-v1|";
    private const string MachineGuidKey = @"SOFTWARE\Microsoft\Cryptography";
    private const string MachineGuidValue = "MachineGuid";

    /// <summary>由 MachineGuid 算设备标识（64 位小写十六进制）。</summary>
    public static string Compute(string machineGuid)
    {
        var normalized = machineGuid.Trim();
        if (normalized.Length == 0) throw new ArgumentException("MachineGuid 为空");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Salt + normalized.ToLowerInvariant()));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>读本机 MachineGuid 并算设备标识。读不到返回错误说明（不猜、不退回机器名）。</summary>
    public static (string? DeviceId, string? Error) Current()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(MachineGuidKey);
            var guid = key?.GetValue(MachineGuidValue) as string;
            if (string.IsNullOrWhiteSpace(guid))
                return (null, @"读取 MachineGuid 失败：注册表 HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid 为空");
            return (Compute(guid), null);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return (null, "读取 MachineGuid 失败：" + ex.Message);
        }
    }
}
