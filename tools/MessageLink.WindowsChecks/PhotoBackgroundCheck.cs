using MessageLink.App.Services;
using MessageLink.WindowsPlatform;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

// A picture with transparency written as a JPEG, by both Windows encoders that make one: transparent pixels become white,
// even where an editor left a colour under them, half-transparent ones are blended on white, and opaque ones keep theirs,
// as the Linux server's encoder does (PhotoReencoderChecks). Synthetic pixels only.
internal static class PhotoBackgroundCheck
{
    public static async Task RunAsync()
    {
        // Straight alpha, as a PNG holds it: opaque green on the left; on the right erased red above half-transparent blue.
        const int width = 40, height = 20;
        var pixels = Pixels(width, height, (x, y) => x < 20 ? (0, 160, 0, 255) : y < 10 ? (255, 0, 0, 0) : (0, 0, 255, 128));
        using (var photo = await new WindowsPhotoReencoder().DecodeAsync(await PngAsync(pixels, width, height), 64_000_000, CancellationToken.None) ?? throw new Exception("Decoded nothing"))
        {
            var read = await ReadAsync(await photo.EncodeJpegAsync(width, 0.85f));
            Near(read(5, 5), (0, 160, 0), "the opaque half changed");
            Near(read(32, 4), (255, 255, 255), "a transparent pixel's hidden colour showed");
            Near(read(32, 16), (127, 127, 255), "half-transparent blue is not blended on white");
        }
        // An opaque photo, as a camera's JPEG is, keeps its colour.
        using (var photo = await new WindowsPhotoReencoder().DecodeAsync(await EncodedAsync(BitmapEncoder.JpegEncoderId, BitmapAlphaMode.Ignore,
            Pixels(width, height, (_, _) => (200, 60, 20, 255)), width, height), 64_000_000, CancellationToken.None) ?? throw new Exception("Decoded nothing"))
            Near((await ReadAsync(await photo.EncodeJpegAsync(width / 2, 0.85f)))(5, 5), (200, 60, 20), "an opaque photo changed");
        Console.WriteLine("PASS A photo with transparency re-encoded on Windows is put on white, and an opaque one keeps its colour");

        // Over 1 MB as a PNG, so the clipboard's becomes a JPEG: noise, with one corner erased.
        const int side = 800;
        var random = new Random(1);
        var noise = Pixels(side, side, (x, y) => x < 200 && y < 200 ? (255, 0, 0, 0) : (random.Next(256), random.Next(256), random.Next(256), 255));
        using var pasted = await StreamAsync(await PngAsync(noise, side, side));
        var (jpeg, mimeType) = await ClipboardPhotoEncoder.EncodeAsync(pasted);
        if (mimeType != "image/jpeg") throw new Exception("The large picture stayed " + mimeType);
        Near((await ReadAsync(jpeg))(100, 100), (255, 255, 255), "a pasted picture's transparent corner is not white");
        Console.WriteLine("PASS A large pasted picture with transparency becomes a JPEG on white");
    }

    private static byte[] Pixels(int width, int height, Func<int, int, (int R, int G, int B, int A)> at)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = at(x, y);
                new[] { (byte)b, (byte)g, (byte)r, (byte)a }.CopyTo(pixels, (y * width + x) * 4);
            }
        return pixels;
    }

    private static Task<byte[]> PngAsync(byte[] pixels, int width, int height) =>
        EncodedAsync(BitmapEncoder.PngEncoderId, BitmapAlphaMode.Straight, pixels, width, height);

    private static async Task<byte[]> EncodedAsync(Guid format, BitmapAlphaMode alpha, byte[] pixels, int width, int height)
    {
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(format, encoded);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        using var reader = new DataReader(encoded.GetInputStreamAt(0));
        var bytes = new byte[encoded.Size];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task<InMemoryRandomAccessStream> StreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); }
        stream.Seek(0);
        return stream;
    }

    private static async Task<Func<int, int, (int R, int G, int B)>> ReadAsync(byte[] jpeg)
    {
        using var stream = await StreamAsync(jpeg);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage)).DetachPixelData();
        return (x, y) => { var at = (y * (int)decoder.PixelWidth + x) * 4; return (data[at + 2], data[at + 1], data[at]); };
    }

    private static void Near((int R, int G, int B) seen, (int R, int G, int B) expected, string what)
    {
        if (Math.Abs(seen.R - expected.R) > 12 || Math.Abs(seen.G - expected.G) > 12 || Math.Abs(seen.B - expected.B) > 12) throw new Exception($"{what}: {seen}");
    }
}
