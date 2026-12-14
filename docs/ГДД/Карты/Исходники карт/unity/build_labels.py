"""Сборка подписей Warfront из проекта QGIS. Запуск из корня проекта через Python из .tools/qgis/env."""
import argparse
import math
from pathlib import Path
import sqlite3
import struct
import unicodedata

import numpy as np
import shapely
from shapely import affinity
from shapely.ops import polylabel

ROOT = Path(__file__).resolve().parent
MAPS = Path('docs/ГДД/Карты/Мировая карта QGIS/Глобус')
EARTH = Path('Assets/_Game/Art/Earth')
RADIUS = 6378137.0
FLATTENING = 1.0 / 298.257223563
E2 = FLATTENING * (2.0 - FLATTENING)


def features(path, table):
    with sqlite3.connect(path.resolve().as_uri() + '?mode=ro', uri=True) as db:
        db.row_factory = sqlite3.Row
        for record in db.execute(f'SELECT * FROM "{table}" ORDER BY fid'):
            geom = record['geom']
            header = 8 + (0, 32, 48, 48, 64)[(geom[3] >> 1) & 7]
            yield record, shapely.from_wkb(geom[header:])


class EarthMesh:
    """Те же узлы, высоты и диагональ каждого треугольника, что у EarthGridImporter."""

    def __init__(self, path, columns, exaggeration):
        with path.open('rb') as raw:
            if raw.read(4) != b'ERT1':
                raise ValueError('Неверный формат земного эллипсоида')
            self.terrain = self.read_grid(raw)
            self.geoid = self.read_grid(raw)
        self.columns = columns
        self.rows = columns // 2
        self.exaggeration = exaggeration

    @staticmethod
    def read_grid(raw):
        w, h = struct.unpack('<ii', raw.read(8))
        return np.fromfile(raw, dtype='<i2', count=w * h).reshape(h, w)

    @staticmethod
    def sample(grid, u, v):
        height, width = grid.shape
        x = (u % 1.) * width
        y = np.clip(v, 0., 1.) * (height - 1)
        ix = np.floor(x).astype(int) % width
        iy = np.floor(y).astype(int)
        jx = (ix + 1) % width
        jy = np.minimum(iy + 1, height - 1)
        fx = x - np.floor(x)
        fy = y - iy
        north = grid[iy, ix] * (1. - fx) + grid[iy, jx] * fx
        south = grid[jy, ix] * (1. - fx) + grid[jy, jx] * fx
        return north * (1. - fy) + south * fy

    def vertex(self, column, row):
        u = column / self.columns
        v = row / self.rows
        pole = (row == 0) | (row == self.rows)
        u = np.where(pole, 0., u)
        height = np.zeros_like(u)
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1):
                weight = (2 - abs(dx)) * (2 - abs(dy)) / 16.
                height += weight * self.sample(self.terrain, u + dx / (2 * self.columns), v + dy / (2 * self.rows))
        height = np.where(pole, self.sample(self.terrain, u, v), height)
        delta = (self.sample(self.geoid, u, v) * .01 + self.exaggeration * np.maximum(0., height)) / RADIUS
        lat, lon = (0.5 - v) * np.pi, (2. * u - 1.) * np.pi
        n = 1. / np.sqrt(1. - E2 * np.sin(lat) ** 2)
        r = (n + delta) * np.cos(lat)
        return np.column_stack((r * np.sin(lon), (n * (1. - E2) + delta) * np.sin(lat), -r * np.cos(lon)))

    def anchors(self, coordinates):
        x = (coordinates[:, 0] + 180.) * self.columns / 360.
        y = (90. - coordinates[:, 1]) * self.rows / 180.
        col = np.floor(x).astype(int)
        row = np.floor(y).astype(int)
        east = (x - col)[:, None]
        south = (y - row)[:, None]
        a = self.vertex(col, row)
        b = self.vertex(col, row + 1)
        c = self.vertex(col + 1, row)
        d = self.vertex(col + 1, row + 1)
        north_west = a + east * (c - a) + south * (b - a)
        south_east = d + (1. - east) * (b - d) + (1. - south) * (c - d)
        return np.where(east + south <= 1., north_west, south_east)


def largest_part(geometry):
    return max(shapely.get_parts(geometry), key=lambda part: part.area)


def urban_anchor(geometry):
    part = largest_part(geometry)
    centre = part.centroid
    if part.contains(centre):
        return centre
    tolerance = max(.0001, math.sqrt(part.area) * .015)
    return polylabel(part, tolerance=tolerance)


def label_axis(geometry, anchor, area):
    # Оцениваем размер подписи по хорде внутри основного массива суши.
    part = next((p for p in shapely.get_parts(geometry) if p.contains(anchor)), None)
    if part is None:
        raise ValueError(f'Точка подписи вне страны: {anchor}')
    x, y = anchor.coords[0]
    metric = affinity.scale(affinity.translate(part, -x, -y), 111.32 * math.cos(math.radians(y)), 111.13, origin=(0, 0))
    centre = shapely.Point(0., 0.)
    simplified = metric.simplify(min(3., math.sqrt(area) * .004))
    if simplified.contains(centre):
        metric = simplified
    best, axis, span = -1., 0., 0.
    for degrees in (0, -10, 10, -20, 20, -32, 32):
        angle = math.radians(degrees)
        dx, dy = math.cos(angle) * 13000., math.sin(angle) * 13000.
        hit = metric.intersection(shapely.LineString([(-dx, -dy), (dx, dy)]))
        for line in shapely.get_parts(hit):
            if line.geom_type != 'LineString' or line.distance(centre) > .001:
                continue
            left = line.project(centre)
            width = min(line.length, 2.4 * min(left, line.length - left))
            value = width * (1. - abs(degrees) * .007)
            if value > best:
                best, axis, span = value, angle, width
    return max(span, .65 * math.sqrt(area)) * 1000. / RADIUS, axis


def display_name(row):
    name = row['name_ru'] or row['name']
    if not row['name_ru'] and 'name_ascii' in row.keys() and row['name_ascii']:
        if any(ord(c) > 0x052f for c in name):
            name = row['name_ascii']
    name = unicodedata.normalize('NFC', ' '.join(name.split()))
    return name.replace('’', "'").replace('ʻ', "'").replace('ʼ', "'")


def collect(maps):
    entries = []
    for row, geometry in features(maps / 'Страны.gpkg', 'countries'):
        if row['code'] == 'ATA':
            continue
        p = shapely.Point(row['label_x'], row['label_y'])
        span, angle = label_axis(geometry, p, row['area_km2'])
        importance = min(1., math.sqrt(row['area_km2'] / 2500000.))
        if row['owner'] != row['code']:
            importance *= .80
        entries.append((0, p, importance, span, angle, row['name_ru']))
    for filename, table in [('Поселения.gpkg', 'cities'), ('Деревни.gpkg', 'villages')]:
        for row, geometry in features(maps / filename, table):
            kind = row['game_class']
            if kind not in (1, 2, 3):
                raise ValueError(f'Неизвестный класс в {table}, объект {row["fid"]}')
            area = row['map_area'] if table == 'cities' else row['area_km2']
            score = min(1., math.log1p(area) / math.log1p(1600.))
            entries.append((kind, urban_anchor(geometry), score, 0., 0., display_name(row)))
    # Порядок задаёт приоритет размещения при конфликте, статус столиц не используется.
    return sorted(entries, key=lambda e: (e[0] != 0, -e[2], -e[3], e[-1]))


def write_dataset(path, entries, positions):
    temp = path.with_suffix('.tmp')
    with temp.open('wb') as stream:
        stream.write(struct.pack('<4sI', b'WFL1', len(entries)))
        for (kind, point, rank, span, axis, title), pos in zip(entries, positions):
            name = title.encode('utf-8')
            if not 0 < len(name) < 65536:
                raise ValueError('Пустая или слишком длинная подпись')
            stream.write(struct.pack('<B6fH', kind, *pos, rank, span, axis, len(name)))
            stream.write(name)
    temp.replace(path)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--maps', type=Path, default=MAPS)
    parser.add_argument('--grid', type=Path, default=EARTH / 'Earth.earthgrid')
    parser.add_argument('--output', type=Path, default=ROOT / 'EarthGazetteer.bytes')
    parser.add_argument('--columns', type=int, default=1440)
    parser.add_argument('--exaggeration', type=float, default=1.)
    args = parser.parse_args()
    mesh = EarthMesh(args.grid, args.columns, args.exaggeration)
    text = collect(args.maps)
    points = mesh.anchors(np.array([item[1].coords[0] for item in text]))
    if not np.all(np.isfinite(points)):
        raise ValueError('Неверная геометрия подписей')
    write_dataset(args.output, text, points)
    print(f'Подписей: {len(text)}, размер: {args.output.stat().st_size} байт')
