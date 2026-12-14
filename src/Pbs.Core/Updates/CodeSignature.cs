using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Pbs.Core.Updates;

/// <summary>Checks that a program is unchanged since it was signed with Parachute's release certificate.</summary>
public static unsafe partial class CodeSignature
{
    /// <summary>The release signing certificate; the same one is pinned in install.ps1 and ParachuteSetup.exe.</summary>
    private const string Thumbprint = "E8AE99263A32CCA1EB9C2F3AC9E9C4E895F037FD";

    private const int UntrustedRoot = unchecked((int)0x800B0109);

    public static bool IsParachute(string file)
    {
        // Windows compares the contents with the signature. The certificate is self-signed, so most computers
        // report an untrusted root; which certificate it is, is checked below. Any other result is a bad file.
        if (Verify(file) is not (0 or UntrustedRoot)) return false;
        try
        {
#pragma warning disable SYSLIB0057   // the replacement does not read certificates from signed programs
            using var signer = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            return signer.GetCertHashString() == Thumbprint;
        }
        catch (CryptographicException) { return false; }
    }

    private static int Verify(string file)
    {
        fixed (char* path = file)
        {
            var info = new FileInfoData { Size = (uint)sizeof(FileInfoData), Path = path };
            var data = new TrustData
            {
                Size = (uint)sizeof(TrustData),
                UiChoice = 2,               // WTD_UI_NONE
                UnionChoice = 1,            // WTD_CHOICE_FILE
                File = &info,
                StateAction = 0,            // WTD_STATEACTION_IGNORE
                ProviderFlags = 0x1000,     // WTD_CACHE_ONLY_URL_RETRIEVAL: no network
            };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");   // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(-1, &action, &data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoData
    {
        public uint Size;
        public char* Path;
        public nint File;
        public Guid* KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public FileInfoData* File;
        public uint StateAction;
        public nint StateData;
        public char* UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, Guid* action, TrustData* data);
}
