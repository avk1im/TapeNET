using System.Windows.Media;
using System.Windows.Media.Imaging;

using TapeWinNET;


namespace ExportTapeIcon;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string outputPath = args.Length > 0
            ? args[0]
            : Path.Combine(AppContext.BaseDirectory, "tape_drive.ico");

        int[] sizes = [16, 32]; // The class icons are usually provided in these two sizes.
                                //  Using further sizes e.g. [16, 24, 32, 48, 256] would cause resizing and blurring

        try
        {
            IReadOnlyList<BitmapSource> frames = TapeIcons.GetTapeDriveIcons(sizes);
            if (frames.Count == 0)
            {
                Console.Error.WriteLine("TapeIcons.GetTapeDriveIcons returned no frames.");
                return 1;
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            WritePngMultiSizeIcon(outputPath, frames);
            Console.WriteLine($"Exported {frames.Count} icon frame(s) to '{outputPath}'.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error exporting tape drive icon: {ex}");
            return 2;
        }
    }

    private static void WritePngMultiSizeIcon(string filePath, IReadOnlyList<BitmapSource> frames)
    {
        var encodedFrames = new List<(int Width, int Height, byte[] PngBytes)>(frames.Count);

        foreach (BitmapSource rawFrame in frames)
        {
            // Normalize to Bgra32 so transparency (alpha channel) is preserved cleanly
            BitmapSource bgraFrame = rawFrame.Format == PixelFormats.Bgra32
                ? rawFrame
                : new FormatConvertedBitmap(rawFrame, PixelFormats.Bgra32, null, 0);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bgraFrame));

            using var ms = new MemoryStream();
            encoder.Save(ms);
            encodedFrames.Add((bgraFrame.PixelWidth, bgraFrame.PixelHeight, ms.ToArray()));
        }

        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        // ICONDIR (6 bytes)
        bw.Write((ushort)0);                  // idReserved
        bw.Write((ushort)1);                  // idType = 1 (.ico)
        bw.Write((ushort)encodedFrames.Count); // idCount

        const int iconDirSize = 6;
        const int iconDirEntrySize = 16;
        int offset = iconDirSize + (iconDirEntrySize * encodedFrames.Count);

        // ICONDIRENTRY (16 bytes each)
        foreach (var (width, height, pngBytes) in encodedFrames)
        {
            bw.Write((byte)(width >= 256 ? 0 : width));   // 0 encodes 256px in ICO format
            bw.Write((byte)(height >= 256 ? 0 : height)); // 0 encodes 256px in ICO format
            bw.Write((byte)0);                            // bColorCount (0 for >=8bpp / PNG)
            bw.Write((byte)0);                            // bReserved
            bw.Write((ushort)1);                          // wPlanes
            bw.Write((ushort)32);                         // wBitCount
            bw.Write((uint)pngBytes.Length);                // dwBytesInRes
            bw.Write((uint)offset);                       // dwImageOffset

            offset += pngBytes.Length;
        }

        // PNG payloads
        foreach (var (_, _, pngBytes) in encodedFrames)
        {
            bw.Write(pngBytes);
        }
    }
}