using NINA.Equipment.SDK.CameraSDKs.PlayerOneSDK;

namespace PINS.LuckyCapture;

// All values are in binned SDK coordinates. SensorRoi is the unbinned rectangle.
internal sealed record PlayerOneRoiGeometry(int X, int Y, int Width, int Height, int Bin) {
    public RegionOfInterest SensorRoi => new(checked(X * Bin), checked(Y * Bin),
        checked(Width * Bin), checked(Height * Bin));
}

internal interface IPlayerOneRoiSdk {
    PlayerOneRoiGeometry Read();
    POAErrors SetBin(int bin);
    POAErrors SetSize(int width, int height);
    POAErrors SetOrigin(int x, int y);
}

internal sealed class ConnectedPlayerOneRoiSdk(IPlayerOnePInvokeProxy native, int id) : IPlayerOneRoiSdk {
    public PlayerOneRoiGeometry Read() {
        PlayerOneRoiConfigurator.Check(native.POAGetImageBin(id, out var bin), "POAGetImageBin");
        PlayerOneRoiConfigurator.Check(native.POAGetImageSize(id, out var width, out var height), "POAGetImageSize");
        PlayerOneRoiConfigurator.Check(native.POAGetImageStartPos(id, out var x, out var y), "POAGetImageStartPos");
        return new(x, y, width, height, bin);
    }
    public POAErrors SetBin(int bin) => native.POASetImageBin(id, bin);
    public POAErrors SetSize(int width, int height) => native.POASetImageSize(id, width, height);
    public POAErrors SetOrigin(int x, int y) => native.POASetImageStartPos(id, x, y);
}

/// <summary>Negotiate a verified hardware envelope before starting Player One video.</summary>
internal static class PlayerOneRoiConfigurator {
    internal static void Check(POAErrors result, string operation, bool geometryWrite = false) {
        if (result == POAErrors.POA_OK) return;
        var code = result is POAErrors.POA_ERROR_NOT_OPENED or POAErrors.POA_ERROR_DEVICE_NOT_FOUND
            ? "CAMERA_NOT_CONNECTED" : result == POAErrors.POA_ERROR_EXPOSING ? "CAMERA_BUSY" :
            geometryWrite && result is (POAErrors.POA_ERROR_INVALID_ARGU or POAErrors.POA_ERROR_OUT_OF_LIMIT or POAErrors.POA_ERROR_OPERATION_FAILED)
                ? "INVALID_ROI" : "SDK_ERROR";
        throw new LuckyCaptureException(code, $"{operation} returned {result} ({(int)result})");
    }

    internal static PlayerOneRoiGeometry Configure(IPlayerOneRoiSdk sdk, CaptureSettings settings,
        int sensorWidth, int sensorHeight, CancellationToken token, Action<string>? log = null) {
        var bin = settings.BinX;
        if (bin <= 0 || bin != settings.BinY)
            throw new LuckyCaptureException("INVALID_ROI", "Player One requires symmetric positive binning");
        var maxWidth = sensorWidth / bin;
        var maxHeight = sensorHeight / bin;
        var roi = settings.Roi;
        var target = new PlayerOneRoiGeometry((roi?.X ?? 0) / bin, (roi?.Y ?? 0) / bin,
            (roi?.Width ?? sensorWidth) / bin, (roi?.Height ?? sensorHeight) / bin, bin);
        var full = new PlayerOneRoiGeometry(0, 0, maxWidth, maxHeight, bin);
        if (!Contains(full, target))
            throw new LuckyCaptureException("INVALID_ROI", $"Player One ROI {target} exceeds sensor {full}");

        var current = sdk.Read();
        if (current.Bin != bin) {
            Check(sdk.SetBin(bin), $"POASetImageBin({bin})", true);
            current = sdk.Read(); // Binning may reset both dimensions and origin.
            if (current.Bin != bin)
                throw new LuckyCaptureException("INVALID_ROI", $"Player One bin readback {current.Bin}, expected {bin}");
        }
        var failures = new List<string>();
        // First use the exact requested geometry; bounded larger aligned candidates
        // are only attempted for a rejected subframe, before any native frame read.
        foreach (var candidate in Candidates(target, full, roi != null)) {
            token.ThrowIfCancellationRequested();
            try {
                current = sdk.Read();
                if (current.Bin != bin)
                    throw new LuckyCaptureException("INVALID_ROI", $"Player One bin changed to {current.Bin}");
                if (current.Width != candidate.Width || current.Height != candidate.Height) {
                    // Move to zero only if the old origin would prevent resizing.
                    if ((current.X != 0 || current.Y != 0) &&
                        ((long)current.X + candidate.Width > maxWidth || (long)current.Y + candidate.Height > maxHeight))
                        Check(sdk.SetOrigin(0, 0), "POASetImageStartPos(0,0) before resize", true);
                    Check(sdk.SetSize(candidate.Width, candidate.Height),
                        $"POASetImageSize({candidate.Width},{candidate.Height})", true);
                    current = sdk.Read();
                }
                if (current.Width <= 0 || current.Height <= 0 || current.Width > maxWidth || current.Height > maxHeight)
                    throw new LuckyCaptureException("INVALID_ROI", $"Player One invalid size readback {current}");
                // The SDK may round the dimensions. Position that actual rectangle
                // within the sensor, then verify the final readback and containment.
                var x = Math.Min(candidate.X, maxWidth - current.Width);
                var y = Math.Min(candidate.Y, maxHeight - current.Height);
                // Keep the same sensor/CFA phase even when moving an expanded ROI inward.
                if ((bin & 1) != 0) { x &= ~1; y &= ~1; }
                if (current.X != x || current.Y != y)
                    Check(sdk.SetOrigin(x, y), $"POASetImageStartPos({x},{y})", true);
                current = sdk.Read();
                var phaseAligned = ((current.SensorRoi.X | current.SensorRoi.Y |
                    current.SensorRoi.Width | current.SensorRoi.Height) & 1) == 0;
                if (current.Bin != bin || !Contains(full, current) || !Contains(current, target) ||
                    (roi != null && !phaseAligned) || (roi == null && current != full) ||
                    (target != full && current == full))
                    throw new LuckyCaptureException("INVALID_ROI", $"Player One candidate {candidate}, readback {current}, required {target}");
                if (current != target) log?.Invoke($"Using hardware envelope {current} for requested {target}");
                return current;
            } catch (LuckyCaptureException ex) when (ex.Code == "INVALID_ROI") {
                var failure = $"candidate {candidate}: {ex.Message}";
                failures.Add(failure);
                log?.Invoke(failure);
            }
        }
        throw new LuckyCaptureException("INVALID_ROI", $"Player One could not configure {target}; {string.Join("; ", failures)}");
    }

    private static bool Contains(PlayerOneRoiGeometry outer, PlayerOneRoiGeometry inner) =>
        outer.Bin == inner.Bin && inner.Width > 0 && inner.Height > 0 &&
        inner.X >= outer.X && inner.Y >= outer.Y &&
        (long)inner.X + inner.Width <= (long)outer.X + outer.Width &&
        (long)inner.Y + inner.Height <= (long)outer.Y + outer.Height;

    private static IEnumerable<PlayerOneRoiGeometry> Candidates(PlayerOneRoiGeometry target, PlayerOneRoiGeometry full, bool custom) {
        yield return target;
        if (!custom || target == full) yield break;
        var seen = new HashSet<PlayerOneRoiGeometry> { target };
        foreach (var alignment in new[] { 8, 16, 32, 64, 128 }) {
            // Try an aligned size with the original origin, then an aligned origin.
            foreach (var alignOrigin in new[] { false, true }) {
                var x = alignOrigin ? target.X / alignment * alignment : target.X;
                var y = alignOrigin ? target.Y / alignment * alignment : target.Y;
                var width = checked((target.X + target.Width - x + alignment - 1) / alignment * alignment);
                var height = checked((target.Y + target.Height - y + alignment - 1) / alignment * alignment);
                if (width > full.Width || height > full.Height) continue;
                x = Math.Min(x, full.Width - width);
                y = Math.Min(y, full.Height - height);
                if ((target.Bin & 1) != 0) { x &= ~1; y &= ~1; }
                var candidate = new PlayerOneRoiGeometry(x, y, width, height, target.Bin);
                if (candidate != full && Contains(full, candidate) && Contains(candidate, target) && seen.Add(candidate))
                    yield return candidate;
            }
        }
    }
}
