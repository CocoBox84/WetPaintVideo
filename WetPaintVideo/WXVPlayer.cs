using System.Diagnostics;
using WXV.PXVVideo;

namespace WXV.WetPaintVideo;

public sealed class WXVPlayer : IDisposable
{
    private readonly WXVReader _reader;
    private bool _disposed;

    public WXVPlayer(string path)
    {
        _reader = new WXVReader(path);

        try
        {
            WXVHeader header = _reader.Header;
            if (
                header.Version != 1
                || header.Width == 0
                || header.Width > int.MaxValue
                || header.Height == 0
                || header.Height > int.MaxValue
                || !float.IsFinite(header.FrameRate)
                || header.FrameRate <= 0
            )
            {
                throw new InvalidDataException("Invalid WXV header values.");
            }

            if ((long)header.Width * header.Height * 4 > int.MaxValue)
                throw new InvalidDataException("WXV frame dimensions are too large.");
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
    }

    public void Play(Action<VideoFrame, int> frameCallback)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WXVPlayer));
        ArgumentNullException.ThrowIfNull(frameCallback);

        WXVHeader header = _reader.Header;
        int width = (int)header.Width;
        int height = (int)header.Height;
        int frameIndex = 0;
        uint chunkIndex = 0;
        long startTime = Stopwatch.GetTimestamp();
        double ticksPerFrame = Stopwatch.Frequency / (double)header.FrameRate;

        while (!_reader.EndOfFile)
        {
            if (header.ChunkCount != 0 && chunkIndex >= header.ChunkCount)
                throw new InvalidDataException("WXV contains more chunks than its header declares.");

            Chunk chunk = _reader.ReadChunk();
            chunkIndex++;

            switch (chunk.Type)
            {
                case ChunkType.VideoFrame:
                case ChunkType.KeyVideoFrame:
                    WaitForFrame(startTime, frameIndex, ticksPerFrame);
                    frameCallback(DecodeVideoFrame(chunk.Data, width, height), frameIndex);
                    frameIndex++;
                    break;
                case ChunkType.AudioFrame:
                case ChunkType.KeyAudioFrame:
                case ChunkType.Metadata:
                    break;
                default:
                    throw new InvalidDataException($"Unknown WXV chunk type {(byte)chunk.Type}.");
            }
        }

        if (header.ChunkCount != 0 && chunkIndex != header.ChunkCount)
            throw new InvalidDataException("WXV contains fewer chunks than its header declares.");
    }

    private static VideoFrame DecodeVideoFrame(byte[] data, int width, int height)
    {
        int expectedLength = checked(width * height * 4);
        if (data.Length != expectedLength)
        {
            throw new InvalidDataException(
                $"WXV video frame is {data.Length} bytes; expected {expectedLength}.");
        }

        var frame = new VideoFrame(width, height);
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                int offset = (x * height + y) * 4;
                frame.frame[x, y].Set(
                    data[offset],
                    data[offset + 1],
                    data[offset + 2],
                    data[offset + 3]);
            }
        }

        return frame;
    }

    private static void WaitForFrame(long startTime, int frameIndex, double ticksPerFrame)
    {
        long targetTime = startTime + (long)(frameIndex * ticksPerFrame);
        long remainingTicks = targetTime - Stopwatch.GetTimestamp();
        if (remainingTicks > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(remainingTicks / (double)Stopwatch.Frequency));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _reader.Dispose();
        _disposed = true;
    }
}