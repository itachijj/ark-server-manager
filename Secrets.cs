using System.Security.Cryptography;
using System.Text;

namespace ArkManager;

/// <summary>Windows DPAPI with CurrentUser scope; secrets are separate from settings.</summary>
public sealed class SecretStore(string directory)
{
    public string FileFor(string profileId) => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileId))) + ".dpapi");
    public void Save(string profileId, string password)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI requiere Windows.");
        if (string.IsNullOrEmpty(password)) { Delete(profileId); return; }
        var plain = Encoding.UTF8.GetBytes(password);
        try
        {
            var encrypted = ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(profileId), DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(directory);
            var path = FileFor(profileId);
            File.WriteAllBytes(path + ".tmp", encrypted); File.Move(path + ".tmp", path, true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public string Read(string profileId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI requiere Windows.");
        if (!File.Exists(FileFor(profileId))) return "";
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(FileFor(profileId)), Encoding.UTF8.GetBytes(profileId), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Delete(string profileId) { File.Delete(FileFor(profileId)); File.Delete(FileFor(profileId) + ".tmp"); }
}
