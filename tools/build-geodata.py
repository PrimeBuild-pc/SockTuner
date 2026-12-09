#!/usr/bin/env python3
"""Rebuild SockTuner's offline geodata resources from the upstream datasets.

Run before a release, with the three downloads in one folder:

  dbip-city-lite-YYYY-MM.csv.gz  https://db-ip.com/db/download/ip-to-city-lite (CC BY 4.0)
  ne_110m_admin_0_countries.zip  https://www.naturalearthdata.com (public domain)
  oui.csv                        https://standards-oui.ieee.org/oui/oui.csv (IEEE MA-L registry)

  python tools/build-geodata.py <download-folder>

Writes src/SockTuner/Assets/geo/{geoip.bin.gz,world.txt,oui.txt.gz}. Standard library only.
"""

import csv
import glob
import gzip
import io
import ipaddress
import os
import struct
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "src", "SockTuner", "Assets", "geo")
UNKNOWN = -32768


def round_tenth(value):
    return int(round(float(value) * 10))


def geoip_rows(path):
    """Yields (version, start, (lat, lon, cc)) with adjacent identical locations merged."""
    with gzip.open(path, "rt", encoding="utf-8", newline="") as source:
        last = {4: None, 6: None}
        for row in csv.reader(source):
            start = ipaddress.ip_address(row[0])
            country = row[3]
            if country == "ZZ" or not row[6]:
                location = (UNKNOWN, UNKNOWN, "--")
            else:
                location = (round_tenth(row[6]), round_tenth(row[7]), country)
            version = start.version
            if last[version] == location:
                continue
            last[version] = location
            # IPv6 keeps its top 32 bits: ~128k ranges instead of 3.5M, regional accuracy for a /32.
            value = int(start) if version == 4 else int(start) >> 96
            yield version, value, location


def build_geoip(path):
    """Format (little-endian): b'STGEO1', location count, v4 count, v6 count, then
    locations (int16 lat*10, int16 lon*10, 2 ASCII bytes), v4 starts (uint32 deltas),
    v4 location indexes (int32), v6 starts (uint32 deltas of the top 32 bits), v6 location indexes (int32)."""
    locations, index = [], {}
    v4, v6 = [], []
    for version, start, location in geoip_rows(path):
        if location not in index:
            index[location] = len(locations)
            locations.append(location)
        target = v4 if version == 4 else v6
        # A /32-truncated IPv6 start can repeat; the first row of the block wins.
        if not target or target[-1][0] != start:
            target.append((start, index[location]))

    body = io.BytesIO()
    body.write(b"STGEO1")
    body.write(struct.pack("<iii", len(locations), len(v4), len(v6)))
    for lat, lon, cc in locations:
        body.write(struct.pack("<hh2s", lat, lon, cc.encode("ascii")))
    for ranges in (v4, v6):
        previous = 0
        for start, _ in ranges:
            body.write(struct.pack("<I", start - previous))
            previous = start
        body.write(b"".join(struct.pack("<i", item) for _, item in ranges))
    with gzip.open(os.path.join(OUT, "geoip.bin.gz"), "wb", compresslevel=9) as target:
        target.write(body.getvalue())
    print(f"geoip: {len(locations)} locations, {len(v4)} IPv4 and {len(v6)} IPv6 ranges")


def shapefile_polygons(shp):
    """Minimal ESRI shapefile reader for Polygon records (type 5): yields lists of rings."""
    offset = 100
    while offset < len(shp):
        length = struct.unpack(">i", shp[offset + 4:offset + 8])[0] * 2
        record = shp[offset + 8:offset + 8 + length]
        offset += 8 + length
        if struct.unpack("<i", record[:4])[0] != 5:
            continue
        parts_count, points_count = struct.unpack("<ii", record[36:44])
        parts = list(struct.unpack(f"<{parts_count}i", record[44:44 + 4 * parts_count]))
        base = 44 + 4 * parts_count
        points = [struct.unpack("<dd", record[base + 16 * i:base + 16 * i + 16]) for i in range(points_count)]
        yield [points[start:end] for start, end in zip(parts, parts[1:] + [points_count])]


def build_world(path):
    """One ring per line: 'lon,lat lon,lat ...' rounded to 0.1 degree, duplicates dropped."""
    with zipfile.ZipFile(path) as archive:
        shp = archive.read("ne_110m_admin_0_countries.shp")
    lines = []
    for rings in shapefile_polygons(shp):
        for ring in rings:
            points = []
            for lon, lat in ring:
                point = f"{lon:.1f},{lat:.1f}"
                if not points or points[-1] != point:
                    points.append(point)
            if len(points) >= 4:
                lines.append(" ".join(points))
    with open(os.path.join(OUT, "world.txt"), "w", encoding="ascii", newline="\n") as target:
        target.write("\n".join(lines) + "\n")
    print(f"world: {len(lines)} rings")


def build_oui(path):
    """One line per MA-L block: 6 hex digits, tab, organisation name."""
    with open(path, encoding="utf-8", newline="") as source:
        rows = sorted((row[1].upper(), " ".join(row[2].split())) for row in csv.reader(source)
                      if row and row[0] == "MA-L" and len(row[1]) == 6)
    with gzip.open(os.path.join(OUT, "oui.txt.gz"), "wt", encoding="utf-8", newline="\n", compresslevel=9) as target:
        target.write("".join(f"{prefix}\t{name}\n" for prefix, name in rows))
    print(f"oui: {len(rows)} prefixes")


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    folder = sys.argv[1]
    os.makedirs(OUT, exist_ok=True)
    build_geoip(sorted(glob.glob(os.path.join(folder, "dbip-city-lite-*.csv.gz")))[-1])
    build_world(os.path.join(folder, "ne_110m_admin_0_countries.zip"))
    build_oui(os.path.join(folder, "oui.csv"))


if __name__ == "__main__":
    main()
