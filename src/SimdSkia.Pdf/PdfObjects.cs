namespace SimdSkia.Pdf;

internal sealed class PdfObjects
{
    private readonly ReadOnlyMemory<byte> data;
    private readonly record struct Entry(int Type, int Offset, int Generation);
    private readonly Dictionary<int, Entry> index = [];
    private readonly Dictionary<int, Token> objects = [];
    private readonly HashSet<int> loading = [];
    private readonly List<Page> pages = [];
    private readonly PdfEncryption? encryption;
    internal readonly record struct Page(PdfMap Dictionary, Token Resources, Token Media, Token Crop, int Rotate);
    internal IReadOnlyList<Page> Pages => pages;
    // The reader serializes access. Keep a small, byte-bounded cache of decoded
    // streams used by multiple pages/renders. The source PDF owns raw slices.
    private readonly Dictionary<PdfMap, ReadOnlyMemory<byte>> decoded = [];
    private readonly Queue<PdfMap> order = [];
    private int cachedBytes;

    internal PdfObjects(ReadOnlyMemory<byte> data, string? password)
    {
        this.data = data;
        if (data.Span[..Math.Min(data.Length, 1024)].IndexOf("%PDF-"u8)<0) throw new InvalidDataException("Missing PDF header.");
        int tail = data.Span.LastIndexOf("startxref"u8);
        if (tail < 0) throw new InvalidDataException("Missing PDF startxref.");
        var cursor = new PdfLexer(data, tail + 9);
        int offset = cursor.Int();
        var visited = new HashSet<int>();
        Token root = default, encrypt = default, id = default;
        while (true)
        {
            if ((uint)offset >= data.Length || !visited.Add(offset)) throw new InvalidDataException("Invalid PDF xref chain.");
            var trailer = ReadIndex(offset, visited);
            if (root.Kind == TokenKind.Null) root = trailer.Get("Root");
            if (encrypt.Kind == TokenKind.Null) encrypt = trailer.Get("Encrypt");
            if (id.Kind == TokenKind.Null) id = trailer.Get("ID");
            if (!trailer.TryGetValue("Prev", out var prev)) break;
            offset = prev.Integer;
        }
        if (encrypt.Kind != TokenKind.Null) encryption = new PdfEncryption(Resolve(encrypt).Map,
            id.Kind == TokenKind.Array && id.Array.Length > 0 ? id.Array[0].Bytes.Span : [], password ?? "");
        var catalogue = Resolve(root).Map;
        Visit(Resolve(catalogue.Get("Pages")).Map, new(default!, default, default, default, 0), [], 0);
    }

    private void Visit(PdfMap node, Page parent, HashSet<PdfMap> visited, int depth)
    {
        if (depth > 128 || !visited.Add(node)) throw new InvalidDataException("Invalid PDF page tree.");
        var page = new Page(node, node.GetValueOrDefault("Resources", parent.Resources), node.GetValueOrDefault("MediaBox", parent.Media),
            node.GetValueOrDefault("CropBox", parent.Crop), node.TryGetValue("Rotate", out var r) ? Resolve(r).Integer : parent.Rotate);
        if (node.Get("Type").Is("Page")) { pages.Add(page); return; }
        if (!node.Get("Type").Is("Pages")) throw new InvalidDataException("Expected PDF Pages or Page.");
        foreach (var kid in Resolve(node.Get("Kids")).Array) Visit(Resolve(kid).Map, page, visited, depth + 1);
    }

    private PdfMap ReadIndex(int offset, HashSet<int> visited)
    {
        var cursor = new PdfLexer(data, offset);
        if (cursor.Eat("xref"u8))
        {
            var entries = new List<(int Number, Entry Entry)>();
            while (!cursor.Eat("trailer"u8))
            {
                int first = cursor.Int(), count = cursor.Int();
                CheckRange(first, count);
                for (int i = 0; i < count; i++)
                {
                    int pos = cursor.Int(), gen = cursor.Int();
                    int type = cursor.Eat("n"u8) ? 1 : cursor.Eat("f"u8) ? 0 : throw new InvalidDataException("Invalid PDF xref entry.");
                    entries.Add((first+i,new(type,pos,gen)));
                }
            }
            var trailer=cursor.Read().Map;
            // In a hybrid revision the supplemental stream supersedes the
            // classic table, including free placeholders for compressed objects.
            if (trailer.TryGetValue("XRefStm",out var hybrid))
            {
                int extra=hybrid.Integer;
                if ((uint)extra>=data.Length || !visited.Add(extra)) throw new InvalidDataException("Invalid PDF hybrid xref.");
                var supplement=new PdfLexer(data,extra);
                if (supplement.Eat("xref"u8)) throw new InvalidDataException("Expected a supplemental xref stream.");
                ReadIndex(extra,visited);
            }
            foreach(var (number,entry) in entries) index.TryAdd(number,entry);
            return trailer;
        }
        var xref = ReadIndirect(cursor, null).Map;
        if (!xref.Get("Type").Is("XRef")) throw new InvalidDataException("Expected a PDF cross-reference stream.");
        var fields = xref.Get("W").Array;
        if (fields.Length != 3) throw new InvalidDataException("Invalid xref field widths.");
        int w0 = fields[0].Integer, w1 = fields[1].Integer, w2 = fields[2].Integer;
        if ((uint)w0 > 8 || (uint)w1 > 8 || (uint)w2 > 8 || w0+w1+w2 == 0) throw new InvalidDataException("Invalid xref field widths.");
        Token[] ranges = xref.TryGetValue("Index", out var idx) ? idx.Array : [new(TokenKind.Number), xref.Get("Size")];
        if (ranges.Length % 2 != 0) throw new InvalidDataException("Invalid PDF xref ranges.");
        var bytes = Decode(xref);
        int at = 0;
        int Field(int width, int fallback)
        {
            if (width == 0) return fallback;
            if (bytes.Length - at < width) throw new InvalidDataException("Truncated PDF xref.");
            long value = 0;
            for (int j = 0; j < width; j++) value = checked(value * 256 + bytes.Span[at++]);
            return checked((int)value);
        }
        for (int i = 0; i < ranges.Length; i += 2)
        {
            int first = ranges[i].Integer, count = ranges[i+1].Integer;
            CheckRange(first, count);
            for (int j = 0; j < count; j++)
            {
                var entry = new Entry(Field(w0, 1), Field(w1, 0), Field(w2, 0));
                index.TryAdd(first + j, entry);
            }
        }
        return xref;
    }

    private static void CheckRange(int first, int count)
    {
        if (first < 0 || count < 0 || count > 2_000_000 || (long)first + count > int.MaxValue)
            throw new InvalidDataException("Invalid PDF object range.");
    }

    internal Token Resolve(Token value)
    {
        if (value.Kind != TokenKind.Reference) return value;
        int number = (int)value.Number;
        if (!index.TryGetValue(number, out var entry) || entry.Type == 0 ||
            value.Generation != (entry.Type == 2 ? 0 : entry.Generation)) return default;
        if (objects.TryGetValue(number, out var known)) return known;
        if (loading.Count > 64 || !loading.Add(number)) throw new InvalidDataException("Cyclic PDF object reference.");
        try
        {
            Token obj;
            if (entry.Type == 1)
                obj = ReadIndirect(new(data, entry.Offset), (number, entry.Generation));
            else if (entry.Type == 2)
            {
                var stream = Resolve(new(TokenKind.Reference, null, entry.Offset)).Map;
                var bytes = Decode(stream);
                int count = stream.Get("N").Integer, first = stream.Get("First").Integer;
                if (!stream.Get("Type").Is("ObjStm") || (uint)first > bytes.Length || (uint)entry.Generation >= count || count > 1_000_000)
                    throw new InvalidDataException("Invalid PDF object stream.");
                var header = new PdfLexer(bytes[..first]);
                int id = 0, pos = 0;
                for (int i = 0; i <= entry.Generation; i++) { id = header.Int(); pos = header.Int(); }
                if (id != number || (uint)pos >= bytes.Length - first) throw new InvalidDataException("Invalid object stream index.");
                obj = new PdfLexer(bytes, first + pos).Read();
            }
            else throw new InvalidDataException("Unsupported PDF xref entry.");
            return objects[number] = Resolve(obj);
        }
        finally { loading.Remove(number); }
    }

    private Token ReadIndirect(PdfLexer cursor, (int Id, int Gen)? expected)
    {
        int id = cursor.Int(), gen = cursor.Int();
        if ((expected.HasValue && expected.Value != (id, gen)) || !cursor.Eat("obj"u8))
            throw new InvalidDataException("PDF object and xref disagree.");
        var token = cursor.Read();
        if (token.Value is PdfMap map && cursor.Eat("stream"u8))
        {
            int pos = cursor.Position;
            if (pos < data.Length && data.Span[pos] == 13) pos++;
            if (pos < data.Length && data.Span[pos] == 10) pos++;
            if (pos == cursor.Position) throw new InvalidDataException("Missing PDF stream line break.");
            int length = Resolve(map.Get("Length")).Integer;
            if ((uint)length > data.Length - pos) throw new InvalidDataException("Invalid PDF stream length.");
            map.Stream = data.Slice(pos, length);
            cursor.Position = pos + length;
            if (!cursor.Eat("endstream"u8)) throw new InvalidDataException("Invalid PDF stream end.");
        }
        if (!cursor.Eat("endobj"u8)) throw new InvalidDataException("Invalid PDF object end.");
        return encryption?.Decrypt(token, id, gen) ?? token;
    }

    internal ReadOnlyMemory<byte> Decode(PdfMap stream)
    {
        if (decoded.TryGetValue(stream, out var bytes)) return bytes;
        bytes = stream.Stream ?? throw new InvalidDataException("Expected a PDF stream.");
        var filters = Resolve(stream.Get("Filter"));
        if (filters.Kind == TokenKind.Null) return bytes;
        var parms = Resolve(stream.Get("DecodeParms"));
        var list = filters.Kind == TokenKind.Array ? filters.Array : null;
        bool image=stream.Get("Subtype").Is("Image");
        int? expected=null;
        if (image && stream.Get("Width") is {Kind:TokenKind.Number} w && stream.Get("Height") is {Kind:TokenKind.Number} h &&
            stream.Get("BitsPerComponent") is {Kind:TokenKind.Number} bpc && bpc.Integer is 1 or 2 or 4 or 8 or 16)
        {
            var space=stream.Get("ColorSpace");
            int channels=space.Is("DeviceRGB")?3:space.Is("DeviceGray") || stream.Get("ImageMask").Keyword("true")?1:0;
            if (channels>0 && w.Integer>0 && h.Integer>0 && (long)w.Integer*h.Integer<=16*1024*1024)
            {
                long size=(((long)w.Integer*channels*bpc.Integer+7)/8)*h.Integer;
                if (size<=64*1024*1024) expected=(int)size;
            }
        }
        for (int i = 0; i < (list?.Length ?? 1); i++)
        {
            var options = parms.Kind == TokenKind.Array ? Resolve(parms.Array[i]) : parms;
            bytes = PdfFilters.Decode(Resolve(list is null ? filters : list[i]).Name, bytes, options.Value as PdfMap,
                i+1==(list?.Length??1)?expected:null);
        }
        if (image) return bytes; // The renderer keeps the finished pixels.
        const int budget = 4 * 1024 * 1024;
        if (bytes.Length <= budget)
        {
            while (order.Count >= 128 || cachedBytes + bytes.Length > budget)
            {
                var oldest = order.Dequeue();
                cachedBytes -= decoded[oldest].Length;
                decoded.Remove(oldest);
            }
            order.Enqueue(stream);
            decoded.Add(stream, bytes);
            cachedBytes += bytes.Length;
        }
        return bytes;
    }
}
