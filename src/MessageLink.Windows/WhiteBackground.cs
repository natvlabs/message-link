using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using WinRT;

namespace MessageLink.WindowsPlatform;

/// <summary>Puts a picture on white before it is written as a JPEG, which has no alpha: dropping alpha instead shows black,
/// or whatever colour an editor left under erased pixels.</summary>
public static class WhiteBackground
{
    /// <summary>Blends a picture decoded as premultiplied BGRA onto white where it stands, so a large photo is never held
    /// twice. An opaque one is only read.</summary>
    public static void Apply(SoftwareBitmap picture)
    {
        using var pixels = picture.LockBuffer(BitmapBufferAccessMode.ReadWrite);
        var plane = pixels.GetPlaneDescription(0);
        using var reference = pixels.CreateReference();
        reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out _);
        var row = new byte[plane.Width * 4];
        for (var y = 0; y < plane.Height; y++)
        {
            var at = data + plane.StartIndex + (nint)y * plane.Stride;
            Marshal.Copy(at, row, 0, row.Length);
            var clear = false;
            for (var x = 0; x < row.Length; x += 4)
            {
                var white = 255 - row[x + 3];
                if (white == 0) continue;
                clear = true;
                for (var channel = x; channel < x + 3; channel++) row[channel] = (byte)Math.Min(255, row[channel] + white);
                row[x + 3] = 255;
            }
            if (clear) Marshal.Copy(row, 0, at, row.Length);
        }
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        void GetBuffer(out nint buffer, out uint capacity);
    }
}
