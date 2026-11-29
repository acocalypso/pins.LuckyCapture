using NUnit.Framework;

namespace PINS.LuckyCapture.Tests;

public class HardwareRoiReadbackTests {
    [Test]
    public async Task VerifiedEnclosingReadbackIsCroppedAndReportedOnEveryFrame() {
        var acquisition = new RoiAcquisition();
        var settings = new CaptureSettings(Roi: new(4, 4, 6, 2));
        var actual = new RegionOfInterest(2, 2, 12, 6);
        Task<AcquiredFrame> Acquire(CaptureSettings source, CancellationToken _) {
            Assert.That(source.Roi, Is.EqualTo(new RegionOfInterest(4, 4, 8, 2)));
            var pixels = Enumerable.Range(0, actual.Height).SelectMany(y => Enumerable.Range(0, actual.Width)
                .Select(x => (ushort)((y + actual.Y) * 16 + x + actual.X))).ToArray();
            return Task.FromResult(new AcquiredFrame(1, DateTimeOffset.UtcNow, actual.Width, actual.Height, 16, true, "RGGB",
                0, 0, 1, 1, actual, pixels));
        }
        for (var i = 0; i < 2; i++) {
            var frame = await acquisition.AcquireAsync(settings, 16, 12, true, Acquire,
                () => throw new AssertionException("Unexpected fallback"), default, 4, 2, true);
            Assert.That(acquisition.Mode, Is.EqualTo("hardware_crop"));
            Assert.That(frame.Roi, Is.EqualTo(settings.Roi));
            Assert.That(frame.Pixels, Is.EqualTo(new ushort[] { 68, 69, 70, 71, 72, 73, 84, 85, 86, 87, 88, 89 }));
            using var packet = FramePacket.Normalize(frame);
            Assert.That(packet.PixelFormat, Is.EqualTo("RGGB"));
        }
        actual = new(0, 2, 14, 6);
        var ex = Assert.ThrowsAsync<LuckyCaptureException>(() => acquisition.AcquireAsync(settings, 16, 12, true, Acquire,
            () => throw new AssertionException("Must not switch geometry after first frame"), default, 4, 2, true));
        Assert.That(ex!.Code, Is.EqualTo("FRAME_LAYOUT_CHANGED"));
    }
}
