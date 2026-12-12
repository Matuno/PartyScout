namespace PartyScout.Core;

internal static class TypographyScale
{
    internal static float WindowScale(float requested, float rasterized, bool ready) =>
        requested / (ready ? rasterized : 1);
}
