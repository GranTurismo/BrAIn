using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BrAIn.Browser.Help;

/// <summary>
/// The encryption between BrAIn and the helper's page (website/help/link.js is the other half; the two must match byte for byte).
///
/// The link carries a random 128-bit secret after its '#', which a browser never sends to a server. From it both sides derive the room
/// the relay knows them by and a key to prove to each other that they have the link. Each session then makes fresh P-256 keys:
///
///   helper → BrAIn   1 | SHA-256("brain-help-v1 commit" | helper's public key)
///   BrAIn → helper   2 | BrAIn's public key | HMAC(auth, "host"  | commitment | BrAIn's key)
///   helper → BrAIn   3 | helper's public key | HMAC(auth, "guest" | commitment | BrAIn's key | helper's key)
///
/// The helper commits to a key before seeing BrAIn's. Without that, someone who had the link and also sat on the connection could try
/// keys until the four-digit code came out the same on both screens; with it they get one guess in ten thousand, and a wrong one shows.
/// After that every message is 16 | AES-256-GCM, with its own key and counter in each direction: a message that was changed, repeated,
/// dropped or put in another order doesn't open, and the session ends.
/// </summary>
internal sealed class HelpCrypto : IDisposable
{
    public const int SecretBytes = 16, KeyBytes = 65, MacBytes = 32;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);
    public static string Text(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Derive(byte[] from, byte[] salt, int length, params byte[][] info)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, from, length, salt, Join(info));

    private static byte[] Join(params byte[][] parts)
    {
        var all = new byte[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var p in parts) { p.CopyTo(all, at); at += p.Length; }
        return all;
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    /// <summary>The room's name on the relay: says nothing about the secret it came from.</summary>
    public static string Room(byte[] secret) => Text(Derive(secret, [], 32, Ascii("brain-help-v1 room")));

    // ---------------------------------------------------------------- the handshake (BrAIn's side)

    private readonly byte[] _auth;
    private readonly ECDiffieHellman _me = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _myKey;
    private byte[]? _commit;
    private AesGcm? _seal, _open;
    private ulong _sent, _received;

    /// <summary>The four digits both sides show.</summary>
    public string Code { get; private set; } = "";
    public bool Ready => _seal is not null;

    public HelpCrypto(byte[] secret)
    {
        _auth = Derive(secret, [], 32, Ascii("brain-help-v1 auth"));
        var q = _me.ExportParameters(false).Q;
        _myKey = Join([4], q.X!, q.Y!);
    }

    /// <summary>The helper's first message in, BrAIn's answer out. Null: not a helper with this link.</summary>
    public byte[]? OnCommit(ReadOnlySpan<byte> msg)
    {
        if (_commit is not null || msg.Length != 33 || msg[0] != 1) return null;
        _commit = msg[1..].ToArray();
        return Join([2], _myKey, HMACSHA256.HashData(_auth, Join(Ascii("host"), _commit, _myKey)));
    }

    /// <summary>The helper's second message: true when it proves the helper has the link and kept to its commitment.</summary>
    public bool OnReveal(ReadOnlySpan<byte> msg)
    {
        if (_commit is null || Ready || msg.Length != 1 + KeyBytes + MacBytes || msg[0] != 3) return false;
        var theirs = msg.Slice(1, KeyBytes).ToArray();
        var proof = HMACSHA256.HashData(_auth, Join(Ascii("guest"), _commit, _myKey, theirs));
        if (!CryptographicOperations.FixedTimeEquals(proof, msg[(1 + KeyBytes)..])) return false;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Join(Ascii("brain-help-v1 commit"), theirs)), _commit)) return false;
        if (theirs[0] != 4) return false;
        byte[] shared;
        try
        {
            using var other = ECDiffieHellman.Create(new ECParameters // refuses a point that isn't on the curve
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = theirs[1..33], Y = theirs[33..65] },
            });
            shared = _me.DeriveRawSecretAgreement(other.PublicKey);
        }
        catch (CryptographicException) { return false; }
        var keys = Derive(shared, _auth, 68, Ascii("brain-help-v1 keys"), theirs, _myKey);
        _seal = new AesGcm(keys.AsSpan(0, 32), 16);
        _open = new AesGcm(keys.AsSpan(32, 32), 16);
        Code = (BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(64)) % 10_000).ToString("0000");
        CryptographicOperations.ZeroMemory(keys);
        CryptographicOperations.ZeroMemory(shared);
        return true;
    }

    // ---------------------------------------------------------------- messages

    /// <summary>One message for the helper. Calls must not overlap, and the results must be sent in the order they were made.</summary>
    public byte[] Seal(ReadOnlySpan<byte> plain)
    {
        var msg = new byte[1 + plain.Length + 16];
        msg[0] = 16;
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _sent++);
        _seal!.Encrypt(nonce, plain, msg.AsSpan(1, plain.Length), msg.AsSpan(1 + plain.Length));
        return msg;
    }

    /// <summary>One message from the helper, or null when it isn't exactly the next one the helper's page sent.</summary>
    public byte[]? Open(ReadOnlySpan<byte> msg)
    {
        if (_open is null || msg.Length < 17 || msg[0] != 16) return null;
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _received);
        var plain = new byte[msg.Length - 17];
        try { _open.Decrypt(nonce, msg.Slice(1, plain.Length), msg[(1 + plain.Length)..], plain); }
        catch (CryptographicException) { return null; }
        _received++;
        return plain;
    }

    public void Dispose()
    {
        _me.Dispose();
        _seal?.Dispose();
        _open?.Dispose();
        CryptographicOperations.ZeroMemory(_auth);
    }
}
