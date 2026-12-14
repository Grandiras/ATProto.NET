using System.Security.Cryptography;
using ATProtoNet.Crypto;

namespace ATProtoNet.Spaces;

// Establishes the secret a syncer and a repo host share for one response's MAC: the secret export of HPKE
// (RFC 9180 section 6.2) with DHKEM(P-256, HKDF-SHA256), HKDF-SHA256 and the export-only AEAD, so nothing
// is encrypted. It spells out the ECDH and HKDF steps for that one ciphersuite, as the appendix of
// proposal 0016 does, rather than depend on an HPKE library.
internal static class SpaceKem
{
    private static readonly byte[] KemId = [.. "KEM"u8, 0x00, 0x10];
    private static readonly byte[] SuiteId = [.. "HPKE"u8, 0x00, 0x10, 0x00, 0x01, 0xFF, 0xFF];

    // The syncer's half: a fresh ephemeral key, and the secret it shares with the author's #atproto_kem key.
    // Use a new one for every request, retries and pages included.
    //
    // KeyShare: The ephemeral public key as a did:key, which the request carries to the host.
    //
    // Throws FormatException: authorKemKey is not a P-256 did:key.
    public static (string KeyShare, byte[] SharedSecret) Encapsulate(string authorKemKey)
    {
        var author = ParseKey(authorKemKey);
        using var ephemeral = AtProtoCrypto.GenerateP256Key();
        var dh = ephemeral.DeriveSharedSecret(author);
        return (ephemeral.ToDidKey(), DeriveSecret(dh, ephemeral.ExportParameters(includePrivateParameters: false), author));
    }

    // The repo host's half: the same secret, from the syncer's key share and the author's private key.
    //
    // Throws FormatException: keyShare is not a P-256 did:key.
    public static byte[] Decapsulate(AtProtoKey authorKey, string keyShare)
    {
        var enc = ParseKey(keyShare);
        return DeriveSecret(authorKey.DeriveSharedSecret(enc), enc, authorKey.ExportParameters(includePrivateParameters: false));
    }

    private static ECParameters ParseKey(string didKey)
    {
        var parameters = AtProtoCrypto.ParseDidKey(didKey, out var curve);
        return curve == KeyCurve.P256 ? parameters : throw new FormatException("A KEM key must be a P-256 did:key.");
    }

    private static byte[] DeriveSecret(byte[] dh, ECParameters enc, ECParameters author)
    {
        var eaePrk = Extract(KemId, [], "eae_prk"u8, dh);
        var kemSecret = Expand(KemId, eaePrk, "shared_secret"u8, [.. Uncompressed(enc), .. Uncompressed(author)]);

        // Base mode: no pre-shared key, so its id is empty.
        byte[] context = [0x00, .. Extract(SuiteId, [], "psk_id_hash"u8, []), .. Extract(SuiteId, [], "info_hash"u8, "atproto-mac"u8)];
        var secret = Extract(SuiteId, kemSecret, "secret"u8, []);
        return Expand(SuiteId, Expand(SuiteId, secret, "exp"u8, context), "sec"u8, []);
    }

    // HPKE encodes a point uncompressed, although a did:key carries it compressed.
    private static byte[] Uncompressed(ECParameters key) => [0x04, .. key.Q.X!, .. key.Q.Y!];

    private static byte[] Extract(byte[] id, byte[] salt, ReadOnlySpan<byte> label, ReadOnlySpan<byte> ikm) =>
        HKDF.Extract(HashAlgorithmName.SHA256, [.. "HPKE-v1"u8, .. id, .. label, .. ikm], salt);

    // Every output of this ciphersuite is 32 bytes.
    private static byte[] Expand(byte[] id, byte[] prk, ReadOnlySpan<byte> label, ReadOnlySpan<byte> info) =>
        HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [0x00, 0x20, .. "HPKE-v1"u8, .. id, .. label, .. info]);
}
