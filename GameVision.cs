using System.Diagnostics;
using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct Controls(Vector2 Move, Vector2 Fire, Vector2? AimOrigin)
{
    // Positions are relative to the playable viewport, which can have a cutout on either side.
    public static Controls Classic => new(new(.122f, .767f), new(.815f, .500f), null);
}

internal readonly record struct Target(Vector2 Position, bool Visible, TeamColor? Team = null, int TrackId = 0);
internal readonly record struct GameView(bool InMatch, GameViewport Viewport, Vector2? AimOrigin,
    Target? Opponent, Vector2 CameraShift, float Fuel, bool EmptyMagazine, bool Respawning = false,
    Surroundings Nearby = default, ulong? MagazineSignature = null, bool PlayerTracked = false);

internal sealed class GameVision
{
    private readonly CameraMotion camera = new();
    private readonly MovingSprites movingSprites = new();
    private readonly PlayerNameplates nameplates = new();
    private readonly AvatarTemplate playerTemplate = new();
    private readonly List<Sprite> sprites = new(24);
    private readonly OpponentTracker opponents = new();
    private readonly List<OpponentObservation> observations = new(24);
    private readonly List<Point> redPoints = new(512);
    private byte[] red = [];
    private int[] queue = [];
    private GameViewport viewport = GameViewport.Full;
    private Vector2 lastPlayer;
    private long lastPlayerSeen;

    public GameView Idle(Controls controls) =>
        new(false, viewport, MarkedOrigin(controls), null, Vector2.Zero, 0, false);

    private Vector2? MarkedOrigin(Controls controls) =>
        controls.AimOrigin is { } mark ? viewport.ToScreen(mark) : null;

    public void Reset()
    {
        ResetTarget();
        camera.Reset();
        playerTemplate.Clear();
        lastPlayerSeen = 0;
    }

    public void ResetTarget() => opponents.Reset();

    public void SeedPlayer(VideoFrame frame, Vector2 mark, long now)
    {
        viewport = GameViewport.Measure(frame);
        lastPlayer = viewport.ToScreen(mark);
        playerTemplate.Capture(frame, lastPlayer);
        lastPlayerSeen = now;
    }

    public GameView Analyze(VideoFrame frame, Controls controls, TeamColor? myTeam = null, long now = 0)
    {
        GameViewport nextViewport = GameViewport.Measure(frame);
        if (nextViewport != viewport)
        {
            if (Math.Abs(nextViewport.Left - viewport.Left) > .015f ||
                Math.Abs(nextViewport.Width - viewport.Width) > .025f)
                Reset();
            viewport = nextViewport;
        }

        if (frame.Width <= frame.Height || !HasMatchHud(frame, out float fuel, out bool alive))
        {
            Reset();
            return Idle(controls);
        }

        if (!alive)
        {
            Reset();
            return Idle(controls) with { Fuel = fuel, Respawning = true };
        }

        if (MarkedOrigin(controls) is not { } mark)
            return new(true, viewport, null, null, Vector2.Zero, fuel, MagazineIsEmpty(frame));

        camera.Update(frame, viewport);
        FindSprites(frame, controls);
        AddMovingSprites(frame, movingSprites.Find(frame, camera, viewport, controls));
        AddNameplates(frame, controls);
        if (now == 0)
            now = Stopwatch.GetTimestamp();
        (Vector2 origin, bool playerTracked) = TrackPlayer(frame, mark, myTeam, now);
        CollectOpponents(frame, origin, myTeam);
        Target? target = opponents.Update(frame, origin, camera.ScreenShift, viewport.Width,
            observations, now, myTeam);
        if (target is null && myTeam is null)
        {
            GatherRedPixels(frame, controls);
            if (FindRedMarker(frame, controls, origin) is { } marker)
                target = new Target(marker, false);
        }

        return new(true, viewport, origin, target, camera.ScreenShift, fuel, MagazineIsEmpty(frame),
            Nearby: Surroundings.Inspect(frame, viewport, origin), MagazineSignature: ReadMagazineSignature(frame),
            PlayerTracked: playerTracked);
    }

    private void AddMovingSprites(VideoFrame frame, IReadOnlyList<MovingSprite> movers)
    {
        foreach (MovingSprite moving in movers)
        {
            int nearby = sprites.FindIndex(sprite => Distance(sprite.Position, moving.Position, frame) < .017f);
            if (nearby < 0)
                sprites.Add(new Sprite(moving.Position, moving.Quality, moving.Motion));
            else if (moving.Motion > sprites[nearby].Motion)
                sprites[nearby] = sprites[nearby] with { Motion = moving.Motion };
        }
    }

    private void AddNameplates(VideoFrame frame, Controls controls)
    {
        foreach (Nameplate name in nameplates.Read(frame, viewport))
        {
            int best = -1;
            float nearest = .039f;
            for (int i = 0; i < sprites.Count; i++)
            {
                Sprite sprite = sprites[i];
                if (sprite.Tag != NameplateColor.None || sprite.Position.Y >= name.UnderlineY - .021f)
                    continue;
                float distance = Distance(sprite.Position, name.Body, frame);
                if (distance < nearest)
                {
                    nearest = distance;
                    best = i;
                }
            }

            if (best >= 0)
                sprites[best] = sprites[best] with { Tag = name.Color };
            else if (!Occluded(viewport.ToViewport(name.Body), controls) && PlayerNameplates.HasBody(frame, name.Body))
            {
                int x = (int)(name.Body.X * frame.Width), y = (int)(name.Body.Y * frame.Height);
                sprites.Add(new Sprite(name.Body, .82f, camera.Difference(x, y), Tag: name.Color));
            }
        }
    }

    private (Vector2 Position, bool Tracked) TrackPlayer(VideoFrame frame, Vector2 mark, TeamColor? myTeam, long now)
    {
        double age = lastPlayerSeen == 0 ? double.PositiveInfinity :
            Stopwatch.GetElapsedTime(lastPlayerSeen, now).TotalSeconds;
        bool recent = age <= .55;
        Vector2 shift = new(camera.ScreenShift.X / frame.Width, camera.ScreenShift.Y / frame.Height);
        Vector2 predicted = recent ? lastPlayer + shift * .24f : mark;
        Vector2 imageMatch = default;
        bool matchesImage = recent && playerTemplate.TryFind(frame, predicted, out imageMatch, 12) &&
            !HasNearbyNameplate(frame, imageMatch);

        Sprite? best = null;
        float highest = .29f;
        foreach (Sprite sprite in sprites)
        {
            Vector2 point = sprite.Position;
            if (sprite.Tag != NameplateColor.None || HasNearbyNameplate(frame, point))
                continue;

            float near = Distance(point, predicted, frame);
            float nearMark = Distance(point, mark, frame);
            bool confirmsImage = matchesImage && Distance(point, imageMatch, frame) < .024f;
            if (near > (recent ? .11f : .16f) && !confirmsImage)
                continue;

            TeamColor? team = myTeam.HasValue ? TeamPalette.ReadMarking(frame, point) : null;
            bool knownOwnStripe = myTeam.HasValue && team == myTeam;
            if (!sprite.FaceShape && !confirmsImage && !knownOwnStripe &&
                (!recent || near > .027f || sprite.Quality < .64f))
                continue;

            float score = .55f + sprite.Quality * .18f + (sprite.FaceShape ? .15f : 0) -
                near * (recent ? 5.7f : 4.4f) - nearMark * .7f;
            if (confirmsImage)
                score += .55f;
            if (knownOwnStripe)
                score += .12f;
            else if (myTeam.HasValue && team.HasValue && !confirmsImage)
                score -= .17f;
            if (score > highest)
            {
                highest = score;
                best = sprite;
            }
        }

        if (matchesImage && (best is null || Distance(best.Value.Position, imageMatch, frame) > .034f))
        {
            lastPlayer = imageMatch;
            lastPlayerSeen = now;
            return (lastPlayer, true);
        }

        if (best is { } found)
        {
            lastPlayer = found.Position;
            lastPlayerSeen = now;
            playerTemplate.Capture(frame, lastPlayer);
            return (lastPlayer, true);
        }

        if (ReadNearbyBody(frame, predicted, myTeam) is { } body)
        {
            lastPlayer = body;
            lastPlayerSeen = now;
            playerTemplate.Capture(frame, body);
            return (body, true);
        }

        if (age <= .28)
        {
            lastPlayer = predicted;
            return (predicted, false);
        }

        return (mark, false);
    }

    private Vector2? ReadNearbyBody(VideoFrame frame, Vector2 around, TeamColor? myTeam)
    {
        int centerX = (int)MathF.Round(around.X * frame.Width);
        int centerY = (int)MathF.Round(around.Y * frame.Height);
        int xRadius = (int)(frame.Width * .052f);
        int yRadius = (int)(frame.Height * .065f);
        Vector2? best = null;
        float bestScore = .17f;

        for (int y = Math.Max(centerY - yRadius, 12); y <= Math.Min(centerY + yRadius, frame.Height - 17); y += 3)
        {
            for (int x = Math.Max(centerX - xRadius, 13); x <= Math.Min(centerX + xRadius, frame.Width - 14); x += 3)
            {
                Vector2 point = new((float)x / frame.Width, (float)y / frame.Height);
                if (HasNearbyNameplate(frame, point))
                    continue;

                float silhouette = CompactBodyContrast(frame, x, y, myTeam, out bool stripe);
                if (silhouette < .24f)
                    continue;

                float distance = Distance(point, around, frame);
                float movement = camera.Difference(x, y);
                bool markedSilhouette = distance < .041f && silhouette >= .41f;
                if (!stripe && movement < .20f && !markedSilhouette)
                    continue;
                float score = silhouette * .36f + movement * .33f + (stripe ? .32f : 0) +
                    (markedSilhouette ? .18f : 0) - distance * 3.0f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = point;
                }
            }
        }
        return best;
    }

    private static float CompactBodyContrast(VideoFrame frame, int x, int y, TeamColor? myTeam, out bool stripe)
    {
        int core = 0, outer = 0, colors = 0, upper = 0, lower = 0;
        for (int dy = -8; dy <= 8; dy += 2)
        {
            int row = (y + dy) * frame.Width;
            for (int dx = -6; dx <= 6; dx += 2)
            {
                int i = (row + x + dx) * 3;
                if (DarkPixel(frame.Bgr, i))
                {
                    core++;
                    if (dy < 0) upper++;
                    else lower++;
                }
                else if (myTeam is { } selected && TeamPalette.Hue(frame.Bgr, i) == (int)selected)
                    colors++;
            }

            if (DarkPixel(frame.Bgr, (row + x - 12) * 3)) outer++;
            if (DarkPixel(frame.Bgr, (row + x - 10) * 3)) outer++;
            if (DarkPixel(frame.Bgr, (row + x + 10) * 3)) outer++;
            if (DarkPixel(frame.Bgr, (row + x + 12) * 3)) outer++;
        }
        stripe = colors >= 3;
        return upper < 7 || lower < 8 ? 0 : core / 63f - outer / 36f;
    }

    private static bool DarkPixel(byte[] bgr, int i) =>
        bgr[i] + 2 * bgr[i + 1] + bgr[i + 2] <= 390;

    private bool HasNearbyNameplate(VideoFrame frame, Vector2 point) =>
        sprites.Exists(sprite => sprite.Tag != NameplateColor.None &&
            Distance(sprite.Position, point, frame) < .024f);

    private void CollectOpponents(VideoFrame frame, Vector2 origin, TeamColor? myTeam)
    {
        observations.Clear();
        foreach (Sprite sprite in sprites)
        {
            float distance = Distance(origin, sprite.Position, frame);
            if (distance < OpponentTracker.MinimumSeparation || (sprite.Tag == NameplateColor.None && distance < .020f))
                continue;
            if (sprite.Tag == NameplateColor.None && sprites.Exists(other =>
                    other.Tag != NameplateColor.None && Distance(other.Position, sprite.Position, frame) < .021f))
                continue;

            TeamColor? team = myTeam.HasValue ? TeamPalette.ReadMarking(frame, sprite.Position) : null;
            bool hostileName = sprite.Tag == NameplateColor.Red;
            bool friendly = myTeam is { } selected && !hostileName &&
                (sprite.Tag == NameplateColor.Green || team == selected);
            if (friendly)
                team = myTeam;
            else if (hostileName && team == myTeam)
                team = null;

            bool namedPlayer = sprite.Tag != NameplateColor.None;
            bool strongPose = namedPlayer || (sprite.FaceShape &&
                (distance <= .13f * viewport.Width || sprite.Quality >= .74f) &&
                HasTorsoOutline(frame, sprite.Position));
            observations.Add(new OpponentObservation(sprite.Position, team, sprite.Motion,
                strongPose, friendly, hostileName));
        }
    }

    private static bool HasTorsoOutline(VideoFrame frame, Vector2 position)
    {
        int x = (int)MathF.Round(position.X * frame.Width);
        int y = (int)MathF.Round(position.Y * frame.Height);
        if (x < 13 || x >= frame.Width - 13 || y + 15 >= frame.Height)
            return false;

        int pairedRows = 0;
        for (int dy = 2; dy <= 14; dy += 3)
        {
            bool left = false, right = false;
            int center = ((y + dy) * frame.Width + x) * 3;
            for (int dx = 4; dx <= 10; dx += 2)
            {
                int offset = dx * 3;
                left |= OutlineContrast(frame.Bgr, center - offset, center - offset - 6);
                right |= OutlineContrast(frame.Bgr, center + offset, center + offset + 6);
            }
            if (left && right)
                pairedRows++;
        }
        return pairedRows >= 2;
    }

    private static bool OutlineContrast(byte[] bgr, int first, int second)
    {
        int a = bgr[first] + bgr[first + 1] + bgr[first + 2];
        int b = bgr[second] + bgr[second + 1] + bgr[second + 2];
        return Math.Max(a, b) - Math.Min(a, b) >= 100 && Math.Min(a, b) <= 270;
    }

    private bool HasMatchHud(VideoFrame frame, out float fuel, out bool alive)
    {
        int leftRail = CountPixels(frame, .267f, .012f, .426f, .030f, IsWhiteRail);
        int rightRail = CountPixels(frame, .566f, .012f, .716f, .030f, IsWhiteRail);
        fuel = ReadBoost(frame);
        int health = CountPixels(frame, .284f, .036f, .401f, .066f,
            (r, g, b) => r > 98 && b > 100 && r - g > 30 && b - g > 28);
        int width = (int)(frame.Width * viewport.Width);
        alive = health > width * .024f;
        return (leftRail > width * .065f || rightRail > width * .065f) &&
            (fuel > .045f || alive);
    }

    private float ReadBoost(VideoFrame frame)
    {
        int start = (int)MathF.Round(viewport.X(.289f) * frame.Width);
        int end = (int)MathF.Round(viewport.X(.401f) * frame.Width);
        int middle = (int)MathF.Round(frame.Height * .095f);
        int filled = 0, gap = 0;
        for (int x = start; x < end; x++)
        {
            int blue = 0;
            for (int y = middle - 2; y <= middle + 1; y++)
            {
                int i = (y * frame.Width + x) * 3;
                int b = frame.Bgr[i], g = frame.Bgr[i + 1], r = frame.Bgr[i + 2];
                if (b > 117 && b - g > 38 && b - r > 38)
                    blue++;
            }

            if (blue >= 2)
            {
                filled = x - start + 1;
                gap = 0;
            }
            else if (++gap >= 5)
                break;
        }
        return Math.Clamp((float)filled / Math.Max(1, end - start), 0, 1);
    }

    private ulong? ReadMagazineSignature(VideoFrame frame)
    {
        const float firstCenter = .603f, spacing = .0116f;
        ulong signature = 0;
        int bit = 0;
        for (int digit = 0; digit < 3; digit++)
        {
            float center = firstCenter + spacing * digit;
            for (int row = 0; row < 5; row++)
            {
                int y = (int)MathF.Round((.099f + row * .0048f) * frame.Height);
                for (int column = 0; column < 4; column++)
                {
                    int x = (int)MathF.Round(viewport.X(center - .00435f + column * .0029f) * frame.Width);
                    int i = (y * frame.Width + x) * 3;
                    if (IsWhiteRail(frame.Bgr[i + 2], frame.Bgr[i + 1], frame.Bgr[i]))
                        signature |= 1UL << bit;
                    bit++;
                }
            }
        }
        return BitOperations.PopCount(signature) >= 7 ? signature : null;
    }

    private bool MagazineIsEmpty(VideoFrame frame)
    {
        const float firstCenter = .603f, spacing = .0116f;
        for (int digit = 0; digit < 3; digit++)
        {
            float center = firstCenter + spacing * digit;
            int top = CountPixels(frame, center - .0024f, .097f, center + .0024f, .107f, IsWhiteRail);
            int middle = CountPixels(frame, center - .0017f, .106f, center + .0017f, .112f, IsWhiteRail);
            int bottom = CountPixels(frame, center - .0024f, .113f, center + .0024f, .123f, IsWhiteRail);
            int left = CountPixels(frame, center - .005f, .104f, center - .0017f, .115f, IsWhiteRail);
            int right = CountPixels(frame, center + .0017f, .104f, center + .0052f, .115f, IsWhiteRail);
            if (top < 2 || bottom < 2 || middle > 1 || left < 2 || right < 2)
                return false;
        }
        return true;
    }

    private static bool IsWhiteRail(int r, int g, int b) =>
        r >= 218 && g >= 218 && b >= 218 && Math.Abs(r - b) < 23;

    private int CountPixels(VideoFrame frame, float left, float top, float right, float bottom,
        Func<int, int, int, bool> match)
    {
        int count = 0;
        int startX = (int)(viewport.X(left) * frame.Width);
        int endX = (int)(viewport.X(right) * frame.Width);
        int endY = (int)(bottom * frame.Height);
        for (int y = (int)(top * frame.Height); y < endY; y++)
        {
            for (int x = startX; x < endX; x++)
            {
                int pixel = (y * frame.Width + x) * 3;
                if (match(frame.Bgr[pixel + 2], frame.Bgr[pixel + 1], frame.Bgr[pixel]))
                    count++;
            }
        }
        return count;
    }

    private void FindSprites(VideoFrame frame, Controls controls)
    {
        sprites.Clear();
        int width = frame.Width, height = frame.Height, stride = width * 3;
        byte[] pixels = frame.Bgr;
        int start = (int)(viewport.X(.045f) * width);
        int end = (int)(viewport.X(.958f) * width);
        for (int y = (int)(height * .235f); y < height * .88f; y += 2)
        {
            for (int x = start; x < end; x += 2)
            {
                int offset = y * stride + x * 3;
                if (!Skin(pixels, offset))
                    continue;
                var seed = new Vector2((float)x / width, (float)(y + 5) / height);
                if (Occluded(viewport.ToViewport(seed), controls) ||
                    sprites.Exists(other => Distance(seed, other.Position, frame) < .011f))
                    continue;

                int skin = 0, outline = 0, body = 0, skinX = 0, skinY = 0;
                for (int dy = -5; dy <= 9; dy += 2)
                {
                    for (int dx = -6; dx <= 6; dx += 2)
                    {
                        int i = offset + dy * stride + dx * 3;
                        int blue = pixels[i], green = pixels[i + 1], r = pixels[i + 2];
                        if (dy <= 5 && Skin(pixels, i))
                        {
                            skin++;
                            skinX += dx;
                            skinY += dy;
                        }
                        if (dy <= 5 && r < 87 && green < 87 && blue < 87) outline++;
                        if (dy >= 5 && r < 124 && green < 124 && blue < 119) body++;
                    }
                }

                if (skin is >= 4 and <= 25 && outline >= 6 && body >= 5)
                {
                    int centerX = x + skinX / skin, centerY = y + skinY / skin + 5;
                    Vector2 point = new(centerX / (float)width, centerY / (float)height);
                    if (sprites.Exists(other => Distance(point, other.Position, frame) < .014f))
                        continue;

                    float quality = Math.Min(1, (skin + outline + body) / 44f);
                    sprites.Add(new Sprite(point, quality, camera.Difference(centerX, centerY),
                        skin >= 5 && outline >= 7 && body >= 6));
                }
                if (sprites.Count == 36)
                    return;
            }
        }
    }

    private static bool Skin(byte[] pixels, int offset)
    {
        int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
        return r is >= 139 and <= 234 && g is >= 83 and <= 198 && b >= 49 &&
            r - g is >= 17 and <= 72 && g - b is >= 11 and <= 57 && r - b <= 106;
    }

    private void GatherRedPixels(VideoFrame frame, Controls controls)
    {
        int width = frame.Width, height = frame.Height;
        int size = width * height;
        if (red.Length != size)
        {
            red = new byte[size];
            queue = new int[size];
        }

        Array.Clear(red);
        redPoints.Clear();
        int left = (int)(viewport.X(.035f) * width), right = (int)(viewport.X(.975f) * width);
        int top = (int)(height * .255f), bottom = (int)(height * .923f);
        byte[] pixels = frame.Bgr;
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                int i = y * width + x;
                int b = pixels[i * 3], g = pixels[i * 3 + 1], r = pixels[i * 3 + 2];
                if (r >= 119 && r - g >= 47 && r - b >= 37 && g < 149)
                {
                    var local = new Vector2(((float)x / width - viewport.Left) / viewport.Width,
                        (float)y / height);
                    if (Occluded(local, controls))
                        continue;
                    red[i] = 1;
                    redPoints.Add(new Point(x, y));
                }
            }
        }
    }

    private Vector2? FindRedMarker(VideoFrame frame, Controls controls, Vector2 origin)
    {
        int width = frame.Width, height = frame.Height;
        Vector2? nearest = null;
        float best = float.PositiveInfinity;
        foreach (Point start in redPoints)
        {
            int index = start.Y * width + start.X;
            if (red[index] == 0)
                continue;

            int head = 0, count = 0;
            Visit(index, ref count);
            int minX = start.X, maxX = start.X, minY = start.Y, maxY = start.Y;
            while (head < count)
            {
                int pixel = queue[head++];
                int row = pixel / width, column = pixel - row * width;
                minX = Math.Min(minX, column);
                maxX = Math.Max(maxX, column);
                minY = Math.Min(minY, row);
                maxY = Math.Max(maxY, row);
                Visit(pixel - 1, ref count);
                Visit(pixel + 1, ref count);
                for (int diagonal = -1; diagonal <= 1; diagonal++)
                {
                    Visit(pixel - width + diagonal, ref count);
                    Visit(pixel + width + diagonal, ref count);
                }
            }

            int boxWidth = maxX - minX + 1, boxHeight = maxY - minY + 1;
            if (boxWidth is < 4 or > 33 || boxHeight is < 4 or > 33 ||
                count < 9 || count > boxWidth * boxHeight * .84f ||
                boxWidth > 3 * boxHeight || boxHeight > 3 * boxWidth)
                continue;

            Vector2 point = new((minX + maxX) / (2f * width), (minY + maxY) / (2f * height));
            float distance = Distance(point, origin, frame);
            if (distance < .055f || distance >= best || Occluded(viewport.ToViewport(point), controls))
                continue;
            nearest = point;
            best = distance;
        }
        return nearest;
    }

    private void Visit(int index, ref int end)
    {
        if (red[index] != 0)
        {
            red[index] = 0;
            queue[end++] = index;
        }
    }

    internal static bool Occluded(Vector2 point, Controls controls) =>
        (Math.Abs(point.X - controls.Fire.X) < .080f && Math.Abs(point.Y - controls.Fire.Y) < .163f) ||
        (Math.Abs(point.X - controls.Move.X) < .050f && Math.Abs(point.Y - controls.Move.Y) < .105f) ||
        (point.Y > .80f && (Math.Abs(point.X - .287f) < .055f || Math.Abs(point.X - .714f) < .055f));

    private static float Distance(Vector2 a, Vector2 b, VideoFrame frame)
    {
        Vector2 delta = a - b;
        delta.Y *= (float)frame.Height / frame.Width;
        return delta.Length();
    }

    private readonly record struct Sprite(Vector2 Position, float Quality, float Motion,
        bool FaceShape = false, NameplateColor Tag = NameplateColor.None);
}
