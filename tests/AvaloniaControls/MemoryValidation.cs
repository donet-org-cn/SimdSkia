using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Media.Imaging;
using SimdSkia.Avalonia;

namespace SimdSkia.ControlValidation;

internal static class MemoryValidation
{
    internal static int Run()
    {
        int checks=0;var factory=AvaloniaLocator.Current.GetRequiredService<IPlatformRenderInterface>();
        void Check(bool value,string reason){if(!value)throw new InvalidOperationException(reason);checks++;}
        Check(StartupPreparation.Pending is null,"Headless bitmap applications must not start desktop preparation.");
        byte[] Bytes(IReadableBitmapImpl bitmap)
        {using var locked=bitmap.Lock();var bytes=new byte[locked.RowBytes*locked.Size.Height];Marshal.Copy(locked.Address,bytes,0,bytes.Length);return bytes;}
        using (var compact = factory.CreateRenderTargetBitmap(new(420,320),new(96,96)))
        using (var full = factory.CreateRenderTargetBitmap(compact.PixelSize,new(96,96)))
        using (var referenceLayer = factory.CreateRenderTargetBitmap(compact.PixelSize,new(96,96)))
        {
            var whole = new Rect(0,0,420,320);
            var gradient = new LinearGradientBrush();
            gradient.GradientStops.Add(new(Colors.Purple,0));
            gradient.GradientStops.Add(new(Colors.Gold,1));
            var groupClip = factory.CreateEllipseGeometry(new(12.25,16.5,390,287));
            void Content(IDrawingContextImpl draw, int variant)
            {
                draw.PushOpacity(1,null);
                if (variant == 2) draw.Clear(Colors.DarkOrchid);
                if (variant > 0) draw.PushGeometryClip(groupClip);
                draw.Transform = Matrix.CreateTranslation(.25,.5);
                draw.DrawRectangle(gradient,null,new Rect(201,113,45,51));
                draw.DrawRectangle(Brushes.Cyan,null,new Rect(215,108,38,45));
                draw.DrawRectangle(Brushes.Red,null,new Rect(-2,19,50,24));
                draw.DrawRectangle(Brushes.Orange,null,new Rect(377,280,65,40));
                draw.PushOpacity(.625,new Rect(200,110,4,4));
                draw.DrawEllipse(Brushes.Orchid,null,new Rect(180,96,82,45));
                draw.DrawRectangle(Brushes.Lime,null,new Rect(32,9,26,15));
                draw.PopOpacity();
                draw.PushOpacity(.3,null);draw.PopOpacity();
                draw.Transform = Matrix.Identity;
                if (variant > 0) draw.PopGeometryClip();
                draw.PopOpacity();
            }
            for (int variant=0;variant<3;variant++)
            {
                using (var draw = referenceLayer.CreateDrawingContext())
                { draw.Clear(Colors.Transparent);Content(draw,variant); }
                using (var draw = full.CreateDrawingContext())
                {
                    draw.Clear(Colors.Navy);
                    if (variant == 1) draw.PushClip(new Rect(5,7,408,303));
                    draw.DrawBitmap(referenceLayer,.5,whole,whole);
                    if (variant == 1) draw.PopClip();
                }
                using (var draw = compact.CreateDrawingContext())
                {
                    draw.Clear(Colors.Navy);
                    if (variant == 1) draw.PushClip(new Rect(5,7,408,303));
                    draw.PushOpacity(.5,new Rect(202,115,2,2));
                    Content(draw,variant);draw.PopOpacity();
                    if (variant == 1) draw.PopClip();
                }
                Check(Bytes(compact).AsSpan().SequenceEqual(Bytes(full)),
                    $"Compact group {variant} diverged from an independently composed full bitmap.");
            }
            using var clipped = compact.CreateDrawingContext();
            clipped.PushOpacity(.5,null);
            bool rejectedCrop = false;
            try { clipped.DrawBitmap(referenceLayer,1,new Rect(-2,0,8,8),new Rect(-30,-30,8,8)); }
            catch (ArgumentOutOfRangeException) { rejectedCrop = true; }
            clipped.PopOpacity();
            Check(rejectedCrop,"Clipping a draw must preserve image source validation.");
        }
        using var reused=factory.CreateRenderTargetBitmap(new(64,48),new(96,96));
        using (var encoded = new MemoryStream())
        {
            using (var context = reused.CreateDrawingContext()) context.Clear(Colors.Lime);
            reused.Save(encoded, PngBitmapEncoderOptions.Default);
            var file = new byte[checked((int)encoded.Length + 31)];
            encoded.GetBuffer().AsSpan(0, (int)encoded.Length).CopyTo(file.AsSpan(18));
            foreach (bool exposeBuffer in new[] { false, true })
            {
                using var input = new MemoryStream(file, 7, 11 + (int)encoded.Length, false, exposeBuffer);
                input.Position = 11;
                using var loaded = factory.LoadWriteableBitmap(input);
                var pixels = Bytes(loaded);
                Check(input.Position == input.Length && loaded.PixelSize == reused.PixelSize &&
                    pixels[0] == 0 && pixels[1] == 255 && pixels[2] == 0 && pixels[3] == 255,
                    "Bitmap loading must honor the stream origin, position and length.");
            }
        }
        using (var png = new MemoryStream())
        {
            reused.Save(png, PngBitmapEncoderOptions.Default);
            var encoded = png.ToArray();
            foreach (int initialLengthAdjustment in new[] { -3, 0, 3 })
            {
                using var input = new ChunkedImageStream(encoded, initialLengthAdjustment);
                using var bitmap = factory.LoadWriteableBitmap(input);
                Check(bitmap.PixelSize == reused.PixelSize && Bytes(bitmap)[1] == 255 && input.Position == encoded.Length,
                    "Partial reads and changing length hints must preserve all encoded pixels and consume the stream.");
            }
        }
        using (var thumbnailSource = factory.CreateRenderTargetBitmap(new(83,37),new(96,96)))
        using (var jpeg = new MemoryStream())
        {
            using (var draw = thumbnailSource.CreateDrawingContext())
            {
                draw.Clear(Colors.Lime);
                draw.DrawRectangle(Brushes.Red,null,new Rect(20,0,2,37));
                draw.DrawRectangle(Brushes.Blue,null,new Rect(45,10,30,18));
            }
            thumbnailSource.Save(jpeg, JpegBitmapEncoderOptions.Default);
            foreach (bool byWidth in new[] { true, false })
            {
                jpeg.Position=0;
                using var thumbnail = byWidth
                    ? factory.LoadWriteableBitmapToWidth(jpeg,10,BitmapInterpolationMode.HighQuality)
                    : factory.LoadWriteableBitmapToHeight(jpeg,4,BitmapInterpolationMode.HighQuality);
                var bytes=Bytes(thumbnail);
                Check(thumbnail.PixelSize==(byWidth?new PixelSize(10,4):new PixelSize(9,4)) &&
                    bytes[1]>=250 && bytes[0]<=5 && bytes[2]<=5 && bytes[3]==255,
                    "Scaled JPEG must preserve its original aspect ratio and decoded color.");
            }
            jpeg.Position=0;
            using var full=factory.LoadWriteableBitmap(jpeg);
            jpeg.Position=0;
            using var nearest=factory.LoadWriteableBitmapToWidth(jpeg,10,BitmapInterpolationMode.None);
            using var nearestReference=(IReadableBitmapImpl)factory.ResizeBitmap(full,new(10,4),BitmapInterpolationMode.None);
            Check(Bytes(nearest).AsSpan().SequenceEqual(Bytes(nearestReference)), "Nearest thumbnails changed their sampling grid.");
        }
        foreach(GradientBrush brush in new GradientBrush[]{new LinearGradientBrush(),new RadialGradientBrush(),new ConicGradientBrush()})
        {
            brush.GradientStops.Add(new GradientStop(Colors.Red,0));brush.GradientStops.Add(new GradientStop(Colors.Blue,1));
            for(int step=0;step<12;step++)
            {
                switch(step)
                {
                    case 1:brush.GradientStops[0].Color=Colors.Green;break;
                    case 2:brush.GradientStops[1].Offset=.7;break;
                    case 3:brush.GradientStops.Add(new GradientStop(Colors.Yellow,.4));break;
                    case 4:brush.SpreadMethod=GradientSpreadMethod.Reflect;break;
                    case 5:brush.Transform=new RotateTransform(17);break;
                    case 6:brush.TransformOrigin=new RelativePoint(.2,.6,RelativeUnit.Relative);break;
                    case 7:brush.Opacity=.37;break;
                    case 8:
                        if(brush is LinearGradientBrush linear)linear.EndPoint=new RelativePoint(.2,.8,RelativeUnit.Relative);
                        if(brush is RadialGradientBrush radial)radial.GradientOrigin=new RelativePoint(.25,.4,RelativeUnit.Relative);
                        if(brush is ConicGradientBrush conic)conic.Angle=73;
                        break;
                    case 9:
                        if(brush is LinearGradientBrush linear2)linear2.StartPoint=new RelativePoint(.1,.3,RelativeUnit.Relative);
                        if(brush is RadialGradientBrush radial2)radial2.RadiusX=new RelativeScalar(.3,RelativeUnit.Relative);
                        if(brush is ConicGradientBrush conic2)conic2.Center=new RelativePoint(.2,.3,RelativeUnit.Relative);
                        break;
                    case 10:brush.GradientStops.Clear();break;
                }
                var bounds=step==11?new Rect(4,7,33,25):new Rect(2,3,51,37);
                using(var context=reused.CreateDrawingContext()){context.Clear(Colors.White);context.DrawRectangle(brush,null,bounds);}
                using var fresh=factory.CreateRenderTargetBitmap(new(64,48),new(96,96));
                // Avalonia 12.1.5's radial copy constructor assigns RadiusX to
                // RadiusY. Pass both radii explicitly to preserve this fixture.
                IBrush snapshot=brush is RadialGradientBrush r
                    ?new ImmutableRadialGradientBrush(r.GradientStops.Select(s=>new ImmutableGradientStop(s.Offset,s.Color)).ToArray(),r.Opacity,r.Transform is {} t?new ImmutableTransform(t.Value):null,r.TransformOrigin,r.SpreadMethod,r.Center,r.GradientOrigin,r.RadiusX,r.RadiusY)
                    :brush.ToImmutable();
                using(var context=fresh.CreateDrawingContext()){context.Clear(Colors.White);context.DrawRectangle(snapshot,null,bounds);}
                Check(Bytes(reused).AsSpan().SequenceEqual(Bytes(fresh)), $"Reused {brush.GetType().Name} step {step} retained a stale stop, transform, opacity, geometry or bounds.");
            }
        }
        var screenshotSize=new PixelSize(360,240);
        using(var original=factory.CreateRenderTargetBitmap(screenshotSize,new(96,96)))
        {
            using(var draw=original.CreateDrawingContext())draw.Clear(Colors.Red);
            using var held=((IWriteableBitmapImpl)original).Lock();
            original.Dispose();
            using var concurrent=factory.CreateRenderTargetBitmap(screenshotSize,new(96,96));
            using(var draw=concurrent.CreateDrawingContext())draw.Clear(Colors.Blue);
            Check(Marshal.ReadInt32(held.Address)==unchecked((int)0xffff0000),"A live framebuffer pin must retain its original screenshot.");
        }
        using(var cleared=factory.CreateRenderTargetBitmap(screenshotSize,new(96,96)))
        using(var held=((IWriteableBitmapImpl)cleared).Lock())
            Check(Marshal.ReadInt32(held.Address)==0 && Marshal.ReadInt32(held.Address,held.RowBytes*(held.Size.Height-1))==0,"Reused screenshot storage starts transparent.");
        var owner=factory.CreateRenderTargetBitmap(new(8,8),new(96,96));
        var first=owner.CreateDrawingContext();var overlap=owner.CreateDrawingContext();
        first.Clear(Colors.Red);first.Dispose();owner.Dispose();
        overlap.DrawRectangle(Brushes.Blue,null,new Rect(0,0,4,4));overlap.Dispose();checks++;
        owner=factory.CreateRenderTargetBitmap(new(8,8),new(96,96));
        var retained=owner.CreateDrawingContext();owner.Dispose();retained.Clear(Colors.Green);retained.Dispose();checks++;
        var invalid=reused.CreateDrawingContext();invalid.PushClip(new Rect(0,0,2,2));
        bool rejected=false;try{invalid.Dispose();}catch(InvalidOperationException){rejected=true;}Check(rejected,"Unbalanced reused bitmap context was accepted.");
        using(var context=reused.CreateDrawingContext()){context.Clear(Colors.Blue);context.DrawRectangle(Brushes.Red,null,new Rect(30,20,4,4));}
        var output=Bytes(reused);Check(output[(21*64+31)*4+2]==255,"Previous context clip leaked into the next frame.");
        long priorTileBytes=TileRasterCache.Statistics.Bytes;
        using(var changing=new WriteableBitmap(new(64,48),new(96,96),PixelFormats.Bgra8888,global::Avalonia.Platform.AlphaFormat.Premul))
        {
            var brush=new ImageBrush(changing){Stretch=Stretch.Fill,TileMode=TileMode.Tile};
            var pixels=new byte[64*48*4];
            for(int version=0;version<80;version++)
            {
                for(int i=0;i<pixels.Length;i+=4){pixels[i]=(byte)version;pixels[i+2]=(byte)(255-version);pixels[i+3]=255;}
                using(var locked=changing.Lock())Marshal.Copy(pixels,0,locked.Address,pixels.Length);
                using(var context=reused.CreateDrawingContext()){context.Clear(Colors.Transparent);context.DrawRectangle(brush,null,new Rect(0,0,64,48));}
                var actual=Bytes(reused);Check(actual[0]==version&&actual[2]==255-version,"ImageBrush returned an obsolete mutable bitmap version.");
            }
            Check(TileRasterCache.Statistics.Bytes<=priorTileBytes+64*48*4,"Tile cache retained unreachable old bitmap versions.");
        }
        var (weak,key)=CacheTransientSource();
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        Check(!weak.IsAlive,"Tile cache identity retained its source object.");
        using var oldLease=TileRasterCache.Get(key);
        Check(oldLease?.Pixels.ReadPixel(0,0).R==255,"Cached pixels disappeared with the source object.");
        using var repeatLease=TileRasterCache.Get(key);
        Check(ReferenceEquals(oldLease?.Pixels,repeatLease?.Pixels),"Separate shader leases must carry one immutable GPU upload identity.");
        using var replacement=new SimdSkia.PixelBuffer(2,2,SimdSkia.PixelFormat.Bgra8888,SimdSkia.AlphaFormat.Premultiplied);
        replacement.WritePixel(0,0,new(0,0,255,255));
        using var newLease=TileRasterCache.Add(key with{Version=1},replacement);
        Check(oldLease!.Value.Pixels.ReadPixel(0,0).R==255&&newLease.Pixels.ReadPixel(0,0).B==255,"Evicting a bitmap version invalidated an existing shader lease.");
        var geometry=new SimdSkia.Avalonia.StreamGeometry();
        using(var edit=geometry.Open()){edit.BeginFigure(new(1,2),true);edit.QuadraticBezierTo(new(6,12),new(11,2));edit.EndFigure(true);}
        var oldBounds=geometry.Bounds;
        Check(oldBounds==new Rect(1,2,10,5),"Cached geometry bounds must remain tight, including curve extrema.");
        long beforeBounds=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<1000;i++)if(geometry.Bounds!=oldBounds)throw new InvalidOperationException("Immutable bounds changed.");
        Check(GC.GetAllocatedBytesForCurrentThread()-beforeBounds<=64,"Repeated immutable bounds queries allocate.");
        using(var edit=geometry.Open()){edit.BeginFigure(new(-5,-3),true);edit.LineTo(new(20,14));edit.LineTo(new(-5,14));edit.EndFigure(true);}
        Check(geometry.Bounds==new Rect(-5,-3,25,17),"Editing geometry did not invalidate its cached bounds.");
#if AVALONIA_12_2
        var clone=geometry.WithTransform(Matrix.Identity);
#else
        var clone=(SimdSkia.Avalonia.Geometry)geometry.Clone();
#endif
        Check(clone.Bounds==geometry.Bounds,"Cloned geometry lost its bounds.");
        Parallel.For(0,64,_=>{if(clone.Bounds!=new Rect(-5,-3,25,17))throw new InvalidOperationException("Concurrent bounds query changed geometry.");});checks++;
        using var reference=factory.CreateRenderTargetBitmap(new(64,48),new(96,96));
        var changingPen=new Pen(Brushes.Navy,1);
        for(int i=0;i<80;i++)
        {
            var a=new Point(3.25+i%5,4.75+i%7);var b=new Point(52.5-i%9,30.75+i%11);
            if((i&1)!=0)(a,b)=(b,a);
            changingPen.Thickness=1+i%4;
            changingPen.LineCap=(PenLineCap)(i%3);
            changingPen.DashStyle=i%5==0?new DashStyle([2d,1d],i%3):null;
            var box=new Rect(7.25,9.5,34+i%3,23);
            using(var draw=reused.CreateDrawingContext())
            {draw.Clear(Colors.Transparent);draw.DrawRectangle(Brushes.Gold,changingPen,box);draw.DrawLine(changingPen,a,b);}
            using(var draw=reference.CreateDrawingContext())
            {
                draw.Clear(Colors.Transparent);draw.DrawRectangle(Brushes.Gold,null,box);
                draw.DrawGeometry(null,changingPen,factory.CreateRectangleGeometry(box));
                draw.DrawGeometry(null,changingPen,factory.CreateLineGeometry(a,b));
            }
            Check(Bytes(reused).AsSpan().SequenceEqual(Bytes(reference)),"Cached outlines diverged from the explicit geometry.");
        }
        Parallel.For(0,64,i=>
        {
            var pen=new ImmutablePen(Brushes.Black,1+i%4);
            if(((SimdSkia.Avalonia.Geometry)clone.GetWidenedGeometry(pen)).Bounds.Width<=0)
                throw new InvalidOperationException("Concurrent stroke queries lost geometry.");
        });checks++;
        const int stripeWidth=65,stripeHeight=13;
        var stripes=new List<SimdSkia.PathSegment>();
        for(int x=0;x<stripeWidth;x+=2)
        {
            stripes.Add(new(PathVerb.Move,new(x,0)));
            stripes.Add(new(PathVerb.Line,new(x+1,0)));
            stripes.Add(new(PathVerb.Line,new(x+1,stripeHeight)));
            stripes.Add(new(PathVerb.Line,new(x,stripeHeight)));
            stripes.Add(new(PathVerb.Close,default));
        }
        var noDraw=Cpu.RasterCanvas.CreateClipForBounds(new(stripes),Matrix3.Identity,stripeWidth,stripeHeight,true);
        for(int x=0;x<stripeWidth;x++)
            Check(noDraw.At(x,5)==((x&1)==0?255:0),"No-draw canvas lost dense path clip coverage.");

        using (var pixels = new PixelBuffer(32, 24, SimdSkia.PixelFormat.Bgra8888, SimdSkia.AlphaFormat.Premultiplied))
        using (var raster = new Cpu.RasterCanvas(pixels))
        {
            var path = PathGeometry.Rectangle(new(2.25f, 3, 20.25f, 17));
            var mask = raster.CreateClip(path, Matrix3.Identity);
            var rebuilt = new PathGeometry(path.Segments.ToArray());
            Check(ReferenceEquals(mask, raster.CreateClip(rebuilt, Matrix3.Identity)), "Equivalent paths must reuse their immutable clip.");
            var inverse = new PathGeometry(path.Segments.ToArray(), SimdSkia.FillRule.InverseWinding);
            Check(mask.At(0, 0) == 0 && raster.CreateClip(inverse, Matrix3.Identity).At(0, 0) == 255,
                "Clip reuse lost the fill rule.");
            Check(mask.At(2, 6) != raster.CreateClip(rebuilt, Matrix3.Identity with { M02 = .5f }).At(2, 6),
                "Clip reuse lost the device transform.");
        }
        var roundMiter = new Pen(Brushes.Navy, 5) { LineCap=PenLineCap.Round,LineJoin=PenLineJoin.Miter };
        foreach (PointF[] points in new PointF[][] {
            [new(5,15),new(19,8),new(36,22),new(59,14)],
            [new(56,32),new(5,7),new(7,32),new(53,8)],
            [new(6,16),new(32,18),new(32.02f,18.01f),new(7,19)],
            [new(4,8),new(20,8),new(20,8),new(48,8)] })
        {
            var path = Validation.BuildStreamGeometry(factory, edit =>
            {
                edit.BeginFigure(new(points[0].X,points[0].Y),false);
                foreach (var p in points.AsSpan(1)) edit.LineTo(new(p.X,p.Y));
                edit.EndFigure(false);
            });
            var widened=((SimdSkia.Avalonia.Geometry)path.GetWidenedGeometry(roundMiter)).Path;
            var pieces=StrokeGeometry.Create([points],5,(float)roundMiter.MiterLimit,StrokeCap.Round,StrokeJoin.Miter);
            for(int y=0;y<40;y++)for(int x=0;x<64;x++)
            {
                float px=x+.231f,py=y+.349f;
                bool inside=PathBoolean.Contains(pieces,px,py);
                // The polyline normalizer flattens the round caps at 1/64.
                if (inside==PathBoolean.Contains(pieces,px-.025f,py) && inside==PathBoolean.Contains(pieces,px+.025f,py) &&
                    inside==PathBoolean.Contains(pieces,px,py-.025f) && inside==PathBoolean.Contains(pieces,px,py+.025f))
                    Check(PathBoolean.Contains(widened,px,py)==inside,"Open round-capped miter path changed stroke coverage.");
            }
        }
        // Compare the render path with the analytic union of radius-2.5 capsules.
        // Crossings, coincident endpoints and short edges can overlap on both sides.
        var roundPen = new Pen(Brushes.Navy, 5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        PointF[][] roundContours = [
            [new(-6,2), new(18,20), new(-1,18), new(19,2)],
            [new(25,8), new(38,8), new(25,8), new(37.99f,8.02f)],
            [new(4,30), new(5,30.2f), new(4.7f,30.5f), new(4,30)],
            [new(24,26), new(35,26), new(35,36), new(24,36), new(24,26)],
            [new(45,30), new(45,30)]
        ];
        var roundSource = new SimdSkia.Avalonia.Geometry(new PathGeometry(roundContours.SelectMany(contour =>
            contour.Select((p, i) => new PathSegment(i == 0 ? PathVerb.Move : PathVerb.Line, p)))));
        var roundFill = roundSource.GetStrokeFill(roundPen);
        var boundary = (SimdSkia.Avalonia.Geometry)roundSource.GetWidenedGeometry(roundPen);
        // A requested contour remains normalized and separate from the cheap render fill.
        Check(!ReferenceEquals(roundFill, boundary), "Drawing a round stroke must not compute its Boolean outline.");
        for (int y = -2; y < 40; y++) for (int x = -10; x < 50; x++)
        {
            double px = x + .173, py = y + .317, distance = double.MaxValue;
            foreach (var contour in roundContours)
                for (int i = 1; i < contour.Length; i++)
                {
                    var a = contour[i - 1];
                    var d = contour[i] - a;
                    double squared = (double)d.X * d.X + (double)d.Y * d.Y;
                    double t = squared == 0 ? 0 : Math.Clamp(((px - a.X) * d.X + (py - a.Y) * d.Y) / squared, 0, 1);
                    distance = Math.Min(distance, Math.Sqrt(Math.Pow(px - a.X - t * d.X, 2) + Math.Pow(py - a.Y - t * d.Y, 2)));
                }
            if (Math.Abs(distance - 2.5) < .03) continue;
            var sample = new Point(px, py);
            Check(roundFill.FillContains(sample) == (distance < 2.5) &&
                boundary.FillContains(sample) == (distance < 2.5), "Round stroke coverage changed at a cap, join or crossing.");
        }
        var flatPen = new Pen(Brushes.Navy, 2);
        var firstLine = factory.CreateLineGeometry(new(2, 3), new(21, 12));
        var sameLine = factory.CreateLineGeometry(new(2, 3), new(21, 12));
        Check(ReferenceEquals(firstLine.GetWidenedGeometry(flatPen), sameLine.GetWidenedGeometry(flatPen)),
            "Rebuilt line geometry did not reuse its stroke.");

        for (int i = 0; i < 40; i++)
        {
            bool horizontal = (i & 1) == 0;
            double band = 8.125 + i * .231;
            var start = horizontal ? new Point(-3.125, band) : new Point(band, -3.125);
            var end = horizontal ? new Point(49.625, band) : new Point(band, 35.625);
            if ((i & 2) != 0) (start, end) = (end, start);
            var pen = new Pen(Brushes.Navy, (i % 6 + 1) * .5)
            {
                LineCap = PenLineCap.Flat,
                DashStyle = (i % 5) switch
                {
                    0 => null,
                    1 => new DashStyle([1, 1], i * .25),
                    2 => new DashStyle([0, 2], i * -.25),
                    3 => new DashStyle([2, 0], i * .25),
                    _ => new DashStyle([1.2, .7, .9], i * -.25),
                },
            };
            var line = factory.CreateLineGeometry(start, end);
            var outline = Validation.BuildStreamGeometry(factory, edit =>
            {
                edit.BeginFigure(start, false);
                edit.LineTo(end);
                edit.LineTo(end); // Same stroke, with a contour that uses the polygon stroker.
                edit.EndFigure(false);
            });
            Check(line.GetRenderBounds(pen) == outline.GetRenderBounds(pen), "Flat-axis stroke bounds diverged from the polygon stroker.");
            var transform = i % 3 == 0 ? Matrix.CreateRotation(.137) : Matrix.Identity;
            using (var draw = reused.CreateDrawingContext())
            {
                draw.Clear(Colors.Transparent);
                draw.Transform = transform;
                draw.DrawGeometry(null, pen, line);
            }
            using (var draw = reference.CreateDrawingContext())
            {
                draw.Clear(Colors.Transparent);
                draw.Transform = transform;
                draw.DrawGeometry(null, pen, outline);
            }
            Check(Bytes(reused).AsSpan().SequenceEqual(Bytes(reference)), "Flat-axis stroke changed dashed or transformed pixels.");
        }

        var ellipse = factory.CreateEllipseGeometry(new(3.5, 2.75, 42, 33));
        var rectangle = new Rect(12, 10, 31, 29);
        void RenderNestedClip(IRenderTargetBitmapImpl bitmap, bool geometryClip)
        {
            using var context = bitmap.CreateDrawingContext();
            context.Clear(Colors.Transparent);
            context.PushGeometryClip(ellipse);
            if (geometryClip)
                context.PushGeometryClip(factory.CreateRectangleGeometry(rectangle));
            else
                context.PushClip(rectangle);
            context.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 64, 48));
            context.PopClip();
            context.DrawRectangle(Brushes.Blue, null, new Rect(6, 7, 6, 7));
            context.PopClip();
        }
        RenderNestedClip(reused, true);
        RenderNestedClip(reference, false);
        Check(Bytes(reused).AsSpan().SequenceEqual(Bytes(reference)), "Integral geometry clips changed inherited coverage or clip restoration.");

        var shadow = new BoxShadow { OffsetX = 2.25, OffsetY = 2, Blur = 4, Color = Color.FromArgb(128, 10, 20, 30) };
        byte[] RenderShadow(BoxShadow style)
        {
            using (var context = reused.CreateDrawingContext())
            {
                context.Clear(Colors.Transparent);
                context.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(8, 8, 40, 24), 5), new BoxShadows(style));
            }
            return Bytes(reused);
        }
        var originalShadow = RenderShadow(shadow);
        for (int i = 0; i < 3; i++)
            Check(RenderShadow(shadow).AsSpan().SequenceEqual(originalShadow), "Reusing a box shadow changed its pixels.");
        shadow.Color = Colors.Orange;
        Check(!RenderShadow(shadow).AsSpan().SequenceEqual(originalShadow), "A cached box shadow ignored the new color.");

        using (var bitmap = factory.CreateRenderTargetBitmap(new(336,248), new(96,96)))
        foreach (bool inset in new[] { false, true })
        foreach (int corner in new[] { 0, 13 })
        foreach (var (compact,tx,ty) in new[] { (false,0,0), (true,19,21), (true,97,82), (true,-5,-7) })
        {
            const int width = 336, height = 248;
            var rect = new RoundedRect(compact ? new Rect(3.25,5.5,28.5,20) : new Rect(24.25,21.5,280.5,200),corner);
            var style = new BoxShadow { OffsetX=compact ? -2 : -2.5, OffsetY=compact ? 3 : 3.25, Spread=2, Blur=5, Color=Color.FromArgb(173,73,124,218), IsInset=inset };
            using (var draw = bitmap.CreateDrawingContext())
            {
                draw.Clear(Colors.Transparent);
                draw.Transform = Matrix.CreateTranslation(tx,ty);
                draw.DrawRectangle(null,null,rect,new BoxShadows(style));
            }
            // Extend the reference past the window so clipped casters still
            // contribute their blur at the edge, as the on-screen renderer does.
            const int halo=16;
            using var fullMask = PixelBuffer.Rent(width+2*halo,height+2*halo,SimdSkia.PixelFormat.Alpha8);
            using var maskCanvas = new Cpu.RasterCanvas(fullMask);
            var cast = inset ? rect.Deflate(2,2) : rect.Inflate(2,2);
            if (inset) maskCanvas.Execute(DrawingCommand.Clear(new(255,255,255,255)));
            maskCanvas.Execute(new(CommandKind.FillPath,default,Matrix3.Identity with { M02=tx+halo+(float)style.OffsetX,M12=ty+halo+(float)style.OffsetY },
                new(new(255,255,255,255),inset?CompositeMode.Clear:CompositeMode.SourceOver,true))
                {Path=SimdSkia.Avalonia.Geometry.Rounded(cast).Path,CurveTolerance=.015625f});
            float sigma=.288675f*5+.5f;
            using var dense = Cpu.ManagedFilters.Blur(fullMask,sigma,sigma);
            var box = maskCanvas.CreateClip(SimdSkia.Avalonia.Geometry.Rounded(rect).Path,Matrix3.Identity with {M02=tx+halo,M12=ty+halo});
            var bounds=rect.Rect.Translate(new Vector(tx,ty));
            var actual=Bytes(bitmap);
            for (int y=0;y<height;y++)
            {
                var alpha = dense.GetRowSpan(y+halo);
                for (int x=0;x<width;x++)
                {
                    int cover=corner>0?box.At(x+halo,y+halo):
                        x>=Math.Floor(bounds.X+.5)&&x<Math.Floor(bounds.Right+.5)&&
                        y>=Math.Floor(bounds.Y+.5)&&y<Math.Floor(bounds.Bottom+.5)?255:0;
                    static byte Mul(int a,int b)=>(byte)((a*b+127)/255);
                    byte a=Mul(Mul(alpha[x+halo],173),inset?cover:255-cover);
                    int p=(y*width+x)*4;
                    if (actual[p]!=Mul(218,a)||actual[p+1]!=Mul(124,a)||actual[p+2]!=Mul(73,a)||actual[p+3]!=a)
                        throw new Exception($"Compressed box shadow differs at ({x},{y}), inset={inset}, radius={corner}.");
                }
            }
            checks++;
        }

        using var alphaPlane = new PixelBuffer(73, 19, SimdSkia.PixelFormat.Alpha8, SimdSkia.AlphaFormat.Premultiplied, 79);
        using var colorPlane = new PixelBuffer(73, 19, SimdSkia.PixelFormat.Bgra8888, SimdSkia.AlphaFormat.Premultiplied, 304);
        for (int y = 0; y < alphaPlane.Height; y++)
            for (int x = 0; x < alphaPlane.Width; x++)
            {
                byte alpha = (byte)((y * 43 + x * 31) & 255);
                alphaPlane.GetRowSpan(y)[x] = alpha;
                colorPlane.GetRowSpan(y)[x * 4 + 3] = alpha;
            }
        foreach (var region in new RectF?[] { null, new(5.25f, 2, 70.75f, 16) })
        {
            using var filteredAlpha = Cpu.ManagedFilters.Blur(alphaPlane, 2.15f, 1.1f, region);
            using var filteredColor = Cpu.ManagedFilters.Blur(colorPlane, 2.15f, 1.1f, region);
            for (int y = 0; y < alphaPlane.Height; y++)
                Check(Enumerable.Range(0, alphaPlane.Width).All(x =>
                    filteredAlpha.GetRowSpan(y)[x] == filteredColor.GetRowSpan(y)[x * 4 + 3]),
                    "Single-channel blur must match the premultiplied alpha channel, including edges and partial regions.");
        }
        return checks;
    }

    private sealed class ChunkedImageStream(byte[] data, int initialLengthAdjustment) : MemoryStream(data, false)
    {
        private bool readStarted;
        public override long Length => base.Length + (readStarted ? 0 : initialLengthAdjustment);
        public override int Read(Span<byte> buffer)
        {
            readStarted = true;
            return base.Read(buffer[..Math.Min(7, buffer.Length)]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference,TileRasterCache.Key) CacheTransientSource()
    {
        var source=new object();var weak=new WeakReference(source);
        var key=new TileRasterCache.Key(TileRasterCache.Identity(source),0,default,default,Stretch.Fill,AlignmentX.Center,AlignmentY.Center,TileMode.Tile,new(2,2),new(96,96),default,default);
        using var pixels=new SimdSkia.PixelBuffer(2,2,SimdSkia.PixelFormat.Bgra8888,SimdSkia.AlphaFormat.Premultiplied);
        pixels.WritePixel(0,0,new(255,0,0,255));
        using var retained=TileRasterCache.Add(key,pixels);
        // A cached lease continues to own pixels independently of the source.
        if(retained.Pixels.ReadPixel(0,0).R!=255)throw new InvalidOperationException("Tile lease lost source pixels.");
        return (weak,key);
    }
}
