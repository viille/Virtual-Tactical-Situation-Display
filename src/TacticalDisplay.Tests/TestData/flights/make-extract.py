#!/usr/bin/env python3
"""Makes test data from a part of a VTSD recording, without anything that tells who flew, where, or when.

python3 make-extract.py RECORDING.acmi FIRST_SECOND SECONDS NAME=ID [NAME=ID ...] > extract.csv

NAME is what the test calls the aircraft, ID its number in the recording. Callsigns, types, and the date are left out.
The positions are metres from a new origin, turned by a random angle that is not kept, and sometimes mirrored. The
altitudes start at 15000 ft. Keep the part short, and never commit the recording.
"""
import math
import random
import sys

path, first, seconds, *wanted = sys.argv[1:]
first, seconds = float(first), float(seconds)
names = {identifier: name for name, identifier in (item.split("=") for item in wanted)}
samples, now = [], 0.0
with open(path, encoding="utf-8-sig") as recording:
    for line in recording:
        if line.startswith("#"):
            now = float(line[1:])
        identifier, _, rest = line.strip().partition(",")
        place = next((part[2:].split("|") for part in rest.split(",") if part.startswith("T=")), None)
        if identifier in names and place and first <= now < first + seconds:
            heading = next((part[4:] for part in rest.split(",") if part.startswith("HDG=")), place[5] if len(place) > 5 else None)
            samples.append((now - first, names[identifier], *map(float, place[:3]), float(heading)))

longitude0, latitude0 = samples[0][2:4]
lowest = min(sample[4] for sample in samples)
turn, mirror = random.uniform(40, 320), random.choice((1, -1))
print("second,aircraft,north_m,east_m,altitude_ft,heading_deg")
for second, name, longitude, latitude, altitude, heading in samples:
    north = (latitude - latitude0) * 111_320
    east = (longitude - longitude0) * 111_320 * math.cos(math.radians(latitude0)) * mirror
    sin, cos = math.sin(math.radians(turn)), math.cos(math.radians(turn))
    print(f"{second:.2f},{name},{north * cos - east * sin:.1f},{north * sin + east * cos:.1f},"
          f"{(altitude - lowest) / 0.3048 + 15000:.0f},{(heading * mirror + turn) % 360:.1f}")
