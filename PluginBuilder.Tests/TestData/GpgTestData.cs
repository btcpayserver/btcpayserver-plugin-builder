using System.Reflection;
using System.Text;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Security;

namespace PluginBuilder.Tests.TestData;

public static class GpgTestData
{
    public const string SamplePublicKey = """
                                          -----BEGIN PGP PUBLIC KEY BLOCK-----
                                          Comment: User ID:	Satoshi <satoshinakamoto@bitcoin.com>
                                          Comment: Valid from:	10/29/2025 4:44 PM
                                          Comment: Type:	255-bit EdDSA (secret key available)
                                          Comment: Usage:	Signing, Encryption, Certifying User IDs
                                          Comment: Fingerprint:	4C6A315E0BEF6D464BD747EFF794D1D2212EFC48


                                          mDMEaQI2aRYJKwYBBAHaRw8BAQdAMsNY2s6u2BvbaSTT9vn6Z70q0XPAg2VIOWX8
                                          4c+Ss6a0JVNhdG9zaGkgPHNhdG9zaGluYWthbW90b0BiaXRjb2luLmNvbT6IkwQT
                                          FgoAOxYhBExqMV4L721GS9dH7/eU0dIhLvxIBQJpAjZpAhsDBQsJCAcCAiICBhUK
                                          CQgLAgQWAgMBAh4HAheAAAoJEPeU0dIhLvxI+18BAJI+dCs3Nd2UDTtd+RQ8krHh
                                          TjKEof4VWoUbU4+rlqBdAP9EgvVQ3HA11ArJ3h4zUpovQ5p4M6Cdbl3YI0tEjlCK
                                          Crg4BGkCNmkSCisGAQQBl1UBBQEBB0ATdbMg0bqmoiIyevarw83/g8ufIF8p5pe4
                                          UpXek1X2GwMBCAeIeAQYFgoAIBYhBExqMV4L721GS9dH7/eU0dIhLvxIBQJpAjZp
                                          AhsMAAoJEPeU0dIhLvxIGOoA/iBfNG2AwSOgXJASgFS7ANTW+6FUCylgfLUoZMaS
                                          xkCbAP9jqn7d655GQCYqLyBBjy33m5Ue9pVMjuUbO1AWm87NAA==
                                          =mUWI
                                          -----END PGP PUBLIC KEY BLOCK-----
                                          """;

    public static (PgpKeyPair KeyPair, string PublicKey) CreateSigningKey()
    {
        var keyGenerator = new RsaKeyPairGenerator();
        keyGenerator.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        var keyPair = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, keyGenerator.GenerateKeyPair(), DateTime.UtcNow);

        const string userId = "Plugin Builder Test <signing@example.invalid>";
        var subpackets = new PgpSignatureSubpacketGenerator();
        subpackets.SetKeyFlags(false, PgpKeyFlags.CanSign);
        var signer = new PgpSignatureGenerator(PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
        signer.InitSign(PgpSignature.PositiveCertification, keyPair.PrivateKey);
        signer.SetHashedSubpackets(subpackets.Generate());
        var certification = signer.GenerateCertification(userId, keyPair.PublicKey);
        var publicKey = PgpPublicKey.AddCertification(keyPair.PublicKey, userId, certification);

        return (new PgpKeyPair(publicKey, keyPair.PrivateKey), Encoding.ASCII.GetString(Armor(publicKey.Encode)));
    }

    public static byte[] SignDetached(PgpKeyPair keyPair, byte[] data, bool armored = false)
    {
        var signer = new PgpSignatureGenerator(PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
        signer.InitSign(PgpSignature.BinaryDocument, keyPair.PrivateKey);
        signer.Update(data);
        var signature = signer.Generate();
        return armored ? Armor(signature.Encode) : signature.GetEncoded();
    }

    private static byte[] Armor(Action<Stream> encode)
    {
        using var output = new MemoryStream();
        using (var armored = new ArmoredOutputStream(output))
            encode(armored);
        return output.ToArray();
    }

    public static byte[] GetEmbeddedSignatureBytes()
    {
        using var stream = GetEmbeddedSignatureStream();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static Stream GetEmbeddedSignatureStream()
    {
        var asm = typeof(GpgTestData).Assembly;
        return asm.GetManifestResourceStream("PluginBuilder.Tests.TestData.manifest.txt.asc")
               ?? throw new InvalidOperationException("Embedded signature fixture was not found");
    }
}
