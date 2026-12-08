#!/usr/bin/env bash
# Proves check-gitguardian.sh refuses every way of widening .gitguardian.yaml beyond the generated files.
#
#   check-gitguardian-selftest.sh <.gitguardian.yaml> <generate.py's output>
#
# The real file must pass. Each crafted file below adds one entry and must fail.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
check="$here/check-gitguardian.sh"
yaml=$1
wrote=$2
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

bash "$check" "$yaml" "$wrote" > /dev/null || { echo "::error::the committed .gitguardian.yaml fails its own check"; exit 1; }

failures=0
refuse() {
  local label=$1 line=$2
  { cat "$yaml"; printf '%s\n' "$line"; } > "$work/crafted.yaml"
  if bash "$check" "$work/crafted.yaml" "$wrote" > /dev/null 2>&1; then
    echo "::error::accepted $label: $line"
    failures=$((failures + 1))
  else
    echo "refused $label"
  fi
}

refuse 'a character class'         '    - spec/vectors/[a-z]*.json'
refuse 'a star'                    '    - spec/vectors/*.json'
refuse 'a question mark'           '    - spec/vectors/keys?json'
refuse 'a dot standing for a char' '    - spec/vectors/k.ys.json'
refuse 'a recursive glob'          '    - spec/vectors/**'
refuse 'a parent directory'        '    - spec/vectors/../README.json'
refuse 'a subdirectory'            '    - spec/vectors/tools/x.json'
refuse 'a file outside vectors'    '    - spec/account-key-chain.json'
refuse 'a file the C# tests write' '    - spec/vectors/csharp-produced.json'
refuse 'a plain name not written'  '    - spec/vectors/hand-written.json'
refuse 'another section'           'match_policy:'

refuse_config() {
  local config=$1
  { git ls-files; printf '%s\n' "$config"; } > "$work/tracked.txt"
  if TRACKED_FILES="$work/tracked.txt" bash "$check" "$yaml" "$wrote" > /dev/null 2>&1; then
    echo "::error::accepted another GitGuardian config: $config"
    failures=$((failures + 1))
  else
    echo "refused another config: $config"
  fi
}

refuse_config '.gitguardian'
refuse_config '.gitguardian.yml'
refuse_config 'spec/.gitguardian.yaml'
refuse_config '.GitGuardian.yml'
refuse_config '.gitguardian.YAML'
refuse_config '.GITGUARDIAN'

[ "$failures" -eq 0 ] || exit 1
echo "every crafted widening was refused"
