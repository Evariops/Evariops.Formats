#!/usr/bin/env bash
# What a consumer gets: the one package of an assembly in artifacts/package, with both targets and their documentation, the
# readme, the license and the symbols. A file that stops being found fails here, and nowhere else would.
#
#   tools/check-package.sh <assembly> [<entry>...]   each entry a regular expression, of a file the package also holds
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "usage: $0 <assembly> [<entry>...]" >&2
  exit 2
fi

assembly=$1
shift
packages=(artifacts/package/"$assembly".[0-9]*.nupkg)
if [[ "${#packages[@]}" -ne 1 || ! -f "${packages[0]}" ]]; then
  echo "::error::expected one package of $assembly, found: ${packages[*]}"
  exit 1
fi

package=${packages[0]}
name=${assembly//./\\.}
contents=$(unzip -Z1 "$package")
for entry in README.md LICENSE \
  "lib/net10\\.0/$name\\.dll" "lib/net10\\.0/$name\\.xml" \
  "lib/net11\\.0/$name\\.dll" "lib/net11\\.0/$name\\.xml" "$@"; do
  if ! grep -qxE "$entry" <<< "$contents"; then
    echo "::error::$package has no $entry"
    exit 1
  fi
done

# The comments of internal members stay out of the package (tools/TrimDocumentation.cs).
for framework in net10.0 net11.0; do
  if unzip -p "$package" "lib/$framework/$assembly.xml" | grep -q '<member name="[A-Z]:[^"]*\.Internal\.'; then
    echo "::error::the documentation of $package for $framework holds internal members"
    exit 1
  fi
done

if [[ ! -f "${package%.nupkg}.snupkg" ]]; then
  echo "::error::$package has no symbol package"
  exit 1
fi
echo "$package: complete"
