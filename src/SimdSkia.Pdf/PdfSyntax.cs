using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace SimdSkia.Pdf;

internal enum TokenKind { Null, Number, Name, String, Array, Dictionary, Reference, Keyword }

internal readonly record struct Token(TokenKind Kind, object? Value = null, double Number = 0, int Generation = 0)
{
    internal int Integer => Kind == TokenKind.Number && Number == Math.Truncate(Number) && Number is >= int.MinValue and <= int.MaxValue
        ? (int)Number : throw new InvalidDataException("Expected a PDF integer.");
    internal double Real => Kind == TokenKind.Number ? Number : throw new InvalidDataException("Expected a PDF number.");
    internal string Name => Kind == TokenKind.Name ? (string)Value! : throw new InvalidDataException("Expected a PDF name.");
    internal Token[] Array => Value as Token[] ?? throw new InvalidDataException("Expected a PDF array.");
    internal PdfMap Map => Value as PdfMap ?? throw new InvalidDataException("Expected a PDF dictionary.");
    internal ReadOnlyMemory<byte> Bytes => Kind == TokenKind.String ? (ReadOnlyMemory<byte>)Value! : throw new InvalidDataException("Expected a PDF string.");
    internal bool Is(string name) => Kind == TokenKind.Name && (string?)Value == name;
    internal bool Keyword(string name) => Kind == TokenKind.Keyword && (string?)Value == name;
}

internal sealed class PdfMap : Dictionary<string, Token>
{
    internal ReadOnlyMemory<byte>? Stream;
    internal Token Get(string key) => this.GetValueOrDefault(key);
}

internal sealed class PdfLexer(ReadOnlyMemory<byte> data, int start = 0)
{
    internal int Position = start;
    internal ReadOnlyMemory<byte> Data => data;
    internal static bool White(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool Delimiter(byte b) => White(b) || b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'/' or (byte)'%';
    internal bool More()
    {
        var s = data.Span;
        while (Position < s.Length)
        {
            if (White(s[Position])) { Position++; continue; }
            if (s[Position] != '%') return true;
            while (Position < s.Length && s[Position] is not (10 or 13)) Position++;
        }
        return false;
    }
    internal bool Eat(ReadOnlySpan<byte> word)
    {
        if (!More() || !data.Span[Position..].StartsWith(word)) return false;
        int end = Position + word.Length;
        if (end < data.Length && !Delimiter(data.Span[end])) return false;
        Position = end;
        return true;
    }
    internal int Int()
    {
        if (!More() || !Utf8Parser.TryParse(data.Span[Position..], out int n, out int read))
            throw new InvalidDataException("Invalid PDF integer.");
        Position += read;
        return n;
    }
    internal Token Read(bool references = true, int depth = 0)
    {
        if (depth > 64 || !More()) throw new InvalidDataException("Invalid PDF token nesting or unexpected end of data.");
        var s = data.Span;
        int at = Position;
        byte b = s[Position++];
        switch (b)
        {
            case (byte)'/':
                int begin = Position;
                while (Position < s.Length && !Delimiter(s[Position])) Position++;
                var name = s[begin..Position];
                if (!name.Contains((byte)'#')) return new(TokenKind.Name, Encoding.Latin1.GetString(name));
                var decoded = new byte[name.Length];
                int count = 0;
                for (int i = 0; i < name.Length; i++)
                {
                    if (name[i] != '#') decoded[count++] = name[i];
                    else if (i + 2 < name.Length) { decoded[count++] = (byte)(Hex(name[i+1]) * 16 + Hex(name[i+2])); i += 2; }
                    else throw new InvalidDataException("Incomplete PDF name escape.");
                }
                return new(TokenKind.Name, Encoding.Latin1.GetString(decoded, 0, count));
            case (byte)'[':
                var items = new List<Token>();
                while (More() && s[Position] != ']')
                {
                    if (items.Count >= 1_000_000) throw new InvalidDataException("PDF array is too large.");
                    items.Add(Read(references, depth + 1));
                }
                if (Position == s.Length) throw new InvalidDataException("Unterminated PDF array.");
                Position++;
                return new(TokenKind.Array, items.ToArray());
            case (byte)'<' when Position < s.Length && s[Position] == '<':
                Position++;
                var map = new PdfMap();
                while (More() && !s[Position..].StartsWith(">>"u8))
                {
                    if (map.Count >= 65536) throw new InvalidDataException("PDF dictionary is too large.");
                    string key = Read(false, depth + 1).Name;
                    map[key] = Read(references, depth + 1);
                }
                if (Position == s.Length) throw new InvalidDataException("Unterminated PDF dictionary.");
                Position += 2;
                return new(TokenKind.Dictionary, map);
            case (byte)'<':
                int end = s[Position..].IndexOf((byte)'>');
                if (end < 0) throw new InvalidDataException("Unterminated PDF hex string.");
                var hex = HexString(s.Slice(Position, end));
                Position += end + 1;
                return new(TokenKind.String, hex);
            case (byte)'(':
                return new(TokenKind.String, Literal());
        }
        if (Delimiter(b)) throw new InvalidDataException("Unexpected PDF delimiter.");
        while (Position < s.Length && !Delimiter(s[Position])) Position++;
        var word = s[at..Position];
        if (b is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'+' or (byte)'.')
        {
            if (!Utf8Parser.TryParse(word, out double value, out int used) || used != word.Length || !double.IsFinite(value))
                throw new InvalidDataException("Invalid PDF number.");
            if (references && value >= 0 && value <= int.MaxValue && value == Math.Truncate(value))
            {
                int save = Position;
                if (More() && s[Position] is >= (byte)'0' and <= (byte)'9' && Utf8Parser.TryParse(s[Position..], out int gen, out int n))
                {
                    Position += n;
                    if (Eat("R"u8)) return new(TokenKind.Reference, null, value, gen);
                }
                Position = save;
            }
            return new(TokenKind.Number, null, value);
        }
        return word.SequenceEqual("null"u8) ? default : new(TokenKind.Keyword, Encoding.Latin1.GetString(word));
    }

    private ReadOnlyMemory<byte> Literal()
    {
        var s = data.Span;
        int start = Position, level = 1;
        ArrayBufferWriter<byte>? buffer = null;
        while (Position < s.Length)
        {
            byte b = s[Position++];
            if (b == '(') level++;
            if (b == ')' && --level == 0)
            {
                var tail = data[start..(Position - 1)];
                if (buffer is null) return tail;
                buffer.Write(tail.Span);
                return buffer.WrittenMemory;
            }
            if (b != '\\' && b != '\r') continue;
            buffer ??= new();
            buffer.Write(s[start..(Position - 1)]);
            if (b == '\r')
            {
                if (Position < s.Length && s[Position] == 10) Position++;
                buffer.GetSpan(1)[0] = 10; buffer.Advance(1);
            }
            else
            {
                if (Position == s.Length) break;
                b = s[Position++];
                if (b is 10 or 13)
                {
                    if (b == 13 && Position < s.Length && s[Position] == 10) Position++;
                }
                else
                {
                    int v = b switch { (byte)'n' => 10, (byte)'r' => 13, (byte)'t' => 9, (byte)'b' => 8, (byte)'f' => 12, _ => b };
                    if (b is >= 48 and <= 55)
                    {
                        v = b - 48;
                        for (int i = 1; i < 3 && Position < s.Length && s[Position] is >= 48 and <= 55; i++) v = v * 8 + s[Position++] - 48;
                    }
                    buffer.GetSpan(1)[0] = (byte)v; buffer.Advance(1);
                }
            }
            start = Position;
        }
        throw new InvalidDataException("Unterminated PDF string.");
    }
    internal static ReadOnlyMemory<byte> HexString(ReadOnlySpan<byte> s)
    {
        var bytes = new byte[(s.Length + 1) / 2];
        int n = 0;
        foreach (byte b in s)
        {
            if (White(b)) continue;
            int digit = Hex(b);
            if ((n & 1) == 0) bytes[n / 2] = (byte)(digit << 4);
            else bytes[n / 2] |= (byte)digit;
            n++;
        }
        return bytes.AsMemory(0, (n + 1) / 2);
    }
    private static int Hex(byte b) => b switch { >= 48 and <= 57 => b - 48, >= 65 and <= 70 => b - 55,
        >= 97 and <= 102 => b - 87, _ => throw new InvalidDataException("Invalid PDF hex digit.") };
}
