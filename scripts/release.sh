#!/usr/bin/env bash
# usage: scripts/release.sh   (run from the repo root on a machine with the game installed)
# Builds the plugin against the local game install, tags v<version>, pushes the tag (CI tests it and
# creates the GitHub release) and attaches AissMultiplayer.dll once the release exists.
set -euo pipefail
version=$(grep -oP 'Version = "\K[^"]+' src/Plugin.cs)
tag="v$version"
dotnet build -c Release
(cd tests && dotnet run)
git tag -a "$tag" -m "AissMultiplayer $version"
git push origin "$tag"
until gh release view "$tag" >/dev/null 2>&1; do
    sleep 10
done
gh release upload "$tag" "bin/Release/net472/AissMultiplayer.dll" --clobber
echo "released $tag"
