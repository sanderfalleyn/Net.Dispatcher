#!/usr/bin/env bash
# Waits until the emulator answers. When it does not, its last log lines become an annotation, which anyone can read.
set -uo pipefail
cd "$(dirname "$0")"

for _ in $(seq 1 90); do
  if curl --silent --fail --max-time 5 http://localhost:5300/health > /dev/null; then
    echo "The emulator answers."
    exit 0
  fi
  sleep 2
done

logs=$({ cat "${1:-/dev/null}"; docker compose logs --no-color --tail 25; } 2>&1 | tail -c 6000)
logs=${logs//'%'/'%25'}
logs=${logs//$'\r'/}
echo "::error title=The Service Bus emulator does not answer::${logs//$'\n'/'%0A'}"
exit 1
