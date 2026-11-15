using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using WXV.PXVVideo;
using WXV.WetPaintVideo;

namespace WXV.WXVVideoTest;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await StartPlaybackAsync();
    }

    private async Task StartPlaybackAsync()
    {
        PlaybackStatus.Text = "Loading video...";
        PlaybackStatus.IsVisible = true;

        try
        {
            string videoPath = Path.Combine(AppContext.BaseDirectory, "video.wxv");
            await Task.Run(() => PlayVideo(videoPath));
            PlaybackStatus.IsVisible = false;
        }
        catch (Exception exception) when (
            exception is IOException ||
            exception is InvalidDataException ||
            exception is ArgumentException)
        {
            Console.Error.WriteLine(exception);
            PlaybackStatus.Text = $"Unable to play video: {exception.Message}";
        }
    }

    private void PlayVideo(string videoPath)
    {
        using var videoPlayer = new WXVPlayer(videoPath);
        videoPlayer.Play((VideoFrame frame, int index) =>
        {
            ARGB[,] data = frame.frame;
            int width = frame.size.X;
            int height = frame.size.Y;
            bool hasAlpha = false;
            for (int y = 0; y < height && !hasAlpha; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (data[x, y].A != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }
            }

            Console.WriteLine($"Processing frame {index} of size {width}x{height}");

            var bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96), // Dpi, but it looks fuzzy if the resolution is small.
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);

            RenderOptions.SetBitmapInterpolationMode(
            VideoImage,
            BitmapInterpolationMode.None);

            using (var framebuffer = bitmap.Lock())
            {
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        ARGB argb = data[x, y];
                        byte alpha = hasAlpha ? argb.A : byte.MaxValue;
                        int offset = y * framebuffer.RowBytes + x * 4;
                        Marshal.WriteByte(framebuffer.Address, offset, (byte)(argb.B * alpha / 255));
                        Marshal.WriteByte(framebuffer.Address, offset + 1, (byte)(argb.G * alpha / 255));
                        Marshal.WriteByte(framebuffer.Address, offset + 2, (byte)(argb.R * alpha / 255));
                        Marshal.WriteByte(framebuffer.Address, offset + 3, alpha);
                    }
                }
            }

            Dispatcher.UIThread.Post(() => VideoImage.Source = bitmap);
        });
    }
}