using System.Diagnostics;
using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct CombatInput(Vector2 Move, Vector2? Aim, bool Reload, string Status);

internal sealed class CombatPilot
{
    private long start, lastFrame, lastCue, nextReload, reloadUntil;
    private long movementWindow, boostUntil, nextBoost, resumeMovementAt, nextMovementRetry, detourUntil;
    private bool recharging, wantsFire;
    private long lastAmmoProgress, resumeFireAt;
    private ulong? lastMagazineSignature;
    private const double FireGraceSeconds = .25;
    private Vector2 previousOpponent, lead, aim = Vector2.UnitX, cue;
    private bool hadOpponent, hadMeasurement, hadTrackedPlayer;
    private long lastClear;
    private Vector2 previousOrigin;
    private int targetId, stationaryWindows;
    private float travel, facing = 1, patrolDirection;

    public void Reset(long now)
    {
        start = lastFrame = movementWindow = now;
        lastCue = nextReload = reloadUntil = boostUntil = nextBoost = 0;
        recharging = wantsFire = false;
        lastAmmoProgress = resumeFireAt = resumeMovementAt = nextMovementRetry = 0;
        lastMagazineSignature = null;
        previousOpponent = lead = Vector2.Zero;
        aim = Vector2.UnitX;
        hadOpponent = hadMeasurement = hadTrackedPlayer = false;
        lastClear = 0;
        previousOrigin = Vector2.Zero;
        targetId = stationaryWindows = 0;
        travel = patrolDirection = 0;
        detourUntil = 0;
        facing = 1;
    }

    public CombatInput Decide(VideoFrame frame, GameView view, long now)
    {
        if (view.AimOrigin is not { } marked)
            return new CombatInput(Vector2.Zero, null, false, "Set aim origin in the phone preview.");

        float dt = Math.Clamp((float)Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds, .008f, .1f);
        lastFrame = now;
        Vector2 origin = Pixels(marked, frame);
        Vector2 step = origin - previousOrigin - view.CameraShift;
        bool trackedMovement = view.PlayerTracked && hadTrackedPlayer && step.LengthSquared() < frame.Width * frame.Width * .005f;
        travel += Math.Min(25, trackedMovement ? step.Length() : view.CameraShift.Length());
        previousOrigin = origin;
        hadTrackedPlayer = view.PlayerTracked;

        int nextId = view.Opponent?.TrackId ?? 0;
        if (nextId != targetId)
        {
            targetId = nextId;
            lastCue = 0;
            lead = Vector2.Zero;
            hadOpponent = hadMeasurement = false;
            lastClear = 0;
            wantsFire = false;
        }

        if (view.Opponent is { } indicator)
        {
            cue = Pixels(indicator.Position, frame);
            lastCue = now;
        }

        bool clearTarget = view.Opponent is { Visible: true };
        if (clearTarget)
            lastClear = now;
        // A target that drops out of detection for a frame or two is still there: keep shooting at
        // where it is heading instead of lifting the finger (which stops automatic fire).
        double sinceClear = lastClear == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(lastClear, now).TotalSeconds;
        bool holdingFire = !clearTarget && view.Opponent is { TrackId: > 0 } && sinceClear < FireGraceSeconds;
        bool hasDirection = lastCue != 0 && Stopwatch.GetElapsedTime(lastCue, now).TotalMilliseconds <= 520;
        Vector2 delta = hasDirection ? cue - origin : new Vector2(facing * frame.Width / 3f, 0);

        bool blocked = false;
        if (Stopwatch.GetElapsedTime(movementWindow, now).TotalMilliseconds >= 560)
        {
            blocked = travel < frame.Width * .014f;
            stationaryWindows = blocked ? Math.Min(4, stationaryWindows + 1) : 0;
            movementWindow = now;
            travel = 0;
        }

        if (Math.Abs(delta.X) > frame.Width * .040f && hasDirection)
            facing = MathF.Sign(delta.X);

        double elapsed = Stopwatch.GetElapsedTime(start, now).TotalSeconds;
        Surroundings surroundings = view.Nearby;
        if (patrolDirection == 0)
            patrolDirection = surroundings.Left.Terrain + surroundings.Left.Gas <
                surroundings.Right.Terrain + surroundings.Right.Gas ? -1 : 1;
        bool detouring = now < detourUntil;
        float horizontal = detouring || !hasDirection ? patrolDirection : facing;
        if (!detouring && clearTarget && Math.Abs(delta.X) < frame.Width * .072f)
            horizontal = -facing * .63f;

        RouteReading ahead = surroundings.Ahead(horizontal);
        bool avoidingGas = surroundings.NearGas || ahead.Gas >= .17f;
        bool escapeUp = false;
        if (avoidingGas)
        {
            float leftRisk = surroundings.Left.Gas + surroundings.Left.Terrain * .12f;
            float rightRisk = surroundings.Right.Gas + surroundings.Right.Terrain * .12f;
            if (Math.Abs(leftRisk - rightRisk) >= .025f)
                horizontal = rightRisk < leftRisk ? 1 : -1;
            else
                horizontal = facing;

            float sideGas = Math.Min(surroundings.Left.Gas, surroundings.Right.Gas);
            escapeUp = surroundings.Above.Terrain < .33f && surroundings.Above.Gas + .09f < sideGas;
            if (escapeUp && sideGas > .24f && view.Fuel > .24f)
                horizontal = 0;
        }
        else
        {
            RouteReading opposite = surroundings.Ahead(-horizontal);
            bool obviousObstacle = ahead.Terrain >= .27f && opposite.Terrain + .13f < ahead.Terrain;
            if ((!detouring && obviousObstacle || blocked && stationaryWindows >= 3) && opposite.Gas < .17f)
            {
                patrolDirection = -MathF.Sign(horizontal);
                horizontal = patrolDirection;
                detourUntil = After(now, 1.65);
                detouring = true;
                stationaryWindows = 0;
            }
        }

        if (avoidingGas && horizontal != 0)
        {
            patrolDirection = MathF.Sign(horizontal);
            detourUntil = After(now, 1.1);
        }

        if (view.Fuel <= .24f)
        {
            recharging = true;
            boostUntil = 0;
        }
        else if (view.Fuel >= .52f)
            recharging = false;

        bool clearAbove = surroundings.Above.Gas < .15f && surroundings.Above.Terrain < .36f;
        bool targetAbove = hasDirection && delta.Y < -frame.Height * .085f;
        bool dodge = clearTarget && view.Fuel >= .72f && elapsed % 1.6 < .20;
        if (!clearAbove)
            boostUntil = 0;
        if (!recharging && clearAbove && now >= nextBoost &&
            (escapeUp || (!avoidingGas && (targetAbove || (blocked && view.Fuel >= .42f) || dodge))))
        {
            double duration = escapeUp || targetAbove ? .36 : blocked ? .27 : .17;
            if (view.Fuel < .44f)
                duration = Math.Min(.17, duration);
            boostUntil = After(now, duration);
            nextBoost = After(now, duration + (view.Fuel >= .66f ? .32 : .60));
        }
        bool fly = !recharging && now < boostUntil;
        if (horizontal == 0 && !fly)
            horizontal = surroundings.Left.Gas < surroundings.Right.Gas ? -1 : 1;
        Vector2 move = new(horizontal, fly ? -.98f : 0);
        if (move.LengthSquared() > 1)
            move = Vector2.Normalize(move);

        if (blocked && stationaryWindows >= 2 && now >= nextMovementRetry)
        {
            resumeMovementAt = After(now, .075);
            nextMovementRetry = After(now, 1.5);
        }
        bool retryingMove = now < resumeMovementAt;
        if (retryingMove)
            move = Vector2.Zero;

        Vector2? fire = null;
        if (clearTarget || holdingFire)
        {
            if (clearTarget && hadMeasurement)
            {
                Vector2 measured = (cue - previousOpponent - view.CameraShift) / dt;
                if (measured.Length() < frame.Width * 1.55f)
                    lead = Vector2.Lerp(lead, measured, .28f);
            }

            // Aim from the shoulder, which the aim line passes through. Without an aim line,
            // the shoulder is about 8 px above the body centre.
            Vector2 gun = view.Gun is { } pivot ? Pixels(pivot, frame) : origin - new Vector2(0, 8 * frame.Width / 800f);
            float leadTime = .060f + (holdingFire ? (float)sinceClear : 0);
            Vector2 point = cue + lead * leadTime;
            Vector2 ray = point - gun;
            if (ray.LengthSquared() > 16)
            {
                Vector2 heading = Vector2.Normalize(ray);
                aim = !hadOpponent || Vector2.Dot(aim, heading) < .12f ? heading :
                    Vector2.Normalize(Vector2.Lerp(aim, heading, .5f));
            }
            else if (!hadOpponent)
                aim = new Vector2(facing, 0);
            fire = aim;

            if (clearTarget)
                previousOpponent = cue;
        }
        else
            lead = Vector2.Zero;
        hadOpponent = clearTarget || holdingFire;
        hadMeasurement = clearTarget;

        if (view.EmptyMagazine && now >= nextReload)
        {
            reloadUntil = After(now, .105);
            nextReload = After(now, 1.4);
        }
        bool reload = now < reloadUntil;
        if (view.EmptyMagazine || reload)
            fire = null;

        bool retryingFire = RefreshFireTouch(fire.HasValue, view.MagazineSignature, now);
        if (retryingFire)
            fire = null;

        string status = reload ? "Bot active · reloading" :
            view.EmptyMagazine ? "Bot active · waiting for reload" :
            retryingFire ? "Target locked · retrying fire" :
            fire.HasValue && avoidingGas ? "Firing · avoiding green gas" :
            fire.HasValue ? "Target locked · firing" :
            avoidingGas ? "Bot active · avoiding green gas" :
            view.Opponent is { TrackId: > 0, Visible: false } ? "Target out of sight · fire held" :
            retryingMove ? "Bot active · retrying movement stick" :
            recharging ? "Bot active · recharging boost" :
            detouring ? "Bot active · taking another route" :
            hasDirection ? "Bot active · following off-screen cue" : "Bot active · exploring";
        return new CombatInput(move, fire, reload, status);
    }

    private bool RefreshFireTouch(bool requested, ulong? magazine, long now)
    {
        if (!requested)
        {
            wantsFire = false;
            resumeFireAt = 0;
            lastMagazineSignature = null;
            return false;
        }

        if (!wantsFire)
        {
            wantsFire = true;
            lastMagazineSignature = magazine;
            lastAmmoProgress = now;
            resumeFireAt = 0;
            return false;
        }

        if (magazine is { } reading)
        {
            if (lastMagazineSignature is not { } previous || BitOperations.PopCount(reading ^ previous) >= 2)
            {
                lastAmmoProgress = now;
                lastMagazineSignature = reading;
            }
        }

        if (now < resumeFireAt)
            return true;

        // A sustained aim command only holds the existing Android touch. If shots
        // stop, lift it briefly so the next frame begins a fresh fire gesture.
        double stallSeconds = lastMagazineSignature.HasValue ? .80 : 1.20;
        if (Stopwatch.GetElapsedTime(lastAmmoProgress, now).TotalSeconds < stallSeconds)
            return false;
        resumeFireAt = After(now, .085);
        lastAmmoProgress = resumeFireAt;
        return true;
    }

    private static Vector2 Pixels(Vector2 point, VideoFrame frame) =>
        new(point.X * frame.Width, point.Y * frame.Height);

    private static long After(long now, double seconds) => now + (long)(seconds * Stopwatch.Frequency);
}
