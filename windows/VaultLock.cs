using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using Windows.Security.Credentials.UI;

namespace Draupnir;

// Wraps and unwraps the vault private key with Windows Hello or, where Hello is not set up, with
// the Windows sign-in password. Failure to unlock a Hello key never falls back to a password.
// Even possession of this user's DPAPI context is insufficient to recover the vault key.
internal static class VaultLock
{
    [DllImport("user32")]
    private static extern bool IsWindowVisible(nint window);

    // Check again on the prompt thread. The owner can close or hide while
    // Windows checks Hello availability or while the prompt is queued.
    private static nint Owner(nint handle) => VaultAccess.PromptOwner(handle, IsWindowVisible);

    private delegate void PasswordUse(ReadOnlySpan<char> password);

    // Wrap a new vault private key. Enrolment authenticates the user.
    internal static async Task<WrappedKey> WrapAsync(byte[] secret, Window? owner, System.Threading.CancellationToken token)
    {
        nint handle = Dialogs.Handle(owner);
        var availability = await UserConsentVerifier.CheckAvailabilityAsync();
        token.ThrowIfCancellationRequested();
        switch (availability)
        {
            case UserConsentVerifierAvailability.Available:
                return await Modal.PromptAsync(() => HelloVault.Enroll(secret, Owner(handle)));
            case UserConsentVerifierAvailability.DisabledByPolicy or UserConsentVerifierAvailability.DeviceNotPresent or
                UserConsentVerifierAvailability.NotConfiguredForUser:
                if (!Dialogs.Confirm(owner, "Windows Hello isn't set up. Protect the Sensitive Vault with your Windows sign-in password instead?"))
                    throw new OperationCanceledException();
                token.ThrowIfCancellationRequested();
                return await Modal.PromptAsync(() => WrapWithPassword(secret, handle));
            default:
                throw new InvalidOperationException($"Windows Hello is unavailable ({availability}).");
        }
    }

    internal static Task<VaultKey> UnlockAsync(WrappedKey wrapped, Window? owner, System.Threading.CancellationToken token)
    {
        nint handle = Dialogs.Handle(owner);
        return VaultAccess.UnlockAsync(async () => VaultKey.Take(await Modal.PromptAsync(() => Unlock(wrapped, Owner(handle)))),
            reason => ReferenceEquals(App.Keys?.Vault, wrapped) ? App.VaultLostAsync(reason) : Task.CompletedTask, token);
    }

    // Confirm the person at the keyboard is the signed-in user before a sync credential, a storage
    // folder or agents' archive access changes: with the vault's own authentication when it is set
    // up, else with the Windows password.
    internal static async Task VerifyUserAsync(WrappedKey? vault, Window? owner, System.Threading.CancellationToken token)
    {
        if (vault != null)
        {
            using var key = await UnlockAsync(vault, owner, token);
            return;
        }
        nint handle = Dialogs.Handle(owner);
        await Modal.PromptAsync(() =>
        {
            Prompt(handle, "Confirm it's you. Enter your Windows sign-in password.", null);
            return true;
        });
    }

    private static byte[] Unlock(WrappedKey wrapped, nint owner)
    {
        if (wrapped.HelloId is Guid id) return HelloVault.Unlock(id, wrapped.Ciphertext, owner);
        using var cipher = PasswordCipher(wrapped.Salt, owner, "Unlock the Sensitive Vault with your Windows sign-in password.");
        byte[] secret = GC.AllocateArray<byte>(32, pinned: true);
        try { cipher.Decrypt(wrapped.Nonce, wrapped.Ciphertext, wrapped.Tag, secret); }
        catch (AuthenticationTagMismatchException ex)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new VaultKeyLostException("Your current sign-in password cannot open the saved vault key.", ex);
        }
        catch { CryptographicOperations.ZeroMemory(secret); throw; }
        return secret;
    }

    private static WrappedKey WrapWithPassword(byte[] secret, nint owner)
    {
        var wrapped = new WrappedKey(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(12), new byte[32], new byte[16]);
        using var cipher = PasswordCipher(wrapped.Salt, owner,
            "Set up the Sensitive Vault. Enter your Windows sign-in password. A password reset makes existing vault entries unreadable.");
        cipher.Encrypt(wrapped.Nonce, secret, wrapped.Ciphertext, wrapped.Tag);
        return wrapped;
    }

    private static AesGcm PasswordCipher(byte[] salt, nint owner, string message)
    {
        byte[] key = GC.AllocateArray<byte>(32, pinned: true);
        try
        {
            Prompt(owner, message, password =>
                Rfc2898DeriveBytes.Pbkdf2(MemoryMarshal.AsBytes(password), salt, key, 600_000, HashAlgorithmName.SHA256));
            return new AesGcm(key, 16);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CredUi
    {
        public int Size;
        public nint Owner;
        public string Message, Caption;
        public nint Banner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int CredUIPromptForCredentialsW(ref CredUi info, string target, nint reserved, int error,
        StringBuilder username, int nameLength, char* password, int length, nint save, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe bool LogonUserW(string user, string domain, char* password, int logonType, int provider,
        out SafeAccessTokenHandle token);

    // Ask for the current user's Windows password, verify it with LogonUser and hand it to use.
    private static unsafe void Prompt(nint owner, string message, PasswordUse? use)
    {
        using var current = WindowsIdentity.GetCurrent();
        var account = current.Name.Split('\\', 2);
        if (account.Length != 2) throw new InvalidOperationException("A Windows account with a password is required.");
        var info = new CredUi { Size = Marshal.SizeOf<CredUi>(), Owner = Owner(owner), Message = message, Caption = "Draupnir Paste" };
        var user = new StringBuilder(current.Name, 514);
        Span<char> password = stackalloc char[257];
        password.Clear();
        try
        {
            fixed (char* pointer = password)
            {
                // ALWAYS_SHOW_UI | DO_NOT_PERSIST | GENERIC_CREDENTIALS | KEEP_USERNAME
                int error = CredUIPromptForCredentialsW(ref info, "Draupnir.Paste", 0, 0, user, user.Capacity,
                    pointer, password.Length, 0, 0x80 | 0x2 | 0x40000 | 0x100000);
                if (error == 1223) throw new OperationCanceledException();
                if (error != 0) throw new Win32Exception(error);
                int count = password.IndexOf('\0');
                if (count <= 0 || !current.Name.Equals(user.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Enter the current user's Windows password.");
                // LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT
                if (!LogonUserW(account[1], account[0], pointer, 2, 0, out var token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (token)
                using (var verified = new WindowsIdentity(token.DangerousGetHandle()))
                    if (verified.User == null || verified.User != current.User) throw new UnauthorizedAccessException();
                use?.Invoke(password[..count]);
            }
        }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password)); }
    }
}
