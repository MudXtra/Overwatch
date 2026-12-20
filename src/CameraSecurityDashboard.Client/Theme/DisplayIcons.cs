namespace CameraSecurityDashboard.Client.Theme;

/// <summary>A header glyph: a stable id and the SVG path data (24 x 24 view box) that draws it.</summary>
public sealed record DisplayGlyph(string Id, string PathData);

/// <summary>
/// Maps the icon id the server sends with the display name (<c>mdi:&lt;name&gt;</c>) to an in-app glyph.
/// </summary>
/// <remarks>
/// The four path strings are the <c>d</c> attributes of the Material Design Icons files vendored, unmodified, in
/// <c>wwwroot/vendor/mdi-7.4.47/</c> (Templarian/MaterialDesign-SVG, tag v7.4.47; Pictogrammers Free License, icons
/// Apache-2.0). That folder's PROVENANCE.md records the tag, the commit and the SHA-256 of every file, and the client
/// tests compare these constants with the files. An id this table does not know resolves to <see cref="FallbackId"/>,
/// a plain ring-and-dot glyph drawn for this app, so an unexpected server value can never break the header.
/// </remarks>
public static class DisplayIcons
{
    public const string FallbackId = "fallback";

    private static readonly DisplayGlyph EyeCircle = new(
        "mdi:eye-circle",
        "M12,9.5A2.5,2.5 0 0,0 9.5,12A2.5,2.5 0 0,0 12,14.5A2.5,2.5 0 0,0 14.5,12A2.5,2.5 0 0,0 12,9.5M12,13A1,1 0 0,1 11,12A1,1 0 0,1 12,11A1,1 0 0,1 13,12A1,1 0 0,1 12,13M12,9.5A2.5,2.5 0 0,0 9.5,12A2.5,2.5 0 0,0 12,14.5A2.5,2.5 0 0,0 14.5,12A2.5,2.5 0 0,0 12,9.5M12,13A1,1 0 0,1 11,12A1,1 0 0,1 12,11A1,1 0 0,1 13,12A1,1 0 0,1 12,13M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M12,16C9.37,16 7,14.43 6,12C7.38,8.69 11.19,7.12 14.5,8.5C16.08,9.16 17.34,10.42 18,12C17,14.43 14.63,16 12,16M12,9.5A2.5,2.5 0 0,0 9.5,12A2.5,2.5 0 0,0 12,14.5A2.5,2.5 0 0,0 14.5,12A2.5,2.5 0 0,0 12,9.5M12,13A1,1 0 0,1 11,12A1,1 0 0,1 12,11A1,1 0 0,1 13,12A1,1 0 0,1 12,13Z");

    private static readonly DisplayGlyph DoorbellVideo = new(
        "mdi:doorbell-video",
        "M14 15C14 16.11 13.11 17 12 17S10 16.11 10 15 10.9 13 12 13 14 13.9 14 15M18 4V20C18 21.1 17.11 22 16 22H8C6.9 22 6 21.11 6 20V4C6 2.9 6.9 2 8 2H16C17.11 2 18 2.9 18 4M10.5 7C10.5 7.83 11.17 8.5 12 8.5S13.5 7.83 13.5 7 12.83 5.5 12 5.5 10.5 6.17 10.5 7M16 10H8V20H16V10Z");

    private static readonly DisplayGlyph Owl = new(
        "mdi:owl",
        "M12,16C12.56,16.84 13.31,17.53 14.2,18L12,20.2L9.8,18C10.69,17.53 11.45,16.84 12,16M17,11.2A2,2 0 0,0 15,13.2A2,2 0 0,0 17,15.2A2,2 0 0,0 19,13.2C19,12.09 18.1,11.2 17,11.2M7,11.2A2,2 0 0,0 5,13.2A2,2 0 0,0 7,15.2A2,2 0 0,0 9,13.2C9,12.09 8.1,11.2 7,11.2M17,8.7A4,4 0 0,1 21,12.7A4,4 0 0,1 17,16.7A4,4 0 0,1 13,12.7A4,4 0 0,1 17,8.7M7,8.7A4,4 0 0,1 11,12.7A4,4 0 0,1 7,16.7A4,4 0 0,1 3,12.7A4,4 0 0,1 7,8.7M2.24,1C4,4.7 2.73,7.46 1.55,10.2C1.19,11 1,11.83 1,12.7A6,6 0 0,0 7,18.7C7.21,18.69 7.42,18.68 7.63,18.65L10.59,21.61L12,23L13.41,21.61L16.37,18.65C16.58,18.68 16.79,18.69 17,18.7A6,6 0 0,0 23,12.7C23,11.83 22.81,11 22.45,10.2C21.27,7.46 20,4.7 21.76,1C19.12,3.06 15.36,4.69 12,4.7C8.64,4.69 4.88,3.06 2.24,1Z");

    private static readonly DisplayGlyph ShieldHome = new(
        "mdi:shield-home",
        "M11,13H13V16H16V11H18L12,6L6,11H8V16H11V13M12,1L21,5V11C21,16.55 17.16,21.74 12,23C6.84,21.74 3,16.55 3,11V5L12,1Z");

    // Original geometry, not part of the vendored set: an outer ring and a centre dot, wound so that the default
    // non-zero fill rule leaves the ring's inside empty.
    private static readonly DisplayGlyph Fallback = new(
        FallbackId,
        "M12,2A10,10 0 1,1 12,22A10,10 0 1,1 12,2ZM12,4A8,8 0 1,0 12,20A8,8 0 1,0 12,4ZM12,9A3,3 0 1,1 12,15A3,3 0 1,1 12,9Z");

    /// <summary>Returns the glyph for <paramref name="id"/>, or the neutral fallback for anything unknown.</summary>
    public static DisplayGlyph Resolve(string? id) => id switch
    {
        "mdi:eye-circle" => EyeCircle,
        "mdi:doorbell-video" => DoorbellVideo,
        "mdi:owl" => Owl,
        "mdi:shield-home" => ShieldHome,
        _ => Fallback,
    };
}
