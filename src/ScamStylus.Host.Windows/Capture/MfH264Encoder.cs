using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using Vortice.Multimedia;
using static Vortice.MediaFoundation.MediaFactory;

namespace ScamStylus.Host.Windows.Capture;

public readonly record struct EncodedH264Frame(byte[] AnnexBData, bool IsKeyframe);

/// <summary>
/// Hardware-accelerated Media Foundation H.264 encoder (Intel QSV / NVIDIA NVENC / AMD AMF)
/// with automatic fallback to Windows inbox software H.264 MFT.
/// </summary>
public sealed class MfH264Encoder : IDisposable
{
    private static readonly Guid CodecApiLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid CodecApiRateControlMode = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid CodecApiMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");
    private static readonly Guid CodecApiGopSize = new("95611B69-EA33-46E8-8C03-C749E8E4C7EB");
    private static readonly Guid CodecApiForceKeyFrame = new("3F9C4C4E-8F7E-4C0B-B21F-541A83635C63");
    private static readonly Guid CodecApiDefaultBPictureCount = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    private static readonly Guid CodecApiQualityVsSpeed = new("98332DF8-03CD-476B-89FA-3F9E442DEC9F");

    private readonly ILogger<MfH264Encoder> _logger;
    private readonly object _sync = new();

    private bool _mfStarted;
    private IMFTransform? _mft;
    private IMFMediaEventGenerator? _eventGen;
    private IMFDXGIDeviceManager? _dxgiManager;
    private bool _isAsyncMft;
    private bool _isHardwareMft;
    private bool _forceNextKeyframe = true;
    private int _width;
    private int _height;
    private int _fps;
    private int _bitrateBps;
    private long _sampleTime100Ns;
    private long _frameDuration100Ns;

    public string BackendName { get; private set; } = "Nicht initialisiert";
    public bool IsInitialized => _mft is not null;

    public MfH264Encoder(ILogger<MfH264Encoder> logger)
    {
        _logger = logger;
    }

    public bool Initialize(ID3D11Device? d3dDevice, int width, int height, int fps, int bitrateMbps)
    {
        lock (_sync)
        {
            CleanupLocked();

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            _width = Math.Max(2, width & ~1);
            _height = Math.Max(2, height & ~1);
            _fps = Math.Clamp(fps, 15, 120);
            _bitrateBps = Math.Clamp(bitrateMbps, 1, 60) * 1_000_000;
            _sampleTime100Ns = 0;
            _frameDuration100Ns = 10_000_000L / _fps;
            _forceNextKeyframe = true;

            try
            {
                MFStartup();
                _mfStarted = true;

                if (d3dDevice is not null && TryInitializeEncoderLocked(d3dDevice, hardware: true))
                {
                    return true;
                }

                if (TryInitializeEncoderLocked(d3dDevice, hardware: false))
                {
                    return true;
                }

                _logger.LogError("No usable Media Foundation H.264 encoder MFT found.");
                CleanupLocked();
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Media Foundation H.264 initialization failed.");
                CleanupLocked();
                return false;
            }
        }
    }

    public void RequestKeyframe()
    {
        lock (_sync)
        {
            _forceNextKeyframe = true;
        }
    }

    public EncodedH264Frame? EncodeFrame(ID3D11Texture2D? gpuNv12Texture, Func<byte[]?> cpuNv12Provider)
    {
        lock (_sync)
        {
            if (_mft is null)
            {
                return null;
            }

            try
            {
                if (_forceNextKeyframe)
                {
                    ApplyForceKeyFrameLocked();
                    _forceNextKeyframe = false;
                }

                if (_isAsyncMft && _eventGen is not null)
                {
                    WaitForEventLocked(MediaEventTypes.TransformNeedInput, timeoutMs: 250);
                }

                using IMFSample inputSample = CreateInputSampleLocked(gpuNv12Texture, cpuNv12Provider);
                inputSample.SampleTime = _sampleTime100Ns;
                inputSample.SampleDuration = _frameDuration100Ns;
                _sampleTime100Ns += _frameDuration100Ns;

                _mft.ProcessInput(0, inputSample, 0);

                if (_isAsyncMft && _eventGen is not null)
                {
                    if (!WaitForEventLocked(MediaEventTypes.TransformHaveOutput, timeoutMs: 250))
                    {
                        return null;
                    }
                }

                return DrainOutputSampleLocked();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EncodeFrame transient error.");
                return null;
            }
        }
    }

    private bool TryInitializeEncoderLocked(ID3D11Device? d3dDevice, bool hardware)
    {
        var inputTypeInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.NV12
        };

        var outputTypeInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.H264
        };

        EnumFlag flags = hardware
            ? EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter
            : EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter;

        MFTEnumEx(
            TransformCategoryGuids.VideoEncoder,
            (uint)flags,
            inputTypeInfo,
            outputTypeInfo,
            out nint ppActivates,
            out uint numActivates);

        if (ppActivates == 0 || numActivates == 0)
        {
            return false;
        }

        var activates = new IMFActivate[numActivates];
        for (int i = 0; i < numActivates; i++)
        {
            nint pAct = Marshal.ReadIntPtr(ppActivates, i * IntPtr.Size);
            activates[i] = new IMFActivate(pAct);
        }
        Marshal.FreeCoTaskMem(ppActivates);

        try
        {
            foreach (IMFActivate activate in activates)
            {
                IMFTransform? candidate = null;
                try
                {
                    candidate = activate.ActivateObject<IMFTransform>();
                    IMFAttributes attrs = candidate.Attributes;
                    bool isAsync = attrs.GetUInt32(TransformAttributeKeys.TransformAsync, out uint asyncVal).Success && asyncVal != 0;

                    if (isAsync)
                    {
                        attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1);
                    }

                    if (hardware && d3dDevice is not null)
                    {
                        _dxgiManager?.Dispose();
                        _dxgiManager = MFCreateDXGIDeviceManager();
                        _dxgiManager.ResetDevice(d3dDevice);
                        candidate.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_dxgiManager.NativePointer);
                    }

                    ConfigureMediaTypes(candidate);
                    ConfigureLowLatencyOptions(candidate);

                    candidate.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
                    candidate.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);

                    _mft = candidate;
                    _isAsyncMft = isAsync;
                    _isHardwareMft = hardware;
                    _eventGen = isAsync ? candidate.QueryInterfaceOrNull<IMFMediaEventGenerator>() : null;

                    string? friendly = null;
                    try
                    {
                        friendly = activate.GetAllocatedString(TransformAttributeKeys.MftFriendlyNameAttribute);
                    }
                    catch
                    {
                        friendly = null;
                    }

                    friendly ??= hardware ? "Hardware H.264" : "Software H.264";
                    BackendName = hardware ? $"MediaFoundation HW ({friendly})" : $"MediaFoundation SW ({friendly})";
                    _logger.LogInformation("Selected H.264 MFT encoder: {Backend} (Async={Async})", BackendName, isAsync);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "MFT encoder candidate failed setup (hardware={Hardware}).", hardware);
                    candidate?.Dispose();
                    _dxgiManager?.Dispose();
                    _dxgiManager = null;
                }
            }
        }
        finally
        {
            foreach (IMFActivate a in activates)
            {
                a.Dispose();
            }
        }

        return false;
    }

    private void ConfigureMediaTypes(IMFTransform mft)
    {
        using IMFMediaType outType = MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        outType.Set(MediaTypeAttributeKeys.AvgBitrate, _bitrateBps);
        outType.Set(MediaTypeAttributeKeys.InterlaceMode, (int)VideoInterlaceMode.Progressive);
        outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 77); // Main profile
        MFSetAttributeSize(outType, MediaTypeAttributeKeys.FrameSize, (uint)_width, (uint)_height);
        MFSetAttributeRatio(outType, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
        mft.SetOutputType(0, outType, 0);

        using IMFMediaType inType = MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        inType.Set(MediaTypeAttributeKeys.InterlaceMode, (int)VideoInterlaceMode.Progressive);
        MFSetAttributeSize(inType, MediaTypeAttributeKeys.FrameSize, (uint)_width, (uint)_height);
        MFSetAttributeRatio(inType, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
        mft.SetInputType(0, inType, 0);
    }

    private void ConfigureLowLatencyOptions(IMFTransform mft)
    {
        try
        {
            if (TryQueryCodecApi(mft, out ICodecAPI? codecApi) && codecApi is not null)
            {
                try
                {
                    SetCodecVariantBool(codecApi, CodecApiLowLatencyMode, true);
                    SetCodecVariantUInt32(codecApi, CodecApiDefaultBPictureCount, 0); // Zero B-frames = zero reorder delay
                    SetCodecVariantUInt32(codecApi, CodecApiQualityVsSpeed, 0);        // 0 = maximum encoder speed
                    SetCodecVariantUInt32(codecApi, CodecApiRateControlMode, 0);      // CBR
                    SetCodecVariantUInt32(codecApi, CodecApiMeanBitRate, (uint)_bitrateBps);
                    SetCodecVariantUInt32(codecApi, CodecApiGopSize, (uint)(_fps * 2));
                }
                finally
                {
                    Marshal.ReleaseComObject(codecApi);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Some optional low-latency CodecAPI attributes were not supported.");
        }
    }

    private void ApplyForceKeyFrameLocked()
    {
        if (_mft is null)
        {
            return;
        }

        try
        {
            if (TryQueryCodecApi(_mft, out ICodecAPI? codecApi) && codecApi is not null)
            {
                try
                {
                    SetCodecVariantUInt32(codecApi, CodecApiForceKeyFrame, 1);
                }
                finally
                {
                    Marshal.ReleaseComObject(codecApi);
                }
            }
        }
        catch
        {
            // Ignore if encoder does not implement dynamic keyframe trigger
        }
    }

    private static bool TryQueryCodecApi(IMFTransform mft, out ICodecAPI? codecApi)
    {
        codecApi = null;
        Guid iid = typeof(ICodecAPI).GUID;
        int hr = Marshal.QueryInterface(mft.NativePointer, ref iid, out nint pApi);
        if (hr != 0 || pApi == 0)
        {
            return false;
        }

        try
        {
            codecApi = (ICodecAPI)Marshal.GetObjectForIUnknown(pApi);
            return true;
        }
        finally
        {
            Marshal.Release(pApi);
        }
    }

    private IMFSample CreateInputSampleLocked(ID3D11Texture2D? gpuNv12Texture, Func<byte[]?> cpuNv12Provider)
    {
        IMFSample sample = MFCreateSample();

        if (_isHardwareMft && gpuNv12Texture is not null)
        {
            using IMFMediaBuffer buffer = MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, gpuNv12Texture, 0, false);
            using IMF2DBuffer? buffer2D = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
            if (buffer2D is not null)
            {
                buffer.CurrentLength = buffer2D.ContiguousLength;
            }
            sample.AddBuffer(buffer);
            return sample;
        }

        byte[] nv12Bytes = cpuNv12Provider() ?? throw new InvalidOperationException("CPU NV12 buffer unavailable.");
        using IMFMediaBuffer memBuffer = MFCreateMemoryBuffer(nv12Bytes.Length);
        memBuffer.Lock(out nint destPtr, out _, out _);
        try
        {
            Marshal.Copy(nv12Bytes, 0, destPtr, nv12Bytes.Length);
        }
        finally
        {
            memBuffer.Unlock();
        }
        memBuffer.CurrentLength = nv12Bytes.Length;
        sample.AddBuffer(memBuffer);
        return sample;
    }

    private EncodedH264Frame? DrainOutputSampleLocked()
    {
        if (_mft is null)
        {
            return null;
        }

        OutputStreamInfo streamInfo = _mft.GetOutputStreamInfo(0);
        var streamFlags = (OutputStreamInfoFlags)streamInfo.Flags;
        bool mftProvidesSamples = (streamFlags & (OutputStreamInfoFlags.OutputStreamProvidesSamples | OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;

        IMFSample? ownedSample = null;
        if (!mftProvidesSamples)
        {
            ownedSample = MFCreateSample();
            using IMFMediaBuffer outBuf = MFCreateMemoryBuffer(Math.Max(streamInfo.Size, _width * _height));
            ownedSample.AddBuffer(outBuf);
        }

        var outputBuffer = new OutputDataBuffer
        {
            StreamID = 0,
            Sample = ownedSample
        };

        try
        {
            Result hr = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);
            if (hr.Failure)
            {
                return null;
            }

            IMFSample? resultSample = outputBuffer.Sample;
            if (resultSample is null)
            {
                return null;
            }

            using IMFMediaBuffer contiguous = resultSample.ConvertToContiguousBuffer();
            contiguous.Lock(out nint ptr, out _, out int currentLength);
            try
            {
                if (currentLength <= 0)
                {
                    return null;
                }

                byte[] data = new byte[currentLength];
                Marshal.Copy(ptr, data, 0, currentLength);
                bool isKeyframe = IsH264Keyframe(data) ||
                                  (resultSample.GetUInt32(SampleAttributeKeys.CleanPoint, out uint clean).Success && clean != 0);

                return new EncodedH264Frame(data, isKeyframe);
            }
            finally
            {
                contiguous.Unlock();
            }
        }
        finally
        {
            outputBuffer.Sample?.Dispose();
            if (!ReferenceEquals(outputBuffer.Sample, ownedSample))
            {
                ownedSample?.Dispose();
            }
        }
    }

    private bool WaitForEventLocked(MediaEventTypes targetType, int timeoutMs)
    {
        if (_eventGen is null)
        {
            return false;
        }

        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (timeoutMs * System.Diagnostics.Stopwatch.Frequency / 1000);
        while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
        {
            using IMFMediaEvent ev = _eventGen.GetEvent(0);
            if (ev.EventType == targetType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsH264Keyframe(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i < annexB.Length - 4; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalOffset = -1;
                if (annexB[i + 2] == 1)
                {
                    nalOffset = i + 3;
                }
                else if (annexB[i + 2] == 0 && annexB[i + 3] == 1 && i + 4 < annexB.Length)
                {
                    nalOffset = i + 4;
                }

                if (nalOffset > 0 && nalOffset < annexB.Length)
                {
                    int nalType = annexB[nalOffset] & 0x1F;
                    if (nalType is 5 or 7) // IDR slice or SPS
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static void SetCodecVariantBool(ICodecAPI api, Guid key, bool value)
    {
        nint pVar = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.GetNativeVariantForObject(value, pVar);
            _ = api.SetValue(in key, pVar);
        }
        finally
        {
            VariantClear(pVar);
            Marshal.FreeHGlobal(pVar);
        }
    }

    private static void SetCodecVariantUInt32(ICodecAPI api, Guid key, uint value)
    {
        nint pVar = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.GetNativeVariantForObject(value, pVar);
            _ = api.SetValue(in key, pVar);
        }
        finally
        {
            VariantClear(pVar);
            Marshal.FreeHGlobal(pVar);
        }
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecAPI
    {
        [PreserveSig] int IsSupported(in Guid api);
        [PreserveSig] int IsModifiable(in Guid api);
        [PreserveSig] int GetParameterRange(in Guid api, nint valueMin, nint valueMax, nint steppingDelta);
        [PreserveSig] int GetParameterValues(in Guid api, out nint values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue(in Guid api, nint value);
        [PreserveSig] int GetValue(in Guid api, nint value);
        [PreserveSig] int SetValue(in Guid api, nint value);
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(nint pvarg);

    private void CleanupLocked()
    {
        if (_mft is not null)
        {
            try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0); } catch { /* ignore */ }
            try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0); } catch { /* ignore */ }
        }

        _eventGen?.Dispose();
        _mft?.Dispose();
        _dxgiManager?.Dispose();

        _eventGen = null;
        _mft = null;
        _dxgiManager = null;

        if (_mfStarted)
        {
            try { MFShutdown(); } catch { /* ignore */ }
            _mfStarted = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            CleanupLocked();
        }
    }
}
