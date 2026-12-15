using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace MiniMilitiaController;

internal sealed class ScrcpySession(string serial) : IAsyncDisposable
{
    private readonly string id = RandomNumberGenerator.GetInt32(1, int.MaxValue).ToString("x8");
    private string RemoteServer => $"/data/local/tmp/mm-controller-{id}.jar";
    private TcpClient? server;
    private TcpClient? video;
    private TcpClient? control;
    private int forwardedPort;
    private bool uploaded;
    private Task<string>? serverOutput;

    public NetworkStream Control => control!.GetStream();

    public async Task ConnectAsync(string scrcpyDirectory, CancellationToken token)
    {
        uploaded = true;
        await Adb.PushAsync(serial, Path.Combine(scrcpyDirectory, "scrcpy-server"), RemoteServer, token);
        forwardedPort = await Adb.ForwardAsync(serial, $"scrcpy_{id}", token);
        string command = $"export CLASSPATH={RemoteServer}; exec app_process / com.genymobile.scrcpy.Server 4.1 " +
            $"scid={id} tunnel_forward=true audio=false control=true max_size=800 max_fps=60 " +
            "send_device_meta=false cleanup=false power_on=false clipboard_autosync=false keep_active=false";
        server = await Adb.OpenDeviceServiceAsync(serial, "shell:" + command, token);
        serverOutput = ReadServerOutputAsync(server.GetStream());

        for (int attempt = 0; attempt < 60 && !serverOutput.IsCompleted; attempt++)
        {
            token.ThrowIfCancellationRequested();
            TcpClient candidate = await Adb.ConnectAsync(forwardedPort, token);
            bool connected = false;
            try
            {
                byte[] ready = new byte[1];
                using CancellationTokenSource readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                readDeadline.CancelAfter(900);
                await candidate.GetStream().ReadExactlyAsync(ready, readDeadline.Token);
                connected = ready[0] == 0;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally
            {
                if (!connected)
                    candidate.Dispose();
            }

            if (connected)
            {
                video = candidate;
                control = await Adb.ConnectAsync(forwardedPort, token);
                control.SendTimeout = 180;
                return;
            }

            await Task.Delay(65, token);
        }

        string details = serverOutput.IsCompletedSuccessfully ? serverOutput.Result.Trim() : "";
        throw new IOException(details.Length == 0 ? "The scrcpy stream did not start." : details);
    }

    public async Task ReadFramesAsync(H264Decoder decoder, Action<VideoFrame> onFrame, CancellationToken token)
    {
        NetworkStream stream = video!.GetStream();
        byte[] codec = new byte[4];
        await stream.ReadExactlyAsync(codec, token);
        if (!codec.AsSpan().SequenceEqual("h264"u8))
            throw new IOException("The phone did not provide an H.264 stream.");

        byte[] header = new byte[12];
        byte[] payload = new byte[128 * 1024];
        byte[] configuration = [];
        while (!token.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(header, token);
            ulong flags = BinaryPrimitives.ReadUInt64BigEndian(header);
            if ((flags & (1UL << 63)) != 0)
            {
                configuration = [];
                continue;
            }

            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
            if (length is <= 0 or > 4_194_304)
                throw new IOException("The scrcpy stream sent an invalid packet size.");
            if (payload.Length < length)
                payload = new byte[length];
            await stream.ReadExactlyAsync(payload.AsMemory(0, length), token);
            if ((flags & (1UL << 62)) != 0)
            {
                configuration = payload.AsSpan(0, length).ToArray();
                continue;
            }

            decoder.Decode(configuration, payload.AsSpan(0, length), onFrame);
            configuration = [];
        }
    }

    public async ValueTask DisposeAsync()
    {
        control?.Dispose();
        video?.Dispose();
        server?.Dispose();
        if (forwardedPort != 0)
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(1));
            try { await Adb.RemoveForwardAsync(serial, forwardedPort, deadline.Token); }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
        if (uploaded)
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(1));
            try { await Adb.ShellTextAsync(serial, $"rm -f {RemoteServer}", deadline.Token); }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }

    private static async Task<string> ReadServerOutputAsync(NetworkStream stream)
    {
        try
        {
            using StreamReader reader = new(stream, leaveOpen: true);
            return await reader.ReadToEndAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return ""; }
    }
}
