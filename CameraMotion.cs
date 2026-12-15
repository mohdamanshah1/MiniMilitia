using System.Numerics;

namespace MiniMilitiaController;

internal sealed class CameraMotion
{
    private readonly int[] anchors = new int[256];
    private byte[] current = [], previous = [];
    private int[] currentColor = [], previousColor = [];
    private int width, height;
    private bool initialized;
    private int shiftX, shiftY;

    public bool Reliable { get; private set; }
    public Vector2 ScreenShift => Reliable ? new Vector2(2 * shiftX, 2 * shiftY) : Vector2.Zero;

    public void Reset()
    {
        initialized = false;
        Reliable = false;
        shiftX = shiftY = 0;
    }

    public void Update(VideoFrame frame, GameViewport view)
    {
        if (width != frame.Width / 2 || height != frame.Height / 2)
        {
            width = frame.Width / 2;
            height = frame.Height / 2;
            current = new byte[width * height];
            previous = new byte[current.Length];
            currentColor = new int[current.Length];
            previousColor = new int[current.Length];
            Reset();
        }

        (current, previous) = (previous, current);
        (currentColor, previousColor) = (previousColor, currentColor);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * frame.Width + x) * 6;
                int index = y * width + x;
                int b = frame.Bgr[i], g = frame.Bgr[i + 1], r = frame.Bgr[i + 2];
                current[index] = (byte)((b + 2 * g + r) / 4);
                currentColor[index] = (r << 16) | (g << 8) | b;
            }
        }

        Reliable = false;
        if (!initialized)
        {
            initialized = true;
            return;
        }

        int end = (int)(view.X(.97f) * width);
        int start = Math.Max(15, (int)(view.X(.03f) * width));
        end = Math.Min(width - 15, end);
        int count = 0;
        for (int y = height / 4; y < height - 18 && count < anchors.Length; y += 7)
        {
            for (int x = start; x < end && count < anchors.Length; x += 7)
            {
                float localX = (x / (float)width - view.Left) / view.Width;
                if ((localX is > .32f and < .68f && y < height * .68f) ||
                    (localX > .71f && y < height * .67f) ||
                    (localX < .24f && y > height * .67f))
                    continue;

                int selected = y * width + x;
                int maximum = 23;
                for (int dy = -2; dy <= 2; dy += 2)
                {
                    for (int dx = -2; dx <= 2; dx += 2)
                    {
                        int i = selected + dy * width + dx;
                        int contrast = Math.Abs(previous[i - 1] - previous[i + 1]) +
                            Math.Abs(previous[i - width] - previous[i + width]);
                        if (contrast > maximum)
                        {
                            maximum = contrast;
                            anchors[count] = i;
                        }
                    }
                }
                if (maximum > 23)
                    count++;
            }
        }

        if (count < 14)
            return;

        int best = Cost(0, 0, count);
        int bestX = 0, bestY = 0;
        for (int dy = -10; dy <= 10; dy += 2)
        {
            for (int dx = -12; dx <= 12; dx += 2)
                Consider(dx, dy, count, ref best, ref bestX, ref bestY);
        }

        int coarseX = bestX, coarseY = bestY;
        for (int dy = coarseY - 1; dy <= coarseY + 1; dy++)
        {
            for (int dx = coarseX - 1; dx <= coarseX + 1; dx++)
                Consider(dx, dy, count, ref best, ref bestX, ref bestY);
        }

        Reliable = best < count * 15 && Math.Abs(bestX) < 13 && Math.Abs(bestY) < 11;
        shiftX = bestX;
        shiftY = bestY;
    }

    public bool ColorChanged(int x, int y)
    {
        int oldX = x - shiftX, oldY = y - shiftY;
        if ((uint)oldX >= (uint)width || (uint)oldY >= (uint)height)
            return false;

        int now = currentColor[y * width + x], before = previousColor[oldY * width + oldX];
        int red = Math.Abs((now >> 16) - (before >> 16));
        int green = Math.Abs(((now >> 8) & 255) - ((before >> 8) & 255));
        int blue = Math.Abs((now & 255) - (before & 255));
        return red + green + blue >= 70 && Math.Max(red, Math.Max(green, blue)) >= 30;
    }

    public float Difference(int fullX, int fullY)
    {
        if (!Reliable)
            return 0;

        int x = fullX / 2, y = fullY / 2;
        if (x - shiftX < 4 || x - shiftX >= width - 4 ||
            y - shiftY < 5 || y - shiftY >= height - 5 ||
            x < 4 || x >= width - 4 || y < 5 || y >= height - 5)
            return 0;

        int changed = 0;
        for (int dy = -4; dy <= 4; dy += 2)
        {
            for (int dx = -3; dx <= 3; dx += 2)
            {
                int i = (y + dy) * width + x + dx;
                if (Math.Abs(current[i] - previous[i - shiftY * width - shiftX]) >= 23)
                    changed++;
            }
        }
        return changed / 20f;
    }

    private void Consider(int dx, int dy, int count, ref int best, ref int bestX, ref int bestY)
    {
        int candidate = Cost(dx, dy, count);
        if (candidate < best)
        {
            best = candidate;
            bestX = dx;
            bestY = dy;
        }
    }

    private int Cost(int dx, int dy, int count)
    {
        int offset = dy * width + dx;
        int sum = 2 * (Math.Abs(dx) + Math.Abs(dy));
        for (int i = 0; i < count; i++)
        {
            int index = anchors[i];
            sum += Math.Min(29, Math.Abs(previous[index] - current[index + offset]));
        }
        return sum;
    }
}
