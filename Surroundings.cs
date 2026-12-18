using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct RouteReading(float Gas, float Terrain);

internal readonly record struct Surroundings(RouteReading Here, RouteReading Left, RouteReading Right, RouteReading Above)
{
    public bool NearGas => Here.Gas >= .12f;
    public RouteReading Ahead(float direction) => direction < 0 ? Left : Right;

    public static Surroundings Inspect(VideoFrame frame, GameViewport viewport, Vector2 origin)
    {
        float width = frame.Width * viewport.Width;
        float x = origin.X * frame.Width, y = origin.Y * frame.Height;
        int viewportLeft = (int)MathF.Round(viewport.Left * frame.Width);
        int viewportRight = (int)MathF.Round((viewport.Left + viewport.Width) * frame.Width);
        return new Surroundings(
            Sample(frame, viewportLeft, viewportRight, x - width * .040f, y - frame.Height * .088f,
                x + width * .040f, y + frame.Height * .093f),
            Sample(frame, viewportLeft, viewportRight, x - width * .155f, y - frame.Height * .105f,
                x - width * .035f, y + frame.Height * .105f),
            Sample(frame, viewportLeft, viewportRight, x + width * .035f, y - frame.Height * .105f,
                x + width * .155f, y + frame.Height * .105f),
            Sample(frame, viewportLeft, viewportRight, x - width * .055f, y - frame.Height * .25f,
                x + width * .055f, y - frame.Height * .065f));
    }

    private static RouteReading Sample(VideoFrame frame, int viewportLeft, int viewportRight,
        float left, float top, float right, float bottom)
    {
        int x0 = Math.Max(viewportLeft + 3, (int)left);
        int x1 = Math.Min(viewportRight - 3, (int)right);
        int y0 = Math.Max((int)(frame.Height * .16f), (int)top);
        int y1 = Math.Min(frame.Height - 3, (int)bottom);
        if (x1 - x0 < 10 || y1 - y0 < 10)
            return new RouteReading(0, 1);

        int stride = frame.Width * 3;
        int gas = 0, terrain = 0, samples = 0;
        for (int y = y0; y < y1; y += 3)
        {
            for (int x = x0; x < x1; x += 3)
            {
                int index = y * stride + x * 3;
                if (GasTint(frame.Bgr, index) &&
                    (GasTint(frame.Bgr, index + 6) || GasTint(frame.Bgr, index + 2 * stride)))
                    gas++;

                int brightness = Luma(frame.Bgr, index);
                int contrast = Math.Abs(brightness - Luma(frame.Bgr, index + 6)) +
                    Math.Abs(brightness - Luma(frame.Bgr, index + 2 * stride));
                if (brightness <= 59 || contrast >= 85)
                    terrain++;

                samples++;
            }
        }
        return new RouteReading(gas / (float)samples, terrain / (float)samples);
    }

    private static bool GasTint(byte[] bgr, int index)
    {
        // Gas clouds are a strong yellow-green (about RGB 102,160,56). Jungle foliage and bushes
        // (about 154,177,129) are much paler, so they must not count as gas.
        int blue = bgr[index], green = bgr[index + 1], red = bgr[index + 2];
        return green >= 110 && green - red >= 36 && green - blue >= 62;
    }

    private static int Luma(byte[] bgr, int index) => (bgr[index] + 2 * bgr[index + 1] + bgr[index + 2]) / 4;
}
