using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.WinTrust;

namespace Hangar.Core.Security;

/// <summary>
/// Inspects extracted .exe and .dll binaries via native Win32 WinVerifyTrust
/// and WTHelperProvDataFromStateData / WTHelperGetProvSignerFromChain / CertGetNameStringW
/// to surface Authenticode signature status and publisher identity.
/// </summary>
public sealed partial class AuthenticodeInspector
{
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    private const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    private const int CertERevoked = unchecked((int)0x800B010C);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperProvDataFromStateData(nint hStateData);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperGetProvSignerFromChain(nint pProvData, uint idxSigner, int fCounterSigner, uint idxCounterSigner);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperGetProvCertFromChain(nint pSgnr, uint idxCert);

    public unsafe BinaryInspectionResult InspectFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new BinaryInspectionResult(AuthenticodeStatus.NotApplicable, null, null, "File not found.");
        }

        string fullPath = Path.GetFullPath(filePath);
        int verifyResult;
        string? publisher = null;
        string? thumbprint = null;

        fixed (char* pFilePath = fullPath)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = new PCWSTR(pFilePath),
                hFile = HANDLE.Null,
                pgKnownSubject = null
            };

            var trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                fdwRevocationChecks = WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
                dwProvFlags = WINTRUST_DATA_PROVIDER_FLAGS.WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            trustData.Anonymous.pFile = &fileInfo;

            Guid actionId = ActionGenericVerifyV2;
            verifyResult = PInvoke.WinVerifyTrust(HWND.Null, ref actionId, &trustData);

            try
            {
                if (!trustData.hWVTStateData.IsNull)
                {
                    (publisher, thumbprint) = ReadSignerFromStateData(trustData.hWVTStateData);
                }
            }
            finally
            {
                // Always close state handle to prevent crypto handle leaks.
                trustData.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
                _ = PInvoke.WinVerifyTrust(HWND.Null, ref actionId, &trustData);
            }
        }

        return verifyResult switch
        {
            0 => new BinaryInspectionResult(
                AuthenticodeStatus.Trusted,
                publisher,
                thumbprint,
                publisher is not null ? $"Trusted Authenticode signature by {publisher}." : "Trusted Authenticode signature."),

            TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown => new BinaryInspectionResult(
                AuthenticodeStatus.Unsigned,
                null,
                null,
                "Binary is not Authenticode signed."),

            CertERevoked => new BinaryInspectionResult(
                AuthenticodeStatus.Revoked,
                publisher,
                thumbprint,
                $"Signing certificate has been REVOKED (0x{verifyResult:X8})."),

            _ => new BinaryInspectionResult(
                AuthenticodeStatus.Untrusted,
                publisher,
                thumbprint,
                $"Authenticode signature is untrusted or invalid (WinVerifyTrust=0x{verifyResult:X8}).")
        };
    }

    private static unsafe (string? Publisher, string? Thumbprint) ReadSignerFromStateData(HANDLE stateData)
    {
        try
        {
            nint provData = WTHelperProvDataFromStateData((nint)stateData.Value);
            if (provData == nint.Zero)
            {
                return (null, null);
            }

            nint signer = WTHelperGetProvSignerFromChain(provData, 0, 0, 0);
            if (signer == nint.Zero)
            {
                return (null, null);
            }

            CRYPT_PROVIDER_CERT* provCert = (CRYPT_PROVIDER_CERT*)WTHelperGetProvCertFromChain(signer, 0);
            if (provCert == null || provCert->pCert == null)
            {
                return (null, null);
            }

            string? publisher = null;
            char[] nameBuf = new char[256];
            fixed (char* pName = nameBuf)
            {
                uint chars = PInvoke.CertGetNameString(
                    provCert->pCert,
                    PInvoke.CERT_NAME_SIMPLE_DISPLAY_TYPE,
                    0,
                    null,
                    new PWSTR(pName),
                    (uint)nameBuf.Length);
                if (chars > 1)
                {
                    publisher = new string(nameBuf, 0, (int)(chars - 1));
                }
            }

            string? thumbprint = null;
            try
            {
                var certInfo = provCert->pCert;
                if (certInfo->pbCertEncoded != null && certInfo->cbCertEncoded > 0)
                {
                    var rawBytes = new ReadOnlySpan<byte>(certInfo->pbCertEncoded, (int)certInfo->cbCertEncoded);
                    using var cert = X509CertificateLoader.LoadCertificate(rawBytes);
                    thumbprint = cert.Thumbprint;
                    if (string.IsNullOrWhiteSpace(publisher))
                    {
                        publisher = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
                    }
                }
            }
            catch
            {
                // Keep publisher extracted via CertGetNameStringW
            }

            return (publisher, thumbprint);
        }
        catch
        {
            return (null, null);
        }
    }

    public BinaryInspectionResult InspectDirectory(string extractedDirectory)
    {
        if (string.IsNullOrWhiteSpace(extractedDirectory) || !Directory.Exists(extractedDirectory))
        {
            return new BinaryInspectionResult(AuthenticodeStatus.NotApplicable, null, null, "Directory not found.");
        }

        var binaries = EnumerateBinariesSafely(extractedDirectory)
            .OrderBy(p => Path.GetExtension(p).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(p => p.Length)
            .Take(12)
            .ToList();

        if (binaries.Count == 0)
        {
            return new BinaryInspectionResult(AuthenticodeStatus.NotApplicable, null, null, "No .exe or .dll binaries found.");
        }

        BinaryInspectionResult? firstTrusted = null;
        BinaryInspectionResult? firstUnsigned = null;

        foreach (string binary in binaries)
        {
            var result = InspectFile(binary);
            if (result.Status is AuthenticodeStatus.Revoked or AuthenticodeStatus.Untrusted)
            {
                return result;
            }

            if (result.Status == AuthenticodeStatus.Trusted && firstTrusted is null)
            {
                firstTrusted = result;
            }
            else if (result.Status == AuthenticodeStatus.Unsigned && firstUnsigned is null)
            {
                firstUnsigned = result;
            }
        }

        return firstTrusted ?? firstUnsigned ?? new BinaryInspectionResult(AuthenticodeStatus.NotApplicable, null, null, "No inspectable binaries.");
    }

    private static IEnumerable<string> EnumerateBinariesSafely(string rootDir)
    {
        var queue = new Queue<string>();
        queue.Enqueue(rootDir);

        while (queue.Count > 0)
        {
            string dir = queue.Dequeue();
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (ReparsePointManager.IsReparsePoint(entry))
                {
                    continue;
                }

                if (ReparsePointManager.IsDirectory(entry))
                {
                    queue.Enqueue(entry);
                }
                else
                {
                    string ext = Path.GetExtension(entry);
                    if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return entry;
                    }
                }
            }
        }
    }
}
