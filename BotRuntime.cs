using System.Diagnostics;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;

namespace MiniMilitiaController;

internal sealed record BotPreview(VideoFrame Frame, GameView View, double Fps, double ProcessingMs, int Touches);

internal sealed class BotRuntime
{
    private readonly object gate = new();
    private readonly GameVision vision = new();
    private readonly CombatPilot pilot = new();
    private readonly string? monitorFile;
    private long lastMonitor;
    private Controls controls = Controls.Classic;
    private TeamColor? myTeam;
    private TouchControls? touch;
    private BotPreview? preview;
    private bool armed, foreground;
    private long lastFrame, fpsStart, previewTime;
    private int frames;
    private double fps;
    private GameViewport activeViewport = GameViewport.Full;
    private bool inMatch;
    private string status = "Connect the phone with scrcpy.";

    public BotRuntime(Vector2? aimOrigin = null, string? monitorFile = null)
    {
        controls = Controls.Classic with { AimOrigin = aimOrigin };
        this.monitorFile = monitorFile;
    }

    public BotPreview? Preview => Volatile.Read(ref preview);
    public (bool Connected, bool Armed, string Status, Controls Controls) State
    {
        get { lock (gate) return (touch is not null, armed, status, controls); }
    }

    public void StartBot()
    {
        lock (gate)
        {
            if (touch is null)
                return;
            if (controls.AimOrigin is null)
            {
                status = "Mark your player in the phone preview.";
                return;
            }

            armed = true;
            vision.ResetTarget();
            pilot.Reset(Stopwatch.GetTimestamp());
            status = "Waiting for a Mini Militia Classic match…";
        }
    }

    public void StopBot()
    {
        lock (gate)
        {
            armed = false;
            ReleaseTouches();
            if (touch is not null)
                status = "Bot stopped. Phone controls released.";
        }
    }

    public void UpdateTeam(TeamColor? team)
    {
        lock (gate)
        {
            if (myTeam == team)
                return;
            myTeam = team;
            ReleaseTouches();
            vision.Reset();
            pilot.Reset(Stopwatch.GetTimestamp());
        }
    }

    public void UpdateControls(Controls settings, VideoFrame? playerSample = null)
    {
        lock (gate)
        {
            armed = false;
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
        setup.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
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
                status = controls.AimOrigin.HasValue ? "Connected. Open a match and click Start bot." :
                    "Connected. Mark your player to start.";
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
            lock (gate) status = "Connection timed out. Open scrcpy and reconnect.";
        }
        catch (SocketException ex)
        {
            lock (gate) status = ex.SocketErrorCode == SocketError.ConnectionRefused
                ? "ADB is unavailable. Open scrcpy and reconnect." : $"Phone connection lost. {ex.Message}";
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
                    status = "Bot stopped because Mini Militia left the foreground.";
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
            if (armed && touch is not null)
            {
                if (view.InMatch && view.AimOrigin.HasValue)
                    command = Drive(frame, view, now);
                else
                {
                    ReleaseTouches();
                    status = view.Respawning ? "Bot paused · waiting to respawn" : "Waiting for a Mini Militia Classic match…";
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

    private CombatInput Drive(VideoFrame frame, GameView view, long now)
    {
        TouchControls controller = touch!;
        CombatInput input = pilot.Decide(frame, view, now);
        controller.Move(view.Viewport.ToScreen(controls.Move), input.Move, frame.Width, frame.Height);
        controller.Shoot(view.Viewport.ToScreen(controls.Fire), input.Aim, frame.Width, frame.Height);
        controller.Reload(view.Viewport.ToScreen(new Vector2(.950f, .106f)), input.Reload, frame.Width, frame.Height);
        status = input.Status;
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
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                Time = DateTimeOffset.UtcNow,
                Connected = touch is not null,
                Armed = armed,
                Foreground = foreground,
                view.InMatch,
                view.Respawning,
                view.PlayerTracked,
                OriginSet = controls.AimOrigin.HasValue,
                TargetVisible = view.Opponent?.Visible ?? false,
                MoveX = command?.Move.X ?? 0,
                MoveY = command?.Move.Y ?? 0,
                Fire = command?.Aim is not null,
                Touches = touch?.Events ?? 0,
                Fps = fps,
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
