#!/usr/bin/env bash
# The runtime image already includes Bash. Probe readiness without installing curl.
set -euo pipefail
exec 3<>/dev/tcp/127.0.0.1/8080
printf 'GET /health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3
read -r protocol status reason <&3
[[ "$status" == 200 ]]
