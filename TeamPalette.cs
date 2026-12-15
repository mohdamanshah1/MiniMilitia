namespace MiniMilitiaController;

internal enum TeamColor
{
    Red = 1, Orange, Yellow, Green, Cyan, Blue, Purple, Pink
}

internal static class TeamPalette
{
    public static Color Swatch(TeamColor team) => team switch
    {
        TeamColor.Red => Color.FromArgb(241, 68, 72),
        TeamColor.Orange => Color.FromArgb(250, 147, 44),
        TeamColor.Yellow => Color.FromArgb(240, 217, 60),
        TeamColor.Green => Color.FromArgb(89, 222, 100),
        TeamColor.Cyan => Color.FromArgb(58, 220, 225),
        TeamColor.Blue => Color.FromArgb(77, 151, 255),
        TeamColor.Purple => Color.FromArgb(159, 109, 246),
        TeamColor.Pink => Color.FromArgb(249, 94, 188),
        _ => Color.Transparent
    };

    public static TeamColor? ReadMarking(VideoFrame frame, System.Numerics.Vector2 position)
    {
        float scale = frame.Height / 368f;
        int x = (int)MathF.Round(position.X * frame.Width);
        int y = (int)MathF.Round(position.Y * frame.Height);
        int radius = Math.Max(6, (int)(13 * scale));
        int left = Math.Max(1, x - radius), right = Math.Min(frame.Width - 2, x + radius);
        int top = Math.Max(1, y + (int)(2 * scale));
        int bottom = Math.Min(frame.Height - 2, y + (int)(19 * scale));

        Span<int> count = stackalloc int[9];
        Span<int> edge = stackalloc int[9];
        Span<int> minX = stackalloc int[9], maxX = stackalloc int[9];
        Span<int> minY = stackalloc int[9], maxY = stackalloc int[9];
        count.Clear();
        edge.Clear();
        minX.Fill(frame.Width);
        minY.Fill(frame.Height);
        maxX.Clear();
        maxY.Clear();
        int row = frame.Width * 3;

        for (int py = top; py <= bottom; py++)
        {
            for (int px = left; px <= right; px++)
            {
                int i = (py * frame.Width + px) * 3;
                int hue = Hue(frame.Bgr, i);
                if (hue == 0)
                    continue;

                count[hue]++;
                minX[hue] = Math.Min(minX[hue], px);
                maxX[hue] = Math.Max(maxX[hue], px);
                minY[hue] = Math.Min(minY[hue], py);
                maxY[hue] = Math.Max(maxY[hue], py);
                if (MarkingEdge(frame.Bgr, i, i - 3) || MarkingEdge(frame.Bgr, i, i + 3) ||
                    MarkingEdge(frame.Bgr, i, i - row) || MarkingEdge(frame.Bgr, i, i + row))
                    edge[hue]++;
            }
        }

        int best = 0, bestScore = 0, runnerUp = 0;
        for (int hue = 1; hue < count.Length; hue++)
        {
            if (count[hue] < Math.Max(4, 5 * scale * scale) || edge[hue] < 2)
                continue;

            int width = maxX[hue] - minX[hue] + 1, height = maxY[hue] - minY[hue] + 1;
            int area = width * height;
            if (height < 2 || width < 2 || width > 20 * scale || height > 16 * scale ||
                count[hue] < area * .23f || count[hue] > 92 * scale * scale)
                continue;

            // Flat fields of color have little contrasting contour relative to their area.
            int score = Math.Min(count[hue], 3 * edge[hue]) + edge[hue];
            if (score > bestScore)
            {
                runnerUp = bestScore;
                bestScore = score;
                best = hue;
            }
            else
                runnerUp = Math.Max(runnerUp, score);
        }

        return best != 0 && bestScore >= runnerUp * 1.35f ? (TeamColor)best : null;
    }

    private static bool MarkingEdge(byte[] bgr, int i, int neighbor) =>
        Math.Abs(bgr[i] - bgr[neighbor]) + Math.Abs(bgr[i + 1] - bgr[neighbor + 1]) +
        Math.Abs(bgr[i + 2] - bgr[neighbor + 2]) >= 74 && Hue(bgr, i) != Hue(bgr, neighbor);

    internal static int Hue(byte[] bgr, int i)
    {
        int b = bgr[i], g = bgr[i + 1], r = bgr[i + 2];
        int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        int range = max - min;
        if (max < 128 || range < 53 || range * 3 < max)
            return 0;

        int angle = max == r ? 60 * (g - b) / range :
            max == g ? 120 + 60 * (b - r) / range : 240 + 60 * (r - g) / range;
        if (angle < 0)
            angle += 360;

        return (int)(angle switch
        {
            >= 345 or < 14 => TeamColor.Red,
            < 43 => TeamColor.Orange,
            < 71 => TeamColor.Yellow,
            < 160 => TeamColor.Green,
            < 195 => TeamColor.Cyan,
            < 252 => TeamColor.Blue,
            < 289 => TeamColor.Purple,
            _ => TeamColor.Pink
        });
    }
}
