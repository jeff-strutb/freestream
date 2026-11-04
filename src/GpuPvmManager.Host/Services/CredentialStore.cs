using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GpuPvmManager.Host.Interop;

namespace GpuPvmManager.Host.Services;

public sealed record CredentialPromptResult(GuestCredential Credential, bool Remember);

/// <summary>
/// Guest administrator credentials for PowerShell Direct: the native Windows credential prompt, optional
/// storage in Windows Credential Manager as GpuPvmManager:&lt;VMId&gt;, and DPAPI protection for handing
/// credentials to a script. Scripts never prompt.
/// </summary>
public sealed class CredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GpuPvmManager");

    public static string TargetFor(Guid vmId) => $"GpuPvmManager:{vmId}";

    /// <summary>Shows CredUIPromptForWindowsCredentials. Returns null if the user cancels.</summary>
    public CredentialPromptResult? Prompt(IntPtr ownerHwnd, string caption, string message, string? userName = null)
    {
        var info = new NativeCredentials.CREDUI_INFO
        {
            cbSize = Marshal.SizeOf<NativeCredentials.CREDUI_INFO>(),
            hwndParent = ownerHwnd,
            pszCaptionText = caption,
            pszMessageText = message,
        };

        IntPtr inBuf = IntPtr.Zero;
        var inSize = 0;
        if (!string.IsNullOrEmpty(userName))
        {
            NativeCredentials.CredPackAuthenticationBuffer(0, userName, "", IntPtr.Zero, ref inSize);
            inBuf = Marshal.AllocCoTaskMem(inSize);
            if (!NativeCredentials.CredPackAuthenticationBuffer(0, userName, "", inBuf, ref inSize))
            {
                Marshal.FreeCoTaskMem(inBuf);
                inBuf = IntPtr.Zero;
                inSize = 0;
            }
        }

        try
        {
            uint package = 0;
            var save = false;
            var rc = NativeCredentials.CredUIPromptForWindowsCredentials(ref info, 0, ref package, inBuf, (uint)inSize,
                out var outBuf, out var outSize, ref save,
                NativeCredentials.CreduiwinGeneric | NativeCredentials.CreduiwinCheckbox);
            if (rc == NativeCredentials.ErrorCancelled) return null;
            if (rc != 0) throw new Win32Exception(rc);

            try
            {
                int u = 256, d = 256, p = 256;
                var user = new StringBuilder(u);
                var domain = new StringBuilder(d);
                var pass = new StringBuilder(p);
                if (!NativeCredentials.CredUnPackAuthenticationBuffer(0, outBuf, outSize, user, ref u, domain, ref d, pass, ref p))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var name = domain.Length > 0 ? $"{domain}\\{user}" : user.ToString();
                var result = new CredentialPromptResult(new GuestCredential(name, pass.ToString()), save);
                pass.Clear();
                return result;
            }
            finally
            {
                if (outBuf != IntPtr.Zero)
                {
                    // Zero the packed buffer before freeing: it contains the password.
                    unsafe { new Span<byte>((void*)outBuf, (int)outSize).Clear(); }
                    NativeCredentials.CoTaskMemFree(outBuf);
                }
            }
        }
        finally
        {
            if (inBuf != IntPtr.Zero) Marshal.FreeCoTaskMem(inBuf);
        }
    }

    public void Remember(Guid vmId, GuestCredential credential)
    {
        var blob = Encoding.Unicode.GetBytes(credential.Password);
        var ptr = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, ptr, blob.Length);
            var cred = new NativeCredentials.CREDENTIAL
            {
                Type = NativeCredentials.CredTypeGeneric,
                TargetName = TargetFor(vmId),
                UserName = credential.UserName,
                CredentialBlob = ptr,
                CredentialBlobSize = blob.Length,
                Persist = NativeCredentials.CredPersistLocalMachine,
                Comment = "GPU-P VM Manager guest administrator (PowerShell Direct)",
            };
            if (!NativeCredentials.CredWrite(ref cred, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            unsafe { new Span<byte>((void*)ptr, blob.Length).Clear(); }
            Marshal.FreeHGlobal(ptr);
            Array.Clear(blob);
        }
    }

    public GuestCredential? Recall(Guid vmId)
    {
        if (!NativeCredentials.CredRead(TargetFor(vmId), NativeCredentials.CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == NativeCredentials.ErrorNotFound) return null;
            throw new Win32Exception(err);
        }
        try
        {
            var cred = Marshal.PtrToStructure<NativeCredentials.CREDENTIAL>(ptr);
            var password = cred.CredentialBlobSize > 0
                ? Marshal.PtrToStringUni(cred.CredentialBlob, cred.CredentialBlobSize / 2)
                : "";
            return new GuestCredential(cred.UserName, password);
        }
        finally
        {
            NativeCredentials.CredFree(ptr);
        }
    }

    public void Forget(Guid vmId) => NativeCredentials.CredDelete(TargetFor(vmId), NativeCredentials.CredTypeGeneric, 0);

    /// <summary>DPAPI (CurrentUser) protected JSON { userName, password }, base64; decrypted only inside the script.</summary>
    public string ProtectForScript(GuestCredential credential) =>
        ProtectStringForScript(JsonSerializer.Serialize(new { userName = credential.UserName, password = credential.Password }));

    public string ProtectStringForScript(string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    /// <summary>Used by tests to prove the script side's decryption matches.</summary>
    internal static string UnprotectForTest(string base64) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(base64), Entropy, DataProtectionScope.CurrentUser));
}
