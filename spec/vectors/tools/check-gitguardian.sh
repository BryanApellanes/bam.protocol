#!/usr/bin/env bash
# Checks that .gitguardian.yaml skips only files spec/vectors/tools/generate.py writes (bam.protocol#179).
#
#   check-gitguardian.sh <.gitguardian.yaml> <generate.py's output>
#
# GitGuardian reads each ignored path as a glob, so an entry may only be a plain file name: lowercase
# letters, digits and hyphens, then .json. Anything else (*, ?, [, ], a second dot, a subdirectory) is
# refused, because it could match a file the generator doesn't write. Each name must then appear,
# compared literally, as a "wrote <name>" line in the generator's output.
set -euo pipefail
set -f

yaml=$1
wrote=$2
name='[a-z0-9-]+\.json'

# GitGuardian prefers .gitguardian and .gitguardian.yml over .gitguardian.yaml, so another config file would
# replace this checked one unseen. Only the root .gitguardian.yaml may exist. TRACKED_FILES names a file
# that stands in for `git ls-files`, for the self-test.
if [ -n "${TRACKED_FILES:-}" ]; then
  tracked=$(cat "$TRACKED_FILES")
else
  tracked=$(git ls-files)
fi
# Case-insensitive: on a case-insensitive filesystem .GitGuardian.yml is the same file as .gitguardian.yml.
others=$(printf '%s\n' "$tracked" | grep -iE '(^|/)\.gitguardian(\.ya?ml)?$' | grep -vxF '.gitguardian.yaml' || true)
if [ -n "$others" ]; then
  echo "::error::only the root .gitguardian.yaml may configure GitGuardian; also found:" $others
  exit 1
fi

# Every line must be a comment, blank, the fixed keys, or a plain vector entry.
if grep -nvE "^ *(#.*)?$|^version: 2$|^secret:$|^  ignored_paths:$|^    - spec/vectors/${name}$" "$yaml"; then
  echo "::error::$yaml may only list plain spec/vectors/<name>.json entries"
  exit 1
fi

ignored=$(sed -nE "s#^    - spec/vectors/(${name})\$#\\1#p" "$yaml")
if [ -z "$ignored" ]; then
  echo "::error::$yaml lists no vector files, so this check would pass vacuously"
  exit 1
fi

for file in $ignored; do
  if ! grep -qxF "wrote $file" "$wrote"; then
    echo "::error::$file is ignored by GitGuardian but generate.py does not write it"
    exit 1
  fi
done

echo "ignored and generated:" $ignored
