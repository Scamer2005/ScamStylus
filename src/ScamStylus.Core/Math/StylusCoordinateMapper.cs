using ScamStylus.Core.Models;

namespace ScamStylus.Core.Math;

public readonly record struct MappedStylusPoint(int PixelX, int PixelY, int TiltXDegrees, int TiltYDegrees);

public static class StylusCoordinateMapper
{
    /// <summary>
    /// Maps normalized tablet coordinates [0..1] and tilt angles into Windows virtual-screen coordinates
    /// accounting for the selected target monitor and active display rotation.
    /// </summary>
    public static MappedStylusPoint MapToMonitor(
        float normalizedX,
        float normalizedY,
        float tiltXDegrees,
        float tiltYDegrees,
        MonitorInfo monitor,
        DisplayRotation rotation)
    {
        float nx = System.Math.Clamp(normalizedX, 0f, 1f);
        float ny = System.Math.Clamp(normalizedY, 0f, 1f);

        (float desktopX, float desktopY, float mappedTiltX, float mappedTiltY) = rotation switch
        {
            DisplayRotation.Deg90 => (ny, 1f - nx, tiltYDegrees, -tiltXDegrees),
            DisplayRotation.Deg180 => (1f - nx, 1f - ny, -tiltXDegrees, -tiltYDegrees),
            DisplayRotation.Deg270 => (1f - ny, nx, -tiltYDegrees, tiltXDegrees),
            _ => (nx, ny, tiltXDegrees, tiltYDegrees)
        };

        int maxPixelX = System.Math.Max(1, monitor.Width) - 1;
        int maxPixelY = System.Math.Max(1, monitor.Height) - 1;

        int pixelX = monitor.Left + (int)MathF.Round(desktopX * maxPixelX);
        int pixelY = monitor.Top + (int)MathF.Round(desktopY * maxPixelY);

        int clampedTiltX = (int)MathF.Round(System.Math.Clamp(mappedTiltX, -90f, 90f));
        int clampedTiltY = (int)MathF.Round(System.Math.Clamp(mappedTiltY, -90f, 90f));

        return new MappedStylusPoint(pixelX, pixelY, clampedTiltX, clampedTiltY);
    }

    /// <summary>
    /// Converts a raw hardware integer reading into [0..1] normalized range.
    /// </summary>
    public static float NormalizeAxis(int rawValue, int minValue, int maxValue)
    {
        if (maxValue <= minValue)
        {
            return 0f;
        }

        return System.Math.Clamp((rawValue - minValue) / (float)(maxValue - minValue), 0f, 1f);
    }

    /// <summary>
    /// Computes an aspect-preserving, even-dimension target video resolution bounded by the tablet screen
    /// to cut WLAN bandwidth and decoding latency (e.g., scaling 2560x1440 down to 1280x720 for Miix 320).
    /// </summary>
    public static (int Width, int Height) ComputeScaledStreamSize(
        int monitorWidth,
        int monitorHeight,
        int clientWidth,
        int clientHeight,
        bool scaleToClient)
    {
        int srcW = System.Math.Max(2, monitorWidth & ~1);
        int srcH = System.Math.Max(2, monitorHeight & ~1);

        if (!scaleToClient || clientWidth <= 0 || clientHeight <= 0)
        {
            return (srcW, srcH);
        }

        int maxLongEdge = System.Math.Max(clientWidth, clientHeight);
        int maxShortEdge = System.Math.Min(clientWidth, clientHeight);
        int srcLong = System.Math.Max(srcW, srcH);
        int srcShort = System.Math.Min(srcW, srcH);

        if (srcLong <= maxLongEdge && srcShort <= maxShortEdge)
        {
            return (srcW, srcH);
        }

        double scale = System.Math.Min(maxLongEdge / (double)srcLong, maxShortEdge / (double)srcShort);
        int dstW = System.Math.Max(2, ((int)System.Math.Round(srcW * scale)) & ~1);
        int dstH = System.Math.Max(2, ((int)System.Math.Round(srcH * scale)) & ~1);
        return (dstW, dstH);
    }
}
