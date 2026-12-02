using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ScamStylus.Core.Math;
using ScamStylus.Core.Models;
using ScamStylus.Core.Network;
using ScamStylus.Core.Protocol;
using Vortice.Direct3D11;

namespace ScamStylus.Host.Windows.Capture;

/// <summary>
/// Manages DXGI capture (with GPU scaling to tablet resolution) + MediaFoundation H.264 encoding,
/// skips unchanged idle frames to save Wi-Fi airtime, and uses bounded low-latency TCP streaming.
/// </summary>
public sealed class VideoStreamServer : IAsyncDisposable
{
    private readonly ILogger<VideoStreamServer> _logger;
    private readonly DxgiScreenCapturer _capturer;
    private readonly MfH264Encoder _encoder;
    private readonly object _configSync = new();

    private TcpListener? _listener;
    private TcpClient? _activeClient;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _captureTask;
    private Task? _sendTask;

    private Channel<(VideoFrameHeader Header, byte[] Payload)>? _frameChannel;

    private MonitorInfo _activeMonitor = new() { Width = 1920, Height = 1080, DeviceName = @"\\.\DISPLAY1" };
    private HostSettings _settings = new();
    private int _clientWidth;
    private int _clientHeight;
    private bool _reinitRequired = true;
    private uint _frameSeq;
    private ID3D11Device? _encoderDevice;

    public int StreamWidth => _capturer.Width > 0 ? _capturer.Width : _activeMonitor.Width;
    public int StreamHeight => _capturer.Height > 0 ? _capturer.Height : _activeMonitor.Height;
    public double CurrentFps { get; private set; }
    public double CurrentBitrateMbps { get; private set; }
    public string ActiveEncoderBackend => _encoder.BackendName;
    public string? LastError => _capturer.LastError ?? _encoder.LastError;

    public VideoStreamServer(
        ILogger<VideoStreamServer> logger,
        DxgiScreenCapturer capturer,
        MfH264Encoder encoder)
    {
        _logger = logger;
        _capturer = capturer;
        _encoder = encoder;
    }

    public void Start(int videoPort = ProtocolConstants.VideoPort)
    {
        Stop();
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, videoPort);
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _logger.LogInformation("ScamStylus VideoStreamServer listening on port {Port}.", videoPort);
    }

    public void SetClientDisplaySize(int width, int height)
    {
        lock (_configSync)
        {
            if (_clientWidth != width || _clientHeight != height)
            {
                _clientWidth = width;
                _clientHeight = height;
                _reinitRequired = true;
            }
        }
    }

    public void UpdateConfiguration(MonitorInfo monitor, HostSettings settings)
    {
        lock (_configSync)
        {
            bool pipelineChanged =
                _activeMonitor.DeviceName != monitor.DeviceName ||
                _activeMonitor.Width != monitor.Width ||
                _activeMonitor.Height != monitor.Height ||
                _settings.TargetFps != settings.TargetFps ||
                _settings.BitrateMbps != settings.BitrateMbps ||
                _settings.ScaleToTabletResolution != settings.ScaleToTabletResolution ||
                (_settings.Mode == DisplayStreamMode.BlackScreenInputOnly && settings.Mode == DisplayStreamMode.MirrorDisplay);

            _activeMonitor = monitor;
            _settings = settings;

            if (pipelineChanged)
            {
                _reinitRequired = true;
            }
        }
    }

    public void RequestKeyframe()
    {
        _encoder.RequestKeyframe();
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _activeClient?.Close();
        }
        catch
        {
            // Ignore shutdown errors
        }
        finally
        {
            _listener = null;
            _activeClient = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                SocketTuningHelper.ConfigureLowLatencyVideoTcp(client.Client, bufferBytes: 65536);
                client.SendTimeout = 2000;
                _logger.LogInformation("Video client connected from {Remote}.", client.Client.RemoteEndPoint);

                await ReplaceActiveClientAsync(client, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Video accept loop error.");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReplaceActiveClientAsync(TcpClient newClient, CancellationToken ct)
    {
        try
        {
            _activeClient?.Close();
            _frameChannel?.Writer.TryComplete();
            if (_captureTask is not null) { try { await _captureTask.ConfigureAwait(false); } catch { /* ignore */ } }
            if (_sendTask is not null) { try { await _sendTask.ConfigureAwait(false); } catch { /* ignore */ } }
        }
        catch
        {
            // Ignore old client cleanup
        }

        _activeClient = newClient;
        _frameChannel = Channel.CreateBounded<(VideoFrameHeader, byte[])>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });

        lock (_configSync)
        {
            _reinitRequired = true;
        }

        _sendTask = Task.Run(() => SendLoopAsync(newClient, _frameChannel.Reader, ct), ct);
        _captureTask = Task.Run(() => CaptureEncodeLoopAsync(_frameChannel.Writer, ct), ct);
    }

    private async Task SendLoopAsync(
        TcpClient client,
        ChannelReader<(VideoFrameHeader Header, byte[] Payload)> reader,
        CancellationToken ct)
    {
        try
        {
            NetworkStream stream = client.GetStream();
            await foreach ((VideoFrameHeader header, byte[] payload) in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(_activeClient, client) || !client.Connected)
                {
                    break;
                }

                await VideoStreamFraming.WriteFrameAsync(stream, header, payload, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Video send loop closed.");
        }
        finally
        {
            CurrentFps = 0;
            CurrentBitrateMbps = 0;
        }
    }

    private async Task CaptureEncodeLoopAsync(
        ChannelWriter<(VideoFrameHeader Header, byte[] Payload)> writer,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long statsWindowStartMs = sw.ElapsedMilliseconds;
        long lastEncodedFrameMs = 0;
        bool sentFirstFrame = false;
        int framesInWindow = 0;
        long bytesInWindow = 0;
        bool sentPausedMarker = false;

        try
        {
            while (!ct.IsCancellationRequested && _activeClient is { Connected: true })
            {
                MonitorInfo monitor;
                HostSettings settings;
                int clientW;
                int clientH;
                bool needsReinit;

                lock (_configSync)
                {
                    monitor = _activeMonitor;
                    settings = _settings;
                    clientW = _clientWidth;
                    clientH = _clientHeight;
                    needsReinit = _reinitRequired;
                    _reinitRequired = false;
                }

                if (settings.Mode == DisplayStreamMode.BlackScreenInputOnly)
                {
                    if (!sentPausedMarker)
                    {
                        _encoder.Dispose();
                        _capturer.Dispose();
                        _encoderDevice = null;
                        sentFirstFrame = false;
                        writer.TryWrite((new VideoFrameHeader
                        {
                            FrameType = VideoFrameType.StreamPaused,
                            Rotation = settings.Rotation,
                            Width = (ushort)monitor.Width,
                            Height = (ushort)monitor.Height,
                            FrameSequence = Interlocked.Increment(ref _frameSeq)
                        }, Array.Empty<byte>()));
                        sentPausedMarker = true;
                        CurrentFps = 0;
                        CurrentBitrateMbps = 0;
                    }

                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                sentPausedMarker = false;

                if (needsReinit || !_encoder.IsInitialized || !ReferenceEquals(_encoderDevice, _capturer.Device))
                {
                    (int streamW, int streamH) = StylusCoordinateMapper.ComputeScaledStreamSize(
                        monitor.Width, monitor.Height, clientW, clientH, settings.ScaleToTabletResolution);

                    if (!_capturer.Initialize(monitor.DeviceName, streamW, streamH) ||
                        !_encoder.Initialize(_capturer.Device, _capturer.Width, _capturer.Height, settings.TargetFps, settings.BitrateMbps))
                    {
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        continue;
                    }
                    _encoderDevice = _capturer.Device;
                    _encoder.RequestKeyframe();
                    lastEncodedFrameMs = 0;
                    sentFirstFrame = false;
                }

                long frameStartMs = sw.ElapsedMilliseconds;
                int targetIntervalMs = Math.Max(8, 1000 / Math.Clamp(settings.TargetFps, 15, 120));

                if (_capturer.TryCaptureNv12Frame(targetIntervalMs, out ID3D11Texture2D? nv12Tex, out bool isNewFrame))
                {
                    // Always encode first frame immediately even on an idle desktop; thereafter skip static frames up to 750ms
                    bool shouldEncode = !sentFirstFrame || isNewFrame || (frameStartMs - lastEncodedFrameMs >= 750);
                    if (shouldEncode)
                    {
                        EncodedH264Frame? encoded = _encoder.EncodeFrame(nv12Tex, () => _capturer.CopyNv12ToCpuBuffer());
                        if (encoded is { AnnexBData.Length: > 0 } frame)
                        {
                            var header = new VideoFrameHeader
                            {
                                FrameType = frame.IsKeyframe ? VideoFrameType.Keyframe : VideoFrameType.DeltaFrame,
                                Rotation = settings.Rotation,
                                Width = (ushort)_capturer.Width,
                                Height = (ushort)_capturer.Height,
                                FrameSequence = Interlocked.Increment(ref _frameSeq)
                            };

                            writer.TryWrite((header, frame.AnnexBData));
                            lastEncodedFrameMs = frameStartMs;
                            sentFirstFrame = true;
                            framesInWindow++;
                            bytesInWindow += frame.AnnexBData.Length;
                        }
                    }
                }

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - statsWindowStartMs >= 1000)
                {
                    double elapsedSec = (nowMs - statsWindowStartMs) / 1000.0;
                    CurrentFps = framesInWindow / elapsedSec;
                    CurrentBitrateMbps = (bytesInWindow * 8.0 / 1_000_000.0) / elapsedSec;
                    framesInWindow = 0;
                    bytesInWindow = 0;
                    statsWindowStartMs = nowMs;
                }

                int spentMs = (int)(sw.ElapsedMilliseconds - frameStartMs);
                int remainingMs = targetIntervalMs - spentMs;
                if (remainingMs > 1)
                {
                    await Task.Delay(remainingMs, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Capture/Encode loop exited with error.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        _encoder.Dispose();
        _capturer.Dispose();
        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { /* ignore */ }
        }
    }
}
