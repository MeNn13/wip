"""Экспортирует полигоны QGIS в WGS84 в сжатые векторные тайлы для EarthMapQuery.

Требуются Python 3.11 или новее, NumPy и Shapely 2. Исходные GeoPackage открываются для чтения.
    python export_query.py --source <Globe> --output <StreamingAssets/Warfront/Regions>
    python export_query.py --source <Globe> --output <Regions> --layer vegetation
"""
import argparse
import concurrent.futures
import math
from pathlib import Path
import sqlite3
import struct
import tempfile
import zlib

import numpy as np
import shapely
from shapely.ops import clip_by_rect

STEP = 3
COLS, ROWS = 120, 60
SCALE = 10_000_000  # Шаг координат — 0,0000001 градуса. Сохраняются все исходные вершины.
SIZE = STEP * SCALE
PART_LIMIT = 64 * 1024 * 1024
LAYERS = {
    'country': [('Страны.gpkg', 'countries', 'map_id,code,name_ru')],
    'relief': [('Рельеф.gpkg', 'relief_types', 'class_id')],
    'vegetation': [('Покров.gpkg', 'vegetation', 'class_id')],
    'settlement': [('Деревни.gpkg', 'villages', "game_class,coalesce(nullif(name_ru,''),name,''),fid"),
                   ('Поселения.gpkg', 'cities', "game_class,coalesce(nullif(name_ru,''),name,''),fid")],
    'inland': [('Внутренние воды.gpkg', 'lakes', "lake_type,coalesce(name,''),lake_id"),
               ('Берег на глобусе.gpkg', 'base_surface', 'lake_id')],
    'sea': [('Берег на глобусе.gpkg', 'base_surface', 'lake_id')],
    'ground': [('Грунт и вода.gpkg', 'ground', 'class_id')],
    'wetland': [('Грунт и вода.gpkg', 'wetlands', 'class_id')],
    'ice': [('Грунт и вода.gpkg', 'ice', 'class_id')],
    'weather': [('Погода.gpkg', 'weather', 'class_id')],
}
HEADER = struct.Struct('<6i')
RECTANGLE = struct.Struct('<6i')
ENTRY = struct.Struct('<4i')


def attribute(layer, table, attrs):
    if layer == 'country':
        value, code, name = attrs
        return value, value, code, name
    if table == 'base_surface':
        caspian = attrs[0] == 1
        if layer == 'inland':
            return (1, 1, '', 'Каспийское море') if caspian else None
        return (2 if caspian else 1), 0, '', ''
    if layer in ('inland', 'settlement'):
        value, name, ident = attrs
        return value, ident or 0, '', name
    return attrs[0], 0, '', ''


def polygons(geom):
    if geom.is_empty:
        return
    if geom.geom_type == 'Polygon':
        yield geom
    elif geom.geom_type in ('MultiPolygon', 'GeometryCollection'):
        for part in geom.geoms:
            yield from polygons(part)


def tile_range(lo, hi, offset, maximum):
    return (max(0, min(maximum - 1, math.floor((lo + offset) / STEP))),
            max(0, min(maximum - 1, math.ceil((hi + offset) / STEP) - 1)))


def store_polygon(buffers, polygon, col, row, attr):
    x0, y0 = col * STEP - 180, row * STEP - 90
    coords = np.rint((np.asarray(polygon.exterior.coords)[:-1] - (x0, y0)) * SCALE).astype('<i4')
    if len(coords) < 3:
        return
    low = coords.min(axis=0)
    high = coords.max(axis=0)
    if np.any(low >= high):
        return
    buffer = buffers[col + row * COLS]
    # Полностью заполненный квадратный тайл занимает одну 24-байтовую запись.
    if len(coords) == 4 and len(polygon.interiors) == 0 and np.all(low == 0) and np.all(high == SIZE):
        if np.all((coords == 0) | (coords == SIZE)) and len({tuple(p) for p in coords}) == 4:
            buffer.extend(RECTANGLE.pack(attr, 0, 0, SIZE, SIZE, 0))
            return
    buffer.extend(RECTANGLE.pack(attr, int(low[0]), int(low[1]), int(high[0]), int(high[1]), 1 + len(polygon.interiors)))
    pack_ring(buffer, coords)
    for hole in polygon.interiors:
        points = np.rint((np.asarray(hole.coords)[:-1] - (x0, y0)) * SCALE).astype('<i4')
        pack_ring(buffer, points)


def pack_ring(buffer, points):
    buffer.extend(struct.pack('<i', len(points)))
    # Разности координат лучше сжимаются DEFLATE. Замыкающая вершина восстанавливается при чтении.
    points[1:] = np.diff(points, axis=0)
    buffer.extend(points.tobytes())


def tile_polygon(buffers, geo, attr):
    xmin, ymin, xmax, ymax = geo.bounds
    xlo, xhi = tile_range(xmin, xmax, 180, COLS)
    ylo, yhi = tile_range(ymin, ymax, 90, ROWS)
    if xlo == xhi and ylo == yhi:
        store_polygon(buffers, geo, xlo, ylo, attr)
        return
    # Деление диапазона пополам сокращает повторные проходы по контурам материков.
    if xhi - xlo >= yhi - ylo:
        split = -180 + ((xlo + xhi) // 2 + 1) * STEP
        boxes = ((-181, -91, split, 91), (split, -91, 181, 91))
    else:
        split = -90 + ((ylo + yhi) // 2 + 1) * STEP
        boxes = ((-181, -91, 181, split), (-181, split, 181, 91))
    for box in boxes:
        try:
            clipped = clip_by_rect(geo, *box)
        except shapely.errors.GEOSException:
            # У самой границы тайла узкая береговая полоса может выродиться в отрезок.
            rect = shapely.box(*box)
            valid = geo if geo.is_valid else shapely.make_valid(geo)
            clipped = shapely.intersection(valid, rect)
        for part in polygons(clipped):
            tile_polygon(buffers, part, attr)


def encode_string(stream, value):
    data = value.encode('utf-8')
    stream.write(struct.pack('<i', len(data)))
    stream.write(data)


def export_layer(source, folder, name):
    buffers = [bytearray() for _ in range(ROWS * COLS)]
    attributes = {}
    count = 0
    for filename, table, fields in LAYERS[name]:
        path = (source / filename).resolve()
        with sqlite3.connect(path.as_uri() + '?mode=ro', uri=True) as db:
            column, srs = db.execute('SELECT column_name,srs_id FROM gpkg_geometry_columns WHERE table_name=?', (table,)).fetchone()
            if srs != 4326:
                raise ValueError(f'{table}: ожидается WGS84, получен код {srs}')
            rows = db.execute(f'SELECT "{column}",{fields} FROM "{table}" ORDER BY fid')
            for raw, *values in rows:
                attr = attribute(name, table, values)
                if raw is None or attr is None:
                    continue
                attr_index = attributes.setdefault(attr, len(attributes))
                offset = 8 + (0, 32, 48, 48, 64)[(raw[3] >> 1) & 7]
                shape = shapely.from_wkb(raw[offset:])
                for polygon in polygons(shape):
                    tile_polygon(buffers, polygon, attr_index)
                count += 1
    entries = []
    part = 0
    path = folder / f'{name}-{part:02}.wqb'
    stream = path.open('wb')
    total = 0
    try:
        for i, buf in enumerate(buffers):
            if not buf:
                entries.append((0, 0, 0, 0))
                continue
            compressed = zlib.compress(buf, level=5, wbits=-15)
            if len(compressed) > PART_LIMIT:
                raise ValueError(f'Тайл {i} слоя {name} превышает предел размера файла')
            if stream.tell() and stream.tell() + len(compressed) > PART_LIMIT:
                stream.close()
                part += 1
                stream = (folder / f'{name}-{part:02}.wqb').open('wb')
            entries.append((part, stream.tell(), len(compressed), len(buf)))
            stream.write(compressed)
            total += len(compressed)
            buffers[i] = None
    finally:
        stream.close()
    with (folder / f'{name}.wqi').open('wb') as idx:
        idx.write(b'WFQI')
        idx.write(HEADER.pack(1, COLS, ROWS, SCALE, len(attributes), len(entries)))
        for (value, ident, code, label) in attributes:
            idx.write(struct.pack('<2i', value, ident))
            encode_string(idx, code)
            encode_string(idx, label)
        for entry in entries:
            idx.write(ENTRY.pack(*entry))
    print(f'{name}: объектов {count}, записей атрибутов {len(attributes)}, {total / 1048576:.2f} МиБ, файлов с геометрией {part + 1}', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--layer', action='append', choices=LAYERS)
    parser.add_argument('--jobs', type=int, default=3, choices=range(1, 11))
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    names = list(dict.fromkeys(args.layer or LAYERS))
    # Новые индексные файлы заменяются после успешной сборки всех выбранных слоёв.
    with tempfile.TemporaryDirectory(prefix='wf-query-', dir=args.output.parent) as tmp:
        folder = Path(tmp)
        with concurrent.futures.ProcessPoolExecutor(max_workers=min(args.jobs, len(names))) as pool:
            jobs = [pool.submit(export_layer, args.source, folder, name) for name in names]
            for job in concurrent.futures.as_completed(jobs):
                job.result()
        for name in names:
            parts = sorted(folder.glob(name + '-*.wqb'))
            for part in parts:
                part.replace(args.output / part.name)
            (folder / (name + '.wqi')).replace(args.output / (name + '.wqi'))


if __name__ == '__main__':
    main()
