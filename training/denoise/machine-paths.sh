# Where this machine keeps things (issue #2777). Source this file, then:
#   machine_path SCRATCH scratch      # assigns the folder for the key "scratch" to $SCRATCH
# When nothing is stated for the key it prints which key, file and variable to stderr and ENDS THE CALLING SHELL
# (exit 1), which X=$(reader key) cannot do: an exit inside $( ) ends only the subshell. Works under set -u.
# It runs machine_paths.py (no jq here); `python` is tried before `python3`, which on Windows is a Store stub.
_machine_paths_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

machine_path() {
    local _mp_var="$1" _mp_key="$2" _mp_py _mp_out
    if [ "$#" -ne 2 ]; then echo "usage: machine_path <variable name> <key>" >&2; exit 1; fi
    for _mp_py in python python3; do
        if command -v "$_mp_py" >/dev/null 2>&1 && "$_mp_py" -c "import sys" >/dev/null 2>&1; then break; fi
        _mp_py=""
    done
    if [ -z "$_mp_py" ]; then echo "machine-paths: no working python on PATH" >&2; exit 1; fi
    if ! _mp_out="$("$_mp_py" -I "$_machine_paths_dir/machine_paths.py" "$_mp_key")"; then exit 1; fi
    printf -v "$_mp_var" '%s' "$_mp_out"
}
