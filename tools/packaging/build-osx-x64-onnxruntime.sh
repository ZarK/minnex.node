#!/usr/bin/env sh
# Reproducibly builds libonnxruntime.dylib for macOS x86_64 (CPU and Core ML)
# from the exact upstream ONNX Runtime commit matching Microsoft.ML.OnnxRuntime 1.30.0.
#
# Usage:
#   sh tools/packaging/build-osx-x64-onnxruntime.sh --out <output-dir> [--source <local-git-clone>]
set -eu

PIN_COMMIT="f2c39fe2f838cf35ce7da92824f5a5e3ee6e88a7"
ORT_VERSION="1.30.0"
DEFAULT_REPO="https://github.com/microsoft/onnxruntime.git"
OUT_DIR=""
SOURCE_DIR=""
REPO_URL="$DEFAULT_REPO"

while [ "$#" -gt 0 ]; do
  case "$1" in
    --out)
      OUT_DIR="${2:-}"
      shift 2
      ;;
    --source)
      SOURCE_DIR="${2:-}"
      shift 2
      ;;
    --repo)
      REPO_URL="${2:-}"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [ -z "$OUT_DIR" ]; then
  echo "Usage: $0 --out <output-dir> [--source <local-git-clone>]" >&2
  exit 2
fi

if [ "$(uname -s)" != "Darwin" ]; then
  echo "Building osx-x64 libonnxruntime.dylib with Core ML requires macOS." >&2
  exit 1
fi

for tool in git cmake python3 shasum install_name_tool lipo; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "Required build tool not found on PATH: $tool" >&2
    exit 1
  fi
done

mkdir -p "$OUT_DIR"
OUT_ABS="$(cd "$OUT_DIR" && pwd)"
WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/minnex-ort-osx-x64.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT

if [ -n "$SOURCE_DIR" ]; then
  SRC="$WORK_DIR/src"
  git clone --no-checkout "$SOURCE_DIR" "$SRC"
else
  SRC="$WORK_DIR/src"
  git init "$SRC"
  git -C "$SRC" remote add origin "$REPO_URL"
  git -C "$SRC" fetch --depth 1 origin "$PIN_COMMIT"
fi

git -C "$SRC" checkout --detach "$PIN_COMMIT"
ACTUAL_COMMIT="$(git -C "$SRC" rev-parse HEAD)"
if [ "$ACTUAL_COMMIT" != "$PIN_COMMIT" ]; then
  echo "Checked out commit $ACTUAL_COMMIT does not match pinned commit $PIN_COMMIT." >&2
  exit 1
fi

# CMake 4 drops cmake_minimum_required versions below 3.5 (used by psimd), and Apple Silicon
# hosts need --no_kleidiai and --no_sve so build.py does not add arm64 flags to an x86_64 build.
export CMAKE_POLICY_VERSION_MINIMUM=3.5

"$SRC/build.sh" \
  --config Release \
  --build_shared_lib \
  --use_coreml \
  --osx_arch x86_64 \
  --no_kleidiai \
  --no_sve \
  --cmake_extra_defines CMAKE_OSX_DEPLOYMENT_TARGET=13.0 CMAKE_POLICY_VERSION_MINIMUM=3.5 \
  --skip_tests \
  --compile_no_warning_as_error \
  --parallel

BUILD_OUT="$SRC/build/MacOS/Release"
DYLIB="$(find "$BUILD_OUT" -maxdepth 2 -type f -name 'libonnxruntime.*.dylib' | head -n 1)"
if [ -z "$DYLIB" ] || [ ! -f "$DYLIB" ]; then
  DYLIB="$BUILD_OUT/libonnxruntime.dylib"
fi
if [ ! -f "$DYLIB" ]; then
  echo "Build completed without producing libonnxruntime.dylib in $BUILD_OUT." >&2
  exit 1
fi

ARCH_INFO="$(lipo -info "$DYLIB")"
case "$ARCH_INFO" in
  *x86_64*) ;;
  *)
    echo "Built dylib is not x86_64: $ARCH_INFO" >&2
    exit 1
    ;;
esac

DEST="$OUT_ABS/libonnxruntime.dylib"
cp "$DYLIB" "$DEST"
chmod 0755 "$DEST"
install_name_tool -id "@rpath/libonnxruntime.dylib" "$DEST"
cp "$SRC/LICENSE" "$OUT_ABS/onnxruntime-LICENSE.txt"
cp "$SRC/ThirdPartyNotices.txt" "$OUT_ABS/onnxruntime-ThirdPartyNotices.txt"

SHA256="$(shasum -a 256 "$DEST" | awk '{print $1}')"
printf '%s  libonnxruntime.dylib\n' "$SHA256" > "$OUT_ABS/libonnxruntime.dylib.sha256"
cat > "$OUT_ABS/libonnxruntime.dylib.json" <<EOF
{
  "format": "minnex.onnxruntime-osx-x64/1",
  "packageVersion": "$ORT_VERSION",
  "upstreamCommit": "$PIN_COMMIT",
  "license": "MIT",
  "target": "osx-x64",
  "dylib": "libonnxruntime.dylib",
  "providers": ["CPUExecutionProvider", "CoreMLExecutionProvider"],
  "sha256": "$SHA256"
}
EOF

echo "Built $DEST (SHA-256 $SHA256)"
