// Chunk.cs

/*
	A chunk contains a pxv video frame and a chunk of pxva audio.
*/

using System;

namespace WXV.WetPaintVideo;

public enum ChunkType : byte
{
    VideoFrame = 1,
    AudioFrame = 2,
    KeyVideoFrame = 3,
    KeyAudioFrame = 4,
    Metadata = 5
}

public class Chunk
{
    public ChunkType Type;

    public long Timestamp;

    public byte[] Data = Array.Empty<byte>();
}