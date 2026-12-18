using System.Buffers.Binary;
using System.Net.Sockets;
using System.Numerics;

namespace MiniMilitiaController;

internal sealed class TouchControls(NetworkStream stream)
{
    private readonly Finger movement = new(11);
    private readonly Finger shooting = new(12);
    private readonly Finger reloading = new(13);
    public int Events { get; private set; }

    public void Move(Vector2 center, Vector2? direction, int width, int height)
        => Set(movement, center, direction, .092f, width, height);

    // The finger goes well past the knob's 19 px reach: touch points are whole pixels, and a longer
    // reach turns each pixel into a smaller angle step (81 px: about 0.7 degrees per pixel).
    public void Shoot(Vector2 center, Vector2? direction, int width, int height)
        => Set(shooting, center, direction, .22f, width, height);

    public void Reload(Vector2 center, bool press, int width, int height)
    {
        if (press)
            Press(reloading, center, width, height);
        else
            Lift(reloading);
    }

    public void Release()
    {
        try { Lift(reloading); }
        finally
        {
            try { Lift(shooting); }
            finally { Lift(movement); }
        }
    }

    private void Set(Finger finger, Vector2 center, Vector2? direction, float travel, int width, int height)
    {
        if (direction is not { } vector || vector.LengthSquared() < .001f)
        {
            Lift(finger);
            return;
        }

        Press(finger, center, width, height);
        Vector2 offset = vector * (travel * height);
        Point position = new(
            Math.Clamp((int)MathF.Round(center.X * width + offset.X), 0, width - 1),
            Math.Clamp((int)MathF.Round(center.Y * height + offset.Y), 0, height - 1));
        if (finger.Point != position)
        {
            finger.Point = position;
            Send(finger, 2);
        }
    }

    private void Press(Finger finger, Vector2 center, int width, int height)
    {
        if (finger.Down && (finger.Width != width || finger.Height != height))
            Lift(finger);
        if (finger.Down)
            return;

        finger.Width = width;
        finger.Height = height;
        finger.Point = new Point((int)MathF.Round(center.X * width), (int)MathF.Round(center.Y * height));
        finger.Down = true;
        Send(finger, 0);
    }

    private void Lift(Finger finger)
    {
        if (!finger.Down)
            return;
        finger.Down = false;
        Send(finger, 1);
    }

    private void Send(Finger finger, byte action)
    {
        Span<byte> message = stackalloc byte[32];
        message.Clear();
        message[0] = 2;
        message[1] = action;
        BinaryPrimitives.WriteUInt64BigEndian(message[2..], finger.Id);
        BinaryPrimitives.WriteInt32BigEndian(message[10..], finger.Point.X);
        BinaryPrimitives.WriteInt32BigEndian(message[14..], finger.Point.Y);
        BinaryPrimitives.WriteUInt16BigEndian(message[18..], (ushort)finger.Width);
        BinaryPrimitives.WriteUInt16BigEndian(message[20..], (ushort)finger.Height);
        BinaryPrimitives.WriteUInt16BigEndian(message[22..], action == 1 ? (ushort)0 : ushort.MaxValue);
        stream.Write(message);
        Events++;
    }

    private sealed class Finger(ulong id)
    {
        public ulong Id { get; } = id;
        public bool Down { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public Point Point { get; set; }
    }
}
