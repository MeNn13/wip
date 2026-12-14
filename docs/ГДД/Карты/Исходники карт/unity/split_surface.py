"""Делит экспорт на части до 64 МиБ без разрезания отдельных тайлов."""
from pathlib import Path
import struct
import argparse
import tempfile
import os

LIMIT = 64 * 1024**2


def split(path, output):
    output.mkdir(exist_ok=True, parents=True)
    with path.open('rb') as src, tempfile.TemporaryDirectory(dir=output) as tmp:
        tmp = Path(tmp)
        header = src.read(16)
        assert struct.unpack('<4siii', header) == (b'WFM1', 720, 2, 7650)
        index = [struct.unpack('<qi', src.read(12)) for _ in range(7650)]
        start = 16 + 12 * len(index)
        with (tmp/'EarthMap.wft').open('wb') as base:
            base.write(header)
            base.write(bytes(start-16))
            part = 0
            target = base
            offsets = []
            try:
                for pos, length in index:
                    if pos != src.tell() or not 0 < length < LIMIT:
                        raise ValueError('Некорректный индекс экспорта')
                    if target.tell() + length > LIMIT:
                        if target is not base:
                            target.close()
                        part += 1
                        target = (tmp / f'EarthMap.{part:02}.wft').open('wb')
                    offsets.append((part * LIMIT + target.tell(), length))
                    data = src.read(length)
                    assert len(data) == length
                    target.write(data)
            finally:
                if target is not base:
                    target.close()
            base.seek(16)
            for pos, length in offsets:
                base.write(struct.pack('<qi', pos, length))
        for file in sorted(tmp.iterdir()):
            print(file.name, file.stat().st_size)
            os.replace(file, output / file.name)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    split(args.source, args.output)
