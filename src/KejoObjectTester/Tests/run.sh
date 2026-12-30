#!/usr/bin/env bash
# Runs the tester against the stand-in: an ambulance that is created, moves 11 m and is removed, and a boat that fails.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
dotnet build "$here/../KejoObjectTester.csproj" -c Release -o "$out" --nologo -v q
gcc -shared -fPIC -o "$out/SimConnect.dll" "$here/fake_simconnect.c"
text="$( (sleep 2; for line in a 1 s d b 1 'p 60.5 25.5' a 1 r x; do echo "$line"; sleep 0.4; done) | dotnet "$out/KejoObjectTester.dll")"
echo "$text"
for expected in 'FAKE create Test Ambulance/White 60.00000 25.00108 ground=1' 'moved 11.1 m' 'FAKE disable 777 = 1' \
  'ERROR 22: the object could not be created | create Test Boat' 'FAKE create Test Ambulance/White 60.50000 25.50000' 'FAKE remove 777' 'FAKE close'; do
  grep -qF "$expected" <<<"$text" || { echo "MISSING: $expected"; exit 1; }
done
echo PASSED
