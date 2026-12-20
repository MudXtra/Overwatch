# Browser HLS fixtures

`init.mp4`, `segment0.m4s`, `segment1.m4s`, `segment2.m4s`, and `live.m3u8` are a local synthetic fMP4 HLS sample for the browser fixture.

The init segment is a 160x90 H.264 file written by ffmpeg (`Lavf`) and libx264 (`Lavc`). It carries no camera name, location, or device identifier. The playlist points only at `/fixture-hls/` paths served by the test host. These files are not Home Assistant media and not a recording from a camera.
