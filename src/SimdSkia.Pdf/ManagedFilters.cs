using System.Buffers;
using System.Buffers.Binary;
using SimdSkia.Imaging;

namespace SimdSkia.Pdf;

internal static class PdfFilters
{
    private const int Limit = 64 * 1024 * 1024;
    internal static ReadOnlyMemory<byte> Decode(string filter, ReadOnlyMemory<byte> input, PdfMap? parameters, int? expected)
    {
        int Number(string key, int fallback) => parameters is not null && parameters.TryGetValue(key, out var value) ? value.Integer : fallback;
        switch (filter)
        {
            case "ASCII85Decode" or "A85": return Ascii85(input.Span);
            case "ASCIIHexDecode" or "AHx":
                int end = input.Span.IndexOf((byte)'>');
                return PdfLexer.HexString(end < 0 ? input.Span : input.Span[..end]);
            case "RunLengthDecode" or "RL": return RunLength(input.Span);
            case "DCTDecode" or "DCT" or "JPXDecode" or "JBIG2Decode" or "CCITTFaxDecode" or "CCF": return input;
            case "FlateDecode" or "Fl" or "LZWDecode" or "LZW": break;
            default: throw new NotSupportedException($"Unsupported PDF stream filter {filter}.");
        }
        byte[] bytes = filter is "LZWDecode" or "LZW" ? Lzw(input.Span, Number("EarlyChange", 1)) :
            expected is int size && Number("Predictor",1)==1 ? ManagedZlib.Decode(input.Span,size) : ManagedZlib.DecodeBounded(input.Span);
        return ApplyPredictor(bytes,parameters);
    }

    internal static ReadOnlyMemory<byte> ApplyPredictor(byte[] bytes,PdfMap? parameters)
    {
        int Number(string key,int fallback) => parameters is not null && parameters.TryGetValue(key,out var value) ? value.Integer : fallback;
        int predictor = Number("Predictor", 1), colors = Number("Colors", 1), bits = Number("BitsPerComponent", 8), columns = Number("Columns", 1);
        if(predictor<=1)return bytes;
        if(colors is <1 or >32||bits is not (1 or 2 or 4 or 8 or 16)||columns<1)throw new InvalidDataException("Invalid PDF predictor parameters.");
        int row=checked((int)((checked((long)colors*bits*columns)+7)/8)),bpp=Math.Max(1,(colors*bits+7)/8);
        if(predictor==2)
        {
            if(bits!=8)throw new NotSupportedException("TIFF PDF predictor currently requires 8-bit samples.");
            if(bytes.Length%row!=0)throw new InvalidDataException("Truncated TIFF predictor row.");
            for(int start=0;start<bytes.Length;start+=row)for(int x=colors;x<row;x++)bytes[start+x]=unchecked((byte)(bytes[start+x]+bytes[start+x-colors]));return bytes;
        }
        if(predictor is <10 or >15)throw new NotSupportedException("Unknown PDF predictor.");
        if(bytes.Length%(row+1)!=0)throw new InvalidDataException("Truncated PNG predictor row.");
        var result=new byte[checked(bytes.Length/(row+1)*row)];
        for(int y=0;y<result.Length/row;y++)
        {
            int kind=bytes[y*(row+1)];if(kind>4)throw new InvalidDataException("Invalid PNG predictor.");
            for(int x=0;x<row;x++)
            {
                int a=x>=bpp?result[y*row+x-bpp]:0,b=y>0?result[(y-1)*row+x]:0,c=y>0&&x>=bpp?result[(y-1)*row+x-bpp]:0;
                int prediction=kind switch{0=>0,1=>a,2=>b,3=>(a+b)/2,_=>Paeth(a,b,c)};
                result[y*row+x]=unchecked((byte)(bytes[y*(row+1)+1+x]+prediction));
            }
        }
        return result;
    }
    private static int Paeth(int a,int b,int c){int p=a+b-c,pa=Math.Abs(p-a),pb=Math.Abs(p-b),pc=Math.Abs(p-c);return pa<=pb&&pa<=pc?a:pb<=pc?b:c;}

    private static Span<byte> Reserve(ArrayBufferWriter<byte> writer, int count)
    {
        if (count > Limit - writer.WrittenCount) throw new NotSupportedException("PDF filter exceeds the 64 MiB output budget.");
        return writer.GetSpan(count)[..count];
    }

    private static ReadOnlyMemory<byte> Ascii85(ReadOnlySpan<byte> input)
    {
        var output = new ArrayBufferWriter<byte>(Math.Clamp(input.Length, 1, 65536));
        ulong value = 0;
        int digits = 0;
        foreach (byte b in input)
        {
            if (PdfLexer.White(b)) continue;
            if (b == '~') break;
            if (b == 'z' && digits == 0) { Reserve(output, 4).Clear(); output.Advance(4); continue; }
            if (b is < 33 or > 117) throw new InvalidDataException("Invalid ASCII85 character.");
            value = value * 85 + b - 33u;
            if (++digits == 5)
            {
                BinaryPrimitives.WriteUInt32BigEndian(Reserve(output, 4), checked((uint)value));
                output.Advance(4); digits = 0; value = 0;
            }
        }
        if (digits == 1) throw new InvalidDataException("Invalid ASCII85 tail.");
        if (digits > 1)
        {
            for (int i = digits; i < 5; i++) value = value * 85 + 84;
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(tail, checked((uint)value));
            tail[..(digits-1)].CopyTo(Reserve(output, digits-1)); output.Advance(digits-1);
        }
        return output.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> RunLength(ReadOnlySpan<byte> input)
    {
        var output = new ArrayBufferWriter<byte>();
        for (int i = 0; i < input.Length;)
        {
            int length = input[i++];
            if (length == 128) return output.WrittenMemory;
            int n = length < 128 ? length + 1 : 257 - length;
            var target = Reserve(output, n);
            if (length < 128) { input.Slice(i, n).CopyTo(target); i += n; }
            else target.Fill(input[i++]);
            output.Advance(n);
        }
        throw new InvalidDataException("Missing PDF RunLength end marker.");
    }

    private static byte[] Lzw(ReadOnlySpan<byte> source, int early)
    {
        if (early is not (0 or 1)) throw new InvalidDataException("Invalid PDF LZW EarlyChange.");
        Span<ushort> prefix = stackalloc ushort[4096];
        Span<byte> suffix = stackalloc byte[4096], stack = stackalloc byte[4097];
        var output = new ArrayBufferWriter<byte>();
        int width = 9, next = 258, previous = -1, first = 0;
        for (long bit = 0; bit + width <= (long)source.Length * 8;)
        {
            int code = 0;
            for (int i = 0; i < width; i++, bit++) code = (code << 1) | ((source[(int)(bit >> 3)] >> (7 - (int)(bit & 7))) & 1);
            if (code == 257) return output.WrittenSpan.ToArray();
            if (code == 256) { width = 9; next = 258; previous = -1; continue; }
            if (code > next || (code == next && previous < 0)) throw new InvalidDataException("Invalid PDF LZW code.");
            int at = 0, current = code;
            if (code == next) { stack[at++] = (byte)first; current = previous; }
            while (current >= 258) { stack[at++] = suffix[current]; current = prefix[current]; }
            first = current;
            stack[at++] = (byte)first;
            var span = Reserve(output, at);
            for (int i = 0; i < at; i++) span[i] = stack[at-1-i];
            output.Advance(at);
            if (previous >= 0 && next < 4096)
            {
                prefix[next] = (ushort)previous; suffix[next++] = (byte)first;
                if (width < 12 && next + early == (1 << width)) width++;
            }
            previous = code;
        }
        throw new InvalidDataException("Missing PDF LZW end marker.");
    }
}
