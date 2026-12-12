using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DeskLink;

// The fixed-length ASCII ZIP comment signs the version, the worker and the exact
// original ZIP (including its two zero comment-length bytes). No extra ZIP entry.
internal sealed class ReleaseProof
{
    internal const int Size = 241;
    internal byte[] Receipt { get; }
    internal Version Version { get; }
    internal string ClientHash { get; }
    private readonly string archiveHash;

    private ReleaseProof(byte[] data)
    {
        if (data.Length != Size || data.Any(b => b > 127)) throw new InvalidDataException();
        var fields = Encoding.ASCII.GetString(data).Split('|');
        if (fields.Length != 5 || fields[0] != "FDL1" || fields[1].Length != 17 ||
            !Version.TryParse(fields[1], out var version) || version.Build < 0 || version.Revision != -1 ||
            fields[2].Length != 64 || fields[3].Length != 64 || fields[4].Length != 88)
            throw new InvalidDataException();
        using var reader = new StreamReader(typeof(ReleaseProof).Assembly.GetManifestResourceStream("ReleasePublicKey")!);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(reader.ReadToEnd()), out _);
        Span<byte> signature = stackalloc byte[64];
        if (!Convert.TryFromBase64String(fields[4], signature, out int bytes) || bytes != signature.Length ||
            Convert.ToBase64String(signature) != fields[4] ||
            !key.VerifyData(data.AsSpan(0, Size - 89), signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        Version = version;
        ClientHash = fields[2];
        archiveHash = fields[3];
        Receipt = data;
    }

    internal static ReleaseProof Read(Stream input)
    {
        byte[] data = new byte[Size];
        input.ReadExactly(data);
        return new ReleaseProof(data);
    }

    internal static ReleaseProof VerifyArchive(Stream input, Version expected, CancellationToken token)
    {
        if (input.Length < Size + 22 || input.Length > UpdateFeed.MaxArchive) throw new InvalidDataException();
        input.Position = input.Length - Size - 22;
        Span<byte> end = stackalloc byte[22];
        input.ReadExactly(end);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != Size) throw new InvalidDataException();
        var proof = Read(input);
        if (proof.Version != expected) throw new InvalidDataException();
        input.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long left = input.Length - Size - 2;
        while (left > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(left, buffer.Length);
            input.ReadExactly(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
            left -= count;
        }
        hash.AppendData(new byte[2]);
        if (Convert.ToHexString(hash.GetHashAndReset()) != proof.archiveHash) throw new InvalidDataException();
        input.Position = 0;
        return proof;
    }

    internal void VerifyClient(Stream input)
    {
        if (input.Length - input.Position is <= 0 or > UpdateFeed.MaxArchive ||
            Convert.ToHexString(SHA256.HashData(input)) != ClientHash) throw new InvalidDataException();
    }
}
