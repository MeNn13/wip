"""Экспорт линий глобуса из GeoPackage в EarthMapLines.bytes.

Запуск из корня проекта через Python из .tools/qgis/env.
Путь к папке с GeoPackage задаёт --source, путь к выходному файлу — --output.
"""
import argparse
import os
from pathlib import Path
import sqlite3
import struct
import tempfile

import numpy as np
import shapely as sh


COLUMNS = 1440
ROWS = 720
TILE_SIZE = 20  # Ячейки сетки Earth в одном тайле 5°.
QUANTIZATION = 3000  # Шаг ~9,3 м по экватору.
TILE_UNITS = TILE_SIZE * QUANTIZATION
EARTH_RADIUS = 6378137.0

# Порядок соответствует наложению в EarthMapLines.shader.
SOURCES = [
    ('Берег на глобусе', 'coastline', '0', '1'),
    ('Внутренние воды', 'lakes', '1', 'map_area >= 100'),
    ('Транспорт', 'roads_osm', "CASE WHEN highway IN ('motorway', 'trunk') THEN 16 ELSE 2 END", '1'),
    ('Транспорт', 'roads_historic', "CASE WHEN road_kind='dirt' THEN 4 ELSE 3 END", '1'),
    ('Транспорт', 'railways', 'CASE WHEN rank=1 THEN 6 ELSE 5 END', '1'),
    ('Реки', 'rivers', '6 + size_class', 'size_class BETWEEN 1 AND 3'),
    ('Страны', 'country_borders', 'CASE WHEN same_owner=1 THEN 10 ELSE 11 END', '1'),
]


def read_layer(folder, file_name, table, style_sql, condition):
    path = (folder / (file_name + '.gpkg')).resolve()
    db = sqlite3.connect(path.as_uri() + '?mode=ro', uri=True)
    try:
        column, srs = db.execute(
            'SELECT column_name, srs_id FROM gpkg_geometry_columns WHERE table_name=?', (table,)
        ).fetchone()
        if srs != 4326:
            raise ValueError(f'{path}, {table}: ожидается EPSG:4326')
        cursor = db.execute(
            f'SELECT {column}, {style_sql} FROM {table} '
            f'WHERE {column} IS NOT NULL AND ({condition}) ORDER BY fid'
        )
        while rows := cursor.fetchmany(2048):
            # Смещение WKB зависит от типа ограничивающего прямоугольника GeoPackage.
            blobs = [b[8 + (0, 32, 48, 48, 64)[(b[3] >> 1) & 7]:] for b, _ in rows]
            geometry = sh.from_wkb(blobs)
            styles = np.array([s for _, s in rows], dtype=np.uint32)
            if table == 'lakes':
                geometry = sh.boundary(geometry)
            lines, owner = sh.get_parts(geometry, return_index=True)
            keep = (sh.get_type_id(lines) == 1) & ~sh.is_empty(lines)
            lines, owner = lines[keep], owner[keep]
            # Допуск порядка половины экранного пикселя при максимальном приближении.
            lines = sh.simplify(lines, 0.00055, preserve_topology=False)
            yield lines, styles[owner]
    finally:
        db.close()


def split_grid(start, end):
    # Рёбра треугольников импортера лежат на прямых x, y или x+y = целое.
    number = np.arange(len(start))
    source = [number]
    fraction = [np.zeros(len(start))]
    for a, b in ((start[:, 0], end[:, 0]), (start[:, 1], end[:, 1]),
                 (start.sum(axis=1), end.sum(axis=1))):
        low = np.floor(np.minimum(a, b)).astype(np.int32)
        high = np.floor(np.maximum(a, b)).astype(np.int32)
        count = high - low
        hits = np.repeat(number, count)
        if not len(hits):
            continue
        ordinal = np.arange(len(hits)) - np.repeat(np.cumsum(count) - count, count)
        t = (low[hits] + 1 + ordinal - a[hits]) / (b[hits] - a[hits])
        keep = (t > 1e-10) & (t < 1 - 1e-10)
        source.append(hits[keep])
        fraction.append(t[keep])
    segment = np.concatenate(source)
    t = np.concatenate(fraction)
    order = np.lexsort((t, segment))
    segment, t = segment[order], t[order]
    x = start[segment] + (end[segment] - start[segment]) * t[:, None]
    y = np.roll(x, -1, axis=0)
    final = np.r_[segment[1:] != segment[:-1], True]
    y[final] = end[segment[final]]
    return x, y, segment


def quantize(points):
    # Полуцелые x и y могут округлиться в одну сторону и сдвинуть точку
    # с диагонали сетки на один шаг. Сохраняем точную сумму x + y на ребре.
    rounded = np.rint(points * QUANTIZATION).astype(np.int32)
    total = points[:, 0] + points[:, 1]
    diagonal = np.rint(total)
    on_edge = np.abs(total - diagonal) < 1e-9
    rounded[on_edge, 1] = diagonal[on_edge].astype(np.int32) * QUANTIZATION - rounded[on_edge, 0]
    return rounded


def pack(lines, styles):
    coords, owner = sh.get_coordinates(lines, return_index=True)
    if len(coords) < 2:
        return None
    if not np.all(np.isfinite(coords)) or np.any(np.abs(coords) > [180.00001, 90.00001]):
        raise ValueError('Геометрия выходит за диапазон координат WGS84')
    xy = (coords + np.array([180., -90.])) * np.array([4., -4.])
    continuous = owner[:-1] == owner[1:]
    start, end = xy[:-1][continuous], xy[1:][continuous]
    owners = owner[:-1][continuous]
    # Разрез по ±180° выполняется до вычисления экранного направления отрезка.
    diff_x = end[:, 0] - start[:, 0]
    end[:, 0] -= COLUMNS * np.round(diff_x / COLUMNS)
    if not len(start):
        return None
    x, y, segment = split_grid(start, end)
    a, b = quantize(x), quantize(y)
    keep = (a != b).any(axis=1)
    if not np.any(keep):
        return None
    a, b, parent = a[keep], b[keep], owners[segment[keep]]
    tile = (a + b) // (2 * TILE_UNITS)
    tile[:, 1] = np.clip(tile[:, 1], 0, ROWS // TILE_SIZE - 1)
    local_a = a - tile * TILE_UNITS
    local_b = b - tile * TILE_UNITS
    if np.any(local_a < 0) or np.any(local_b < 0) or np.any(local_a > TILE_UNITS) or np.any(local_b > TILE_UNITS):
        raise ValueError('Отрезок пересекает границу тайла')
    tile[:, 0] %= COLUMNS // TILE_SIZE
    keys = (styles[parent] << 16) | (tile[:, 1].astype(np.uint32) << 8) | tile[:, 0].astype(np.uint32)
    # Метраж линии непрерывен на стыках тайлов. Он задаёт фазу шпал и штрихов.
    midlat = np.pi / 2 - (a[:, 1] + b[:, 1]) * (np.pi / (2 * ROWS * QUANTIZATION))
    delta = (b - a) * (np.pi * EARTH_RADIUS / (ROWS * QUANTIZATION))
    lengths = np.hypot(delta[:, 0] * np.cos(midlat), delta[:, 1])
    path_start = np.r_[True, parent[1:] != parent[:-1]]
    distance = np.cumsum(lengths) - lengths
    distance -= np.maximum.accumulate(np.where(path_start, distance, 0.))
    if distance.max() >= 1 << 30:
        raise ValueError('Ошибка в длине пути')
    # Внутри тайла соседние записи задают касательные для бесшовного стыка двух отрезков.
    contiguous = (parent[1:] == parent[:-1]) & (keys[1:] == keys[:-1])
    data = np.empty((len(a), 3), dtype='<u4')
    data[:, 0] = local_a[:, 0] | (local_a[:, 1] << 16)
    data[:, 1] = local_b[:, 0] | (local_b[:, 1] << 16)
    data[:, 2] = np.rint(distance).astype(np.uint32)
    data[1:, 2] |= contiguous.astype(np.uint32) << 30
    data[:-1, 2] |= contiguous.astype(np.uint32) << 31
    return keys, data


# Топологическое объединение по общему ребру. Разбиение по полосам ограничивает
# рабочую память и не режет сами контуры, даже когда они пересекают несколько полос.
def polygon_strips(folder, name, table):
    db = sqlite3.connect((folder / (name + '.gpkg')).resolve().as_uri() + '?mode=ro', uri=True)
    strips = [[] for _ in range(36)]
    try:
        query = db.execute(f'SELECT geom, class_id FROM {table} WHERE geom IS NOT NULL ORDER BY fid')
        while rows := query.fetchmany(128):
            polys = sh.from_wkb([b[8 + (0, 32, 48, 48, 64)[(b[3] >> 1) & 7]:] for b, _ in rows])
            values = np.asarray([v for _, v in rows], dtype=np.uint8)
            rings, owner = sh.get_parts(sh.boundary(polys), return_index=True)
            points, ring = sh.get_coordinates(rings, return_index=True)
            if not len(points):
                continue
            same_ring = ring[:-1] == ring[1:]
            quantized = np.rint(points * 1e7).astype('<i4')
            keys = quantized.view('<u8').ravel()
            keep = same_ring & (keys[:-1] != keys[1:])
            a = keys[:-1][keep]
            b = keys[1:][keep]
            kinds = values[owner[ring[:-1][keep]]]
            strip = np.clip(np.floor((points[:-1, 1][keep] + points[1:, 1][keep] + 180) / 10), 0, 35)
            for s in np.unique(strip):
                q = strip == s
                strips[int(s)].append((a[q], b[q], kinds[q]))
    finally:
        db.close()
    return strips


def dissolve_edges(group):
    first, last, kind = (np.concatenate(col) for col in zip(*group))
    # Одно и то же ребро может идти в противоположных направлениях.
    low = np.minimum(first, last)
    high = np.maximum(first, last)
    order = np.lexsort((kind, high, low))
    same = (low[order[1:]] == low[order[:-1]]) & (high[order[1:]] == high[order[:-1]])
    # Для смены класса нужны два разных значения по сторонам общего ребра.
    # Односторонняя граница с водой и шов соседних участков одного класса исчезают.
    select = np.sort(order[:-1][same & (kind[order[1:]] != kind[order[:-1]])])
    # Исключаем остаточные прямые вдоль границ листов, где источник подрезан по сетке 5°.
    a = first[select].view('<i4').reshape(-1, 2)
    b = last[select].view('<i4').reshape(-1, 2)
    on_grid = np.any((a == b) & (a % 50000000 == 0), axis=1)
    select = select[~on_grid]
    if not len(select):
        return np.empty(0, dtype=object)
    a, b = first[select], last[select]
    breaks = np.r_[True, a[1:] != b[:-1]]
    tails = np.r_[breaks[1:], True]
    # Сначала собираем последовательности исходных вершин без создания
    # промежуточного объекта GEOS для каждого из миллионов коротких рёбер.
    run = np.cumsum(breaks) - 1
    pos = np.arange(len(a)) + run
    xy = np.empty(len(a) + int(tails.sum()), dtype='<u8')
    xy[pos] = a
    xy[pos[tails] + 1] = b[tails]
    starts = np.zeros(len(xy), dtype=np.int32)
    starts[pos[breaks]] = 1
    lines = sh.linestrings(xy.view('<i4').reshape(-1, 2) / 1e7, indices=np.cumsum(starts) - 1)
    return sh.get_parts(sh.line_merge(sh.multilinestrings(lines)))


def boundaries(folder, name, table):
    strips = polygon_strips(folder, name, table)
    for i, group in enumerate(strips):
        if not group:
            continue
        lines = dissolve_edges(group)
        strips[i] = None
        if len(lines):
            yield lines


def mask(folder, file, table):
    db = sqlite3.connect((folder / (file + '.gpkg')).resolve().as_uri() + '?mode=ro', uri=True)
    try:
        blobs = [
            b[8 + (0, 32, 48, 48, 64)[(b[3] >> 1) & 7]:]
            for b, in db.execute(f'SELECT geom FROM {table} WHERE geom IS NOT NULL ORDER BY fid')
        ]
        return sh.get_parts(sh.from_wkb(blobs))
    finally:
        db.close()


def obstacles(folder, towns, villages):
    # Небольшой отступ от воды исключает повторное рисование береговой линии.
    sea = mask(folder, 'Берег на глобусе', 'base_surface')
    lakes = mask(folder, 'Внутренние воды', 'lakes')
    shore = sh.buffer(sh.simplify(np.concatenate([sea, lakes]), 0.0004), 0.0005, quad_segs=2)
    urban = sh.simplify(np.concatenate([towns, villages]), 0.00035)
    sh.prepare(shore)
    sh.prepare(urban)
    return [(g, sh.STRtree(g)) for g in (shore, urban)]


def outside(lines, blockers):
    for shapes, tree in blockers:
        i, j = tree.query(lines)
        hit = sh.intersects(shapes[j], lines[i])
        i, j = i[hit], j[hit]
        remaining = lines.copy()
        for a, b in zip(i, j):
            if not remaining[a].is_empty:
                remaining[a] = sh.difference(remaining[a], shapes[b], grid_size=1e-7)
        lines = sh.get_parts(remaining)
        lines = lines[(sh.get_type_id(lines) == 1) & ~sh.is_empty(lines)]
    return lines


def clipped_shapes(frames, blockers, tolerance, minimum):
    for lines in frames:
        lines = sh.simplify(lines, tolerance, preserve_topology=False)
        lines = lines[sh.length(lines) > minimum]
        if len(lines):
            # Разбивка на звенья при обработке не создаёт соединительных хорд.
            lines = outside(lines, blockers)
            if len(lines):
                yield lines[sh.length(lines) > minimum]


def urban_edges(features):
    # Общий контур застройки исключает повторную обводку смежных кварталов.
    merged = sh.disjoint_subset_union_all(sh.set_precision(features, grid_size=1e-7))
    return [sh.get_parts(sh.boundary(merged))]


def unique_segments(key, data):
    # После округления до сетки GPU два близких ребра могут совпасть.
    # Дубликат удаляется вместе со ссылками на соседние касательные.
    lo = np.minimum(data[:, 0], data[:, 1])
    hi = np.maximum(data[:, 0], data[:, 1])
    order = np.lexsort((hi, lo, key))
    a, b = order[:-1], order[1:]
    duplicate = (key[a] == key[b]) & (lo[a] == lo[b]) & (hi[a] == hi[b])
    remove = b[duplicate]
    # После упрощения две конечные точки могут попасть на одну линию тайла.
    x = data[:, :2] & 65535
    y = data[:, :2] >> 16
    on_tile = ((x[:, 0] == x[:, 1]) & (x[:, 0] % TILE_UNITS == 0)) | (
        (y[:, 0] == y[:, 1]) & (y[:, 0] % TILE_UNITS == 0)
    )
    keep = ~on_tile
    keep[remove] = False
    data[:-1, 2][~keep[1:]] &= np.uint32(0x7fffffff)
    data[1:, 2][~keep[:-1]] &= np.uint32(0xbfffffff)
    return key[keep], data[keep]


def outlines(source):
    towns = mask(source, 'Поселения', 'cities')
    villages = mask(source, 'Деревни', 'villages')
    blockers = obstacles(source, towns, villages)
    layers = [
        (12, boundaries(source, 'Рельеф', 'relief_types'), 0.0014, 0.003),
        (13, boundaries(source, 'Покров', 'vegetation'), 0.001, 0.002),
        (14, urban_edges(towns), 0.0006, 0.0002),
        (15, urban_edges(villages), 0.0004, 0.0002),
    ]
    for style, frames, tolerance, minimum in layers:
        masks = blockers[:1] if style >= 14 else blockers
        parts = []
        for lines in clipped_shapes(frames, masks, tolerance, minimum):
            packed = pack(lines, np.full(len(lines), style, dtype=np.uint32))
            if packed is not None:
                parts.append(packed)
        if not parts:
            raise ValueError(f'Отсутствуют линии класса {style}')
        keys, data = (np.concatenate(block) for block in zip(*parts))
        keys, data = unique_segments(keys, data)
        print('Контуры', style, len(keys), flush=True)
        yield keys, data


def write(source, output):
    segments, keys = [], []
    for file_name, table, style, where in SOURCES:
        count = 0
        for lines, styles in read_layer(source, file_name, table, style, where):
            result = pack(lines, styles)
            if result is None:
                continue
            key, data = result
            count += len(key)
            keys.append(key)
            segments.append(data)
        if not count:
            raise ValueError(f'Отсутствуют линии {table}')
        print(table, count, flush=True)
    for key, data in outlines(source):
        keys.append(key)
        segments.append(data)
    # Сначала выполняются обводки полигонов, затем сеть, реки и политические границы.
    priorities = np.array([4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 15, 16, 0, 1, 2, 3, 7], dtype=np.uint32)
    keys = np.concatenate(keys)
    sort_key = (priorities[keys >> 16] << 16) | (keys & 65535)
    order = np.argsort(sort_key, kind='stable')
    data = np.concatenate(segments)[order]
    keys = keys[order]
    start = np.flatnonzero(np.r_[True, keys[1:] != keys[:-1]])
    counts = np.diff(np.r_[start, len(keys)])
    index = np.column_stack((keys[start], start, counts)).astype('<u4')
    output.parent.mkdir(exist_ok=True, parents=True)
    temporary = tempfile.NamedTemporaryFile(dir=output.parent, delete=False)
    try:
        with temporary as f:
            f.write(struct.pack('<4sIII', b'WFL2', len(index), len(data), COLUMNS))
            index.tofile(f)
            data.tofile(f)
        os.replace(temporary.name, output)
    finally:
        Path(temporary.name).unlink(missing_ok=True)
    print(f'{len(index)} групп, {len(data)} отрезков, {output.stat().st_size} байт', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, default=Path('docs/ГДД/Карты/Мировая карта QGIS/Глобус'))
    parser.add_argument('--output', type=Path, default=Path('Assets/_Game/Art/Earth/Cartography/EarthMapLines.bytes'))
    args = parser.parse_args()
    write(args.source, args.output)
