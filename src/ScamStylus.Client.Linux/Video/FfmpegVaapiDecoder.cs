using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using ScamStylus.Client.Linux.Input;

namespace ScamStylus.Client.Linux.Video;

public sealed record DecodedFrame(byte[] BgraBytes, int Width, int Height, int Stride, string BackendName);

/// <summary>
/// Decodes incoming Annex-B H.264 frames using libscamstylus_native.so (FFmpeg VA-API HW accel with CPU fallback),
/// or falls back to a streaming ffmpeg subprocess if the native shared library is not present in development.
/// </summary>
public sealed unsafe class FfmpegVaapiDecoder : IDisposable
{
    private readonly ILogger<FfmpegVaapiDecoder> _logger;
    private readonly object _sync = new();

    private nint _nativeHandle;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private int _bufferWidth = 1920;
    private int _bufferHeight = 1080;

    // Subprocess fallback if libscamstylus_native.so isn't compiled yet
    private Process? _ffmpegProcess;
    private Stream? _ffmpegStdin;
    private Task? _ffmpegStdoutTask;
    private CancellationTokenSource? _ffmpegCts;
    private int _expectedWidth = 1920;
    private int _expectedHeight = 1080;
    private int _consecutiveErrors;
    private bool _vaapiDisabledByError;
    private bool _loggedFirstFrame;

    public string ActiveBackend { get; private set; } = "Nicht initialisiert";
    public event Action<DecodedFrame>? FrameDecoded;

    public FfmpegVaapiDecoder(ILogger<FfmpegVaapiDecoder> logger)
    {
        _logger = logger;
    }

    public void Initialize(int initialWidth, int initialHeight, bool preferVaapi = true)
    {
        lock (_sync)
        {
            DisposeDecoderLocked();
            _bufferWidth = Math.Max(1920, initialWidth);
            _bufferHeight = Math.Max(1080, initialHeight);
            _expectedWidth = Math.Max(640, initialWidth);
            _expectedHeight = Math.Max(360, initialHeight);
            _pixelBuffer = new byte[_bufferWidth * _bufferHeight * 4];
            _consecutiveErrors = 0;
            _loggedFirstFrame = false;

            if (LinuxNativeBridge.IsAvailable)
            {
                byte[] backendBytes = new byte[64];
                fixed (byte* pBackend = backendBytes)
                {
                    _nativeHandle = LinuxNativeBridge.DecoderCreate(preferVaapi && !_vaapiDisabledByError ? 1 : 0, pBackend, backendBytes.Length);
                }

                if (_nativeHandle != 0)
                {
                    int nul = Array.IndexOf(backendBytes, (byte)0);
                    ActiveBackend = Encoding.UTF8.GetString(backendBytes, 0, nul >= 0 ? nul : backendBytes.Length);
                    _logger.LogInformation("Video decoder initialized via native bridge: {Backend}", ActiveBackend);
                    return;
                }
            }

            StartFfmpegCliFallbackLocked(_expectedWidth, _expectedHeight);
        }
    }

    public void DecodeAccessUnit(ReadOnlySpan<byte> annexBBytes, int width, int height)
    {
        if (annexBBytes.IsEmpty)
        {
            return;
        }

        DecodedFrame? frameToEmit = null;

        lock (_sync)
        {
            if (_nativeHandle != 0)
            {
                EnsureBufferCapacityLocked(width, height);

                fixed (byte* pNal = annexBBytes)
                fixed (byte* pOut = _pixelBuffer)
                {
                    int outW = 0, outH = 0, isVaapi = 0;
                    int stride = _bufferWidth * 4;
                    int rc = LinuxNativeBridge.DecoderDecode(
                        _nativeHandle, pNal, annexBBytes.Length,
                        pOut, stride, _bufferWidth, _bufferHeight,
                        &outW, &outH, &isVaapi);

                    if (rc == 1 && outW > 0 && outH > 0)
                    {
                        EnsureBufferCapacityLocked(outW, outH);
                        stride = _bufferWidth * 4;
                        fixed (byte* pOutRetry = _pixelBuffer)
                        {
                            rc = LinuxNativeBridge.DecoderDecode(
                                _nativeHandle, pNal, annexBBytes.Length,
                                pOutRetry, stride, _bufferWidth, _bufferHeight,
                                &outW, &outH, &isVaapi);
                        }
                    }

                    if (rc == 2 && outW > 0 && outH > 0)
                    {
                        _consecutiveErrors = 0;
                        ActiveBackend = isVaapi != 0 ? "FFmpeg VA-API (HW)" : "FFmpeg H.264 (CPU)";
                        if (!_loggedFirstFrame)
                        {
                            _loggedFirstFrame = true;
                            _logger.LogInformation("First video frame decoded: {W}x{H} ({Backend})", outW, outH, ActiveBackend);
                        }

                        int tightStride = outW * 4;
                        byte[] copy = new byte[tightStride * outH];
                        for (int y = 0; y < outH; y++)
                        {
                            Buffer.BlockCopy(_pixelBuffer, y * stride, copy, y * tightStride, tightStride);
                        }
                        frameToEmit = new DecodedFrame(copy, outW, outH, tightStride, ActiveBackend);
                    }
                    else if (rc < 0)
                    {
                        _consecutiveErrors++;
                        _logger.LogWarning("Native decoder returned {Rc} (len={Len}, backend={Backend}).",
                            rc, annexBBytes.Length, ActiveBackend);

                        if (!_vaapiDisabledByError && _consecutiveErrors >= 3 && ActiveBackend.Contains("VA-API", StringComparison.OrdinalIgnoreCase))
                        {
                            _logger.LogWarning("VA-API decode failed repeatedly; falling back to pure CPU H.264 decoder.");
                            _vaapiDisabledByError = true;
                            Initialize(_bufferWidth, _bufferHeight, preferVaapi: false);
                        }
                    }
                }
            }
            else if (_ffmpegStdin is not null)
            {
                if (width > 0 && height > 0 && (width != _expectedWidth || height != _expectedHeight))
                {
                    StartFfmpegCliFallbackLocked(width, height);
                }

                try
                {
                    _ffmpegStdin?.Write(annexBBytes);
                    _ffmpegStdin?.Flush();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "FFmpeg CLI fallback pipe write failed; restarting.");
                    StartFfmpegCliFallbackLocked(Math.Max(640, width), Math.Max(360, height));
                }
            }
        }

        if (frameToEmit is not null)
        {
            FrameDecoded?.Invoke(frameToEmit);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            if (_nativeHandle != 0 || _ffmpegProcess is not null)
            {
                Initialize(_bufferWidth, _bufferHeight, preferVaapi: !_vaapiDisabledByError);
            }
        }
    }

    private void EnsureBufferCapacityLocked(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (width > _bufferWidth || height > _bufferHeight)
        {
            _bufferWidth = Math.Max(width, _bufferWidth);
            _bufferHeight = Math.Max(height, _bufferHeight);
            _pixelBuffer = new byte[_bufferWidth * _bufferHeight * 4];
        }
    }

    private void StartFfmpegCliFallbackLocked(int width, int height)
    {
        StopFfmpegCliLocked();
        _expectedWidth = width;
        _expectedHeight = height;

        try
        {
            _ffmpegCts = new CancellationTokenSource();
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-hide_banner -loglevel error -fflags nobuffer -flags low_delay -f h264 -i pipe:0 -vf scale={width}:{height} -f rawvideo -pix_fmt bgra pipe:1",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            _ffmpegProcess = Process.Start(psi);
            if (_ffmpegProcess is null)
            {
                ActiveBackend = "Kein Decoder (ffmpeg fehlt)";
                return;
            }

            _ffmpegStdin = _ffmpegProcess.StandardInput.BaseStream;
            Stream stdout = _ffmpegProcess.StandardOutput.BaseStream;
            CancellationToken ct = _ffmpegCts.Token;
            ActiveBackend = "FFmpeg CLI Pipe (CPU)";

            _ffmpegStdoutTask = Task.Run(() => ReadFfmpegStdoutLoop(stdout, width, height, ct), ct);
        }
        catch (Exception ex)
        {
            ActiveBackend = "Decoder nicht verfügbar";
            _logger.LogWarning(ex, "Unable to start ffmpeg subprocess fallback.");
        }
    }

    private void ReadFfmpegStdoutLoop(Stream stdout, int width, int height, CancellationToken ct)
    {
        int frameBytes = width * height * 4;
        byte[] frameBuf = new byte[frameBytes];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int offset = 0;
                while (offset < frameBytes)
                {
                    int read = stdout.Read(frameBuf, offset, frameBytes - offset);
                    if (read == 0)
                    {
                        return;
                    }
                    offset += read;
                }

                byte[] copy = new byte[frameBytes];
                Buffer.BlockCopy(frameBuf, 0, copy, 0, frameBytes);
                FrameDecoded?.Invoke(new DecodedFrame(copy, width, height, width * 4, "FFmpeg CLI Pipe (CPU)"));
            }
        }
        catch
        {
            // Ignore stream close
        }
    }

    private void StopFfmpegCliLocked()
    {
        try
        {
            _ffmpegCts?.Cancel();
            _ffmpegStdin?.Dispose();
            if (_ffmpegProcess is { HasExited: false })
            {
                _ffmpegProcess.Kill(entireProcessTree: true);
            }
            _ffmpegProcess?.Dispose();
        }
        catch
        {
            // Ignore cleanup errors
        }
        finally
        {
            _ffmpegCts?.Dispose();
            _ffmpegCts = null;
            _ffmpegStdin = null;
            _ffmpegProcess = null;
            _ffmpegStdoutTask = null;
        }
    }

    private void DisposeDecoderLocked()
    {
        if (_nativeHandle != 0)
        {
            LinuxNativeBridge.DecoderDestroy(_nativeHandle);
            _nativeHandle = 0;
        }
        StopFfmpegCliLocked();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeDecoderLocked();
        }
    }
}
