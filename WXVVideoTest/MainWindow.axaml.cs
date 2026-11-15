using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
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
            exception is ArgumentException ||
            exception is InvalidOperationException ||
            exception is DllNotFoundException)
        {
            Console.Error.WriteLine(exception);
            PlaybackStatus.Text = $"Unable to play video: {exception.Message}";
        }
    }

    private async void ConvertMp4_Click(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFile> inputFiles = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Select an MP4 video",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("MP4 video") { Patterns = new[] { "*.mp4" } }
                }
            });

        if (inputFiles.Count == 0)
            return;

        string? inputPath = inputFiles[0].TryGetLocalPath();
        if (inputPath is null)
        {
            PlaybackStatus.Text = "The selected video must be a local file.";
            PlaybackStatus.IsVisible = true;
            return;
        }

        string suggestedName = Path.GetFileNameWithoutExtension(inputPath) + ".wxv";
        IStorageFile? outputFile = await StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = "Save WXV video",
                SuggestedFileName = suggestedName,
                DefaultExtension = "wxv",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("WXV video") { Patterns = new[] { "*.wxv" } }
                }
            });

        string? outputPath = outputFile?.TryGetLocalPath();
        if (outputPath is null)
            return;

        ConvertButton.IsEnabled = false;
        PlaybackStatus.Text = "Converting MP4 to WXV...";
        PlaybackStatus.IsVisible = true;
        try
        {
            await Task.Run(() => Mp4ToWxvConverter.Convert(inputPath, outputPath));
            PlaybackStatus.Text = $"Converted video saved to {outputPath}";
        }
        catch (Exception exception) when (
            exception is IOException ||
            exception is ArgumentException ||
            exception is InvalidOperationException ||
            exception is UnauthorizedAccessException ||
            exception is Win32Exception ||
            exception is OverflowException ||
            exception is System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(exception);
            PlaybackStatus.Text = $"Unable to convert video: {exception.Message}";
        }
        finally
        {
            ConvertButton.IsEnabled = true;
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