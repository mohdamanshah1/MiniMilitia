using System.Reflection;
using System.Runtime.InteropServices;

namespace MiniMilitiaController;

internal sealed record VideoFrame(int Width, int Height, byte[] Bgr);

internal sealed unsafe partial class H264Decoder : IDisposable
{
    private const string AvCodec = "avcodec-62.dll";
    private const string AvUtil = "avutil-60.dll";
    private static string libraryDirectory = "";
    private nint context;
    private nint packet;
    private nint frame;
    private VideoFrame? pixels;

    static H264Decoder()
    {
        NativeLibrary.SetDllImportResolver(typeof(H264Decoder).Assembly, ResolveLibrary);
    }

    public H264Decoder(string directory)
    {
        libraryDirectory = directory;
        try
        {
            nint codec = avcodec_find_decoder_by_name("h264");
            if (codec == 0)
                throw new IOException("The installed FFmpeg libraries lack an H.264 decoder.");
            context = avcodec_alloc_context3(codec);
            packet = av_packet_alloc();
            frame = av_frame_alloc();
            if (context == 0 || packet == 0 || frame == 0)
                throw new OutOfMemoryException("Could not allocate the video decoder.");
            Check(av_opt_set(context, "threads", "1", 0), "configure low-latency decoding");
            Check(avcodec_open2(context, codec, 0), "open the H.264 decoder");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Decode(ReadOnlySpan<byte> configuration, ReadOnlySpan<byte> sample, Action<VideoFrame> onFrame)
    {
        int length = configuration.Length + sample.Length;
        byte* bytes = (byte*)av_mallocz((nuint)(length + 64));
        if (bytes == null)
            throw new OutOfMemoryException();
        configuration.CopyTo(new Span<byte>(bytes, configuration.Length));
        sample.CopyTo(new Span<byte>(bytes + configuration.Length, sample.Length));
        int result = av_packet_from_data(packet, (nint)bytes, length);
        if (result < 0)
        {
            av_free((nint)bytes);
            Check(result, "build an H.264 packet");
        }

        try { Check(avcodec_send_packet(context, packet), "submit an H.264 packet"); }
        finally { av_packet_unref(packet); }

        while ((result = avcodec_receive_frame(context, frame)) >= 0)
        {
            try { onFrame(ConvertFrame((FrameHeader*)frame)); }
            finally { av_frame_unref(frame); }
        }
        if (result != -11 && result != -541478725)
            Check(result, "decode an H.264 frame");
    }

    private VideoFrame ConvertFrame(FrameHeader* input)
    {
        int width = input->Width;
        int height = input->Height;
        if (width is <= 0 or > 2048 || height is <= 0 or > 2048)
            throw new IOException("Unsupported scrcpy picture size.");
        if (input->Format is not (0 or 12 or 23))
            throw new IOException($"Unsupported scrcpy pixel format ({input->Format}).");

        if (pixels is null || pixels.Width != width || pixels.Height != height)
            pixels = new VideoFrame(width, height, new byte[width * height * 3]);

        byte[] output = pixels.Bgr;
        bool fullRange = input->Format == 12;
        bool interleaved = input->Format == 23;
        int index = 0;
        for (int y = 0; y < height; y++)
        {
            byte* luma = input->Y + y * input->Stride[0];
            byte* u = input->U + (y >> 1) * input->Stride[1];
            byte* v = interleaved ? u + 1 : input->V + (y >> 1) * input->Stride[2];
            for (int x = 0; x < width; x++)
            {
                int chroma = interleaved ? x & ~1 : x >> 1;
                int c = fullRange ? 256 * luma[x] : 298 * Math.Max(0, luma[x] - 16);
                int d = u[chroma] - 128;
                int e = v[chroma] - 128;
                output[index++] = (byte)Math.Clamp((c + 516 * d + 128) >> 8, 0, 255);
                output[index++] = (byte)Math.Clamp((c - 100 * d - 208 * e + 128) >> 8, 0, 255);
                output[index++] = (byte)Math.Clamp((c + 409 * e + 128) >> 8, 0, 255);
            }
        }
        return pixels;
    }

    public void Dispose()
    {
        if (packet != 0) av_packet_free(ref packet);
        if (frame != 0) av_frame_free(ref frame);
        if (context != 0) avcodec_free_context(ref context);
    }

    private static nint ResolveLibrary(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != AvCodec && name != AvUtil)
            return 0;
        return NativeLibrary.Load(Path.Combine(libraryDirectory, name), assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
    }

    private static void Check(int code, string operation)
    {
        if (code >= 0)
            return;

        Span<byte> details = stackalloc byte[256];
        fixed (byte* destination = details)
        {
            av_strerror(code, destination, (nuint)details.Length);
            throw new IOException($"Could not {operation}. {Marshal.PtrToStringUTF8((nint)destination)}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameHeader
    {
        public byte* Y;
        public byte* U;
        public byte* V;
        public fixed long OtherPlanes[5];
        public fixed int Stride[8];
        public nint ExtendedData;
        public int Width;
        public int Height;
        public int SampleCount;
        public int Format;
    }

    [LibraryImport(AvCodec, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint avcodec_find_decoder_by_name(string name);
    [LibraryImport(AvCodec)]
    private static partial nint avcodec_alloc_context3(nint codec);
    [LibraryImport(AvCodec)]
    private static partial int avcodec_open2(nint context, nint codec, nint options);
    [LibraryImport(AvCodec)]
    private static partial int avcodec_send_packet(nint context, nint packet);
    [LibraryImport(AvCodec)]
    private static partial int avcodec_receive_frame(nint context, nint frame);
    [LibraryImport(AvCodec)]
    private static partial void avcodec_free_context(ref nint context);
    [LibraryImport(AvCodec)]
    private static partial nint av_packet_alloc();
    [LibraryImport(AvCodec)]
    private static partial int av_packet_from_data(nint packet, nint data, int size);
    [LibraryImport(AvCodec)]
    private static partial void av_packet_unref(nint packet);
    [LibraryImport(AvCodec)]
    private static partial void av_packet_free(ref nint packet);
    [LibraryImport(AvUtil)]
    private static partial nint av_frame_alloc();
    [LibraryImport(AvUtil)]
    private static partial void av_frame_unref(nint frame);
    [LibraryImport(AvUtil)]
    private static partial void av_frame_free(ref nint frame);
    [LibraryImport(AvUtil)]
    private static partial nint av_mallocz(nuint size);
    [LibraryImport(AvUtil)]
    private static partial void av_free(nint pointer);
    [LibraryImport(AvUtil, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int av_opt_set(nint context, string name, string value, int searchFlags);
    [LibraryImport(AvUtil)]
    private static partial int av_strerror(int code, byte* target, nuint size);
}
