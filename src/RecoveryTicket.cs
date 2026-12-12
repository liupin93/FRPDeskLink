using System.Security.Cryptography;
using System.Text;

namespace DeskLink;

internal record RecoveryRequest(RecoveryTicket? Ticket = null, string? PreviousId = null, byte[]? Signature = null);
internal record RecoveryChallenge(string PreviousId, byte[] SealedKey);

// A separate recovery key can only be opened on the original Windows installation.
// The controller keeps the sealed copy. Clearing this PC still deletes its entire profile.
internal record RecoveryTicket(byte[] PublicKey, byte[] SealedKey)
{
    private static byte[] Entropy(string group, string owner, string previous) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"FRPDeskLink/rejoin/v1/{group}/{owner}/{previous}"));

    private static byte[] Message(string previous, string current) =>
        Encoding.ASCII.GetBytes($"FRPDeskLink/replace/v1/{previous}/{current}");

    internal static RecoveryTicket? Create(string group, string owner, string id)
    {
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] secret = key.ExportPkcs8PrivateKey();
            try
            {
                return new(key.ExportSubjectPublicKeyInfo(),
                    ProtectedData.Protect(secret, Entropy(group, owner, id), DataProtectionScope.LocalMachine));
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch (CryptographicException) { return null; }
    }

    internal static byte[]? Sign(string group, string owner, string id, RecoveryChallenge challenge)
    {
        if (challenge.PreviousId is not { Length: 64 } previous || !previous.All(Uri.IsHexDigit) ||
            challenge.SealedKey is not { Length: > 0 and <= 2048 }) return null;
        try
        {
            byte[] secret = ProtectedData.Unprotect(challenge.SealedKey, Entropy(group, owner, previous), DataProtectionScope.LocalMachine);
            try
            {
                using var key = ECDsa.Create();
                key.ImportPkcs8PrivateKey(secret, out _);
                return key.SignData(Message(previous, id), HashAlgorithmName.SHA256);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch (CryptographicException) { return null; }
    }

    internal bool IsValid()
    {
        if (PublicKey is not { Length: > 0 and <= 128 } || SealedKey is not { Length: > 0 and <= 2048 }) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(PublicKey, out int read);
            return read == PublicKey.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
        }
        catch (CryptographicException) { return false; }
    }

    internal bool Verify(string previous, string id, byte[]? signature)
    {
        if (signature is not { Length: 64 }) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(PublicKey, out _);
            return key.VerifyData(Message(previous, id), signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
    }
}
