using System;
using System.IO;

namespace WXV.WetPaintVideo;

public class Program
{
	private const uint chunkCount = 20;
	private const uint frameCount = chunkCount / 2;
	private const uint Width = 1920;
	private const uint Height = 1080;
	private const uint frameRate = 60;
	private const uint sampleRate = 44100;

	public static int Main(string[] args)
	{
		if (args.Length > 0)
		{
			if (args.Length == 3 && args[0] == "convert")
			{
				Mp4ToWxvConverter.Convert(args[1], args[2]);
				Console.WriteLine($"Converted {args[1]} to {args[2]}.");
				return 0;
			}

			Console.Error.WriteLine("Usage: WetPaintVideo convert <input.mp4> <output.wxv>");
			return 2;
		}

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
			writer.WriteAudioFrame(timestamp, GenerateAudioFrame(i), keyframe: i == 0);
		}

		return 0;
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

	private static byte[] GenerateAudioFrame(int frameIndex)
	{
		const double frequency = 440.0;
		double phase = 2.0 * Math.PI * frequency * 1024 * frameIndex / sampleRate;
		ushort phaseQ = (ushort)Math.Round(
			phase % (2.0 * Math.PI) * (65536.0 / (2.0 * Math.PI)));

		using var stream = new MemoryStream();
		using var packet = new BinaryWriter(stream);
		packet.Write((byte)0); // PXVA keyframe
		packet.Write((byte)1); // One sinusoidal voice
		packet.Write(new byte[4]); // No noise
		packet.Write((byte)0); // Voice ID
		packet.Write((ushort)(frequency * 10));
		packet.Write((ushort)16000);
		packet.Write(phaseQ);
		packet.Write((byte)0); // No transients
		return stream.ToArray();
	}
}