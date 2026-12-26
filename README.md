# JellyExport

A Jellyfin server plugin that re-encodes a movie or episode on the server and hands it to you as an MP4 download
with subtitles burned in, ready for offline watching. You choose codec, resolution and quality to trade size for
picture quality.

It adds **Export** below **Download** in the item menu of the web UI, **Export all** for series and seasons, and an
**Exports** page behind a button in the header.

## Requirements

- Jellyfin **12.4** with jellyfin-ffmpeg (included in the official packages)
- An Intel GPU with Quick Sync, already working in Jellyfin (AV1 encoding needs Arc or a recent Core Ultra iGPU)
- The [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) plugin, which adds
  the menu entry without changing files on disk

## Install

1. In the Jellyfin dashboard, add these two plugin repositories:
   - `https://www.iamparadox.dev/jellyfin/plugins/manifest.json` (File Transformation)
   - `https://github.com/MCmoderSD/JellyExport/releases/latest/download/manifest.json`
2. Install **File Transformation** and **JellyExport** from the catalog.
3. Restart Jellyfin, then reload the web page with **Ctrl+F5** (Cmd+Shift+R on a Mac). After a normal reload the
   browser can keep its cached page, and **Export** stays missing.
4. Open **Dashboard → Plugins → JellyExport** and check which encoders are reported as available.

Without the repository: unzip `JellyExport_<version>.zip` from the
[releases](https://github.com/MCmoderSD/JellyExport/releases) into a new folder `JellyExport` inside Jellyfin's plugin
directory (official Docker image: `/config/plugins/JellyExport/`). Delete that folder before you switch to the
repository.

## Use

Open the **⋮** menu of a movie or episode and choose **Export**. On the details page, the dialog takes over the
version, audio track and subtitle you selected there.

| Field | Choices |
| --- | --- |
| Resolution | Original, 1080p, 720p, 480p (never upscaled) |
| Audio format | AAC (160 kbit/s per channel up to stereo, 768 kbit/s for 5.1), AC3 640 kbit/s, or the original track unchanged if MP4 can hold it (AAC, AC3, EAC3, MP3, Opus, FLAC, ALAC). The original is preselected where possible; pick AAC for a smaller file |
| Subtitles | None, or one track burned into the picture (SRT, ASS, PGS, VobSub; embedded or external) |
| Codec | AV1, HEVC (H.265), AVC (H.264) (only those your GPU supports and the admin enabled) |
| Quality | **Original bitrate**: the video is encoded again at about the source's bitrate, preselected when Jellyfin knows it. Or **CQ** (Quick Sync): lower looks better and gives a larger file |

While the tab stays open a single export downloads by itself when it is done.

**Original bitrate** is a variable bitrate (average, not constant) that aims at the source's video bitrate, with a peak
of twice the target and a buffer of four times the target. The result can land a few percent above or below the source.
It ignores the admin's CQ limits. It is not a copy: the picture is encoded again and loses a little,
and AVC needs more bitrate than AV1 or HEVC to look as good. Converted audio, especially from a lossless track, can
still make the file smaller. Use CQ for smaller files. In
**Export all**, episodes without a known bitrate are encoded with CQ.

Every export uses Quick Sync's best quality preset (`veryslow`), which takes longer and gives slightly smaller files,
and up to 7 B-frames for better compression. Keyframes come every 250 frames (about 10 s at 24 fps). Scaling down uses
Lanczos.
AV1 and HEVC are always 10 bit, also for 8 bit sources. Frame rate, color range and color tags stay as in the source.

### Export all

Choose **Export all** in the menu of a series or season. Every episode you may download is queued with the same
settings. Tracks are picked by language, because their numbers differ between episodes: an episode without the chosen
audio language uses its default track, and one without the chosen subtitle gets none (full subtitles never replace
forced ones). Files are named `8. Title` for a season and `S02E08 - Title` for a series.

### Exports page

As soon as you have exports, a button left of SyncPlay opens the page. It shows the queue, the progress and the
finished files with **Download**, **Download all** per series or season, **Cancel remaining** and **Delete all**.
Episodes are not downloaded automatically; with **Download all** the browser may ask once whether to allow several
files.

### HDR

HDR10, HLG and Dolby Vision with an HDR10 or HLG base layer stay HDR with AV1 and HEVC, including mastering display
and light level information. AVC and Dolby Vision profile 5 are converted to SDR. Dynamic metadata (HDR10+, Dolby
Vision) is not kept. Burned-in subtitles are lowered to the brightness of SDR white.

## Settings

Per encoder: enabled, minimum, maximum and default CQ. Globally, where 0 switches a limit off:

| Limit | Default | With 0 |
| --- | --- | --- |
| Exports running at the same time | 1 | every queued export starts at once (up to 2 GB of RAM each) |
| Queued or running exports per user (an **Export all** counts as one) | 0 | no limit |
| Hours finished files are kept (1 to 720, Jellyfin's cache cleanup deletes older files) | 24 | not possible |
| Storage for finished files (GB), at most the free disk space minus 10 GB plus what exports use | 120 | no limit but the free disk space |

While the storage is used up or less than 10 GB of disk space are free, queued exports wait. Single exports are started
before the episodes of an **Export all**. **Delete all exports** on the settings page cancels and deletes the exports of
all users.
Saved settings keep their values when the plugin is updated.

## Access control

- Only users with Jellyfin's **download** right can export, and only items they can see. This is checked by the server
  on every request, including the download itself.
- A download link carries a random token for exactly one file. It stays valid until the file is deleted, so that
  interrupted downloads can resume. Treat it like the file.
- Hiding the menu entry in apps and in TV or mobile layouts is cosmetic.

## Limitations

- Desktop web browsers only.
- A 4K export needs about 2 GB of RAM for ffmpeg; exporting at 1080p is much faster and lighter.
- Re-encoded audio has at most 5.1 channels; 7.1 is mixed down.
- **Original bitrate** relies on Jellyfin's media info. MKV files without statistics tags only give an estimate, which
  can be far too high with lossless audio (a test file showed 5.9 instead of 2.0 Mbit/s).
- AC3 does not play everywhere: some browsers may stay silent (e.g. Firefox), and new devices or clean installs of
  Windows 11 24H2 or later may lack the decoder. AAC is the safe choice.
- The export is not guaranteed to be smaller than the original, especially if the source is already efficient (AV1 or a
  low-bitrate H.265). Export one episode at a few CQ values, compare, and set the defaults on the settings page.
- The encoder settings were measured on an Arc B390; the Arc A380 is untested.
- Intel Quick Sync only; no other hardware and no software encoding.
- Decoding, scaling and subtitles run on the CPU; only the encoding runs on the GPU.
- The queue lives in memory: a server restart cancels running exports and deletes all finished files.
- The storage limit and the free disk space are checked before an export starts, so a running export can exceed them.
- After a Jellyfin update the menu entry can be missing until File Transformation supports the new version. The menu
  entries, the header button and the dialogs rely on the web client's markup, which updates can change.
- Tested on Windows 11 (Intel Arc B390) with generated media and three anime episodes (AV1 sources, PGS and ASS
  subtitles). The Linux device setup is covered by unit tests only. External VobSub (`.idx`/`.sub`) and Dolby Vision
  sources have not been run at all.

## Build

Needs the .NET 10 SDK.

```sh
dotnet test
dotnet publish Jellyfin.Plugin.JellyExport -c Release -o artifacts/publish
```

To release, set the version in `build.yaml` and `Directory.Build.props`, update the changelog in `build.yaml`, and push
a tag such as `v0.1.0`. The workflow builds the zip and the repository manifest and publishes them as a GitHub release.

## License

[GPL-3.0](LICENSE)
