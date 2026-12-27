using System.Text;
using Android.Runtime;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using KaMusic.Core.Auth;
using Serilog;

namespace KaMusic.Android.Services;

/// <summary>
///     基于 AndroidKeyStore 的 AES-256-GCM 会话与凭据保护器：
///     - 密文格式：<c>aks:v1:&lt;base64(iv|ciphertext|tag)&gt;</c>（12 字节 IV + 128-bit GCM Tag）；
///     - 读取不带 <c>aks:v1:</c> 前缀的存量明文时直接透传，实现 Android 存量用户零掉登平滑升级；
///     - 遇到少数厂商 ROM Keystore 硬件/驱动异常时记录 Warning 并优雅回退，避免崩溃。
/// </summary>
internal sealed class AndroidKeystoreSessionProtector : ISessionProtector
{
    private const string KeyStoreProvider = "AndroidKeyStore";
    private const string KeyAlias = "kamusic_session_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const string Prefix = "aks:v1:";
    private const int GcmIvLengthBytes = 12;
    private const int GcmTagLengthBits = 128;
    private const int GcmTagLengthBytes = GcmTagLengthBits / 8;

    private readonly Lock _keyGate = new();

    public string Protect(string json)
    {
        if (string.IsNullOrEmpty(json) || json.StartsWith(Prefix, StringComparison.Ordinal))
            return json;

        try
        {
            using var key = GetOrCreateSecretKey();
            if (key == null)
                return json;

            using var cipher = Cipher.GetInstance(Transformation);
            if (cipher == null)
                return json;

            cipher.Init(CipherMode.EncryptMode, key);
            var iv = cipher.GetIV();
            var plainBytes = Encoding.UTF8.GetBytes(json);
            var cipherBytes = cipher.DoFinal(plainBytes);
            if (iv == null || iv.Length != GcmIvLengthBytes || cipherBytes == null || cipherBytes.Length < GcmTagLengthBytes)
            {
                Log.Warning("AndroidKeyStore 加密返回异常输出长度，已回退明文保存。 ivLen={IvLen}", iv?.Length ?? -1);
                return json;
            }

            var combined = new byte[iv.Length + cipherBytes.Length];
            Buffer.BlockCopy(iv, 0, combined, 0, iv.Length);
            Buffer.BlockCopy(cipherBytes, 0, combined, iv.Length, cipherBytes.Length);
            return Prefix + Convert.ToBase64String(combined);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "AndroidKeyStore 加密失败，已优雅回退为明文持久化。");
            return json;
        }
    }

    public string Unprotect(string content)
    {
        if (string.IsNullOrEmpty(content) || !content.StartsWith(Prefix, StringComparison.Ordinal))
            return content;

        try
        {
            var combined = Convert.FromBase64String(content[Prefix.Length..]);
            if (combined.Length < GcmIvLengthBytes + GcmTagLengthBytes)
            {
                Log.Warning("AndroidKeyStore 密文长度非法，无法解密。 length={Length}", combined.Length);
                return string.Empty;
            }

            using var key = GetExistingSecretKey();
            if (key == null)
            {
                Log.Warning("AndroidKeyStore 未找到密钥 {Alias}，密文无法解密。", KeyAlias);
                return string.Empty;
            }

            var iv = new byte[GcmIvLengthBytes];
            Buffer.BlockCopy(combined, 0, iv, 0, GcmIvLengthBytes);
            var cipherAndTag = new byte[combined.Length - GcmIvLengthBytes];
            Buffer.BlockCopy(combined, GcmIvLengthBytes, cipherAndTag, 0, cipherAndTag.Length);

            using var cipher = Cipher.GetInstance(Transformation);
            if (cipher == null)
                return string.Empty;

            using var spec = new GCMParameterSpec(GcmTagLengthBits, iv);
            cipher.Init(CipherMode.DecryptMode, key, spec);
            var plainBytes = cipher.DoFinal(cipherAndTag);
            return plainBytes == null ? string.Empty : Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "AndroidKeyStore 解密失败，将按空凭据处理。");
            return string.Empty;
        }
    }

    private ISecretKey? GetExistingSecretKey()
    {
        lock (_keyGate)
        {
            using var keyStore = KeyStore.GetInstance(KeyStoreProvider);
            if (keyStore == null)
                return null;

            keyStore.Load(null);
            return TryLoadSecretKey(keyStore);
        }
    }

    private ISecretKey? GetOrCreateSecretKey()
    {
        lock (_keyGate)
        {
            using var keyStore = KeyStore.GetInstance(KeyStoreProvider);
            if (keyStore == null)
                return null;

            keyStore.Load(null);
            if (TryLoadSecretKey(keyStore) is { } existing)
                return existing;

            using var keyGenerator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreProvider);
            if (keyGenerator == null)
                return null;

            using var builder = new KeyGenParameterSpec.Builder(
                KeyAlias,
                KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
            builder.SetBlockModes(KeyProperties.BlockModeGcm);
            builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
            builder.SetKeySize(256);
            builder.SetRandomizedEncryptionRequired(true);

            using var spec = builder.Build();
            keyGenerator.Init(spec);
            return keyGenerator.GenerateKey();
        }
    }

    private static ISecretKey? TryLoadSecretKey(KeyStore keyStore)
    {
        if (!keyStore.ContainsAlias(KeyAlias))
            return null;

        // KeyStore.GetKey 返回 Java.Security.IKey 的托管包装类（IKeyInvoker），
        // 在 .NET for Android 中未实现 CLR 接口 ISecretKey，不能用 C# is/as，必须走 JavaCast。
        var rawKey = keyStore.GetKey(KeyAlias, null);
        if (rawKey == null)
            return null;

        ISecretKey? secretKey = null;
        try
        {
            secretKey = rawKey.JavaCast<ISecretKey>();
            return secretKey;
        }
        catch (InvalidCastException ex)
        {
            Log.Warning(ex, "AndroidKeyStore 别名 {Alias} 对应对象不是 SecretKey。", KeyAlias);
            return null;
        }
        finally
        {
            if (!ReferenceEquals(rawKey, secretKey))
                rawKey.Dispose();
        }
    }
}
