using System.Numerics;
using System.Text;

namespace WXV.WetPaintVideo;

internal static class PxvaEncoder
{
    internal const int HeaderSize = 21;
    internal const int FrameSize = 2048;
    internal const int HopSize = 1024;
    private const int MaxVoices = 48;
    private const ushort KeyframePeriod = 32;
    private const double TwoPi = Math.PI * 2.0;
    private const double MinVoiceAmplitude = 0.001;

    internal static uint EncodePcmFile(
        string inputPath,
        string outputPath,
        uint sampleRate)
    {
        if (sampleRate == 0 || sampleRate > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        using var pcm = new FileStream(inputPath, FileMode.Open, FileAccess.Read);
        if ((pcm.Length & 1) != 0)
            throw new InvalidDataException("PCM audio contains a partial sample.");

        long sampleCount = pcm.Length / sizeof(short);
        long frameCount = sampleCount / HopSize
            + (sampleCount % HopSize == 0 ? 0 : 1);
        if (frameCount > int.MaxValue)
            throw new InvalidDataException("Audio is too long for the PXVA frame count.");

        using var output = new BinaryWriter(
            File.Create(outputPath),
            Encoding.UTF8,
            leaveOpen: false);

        output.Write(Encoding.ASCII.GetBytes("PXVA"));
        output.Write((byte)3);
        output.Write(sampleRate);
        output.Write((ushort)FrameSize);
        output.Write((ushort)HopSize);
        output.Write((ushort)MaxVoices);
        output.Write(KeyframePeriod);
        output.Write((uint)frameCount);

        double[] window = CreateHannWindow();
        byte[] pcmBytes = new byte[FrameSize * sizeof(short)];
        for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            double[] frame = ReadFrame(pcm, pcmBytes, frameIndex);
            byte[] packet = EncodeKeyframe(frame, sampleRate, window, frameIndex);
            output.Write(packet);
        }

        return (uint)frameCount;
    }

    private static double[] ReadFrame(
        FileStream pcm,
        byte[] pcmBytes,
        int frameIndex)
    {
        Array.Clear(pcmBytes, 0, pcmBytes.Length);
        pcm.Position = (long)frameIndex * HopSize * sizeof(short);

        int bytesRead = 0;
        while (bytesRead < pcmBytes.Length)
        {
            int count = pcm.Read(pcmBytes, bytesRead, pcmBytes.Length - bytesRead);
            if (count == 0)
                break;
            bytesRead += count;
        }

        double[] frame = new double[FrameSize];
        for (int i = 0; i + 1 < bytesRead; i += sizeof(short))
        {
            short sample = (short)(pcmBytes[i] | (pcmBytes[i + 1] << 8));
            frame[i / sizeof(short)] = sample / 32768.0;
        }

        return frame;
    }

    private static byte[] EncodeKeyframe(
        double[] frame,
        uint sampleRate,
        double[] window,
        int frameIndex)
    {
        List<Voice> voices = FindVoices(frame, sampleRate, window);
        double[] residual = (double[])frame.Clone();
        SubtractVoices(residual, voices, sampleRate);

        List<Transient> transients = DetectTransients(residual);
        for (int i = 0; i < transients.Count; i++)
            SubtractTransient(residual, transients[i], frameIndex, i);

        byte[] noise = EncodeNoiseBands(residual, sampleRate);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        writer.Write((byte)0);
        writer.Write((byte)voices.Count);
        writer.Write(noise);
        foreach (Voice voice in voices)
        {
            writer.Write(voice.Id);
            writer.Write(voice.FrequencyQ);
            writer.Write(voice.AmplitudeQ);
            writer.Write(voice.PhaseQ);
        }

        writer.Write((byte)transients.Count);
        foreach (Transient transient in transients)
        {
            writer.Write(transient.Position);
            writer.Write(transient.Energy);
            writer.Write(transient.Width);
        }

        return stream.ToArray();
    }

    private static List<Voice> FindVoices(
        double[] frame,
        uint sampleRate,
        double[] window)
    {
        Complex[] spectrum = new Complex[FrameSize];
        for (int i = 0; i < FrameSize; i++)
            spectrum[i] = new Complex(frame[i] * window[i], 0);
        Transform(spectrum, inverse: false);

        double[] magnitudes = new double[FrameSize / 2 + 1];
        for (int i = 0; i < magnitudes.Length; i++)
            magnitudes[i] = spectrum[i].Magnitude;

        List<(double Magnitude, int Index)> peaks = new();
        double maxFrequency = Math.Min(6553.5, sampleRate / 2.0);
        for (int i = 1; i < magnitudes.Length - 1; i++)
        {
            if (
                magnitudes[i] <= magnitudes[i - 1]
                || magnitudes[i] < magnitudes[i + 1]
            )
            {
                continue;
            }

            double frequency = i * (double)sampleRate / FrameSize;
            if (frequency >= 20.0 && frequency <= maxFrequency)
                peaks.Add((magnitudes[i], i));
        }

        peaks.Sort((left, right) => right.Magnitude.CompareTo(left.Magnitude));
        double windowSum = window.Sum();
        List<Voice> voices = new();
        foreach ((double magnitude, int index) in peaks.Take(MaxVoices * 4))
        {
            double peakBin = index;
            double logLeft = Math.Log(Math.Max(magnitudes[index - 1], 1e-12));
            double logCenter = Math.Log(Math.Max(magnitudes[index], 1e-12));
            double logRight = Math.Log(Math.Max(magnitudes[index + 1], 1e-12));
            double denominator = logLeft - 2.0 * logCenter + logRight;
            if (Math.Abs(denominator) > 1e-12)
            {
                peakBin += Math.Clamp(
                    0.5 * (logLeft - logRight) / denominator,
                    -0.5,
                    0.5);
            }

            double frequency = peakBin * sampleRate / FrameSize;
            if (frequency < 20.0 || frequency > maxFrequency)
                continue;

            double angularFrequency = TwoPi * frequency / sampleRate;
            double sineSine = 0;
            double cosineCosine = 0;
            double sineCosine = 0;
            double sineFrame = 0;
            double cosineFrame = 0;
            double sineStep = Math.Sin(angularFrequency);
            double cosineStep = Math.Cos(angularFrequency);
            double sine = 0;
            double cosine = 1;

            for (int sample = 0; sample < FrameSize; sample++)
            {
                sineSine += window[sample] * sine * sine;
                cosineCosine += window[sample] * cosine * cosine;
                sineCosine += window[sample] * sine * cosine;
                sineFrame += frame[sample] * window[sample] * sine;
                cosineFrame += frame[sample] * window[sample] * cosine;

                double nextSine = sine * cosineStep + cosine * sineStep;
                cosine = cosine * cosineStep - sine * sineStep;
                sine = nextSine;
            }

            double determinant = sineSine * cosineCosine - sineCosine * sineCosine;
            double amplitude;
            double phase;
            if (determinant > 1e-12)
            {
                double sineAmplitude =
                    (sineFrame * cosineCosine - cosineFrame * sineCosine)
                    / determinant;
                double cosineAmplitude =
                    (cosineFrame * sineSine - sineFrame * sineCosine)
                    / determinant;
                amplitude = Math.Sqrt(
                    sineAmplitude * sineAmplitude + cosineAmplitude * cosineAmplitude);
                phase = Math.Atan2(cosineAmplitude, sineAmplitude);
            }
            else
            {
                amplitude = 2.0 * magnitude / Math.Max(windowSum, 1e-12);
                phase = 0;
            }

            if (amplitude < MinVoiceAmplitude)
                continue;

            voices.Add(
                new Voice(
                    (byte)voices.Count,
                    QuantizeUInt16(frequency * 10.0),
                    QuantizeUInt16(amplitude * ushort.MaxValue),
                    QuantizePhase(phase),
                    frequency,
                    amplitude,
                    phase));
            if (voices.Count == MaxVoices)
                break;
        }

        return voices;
    }

    private static void SubtractVoices(
        double[] residual,
        IReadOnlyList<Voice> voices,
        uint sampleRate)
    {
        foreach (Voice voice in voices)
        {
            double angularFrequency = TwoPi * voice.Frequency / sampleRate;
            double sineStep = Math.Sin(angularFrequency);
            double cosineStep = Math.Cos(angularFrequency);
            double sine = Math.Sin(voice.Phase);
            double cosine = Math.Cos(voice.Phase);

            for (int i = 0; i < residual.Length; i++)
            {
                residual[i] -= voice.Amplitude * sine;
                double nextSine = sine * cosineStep + cosine * sineStep;
                cosine = cosine * cosineStep - sine * sineStep;
                sine = nextSine;
            }
        }
    }

    private static List<Transient> DetectTransients(double[] residual)
    {
        int peakIndex = 0;
        double peak = 0;
        double sumSquares = 0;
        for (int i = 0; i < residual.Length; i++)
        {
            double magnitude = Math.Abs(residual[i]);
            if (magnitude > peak)
            {
                peak = magnitude;
                peakIndex = i;
            }

            sumSquares += residual[i] * residual[i];
        }

        double rms = Math.Sqrt(sumSquares / residual.Length);
        if (peak < 0.05 || peak < 4.5 * rms)
            return new List<Transient>();

        double threshold = peak * 0.25;
        int start = peakIndex;
        int end = peakIndex;
        while (start > 0 && Math.Abs(residual[start - 1]) >= threshold)
            start--;
        while (end + 1 < residual.Length && Math.Abs(residual[end + 1]) >= threshold)
            end++;

        byte position = (byte)Math.Clamp(
            (int)Math.Round(peakIndex * 255.0 / (residual.Length - 1)),
            0,
            255);
        byte width = (byte)Math.Clamp(
            Math.Max(1, (int)Math.Round((end - start + 1) * 255.0 / residual.Length)),
            1,
            255);
        byte energy = (byte)Math.Clamp((int)Math.Round(peak * 255.0), 1, 255);
        return new List<Transient> { new(position, energy, width) };
    }

    private static void SubtractTransient(
        double[] residual,
        Transient transient,
        int frameIndex,
        int transientIndex)
    {
        double center = transient.Position * (FrameSize - 1) / 255.0;
        double widthSamples = Math.Max(2.0, transient.Width * (double)FrameSize / 255.0);
        double sigma = Math.Max(1.0, widthSamples / 2.355);
        Random random = new(unchecked(0x50585434 + frameIndex * 4 + transientIndex));
        double[] burst = new double[FrameSize];
        double peak = 0;

        for (int i = 0; i < burst.Length; i++)
        {
            double distance = (i - center) / sigma;
            burst[i] = NextGaussian(random) * Math.Exp(-0.5 * distance * distance);
            peak = Math.Max(peak, Math.Abs(burst[i]));
        }

        if (peak <= 1e-12)
            return;

        double scale = (transient.Energy / 255.0) / peak;
        for (int i = 0; i < residual.Length; i++)
            residual[i] -= burst[i] * scale;
    }

    private static byte[] EncodeNoiseBands(double[] residual, uint sampleRate)
    {
        Complex[] spectrum = new Complex[FrameSize];
        for (int i = 0; i < FrameSize; i++)
            spectrum[i] = new Complex(residual[i], 0);
        Transform(spectrum, inverse: false);

        (double Low, double High)[] bands =
        {
            (0, 500),
            (500, 3000),
            (3000, 8000),
            (8000, double.PositiveInfinity)
        };
        byte[] levels = new byte[bands.Length];
        for (int bandIndex = 0; bandIndex < bands.Length; bandIndex++)
        {
            (double low, double high) = bands[bandIndex];
            Complex[] filtered = new Complex[FrameSize];
            for (int bin = 0; bin < spectrum.Length; bin++)
            {
                int foldedBin = Math.Min(bin, FrameSize - bin);
                double frequency = foldedBin * (double)sampleRate / FrameSize;
                if (frequency >= low && frequency < high)
                    filtered[bin] = spectrum[bin];
            }

            Transform(filtered, inverse: true);
            double sumSquares = 0;
            foreach (Complex sample in filtered)
                sumSquares += sample.Real * sample.Real;
            double rms = Math.Sqrt(sumSquares / filtered.Length);
            levels[bandIndex] = (byte)Math.Clamp(
                (int)Math.Round(rms * byte.MaxValue),
                0,
                byte.MaxValue);
        }

        return levels;
    }

    private static double[] CreateHannWindow()
    {
        double[] window = new double[FrameSize];
        for (int i = 0; i < window.Length; i++)
            window[i] = 0.5 - 0.5 * Math.Cos(TwoPi * i / (FrameSize - 1));
        return window;
    }

    private static ushort QuantizeUInt16(double value) =>
        (ushort)Math.Clamp((int)Math.Round(value), 0, ushort.MaxValue);

    private static ushort QuantizePhase(double phase)
    {
        double wrapped = phase % TwoPi;
        if (wrapped < 0)
            wrapped += TwoPi;
        return (ushort)((int)Math.Round(wrapped * (65536.0 / TwoPi)) & 0xFFFF);
    }

    private static double NextGaussian(Random random)
    {
        double value = -6.0;
        for (int i = 0; i < 12; i++)
            value += random.NextDouble();
        return value;
    }

    private static void Transform(Complex[] data, bool inverse)
    {
        int length = data.Length;
        int j = 0;
        for (int i = 1; i < length; i++)
        {
            int bit = length >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }

            j ^= bit;
            if (i < j)
                (data[i], data[j]) = (data[j], data[i]);
        }

        for (int span = 2; span <= length; span <<= 1)
        {
            double angle = (inverse ? TwoPi : -TwoPi) / span;
            Complex root = new(Math.Cos(angle), Math.Sin(angle));
            int halfSpan = span >> 1;
            for (int start = 0; start < length; start += span)
            {
                Complex factor = Complex.One;
                for (int offset = 0; offset < halfSpan; offset++)
                {
                    Complex even = data[start + offset];
                    Complex odd = data[start + offset + halfSpan] * factor;
                    data[start + offset] = even + odd;
                    data[start + offset + halfSpan] = even - odd;
                    factor *= root;
                }
            }
        }

        if (inverse)
        {
            for (int i = 0; i < length; i++)
                data[i] /= length;
        }
    }

    private readonly record struct Voice(
        byte Id,
        ushort FrequencyQ,
        ushort AmplitudeQ,
        ushort PhaseQ,
        double Frequency,
        double Amplitude,
        double Phase);

    private readonly record struct Transient(
        byte Position,
        byte Energy,
        byte Width);
}
