using System.Diagnostics;
namespace Solo.DesignDocs.Drawing;

/// <summary>
/// Draws a sketch as its still preview shows it, on white paper.
/// </summary>
/// <remarks>
/// The strokes are drawn as <c>js/sketch/render.js</c> draws them, pixel for pixel: the same samples, the
/// same wobble and the same stamps, so what is seen here is what everyone else sees. A change there is a
/// change here, and the drawing both are tested against says so.
/// </remarks>
internal static class SketchPainter
{
    private const int SampleBudget = 1 << 22;
    private const int MaxDimension = 4096;
    private const int MaxStrokeSize = 128;

    // Nothing, then theme, red, blue, green and purple, as on a light page.
    private static readonly (byte R, byte G, byte B)[] Inks =
        [(255, 255, 255), (0x11, 0x11, 0x11), (0xb5, 0x2c, 0x32), (0x21, 0x64, 0xb4), (0x23, 0x76, 0x3e), (0x80, 0x43, 0xad)];

    /// <summary>The page as three bytes to a pixel.</summary>
    public static byte[] Paint(SketchPage page, TimeSpan time, CancellationToken ct)
    {
        var (width, height) = (Math.Clamp(page.Width, 1, MaxDimension), Math.Clamp(page.Height, 1, MaxDimension));
        if (width != page.Width || height != page.Height)
        {
            page = page with { Width = width, Height = height };
        }

        var until = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
        var ink = new byte[width * height];
        foreach (var stroke in page.Strokes)
        {
            Stroke(ink, width, height, stroke, until, ct);
        }

        var pixels = Paper(page);
        for (var at = 0; at < ink.Length; at++)
        {
            if (ink[at] > 0 && ink[at] < Inks.Length)
            {
                Put(pixels, at, Inks[ink[at]], 255);
            }
        }

        foreach (var run in page.Texts.SelectMany(t => t.Runs))
        {
            var color = Inks[Math.Clamp(run.Ink, 1, Inks.Length - 1)];
            SketchFont.Draw(run.Text, run.X, run.Y, run.Size, run.Bold, width, height, () => Watch(until, ct), (x, y, strength) => Dot(x, y, color, strength));
            var underlineThickness = Math.Clamp((int)Round(run.Size / 14), 1, 64);
            for (var line = 0; run.Underline && line < underlineThickness; line++)
            {
                for (var x = Math.Max(0, (int)run.X); x < Math.Min(width, run.X + run.Width); x++)
                {
                    Dot(x, (int)Round(run.Y + run.Size * 1.08) + line, color, 255);
                }
            }
        }

        return pixels;

        void Dot(int x, int y, (byte, byte, byte) color, byte strength)
        {
            if (x >= 0 && y >= 0 && x < width && y < height)
            {
                Put(pixels, y * width + x, color, strength);
            }
        }
    }

    private static byte[] Paper(SketchPage page)
    {
        var pixels = new byte[page.Width * page.Height * 3];
        Array.Fill(pixels, (byte)255);
        var (rows, columns, dots) = (page.Pattern is "grid" or "notebook", page.Pattern is "grid", page.Pattern is "dots");
        for (var y = 0; y < page.Height; y++)
        {
            for (var x = 0; x < page.Width; x++)
            {
                if ((rows && y > 0 && y % 24 == 0) || (columns && x > 0 && x % 24 == 0) || (dots && x > 0 && y > 0 && x % 12 == 0 && y % 12 == 0))
                {
                    Put(pixels, y * page.Width + x, (0xd0, 0xd0, 0xd0), 128);
                }
            }
        }

        return pixels;
    }

    private static void Put(byte[] pixels, int at, (byte R, byte G, byte B) color, byte strength)
    {
        Blend(ref pixels[at * 3], color.R);
        Blend(ref pixels[at * 3 + 1], color.G);
        Blend(ref pixels[at * 3 + 2], color.B);

        void Blend(ref byte under, byte over) => under = (byte)((under * (255 - strength) + over * strength + 127) / 255);
    }

    // --- render.js: paintStroke, samples, stamp, jitter and pressureWidth, for frame 0

    private static void Stroke(byte[] pixels, int width, int height, SketchStroke stroke, long until, CancellationToken ct)
    {
        var strokeInk = (byte)Math.Clamp(stroke.Ink, 0, Inks.Length - 1);
        var points = stroke.Points;
        int index = 0, budget = SampleBudget;
        var paint = (long)SampleBudget * 4;
        (double X, double Y)? previous = null;
        for (var i = 0; i + 2 < points.Length && budget > 0; i += 3)
        {
            var from = Math.Max(0, i - 3);
            if (points[from] is not { } ax || points[from + 1] is not { } ay || points[i] is not { } bx || points[i + 1] is not { } by)
            {
                continue;
            }

            var (ap, bp) = (points[from + 2] ?? double.NaN, points[i + 2] ?? double.NaN);
            var steps = Steps(bx - ax, by - ay);
            for (var n = i > 0 ? 1 : 0; n <= steps && budget-- > 0; n++)
            {
                if (paint <= 0)
                {
                    return;
                }

                Watch(until, ct);
                var t = (double)n / steps;
                var (dx, dy) = Jitter(stroke.Seed, index++);
                var size = Size(stroke, ap + (bp - ap) * t);
                (double X, double Y) target = (ax + (bx - ax) * t + dx, ay + (by - ay) * t + dy);
                var start = previous ?? target;
                var stamps = Steps(target.X - start.X, target.Y - start.Y);
                for (var s = 0; s <= stamps && paint-- > 0; s++)
                {
                    Stamp(pixels, width, height, start.X + (target.X - start.X) * s / stamps, start.Y + (target.Y - start.Y) * s / stamps, size, strokeInk);
                }

                previous = target;
            }
        }
    }

    private static int Steps(double dx, double dy) => (int)Math.Min(4096, Math.Max(1, Math.Ceiling(Math.Sqrt(dx * dx + dy * dy))));

    private static (int, int) Jitter(int seed, int index)
    {
        unchecked
        {
            var value = seed ^ (index * 374761393);
            value = (value ^ (int)((uint)value >> 13)) * 1274126177;
            return ((int)((uint)value % 3) - 1, (int)(((uint)value >> 8) % 3) - 1);
        }
    }

    private static int Size(SketchStroke stroke, double pressure)
    {
        var baseWidth = Math.Clamp(stroke.Width, 0, MaxStrokeSize);
        if (stroke.Mouse)
        {
            return baseWidth;
        }

        var top = Math.Max(baseWidth, Math.Clamp(stroke.Peak, 0, MaxStrokeSize));
        // No pressure at all is no width either, there as here.
        return double.IsNaN(pressure) ? 0 : (int)Round(baseWidth + (top - baseWidth) * Math.Clamp(pressure, 0, 1));
    }

    private static void Stamp(byte[] pixels, int width, int height, double x, double y, int size, byte ink)
    {
        // Far off the page, where a whole number has no room for it.
        if (!(Math.Abs(x) < 1e6 && Math.Abs(y) < 1e6))
        {
            return;
        }

        var first = -(size / 2);
        var (left, top, reach) = ((int)Round(x), (int)Round(y), size / 2.0 * 1.5);
        for (var cy = first; cy < first + size; cy++)
        {
            for (var cx = first; cx < first + size; cx++)
            {
                var (px, py) = (left + cx, top + cy);
                if (px >= 0 && py >= 0 && px < width && py < height && !(size > 2 && Math.Abs(cx) + Math.Abs(cy) > reach))
                {
                    pixels[py * width + px] = ink;
                }
            }
        }
    }

    // As JavaScript rounds: a half goes up, and not to the even one.
    private static double Round(double value) => Math.Floor(value + 0.5);

    private static void Watch(long until, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Stopwatch.GetTimestamp() > until)
        {
            throw new SketchTooLargeException();
        }
    }
}
