using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace StrongholdLauncher.Core.Security;

public static class ManifestSigner
{
    public static (string PublicKeyBase64, string PrivateKeyBase64) GenerateKeyPair()
    {
        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();
        var pub = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
        var priv = ((Ed25519PrivateKeyParameters)pair.Private).GetEncoded();
        return (Convert.ToBase64String(pub), Convert.ToBase64String(priv));
    }

    public static string SignUtf8(string content, string privateKeyBase64)
    {
        var privBytes = Convert.FromBase64String(privateKeyBase64.Trim());
        var priv = new Ed25519PrivateKeyParameters(privBytes, 0);
        var signer = new Ed25519Signer();
        signer.Init(true, priv);
        var data = Encoding.UTF8.GetBytes(content);
        signer.BlockUpdate(data, 0, data.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    public static bool VerifyUtf8(string content, string signatureBase64, string publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(content) ||
            string.IsNullOrWhiteSpace(signatureBase64) ||
            string.IsNullOrWhiteSpace(publicKeyBase64))
            return false;

        try
        {
            var pubBytes = Convert.FromBase64String(publicKeyBase64.Trim());
            var sigBytes = Convert.FromBase64String(signatureBase64.Trim());
            if (pubBytes.Length != 32 || sigBytes.Length != 64)
                return false;

            var pub = new Ed25519PublicKeyParameters(pubBytes, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(false, pub);
            var data = Encoding.UTF8.GetBytes(content);
            verifier.BlockUpdate(data, 0, data.Length);
            return verifier.VerifySignature(sigBytes);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }
}
