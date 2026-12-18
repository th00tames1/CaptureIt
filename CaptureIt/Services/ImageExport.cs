using System.IO;
using System.Windows.Media.Imaging;

namespace CaptureIt.Services;

/// <summary>Snapshot of the export settings for a single save or batch.</summary>
public sealed record ImageExport(string Folder, string Prefix, string Format, int Quality)
{
    public string Save(BitmapSource image, byte[]? png = null) =>
        FileStore.SaveNew(Folder, Prefix, Format, stream =>
        {
            if (Format == "png" && png != null) stream.Write(png);
            else CaptureService.Encode(image, stream, "." + Format, Quality);
        });

    public string Save(HistoryItem item)
    {
        if (Format != "png") return Save(item.LoadFull() ?? throw new IOException());
        // History is already PNG. Stream it directly, even for very tall captures.
        return FileStore.SaveNew(Folder, Prefix, Format, stream =>
        {
            using var src = HistoryService.OpenRead(item.FilePath);
            Span<byte> signature = stackalloc byte[8];
            src.ReadExactly(signature);
            if (signature[0] != 0x89 || !signature[1..].SequenceEqual("PNG\r\n\u001A\n"u8)) throw new InvalidDataException();
            src.Position = 0;
            src.CopyTo(stream);
        });
    }
}
