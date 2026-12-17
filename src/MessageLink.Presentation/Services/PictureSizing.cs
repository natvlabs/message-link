namespace MessageLink.Presentation.Services;

/// <summary>
/// The sizes a picture is decoded at for drawing, given its size as shown (after its EXIF turn). The window's decoders (AttachmentPreviews, the
/// notification and Jump List pictures) ask here, so a turned photo is sized the same way everywhere and the rules can be checked without Windows.
/// </summary>
public static class PictureSizing
{
    /// <summary>
    /// What to ask a decoder for to get the middle square of a picture, which is what a round crop shows. Windows scales in the picture's stored pixels,
    /// then turns it by its EXIF orientation, then crops: so the scale is of the stored <paramref name="width"/> x <paramref name="height"/>, and the
    /// crop is placed on the picture as shown, whose sides are swapped when it is <paramref name="turned"/> a quarter (a 1600 x 800 avatar tagged
    /// 6 scales to 192 x 96 and turns to 96 x 192, so a crop at X = 48 placed on the stored size runs past its edge and the picture drops out).
    /// </summary>
    public static SquareCrop MiddleSquare(uint width, uint height, bool turned, double scale)
    {
        var scaledWidth = Math.Max(1u, (uint)Math.Round(width * scale));
        var scaledHeight = Math.Max(1u, (uint)Math.Round(height * scale));
        var side = Math.Min(scaledWidth, scaledHeight);
        var (shownWidth, shownHeight) = turned ? (scaledHeight, scaledWidth) : (scaledWidth, scaledHeight);
        return new(scaledWidth, scaledHeight, (shownWidth - side) / 2, (shownHeight - side) / 2, side);
    }

    /// <summary>
    /// The scale a picture shown at <paramref name="width"/> x <paramref name="height"/> is decoded at for a box: fitting inside it, or, for a tile that
    /// crops to fill (<paramref name="cover"/>), covering it, held to the full preview's pixel count so a long panorama is not decoded huge. Never above 1.
    /// </summary>
    public static double DecodeScale(double width, double height, int boxWidth, int boxHeight, bool cover, int fullWidth, int fullHeight)
    {
        var fit = Math.Min(boxWidth / width, boxHeight / height);
        var covering = Math.Min(Math.Max(boxWidth / width, boxHeight / height), Math.Sqrt((double)fullWidth * fullHeight / (width * height)));
        return Math.Min(1, cover ? Math.Max(fit, covering) : fit);
    }

    /// <summary>
    /// Whether a full preview already decoded at <paramref name="decodedWidth"/> x <paramref name="decodedHeight"/> (fitting
    /// <paramref name="fullWidth"/> x <paramref name="fullHeight"/>) is as sharp as a tile's own decode for its box would be. A tile inside the full
    /// box that fits its picture always is. One that covers its box is when the full preview covers that box too, or is the picture at its own size
    /// (it touches neither side of the full box); otherwise the tile decodes its own, as a wide photo's tall tile needs more pixels across than the full
    /// preview kept. A pixel of rounding either way is allowed.
    /// </summary>
    public static bool FullServes(int decodedWidth, int decodedHeight, int boxWidth, int boxHeight, bool cover, int fullWidth, int fullHeight)
    {
        if (!cover) return true;
        var ownSize = decodedWidth < fullWidth - 1 && decodedHeight < fullHeight - 1;
        return ownSize || decodedWidth >= boxWidth - 1 && decodedHeight >= boxHeight - 1;
    }

    /// <summary>
    /// Whether a picture of <paramref name="width"/> x <paramref name="height"/> of its own pixels is drawn softened. What Google shows of a photo the
    /// phone has not finished fetching is a thumbnail a few dozen pixels across, which stretched over its tile is a grid of hard-edged squares; the sharper
    /// preview that follows it is drawn as it is. Only while the whole photo is known to be on its way: a small picture someone sent stays sharp. The Android
    /// app keeps the same rule (<c>ui/common/PhotoStages.kt</c>), held to the same table of cases (<c>Fixtures/photo-preview-cases.json</c>).
    /// </summary>
    public static bool Softens(string? availability, uint width, uint height) =>
        availability is "preview" or "downloading" && Math.Max(width, height) <= TinyPreviewSide;
    private const uint TinyPreviewSide = 160;
}

/// <summary>A decode scaled to <see cref="ScaledWidth"/> x <see cref="ScaledHeight"/> stored pixels, then cropped to the <see cref="Side"/>-pixel
/// square at <see cref="X"/>, <see cref="Y"/> of the picture as shown.</summary>
public readonly record struct SquareCrop(uint ScaledWidth, uint ScaledHeight, uint X, uint Y, uint Side);
