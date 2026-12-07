using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LivePhotoBox.Services;

/// <summary>
/// Zero-dependency Windows Credential Manager wrapper (advapi32.dll) for storing user secrets
/// such as optional GitHub API tokens encrypted by the OS instead of plaintext JSON settings.
/// </summary>
public static class WindowsCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string targetName, uint type, uint reservedFlag, out nint credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CredFree(nint cred);

    public static bool TryReadSecret(string targetName, out string? secret)
    {
        secret = null;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(targetName))
            return false;

        nint credPtr = nint.Zero;
        try
        {
            if (!CredReadW(targetName, CredTypeGeneric, 0, out credPtr) || credPtr == nint.Zero)
                return false;

            CREDENTIAL cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            if (cred.CredentialBlob == nint.Zero || cred.CredentialBlobSize == 0)
            {
                secret = string.Empty;
                return true;
            }

            byte[] blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
            secret = Encoding.Unicode.GetString(blob);
            Array.Clear(blob, 0, blob.Length);
            return true;
        }
        catch
        {
            secret = null;
            return false;
        }
        finally
        {
            if (credPtr != nint.Zero)
                CredFree(credPtr);
        }
    }

    public static bool TryWriteSecret(string targetName, string secret, string userName = "LivePhotoBox")
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(targetName))
            return false;

        byte[] blob = Encoding.Unicode.GetBytes(secret ?? string.Empty);
        nint blobPtr = nint.Zero;
        try
        {
            if (blob.Length > 0)
            {
                blobPtr = Marshal.AllocHGlobal(blob.Length);
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }

            var cred = new CREDENTIAL
            {
                Type = CredTypeGeneric,
                TargetName = targetName,
                UserName = userName,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine
            };

            return CredWriteW(ref cred, 0);
        }
        catch
        {
            return false;
        }
        finally
        {
            Array.Clear(blob, 0, blob.Length);
            if (blobPtr != nint.Zero)
            {
                // Best-effort zero unmanaged copy before freeing
                for (int i = 0; i < blob.Length; i++)
                    Marshal.WriteByte(blobPtr, i, 0);
                Marshal.FreeHGlobal(blobPtr);
            }
        }
    }

    public static bool TryDeleteSecret(string targetName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(targetName))
            return false;

        try
        {
            if (CredDeleteW(targetName, CredTypeGeneric, 0))
                return true;

            return Marshal.GetLastWin32Error() == ErrorNotFound;
        }
        catch
        {
            return false;
        }
    }
}
