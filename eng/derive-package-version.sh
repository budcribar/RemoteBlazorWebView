#!/usr/bin/env bash
# Print VersionPrefix, VersionSuffix, and the NuGet version for one .NET line.
# Usage: derive-package-version.sh <net9|net10|net11> <repo-root> [version-override] [patch]
# Override, when set, is a full version such as 11.0.1 or 11.0.0-rc3.
# Patch is empty or 0 for none, or a positive integer that appends -pN.
# The script does not edit files. A hit on nuget.org is a warning, not a failure.
set -euo pipefail

line="${1:?line required}"
root="${2:?repo root required}"
override="${3:-}"
patch="${4:-}"

case "$line" in
  net9) major=9 ;;
  net10) major=10 ;;
  net11) major=11 ;;
  *) echo "Unknown line: $line" >&2; exit 2 ;;
esac

if [[ -n "$patch" && "$patch" != "0" ]]; then
  if [[ ! "$patch" =~ ^[1-9][0-9]*$ ]]; then
    echo "patch must be empty, 0, or a positive integer" >&2
    exit 2
  fi
else
  patch=""
fi

apply_patch() {
  if [[ -z "$patch" ]]; then
    return
  fi
  if [[ -n "$suffix" ]]; then
    suffix="${suffix}-p${patch}"
  else
    suffix="p${patch}"
  fi
}

if [[ -n "$override" ]]; then
  if [[ ! "$override" =~ ^[0-9A-Za-z.+-]+$ ]]; then
    echo "version override must be a single version token" >&2
    exit 2
  fi
  if [[ "$override" == *-* ]]; then
    prefix="${override%%-*}"
    suffix="${override#*-}"
  else
    prefix="$override"
    suffix=""
  fi
  apply_patch
  sdk=""
else
  sdk_file="$root/global.json"
  if [[ ! -f "$sdk_file" ]]; then
    echo "global.json was not found under $root" >&2
    exit 2
  fi

  sdk=$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$sdk_file" | head -n 1)
  if [[ -z "$sdk" ]]; then
    echo "global.json has no sdk version" >&2
    exit 2
  fi

  sdk_major=${sdk%%.*}
  if [[ "$sdk_major" != "$major" ]]; then
    echo "Line $line expects major $major but global.json pins $sdk" >&2
    exit 2
  fi

  prefix="${major}.0.0"
  suffix=""
  props="$root/Directory.Build.props"
  committed_prefix=""
  committed_suffix=""
  if [[ -f "$props" ]]; then
    committed_prefix=$(sed -n 's:.*<VersionPrefix>\([^<]*\)</VersionPrefix>.*:\1:p' "$props" | head -n 1)
    committed_suffix=$(sed -n 's:.*<VersionSuffix>\([^<]*\)</VersionSuffix>.*:\1:p' "$props" | head -n 1)
  fi
  # SDK tokens use a dot (rc.2, preview.5). Published packages do not (rc2, preview5, pre).
  if [[ "$sdk" =~ -(preview|rc|alpha|beta|pre)\.([0-9]+) ]]; then
    suffix="${BASH_REMATCH[1]}${BASH_REMATCH[2]}"
  elif [[ "$sdk" =~ -(preview|rc|alpha|beta|pre)([0-9]+)([^0-9]|$) ]]; then
    suffix="${BASH_REMATCH[1]}${BASH_REMATCH[2]}"
  elif [[ "$sdk" =~ -(preview|rc|alpha|beta|pre)([^0-9A-Za-z]|$) ]]; then
    suffix="${BASH_REMATCH[1]}"
  elif [[ -n "$committed_prefix" ]]; then
    # GA SDK: the committed version is the release version (doc/ReleaseProcess.md, "Version rule").
    if [[ "${committed_prefix%%.*}" != "$major" ]]; then
      echo "Line $line expects major $major but Directory.Build.props has VersionPrefix $committed_prefix" >&2
      exit 2
    fi
    prefix="$committed_prefix"
    suffix="${committed_suffix//./}"
  fi
  apply_patch
fi

if [[ -n "$suffix" ]]; then
  version="${prefix}-${suffix}"
else
  version="$prefix"
fi

echo "PREFIX=$prefix"
echo "SUFFIX=$suffix"
echo "VERSION=$version"
if [[ -n "$sdk" ]]; then
  echo "SDK=$sdk"
fi

# Read-only. https://api.nuget.org/v3-flatcontainer/<id>/index.json needs no key.
version_key=$(printf '%s' "$version" | tr '[:upper:]' '[:lower:]')
packages=(
  peakswc.remotewebview
  peakswc.remotewebviewservice.lib
  peakswc.remotewebviewservice
  peakswc.remoteblazorwebview.remotecomponents
  peakswc.remoteblazorwebview.windowsforms
  peakswc.remoteblazorwebview.wpf
  peakswc.remoteblazorwebview
)
for id in "${packages[@]}"; do
  url="https://api.nuget.org/v3-flatcontainer/${id}/index.json"
  if ! body=$(curl -fsS "$url"); then
    echo "WARNING: could not read ${url}" >&2
    continue
  fi
  if printf '%s' "$body" | grep -Fq "\"${version_key}\""; then
    echo "WARNING: ${id} ${version} is already published on nuget.org. The next package must be a new version." >&2
  fi
done
