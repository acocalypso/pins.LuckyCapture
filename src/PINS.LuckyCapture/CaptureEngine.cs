using System.Diagnostics;
using System.Threading.Channels;

namespace PINS.LuckyCapture;

public enum CaptureState { DISCONNECTED, READY, PREVIEWING, STARTING, RECORDING, STOPPING, FINALIZING, ERROR }

public sealed record RecordingOptions(string Format = "ser", long? FrameLimit = null,
    double? DurationSeconds = null, double PlaybackFps = 25, long MinimumFreeBytes = 512 * 1024 * 1024,
    string Target = "", string Filter = "", string RelativeDirectory = "",
    string FilenameTemplate = "{date}_{time}_{target}_{camera}_{sequence}", string? OutputDirectory = null);

public sealed record CaptureStatus(string State, DateTimeOffset? StartedTime, double ElapsedSeconds,
    long AcquiredFrames, long AcceptedFrames, long WrittenFrames, long PluginDroppedFrames,
    long PreviewSkippedFrames, double AverageAcquisitionFps, double CurrentAcquisitionFps,
    double WrittenFps, long BytesWritten, double DataRate, int QueueDepth, string? OutputFilename,
    string? OutputPath, long? FreeDiskBytes, long? TargetFrames, double? TargetDurationSeconds,
    double? FrameProgress, double? TimeProgress, string? StopReason, string? LastError,
    string? PreviewError, long PreviewSequence, long Revision, string? SidecarError = null, long StreamTapDroppedFrames = 0,
    string AcquisitionPath = "repeated_exposures", string RoiMode = "full_frame",
    string? OutputDirectory = null, string? RequestedOutputDirectory = null, string? OutputDirectoryFallback = null);

public interface IFrameWriter : IAsyncDisposable {
    long FramesWritten { get; }
    long BytesWritten { get; }
    Task WriteAsync(FramePacket frame, CancellationToken token);
    Task FinishAsync(CancellationToken token);
}

public sealed class CaptureEngine : IAsyncDisposable {
    private readonly ILuckyCaptureCamera camera;
    private readonly SemaphoreSlim transitions = new(1, 1);
    private readonly object sync = new();
    private readonly Func<string, FramePacket, RecordingOptions, IFrameWriter>? writerFactory;
    private readonly Func<string, long> freeSpace;
    private readonly string outputDirectory;
    private readonly Func<string?>? defaultOutputDirectory;
    private string sessionOutputDirectory;
    // Profile image folder (or override), then N.I.N.A's own default, then the plugin folder.
    private IEnumerable<string?> DefaultCandidates() {
        yield return defaultOutputDirectory?.Invoke();
        yield return OutputPaths.NinaDefaultDirectory;
        yield return outputDirectory;
    }
    public string DefaultOutputDirectory => OutputPaths.FirstDefault(DefaultCandidates()) ?? outputDirectory;
    public string FallbackOutputDirectory => OutputPaths.FirstDefault(DefaultCandidates().Skip(1)) ?? outputDirectory;
    private OutputLocation? location;
    private CancellationTokenSource? cancellation;
    private CancellationTokenSource? durationCancellation;
    private CancellationTokenRegistration durationRegistration;
    private Task? session;
    private Channel<FramePacket>? recordingQueue;
    private CaptureState state = CaptureState.READY;
    private CaptureSettings settings = new();
    private RecordingOptions? recording;
    private DateTimeOffset? started;
    private Stopwatch elapsed = new();
    private double acquisitionSeconds;
    private long acquired, accepted, written, dropped, previewSkipped, bytes, previewSequence, revision;
    private double currentFps;
    private string? outputPath, stopReason, error, previewError, sidecarError;
    private CameraMetadata? sessionCamera, cameraAtEnd;
    private IReadOnlyList<ControlDescriptor>? sessionControls;
    private DateTimeOffset? firstWrittenFrameUtc, lastWrittenFrameUtc;
    private double? temperatureStart, temperatureEnd, temperatureMinimum, temperatureMaximum;
    private double temperatureTotal;
    private long temperatureSamples;
    private bool serTimestampsPresent;
    private object? imageGeometry;
    private IFrameWriter? activeWriter;
    private byte[]? preview;
    private HistogramSnapshot? histogram;
    private long? diskBytes;
    private TaskCompletionSource change = NewChange();
    private bool disposed;
    public Action<FramePacket>? FrameTap { get; set; }
    /// <summary>Overrides the memory-based recording queue size (frames); used by tests.</summary>
    public int? RecordingQueueFrames { get; init; }
    public Action? ConfigurationGuard { get; set; }
    public Action? SessionEnded { get; set; }
    public Action? SessionStarted { get; set; }

    public void ResetSource(CaptureSettings value) {
        lock (sync) {
            if (IsActive) throw new LuckyCaptureException("SIM_SOURCE_BUSY", "Stop capture before switching source");
            settings = value; preview = null; histogram = null; outputPath = null; imageGeometry = null;
            acquired = accepted = written = dropped = previewSequence = previewSkipped = bytes = 0;
            error = stopReason = previewError = sidecarError = null;
            started = null; elapsed = new(); acquisitionSeconds = currentFps = 0; recording = null;
            state = camera.Metadata.Connected ? CaptureState.READY : CaptureState.DISCONNECTED;
        }
        PublishChange();
    }

    public CaptureEngine(ILuckyCaptureCamera camera, string outputDirectory,
        Func<string, FramePacket, RecordingOptions, IFrameWriter>? writerFactory = null,
        Func<string, long>? freeSpace = null, Func<string?>? defaultOutputDirectory = null) {
        this.camera = camera;
        this.outputDirectory = Path.GetFullPath(outputDirectory);
        this.defaultOutputDirectory = defaultOutputDirectory;
        sessionOutputDirectory = this.outputDirectory;
        this.writerFactory = writerFactory;
        this.freeSpace = freeSpace ?? AvailableDiskBytes;
        camera.ConnectionChanged += CameraConnectionChanged;
    }

    private void CameraConnectionChanged(bool connected) => PublishChange();

    private static TaskCompletionSource NewChange() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CaptureSettings Settings { get { lock (sync) return settings; } }
    public byte[]? Preview { get { lock (sync) return preview; } }
    public HistogramSnapshot? Histogram { get { lock (sync) return histogram; } }
    public bool IsActive { get { lock (sync) return session is { IsCompleted: false }; } }

    public CaptureStatus Status {
        get {
            lock (sync) {
                var seconds = elapsed.Elapsed.TotalSeconds;
                var storedFrames = activeWriter?.FramesWritten ?? written;
                var storedBytes = activeWriter?.BytesWritten ?? bytes;
                // Idle connection state follows current equipment, including a camera
                // connected after source selection. Preserve active and error states.
                var actualState = !IsActive && state is CaptureState.READY or CaptureState.DISCONNECTED
                    ? camera.Metadata.Connected ? CaptureState.READY : CaptureState.DISCONNECTED : state;
                return new(actualState.ToString(), started, seconds, acquired, accepted, storedFrames, dropped,
                    previewSkipped, acquired / Math.Max(0.001, acquisitionSeconds > 0 ? acquisitionSeconds : seconds),
                    currentFps, storedFrames / Math.Max(0.001, seconds), storedBytes, storedBytes / Math.Max(0.001, seconds),
                    recordingQueue?.Reader.Count ?? 0, outputPath == null ? null : Path.GetFileName(outputPath), outputPath,
                    diskBytes, recording?.FrameLimit, recording?.DurationSeconds,
                    recording?.FrameLimit is long f ? Math.Min(1, (double)storedFrames / f) : null,
                    recording?.DurationSeconds is double d ? Math.Min(1, seconds / d) : null,
                    stopReason, error, previewError, previewSequence, revision, sidecarError, camera.StreamTapDroppedFrames, camera.AcquisitionPath, camera.RoiMode,
                    location?.Directory, location?.Requested, location?.FallbackReason);
            }
        }
    }

    public void Configure(CaptureSettings value) {
        ConfigurationGuard?.Invoke();
        lock (sync) {
            if (IsActive || state == CaptureState.STARTING) throw new LuckyCaptureException("CAMERA_BUSY", "Stop acquisition before changing camera controls");
            camera.ValidateSettings(value);
            settings = value;
        }
        PublishChange();
    }

    public async Task<string> SaveSnapshotAsync(RecordingOptions options, CancellationToken token) =>
        (await SaveSnapshotWithLocationAsync(options, token).ConfigureAwait(false)).Path;

    public async Task<(string Path, OutputLocation Location)> SaveSnapshotWithLocationAsync(RecordingOptions options, CancellationToken token) {
        var image = Preview ?? throw new LuckyCaptureException("PREVIEW_UNAVAILABLE", "Acquire a preview before saving a snapshot");
        var resolved = ResolveOutput(options.OutputDirectory);
        var directory = resolved.Directory;
        if (freeSpace(directory) < image.LongLength + 32 * 1024 * 1024)
            throw new LuckyCaptureException("DISK_SPACE_LOW", "Insufficient disk space for a snapshot");
        var path = OutputPaths.CreatePartialPath(directory, options with { Format = "png" }, camera.Metadata);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            await file.WriteAsync(image, token).ConfigureAwait(false);
            await file.FlushAsync(token).ConfigureAwait(false);
        }
        var final = path[..^8];
        File.Move(path, final, false);
        return (final, resolved);
    }

    private OutputLocation ResolveOutput(string? selected) {
        var resolved = OutputPaths.Resolve(selected, DefaultCandidates());
        if (resolved.FallbackReason != null)
            NINA.Core.Utility.Logger.Warning($"LuckyCapture folder {resolved.Requested} is unavailable ({resolved.FallbackReason}); saving to {resolved.Directory}");
        lock (sync) location = resolved;
        return resolved;
    }

    public async Task StartPreviewAsync(int previewFps = 8, CancellationToken token = default) =>
        await StartAsync(null, previewFps, token).ConfigureAwait(false);

    public async Task StartRecordingAsync(RecordingOptions options, int previewFps = 8, CancellationToken token = default) =>
        await StartAsync(options, previewFps, token).ConfigureAwait(false);

    private async Task StartAsync(RecordingOptions? options, int previewFps, CancellationToken token) {
        ConfigurationGuard?.Invoke();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (previewFps is < 1 or > 15) throw new LuckyCaptureException("INVALID_INPUT", "Preview rate must be 1–15 FPS");
        if (options != null && (options.FrameLimit is <= 0 or > 100000000 ||
            options.DurationSeconds is double d && (!double.IsFinite(d) || d <= 0 || d > 86400) ||
            !double.IsFinite(options.PlaybackFps) || options.PlaybackFps <= 0 || options.PlaybackFps > 240 || options.MinimumFreeBytes < 0))
            throw new LuckyCaptureException("INVALID_INPUT", "Invalid recording limits or playback rate");
        await transitions.WaitAsync(token).ConfigureAwait(false);
        var began = false;
        try {
            if (IsActive) {
                if (options != null && state == CaptureState.PREVIEWING) await StopCoreAsync("cancelled").ConfigureAwait(false);
                else throw new LuckyCaptureException("RECORDING_ALREADY_ACTIVE", "Acquisition is already active");
            }
            camera.ValidateSettings(Settings);
            if (options != null && camera.Metadata.StreamPreviewOnly && Settings.AcquisitionMode == "preview")
                throw new LuckyCaptureException("PREVIEW_ONLY_SOURCE", "This SDK preview is lossy; select exposures for native recording");
            if (options != null && writerFactory == null) throw new LuckyCaptureException("WRITER_UNAVAILABLE", "Recording writer is unavailable");
            lock (sync) {
                state = CaptureState.STARTING; recording = options; error = null; stopReason = null;
                acquired = accepted = written = dropped = bytes = previewSkipped = previewSequence = 0;
                acquisitionSeconds = currentFps = 0; outputPath = null; previewError = sidecarError = null;
                imageGeometry = null; sessionCamera = camera.Metadata; cameraAtEnd = null; sessionControls = null;
                firstWrittenFrameUtc = lastWrittenFrameUtc = null; serTimestampsPresent = false;
                temperatureStart = temperatureEnd = temperatureMinimum = temperatureMaximum = null;
                temperatureTotal = 0; temperatureSamples = 0;
                preview = null; histogram = null; elapsed = new(); started = null;
            }
            SampleTemperature(sessionCamera, initial: true);
            if (options != null) {
                try { sessionControls = camera.Controls; } catch (Exception ex) { NINA.Core.Utility.Logger.Warning("Capture control metadata unavailable: " + ex.Message); }
            }
            PublishChange();
            if (options != null) {
                sessionOutputDirectory = ResolveOutput(options.OutputDirectory).Directory;
                diskBytes = freeSpace(sessionOutputDirectory);
                if (diskBytes < options.MinimumFreeBytes) throw new LuckyCaptureException("DISK_SPACE_LOW", "Insufficient free disk space");
                if (options.FrameLimit is long frames && options.Format == "ser") {
                    var estimated = (long)(Settings.Roi?.Width ?? sessionCamera.Width ?? 1) / Settings.BinX *
                        (Settings.Roi?.Height ?? sessionCamera.Height ?? 1) / Settings.BinY *
                        (sessionCamera.BitDepth > 8 ? 2 : 1) * frames + 178 + frames * 16;
                    if (estimated > diskBytes - options.MinimumFreeBytes)
                        throw new LuckyCaptureException("DISK_SPACE_LOW", "Estimated SER size exceeds available space above the reserve");
                }
                outputPath = OutputPaths.CreatePartialPath(sessionOutputDirectory, options, sessionCamera);
            }
            await camera.BeginAsync(token).ConfigureAwait(false);
            began = true;
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            lock (sync) { started = DateTimeOffset.UtcNow; elapsed.Start(); }
            if (options?.DurationSeconds is double duration) {
                durationCancellation = new CancellationTokenSource();
                cancellation.Dispose();
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(durationCancellation.Token);
                durationRegistration = durationCancellation.Token.Register(() => SetStopReason("duration_limit"));
                durationCancellation.CancelAfter(TimeSpan.FromSeconds(duration));
            }
            var capacity = RecordingQueueFrames ?? RecordingQueueCapacity(camera.Metadata, Settings);
            recordingQueue = Channel.CreateBounded<FramePacket>(new BoundedChannelOptions(capacity) {
                FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = true
            });
            var sampleQueue = Channel.CreateBounded<FramePacket>(new BoundedChannelOptions(1) {
                FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = true
            });
            SessionStarted?.Invoke();
            session = Task.Run(() => RunAsync(options, previewFps, recordingQueue, sampleQueue, cancellation.Token));
        } catch (Exception ex) {
            durationRegistration.Dispose(); durationCancellation?.Dispose(); durationCancellation = null;
            if (began) await camera.EndAsync().ConfigureAwait(false);
            lock (sync) { state = CaptureState.ERROR; error = ex.Message; if (outputPath != null && !File.Exists(outputPath)) outputPath = null; }
            PublishChange();
            throw;
        } finally { transitions.Release(); }
    }

    private async Task RunAsync(RecordingOptions? options, int previewFps, Channel<FramePacket> queue,
        Channel<FramePacket> samples, CancellationToken token) {
        var sampleTask = SampleAsync(samples.Reader);
        var writerTask = options == null ? Task.CompletedTask : WriteAsync(queue, options);
        var timerStop = new CancellationTokenSource();
        var statusTask = PublishPeriodicallyAsync(timerStop.Token);
        var nextPreview = 0.0; var nextDisk = 0.0;
        try {
            lock (sync) state = options == null ? CaptureState.PREVIEWING : CaptureState.RECORDING;
            PublishChange();
            while (!token.IsCancellationRequested) {
                if (options != null && elapsed.Elapsed.TotalSeconds >= nextDisk) {
                    var available = freeSpace(sessionOutputDirectory);
                    lock (sync) diskBytes = available;
                    nextDisk = elapsed.Elapsed.TotalSeconds + 1;
                    if (available - options.MinimumFreeBytes < (activeWriter is SerWriter ser ? ser.FramesWritten * 8 : 0)) { SetStopReason("disk_low"); break; }
                }
                var raw = await camera.AcquireAsync(Settings, token).ConfigureAwait(false);
                lock (sync) acquired++;
                var frame = FramePacket.Normalize(raw);
                var transferred = false;
                try {
                    try { FrameTap?.Invoke(frame); }
                    catch (Exception ex) { NINA.Core.Utility.Logger.Warning("Optional focus analysis skipped: " + ex.Message); }
                    if (elapsed.Elapsed.TotalSeconds >= nextPreview) {
                        var sampled = frame.Retain();
                        if (!samples.Writer.TryWrite(sampled)) { sampled.Dispose(); lock (sync) previewSkipped++; }
                        nextPreview = elapsed.Elapsed.TotalSeconds + 1.0 / previewFps;
                    } else { lock (sync) previewSkipped++; }
                    if (options != null) {
                        if (sessionCamera!.StreamingSupported) {
                            lock (sync) {
                                transferred = queue.Writer.TryWrite(frame);
                                if (transferred) accepted++;
                                else dropped++;
                            }
                            if (!transferred) continue;
                        }
                        // A successfully acquired frame drains on normal stop; writer failure
                        // closes this channel and wakes a blocked producer instead of losing data.
                        while (!transferred && await queue.Writer.WaitToWriteAsync().ConfigureAwait(false)) {
                            lock (sync) {
                                if (!queue.Writer.TryWrite(frame)) continue;
                                accepted++; transferred = true; break;
                            }
                        }
                        if (!transferred) throw new LuckyCaptureException("WRITER_FAILURE", "Recording queue closed unexpectedly");
                        if (options.FrameLimit is long limit && accepted >= limit) { SetStopReason("frame_limit"); break; }
                    }
                } finally { if (!transferred) frame.Dispose(); }
            }
            if (stopReason == null) SetStopReason(options?.DurationSeconds is double duration && elapsed.Elapsed.TotalSeconds >= duration ? "duration_limit" : "cancelled");
        } catch (LuckyCaptureException ex) when (ex.Code == "REPLAY_EOF") {
            SetStopReason("replay_eof");
        } catch (OperationCanceledException) {
            if (stopReason == null) SetStopReason(!camera.Metadata.Connected ? "camera_disconnected" :
                options?.DurationSeconds is double duration && elapsed.Elapsed.TotalSeconds >= duration ? "duration_limit" : "cancelled");
        } catch (Exception ex) {
            NINA.Core.Utility.Logger.Error(ex);
            lock (sync) { error = ex.Message; stopReason = camera.Metadata.Connected ? "camera_error" : "camera_disconnected"; }
        } finally {
            durationRegistration.Dispose(); durationCancellation?.Dispose(); durationCancellation = null;
            lock (sync) { acquisitionSeconds = elapsed.Elapsed.TotalSeconds; state = CaptureState.FINALIZING; }
            PublishChange();
            queue.Writer.TryComplete(); samples.Writer.TryComplete();
            try { await writerTask.ConfigureAwait(false); }
            catch (Exception ex) { lock (sync) { error = DescribeWriterFailure(ex); stopReason = "writer_error"; } }
            await sampleTask.ConfigureAwait(false);
            try { cameraAtEnd = camera.Metadata; } catch { cameraAtEnd = null; }
            SampleTemperature(cameraAtEnd, final: true);
            try { await camera.EndAsync().ConfigureAwait(false); }
            catch (Exception ex) { lock (sync) error ??= ex.Message; }
            SessionEnded?.Invoke();
            timerStop.Cancel();
            await statusTask.ConfigureAwait(false);
            timerStop.Dispose();
            while (queue.Reader.TryRead(out var remaining)) remaining.Dispose();
            lock (sync) {
                if (options != null) dropped = acquired - written;
                elapsed.Stop(); currentFps = 0;
                // Stay FINALIZING until the capture's companion files are complete.
                // No writer/file was created if acquisition failed before the first frame.
                if (outputPath != null && !File.Exists(outputPath)) outputPath = null;
            }
            if (options != null && outputPath != null && written > 0 && File.Exists(outputPath)) await SaveSidecarAsync(options).ConfigureAwait(false);
            lock (sync) state = error == null ? CaptureState.READY : CaptureState.ERROR;
            PublishChange();
        }
    }

    private async Task WriteAsync(Channel<FramePacket> queue, RecordingOptions options) {
        IFrameWriter? writer = null;
        var finished = false;
        try {
            await foreach (var frame in queue.Reader.ReadAllAsync().ConfigureAwait(false)) {
                using (frame) {
                    if (writer == null) {
                        var path = outputPath!;
                        writer = writerFactory!(path, frame, options);
                        lock (sync) {
                            activeWriter = writer;
                            imageGeometry = new { frame.Width, frame.Height, frame.Stride, frame.BitDepth,
                                frame.PixelFormat, frame.BinX, frame.BinY, frame.Roi, pixelEndianness = "little" };
                        }
                    }
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await writer.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
                    lock (sync) {
                        written = writer.FramesWritten; bytes = writer.BytesWritten;
                        firstWrittenFrameUtc ??= frame.Timestamp.ToUniversalTime();
                        lastWrittenFrameUtc = frame.Timestamp.ToUniversalTime();
                    }
                }
            }
            if (writer != null) {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await writer.FinishAsync(timeout.Token).ConfigureAwait(false);
                finished = true;
                lock (sync) { written = writer.FramesWritten; bytes = writer.BytesWritten; }
            }
        } catch (Exception ex) {
            lock (sync) stopReason = "writer_error";
            queue.Writer.TryComplete(ex);
            cancellation?.Cancel();
            throw;
        } finally {
            if (writer != null) {
                if (!finished) {
                    try {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await writer.FinishAsync(timeout.Token).ConfigureAwait(false);
                        lock (sync) { written = writer.FramesWritten; bytes = writer.BytesWritten; }
                    } catch (Exception ex) { NINA.Core.Utility.Logger.Error(ex); }
                }
                lock (sync) { written = writer.FramesWritten; bytes = writer.BytesWritten; activeWriter = null; serTimestampsPresent = writer is SerWriter ser && ser.HasTimestamps; }
                await writer.DisposeAsync().ConfigureAwait(false);
                if (finished && File.Exists(outputPath)) {
                    var final = outputPath![..^8];
                    File.Move(outputPath, final, false);
                    lock (sync) outputPath = final;
                }
            }
        }
    }

    private async Task SaveSidecarAsync(RecordingOptions options) {
        try {
            var path = outputPath!;
            if (path.EndsWith(".partial", StringComparison.Ordinal)) path = path[..^8];
            var sidecar = Path.ChangeExtension(path, ".json");
            var temperature = new { unit = "Celsius", source = "PINS connected-camera telemetry", start = temperatureStart,
                end = temperatureEnd, minimum = temperatureMinimum, maximum = temperatureMaximum,
                mean = temperatureSamples > 0 ? (double?)(temperatureTotal / temperatureSamples) : null,
                samples = temperatureSamples };
            var recordedSpan = firstWrittenFrameUtc != null && lastWrittenFrameUtc != null
                ? (lastWrittenFrameUtc.Value - firstWrittenFrameUtc.Value).TotalSeconds : 0;
            var recordedFps = written > 1 && recordedSpan > 0 ? (double?)((written - 1) / recordedSpan) : null;
            const string timestampMeaning = "Host frame arrival/completion, not sensor exposure time. UTC timestamps use a monotonic session clock where supported by the acquisition path.";
            var pluginVersion = typeof(CaptureEngine).Assembly.GetName().Version?.ToString(3) ?? "unknown";
            var metadata = new {
                pluginVersion, pinsVersion = typeof(NINA.Equipment.Interfaces.Mediator.ICameraMediator).Assembly.GetName().Version?.ToString(),
                camera = sessionCamera, cameraEnd = cameraAtEnd, sensorTemperature = temperature, controlsStart = sessionControls,
                image = imageGeometry, settings = Settings, source = camera.Provenance,
                format = options.Format, codec = options.Format == "avi" ? "FFV1" : "raw",
                aviBayerRepresentation = options.Format == "avi" && imageGeometry != null ? "Raw scalar Bayer is stored as a gray plane; CFA layout is recorded in image.pixelFormat" : null,
                options.Target, options.Filter, startedUtc = started, endedUtc = DateTimeOffset.UtcNow,
                statistics = Status with { State = error != null ? "ERROR" : cameraAtEnd?.Connected == false ? "DISCONNECTED" : "READY" },
                timestampMeaning, serTimestampsPresent, firstWrittenFrameUtc, lastWrittenFrameUtc,
                recordedFrameSpanSeconds = recordedSpan, recordedAverageFps = recordedFps,
                streamPrecisionReductionExplicitlyAllowed = Settings.AllowStreamDepthReduction
            };
            await using var file = new FileStream(sidecar + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await System.Text.Json.JsonSerializer.SerializeAsync(file, metadata, LuckyCaptureApi.Json).ConfigureAwait(false);
            await file.FlushAsync().ConfigureAwait(false);
            file.Close();
            File.Move(sidecar + ".partial", sidecar, false);
            static string Display(object? value) => value switch {
                null => "Unavailable", IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => value.ToString() ?? "Unavailable"
            };
            var lines = new[] {
                "PINS LuckyCapture " + pluginVersion + " capture information", "", "File=" + Path.GetFileName(outputPath),
                "Camera=" + sessionCamera?.Name, "Camera ID=" + sessionCamera?.DeviceId,
                "Driver version=" + Display(sessionCamera?.DriverVersion), "Backend=" + sessionCamera?.Backend, "Target=" + options.Target, "Filter=" + options.Filter,
                "Capture start (UTC)=" + started?.ToString("O"), "Capture end (UTC)=" + DateTimeOffset.UtcNow.ToString("O"),
                "First recorded frame (UTC)=" + firstWrittenFrameUtc?.ToString("O"),
                "Last recorded frame (UTC)=" + lastWrittenFrameUtc?.ToString("O"),
                "Recorded frames=" + written, "Recorded average FPS=" + Display(recordedFps),
                "Recorded frame span (s)=" + Display(recordedSpan), "Exposure (s)=" + Display(Settings.ExposureSeconds),
                "Gain=" + Display(Settings.Gain ?? sessionControls?.FirstOrDefault(c => c.Id == "gain")?.CurrentValue),
                "Offset=" + Display(Settings.Offset ?? sessionControls?.FirstOrDefault(c => c.Id == "offset")?.CurrentValue),
                "USB bandwidth=" + Display(sessionControls?.FirstOrDefault(c => c.Id == "usbLimit")?.CurrentValue),
                "Binning=" + Settings.BinX + "x" + Settings.BinY, "Requested ROI=" + Display(Settings.Roi),
                "Image layout=" + System.Text.Json.JsonSerializer.Serialize(imageGeometry, LuckyCaptureApi.Json),
                "Acquisition path=" + camera.AcquisitionPath, "ROI mode=" + camera.RoiMode,
                "Stop reason=" + stopReason, "AVI playback FPS=" + (options.Format == "avi" ? Display(options.PlaybackFps) : "Not applicable"),
                "Lost recording frames=" + (acquired - written), "SER UTC timestamp trailer=" + serTimestampsPresent,
                "Sensor temperature start (C)=" + Display(temperatureStart), "Sensor temperature end (C)=" + Display(temperatureEnd),
                "Sensor temperature min (C)=" + Display(temperatureMinimum), "Sensor temperature max (C)=" + Display(temperatureMaximum),
                "Sensor temperature mean (C)=" + Display(temperature.mean), "Temperature samples=" + temperatureSamples,
                "Timestamp meaning=" + timestampMeaning
            };
            var logPath = Path.ChangeExtension(path, ".txt");
            await using (var log = new FileStream(logPath + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                await log.WriteAsync(System.Text.Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, lines) + Environment.NewLine)).ConfigureAwait(false);
                await log.FlushAsync().ConfigureAwait(false);
            }
            File.Move(logPath + ".partial", logPath, false);
        } catch (Exception ex) { lock (sync) sidecarError = ex.Message; NINA.Core.Utility.Logger.Error(ex); }
    }

    private async Task SampleAsync(ChannelReader<FramePacket> frames) {
        await foreach (var frame in frames.ReadAllAsync().ConfigureAwait(false)) {
            using (frame) {
                try {
                    var sample = HistogramSampler.Compute(frame);
                    // Preview brightness must remain comparable across frames; histogram extrema are diagnostic only.
                    var image = PngPreviewEncoder.Encode(frame, sample, stretch: false);
                    lock (sync) { histogram = sample; preview = image; previewSequence = frame.Sequence; }
                    // Clients fetch the preview when they see a new sequence; without this they
                    // only learn of it from the once-per-second status tick.
                    PublishChange();
                } catch (Exception ex) { lock (sync) previewError = ex.Message; }
            }
        }
    }

    public async Task StopAsync(string reason = "manual") {
        await transitions.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync(reason).ConfigureAwait(false); }
        finally { transitions.Release(); }
    }

    private async Task StopCoreAsync(string reason) {
        var running = session;
        if (running is not { IsCompleted: false }) return;
        lock (sync) { state = CaptureState.STOPPING; stopReason ??= reason; }
        PublishChange();
        cancellation?.Cancel();
        await running.ConfigureAwait(false);
    }

    private void SetStopReason(string value) { lock (sync) stopReason ??= value; }

    private async Task PublishPeriodicallyAsync(CancellationToken token) {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        long previous = 0; var previousTime = 0.0;
        try {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) {
                lock (sync) {
                    var now = elapsed.Elapsed.TotalSeconds;
                    currentFps = (acquired - previous) / Math.Max(0.001, now - previousTime);
                    previous = acquired; previousTime = now;
                }
                try { SampleTemperature(camera.Metadata); } catch { /* Optional telemetry must not stop acquisition. */ }
                PublishChange();
            }
        } catch (OperationCanceledException) { }
    }

    private void SampleTemperature(CameraMetadata? metadata, bool initial = false, bool final = false) {
        var value = metadata?.Connected == true && metadata.Temperature is double t && double.IsFinite(t) ? (double?)t : null;
        lock (sync) {
            if (initial) temperatureStart = value;
            if (final) temperatureEnd = value;
            if (value is not double temperature) return;
            temperatureMinimum = Math.Min(temperatureMinimum ?? temperature, temperature);
            temperatureMaximum = Math.Max(temperatureMaximum ?? temperature, temperature);
            temperatureTotal += temperature; temperatureSamples++;
        }
    }

    private void PublishChange() {
        TaskCompletionSource pending;
        lock (sync) { revision++; pending = change; change = NewChange(); }
        pending.TrySetResult();
    }

    public async Task<CaptureStatus> WaitForChangeAsync(long previousRevision, CancellationToken token) {
        Task wait;
        lock (sync) wait = revision != previousRevision ? Task.CompletedTask : change.Task;
        await wait.WaitAsync(token).ConfigureAwait(false);
        return Status;
    }

    /// <summary>
    /// Frames buffered between camera and disk. Sized by memory rather than frame count so that
    /// small planetary ROIs at high rates survive slow media (USB sticks, fsync stalls) for seconds.
    /// </summary>
    public static int RecordingQueueCapacity(CameraMetadata metadata, CaptureSettings settings, long? availableMemory = null) {
        var width = (long)(settings.Roi?.Width ?? metadata.Width ?? 1) / Math.Max((short)1, settings.BinX);
        var height = (long)(settings.Roi?.Height ?? metadata.Height ?? 1) / Math.Max((short)1, settings.BinY);
        var depth = settings.BitDepth ?? metadata.BitDepth ?? 16;
        var frameBytes = Math.Max(1L, width * height * (depth > 8 ? 2 : 1));
        // Pooled buffers round up to a power of two.
        var pooledBytes = (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)frameBytes);
        var memory = availableMemory ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var budget = Math.Clamp(memory > 0 ? memory / 16 : 0, 32L * 1024 * 1024, 256L * 1024 * 1024);
        return (int)Math.Clamp(budget / pooledBytes, 2, 4096);
    }

    private string DescribeWriterFailure(Exception ex) {
        if (ex is IOException or UnauthorizedAccessException && !Directory.Exists(sessionOutputDirectory))
            return $"The recording folder {sessionOutputDirectory} is no longer available. Was the drive removed? Frames already written may be incomplete.";
        return ex.Message;
    }

    public static long AvailableDiskBytes(string directory) {
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var drive = DriveInfo.GetDrives().Where(d => d.IsReady && path.StartsWith(d.Name, StringComparison.Ordinal))
            .OrderByDescending(d => d.Name.Length).FirstOrDefault();
        return drive?.AvailableFreeSpace ?? throw new IOException("Cannot determine capture disk free space");
    }

    public async ValueTask DisposeAsync() {
        disposed = true;
        camera.ConnectionChanged -= CameraConnectionChanged;
        await StopAsync("application_shutdown").ConfigureAwait(false);
        cancellation?.Dispose();
    }
}
