using System.Numerics;

namespace MiniMilitiaController;

internal enum NameplateColor { None, Red, Green }

/// <summary>A name tag. Left/Right are the ends of the coloured bar under the name (it is also the
/// player's health bar, so it shrinks as they get hurt but stays centred under the name).</summary>
internal readonly record struct Nameplate(Vector2 Body, float UnderlineY, NameplateColor Color, float Left = 0, float Right = 0);

internal sealed class PlayerNameplates
{
    private readonly List<Nameplate> found = new(12);
    private byte[] colors = [];
    public IReadOnlyList<Nameplate> Last => found;

    public IReadOnlyList<Nameplate> Read(VideoFrame frame, GameViewport viewport)
    {
        found.Clear();
        int width = frame.Width, height = frame.Height;
        if (colors.Length != width * height)
            colors = new byte[width * height];

        int left = Math.Max(2, (int)(viewport.X(.025f) * width));
        int right = Math.Min(width - 2, (int)(viewport.X(.978f) * width));
        int top = (int)(height * .15f), bottom = (int)(height * .91f);
        int glyphHeight = Math.Max(5, (int)MathF.Round(height * .025f));
        for (int y = top - glyphHeight - 6; y < bottom + 7; y++)
        {
            for (int x = left; x < right; x++)
            {
                int index = y * width + x;
                colors[index] = Classify(frame.Bgr, index * 3);
            }
        }

        // The bar under a name is the health bar: about 35 px at full health, a few px when nearly dead.
        int minimum = Math.Max(5, (int)MathF.Round(height * .014f));
        int maximum = (int)MathF.Round(height * .29f);
        for (int y = top; y < bottom; y++)
        {
            int x = left;
            while (x < right)
            {
                byte color = colors[y * width + x];
                if (color is 0 or White)
                {
                    x++;
                    continue;
                }

                int start = x++;
                while (x < right && colors[y * width + x] == color)
                    x++;

                // Team games write names in red or green; free-for-all writes white names
                // with a red underline. Either way the underline colour tells friend from foe.
                int length = x - start;
                if (length < minimum || length > maximum || !IsFlatBar(width, start, x, y, color) ||
                    !(HasLetterStrokes(width, start, x, y, glyphHeight, color) ||
                      (color == (byte)NameplateColor.Red && HasLetterStrokes(width, start, x, y, glyphHeight, White))))
                    continue;

                float center = (start + x - 1) / (2f * width);
                float underline = (float)y / height;
                Vector2 body = new(center, underline - BodyAboveBar);
                Nameplate tag = new(body, underline, (NameplateColor)color, (float)start / width, (float)(x - 1) / width);
                int same = found.FindIndex(other => Math.Abs(other.Body.X - center) < .018f &&
                    Math.Abs(other.UnderlineY - underline) < .029f);
                if (same >= 0)
                {
                    // Keep the lowest: the bar sits under the letters.
                    if (underline > found[same].UnderlineY)
                        found[same] = tag;
                    continue;
                }

                found.Add(tag);
                if (found.Count >= 20)
                    goto done;
            }
        }
    done:
        // A stroke inside a red name can pass for a bar; the real bar is the lowest one under the name.
        found.RemoveAll(upper => found.Exists(lower => lower.UnderlineY > upper.UnderlineY &&
            lower.UnderlineY - upper.UnderlineY < .04f && Math.Abs(lower.Body.X - upper.Body.X) < .05f));
        return found;
    }

    /// <summary>
    /// The bar under a name is a flat strip 2-3 px thick with clear space above and below it.
    /// Filled shapes (the off-screen arrows, a pressed stick) and slanted lines (your laser) are not.
    /// </summary>
    private bool IsFlatBar(int width, int left, int right, int y, byte color)
    {
        // The strip is the run of rows (through y) that are at least half filled over this span.
        // After video scaling it is 2-4 rows, often with a soft partial row on top.
        int above = 0, below = 0;
        while (above < 5 && Coverage(width, left, right, y - above - 1, color) >= .5f)
            above++;
        while (below < 5 && Coverage(width, left, right, y + below + 1, color) >= .5f)
            below++;
        int thickness = above + below + 1;
        return thickness is >= 2 and <= 4 &&
            Coverage(width, left, right, y - above - 1, color) <= .35f &&
            Coverage(width, left, right, y + below + 1, color) <= .35f;
    }

    private float Coverage(int width, int left, int right, int y, byte color)
    {
        int count = 0;
        for (int x = left; x < right; x++)
            if (colors[y * width + x] == color)
                count++;
        return (float)count / (right - left);
    }

    public static bool HasBody(VideoFrame frame, Vector2 point)
    {
        int x = (int)MathF.Round(point.X * frame.Width);
        int y = (int)MathF.Round(point.Y * frame.Height);
        if (x < 9 || x >= frame.Width - 9 || y < 11 || y >= frame.Height - 11)
            return false;

        int topEdges = 0, bottomEdges = 0, dark = 0;
        int step = frame.Width * 3;
        for (int dy = -10; dy <= 8; dy += 2)
        {
            for (int dx = -7; dx <= 7; dx += 2)
            {
                int i = ((y + dy) * frame.Width + x + dx) * 3;
                int light = Luma(frame.Bgr, i);
                if (light < 91)
                    dark++;
                int edge = Math.Abs(light - Luma(frame.Bgr, i + 6)) +
                    Math.Abs(light - Luma(frame.Bgr, i + 2 * step));
                if (edge >= 38)
                {
                    if (dy < 0) topEdges++;
                    else bottomEdges++;
                }
            }
        }
        return dark >= 7 && topEdges >= 4 && bottomEdges >= 4;
    }

    private bool HasLetterStrokes(int width, int left, int right, int y, int height, byte color)
    {
        int rows = 0;
        for (int above = 2; above <= height; above++)
        {
            int colored = 0, runs = 0;
            bool previous = false;
            for (int x = left; x < right; x++)
            {
                bool current = colors[(y - above) * width + x] == color;
                if (current)
                {
                    colored++;
                    if (!previous)
                        runs++;
                }
                previous = current;
            }

            if (runs >= 2 && colored >= (right - left) * .16f && colored <= (right - left) * .91f)
                rows++;
        }
        return rows >= 3;
    }

    private const byte White = 3;

    /// <summary>
    /// Chest height above the bar, as a fraction of screen height. Measured on live frames:
    /// chest ≈ 34 px and head ≈ 52 px above the bar at 368 px height. Aiming here hits the upper chest.
    /// </summary>
    public const float BodyAboveBar = .097f;

    private static byte Classify(byte[] pixel, int i)
    {
        int b = pixel[i], g = pixel[i + 1], r = pixel[i + 2];
        if (r >= 151 && r - g >= 68 && r - b >= 54 && g < 130)
            return (byte)NameplateColor.Red;
        if (g >= 154 && g - r >= 75 && g - b >= 47)
            return (byte)NameplateColor.Green;
        // Name letters are pure white; the sky (about 200,218,222) is not.
        if (r >= 232 && g >= 232 && b >= 232)
            return White;
        return (byte)NameplateColor.None;
    }

    private static int Luma(byte[] bgr, int i) => (bgr[i] + 2 * bgr[i + 1] + bgr[i + 2]) / 4;
}
