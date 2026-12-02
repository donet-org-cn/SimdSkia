using System.Numerics;
using SkiaSharp;

namespace SimdSkia.Pdf;

internal sealed partial class PdfPageRenderer(PdfObjects doc, PdfRenderResources cache, SKCanvas canvas) : IDisposable
{
    private struct Graphics()
    {
        internal Matrix3x2 Matrix = Matrix3x2.Identity;
        internal SKColor Fill = SKColors.Black, Stroke = SKColors.Black;
        internal string FillSpace = "DeviceGray", StrokeSpace = "DeviceGray";
        internal float FillAlpha = 1, StrokeAlpha = 1, Width = 1, Miter = 10;
        internal SKStrokeCap Cap;
        internal SKStrokeJoin Join;
        internal bool Dashed;
        internal PdfMap? Font;
        internal float Size, CharSpace, WordSpace, Leading, Rise, Horizontal = 1;
        internal int TextMode;
    }
    private Graphics state = new();
    private readonly Stack<Graphics> states = [];
    private SKPath path = new();
    private readonly SKPaint paint = new() { IsAntialias = true };
    private Vector2 last, start;
    private SKPathFillType? clip;
    private Matrix3x2 textMatrix, textLine;
    private int marked, compatibility;
    private readonly HashSet<PdfMap> forms = [];
    private static Matrix3x2 Matrix(ReadOnlySpan<Token> v) =>
        new((float)v[0].Real, (float)v[1].Real, (float)v[2].Real, (float)v[3].Real, (float)v[4].Real, (float)v[5].Real);
    private static SKMatrix Skia(Matrix3x2 m) => new() { ScaleX=m.M11, SkewX=m.M21, TransX=m.M31,
        SkewY=m.M12, ScaleY=m.M22, TransY=m.M32, Persp2=1 };
    private static byte Channel(double x) => (byte)Math.Clamp(Math.Round(255*x), 0, 255);

    internal static RenderedPdfPage Render(PdfObjects doc, PdfRenderResources cache, PdfObjects.Page page, float dpi)
    {
        Token Get(PdfMap m, string name) => doc.Resolve(m.Get(name));
        if (page.Dictionary.ContainsKey("Group") || page.Dictionary.TryGetValue("UserUnit", out var unit) && doc.Resolve(unit).Real != 1)
            throw new NotSupportedException("PDF page transparency groups and non-default UserUnit are unsupported.");
        if (page.Dictionary.TryGetValue("Annots", out var annots))
        {
            var items = doc.Resolve(annots).Array;
            if (items.Length > 65536) throw new NotSupportedException("PDF annotation count exceeds 65536.");
            foreach (var item in items)
            {
                var a = doc.Resolve(item).Map;
                if (!Get(a,"Subtype").Is("Link") || a.ContainsKey("AP") || a.ContainsKey("BS") ||
                    Get(a,"Border").Value is not Token[] border || border.Length < 3 || doc.Resolve(border[2]).Real != 0)
                    throw new NotSupportedException("PDF annotation appearances and visible borders require rendering.");
            }
        }
        var media = doc.Resolve(page.Media).Array;
        var crop = page.Crop.Kind == TokenKind.Null ? media : doc.Resolve(page.Crop).Array;
        if (media.Length != 4 || crop.Length != 4) throw new InvalidDataException("Invalid PDF page box.");
        double Coord(Token[] box, int n) => doc.Resolve(box[n]).Real;
        double l = Math.Max(Coord(media,0),Coord(crop,0)), b = Math.Max(Coord(media,1),Coord(crop,1));
        double r = Math.Min(Coord(media,2),Coord(crop,2)), t = Math.Min(Coord(media,3),Coord(crop,3));
        int rotate = ((page.Rotate % 360) + 360) % 360;
        var transform = rotate switch {
            0 => new Matrix3x2(1,0,0,-1,(float)-l,(float)t), 90 => new(0,1,1,0,(float)-b,(float)-l),
            180 => new(-1,0,0,1,(float)r,(float)-b), 270 => new(0,-1,-1,0,(float)t,(float)r),
            _ => throw new InvalidDataException("Page rotation must be a multiple of 90 degrees.") };
        double width = rotate % 180 == 0 ? r-l : t-b, height = rotate % 180 == 0 ? t-b : r-l;
        double w = Math.Ceiling(width * (dpi/72d)), h = Math.Ceiling(height * (dpi/72d));
        if (w <= 0 || h <= 0 || w*h > 16*1024*1024) throw new NotSupportedException("PDF page exceeds the render bounds.");
        var bitmap = new SKBitmap((int)w, (int)h);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            using var renderer = new PdfPageRenderer(doc, cache, canvas);
            canvas.Clear(SKColors.White);
            canvas.Concat(Skia(transform * Matrix3x2.CreateScale(dpi/72)));
            var contents = Get(page.Dictionary,"Contents");
            var resources = doc.Resolve(page.Resources).Value as PdfMap;
            if (contents.Value is Token[] streams)
            {
                // PDF defines an array of content streams as one token sequence.
                // Operands and graphics state may cross the stream boundary.
                var operands = new List<Token>();
                foreach (var stream in streams) renderer.Run(doc.Decode(doc.Resolve(stream).Map), resources, operands);
                if (operands.Count != 0) throw new InvalidDataException("Incomplete PDF operation.");
            }
            else if (contents.Value is PdfMap stream) renderer.Run(doc.Decode(stream), resources);
            if (renderer.marked != 0) throw new InvalidDataException("Unbalanced PDF marked content.");
            canvas.Flush();
            return new(bitmap, width, height);
        }
        catch { bitmap.Dispose(); throw; }
    }

    private void Run(ReadOnlyMemory<byte> bytes, PdfMap? resources, List<Token>? shared = null)
    {
        var lexer = new PdfLexer(bytes);
        var args = shared ?? new List<Token>(6);
        while (lexer.More())
        {
            var token = lexer.Read(false);
            if (token.Kind != TokenKind.Keyword || token.Keyword("true") || token.Keyword("false"))
            {
                if (args.Count >= 65536) throw new InvalidDataException("Too many PDF operands.");
                args.Add(token);
                continue;
            }
            string op = (string)token.Value!;
            Execute(op, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(args), resources, lexer);
            args.Clear();
        }
        if (shared is null && args.Count != 0) throw new InvalidDataException("Incomplete PDF operation.");
    }
    private PdfMap Resource(PdfMap? resources, string category, string name) =>
        doc.Resolve(doc.Resolve(resources?.Get(category) ?? default).Map.Get(name)).Map;
    private void Execute(string op, ReadOnlySpan<Token> a, PdfMap? resources, PdfLexer lexer)
    {
        switch (op)
        {
            case "q": Save(); break;
            case "Q": Restore(); break;
            case "cm": state.Matrix = Matrix(a) * state.Matrix; break;
            case "m": Move(Map(a,0)); break;
            case "l": Line(Map(a,0)); break;
            case "c": Cubic(Map(a,0), Map(a,2), Map(a,4)); break;
            case "v": Cubic(last, Map(a,0), Map(a,2)); break;
            case "y": var end = Map(a,2); Cubic(Map(a,0),end,end); break;
            case "re":
                float x=(float)a[0].Real,y=(float)a[1].Real,w=(float)a[2].Real,h=(float)a[3].Real;
                Move(Map(x,y)); Line(Map(x+w,y)); Line(Map(x+w,y+h)); Line(Map(x,y+h)); Close(); break;
            case "h": Close(); break;
            case "W": clip = SKPathFillType.Winding; break;
            case "W*": clip = SKPathFillType.EvenOdd; break;
            case "s" or "b" or "b*" or "n" or "S" or "f" or "F" or "f*" or "B" or "B*":
                if (op is "s" or "b" or "b*") Close();
                if (op is not ("n" or "s" or "S")) { path.FillType = op.EndsWith('*') ? SKPathFillType.EvenOdd : SKPathFillType.Winding; Draw(path,false); }
                if (op is "s" or "S" or "b" or "b*" or "B" or "B*") Draw(path,true);
                if (clip.HasValue) { path.FillType = clip.Value; canvas.ClipPath(path, antialias:true); clip = null; }
                path.Reset(); break;
            case "w": state.Width = (float)a[0].Real; break;
            case "M": state.Miter = (float)a[0].Real; break;
            case "J": state.Cap = (SKStrokeCap)a[0].Integer; break;
            case "j": state.Join = (SKStrokeJoin)a[0].Integer; break;
            case "d": state.Dashed = a[0].Array.Length != 0; break;
            case "G" or "g" or "RG" or "rg":
                SetColor(op[0] is 'G' or 'R', op.Length == 1 ? "DeviceGray" : "DeviceRGB", a); break;
            case "K" or "k": throw new NotSupportedException("PDF DeviceCMYK painting requires color management.");
            case "CS" or "cs":
                string space = a[0].Name;
                if (space is not ("DeviceRGB" or "DeviceGray")) throw new NotSupportedException($"PDF color space {space} is unsupported.");
                if (op == "CS") { state.StrokeSpace = space; state.Stroke = SKColors.Black; }
                else { state.FillSpace = space; state.Fill = SKColors.Black; } break;
            case "sc" or "scn": SetColor(false, state.FillSpace, a); break;
            case "SC" or "SCN": SetColor(true, state.StrokeSpace, a); break;
            case "gs": Extended(Resource(resources,"ExtGState",a[0].Name)); break;
            case "Do":
                var obj = Resource(resources,"XObject",a[0].Name);
                if (obj.Get("Subtype").Is("Image")) Image(obj,resources);
                else if (obj.Get("Subtype").Is("Form")) Form(obj,resources);
                else throw new NotSupportedException("Unsupported PDF XObject."); break;
            case "BI": InlineImage(lexer,resources); break;
            case "BT": textMatrix = textLine = Matrix3x2.Identity; break;
            case "ET" or "MP" or "DP" or "ri" or "i": break;
            case "Tf": state.Font = Resource(resources,"Font",a[0].Name); state.Size = (float)a[1].Real; break;
            case "Tm": textMatrix = textLine = Matrix(a); break;
            case "TD" or "Td":
                if (op == "TD") state.Leading = -(float)a[1].Real;
                textMatrix = textLine = Matrix3x2.CreateTranslation((float)a[0].Real,(float)a[1].Real) * textLine; break;
            case "T*": NextLine(); break;
            case "Tz": state.Horizontal = (float)a[0].Real / 100; break;
            case "Ts": state.Rise = (float)a[0].Real; break;
            case "Tw": state.WordSpace = (float)a[0].Real; break;
            case "Tc": state.CharSpace = (float)a[0].Real; break;
            case "Tr": state.TextMode = a[0].Integer; break;
            case "TL": state.Leading = (float)a[0].Real; break;
            case "'": NextLine(); Show(a[0].Bytes.Span); break;
            case "\"": state.WordSpace=(float)a[0].Real; state.CharSpace=(float)a[1].Real; NextLine(); Show(a[2].Bytes.Span); break;
            case "Tj": Show(a[0].Bytes.Span); break;
            case "TJ":
                foreach (var item in a[0].Array)
                    if (item.Kind == TokenKind.Number) Advance((float)(-item.Real/1000)*state.Size);
                    else Show(item.Bytes.Span);
                break;
            case "BMC" or "BDC":
                if (a[0].Is("OC")) throw new NotSupportedException("Optional PDF content requires visibility configuration.");
                marked++; break;
            case "EMC": if (--marked < 0) throw new InvalidDataException("Unbalanced marked content."); break;
            case "BX": compatibility++; break;
            case "EX": if (--compatibility < 0) throw new InvalidDataException("Unbalanced PDF compatibility section."); break;
            default: if (compatibility == 0) throw new NotSupportedException($"Unsupported PDF painting operator {op}."); break;
        }
    }
    private void NextLine() => textMatrix = textLine = Matrix3x2.CreateTranslation(0,-state.Leading) * textLine;
    private void Advance(float value) => textMatrix = Matrix3x2.CreateTranslation(value*state.Horizontal,0) * textMatrix;
    private Vector2 Map(float x, float y) => Vector2.Transform(new(x,y), state.Matrix);
    private Vector2 Map(ReadOnlySpan<Token> a,int i) => Map((float)a[i].Real,(float)a[i+1].Real);
    private void Move(Vector2 p) { path.MoveTo(p.X,p.Y); start=last=p; }
    private void Line(Vector2 p) { path.LineTo(p.X,p.Y); last=p; }
    private void Cubic(Vector2 a,Vector2 b,Vector2 c) { path.CubicTo(a.X,a.Y,b.X,b.Y,c.X,c.Y); last=c; }
    private void Close() { path.Close(); last=start; }
    private void Save()
    {
        if (states.Count >= 256) throw new InvalidDataException("PDF graphics stack is too deep.");
        states.Push(state); canvas.Save();
    }
    private void Restore()
    {
        if (!states.TryPop(out state)) throw new InvalidDataException("Unbalanced PDF graphics state.");
        canvas.Restore();
    }
    private void SetColor(bool stroke,string space,ReadOnlySpan<Token> values)
    {
        byte r = Channel(values[0].Real);
        var color = space == "DeviceGray" ? new SKColor(r,r,r) : new SKColor(r,Channel(values[1].Real),Channel(values[2].Real));
        if (stroke) { state.Stroke = color; state.StrokeSpace = space; }
        else { state.Fill = color; state.FillSpace = space; }
    }
    private void Draw(SKPath geometry,bool stroke)
    {
        paint.Style = stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
        paint.Color = (stroke ? state.Stroke : state.Fill).WithAlpha(Channel(stroke ? state.StrokeAlpha : state.FillAlpha));
        if (stroke)
        {
            var m=state.Matrix;
            var x=new Vector2(m.M11,m.M12); var y=new Vector2(m.M21,m.M22);
            if (state.Dashed || Math.Abs(x.Length()-y.Length())>1e-5 || Math.Abs(Vector2.Dot(x,y))>1e-5)
                throw new NotSupportedException("Dashed or anisotropic PDF strokes are unsupported.");
            paint.StrokeWidth=state.Width*x.Length(); paint.StrokeMiter=state.Miter; paint.StrokeCap=state.Cap; paint.StrokeJoin=state.Join;
        }
        canvas.DrawPath(geometry,paint);
    }
    private void Extended(PdfMap d)
    {
        foreach (var (key, raw) in d)
        {
            var v=doc.Resolve(raw);
            switch (key)
            {
                case "ca": state.FillAlpha=(float)v.Real; break;
                case "CA": state.StrokeAlpha=(float)v.Real; break;
                case "LW": state.Width=(float)v.Real; break;
                case "ML": state.Miter=(float)v.Real; break;
                case "LC": state.Cap=(SKStrokeCap)v.Integer; break;
                case "LJ": state.Join=(SKStrokeJoin)v.Integer; break;
                case "D": state.Dashed=v.Array[0].Array.Length!=0; break;
                case "Font": state.Font=doc.Resolve(v.Array[0]).Map; state.Size=(float)v.Array[1].Real; break;
                case "Type" or "RI" or "SA" or "FL" or "AIS" or "TK" or "OPM": break;
                case "SMask" when v.Is("None"): break;
                case "BM" when v.Is("Normal") || v.Is("Compatible"): break;
                case "OP" or "op" when v.Keyword("false"): break;
                default: throw new NotSupportedException($"Unsupported PDF graphics state {key}.");
            }
        }
    }
    private void Form(PdfMap form,PdfMap? inherited)
    {
        if (form.ContainsKey("Group") || form.ContainsKey("OC")) throw new NotSupportedException("PDF transparency groups and optional forms are unsupported.");
        if (forms.Count >= 32 || !forms.Add(form)) throw new InvalidDataException("Recursive PDF Form XObject.");
        var savedPath=path; var savedClip=clip; var savedLast=last; var savedStart=start; var tm=textMatrix; var tl=textLine;
        int depth=states.Count;
        Save(); path=new(); clip=null;
        try
        {
            if (form.TryGetValue("Matrix",out var m)) state.Matrix=Matrix(doc.Resolve(m).Array)*state.Matrix;
            var box=doc.Resolve(form.Get("BBox")).Array;
            float x=(float)box[0].Real,y=(float)box[1].Real,r=(float)box[2].Real,t=(float)box[3].Real;
            Move(Map(x,y)); Line(Map(r,y)); Line(Map(r,t)); Line(Map(x,t)); Close();
            canvas.ClipPath(path,antialias:true); path.Reset();
            Run(doc.Decode(form),form.TryGetValue("Resources",out var res)?doc.Resolve(res).Map:inherited);
            if (states.Count != depth+1) throw new InvalidDataException("Unbalanced PDF form graphics state.");
        }
        finally
        {
            path.Dispose(); path=savedPath; clip=savedClip; last=savedLast; start=savedStart; textMatrix=tm; textLine=tl;
            while (states.Count>depth) Restore();
            forms.Remove(form);
        }
    }
    public void Dispose() { paint.Dispose(); path.Dispose(); }
}
