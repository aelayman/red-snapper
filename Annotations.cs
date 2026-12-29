using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RedSnapper;

public enum Tool { Select, Arrow, Line, Rectangle, Ellipse, Highlight, Pen, Text, Step, Pixelate, Blur, Solid, Fill, Crop }

public abstract class Annotation
{
    public Color Color { get; set; } = Colors.Red;
    public double Thickness { get; set; } = 4;

    public abstract Rect Bounds { get; }
    public abstract void Move(Vector delta);
    public abstract void Draw(DrawingContext dc, BitmapSource baseImage);

    public virtual bool HitTest(Point p)
    {
        var b = Bounds;
        b.Inflate(6, 6);
        return b.Contains(p);
    }

    public Annotation Clone() => (Annotation)MemberwiseClone();

    protected Brush MakeBrush(byte? alpha = null)
    {
        var c = alpha is byte a ? Color.FromArgb(a, Color.R, Color.G, Color.B) : Color;
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}

public enum ShapeKind { Line, Arrow, Rectangle, Ellipse, Highlight }

public enum ArrowHead { Arrow, Double, Dot, Bar, None }

public sealed class ShapeAnnotation : Annotation
{
    public ShapeKind Kind { get; set; }
    public Point P1 { get; set; }
    public Point P2 { get; set; }
    public ArrowHead Head { get; set; } = ArrowHead.Arrow;
    public bool Dashed { get; set; }
    public bool Filled { get; set; }

    private Rect Box => new(P1, P2);

    public override Rect Bounds
    {
        get
        {
            var b = Box;
            if (Kind is ShapeKind.Line or ShapeKind.Arrow)
                b.Inflate(Thickness, Thickness);
            return b;
        }
    }

    public override void Move(Vector delta)
    {
        P1 += delta;
        P2 += delta;
    }

    public override bool HitTest(Point p)
    {
        if (Kind is ShapeKind.Line or ShapeKind.Arrow)
            return DistanceToSegment(p, P1, P2) <= Thickness + 6;
        return base.HitTest(p);
    }

    public override void Draw(DrawingContext dc, BitmapSource baseImage)
    {
        var brush = MakeBrush();
        var pen = new Pen(brush, Thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (Dashed && Kind != ShapeKind.Highlight) pen.DashStyle = new DashStyle([3.0, 2.0], 0);
        var fill = Filled ? MakeBrush(0x99) : null;

        switch (Kind)
        {
            case ShapeKind.Line:
                dc.DrawLine(pen, P1, P2);
                break;
            case ShapeKind.Rectangle:
                dc.DrawRectangle(fill, pen, Box);
                break;
            case ShapeKind.Ellipse:
                var b = Box;
                dc.DrawEllipse(fill, pen, new Point(b.X + b.Width / 2, b.Y + b.Height / 2), b.Width / 2, b.Height / 2);
                break;
            case ShapeKind.Highlight:
                dc.DrawRectangle(MakeBrush(0x66), null, Box);
                break;
            case ShapeKind.Arrow:
                DrawArrow(dc, brush, pen);
                break;
        }
    }

    private void DrawArrow(DrawingContext dc, Brush brush, Pen pen)
    {
        var v = P2 - P1;
        double len = v.Length;
        if (len < 1) return;

        v.Normalize();
        double headLen = 10 + 3 * Thickness;
        var start = P1;
        var end = P2;
        if (Head is ArrowHead.Arrow or ArrowHead.Double) end = P2 - v * headLen * 0.8;
        if (Head == ArrowHead.Double) start = P1 + v * headLen * 0.8;

        var solidPen = pen.Clone();
        solidPen.DashStyle = DashStyles.Solid;
        dc.DrawLine(pen, start, end);
        if (Head == ArrowHead.None) return;

        DrawHead(dc, brush, solidPen, P2, v, headLen);
        if (Head == ArrowHead.Double) DrawHead(dc, brush, solidPen, P1, -v, headLen);
    }

    private void DrawHead(DrawingContext dc, Brush brush, Pen pen, Point tip, Vector dir, double headLen)
    {
        var normal = new Vector(-dir.Y, dir.X);
        switch (Head)
        {
            case ArrowHead.Dot:
                double r = headLen * 0.3;
                dc.DrawEllipse(brush, null, tip - dir * r, r, r);
                break;
            case ArrowHead.Bar:
                dc.DrawLine(pen, tip + normal * headLen * 0.5, tip - normal * headLen * 0.5);
                break;
            default:
                var baseCenter = tip - dir * headLen * 0.8;
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(tip, true, true);
                    ctx.LineTo(baseCenter + normal * headLen * 0.5, true, false);
                    ctx.LineTo(baseCenter - normal * headLen * 0.5, true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(brush, null, geo);
                break;
        }
    }

    internal static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        double lenSq = ab.LengthSquared;
        if (lenSq < 1e-6) return (p - a).Length;
        double t = Math.Clamp(Vector.Multiply(p - a, ab) / lenSq, 0, 1);
        return (p - (a + ab * t)).Length;
    }
}

public sealed class PenAnnotation : Annotation
{
    public List<Point> Points { get; set; } = new();

    public override Rect Bounds
    {
        get
        {
            if (Points.Count == 0) return Rect.Empty;
            double x1 = Points.Min(p => p.X), y1 = Points.Min(p => p.Y);
            double x2 = Points.Max(p => p.X), y2 = Points.Max(p => p.Y);
            var b = new Rect(new Point(x1, y1), new Point(x2, y2));
            b.Inflate(Thickness, Thickness);
            return b;
        }
    }

    // Points are replaced rather than mutated because undo snapshots share the list.
    public override void Move(Vector delta) => Points = Points.Select(p => p + delta).ToList();

    public override bool HitTest(Point p)
    {
        for (int i = 0; i < Points.Count; i++)
        {
            var a = Points[i];
            var b = i + 1 < Points.Count ? Points[i + 1] : a;
            if (ShapeAnnotation.DistanceToSegment(p, a, b) <= Thickness + 6) return true;
        }
        return false;
    }

    public override void Draw(DrawingContext dc, BitmapSource baseImage)
    {
        if (Points.Count == 0) return;
        var pen = new Pen(MakeBrush(), Thickness)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
        };
        if (Points.Count == 1)
        {
            dc.DrawEllipse(MakeBrush(), null, Points[0], Thickness / 2, Thickness / 2);
            return;
        }
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(Points[0], false, false);
            ctx.PolyLineTo(Points.Skip(1).ToList(), true, true);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}

// The visible area of the image. Annotations keep original-image coordinates, so cropping is non-destructive.
public sealed class CropAnnotation : Annotation
{
    public Rect Area { get; set; }
    public override Rect Bounds => Rect.Empty;
    public override void Move(Vector delta) { }
    public override void Draw(DrawingContext dc, BitmapSource baseImage) { }
    public override bool HitTest(Point p) => false;
}

public sealed class TextAnnotation : Annotation
{
    public Point Position { get; set; }
    public string Text { get; set; } = "";
    public double FontSize { get; set; } = 24;

    private FormattedText Format() => new(
        Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
        FontSize, MakeBrush(), 1.0);

    public override Rect Bounds
    {
        get
        {
            var ft = Format();
            return new Rect(Position, new Size(ft.Width, ft.Height));
        }
    }

    public override void Move(Vector delta) => Position += delta;

    public override void Draw(DrawingContext dc, BitmapSource baseImage) => dc.DrawText(Format(), Position);
}

public sealed class StepAnnotation : Annotation
{
    public Point Center { get; set; }
    public int Number { get; set; } = 1;

    private double Radius => 12 + Thickness * 1.5;

    public override Rect Bounds => new(Center.X - Radius, Center.Y - Radius, Radius * 2, Radius * 2);

    public override void Move(Vector delta) => Center += delta;

    public override void Draw(DrawingContext dc, BitmapSource baseImage)
    {
        dc.DrawEllipse(MakeBrush(), new Pen(Brushes.White, 2), Center, Radius, Radius);
        var ft = new FormattedText(
            Number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            Radius * 1.1, Brushes.White, 1.0);
        dc.DrawText(ft, new Point(Center.X - ft.Width / 2, Center.Y - ft.Height / 2));
    }
}

// Shared by RedactAnnotation and MovePatchAnnotation to turn a device-independent selection box
// into a valid pixel rect clamped to the base image bounds.
internal static class PixelRectHelper
{
    public static Int32Rect Clamp(Rect r, int maxW, int maxH)
    {
        int x = (int)Math.Max(0, Math.Floor(r.X));
        int y = (int)Math.Max(0, Math.Floor(r.Y));
        int right = (int)Math.Min(maxW, Math.Ceiling(r.Right));
        int bottom = (int)Math.Min(maxH, Math.Ceiling(r.Bottom));
        return new Int32Rect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }
}

public enum RedactMode { Pixelate, Solid, Blur, Fill }

public sealed class RedactAnnotation : Annotation
{
    public RedactMode Mode { get; set; }
    public Point P1 { get; set; }
    public Point P2 { get; set; }

    private BitmapSource? cachedSource;
    private Int32Rect cachedRect;
    private BitmapSource? cachedPixels;

    public override Rect Bounds => new(P1, P2);

    public override void Move(Vector delta)
    {
        P1 += delta;
        P2 += delta;
    }

    public override void Draw(DrawingContext dc, BitmapSource baseImage)
    {
        var box = Bounds;
        if (Mode == RedactMode.Solid)
        {
            dc.DrawRectangle(Brushes.Black, null, box);
            return;
        }

        var rect = PixelRectHelper.Clamp(box, baseImage.PixelWidth, baseImage.PixelHeight);
        if (rect.Width < 1 || rect.Height < 1) return;

        if (cachedPixels == null || !ReferenceEquals(cachedSource, baseImage) || !cachedRect.Equals(rect))
        {
            cachedPixels = Mode switch
            {
                RedactMode.Blur => Blur(baseImage, rect),
                RedactMode.Fill => FillFromSurroundings(baseImage, rect),
                _ => Pixelate(baseImage, rect),
            };
            cachedSource = baseImage;
            cachedRect = rect;
        }

        dc.DrawImage(cachedPixels, new Rect(rect.X, rect.Y, rect.Width, rect.Height));
    }

    private static BitmapSource Blur(BitmapSource src, Int32Rect rect)
    {
        var converted = new FormatConvertedBitmap(new CroppedBitmap(src, rect), PixelFormats.Bgra32, null, 0);
        int w = rect.Width, h = rect.Height, stride = w * 4;
        var px = new byte[stride * h];
        converted.CopyPixels(px, stride, 0);

        int radius = Math.Max(4, Math.Min(16, Math.Min(w, h) / 3));
        var tmp = new byte[px.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlur(px, tmp, w, h, radius, horizontal: true);
            BoxBlur(tmp, px, w, h, radius, horizontal: false);
        }
        for (int i = 3; i < px.Length; i += 4) px[i] = 255;

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return result;
    }

    // Replaces the rect with a blend of the pixels just outside it, so removed content leaves no trace
    // (text on a flat purple background becomes plain purple; gradients continue smoothly).
    private static BitmapSource FillFromSurroundings(BitmapSource src, Int32Rect rect)
    {
        const int strip = 8;  // Increased from 3 to sample further from edges and avoid remaining strokes
        int sw = src.PixelWidth, sh = src.PixelHeight;
        var all = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = rect.Width, h = rect.Height;

        byte[] Read(int x, int y, int rw, int rh)
        {
            var buf = new byte[rw * rh * 4];
            if (rw > 0 && rh > 0) all.CopyPixels(new Int32Rect(x, y, rw, rh), buf, rw * 4, 0);
            return buf;
        }

        // Median per channel is robust against text/strokes touching the border.
        static byte[]? Median(byte[] buf, int count)
        {
            if (count == 0) return null;
            var result = new byte[3];
            var vals = new byte[count];
            for (int c = 0; c < 3; c++)
            {
                for (int i = 0; i < count; i++) vals[i] = buf[i * 4 + c];
                Array.Sort(vals);
                result[c] = vals[count / 2];
            }
            return result;
        }

        int lw = Math.Min(strip, rect.X), rw2 = Math.Min(strip, sw - rect.X - w);
        int th = Math.Min(strip, rect.Y), bh = Math.Min(strip, sh - rect.Y - h);

        var left = new byte[h][]; var right = new byte[h][];
        var leftBuf = Read(rect.X - lw, rect.Y, lw, h);
        var rightBuf = Read(rect.X + w, rect.Y, rw2, h);
        for (int y = 0; y < h; y++)
        {
            left[y] = Median(Row(leftBuf, y, lw), lw)!;
            right[y] = Median(Row(rightBuf, y, rw2), rw2)!;
        }

        var top = new byte[w][]; var bottom = new byte[w][];
        var topBuf = Read(rect.X, rect.Y - th, w, th);
        var bottomBuf = Read(rect.X, rect.Y + h, w, bh);
        for (int x = 0; x < w; x++)
        {
            top[x] = Median(Column(topBuf, x, w, th), th)!;
            bottom[x] = Median(Column(bottomBuf, x, w, bh), bh)!;
        }

        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            double v = (y + 0.5) / h;
            for (int x = 0; x < w; x++)
            {
                double u = (x + 0.5) / w;
                int i = (y * w + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    double? horiz = Lerp(left[y], right[y], u, c);
                    double? vert = Lerp(top[x], bottom[x], v, c);
                    double value = horiz.HasValue && vert.HasValue ? (horiz.Value + vert.Value) / 2
                        : horiz ?? vert ?? 255;
                    px[i + c] = (byte)Math.Round(value);
                }
                px[i + 3] = 255;
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        result.Freeze();
        return result;

        static byte[] Row(byte[] buf, int y, int rowWidth)
        {
            var row = new byte[rowWidth * 4];
            Array.Copy(buf, y * rowWidth * 4, row, 0, row.Length);
            return row;
        }

        static byte[] Column(byte[] buf, int x, int rowWidth, int rows)
        {
            var col = new byte[rows * 4];
            for (int r = 0; r < rows; r++) Array.Copy(buf, (r * rowWidth + x) * 4, col, r * 4, 4);
            return col;
        }

        static double? Lerp(byte[]? a, byte[]? b, double t, int c)
        {
            if (a != null && b != null) return a[c] * (1 - t) + b[c] * t;
            return a?[c] ?? b?[c];
        }
    }

    private static void BoxBlur(byte[] src, byte[] dst, int w, int h, int r, bool horizontal)
    {
        int lines = horizontal ? h : w, len = horizontal ? w : h;
        int step = horizontal ? 4 : w * 4, lineStep = horizontal ? w * 4 : 4;
        for (int l = 0; l < lines; l++)
        {
            int baseIdx = l * lineStep;
            for (int c = 0; c < 3; c++)
            {
                int sum = 0;
                for (int k = -r; k <= r; k++) sum += src[baseIdx + Math.Clamp(k, 0, len - 1) * step + c];
                for (int i = 0; i < len; i++)
                {
                    dst[baseIdx + i * step + c] = (byte)(sum / (2 * r + 1));
                    sum += src[baseIdx + Math.Min(len - 1, i + r + 1) * step + c];
                    sum -= src[baseIdx + Math.Max(0, i - r) * step + c];
                }
            }
        }
    }

    private static BitmapSource Pixelate(BitmapSource src, Int32Rect rect)
    {
        var converted = new FormatConvertedBitmap(new CroppedBitmap(src, rect), PixelFormats.Bgra32, null, 0);
        int w = rect.Width, h = rect.Height, stride = w * 4;
        var px = new byte[stride * h];
        converted.CopyPixels(px, stride, 0);

        const int block = 12;
        for (int by = 0; by < h; by += block)
        {
            for (int bx = 0; bx < w; bx += block)
            {
                int bw = Math.Min(block, w - bx), bh = Math.Min(block, h - by);
                long b = 0, g = 0, r = 0;
                for (int y = 0; y < bh; y++)
                    for (int x = 0; x < bw; x++)
                    {
                        int i = (by + y) * stride + (bx + x) * 4;
                        b += px[i]; g += px[i + 1]; r += px[i + 2];
                    }

                int n = bw * bh;
                byte ab = (byte)(b / n), ag = (byte)(g / n), ar = (byte)(r / n);
                for (int y = 0; y < bh; y++)
                    for (int x = 0; x < bw; x++)
                    {
                        int i = (by + y) * stride + (bx + x) * 4;
                        px[i] = ab; px[i + 1] = ag; px[i + 2] = ar; px[i + 3] = 255;
                    }
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return result;
    }
}

// A rectangle of pixels lifted out of the base image at creation time and redrawn on top wherever it's
// moved. The hole it leaves behind is a separate RedactAnnotation (Mode = Fill) added underneath it, so
// moving this patch away reveals a background reconstructed from the surrounding pixels.
public sealed class MovePatchAnnotation : Annotation
{
    public Point P1 { get; set; }
    public Point P2 { get; set; }

    // Captured once, up front: resizing/moving the patch never re-samples the (possibly since-edited) base image.
    public BitmapSource? Patch { get; set; }

    public override Rect Bounds => new(P1, P2);

    public override void Move(Vector delta)
    {
        P1 += delta;
        P2 += delta;
    }

    public override void Draw(DrawingContext dc, BitmapSource baseImage)
    {
        if (Patch == null) return;
        dc.DrawImage(Patch, Bounds);
    }

    public static BitmapSource Capture(BitmapSource baseImage, Rect area)
    {
        var rect = PixelRectHelper.Clamp(area, baseImage.PixelWidth, baseImage.PixelHeight);
        var converted = new FormatConvertedBitmap(new CroppedBitmap(baseImage, rect), PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }
}
