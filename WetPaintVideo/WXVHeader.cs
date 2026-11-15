namespace WXV.WetPaintVideo;

public sealed class WXVHeader
{
    public const string Magic = "WXV";

    public byte Version = 1;

    public uint Width;
    public uint Height;

    public float FrameRate;

    public uint SampleRate;

    public ulong DurationTicks;

    public uint ChunkCount;
}