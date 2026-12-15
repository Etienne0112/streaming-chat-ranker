// Draws the two app icons and writes them as .ico files (and one preview PNG each).
//   dotnet run --project tools/IconMaker
// The shapes are the same ones the apps draw in their navigation column (LogoMark in each App.xaml),
// so change both places together.

using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class Program
{
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];

    [STAThread]
    private static void Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : FindRepositoryRoot();
        Write(Path.Combine(root, "src", "StreamingChatRanker", "app.ico"), DrawRanker);
        Write(Path.Combine(root, "src", "ChatBossBattle", "app.ico"), DrawBoss);
        if (args.Length > 1)
        {
            SavePng(Path.Combine(args[1], "ranker-256.png"), Render(DrawRanker, 256));
            SavePng(Path.Combine(args[1], "boss-256.png"), Render(DrawBoss, 256));
            SavePng(Path.Combine(args[1], "ranker-32.png"), Render(DrawRanker, 32));
            SavePng(Path.Combine(args[1], "boss-32.png"), Render(DrawBoss, 32));
            SavePng(Path.Combine(args[1], "ranker-16.png"), Render(DrawRanker, 16));
            SavePng(Path.Combine(args[1], "boss-16.png"), Render(DrawBoss, 16));
        }
    }

    // Everything is drawn on a 64 x 64 canvas and scaled to each icon size.

    private static readonly Color Dark = Color.FromRgb(0x05, 0x24, 0x20);

    private static void DrawBackground(DrawingContext context)
    {
        var brush = new LinearGradientBrush(
            Color.FromRgb(0x8B, 0xF7, 0xE4),
            Color.FromRgb(0x1F, 0xBF, 0xAB),
            new Point(0, 0),
            new Point(1, 1));
        context.DrawRoundedRectangle(brush, null, new Rect(2, 2, 60, 60), 15, 15);
    }

    /// <summary>A chat bubble with three rising bars: chat turned into a ranking.</summary>
    private static void DrawRanker(DrawingContext context, int size)
    {
        DrawBackground(context);
        var dark = new SolidColorBrush(Dark);
        var light = new SolidColorBrush(Color.FromRgb(0x8B, 0xF7, 0xE4));
        context.DrawGeometry(dark, null, Geometry.Parse(
            "M 21,13 H 43 A 10,10 0 0 1 53,23 V 34 A 10,10 0 0 1 43,44 H 31 L 21,53 V 44 A 10,10 0 0 1 11,34 V 23 A 10,10 0 0 1 21,13 Z"));
        // Small sizes get thicker bars so three of them stay readable.
        var width = size <= 24 ? 7.0 : 6.0;
        var gap = size <= 24 ? 2.5 : 3.5;
        var left = 32 - (width * 3 + gap * 2) / 2;
        double[] tops = [29, 24, 19];
        for (var index = 0; index < 3; index++)
        {
            context.DrawRoundedRectangle(
                light,
                null,
                new Rect(left + index * (width + gap), tops[index], width, 38 - tops[index]),
                1.8,
                1.8);
        }
    }

    /// <summary>A horned boss face.</summary>
    private static void DrawBoss(DrawingContext context, int size)
    {
        DrawBackground(context);
        var dark = new SolidColorBrush(Dark);
        var light = new SolidColorBrush(Color.FromRgb(0x8B, 0xF7, 0xE4));
        // Horns, then the head over them.
        context.DrawGeometry(dark, null, Geometry.Parse("M 9,9 C 13,17 20,21 28,23 L 16,33 C 11,27 8,18 9,9 Z"));
        context.DrawGeometry(dark, null, Geometry.Parse("M 55,9 C 51,17 44,21 36,23 L 48,33 C 53,27 56,18 55,9 Z"));
        context.DrawGeometry(dark, null, Geometry.Parse(
            "M 32,20 C 44,20 51,27 51,37 C 51,47 44,55 32,55 C 20,55 13,47 13,37 C 13,27 20,20 32,20 Z"));
        // Angry eyes.
        context.DrawGeometry(light, null, Geometry.Parse("M 19,33 L 29,37 V 41.5 C 24,42 20,39.5 19,33 Z"));
        context.DrawGeometry(light, null, Geometry.Parse("M 45,33 L 35,37 V 41.5 C 40,42 44,39.5 45,33 Z"));
        if (size > 24)
        {
            // Teeth; too fine to show on the smallest sizes.
            context.DrawGeometry(light, null, Geometry.Parse("M 25,46.5 H 39 L 36.7,50 L 34.3,46.9 L 32,50 L 29.7,46.9 L 27.3,50 Z"));
        }
    }

    private static BitmapSource Render(Action<DrawingContext, int> draw, int size)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(size / 64d, size / 64d));
            draw(context, size);
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] ToPng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void SavePng(string path, BitmapSource bitmap)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ToPng(bitmap));
    }

    /// <summary>Writes an .ico whose entries are PNG images, which Windows Vista and later read.</summary>
    private static void Write(string path, Action<DrawingContext, int> draw)
    {
        var images = Sizes.Select(size => (Size: size, Png: ToPng(Render(draw, size)))).ToArray();
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)images.Length);
        var offset = 6 + 16 * images.Length;
        foreach (var (size, png) in images)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write((uint)png.Length);
            writer.Write((uint)offset);
            offset += png.Length;
        }

        foreach (var (_, png) in images)
        {
            writer.Write(png);
        }

        Console.WriteLine($"{path} ({images.Length} sizes)");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build.ps1")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run this from inside the repository.");
    }
}
