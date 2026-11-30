#!/usr/bin/env bash
# Container health check without curl or wget: GET /healthz over bash's /dev/tcp and require HTTP 200.
exec 3<>/dev/tcp/127.0.0.1/8080 || exit 1
printf 'GET /healthz HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3
read -r -t 4 status <&3 || exit 1
[[ "$status" == HTTP/1.?" 200"* ]]
