using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using SimdSkia.Text;
using SkiaSharp;

namespace SimdSkia.Pdf;

internal sealed class PdfFont
{
    private readonly TrueTypeFont? truetype;
    private readonly CffFont? cff;
    private readonly ReadOnlyMemory<byte> byteCmap, cidMap;
    private readonly bool composite;
    private readonly Token[] widths;
    private readonly int first;
    private readonly double defaultWidth;
    private readonly Dictionary<int,string> differences = [];
    private readonly string? encoding;
    private readonly PdfCharacterMap? cmap;
    private readonly PdfCharacterMap? unicode;
    internal int ProgramBytes { get; }
    private bool HasProgram => truetype is not null || cff is not null;
    internal Matrix3x2 FontMatrix => cff?.Matrix ?? Matrix3x2.CreateScale(1f/truetype!.UnitsPerEm);

    internal PdfFont(PdfObjects doc, PdfMap font)
    {
        Token Get(PdfMap d,string s) => doc.Resolve(d.Get(s));
        var enc=Get(font,"Encoding");
        composite=font.Get("Subtype").Is("Type0");
        if (enc.Value is PdfMap encodingMap)
        {
            if (composite) cmap=new(doc.Decode(encodingMap));
            else
            {
                enc=Get(encodingMap,"BaseEncoding");
                int i=0;
                if (Get(encodingMap,"Differences").Value is Token[] diffs)
                    foreach (var diff in diffs) { if (diff.Kind==TokenKind.Number) i=diff.Integer; else differences[i++]=diff.Name; }
            }
        }
        encoding=enc.Value as string;
        if (composite)
        {
            if (encoding is not (null or "Identity-H") || cmap?.Vertical==true) throw new NotSupportedException($"Unsupported PDF CID font encoding {encoding}.");
            font=doc.Resolve(Get(font,"DescendantFonts").Array[0]).Map;
            if (Get(font,"CIDToGIDMap").Value is PdfMap map) cidMap=doc.Decode(map);
            widths=Get(font,"W").Value as Token[] ?? [];
            defaultWidth=Get(font,"DW").Kind==TokenKind.Number?Get(font,"DW").Real:1000;
        }
        else
        {
            if (Get(font,"ToUnicode").Value is PdfMap map) unicode=new(doc.Decode(map));
            widths=Get(font,"Widths").Value as Token[] ?? [];
            if (font.ContainsKey("FirstChar")) first=Get(font,"FirstChar").Integer;
        }
        if (Get(font,"FontDescriptor").Value is not PdfMap descriptor) return;
        if (!composite && descriptor.TryGetValue("MissingWidth",out var missing)) defaultWidth=doc.Resolve(missing).Real;
        if (Get(descriptor,"FontFile2").Value is PdfMap ttf)
        {
            var data=doc.Decode(ttf); ProgramBytes=data.Length;
            var fontBytes=System.Runtime.InteropServices.MemoryMarshal.TryGetArray(data,out var segment) &&
                segment.Offset==0 && segment.Array?.Length==data.Length ? segment.Array : data.ToArray();
            truetype=TrueTypeFont.FromPdf(fontBytes);
            if (truetype.TryGetTable("cmap",out var table)) byteCmap=ByteMap(table);
        }
        else if (Get(descriptor,"FontFile3").Value is PdfMap compact)
        {
            var data=doc.Decode(compact); ProgramBytes=data.Length; cff=new(data);
        }
    }

    internal (int Code,int Glyph,double Width) Read(ref ReadOnlySpan<byte> text)
    {
        int code=text[0],cid=code;
        if (!composite) text=text[1..];
        else if (cmap is not null) { code=cmap.Read(ref text); cid=cmap.Map(code)??throw new InvalidDataException("Missing PDF CID map entry."); }
        else
        {
            if (text.Length<2) throw new InvalidDataException("Truncated Identity-H text.");
            code=cid=BinaryPrimitives.ReadUInt16BigEndian(text); text=text[2..];
        }
        int glyph;
        if (!HasProgram) return (code,0,Width(cid));
        if (composite)
            glyph=cff is not null?cff.ByCid(cid):cidMap.IsEmpty?cid:cid>=0 && cid<cidMap.Length/2?BinaryPrimitives.ReadUInt16BigEndian(cidMap.Span[(cid*2)..]):0;
        else if (cff is not null)
            glyph=differences.TryGetValue(code,out var name)?cff.ByName(name):
                encoding is "WinAnsiEncoding" or "MacRomanEncoding"?cff.ByName(PdfGlyphNames.EncodedName(code,encoding)):cff.ByCode(code);
        else
        {
            int scalar = differences.TryGetValue(code,out var name) ? PdfGlyphNames.Unicode(name) :
                encoding=="WinAnsiEncoding" || encoding=="MacRomanEncoding" ? PdfGlyphNames.Unicode(PdfGlyphNames.EncodedName(code,encoding)) :
                unicode?.Map(code) ?? code;
            glyph=byteCmap.IsEmpty || encoding is not null || differences.ContainsKey(code)?0:ByteGlyph(code);
            if (glyph==0 && Rune.IsValid(scalar)) glyph=truetype!.GetGlyph(scalar);
            if (glyph==0 && !byteCmap.IsEmpty) glyph=ByteGlyph(code);
        }
        if (glyph<0 || glyph >= (truetype?.GlyphCount??cff!.Count)) throw new InvalidDataException("Invalid embedded PDF glyph index.");
        return (code,glyph,Width(cid));
    }
    private double Width(int code)
    {
        if (!composite) return (uint)(code-first)<widths.Length?widths[code-first].Real:defaultWidth;
        for (int i=0;i<widths.Length;)
        {
            int from=widths[i++].Integer;
            if (widths[i++].Value is Token[] values)
            {
                if ((uint)(code-from)<values.Length) return values[code-from].Real;
            }
            else
            {
                int end=widths[i-1].Integer; double width=widths[i++].Real;
                if (code>=from && code<=end) return width;
            }
        }
        return defaultWidth;
    }
    internal PathGeometry Outline(int glyph) => truetype?.Outline((ushort)glyph) ?? cff!.Outline(glyph);
    private static ReadOnlyMemory<byte> ByteMap(ReadOnlyMemory<byte> memory)
    {
        var data=memory.Span;
        int n=BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        for (int i=0;i<n;i++)
        {
            var entry=data[(4+i*8)..];
            int platform=BinaryPrimitives.ReadUInt16BigEndian(entry),enc=BinaryPrimitives.ReadUInt16BigEndian(entry[2..]);
            if (platform!=1 && (platform!=3 || enc!=0)) continue;
            int offset=checked((int)BinaryPrimitives.ReadUInt32BigEndian(entry[4..]));
            int format=BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (format is 0 or 4 or 6) return memory.Slice(offset,BinaryPrimitives.ReadUInt16BigEndian(data[(offset+2)..]));
        }
        return default;
    }
    private int ByteGlyph(int code)
    {
        var data=byteCmap.Span;
        int U(int at) => BinaryPrimitives.ReadUInt16BigEndian(byteCmap.Span[at..]);
        if (U(0)==0) return data[6+code];
        if (U(0)==6)
        {
            int index=code-U(6);return (uint)index<U(8)?U(10+index*2):0;
        }
        int Segmented(int c)
        {
            int count=U(6)/2;
            for (int i=0;i<count;i++)
            {
                if (c>U(14+2*i)) continue;
                int start=U(16+2*count+2*i); if (c<start) break;
                int delta=U(16+4*count+2*i),p=16+6*count+2*i,range=U(p);
                if (range==0) return (c+delta)&65535;
                int gid=U(p+range+(c-start)*2); return gid==0?0:(gid+delta)&65535;
            }
            return 0;
        }
        int value=Segmented(code);
        return value!=0?value:Segmented(code+0xf000);
    }
}

internal sealed class PdfCharacterMap
{
    private readonly List<(int Size,int Low,int High)> sizes=[];
    private readonly List<(int First,int Last,int Value)> ranges=[];
    internal bool Vertical { get; private set; }
    internal PdfCharacterMap(ReadOnlyMemory<byte> content)
    {
        var lex=new PdfLexer(content);
        string? mode=null;
        while (lex.More())
        {
            var token=lex.Read(false);
            if (token.Keyword("begincodespacerange") || token.Keyword("beginbfchar") || token.Keyword("beginbfrange") ||
                token.Keyword("begincidchar") || token.Keyword("begincidrange")) { mode=(string)token.Value!;continue; }
            if (token.Kind==TokenKind.Keyword && ((string)token.Value!).StartsWith("end",StringComparison.Ordinal)) { mode=null;continue; }
            if (token.Is("WMode")) { Vertical=lex.Int()!=0; continue; }
            if (token.Keyword("usecmap")) throw new NotSupportedException("Inherited PDF character maps require the named base CMap.");
            if (mode is null || token.Kind!=TokenKind.String) continue;
            int from=Code(token.Bytes.Span);
            var next=lex.Read(false);
            if (mode=="begincodespacerange") { sizes.Add((token.Bytes.Length,from,Code(next.Bytes.Span)));continue; }
            int last=from;
            if (mode is "beginbfrange" or "begincidrange") { last=Code(next.Bytes.Span);next=lex.Read(false); }
            if (next.Value is Token[] values)
                for (int i=0;i<values.Length;i++) ranges.Add((from+i,from+i,Unicode(values[i])));
            else ranges.Add((from,last,next.Kind==TokenKind.Number?next.Integer:Unicode(next)));
        }
    }
    private static int Code(ReadOnlySpan<byte> data)
    {
        if (data.Length is <1 or >4) throw new InvalidDataException("Invalid CMap code length.");
        int n=0;foreach (byte b in data) n=(n<<8)|b;return n;
    }
    private static int Unicode(Token t)
    {
        var s=t.Bytes.Span;
        if (s.Length<2) return -1;
        int a=BinaryPrimitives.ReadUInt16BigEndian(s);
        if (a is >=0xD800 and <=0xDBFF && s.Length>=4) return char.ConvertToUtf32((char)a,(char)BinaryPrimitives.ReadUInt16BigEndian(s[2..]));
        return a;
    }
    internal int Read(ref ReadOnlySpan<byte> src)
    {
        foreach (var (size,low,high) in sizes)
        {
            if (size>src.Length) continue;
            int code=Code(src[..size]);if (code<low||code>high) continue;src=src[size..];return code;
        }
        throw new InvalidDataException("Character outside PDF CMap code space.");
    }
    internal int? Map(int code)
    {
        foreach (var (first,last,value) in ranges) if (code>=first&&code<=last) return value+code-first;
        return null;
    }
}

internal sealed partial class PdfPageRenderer
{
    private void Show(ReadOnlySpan<byte> bytes)
    {
        if (state.TextMode is <0 or >3) throw new NotSupportedException("PDF text clipping is unsupported.");
        if (bytes.IsEmpty) return;
        var map=state.Font??throw new InvalidDataException("Missing PDF text font.");
        var font=cache.Font(map,doc);
        using var glyph=new SKPath();
        while (!bytes.IsEmpty)
        {
            int before=bytes.Length;
            var (code,id,width)=font.Read(ref bytes);
            if (state.TextMode!=3 && (id!=0 || code!=32))
            {
                if (id==0 && code!=32) throw new NotSupportedException($"PDF character {code} has no supported outline.");
                var matrix=font.FontMatrix*Matrix3x2.CreateScale(state.Size*state.Horizontal,state.Size)*
                    Matrix3x2.CreateTranslation(0,state.Rise)*textMatrix*state.Matrix;
                SKPoint Transform(PointF p) { var v=Vector2.Transform(new(p.X,p.Y),matrix);return new(v.X,v.Y); }
                foreach (var s in font.Outline(id).Segments)
                {
                    switch(s.Verb) { case PathVerb.Move:glyph.MoveTo(Transform(s.A));break;case PathVerb.Line:glyph.LineTo(Transform(s.A));break;
                        case PathVerb.Quadratic:glyph.QuadTo(Transform(s.A),Transform(s.B));break;
                        case PathVerb.Cubic:glyph.CubicTo(Transform(s.A),Transform(s.B),Transform(s.C));break;case PathVerb.Close:glyph.Close();break; }
                }
                if (state.TextMode is 0 or 2) Draw(glyph,false);
                if (state.TextMode is 1 or 2) Draw(glyph,true);
                glyph.Reset();
            }
            Advance((float)(width/1000)*state.Size+state.CharSpace+(code==32&&before-bytes.Length==1?state.WordSpace:0));
        }
    }
}
