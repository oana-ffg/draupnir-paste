using System;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Draupnir;

// A persistent, user-specific Passport key performs the private operation.
// The profile holds ciphertext, never the PIN or an unguarded decryption key.
internal static class HelloVault
{
    private static readonly CngProvider Passport = new("Microsoft Passport Key Storage Provider");
    private const string CachePolicy = "NgcCacheType";
    private const int RequireAuthentication = 1;

    private static string Name(Guid id)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new InvalidOperationException("Missing Windows account identity.");
        return $"{sid}//Draupnir.Paste/Vault/{id:N}";
    }

    private static T Step<T>(string operation, Func<T> work)
    {
        try { return work(); }
        catch (CryptographicException ex) when (ex.HResult is unchecked((int)0x80090036) or unchecked((int)0x800704C7))
        {
            throw new OperationCanceledException("Windows Hello was cancelled.", ex);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Windows Hello could not {operation} (0x{ex.HResult:X8}). {ex.Message}", ex);
        }
    }

    private static void Check(CngKey key)
    {
        byte[]? policy = key.GetProperty(CachePolicy, CngPropertyOptions.None).GetValue();
        if (policy is not { Length: 4 } || BitConverter.ToInt32(policy) != RequireAuthentication ||
            (key.KeyUsage & CngKeyUsages.Decryption) == 0 || key.KeySize < 2048)
            throw new CryptographicException("Windows Hello cannot enforce vault authentication.");
    }

    // Create a Passport key, wrap the vault key with it and prove that it unwraps again. A cancelled
    // or failed enrolment deletes the new key, so it stays retryable.
    internal static WrappedKey Enroll(byte[] secret, nint owner)
    {
        var id = Guid.NewGuid();
        var options = new CngKeyCreationParameters
        {
            Provider = Passport,
            ParentWindowHandle = owner,
            Parameters =
            {
                new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None),
                // The KeyUsage shortcut forces NCRYPT_PERSIST_FLAG, which the
                // Passport provider rejects during key creation.
                new CngProperty("Key Usage", BitConverter.GetBytes((int)CngKeyUsages.Decryption), CngPropertyOptions.None),
                new CngProperty(CachePolicy, BitConverter.GetBytes(RequireAuthentication), CngPropertyOptions.None)
            }
        };
        using var created = Step("create key", () => CngKey.Create(CngAlgorithm.Rsa, Name(id), options));
        try
        {
            Check(created);
            using var rsa = new RSACng(created);
            // The Passport provider can reject OAEP. This key is dedicated to
            // wrapping the local random 32-byte secret, never network input.
            var wrapped = Step("wrap vault", () => rsa.Encrypt(secret, RSAEncryptionPadding.Pkcs1));
            var test = Unlock(id, wrapped, owner);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(secret, test))
                    throw new CryptographicException("Windows Hello vault check failed.");
            }
            finally { CryptographicOperations.ZeroMemory(test); }
            return new WrappedKey([], [], wrapped, [], id);
        }
        catch (Exception failure)
        {
            try { created.Delete(); }
            catch (CryptographicException cleanup)
            {
                throw new AggregateException("Vault setup failed and Windows could not remove its new unused key.", failure, cleanup);
            }
            throw;
        }
    }

    // Remove the Passport key of a replaced vault.
    internal static void Delete(Guid id)
    {
        using var key = CngKey.Open(Name(id), Passport);
        key.Delete();
    }

    // Whether the vault's Passport key still exists, asked without any prompt. Throws when the
    // provider cannot answer, which is not the same as a missing key.
    internal static bool Exists(Guid id) => CngKey.Exists(Name(id), Passport, CngKeyOpenOptions.Silent);

    // NTE_BAD_KEYSET and NTE_NOT_FOUND: the key was removed, for example with the Windows Hello PIN.
    private static bool Missing(CryptographicException ex) => ex.HResult is unchecked((int)0x80090016) or unchecked((int)0x80090011);

    internal static byte[] Unlock(Guid id, byte[] ciphertext, nint owner)
    {
        if (id == Guid.Empty || ciphertext.Length != 256)
            throw new CryptographicException("Invalid Windows Hello vault profile.");
        CngKey opened;
        try { opened = CngKey.Open(Name(id), Passport); }
        catch (CryptographicException ex) when (Missing(ex))
        {
            throw new VaultKeyLostException("The Windows Hello key of the Sensitive Vault no longer exists on this computer.", ex);
        }
        using var key = opened;
        Check(key);
        if (owner != 0) key.ParentWindowHandle = owner;
        key.SetProperty(new CngProperty("Use Context",
            Encoding.Unicode.GetBytes("Unlock Draupnir Paste on this PC\0"), CngPropertyOptions.None));
        using var rsa = new RSACng(key);
        var secret = Step("decrypt vault", () => rsa.Decrypt(ciphertext, RSAEncryptionPadding.Pkcs1));
        if (secret.Length == 32) return secret;
        CryptographicOperations.ZeroMemory(secret);
        throw new CryptographicException("Invalid Windows Hello vault key.");
    }
}
