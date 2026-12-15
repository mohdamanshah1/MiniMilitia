using System.Globalization;
using System.Numerics;

namespace MiniMilitiaController;

internal static class AimOriginSettings
{
    private static readonly string Location = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MiniMilitiaController", "aim-origin.txt");

    public static Vector2? Load()
    {
        try
        {
            string[] parts = File.ReadAllText(Location).Split(',');
            if (parts.Length == 2 &&
                float.TryParse(parts[0], CultureInfo.InvariantCulture, out float x) &&
                float.TryParse(parts[1], CultureInfo.InvariantCulture, out float y) &&
                x is >= 0 and <= 1 && y is >= 0 and <= 1)
                return new Vector2(x, y);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return null;
    }

    public static bool Save(Vector2 point)
    {
        string temporary = Location + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
            File.WriteAllText(temporary, FormattableString.Invariant($"{point.X:R},{point.Y:R}"));
            File.Move(temporary, Location, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
