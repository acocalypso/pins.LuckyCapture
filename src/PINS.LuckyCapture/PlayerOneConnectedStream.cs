using System.Runtime.InteropServices;
using NINA.Equipment.Interfaces;
using NINA.Equipment.SDK.CameraSDKs.PlayerOneSDK;

namespace PINS.LuckyCapture;

public sealed class PlayerOneConnectedStream : IConnectedCameraStream {
    private readonly ICamera camera;
    private readonly IGenericCameraSDK sdk;
    private readonly IPlayerOnePInvokeProxy native;
    private readonly int id;
    private CaptureSettings settings = new();
    private SessionClock clock = new();
    private int width, height, depth;
    private long sequence;
    private bool started, monoOutput;
    public string Mode => "reflection_playerone_video";
    public PlayerOneConnectedStream(ICamera camera) {
        this.camera = camera;
        sdk = ReflectionAccess.Field<IGenericCameraSDK>(camera, "sdk");
        native = ReflectionAccess.Field<IPlayerOnePInvokeProxy>(sdk, "playerOnePInvoke");
        id = ReflectionAccess.Field<int>(sdk, "id");
    }
    public Task StartAsync(CaptureSettings value, CancellationToken token) {
        token.ThrowIfCancellationRequested(); settings = value;
        ConnectedCameraStreams.Configure(camera, value);
        var roiSdk = new ConnectedPlayerOneRoiSdk(native, id);
        var geometry = PlayerOneRoiConfigurator.Configure(roiSdk, value, camera.CameraXSize, camera.CameraYSize,
            token, message => NINA.Core.Utility.Logger.Warning($"LuckyCapture Player One camera {id}: {message}"));
        width = geometry.Width; height = geometry.Height;
        // Publish the verified sensor rectangle, not the requested SDK envelope.
        // RoiAcquisition crops this to the exact selection and reports hardware_crop.
        settings = value with { Roi = value.Roi == null ? null : geometry.SensorRoi };
        FrameMemory.EnsureFits((long)width * height * sizeof(ushort));
        var result = native.POAGetImageFormat(id, out var format);
        if (result != POAErrors.POA_OK || format is not (POAImgFormat.POA_RAW16 or POAImgFormat.POA_RAW8 or POAImgFormat.POA_MONO8))
            throw new LuckyCaptureException("UNSUPPORTED_PIXEL_FORMAT", "Player One must provide a raw mono/Bayer format");
        depth = format == POAImgFormat.POA_RAW16 ? 16 : 8;
        monoOutput = format == POAImgFormat.POA_MONO8;
        started = true;
        sdk.StartVideoCapture(value.ExposureSeconds, width, height);
        // Check the actual buffer geometry again after the mode switch, before any native read.
        var activeGeometry = roiSdk.Read();
        if (activeGeometry != geometry)
            throw new LuckyCaptureException("INVALID_ROI", $"Player One ROI changed at stream start: {geometry} -> {activeGeometry}");
        result = native.POAGetImageFormat(id, out var activeFormat);
        if (result != POAErrors.POA_OK || activeFormat != format)
            throw new LuckyCaptureException("SDK_ERROR", $"Player One format changed at stream start: {format} -> {activeFormat}, SDK {result}");
        clock = new(); sequence = 0;
        NINA.Core.Utility.Logger.Info($"LuckyCapture Player One camera {id}: requested {value.Roi}, actual {geometry}, {depth}-bit, exposure {value.ExposureSeconds}s");
        return Task.CompletedTask;
    }
    public Task<AcquiredFrame> NextAsync(CancellationToken token) => Task.Run(async () => {
        FrameMemory.EnsureFits((long)width * height * 2);
        var pixels = new ushort[checked(width * height)];
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true) {
            token.ThrowIfCancellationRequested();
            if (!camera.Connected) throw new LuckyCaptureException("CAMERA_NOT_CONNECTED", "Player One disconnected");
            if (timer.Elapsed.TotalSeconds > settings.ExposureSeconds * 2 + 5)
                throw new LuckyCaptureException("CAMERA_TIMEOUT", $"Player One camera {id} video frame timed out waiting for readiness ({width}x{height}, {depth}-bit)");
            var result = native.POAImageReady(id, out var ready);
            if (result != POAErrors.POA_OK)
                throw new LuckyCaptureException("SDK_ERROR", $"Player One camera {id} readiness returned {result}");
            if (ready != POABool.POA_TRUE) {
                await Task.Delay(2, token).ConfigureAwait(false);
                continue;
            }
            // The SDK documents readiness polling and exposure + 500 ms for retrieval.
            // Bound native blocking so cancellation cannot wait for a long exposure again.
            var readTimeout = (int)Math.Clamp(Math.Ceiling(settings.ExposureSeconds * 1000) + 500, 500, 1000);
            result = native.POAGetImageData(id, pixels, pixels.Length * (depth > 8 ? 2 : 1), readTimeout);
            if (result == POAErrors.POA_OK) {
                if (depth == 8) {
                    var bytes = MemoryMarshal.AsBytes(pixels.AsSpan()).Slice(0, pixels.Length).ToArray();
                    for (var i = 0; i < pixels.Length; i++) pixels[i] = bytes[i];
                }
                var frame = ConnectedCameraStreams.Frame(camera, settings, clock, ++sequence, width, height, depth, pixels);
                return monoOutput ? frame with { IsBayered = false, BayerPattern = null } : frame;
            }
            if (result != POAErrors.POA_ERROR_TIMEOUT) throw new LuckyCaptureException("SDK_ERROR", $"Player One camera {id} frame retrieval returned {result} after readiness ({width}x{height}, {depth}-bit)");
            await Task.Delay(2, token).ConfigureAwait(false);
            if (timer.Elapsed.TotalSeconds > settings.ExposureSeconds * 2 + 5) throw new LuckyCaptureException("CAMERA_TIMEOUT", "Player One video frame timed out");
        }
    }, token);
    public ValueTask DisposeAsync() { if (started && camera.Connected) sdk.StopVideoCapture(); started = false; return ValueTask.CompletedTask; }
}
