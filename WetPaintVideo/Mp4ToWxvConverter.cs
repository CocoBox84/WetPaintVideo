using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace WXV.WetPaintVideo;

public static class Mp4ToWxvConverter
{
    private const uint AudioSampleRate = 44100;
    private const int BytesPerPixel = 4;

    public static void Convert(string inputPath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("An MP4 input path is required.", nameof(inputPath));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("A WXV output path is required.", nameof(outputPath));

        string input = Path.GetFullPath(inputPath);
        string output = Path.GetFullPath(outputPath);
        if (!File.Exists(input))
            throw new FileNotFoundException("The MP4 input file was not found.", input);
        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Input and output paths must be different.");

        string outputDirectory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(outputDirectory);
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            $"WetPaintVideo-{Guid.NewGuid():N}");
        string stagedOutput = Path.Combine(
            outputDirectory,
            $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            MediaInfo media = Probe(input);
            int frameBytes = checked(media.Width * media.Height * BytesPerPixel);
            string videoPath = Path.Combine(tempDirectory, "video.bgra");
            string pcmPath = Path.Combine(tempDirectory, "audio.s16le");
            string pxvaPath = Path.Combine(tempDirectory, "audio.pxva");

            ExtractStreams(input, media, videoPath, pcmPath);

            long videoLength = new FileInfo(videoPath).Length;
            if (videoLength == 0 || videoLength % frameBytes != 0)
                throw new InvalidDataException("FFmpeg produced incomplete video frames.");

            long videoFrameCount = videoLength / frameBytes;
            if (videoFrameCount > uint.MaxValue)
                throw new InvalidDataException("The video has too many frames for WXV.");

            uint audioFrameCount = 0;
            long audioSampleCount = 0;
            if (media.HasAudio)
            {
                long pcmLength = new FileInfo(pcmPath).Length;
                if ((pcmLength & 1) != 0)
                    throw new InvalidDataException("FFmpeg produced a partial audio sample.");
                audioSampleCount = pcmLength / sizeof(short);
                audioFrameCount = PxvaEncoder.EncodePcmFile(
                    pcmPath,
                    pxvaPath,
                    AudioSampleRate);
            }

            if ((ulong)videoFrameCount + audioFrameCount > uint.MaxValue)
                throw new InvalidDataException("The WXV file would contain too many chunks.");

            WriteWxv(
                stagedOutput,
                videoPath,
                pxvaPath,
                media,
                frameBytes,
                videoFrameCount,
                audioFrameCount,
                audioSampleCount);

            File.Move(stagedOutput, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(stagedOutput))
                File.Delete(stagedOutput);
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static MediaInfo Probe(string inputPath)
    {
        ProcessStartInfo startInfo = CreateProcessStartInfo("ffprobe");
        startInfo.RedirectStandardOutput = true;
        AddArguments(
            startInfo,
            "-v",
            "error",
            "-show_entries",
            "stream=codec_type,width,height,avg_frame_rate,r_frame_rate",
            "-of",
            "json",
            inputPath);

        using JsonDocument document = JsonDocument.Parse(RunProcess(startInfo));
        if (!document.RootElement.TryGetProperty("streams", out JsonElement streams))
            throw new InvalidDataException("FFprobe did not report any media streams.");

        JsonElement? video = null;
        bool hasAudio = false;
        foreach (JsonElement stream in streams.EnumerateArray())
        {
            string? type = ReadString(stream, "codec_type");
            if (type == "video" && video is null)
                video = stream;
            else if (type == "audio")
                hasAudio = true;
        }

        if (video is null)
            throw new InvalidDataException("The input file does not contain a video stream.");

        JsonElement videoStream = video.Value;
        int width = ReadPositiveInt(videoStream, "width");
        int height = ReadPositiveInt(videoStream, "height");
        if ((long)width * height * BytesPerPixel > int.MaxValue)
            throw new InvalidDataException("The video dimensions are too large for WXV frames.");

        string? frameRateText = ReadString(videoStream, "avg_frame_rate");
        if (!TryParseFrameRate(frameRateText, out double frameRate))
        {
            frameRateText = ReadString(videoStream, "r_frame_rate");
            if (!TryParseFrameRate(frameRateText, out frameRate))
                throw new InvalidDataException("FFprobe returned an invalid video frame rate.");
        }

        if (frameRate > 1000)
            throw new InvalidDataException("The video frame rate is too high.");

        return new MediaInfo(width, height, frameRateText!, frameRate, hasAudio);
    }

    private static void ExtractStreams(
        string inputPath,
        MediaInfo media,
        string videoPath,
        string pcmPath)
    {
        ProcessStartInfo startInfo = CreateProcessStartInfo("ffmpeg");
        AddArguments(
            startInfo,
            "-hide_banner",
            "-loglevel",
            "error",
            "-nostdin",
            "-y",
            "-i",
            inputPath,
            "-map",
            "0:v:0",
            "-vf",
            $"fps={media.FrameRateText}",
            "-pix_fmt",
            "bgra",
            "-f",
            "rawvideo",
            videoPath);

        if (media.HasAudio)
        {
            AddArguments(
                startInfo,
                "-map",
                "0:a:0",
                "-vn",
                "-ac",
                "1",
                "-ar",
                AudioSampleRate.ToString(CultureInfo.InvariantCulture),
                "-f",
                "s16le",
                pcmPath);
        }

        RunProcess(startInfo);
    }

    private static void WriteWxv(
        string outputPath,
        string videoPath,
        string pxvaPath,
        MediaInfo media,
        int frameBytes,
        long videoFrameCount,
        uint audioFrameCount,
        long audioSampleCount)
    {
        double videoDuration = videoFrameCount / media.FrameRate;
        double audioDuration = audioSampleCount / (double)AudioSampleRate;
        ulong durationTicks = checked(
            (ulong)Math.Round(
                Math.Max(videoDuration, audioDuration) * TimeSpan.TicksPerSecond));

        WXVHeader header = new()
        {
            Width = (uint)media.Width,
            Height = (uint)media.Height,
            FrameRate = (float)media.FrameRate,
            SampleRate = media.HasAudio ? AudioSampleRate : 0,
            DurationTicks = durationTicks
        };

        using var video = new FileStream(videoPath, FileMode.Open, FileAccess.Read);
        using var videoReader = new BinaryReader(video);
        using var writer = new WXVWriter(outputPath, header);
        using var pxva = audioFrameCount == 0
            ? null
            : new BinaryReader(File.OpenRead(pxvaPath));

        if (pxva is not null)
        {
            string magic = System.Text.Encoding.ASCII.GetString(pxva.ReadBytes(4));
            byte version = pxva.ReadByte();
            uint sampleRate = pxva.ReadUInt32();
            pxva.BaseStream.Position = PxvaEncoder.HeaderSize;
            if (magic != "PXVA" || version != 3 || sampleRate != AudioSampleRate)
                throw new InvalidDataException("The C# PXVA encoder produced an invalid header.");
        }

        byte[] sourceFrame = new byte[frameBytes];
        byte[] wxvFrame = new byte[frameBytes];
        long videoIndex = 0;
        uint audioIndex = 0;
        while (videoIndex < videoFrameCount || audioIndex < audioFrameCount)
        {
            long videoTimestamp = videoIndex < videoFrameCount
                ? ToTicks(videoIndex, media.FrameRate)
                : long.MaxValue;
            long audioTimestamp = audioIndex < audioFrameCount
                ? ToTicks((long)audioIndex * PxvaEncoder.HopSize, AudioSampleRate)
                : long.MaxValue;

            if (audioTimestamp <= videoTimestamp)
            {
                byte[] packet = ReadPxvaPacket(pxva!);
                writer.WriteAudioFrame(audioTimestamp, packet, keyframe: true);
                audioIndex++;
                continue;
            }

            ReadExactly(videoReader, sourceFrame);
            ConvertBgraToWxvLayout(sourceFrame, wxvFrame, media.Width, media.Height);
            writer.WriteVideoFrame(videoTimestamp, wxvFrame, keyframe: videoIndex == 0);
            videoIndex++;
        }
    }

    private static byte[] ReadPxvaPacket(BinaryReader reader)
    {
        long start = reader.BaseStream.Position;
        byte frameType = reader.ReadByte();
        if (frameType != 0)
            throw new InvalidDataException("Expected a PXVA keyframe packet.");

        int voiceCount = reader.ReadByte();
        SkipExactly(reader, 4 + voiceCount * 7);
        int transientCount = reader.ReadByte();
        SkipExactly(reader, transientCount * 3);

        long end = reader.BaseStream.Position;
        reader.BaseStream.Position = start;
        int packetLength = checked((int)(end - start));
        byte[] packet = reader.ReadBytes(packetLength);
        if (packet.Length != packetLength)
            throw new EndOfStreamException("Unexpected end of PXVA packet data.");
        return packet;
    }

    private static void ConvertBgraToWxvLayout(
        byte[] source,
        byte[] destination,
        int width,
        int height)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int sourceOffset = (y * width + x) * BytesPerPixel;
                int destinationOffset = (x * height + y) * BytesPerPixel;
                destination[destinationOffset] = source[sourceOffset + 3];
                destination[destinationOffset + 1] = source[sourceOffset + 2];
                destination[destinationOffset + 2] = source[sourceOffset + 1];
                destination[destinationOffset + 3] = source[sourceOffset];
            }
        }
    }

    private static void ReadExactly(BinaryReader reader, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int count = reader.Read(buffer, offset, buffer.Length - offset);
            if (count == 0)
                throw new EndOfStreamException("Unexpected end of FFmpeg video output.");
            offset += count;
        }
    }

    private static void SkipExactly(BinaryReader reader, int byteCount)
    {
        if (reader.ReadBytes(byteCount).Length != byteCount)
            throw new EndOfStreamException("Unexpected end of PXVA packet data.");
    }

    private static long ToTicks(long units, double unitsPerSecond) =>
        checked((long)Math.Round(units * TimeSpan.TicksPerSecond / unitsPerSecond));

    private static int ReadPositiveInt(JsonElement element, string propertyName)
    {
        if (
            !element.TryGetProperty(propertyName, out JsonElement value)
            || !value.TryGetInt32(out int result)
            || result <= 0
        )
        {
            throw new InvalidDataException($"FFprobe returned an invalid {propertyName}.");
        }

        return result;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value)
            ? value.GetString()
            : null;

    private static bool TryParseFrameRate(string? value, out double frameRate)
    {
        frameRate = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string[] parts = value.Split('/');
        if (parts.Length == 2)
        {
            if (
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator)
                || denominator == 0
            )
            {
                return false;
            }

            frameRate = numerator / denominator;
        }
        else if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out frameRate))
        {
            return false;
        }

        return double.IsFinite(frameRate) && frameRate > 0;
    }

    private static ProcessStartInfo CreateProcessStartInfo(string executable) =>
        new(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

    private static void AddArguments(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
    }

    private static string RunProcess(ProcessStartInfo startInfo)
    {
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start {startInfo.FileName}.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException(
                $"{startInfo.FileName} must be installed and available on PATH.",
                exception);
        }

        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        string output = startInfo.RedirectStandardOutput
            ? process.StandardOutput.ReadToEnd()
            : string.Empty;
        process.WaitForExit();
        string error = errorTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
            throw new InvalidDataException($"{startInfo.FileName} failed: {error.Trim()}");
        return output;
    }

    private sealed record MediaInfo(
        int Width,
        int Height,
        string FrameRateText,
        double FrameRate,
        bool HasAudio);
}
