using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct MovingSprite(Vector2 Position, float Quality, float Motion);

internal sealed class MovingSprites
{
    private readonly List<MovingSprite> found = new(12);
    private byte[] mask = [];
    private int[] queue = [];

    public IReadOnlyList<MovingSprite> Find(VideoFrame frame, CameraMotion camera, GameViewport viewport,
        Controls controls)
    {
        found.Clear();
        if (!camera.Reliable)
            return found;

        int width = frame.Width / 2, height = frame.Height / 2;
        if (mask.Length != width * height)
        {
            mask = new byte[width * height];
            queue = new int[mask.Length];
        }
        Array.Clear(mask);

        int left = Math.Max(4, (int)(viewport.X(.035f) * width));
        int right = Math.Min(width - 4, (int)(viewport.X(.965f) * width));
        int top = (int)(height * .23f), bottom = (int)(height * .91f);
        int changed = 0;
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                if (camera.ColorChanged(x, y))
                {
                    mask[y * width + x] = 1;
                    changed++;
                }
            }
        }

        // A camera cut, a large explosion or a poor motion estimate can light up the whole scene.
        if (changed > (right - left) * (bottom - top) * .15f)
            return found;

        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                int start = y * width + x;
                if (mask[start] == 0)
                    continue;

                int minX = x, maxX = x, minY = y, maxY = y;
                int count = 0;
                Visit(start, ref count);
                for (int head = 0; head < count; head++)
                {
                    int index = queue[head];
                    int cy = index / width, cx = index - cy * width;
                    minX = Math.Min(minX, cx);
                    maxX = Math.Max(maxX, cx);
                    minY = Math.Min(minY, cy);
                    maxY = Math.Max(maxY, cy);

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                            Visit(index + dy * width + dx, ref count);
                    }
                }

                int boxWidth = maxX - minX + 1, boxHeight = maxY - minY + 1;
                if (boxWidth is < 3 or > 36 || boxHeight is < 6 or > 40 ||
                    count < 16 || boxWidth > boxHeight * 2 || boxHeight > boxWidth * 5)
                    continue;

                if (FindBody(frame, camera, minX, maxX, minY, maxY) is not { } body)
                    continue;

                if (GameVision.Occluded(viewport.ToViewport(body.Position), controls))
                    continue;
                Add(body, frame);
            }
        }
        return found;
    }

    private static MovingSprite? FindBody(VideoFrame frame, CameraMotion camera, int minX, int maxX, int minY, int maxY)
    {
        // Look for contrasting head and torso edges in the current image. The difference mask
        // can cover the position an avatar just left as well as its new position.
        int bestX = 0, bestY = 0;
        float best = 0;
        for (int y = minY + 1; y <= minY + (maxY - minY) * .72f; y += 2)
        {
            for (int x = minX; x <= maxX; x += 2)
            {
                int px = x * 2, py = y * 2;
                if (px < 10 || px >= frame.Width - 10 || py < 10 || py >= frame.Height - 17)
                    continue;

                int head = Edges(frame, px, py - 2);
                int torso = Edges(frame, px, py + 7);
                if (head < 3 || torso < 3)
                    continue;

                float score = Math.Min(head, torso) + .36f * (head + torso);
                score += camera.Difference(px, py + 3) * 3;
                if (score > best)
                {
                    best = score;
                    bestX = px;
                    bestY = py;
                }
            }
        }

        if (best < 6)
            return null;
        Vector2 point = new((float)bestX / frame.Width, (float)(bestY + 3) / frame.Height);
        return new MovingSprite(point, Math.Clamp(best / 27, .28f, .89f),
            Math.Max(.27f, camera.Difference(bestX, bestY + 3)));
    }

    private static int Edges(VideoFrame frame, int x, int y)
    {
        int strength = 0;
        for (int dy = -3; dy <= 3; dy += 2)
        {
            for (int dx = -7; dx <= 5; dx += 2)
            {
                int i = ((y + dy) * frame.Width + x + dx) * 3;
                int j = i + 6;
                int contrast = Math.Abs(frame.Bgr[i] - frame.Bgr[j]) +
                    Math.Abs(frame.Bgr[i + 1] - frame.Bgr[j + 1]) +
                    Math.Abs(frame.Bgr[i + 2] - frame.Bgr[j + 2]);
                if (contrast >= 72)
                    strength++;
            }
        }
        return strength;
    }

    private void Add(MovingSprite body, VideoFrame frame)
    {
        for (int i = 0; i < found.Count; i++)
        {
            Vector2 delta = body.Position - found[i].Position;
            delta.Y *= frame.Height / (float)frame.Width;
            if (delta.LengthSquared() < .027f * .027f)
            {
                if (body.Quality > found[i].Quality)
                    found[i] = body;
                return;
            }
        }
        if (found.Count < 16)
            found.Add(body);
    }

    private void Visit(int index, ref int end)
    {
        if (mask[index] == 0)
            return;
        mask[index] = 0;
        queue[end++] = index;
    }
}
