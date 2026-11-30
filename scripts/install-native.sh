#!/usr/bin/env sh
set -eu

REPO="kemiller2002/praxis"
VERSION=""
INSTALL_BASE="${ECHELON_HOME:-$HOME/.echelon}"
ACTIVATE=1

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version)
      VERSION="${2:-}"
      shift 2
      ;;
    --install-base)
      INSTALL_BASE="${2:-}"
      shift 2
      ;;
    --no-activate)
      ACTIVATE=0
      shift
      ;;
    -h|--help)
      echo "Usage: install-native.sh [--version X.Y.Z] [--install-base PATH] [--no-activate]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

command -v curl >/dev/null 2>&1 || { echo "curl is required." >&2; exit 1; }

# Downloads $1 to $2, retrying any failure with exponential backoff, then
# failing clearly. PRAXIS_DOWNLOAD_ATTEMPTS (default 5) and
# PRAXIS_DOWNLOAD_RETRY_DELAY (whole seconds, default 2) tune it; checksum
# verification below is unaffected.
fetch() {
  attempts="${PRAXIS_DOWNLOAD_ATTEMPTS:-5}"
  delay="${PRAXIS_DOWNLOAD_RETRY_DELAY:-2}"
  case "$attempts" in ''|*[!0-9]*|0) attempts=5 ;; esac
  case "$delay" in ''|*[!0-9]*) delay=2 ;; esac
  attempt=1
  while :; do
    if curl -fsSL --connect-timeout 20 --max-time 600 "$1" -o "$2"; then
      return 0
    fi
    if [ "$attempt" -ge "$attempts" ]; then
      echo "Could not download $1 after $attempt attempt(s)." >&2
      return 1
    fi
    echo "Download attempt $attempt of $attempts failed for $1; retrying in ${delay}s." >&2
    sleep "$delay"
    delay=$((delay * 2))
    attempt=$((attempt + 1))
  done
}
command -v tar >/dev/null 2>&1 || { echo "tar is required." >&2; exit 1; }

if [ -z "$VERSION" ]; then
  latest="$(mktemp)"
  fetch "https://api.github.com/repos/$REPO/releases/latest" "$latest" || { rm -f "$latest"; exit 1; }
  VERSION="$(sed -n 's/.*"tag_name":[[:space:]]*"v\([^"]*\)".*/\1/p' "$latest" | head -n 1)"
  rm -f "$latest"
fi

[ -n "$VERSION" ] || { echo "Could not determine the latest Praxis version." >&2; exit 1; }

os="$(uname -s)"
arch="$(uname -m)"
case "$os" in
  Darwin) os_part="osx" ;;
  Linux) os_part="linux" ;;
  *) echo "Unsupported operating system: $os" >&2; exit 3 ;;
esac

case "$arch" in
  x86_64|amd64) arch_part="x64" ;;
  arm64|aarch64) arch_part="arm64" ;;
  *) echo "Unsupported architecture: $arch" >&2; exit 3 ;;
esac

rid="$os_part-$arch_part"
if [ "$rid" = "linux-x64" ]; then
  if [ -f /etc/alpine-release ] || (command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl); then
    rid="linux-musl-x64"
  fi
fi

asset="praxis-$rid.tar.gz"
base_url="${ECHELON_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download/v$VERSION}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT HUP INT TERM

fetch "$base_url/$asset" "$tmp/$asset" || exit 1
fetch "$base_url/native-checksums.txt" "$tmp/native-checksums.txt" || exit 1

expected="$(awk -v file="$asset" '$2 == file { print $1 }' "$tmp/native-checksums.txt")"
[ -n "$expected" ] || { echo "No checksum found for $asset." >&2; exit 1; }

if command -v sha256sum >/dev/null 2>&1; then
  actual="$(sha256sum "$tmp/$asset" | awk '{print $1}')"
else
  actual="$(shasum -a 256 "$tmp/$asset" | awk '{print $1}')"
fi

[ "$actual" = "$expected" ] || { echo "Checksum verification failed for $asset." >&2; exit 1; }

tar -xzf "$tmp/$asset" -C "$tmp"
source_root="$tmp/praxis-$rid"
tool_root="$INSTALL_BASE/tools/praxis"
target="$tool_root/$VERSION"
current="$tool_root/current"
bin_dir="$INSTALL_BASE/bin"

mkdir -p "$tool_root" "$bin_dir"
if [ -d "$target" ]; then
  [ -x "$target/praxis" ] && [ -x "$target/praxis-bin" ] && [ -x "$target/echelon" ] && [ -f "$target/VERSION" ] || {
    echo "Existing Praxis $VERSION installation is incomplete. Remove $target and retry." >&2
    exit 1
  }
else
  cp -R "$source_root" "$target"
  chmod +x "$target/praxis" "$target/praxis-bin" "$target/echelon"
fi

if [ "$ACTIVATE" -eq 0 ]; then
  # A project's pinned ./praxis launcher installs its version side by side
  # without changing which version the user's global commands run.
  printf '%s\n' "Installed Praxis $VERSION to $target (not activated)"
  exit 0
fi

if [ -e "$current" ] && [ ! -L "$current" ]; then
  echo "Cannot activate $VERSION because $current exists and is not a symlink." >&2
  exit 1
fi
rm -f "$current"
ln -s "$target" "$current"

# `praxis` is the command; `ros` is its pre-rename compatibility alias
# (DF-ROS-2026-A050), the same program.
for command_name in praxis ros; do
  cat > "$bin_dir/$command_name" <<EOF
#!/usr/bin/env sh
set -eu
home_dir="\$(CDPATH= cd -- "\$(dirname -- "\$0")/.." && pwd)"
tool_root="\$home_dir/tools/praxis/current"
exec "\$tool_root/praxis" "\$@"
EOF
  chmod +x "$bin_dir/$command_name"
done

cat > "$bin_dir/echelon" <<EOF
#!/usr/bin/env sh
set -eu
home_dir="\$(CDPATH= cd -- "\$(dirname -- "\$0")/.." && pwd)"
tool_root="\$home_dir/tools/praxis/current"
ECHELON_HOME="\$home_dir" exec "\$tool_root/echelon" "\$@"
EOF
chmod +x "$bin_dir/echelon"

printf '%s\n' "Installed Praxis $VERSION to $target"
printf '%s\n' "Commands: $bin_dir/praxis (with the legacy $bin_dir/ros compatibility alias) and $bin_dir/echelon"
case ":$PATH:" in
  *":$bin_dir:"*) ;;
  *) printf '%s\n' "Add $bin_dir to PATH to invoke Echelon tools from any directory." ;;
esac
