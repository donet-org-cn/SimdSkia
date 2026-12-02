using SkiaSharp;

namespace SimdSkia.Pdf;

internal sealed class PdfRenderResources : IDisposable
{
    private readonly Dictionary<PdfMap, (SKImage Image, int Bytes)> images = [];
    private readonly Queue<PdfMap> order = [];
    private int bytes;
    private readonly Dictionary<PdfMap, PdfFont> fonts = [];
    internal PdfFont Font(PdfMap map, PdfObjects doc)
    {
        if (fonts.TryGetValue(map,out var font)) return font;
        font = new PdfFont(doc,map);
        if (fonts.Count >= 8) fonts.Clear();
        if (font.ProgramBytes <= 2 * 1024 * 1024) fonts.Add(map,font);
        return font;
    }
    internal SKImage? Find(PdfMap key) => images.GetValueOrDefault(key).Image;
    internal bool Keep(PdfMap key, SKImage image)
    {
        const int limit = 4*1024*1024;
        int size = checked(image.Width * image.Height * 4);
        if (size > limit) return false;
        while (order.Count >= 32 || bytes + size > limit)
        {
            images.Remove(order.Dequeue(), out var old);
            old.Image.Dispose(); bytes -= old.Bytes;
        }
        images.Add(key,(image,size)); order.Enqueue(key); bytes+=size;
        return true;
    }
    public void Dispose()
    {
        foreach (var entry in images.Values) entry.Image.Dispose();
        images.Clear(); order.Clear(); fonts.Clear(); bytes=0;
    }
}

internal sealed partial class PdfPageRenderer
{
    private void Image(PdfMap image, PdfMap? resources, bool inline = false)
    {
        if (image.ContainsKey("OC")) throw new NotSupportedException("Optional PDF images require visibility configuration.");
        // A stencil takes the current nonstroking color. Named color spaces
        // may also resolve differently in distinct resource dictionaries.
        var colorSpace=doc.Resolve(image.Get("ColorSpace"));
        bool reusable=!inline && !image.Get("ImageMask").Keyword("true") &&
            (colorSpace.Is("DeviceRGB") || colorSpace.Is("DeviceGray"));
        var pixels = reusable ? cache.Find(image) : null;
        bool owns = false;
        if (pixels is null)
        {
            using var bitmap=DecodeImage(image,resources,0);
            bitmap.SetImmutable();
            pixels=SKImage.FromBitmap(bitmap);
            owns=!reusable || !cache.Keep(image,pixels);
        }
        int save=canvas.Save();
        try
        {
            canvas.Concat(Skia(state.Matrix)); canvas.Translate(0,1); canvas.Scale(1f/pixels.Width,-1f/pixels.Height);
            paint.Style=SKPaintStyle.Fill; paint.Color=SKColors.White.WithAlpha(Channel(state.FillAlpha));
            canvas.DrawImage(pixels,0,0,new SKSamplingOptions(image.Get("Interpolate").Keyword("true")?SKFilterMode.Linear:SKFilterMode.Nearest),paint);
        }
        finally { canvas.RestoreToCount(save); if (owns) pixels.Dispose(); }
    }

    private SKBitmap DecodeImage(PdfMap image, PdfMap? resources, int depth)
    {
        if (depth > 16) throw new NotSupportedException("PDF image mask nesting exceeds 16.");
        int w=doc.Resolve(image.Get("Width")).Integer,h=doc.Resolve(image.Get("Height")).Integer;
        if (w<=0 || h<=0 || (long)w*h>16*1024*1024) throw new NotSupportedException("PDF image exceeds the pixel budget.");
        var remap = doc.Resolve(image.Get("Decode")).Value as Token[];
        var mask=doc.Resolve(image.Get("SMask"));
        if (mask.Kind==TokenKind.Null) mask=doc.Resolve(image.Get("Mask"));
        if (mask.Kind==TokenKind.Array) throw new NotSupportedException("PDF color-key image masks require color mapping.");
        var filters=doc.Resolve(image.Get("Filter"));
        var lastFilter = filters.Value is Token[] list && list.Length>0 ? doc.Resolve(list[^1]) : filters;
        bool compressedImage = lastFilter.Is("DCTDecode") || lastFilter.Is("DCT") || lastFilter.Is("JPXDecode");
        var raw=doc.Decode(image);
        if (lastFilter.Is("JBIG2Decode") || lastFilter.Is("CCITTFaxDecode") || lastFilter.Is("CCF"))
        {
            var parms=doc.Resolve(image.Get("DecodeParms"));
            if (parms.Value is Token[] parameters && parameters.Length>0) parms=doc.Resolve(parameters[^1]);
            if (lastFilter.Is("JBIG2Decode"))
            {
                var globals=doc.Resolve((parms.Value as PdfMap)?.Get("JBIG2Globals") ?? default);
                var globalBytes=globals.Value is PdfMap shared?doc.Decode(shared):default;
                var mono=Sdcb.SimdCodecs.Jbig2.Jbig2Decoder.Decode(raw.Span,globalBytes.Span,w,h);
                raw=PackedSamples(mono.Bits,w,h,0);
            }
            else raw=DecodeFax(raw,w,h,parms.Value as PdfMap);
        }
        SKBitmap bitmap;
        if (compressedImage)
        {
            if (remap is { Length:>0 }) throw new NotSupportedException("Encoded image Decode remapping requires color management.");
            if (!Sdcb.SimdCodecs.ImageCodecs.TryReadInfo(raw.Span,out var info) || info.Width!=w || info.Height!=h)
                throw new InvalidDataException("PDF and encoded image dimensions disagree.");
            bitmap=SKBitmap.Decode(raw.Span,new SKImageInfo(w,h,SKColorType.Rgba8888,SKAlphaType.Unpremul))
                ?? throw new InvalidDataException("PDF image decoding failed.");
        }
        else
        {
            bool stencil=image.Get("ImageMask").Keyword("true");
            var color = doc.Resolve(image.Get("ColorSpace"));
            int components=stencil?1:Components(color,resources);
            int bits=doc.Resolve(image.GetValueOrDefault("BitsPerComponent",new(TokenKind.Number,null,1))).Integer;
            if (bits is not (1 or 2 or 4 or 8 or 16)) throw new NotSupportedException("Unsupported PDF image bit depth.");
            int stride=checked((w*components*bits+7)/8);
            if ((long)stride*h!=raw.Length || remap is not null && remap.Length!=components*2) throw new InvalidDataException("Invalid PDF image samples.");
            bitmap=new(new SKImageInfo(w,h,SKColorType.Rgba8888,SKAlphaType.Unpremul));
            try { Samples(raw.Span,bitmap.GetPixelSpan(),w,h,stride,components,bits,stencil,remap); }
            catch { bitmap.Dispose(); throw; }
        }
        try
        {
            if (mask.Value is PdfMap maskMap)
            {
                if (maskMap.ContainsKey("Matte")) throw new NotSupportedException("PDF Matte requires unmatting.");
                using var alpha=DecodeImage(maskMap,resources,depth+1);
                var dest=bitmap.GetPixelSpan(); var src=alpha.GetPixelSpan();
                int component=maskMap.Get("ImageMask").Keyword("true")?3:0;
                for (int y=0;y<h;y++)
                {
                    var row=src.Slice((int)((long)y*alpha.Height/h)*alpha.RowBytes,alpha.RowBytes);
                    for (int x=0;x<w;x++)
                    {
                        ref byte a=ref dest[y*bitmap.RowBytes+x*4+3];
                        a=PixelBuffer.Multiply(a,row[(int)((long)x*alpha.Width/w)*4+component]);
                    }
                }
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
    private int Components(Token color,PdfMap? resources)
    {
        if (!color.Is("DeviceGray")&&!color.Is("DeviceRGB") && color.Kind==TokenKind.Name && resources?.Get("ColorSpace") is { } definitions &&
            doc.Resolve(definitions).Value is PdfMap names) color=doc.Resolve(names.Get(color.Name));
        return color.Is("DeviceGray")?1:color.Is("DeviceRGB")?3:throw new NotSupportedException("PDF images require DeviceGray or DeviceRGB.");
    }
    private static byte[] PackedSamples(ReadOnlySpan<byte> pixels,int width,int height,byte one)
    {
        int stride=(width+7)/8;
        var result=new byte[stride*height];
        for(int y=0;y<height;y++)for(int x=0;x<width;x++)
            if(pixels[y*width+x]==one)result[y*stride+(x>>3)]|=(byte)(128>>(x&7));
        return result;
    }
    private static ReadOnlyMemory<byte> DecodeFax(ReadOnlyMemory<byte> raw,int width,int height,PdfMap? parms)
    {
        int Int(string key,int fallback)=>parms is not null && parms.TryGetValue(key,out var value)?value.Integer:fallback;
        int k=Int("K",0), columns=Int("Columns",1728), rows=Int("Rows",0);
        if(columns!=width || rows!=0 && rows!=height)throw new NotSupportedException("CCITT output dimensions differ from the image dictionary.");
        bool align=parms?.Get("EncodedByteAlign").Keyword("true")==true;
        bool eol=parms?.Get("EndOfLine").Keyword("true")==true || raw.Length>=2 && raw.Span[0]==0 && raw.Span[1]<32;
        int compression=k<0?4:k>0||eol?3:2;
        if(compression==2 && !align && rows!=1 && height!=1)throw new NotSupportedException("Unaligned CCITT 1D rows without EOL markers are unsupported.");
        // Expose the PDF strip to the managed TIFF decoder using a single-strip
        // TIFF header. No external native fax codec is needed.
        const int entries=10, offset=8+2+entries*12+4;
        var tiff=new byte[checked(offset+raw.Length)];
        void Short(int p,int value)=>System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(p),(ushort)value);
        void Long(int p,int value)=>System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(tiff.AsSpan(p),value);
        int at=10;
        void Tag(int id,int type,int value){Short(at,id);Short(at+2,type);Long(at+4,1);Long(at+8,value);at+=12;}
        tiff[0]=tiff[1]=(byte)'I';Short(2,42);Long(4,8);Short(8,entries);
        Tag(256,4,width);Tag(257,4,height);Tag(258,3,1);Tag(259,3,compression);Tag(262,3,0);
        Tag(273,4,offset);Tag(277,3,1);Tag(278,4,height);Tag(279,4,raw.Length);Tag(292,4,(k>0?1:0)|(align?4:0));
        raw.Span.CopyTo(tiff.AsSpan(offset));
        var gray=new byte[checked(width*height)];
        if(!Sdcb.SimdCodecs.ImageCodecs.TryDecodeInto(tiff,gray,width,Sdcb.SimdCodecs.Abstractions.PixelFormat.Gray8))
            throw new InvalidDataException("Invalid PDF CCITT image.");
        return PackedSamples(gray,width,height,parms?.Get("BlackIs1").Keyword("true")==true?(byte)0:(byte)255);
    }
    private void Samples(ReadOnlySpan<byte> src,Span<byte> dst,int w,int h,int stride,int components,int bits,bool stencil,Token[]? remap)
    {
        if (bits==8 && !stencil && remap is null)
        {
            for (int i=0,j=0; i<dst.Length; i+=4,j+=components)
            {
                dst[i]=src[j]; dst[i+1]=src[components==1?j:j+1]; dst[i+2]=src[components==1?j:j+2]; dst[i+3]=255;
            }
            return;
        }
        Span<double> low=stackalloc double[3], scale=stackalloc double[3];
        for (int c=0;c<components;c++)
        {
            low[c]=remap is null?0:remap[2*c].Real;
            scale[c]=((remap is null?1:remap[2*c+1].Real)-low[c])/((1<<bits)-1);
        }
        for (int y=0;y<h;y++)
        {
            var row=src.Slice(y*stride,stride);
            for (int x=0;x<w;x++)
            {
                int target=(y*w+x)*4;
                for (int c=0;c<components;c++)
                {
                    int bit=(x*components+c)*bits;
                    int sample=bits switch { 16 => row[bit/8]*256+row[bit/8+1], 8 => row[bit/8], _ => (row[bit/8]>>(8-bits-(bit&7)))&((1<<bits)-1) };
                    dst[target+c]=Channel(low[c]+sample*scale[c]);
                }
                byte gray=dst[target];
                if (stencil) { dst[target]=state.Fill.Red;dst[target+1]=state.Fill.Green;dst[target+2]=state.Fill.Blue;dst[target+3]=(byte)(255-gray); }
                else { if (components==1) dst[target+1]=dst[target+2]=gray; dst[target+3]=255; }
            }
        }
    }
    private void InlineImage(PdfLexer lexer,PdfMap? resources)
    {
        var map=new PdfMap();
        while (!lexer.Eat("ID"u8))
        {
            string key=lexer.Read(false).Name switch { "BPC"=>"BitsPerComponent","CS"=>"ColorSpace","D"=>"Decode","DP"=>"DecodeParms","F"=>"Filter",
                "H"=>"Height","IM"=>"ImageMask","I"=>"Interpolate","W"=>"Width",var k=>k };
            var value=lexer.Read(false);
            if (key=="ColorSpace" && value.Kind==TokenKind.Name)
                value=new(TokenKind.Name,value.Name switch { "G"=>"DeviceGray","RGB"=>"DeviceRGB","CMYK"=>"DeviceCMYK",var name=>name });
            map[key]=value;
        }
        map["Subtype"]=new(TokenKind.Name,"Image");
        var span=lexer.Data.Span;
        int start=lexer.Position;
        if (start==span.Length || !PdfLexer.White(span[start])) throw new InvalidDataException("Invalid PDF inline image header.");
        if (span[start++]==13 && start<span.Length && span[start]==10) start++;
        if (!map.ContainsKey("Filter"))
        {
            int n=map.Get("ImageMask").Keyword("true")?1:Components(map.Get("ColorSpace"),resources);
            int bits=map.GetValueOrDefault("BitsPerComponent",new(TokenKind.Number,null,1)).Integer;
            int length=checked((int)((checked((long)map.Get("Width").Integer*n*bits)+7)/8*map.Get("Height").Integer));
            map.Stream=lexer.Data.Slice(start,length); lexer.Position=start+length;
        }
        else if (map.Get("Length") is {Kind:TokenKind.Number} declaredLength)
        {
            map.Stream=lexer.Data.Slice(start,declaredLength.Integer);
            lexer.Position=start+declaredLength.Integer;
        }
        else
        {
            var filters=map.Get("Filter");
            var first=filters.Value is Token[] chain ? chain[0] : filters;
            var payload=span[start..];
            if (first.Is("FlateDecode") || first.Is("Fl"))
            {
                var bytes=Imaging.ManagedZlib.DecodeMember(payload,out int consumed);
                var parms=map.Get("DecodeParms");
                var firstParms=parms.Value is Token[] parameters ? parameters[0] : parms;
                map.Stream=PdfFilters.ApplyPredictor(bytes, firstParms.Value as PdfMap);
                DropFirstFilter(map,"Filter",filters);
                DropFirstFilter(map,"DecodeParms",parms);
                lexer.Position=start+consumed;
            }
            else if (InlineEncodedLength(first.Name,payload) is int encodedLength)
            {
                map.Stream=lexer.Data.Slice(start,encodedLength);
                lexer.Position=start+encodedLength;
            }
            else
            {
                int p=start;
                while (true)
                {
                    int found=span[p..].IndexOf("EI"u8);
                    if (found<0) throw new InvalidDataException("Unterminated PDF inline image.");
                    p+=found;
                    if (p>start && PdfLexer.White(span[p-1]) && (p+2==span.Length || PdfLexer.White(span[p+2])))
                    {
                        int end=p-1;
                        if (span[end]==10 && end>start && span[end-1]==13) end--;
                        if (first.Is("DCT") || first.Is("DCTDecode"))
                        {
                            while (end>start && PdfLexer.White(span[end-1])) end--;
                            if (end-start<2 || span[end-2]!=0xff || span[end-1]!=0xd9) { p+=2;continue; }
                        }
                        map.Stream=lexer.Data[start..end]; lexer.Position=p; break;
                    }
                    p+=2;
                }
            }
        }
        if (!lexer.Eat("EI"u8)) throw new InvalidDataException("Invalid PDF inline image length.");
        Image(map,resources,true);
    }

    private static void DropFirstFilter(PdfMap map,string key,Token value)
    {
        if (value.Value is Token[] { Length:>1 } filters) map[key]=new(TokenKind.Array,filters[1..]);
        else map.Remove(key);
    }

    private static int? InlineEncodedLength(string filter,ReadOnlySpan<byte> data)
    {
        if (filter is "ASCII85Decode" or "A85" or "ASCIIHexDecode" or "AHx")
        {
            ReadOnlySpan<byte> marker=filter is "A85" or "ASCII85Decode" ? "~>"u8 : ">"u8;
            int end=data.IndexOf(marker);
            return end<0 ? throw new InvalidDataException("Unterminated PDF inline text encoding.") : end+marker.Length;
        }
        if (filter is "RunLengthDecode" or "RL")
        {
            for (int i=0;i<data.Length;)
            {
                int length=data[i++];
                if (length==128) return i;
                i+=length<=127 ? length+1 : 1;
            }
            throw new InvalidDataException("Unterminated PDF inline run-length image.");
        }
        return null;
    }
}
