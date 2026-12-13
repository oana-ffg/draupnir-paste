using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Security.Credentials.UI;

namespace Draupnir;

internal sealed record Preferences
{
    public bool Paused { get; init; }
    public bool PauseFullscreen { get; init; } = true;
    public string[] Denylist { get; init; } = [];
    public string Shortcut { get; init; } = "Alt+Win+V";
    public string Device { get; init; } = "Windows";
    public string Blobs { get; init; } = Path.Combine(Profile.Root, "images");
    public string? Archive { get; init; }
    public bool Updates { get; init; }
    public string? SyncConfig { get; init; }
    public string? EnrollmentDigest { get; init; }
    public string? DeviceId { get; init; }
    public bool SyncEnabled { get; init; }
}

internal sealed record Profile(byte[] Key, byte[] PublicKey, WrappedKey Vault, Preferences Settings)
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Draupnir", "Data");
    private static readonly string FileName = Path.Combine(Root, "profile.dat");
    private static readonly string Database = Path.Combine(Root, "history.sqlite");

    public static async Task<Profile> LoadAsync()
    {
        Directory.CreateDirectory(Root);
        Profile profile;
        if (File.Exists(FileName))
        {
            byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(FileName), null, DataProtectionScope.CurrentUser);
            try { profile = JsonSerializer.Deserialize<Profile>(data) ?? throw new InvalidDataException("Profile is damaged."); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        else
        {
            if (Directory.GetFileSystemEntries(Root).Length > 0)
                throw new InvalidOperationException("Local data exists but the key file is missing. Restore your profile before starting.");
            profile = await CreateAsync();
        }
        await Core.CallAsync(new { op = "open", db = Database, blobs = profile.Settings.Blobs, archive = profile.Settings.Archive,
            key = profile.Key, device = profile.Settings.Device, publicKey = profile.PublicKey });
        return profile;
    }

    // Only first-run enrollment needs the WinRT Windows Hello availability probe.
    private static async Task<Profile> CreateAsync()
    {
        var pair = await Core.CallAsync(new { op = "keypair" });
        byte[] secret = pair.GetProperty("privateKey").GetBytesFromBase64();
        try
        {
            Profile SaveNew(WrappedKey vault)
            {
                var fresh = new Profile(RandomNumberGenerator.GetBytes(32),
                    pair.GetProperty("publicKey").GetBytesFromBase64(), vault, new());
                fresh.Save(false);
                return fresh;
            }
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            return availability switch
            {
                UserConsentVerifierAvailability.Available =>
                    await Task.Run(() => HelloVault.Enroll(secret, SaveNew)),
                UserConsentVerifierAvailability.DisabledByPolicy or
                UserConsentVerifierAvailability.DeviceNotPresent or
                UserConsentVerifierAvailability.NotConfiguredForUser =>
                    Dialogs.Confirm("Windows Hello isn't available. Use your Windows account password for the local vault instead? Select No to cancel setup.")
                        ? SaveNew(WrappedKey.Create(secret))
                        : throw new OperationCanceledException(),
                _ => throw new InvalidOperationException($"Windows Hello is unavailable ({availability}).")
            };
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public void Save(bool replace = true)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(FileName + ".new", encrypted);
            File.Move(FileName + ".new", FileName, replace);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

// Preserve existing password profiles. Failure to unlock a Hello profile never falls back to a password.
// Even possession of this user's DPAPI context is insufficient to recover the sealed-box secret.
internal sealed record WrappedKey(byte[] Salt, byte[] Nonce, byte[] Ciphertext, byte[] Tag, Guid? HelloId = null)
{
    public static WrappedKey Create(byte[] secret)
    {
        var key = new WrappedKey(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(12), new byte[32], new byte[16]);
        using var cipher = key.Authenticate(0, "Set up Sensitive Vault. Enter your Windows sign-in password. A password reset can make existing vault entries inaccessible.");
        cipher.Encrypt(key.Nonce, secret, key.Ciphertext, key.Tag);
        return key;
    }

    public byte[] Unlock(nint owner)
    {
        if (HelloId is Guid id) return HelloVault.Unlock(id, Ciphertext, owner);
        using var cipher = Authenticate(owner, "Unlock Sensitive Vault with your Windows sign-in password.");
        byte[] secret = new byte[32];
        cipher.Decrypt(Nonce, Ciphertext, Tag, secret);
        return secret;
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

    private unsafe AesGcm Authenticate(nint owner, string message)
    {
        using var current = WindowsIdentity.GetCurrent();
        var account = current.Name.Split('\\', 2);
        if (account.Length != 2) throw new InvalidOperationException("A Windows account with a password is required.");
        var info = new CredUi { Size = Marshal.SizeOf<CredUi>(), Owner = owner, Message = message, Caption = "Draupnir Paste" };
        var user = new StringBuilder(current.Name, 514);
        Span<char> password = stackalloc char[257];
        Span<byte> key = stackalloc byte[32];
        password.Clear();
        try
        {
            fixed (char* ptr = password)
            {
                // ALWAYS_SHOW_UI | DO_NOT_PERSIST | GENERIC_CREDENTIALS | KEEP_USERNAME
                int error = CredUIPromptForCredentialsW(ref info, "Draupnir.Paste", 0, 0, user, user.Capacity,
                    ptr, password.Length, 0, 0x80 | 0x2 | 0x40000 | 0x100000);
                if (error == 1223) throw new OperationCanceledException();
                if (error != 0) throw new Win32Exception(error);
                int count = password.IndexOf('\0');
                if (count <= 0 || !current.Name.Equals(user.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Enter the current user's Windows password.");
                if (!LogonUserW(account[1], account[0], ptr, 2, 0, out var token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (token)
                using (var verified = new WindowsIdentity(token.DangerousGetHandle()))
                    if (verified.User == null || verified.User != current.User) throw new UnauthorizedAccessException();
                Rfc2898DeriveBytes.Pbkdf2(MemoryMarshal.AsBytes(password[..count]), Salt, key, 600_000, HashAlgorithmName.SHA256);
            }
            return new AesGcm(key, 16);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password));
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
