"""Пересборка данных Unity из сохранённых геослоёв Warfront. Используется Python из .tools/qgis/env."""
from pathlib import Path
import argparse
import os
import shutil
import struct
import subprocess
import tempfile
import zlib

TOOLS = Path(__file__).resolve().parent
PROJECT = TOOLS.parents[4]
SOURCE = PROJECT / "docs/ГДД/Карты/Мировая карта QGIS/Глобус"
ASSETS = PROJECT / "Assets"
CARTOGRAPHY = Path("_Game/Art/Earth/Cartography")
STREAMING = Path("StreamingAssets/Warfront")


def run(script, *args):
    print(f"\n{script}", flush=True)
    env = os.environ.copy()
    q = PROJECT / ".tools/qgis/env"
    env.update(GDAL_PAM_ENABLED="NO", GDAL_DATA=str(q / "Library/share/gdal"),
               PROJ_DATA=str(q / "Library/share/proj"), PYTHONUTF8="1",
               PATH=os.pathsep.join([str(q / "Library/bin"), str(q), env["PATH"]]))
    subprocess.run([q / "python.exe", "-B", TOOLS / script, *args],
                   cwd=PROJECT, check=True, env=env)


def verify(path):
    # Индекс хранит адрес в виртуальных частях по 64 МиБ.
    from contextlib import ExitStack
    with ExitStack() as stack:
        base = stack.enter_context((path / "EarthMap.wft").open("rb"))
        if struct.unpack("<4siii", base.read(16)) != (b"WFM1", 720, 2, 7650):
            raise ValueError("Неверная версия архива карт")
        index = list(struct.iter_unpack("<qi",base.read(7650*12)))
        if len(index) != 7650:
            raise ValueError("Неполный индекс")
        files = [base]
        for offset, size in index:
            part, pos = divmod(offset, 64*1024**2)
            if part == len(files):
                files.append(stack.enter_context((path / f"EarthMap.{part:02}.wft").open("rb")))
            segment = files[part]
            if segment.tell() != pos or size <= 0:
                raise ValueError(f"Ошибка адреса {offset}")
            data = zlib.decompress(segment.read(size), -15)
            if len(data) != 724*724*4:
                raise ValueError(f"Неполный тайл {offset}")
        print(f"Проверено тайлов поверхности — {len(index)}")


def publish(temporary):
    # Временные файлы лежат на том же диске. При ошибке возвращаем прошлый комплект.
    outputs = temporary / "export"
    copies = temporary / "old"
    changed = []
    try:
        for src in sorted(outputs.rglob("*")):
            if not src.is_file():
                continue
            if src.stat().st_size == 0:
                raise ValueError(f"Пустой результат {src.name}")
            rel = src.relative_to(outputs)
            dst = ASSETS / rel
            old = copies / rel
            dst.parent.mkdir(exist_ok=True, parents=True)
            if dst.exists():
                old.parent.mkdir(exist_ok=True, parents=True)
                shutil.copy2(dst, old)
            os.replace(src, dst)
            changed.append((dst, old))
    except BaseException:
        for dst, old in reversed(changed):
            if old.exists():
                os.replace(old, dst)
            else:
                dst.unlink()
        raise
    print(f"Обновлено файлов — {len(changed)}. При следующем открытии Unity импортирует изменения.")


def rebuild(temporary):
    target = temporary / "export" / CARTOGRAPHY
    stream = temporary / "export" / STREAMING
    target.mkdir(exist_ok=True, parents=True)
    stream.mkdir(exist_ok=True, parents=True)
    scratch = temporary / "surface"
    layers = sorted(SOURCE.glob("*.gpkg"))
    revision = [(p, p.stat().st_size, p.stat().st_mtime_ns) for p in layers]
    run("export_surface.py", SOURCE, scratch)
    run("split_surface.py", scratch / "EarthMap.wft", stream)
    verify(stream)
    for name in ("MapOverview.png", "MapPalette.png"):
        (scratch / name).replace(target / name)
    run("build_labels.py", "--maps", SOURCE, "--output", target / "EarthGazetteer.bytes")
    run("export_map_lines.py", "--source", SOURCE, "--output", target / "EarthMapLines.bytes")
    run("export_query.py", "--source", SOURCE, "--output", stream / "Regions")
    if any((p.stat().st_size, p.stat().st_mtime_ns) != (size, mtime) for p, size, mtime in revision):
        raise RuntimeError("Во время экспорта изменились слои Глобуса. Запустите сборку заново.")
    publish(temporary)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", action="store_true", help="Только проверить все тайлы в Unity")
    args = parser.parse_args()
    if args.verify:
        verify(ASSETS / STREAMING)
    else:
        (PROJECT / "Library").mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="map-build-", dir=PROJECT / "Library") as folder:
            rebuild(Path(folder))
