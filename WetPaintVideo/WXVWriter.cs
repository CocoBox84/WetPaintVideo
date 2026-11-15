using System.Text;

namespace WXV.WetPaintVideo;

public sealed class WXVWriter : IDisposable
{
    private readonly BinaryWriter writer;

    private readonly long headerChunkCountOffset;

    private uint chunkCount;

    public WXVWriter(
        string path,
        WXVHeader header)
    {
        writer =
            new BinaryWriter(
                File.Create(path),
                Encoding.UTF8,
                false);

        writer.Write(
            Encoding.ASCII.GetBytes(
                WXVHeader.Magic));

        writer.Write(
            header.Version);

        writer.Write(
            header.Width);

        writer.Write(
            header.Height);

        writer.Write(
            header.FrameRate);

        writer.Write(
            header.SampleRate);

        writer.Write(
            header.DurationTicks);

        headerChunkCountOffset =
            writer.BaseStream.Position;

        writer.Write(
            (uint)0);
    }

    public void WriteChunk(
        Chunk chunk)
    {
        writer.Write(
            (byte)chunk.Type);

        writer.Write(
            chunk.Timestamp);

        writer.Write(
            chunk.Data.Length);

        writer.Write(
            chunk.Data);

        chunkCount++;
    }

    public void WriteVideoFrame(
        long timestamp,
        byte[] pxvData,
        bool keyframe = false)
    {
        WriteChunk(
            new Chunk
            {
                Timestamp = timestamp,
                Type =
                    keyframe
                        ? ChunkType.KeyVideoFrame
                        : ChunkType.VideoFrame,
                Data = pxvData
            });
    }

    public void WriteAudioFrame(
        long timestamp,
        byte[] pxvaData,
        bool keyframe = false)
    {
        WriteChunk(
            new Chunk
            {
                Timestamp = timestamp,
                Type =
                    keyframe
                        ? ChunkType.KeyAudioFrame
                        : ChunkType.AudioFrame,
                Data = pxvaData
            });
    }

    public void WriteMetadata(
        string text)
    {
        WriteChunk(
            new Chunk
            {
                Type = ChunkType.Metadata,
                Timestamp = 0,
                Data =
                    Encoding.UTF8.GetBytes(
                        text)
            });
    }

    public void Dispose()
    {
        long current =
            writer.BaseStream.Position;

        writer.BaseStream.Seek(
            headerChunkCountOffset,
            SeekOrigin.Begin);

        writer.Write(
            chunkCount);

        writer.BaseStream.Seek(
            current,
            SeekOrigin.Begin);

        writer.Dispose();
    }
}