#!/usr/bin/env bash
# Do the x64 programs of a release ask for SSE4.2, and for no more? A program says it only by not starting on an older processor, so
# this reads what the compiler was told for each of them, and for the ones that ship beside them (src/Directory.Build.targets).
#
#   bash packaging/check-instruction-set.sh linux-x64
set -euo pipefail
cd "$(dirname "$0")/.."
apps=(TianWen.Cli TianWen.UI.FitsViewer TianWen.UI.Gui TianWen.Server)
case "$1" in win-*) apps+=(TianWen.AscomHost TianWen.Shell.Thumbnails) ;; esac
for app in "${apps[@]}"; do
  # net10.0, and net10.0-windows for the two that only Windows has.
  told="$(grep -h -e '^--instruction-set' "src/$app/obj/Release/"net10.0*"/$1/native/"*.ilc.rsp || true)"
  echo "$app: ${told:-nothing}"
  [ "$told" = "--instruction-set:x86-64-v2" ] || { echo "::error::$app is not made for x86-64-v2: the compiler was told ${told:-nothing}"; exit 1; }
done
