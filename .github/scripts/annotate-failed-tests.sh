#!/usr/bin/env bash
# Turns every failed test in the output of `dotnet test` into an error annotation on the workflow run.
# The log of a run is only shown to a signed-in user; its annotations are public, also through the API.
# Usage: annotate-failed-tests.sh test-output.txt
set -euo pipefail

output="$1"
[[ -f "$output" ]] || exit 0

# Without colour codes, and with %, CR and LF escaped as workflow commands need.
sed -E 's/\x1B\[[0-9;]*[A-Za-z]//g' "$output" | awk '
  function escape(text) { gsub(/%/, "%25", text); gsub(/\r/, "", text); return text }
  function flush() {
    if (name != "" && count < 10) { printf "::error title=Test failed::%s%%0A%s\n", escape(name), body; count++; found++ }
    name = ""; body = ""; lines = 0
  }
  /^[[:space:]]*failed / { flush(); name = $0; sub(/^[[:space:]]*failed /, "", name); next }
  name != "" && /^[[:space:]]*(passed|skipped) / { flush(); next }
  name != "" && lines < 20 { body = body (lines ? "%0A" : "") escape($0); lines++ }
  { tail[NR % 30] = escape($0) }
  END {
    flush()
    # No failed test found, so the run broke another way: show the end of the output.
    if (found == 0) {
      text = ""
      for (i = NR - 29; i <= NR; i++) { if (i > 0) { text = text (text == "" ? "" : "%0A") tail[i % 30] } }
      printf "::error title=dotnet test failed::%s\n", text
    }
  }
'
