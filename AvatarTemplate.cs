using System.Numerics;

namespace MiniMilitiaController;

internal sealed class AvatarTemplate
{
    private const int BodySamples = 35;
    private readonly byte[] template = new byte[BodySamples * 3];
    private bool hasReference;

    public void Clear() => hasReference = false;

    public void Capture(VideoFrame frame, Vector2 position)
    {
        int x = (int)MathF.Round(position.X * frame.Width);
        int y = (int)MathF.Round(position.Y * frame.Height);
        hasReference = false;
        if (!Inside(frame, x, y))
            return;

        int sample = 0;
        int min = 255, max = 0;
        for (int dy = -6; dy <= 12; dy += 3)
        {
            for (int dx = -4; dx <= 4; dx += 2)
            {
                int pixel = ((y + dy) * frame.Width + x + dx) * 3;
                byte b = frame.Bgr[pixel], g = frame.Bgr[pixel + 1], r = frame.Bgr[pixel + 2];
                template[sample++] = b;
                template[sample++] = g;
                template[sample++] = r;
                int luminance = (r + g * 2 + b) / 4;
                min = Math.Min(min, luminance);
                max = Math.Max(max, luminance);
            }
        }
        hasReference = max - min >= 56;
    }

    public bool TryFind(VideoFrame frame, Vector2 predicted, out Vector2 position, int radius = 6)
    {
        int x = (int)MathF.Round(predicted.X * frame.Width);
        int y = (int)MathF.Round(predicted.Y * frame.Height);
        int bestScore = int.MaxValue;
        position = predicted;
        if (!hasReference)
            return false;
        for (int dy = -radius; dy <= radius; dy += 2)
        {
            for (int dx = -radius; dx <= radius; dx += 2)
            {
                int px = x + dx, py = y + dy;
                if (!Inside(frame, px, py))
                    continue;

                int sample = 0, close = 0, score = 0;
                for (int by = -6; by <= 12; by += 3)
                {
                    for (int bx = -4; bx <= 4; bx += 2)
                    {
                        int i = ((py + by) * frame.Width + px + bx) * 3;
                        int difference = Math.Abs(frame.Bgr[i] - template[sample++]) +
                            Math.Abs(frame.Bgr[i + 1] - template[sample++]) +
                            Math.Abs(frame.Bgr[i + 2] - template[sample++]);
                        score += difference;
                        if (difference <= 54)
                            close++;
                    }
                }

                score += 8 * (Math.Abs(dx) + Math.Abs(dy));
                if (close >= 27 && score < bestScore)
                {
                    bestScore = score;
                    position = new Vector2(px / (float)frame.Width, py / (float)frame.Height);
                }
            }
        }
        return bestScore <= BodySamples * 48;
    }

    private static bool Inside(VideoFrame frame, int x, int y) =>
        x >= 4 && x < frame.Width - 4 && y >= 6 && y < frame.Height - 12;
}
