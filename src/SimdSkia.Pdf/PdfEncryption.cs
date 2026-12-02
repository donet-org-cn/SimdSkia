using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SimdSkia.Pdf;

// ISO 32000 standard password security handler. Object streams are decrypted
// once as streams; their member strings are already plaintext.
internal sealed class PdfEncryption
{
    private static ReadOnlySpan<byte> Padding => [0x28,0xbf,0x4e,0x5e,0x4e,0x75,0x8a,0x41,0x64,0,0x4e,0x56,0xff,0xfa,1,8,0x2e,0x2e,0,0xb6,0xd0,0x68,0x3e,0x80,0x2f,0xc,0xa9,0xfe,0x64,0x53,0x69,0x7a];
    private readonly byte[] fileKey;
    private readonly PdfMap options;
    private readonly bool metadata;
    private readonly int revision;
    private int Permissions
    {
        get
        {
            double value=options.Get("P").Real;
            if(value!=Math.Truncate(value) || value<int.MinValue || value>uint.MaxValue) throw new InvalidDataException("Invalid PDF permissions.");
            return unchecked((int)(long)value);
        }
    }

    internal PdfEncryption(PdfMap options, ReadOnlySpan<byte> id, string password)
    {
        this.options = options;
        if (!options.Get("Filter").Is("Standard")) throw new NotSupportedException("The PDF uses a non-standard security handler.");
        metadata = !options.Get("EncryptMetadata").Keyword("false");
        revision = options.Get("R").Integer;
        var user = options.Get("U").Bytes.Span;
        var owner = options.Get("O").Bytes.Span;
        if (revision is 5 or 6)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(revision == 6 ? password.Normalize(NormalizationForm.FormKC) : password);
            var pass = utf8.AsSpan(0, Math.Min(127, utf8.Length));
            if (user.Length < 48 || owner.Length < 48) throw new InvalidDataException("Invalid PDF password record.");
            bool isOwner = CryptographicOperations.FixedTimeEquals(Hash(pass, owner[32..40], user[..48]), owner[..32]);
            if (!isOwner && !CryptographicOperations.FixedTimeEquals(Hash(pass, user[32..40], []), user[..32])) throw PasswordError();
            var key = isOwner ? Hash(pass, owner[40..48], user[..48]) : Hash(pass, user[40..48], []);
            using var aes = Aes.Create();
            aes.Key = key;
            fileKey = aes.DecryptCbc(options.Get(isOwner ? "OE" : "UE").Bytes.Span, new byte[16], PaddingMode.None);
            if (fileKey.Length != 32) throw new InvalidDataException("Invalid PDF file key.");
            aes.Key = fileKey;
            var perms = aes.DecryptEcb(options.Get("Perms").Bytes.Span, PaddingMode.None);
            if (perms.Length != 16 || !perms.AsSpan(9,3).SequenceEqual("adb"u8) ||
                BinaryPrimitives.ReadInt32LittleEndian(perms) != Permissions || perms[8] != (metadata ? 'T' : 'F'))
                throw new InvalidDataException("Invalid PDF encryption permissions.");
            return;
        }
        if (revision is < 2 or > 4) throw new NotSupportedException($"Unsupported PDF encryption revision {revision}.");
        int length = revision == 2 ? 5 : options.GetValueOrDefault("Length", new(TokenKind.Number, null, 40)).Integer / 8;
        if (length is < 5 or > 16 || user.Length < 32 || owner.Length != 32) throw new InvalidDataException("Invalid PDF password record.");
        byte[] pwd = Pad(Encoding.Latin1.GetBytes(password));
        fileKey = LegacyKey(pwd, owner, id, length);
        if (Matches(fileKey, user, id)) return;
        var digest = MD5.HashData(pwd);
        if (revision >= 3) for (int i = 0; i < 50; i++) digest = MD5.HashData(digest);
        byte[] original = owner.ToArray();
        for (int n = revision == 2 ? 0 : 19; n >= 0; n--) Rc4(original, digest.AsSpan(0,length), n);
        fileKey = LegacyKey(original, owner, id, length);
        if (!Matches(fileKey, user, id)) throw PasswordError();
    }
    private static UnauthorizedAccessException PasswordError() => new("The PDF password is incorrect.");
    private static byte[] Pad(ReadOnlySpan<byte> password)
    {
        var value = new byte[32];
        int n = Math.Min(32, password.Length);
        password[..n].CopyTo(value); Padding[..(32-n)].CopyTo(value.AsSpan(n));
        return value;
    }
    private byte[] LegacyKey(byte[] password, ReadOnlySpan<byte> owner, ReadOnlySpan<byte> id, int length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(password); hash.AppendData(owner);
        Span<byte> p = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(p, Permissions);
        hash.AppendData(p); hash.AppendData(id);
        if (revision == 4 && !metadata) hash.AppendData([255, 255, 255, 255]);
        var digest = hash.GetHashAndReset();
        if (revision >= 3) for (int i = 0; i < 50; i++) digest = MD5.HashData(digest.AsSpan(0,length));
        return digest[..length];
    }
    private bool Matches(byte[] key, ReadOnlySpan<byte> user, ReadOnlySpan<byte> id)
    {
        byte[] value = revision == 2 ? Padding.ToArray() : MD5.HashData([..Padding, ..id]);
        for (int i = 0; i <= (revision == 2 ? 0 : 19); i++) Rc4(value, key, i);
        return CryptographicOperations.FixedTimeEquals(value, user[..value.Length]);
    }
    private byte[] Hash(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> user)
    {
        byte[] digest = SHA256.HashData([..password, ..salt, ..user]);
        if (revision == 5) return digest;
        using var aes = Aes.Create();
        for (int i = 0; ; i++)
        {
            byte[] block = [..password, ..digest, ..user];
            var repeated = new byte[block.Length * 64];
            for (int p = 0; p < repeated.Length; p += block.Length) block.CopyTo(repeated,p);
            aes.Key = digest[..16];
            var encrypted = aes.EncryptCbc(repeated, digest.AsSpan(16,16), PaddingMode.None);
            int sum = 0; for (int n = 0; n < 16; n++) sum += encrypted[n];
            digest = (sum % 3) switch { 0 => SHA256.HashData(encrypted), 1 => SHA384.HashData(encrypted), _ => SHA512.HashData(encrypted) };
            if (i >= 63 && encrypted[^1] <= i - 31) return digest[..32];
        }
    }
    internal Token Decrypt(Token token, int id, int gen)
    {
        if (token.Kind == TokenKind.String) return new(TokenKind.String, Decode(token.Bytes, id, gen, "StrF"));
        if (token.Value is Token[] array)
            for (int i = 0; i < array.Length; i++) array[i] = Decrypt(array[i], id, gen);
        if (token.Value is PdfMap map && !map.Get("Type").Is("XRef"))
        {
            foreach (string key in map.Keys) map[key] = Decrypt(map[key], id, gen);
            if (map.Stream is { } stream && (metadata || !map.Get("Type").Is("Metadata")))
                map.Stream = Decode(stream, id, gen, map.Get("Type").Is("EmbeddedFile") && options.ContainsKey("EFF") ? "EFF" : "StmF");
        }
        return token;
    }
    private ReadOnlyMemory<byte> Decode(ReadOnlyMemory<byte> source, int id, int gen, string filter)
    {
        string method = "V2";
        if (revision >= 4)
        {
            if (!options.TryGetValue(filter, out var name) || name.Is("Identity")) return source;
            method = options.Get("CF").Map.Get(name.Name).Map.Get("CFM").Name;
            if (method == "None") return source;
        }
        byte[] key = fileKey;
        if (method != "AESV3")
        {
            byte[] suffix = [(byte)id,(byte)(id>>8),(byte)(id>>16),(byte)gen,(byte)(gen>>8)];
            key = MD5.HashData([..fileKey, ..suffix, ..(method == "AESV2" ? "sAlT"u8 : [])])[..Math.Min(fileKey.Length+5,16)];
        }
        if (method == "V2") { var bytes = source.ToArray(); Rc4(bytes, key, 0); return bytes; }
        if (method is not ("AESV2" or "AESV3")) throw new NotSupportedException($"Unsupported PDF crypt filter {method}.");
        if (source.Length < 16) throw new InvalidDataException("Invalid PDF encrypted object.");
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(source.Span[16..], source.Span[..16]);
    }
    private static void Rc4(Span<byte> data, ReadOnlySpan<byte> key, int mask)
    {
        Span<byte> s = stackalloc byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++) { j = (j + s[i] + (key[i%key.Length]^mask)) & 255; (s[i],s[j]) = (s[j],s[i]); }
        int k = 0; j = 0;
        for (int i = 0; i < data.Length; i++)
        {
            k = (k+1)&255; j = (j+s[k])&255; (s[k],s[j]) = (s[j],s[k]); data[i] ^= s[(s[k]+s[j])&255];
        }
    }
}
