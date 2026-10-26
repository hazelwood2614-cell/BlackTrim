using System.Security.Cryptography;

namespace ReaVideoTrim;

/// <summary>File digests for evidence-bound reports.</summary>
public static class Hashing
{
    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
