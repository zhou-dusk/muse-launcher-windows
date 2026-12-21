using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>代理密码本地加密：DPAPI（CurrentUser），与 PendingCredentials 同一做法。</summary>
internal static class ProxySecretDpapi
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MuseLauncher.ProxySecret.v1");

    internal static void Install()
    {
        ProxySecretProtector.Protect = plain =>
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(plain);
                try { return Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch { return null; }
        };
        ProxySecretProtector.Unprotect = secret =>
        {
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(secret), Entropy, DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch { return null; }
        };
    }
}
