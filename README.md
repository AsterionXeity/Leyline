# Leyline
Virtual Audio Router, Dual-Bus Mixer & VST Host

[![Build & Publish Leyline Release](https://github.com/AsterionXeity/Leyline/actions/workflows/build-release.yml/badge.svg)](https://github.com/AsterionXeity/Leyline/actions/workflows/build-release.yml) < install the latest from  GitHub actions!

![Leyline's mixer: a strip per channel with its fader and meter, where you hear it, the buses it feeds, and mute, solo and effects; your listening device and the buses on the right](docs/images/mixer.png)

**Leyline** is a native Windows 10 & Windows 11 studio audio routing and mixing application inspired by Elgato Wave Link.


## Key Features

1. **Dual-Bus Studio Mixing (Monitor Mix & Stream Mix)**
   - Every input channel strip has independent **🎧 Monitor Mix** (personal headphones/speakers) and **📡 Stream Mix** (virtual broadcast output) faders, mute buttons, fader-link toggle, and real-time stereo L/R peak meters.
   - Built-in **Stream Mix WAV Recorder** (`My Documents\Leyline Recordings`).

2. **Virtual Audio Cables & App Routing (Windows 10 2004+ & 11)**
   - Each channel uses a Leyline virtual cable. Assigning an application (`Chrome`, `Spotify`, `Discord`, games, ...) to a channel routes its Windows output to the cable's playback side (`IAudioPolicyConfigFactory`), and Leyline records the cable's other side. Removing an app or channel restores it to the Windows default output.
   - **Process capture fallback**: channels without a cable capture their apps directly with `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`.

3. **Leyline Virtual Audio (no test signing)**
   - While Leyline runs, it plugs in a virtual USB sound card, **Leyline Virtual Audio**, with one device per cable, named like Elgato Wave Link's:
     - `System`, `Game`, `Browser`, `Music`, `Voice Chat` (Leyline Virtual Audio) — playback devices, one per channel
     - `Stream Apps (Leyline Virtual Audio)` — playback device for the OBS/Stream channel (OBS, Streamer.bot, ...)
     - `Stream Mix (Leyline Virtual Audio)` — the Stream Mix, for OBS to record
     - `Microphone (Leyline Virtual Audio)` — the Mic Rec mix (your processed mic), for Discord and other voice apps
     - `Discord Record (Leyline Virtual Audio)` — the Discord Record mix, for OBS to record on its own track
   - Leyline serves the sound card itself over USB/IP (`src/Leyline/VirtualAudio`) and attaches it with [usbip-win2](https://github.com/vadimgrn/usbip-win2), whose drivers are signed by Microsoft. Windows drives it with its own USB Audio 2.0 driver, so nothing needs test signing.
   - The devices exist while Leyline runs; when Leyline closes, apps routed to them fall back to the Windows default device.
   - 16-bit stereo at 48 kHz.

4. **VST2 / VST3 Hosting + Zero-Latency**
   - **Built-in Studio DSP Rack** on every channel strip & master bus:
     - **VoidGate**: Noise Gate
     - **VoidEQ**: 3-Band Studio Equalizer (100 Hz Low Shelf, 1.1 kHz Mid Peak, 8 kHz High Shelf) 16-band soon.
     - **VoidComp**: Studio Compressor
     - **VoidLimiter**: Limiter
   - **External 64-bit VST3 (`.vst3`) & VST2 (`.dll`) Host**:
     - Automatically scans `C:\Program Files\Common Files\VST3` and VST2 folders.
     - Hosts native plugin GUI editors plus a parameter slider rack.

## Installing

Download **`Leyline-Setup.exe`** from the [latest release](https://github.com/AsterionXeity/Leyline/releases) and run it. Setup also installs usbip-win2 (when it is missing) and removes Leyline's former test-signed driver (when present). Test signing is not needed.

The portable zip has no installer: on first launch Leyline offers to install usbip-win2 (one administrator approval). Settings → **Leyline Virtual Audio** shows the sound card's status and can reconnect it.

Uninstalling Leyline leaves usbip-win2 installed; remove it from Apps & features if nothing else uses it.

## Building

- **App**: `dotnet build src/Leyline/Leyline.csproj -c Debug -p:Platform=x64`
- **usbip-win2 installer**: the app bundles `redist/USBip-<version>-x64.exe` (not in git) as `Redist\usbip-win2-setup.exe`. CI downloads it from the usbip-win2 releases and checks its pinned SHA-256; for a local build, put it in `redist/` yourself, or install usbip-win2 directly.
- **Sound card test harness**: `prototypes/usbip-audio` serves the same cables without the app (`--loop` copies the first playback cable into the first recording cable, for latency tests).
- **Installer**: GitHub Actions (`.github/workflows/build-release.yml`) builds the app and `Leyline-Setup.exe` (Inno Setup, `installer/Leyline.iss`) for every push to `main` and every pull request, and attaches them to the run as an artifact.

## Publishing a release

Each working version gets its own GitHub release; a published version is never overwritten. Either:

- push a version tag: `git tag v2.0.1` then `git push origin v2.0.1`, or
- on GitHub, **Actions → Build & Publish Leyline Release → Run workflow**, and fill in **version** (for example `2.0.1`).

The release is published only if the app and the installer both build. A version that already has a release stops the run: pick the next number.

## Contributing

Bug reports, ideas and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md). Report security problems privately, as described in [SECURITY.md](SECURITY.md).

## License

Leyline is licensed under the [GNU General Public License v3.0](LICENSE).
