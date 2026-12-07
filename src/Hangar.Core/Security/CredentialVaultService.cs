using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Security.Credentials;

namespace Hangar.Core.Security;

/// <summary>
/// Stores and retrieves personal access tokens (GitHub / GitLab) exclusively in Windows Credential Manager
/// (CredWriteW / CredReadW / CredDeleteW) — never in plaintext files or SQLite.
/// </summary>
public sealed class CredentialVaultService
{
    public const string GitHubTargetName = "Hangar:GitHubToken";
    public const string GitLabTargetName = "Hangar:GitLabToken";

    public static string GetTargetNameForProvider(string providerOrHost)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerOrHost);
        string normalized = providerOrHost.Trim().ToLowerInvariant();
        return normalized switch
        {
            "github" or "github.com" => GitHubTargetName,
            "gitlab" or "gitlab.com" => GitLabTargetName,
            _ => $"Hangar:Token:{normalized}"
        };
    }

    public unsafe void StoreSecret(string targetName, string secret, string userName = "hangar-token")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        byte[] secretBytes = Encoding.Unicode.GetBytes(secret);
        fixed (char* pTarget = targetName)
        fixed (char* pUser = userName)
        fixed (byte* pSecret = secretBytes)
        {
            var credential = new CREDENTIALW
            {
                Type = CRED_TYPE.CRED_TYPE_GENERIC,
                TargetName = new Windows.Win32.Foundation.PWSTR(pTarget),
                UserName = new Windows.Win32.Foundation.PWSTR(pUser),
                CredentialBlobSize = (uint)secretBytes.Length,
                CredentialBlob = pSecret,
                Persist = CRED_PERSIST.CRED_PERSIST_LOCAL_MACHINE
            };

            if (!PInvoke.CredWrite(&credential, 0))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CredWriteW failed for target '{targetName}'.");
            }
        }
    }

    public unsafe string? ReadSecret(string targetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);

        CREDENTIALW* pCred = null;
        fixed (char* pTarget = targetName)
        {
            if (!PInvoke.CredRead(new Windows.Win32.Foundation.PCWSTR(pTarget), CRED_TYPE.CRED_TYPE_GENERIC, 0, &pCred) || pCred == null)
            {
                return null;
            }
        }

        try
        {
            if (pCred->CredentialBlob == null || pCred->CredentialBlobSize == 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(pCred->CredentialBlob, (int)pCred->CredentialBlobSize);
        }
        finally
        {
            PInvoke.CredFree(pCred);
        }
    }

    public unsafe bool DeleteSecret(string targetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        fixed (char* pTarget = targetName)
        {
            return PInvoke.CredDelete(new Windows.Win32.Foundation.PCWSTR(pTarget), CRED_TYPE.CRED_TYPE_GENERIC, 0);
        }
    }

    public bool HasSecret(string targetName) => !string.IsNullOrEmpty(ReadSecret(targetName));
}
