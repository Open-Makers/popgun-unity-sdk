# PopGun Unity SDK

Official **Unity 6000.3 LTS+** UPM package (`com.popgun.sdk`) and client-side Rust FFI crates for the **PopGun Multiplayer Engine** (protocol core `v2`, UDP default port `7777`).

## Standalone Demo Game

- [`Open-Makers/popgun-space-arena-unity`](https://github.com/Open-Makers/popgun-space-arena-unity) — PopGun Space Arena (Unity 6000.3 LTS+)

## Start Here: Build Your First Multiplayer Game in 10 Minutes

Follow the illustrated tutorial: [`unity/Packages/com.popgun.sdk/Documentation~/getting-started.md`](unity/Packages/com.popgun.sdk/Documentation~/getting-started.md).

Connect to the hosted server shown in your PopGun Server Panel (`<YOUR_SERVER_HOST>:<PORT>`). The SDK does not run or bundle a game server.

## What Is in This Repository

- `crates/sdk-ffi/`, `crates/sdk-unity/` — Rust C ABI (`popgun_unity`) native plugin bindings.
- `crates/{config,protocol,net,sim,spatial}/` & `crates/rules-{space,fps,moba,survival,test}/` — deterministic simulation kernel, wire protocol, UDP transport, and genre rulesets.
- `unity/Packages/com.popgun.sdk/` — Unity UPM package (`NativeBindings.cs`, `PopgunClient.cs`, `PopgunCoords.cs`, tests).
- `scripts/build-unity-sdk.sh` — native library build and deterministic `.meta` generator.

## Prebuilt SDK Installation

### Unity Package (UPM)
Download `popgun-unity-sdk-v*.zip` from the [latest release](https://github.com/Open-Makers/popgun-unity-sdk/releases/latest) (`v0.28.3`), extract `com.popgun.sdk` into `Packages/`, and add `"com.popgun.sdk": "file:com.popgun.sdk"` to `Packages/manifest.json`.

### Homebrew Tap (Standalone Space Arena on macOS)
```bash
brew tap open-makers/popgun-games && brew trust open-makers/popgun-games
brew install --cask open-makers/popgun-games/popgun-arena-unity
```

## Build from Source

Requires Rust stable (`rust-toolchain.toml`) and Unity 6000.3 LTS+:
```bash
cargo test --workspace --locked
./scripts/build-unity-sdk.sh --release
```
On macOS, pass `--universal` for a fat `arm64` + `x86_64` `libpopgun_unity.dylib`.

## Verification

Every release includes `SHA256SUMS.txt`:
```bash
sha256sum --ignore-missing -c SHA256SUMS.txt
shasum -a 256 --ignore-missing -c SHA256SUMS.txt
```

## License

All source code in this repository is licensed under the **MIT License** (see [`LICENSE`](LICENSE)). Any bundled third-party demo assets follow their adjacent `CREDITS.txt` licenses.
