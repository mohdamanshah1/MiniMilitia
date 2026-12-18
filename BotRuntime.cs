using System.Diagnostics;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;

namespace MiniMilitiaController;

internal sealed record BotPreview(VideoFrame Frame, GameView View, double Fps, double ProcessingMs, int Touches);

internal readonly record struct BotState(bool Connected, bool Armed, bool Starting, string Status,
    Controls Controls, TeamColor? Team, bool AutoTeam);

internal sealed class BotRuntime
{
    private const double AnchorSeconds = .4;        // how often the player position is re-checked
    private const double NextMatchSeconds = 12;     // out of a match this long = detect again next match
    private readonly object gate = new();
    private readonly GameVision vision = new();
    private readonly CombatPilot pilot = new();
    private readonly string? monitorFile;
    private long lastMonitor;
    private Controls controls = Controls.Classic;
    private TeamColor? myTeam;
    private bool autoTeam = true;
    private TouchControls? touch;
    private BotPreview? preview;
    private bool armed, starting, foreground;
    private long lastFrame, fpsStart, previewTime, lastAnchor, outOfMatchSince;
    private TeamColor? candidateTeam;
    private int candidateHits;
    private int frames;
    private double fps;
    private GameViewport activeViewport = GameViewport.Full;
    private bool inMatch;
    private string status = "Connect the phone with USB debugging on.";

    public BotRuntime(Vector2? aimOrigin = null, string? monitorFile = null)
    {
        controls = Controls.Classic with { AimOrigin = aimOrigin };
        this.monitorFile = monitorFile;
    }

    public BotPreview? Preview => Volatile.Read(ref preview);

    public BotState State
    {
        get { lock (gate) return new(touch is not null, armed, starting, status, controls, myTeam, autoTeam); }
    }

    /// <summary>Starts the bot: it finds your soldier (and team, in auto mode) on its own.</summary>
    public void StartBot()
    {
        lock (gate)
        {
            if (touch is null)
                return;
            armed = false;
            starting = true;
            candidateTeam = null;
            candidateHits = 0;
            outOfMatchSince = 0;
            vision.ResetTarget();
            status = "Looking for your player…";
        }
    }

    /// <summary>Starts the bot from a position the user clicked on in the preview.</summary>
    public void StartWithMark(Vector2 mark, VideoFrame? sample)
    {
        lock (gate)
        {
            if (touch is null)
                return;
            ReleaseTouches();
            controls = controls with { AimOrigin = mark };
            vision.Reset();
            long now = Stopwatch.GetTimestamp();
            if (sample is not null)
            {
                vision.SeedPlayer(sample, mark, now);
                if (autoTeam)
                    myTeam = TeamPalette.ReadMarking(sample, vision.Viewport.ToScreen(mark));
            }
            starting = false;
            armed = true;
            lastAnchor = now;
            outOfMatchSince = 0;
            pilot.Reset(now);
            status = "Bot active · using your mark";
        }
    }

    public void StopBot()
    {
        lock (gate)
        {
            armed = false;
            starting = false;
            ReleaseTouches();
            if (touch is not null)
                status = "Bot stopped. Phone controls released.";
        }
    }

    /// <summary>auto = detect the team from your armband; otherwise use <paramref name="team"/> (null = free-for-all).</summary>
    public void SetTeamMode(bool auto, TeamColor? team)
    {
        lock (gate)
        {
            autoTeam = auto;
            if (!auto && myTeam != team)
            {
                myTeam = team;
                vision.ResetTarget();
            }
        }
    }

    public void UpdateControls(Controls settings, VideoFrame? playerSample = null)
    {
        lock (gate)
        {
            armed = false;
            starting = false;
            ReleaseTouches();
            controls = settings;
            vision.Reset();
            if (playerSample is not null && settings.AimOrigin is { } mark)
                vision.SeedPlayer(playerSample, mark, Stopwatch.GetTimestamp());
            status = "Controls updated.";
        }
    }

    public async Task RunAsync(string scrcpyDirectory, CancellationToken token)
    {
        lock (gate) status = "Connecting to the phone…";
        using CancellationTokenSource setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await Adb.EnsureServerAsync(scrcpyDirectory, setup.Token);
            string serial = await Adb.FindPhoneAsync(setup.Token);
            using H264Decoder decoder = new(scrcpyDirectory);
            await using ScrcpySession session = new(serial);
            await session.ConnectAsync(scrcpyDirectory, setup.Token);
            bool gameOpen = await Adb.GameIsOpenAsync(serial, setup.Token);
            lock (gate)
            {
                touch = new TouchControls(session.Control);
                foreground = gameOpen;
                vision.Reset();
                lastFrame = fpsStart = Stopwatch.GetTimestamp();
                previewTime = 0;
                frames = 0;
                fps = 0;
                status = "Connected. Open a match, then press Start bot (F8).";
            }

            using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task video = session.ReadFramesAsync(decoder, OnFrame, lifetime.Token);
            Task watch = WatchGameAsync(serial, lifetime.Token);
            await Task.WhenAny(video, watch);
            await lifetime.CancelAsync();
            try { await Task.WhenAll(video, watch); }
            finally
            {
                lock (gate)
                {
                    armed = false;
                    starting = false;
                    ReleaseTouches();
                    touch = null;
                    Volatile.Write(ref preview, null);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (gate) status = "Disconnected.";
        }
        catch (OperationCanceledException)
        {
            lock (gate) status = "Connection timed out. Check the USB cable; retrying…";
        }
        catch (SocketException ex)
        {
            lock (gate) status = ex.SocketErrorCode == SocketError.ConnectionRefused
                ? "ADB is unavailable; retrying…" : $"Phone connection lost. {ex.Message}";
        }
        catch (Exception ex)
        {
            lock (gate) status = $"Connection ended. {ex.Message}";
        }
    }

    private async Task WatchGameAsync(string serial, CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(400));
        while (await timer.WaitForNextTickAsync(token))
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(900));
            bool gameOpen;
            try { gameOpen = await Adb.GameIsOpenAsync(serial, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { gameOpen = false; }

            lock (gate)
            {
                foreground = gameOpen;
                if (armed && !foreground)
                {
                    armed = false;
                    ReleaseTouches();
                    status = "Bot stopped because Mini Militia left the screen.";
                }
                else if (armed && Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds > 650)
                {
                    ReleaseTouches();
                    status = "Waiting for fresh video…";
                }
            }
        }
    }

    private void OnFrame(VideoFrame frame)
    {
        long now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            lastFrame = now;
            frames++;
            double elapsed = Stopwatch.GetElapsedTime(fpsStart, now).TotalSeconds;
            if (elapsed >= .7)
            {
                fps = frames / elapsed;
                frames = 0;
                fpsStart = now;
            }

            GameView view = foreground ? vision.Analyze(frame, controls, myTeam, now) : vision.Idle(controls);
            if (Math.Abs(activeViewport.Left - view.Viewport.Left) > .012f ||
                Math.Abs(activeViewport.Width - view.Viewport.Width) > .021f)
            {
                ReleaseTouches();
                activeViewport = view.Viewport;
            }
            if (view.InMatch && !inMatch)
                pilot.Reset(now);
            inMatch = view.InMatch;

            CombatInput? command = null;
            if (touch is not null && starting)
                TryBegin(frame, view, now);
            else if (armed && touch is not null)
            {
                view = KeepAnchored(frame, view, now);
                if (!armed)
                {
                    // KeepAnchored decided the match is over: wait for the next one.
                }
                else if (view.InMatch && view.AimOrigin.HasValue)
                    command = Drive(frame, view, now);
                else
                {
                    ReleaseTouches();
                    status = view.Respawning ? "Bot paused · waiting to respawn" : "Waiting for a Mini Militia match…";
                }
            }

            WriteMonitor(view, command, now);
            double processing = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
            if (previewTime == 0 || Stopwatch.GetElapsedTime(previewTime, now).TotalMilliseconds >= 75)
            {
                previewTime = now;
                Volatile.Write(ref preview, new BotPreview(frame with { Bgr = (byte[])frame.Bgr.Clone() },
                    view, fps, processing, touch?.Events ?? 0));
            }
        }
    }

    /// <summary>Waiting to start: find your soldier, confirm the team twice, then take control.</summary>
    private void TryBegin(VideoFrame frame, GameView view, long now)
    {
        if (!foreground)
        {
            status = "Open Mini Militia on your phone…";
            return;
        }
        if (!view.InMatch || view.Respawning)
        {
            status = view.Respawning ? "Waiting for you to respawn…" : "Waiting for a match… start or join one.";
            return;
        }
        if (vision.FindLocalPlayer(frame, controls, autoTeam ? null : myTeam) is not { } found)
        {
            status = "Looking for your player…";
            candidateHits = 0;
            return;
        }

        // In auto mode, read the same armband colour on two frames in a row before trusting it.
        if (autoTeam)
        {
            candidateHits = candidateTeam == found.Team ? candidateHits + 1 : 1;
            candidateTeam = found.Team;
            if (candidateHits < 2)
            {
                status = "Found you · checking your team…";
                return;
            }
            myTeam = found.Team;
        }

        int sticks = CalibrateSticks(frame, view.Viewport);
        controls = controls with { AimOrigin = found.Position };
        vision.SeedPlayer(frame, found.Position, now);
        starting = false;
        armed = true;
        lastAnchor = now;
        outOfMatchSince = 0;
        pilot.Reset(now);
        status = (myTeam is { } team ? $"Bot active · your team: {team}" : "Bot active · free-for-all") +
            (sticks == 2 ? " · sticks found" : " · using saved stick positions");
    }

    /// <summary>
    /// Centres both touches on the real stick bases. The game measures direction from the base,
    /// so this decides how straight the bot moves and how precisely it aims.
    /// </summary>
    private int CalibrateSticks(VideoFrame frame, GameViewport viewport)
    {
        Vector2? move = StickFinder.FindBase(frame, viewport, controls.Move);
        Vector2? fire = StickFinder.FindBase(frame, viewport, controls.Fire);
        controls = controls with { Move = move ?? controls.Move, Fire = fire ?? controls.Fire };
        return (move.HasValue ? 1 : 0) + (fire.HasValue ? 1 : 0);
    }

    private StreamWriter? aimLog;
    private long aimLogStart, aimLogFlush;
    private int aimLogLines;

    /// <summary>
    /// One line per driven frame (monitor mode only): where the gun is, where the target is, the
    /// direction the bot asked for and the direction the gun really points (from the aim line).
    /// </summary>
    private void LogAim(VideoFrame frame, GameView view, CombatInput input, long now)
    {
        if (monitorFile is null || aimLogLines > 400_000)
            return;
        try
        {
            if (aimLog is null)
            {
                aimLog = new StreamWriter(Path.Combine(Path.GetDirectoryName(monitorFile)!, "aimlog.csv"), append: false);
                aimLog.WriteLine("ms,gunX,gunY,targetX,targetY,visible,cmdDeg,laserDeg,moveX,moveY,stickX,stickY");
                aimLogStart = aimLogFlush = now;
            }
            Vector2 gun = view.Gun ?? view.AimOrigin ?? Vector2.Zero;
            Vector2 target = view.Opponent?.Position ?? new Vector2(float.NaN);
            Vector2 stick = view.Viewport.ToScreen(controls.Fire);
            string cmd = input.Aim is { } a ? Degrees(a) : "";
            string laser = view.AimDirection is { } d ? Degrees(d) : "";
            aimLog.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{Stopwatch.GetElapsedTime(aimLogStart, now).TotalMilliseconds:0},{gun.X * frame.Width:0.0},{gun.Y * frame.Height:0.0}," +
                $"{target.X * frame.Width:0.0},{target.Y * frame.Height:0.0},{(view.Opponent?.Visible == true ? 1 : 0)}," +
                $"{cmd},{laser},{input.Move.X:0.00},{input.Move.Y:0.00},{stick.X * frame.Width:0.0},{stick.Y * frame.Height:0.0}"));
            aimLogLines++;
            if (Stopwatch.GetElapsedTime(aimLogFlush, now).TotalSeconds >= 1)
            {
                aimLog.Flush();
                aimLogFlush = now;
            }
        }
        catch (IOException) { }

        static string Degrees(Vector2 v) =>
            (MathF.Atan2(v.Y, v.X) * 180 / MathF.PI).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>While playing: re-find the player every 0.4 s and re-anchor if tracking drifted.</summary>
    private GameView KeepAnchored(VideoFrame frame, GameView view, long now)
    {
        if (!view.InMatch)
        {
            if (view.Respawning)
                outOfMatchSince = 0;
            else if (outOfMatchSince == 0)
                outOfMatchSince = now;
            else if (Stopwatch.GetElapsedTime(outOfMatchSince, now).TotalSeconds > NextMatchSeconds)
            {
                // The match ended. Look for the player (and team) again when the next one starts.
                armed = false;
                starting = true;
                candidateTeam = null;
                candidateHits = 0;
                outOfMatchSince = 0;
                ReleaseTouches();
                status = "Match over · waiting for the next match…";
            }
            return view;
        }

        outOfMatchSince = 0;
        if (Stopwatch.GetElapsedTime(lastAnchor, now).TotalSeconds < AnchorSeconds)
            return view;
        lastAnchor = now;
        if (vision.FindLocalPlayer(frame, controls, myTeam) is not { } found)
            return view;

        Vector2 screen = vision.Viewport.ToScreen(found.Position);
        bool drifted = view.AimOrigin is not { } tracked ||
            Vector2.Distance(new Vector2(tracked.X, tracked.Y * frame.Height / frame.Width),
                new Vector2(screen.X, screen.Y * frame.Height / frame.Width)) > .045f;
        if (view.PlayerTracked && !drifted)
            return view;

        controls = controls with { AimOrigin = found.Position };
        vision.SeedPlayer(frame, found.Position, now);
        return view with { AimOrigin = screen, PlayerTracked = true };
    }

    private CombatInput Drive(VideoFrame frame, GameView view, long now)
    {
        TouchControls controller = touch!;
        CombatInput input = pilot.Decide(frame, view, now);
        controller.Move(view.Viewport.ToScreen(controls.Move), input.Move, frame.Width, frame.Height);
        controller.Shoot(view.Viewport.ToScreen(controls.Fire), input.Aim, frame.Width, frame.Height);
        controller.Reload(view.Viewport.ToScreen(new Vector2(.950f, .106f)), input.Reload, frame.Width, frame.Height);
        status = input.Status;
        LogAim(frame, view, input, now);
        return input;
    }

    private void WriteMonitor(GameView view, CombatInput? command, long now)
    {
        if (monitorFile is null || (lastMonitor != 0 &&
            Stopwatch.GetElapsedTime(lastMonitor, now).TotalMilliseconds < 260))
            return;

        lastMonitor = now;
        string temporary = monitorFile + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(monitorFile)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                Time = DateTimeOffset.UtcNow,
                Connected = touch is not null,
                Armed = armed,
                Starting = starting,
                Foreground = foreground,
                view.InMatch,
                view.Respawning,
                view.PlayerTracked,
                Team = myTeam?.ToString(),
                AutoTeam = autoTeam,
                OriginSet = controls.AimOrigin.HasValue,
                Player = view.AimOrigin is { } p ? new[] { p.X, p.Y } : null,
                TargetVisible = view.Opponent?.Visible ?? false,
                Target = view.Opponent is { } o ? new[] { o.Position.X, o.Position.Y } : null,
                MoveX = command?.Move.X ?? 0,
                MoveY = command?.Move.Y ?? 0,
                Fire = command?.Aim is not null,
                Touches = touch?.Events ?? 0,
                Fps = fps,
                MoveStick = new[] { controls.Move.X, controls.Move.Y },
                FireStick = new[] { controls.Fire.X, controls.Fire.Y },
                Status = status
            }));
            File.Move(temporary, monitorFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void ReleaseTouches()
    {
        try { touch?.Release(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
    }
}
