using System.ComponentModel;
using System.Runtime.InteropServices;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Credentials;

/// <summary>Windows Credential Manager (CRED_TYPE_GENERIC) via advapi32 P/Invoke. Secrets are stored as UTF-16.</summary>
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE.</summary>
    private const int MaxBlobBytes = 5 * 512;

    public (string User, string Secret)? Read(string target)
    {
        ValidateTarget(target);
        if (!CredRead(target, CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound) return null;
            throw new Win32Exception(err);
        }

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            var secret = cred.CredentialBlobSize == 0
                ? ""
                : Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
            return (cred.UserName ?? "", secret ?? "");
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public void Write(string target, string user, string secret)
    {
        ValidateTarget(target);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(secret);

        var blob = System.Text.Encoding.Unicode.GetBytes(secret);
        if (blob.Length > MaxBlobBytes)
            throw new ArgumentException($"Secret too long for Credential Manager (max {MaxBlobBytes / 2} characters).");

        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new CREDENTIAL
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = user,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blob.Length == 0 ? IntPtr.Zero : handle.AddrOfPinnedObject(),
                Persist = CredPersistLocalMachine,
            };
            if (!CredWrite(ref cred, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            handle.Free();
            Array.Clear(blob);
        }
    }

    public void Delete(string target)
    {
        ValidateTarget(target);
        if (!CredDelete(target, CredTypeGeneric, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ErrorNotFound)
                throw new Win32Exception(err);
        }
    }

    private static void ValidateTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException("Credential target must not be empty.", nameof(target));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);
}
