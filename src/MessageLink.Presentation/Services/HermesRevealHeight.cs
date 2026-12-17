namespace MessageLink.Presentation.Services;

public static class HermesRevealHeight
{
    private const double HeightEase = 0.07;
    // Leave one pixel of the 12 px frame budget for rounding the two heights in layout.
    private const double MaxStep = 11;

    // Rendering can precede layout. A reply with blocks has no usable height yet in that
    // frame. Return null to keep the hold, even if the last word has already faded in.
    public static double? Next(double height, double target, double seconds, bool hasBlocks)
    {
        if (target == 0 && hasBlocks) return null;
        var step = (target - height) * (1 - Math.Exp(-seconds / HeightEase));
        return Math.Abs(target - height) < 0.5 ? target : height + Math.Clamp(step, -MaxStep, MaxStep);
    }
}
