using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CameraSecurityDashboard.Server.Media;

// References are issued only by a validated HA manifest, never accepted as arbitrary browser URLs.
public sealed partial class HlsManifestBroker
{
    private int _maximumSessions;

    public HlsManifestBroker(int maximumSessions = 8) => _maximumSessions = maximumSessions > 0 ? maximumSessions : 8;

    /// <summary>Applies the camera count a newly published world allows; existing sessions are never cut here.</summary>
    public void UpdateMaximumSessions(int maximumSessions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSessions, 1);
        lock (_gate)
        {
            _maximumSessions = maximumSessions;
        }
    }

    private const int MaximumResources = 256;
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, string>> _sessions = new(StringComparer.Ordinal);

    [GeneratedRegex("^/api/hls/[a-zA-Z0-9]+/(master_playlist\\.m3u8|playlist\\.m3u8|init\\.mp4|segment/[0-9]+(\\.[0-9]+)?\\.m4s)$")]
    internal static partial Regex ResourcePattern();
    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex UriPattern();

    /// <param name="pathBase">The ingress prefix the browser reached this app under (<c>Request.PathBase</c>, empty at the origin root).</param>
    public string Rewrite(string sessionId, string manifestPath, string manifest, PathString pathBase)
    {
        if (!ResourcePattern().IsMatch(manifestPath) || !manifest.StartsWith("#EXTM3U", StringComparison.Ordinal) ||
            manifest.Length > 256 * 1024) throw new InvalidDataException("Invalid Home Assistant HLS manifest.");
        var root = manifestPath[..(manifestPath.IndexOf('/', "/api/hls/".Length) + 1)];
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var resources))
            {
                if (_sessions.Count >= _maximumSessions) throw new InvalidOperationException("HLS session capacity exhausted.");
                resources = new(StringComparer.Ordinal);
                _sessions.Add(sessionId, resources);
            }
            // Validate all references before registering any resource from this response.
            var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
            string Register(string reference)
            {
                if (reference.StartsWith("//", StringComparison.Ordinal) || reference.Contains('%') ||
                    reference.Contains('\\') || reference.Split('/').Contains("..", StringComparer.Ordinal) ||
                    Uri.TryCreate(reference, UriKind.Absolute, out _)) throw new InvalidDataException("HLS reference escaped the upstream stream.");
                var resolved = new Uri(new Uri("http://hls.invalid" + manifestPath), reference).AbsolutePath;
                if (!resolved.StartsWith(root, StringComparison.Ordinal) || !ResourcePattern().IsMatch(resolved) ||
                    reference.Contains('?') || reference.Contains('#')) throw new InvalidDataException("HLS reference is not allowlisted.");
                var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resolved)));
                replacements[key] = resolved;
                return $"{pathBase}/api/v1/media/sessions/{sessionId}/assets/{key}";
            }
            var lines = manifest.Replace("\r", "", StringComparison.Ordinal).Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.Length == 0) continue;
                if (line.StartsWith('#')) lines[index] = UriPattern().Replace(line, match => "URI=\"" + Register(match.Groups[1].Value) + "\"");
                else lines[index] = Register(line);
            }
            if (replacements.Count > MaximumResources)
                throw new InvalidOperationException("HLS response resource capacity exhausted.");
            // A moving live window must not exhaust its session after 256 historical segments.
            // Keep current references and a bounded recent tail for in-flight player requests.
            var excess = resources.Keys.Union(replacements.Keys).Count() - MaximumResources;
            foreach (var key in resources.Keys.Where(key => !replacements.ContainsKey(key)).Take(Math.Max(0, excess)).ToArray())
                resources.Remove(key);
            foreach (var item in replacements)
            {
                resources.Remove(item.Key);
                resources[item.Key] = item.Value;
            }
            return string.Join('\n', lines);
        }
    }

    public bool TryResolve(string sessionId, string resourceId, out string? path)
    {
        lock (_gate)
        {
            path = null;
            return _sessions.TryGetValue(sessionId, out var resources) && resources.TryGetValue(resourceId, out path);
        }
    }

    public int ResourceCount(string sessionId)
    {
        lock (_gate) return _sessions.TryGetValue(sessionId, out var resources) ? resources.Count : 0;
    }

    public void Release(string sessionId)
    {
        lock (_gate) _sessions.Remove(sessionId);
    }

    public void RemoveInactive(Func<string, bool> active)
    {
        lock (_gate)
        {
            foreach (var sessionId in _sessions.Keys.Where(key => !active(key)).ToArray()) _sessions.Remove(sessionId);
        }
    }
}
