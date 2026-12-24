# PopGun Unity SDK

Official **Unity 6000.3 LTS+** UPM package (`com.popgun.sdk`), client-side Rust FFI crates, and full standalone Space Arena Unity project source code for the **PopGun Multiplayer Engine** (protocol core `v2`, UDP default port `7777`).

Looking for Godot? See [`Open-Makers/popgun-godot-sdk`](https://github.com/Open-Makers/popgun-godot-sdk).

## What Is in This Repository

This repository publishes 100% of the client-side source code with zero obfuscation so every native plugin binary and the standalone Unity Space Arena project are inspectable and buildable from source:
- `crates/sdk-unity/` — C ABI (`popgun_unity`) native plugin bindings.
- `crates/{config,protocol,net,sim,spatial}/` — deterministic client-side simulation kernel, protocol codec, UDP transport, and spatial index.
- `crates/rules-{space,fps,moba,survival,test}/` — deterministic shared genre rulesets.
- `unity/Packages/com.popgun.sdk/` — Unity UPM package with C# P/Invoke bindings (`NativeBindings.cs`, `PopgunClient.cs`, `PopgunCoords.cs`) and unit tests.
- `unity/space-arena/` — complete standalone Unity 6000.3 LTS+ Space Arena project.
- `scripts/build-unity-sdk.sh` — one-command native library build and deterministic `.meta` generator.

## Prebuilt SDK Installation

### Unity Package (UPM)
Download `popgun-unity-sdk-v*.zip` from the [latest release](https://github.com/Open-Makers/popgun-unity-sdk/releases/latest) (current release: `v0.21.0`), extract `com.popgun.sdk` into your project's `Packages/` directory, and add `"com.popgun.sdk": "file:com.popgun.sdk"` to `Packages/manifest.json`.

### Homebrew Tap (Standalone Space Arena on macOS)
```bash
brew tap open-makers/popgun-unity https://github.com/Open-Makers/popgun-unity-sdk
brew install --cask popgun-arena-unity
```

For the Godot SDK and Godot demo games (`popgun-arena`, `galleon-blacktide`, `new-nassau`), see [`Open-Makers/popgun-godot-sdk`](https://github.com/Open-Makers/popgun-godot-sdk).

## Build from Source

### Prerequisites
- Rust stable toolchain (see `rust-toolchain.toml`)
- Unity 6000.3 LTS+

### 1. Run Deterministic Rust Tests
```bash
cargo test --workspace --locked
```

### 2. Build the Native Plugin & PluginImporter Metadata
```bash
./scripts/build-unity-sdk.sh --release
```

On macOS, pass `--universal` to build a fat `arm64` + `x86_64` `libpopgun_unity.dylib`. The script installs the native library and its deterministic `.meta` file into `unity/Packages/com.popgun.sdk/Runtime/Plugins/`.

### 3. Open in Unity 6000.3 LTS+
Open `unity/space-arena` in Unity Hub (Unity 6000.3 LTS+) and enter Play Mode or build a standalone player.

## Verification

Every release includes `SHA256SUMS.txt` covering the Unity SDK package and standalone macOS player archives:
```bash
sha256sum --ignore-missing -c SHA256SUMS.txt
shasum -a 256 --ignore-missing -c SHA256SUMS.txt
```

## License & Third-Party Assets

All source code in this repository is licensed under the **MIT License** (see [`LICENSE`](LICENSE)). Third-party audio, 3D models, and visual demo assets bundled in the demo project are governed by their respective licenses listed in the `CREDITS.txt` files alongside those assets.
