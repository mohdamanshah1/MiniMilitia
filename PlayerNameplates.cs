using System.Numerics;

namespace MiniMilitiaController;

internal enum NameplateColor { None, Red, Green }

internal readonly record struct Nameplate(Vector2 Body, float UnderlineY, NameplateColor Color);

internal sealed class PlayerNameplates
{
    private readonly List<Nameplate> found = new(12);
    private byte[] colors = [];

    public IReadOnlyList<Nameplate> Read(VideoFrame frame, GameViewport viewport)
    {
        found.Clear();
        int width = frame.Width, height = frame.Height;
        if (colors.Length != width * height)
            colors = new byte[width * height];

        int left = Math.Max(2, (int)(viewport.X(.025f) * width));
        int right = Math.Min(width - 2, (int)(viewport.X(.978f) * width));
        int top = (int)(height * .27f), bottom = (int)(height * .91f);
        int glyphHeight = Math.Max(5, (int)MathF.Round(height * .025f));
        for (int y = top - glyphHeight; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                int index = y * width + x;
                colors[index] = (byte)Classify(frame.Bgr, index * 3);
            }
        }

        int minimum = Math.Max(8, (int)MathF.Round(height * .022f));
        int maximum = (int)MathF.Round(height * .29f);
        for (int y = top; y < bottom; y++)
        {
            int x = left;
            while (x < right)
            {
                byte color = colors[y * width + x];
                if (color == 0)
                {
                    x++;
                    continue;
                }

                int start = x++;
                while (x < right && colors[y * width + x] == color)
                    x++;

                int length = x - start;
                if (length < minimum || length > maximum ||
                    !HasLetterStrokes(width, start, x, y, glyphHeight, color))
                    continue;

                float center = (start + x - 1) / (2f * width);
                float underline = (float)y / height;
                Vector2 body = new(center, underline - .071f);
                if (found.Exists(tag => Math.Abs(tag.Body.X - center) < .018f &&
                    Math.Abs(tag.UnderlineY - underline) < .029f))
                    continue;

                found.Add(new Nameplate(body, underline, (NameplateColor)color));
                if (found.Count >= 20)
                    return found;
            }
        }
        return found;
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

    private static NameplateColor Classify(byte[] pixel, int i)
    {
        int b = pixel[i], g = pixel[i + 1], r = pixel[i + 2];
        if (r >= 151 && r - g >= 68 && r - b >= 54 && g < 130)
            return NameplateColor.Red;
        if (g >= 154 && g - r >= 75 && g - b >= 47)
            return NameplateColor.Green;
        return NameplateColor.None;
    }

    private static int Luma(byte[] bgr, int i) => (bgr[i] + 2 * bgr[i + 1] + bgr[i + 2]) / 4;
}
