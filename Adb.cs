using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiniMilitiaController;

internal static class Adb
{
    private const int ServerPort = 5037;
    private const string ClassicPackage = "com.appsomniacs.mmc";

    /// <summary>Starts the ADB server with the adb.exe that ships with scrcpy if none is running yet.</summary>
    public static async Task EnsureServerAsync(string scrcpyDirectory, CancellationToken token)
    {
        try
        {
            using TcpClient probe = await ConnectAsync(ServerPort, token);
            return;
        }
        catch (SocketException) { }

        string adb = Path.Combine(scrcpyDirectory, "adb.exe");
        if (!File.Exists(adb))
            return;
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(adb, "start-server")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        if (process is not null)
            await process.WaitForExitAsync(token);
    }

    public static async Task<string> FindPhoneAsync(CancellationToken token)
    {
        string devices = await HostQueryAsync("host:devices", token);
        string[] ready = devices.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd().Split('\t'))
            .Where(parts => parts.Length == 2 && parts[1] == "device")
            .Select(parts => parts[0]).ToArray();
        return ready.Length switch
        {
            1 => ready[0],
            0 => throw new IOException("No authorized Android phone. Connect it and open scrcpy."),
            _ => throw new IOException("ADB sees several phones. Leave the Mini Militia phone connected.")
        };
    }

    public static async Task<bool> GameIsOpenAsync(string serial, CancellationToken token)
    {
        string output = await ShellTextAsync(serial,
            "dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity'", token);
        return output.Contains($" {ClassicPackage}/", StringComparison.Ordinal);
    }

    public static async Task PushAsync(string serial, string local, string remote, CancellationToken token)
    {
        using TcpClient client = await OpenDeviceServiceAsync(serial, "sync:", token);
        NetworkStream stream = client.GetStream();
        byte[] specification = Encoding.UTF8.GetBytes($"{remote},33188");
        await SyncHeaderAsync(stream, "SEND", specification.Length, token);
        await stream.WriteAsync(specification, token);
        using FileStream source = File.OpenRead(local);
        byte[] block = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(block, token)) != 0)
        {
            await SyncHeaderAsync(stream, "DATA", read, token);
            await stream.WriteAsync(block.AsMemory(0, read), token);
        }
        await SyncHeaderAsync(stream, "DONE", (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token);
        byte[] answer = new byte[8];
        await stream.ReadExactlyAsync(answer, token);
        if (!answer.AsSpan(0, 4).SequenceEqual("OKAY"u8))
            throw new IOException("ADB could not copy the scrcpy server to the phone.");
    }

    public static async Task<int> ForwardAsync(string serial, string socket, CancellationToken token)
    {
        using TcpClient client = await ConnectAsync(ServerPort, token);
        NetworkStream stream = client.GetStream();
        await RequestAsync(stream, $"host-serial:{serial}:forward:tcp:0;localabstract:{socket}", token);
        await ReadStatusAsync(stream, token);
        string port = await ReadTextAsync(stream, token);
        return int.Parse(port, CultureInfo.InvariantCulture);
    }

    public static async Task RemoveForwardAsync(string serial, int port, CancellationToken token)
    {
        using TcpClient client = await ConnectAsync(ServerPort, token);
        NetworkStream stream = client.GetStream();
        await RequestAsync(stream, $"host-serial:{serial}:killforward:tcp:{port}", token);
        await ReadStatusAsync(stream, token);
    }

    public static async Task<string> ShellTextAsync(string serial, string command, CancellationToken token)
    {
        using TcpClient client = await OpenDeviceServiceAsync(serial, "shell:" + command, token);
        using StreamReader reader = new(client.GetStream());
        return await reader.ReadToEndAsync(token);
    }

    public static async Task<TcpClient> OpenDeviceServiceAsync(string serial, string command, CancellationToken token)
    {
        TcpClient client = await ConnectAsync(ServerPort, token);
        try
        {
            NetworkStream stream = client.GetStream();
            await RequestAsync(stream, "host:transport:" + serial, token);
            await RequestAsync(stream, command, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<TcpClient> ConnectAsync(int port, CancellationToken token)
    {
        TcpClient client = new(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<string> HostQueryAsync(string command, CancellationToken token)
    {
        using TcpClient client = await ConnectAsync(ServerPort, token);
        NetworkStream stream = client.GetStream();
        await RequestAsync(stream, command, token);
        return await ReadTextAsync(stream, token);
    }

    private static async Task RequestAsync(NetworkStream stream, string command, CancellationToken token)
    {
        byte[] payload = Encoding.UTF8.GetBytes(command);
        byte[] prefix = Encoding.ASCII.GetBytes(payload.Length.ToString("X4", CultureInfo.InvariantCulture));
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(payload, token);
        await ReadStatusAsync(stream, token);
    }

    private static async Task ReadStatusAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] status = new byte[4];
        await stream.ReadExactlyAsync(status, token);
        if (!status.AsSpan().SequenceEqual("OKAY"u8))
            throw new IOException(status.AsSpan().SequenceEqual("FAIL"u8)
                ? await ReadTextAsync(stream, token) : "ADB sent an unexpected reply.");
    }

    private static async Task<string> ReadTextAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] size = new byte[4];
        await stream.ReadExactlyAsync(size, token);
        int length = int.Parse(Encoding.ASCII.GetString(size), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte[] text = new byte[length];
        await stream.ReadExactlyAsync(text, token);
        return Encoding.UTF8.GetString(text);
    }

    private static async Task SyncHeaderAsync(NetworkStream stream, string type, int value, CancellationToken token)
    {
        byte[] header = new byte[8];
        Encoding.ASCII.GetBytes(type, header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), value);
        await stream.WriteAsync(header, token);
    }
}
