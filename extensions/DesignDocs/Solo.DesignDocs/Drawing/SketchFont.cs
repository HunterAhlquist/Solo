using StbTrueTypeSharp;
namespace Solo.DesignDocs.Drawing;

/// <summary>
/// The one typeface a sketch's text boxes are drawn in here: Roboto, which the app itself uses unless a
/// theme says otherwise. A letter it hasn't got is left out, so what a box says is also given as text.
/// </summary>
internal static unsafe class SketchFont
{
    private static readonly Lazy<StbTrueType.stbtt_fontinfo> Regular = new(() => Load("Roboto_400Regular.ttf"));
    private static readonly Lazy<StbTrueType.stbtt_fontinfo> Bold = new(() => Load("Roboto_700Bold.ttf"));

    private static StbTrueType.stbtt_fontinfo Load(string name) =>
        StbTrueType.CreateFont(SketchReader.Resource(name), 0) ?? throw new InvalidOperationException($"{name} isn't a font.");

    public static double Measure(string text, double size, bool bold)
    {
        var font = (bold ? Bold : Regular).Value;
        var scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(font, (float)size);
        double width = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            width += Advance(font, rune.Value) * scale;
        }

        return width;
    }

    /// <summary>Hands over each pixel the text covers on a page, and how much of it, from its top left corner.</summary>
    /// <param name="watch">Asked before each letter, and throws when there has been enough.</param>
    public static void Draw(string text, double left, double top, double size, bool bold, int pageWidth, int pageHeight, Action watch, Action<int, int, byte> put)
    {
        // No letter reaches further than its own size out of its place.
        if (!(top < pageHeight + size && top > -3 * size))
        {
            return;
        }

        var font = (bold ? Bold : Regular).Value;
        var scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(font, (float)size);
        int ascent, descent, gap;
        StbTrueType.stbtt_GetFontVMetrics(font, &ascent, &descent, &gap);
        // A canvas puts the top of the em square at the top, and the font's own ascent reaches over it.
        var baseline = top + size * ascent / (ascent - descent);
        foreach (var rune in text.EnumerateRunes())
        {
            watch();
            if (!(left < pageWidth + size))
            {
                return;
            }

            // A tab, say, or a letter this font has only an empty box for.
            if (left > -3 * size && StbTrueType.stbtt_FindGlyphIndex(font, rune.Value) != 0)
            {
                int width, height, x, y;
                var bitmap = StbTrueType.stbtt_GetCodepointBitmapSubpixel(font, scale, scale, (float)(left - Math.Floor(left)), 0, rune.Value, &width, &height, &x, &y);
                if (bitmap != null)
                {
                    for (var at = 0; at < width * height; at++)
                    {
                        if (bitmap[at] > 0)
                        {
                            put((int)Math.Floor(left) + x + at % width, (int)Math.Round(baseline) + y + at / width, bitmap[at]);
                        }
                    }

                    StbTrueType.stbtt_FreeBitmap(bitmap, null);
                }
            }

            left += Advance(font, rune.Value) * scale;
        }
    }

    private static int Advance(StbTrueType.stbtt_fontinfo font, int rune)
    {
        int advance, bearing;
        StbTrueType.stbtt_GetCodepointHMetrics(font, rune, &advance, &bearing);
        return advance;
    }
}
