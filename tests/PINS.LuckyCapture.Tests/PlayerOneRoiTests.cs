using NINA.Equipment.SDK.CameraSDKs.PlayerOneSDK;
using NUnit.Framework;

namespace PINS.LuckyCapture.Tests;

public class PlayerOneRoiTests {
    [TestCase(800, 600)]
    [TestCase(800, 602)]
    [TestCase(800, 604)]
    [TestCase(800, 608)]
    [TestCase(804, 600)]
    public void ConfiguresSizeBeforeOriginAndAvoidsRedundantBinning(int width, int height) {
        var sdk = new FakeSdk();
        var roi = new RegionOfInterest(1528, 790, width, height);
        var actual = PlayerOneRoiConfigurator.Configure(sdk, new(Roi: roi), 3856, 2180, default);
        Assert.That(actual.SensorRoi, Is.EqualTo(roi));
        Assert.That(sdk.Writes, Is.EqualTo(new[] { $"size:{width},{height}", "origin:1528,790" }));
    }

    [Test]
    public void RejectedSizeRetriesLargerHardwareEnvelope() {
        var sdk = new FakeSdk { AcceptSize = (w, h) => w % 16 == 0 && h % 16 == 0 };
        var log = new List<string>();
        var actual = PlayerOneRoiConfigurator.Configure(sdk, new(Roi: new(0, 0, 800, 602)),
            3856, 2180, default, log.Add);
        Assert.That(actual.SensorRoi, Is.EqualTo(new RegionOfInterest(0, 0, 800, 608)));
        Assert.That(log.Any(s => s.Contains("POA_ERROR_INVALID_ARGU") && s.Contains("POASetImageSize(800,602)")), Is.True);
    }

    [Test]
    public void AcceptsLargerReadbackButNeverAcceptsSmallerOrFullFrameAsSubframe() {
        var sdk = new FakeSdk { RoundSize = (w, h) => (w, h + 2) };
        var actual = PlayerOneRoiConfigurator.Configure(sdk, new(Roi: new(0, 0, 800, 602)), 3856, 2180, default);
        Assert.That(actual.SensorRoi, Is.EqualTo(new RegionOfInterest(0, 0, 800, 604)));
        sdk = new FakeSdk { RoundSize = (_, _) => (3856, 2180) };
        var ex = Assert.Throws<LuckyCaptureException>(() =>
            PlayerOneRoiConfigurator.Configure(sdk, new(Roi: new(0, 0, 800, 602)), 3856, 2180, default));
        Assert.That(ex!.Code, Is.EqualTo("INVALID_ROI"));
    }

    [Test]
    public void BinChangeReadsResetGeometryAndFullFrameResizesSafely() {
        var sdk = new FakeSdk { Geometry = new(1528, 790, 800, 600, 1) };
        var actual = PlayerOneRoiConfigurator.Configure(sdk, new(), 3856, 2180, default);
        Assert.That(actual.SensorRoi, Is.EqualTo(new RegionOfInterest(0, 0, 3856, 2180)));
        Assert.That(sdk.Writes, Is.EqualTo(new[] { "origin:0,0", "size:3856,2180" }));
        sdk.Writes.Clear();
        actual = PlayerOneRoiConfigurator.Configure(sdk, new(BinX: 2, BinY: 2, Roi: new(8, 8, 800, 600)), 3856, 2180, default);
        Assert.That(actual.SensorRoi, Is.EqualTo(new RegionOfInterest(8, 8, 800, 600)));
        Assert.That(sdk.Writes, Is.EqualTo(new[] { "bin:2", "size:400,300", "origin:4,4" }));
    }

    [Test]
    public void FatalSdkErrorDoesNotRetryGeometry() {
        var sdk = new FakeSdk { SizeError = POAErrors.POA_ERROR_NOT_OPENED };
        var ex = Assert.Throws<LuckyCaptureException>(() =>
            PlayerOneRoiConfigurator.Configure(sdk, new(Roi: new(0, 0, 800, 602)), 3856, 2180, default));
        Assert.That(ex!.Code, Is.EqualTo("CAMERA_NOT_CONNECTED"));
        Assert.That(sdk.Writes.Count, Is.EqualTo(1));
    }

    private sealed class FakeSdk : IPlayerOneRoiSdk {
        public PlayerOneRoiGeometry Geometry = new(0, 0, 3856, 2180, 1);
        public List<string> Writes { get; } = new();
        public Func<int, int, bool> AcceptSize = (_, _) => true;
        public Func<int, int, (int Width, int Height)> RoundSize = (w, h) => (w, h);
        public POAErrors SizeError = POAErrors.POA_OK;
        public PlayerOneRoiGeometry Read() => Geometry;
        public POAErrors SetBin(int bin) {
            Writes.Add($"bin:{bin}");
            Geometry = new(0, 0, 3856 / bin, 2180 / bin, bin);
            return POAErrors.POA_OK;
        }
        public POAErrors SetSize(int width, int height) {
            Writes.Add($"size:{width},{height}");
            if (SizeError != POAErrors.POA_OK) return SizeError;
            if (!AcceptSize(width, height)) return POAErrors.POA_ERROR_INVALID_ARGU;
            var size = RoundSize(width, height);
            if (Geometry.X + size.Width > 3856 / Geometry.Bin || Geometry.Y + size.Height > 2180 / Geometry.Bin)
                return POAErrors.POA_ERROR_INVALID_ARGU;
            Geometry = Geometry with { Width = size.Width, Height = size.Height };
            return POAErrors.POA_OK;
        }
        public POAErrors SetOrigin(int x, int y) {
            Writes.Add($"origin:{x},{y}");
            if (x + Geometry.Width > 3856 / Geometry.Bin || y + Geometry.Height > 2180 / Geometry.Bin)
                return POAErrors.POA_ERROR_INVALID_ARGU;
            Geometry = Geometry with { X = x, Y = y };
            return POAErrors.POA_OK;
        }
    }
}
