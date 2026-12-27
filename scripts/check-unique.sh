#!/usr/bin/env bash
# Asks several running servers for IDs at the same time and checks that none is repeated. IDs are added to the
# file, so a second run also compares with the first.
# Usage: scripts/check-unique.sh ids.txt http://localhost:8207 http://localhost:8217 ...
set -euo pipefail

file=$1
shift
clients=4   # per server
batches=25  # per client
touch "$file"
before=$(wc -l < "$file")

nodes=$(for url in "$@"; do curl -fsS "$url/status" | grep -oE '"node":[0-9]+'; done)
echo "$nodes" | tr '\n' ' '
if [ "$(sort -u <<< "$nodes" | wc -l)" -ne $# ]; then
  echo "Two servers have the same node number."
  exit 1
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
pids=()
for url in "$@"; do
  for client in $(seq "$clients"); do
    (
      for _ in $(seq "$batches"); do
        curl -fsS -X POST "$url/ids/batch?count=1000" | grep -oE '"[0-9]+"' | tr -d '"'
      done > "$work/${url//[^0-9]/}-$client"
    ) &
    pids+=($!)
  done
done
for pid in "${pids[@]}"; do wait "$pid"; done
cat "$work"/* >> "$file"

total=$(wc -l < "$file")
unique=$(sort -u "$file" | wc -l)
echo "$total IDs, $unique different"
[ $((total - before)) -eq $(($# * clients * batches * 1000)) ] && [ "$total" -eq "$unique" ]
