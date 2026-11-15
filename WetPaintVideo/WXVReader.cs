using System.Text;

namespace WXV.WetPaintVideo;

public sealed class WXVReader : IDisposable
{
    private readonly BinaryReader reader;

    public WXVHeader Header { get; }

    public bool EndOfFile =>
        reader.BaseStream.Position
        >= reader.BaseStream.Length;

    public WXVReader(
        string path)
    {
        reader =
            new BinaryReader(
                File.OpenRead(path),
                Encoding.UTF8,
                false);

        string magic =
            Encoding.ASCII.GetString(
                reader.ReadBytes(3));

        if (magic != WXVHeader.Magic)
        {
            throw new InvalidDataException(
                "Not a WXV file.");
        }

        Header =
            new WXVHeader
            {
                Version =
                    reader.ReadByte(),
                Width =
                    reader.ReadUInt32(),
                Height =
                    reader.ReadUInt32(),
                FrameRate =
                    reader.ReadSingle(),
                SampleRate =
                    reader.ReadUInt32(),
                DurationTicks =
                    reader.ReadUInt64(),
                ChunkCount =
                    reader.ReadUInt32()
            };
    }

    public Chunk ReadChunk()
    {
        if (EndOfFile)
        {
            throw new EndOfStreamException();
        }

        ChunkType type =
            (ChunkType)
            reader.ReadByte();

        long timestamp =
            reader.ReadInt64();

        int dataLength =
            reader.ReadInt32();

        if (dataLength < 0)
        {
            throw new InvalidDataException(
                "Invalid chunk size.");
        }

        byte[] data =
            reader.ReadBytes(
                dataLength);

        if (data.Length != dataLength)
        {
            throw new InvalidDataException(
                "Unexpected EOF.");
        }

        return new Chunk
        {
            Type = type,
            Timestamp = timestamp,
            Data = data
        };
    }

    public IEnumerable<Chunk> ReadAll()
    {
        while (!EndOfFile)
        {
            yield return ReadChunk();
        }
    }

    public void Dispose()
    {
        reader.Dispose();
    }
}