# LUMOS-App-Recorder

Voice and audio recording application for [LUMOS](https://github.com/Open-System-Query/lumos).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Recorder" width="280" />
</p>

---

## Features

- Records mono or stereo 48 kHz WAV audio with live waveform level metering and multi-microphone profile selection when supported by the device audio HAL.
- Applies the LUMOS audio DSP pipeline (optional raw capture toggle supported).
- Plays back, renames, and deletes saved recordings.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `recorder` |
| **Category** | Media |
| **Permissions** | `hardware.audio`, `storage.media` |
| **SDK Services** | `Audio`, `Display`, `System` |

## Storage

- `/data/lumos/Recordings/`: saved WAV audio recordings

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Recorder/LUMOS.App.Recorder.csproj -c Release

# Package and install over USB
ldb pack . ./recorder.lumos
ldb install ./recorder.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
