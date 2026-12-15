using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct GameViewport(float Left, float Width)
{
    public static GameViewport Full => new(0, 1);

    public Vector2 ToScreen(Vector2 position) => new(Left + position.X * Width, position.Y);
    public Vector2 ToViewport(Vector2 position) => new((position.X - Left) / Width, position.Y);
    public float X(float position) => Left + position * Width;

    public static GameViewport Measure(VideoFrame frame)
    {
        int left = 0, right = frame.Width - 1;
        int limit = frame.Width / 7;
        while (left < limit && IsBlackColumn(frame, left))
            left += 2;
        while (right > frame.Width - 1 - limit && IsBlackColumn(frame, right))
            right -= 2;

        // A completely dark scene does not provide reliable alignment information.
        if (left >= limit || right <= frame.Width - 1 - limit)
            return Full;

        return new((float)left / frame.Width, (float)(right - left + 1) / frame.Width);
    }

    private static bool IsBlackColumn(VideoFrame frame, int x)
    {
        int dark = 0;
        for (int sample = 1; sample <= 16; sample++)
        {
            int y = sample * frame.Height / 17;
            int i = (y * frame.Width + x) * 3;
            if (frame.Bgr[i] < 15 && frame.Bgr[i + 1] < 15 && frame.Bgr[i + 2] < 15)
                dark++;
        }
        return dark >= 15;
    }
}
