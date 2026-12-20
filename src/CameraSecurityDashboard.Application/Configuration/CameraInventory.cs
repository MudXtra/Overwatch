using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>Whether the runtime composes its camera surfaces from the legacy projection or the saved inventory.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CameraMonitoringMode>))]
public enum CameraMonitoringMode
{
    /// <summary>The installed behavior: compiled registry definitions plus legacy Ring stream options.</summary>
    Legacy,

    /// <summary>The saved camera inventory owns identity and role bindings. Selecting this is a later explicit opt-in.</summary>
    Inventory,
}

/// <summary>
/// One configured camera: a stable opaque identity plus optional Home Assistant role references. Every role is
/// optional — a snapshot-only, offline or not-yet-bound camera is a valid inventory member, and capability comes
/// from which references exist, never from a vendor enum. Construction validates untrusted documents, so a
/// deserialized camera is always structurally sound.
/// </summary>
public sealed record InventoryCamera
{
    private const int MaxIdLength = 64;
    private const int MaxDisplayNameLength = 80;
    private const int MaxDisplayOrder = 9999;
    private const int MaxEntityReferenceLength = 255;

    /// <summary>The Home Assistant domain that may serve the snapshot and live media roles.</summary>
    public const string MediaEntityDomain = "camera";

    /// <summary>The Home Assistant domain that may serve the motion, person and vehicle event roles.</summary>
    public const string EventEntityDomain = "binary_sensor";

    public InventoryCamera(
        string id,
        string displayName,
        int displayOrder,
        bool enabled,
        string? snapshotEntityId = null,
        string? liveEntityId = null,
        string? motionEntityId = null,
        string? personEntityId = null,
        string? vehicleEntityId = null,
        string? doorbellEntityId = null)
    {
        Id = ValidateId(id);
        DisplayName = ValidateDisplayName(displayName);
        DisplayOrder = displayOrder is >= 0 and <= MaxDisplayOrder
            ? displayOrder
            : throw new ArgumentOutOfRangeException(nameof(displayOrder), displayOrder,
                $"The display order must be between 0 and {MaxDisplayOrder}.");
        Enabled = enabled;
        SnapshotEntityId = ValidateOptionalReference(snapshotEntityId, MediaEntityDomain, nameof(snapshotEntityId));
        LiveEntityId = ValidateOptionalReference(liveEntityId, MediaEntityDomain, nameof(liveEntityId));
        MotionEntityId = ValidateOptionalReference(motionEntityId, EventEntityDomain, nameof(motionEntityId));
        PersonEntityId = ValidateOptionalReference(personEntityId, EventEntityDomain, nameof(personEntityId));
        VehicleEntityId = ValidateOptionalReference(vehicleEntityId, EventEntityDomain, nameof(vehicleEntityId));
        DoorbellEntityId = ValidateOptionalReference(doorbellEntityId, EventEntityDomain, nameof(doorbellEntityId));
    }

    /// <summary>Stable opaque identifier; survives display renames and entity re-pointing.</summary>
    public string Id { get; }

    /// <summary>Owner-chosen display name.</summary>
    public string DisplayName { get; }

    /// <summary>Position of this camera in the owner-chosen ordering.</summary>
    public int DisplayOrder { get; }

    /// <summary>Whether this camera participates in monitoring.</summary>
    public bool Enabled { get; }

    /// <summary>Optional Home Assistant camera entity serving still snapshots.</summary>
    public string? SnapshotEntityId { get; }

    /// <summary>Optional Home Assistant camera entity serving the live stream.</summary>
    public string? LiveEntityId { get; }

    /// <summary>Optional Home Assistant binary sensor reporting generic motion.</summary>
    public string? MotionEntityId { get; }

    /// <summary>Optional Home Assistant binary sensor reporting person detection.</summary>
    public string? PersonEntityId { get; }

    /// <summary>Optional Home Assistant binary sensor reporting vehicle detection.</summary>
    public string? VehicleEntityId { get; }

    /// <summary>Optional Home Assistant binary sensor reporting a doorbell press (schema 3 and later documents).</summary>
    public string? DoorbellEntityId { get; }

    /// <summary>The event-role references this camera claims; used to detect ambiguous cross-camera ownership.</summary>
    internal IEnumerable<string> EventEntityReferences
    {
        get
        {
            if (MotionEntityId is not null) yield return MotionEntityId;
            if (PersonEntityId is not null) yield return PersonEntityId;
            if (VehicleEntityId is not null) yield return VehicleEntityId;
            if (DoorbellEntityId is not null) yield return DoorbellEntityId;
        }
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a well-formed Home Assistant entity reference in the required domain,
    /// using the same shape the legacy media path accepts (<c>domain.object_id</c> of lowercase letters, digits and
    /// underscores) plus a length bound for untrusted documents.
    /// </summary>
    public static bool IsValidEntityReference(string value, string requiredDomain)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrEmpty(requiredDomain);
        if (value.Length > MaxEntityReferenceLength || value.Length <= requiredDomain.Length + 1)
        {
            return false;
        }

        if (!value.StartsWith(requiredDomain, StringComparison.Ordinal) || value[requiredDomain.Length] != '.')
        {
            return false;
        }

        for (var index = requiredDomain.Length + 1; index < value.Length; index++)
        {
            if (value[index] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static string ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var shapeIsValid = id.Length <= MaxIdLength && id[0] != '-' && id[^1] != '-';
        for (var index = 0; shapeIsValid && index < id.Length; index++)
        {
            shapeIsValid = id[index] is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-';
        }

        return shapeIsValid
            ? id
            : throw new ArgumentException(
                $"A camera id must be 1-{MaxIdLength} lowercase letters, digits or interior hyphens.", nameof(id));
    }

    private static string ValidateDisplayName(string displayName)
    {
        ArgumentException.ThrowIfNullOrEmpty(displayName);
        var shapeIsValid = displayName.Length <= MaxDisplayNameLength
            && !char.IsWhiteSpace(displayName[0])
            && !char.IsWhiteSpace(displayName[^1]);
        for (var index = 0; shapeIsValid && index < displayName.Length; index++)
        {
            shapeIsValid = !char.IsControl(displayName[index]);
        }

        return shapeIsValid
            ? displayName
            : throw new ArgumentException(
                $"A camera display name must be 1-{MaxDisplayNameLength} printable characters without surrounding whitespace.",
                nameof(displayName));
    }

    private static string? ValidateOptionalReference(string? value, string requiredDomain, string parameterName) =>
        value is null || IsValidEntityReference(value, requiredDomain)
            ? value
            : throw new ArgumentException(
                $"'{value}' is not a valid {requiredDomain} entity reference.", parameterName);
}

/// <summary>
/// The saved camera inventory. An explicit empty inventory is a valid zero-camera state, distinct from the absent
/// inventory of a legacy document, and never falls back to the compiled eight-camera registry. The camera count is
/// bounded only to keep untrusted documents finite; it is far above any supported layout and is not a product cap.
/// </summary>
public sealed record CameraInventory
{
    private const int MaxCameras = 64;

    public CameraInventory(IReadOnlyList<InventoryCamera> cameras)
    {
        ArgumentNullException.ThrowIfNull(cameras);
        if (cameras.Count > MaxCameras)
        {
            throw new ArgumentException(
                $"A camera inventory holds at most {MaxCameras} cameras.", nameof(cameras));
        }

        var copy = new InventoryCamera[cameras.Count];
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var eventOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < cameras.Count; index++)
        {
            var camera = cameras[index]
                ?? throw new ArgumentException("A camera inventory entry is null.", nameof(cameras));
            if (!identifiers.Add(camera.Id))
            {
                throw new ArgumentException($"Duplicate camera id '{camera.Id}'.", nameof(cameras));
            }

            foreach (var reference in camera.EventEntityReferences)
            {
                // One sensor may feed several roles of one camera, but it can never silently feed two camera
                // identities: event attribution would become ambiguous.
                if (eventOwners.TryGetValue(reference, out var owner) && owner != camera.Id)
                {
                    throw new ArgumentException(
                        $"Event entity '{reference}' is claimed by cameras '{owner}' and '{camera.Id}'.",
                        nameof(cameras));
                }

                eventOwners[reference] = camera.Id;
            }

            copy[index] = camera;
        }

        Cameras = new ReadOnlyCollection<InventoryCamera>(copy);
    }

    /// <summary>The configured cameras.</summary>
    public IReadOnlyList<InventoryCamera> Cameras { get; }
}
