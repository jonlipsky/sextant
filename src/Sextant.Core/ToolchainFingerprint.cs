using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sextant.Core.Platform;

namespace Sextant.Core;

/// <summary>The v1 snapshot identity includes the full OS description, including any kernel/build version.</summary>
public static class ToolchainFingerprint
{
    public static string Current { get; } = ToolchainRuntime.Current.Fingerprint();
}

/// <summary>Runtime inputs captured by a worker, plus the OS family for cross-host comparisons.</summary>
public sealed record ToolchainRuntime(string OsFamily, string OsDescription, string OsArchitecture, string FrameworkDescription)
{
    public static ToolchainRuntime Current { get; } = new(
        PlatformOperatingSystems.Detect().ToName(), RuntimeInformation.OSDescription,
        RuntimeInformation.OSArchitecture.ToString(), RuntimeInformation.FrameworkDescription);

    /// <summary>Reconstruct the existing snapshot fingerprint. The OS family is not a new identity input.</summary>
    public string Fingerprint()
    {
        var canonical = string.Join(
            ';',
            "v=1",
            $"os={OsDescription}",
            $"arch={OsArchitecture}",
            $"framework={FrameworkDescription}");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}
