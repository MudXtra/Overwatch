using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Server.Media;

namespace CameraSecurityDashboard.Server.Setup;

/// <summary>
/// One Home Assistant entity an administrator may pick a camera role reference from: the validated identifier,
/// its friendly name, domain, whether the entity currently reports an available state, and the allowlisted
/// device-class hint. Never raw attributes, URLs, tokens or service payloads.
/// </summary>
public sealed record DiscoveredEntity(string EntityId, string Name, string Domain, bool Available, string? DeviceClass);

/// <summary>A bounded discovery read; <see cref="Truncated"/> says the source held more than the bound.</summary>
public sealed record EntityDiscoveryResult(IReadOnlyList<DiscoveredEntity> Entities, bool Truncated);

/// <summary>
/// Explicit, read-only Home Assistant entity metadata for the admin role pickers. A listing never fetches
/// media, starts a stream, wakes a camera or calls any service; <c>null</c> means Home Assistant could not be
/// reached, which callers must surface instead of fabricating validation.
/// </summary>
public interface IHomeAssistantEntityDiscovery
{
    ValueTask<EntityDiscoveryResult?> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads <c>GET states</c> once through the existing supervisor-authorized Home Assistant client and projects
/// the bounded safe metadata subset for the camera and binary_sensor domains. Only four values ever leave a
/// state object: the shape-validated entity id, a control-character-free bounded friendly name, the availability
/// of the reported state, and a strictly shaped device class. Everything else in the payload is dropped unread.
/// </summary>
public sealed class HomeAssistantEntityDiscovery(HttpClient client) : IHomeAssistantEntityDiscovery
{
    /// <summary>Entities returned per listing; far above any supported layout, finite for untrusted installs.</summary>
    public const int MaximumEntities = 400;

    private const int MaximumResponseBytes = 8 * 1024 * 1024;
    private const int MaximumNameLength = 80;
    private const int MaximumDeviceClassLength = 32;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] Domains = [InventoryCamera.MediaEntityDomain, InventoryCamera.EventEntityDomain];

    public async ValueTask<EntityDiscoveryResult?> ListAsync(CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ListTimeout);
        try
        {
            using var response = await client.GetAsync("states", HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await HomeAssistantMediaCommands.ReadBoundedAsync(response.Content, MaximumResponseBytes, bounded.Token);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind is not JsonValueKind.Array)
            {
                return null;
            }

            var entities = new List<DiscoveredEntity>();
            var truncated = false;
            foreach (var state in document.RootElement.EnumerateArray())
            {
                if (Project(state) is not { } entity)
                {
                    continue;
                }

                if (entities.Count == MaximumEntities)
                {
                    truncated = true;
                    break;
                }

                entities.Add(entity);
            }

            entities.Sort((left, right) => string.CompareOrdinal(left.EntityId, right.EntityId));
            return new(entities, truncated);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private static DiscoveredEntity? Project(JsonElement state)
    {
        if (state.ValueKind is not JsonValueKind.Object ||
            !state.TryGetProperty("entity_id", out var idElement) || idElement.ValueKind is not JsonValueKind.String)
        {
            return null;
        }

        var entityId = idElement.GetString()!;
        var domain = Domains.FirstOrDefault(candidate => InventoryCamera.IsValidEntityReference(entityId, candidate));
        if (domain is null)
        {
            return null;
        }

        var available = state.TryGetProperty("state", out var stateElement) &&
            stateElement.ValueKind is JsonValueKind.String &&
            stateElement.GetString() is not ("unavailable" or "unknown");
        string? name = null;
        string? deviceClass = null;
        if (state.TryGetProperty("attributes", out var attributes) && attributes.ValueKind is JsonValueKind.Object)
        {
            if (attributes.TryGetProperty("friendly_name", out var friendly) && friendly.ValueKind is JsonValueKind.String)
            {
                name = BoundName(friendly.GetString()!);
            }

            if (attributes.TryGetProperty("device_class", out var deviceClassElement) &&
                deviceClassElement.ValueKind is JsonValueKind.String)
            {
                deviceClass = BoundDeviceClass(deviceClassElement.GetString()!);
            }
        }

        return new(entityId, name ?? entityId, domain, available, deviceClass);
    }

    private static string? BoundName(string value)
    {
        var builder = new System.Text.StringBuilder(Math.Min(value.Length, MaximumNameLength));
        foreach (var character in value)
        {
            if (builder.Length == MaximumNameLength)
            {
                break;
            }

            if (!char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var bounded = builder.ToString().Trim();
        return bounded.Length == 0 ? null : bounded;
    }

    private static string? BoundDeviceClass(string value)
    {
        if (value.Length is 0 or > MaximumDeviceClassLength)
        {
            return null;
        }

        foreach (var character in value)
        {
            if (character is not ((>= 'a' and <= 'z') or '_'))
            {
                return null;
            }
        }

        return value;
    }
}
