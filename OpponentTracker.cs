using System.Diagnostics;
using System.Numerics;

namespace MiniMilitiaController;

internal readonly record struct OpponentObservation(Vector2 Position, TeamColor? Team, float Motion,
    bool StrongPose = false, bool Friendly = false, bool HostileName = false);

internal sealed class OpponentTracker
{
    public const float MinimumSeparation = .016f;
    // Fractions of the viewport width. Enemies are recognised by their red name tags, which are
    // reliable anywhere on screen, and most guns reach across it.
    private const float AcquireDistance = .80f;
    private const float ReleaseDistance = .85f;
    private const double SwitchAfterSeconds = .12;   // lost this long + another enemy in view = switch
    private const double LostGraceSeconds = .45;
    private const double HostileGraceSeconds = 1.0;
    private readonly List<Track> tracks = new(16);
    private readonly List<Association> associations = new(64);
    private readonly List<Detection> detections = new(24);
    private readonly AvatarTemplate template = new();
    private Track? locked;
    private long lastFrame;
    private int nextId;

    public void Reset()
    {
        tracks.Clear();
        locked = null;
        template.Clear();
        lastFrame = 0;
    }

    public Target? Update(VideoFrame frame, Vector2 origin, Vector2 cameraShift,
        float viewportWidth, IReadOnlyList<OpponentObservation> observations, long now, TeamColor? myTeam = null)
    {
        float dt = lastFrame == 0 ? .017f :
            Math.Clamp((float)Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds, .008f, .10f);
        lastFrame = now;
        float aspect = frame.Height / (float)frame.Width;
        Vector2 shift = new(cameraShift.X / frame.Width, cameraShift.Y / frame.Height);

        detections.Clear();
        foreach (OpponentObservation observation in observations)
            detections.Add(new Detection(observation, Outfit.Read(frame, observation.Position)));

        foreach (Track track in tracks)
        {
            track.Seen = track.Observed = false;
            track.Ambiguous = false;
            track.Predicted = track.Position + shift + track.Velocity * dt;
        }

        Associate(aspect, dt, now);
        if (locked is { Seen: false } missing &&
            Stopwatch.GetElapsedTime(missing.LastSeen, now).TotalSeconds < LostGraceSeconds &&
            template.TryFind(frame, missing.Predicted, out Vector2 stationary) &&
            Distance(stationary, origin, aspect) >= MinimumSeparation)
        {
            // Team paint can disappear when an avatar turns. A clear image match can
            // carry the same lock until positive evidence identifies a teammate.
            TeamColor? marking = myTeam.HasValue ? TeamPalette.ReadMarking(frame, stationary) : null;
            bool ally = myTeam is { } selected &&
                ((!missing.HostileName && marking == selected) ||
                 observations.Any(seen => seen.Friendly && Distance(seen.Position, stationary, aspect) < .020f));
            if (ally)
                missing.Friendly = true;
            else
            {
                missing.Position = stationary;
                missing.Velocity *= .6f;
                missing.Seen = true;
                missing.LastSeen = now;
                if (marking.HasValue && marking != myTeam)
                    missing.Team = marking;
            }
        }

        foreach (Track track in tracks)
        {
            if (!track.Seen)
            {
                track.Position = track.Predicted;
                track.Velocity *= .78f;
            }
        }

        // Enemies always carry a red name tag. A lock that has not been confirmed by one for a
        // second is a window, rock or teammate the image matcher latched onto: drop it.
        if (locked is { } existing &&
            (existing.Friendly || Stopwatch.GetElapsedTime(existing.LastSeen, now).TotalSeconds >= LostGraceSeconds ||
             Stopwatch.GetElapsedTime(existing.LastHostile, now).TotalSeconds >= HostileGraceSeconds ||
             (existing.Seen &&
                Distance(existing.Position, origin, aspect) > ReleaseDistance * viewportWidth)))
        {
            locked = null;
            template.Clear();
            tracks.Remove(existing);
        }

        tracks.RemoveAll(track => !ReferenceEquals(track, locked) &&
            Stopwatch.GetElapsedTime(track.LastSeen, now).TotalSeconds > .18);

        // A lock that dropped out of sight gives way at once to an enemy that is in plain view.
        bool lockLost = locked is { Seen: false } stale &&
            Stopwatch.GetElapsedTime(stale.LastSeen, now).TotalSeconds >= SwitchAfterSeconds;
        if (locked is null || lockLost)
        {
            Track? previous = locked;
            float nearest = AcquireDistance * viewportWidth;
            foreach (Track track in tracks)
            {
                if (ReferenceEquals(track, previous) || track.Friendly || !track.HostileName || !track.Seen ||
                    track.Frames < 3 || (track.MovingFrames < 2 && track.StrongPoseFrames < 3))
                    continue;

                float distance = Distance(track.Position, origin, aspect);
                if (distance < nearest)
                {
                    nearest = distance;
                    locked = track;
                }
            }
            if (!ReferenceEquals(locked, previous))
                template.Clear();
        }

        if (locked is not { } target)
            return null;

        if (target.Observed && !target.Ambiguous)
            template.Capture(frame, target.Position);

        return new Target(target.Position, target.Seen, target.Team, target.Id);
    }

    private void Associate(float aspect, float dt, long now)
    {
        associations.Clear();
        foreach (Track track in tracks)
        {
            double gap = Stopwatch.GetElapsedTime(track.LastSeen, now).TotalSeconds;
            if (gap >= LostGraceSeconds)
                continue;

            float radius = .040f + Math.Min(.026f, (float)gap * .10f);
            for (int i = 0; i < detections.Count; i++)
            {
                Detection detection = detections[i];
                // Name tag to name tag is a sure match: a wider radius (fast jetpack moves) and no
                // outfit-colour check (the colour under the chest point changes as they turn).
                bool tagToTag = track.HostileName && detection.Observation.HostileName;
                float error = Distance(track.Predicted, detection.Observation.Position, aspect);
                bool conflicts = track.Team is { } oldTeam && detection.Observation.Team is { } newTeam &&
                    oldTeam != newTeam;
                if (error > (tagToTag ? Math.Max(radius, .075f) : radius) ||
                    (conflicts && (!detection.Observation.Friendly || error > .020f)))
                    continue;

                float color = track.Outfit.Distance(detection.Outfit);
                if (!tagToTag && ReferenceEquals(track, locked) && !detection.Observation.Friendly &&
                    (color > .40f || (error > .024f && color > .25f)))
                    continue;

                float score = error + color * .062f;
                associations.Add(new Association(track, i, score));
            }
        }

        associations.Sort(static (left, right) => left.Score.CompareTo(right.Score));
        int lockedDetection = -1;
        if (locked is { } target)
            target.Ambiguous = AmbiguousMatch(target, aspect, out lockedDetection);

        foreach (Association association in associations)
        {
            Track track = association.Track;
            Detection detection = detections[association.DetectionIndex];
            if (track.Seen || track.Ambiguous || detection.Used ||
                (ReferenceEquals(track, locked) && association.DetectionIndex != lockedDetection))
                continue;

            Vector2 error = detection.Observation.Position - track.Predicted;
            track.Velocity += error * (.33f / dt);
            float speed = track.Velocity.Length();
            if (speed > 1.55f)
                track.Velocity *= 1.55f / speed;

            track.Position = detection.Observation.Position;
            track.Outfit = track.Outfit.Blend(detection.Outfit);
            if (detection.Observation.Team is { } seenTeam)
                track.Team = seenTeam;
            if (detection.Observation.HostileName)
            {
                track.HostileName = true;
                track.Friendly = false;
                track.LastHostile = now;
            }
            else if (detection.Observation.Friendly)
            {
                track.HostileName = false;
                track.Friendly = true;
            }
            bool continuous = Stopwatch.GetElapsedTime(track.LastSeen, now).TotalSeconds <= .09;
            track.StrongPoseFrames = detection.Observation.StrongPose
                ? Math.Min(6, continuous ? track.StrongPoseFrames + 1 : 1) : 0;
            track.LastSeen = now;
            track.Seen = track.Observed = true;
            track.Frames = Math.Min(8, track.Frames + 1);
            if (detection.Observation.Motion >= .22f)
                track.MovingFrames = Math.Min(4, track.MovingFrames + 1);
            detections[association.DetectionIndex] = detection with { Used = true };
        }

        foreach (Detection detection in detections)
        {
            if (!detection.Used && (detection.Observation.Motion >= .22f || detection.Observation.StrongPose) && tracks.Count < 40)
                tracks.Add(new Track(++nextId, detection.Observation, detection.Outfit, now));
        }
    }

    private bool AmbiguousMatch(Track target, float aspect, out int detectionIndex)
    {
        detectionIndex = -1;
        Association? best = null;
        foreach (Association choice in associations)
        {
            if (!ReferenceEquals(choice.Track, target))
                continue;

            if (best is not { } first)
            {
                best = choice;
                detectionIndex = choice.DetectionIndex;
            }
            else
            {
                Vector2 firstPosition = detections[first.DetectionIndex].Observation.Position;
                Vector2 other = detections[choice.DetectionIndex].Observation.Position;
                if (choice.Score - first.Score < .0075f && Distance(firstPosition, other, aspect) > .014f)
                    return true;
            }
        }

        if (best is not { } preferred)
            return false;

        // When two tracks compete for one silhouette, wait for visual separation or a
        // clear image match rather than handing the lock to the other opponent.
        foreach (Association contender in associations)
        {
            if (!ReferenceEquals(contender.Track, target) && contender.DetectionIndex == preferred.DetectionIndex &&
                Math.Abs(contender.Score - preferred.Score) < .0085f &&
                Distance(target.Predicted, contender.Track.Predicted, aspect) < .040f)
                return true;
        }
        return false;
    }

    private static float Distance(Vector2 a, Vector2 b, float aspect)
    {
        Vector2 delta = a - b;
        delta.Y *= aspect;
        return delta.Length();
    }

    private sealed class Track(int id, OpponentObservation observation, Outfit outfit, long now)
    {
        public int Id { get; } = id;
        public TeamColor? Team { get; set; } = observation.Team;
        public bool Friendly { get; set; } = observation.Friendly;
        public bool HostileName { get; set; } = observation.HostileName;
        public long LastHostile { get; set; } = observation.HostileName ? now : 0;
        public Vector2 Position { get; set; } = observation.Position;
        public Vector2 Predicted { get; set; } = observation.Position;
        public Vector2 Velocity { get; set; }
        public Outfit Outfit { get; set; } = outfit;
        public long LastSeen { get; set; } = now;
        public bool Seen { get; set; } = true;
        public bool Observed { get; set; } = true;
        public bool Ambiguous { get; set; }
        public int Frames { get; set; } = 1;
        public int MovingFrames { get; set; } = observation.Motion >= .22f ? 1 : 0;
        public int StrongPoseFrames { get; set; } = observation.StrongPose ? 1 : 0;
    }

    private readonly record struct Detection(OpponentObservation Observation, Outfit Outfit, bool Used = false);

    private readonly record struct Association(Track Track, int DetectionIndex, float Score);

    private readonly record struct Outfit(Vector4 Warm, Vector4 Cool)
    {
        public static Outfit Read(VideoFrame frame, Vector2 position)
        {
            Span<int> counts = stackalloc int[9];
            counts.Clear();
            int x = (int)(position.X * frame.Width), y = (int)(position.Y * frame.Height);
            int left = Math.Max(0, x - 5), right = Math.Min(frame.Width - 1, x + 5);
            int top = Math.Max(0, y - 5), bottom = Math.Min(frame.Height - 1, y + 11);
            int total = 0;
            for (int py = top; py <= bottom; py += 2)
            {
                for (int px = left; px <= right; px += 2)
                {
                    counts[TeamPalette.Hue(frame.Bgr, (py * frame.Width + px) * 3)]++;
                    total++;
                }
            }
            if (total == 0)
                return default;
            return new Outfit(
                new Vector4(counts[1], counts[2], counts[3], counts[8]) / total,
                new Vector4(counts[4], counts[5], counts[6], counts[7]) / total);
        }

        public float Distance(Outfit other) =>
            .5f * (Sum(Vector4.Abs(Warm - other.Warm)) + Sum(Vector4.Abs(Cool - other.Cool)));

        public Outfit Blend(Outfit other) =>
            new(Vector4.Lerp(Warm, other.Warm, .18f), Vector4.Lerp(Cool, other.Cool, .18f));

        private static float Sum(Vector4 values) => values.X + values.Y + values.Z + values.W;
    }
}
