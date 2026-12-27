#!/usr/bin/env bash
# Do the Linux programs of a release start on Ubuntu 24.04, which has glibc 2.39? Reads what every program and library in
# the four publishes asks for, and fails on anything newer.
#
#   bash packaging/linux/check-glibc.sh linux-x64
set -euo pipefail
cd "$(dirname "$0")/../.."
for app in TianWen.Cli TianWen.UI.FitsViewer TianWen.UI.Gui TianWen.Server; do
  dir="src/$app/bin/Release/net10.0/$1/publish"
  # As "GLIBC_2.38 tianwen-server": the newest version any file asks for, and the file.
  newest="$(find "$dir" -maxdepth 1 -type f \( -name 'tianwen*' ! -name '*.*' -o -name '*.so' \) -exec objdump -p {} + \
    | awk '/file format/ { file = $1; gsub(/.*\/|:$/, "", file) } $NF ~ /^GLIBC_2/ { print $NF, file }' | sort -V | tail -1)"
  echo "$app: ${newest:-nothing could be read}"
  [[ "$newest" =~ ^GLIBC_2\.([0-9]+) && ${BASH_REMATCH[1]} -le 39 ]] || { echo "::error::$app does not start on Ubuntu 24.04, which has GLIBC_2.39: ${newest:-nothing could be read}"; exit 1; }
done
