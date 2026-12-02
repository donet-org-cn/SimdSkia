using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SimdSkia.Pdf;

// Compact Font Format 1 (Adobe TN 5176) and Type 2 charstrings (TN 5177).
internal sealed class CffFont
{
    private readonly ReadOnlyMemory<byte> data;
    private readonly ReadOnlyMemory<byte>[] glyphs, globals, strings;
    private readonly ReadOnlyMemory<byte>[][] locals;
    private readonly int[] fd, charset, encoding = new int[256];
    private readonly Dictionary<int,PathGeometry> outlines = [];
    private Dictionary<string,int>? glyphByName;
    private Dictionary<int,int>? glyphByCid;
    internal Matrix3x2 Matrix { get; }
    internal int Count => glyphs.Length;
    private static ushort U16(ReadOnlySpan<byte> s,int p) => BinaryPrimitives.ReadUInt16BigEndian(s[p..]);
    internal CffFont(ReadOnlyMemory<byte> program)
    {
        if (program.Span.StartsWith("OTTO"u8))
        {
            int count=U16(program.Span,4);
            for (int i=0;i<count;i++)
            {
                var rec=program.Span[(12+16*i)..];
                if (!rec.StartsWith("CFF "u8)) continue;
                program=program.Slice(BinaryPrimitives.ReadInt32BigEndian(rec[8..]),BinaryPrimitives.ReadInt32BigEndian(rec[12..])); break;
            }
        }
        data=program;
        if (data.Length<4 || data.Span[0]!=1) throw new NotSupportedException("Expected a CFF1 font program.");
        int p=data.Span[2];
        Index(ref p);var top=Dict(Index(ref p)[0].Span);strings=Index(ref p);globals=Index(ref p);
        int pos=(int)top[17][0];glyphs=Index(ref pos);fd=new int[Count];charset=new int[Count];
        Matrix=top.TryGetValue(1207,out var m)?new((float)m[0],(float)m[1],(float)m[2],(float)m[3],(float)m[4],(float)m[5]):Matrix3x2.CreateScale(.001f);
        int charPos=top.TryGetValue(15,out var c)?(int)c[0]:0;
        if (charPos<=2)
        {
            for (int i=1;i<Count;i++) charset[i]=charPos switch { 0 when i<229=>i,1=>PdfGlyphNames.Expert[i],2=>PdfGlyphNames.ExpertSubset[i],_=>throw new InvalidDataException("Invalid CFF charset.") };
        }
        else
        {
            var s=data.Span;int format=s[charPos++];
            for (int i=1;i<Count;)
            {
                int id=U16(s,charPos);charPos+=2;
                int n=format switch { 0=>0,1=>s[charPos++],2=>NextU16(s,ref charPos),_=>throw new InvalidDataException("Invalid CFF charset format.") };
                for (int j=0;j<=n;j++) charset[i++]=id+j;
            }
        }
        if (top.TryGetValue(1236,out var array))
        {
            pos=(int)array[0];var dicts=Index(ref pos);
            locals=new ReadOnlyMemory<byte>[dicts.Length][];
            for (int i=0; i<dicts.Length; i++)
            {
                var dictionary=Dict(dicts[i].Span);
                if (dictionary.TryGetValue(1207,out var transform) && !transform.AsSpan().SequenceEqual([1d,0,0,1,0,0]))
                    throw new NotSupportedException("CFF per-subfont transformation requires a separate glyph matrix.");
                locals[i]=Local(dictionary);
            }
            pos=(int)top[1237][0];
            int fmt=data.Span[pos++];
            if (fmt==0) for(int i=0;i<Count;i++) fd[i]=data.Span[pos++];
            else if (fmt==3)
            {
                int ranges=NextU16(data.Span,ref pos),from=NextU16(data.Span,ref pos);
                for(int j=0;j<ranges;j++)
                {
                    int slot=data.Span[pos++],to=NextU16(data.Span,ref pos);
                    Array.Fill(fd,slot,from,to-from);from=to;
                }
            }
            else throw new NotSupportedException("Unsupported CFF FDSelect format.");
        }
        else locals=[Local(top)];
        if (!top.ContainsKey(1230)) ReadEncoding(top.TryGetValue(16,out var e)?(int)e[0]:0);
    }
    private static int NextU16(ReadOnlySpan<byte> s,ref int p) { int n=U16(s,p);p+=2;return n; }
    private ReadOnlyMemory<byte>[] Index(ref int p)
    {
        var s=data.Span;int count=NextU16(s,ref p);
        if(count==0)return [];
        int width=s[p++];if(width is <1 or >4)throw new InvalidDataException("Invalid CFF offset size.");
        int basePos=checked(p+(count+1)*width-1);
        int Offset(ReadOnlySpan<byte> bytes,ref int at)
        {
            int n=0;for(int i=0;i<width;i++)n=checked(256*n+bytes[at++]);return n;
        }
        int from=Offset(s,ref p);if(from!=1)throw new InvalidDataException("Invalid initial CFF offset.");
        var entries=new ReadOnlyMemory<byte>[count];
        for(int i=0;i<count;i++){int to=Offset(s,ref p);entries[i]=data.Slice(checked(basePos+from),to-from);from=to;}
        p=checked(basePos+from);return entries;
    }
    private ReadOnlyMemory<byte>[] Local(Dictionary<int,double[]> dict)
    {
        if (!dict.TryGetValue(18,out var priv)) return [];
        int start=(int)priv[1];
        var d=Dict(data.Span.Slice(start,(int)priv[0]));
        if (!d.TryGetValue(19,out var sub)) return [];
        int pos=checked(start+(int)sub[0]);return Index(ref pos);
    }
    private static Dictionary<int,double[]> Dict(ReadOnlySpan<byte> data)
    {
        var result=new Dictionary<int,double[]>();var args=new List<double>();
        for(int p=0;p<data.Length;)
        {
            int b=data[p++];
            if (b is 28 or 29 or 30 || b>=32){args.Add(Number(data,ref p,b,true));continue;}
            int op=b==12?1200+data[p++]:b;result[op]=args.ToArray();args.Clear();
        }
        return result;
    }
    private static double Number(ReadOnlySpan<byte> s,ref int p,int b,bool dict)
    {
        if (b==28){int n=BinaryPrimitives.ReadInt16BigEndian(s[p..]);p+=2;return n;}
        if (dict && b==29 || !dict && b==255){int n=BinaryPrimitives.ReadInt32BigEndian(s[p..]);p+=4;return dict?n:n/65536d;}
        if (dict && b==30)
        {
            var str=new StringBuilder();
            while (p<s.Length)
            {
                int v=s[p++];
                for(int shift=4;shift>=0;shift-=4)
                {
                    int digit=(v>>shift)&15;
                    if(digit==15)return double.Parse(str.ToString(),CultureInfo.InvariantCulture);
                    str.Append(digit switch { <10=>((char)('0'+digit)).ToString(),10=>".",11=>"E",12=>"E-",14=>"-",_=>throw new InvalidDataException("Invalid CFF real.") });
                }
                if(str.Length>64)throw new InvalidDataException("Invalid CFF real.");
            }
        }
        if(b is >=32 and <=246)return b-139;
        if(b is >=247 and <=250)return (b-247)*256+s[p++]+108;
        if(b is >=251 and <=254)return -(b-251)*256-s[p++]-108;
        throw new InvalidDataException("Invalid CFF operand.");
    }
    private string Name(int sid) => sid<PdfGlyphNames.Standard.Length?PdfGlyphNames.Standard[sid]:
        Encoding.ASCII.GetString(strings[sid-PdfGlyphNames.Standard.Length].Span);
    internal int ByName(string name)
    {
        if (glyphByName is null)
        {
            glyphByName=new(charset.Length,StringComparer.Ordinal);
            for (int i=0;i<charset.Length;i++) glyphByName.TryAdd(Name(charset[i]),i);
        }
        return glyphByName.GetValueOrDefault(name);
    }
    internal int ByCid(int cid)
    {
        if (glyphByCid is null)
        {
            glyphByCid=new(charset.Length);
            for (int i=0;i<charset.Length;i++) glyphByCid.TryAdd(charset[i],i);
        }
        return glyphByCid.GetValueOrDefault(cid);
    }
    internal int ByCode(int code) => encoding[code];
    private void ReadEncoding(int pos)
    {
        if(pos==0) { for(int i=0;i<256;i++)encoding[i]=ByName(PdfGlyphNames.StandardEncoding[i]);return; }
        if(pos==1) { for(int i=0;i<256;i++)encoding[i]=ByCid(PdfGlyphNames.ExpertEncoding[i]);return; }
        int format=data.Span[pos++],n=data.Span[pos++],glyph=1;
        for(int i=0;i<n;i++)
        {
            int code=data.Span[pos++],left=(format&127) switch{0=>0,1=>data.Span[pos++],_=>throw new InvalidDataException("Invalid CFF encoding.")};
            for(int j=0;j<=left;j++) encoding[code+j]=glyph++;
        }
        if((format&128)!=0)
        {
            n=data.Span[pos++];for(int i=0;i<n;i++){int code=data.Span[pos++];encoding[code]=ByCid(NextU16(data.Span,ref pos));}
        }
    }
    internal PathGeometry Outline(int glyph) => Outline(glyph,0);
    private PathGeometry Outline(int glyph,int depth)
    {
        if(depth>8)throw new InvalidDataException("Nested CFF composite glyph.");
        if(outlines.TryGetValue(glyph,out var path))return path;
        var chars=new CharString(this,locals[fd[glyph]],depth);chars.Run(glyphs[glyph].Span,0);path=new(chars.Segments);
        if(outlines.Count>=128)outlines.Clear();
        if(chars.Segments.Count<=1024)outlines[glyph]=path;
        return path;
    }
    private sealed class CharString(CffFont font,ReadOnlyMemory<byte>[] local,int glyphDepth)
    {
        internal readonly List<PathSegment> Segments=[];
        private readonly double[] stack=new double[48], transient=new double[32];
        private int n,hints,operations;
        private double x,y;
        private bool open;
        private void Close(){if(open)Segments.Add(new(PathVerb.Close,default));open=false;}
        private PointF Shift(double dx,double dy){x+=dx;y+=dy;return new((float)x,(float)y);}
        private void Move(double dx,double dy){Close();Segments.Add(new(PathVerb.Move,Shift(dx,dy)));open=true;}
        private void Line(double dx,double dy)=>Segments.Add(new(PathVerb.Line,Shift(dx,dy)));
        private void Curve(double a,double b,double c,double d,double e,double f)=>Segments.Add(new(PathVerb.Cubic,Shift(a,b),Shift(c,d),Shift(e,f)));
        private double Pop()=>stack[--n];
        private void Push(double v)=>stack[n++]=v;
        internal bool Run(ReadOnlySpan<byte> s,int depth)
        {
            if(depth>16)throw new InvalidDataException("CFF subroutine nesting limit.");
            for(int p=0;p<s.Length;)
            {
                if(++operations>100000)throw new InvalidDataException("CFF glyph operation limit.");
                int op=s[p++],i=0;
                if(op==28 || op>=32){Push(Number(s,ref p,op,false));continue;}
                switch(op)
                {
                    case 1 or 3 or 18 or 23 or 19 or 20:
                        hints+=n/2;if(op is 19 or 20)p=checked(p+(hints+7)/8);break;
                    case 4: Move(0,stack[n-1]);break;
                    case 21: Move(stack[n-2],stack[n-1]);break;
                    case 22: Move(stack[n-1],0);break;
                    case 5: while(i<n){Line(stack[i],stack[i+1]);i+=2;}break;
                    case 6 or 7:
                        for(bool h=op==6;i<n;i++,h=!h) Line(h?stack[i]:0,h?0:stack[i]);break;
                    case 8 or 24:
                        while(i+6<=n){Curve(stack[i],stack[i+1],stack[i+2],stack[i+3],stack[i+4],stack[i+5]);i+=6;}
                        if(op==24)Line(stack[i],stack[i+1]);break;
                    case 25:
                        while(i+6<n){Line(stack[i],stack[i+1]);i+=2;}
                        Curve(stack[i],stack[i+1],stack[i+2],stack[i+3],stack[i+4],stack[i+5]);break;
                    case 26 or 27:
                        double extra=(n&1)==0?0:stack[i++];
                        while(i<n)
                        {
                            if(op==26)Curve(extra,stack[i],stack[i+1],stack[i+2],0,stack[i+3]);
                            else Curve(stack[i],extra,stack[i+1],stack[i+2],stack[i+3],0);
                            extra=0;i+=4;
                        }
                        break;
                    case 30 or 31:
                        for(bool h=op==31;i<n;h=!h)
                        {
                            double tail=n-i==5?stack[i+4]:0;
                            if(h)Curve(stack[i],0,stack[i+1],stack[i+2],tail,stack[i+3]);
                            else Curve(0,stack[i],stack[i+1],stack[i+2],stack[i+3],tail);
                            i+=n-i==5?5:4;
                        }
                        break;
                    case 10 or 29:
                        var subs=op==10?local:font.globals;
                        int idx=(int)Pop()+(subs.Length<1240?107:subs.Length<33900?1131:32768);
                        if(Run(subs[idx].Span,depth+1))return true;
                        continue;
                    case 11:return false;
                    case 14:
                        Close();
                        if(n is 4 or 5)
                        {
                            var basePath=font.Outline(font.ByName(PdfGlyphNames.StandardEncoding[(int)stack[n-2]]),glyphDepth+1);
                            var accent=font.Outline(font.ByName(PdfGlyphNames.StandardEncoding[(int)stack[n-1]]),glyphDepth+1);
                            basePath.AppendTransformedTo(Segments,Matrix3.Identity);
                            accent.AppendTransformedTo(Segments,new(1,0,(float)stack[n-4],0,1,(float)stack[n-3],0,0,1));
                        }
                        return true;
                    case 12: Escape(s[p++]);continue;
                    default:throw new NotSupportedException($"Unsupported CFF charstring operator {op}.");
                }
                n=0;
            }
            return false;
        }
        private void Escape(int op)
        {
            double a,b;
            switch(op)
            {
                case 0:break;
                case 3 or 4 or 10 or 11 or 12 or 15 or 24:
                    b=Pop();a=Pop();Push(op switch{3=>a!=0&&b!=0?1:0,4=>a!=0||b!=0?1:0,10=>a+b,11=>a-b,12=>a/b,15=>a==b?1:0,_=>a*b});return;
                case 5:Push(Pop()==0?1:0);return; case 9:Push(Math.Abs(Pop()));return; case 14:Push(-Pop());return;
                case 18:Pop();return;case 20:int pos=(int)Pop();transient[pos]=Pop();return;case 21:Push(transient[(int)Pop()]);return;
                case 22:b=Pop();a=Pop();double s2=Pop(),s1=Pop();Push(a<=b?s1:s2);return;
                case 23:Push(.5);return;case 26:Push(Math.Sqrt(Pop()));return;
                case 27:Push(stack[n-1]);return;case 28:(stack[n-2],stack[n-1])=(stack[n-1],stack[n-2]);return;
                case 29:int idx=(int)Pop();Push(stack[n-1-Math.Clamp(idx,0,n-1)]);return;
                case 30:int shift=(int)Pop(),count=(int)Pop();if(count<1||count>n)throw new InvalidDataException("Invalid CFF roll.");
                    var range=stack.AsSpan(n-count,count);shift=((shift%count)+count)%count;range.Reverse();range[..shift].Reverse();range[shift..].Reverse();return;
                case 34:Curve(stack[0],0,stack[1],stack[2],stack[3],0);Curve(stack[4],0,stack[5],-stack[2],stack[6],0);break;
                case 35:Curve(stack[0],stack[1],stack[2],stack[3],stack[4],stack[5]);Curve(stack[6],stack[7],stack[8],stack[9],stack[10],stack[11]);break;
                case 36:Curve(stack[0],stack[1],stack[2],stack[3],stack[4],0);Curve(stack[5],0,stack[6],stack[7],stack[8],-stack[1]-stack[3]-stack[7]);break;
                case 37:
                    a=stack[0]+stack[2]+stack[4]+stack[6]+stack[8];b=stack[1]+stack[3]+stack[5]+stack[7]+stack[9];
                    Curve(stack[0],stack[1],stack[2],stack[3],stack[4],stack[5]);
                    Curve(stack[6],stack[7],stack[8],stack[9],Math.Abs(a)>Math.Abs(b)?stack[10]:-a,Math.Abs(a)>Math.Abs(b)?-b:stack[10]);break;
                default:throw new NotSupportedException($"Unsupported CFF charstring escape {op}.");
            }
            n=0;
        }
    }
}
