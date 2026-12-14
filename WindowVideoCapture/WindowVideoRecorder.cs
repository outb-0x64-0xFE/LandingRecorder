using System.IO;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading.Channels;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.MediaFoundation;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using D3DDevice = SharpDX.Direct3D11.Device;
using WinRT;

namespace LandingRecorder;

public sealed class WindowVideoRecorder : IDisposable
{
    private const int FramePoolBufferCount = 2;
    private const int RingBufferSlotCount = 4;
    private const double KeyFrameIntervalSeconds = 2;

    // MFVideoFormat_H264 - not exposed as a named field by SharpDX.MediaFoundation.VideoFormatGuids
    // in this version (only the wrong "H264Es" elementary-stream variant exists there).
    private static readonly Guid MFVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");

    // Encoder settings not exposed by SharpDX (GUIDs from mfapi.h / codecapi.h).
    private static readonly Guid Mpeg2ProfileKey = new("ad76a80b-2d5c-4e0b-b375-64e520137036"); // MF_MT_MPEG2_PROFILE
    private const int H264ProfileHigh = 100; // eAVEncH264VProfile_High
    private static readonly Guid CodecApiRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private const int RateControlPeakConstrainedVbr = 1; // eAVEncCommonRateControlMode_PeakConstrainedVBR
    private static readonly Guid CodecApiMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CodecApiMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private static readonly Guid CodecApiGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CodecApiForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid MftFriendlyNameKey = new("314ffbae-5b41-4c95-9c19-4e7d586face3"); // MFT_FRIENDLY_NAME_Attribute

    private readonly IntPtr _windowHandle;
    private readonly int _targetProcessId;
    private readonly object _captureLock = new();
    private D3DDevice? _d3dDevice;
    private IDirect3DDevice? _winrtDevice;
    private DXGIDeviceManager? _dxgiDeviceManager;
    private Texture2D[]? _ringTextures;
    private Channel<int>? _freeSlotChannel;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private SinkWriter? _sinkWriter;
    private int _sinkStreamIndex;
    private int _sinkStreamIndexAudio;
    // The sink writer's video encoder (an owned IMFTransform reference), for its settings and forced keyframes.
    private IntPtr _videoEncoder;
    private bool _usingCompactSettings;
    private int _gopFrames;
    // Set once the compact settings failed on this window's encoder (rejected at setup, or no frame encoded with
    // them), so later recordings go straight to CBR. Survives Stop(): the same instance records many landings.
    private volatile bool _compactSettingsFailed;
    private bool _audioEnabled;
    private double _framesPerSecond;
    private Channel<PendingFrame>? _frameChannel;
    private Task? _encoderTask;
    private ProcessLoopbackAudioCapture? _audioCapture;
    private Task? _audioEncoderTask;
    private long _frameArrivedCount;
    private long _writtenFrameCount;
    private long _noFreeSlotDropCount;
    private long _channelFullDropCount;
    private long _encodedFrameCount;
    private long _encodeErrorCount;
    private long _forcedKeyFrameCount;
    private long _frameArrivedStartTimestamp;
    // Volatile: read by the WGC FrameArrived callback on its own thread, like _hasFirstFrame.
    private volatile bool _isRecording;
    private bool _disposed;
    private volatile bool _hasFirstFrame;
    private long _firstFrameTimestampTicks;
    private long _lastWrittenFrameTimestampTicks;

    private readonly record struct PendingFrame(int SlotIndex, long SampleTime100ns, long Duration100ns);

    public WindowVideoRecorder(IntPtr windowHandle, int targetProcessId)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid window handle is required.", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
        _targetProcessId = targetProcessId;
    }

    public bool IsRecording => _isRecording;

    /// <summary>The window this recorder captures (fixed for the instance's lifetime).</summary>
    public IntPtr WindowHandle => _windowHandle;

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>
    /// Capture time of the last recording's first frame (the video's t=0) as a <see cref="Stopwatch"/> timestamp,
    /// so callers can line other data up with the video; null if no frame was captured. Set by <see cref="Stop"/>.
    /// </summary>
    public long? FirstFrameTimestamp { get; private set; }

    public void Start(string outputPath, double framesPerSecond = 60)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_isRecording)
        {
            throw new InvalidOperationException("Recording is already in progress.");
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("An output path is required.", nameof(outputPath));
        }

        if (framesPerSecond <= 0 || double.IsNaN(framesPerSecond) || double.IsInfinity(framesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond), "Frames per second must be positive.");
        }

        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported on this system.");
        }

        // Reset all per-recording timing state BEFORE anything that can produce samples. The audio
        // capture below starts delivering chunks long before Start() returns, and the audio encoder task
        // reads _hasFirstFrame/_firstFrameTimestampTicks; if they still held the previous recording's
        // values, the first chunks of every 2nd+ recording on the same instance were stamped against the
        // old zero-point (non-monotonic, far-future audio timestamps).
        ResetPerRecordingState();

        try
        {
            StartCore(outputPath, framesPerSecond);
        }
        catch
        {
            // Release whatever was created before the failure (device, ring textures, frame pool, audio
            // capture, sink writer) so repeated failed attempts don't leak GPU resources, and so the
            // instance is never left flagged as recording.
            Stop();
            throw;
        }
    }

    private void ResetPerRecordingState()
    {
        FirstFrameTimestamp = null;
        _hasFirstFrame = false;
        Interlocked.Exchange(ref _firstFrameTimestampTicks, 0);
        _lastWrittenFrameTimestampTicks = 0;
        Interlocked.Exchange(ref _frameArrivedCount, 0);
        Interlocked.Exchange(ref _writtenFrameCount, 0);
        Interlocked.Exchange(ref _noFreeSlotDropCount, 0);
        Interlocked.Exchange(ref _channelFullDropCount, 0);
        Interlocked.Exchange(ref _encodedFrameCount, 0);
        Interlocked.Exchange(ref _encodeErrorCount, 0);
        Interlocked.Exchange(ref _forcedKeyFrameCount, 0);
        Interlocked.Exchange(ref _frameArrivedStartTimestamp, Stopwatch.GetTimestamp());
    }

    private void StartCore(string outputPath, double framesPerSecond)
    {
        var captureItem = CreateCaptureItemForWindow(_windowHandle);
        var size = captureItem.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidOperationException("The window has no capturable client area.");
        }

        Width = size.Width;
        Height = size.Height;
        _framesPerSecond = framesPerSecond;

        _d3dDevice = new D3DDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport);

        // Required so Media Foundation's internal hardware-transform threads can safely share
        // this device with the capture callback's ImmediateContext use - without this, WriteSample
        // on a DXGI-backed sample hangs indefinitely (confirmed empirically, not merely conventional).
        using (var multithread = _d3dDevice.QueryInterface<Multithread>())
        {
            multithread.SetMultithreadProtected(new SharpDX.Mathematics.Interop.RawBool(true));
        }

        _winrtDevice = CreateDirect3DDevice(_d3dDevice);

        _ringTextures = new Texture2D[RingBufferSlotCount];
        for (var i = 0; i < RingBufferSlotCount; i++)
        {
            _ringTextures[i] = new Texture2D(_d3dDevice, new Texture2DDescription
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.None,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.None
            });
        }

        _freeSlotChannel = Channel.CreateBounded<int>(RingBufferSlotCount);
        for (var i = 0; i < RingBufferSlotCount; i++)
        {
            _freeSlotChannel.Writer.TryWrite(i);
        }

        _dxgiDeviceManager = new DXGIDeviceManager();
        _dxgiDeviceManager.ResetDevice(_d3dDevice);

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            FramePoolBufferCount,
            size);
        _framePool.FrameArrived += FramePool_FrameArrived;

        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            var audioCapture = new ProcessLoopbackAudioCapture();
            audioCapture.Start(_targetProcessId);
            _audioCapture = audioCapture;
            _audioEnabled = true;
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Process-specific audio capture unavailable, recording video only: {ex.Message}");
            _audioCapture?.Dispose();
            _audioCapture = null;
            _audioEnabled = false;
        }

        CreateSinkWriter(outputPath, framesPerSecond); // On failure, Start() cleans up.

        _frameChannel = Channel.CreateBounded<PendingFrame>(new BoundedChannelOptions(RingBufferSlotCount)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });
        _encoderTask = Task.Run(() => EncodeFramesAsync(_frameChannel.Reader));
        if (_audioEnabled)
        {
            _audioEncoderTask = Task.Run(() => EncodeAudioAsync(_audioCapture!.Reader));
        }
        _isRecording = true;
        _captureSession = _framePool.CreateCaptureSession(captureItem);
        _captureSession.StartCapture();
    }

    private static long Pack(int hi, int lo) => ((long)hi << 32) | (uint)lo;

    /// <summary>
    /// Creates the sink writer with the compact video settings (see <see cref="AddVideoStream"/>), or the plain CBR
    /// setup that always worked if this window's encoder rejects them (or failed with them before). Only the video
    /// encoder setup falls back: a bad path, the audio stream or BeginWriting failing are errors either way.
    /// </summary>
    private void CreateSinkWriter(string outputPath, double framesPerSecond)
    {
        _usingCompactSettings = !_compactSettingsFailed;
        _gopFrames = Math.Max(1, (int)Math.Round(framesPerSecond * KeyFrameIntervalSeconds));
        _sinkWriter = OpenSinkWriter(outputPath);
        try
        {
            AddVideoStream(framesPerSecond, _usingCompactSettings);
        }
        catch (Exception compactEx) when (_usingCompactSettings)
        {
            AppLogger.WriteLine($"Video encoder rejected the compact settings (VBR, High profile, GOP), falling back to CBR: {compactEx.Message}");
            _compactSettingsFailed = true;
            _usingCompactSettings = false;

            // A stream can't be removed from a sink writer, so the fallback needs a new one on the same file. Ours is
            // the only reference to the rejected one (no encoder reference is taken before its stream is set up), so
            // disposing it releases its encoder and file; deleting the file checks that.
            _sinkWriter.Dispose();
            _sinkWriter = null;
            try
            {
                File.Delete(outputPath);
            }
            catch (Exception ex)
            {
                AppLogger.WriteLine($"Rejected encoder's output file still in use, overwriting it: {ex.Message}");
            }

            _sinkWriter = OpenSinkWriter(outputPath);
            try
            {
                AddVideoStream(framesPerSecond, compact: false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"The video encoder rejected both the compact settings ({compactEx.Message}) and CBR ({ex.Message}).", ex);
            }
        }

        try
        {
            _sinkWriter.GetServiceForStream(_sinkStreamIndex, Guid.Empty, typeof(Transform).GUID, out _videoEncoder);
            LogEncoderSettings();
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Could not get the video encoder: {ex.Message}");
        }

        if (_audioEnabled)
        {
            var sampleRate = _audioCapture!.SampleRate;
            var channels = _audioCapture.Channels;

            using var audioOutputType = new MediaType();
            audioOutputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            audioOutputType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
            audioOutputType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, sampleRate);
            audioOutputType.Set(MediaTypeAttributeKeys.AudioNumChannels, channels);
            audioOutputType.Set(MediaTypeAttributeKeys.AvgBitrate, 192_000);
            _sinkWriter.AddStream(audioOutputType, out _sinkStreamIndexAudio);

            using var audioInputType = new MediaType();
            audioInputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            audioInputType.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Pcm);
            audioInputType.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, sampleRate);
            audioInputType.Set(MediaTypeAttributeKeys.AudioNumChannels, channels);
            audioInputType.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16);
            audioInputType.Set(MediaTypeAttributeKeys.AudioBlockAlignment, channels * 2);
            audioInputType.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, sampleRate * channels * 2);
            _sinkWriter.SetInputMediaType(_sinkStreamIndexAudio, audioInputType, null);
        }

        _sinkWriter.BeginWriting();
    }

    private SinkWriter OpenSinkWriter(string outputPath)
    {
        // The sink writer keeps its own references to the attributes and media types, so ours are released here.
        using var attributes = new MediaAttributes(3);
        attributes.Set(SinkWriterAttributeKeys.D3DManager, _dxgiDeviceManager);
        attributes.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, 1);
        attributes.Set(SinkWriterAttributeKeys.DisableThrottling, 1);
        return MediaFactory.CreateSinkWriterFromURL(outputPath, null, attributes);
    }

    /// <summary>
    /// Adds the H.264 stream. <paramref name="compact"/> asks the encoder for peak-constrained VBR at ~0.05 bits
    /// per pixel per frame (6.2 Mbps average at 1080p60, peaks up to 2x), High profile and a GOP of 2 s worth of
    /// frames at the nominal rate (WGC delivers frames only when the window changes, so the encoder task also forces
    /// a keyframe once 2 s of video pass without one): about half the size of the old CBR at 0.10 bpp with no
    /// visible loss. Encoders otherwise default to Baseline profile and CBR. Without it, that old CBR setup.
    /// The encoder input type must stay minimal (as below): a type with extra attributes (e.g. a decoder's output
    /// type) made the sink writer insert a converter that forced a constant frame rate, moving frames off their
    /// capture timestamps and so out of sync with the data.
    /// </summary>
    private void AddVideoStream(double framesPerSecond, bool compact)
    {
        var bitrate = compact
            ? (int)Math.Clamp(Width * Height * framesPerSecond * 0.05, 2_000_000, 25_000_000)
            : (int)Math.Clamp(Width * Height * framesPerSecond * 0.10, 4_000_000, 50_000_000);

        using var outputType = new MediaType();
        outputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outputType.Set(MediaTypeAttributeKeys.Subtype, MFVideoFormatH264);
        outputType.Set(MediaTypeAttributeKeys.AvgBitrate, bitrate);
        outputType.Set(MediaTypeAttributeKeys.InterlaceMode, (int)VideoInterlaceMode.Progressive);
        outputType.Set(MediaTypeAttributeKeys.FrameSize, Pack(Width, Height));
        outputType.Set(MediaTypeAttributeKeys.FrameRate, Pack((int)framesPerSecond, 1));
        outputType.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1));
        if (compact)
        {
            outputType.Set(Mpeg2ProfileKey, H264ProfileHigh);
        }
        _sinkWriter!.AddStream(outputType, out _sinkStreamIndex);

        using var inputType = new MediaType();
        inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inputType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Argb32);
        inputType.Set(MediaTypeAttributeKeys.InterlaceMode, (int)VideoInterlaceMode.Progressive);
        inputType.Set(MediaTypeAttributeKeys.FrameSize, Pack(Width, Height));
        inputType.Set(MediaTypeAttributeKeys.FrameRate, Pack((int)framesPerSecond, 1));

        // The sink writer hands these to the encoder via ICodecAPI.
        using var encoderParameters = compact ? new MediaAttributes(4) : null;
        if (encoderParameters is not null)
        {
            encoderParameters.Set(CodecApiRateControlMode, RateControlPeakConstrainedVbr);
            encoderParameters.Set(CodecApiMeanBitRate, bitrate);
            encoderParameters.Set(CodecApiMaxBitRate, bitrate * 2);
            encoderParameters.Set(CodecApiGopSize, _gopFrames);
        }
        _sinkWriter.SetInputMediaType(_sinkStreamIndex, inputType, encoderParameters);
    }

    /// <summary>
    /// Logs the video encoder and the settings it actually applied: an encoder may accept settings it ignores,
    /// so this is the only way to tell from app.log what a recording got. Never throws.
    /// </summary>
    private void LogEncoderSettings()
    {
        try
        {
            // The wrapper releases the reference it's given, so it gets its own; _videoEncoder stays owned by Stop().
            Marshal.AddRef(_videoEncoder);
            using var transform = new Transform(_videoEncoder);

            var name = "unknown encoder";
            try
            {
                using var transformAttributes = transform.Attributes;
                name = transformAttributes.Get<string>(MftFriendlyNameKey);
            }
            catch { }

            var profile = "?";
            try
            {
                transform.GetOutputCurrentType(0, out var outputType);
                using (outputType)
                {
                    profile = outputType.Get<int>(Mpeg2ProfileKey).ToString();
                }
            }
            catch { }

            var encoder = Marshal.GetUniqueObjectForIUnknown(_videoEncoder);
            try
            {
                var codecApi = encoder as ICodecAPI;
                string Read(Guid api) => codecApi is not null && codecApi.GetValue(ref api, out var value) == 0 ? $"{value}" : "?";
                AppLogger.WriteLine(
                    $"Video encoder: {name}, {Width}x{Height}, profile {profile}, rate control {Read(CodecApiRateControlMode)}, " +
                    $"mean {Read(CodecApiMeanBitRate)} bps, max {Read(CodecApiMaxBitRate)} bps, GOP {Read(CodecApiGopSize)}" +
                    (codecApi is null ? " (no ICodecAPI)." : "."));
            }
            finally
            {
                Marshal.ReleaseComObject(encoder);
            }
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Could not query video encoder settings: {ex.Message}");
        }
    }

    private async Task EncodeAudioAsync(ChannelReader<AudioChunk> reader)
    {
        // Audio and video capture start independently, so whichever one's first sample
        // arrives first doesn't yet know the recording's zero-point (set from the first
        // video frame). Audio chunks that arrive before that point are held here and
        // flushed once _hasFirstFrame goes true; WriteAudioChunk then drops/trims whatever lies before it.
        // Bounded, so a window that never delivers a frame (e.g. minimized) can't grow it forever.
        const int MaxPendingChunks = 1000;
        var pending = new Queue<AudioChunk>();

        await foreach (var chunk in reader.ReadAllAsync())
        {
            if (!_hasFirstFrame)
            {
                if (pending.Count >= MaxPendingChunks)
                {
                    pending.Dequeue();
                }
                pending.Enqueue(chunk);
                continue;
            }

            while (pending.TryDequeue(out var queued))
            {
                WriteAudioChunk(queued);
            }

            WriteAudioChunk(chunk);
        }
    }

    /// <summary>
    /// Cuts the part of <paramref name="chunk"/> that was captured before the video's first frame; null if all of it
    /// was. Stamping that audio at t=0 instead would overlap the following chunks, and since the AAC encoder lays
    /// samples out back to back, it would shift the whole audio track late by that pre-roll.
    /// </summary>
    private AudioChunk? TrimToVideoStart(AudioChunk chunk, long firstFrameTicks)
    {
        var start = (long)chunk.QpcPosition100ns;
        if (start >= firstFrameTicks)
        {
            return chunk;
        }

        var sampleRate = _audioCapture!.SampleRate;
        var skipFrames = (int)Math.Ceiling((firstFrameTicks - start) * (double)sampleRate / TimeSpan.TicksPerSecond);
        if (skipFrames >= chunk.FrameCount)
        {
            return null;
        }

        var bytesPerFrame = chunk.Pcm16.Length / chunk.FrameCount;
        return new AudioChunk(
            chunk.Pcm16[(skipFrames * bytesPerFrame)..],
            chunk.FrameCount - skipFrames,
            (ulong)(start + skipFrames * TimeSpan.TicksPerSecond / sampleRate));
    }

    private void WriteAudioChunk(AudioChunk original)
    {
        try
        {
            if (_sinkWriter is null || original.FrameCount <= 0)
            {
                return;
            }

            var firstFrameTicks = Interlocked.Read(ref _firstFrameTimestampTicks);
            if (TrimToVideoStart(original, firstFrameTicks) is not { } chunk)
            {
                return;
            }

            var sampleTime100ns = Math.Max(0, (long)chunk.QpcPosition100ns - firstFrameTicks);
            var duration100ns = (long)chunk.FrameCount * 10_000_000 / _audioCapture!.SampleRate;

            using var mediaBuffer = MediaFactory.CreateMemoryBuffer(chunk.Pcm16.Length);
            var bufferPointer = mediaBuffer.Lock(out _, out _);
            try
            {
                Marshal.Copy(chunk.Pcm16, 0, bufferPointer, chunk.Pcm16.Length);
            }
            finally
            {
                mediaBuffer.Unlock();
            }
            mediaBuffer.CurrentLength = chunk.Pcm16.Length;

            using var sample = MediaFactory.CreateSample();
            sample.AddBuffer(mediaBuffer);
            sample.SampleTime = sampleTime100ns;
            sample.SampleDuration = duration100ns;
            _sinkWriter.WriteSample(_sinkStreamIndexAudio, sample);
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Error encoding audio chunk: {ex.Message}");
        }
    }

    private void FramePool_FrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_isRecording || _frameChannel is null)
        {
            return;
        }

        lock (_captureLock)
        {
            while (true)
            {
                using var frame = sender.TryGetNextFrame();
                if (frame is null)
                {
                    break;
                }

                Interlocked.Increment(ref _frameArrivedCount);

                if (frame.Surface is null)
                {
                    continue;
                }

                // Stamp samples from the frame's own capture timestamp rather than a sequential
                // frame count at a fixed nominal rate - otherwise dropped frames (no free ring
                // slot, or a full encoder channel) silently compress the video's timeline instead
                // of leaving a correctly-timed gap, making the exported MP4 shorter than the real
                // wall-clock recording duration whenever capture can't sustain the requested fps.
                var frameTicks = frame.SystemRelativeTime.Ticks;
                if (!_hasFirstFrame)
                {
                    // Publish the zero-point before the flag, so the audio encoder never sees the flag set
                    // with a stale zero-point.
                    Interlocked.Exchange(ref _firstFrameTimestampTicks, frameTicks);
                    _lastWrittenFrameTimestampTicks = frameTicks;
                    _hasFirstFrame = true;
                }

                if (!_freeSlotChannel!.Reader.TryRead(out var slotIndex))
                {
                    Interlocked.Increment(ref _noFreeSlotDropCount);
                    continue;
                }

                try
                {
                    CopyFrameToRingSlot(frame.Surface, slotIndex);

                    var sampleTime100ns = frameTicks - _firstFrameTimestampTicks;
                    var duration100ns = frameTicks - _lastWrittenFrameTimestampTicks;
                    if (duration100ns <= 0)
                    {
                        duration100ns = (long)(10_000_000 / _framesPerSecond);
                    }

                    var pending = new PendingFrame(slotIndex, sampleTime100ns, duration100ns);
                    if (_frameChannel.Writer.TryWrite(pending))
                    {
                        Interlocked.Increment(ref _writtenFrameCount);
                        _lastWrittenFrameTimestampTicks = frameTicks;
                    }
                    else
                    {
                        Interlocked.Increment(ref _channelFullDropCount);
                        _freeSlotChannel.Writer.TryWrite(slotIndex);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.WriteLine($"Error processing frame: {ex.Message}");
                    _freeSlotChannel.Writer.TryWrite(slotIndex);
                }
            }
        }
    }

    private void CopyFrameToRingSlot(IDirect3DSurface surface, int slotIndex)
    {
        using var texture = GetTexture2DForSurface(surface);
        _d3dDevice!.ImmediateContext.CopyResource(texture, _ringTextures![slotIndex]);
    }

    private static Texture2D GetTexture2DForSurface(IDirect3DSurface surface)
    {
        // CsWinRT projection objects (the Windows SDK projection that comes with the
        // net8.0-windows10.0.19041.0 TFM) are plain managed wrappers around a private
        // WinRT.IObjectReference, not classic COM RCWs, so Marshal.GetIUnknownForObject can't
        // reach their real native pointer (it just mints a fresh CCW around the managed wrapper).
        // WinRT.MarshalInterface<T>.FromManaged is CsWinRT's own (AddRef'd) route to the genuine native pointer; from there,
        // QueryInterface + GetObjectForIUnknown is the same working technique already used
        // by CreateCaptureItemForWindow below.
        var surfacePointer = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var accessIid = typeof(IDirect3DDxgiInterfaceAccess).GUID;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePointer, ref accessIid, out var accessPointer));
            try
            {
                var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPointer);
                var textureIid = typeof(Texture2D).GUID;
                var texturePointer = access.GetInterface(ref textureIid);
                return new Texture2D(texturePointer);
            }
            finally
            {
                Marshal.Release(accessPointer);
            }
        }
        finally
        {
            Marshal.Release(surfacePointer);
        }
    }

    private async Task EncodeFramesAsync(ChannelReader<PendingFrame> reader)
    {
        var keyFrameApi = _usingCompactSettings ? CreateKeyFrameApi() : null;
        var framesSinceKeyFrame = int.MaxValue;
        long lastKeyFrameTime = 0;
        try
        {
            await foreach (var pending in reader.ReadAllAsync())
            {
                EncodeFrame(pending, keyFrameApi, ref framesSinceKeyFrame, ref lastKeyFrameTime);
            }
        }
        finally
        {
            if (keyFrameApi is not null)
            {
                Marshal.ReleaseComObject(keyFrameApi);
            }
        }
    }

    /// <summary>
    /// The GOP is a frame count, but WGC delivers frames only when the window changes, so at a lower frame rate
    /// (or a paused sim) keyframes would drift further apart in time and scrub seeks would decode longer. This lets
    /// the encoder task force one when <see cref="KeyFrameIntervalSeconds"/> of video pass without one. Created on
    /// the encoder task's own thread, so its calls aren't marshaled to the UI thread's STA. Null if unsupported.
    /// </summary>
    private ICodecAPI? CreateKeyFrameApi()
    {
        if (_videoEncoder == IntPtr.Zero)
        {
            return null;
        }

        object? encoder = null;
        try
        {
            encoder = Marshal.GetUniqueObjectForIUnknown(_videoEncoder);
            var api = CodecApiForceKeyFrame;
            if (encoder is ICodecAPI codecApi && codecApi.IsSupported(ref api) == 0)
            {
                return codecApi;
            }
            Marshal.ReleaseComObject(encoder);
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Could not query keyframe forcing: {ex.Message}");
            if (encoder is not null)
            {
                Marshal.ReleaseComObject(encoder);
            }
            return null;
        }

        AppLogger.WriteLine("Video encoder can't force keyframes; at low frame rates they're further than 2 s apart.");
        return null;
    }

    private void EncodeFrame(PendingFrame pending, ICodecAPI? keyFrameApi, ref int framesSinceKeyFrame, ref long lastKeyFrameTime)
    {
        try
        {
            if (_sinkWriter is null)
            {
                return;
            }

            // The encoder makes its own keyframe every _gopFrames frames (also the first); otherwise force one once
            // the interval has passed in video time. A forced keyframe starts a new GOP.
            var keyFrame = framesSinceKeyFrame >= _gopFrames;
            if (!keyFrame && keyFrameApi is not null
                && pending.SampleTime100ns - lastKeyFrameTime >= (long)(KeyFrameIntervalSeconds * TimeSpan.TicksPerSecond))
            {
                var api = CodecApiForceKeyFrame;
                object value = 1u;
                keyFrame = keyFrameApi.SetValue(ref api, ref value) == 0;
                if (keyFrame)
                {
                    Interlocked.Increment(ref _forcedKeyFrameCount);
                }
            }
            if (keyFrame)
            {
                framesSinceKeyFrame = 0;
                lastKeyFrameTime = pending.SampleTime100ns;
            }
            framesSinceKeyFrame++;

            MediaFactory.CreateDXGISurfaceBuffer(
                typeof(Texture2D).GUID,
                _ringTextures![pending.SlotIndex],
                0,
                new SharpDX.Mathematics.Interop.RawBool(false),
                out var mediaBuffer);

            // CreateDXGISurfaceBuffer leaves CurrentLength at 0 even though MaxLength correctly
            // reflects the surface size - confirmed empirically that WriteSample rejects the
            // sample with E_INVALIDARG unless CurrentLength is set explicitly, same as a plain
            // CPU memory buffer.
            mediaBuffer.CurrentLength = mediaBuffer.MaxLength;

            using (mediaBuffer)
            using (var sample = MediaFactory.CreateSample())
            {
                sample.AddBuffer(mediaBuffer);
                sample.SampleTime = pending.SampleTime100ns;
                sample.SampleDuration = pending.Duration100ns;
                _sinkWriter.WriteSample(_sinkStreamIndex, sample);
            }
            Interlocked.Increment(ref _encodedFrameCount);
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Error encoding frame: {ex.Message}");
            Interlocked.Increment(ref _encodeErrorCount);

            // An encoder can accept the compact settings at setup and still fail on frames; this recording's video
            // is lost then, but later ones fall back to CBR.
            if (_usingCompactSettings && !_compactSettingsFailed && Interlocked.Read(ref _encodedFrameCount) == 0)
            {
                _compactSettingsFailed = true;
                AppLogger.WriteLine("No frame encoded with the compact video settings; later recordings will use CBR.");
            }
        }
        finally
        {
            _freeSlotChannel!.Writer.TryWrite(pending.SlotIndex);
        }
    }

    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        _isRecording = false;
        _captureSession?.Dispose();
        _captureSession = null;
        if (_framePool is not null)
        {
            _framePool.FrameArrived -= FramePool_FrameArrived;
        }
        _framePool?.Dispose();
        _framePool = null;

        // Wait for any in-flight FrameArrived callback to finish before tearing down shared GPU resources.
        lock (_captureLock)
        {
        }

        var startTimestamp = Interlocked.Read(ref _frameArrivedStartTimestamp);
        var elapsed = startTimestamp == 0
            ? TimeSpan.Zero
            : Stopwatch.GetElapsedTime(startTimestamp);
        var arrivedCount = Interlocked.Read(ref _frameArrivedCount);
        var writtenCount = Interlocked.Read(ref _writtenFrameCount);
        var noSlotCount = Interlocked.Read(ref _noFreeSlotDropCount);
        var fullCount = Interlocked.Read(ref _channelFullDropCount);
        var arrivedPerSecond = elapsed.TotalSeconds > 0
            ? arrivedCount / elapsed.TotalSeconds
            : 0;
        AppLogger.WriteLine(
            $"FrameArrived callbacks: {arrivedCount} over {elapsed.TotalSeconds:F2} s ({arrivedPerSecond:F2} callbacks/s), " +
            $"{writtenCount} written, {noSlotCount} dropped (no free ring slot), {fullCount} dropped (channel full).");

        _frameChannel?.Writer.TryComplete();

        // Logged whenever frames were encoded, also without the encoder pointer (that's when it helps most).
        if (_encoderTask is not null)
        {
            _encoderTask.GetAwaiter().GetResult();
            AppLogger.WriteLine(
                $"Video encoder: {Interlocked.Read(ref _encodedFrameCount)} frames encoded, {Interlocked.Read(ref _encodeErrorCount)} failed, " +
                $"{Interlocked.Read(ref _forcedKeyFrameCount)} keyframes forced.");
        }
        _encoderTask = null;
        _frameChannel = null;
        if (_videoEncoder != IntPtr.Zero)
        {
            Marshal.Release(_videoEncoder);
            _videoEncoder = IntPtr.Zero;
        }

        _audioCapture?.Stop();
        _audioEncoderTask?.GetAwaiter().GetResult();
        _audioEncoderTask = null;
        _audioCapture?.Dispose();
        _audioCapture = null;
        _audioEnabled = false;

        try
        {
            _sinkWriter?.Finalize();
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Error finalizing video: {ex.Message}");
        }
        finally
        {
            _sinkWriter?.Dispose();
            _sinkWriter = null;
        }

        _freeSlotChannel = null;
        if (_ringTextures is not null)
        {
            foreach (var texture in _ringTextures)
            {
                texture.Dispose();
            }
            _ringTextures = null;
        }
        _dxgiDeviceManager?.Dispose();
        _dxgiDeviceManager = null;
        _winrtDevice = null;
        _d3dDevice?.Dispose();
        _d3dDevice = null;

        // SystemRelativeTime is the QPC clock in 100ns units; Stopwatch uses QPC in its own frequency.
        FirstFrameTimestamp = _hasFirstFrame
            ? Stopwatch.Frequency == TimeSpan.TicksPerSecond
                ? _firstFrameTimestampTicks
                : (long)(_firstFrameTimestampTicks / (double)TimeSpan.TicksPerSecond * Stopwatch.Frequency)
            : null;
        _hasFirstFrame = false;
        Interlocked.Exchange(ref _firstFrameTimestampTicks, 0);
        _lastWrittenFrameTimestampTicks = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
    }

    private static GraphicsCaptureItem CreateCaptureItemForWindow(IntPtr windowHandle)
    {
        var interopId = GraphicsCaptureItemInteropGuid;
        var runtimeClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var createStringResult = WindowsCreateString(
            runtimeClassName,
            runtimeClassName.Length,
            out var runtimeClassId);
        Marshal.ThrowExceptionForHR(createStringResult);

        try
        {
            var result = RoGetActivationFactory(runtimeClassId, ref interopId, out var factoryPointer);
            Marshal.ThrowExceptionForHR(result);

            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPointer);
                var itemId = GraphicsCaptureItemGuid;
                var createResult = interop.CreateForWindow(windowHandle, ref itemId, out var itemPointer);
                Marshal.ThrowExceptionForHR(createResult);
                if (itemPointer == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Could not create a graphics capture item for the window.");
                }

                try
                {
                    return GraphicsCaptureItem.FromAbi(itemPointer);
                }
                finally
                {
                    Marshal.Release(itemPointer);
                }
            }
            finally
            {
                Marshal.Release(factoryPointer);
            }
        }
        finally
        {
            WindowsDeleteString(runtimeClassId);
        }
    }

    private static IDirect3DDevice CreateDirect3DDevice(D3DDevice d3dDevice)
    {
        using var dxgiDevice = d3dDevice.QueryInterface<SharpDX.DXGI.Device3>();
        var result = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var graphicsDevice);
        Marshal.ThrowExceptionForHR(unchecked((int)result));

        try
        {
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevice);
        }
        finally
        {
            // FromAbi takes its own reference; release the one CreateDirect3D11DeviceFromDXGIDevice returned.
            Marshal.Release(graphicsDevice);
        }
    }

    private static readonly Guid GraphicsCaptureItemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid GraphicsCaptureItemInteropGuid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(
        IntPtr runtimeClassId,
        ref Guid iid,
        out IntPtr factory);

    [DllImport("d3d11.dll", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern uint CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    // Only the methods up to SetValue are declared; the vtable order must match codecapi.h.
    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecAPI
    {
        [PreserveSig] int IsSupported(ref Guid api);
        [PreserveSig] int IsModifiable(ref Guid api);
        [PreserveSig] int GetParameterRange(ref Guid api, IntPtr valueMin, IntPtr valueMax, IntPtr steppingDelta);
        [PreserveSig] int GetParameterValues(ref Guid api, IntPtr values, IntPtr valuesCount);
        [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
        [PreserveSig] int GetValue(ref Guid api, out object? value);
        [PreserveSig] int SetValue(ref Guid api, ref object value);
    }
}
