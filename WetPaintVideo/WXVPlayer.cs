using System.Diagnostics;
using System.Text;
using Silk.NET.OpenAL;
using WXV.Audio;
using WXV.PXVVideo;

namespace WXV.WetPaintVideo;

public sealed class WXVPlayer : IDisposable
{
    private const ushort PxvaFrameSize = 2048;
    private const ushort PxvaHopSize = 1024;
    private const ushort PxvaMaxVoices = 48;
    private const ushort PxvaKeyframePeriod = 32;

    private readonly string _path;
    private readonly WXVHeader _header;
    private bool _played;
    private bool _disposed;

    public WXVPlayer(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("A WXV path is required.", nameof(path));

        _path = path;
        using var reader = new WXVReader(path);
        _header = reader.Header;

        if (
            _header.Version != 1
            || _header.Width == 0
            || _header.Width > int.MaxValue
            || _header.Height == 0
            || _header.Height > int.MaxValue
            || !float.IsFinite(_header.FrameRate)
            || _header.FrameRate <= 0
        )
        {
            throw new InvalidDataException("Invalid WXV header values.");
        }

        if ((long)_header.Width * _header.Height * 4 > int.MaxValue)
            throw new InvalidDataException("WXV frame dimensions are too large.");
    }

    public void Play(Action<VideoFrame, int> frameCallback)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WXVPlayer));
        ArgumentNullException.ThrowIfNull(frameCallback);
        if (_played)
            throw new InvalidOperationException("A WXV player can only be played once.");
        _played = true;

        using AudioPlayer? audioPlayer = CreateAudioPlayer();
        using var audioOutput = audioPlayer is { HasData: true }
            ? new AudioOutput(audioPlayer)
            : null;

        int width = (int)_header.Width;
        int height = (int)_header.Height;
        int frameIndex = 0;
        uint chunkIndex = 0;
        long startTime = Stopwatch.GetTimestamp();
        double ticksPerFrame = Stopwatch.Frequency / (double)_header.FrameRate;

        using (var reader = new WXVReader(_path))
        {
            while (!reader.EndOfFile)
            {
                if (_header.ChunkCount != 0 && chunkIndex >= _header.ChunkCount)
                    throw new InvalidDataException("WXV contains more chunks than its header declares.");

                Chunk chunk = reader.ReadChunk();
                chunkIndex++;
                audioOutput?.Pump();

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
        }

        if (_header.ChunkCount != 0 && chunkIndex != _header.ChunkCount)
            throw new InvalidDataException("WXV contains fewer chunks than its header declares.");

        audioOutput?.Drain();
    }

    private AudioPlayer? CreateAudioPlayer()
    {
        var stream = new MemoryStream();
        try
        {
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(Encoding.ASCII.GetBytes("PXVA"));
            writer.Write((byte)3);
            writer.Write(_header.SampleRate);
            writer.Write(PxvaFrameSize);
            writer.Write(PxvaHopSize);
            writer.Write(PxvaMaxVoices);
            writer.Write(PxvaKeyframePeriod);
            writer.Write((uint)0);

            uint audioFrameCount = 0;
            uint chunkCount = 0;
            using (var reader = new WXVReader(_path))
            {
                while (!reader.EndOfFile)
                {
                    if (_header.ChunkCount != 0 && chunkCount >= _header.ChunkCount)
                        throw new InvalidDataException("WXV contains more chunks than its header declares.");

                    Chunk chunk = reader.ReadChunk();
                    chunkCount++;

                    switch (chunk.Type)
                    {
                        case ChunkType.AudioFrame:
                        case ChunkType.KeyAudioFrame:
                            if (_header.SampleRate == 0)
                                throw new InvalidDataException("WXV audio requires a nonzero sample rate.");
                            if (audioFrameCount == int.MaxValue)
                                throw new InvalidDataException("WXV contains too many PXVA audio frames.");
                            audioFrameCount++;
                            writer.Write(chunk.Data);
                            break;
                        case ChunkType.VideoFrame:
                        case ChunkType.KeyVideoFrame:
                        case ChunkType.Metadata:
                            break;
                        default:
                            throw new InvalidDataException($"Unknown WXV chunk type {(byte)chunk.Type}.");
                    }
                }
            }

            if (_header.ChunkCount != 0 && chunkCount != _header.ChunkCount)
                throw new InvalidDataException("WXV contains fewer chunks than its header declares.");
            if (audioFrameCount == 0)
            {
                stream.Dispose();
                return null;
            }

            writer.Flush();
            stream.Position = 17;
            writer.Write(audioFrameCount);
            writer.Flush();
            stream.Position = 0;
            return new AudioPlayer(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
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
                frame.Pixels[x, y].Set(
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
            Thread.Sleep(TimeSpan.FromSeconds(remainingTicks / (double)Stopwatch.Frequency));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
    }

    private sealed unsafe class AudioOutput : IDisposable
    {
        private const int BufferCount = 4;
        private const int SamplesPerBuffer = 4096;

        private readonly AudioPlayer _player;
        private readonly AL _al;
        private readonly ALContext _alc;
        private readonly uint[] _buffers = new uint[BufferCount];
        private Device* _device;
        private Context* _context;
        private uint _source;
        private bool _disposed;

        public AudioOutput(AudioPlayer player)
        {
            _player = player;
            _al = AL.GetApi();
            _alc = ALContext.GetApi();

            try
            {
                _device = _alc.OpenDevice("");
                if (_device == null)
                    throw new InvalidOperationException("Failed to open an OpenAL audio device.");

                _context = _alc.CreateContext(_device, null);
                if (_context == null)
                    throw new InvalidOperationException("Failed to create an OpenAL audio context.");

                _alc.MakeContextCurrent(_context);
                _source = _al.GenSource();
                for (int i = 0; i < _buffers.Length; i++)
                    _buffers[i] = _al.GenBuffer();

                foreach (uint buffer in _buffers)
                {
                    if (!QueueBuffer(buffer))
                        break;
                }

                if (GetQueuedBufferCount() > 0)
                    _al.SourcePlay(_source);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Pump()
        {
            _al.GetSourceProperty(
                _source,
                GetSourceInteger.BuffersProcessed,
                out int processed);

            while (processed-- > 0)
            {
                uint buffer;
                _al.SourceUnqueueBuffers(_source, 1, &buffer);
                QueueBuffer(buffer);
            }

            if (GetQueuedBufferCount() == 0)
                return;

            _al.GetSourceProperty(
                _source,
                GetSourceInteger.SourceState,
                out int state);
            if (state != (int)SourceState.Playing)
                _al.SourcePlay(_source);
        }

        public void Drain()
        {
            while (_player.HasData || GetQueuedBufferCount() > 0)
            {
                Pump();
                Thread.Sleep(5);
            }
        }

        private bool QueueBuffer(uint buffer)
        {
            short[] samples = _player.Play(SamplesPerBuffer);
            if (samples.Length == 0)
                return false;

            fixed (short* samplePointer = samples)
            {
                _al.BufferData(
                    buffer,
                    BufferFormat.Mono16,
                    samplePointer,
                    samples.Length * sizeof(short),
                    _player.SampleRate);
            }

            _al.SourceQueueBuffers(_source, 1, &buffer);
            return true;
        }

        private int GetQueuedBufferCount()
        {
            _al.GetSourceProperty(
                _source,
                GetSourceInteger.BuffersQueued,
                out int queued);
            return queued;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_source != 0)
            {
                _al.SourceStop(_source);
                _al.DeleteSource(_source);
            }

            foreach (uint buffer in _buffers)
            {
                if (buffer != 0)
                    _al.DeleteBuffer(buffer);
            }

            if (_context != null)
            {
                _alc.MakeContextCurrent(null);
                _alc.DestroyContext(_context);
            }

            if (_device != null)
                _alc.CloseDevice(_device);
        }
    }
}
