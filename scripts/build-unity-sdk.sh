#!/bin/bash
set -euo pipefail

# Builds crates/sdk-unity and installs the native plugin into the Unity UPM package
# with deterministic-GUID Unity PluginImporter .meta files.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
readonly REPO_ROOT
readonly PLUGINS_ROOT="${REPO_ROOT}/unity/Packages/com.popgun.sdk/Runtime/Plugins"

usage() {
  printf 'Usage: %s [--debug|--release] [--universal] | --write-all-metas <plugins-dir>\n' "$0" >&2
  exit 2
}

write_folder_meta() {
  local meta_path="$1"
  local guid="$2"

  cat > "${meta_path}" <<EOF
fileFormatVersion: 2
guid: ${guid}
folderAsset: yes
DefaultImporter:
  externalObjects: {}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
EOF
}

write_plugin_meta() {
  local meta_path="$1"
  local guid="$2"
  local platform_key="$3"
  local cpu="$4"
  local os_name="$5"

  cat > "${meta_path}" <<EOF
fileFormatVersion: 2
guid: ${guid}
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  iconMap: {}
  executionOrder: {}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        CPU: ${cpu}
        DefaultValueInitialized: true
        OS: ${os_name}
  - first:
      Standalone: ${platform_key}
    second:
      enabled: 1
      settings:
        CPU: ${cpu}
  userData:
  assetBundleName:
  assetBundleVariant:
EOF
}

write_all_metas() {
  local plugins_dir="$1"
  mkdir -p "${plugins_dir}"
  write_folder_meta "${plugins_dir}.meta" "eb7749871b5ee48df841478826797775"

  if [[ -d "${plugins_dir}/macOS" ]]; then
    write_folder_meta "${plugins_dir}/macOS.meta" "0f15469c798064e1b8c23a90dcf1ea5b"
    if [[ -f "${plugins_dir}/macOS/libpopgun_unity.dylib" ]]; then
      write_plugin_meta \
        "${plugins_dir}/macOS/libpopgun_unity.dylib.meta" \
        "a1b2c3d4e5f6470189abcdef01234501" \
        "OSXUniversal" \
        "AnyCPU" \
        "OSX"
    fi
  fi

  if [[ -d "${plugins_dir}/Linux" ]]; then
    write_folder_meta "${plugins_dir}/Linux.meta" "2c8d47a13b904a5eb6f1d8029c45ea02"
    if [[ -f "${plugins_dir}/Linux/libpopgun_unity.so" ]]; then
      write_plugin_meta \
        "${plugins_dir}/Linux/libpopgun_unity.so.meta" \
        "a1b2c3d4e5f6470189abcdef01234502" \
        "Linux64" \
        "x86_64" \
        "Linux"
    fi
  fi

  if [[ -d "${plugins_dir}/Windows" ]]; then
    write_folder_meta "${plugins_dir}/Windows.meta" "3d9e58b24ca14b6fc702e913ad56fb03"
    if [[ -f "${plugins_dir}/Windows/popgun_unity.dll" ]]; then
      write_plugin_meta \
        "${plugins_dir}/Windows/popgun_unity.dll.meta" \
        "a1b2c3d4e5f6470189abcdef01234503" \
        "Win64" \
        "x86_64" \
        "Windows"
    fi
  fi
}

main() {
  local profile="release"
  local cargo_flag="--release"
  local universal=0

  if [[ $# -ge 1 && "$1" == "--write-all-metas" ]]; then
    if [[ $# -ne 2 || -z "${2:-}" ]]; then
      usage
    fi
    write_all_metas "$2"
    return 0
  fi

  while [[ $# -gt 0 ]]; do
    case "$1" in
      --debug)
        profile="debug"
        cargo_flag=""
        shift
        ;;
      --release)
        profile="release"
        cargo_flag="--release"
        shift
        ;;
      --universal)
        universal=1
        shift
        ;;
      *)
        usage
        ;;
    esac
  done

  if ! command -v cargo >/dev/null 2>&1; then
    printf 'error: cargo is required to build sdk-unity\n' >&2
    exit 1
  fi

  local uname_s
  uname_s="$(uname -s)"
  local uname_m
  uname_m="$(uname -m)"

  if [[ "${universal}" -eq 1 && "${uname_s}" != "Darwin" ]]; then
    printf 'error: --universal is only supported on macOS (Darwin)\n' >&2
    exit 1
  fi

  local target_dir="${REPO_ROOT}/target/${profile}"
  local src_lib=""
  local dst_dir=""
  local dst_name=""
  local meta_guid=""
  local platform_key=""
  local cpu=""
  local os_name=""
  local tmp_universal=""

  if [[ "${universal}" -eq 1 ]]; then
    if ! command -v lipo >/dev/null 2>&1; then
      printf 'error: lipo is required for --universal builds\n' >&2
      exit 1
    fi
    printf 'Building sdk-unity (%s, universal x86_64+arm64) for Darwin...\n' "${profile}"
    local -a cargo_args=(build --manifest-path "${REPO_ROOT}/Cargo.toml" -p sdk-unity)
    if [[ -n "${cargo_flag}" ]]; then
      cargo_args+=("${cargo_flag}")
    fi
    cargo "${cargo_args[@]}" --target aarch64-apple-darwin
    cargo "${cargo_args[@]}" --target x86_64-apple-darwin

    tmp_universal="$(mktemp "${TMPDIR:-/tmp}/libpopgun_unity.universal.XXXXXX")"
    lipo -create \
      "${REPO_ROOT}/target/aarch64-apple-darwin/${profile}/libpopgun_unity.dylib" \
      "${REPO_ROOT}/target/x86_64-apple-darwin/${profile}/libpopgun_unity.dylib" \
      -output "${tmp_universal}"
    src_lib="${tmp_universal}"
    dst_dir="${PLUGINS_ROOT}/macOS"
    dst_name="libpopgun_unity.dylib"
    meta_guid="a1b2c3d4e5f6470189abcdef01234501"
    platform_key="OSXUniversal"
    cpu="AnyCPU"
    os_name="OSX"
  else
    printf 'Building sdk-unity (%s) for %s/%s...\n' "${profile}" "${uname_s}" "${uname_m}"
    if [[ -n "${cargo_flag}" ]]; then
      cargo build --manifest-path "${REPO_ROOT}/Cargo.toml" -p sdk-unity "${cargo_flag}"
    else
      cargo build --manifest-path "${REPO_ROOT}/Cargo.toml" -p sdk-unity
    fi

    case "${uname_s}" in
      Darwin)
        src_lib="${target_dir}/libpopgun_unity.dylib"
        dst_dir="${PLUGINS_ROOT}/macOS"
        dst_name="libpopgun_unity.dylib"
        meta_guid="a1b2c3d4e5f6470189abcdef01234501"
        platform_key="OSXUniversal"
        if [[ "${uname_m}" == "arm64" ]]; then
          cpu="ARM64"
        else
          cpu="x86_64"
        fi
        os_name="OSX"
        ;;
      Linux)
        src_lib="${target_dir}/libpopgun_unity.so"
        dst_dir="${PLUGINS_ROOT}/Linux"
        dst_name="libpopgun_unity.so"
        meta_guid="a1b2c3d4e5f6470189abcdef01234502"
        platform_key="Linux64"
        cpu="x86_64"
        os_name="Linux"
        ;;
      MINGW*|MSYS*|CYGWIN*)
        src_lib="${target_dir}/popgun_unity.dll"
        dst_dir="${PLUGINS_ROOT}/Windows"
        dst_name="popgun_unity.dll"
        meta_guid="a1b2c3d4e5f6470189abcdef01234503"
        platform_key="Win64"
        cpu="x86_64"
        os_name="Windows"
        ;;
      *)
        printf 'error: unsupported host OS: %s\n' "${uname_s}" >&2
        exit 1
        ;;
    esac
  fi

  if [[ ! -f "${src_lib}" ]]; then
    rm -f "${tmp_universal:-}"
    printf 'error: expected build artifact not found: %s\n' "${src_lib}" >&2
    exit 1
  fi

  mkdir -p "${dst_dir}"
  local tmp_lib
  tmp_lib="$(mktemp "${dst_dir}/.${dst_name}.XXXXXX")"
  trap 'rm -f "${tmp_lib:-}" "${tmp_universal:-}"' EXIT
  cp "${src_lib}" "${tmp_lib}"
  rm -f "${tmp_universal:-}"
  if [[ "${uname_s}" == "Darwin" ]] && command -v codesign >/dev/null 2>&1; then
    codesign --force --sign - "${tmp_lib}" >/dev/null
  fi
  mv -f "${tmp_lib}" "${dst_dir}/${dst_name}"
  trap - EXIT
  write_plugin_meta "${dst_dir}/${dst_name}.meta" "${meta_guid}" "${platform_key}" "${cpu}" "${os_name}"
  printf 'Installed %s\n' "${dst_dir}/${dst_name}"
}

main "$@"
