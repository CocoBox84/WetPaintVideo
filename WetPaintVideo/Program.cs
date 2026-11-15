using System;

namespace WXV.WetPaintVideo;

public class Program
{
	private const uint chunkCount = 20;
	private const uint frameCount = chunkCount / 2;
	private const uint Width = 1920;
	private const uint Height = 1080;
	private const uint frameRate = 60;
	private const uint sampleRate = 44100;

	public static void Main(string[] args)
	{
		var header = new WXVHeader
		{
			ChunkCount = chunkCount,
			Width = Width,
			Height = Height,
			FrameRate = frameRate,
			SampleRate = sampleRate,
			DurationTicks = (ulong)(frameCount * TimeSpan.TicksPerSecond / frameRate)
		};

		using var writer = new WXVWriter("../../../../video.wxv", header);
		for (int i = 0; i < frameCount; i++)
		{
			long timestamp = i * TimeSpan.TicksPerSecond / frameRate;
			writer.WriteVideoFrame(timestamp, GenerateFrame(i), keyframe: i == 0);
			writer.WriteAudioFrame(timestamp, GenerateAudioFrame(), keyframe: i == 0);
		}
	}

	private static byte[] GenerateFrame(int frameIndex)
	{
		int width = (int)Width;
		int height = (int)Height;
		var frame = new byte[checked(width * height * 4)];
		for (int x = 0; x < width; x++)
		{
			for (int y = 0; y < height; y++)
			{
				int offset = (x * height + y) * 4;
				frame[offset] = byte.MaxValue;
				frame[offset + 1] = (byte)(x * byte.MaxValue / width);
				frame[offset + 2] = (byte)(y * byte.MaxValue / height);
				frame[offset + 3] = (byte)(frameIndex * byte.MaxValue / frameCount);
			}
		}

		return frame;
	}

	private static byte[] GenerateAudioFrame()
	{
		// PXVA v3 silence packet: type, voice count, four noise bands, transient count.
		return new byte[] { 2, 0, 0, 0, 0, 0 };
	}
}