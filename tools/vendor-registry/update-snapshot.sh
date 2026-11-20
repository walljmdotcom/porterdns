#!/usr/bin/env bash
# Downloads the five IEEE MAC address registries (MA-L, MA-M, MA-S, IAB, CID) and writes them, gzipped, to
# DnsServerCore/vendors, the snapshot the server ships and reads until its first refresh. snapshot.txt records
# when they were downloaded. The server checks the files with the same rules as its own downloads when it loads
# them, so run the tests after updating. Needs curl, gzip, and network access to standards-oui.ieee.org.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT="${REPO_ROOT}/DnsServerCore/vendors"
WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT

REGISTRIES=(oui/oui.csv oui28/mam.csv oui36/oui36.csv iab/iab.csv cid/cid.csv)

for path in "${REGISTRIES[@]}"; do
    file="$(basename "${path}")"
    curl --fail --silent --show-error --proto '=https' --max-redirs 0 --max-filesize 33554432 --max-time 300 \
        --output "${WORK}/${file}" "https://standards-oui.ieee.org/${path}"
    gzip -9 -n -c "${WORK}/${file}" > "${WORK}/${file}.gz"
done

date -u '+%Y-%m-%dT%H:%M:%S.000Z' > "${WORK}/snapshot.txt"

mkdir -p "${OUT}"
for path in "${REGISTRIES[@]}"; do
    file="$(basename "${path}")"
    mv "${WORK}/${file}.gz" "${OUT}/${file}.gz"
done
mv "${WORK}/snapshot.txt" "${OUT}/snapshot.txt"
