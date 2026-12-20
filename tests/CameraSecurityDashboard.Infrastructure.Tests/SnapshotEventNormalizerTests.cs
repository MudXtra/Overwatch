using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Infrastructure.HomeAssistant;

namespace CameraSecurityDashboard.Infrastructure.Tests;

/// <summary>
/// The snapshot-driven event normalizer resolves exactly what the accepted fixed map always did when given the
/// legacy world, and its sequence continues across snapshot publications so re-binding cameras never resets or
/// forks event ordering or attribution.
/// </summary>
public sealed class SnapshotEventNormalizerTests
{
    private sealed class MutableSnapshotSource(EffectiveCameraSnapshot initial) : IEffectiveCameraSnapshotSource
    {
        public EffectiveCameraSnapshot Current { get; set; } = initial;
    }

    private static EffectiveCameraSnapshot LegacyWorldFromAcceptedMap()
    {
        // Every registry camera is in the world — sample-camera-05 carries no event binding and must still count.
        var cameras = CameraRegistry.CreateDefault()
            .Select((definition, index) => new EffectiveCamera(
                definition.Id, definition.Id, index, Enabled: true,
                PrimaryEligible: false, IsDefaultPrimary: false, PersistentLive: false, CameraLiveAccess.None,
                null, null, null, null,
                HomeAssistantEventNormalizer.AcceptedEventBindings
                    .Where(binding => binding.Value.CameraId == definition.Id)
                    .ToDictionary(binding => binding.Key, binding => binding.Value.Activity, StringComparer.Ordinal)))
            .ToArray();
        return new(1, 1, CameraMonitoringMode.Legacy, cameras);
    }

    [Fact]
    public void SnapshotDrivenResolutionMatchesTheAcceptedLegacyMapExactly()
    {
        var accepted = HomeAssistantEventNormalizer.CreateAccepted();
        var snapshotDriven = HomeAssistantEventNormalizer.CreateFromSnapshots(
            new MutableSnapshotSource(LegacyWorldFromAcceptedMap()));
        var occurredAt = DateTimeOffset.UnixEpoch;

        foreach (var binding in HomeAssistantEventNormalizer.AcceptedEventBindings)
        {
            var expected = accepted.Prepare(binding.Key, true, occurredAt);
            var actual = snapshotDriven.Prepare(binding.Key, true, occurredAt);
            Assert.NotNull(expected);
            Assert.NotNull(actual);
            Assert.Equal((expected.CameraId, expected.Activity), (actual.CameraId, actual.Activity));
            Assert.Null(snapshotDriven.Prepare(binding.Key, false, occurredAt));
        }

        Assert.Null(snapshotDriven.Prepare("binary_sensor.never_bound", true, occurredAt));
        Assert.Equal(accepted.CameraCount, snapshotDriven.CameraCount);
    }

    [Fact]
    public void SequenceContinuesAcrossSnapshotPublications()
    {
        var source = new MutableSnapshotSource(new EffectiveCameraSnapshot(
            1, 1, CameraMonitoringMode.Inventory,
            [new("porch", "Porch", 0, true, false, false, false, CameraLiveAccess.None, null, null, null, null,
                new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)
                {
                    ["binary_sensor.porch_motion"] = SecurityActivity.GenericMotion,
                })]));
        var normalizer = HomeAssistantEventNormalizer.CreateFromSnapshots(source);
        var occurredAt = DateTimeOffset.UnixEpoch;

        var first = normalizer.Normalize("binary_sensor.porch_motion", true, occurredAt);
        Assert.NotNull(first);
        Assert.Equal((1L, "porch"), (first.Sequence, first.CameraId));

        // A publication swaps the world: the old entity unbinds, a new one binds, and the sequence keeps counting.
        source.Current = new(2, 2, CameraMonitoringMode.Inventory,
            [new("porch", "Porch", 0, true, false, false, false, CameraLiveAccess.None, null, null, null, null,
                new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)
                {
                    ["binary_sensor.porch_new_motion"] = SecurityActivity.Person,
                })]);
        Assert.Null(normalizer.Normalize("binary_sensor.porch_motion", true, occurredAt));
        var second = normalizer.Normalize("binary_sensor.porch_new_motion", true, occurredAt);
        Assert.NotNull(second);
        Assert.Equal((2L, "porch", SecurityActivity.Person), (second.Sequence, second.CameraId, second.Activity));
        Assert.Equal(1, normalizer.CameraCount);
    }
}
