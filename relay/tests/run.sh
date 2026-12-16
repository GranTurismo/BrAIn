#!/bin/bash
# Builds the relay, starts it on a spare port with small limits and runs its tests (needs dotnet and node 22+).
cd "$(dirname "$0")/.." || exit 1
dotnet build -c Release -v q --nologo >/dev/null || exit 1
PORT=${PORT:-18090}
ASPNETCORE_URLS=http://127.0.0.1:$PORT RELAY_WAIT=4 RELAY_PER_ADDRESS=14 RELAY_JOINS=200 dotnet bin/Release/net10.0/BrainRelay.dll & pid=$!
trap 'kill $pid 2>/dev/null' EXIT
for _ in $(seq 50); do curl -sf "http://127.0.0.1:$PORT/health" >/dev/null && break; sleep 0.1; done
RELAY=ws://127.0.0.1:$PORT/help/ws node tests/relay.test.mjs
