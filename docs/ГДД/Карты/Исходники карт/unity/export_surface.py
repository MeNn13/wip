"""Экспорт редактируемых слоёв глобуса Warfront в маски географических тайлов."""
from pathlib import Path
import argparse
import concurrent.futures
import sqlite3
import struct
import tempfile
import zlib

import numpy as np
from osgeo import gdal, ogr
from PIL import Image, ImageColor

gdal.UseExceptions()
ogr.UseExceptions()
gdal.SetCacheMax(768 * 1024**2)
PIXELS = 720
BORDER = 2
LAYERS = [
    ('Страны.gpkg', 'countries', 'map_id'),
    ('Берег на глобусе.gpkg', 'base_surface', None),
    ('Рельеф.gpkg', 'relief_types', 'class_id'),
    ('Покров.gpkg', 'vegetation', 'class_id'),
    ('Внутренние воды.gpkg', 'lakes', 'lake_type'),
    ('Грунт и вода.gpkg', 'wetlands', None),
    ('Грунт и вода.gpkg', 'ground', 'class_id'),
    ('Грунт и вода.gpkg', 'ice', None),
    ('Погода.gpkg', 'weather', 'class_id'),
    ('Поселения.gpkg', 'cities', 'game_class'),
    ('Деревни.gpkg', 'villages', 'game_class'),
]


def build_grid(source, folder, resolution):
    width, height = 360 * resolution, 180 * resolution
    opts = ['TILED=YES', 'BLOCKXSIZE=720', 'BLOCKYSIZE=720', 'SPARSE_OK=YES',
            'BIGTIFF=IF_SAFER', 'COMPRESS=DEFLATE', 'ZLEVEL=1']
    grids = {}
    for filename, table, column in LAYERS:
        file = folder / f'{table}-{resolution}.tif'
        with ogr.Open(str(source / filename)) as base:
            layer = base.GetLayerByName(table)
            assert layer and layer.GetSpatialRef().GetAuthorityCode(None) == '4326', table
            with gdal.GetDriverByName('GTiff').Create(str(file), width, height, 1, gdal.GDT_Byte, options=opts) as ds:
                ds.SetGeoTransform((-180, 1/resolution, 0, 90, 0, -1/resolution))
                ds.SetProjection(layer.GetSpatialRef().ExportToWkt())
                settings = ['CHUNKYSIZE=2880']
                if column:
                    settings.append('ATTRIBUTE=' + column)
                gdal.RasterizeLayer(ds, [1], layer, burn_values=[] if column else [1], options=settings)
        grids[table] = gdal.Open(str(file))
        print(resolution, table, file.stat().st_size, flush=True)
    file = folder / f'shade-{resolution}.tif'
    # Отмывка только в пределах игровых холмов и гор. На плоском участке нейтральное значение 128.
    gdal.Translate(str(file), str(source / 'relief-data/shade.vrt'), width=width, height=height,
                   resampleAlg='nearest', creationOptions=opts)
    grids['shade'] = gdal.Open(str(file))
    return grids


def window(ds, x, y, w, h):
    # Долгота периодична, полюса продолжаются значением крайнего параллельного ряда.
    bottom = min(y + h, ds.RasterYSize)
    top = max(0, y)
    x %= ds.RasterXSize
    size = min(w, ds.RasterXSize - x)
    a = ds.ReadAsArray(x, top, size, bottom-top)
    if size != w:
        a = np.hstack((a, ds.ReadAsArray(0, top, w-size, bottom-top)))
    if top != y or bottom != y+h:
        a = np.pad(a, ((top-y, y+h-bottom), (0, 0)), 'edge')
    return a


def pack(grid, x, y, w, h):
    def get(name):
        return window(grid[name], x, y, w, h)
    out = np.zeros((h, w, 4), dtype=np.uint8)
    water = get('base_surface') > 0
    lake = get('lakes')
    covered = water | (lake > 0)
    # R — владение, G — покров, рельеф, болота, застройка.
    out[:, :, 0] = get('countries')
    out[:, :, 0][water] = 0
    relief = get('relief_types')
    city = np.maximum(get('cities'), get('villages'))
    out[:, :, 1] = get('vegetation') | (relief << 3) | (get('wetlands') << 5) | (city << 6)
    out[:, :, 1][covered] = 0
    # B — погода, грунт, тип озера и лёд. A — отмывка.
    out[:, :, 2] = np.maximum(1, get('weather')) | (get('ground') << 3) | (lake << 5) | (get('ice') << 7)
    if np.any((relief > 1) & ~covered):
        shade = get('shade')
        shade[covered | (relief < 2) | (shade == 0)] = 128
        out[:, :, 3] = shade
    else:
        out[:, :, 3] = 128
    return out


def compress(tile):
    # Deflate без заголовка zlib для System.IO.Compression.DeflateStream.
    return zlib.compress(tile.tobytes(), level=4, wbits=-15)


def write_tiles(stream, grid, res, table):
    size = PIXELS + 2 * BORDER
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        for y in range(0, 180*res, PIXELS):
            pending = []
            for x in range(0, 360*res, PIXELS):
                tile = pack(grid, x-BORDER, y-BORDER, size, size)
                pending.append(pool.submit(compress, tile))
                if len(pending) >= 8 or x+PIXELS == 360*res:
                    for job in pending:
                        data = job.result()
                        table.append((stream.tell(), len(data)))
                        stream.write(data)
                    pending.clear()
            print('raster', res, y//PIXELS+1, 180*res//PIXELS, 'MiB', stream.tell()//1048576, flush=True)


def export(source, output, folder):
    output.mkdir(exist_ok=True, parents=True)
    palette = np.zeros((1, 256, 4), dtype='uint8')
    with sqlite3.connect((source / 'Страны.gpkg').as_uri()+'?mode=ro', uri=True) as db:
        for index, color in db.execute('select map_id,color from countries'):
            assert 0 < index < 256
            palette[0, index] = ImageColor.getrgb(color) + (255,)
    Image.fromarray(palette).save(output / 'MapPalette.png')
    grid = build_grid(source, folder, 20)
    atlas = np.empty((3600, 7200, 4), dtype='uint8')
    for y in range(0, 3600, 360):
        atlas[y:y+360] = pack(grid, 0, y, 7200, 360)
    Image.fromarray(atlas).save(output / 'MapOverview.png')
    grid.clear()
    rows = []
    count = 30*15 + 120*60
    with (output / 'EarthMap.wft').open('wb') as stream:
        stream.write(struct.pack('<4siii', b'WFM1', PIXELS, BORDER, count))
        stream.write(bytes(count*12))
        for res in (60, 240):
            grid = build_grid(source, folder, res)
            write_tiles(stream, grid, res, rows)
            grid.clear()
        assert len(rows) == count
        stream.seek(16)
        for offset, size in rows:
            stream.write(struct.pack('<qi', offset, size))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='warfront-surface-') as tmp:
        export(args.source.resolve(), args.output.resolve(), Path(tmp))
