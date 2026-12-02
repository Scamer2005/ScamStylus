using Microsoft.Extensions.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using ResultCode = Vortice.DXGI.ResultCode;

namespace ScamStylus.Host.Windows.Capture;

/// <summary>
/// Captures a target Windows monitor using DXGI Desktop Duplication and converts BGRA8 frames
/// to GPU NV12 surfaces via ID3D11VideoProcessor (with CPU staging fallback if VideoProcessor is unavailable).
/// </summary>
public sealed class DxgiScreenCapturer : IDisposable
{
    private readonly ILogger<DxgiScreenCapturer> _logger;
    private readonly object _sync = new();

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _nv12Texture;
    private ID3D11Texture2D? _nv12StagingTexture;
    private ID3D11Texture2D? _bgraStagingTexture;

    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _vpEnumerator;
    private ID3D11VideoProcessor? _videoProcessor;
    private ID3D11VideoProcessorOutputView? _vpOutputView;

    private string _targetDeviceName = string.Empty;
    private int _srcWidth;
    private int _srcHeight;
    private int _width;
    private int _height;
    private bool _hasLastFrame;

    public int SourceWidth => _srcWidth;
    public int SourceHeight => _srcHeight;
    public int Width => _width;
    public int Height => _height;
    public ID3D11Device? Device => _device;
    public string? LastError { get; private set; }

    public DxgiScreenCapturer(ILogger<DxgiScreenCapturer> logger)
    {
        _logger = logger;
    }

    public bool Initialize(string monitorDeviceName, int targetWidth = 0, int targetHeight = 0)
    {
        lock (_sync)
        {
            CleanupLocked();
            _targetDeviceName = monitorDeviceName;

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                (IDXGIAdapter1? adapter, IDXGIOutput? output) = FindAdapterAndOutput(factory, monitorDeviceName);
                if (adapter is null || output is null)
                {
                    adapter?.Dispose();
                    output?.Dispose();
                    _logger.LogError("Could not find DXGI output for monitor {DeviceName}.", monitorDeviceName);
                    return false;
                }

                using (adapter)
                using (output)
                {
                    FeatureLevel[] levels =
                    [
                        FeatureLevel.Level_11_1,
                        FeatureLevel.Level_11_0,
                        FeatureLevel.Level_10_1
                    ];

                    var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
                    SharpGen.Runtime.Result hr = D3D11.D3D11CreateDevice(
                        adapter,
                        DriverType.Unknown,
                        flags,
                        levels,
                        out _device,
                        out _context);

                    if (hr.Failure || _device is null || _context is null)
                    {
                        _logger.LogError("D3D11CreateDevice failed: {Result}", hr);
                        CleanupLocked();
                        return false;
                    }

                    using (ID3D11Multithread mt = _device.QueryInterface<ID3D11Multithread>())
                    {
                        mt.SetMultithreadProtected(true);
                    }

                    using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
                    _duplication = output1.DuplicateOutput(_device);

                    OutputDescription desc = output.Description;
                    int rawW = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left;
                    int rawH = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;
                    _srcWidth = Math.Max(2, rawW & ~1);
                    _srcHeight = Math.Max(2, rawH & ~1);

                    // H.264 NV12 requires even dimensions; scale down on GPU when targetWidth/Height is specified
                    _width = targetWidth > 0 ? Math.Max(2, Math.Min(_srcWidth, targetWidth) & ~1) : _srcWidth;
                    _height = targetHeight > 0 ? Math.Max(2, Math.Min(_srcHeight, targetHeight) & ~1) : _srcHeight;

                    CreateNv12TargetsLocked();
                    LastError = null;
                    _logger.LogInformation("DXGI Desktop Duplication initialized for {DeviceName} ({SrcW}x{SrcH} -> {DstW}x{DstH}).",
                        monitorDeviceName, _srcWidth, _srcHeight, _width, _height);
                    return true;
                }
            }
            catch (Exception ex)
            {
                LastError = $"DXGI Capture Fehler: {ex.Message}";
                _logger.LogWarning(ex, "DXGI Desktop Duplication initialization failed for {DeviceName}.", monitorDeviceName);
                CleanupLocked();
                return false;
            }
        }
    }

    public bool TryCaptureNv12Frame(int timeoutMs, out ID3D11Texture2D? nv12Texture, out bool isNewFrame)
    {
        nv12Texture = null;
        isNewFrame = false;

        lock (_sync)
        {
            if (_duplication is null || _device is null || _context is null || _nv12Texture is null)
            {
                return false;
            }

            IDXGIResource? desktopResource = null;
            try
            {
                SharpGen.Runtime.Result hr = _duplication.AcquireNextFrame((uint)timeoutMs, out OutduplFrameInfo frameInfo, out desktopResource);
                if (hr == ResultCode.WaitTimeout)
                {
                    if (_hasLastFrame)
                    {
                        nv12Texture = _nv12Texture;
                        return true;
                    }
                    return false;
                }

                if (hr == ResultCode.AccessLost || hr == ResultCode.InvalidCall)
                {
                    _logger.LogInformation("DXGI access lost ({Result}); reinitializing duplication.", hr);
                    string target = _targetDeviceName;
                    int dstW = _width;
                    int dstH = _height;
                    CleanupLocked();
                    _ = Initialize(target, dstW, dstH);
                    return false;
                }

                if (hr.Failure || desktopResource is null)
                {
                    return false;
                }

                using ID3D11Texture2D desktopTex = desktopResource.QueryInterface<ID3D11Texture2D>();

                if (_videoDevice is not null && _videoContext is not null && _videoProcessor is not null && _vpEnumerator is not null && _vpOutputView is not null)
                {
                    try
                    {
                        var inputViewDesc = new VideoProcessorInputViewDescription
                        {
                            FourCC = 0,
                            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                        };

                        using ID3D11VideoProcessorInputView inputView =
                            _videoDevice.CreateVideoProcessorInputView(desktopTex, _vpEnumerator, inputViewDesc);

                        var stream = new VideoProcessorStream
                        {
                            Enable = true,
                            OutputIndex = 0,
                            InputFrameOrField = 0,
                            PastFrames = 0,
                            FutureFrames = 0,
                            InputSurface = inputView
                        };

                        var srcRect = new Vortice.RawRect(0, 0, _srcWidth, _srcHeight);
                        var dstRect = new Vortice.RawRect(0, 0, _width, _height);
                        _videoContext.VideoProcessorSetStreamSourceRect(_videoProcessor, 0, true, srcRect);
                        _videoContext.VideoProcessorSetStreamDestRect(_videoProcessor, 0, true, dstRect);
                        _videoContext.VideoProcessorSetOutputTargetRect(_videoProcessor, true, dstRect);
                        _videoContext.VideoProcessorBlt(_videoProcessor, _vpOutputView, 0, 1, [stream]);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "GPU VideoProcessorBlt failed; disabling GPU color-convert and falling back to CPU NV12.");
                        DisableVideoProcessorLocked();
                        ConvertBgraTextureToNv12CpuFallbackLocked(desktopTex);
                    }
                }
                else
                {
                    ConvertBgraTextureToNv12CpuFallbackLocked(desktopTex);
                }

                _context.Flush();
                _hasLastFrame = true;
                isNewFrame = frameInfo.AccumulatedFrames > 0 || frameInfo.TotalMetadataBufferSize > 0;
                nv12Texture = _nv12Texture;
                return true;
            }
            catch (SharpGen.Runtime.SharpGenException sgEx) when (sgEx.ResultCode == ResultCode.AccessLost)
            {
                string target = _targetDeviceName;
                int dstW = _width;
                int dstH = _height;
                CleanupLocked();
                _ = Initialize(target, dstW, dstH);
                return false;
            }
            finally
            {
                desktopResource?.Dispose();
                try { _duplication?.ReleaseFrame(); } catch { /* ignore if access lost */ }
            }
        }
    }

    public byte[]? CopyNv12ToCpuBuffer()
    {
        lock (_sync)
        {
            if (_context is null || _nv12Texture is null || _nv12StagingTexture is null)
            {
                return null;
            }

            _context.CopyResource(_nv12StagingTexture, _nv12Texture);
            MappedSubresource mapped = _context.Map(_nv12StagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int ySize = _width * _height;
                int uvSize = _width * (_height / 2);
                byte[] output = new byte[ySize + uvSize];

                unsafe
                {
                    byte* src = (byte*)mapped.DataPointer;
                    for (int row = 0; row < _height; row++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy((nint)(src + row * mapped.RowPitch), output, row * _width, _width);
                    }

                    byte* srcUv = src + (_height * mapped.RowPitch);
                    int uvRows = _height / 2;
                    for (int row = 0; row < uvRows; row++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy((nint)(srcUv + row * mapped.RowPitch), output, ySize + row * _width, _width);
                    }
                }

                return output;
            }
            finally
            {
                _context.Unmap(_nv12StagingTexture, 0);
            }
        }
    }

    private void CreateNv12TargetsLocked()
    {
        if (_device is null)
        {
            return;
        }

        _nv12Texture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None
        });

        _nv12StagingTexture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        try
        {
            _videoDevice = _device.QueryInterfaceOrNull<ID3D11VideoDevice>();
            _videoContext = _context?.QueryInterfaceOrNull<ID3D11VideoContext>();

            if (_videoDevice is not null && _videoContext is not null)
            {
                var vpDesc = new VideoProcessorContentDescription
                {
                    InputFrameFormat = VideoFrameFormat.Progressive,
                    InputWidth = (uint)_srcWidth,
                    InputHeight = (uint)_srcHeight,
                    OutputWidth = (uint)_width,
                    OutputHeight = (uint)_height,
                    InputFrameRate = new Rational(60, 1),
                    OutputFrameRate = new Rational(60, 1),
                    Usage = VideoUsage.PlaybackNormal
                };

                _vpEnumerator = _videoDevice.CreateVideoProcessorEnumerator(vpDesc);
                _videoProcessor = _videoDevice.CreateVideoProcessor(_vpEnumerator, 0);

                var outViewDesc = new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
                };
                _vpOutputView = _videoDevice.CreateVideoProcessorOutputView(_nv12Texture, _vpEnumerator, outViewDesc);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "D3D11 VideoProcessor unavailable; using CPU BGRA->NV12 fallback.");
            DisableVideoProcessorLocked();
        }
    }

    private void DisableVideoProcessorLocked()
    {
        _vpOutputView?.Dispose();
        _videoProcessor?.Dispose();
        _vpEnumerator?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _vpOutputView = null;
        _videoProcessor = null;
        _vpEnumerator = null;
        _videoContext = null;
        _videoDevice = null;
    }

    private void ConvertBgraTextureToNv12CpuFallbackLocked(ID3D11Texture2D desktopTex)
    {
        if (_device is null || _context is null || _nv12Texture is null)
        {
            return;
        }

        _bgraStagingTexture ??= _device.CreateTexture2D(new Texture2DDescription
        {
            Width = desktopTex.Description.Width,
            Height = desktopTex.Description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        _context.CopyResource(_bgraStagingTexture, desktopTex);
        MappedSubresource mapped = _context.Map(_bgraStagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        byte[] nv12 = new byte[_width * _height * 3 / 2];

        try
        {
            unsafe
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                int yOffset = 0;
                int uvOffset = _width * _height;

                for (int y = 0; y < _height; y++)
                {
                    int sy = (int)((long)y * _srcHeight / _height);
                    byte* row = srcBase + sy * mapped.RowPitch;
                    for (int x = 0; x < _width; x++)
                    {
                        int sx = (int)((long)x * _srcWidth / _width);
                        int b = row[sx * 4];
                        int g = row[sx * 4 + 1];
                        int r = row[sx * 4 + 2];

                        int yVal = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                        nv12[yOffset++] = (byte)Math.Clamp(yVal, 0, 255);

                        if ((y & 1) == 0 && (x & 1) == 0)
                        {
                            int uVal = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                            int vVal = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                            nv12[uvOffset++] = (byte)Math.Clamp(uVal, 0, 255);
                            nv12[uvOffset++] = (byte)Math.Clamp(vVal, 0, 255);
                        }
                    }
                }
            }
        }
        finally
        {
            _context.Unmap(_bgraStagingTexture, 0);
        }

        unsafe
        {
            fixed (byte* pNv12 = nv12)
            {
                _context.UpdateSubresource(_nv12Texture, 0, null, (nint)pNv12, (uint)_width, 0);
            }
        }
    }

    private static (IDXGIAdapter1? Adapter, IDXGIOutput? Output) FindAdapterAndOutput(IDXGIFactory1 factory, string deviceName)
    {
        IDXGIAdapter1? fallbackAdapter = null;
        IDXGIOutput? fallbackOutput = null;

        for (uint adapterIdx = 0; factory.EnumAdapters1(adapterIdx, out IDXGIAdapter1 adapter).Success; adapterIdx++)
        {
            for (uint outIdx = 0; adapter.EnumOutputs(outIdx, out IDXGIOutput output).Success; outIdx++)
            {
                if (fallbackAdapter is null)
                {
                    fallbackAdapter = adapter;
                    fallbackOutput = output;
                }

                if (string.Equals(output.Description.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!ReferenceEquals(fallbackAdapter, adapter))
                    {
                        fallbackOutput?.Dispose();
                        fallbackAdapter?.Dispose();
                    }
                    else if (!ReferenceEquals(fallbackOutput, output))
                    {
                        fallbackOutput?.Dispose();
                    }

                    return (adapter, output);
                }

                if (!ReferenceEquals(fallbackOutput, output))
                {
                    output.Dispose();
                }
            }

            if (!ReferenceEquals(fallbackAdapter, adapter))
            {
                adapter.Dispose();
            }
        }

        return (fallbackAdapter, fallbackOutput);
    }

    private void CleanupLocked()
    {
        _hasLastFrame = false;
        _vpOutputView?.Dispose();
        _videoProcessor?.Dispose();
        _vpEnumerator?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _bgraStagingTexture?.Dispose();
        _nv12StagingTexture?.Dispose();
        _nv12Texture?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();

        _vpOutputView = null;
        _videoProcessor = null;
        _vpEnumerator = null;
        _videoContext = null;
        _videoDevice = null;
        _bgraStagingTexture = null;
        _nv12StagingTexture = null;
        _nv12Texture = null;
        _duplication = null;
        _context = null;
        _device = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            CleanupLocked();
        }
    }
}
