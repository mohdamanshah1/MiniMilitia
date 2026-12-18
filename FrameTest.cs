using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MiniMilitiaController;

/// <summary>
/// Offline check of the vision code: runs it over saved screenshots (in name order, as a video)
/// and writes report.txt plus annotated pictures. Usage:
///   MiniMilitiaController.exe --test-frames &lt;folder of .png&gt; &lt;output folder&gt; [fps]
/// </summary>
internal static class FrameTest
{
    public static void Run(string directory, string output, double fps, int saveFrom = -1, int saveTo = -1)
    {
        Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Directory.CreateDirectory(output);
        var report = new StringBuilder();
        var vision = new GameVision();
        var pilot = new CombatPilot();
        Controls controls = Controls.Classic;
        Vector2? mark = null;
        TeamColor? myTeam = null;
        int reanchors = 0;
        int[] votes = new int[9];
        long start = Stopwatch.GetTimestamp();
        long frameTicks = (long)(Stopwatch.Frequency / fps);
        string[] files = Directory.GetFiles(directory, "*.png").Order(StringComparer.Ordinal).ToArray();
        int saved = 0;

        for (int index = 0; index < files.Length; index++)
        {
            long now = start + index * frameTicks;
            using var source = new Bitmap(files[index]);
            int height = (int)Math.Round(source.Height * 800.0 / source.Width);
            using var scaled = new Bitmap(800, height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(source, 0, 0, 800, height);
            }
            VideoFrame frame = ToFrame(scaled);
            string name = Path.GetFileNameWithoutExtension(files[index]);

            bool seeded = false;
            if (mark is null && vision.FindLocalPlayer(frame, controls) is { } found)
            {
                mark = found.Position;
                myTeam = found.Team;
                controls = controls with { AimOrigin = found.Position };
                Vector2? moveBase = StickFinder.FindBase(frame, vision.Viewport, controls.Move);
                Vector2? fireBase = StickFinder.FindBase(frame, vision.Viewport, controls.Fire);
                report.AppendLine($"sticks found: move={moveBase?.ToString("0.0000") ?? "-"} fire={fireBase?.ToString("0.0000") ?? "-"}" +
                    $" (viewport {vision.Viewport.Left:0.0000}+{vision.Viewport.Width:0.0000})");
                controls = controls with { Move = moveBase ?? controls.Move, Fire = fireBase ?? controls.Fire };
                vision.SeedPlayer(frame, found.Position, now);
                pilot.Reset(now);
                seeded = true;
            }

            GameView view = vision.Analyze(frame, controls, myTeam, now);
            TeamColor? team = view.PlayerTracked && view.AimOrigin is { } me ? TeamPalette.ReadMarking(frame, me) : null;
            if (team is { } t)
                votes[(int)t]++;
            CombatInput? input = view.InMatch && view.AimOrigin.HasValue ? pilot.Decide(frame, view, now) : null;

            // Every 0.4 s (and whenever tracking is lost) look for the player again, as the bot does,
            // and re-anchor if tracking has drifted away from them.
            if (view.InMatch && !view.Respawning && !seeded && index % Math.Max(1, (int)Math.Round(fps * .4)) == 0 &&
                vision.FindLocalPlayer(frame, controls, myTeam) is { } again)
            {
                Vector2 vp = vision.Viewport.ToScreen(again.Position);
                bool drifted = view.AimOrigin is not { } tracked ||
                    Vector2.Distance(new Vector2(tracked.X, tracked.Y * .46f), new Vector2(vp.X, vp.Y * .46f)) > .045f;
                if (!view.PlayerTracked || drifted)
                {
                    controls = controls with { AimOrigin = again.Position };
                    vision.SeedPlayer(frame, again.Position, now);
                    seeded = true;
                    reanchors++;
                }
            }

            string opponent = view.Opponent is { } o
                ? $"enemy ({o.Position.X:0.000},{o.Position.Y:0.000}) {(o.Visible ? "visible" : "off-screen cue")}"
                : "no enemy";
            report.AppendLine(
                $"{name}  match={view.InMatch} respawn={view.Respawning} fuel={view.Fuel:P0} " +
                $"me={(view.AimOrigin is { } p ? $"({p.X:0.000},{p.Y:0.000})" : "-")} tracked={view.PlayerTracked}" +
                $"{(seeded ? $" [found player: {vision.DebugFinder}]" : "")} team={team?.ToString() ?? "-"} | {opponent} | " +
                $"move=({input?.Move.X ?? 0:0.00},{input?.Move.Y ?? 0:0.00}) fire={(input?.Aim is not null)} | {input?.Status}");

            bool inRange = index >= saveFrom && index <= saveTo;
            if (inRange)
            {
                report.AppendLine("    tags: " + string.Join(" ", vision.DebugNameplates.Select(n =>
                    $"{n.Color}@({n.Body.X * 800:0},{n.UnderlineY * 368:0})w{(n.Right - n.Left) * 800:0}")));
                report.AppendLine("    named sprites: " + string.Join(" ", vision.DebugSprites.Where(t => t.Tag != NameplateColor.None)
                    .Select(t => $"{t.Tag}@({t.Position.X * 800:0},{t.Position.Y * 368:0})")));
            }
            bool keep = inRange || (saveFrom < 0 && (seeded || index % Math.Max(1, (int)Math.Round(fps / 2)) == 0));
            if (keep && (inRange || saved < 60))
            {
                Annotate(scaled, view, team, seeded, vision, input, controls);
                scaled.Save(Path.Combine(output, name + "_seen.png"), ImageFormat.Png);
                saved++;
            }
        }

        report.AppendLine();
        report.AppendLine($"detected team: {myTeam?.ToString() ?? "none"}   re-anchors: {reanchors}");
        report.AppendLine("team votes: " + string.Join(", ",
            Enum.GetValues<TeamColor>().Where(c => votes[(int)c] > 0).Select(c => $"{c}={votes[(int)c]}")));
        File.WriteAllText(Path.Combine(output, "report.txt"), report.ToString());
    }

    private static void Annotate(Bitmap picture, GameView view, TeamColor? team, bool seeded, GameVision vision,
        CombatInput? input, Controls controls)
    {
        using Graphics g = Graphics.FromImage(picture);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = picture.Width, h = picture.Height;

        // Stick centres the bot touches (blue crosses).
        foreach (Vector2 stick in new[] { view.Viewport.ToScreen(controls.Move), view.Viewport.ToScreen(controls.Fire) })
        {
            g.DrawLine(Pens.Blue, stick.X * w - 6, stick.Y * h, stick.X * w + 6, stick.Y * h);
            g.DrawLine(Pens.Blue, stick.X * w, stick.Y * h - 6, stick.X * w, stick.Y * h + 6);
        }
        // Shoulder point on the aim line (magenta) and the direction the bot would shoot (green).
        if (view.Gun is { } gun)
        {
            g.FillEllipse(Brushes.Magenta, gun.X * w - 3, gun.Y * h - 3, 6, 6);
            if (input?.Aim is { } aim)
            {
                using Pen pen = new(Color.Lime, 2);
                g.DrawLine(pen, gun.X * w, gun.Y * h, gun.X * w + aim.X * 120, gun.Y * h + aim.Y * 120);
            }
        }

        // Name tags (yellow underline + where the body is assumed), candidate sprites (small squares),
        // and the detected aim line (yellow, from the muzzle).
        foreach (Nameplate name in vision.DebugNameplates)
        {
            Color c = name.Color == NameplateColor.Red ? Color.OrangeRed : Color.LimeGreen;
            using Pen pen = new(c, 1);
            g.DrawLine(pen, name.Body.X * w - 14, name.UnderlineY * h, name.Body.X * w + 14, name.UnderlineY * h);
            g.DrawLine(pen, name.Body.X * w, name.UnderlineY * h, name.Body.X * w, name.Body.Y * h);
        }
        foreach ((Vector2 position, NameplateColor tag) in vision.DebugSprites)
        {
            using Pen pen = new(tag == NameplateColor.Red ? Color.Red : tag == NameplateColor.Green ? Color.Lime : Color.White, 1);
            g.DrawRectangle(pen, position.X * w - 3, position.Y * h - 3, 6, 6);
        }
        if (vision.DebugAimLine is { } line)
        {
            using Pen pen = new(Color.Yellow, 1) { DashStyle = DashStyle.Dot };
            Vector2 start = new(line.Muzzle.X * w, line.Muzzle.Y * h);
            Vector2 end = start + line.Direction * 900;
            g.DrawLine(pen, start.X, start.Y, end.X, end.Y);
            g.FillEllipse(Brushes.Yellow, start.X - 3, start.Y - 3, 6, 6);
        }
        if (view.AimOrigin is { } me)
        {
            using Pen pen = new(seeded ? Color.Lime : view.PlayerTracked ? Color.Cyan : Color.Orange, 2);
            g.DrawEllipse(pen, me.X * w - 12, me.Y * h - 12, 24, 24);
            g.DrawString($"ME {team}", SystemFonts.DefaultFont, Brushes.Cyan, me.X * w + 14, me.Y * h - 6);
            if (view.Opponent is { } o)
            {
                using Pen red = new(Color.Red, 2) { DashStyle = o.Visible ? DashStyle.Solid : DashStyle.Dash };
                g.DrawEllipse(red, o.Position.X * w - 12, o.Position.Y * h - 12, 24, 24);
                g.DrawLine(red, me.X * w, me.Y * h, o.Position.X * w, o.Position.Y * h);
            }
        }
        g.DrawString(view.InMatch ? (view.Respawning ? "RESPAWNING" : "IN MATCH") : "NOT IN MATCH",
            SystemFonts.DefaultFont, Brushes.Yellow, 90, h - 18);
    }

    private static VideoFrame ToFrame(Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        byte[] bgr = new byte[width * height * 3];
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly,
            PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bgr, y * width * 3, width * 3);
        }
        finally { bitmap.UnlockBits(data); }
        return new VideoFrame(width, height, bgr);
    }
}
