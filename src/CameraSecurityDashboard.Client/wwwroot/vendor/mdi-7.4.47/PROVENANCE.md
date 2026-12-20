# Material Design Icons 7.4.47 (four icons)

Pictogrammers Free License: the icons are Apache-2.0 (`LICENSE` here is the unmodified upstream file).

Source: https://github.com/Templarian/MaterialDesign-SVG, tag `v7.4.47` (commit `9e04201d4557e729822fb57f62a316c3dea1d4a8`), files `svg/eye-circle.svg`, `svg/doorbell-video.svg`, `svg/owl.svg`, `svg/shield-home.svg` and `LICENSE`. Fetched with curl from raw.githubusercontent.com and stored byte for byte. SHA-256:

- `eye-circle.svg`: f4b71de6555f9df54dfc716bfb01e91d20680f5ccffb1ba2ecf7046afd3b0550
- `doorbell-video.svg`: a9cb8b627ff81d53623069d3980b685f776f859ce0d1675a8529099d5771ed27
- `owl.svg`: a83e84013044845ba4129a60a5a9c46f85120b8da7a47374a6e9ac53138a3d16
- `shield-home.svg`: 92dba7143b285edad134dbcb4c455e5ae7914983b146d8193ad372df8a3d866d
- `LICENSE`: f3bc8715bad84b26396bb42d2abd11f919cf58163be158eab79ecbaabf84cdf2

Used for the in-app header icon of the Home Assistant app option `display_name` (Overwatch `mdi:eye-circle`, Porch Patrol `mdi:doorbell-video`, Night Owl `mdi:owl`, Security `mdi:shield-home`). `Theme/DisplayIcons.cs` embeds each file's `d` attribute verbatim as a C# constant, so nothing is requested at runtime and no dependency is added; the client tests compare those constants and the hashes above with these files. The neutral fallback glyph for an unknown icon id is original geometry and is not part of this set.
