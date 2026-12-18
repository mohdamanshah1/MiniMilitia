using System.Numerics;

namespace MiniMilitiaController;

/// <summary>
/// Finds the centres of the two on-screen joysticks. The game reads a stick's direction from its
/// fixed base circle, not from where the finger lands, so a touch that starts off-centre bends every
/// move and every shot (20 px off made "aim right" shoot 30 degrees upward). Each base is a pale ring
/// of radius about 18 px at 800 px width, darker inside and outside. The smaller knob ring (radius
/// about 13-16 px) is left out by the radius range.
/// </summary>
internal static class StickFinder
{
    private const int Samples = 48;

    /// <summary>Returns the base centre (viewport-relative) near <paramref name="expected"/>, or null.</summary>
    public static Vector2? FindBase(VideoFrame frame, GameViewport viewport, Vector2 expected)
    {
        float scale = frame.Width / 800f;
        Vector2 screen = viewport.ToScreen(expected);
        int cx = (int)MathF.Round(screen.X * frame.Width), cy = (int)MathF.Round(screen.Y * frame.Height);
        int search = (int)(40 * scale);
        Span<float> cos = stackalloc float[Samples], sin = stackalloc float[Samples];
        for (int i = 0; i < Samples; i++)
        {
            cos[i] = MathF.Cos(i * MathF.Tau / Samples);
            sin[i] = MathF.Sin(i * MathF.Tau / Samples);
        }

        int bestHits = 0;
        float bestX = 0, bestY = 0;
        for (float radius = 17.5f * scale; radius <= 18.6f * scale; radius += .5f * scale)
        {
            float inner = radius - 2.5f * scale, outer = radius + 3f * scale;
            for (int y = cy - search; y <= cy + search; y++)
            {
                for (int x = cx - search; x <= cx + search; x++)
                {
                    int hits = 0;
                    for (int i = 0; i < Samples; i++)
                    {
                        int ring = Luma(frame, x + cos[i] * radius, y + sin[i] * radius);
                        if (ring < 165)
                            continue;
                        if (ring - Luma(frame, x + cos[i] * inner, y + sin[i] * inner) >= 35 &&
                            ring - Luma(frame, x + cos[i] * outer, y + sin[i] * outer) >= 35)
                            hits++;
                    }
                    if (hits > bestHits)
                    {
                        bestHits = hits;
                        bestX = x;
                        bestY = y;
                    }
                }
            }
        }

        if (bestHits < Samples / 2)
            return null;
        return viewport.ToViewport(new Vector2(bestX / frame.Width, bestY / frame.Height));
    }

    private static int Luma(VideoFrame frame, float x, float y)
    {
        int px = (int)MathF.Round(x), py = (int)MathF.Round(y);
        if (px < 0 || py < 0 || px >= frame.Width || py >= frame.Height)
            return 0;
        int i = (py * frame.Width + px) * 3;
        return (frame.Bgr[i] + 2 * frame.Bgr[i + 1] + frame.Bgr[i + 2]) / 4;
    }
}
