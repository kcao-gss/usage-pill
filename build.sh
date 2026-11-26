#!/usr/bin/env bash
# Runs the Windows .NET SDK against this repository from WSL.
set -euo pipefail

DOTNET="/mnt/c/Program Files/dotnet/dotnet.exe"
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SLN_WIN="$(wslpath -w "$REPO/UsagePill.sln")"
APP_WIN="$(wslpath -w "$REPO/src/UsagePill/UsagePill.csproj")"
CLI_WIN="$(wslpath -w "$REPO/src/UsagePill.Cli/UsagePill.Cli.csproj")"
TEST_WIN="$(wslpath -w "$REPO/tests/UsagePill.Tests/UsagePill.Tests.csproj")"

# MSBuild refuses a UNC working directory, so run from a real Windows path.
cd /mnt/c/Windows/Temp

# publish [version] [extra dotnet args]
# Builds the app and the status CLI into dist/UsagePill-<version>-win-x64-framework-dependent. The
# folder name and the build's own version both come from the one <version> (default: the csproj
# <Version>), so a folder can never name one build and hold another. It refuses to reuse a folder.
publish() {
  local version=""
  if [[ $# -gt 0 && "$1" != -* ]]; then version="$1"; shift; fi
  if [[ -z "$version" ]]; then
    version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO/src/UsagePill/UsagePill.csproj" | head -n1)"
  fi
  [[ -n "$version" ]] || { echo "publish: no version given and none in UsagePill.csproj" >&2; exit 2; }

  local out="$REPO/dist/UsagePill-$version-win-x64-framework-dependent"
  if [[ -e "$out" ]]; then echo "publish: $out already exists, remove it or pick a new version" >&2; exit 1; fi
  local out_win
  mkdir -p "$REPO/dist"
  out_win="$(wslpath -w "$out")"

  for project in "$APP_WIN" "$CLI_WIN"; do
    "$DOTNET" publish "$project" -c Release -r win-x64 --self-contained false -p:Version="$version" --output "$out_win" "$@"
  done

  # The exe must report the version the folder is named after.
  local built
  built="$(/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -Command "(Get-Item '$out_win\\UsagePill.dll').VersionInfo.ProductVersion" | tr -d '\r')"
  if [[ "$built" != "$version" && "$built" != "$version+"* ]]; then
    echo "publish: $out reports version '$built', expected '$version'" >&2
    exit 1
  fi
  echo "published $version -> $out"
}

cmd="${1:-build}"
shift || true

case "$cmd" in
  build)   "$DOTNET" build   "$SLN_WIN"  --nologo "$@" ;;
  test)    "$DOTNET" test    "$TEST_WIN" --nologo "$@" ;;
  run)     "$DOTNET" run     --project "$APP_WIN" "$@" ;;
  publish) publish "$@" ;;
  *) echo "usage: build.sh [build|test|run|publish [version]] [extra dotnet args]" >&2; exit 2 ;;
esac
